# Phase 4 — High-level design for shared WhatsApp dispatch

[Phase 4 runbook](../../phase-4.md) · [Specification](specification.md) · High-level design · [Sequence diagrams](sequence-diagram.md) · [Implementation plan](implementation-plan.md) · [Acceptance criteria](acceptance-criteria.md)

**Architectural decision.** PostgreSQL is the coordination point for authorization, permits, commitments and evidence. All producers use the same private worker. Only the worker that commits a new authorized attempt may start its message POST. No database transaction spans a broker publish, blob read, media upload or provider request.

## System context and containers

```mermaid
flowchart LR
    R[Retail with EF outbox] --> RA[Retail ingress]
    G[Garage publisher] --> GA[Garage ingress]
    RA --> W[Worker replicas]
    GA --> W
    W --> D[(PostgreSQL)]
    W --> B[Private document store]
    W --> M[Shared WhatsApp sender]
    M --> H[Signed webhook]
    H --> D
    D --> P[Evidence and status workers]
    P --> D
    P --> RS[Retail status route]
    P --> GS[Garage status route]
    O[Enabled operator] --> A[Private Admin API]
    A --> D
    J[Ledger verification job] --> D
```

Broker permissions isolate producer identities. Worker checks isolate merchants and resources inside each application. Database constraints protect against competing workers. The management service writes policy and reads balances. It is outside the send path. Status workers publish committed projections only to the bound product. A product acting for multiple merchants must enforce its own merchant session boundary.

## Baseline and changes at main `5482884`

| Current integration point | Required change |
|---|---|
| [UtilityPublisher](../../../src/MessageBridge.Publisher/UtilityPublisher.cs) and [utility command](../../../src/MessageBridge.Contracts/protos/messagebridge/contracts/v2/send_utility_command.proto) | Keep the authenticated payload and explicit application, tenant, consent, transaction, revision and expiry. Add compatible occurrence metadata only where a stable transaction reference cannot identify the target. |
| [Outbox mapping](../../../src/MessageBridge.Publisher.EntityFrameworkCore/Outbox/MessageBridgeOutboxMessageConfiguration.cs) and [dispatcher](../../../src/MessageBridge.Publisher.EntityFrameworkCore/MessageBridgeOutboxDispatcherHostedService.cs) | Replace global MessageId uniqueness for scoped traffic. Persist the original route and protected envelope. Confirm success, failure and cleanup by row identity and lease generation. |
| [UtilityRoutes](../../../src/MessageBridge.Infrastructure/Delivery/UtilityRoutes.cs) | Preserve explicit application endpoints and independent keys. Existing bindings restrict modes to Simulated and MetaTest. Provision broker ACLs and a separately gated target mode before any production use. |
| [UtilityDelivery](../../../src/MessageBridge.Infrastructure/Delivery/UtilityDelivery.cs) | Replace the type-plus-ID processing lookup. Keep pinned intake and media preparation. Move final authorization into a shared operation before PostAsync. |
| [UtilityRetries](../../../src/MessageBridge.Infrastructure/Delivery/UtilityRetries.cs) and [RecoveryGate](../../../src/MessageBridge.Infrastructure/Delivery/RecoveryGate.cs) | Route retry and approved replay through the same operation. Keep sender incidents effective. Preserve the single-submission MetaTest confirmation and simulation-only retry behavior until separately enabled. |
| [Limiter interface](../../../src/MessageBridge.Application/Abstractions/IProviderRateLimiter.cs) and [local implementation](../../../src/MessageBridge.Infrastructure/RateLimiting/InMemoryProviderRateLimiter.cs) | The existing tenant and provider arguments cannot express four scopes. Add a transaction-aware WhatsApp operation with a structured result. Preserve unrelated email callers. |
| [CallbackBatch](../../../src/MessageBridge.Infrastructure/Delivery/CallbackBatch.cs) and [ProjectionBatch](../../../src/MessageBridge.Infrastructure/Delivery/ProjectionBatch.cs) | Extend verified parsing for opt-outs and billing evidence. Keep linked dispatch locking, conflict checks and unmatched evidence repair. Apply money changes during projection, including callbacks received before the HTTP response. |
| [Status contract](../../../src/MessageBridge.Contracts/WhatsAppDeliveryStatusV1.cs) | Preserve event ID, scope, reason, projection version and conflict. Version the contract for dispatch ID, message type and next eligibility where required. A legacy consumer cannot safely join by message ID alone. |

