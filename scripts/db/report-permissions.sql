-- Run with psql as schema owner, supplying existing dedicated roles. Use one database per trust boundary.
\set ON_ERROR_STOP on
BEGIN;
SELECT set_config('mb.projector', :'projector', true), set_config('mb.reader', :'reader', true);
DO $check$
DECLARE
    writer name := current_setting('mb.projector');
    reader name := current_setting('mb.reader');
BEGIN
    IF writer = reader OR has_schema_privilege(writer, 'public', 'CREATE')
        OR has_schema_privilege(reader, 'public', 'CREATE') THEN
        RAISE EXCEPTION 'Reports require distinct roles without DDL privileges';
    END IF;
END
$check$;
GRANT USAGE ON SCHEMA public TO :"projector", :"reader";
GRANT SELECT ON public.whatsapp_dispatch, public.message_processing_history, public.whatsapp_attempt,
    public.delivery_view, public.delivery_link, public.delivery_inbox, public.spending_ledger, public.spending_hold
    TO :"projector";
GRANT SELECT, DELETE ON public.report_change TO :"projector";
GRANT SELECT, INSERT, UPDATE ON public.report_checkpoint TO :"projector";
GRANT SELECT, INSERT, UPDATE, DELETE ON public.report_row TO :"projector";
GRANT SELECT ON public.report_checkpoint, public.report_row TO :"reader";
DO $check$
BEGIN
    IF EXISTS (
        SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'public' AND c.relkind IN ('r','p') AND (
            has_table_privilege(current_setting('mb.reader'), c.oid, 'INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER')
            OR (c.relname NOT IN ('report_row','report_checkpoint','report_change')
                AND has_table_privilege(current_setting('mb.projector'), c.oid, 'INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER'))
            OR ((c.relname IN ('whatsapp_retry_payload','dispatch_ready','dispatch_identity','OperatorAccount','OperatorSession','OperatorIdentityLink')
                    OR left(c.relname,8)='Identity')
                AND (has_table_privilege(current_setting('mb.reader'), c.oid, 'SELECT')
                  OR has_table_privilege(current_setting('mb.projector'), c.oid, 'SELECT'))))
    ) THEN
        RAISE EXCEPTION 'Unexpected inherited report privileges';
    END IF;
END
$check$;
COMMIT;
