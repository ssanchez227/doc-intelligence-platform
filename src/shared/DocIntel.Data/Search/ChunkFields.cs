namespace DocIntel.Data.Search;

// The chunk index in AI Search (M3). The worker creates it and writes chunks; the
// API queries it. Field names live here so both sides agree.
//
// Each chunk is one piece of one version's text, with a copy of what search must
// filter on. SQL stays the source of truth: the API re-checks every hit there.
public static class ChunkFields
{
    public const string Id = "id"; // "{versionId}_{chunkIndex}"
    public const string DocumentId = "documentId";
    public const string VersionId = "versionId";
    public const string VersionNumber = "versionNumber";
    public const string Status = "status"; // Draft, Published or Archived
    public const string IsRetired = "isRetired";
    public const string CategoryId = "categoryId";
    public const string Title = "title";
    public const string OwnerOid = "ownerOid";

    // The document's group keys plus "user:{ownerOid}", so the owner always finds
    // their own document. Administrators are not listed: they read everything.
    public const string AllowedGroups = "allowedGroups";

    public const string ChunkIndex = "chunkIndex";
    public const string Content = "content";
    public const string ContentVector = "contentVector";

    public static string OwnerGroup(string ownerOid) => $"user:{ownerOid}";

    // What a chunk lists in AllowedGroups: the group keys in ordinal order, then the owner.
    // The worker writes this; the API tests build their stand-in index the same way.
    public static List<string> AllowedGroupsFor(IEnumerable<string> groupKeys, string ownerOid) =>
        groupKeys.Order(StringComparer.Ordinal).Append(OwnerGroup(ownerOid)).ToList();
}