## Trust boundaries and contracts

Provision independent credentials by environment and product. Pre-create exchanges, queues and bindings with an infrastructure identity. Deny producers topology configuration, wildcard exchange writes, default-exchange shortcuts, shared worker queues, other products’ routes and fault queues. Grant each producer only its own approved command and control writes and status reads. Restrict status publication to the service. Test the real permissions with each principal.

Authenticate payloads with the route's configured key version. Resolve registry scope from endpoint configuration before parsing claims. Never route a response using an unverified reply address. Retain key versions for permitted in-flight envelopes. Quarantine unverifiable retired keys. An application claim is an assertion to compare, never an identity source. Scope lookups before returning data, including guessed GUIDs and continuation tokens.

### Proposed control messages

Use separately authorized, versioned private messages. Each carries event ID, application, tenant, occurrence time in UTC, source version and correlation reference. Derive actor and environment from authenticated infrastructure. Deduplicate by trusted source and event ID plus a content digest. Quarantine changed content under an existing event ID. Commit business effects and the inbox marker together before acknowledging.

| Message | Additional fields | Interpretation |
|---|---|---|
| Consent recorded | Protected recipient, purpose, notice version, evidence reference, source, captured time, valid-until and acknowledged withdrawal generation | Match the registered merchant, approved notice and scope. Require a new evidence reference and capture after the last applicable stop. |
| Consent withdrawn | Protected recipient, authorized scope, effective time and evidence reference | Product authority is limited to its scope. A verified customer stop can apply to the whole sender. |
| Transaction cancelled or superseded | Transaction reference, purpose, occurrence or through-revision, cancellation time, reason and replacement reference if present | Record a monotonic tombstone even if no dispatch exists. A replacement has its own identity and must pass policy independently. |
| Verified inbound stop | Sender, inbound event ID, recipient digest, matched rule version, provider time and received time | Obtain identity from the verified sender context. Keep only the minimum evidence needed to audit the decision. |

Use canonical E.164 recipients and a versioned keyed digest scoped to environment and sender across applications. Normalize stop text using a versioned locale table, Unicode normalization, case folding and whitespace trimming. Match complete approved phrases or exact button IDs. Avoid substring matches. Unclear scope on a clear stop broadens to sender-wide. Unclear intent goes to restricted support.

Serialize grants, withdrawals and authorization on a stable recipient row. Materialize the row before locking, even on first contact. Commit a verified stop or a blocking pending marker with the inbound inbox before successful acknowledgement. A failed write leaves the webhook retryable. Resolve each applicable withdrawal against the grant's acknowledged generation and capture time. Persist withdrawal history through rotation. Duplicate stops must not invalidate a later valid renewal. Reordered grants cannot clear a newer stop.

## PostgreSQL model

Names below describe proposed logical records. Reuse existing dispatch, attempt, catalog, delivery inbox and outbox tables where possible. Use non-null, normalized scope for enforceable rows. Carry environment through composite foreign keys or prove it through a single immutable parent.

