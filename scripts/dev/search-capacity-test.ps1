<#
.SYNOPSIS
  M3 step 0: tests whether the environment's AI Search service holds the chunk index.

.DESCRIPTION
  Signs in with your Azure CLI account (Entra token, no API keys: the service has
  keys turned off), so it also proves Entra sign-in works on the service's tier.
  Then it:
    1. calls the embedding deployment once, to check it answers with the expected dimensions;
    2. creates a throwaway index shaped like the real one (text, filters, a 512-dimension HNSW vector);
    3. uploads synthetic chunks in batches, with random vectors (size is what matters here);
    4. prints storage and vector-index size against the service's quotas, and the chunks that fit.
  The index is deleted at the end unless -Keep is given. Nothing here is real content.

.EXAMPLE
  ./scripts/dev/search-capacity-test.ps1 -SearchEndpoint https://srch-dip-dev-xxxxx.search.windows.net `
      -OpenAIEndpoint https://oai-dip-dev-xxxxx.openai.azure.com/ -Chunks 2000
  Both endpoints are in `terraform output platform` in infra/envs/dev.
#>
param(
    [Parameter(Mandatory)] [string] $SearchEndpoint,
    [string] $OpenAIEndpoint,
    [string] $EmbeddingDeployment = 'text-embedding-3-small',
    [int] $Dimensions = 512,
    [int] $Chunks = 2000,
    [int] $ChunkChars = 1500,
    [string] $IndexName = 'capacity-test',
    # M3 step 4 stores the vector copy (partial merges would drop an unstored vector);
    # this measures the step 0 layout without it.
    [switch] $UnstoredVectors,
    [switch] $Keep
)

$ErrorActionPreference = 'Stop'
$api = '2025-09-01'
$SearchEndpoint = $SearchEndpoint.TrimEnd('/')

function Get-Token([string] $resource) {
    $t = az account get-access-token --resource $resource --query accessToken -o tsv
    if (-not $t) { throw "No token for $resource; run az login first." }
    $t
}

function Invoke-Search([string] $method, [string] $path, $body) {
    $headers = @{ Authorization = "Bearer $script:searchToken"; 'Content-Type' = 'application/json' }
    $uri = "$SearchEndpoint/$path" + ($(if ($path.Contains('?')) { '&' } else { '?' })) + "api-version=$api"
    $json = if ($null -ne $body) { $body | ConvertTo-Json -Depth 20 -Compress } else { $null }
    Invoke-RestMethod -Method $method -Uri $uri -Headers $headers -Body $json
}

# 1. Embedding deployment
if ($OpenAIEndpoint) {
    $oaiToken = Get-Token 'https://cognitiveservices.azure.com'
    $uri = "$($OpenAIEndpoint.TrimEnd('/'))/openai/deployments/$EmbeddingDeployment/embeddings?api-version=2024-10-21"
    $body = @{ input = 'Synthetic capacity test sentence.'; dimensions = $Dimensions } | ConvertTo-Json
    $r = Invoke-RestMethod -Method Post -Uri $uri -Headers @{ Authorization = "Bearer $oaiToken" } -ContentType 'application/json' -Body $body
    Write-Host ("Embedding: {0} dimensions, {1} tokens" -f $r.data[0].embedding.Count, $r.usage.total_tokens)
}

# 2. Throwaway index, shaped like the real one
$script:searchToken = Get-Token 'https://search.azure.com'
$index = @{
    name   = $IndexName
    fields = @(
        @{ name = 'id'; type = 'Edm.String'; key = $true; filterable = $true }
        @{ name = 'documentId'; type = 'Edm.String'; filterable = $true }
        @{ name = 'versionId'; type = 'Edm.String'; filterable = $true }
        @{ name = 'versionNumber'; type = 'Edm.String'; filterable = $true }
        @{ name = 'status'; type = 'Edm.String'; filterable = $true }
        @{ name = 'categoryId'; type = 'Edm.Int32'; filterable = $true }
        @{ name = 'allowedGroups'; type = 'Collection(Edm.String)'; filterable = $true }
        @{ name = 'title'; type = 'Edm.String'; searchable = $true }
        @{ name = 'content'; type = 'Edm.String'; searchable = $true }
        @{ name = 'contentVector'; type = 'Collection(Edm.Single)'; searchable = $true; retrievable = $false; stored = (-not $UnstoredVectors.IsPresent)
           dimensions = $Dimensions; vectorSearchProfile = 'default' }
    )
    vectorSearch = @{
        algorithms = @(@{ name = 'hnsw'; kind = 'hnsw' })
        profiles   = @(@{ name = 'default'; algorithm = 'hnsw' })
    }
}
try { Invoke-Search Delete "indexes('$IndexName')" $null | Out-Null } catch { }
Invoke-Search Put "indexes('$IndexName')" $index | Out-Null
Write-Host "Index '$IndexName' created with an Entra token (keys are off)."

