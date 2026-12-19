-- Run with psql against the worker and each product database. Counts only.
BEGIN READ ONLY;
SELECT to_regclass('public.message_processing_history') IS NOT NULL AS worker,
       to_regclass('public."MessageBridgeOutboxMessages"') IS NOT NULL AS producer \gset
\if :worker
SELECT count(*) AS duplicate_keys FROM (
    SELECT message_type, message_id FROM message_processing_history
    GROUP BY message_type, message_id HAVING count(*) > 1
) duplicates;
SELECT count(*) FILTER (WHERE to_jsonb(h)->>'application_id' IS NULL) AS unclassified,
       count(*) FILTER (WHERE status IN ('Received','Processing')
           AND updated_at < now() - interval '30 minutes') AS stale
FROM message_processing_history h;
\endif
\if :producer
SELECT count(*) AS unpublished FROM "MessageBridgeOutboxMessages" WHERE "PublishedAtUtc" IS NULL;
SELECT count(*) AS duplicate_keys FROM (
    SELECT "MessageId" FROM "MessageBridgeOutboxMessages" GROUP BY "MessageId" HAVING count(*) > 1
) duplicates;
\endif
ROLLBACK;
