# Phase 4 — Application isolation, consent and shared capacity — implementation plan

[Phase 4 runbook](../../phase-4.md) · WhatsApp delivery requirements (L296–370)

[Specification](specification.md) · [High-level design](high-level-design.md) · [Sequence diagrams](sequence-diagram.md) · Implementation plan · [Acceptance criteria](acceptance-criteria.md)

## Delivery order

1. Close merchant mapping, consent, suppression, cancellation and linked-invoice decisions. Confirm accounting policy before real spend.
2. Provision broker identities and registry rules. Restrict legacy migration to a known producer.
3. Migrate every scoped lookup and fault path before enabling ID reuse. Test conflicting payloads across replicas.
4. Connect consent updates, signed opt-outs and cancellation tombstones to each new attempt and replay.
5. Replace process-local limiting with atomic permits and a fair due queue.
6. Implement period and ledger migrations, price snapshots, budget APIs and authorization in one release sequence. Wire settlement to phase 3 evidence. Rebuild nightly and exercise freezes before onboarding.

Apply the [operational controls](../../phase-4.md) and update affected guides in this phase.

## Trusted routes

WhatsApp delivery requirements (L302–305)

- Provision separate environment and application broker principals. Give each producer write access only to its authorized dedicated ingress exchange. Use explicit bindings and endpoint configuration that derive the application from the trusted ingress route. Prohibit direct writes to shared worker endpoints or other product exchanges. An untrusted routing key or header cannot establish identity. Restrict status read permissions to the corresponding application.
- Maintain an application registry with active state, permitted merchants, channels, templates, quotas and emergency disable controls. Validate the application claim against the route and then authorize tenant membership. Scope all queries and event streams to that same identity. Require the enabled operator permission for global reporting, policy changes and replay. Keep individual audit identities under the shared full-access operator model.
- For legacy v1 commands without application identity, use a dedicated migration route bound to one known producer. Quarantine ambiguous traffic. Test forged claims, disabled products, wrong environment, cross-tenant document access and status leakage.
- If an HTTP producer interface becomes necessary, add a private authenticated adapter with application credentials, scope checks, idempotency key and 202 plus status reference. Route through the identical validation and queueing path. No alternate synchronous Meta send path.

## Request identity

WhatsApp delivery requirements (L309–314)

Define the logical key as `(application_id, tenant_id, message_type, message_id)` within an environment. Allocate a stable internal dispatch ID for joins. Use deterministic business event IDs for invoicing and payment reminders. A scheduled reminder occurrence is a distinct event. Preserve the original ID on retry.

1. Canonicalize normalized destination, template revision, ordered values, document identity, transaction and expiry. Compute a keyed digest excluding transport timestamps and correlation headers. Do not persist plaintext payloads in the reporting ledger.
2. Atomically claim the key. A matching digest returns the existing outcome. A different digest generates a conflict, audit and no send. Propagate the complete key to all lookup, update, fault, retry and replay operations. A late failure for an old attempt cannot override newer evidence.
3. Replace global ID assumptions in processing records, outbox uniqueness and batch updates, including dispatch success markers. Use row IDs or full scoped keys. Ensure the original envelope application context survives outbox recovery. Use an inbox/ledger unique constraint as the final concurrency guard.
4. Test 100 concurrent copies of one request, two applications and two tenants sharing IDs, modified payloads, old fault messages, expired leases and retention boundaries. Expect one provider call per eligible logical key in the normal path.

## Contact policy

WhatsApp delivery requirements (L318–322)