| Record | Identity and indexes | Stored facts and invariants |
|---|---|---|
| Route and merchant binding | Unique environment plus ingress, unique environment plus application plus tenant | Principal, active state, channel, allowed purposes, linked issuer, grant versions, stop switch and audit reference. |
| Dispatch identity | Unique environment, application, tenant, message type, message ID. Unique dispatch ID. | Digest and algorithm version, pinned revision, transaction, immutable expiry, processing row, state, due time and lease generation. Index eligible work by scope, due time and ID. |
| Attempt and evidence | Unique dispatch and attempt number. Unique callback reference in sender scope. | Authorization time, snapshot, incident state, receipt and evidence links. A sender-scoped provider ID maps to at most one accepted binding. Preserve conflicting facts separately. |
| Recipient and consent | Unique sender-scoped recipient token. Index recipient, app, tenant, purpose and version. | Protected alias mapping, current stop generations, immutable grant and withdrawal events, evidence provenance and valid interval. |
| Cancellation | Unique scoped transaction, purpose and target occurrence or revision range | Monotonic version, effective time, reason and source. Lock a transaction guard shared with authorization to cover absent tombstones. |
| Quota policy and usage | Unique scope kind, scope key, configured window and window start | Positive limit, count, effective configuration and next eligibility. Keep a durable scheduling cursor by sender and by application. |
| Spending account | Unique environment, application, channel and currency | Freeze flags and causes, renewal rule, policy version and period creation guard. A new month cannot clear a freeze. |
| Budget period | Account and start unique, end strictly greater than start | Use a range exclusion constraint against intersecting intervals for the account, including paused periods. Store base, credits, settled, held, alert state and revision. |
| Rate version | Sender scope, market, category, currency and effective interval | Approved ceiling, validity, freshness deadline, source, tax and fee version. Prevent ambiguous overlapping active versions. |
| Reservation | Unique attempt, foreign keys to original period and immutable quote | Amount, unresolved balance, state, source and review due time. Index unresolved rows by age. Include zero-value coverage for verified free attempts. |
| Ledger and operation receipt | Unique scoped operation ID, unique economic effect per attempt and evidence type | Signed changes to allocation, settled and held, before and after, actor, reason, UTC time, quote, dispatch and source where applicable. Store request digest and result for idempotent responses. |
| Alert and status outbox | Unique period, threshold and crossing generation or dispatch and projection version | Record event ID and intended route in the same transaction. Retain pending publication across crashes. |

Keep a shared stable recipient identifier behind rotating lookup aliases. During rotation, read both versions and backfill before retiring the old key. If aliases disagree or matching cannot be trusted, defer contact. Keep secrets, raw numbers, document URLs, filenames, message text and consent artifacts out of ledger entries, metrics and diagnostic logs.

## Intake and identity migration

1. Verify ingress, envelope, merchant and the command schema before touching a business key. Keep denied claims out of another product's history.
2. Normalize the recipient and explicit wire defaults. Encode typed fields with deterministic ordering and unambiguous lengths. Include scope, transaction, occurrence, evidence reference, template ID, locale and revision, ordered parameters and buttons, immutable document identity and mode, destination and expiry. Bind URL content for links. Exclude request transport time and correlation. Store a keyed digest and version. Compare old rows using their recorded algorithm.
3. Claim with a unique insert and read the winner on contention. Compare digests under lock. Keep a conflict audit separate from the winning projection. Never call the provider from a losing intake.
4. Persist protected retry input, due work and pinned references before acknowledging asynchronous work. Lease acquisition alone authorizes no provider submission. Check the lease generation at final authorization and every success or fault update.
5. Stage producer and service schema changes independently. Keep legacy rows in a separate namespace with legacy uniqueness. Inventory unknown ownership, pending outboxes and duplicate candidates. Backfill only from authoritative mappings. Upgrade all readers, batch markers, retries, faults, cleanup jobs and status consumers before switching unique indexes. Enable reuse only after incompatible binaries are drained.

## Fair scheduling and authorization transaction

Proposed scheduler uses fixed UTC windows and database time. Document boundary bursts when selecting limits. If a strict rolling maximum is required, select a sliding-window policy before onboarding. Do not reset consumed capacity on an in-window configuration edit. A decrease below usage prevents additional grants until capacity returns.

