# Phase 4 | Governed utility dispatch

Use an isolated environment and synthetic data. The production transport remains disabled. No change here funds a payment instrument or grants permission for customer traffic. See the [specification](implementation-plan/phase-4-isolation-and-budgets/specification.md) and [verification and coverage](phase-4-verification.md).

## Cutover order

1. Inventory all outboxes and processing histories with [the read-only inventory](../scripts/db/phase1-inventory.sql). Record the worker, contract and package versions and take a restorable backup. Identify ownership from the authenticated route and matching dispatch only. Keep globally unique producer IDs until cutover is complete.
2. Apply `20261219173627_DispatchGovernance` as the expansion step. It creates the scoped indexes and retains both legacy uniqueness checks under `ux_compat_global` and `ux_compat_product`. Keep global IDs while those indexes exist. Pin the migration target explicitly. A migration to latest runs both steps.
3. Stop old publishers, drain or isolate unpublished and fault queues and remove all incompatible consumers, retries and replay jobs. Only then apply `20261219183527_GovernedRecovery`. This step repeats ownership backfill, introduces wrapped identity storage and removes both compatibility indexes. Start the upgraded hosts together. Verify runtime grants with the existing identity bootstrap. The migration derives ownership only from matching nonhistorical utility dispatches. A null dispatch scope remains legacy. Conflicting legacy IDs are quarantined. Under governance the legacy WhatsApp sender returns a blocked outcome. To migrate a single known producer, validate its ownership and policy evidence and reissue through the dedicated utility route using the same business identity. Never forward an ambiguous legacy command.
4. Upgrade Contracts, Publisher and Publisher.EntityFrameworkCore together. Generate a migration from the product's own EF context. [Stock PostgreSQL outbox SQL](../scripts/db/phase4-outbox.sql) illustrates the cutover for the default table. Run either the corresponding EF migration or the reviewed SQL, keeping product migration history consistent. A pre-existing protected payload must retain its original headers, ID and data protection ring.
5. Precreate each environment's application endpoints using the service identity. Use separate principals and envelope keys for Retail and Garage. [Producer permissions](../scripts/infra/producer-permissions.sh) takes the vhost, environment prefix, application and already provisioned principal. It replaces permissions for that dedicated principal in the selected vhost. It grants write to one utility exchange and read from one status queue. Do not grant the default exchange, topology management or shared worker access. Set `UtilityConnectionVariable` in the product publisher to the **name** of a secret environment variable containing its own AMQPS URI. The restricted transport uses the precreated exchange, mandatory routing and tracked publisher confirms. A mandatory return raises `PublishException` with `IsReturn` set. The dispatcher retains the encrypted payload for retry. Restore the intended queue binding before retrying. Keep the original message ID for deduplication. It does not start a product bus or declare broker resources. The existing bus transport remains available to older integrations that omit this setting. Never give a product the service connection string.
6. Use the same environment, sender IDs, digest secret, policy settings and rate versions on Admin, workers and webhook hosts. Match `MessageBridge:Topology:EnvironmentPrefix` to `Utility:Environment`. Register products and publish grants using the [catalog runbook](phase-2.md). Enable governance only after the upgraded services and their inputs are ready. Never downgrade an active route to an ungoverned worker.

### Optional legacy receipt route

Leave `Utility:Rules:MigrationApplication` unset unless one verified application needs migration receipts. When set to an existing binding, the worker creates `{prefix}-migration-{application}`. Give a dedicated migration principal access to that single exchange for the duration of the drain. Do not share that principal with normal producers. A valid legacy message ID and registered tenant produce one rejected receipt with reason `LegacyEvidenceRequired`. Unverifiable inputs go to the restricted error queue. The old contract cannot establish affirmative permission, occurrence and deadline. Only a new authenticated utility request can proceed through current checks. Remove the temporary permission after reconciling the inventory.

## Configuration example

Merge these synthetic settings with the existing application bindings and Simulated sender configuration. Use the existing environment-variable references for secrets. Replace the demonstration dates, notice, tenant names and rate before using any other fixture. A rate applies to utility messages in INR. A prefix is an approved destination mapping. The worker rejects multiple matching rates. It applies configured fees and tax to the ceiling and rounds upward to eight decimal places. Zero tax and fees are the defaults.