- Products capture affirmative WhatsApp permission that clearly identifies Sankrav, the merchant and transaction purpose. Record evidence reference, source, timestamp, notice version, recipient lookup key, scope and withdrawal. Do not infer permission from a phone number on an invoice. Align customer wording with the [WhatsApp Business Messaging Policy](https://business.whatsapp.com/policy).
- Add a trusted, authenticated consent update path and durable suppression store. Apply a sender-wide opt-out first, then product/merchant and purpose checks. Require active permission for the same normalized recipient. Missing or stale evidence blocks sending. Recheck immediately before each attempt, including delayed work and manual replay.
- Recognize explicit stop requests through the signed webhook inbox, including configured localized phrases and opt-out button payloads. Prioritize suppression ahead of queued sends. Apply sender-wide suppression when the customer gives no narrower scope. Do not re-enable an opted-out user on an old consent replay. Require fresh recorded consent. Route ambiguous replies to a restricted support queue without guessing a merchant.
- Publish transaction cancellation or supersession events, for example payment received before a reminder is sent. Store a cancellation tombstone for out-of-order events and check it at dispatch. An already submitted message cannot be recalled by this mechanism. Record the race.
- Minimize inbound content. Full conversational support, automated replies and a general inbox are optional extensions. Mandatory suppression handling cannot depend on dashboard availability.

## Distributed quotas

WhatsApp delivery requirements (L326)

Use PostgreSQL atomic reservations initially, abstracted behind IProviderRateLimiter. Enforce a shared sender throughput limit plus per-application, per-tenant and per-recipient controls across replicas. Configure limits independently of provider tier and update them from measured capacity. Apply fair scheduling so a busy retailer cannot starve Garage. If the limiter is unavailable, defer dispatch. Record next eligible time, recheck expiry and avoid consuming provider retry budget for local throttling.

## Budget model

WhatsApp delivery requirements (L330–349)

An application budget is internal spending permission. It does not move money to Meta. Each application has its own INR balance across all its merchants using the shared sender. The worker must enforce it even when the dashboard is offline. Budget and throughput are separate checks.

**Proposed defaults:** monthly period starting at midnight Asia/Kolkata, no carryover, price before tax, no automatic top-up. Support fixed one-time allocations with explicit start and end dates as well. Permit one active period per application and WhatsApp environment at a time. An administrator can pause spending, change the ceiling or add a one-off credit. Show the effective period and whether an edit changes future renewals. No missing-budget fallback to unlimited. A zero limit disables new live sends. Sandbox and email usage are separate.

### Example and arithmetic

Use PostgreSQL numeric(20,8) and .NET decimal. Reject negative input, floating-point money, overlapping periods and currency mismatch. Estimate conservatively using an effective approved rate ceiling by market, category, currency and time. Include configured tax or fees only when the budget policy includes them. Do not assume future discounts. Quote at dispatch, not when the product queues a request. Reject unknown or stale prices for paid sends with PricingUnavailable and alert operations. Rate-card changes are versioned and audited.

~~~text
available = effective allocation − settled charges − active reservations
remaining messages at one rate = floor(max(0, available) / positive rate ceiling)
~~~

| Example using an illustrative ₹0.115 per delivery | Allocation | Settled | Reserved | Available | Additional sends at this rate |
|---|---:|---:|---:|---:|---:|
| Fresh Retail allocation | ₹100.000 | ₹0 | ₹0 | ₹100.000 | 869 |
| 600 billable deliveries, 20 in flight | ₹100.000 | ₹69.000 | ₹2.300 | ₹28.700 | 249 |
| 869 billable deliveries | ₹100.000 | ₹99.935 | ₹0 | ₹0.065 | 0 |

The 870th send would raise the total to ₹100.050, so deny it. Show fractional paise in the breakdown. Never round individual messages to whole paise for enforcement. A count estimate is valid only for the displayed rate and market. Free events have no monetary denominator and are still subject to other controls. The [Meta pricing model](https://developers.facebook.com/documentation/business-messaging/whatsapp/pricing) distinguishes delivery from sending. The reservation is internal, not a provider charge.

## Reservation and settlement

WhatsApp delivery requirements (L353–359)

1. Perform identity, scope, consent, expiry, template and quota checks first. Resolve a trusted price snapshot for the selected sender and destination. Never accept a caller's cost or application balance.
2. In one short PostgreSQL transaction claim the logical request, lock its application period, verify eligibility and atomically increase reserved only when settled + reserved + required is at most the effective limit. Insert a unique reservation and Submitting attempt with that same transaction. If funding is insufficient, record BudgetExceeded and publish the scoped rejection with no Meta call. Do not auto-drain previously rejected requests after funding. A controlled retry revalidates the original event.
3. Commit before calling Meta. Preserve the hold through acceptance and sent-only evidence. Reuse the same hold for redelivery of an existing attempt. A timeout, crash after network I/O or uncertain result remains held. A stale lease alone cannot release funds. If the database is unavailable, defer without calling Meta.
4. On verified billable delivery, atomically convert the hold into estimated spend using the rate snapshot and billing evidence. Release any difference. A later read, replay or duplicate delivery cannot create a second debit. If delivery is established but pricing is unclear, retain a pending amount until reconciliation. A confirmed free delivery or definitive pre-acceptance rejection releases the hold once.
5. For a failure after acceptance, keep the hold while evidence can still change. Resolve through terminal provider evidence and reconciliation. In particular, the conflicting 131026 case must settle once if delivery later wins. Keep aged holds visible with an audited review path. Never release merely because a timer elapsed. Before a legitimate new attempt, obtain fresh coverage for all remaining possible charges.
6. Settle against the original reservation period, even after rollover. Do not transfer pending liabilities to another application. Show prior-period adjustments separately in the current reconciliation view. Apply corrections as append-only entries. If an external rate change or late charge exceeds coverage, show the deficit, freeze new sends for that application across periods and alert finance. The enforceable guarantee is against authorized commitments at known ceilings. An internal limit cannot override Meta's invoice or control out-of-band sends.
7. Use unique operation IDs for budget edits, reservations, settlement, release and corrections. Store the actor, reason, before and after amounts, UTC timestamp, dispatch reference and price version. Rebuild balances from the ledger and compare nightly. Freeze on an unexplained mismatch. Never use delayed analytics or client-side computations to authorize a send.

## Management API and stress cases

WhatsApp delivery requirements (L363–366)

- GET /v1/applications/{app}/budget returns period, renewal policy, effective limit, settled, held, available, currency, version, next reset and alert state. GET /v1/applications/{app}/ledger supports cursor pagination and a link to the originating dispatch.
- PUT /v1/applications/{app}/budget uses an expected version and preview of the new available balance. Reject reductions below current commitments. POST /v1/applications/{app}/adjustments requires an idempotency key, actor authority and reason. Never edit an old ledger row or automatically spend money on a payment instrument.
- Alert once per crossing of 80%, 95% and 100% of committed allocation. Also show insufficient balance when the next eligible message cannot fit below 100%. Default to dashboard alerts. Configure external notifications separately.
- Test 1,000 competing requests at ₹0.115 against ₹100 with no releases. Exactly 869 may reserve. Repeat across replicas with mixed prices, a second application, simultaneous cap edits, duplicate callbacks, a process crash, failed transactions, month rollover, tax policy changes, missing rates and late adjustments. Verify ledger conservation and zero unauthorized Meta POSTs. With exactly ₹0.115 left, one request succeeds. With ₹0.11499999 left, none succeeds.

## Build and deployment checkpoints

Keep authorization disabled for real customers throughout these checkpoints. Use the [specification](specification.md) for product outcomes and the [high-level design](high-level-design.md) for proposed transaction boundaries. Each checkpoint needs a reproducible failure case and observed recovery before enabling its dependent behavior.

| Checkpoint | Engineering work | Proof required before proceeding |
|---|---|---|
| Capture the baseline | Inventory every producer, worker, consumer, fault queue, cleanup task and replay tool. Export counts of unclassified history, unpublished rows, duplicate candidate keys, unresolved attempts and protected payload versions. | Reconcile source counts with classified, quarantined and pending rows. Retain a redacted inventory and restore point. |
| Establish isolated transport | Provision per-environment credentials and explicit bindings. Extend the registry, application disable switch and merchant authorization. Add scoped status consumption and protected control contracts. | Test actual broker grants with both product accounts. Demonstrate allowed traffic and refused cross-writes, cross-reads and direct queue access. |
| Expand both schemas | Add scoped columns and constraints, operation receipts, event inboxes and guard rows. Ship separate producer EF and worker migrations. Keep old uniqueness effective during mixed deployment. | Run migrations twice through the normal migration runner against populated databases. Verify new readers handle old rows and unknown owners stay quarantined. |
| Move all identity-dependent operations | Upgrade the paired publisher and outbox packages. Update dispatch lookups, batch markers, lease handling, status joins, retry scheduling, fault consumers and retention. Drain obsolete consumers before replacing global uniqueness. | Repeat the four-merchant ID test and the concurrent duplicate test. Confirm the old worker cannot consume new scoped work. |
| Enforce contact decisions | Add authenticated grant, withdrawal and cancellation consumers. Extend signed webhook parsing, protect recipient matching during key rotation and place final checks on every attempt path. | Hold workers at media completion, commit a withdrawal or cancellation and resume. Prove the message journal stays empty. |
| Coordinate capacity | Introduce durable due work, fairness cursors and transaction-aware permits. Separate local deferral from provider retry state. | Exercise a busy Retail backlog, a Garage trickle, an exhausted recipient and a limiter outage across replicas. Compare total permits with authorized attempts. |
| Authorize spend | Add account, period, quote, reservation, ledger, alert and audit persistence. Implement private preview and mutation operations. Route every new attempt through one conditional reservation transaction. | Run the exact boundary, mixed-rate and competing-edit cases with a recording provider. Verify no message precedes its committed coverage. |
| Resolve liabilities | Integrate billing facts with callback projection and recovery. Add original-period corrections, hold review, nightly verification, freeze and controlled release. | Replay duplicate, contradictory, unpriced and late evidence. Rebuild ledger balances independently and inject a mismatch to verify containment. |
| Rehearse release | Exercise sample direct and EF integrations, rollback, restart, migration compatibility and dashboard outage. Update contracts, publisher guidance, operations and deployment runbooks. | Attach the complete acceptance record, compatibility matrix and unresolved decisions. Keep production enablement separate. |

### Compatibility and rollback

| Deployment state | Allowed behavior | Stop condition |
|---|---|---|
| Previous packages with expanded databases | Existing isolated test traffic continues under old uniqueness. | Any writer silently dropping scope or required policy fields must be isolated. |
| New readers and mixed writers | Backfill trustworthy ownership and compare old and new lookups. Keep ID reuse off. | A count mismatch, ambiguous row or unclassified live route prevents cutover for the affected scope. |
| All scoped consumers active | Replace conflicting legacy indexes after validating new uniqueness and preserving separate legacy constraints. Enable reuse only on migrated routes. | An old consumer appearing after cutover requires route isolation. |
| Rollback after reused IDs exist | Stop new authorizations, preserve expanded schema and continue safe evidence processing with compatible services. | Do not restore global uniqueness over reused IDs or start a worker that cannot distinguish them. |

For a policy incident, disable the affected application first. For a compromised shared sender or unreliable suppression store, pause every affected sender route. Retain the signed inbox, existing reservations and status publication. Restore eligibility only after reconciling outstanding attempts and verifying the repaired policy. Funding or recovery must never drain previously blocked work.

### Verification handoff

Use the [shared verification commands](../../phase-4-verification.md) against the pinned SDK and the unchanged comparison revision. Add integration tests using PostgreSQL and the real broker topology alongside deterministic unit tests for pricing, canonicalization and event ordering. Record actual package and migration versions, the rate fixture, clock boundaries, worker count, injected fault point, message POST journal, ledger sums and status projection versions. Keep the [acceptance checklist](acceptance-criteria.md) open until those results exist.
