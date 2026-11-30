# M1 session log: Content lifecycle

Date range: 2026-11-27 to 2026-11-29
Branch / PR: one branch and PR per step: #58 (step 0, decisions), #59 and #60 (step 1, data layer, plus a test cleanup fix), #61 (decision log), #62 (step 2), #64 (step 3), #65 (step 4), #66 (step 5), #63 (step 7, dev on Azure SQL and Blob, merged before step 3), #67 (step 6, screens), and this closing PR
Tag: `m1`, set once this closing PR is merged
Demo clip: none yet (the signed-in check on dev was skipped, see "Left over")

## What was built

- **UC-01 Check in a new document.** Upload with title, category, description and reviewers in order. It's saved as draft 0.1 with the category's default groups. Only non-proprietary formats up to 25 MB are accepted. The file goes to Blob Storage, which never overwrites.
- **UC-02 Check out a document to edit.** A checkout records its owner, the time and the version it started from, and never blocks anyone. Readers keep seeing the published version.
- **UC-03 Check in a new version.** A check-in creates the next minor draft and closes the checkout. A check-in based on an out-of-date version is refused, and the message says who checked in since. Checking out again restarts from the latest version. Of two simultaneous check-ins, only one succeeds.
- **UC-04 Cancel a checkout.** It closes your own checkout, creates no version, and is audited.
- **UC-05 Version history.** The history lists number, author, date and status for every version the caller may open. An older version can be opened, which is audited, as a download with nosniff. Anything the caller may not open reveals nothing.
- **UC-06 Restore an older version.** A restore creates a new draft with the old content and reuses the old blob. No checkout is needed, and nothing earlier changes. An open checkout from before the restore becomes out of date.
- **UC-07 PDF of a published version.** Text, Markdown and CSV files are converted by a built-in PDF writer in a background service, and a published PDF is linked as it is. The PDF is linked to that exact version. A failure is recorded and the version stays published; ODF records "not supported". Pending conversions are picked up again at startup.
- **UC-08 Retire a document.** Administrators only, and reversible. A retired document is hidden from the library unless asked for, and can't be changed or published. Its versions and audit trail stay readable.
- **Publish (stand-in until M5).** `Publish` is a domain method: the next major points at the draft's blob, and the previous published version becomes Archived. It's reachable through a dev-only, Administrators-only endpoint behind `Features:DevPublish`.
- **Screens.** React Library, Document detail (history, checkout, check-in, cancel, restore, PDF, retire, dev publish) and Upload, using TanStack Query and react-router, with an nginx SPA fallback.
- **Dev.** The API on Azure SQL (Entra-only, managed identity, migrations applied at startup) and Blob Storage. Group IDs come from Terraform.

## What changed from the brief

