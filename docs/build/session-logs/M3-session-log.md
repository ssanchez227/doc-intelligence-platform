# M3 session log: Ingestion and search
Date range: 2026-12-06 to
Branch / PR: one branch and PR per step, as in M2: #75 (step 0, decisions and infrastructure), #76 (step 1, shared data library and index outbox), #77 (step 2, worker pipeline; it also carries the free-tier result commit, which missed #75's merge), #78 (step 3, failures), #79 (step 4, permission and lifecycle changes reach the index), #80 (step 5, search API), #81 (step 6, library search UI)
Tag: `m3`, set once the closing PR is merged
Demo clip: none yet

**Goal:** an uploaded document becomes searchable, and search only returns what the reader may see.

## What was built
(scenarios completed, by UC ID)

Planned, from the brief:

| ID | Scenario | Priority | Status |
|---|---|---|---|
| UC-20 | Search by keyword and metadata | Must | API with leak tests (step 5) and library search UI (step 6); dev check in step 7 |
| UC-28 | Handle a file that cannot be processed | Should | Worker and API (step 3), notice and Retry in the UI (step 6); dev check in step 7 |
| UC-15 (index check) | Permission changes reach the search index, verified by a test | Must | Done in the worker with a test (step 4); dev check in step 7 |

- **Pipeline:** the upload API stores the file and queues a job; the worker extracts text, splits chunks, creates embeddings and writes each chunk to AI Search with its allowed groups.
- **Failures (UC-28):** a failure marks the version failed with a reason, notifies the author, allows retry or replace, and never blocks other uploads.
- **Search (UC-20):** filters on allowed groups in the index, then SQL re-verifies. Filters work for category, status and version. Drafts are excluded for general readers (prepares UC-26 in M4).
- **Re-index (UC-15):** a permission change triggers a re-index of that document's chunks.

## What changed from the brief
(deviations and why)

- **Every version is indexed, not only published ones**, so status and version filters and upload-time failures work; readers still see published versions only.
- **The IngestionStatus migration was written by hand**, because Smart App Control blocks the EF tool from loading the new shared library. The SQL Server CI job applies it.

## Decisions made
(also added to the decision log)

Plan approved 2026-12-06. Logged under "M3 decisions (2026-12-06)" in the decision log:
- entities and database context in a shared library for the API and worker;
- the index outbox records all index work, and a Service Bus message only wakes the worker;
- every version is indexed at check-in, and chunks carry their status, so readers get published versions only;
- `text-embedding-3-small` at 512 dimensions, a Data Zone Standard deployment in Central US (not offered there as regional Standard);
- in-app failure notice, no email; keyword search in M3, with the embeddings stored for M4;
- PDF conversion to the worker as a Could;
- free-tier facts before the test: 50 MB, and Microsoft's pages disagree on whether Free accepts Entra sign-in. Step 0 tests both on a real Free service.

- Free-tier result (2026-12-07): AI Search stays on Free for dev. It accepts Entra sign-in with keys off and holds about 11,000 chunks (storage is the limit). Open question closed.

## Tests and evidence
(what proves each scenario works, including the negative cases)

Step 0: `terraform validate` passes for dev and demo; the dev plan adds AI Search (Free), Azure OpenAI with the embedding deployment and seven role assignments, and changes the API and worker settings (10 to add, 2 to change, 0 to destroy). Applied to dev 2026-12-07 (10 added, 2 changed). Capacity test:
- 5,500 synthetic chunks used 25.0 MB of the 50 MB of storage (about 4.5 KB a chunk) and 34.7 MB of in-memory vector index;
- no vector quota is reported and no upload was refused;
- the embedding deployment returned 512 dimensions through an Entra token.
The test indexes were deleted afterwards.

Step 1 (CI; Smart App Control blocks the test DLLs on the workstation):
- `IndexOutboxTests`: a new document queues its first version as Pending and wakes the worker. Check-in, publish, restore, permission change, retire and unretire each add their own row. Checkout, cancel, opening a version and saving the same groups add none. A refused check-in queues nothing and wakes nobody.
- `IndexWakeUpFailureTests`: when the queue can't be reached, the change is still saved and its row stays pending.
- The worker reads the new wake-up message and rejects bad ones. The API and worker images build from the repository root on every pull request.
- CI caught a new document's outbox row taking an earlier time than its audit event; fixed before merge.

