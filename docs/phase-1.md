# WhatsApp Phase 1 deployment and verification

## Release compatibility

| Publisher | EF outbox | Worker | Database | Support |
| --- | --- | --- | --- | --- |
| Legacy envelope | Legacy | Legacy | Initial or additive | Historical simulation only |
| Legacy envelope | Legacy | Phase 1 | Additive | Quarantine unpublished work and inventory broker routes before switching |
| Phase 1 | Phase 1 or direct only | Phase 1 | Additive worker migration and updated product model if using EF | Typed v1, isolated tests only |
| Phase 1 | Mixed or old | Legacy | Any | Unsupported |

Publish the contracts, publisher and EF package revisions together. Keep protobuf v1. The generated parameter map requires the updated JSON converter on the worker. Validate old rows against their trusted source environment before enabling an upgraded dispatcher. Legacy protobuf rows need a known command header, matching exchange and routing key. A missing email expiry defaults to one hour after the original request.

## Rollout

1. Pause producers and dispatchers. Run the read-only [inventory](../scripts/db/phase1-inventory.sql) against each database. Resolve duplicate or stale records and quarantine unclassified work. A legacy Completed row supplies no evidence of delivery.
2. Apply `20261218075351_WhatsAppDispatchEvidence` through the worker migration image. The worker uses the fixed application namespace `phase1-test` and the original tenant. The legacy global uniqueness constraint stays in place during migration. Never reuse a message ID across products yet.
3. Each product calls `ConfigureMessageBridgeOutbox()` in its own model and generates a separate EF migration for nullable LeaseId, LeaseUntilUtc, NextAttemptUtc and ProtectionVersion plus the pending index. Use `AddDbContextFactory<TContext>`. Give all dispatcher replicas the same protected, persistent ASP.NET Data Protection key ring and application discriminator. Restrict key access separately from database and backup access.
4. Start the matching worker first. Verify queues, consumers and [readiness](local-development.md). Enable the upgraded producers. RabbitMQ publisher confirmations must remain enabled. The dispatcher leases rows for two minutes, limits each publish cycle to 105 seconds, and retries unsuccessful cycles after the configured delay. The row ID and lease fence updates. An uncertain broker acknowledgment can cause a second command with the same business ID.
5. Roll back by stopping producers and disabling dispatch. Keep pending rows and both schemas. Never run a legacy dispatcher over protected rows. Leave the old IDs in place and inspect broker queues before resuming. A simulated or ambiguous attempt must never be replayed into a real environment.

## Provider policy

Use an isolated worker and unique lowercase environment prefix for each authorized smoke run. The normal [Compose stack](local-development.md) stays Disabled. For the isolated worker set the following keys under `MessageBridge__WhatsApp__` via its process environment.

| Key | Value |
| --- | --- |
| Mode | Disabled by default, Simulated for offline execution, MetaTest for one authorized test. MetaLive fails startup. |
| GraphVersion | `v25.0` |
| PhoneNumberId, WabaId | Verified test phone asset ID and owning account ID |
| AllowedTestSenderId, AllowedTestRecipient | Independently verify the test sender ID and one exact E.164 recipient including the plus sign |
| TokenEnvironmentVariable | Name of the secret variable containing the disposable token |
| DigestKeyEnvironmentVariable | Name of a separate secret variable containing a random high-entropy HMAC key of at least 32 characters |
| TimeoutSeconds, HelloWorldLocale | `15` and `en_US` |

Keep the token, key and recipient out of source control, image layers, shell arguments and logs. Never set these secrets on a producer. The test allowlist accepts two templates in application locale `en-US`. `hello_world` has no components. `jaspers_market_order_confirmation_v1` requires the fixed synthetic name and order number plus a delivery date. Both reject free text. Each submission requires explicit authorization. Verify the approved template and sender in [Meta setup](https://developers.facebook.com/documentation/business-messaging/whatsapp/get-started). Use the [sample direct command](../samples/MessageBridge.SampleClient/README.md) once with a fresh request ID. Stop the isolated worker after the observation.

## Evidence and recovery

```sql
SELECT m.correlation_id, m.status, d."State", a."StartedAt", a."AcceptedAt",
       a."ProviderId" IS NOT NULL AS has_receipt, a."ProviderStatus", a."ErrorCode"
FROM message_processing_history m
JOIN whatsapp_dispatch d ON d."ProcessingId" = m.id
JOIN whatsapp_attempt a ON a."DispatchId" = d."Id"
WHERE m.correlation_id = :'correlation';
```

Keep provider IDs in the restricted database. Record only redacted correlation, timestamps and outcome in verification notes. Count zero deliveries for simulated, blocked, rejected, held and accepted states. Ask the authorized recipient to confirm one visible message separately.

The worker persists the attempt before HTTP and writes the result before broker acknowledgment. An expired Submitting lease becomes Held. Check Held attempts immediately, escalate within 24 hours and preserve evidence for operator review. Never repeat an uncertain POST. No automatic provider replay or callback reconciliation exists in this phase.

Reject real requests older than 24 hours. Remove the protected retry copy on outcome or expiry. Normal history cleanup skips linked dispatches, preserving at least 30 days of replay protection. Review retention before any manual purge. Rotate Data Protection keys with overlap until outstanding rows drain. Before rotating the digest key, pause sends, version the key, reindex from an authorized source and reconcile existing matches. If that source is unavailable, retain old keys for matching and keep dispatch disabled. Restrict broker, fault queues, database and backups to their service operators. Only the worker should access the retry table and its keys.
