-- Connect as the Common Entra administrator to postgres with TLS verification.
-- Only this product's roles and database may be changed.
\set ON_ERROR_STOP on
SELECT current_database() = 'postgres' AND EXISTS (
   SELECT FROM pg_database WHERE datname = 'sankrav_messaging'
) AS ready \gset
\if :ready
\else
    \echo 'Start in postgres on the Common server with sankrav_messaging present.'
    DO $$ BEGIN RAISE EXCEPTION 'Incorrect database or missing target'; END $$;
\endif

REVOKE ALL ON DATABASE sankrav_messaging FROM PUBLIC;
BEGIN;
SELECT pg_advisory_xact_lock(hashtext('sankrav.messaging.database-roles'));
CREATE TEMP TABLE identities (role_name name PRIMARY KEY, object_id uuid UNIQUE NOT NULL) ON COMMIT DROP;
INSERT INTO identities VALUES
    ('messaging_admin', :'admin_oid'),
    ('messaging_worker', :'worker_oid'),
    ('messaging_migrator', :'migrator_oid');

SELECT format('SELECT * FROM pg_catalog.pgaadauth_create_principal_with_oid(%L,%L,%L,false,false)',
              role_name, object_id, 'service')
FROM identities i WHERE NOT EXISTS (SELECT FROM pg_roles r WHERE r.rolname=i.role_name)
\gexec

DO $check$
BEGIN
    IF EXISTS (
        SELECT FROM identities i
        LEFT JOIN pg_catalog.pgaadauth_list_principals(false) p
          ON p.rolname=i.role_name AND p.objectid=i.object_id::text AND p.principaltype='service' AND p.isadmin=0
        LEFT JOIN pg_roles r ON r.rolname=i.role_name
        WHERE p.rolname IS NULL OR r.oid IS NULL OR NOT r.rolcanlogin OR r.rolsuper OR r.rolcreatedb
           OR r.rolcreaterole OR r.rolbypassrls OR r.rolreplication
           OR EXISTS (SELECT FROM pg_auth_members WHERE member=r.oid)
    ) THEN RAISE EXCEPTION 'Unexpected identity mapping or role privilege'; END IF;
    IF EXISTS (
        SELECT FROM pg_database d, identities i
        WHERE d.datname IN ('sankrav_garage','sankrav_retail')
          AND has_database_privilege(i.role_name, d.oid,'CONNECT')
    ) THEN RAISE EXCEPTION 'Messages role has access to another product'; END IF;
END $check$;

ALTER ROLE messaging_admin CONNECTION LIMIT 12;
ALTER ROLE messaging_worker CONNECTION LIMIT 12;
ALTER ROLE messaging_migrator CONNECTION LIMIT 2;
REVOKE ALL ON DATABASE sankrav_messaging FROM messaging_admin, messaging_worker, messaging_migrator;
GRANT CONNECT ON DATABASE sankrav_messaging TO messaging_admin, messaging_worker, messaging_migrator;
COMMIT;

\connect sankrav_messaging
BEGIN;
GRANT messaging_migrator TO CURRENT_USER WITH INHERIT TRUE, SET TRUE;
SELECT pg_get_userbyid(nspowner) <> 'messaging_migrator' AS handover
    FROM pg_namespace WHERE nspname='public' \gset
\if :handover
    GRANT CREATE ON DATABASE sankrav_messaging TO messaging_migrator;
    ALTER SCHEMA public OWNER TO messaging_migrator;
    REVOKE CREATE ON DATABASE sankrav_messaging FROM messaging_migrator;
\endif
SET LOCAL ROLE messaging_migrator;
REVOKE ALL ON SCHEMA public FROM PUBLIC, messaging_admin, messaging_worker;
GRANT USAGE ON SCHEMA public TO messaging_admin, messaging_worker;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO messaging_admin, messaging_worker;
-- Tables from later migrations are usable as soon as the release creates them.
ALTER DEFAULT PRIVILEGES IN SCHEMA public
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO messaging_admin, messaging_worker;
SELECT format('GRANT USAGE, SELECT ON SEQUENCE %I.%I TO messaging_admin, messaging_worker',
              schemaname, sequencename)
FROM pg_sequences WHERE schemaname='public' AND sequenceowner='messaging_migrator'
\gexec
-- Grant operations on existing tables, excluding EF metadata.
SELECT format('GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE %I.%I TO messaging_admin, messaging_worker',
              schemaname, tablename)
FROM pg_tables WHERE schemaname='public' AND tableowner='messaging_migrator'
    AND tablename <> '__EFMigrationsHistory'
\gexec
DO $history$
BEGIN
    IF to_regclass('public."__EFMigrationsHistory"') IS NOT NULL THEN
        REVOKE ALL ON TABLE public."__EFMigrationsHistory" FROM messaging_admin, messaging_worker;
        GRANT SELECT ON TABLE public."__EFMigrationsHistory" TO messaging_admin, messaging_worker;
    END IF;
END $history$;
RESET ROLE;
REVOKE messaging_migrator FROM CURRENT_USER GRANTED BY CURRENT_USER;
COMMIT;