- In a short claim transaction, lock the sender cursor, advance round-robin across due applications and then merchants, and lease the oldest eligible item by due time and ID. Skip locked or deferred work and advance even on a saturated scope. Release cursor locks before media work. At final contention rotate among ready candidates so a fast replica cannot steal every new sender window. Persist the next turn across windows and replica restarts.
- Use a non-consuming preflight for policy, price, funds and capacity. Perform any required media preparation outside locks. Recheck everything afterward. Retain or clean staged media according to its safe lifetime. Never refresh media by resending a submitted message.
- Extend the limiter to accept the current transaction, sender, application, merchant, recipient, database instant and attempt identity. Read the four counter rows in deterministic scope order. If any is full, return the latest blocking reset. If unavailable, retry with bounded backoff and jitter. Never fall back to process memory for governed sends.

### Final operation

Use short transactions with explicit locking. All writers that change eligibility must participate in the same ordering. Lock related dispatches by sorted ID first when needed, then policy guards in fixed order (sender, application, tenant, template, recipient, transaction, rate), then scheduler and quota rows, spending account and period. A policy writer needing to fan out to dispatches does so after committing the guard change. Never wait for a dispatch lock while holding a downstream lock. Create absent guards using unique upsert before locking. Retry a deadlock or serialization abort only before any external I/O.

```text
begin
  lock dispatch and verify lease, state, digest and permitted attempt number
  lock eligibility guards, counters, spending account and candidate period
  sample database wall clock after lock waits
  recheck deadline, sender incident, ownership, grants, stops and cancellation
  verify fair turn and capacity in all four current windows
  resolve effective price and positive active allocation at that instant
  if the selected period or window changed, restart selection before writing
  if deferred or denied, persist reason and due time or scoped rejection only
  otherwise update held conditionally where settled + held + quote <= allocation
  require one affected period row for success
  write all four permits, immutable quote, attempt, reservation and ledger entry
  set Submitting and stage projection and threshold events
commit
only the confirmed winner may initiate one message POST
```

A denied conditional update writes no permit or attempt. An unknown commit outcome requires a fresh read and recovery review if Submitting exists. Never replay the POST on a connection retry. A crash after commit leaves potential liability even when a receipt is missing. A retry after a proven rejection needs a new attempt and current quote. A duplicate redelivery only observes the original coverage. Preserve the existing restrictions on ambiguous replay and require separate coverage for every possible additional charge.

## Money and evidence

Use .NET decimal and PostgreSQL numeric(20,8). Parse invariant decimal strings. Reject negative user amounts, excess scale, overflow, foreign currency and floating-point inputs. Derive market from the normalized destination and category from the trusted template. Resolve an approved effective rate at authorization, ignoring possible future discounts. Apply configured fees and tax exactly once. Round a computed ceiling upward to eight places, subject to finance approval. Keep the source inputs, result and version immutable. A change during a queue wait affects new quotes only.

Let A denote base allocation plus period credits and authorized allocation adjustments, S net settled spend and H outstanding holds. Available is A − S − H. Ledger deltas reconstruct each quantity independently. Keep genuine deficits visible. Never clamp stored balances or discard external evidence to make a cap appear intact.

| Fact | Change to held | Change to settled | Recovery rule |
|---|---:|---:|---|
| New covered attempt for amount q | +q | 0 | One reservation per attempt. |
| Accepted, sent, unknown, unresolved failure or unpriced delivery | 0 | 0 | Retain the pending liability and surface its age. |
| Proven pre-acceptance rejection or confirmed free delivery | −q | 0 | Close the open reservation once. |
| Verified billable delivery for amount b | −q | +b | Release unused coverage in the same operation. Freeze and alert on uncovered excess. |
| Later read or equivalent callback | 0 | 0 | Preserve evidence without repeating an economic effect. |
| Corrected charge after closure | 0 | Signed difference | Append a linked correction to the original period. Never release a closed hold again. |

Classify using verified sender, provider ID, callback binding and billing evidence. An unmatched callback cannot move funds. Conflicting bindings require review. Keep failure 131026 after acceptance pending until stronger evidence resolves it. For a second physical provider ID, preserve separate evidence and investigate additional liability. Never debit the first reservation twice or suppress a genuine extra charge.

