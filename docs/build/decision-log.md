# Decision log

One line per decision, with its reason. Add new decisions at the bottom of the right section and never edit history; supersede with a new line.

## Settled (as of 2026-11-11)

**Stack**
- Front end: React with TypeScript and TanStack Query. Chosen for market size.
- Back end: .NET (current LTS), C# minimal APIs, EF Core. Azure SQL, Blob Storage, Azure AI Search, Azure OpenAI, Entra ID, Container Apps, Terraform, GitHub Actions with OIDC, OpenTelemetry with Application Insights, Key Vault.

**Architecture**
- Modular monolith API plus a separate ingestion worker.
- Azure SQL is the source of truth for permissions.
- Permissions are copied into the search index as allowed groups on every chunk. Search filters on them, then SQL re-verifies before any text reaches the model.
- Versions are immutable, with a pointer to the current version.
- Managed identity for service-to-service access.
- Two environments, dev and demo, from the same Terraform.

**Behaviour (from the scenario questions)**
- Check-in starts the review automatically. There is no separate submit step.
- The author assigns the reviewers, who approve in the order assigned. Parallel approval is out of scope; predefined workflows are a future improvement.
- A reviewer can send the document back to the author or let it advance to the next reviewer with feedback attached. After a send-back, the workflow continues at that reviewer; it does not restart.
- Draft versions take minor numbers (0.1, 0.2). Publishing assigns the next major number (1.0).
- File formats: any non-proprietary format for now (for example ODF, PDF, Markdown, plain text). Proprietary formats such as Word are out of the first version.
- No permanent deletion, only archiving.
- Reading checkout has no expiry and does not block other readers. UC-18 is dropped.
- Scope stays whole. If time runs long, the schedule stretches.

**M0 decisions (2026-11-17)**
- Ingestion queue: Service Bus, Basic tier. $0.05 per million operations against $0.40 per million for Storage Queue (Azure Retail Prices API, East US), and it has max-delivery retries and a dead-letter queue built in, where Storage Queue would need hand-written poison-queue handling.
- Azure Functions are not used; the ingestion worker runs in Container Apps.
- The GitHub repo is public: free branch protection and unlimited Actions minutes. Before going public, personal notes were removed from the docs and the git history was replaced with one clean commit. The repo holds engineering material only.
- Local Docker is skipped; container images build in CI.
- The AI Search free-tier vector test moves to M3, the first milestone that indexes anything. Until it passes, M3 assumes the Basic tier may be needed (about $74 a month if left running, so create it only for test and demo sessions).

**Cost estimate, dev environment, per month (2026-11-17)**

| Service | Expected cost | Basis |
|---|---|---|
| Azure SQL (free offer), Container Apps (scale to zero) | $0 | Within the monthly free grants in the plan doc |
| Container Registry, Basic | $0 for 12 months, then about $5 | 12-month offer applies (Free Trial account); $0.1666 a day afterwards |
| Service Bus Basic, Blob Storage, Key Vault | Under $1 | Per-operation and per-GB rates above and in the plan doc |
| Application Insights and Log Analytics | $0 with a daily cap | First 5 GB a month free, then $2.30 per GB |
| Entra ID Free | $0 | Free tier covers app registrations and test groups |
| AI Search | $0 on Free; about $0.10 an hour on Basic | Basic only while testing or demoing, then destroyed |
| Azure OpenAI | Usage only | Embeddings about $0.02 per million tokens; answers are the main variable cost |

The subscription is a Free Trial with a spending limit: $200 of credit for 30 days. To keep the free monthly amounts after that, upgrade to pay-as-you-go, with the budget alert set first.