```json
{
  "Utility": {
    "Environment": "local",
    "Rules": {
      "Enabled": true,
      "Notice": "synthetic-notice-1",
      "ConsentDays": 30,
      "StopPhrases": ["STOP", "ನಿಲ್ಲಿಸಿ"],
      "StopButtons": { "stop-all": "*", "stop-retail": "retail/shop-demo/invoice_ready" },
      "SenderPerSecond": 10,
      "RecipientPerMinute": 1,
      "Limits": {
        "retail": { "Application": 6, "Merchant": 3 },
        "garage": { "Application": 4, "Merchant": 2 }
      },
      "Merchants": {
        "retail": { "shop-demo": "Demo Store" },
        "garage": { "shop-demo": "Demo Garage" }
      },
      "Rates": [{
        "Prefix": "+91", "Version": "fixture-1", "Ceiling": 0.115,
        "Start": "2026-12-01T00:00:00Z", "End": "2027-01-01T00:00:00Z",
        "FreshUntil": "2027-01-01T00:00:00Z"
      }]
    }
  }
}
```

The worker checks the configured merchant against exactly one parameter. The default body parameter is `merchant`. Map a template key in `Utility:Rules:MerchantParameters` to a different body name, a positional string such as `1`, or a header selector such as `header.1`. Match each approved revision and locale to that selector before granting it. Use separate business occurrences for a reschedule or revised invoice. For template keys in `LinkedTemplates`, configure `Issuers` by shared transaction reference. Missing or conflicting issuer authority denies submission. Use stable, globally unambiguous references for linked transactions. This configuration is maintained by deployment, outside the product request.

## Product operations

Use private HTTPS. The registration bearer identifies the application for `POST /product/contact`. The manifest bearer authorizes `GET /product/status/{tenant}/{dispatchId}`. Never share these secrets across applications. Use a tenant-authenticated product backend to enforce the user's merchant session. A product status event contains the dispatch ID, message type, environment, application, merchant, message ID, event ID and projection version. Deduplicate by event and ignore stale versions.

A contact update carries an immutable event ID, kind, tenant, purpose, reference and UTC effective time. The approved template key is the purpose. Grant requires an E.164 recipient, matching notice version, source identifier, fresh capture time, expiry and evidence reference. The command's consent reference must resolve to that grant. Withdraw uses the same recipient and purpose with a withdrawal reference. Cancel uses the precise transaction occurrence as reference. Products must emit cancellation when settlement, void, credit or rescheduling makes a reminder obsolete.

Products can also submit `MessageBridge.Contracts.V2.ContactUpdate` using `IContactPublisher.PublishAsync` with the restricted producer configuration. Each control uses the authenticated product exchange with a separate encryption context. This path works while Admin is offline. Persist the event at the originating product until broker confirmation and reuse the immutable event ID on redelivery. Confirmation proves handoff. The worker enforces the update after the contact transaction commits.

A withdrawal with a specific merchant and purpose applies to that pair. Use `*` as the purpose for all of a merchant's permissions, or `*` as both tenant and purpose for the whole product. These wildcards apply only to withdrawals. Inbound STOP without narrower routing applies to the shared sender. Ambiguous replies create restricted support facts.

### Renewal after withdrawal

1. Use the product registration bearer to POST `/product/contact/renewal` with tenant, purpose and E.164 recipient in the JSON body. Keep the body out of access logs. The API checks the enabled product and registered merchant. A current template assignment for the purpose allows a first opt-in, including a first Garage visit after a sender-wide STOP received while using Retail. A matching prior grant also permits lookup. An unknown purpose with neither a current assignment nor a matching grant returns 404.
2. A null `barrier` means there is no matching withdrawal. Otherwise the response contains `barrier.recorded` and the opaque `barrier.renewal` for that exact product, merchant, purpose and recipient. The token covers every applicable withdrawal. A later stop invalidates it.
3. Capture fresh affirmative evidence after the barrier time. Issue a grant with a new reference and set `renewal` to the returned token. The token alone grants no permission. Another merchant, product or purpose must independently obtain its own permission. During an Admin outage defer renewals requiring a fresh token.

### Rotation

The worker encrypts a stable, random identity key for each scope in `dispatch_identity`. Back up this table together with contact history. New request fingerprints, quota buckets, contact fingerprints and suppression matches use that key. Losing the identity material requires recovery from backup. Never delete the row to reset permission history.

1. For a digest change, keep the old key in an environment variable named by `Utility:Rules:PreviousDigestVariables`. Update every reader to the same current key and overlap configuration before resuming traffic. Stop obsolete readers before changing the wrapper.
2. With an operator session and CSRF header, POST `/v1/identity/rotate` in the affected environment. Only this operation rewraps the scope identity key under the current digest secret. Ordinary reads can unwrap with an overlapping key and leave the stored version untouched. First use and explicit rotation take the same transaction-level lock. Check the audit for the operator and either `Identity key rotated` or `Identity key verified`. Denied rotation attempts also produce an audit entry. Existing recipient tokens remain valid even for recipients who never return. Verify an existing withdrawal, an eligible request and duplicate intake before retiring old material. Keep the old secret for the remaining lifetime of any legacy v1 fingerprints and for recovery of older backups.
3. Rotate producer envelope keys separately. Increment `KeyVersion`, set `KeyVariable` to the new environment variable name and retain the old version and variable name in the binding's `PreviousKeyVariables`. Use distinct keys per application. Drain in-flight deliveries, queued work and protected retries before removing a previous version. A retired envelope cannot authenticate.