# 3. Synthetic chunks with random vectors
$words = 'policy budget review travel expense quarterly approval contract supplier invoice payroll benefit leave training audit risk control report finance people'.Split(' ')
$rand = [System.Random]::new(42)
$batch = 100
$sent = 0
try {
    while ($sent -lt $Chunks) {
        $docs = for ($i = 0; $i -lt [Math]::Min($batch, $Chunks - $sent); $i++) {
            $n = $sent + $i
            $text = -join (1..($ChunkChars / 8) | ForEach-Object { $words[$rand.Next($words.Count)] + ' ' })
            $vec = 1..$Dimensions | ForEach-Object { [Math]::Round($rand.NextDouble() * 2 - 1, 6) }
            @{
                '@search.action' = 'upload'; id = "chunk-$n"
                documentId = [guid]::NewGuid().ToString(); versionId = [guid]::NewGuid().ToString()
                versionNumber = '1.0'; status = 'Published'; categoryId = 1 + ($n % 4)
                allowedGroups = @('readers', 'finance', "user:$([guid]::NewGuid())")
                title = "Synthetic document $([Math]::Floor($n / 10))"; content = $text; contentVector = $vec
            }
        }
        # A batch can succeed while single chunks are refused (HTTP 207), so check each one.
        $result = Invoke-Search Post "indexes('$IndexName')/docs/index" @{ value = @($docs) }
        $refused = @($result.value | Where-Object { -not $_.status })
        if ($refused.Count -gt 0) { throw "$($refused.Count) chunks refused: $($refused[0].errorMessage)" }
        $sent += $docs.Count
        Write-Host -NoNewline "`rUploaded $sent / $Chunks"
    }
    Write-Host ''
}
catch {
    Write-Host ''
    Write-Warning "Upload stopped after $sent chunks: $($_.Exception.Message)"
}

# 4. Sizes. Statistics lag behind uploads (about 45 seconds on Free), so wait for them.
for ($i = 0; $i -lt 20; $i++) {
    $stats = Invoke-Search Get "indexes('$IndexName')/stats" $null
    if ($stats.documentCount -ge $sent -and $stats.storageSize -gt 0) { break }
    Start-Sleep -Seconds 15
}
$svc = Invoke-Search Get 'servicestats' $null
$storageQuota = $svc.counters.storageSize.quota
$vectorQuota = $svc.counters.vectorIndexSize.quota
Write-Host ("Chunks in index: {0}" -f $stats.documentCount)
Write-Host ("Storage: {0:N1} MB of {1:N1} MB" -f ($stats.storageSize / 1MB), ($storageQuota / 1MB))
# The Free tier reports no vector quota (null): only storage limits it.
Write-Host ("Vector index (in memory): {0:N1} MB, quota {1}" -f ($stats.vectorIndexSize / 1MB), $(if ($vectorQuota) { '{0:N1} MB' -f ($vectorQuota / 1MB) } else { 'none reported' }))
if ($stats.documentCount -gt 0) {
    Write-Host ("About {0:N0} bytes per chunk; roughly {1:N0} chunks fit before the first quota." -f ($stats.storageSize / $stats.documentCount),
        [Math]::Min($storageQuota / ($stats.storageSize / $stats.documentCount), $(if ($vectorQuota -and $stats.vectorIndexSize -gt 0) { $vectorQuota / ($stats.vectorIndexSize / $stats.documentCount) } else { [double]::MaxValue })))
}

if (-not $Keep) {
    Invoke-Search Delete "indexes('$IndexName')" $null | Out-Null
    Write-Host "Index '$IndexName' deleted."
}