**Terraform layout (2026-11-22)**
- State lives in its own storage account, created once by `infra/bootstrap` (local state, gitignored). Entra auth only, no shared keys, blob versioning and 30-day soft delete.
- One module, `infra/modules/platform`; `envs/dev` and `envs/demo` differ only in state key and environment name.
- Region Central US for every environment (changed from East US 2 on 2026-11-22): this subscription may not create Azure SQL servers in East US 2, East US, West US 2 or North Central US; Central US, West US 3 and Canada Central are open. Everything moved, not SQL alone, to keep one region. The state storage from the bootstrap stays in East US 2. Check Azure OpenAI model availability in Central US before M4.
- One user-assigned identity per app (web, API, worker), each with only its own roles: AcrPull for all; Blob and Key Vault access for API and worker; Service Bus send for API, receive for worker.
- Azure SQL uses Entra-only authentication and the free offer, created with azapi because azurerm lacks the free-offer settings; it auto-pauses when the free amount runs out. Public access with the Azure-services firewall rule until M8 hardening.
- Log Analytics capped at 0.15 GB a day to stay under the free 5 GB a month.
- Budget per environment resource group: $10 a month, alerts at 50, 80 and 100% actual and 100% forecast. Contact emails come from gitignored tfvars.
- Container Registry is Basic, matching the cost table (about $5 a month once any free offer ends; Standard would be about $20). Chosen 2026-11-22 over Standard.
- Container Apps start on a placeholder image; CI owns the image, so Terraform ignores image changes.

**Entra sign-in (2026-11-24)**
- Entra objects are Terraform too (azuread provider), in their own root `infra/identity` with its own state key. They belong to the tenant, not an environment, so dev and demo share one pair of app registrations; each environment's web URL is added to the SPA redirect URIs.
- Two app registrations: "DocIntel API" exposes one delegated scope, `access_as_user`, at `api://<client id>`, and issues v2 tokens (the audience is the client ID); "DocIntel Web" is a single-page app using the authorization code flow with PKCE (MSAL) and is pre-authorized for that scope, so users see no consent prompt.
- Permissions use security groups, sent as group object IDs in the token (`groupMembershipClaims = SecurityGroup`). No app roles for now; group overage (users in more than about 200 groups) is handled when permissions are built in M1/M2.
- Test groups: Readers, Contributors, Reviewers, Administrators (the scenario actors) and Finance, HR (stand-ins for groups that documents are shared with). Five test users: reader, contributor, reviewer, admin, and an outsider in no group for the access-denied scenarios.
- Test user passwords are generated by Terraform and kept only in state (read with `terraform output -json test_user_passwords`). Acceptable for test accounts in a personal tenant; nothing reaches the repo.
- Tenant and client IDs are not secrets but are tenant-specific, so they stay out of the repo: locally, `scripts/dev/write-local-auth-config.ps1` writes them to the gitignored `src/web/.env.development.local` and the API's user secrets; in Azure, CI and Terraform supply them (step 7).
- The API allows the web origin through CORS, configured per environment (`Cors__AllowedOrigins__0`).
- Sign in always shows the account picker (`prompt=select_account`), so a different test user can sign in while Entra still holds another account's session.

