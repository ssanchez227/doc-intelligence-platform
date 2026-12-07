# M2 session log: Access and reading

Date range: 2026-12-01 to 2026-12-06
Branch / PR: one branch and PR per step: #69 (step 0, decisions, re-index diagram, lock wording), #70 (step 1, UC-16), #71 (step 2, UC-15), #72 (step 3, UC-17 and UC-19 API), #73 (step 4, screens), and this closing PR
Tag: `m2`, set once this closing PR is merged
Demo clip: none yet (the signed-in check on dev was skipped, see "Left over")

## What was built

- **UC-15 Set who can see a document.** A document's permissions are the list of groups that may read it, stored in Azure SQL (`DocumentGroups`). The owner and administrators can always read it.
  - `GET` and `PUT /api/documents/{id}/permissions`. Only the owner or an administrator can change the list. Saving replaces the whole list, and unknown groups are refused.
  - Each change is saved in one transaction with its `document.permissions_changed` audit event (groups before and after) and an `IndexOutbox` row for M3. Saving the same list writes nothing.
  - On a retired document the groups can't be changed.
- **UC-16 Open a document without access.** Every document endpoint checks read access first. A caller who can't read a document gets the same 404, byte for byte, as for an ID that doesn't exist, never a 403, 409 or validation message that would reveal it.
  - Every denied or not-found request writes an `access.denied` audit event, so probing shows up too.
  - A reader in the groups gets the same 404 for a document that was never published, and for a draft version.
  - A token with a groups overage is treated as in no groups (fail closed).
- **UC-17 Check out a document for reading.** A `ReadingCheckout` row pins the published version. It never expires, blocks nobody, and allows one open checkout per reader per document. It needs a published version and a document that isn't retired. A newer publish leaves the pinned version unchanged.
- **UC-19 Return a document, with optional feedback.** Returning closes the checkout and stores up to 2,000 characters of feedback. The owner and administrators see every checkout with its feedback; a reader sees only their own. Returning works on a retired document.
- **Screens.**
  - **Document detail:** a Permissions tab with group checkboxes (Administrators always checked), Save and Cancel for the owner or an administrator. Check out for reading, a return panel with feedback and a character counter, and a reading checkouts list.
  - **Library:** a "Reading" marker on documents you have checked out for reading.
- **Re-index diagram.** The permission-change and re-index diagram was added to the plan doc in step 0.

## What changed from the brief

- **UC-18 dropped** before the milestone started: reading checkouts don't expire.
- **The permission-change event is an outbox table, not a Service Bus message.** Nothing consumes the queue before M3, and the outbox makes "no change without its event" testable. M3's worker reads it.
- **Reading checkout is its own table**, not a new kind of edit checkout. The edit checkout's unique index allows only one open checkout per user per document of any kind.

## Decisions made

All in `docs/build/decision-log.md`, under "M2 decisions (2026-12-01)" and the build-time entries:
- what a document's permissions are, and who can change them;
- the index outbox instead of Service Bus;
- denied access answers like a missing document, and is audited;
- group overage fails closed;
- reading checkout as its own table, open when its holder loses access, shown on detail and as a Library marker;
- never-published documents and drafts answer a reader like missing ones;
- UC-15 details (assignable groups, same list writes nothing, retired documents);
- UC-17 and UC-19 details (second checkout refused, return on retired, blank feedback, audit without the text, list order);
- the closing entries: "Dev check skipped at M2 close" and the subscription upgraded to pay-as-you-go.

## Tests and evidence

- **Automated:** 136 API tests (74 at M1 close), 5 worker tests and 27 web tests (20 at M1 close). CI runs the API tests on SQLite and again on SQL Server, so the `ReadingCheckout` migration and its filtered unique index were applied on SQL Server too.
- **UC-15** (`PermissionsTests`):
  - granting one group shows the document to its members and hides it from another group;
  - the rule is stored in SQL with its audit event and an outbox row; each change adds its own outbox row, and saving the same list adds none;
  - an empty list leaves only the owner and administrators;
  - negative cases: a reader who isn't the owner or an administrator is refused, unknown groups are refused and nothing changes, and a retired document keeps its groups.