Step 2 (CI: 31 worker tests, 141 API tests):
- `TextExtractorTests`: every accepted format, and the failures UC-28 needs (damaged PDF, PDF with no text, ODF that isn't a zip, binary `.txt`, empty file, unknown type, invalid JSON); an XML entity bomb is refused.
- `ChunkerTests`: size, overlap, nothing lost, paragraph breaks, no split words.
- `OutboxProcessorTests`: a pending version becomes chunks with the document's groups plus its owner, status, category and a vector each. The version becomes Indexed with a `version.indexed` audit event and the row is processed. Only Pending versions are indexed. One failing document leaves its rows pending with the error and doesn't stop another. A row that failed five times is left alone.
- On dev (2026-12-12): PR #77 deployed, and the worker's managed identity created the `chunks` index. Its first startup sweep failed with "Login failed" because `sqldb-dip-dev` had no `id-dip-dev-worker` user; the worker logged it and kept running, as designed. The grant script was then run against `sqldb-dip-dev` (user created, db_datareader and db_datawriter). Dev holds no documents yet (only the four seeded categories), so the index is empty; a real upload reaching the index is still to be shown (step 7, needs a signed-in user).

Step 3 (CI):
- `OutboxProcessorTests`: an unreadable file marks its version Failed with the reason and a permanent `version.index_failed` event, and its row is done, while another document indexes. An unreadable version doesn't stop the document's next version. A service failure leaves the document Pending with the error on its row for another try, and the next pass indexes it once the service is back. After the fifth failure the version is Failed with the general reason (the technical error kept out of it) and the row is parked. A run skips a document that already failed in it. The redelivery wait grows and stays within the message lock.
- `IndexingFailureTests` (API): the history and library show the failed status and reason. Retry sets Pending, adds a `retry` row, wakes the worker and is audited with the earlier reason. Retry is refused for a version that hasn't failed (409), for a reader (403), on a retired document (409), and answers 404 to an outsider and for an unknown version. Failed uploads list only the caller's own, and drop out after a retry, a newer check-in or retirement.

Step 4 (CI):
- `IndexMatchesSqlTests` (worker): after each change, every chunk is checked against SQL (groups plus owner, status, retired, category, title, owner, version number; chunks only for indexed versions). A permission change reaches every chunk of every indexed version without new embeddings, and is audited. Groups removed come off and groups added go on, down to owner only. Publishing archives the previous published version's chunks. Retire and unretire reach the chunks. A mixed run of changes across three documents (one with a failed file) leaves the index matching SQL. A change made while the index is down reaches it on the next try. The version filter names the field bare.
- Capacity with the stored vector copy, on the dev Free service (2026-12-14): 2,000 synthetic chunks used 15.6 MB of storage and 12.0 MB of vector index, about 8.2 KB a chunk, so about 6,400 fit. The test index was deleted.
- On dev after #79 (2026-12-14): the empty `chunks` index (old layout) was deleted, and the worker recreated it within about 30 seconds of a restart, with the vector copy stored, hidden, 512 dimensions. The worker's startup sweep ran its database query without the earlier login error, so its database user works.

Step 5 (CI):
- `SearchTests` (API, with a stand-in index filled from SQL as the worker fills it). Six documents across Finance, HR and General: published, draft only, retired, and published with a newer draft. Each caller finds exactly what they may see: a finance member only the finance document, an HR member only the HR one, a reader the two published General documents, a second contributor those plus the draft, an administrator and the owner everything but the retired one, an outsider nothing with a count of 0. The count always equals the results.
- Readers never get a draft: the index filter asks only for Published, and asking for drafts returns nothing without querying the index. One result per document even when several versions match.
- The index lagging SQL: a permission removed, a document retired, a version no longer published, each hidden before the index catches up, with the dropped hit counted in the audit event.
- An index that ignores the filter: the SQL re-check alone still returns exactly the right documents.
- Filters: category; status Archived and version numbers (1.0 Archived, 2.0 Published, 1.1 Draft for a contributor); bad status or version refused (400); text over 200 characters refused. Results carry SQL values and a snippet marking the match; every search is audited; no sign-in gives 401; no search service gives 503.

Step 6 (Vitest, run locally and in CI: 35 web tests; lint and build pass):
- `search.test.tsx`: the form sends the words and every filter in the address; results link to the document with the version and state, and the match is marked; a `<script>` in a snippet is shown as text, not run. Readers get no drafts filter, contributors do. No results says so, and clearing the search brings back the library and empties the form. A 503 says search is not available; an API refusal of a bad filter is shown.
- UC-28: the notice lists the author's failed upload with its reason and link, and Retry calls the endpoint and clears it. The library marks a document whose latest version is not searchable. On the document page the reason shows against the version, and Retry queues it again ("Being made searchable").
- Not seen in a browser yet: the pages need an Entra sign-in, so the look is checked with a signed-in user on dev in step 7.

To be shown, from the done checklist:
- [ ] A document uploaded in dev appears in search without a manual step
- [ ] A reader never sees a result outside their groups; a test proves it with several groups
- [ ] After a permission change the index matches SQL, tested
- [ ] A corrupt file ends in a failed state with a reason and a retry path
- [ ] Index and worker costs are measured and recorded
- [ ] Session log written and the index updated

## Left over
(unfinished work, bugs, follow-ups, with owners)

Carried in from M2:
- Signed-in check of the M1 and M2 screens on dev, and the demo clip. Owner: the user (sign-in), then a session.
- The `m2` tag. Owner: a session.
- From M1: the live plan doc's checkout diagram and issues UC-02, UC-03, UC-04 and UC-29 still describe the edit lock; ODF to PDF via LibreOffice.
- From M0: the budget alert test and required status checks (the subscription is now pay-as-you-go, so the budget alert is the only cost guard).

## Needed by the next milestone

M4 (questions and citations) will need from M3 (to be confirmed at close):
- An AI Search index of chunks with embeddings and allowed groups, kept in step with SQL.
- Security-trimmed retrieval: index filter on allowed groups, then the SQL re-check before any text reaches the model.
- Drafts excluded for general readers, ready for UC-26.

Design references: ingestion pipeline diagram, the permission-change and re-index diagram from M2, data model (Chunk); wireframe Library with search.
