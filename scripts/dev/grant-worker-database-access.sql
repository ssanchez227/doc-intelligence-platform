-- One-time (M3): gives the ingestion worker's managed identity its own user in the
-- environment's database, so it can read versions, groups and the index outbox and
-- record ingestion results. Run it as a member of the SQL admin group (the server is
-- Entra-only), against the database itself (sqldb-dip-dev), not master. Safe to run again.
--
-- Easiest: Azure portal > SQL database sqldb-dip-dev > Query editor, sign in with
-- Entra, allow your IP when asked, paste this, Run.
--
-- For demo, replace id-dip-dev-worker with id-dip-demo-worker.

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'id-dip-dev-worker')
    CREATE USER [id-dip-dev-worker] FROM EXTERNAL PROVIDER;

-- Read and write rows only. The API owns the schema and applies the migrations,
-- so the worker gets no db_ddladmin.
ALTER ROLE db_datareader ADD MEMBER [id-dip-dev-worker];
ALTER ROLE db_datawriter ADD MEMBER [id-dip-dev-worker];

-- Check: should list the two roles.
SELECT r.name AS role_name
FROM sys.database_role_members m
JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
WHERE u.name = 'id-dip-dev-worker';