- **UC-16** (`DeniedAccessTests`), the leak tests:
  - an outsider, and a reader outside the document's groups, get a response identical to the one for a missing document, so not even the title is revealed. This is checked on every document endpoint, including the reading ones, and no row is created;
  - the library never lists an unreadable document;
  - denied and missing requests are both audited;
  - a never-published document and a draft version answer a reader like missing ones;
  - only a caller who can read the document learns that retiring needs an administrator;
  - overage tokens give no groups.
- **UC-17 and UC-19** (`ReadingCheckoutTests`, 12 tests):
  - a checkout shows on detail and in the library, blocks no one, and stays pinned at 1.0 after 2.0 is published;
  - one open checkout per reader, and taking one again after returning works;
  - return with feedback, which the owner sees; the audit event has no text; blank feedback is stored as none;
  - negative cases: no published version, a retired document, returning with nothing open, and feedback over 2,000 characters are all refused;
  - visibility: owner and administrators see all, others see their own; a reader who loses access gets 404, and the owner still sees the open checkout.
- **Screens:** 7 new page tests (3 for permissions, 4 for reading, including the Library marker).
- **Audit events:** `access.denied`, `document.permissions_changed`, `reading.checked_out` and `reading.returned` are asserted in the scenario tests.
- **Deploy:** run 47731552830 (#73) passed every job after a re-run. Dev revision `ca-dip-dev-api--0000021` answers `/health` 200 and 401 on data endpoints without a token, and the web app loads.
- **Not verified:** the screens signed in, locally or on dev. The user chose to skip it (see "Left over").

Problems found on the way, all fixed:
- **Dev deploys failed for steps 2, 3 and 4.** The Free Trial subscription had gone into the Warned state, so the registry refused every login and the dev apps stopped answering. The user upgraded the subscription to pay-as-you-go on 2026-12-06. The first re-run then hit the subscription while it was still read-only; the second passed.
- **Local API answered 500 ("no such table: ReadingCheckouts").** The local SQLite file is created from the model only when it doesn't exist. The old file was moved aside, and CLAUDE.md now says to do that after a model change.

## Left over

- **Signed-in check of the M1 and M2 screens on dev, and the demo clip.** The test users each cover a part:
  - `docintel.contributor`: upload a Finance document, check out and check in;
  - `docintel.admin`: dev publish and the Permissions tab;
  - `docintel.reader` (Finance): check out for reading, the Library marker, return with feedback;
  - the contributor again, as owner: the feedback in the reading list.

  The browser pane keeps signing in the personal Microsoft account, which has no app groups; choose "Use another account" and type the full test user name (`docintel.<user>@samuelbsanchezgmail.onmicrosoft.com`). Owner: the user (sign-in), then a session.
- **The UC-15 search index check.** M3 consumes the outbox and adds the test that the index follows a permission change.
- **The `m2` tag**, after this PR is merged. Owner: a session.
- **From M1, still open:** the live plan doc's checkout diagram and issues UC-02, UC-03, UC-04 and UC-29 still describe the edit lock, and ODF to PDF via LibreOffice.
- **From M0, still open:** the budget alert test and required status checks. Now that the subscription is pay-as-you-go, the budget alert matters more.

## Needed by the next milestone

M3 (ingestion and search) builds on:
- **The index outbox:** `IndexOutbox` rows (`DocumentId`, `Reason = permissions_changed`, `ProcessedAt`, `Attempts`, `LastError`), written in the same transaction as the change. The worker reads pending rows oldest first (index on `ProcessedAt, Id`), applies the document's current groups to every chunk, and marks the row processed. Rows are never deleted.
- **Permissions:** `DocumentGroups` holds group keys (readers, contributors, reviewers, finance, hr); the owner and administrators always read. `CurrentUser` turns token groups into keys, failing closed on overage. Each chunk needs the allowed groups plus the owner, and SQL re-checks before any text reaches the model.
- **Denied access:** search and Q&A must leak nothing the same way: no titles, snippets or counts for documents the caller can't read, and `access.denied` where a request names one.
- **Retired and unpublished documents:** hidden from readers, so search should only index published versions of documents that aren't retired.