**CI/CD (2026-11-27)**
- One workflow, `.github/workflows/ci-cd.yml`: every pull request and push to main runs .NET build and test, web lint, test and build, and Terraform format and validate. A push to main then deploys to dev.
- GitHub reaches Azure through OIDC: a user-assigned identity per environment (`id-dip-<env>-deploy`, in the platform module) with a federated credential for `repo:<owner>/<repo>:environment:<env>`. No client secret exists anywhere. Only main may deploy to the GitHub `dev` environment (branch policy), so other branches cannot get a token for it.
- The deploy identity has the least it needs: AcrPush on the registry, Container Apps Contributor on each of the three apps, and Reader on the Container Apps environment. It cannot change anything else in the resource group.
- Images are built with Docker on the GitHub runner and pushed to ACR, tagged with the commit SHA; `az containerapp update` rolls each app to its new tag. No ACR Tasks (they bill per build second).
- The GitHub environment holds only IDs and URLs (as variables, not secrets): deploy client ID, tenant, subscription, registry, resource group, app URLs, web client ID and API scope.
- After deploying, the workflow checks that each app's latest revision is ready on the new tag, `/health` answers, the web page loads, and `/api/me` refuses a call without a token (401).
- Terraform stays a manual step (`terraform apply` from a workstation) for now: giving CI rights to change infrastructure would need a much broader identity. Revisit before M8.
- App settings come from Terraform: the API gets the Entra tenant and audience, the CORS origin and the Service Bus namespace; the worker gets the namespace and queue. The worker scales on queue length (KEDA `azure-servicebus` rule using the worker's identity), since it has no ingress to wake it.
- The federated credential matches GitHub's immutable subject claim, `repo:<owner>@<owner id>/<repo>@<repo id>:environment:<env>` (superseding the `repo:<owner>/<repo>` form above, which the first deploy was refused with). This repository uses immutable subjects (`actions/oidc/customization/sub`), and the IDs mean a renamed or re-created repository with the same name cannot inherit the trust.

**M1 decisions (2026-11-27)**
- Checkouts use optimistic concurrency, not an exclusive lock (closes the open question). Checking out records who, when and the starting version, and is shown to others; nobody is blocked. A check-in whose starting version is no longer the latest is refused (409) with who checked in which version and when, and no version is created; the checkout stays open. A unique index on (document, version number) and a row version on the document decide simultaneous check-ins. Chosen over the lock to match the plan doc's versioning lean. UC-02, UC-03 and UC-04 criteria rewritten; UC-29 becomes "clear a stale checkout".
- Publishing creates a new version row with the next major number that points at the approved draft's file; the draft keeps its number, and the previously published version's status becomes Archived. Content of a version never changes; only its lifecycle status does.
- Each check-in takes the next minor number after the highest existing version (1.0 then 1.1, 1.2); a restore is a check-in of the old file.
- Until M5, publishing is a service method covered by tests plus an Administrators-only endpoint enabled only by configuration in dev, so the screens can show published state. M5 calls the same method and the endpoint is removed.
- M1 permissions are minimal and M2 extends them: a document copies its category's default groups at check-in; reading needs one of those groups or Administrators; changes need Contributors; retiring needs Administrators. Role group object IDs come from configuration. Categories are seeded by migration until UC-30 (M6).
- The ordered reviewer list is saved at check-in; versions stay Draft until M5 wires the review.
- Retiring (UC-08) is a reversible flag on the document; the library hides retired documents by default and M3 search must honour it.
- Azure SQL with EF Core migrations in Azure; SQLite for tests and local runs (no LocalDB or Docker on the workstation). A CI job runs the same tests against a SQL Server service container to catch provider differences.
- The API applies migrations at startup when a configuration flag is on; its identity gets a database user from a one-time script run by the Entra admin. Revisit before M8.
- Files go to Blob Storage through the API's managed identity in Azure, and to a local folder for local runs. Accepted formats: pdf, txt, md, csv, html, xml, json, odt, ods, odp, odg, up to 25 MB.
- UC-07 PDF conversion: plain text and Markdown are rendered with PDFsharp/MigraDoc (MIT), a PDF is linked as-is, and ODF records a "not supported yet" failure against the version. It runs in a background service in the API after publish, and on startup picks up published versions still missing a PDF (the API scales to zero). It moves to the worker once the worker can reach the database (M3). ODF through LibreOffice is left over.
- Every action writes an audit event in the same transaction as the change, including refused check-ins and opening or downloading a version.
- Permissions in the database use group keys (readers, contributors, reviewers, administrators, finance, hr), not Entra object IDs; configuration `Groups:<key>` maps each key to its group ID. The IDs are tenant-specific and stay out of the repo and the seed data.
- Without `Database:Provider` configured the API still starts (health answers, data endpoints fail), so dev keeps deploying until Azure SQL is wired.
- The owner of a document can always read it, even in a category whose groups they are not in (a contributor checking in to Finance would otherwise lose sight of their own document).
- Drafts are visible to contributors and administrators only; readers see published and archived versions. A document with no published version does not appear in a reader's library. This is the "version they have no access to" in UC-05 until M2 adds finer permissions.
- A document or version the caller may not read answers 404, the same as one that does not exist, so nothing is revealed. M2 decides the denied-access experience (UC-16).
- Checking out again while holding an out-of-date checkout moves it to the latest version; that is how a user starts again after a refused check-in.
- A restore needs no checkout. It creates the next minor draft referencing the old version's file (same immutable blob, no copy), so other open checkouts become out of date.
- Retiring is for administrators. A retired document leaves the library (shown with `?retired=true`), keeps its versions, PDF and audit trail readable, and refuses checkouts, check-ins, restores and publishing until it is reversed.
- Files are always served as downloads (`Content-Disposition: attachment`, `nosniff`) so an uploaded HTML file can never run on the API's origin; the web app must not render HTML, XML or JSON files inline either.
- UC-07 uses a small built-in PDF writer with the standard PDF fonts (Courier, Helvetica-Bold) instead of PDFsharp/MigraDoc (supersedes that part of the UC-07 line above). PDFsharp 6 on Linux needs font files supplied to it, and the container has none; the standard fonts need no embedding. Limits: Latin-1 only (other characters print as "?"), simple Markdown (headings, lists, code blocks, paragraphs). Each rendition gets a unique blob name, so a retried conversion never collides with a partial one.
- The API's managed identity has `db_datareader`, `db_datawriter` and `db_ddladmin` in its database (`scripts/dev/grant-api-database-access.sql`), so it can apply the EF migrations at startup. Revisit before M8, when migrations could move to a separate job with its own identity.
- M1 closed (2026-11-29) without the signed-in check of the screens on dev; the user chose to skip it. Automated tests and the dev deploy checks stand as evidence; the signed-in run and demo clip are left over in the M1 session log.

**M2 decisions (2026-12-01)**
- A document's permissions are the list of groups (group keys) that may read it. The owner and administrators can always read it. Editing stays role-based (Contributors); there are no per-document edit permissions. An empty list is allowed and means only the owner and administrators can read it.
- Only the owner or an administrator can change a document's groups (UC-15). Saving replaces the whole list; unknown group keys are refused. Anyone who cannot read the document gets the same 404 as for a missing one; a reader who is neither owner nor administrator gets 403.
- A permission change is saved together with its audit event (`document.permissions_changed`, groups before and after) and a row in an index outbox table in Azure SQL, in one transaction. M3's worker reads the outbox and updates the allowed groups on every chunk. Chosen over sending to Service Bus now: nothing consumes the queue before M3, and the outbox makes "no change without its event" testable.
- Denied access (UC-16): every document endpoint checks read access before anything else, so a caller who cannot read a document never sees a 403, a 409 or a validation message that would reveal it exists. The response is byte-for-byte the same as for an ID that does not exist. Each denied or not-found request writes an `access.denied` audit event: with the document ID when the document exists, and with the requested ID in the details when it does not (so probing shows up too).
- Group overage: a token for a user in too many groups carries no group list (`_claim_names` / `hasgroups`). Such a user is treated as in no groups (fail closed) and a warning is logged. Closes the overage item from the Entra sign-in decisions.
- Reading checkout (UC-17, UC-19) is its own table, `ReadingCheckout`, not a new kind of edit checkout: it pins the published version, has no expiry, blocks nobody, and carries the return time and optional feedback (up to 2,000 characters). One open reading checkout per user per document. It needs a published version and a document that is not retired; anyone who can read the document may take one. The reader sees their own; the owner and administrators see all of them with feedback. Audit actions `reading.checked_out` and `reading.returned`.
- A reading checkout stays open when its holder loses access; the holder then gets the 404 like any other denied caller, and the owner still sees it.
- A reader sees their reading checkout on Document detail and as a marker in the Library; there is no separate "my reading" page.
- A reader in a document's groups gets the same 404 for a document that has never been published, since they could not open any version of it (the library already hid it; the detail page showed its title). Owners, contributors in its groups and administrators still see it. A version a reader may not open (a draft) answers like a missing version and is audited as `access.denied` with reason `version_not_found`.
- UC-15 details: the groups a document can be shared with are readers, contributors, reviewers, finance and hr. Administrators are not assignable, since they always read everything. Saving the same list writes nothing (no audit event, no outbox row). A retired document's groups cannot be changed (409), like any other change to it. A removed group's row is deleted from `DocumentGroups`; the history lives in the audit event's before and after lists, so the no-permanent-deletion rule (which is about documents and versions) is kept.
- UC-17 and UC-19 details (2026-12-06): a second reading checkout while one is open is refused (409), not silently kept. Returning works on a retired document, since it closes the reader's own record and changes nothing about the document; taking one does not. Blank feedback is stored as none. The `reading.returned` audit event records only whether there was feedback, not its text, which stays on the checkout. The owner's and administrators' list shows open checkouts first, then returned ones, newest first; it includes returned ones so feedback stays visible.
- M2 closed (2026-12-06) without the signed-in check of the screens, locally or on dev; the user chose to skip it after the browser pane kept signing in the personal account. Automated tests and the dev deploy checks stand as evidence; the signed-in run is left over in the M2 session log.
- The Azure subscription was upgraded from Free Trial to pay-as-you-go on 2026-12-06, after the trial ended and dev stopped (the registry refused logins and deploys failed for M2 steps 2 to 4). The spending limit is off, so the budget alert from M0 is now the only guard on cost.

**M3 decisions (2026-12-06)**

- The entities and the EF database context move into a shared library used by both the API and the worker, so the worker reads and writes SQL through the same model and migrations. The API and worker images then build with the repository root as their context (CI change). Chosen over a hand-written read model in the worker, which would duplicate the schema.
- The `IndexOutbox` table is the record of index work for every change that affects the index: check-in, restore, publish, retire, unretire and permission change, each written in the same transaction as the change. After saving, the API sends a short message to the ingestion queue only to wake the worker; the worker then processes all pending rows, and also sweeps them on startup. A lost message delays the work but never loses it, and the worker can still scale to zero on queue length.
- Every version is indexed when it is checked in, not only published ones. Each chunk carries its version's status; readers get published versions only, while the owner, contributors in the document's groups and administrators also get drafts. This is what makes the status and version filters (UC-20) and upload-time failures (UC-28) possible. It costs index size, which the free-tier test measures.
- Embeddings: `text-embedding-3-small` reduced to 512 dimensions. In Central US it is offered as a Data Zone Standard deployment (US data zone: requests are processed within the US), not as a regional Standard one (Microsoft Learn region tables, checked 2026-12-06). Chunks are fixed-size with overlap to start; the M4 evaluation harness decides any change.
- The author is told of a failed ingestion in the app: the version shows Failed with its reason, the Library shows a "my failed uploads" notice, and an audit event is written. No email, which would need a mail service.
- M3 search (UC-20) is keyword search with filters. The embeddings are stored from the start so M4 can add vector and hybrid retrieval without re-indexing.
- Moving PDF conversion (UC-07) from the API to the worker is the last M3 step, as a Could; if time runs short it moves to a later milestone.
- Free-tier facts found before the capacity test (2026-12-06): Microsoft Learn says the Free tier has 50 MB of storage, one free service per subscription, and may be deleted after long inactivity. Its pages disagree on Entra sign-in: the role-based access article lists any tier "including free", while "Try Azure AI Search for free" says Free does not support managed identities for Entra authentication. A Microsoft Q&A answer reports vector index creation stalling on Free. Step 0 therefore tests two things on a real Free service: whether the worker's managed identity can write to an index with API keys off, and how much a 512-dimension vector index holds. Keys in Key Vault are not a fallback, since the rule is managed identity for service-to-service access; if Free fails either test, the choice is between Basic (about $74 a month, created only for sessions) and the Serverless tier (consumption-priced, billed since 2026-09-13), priced at that point.
- AI Search stays on the Free tier for dev (2026-12-07, closes the open question). Tested on a real Free service in Central US with `scripts/dev/search-capacity-test.ps1`:
  - Entra sign-in works with API keys off: Terraform created the service with local authentication disabled, and indexes were created and filled with an Entra token through the Search Service Contributor and Search Index Data Contributor roles. The worker's managed identity uses the same roles; its first real call in step 2 confirms it.
  - Vector fields work: a 512-dimension HNSW field created and filled without the stalling the Q&A answer described.
  - Capacity: 5,500 synthetic chunks (1,500 characters, 512-dimension vectors, with the vector copy not stored) took 25.0 MB of the 50 MB of storage, about 4.5 KB a chunk, and 34.7 MB of in-memory vector index. Free reports no vector quota, and no upload was refused, so storage is the limit: about 11,000 chunks. A demo library of about 100 documents with three versions of ten chunks each needs about 3,000.
  - Statistics lag uploads by about 45 seconds on Free.
  - Risks accepted: Free runs on shared hardware and may be deleted after long inactivity (the index is rebuilt from SQL and Blob by re-queuing every version), and only one Free service exists per subscription, so demo uses Basic (`search_sku`).
- The embedding deployment answered with 512 dimensions through an Entra token (2026-12-07).
- M3 step 1 details (2026-12-07): every version has an index status (Pending, Indexed, Failed) with a reason and a time; new versions start Pending. The outbox reasons are version_added (check-in, new version, restore), published, retired, unretired, permissions_changed and backfill; the reason is for tracing, since the worker always reconciles the whole document with SQL. The migration adds one backfill row per existing document, so everything checked in before M3 gets indexed. The API sends the wake-up from an EF save interceptor only after the save commits, one message per document, and logs a failed send instead of failing the request, since the row is already saved. The shared library is `src/shared/DocIntel.Data` (namespace `DocIntel.Data`); a CI job builds the API and worker images on every pull request now that they build from the repository root.
- Smart App Control on the workstation blocks the new `DocIntel.Data.dll` for the test runner and for the EF tool (2026-12-07), so the .NET tests run in CI and the IngestionStatus migration was written by hand (migration, designer and snapshot). The SQL Server CI job applies it, which checks it. The protection stays on.
- M3 step 2, the worker pipeline (2026-12-11):
  - PDF text comes from PdfPig (Apache-2.0), the NuGet package `PdfPig` published by the UglyToad project. The similarly named `UglyToad.PdfPig` package, which `dotnet add` offered first, is not the project's (two odd versions, last in 2024) and is not used. ODF text comes from `content.xml` (paragraphs and headings); HTML loses scripts, styles and tags; JSON and XML must parse. XML is read with DTDs prohibited and no resolver, since uploads are untrusted.
  - Chunks are about 1,500 characters with 200 of overlap, broken at a paragraph, sentence or word near the limit.
  - Each chunk's allowed groups are the document's group keys plus `user:{ownerOid}`, so the owner always finds their document; administrators are not listed, since the API lets them see everything. The index field names live in the shared library (`ChunkFields`) so the API queries the same names.
  - Re-indexing a version uploads its new chunks, then removes any of its old chunks no longer present. That is not a deletion of content: the index is a copy rebuilt from SQL and Blob.
  - Indexing a version writes a `version.indexed` audit event with the system as actor.
  - A document whose indexing fails keeps its outbox rows pending with the attempt count and the error, and the other documents carry on. After five attempts a row is left for UC-28's failure handling (step 3) instead of being retried on every wake-up.
  - The worker logs a failed startup sweep or index creation instead of stopping, so a missing role or database user does not crash-loop the container. Locally, without Service Bus, it sweeps every 30 seconds.
  - Chunk metadata is read when a version is indexed. Updating the chunks of versions already indexed (a permission change, a publish archiving the previous version, retire) is step 4.
- M3 step 3, failures (UC-28) (2026-12-12):
  - Two kinds of failure. A file the worker cannot read (damaged, empty, scanned, binary, unknown type) fails its version at once with a plain-language reason, since retrying cannot help; the document's other versions and other documents carry on. Anything else (embedding service, index, Blob or database) is treated as passing and retried.
  - Passing failures: the document's outbox rows record each attempt and the technical error. After five attempts the versions still waiting are marked Failed with a general reason ("could not be indexed after several attempts"), and the rows are parked: they stay unprocessed in the outbox as the record, and are not retried again. The technical error stays in the row and the log, not in what the author sees.
  - Retrying with Service Bus: a run that leaves documents to retry waits (30 s, 60 s, 90 s, then 2 minutes) and abandons its message, so the scaled-to-zero worker comes back without a new upload. The queue's max delivery count (5) then moves the message to the dead-letter queue, as UC-28 asks; a run that fails outright (database down) and a malformed message end there the same way. The outbox's five-attempt limit is what stops a document being retried for ever; the dead-letter queue holds the message.
  - One run spends at most one attempt on a failing document (it is skipped for the rest of the run).
  - Both failures write a `version.index_failed` audit event with the system as actor, marked permanent or not.
  - Retry: `POST /api/documents/{id}/versions/{versionId}/retry-indexing`, for contributors (as for a check-in) on a document that is not retired, and only for a Failed version (409 otherwise). It sets the version back to Pending, writes a `retry` outbox row and a `version.index_retried` audit event with the earlier reason, and wakes the worker. Replacing is an ordinary new check-in.
  - The author's notice (in-app, as decided): `GET /api/documents/failed-uploads` lists the caller's own check-ins that failed and are still the latest version of a document they can read that is not retired, so a retry or a newer check-in clears it. Versions in the history and the library summary carry their index status; the UI is step 6.
  - `IndexedAt` means when indexing last finished, either way, so it is also the failure time.
- M3 step 4, permission and lifecycle changes reach the index (UC-15 index check) (2026-12-14):
  - Whenever the worker handles a document's outbox rows, it also rewrites the SQL copy on every chunk of the document's versions indexed earlier: allowed groups, status, retired, category, title, owner, version number. It does this whatever the rows' reasons, from SQL as it is now, so a missed or reordered row can't leave the index stale. Text and vectors are untouched, so a permission change needs no embedding call and doesn't depend on Azure OpenAI being up.
  - **The vector copy is now stored** (reverses step 2's `stored: false`). Microsoft's documentation says a partial merge on a document whose vector field isn't stored drops the vector silently. Re-embedding every version on each change was the other option; storing costs space instead. Measured on the dev Free service with `scripts/dev/search-capacity-test.ps1`: about 8.2 KB a chunk (4.5 KB before), so Free holds about 6,400 chunks, against the demo's ~3,000 (and the demo runs on Basic). `stored` can only be set when an index is created, so the dev `chunks` index (empty) is deleted once after this deploys and the worker recreates it.
  - Each refresh writes one `document.index_refreshed` system audit event per document, with the versions, their status and chunk counts, the allowed groups and the retired flag.
  - A bug from step 2 fixed: `SearchFilter.Create` quotes every interpolated value, including the field-name constant, so the lookup of a version's existing chunks matched nothing. The filter is now a plain string (a GUID needs no escaping), with a test.
  - The evidence for UC-15's index check is a worker test that runs permission changes, publishes, retires and unretires across several documents and checks every chunk against SQL afterwards. It uses the stand-in index; the dev check with the real service is step 7.
- M3 step 5, search (UC-20) (2026-12-14):
  - `GET /api/search?q=&category=&status=&version=`, signed-in users. One result per document: its best-matching chunk, with that version's number and state, and a snippet.
  - Two checks in order. The index filter: never retired; the caller's group keys or `user:{oid}` in `allowedGroups` (administrators unfiltered); only the states the caller may see. Then the SQL re-check of every hit, as SQL is now: the document exists, isn't retired, and the caller may read it (the same rule as the document endpoints); the version belongs to it, is visible to the caller, and is in a requested state and number. Title, number and state in the results come from SQL, not the index copy.
  - The result count is the number of results after the re-check, so it can't reveal a restricted document (UC-20). Hits the re-check drops are logged as a warning and counted in the audit event; they show the index lagging SQL.
  - States: by default Published, plus Draft for contributors and administrators (drafts hidden from readers, ready for UC-26). Archived only when asked for. A reader asking for drafts gets an empty result, without the index being queried, rather than an error.
  - Snippets are returned as text parts with a match flag, not HTML, so nothing from a document is ever rendered as markup.
  - Every search writes a `search.performed` audit event with the query text, filters, result count, the documents returned, the index hits and how many the re-check dropped. Query text is kept because it's part of what the caller did; the audit log is not shown to other users.
  - Without `Search:Endpoint` (a local run without Azure) the endpoint answers 503. Search text is limited to 200 characters; the version filter must look like `1.0`.
  - The tests use a stand-in index built from SQL the way the worker builds the real one. The rule for allowed groups now lives in the shared library (`ChunkFields.AllowedGroupsFor`), used by the worker and by the tests.
- M3 step 6, library search and failure notices in the web app (2026-12-14):
  - The search sits above the library: words, category, state and version. The search is kept in the address (`?q=&category=&status=&version=`), so it can be reloaded, shared and reached with Back; clearing it returns to the document list.
  - Readers aren't offered a "drafts only" state (the API would return nothing anyway); contributors and administrators are.
  - Results show the title, category, version and state, and the snippet with the matched words marked. Snippet parts are rendered as React text, never as HTML, so markup in a document is shown, not run (tested with a `<script>` in a snippet).
  - The count shown is the API's (after the SQL re-check), with the note that only documents the user may read are searched. A 503 says search is not available.
  - UC-28 in the UI: a notice at the top of the library lists the user's own uploads that could not be made searchable, with the reason, a link and Retry. The library marks a document whose latest version failed ("Not searchable") or is still pending ("Indexing"). The document's versions show "Being made searchable" or "Not searchable: reason" with Retry for contributors, and the list looks again every 5 seconds while a version is pending.

## Open

| Question | Needed by | Notes |
|---|---|---|
| UC-46 details: who approves, does the copy expire, can the recipient be outside the system | M7 | Assumed: owner or designated approver, no stated expiry, undecided |
| Restart point of a send-back when several reviewers have already approved | M5 | Current answer: continue at the reviewer who sent it back |

## Changelog

- 2026-11-11: log created from the plan doc and the scenario decisions.
- 2026-11-17: moved into the repo under `docs/build/`; the repo is now the working copy. The Doc Mgt Project pages are a read-only mirror.
- 2026-11-17: M0 decisions logged (queue, public repo, Functions, Docker, AI Search test timing) with a cost estimate. Personal positioning notes removed from this log and the other docs before the repo went public; the queue, public repo and free-tier questions closed; two new open questions added.
- 2026-11-22: Terraform layout decisions logged; Container Registry tier added as an open question.
- 2026-11-22: Container Registry tier settled as Basic; open question closed.
- 2026-11-22: region changed to Central US after SQL provisioning was refused in East US 2; bootstrap and dev applied.
- 2026-11-24: Entra sign-in decisions logged (`infra/identity`, shared app registrations, groups in tokens, test users).
- 2026-11-27: CI/CD decisions logged (one workflow, OIDC deploy identity per environment, manual Terraform).
- 2026-11-27: OIDC subject switched to GitHub's immutable form after the first deploy's sign-in was refused.
- 2026-11-28: M0 closed; reviewed for completeness against the M0 session log. No new decisions.
- 2026-11-27: M1 decisions logged; the edit lock question closed in favour of optimistic concurrency, and UC-02, UC-03, UC-04 and UC-29 rewritten to match.
- 2026-11-28: M1 decisions made while building steps 1 to 5 (group keys, owner and draft visibility, 404 for no access, restore, retire, downloads only, built-in PDF writer).
- 2026-11-29: M1 closed; API database roles and the skipped dev check logged.
- 2026-12-01: M2 decisions logged (who sets permissions, index outbox, denied access, group overage, reading checkout).
- 2026-12-06: M2 closed; the skipped dev check and the pay-as-you-go upgrade logged; the Free Trial question closed.
- 2026-12-06: M3 decisions logged (shared data library, outbox for all index work, every version indexed, embeddings, in-app failure notice, keyword search first) with the free-tier facts found before the capacity test.
- 2026-12-07: AI Search free-tier test run in dev; Free holds about 11,000 chunks and accepts Entra sign-in. Open question closed.
- 2026-12-07: M3 step 1 decisions logged (index status, outbox reasons and backfill, wake-up after commit, migration written by hand).
- 2026-12-11: M3 step 2 decisions logged (PdfPig, chunk size, allowed groups with the owner, stale chunks, worker failures).
- 2026-12-12: M3 step 3 decisions logged (two kinds of failure, five attempts then parked, dead-letter after five deliveries, retry endpoint, failed uploads).
- 2026-12-14: M3 step 4 decisions logged (metadata refresh on every pass, stored vector copy, refresh audit event, filter fix).
- 2026-12-14: M3 step 5 decisions logged (search endpoint, index filter then SQL re-check, count after re-check, default states, text snippets, search audit).
- 2026-12-14: M3 step 6 decisions logged (search in the address, no drafts filter for readers, text snippets, failure notice and Retry).