- **Optimistic concurrency instead of an exclusive edit lock** (decided 2026-11-27, the user's choice). UC-02, UC-03, UC-04 and UC-29 were rewritten to match in `docs/acceptance-criteria.md` and `docs/plan.md`.
- **Publishing is a domain method plus a dev-only endpoint** until the review workflow in M5. A checked-in version otherwise stays a draft, as the brief says.
- **PDF covers text, Markdown, CSV and PDF only.** ODF records a "not supported" failure; LibreOffice conversion is left over. A built-in writer replaced PDFsharp (standard fonts, Latin-1).
- **Step 7 (dev on Azure SQL) was merged before steps 3 to 6**, so every later step deployed to a real database.

## Decisions made

All in `docs/build/decision-log.md`, under "M1 decisions (2026-11-27)" and the build-time M1 entries:
- group keys mapped from token group IDs;
- the API starts without a database configured;
- an owner can always read their own document;
- drafts are visible to contributors and administrators only;
- 404 for no access;
- checking out again restarts from the latest version;
- restore needs no checkout and reuses the blob;
- retire semantics;
- downloads only, with nosniff;
- the built-in PDF writer;
- `db_ddladmin` for the API identity (revisit before M8);
- the closing entry: "Dev check skipped at M1 close".

## Tests and evidence

- **Automated:** 74 API tests and 20 web tests. CI runs the API tests on SQLite and again on SQL Server, a service container in the "API tests on SQL Server" job.
  - Scenario tests are named by UC ID in `CheckInOutTests`, `HistoryAndPublishTests`, `RestoreAndRetireTests` and `PdfTests`.
  - Negative cases covered:
    - a reader can't check in, check out, restore or retire;
    - an outsider can't see that a document exists;
    - unknown formats are refused;
    - a second user's out-of-date check-in is refused and told who checked in since;
    - simultaneous check-ins create only one version;
    - cancelling only affects your own checkout;
    - a retired document can't be changed;
    - versions of another document can't be opened.
- **Version numbers:** `VersionNumberTests` (0.1 to start, next minor after the highest, next major on publish), plus the publish tests: the next major, the previous published version Archived, and only the latest draft can be published.
- **Restore never rewrites history:** `UC06_restoring_1_0_at_3_0_creates_draft_3_1_with_its_content_and_changes_nothing_else` checks that every earlier version row and blob is unchanged.
- **Audit events:** every service action writes its event in the same SaveChanges as the change (`Audit_events_are_saved_with_the_change`). The scenario tests assert the events:
  - check-in, checkout taken, checkout cancelled, check-in refused;
  - version opened, version published, restore;
  - document retired and unretired.
- **Deploy:** run 46336788603 (#67) passed every job, including the SQL Server tests and the deploy to dev. Dev revision `ca-dip-dev-api--0000013` applied the Initial migration through its managed identity, answers `/health` 200, and answers 401 on data endpoints without a token.
- **Not verified:** the screens signed in on dev. The user chose to skip it (see "Left over").

Bugs found on the way, all fixed:
- **Owner couldn't read their own document:** the owner of a Finance document couldn't read it, so an owner-read rule was added.
- **Wrong status for a retired document:** it answered 403 instead of 409, so retirement is now checked before edit rights.
- **SQL Server test cleanup:** it threw ObjectDisposedException, so the database is now dropped with its own DbContext. #59 had merged before the fix, so it landed as #60.
- **Dev settings missing:** after the first manual apply, the API settings weren't on dev. The activity log showed no write, and the apply was run again.

## Left over

- **Signed-in check of the screens on dev, and the demo clip.** Check in, check out, refused out-of-date check-in (two tabs as `docintel.contributor`), restore, dev publish, PDF, then reader and admin views and retire. Sign-in needs the full name, `docintel.contributor@samuelbsanchezgmail.onmicrosoft.com`. Then tick the screens item in the M1 brief. Owner: the user (sign-in), then a session.
- **Live plan doc and GitHub issues.** The checkout diagram in the live plan doc, and issues UC-02, UC-03, UC-04 and UC-29, still describe the edit lock. Owner: a session (issues), the user or a planning chat (plan doc).
- **ODF to PDF via LibreOffice.** Owner: M7 or M8.
- **The `m1` tag**, after this PR is merged. Owner: a session.
- **From M0, still open:** the budget alert test, the Free Trial end date, and required status checks.

## Needed by the next milestone

M2 (access and reading) builds on:
- **Permissions:** `DocumentGroup` rows (copied from the category's default groups at check-in) and the group keys in `Auth/CurrentUser.cs`. Access checks live in `DocumentService` (owner read, drafts for contributors and administrators, 404 for no access). UC-15 replaces the category default with per-document editing, and writes the permission-change event that M3 verifies.
- **Denied access (UC-16):** already answers 404 with nothing leaked. M2 adds recording the attempt.
- **Reading checkout (UC-17, UC-19):** a separate concept from the edit checkout. The `Checkout` entity has `CloseReason`, and its filtered unique index allows one open checkout per user per document of any kind, so reading checkouts need their own kind and index.
- **Audit:** `db.Record(...)` and `Audit.Actions`. Add the M2 actions there.