Apply the projection, reservation transition, ledger, balance, alert and status outbox atomically. Guard closure with current reservation state as well as the unique operation key. Rebuilding a projection must reuse existing effects. If a callback wins the race against the HTTP receipt, merge the receipt without downgrading delivery. Keep unresolved rows available to reconciliation even after rollover.

## Private management interface

Proposed endpoints below are relative to `/v1/applications/{app}`. Resolve environment and actor from the authenticated operator session. Use the current full-operator access model. Require explicit management permission and check enabled status on each action. Product credentials grant no global management rights. Use the existing session protections for writes. Audit failed privileged actions without exposing other scopes.

| Operation | Request | Result and conflict behavior |
|---|---|---|
| GET /budget | Optional period selector | Return authoritative period bounds, timezone, currency, renewal, next reset, base, credits, effective limit, settled, held, available, alert state, pause, freeze causes, version and as-of time. Distinguish an unconfigured account from zero. |
| PUT /budget | Operation ID, expected version, interval, base limit, pause, renewal scope, reason and preview flag | Preview returns projected availability without mutation. Commit under lock with fresh version and commitment checks. Reject overlap and reductions below commitments. Return updated balance and version. |
| POST /adjustments | Idempotency key, period, kind, positive magnitude, reason and related evidence or entry | Credit only the named period or append a signed correction derived from the authorized kind. Require supporting evidence for spend changes. Return the operation receipt. |
| GET /ledger | Period, opaque cursor and bounded page size | Order by immutable posting sequence. Bind cursor to scope, filters and snapshot high-water mark. Include accounting period, posting time, dispatch link where applicable and redacted provenance. |

Example of a current-period edit after a preview, with synthetic values:

```json
{
  "operationId": "retail-change-017",
  "expectedVersion": 41,
  "periodStart": "2027-01-01T00:00:00+05:30",
  "periodEnd": "2027-02-01T00:00:00+05:30",
  "currency": "INR",
  "baseLimit": "125.00000000",
  "paused": false,
  "renewalScope": "CurrentPeriodOnly",
  "preview": false,
  "reason": "Approved January invoice volume"
}
```

With no credits, ₹69 settled and ₹2.30 held, the resulting available balance is ₹53.70. Increment the version on balance or policy changes. After authorization, check the operation receipt before rejecting an identical retry for stale version. Return the original result on an exact retry. Reject changed input under the same key. Use distinct outcomes for unauthenticated access, denied access, invalid values, version conflicts and unavailable storage. Never interpret an HTTP timeout as permission to create a second adjustment.

Persist crossing state with each mutation. For positive A, evaluate S + H against 0.80A, 0.95A and A without display rounding. Emit each newly crossed threshold once, including jumps over several thresholds. Rearm only after falling below it. A zero budget has a disabled state. Show a separate insufficient-balance reason when the next quote cannot fit. Dashboard alerts are durable. External notifications require separate configuration.

## Reconciliation and recovery

Create monthly periods idempotently under the spending account lock. Carry forward only the approved renewal policy. Fixed periods expire without renewal. Post late evidence to the original period and expose the posting date separately. A prior-period correction may freeze the entire account even if the new period is funded.

Nightly, take a consistent snapshot of ledger sequence, balances, open holds and attempt links. Recompute A, S and H from inception and cross-check open amounts, closed effects and orphaned submissions. Revalidate discrepancies under lock against the same cutoff or repeat on a fresh snapshot. On unexplained divergence, freeze the account, alert finance and retain the evidence. Repair with an audited correction or verified projection rebuild. Require a clean rerun and explicit authorized unfreeze. Never release by age alone.

Monitor oldest pending stop, due queue age by application, denial reasons, permit utilization, ambiguous attempts, held totals by age, quote freshness, ledger divergence and outbox delay. Use bounded labels. Keep transaction and recipient identifiers out of metrics. Apply [retention and rollback controls](../../phase-4.md#incident-and-rollback). Disable affected ingress and authorization first, continue webhook and accounting processing, and never restore a binary that can submit without the guards.
