-- PostgreSQL product databases using the stock MessageBridge EF mapping.
-- Pause dispatchers and upgrade the publisher and outbox as a pair.
BEGIN;
LOCK TABLE "MessageBridgeOutboxMessages" IN ACCESS EXCLUSIVE MODE;
ALTER TABLE "MessageBridgeOutboxMessages" ADD COLUMN IF NOT EXISTS "DispatchScope" text;
DO $$
BEGIN
    IF EXISTS (SELECT FROM "MessageBridgeOutboxMessages"
               WHERE "DispatchScope" IS NULL AND "PublishedAtUtc" IS NULL) THEN
        RAISE EXCEPTION 'Drain or quarantine legacy outbox work before scope cutover';
    END IF;
END $$;
CREATE UNIQUE INDEX IF NOT EXISTS "IX_MessageBridgeOutboxMessages_DispatchScope_MessageId"
    ON "MessageBridgeOutboxMessages" ("DispatchScope", "MessageId");
DROP INDEX IF EXISTS "IX_MessageBridgeOutboxMessages_MessageId";
CREATE UNIQUE INDEX "IX_MessageBridgeOutboxMessages_MessageId"
    ON "MessageBridgeOutboxMessages" ("MessageId") WHERE "DispatchScope" IS NULL;
COMMIT;