## Operator operations

Sign in through the existing private operator session and send the existing CSRF header for writes. The routes below are relative to `/v1/applications/{app}`.

| Operation | Contract |
|---|---|
| PUT /access | Supply enabled and reason. A disabled product cannot issue new messages. Evidence processing continues. |
| GET /budget | Read the current period, remaining funds, active rates, oldest unresolved holds, pricing failures and freezes across periods. A missing period blocks submission. |
| PUT /budget | Supply a UUID operationId, expectedVersion, start, end, amount as a decimal string, reason, monthly, paused and preview. Use zero for a new version. The amount is the effective period limit. For existing allocations `renewalScope` defaults to `CurrentPeriodOnly`. A pause or one-time credit preserves the previously approved renewal. Explicitly choose `CurrentAndFuture` and set `monthly` to update or disable renewal. Monthly periods start at midnight Asia/Kolkata. Preview does not persist. Refresh on conflict. |
| POST /adjustments | Include an Idempotency-Key header equal to operationId. Use the same period and version fields. For new operations, replaying the same timestamps in UTC or with an equivalent offset returns the original receipt. A change to the amount or actor with the same operation ID causes a conflict. Credit increases the current limit without changing renewal. Charge and Refund require a non-sensitive `evidence` identifier. Supply `originalEntry` to link the posting. If correcting an attempt, provide both `dispatchId` and `attempt`. References must belong to the selected period. Settle requires the dispatch ID, attempt number and matched delivery evidence. Unfreeze requires zero amount, a documented reason, covered commitments and a clean ledger check. |
| GET /ledger?period={uuid} | Read the first 50 entries and follow the protected next cursor within the same snapshot. The alerts array records upward threshold crossings. Prior-period postings remain in the original ledger. |
| POST /review/{dispatchId} | Supply a reason to re-evaluate unexpired pricing or budget denials that have no provider attempt. Funding never drains the queue automatically. |

The worker serializes catalog changes, scheduling and final authorization within each environment, mode and WABA. Ledger edits, reads and verification use per-application locks. Projection takes locks for the affected applications in a consistent order. Webhook contact writes synchronize with final authorization by recipient. Projection, dispatch and maintenance use independent worker loops. PostgreSQL time controls capacity windows, price selection, preparation leases, expiry checks, retry deadlines and cleanup cutoffs. Document reads, media uploads and message submissions execute outside this lock. Local deferrals persist without attempts. Preflight and final submission checks remove the encrypted ready command in the same transaction as a terminal block. Budget and pricing denials retain the command for explicit review until expiry and cleanup. Media cleanup receipts remain separate. During database failure the durable queue retains ownership. An interrupted preparation can be recovered before expiry. An interrupted submission retains coverage until resolved.

Monitor the `MessageBridge.Governance` meter for due queue age, denial counts, application capacity utilization, open INR by age, quote freshness and ledger divergence. The worker checks ledger deltas, attempt coverage, matching closes and open holds at startup and every 24 hours, including frozen periods. An attempt in a gap or after the last period raises a mismatch against the preceding allocation. An attempt before the first period raises it against that first allocation. These checks never assign a charge to the wrong period. A later deficit preserves the existing ledger mismatch until reconciliation. Check the affected account, unresolved receipts and the original-period ledger before correcting a discrepancy. Do not edit ledger rows, clear freezes by changing periods or release an aged hold without evidence. Dashboard alert information is available through the API. External notifications are separate.

## Incident and rollback

Disable the affected application and stop its dispatch ingress. Keep product control events available for withdrawals and cancellations. An application disablement blocks new sends while authorized historical status reads and financial remediation remain available. A sender incident defers ready work with a next eligibility timestamp. A previously denied attachment requires explicit review and a fresh upload after funding. For a shared sender incident stop authorization for all affected routes. Keep webhook ingestion and receipt reconciliation running. Record the application, period, dispatch ID, attempt number, outcome and remediation without sensitive inputs. Keep the expanded schema and compatible reader versions after scoped ID reuse. Never run the down migration over active financial data. Recover on an isolated restore if a schema rollback is necessary. Re-enable only after the contact store, balances and permissions have been verified.
