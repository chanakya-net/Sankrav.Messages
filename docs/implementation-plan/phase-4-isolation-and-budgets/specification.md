# Phase 4 — Application isolation, consent and shared spending controls

[Phase 4 runbook](../../phase-4.md) · Specification · [High-level design](high-level-design.md) · [Sequence diagrams](sequence-diagram.md) · [Implementation plan](implementation-plan.md) · [Acceptance criteria](acceptance-criteria.md)

**Design for review against main at `5482884`.** Retail and Garage share one Sankrav WhatsApp sender. Each product may contact only its own merchants’ customers for authorized transactions. A burst of Retail invoices must leave Garage able to send appointment updates. A sender-wide stop request must protect the customer across both products.

This specification implements section 7, the storage rules in section 9 and the isolation gate of the WhatsApp delivery requirements, subject to [operational controls](../../phase-4.md). It describes target behavior. Examples use synthetic transactions and illustrative rates. Completing this work alone does not authorize customer traffic.

## Responsibilities and boundaries

| Actor | Owns | Must be able to determine |
|---|---|---|
| Product integration | Captures consent, commits a stable event with the business transaction, stages private files and publishes withdrawals and cancellations. | Whether the worker accepted the request for processing, deferred it, blocked it, submitted it or obtained delivery evidence. |
| Merchant | Supplies the transaction and the merchant identity shown in an approved utility template. | Which of its own transactions need attention, through its product. |
| Customer | Chooses whether to receive WhatsApp updates and may withdraw permission. | Which merchant and transaction a message concerns and how to stop further messages. |
| MessageBridge | Authenticates the route, binds the merchant, enforces contact policy and limits, submits and correlates evidence. | Why a particular attempt was authorized and which period covers it. |
| Enabled Sankrav operator | Manages application access, grants, limits, price versions, reviews and recovery through the private management service. | What remains available, what is held, why an application is blocked and who changed it. |

Retain the .NET publisher, optional EF outbox, private broker, worker, signed webhook and existing status path. A producer cannot select a sender, set a trusted price, manufacture a grant, request arbitrary text or bypass the worker. Keep email, simulations and approved MetaTest fixtures separate from production accounting. No public send endpoint, automatic payment, general chat inbox, business reminder scheduler or new merchant WhatsApp accounts are required. Financial exports, provider statement matching, the complete dashboard and launch remain in the reporting and launch plan.

## Product journeys

1. **Retail invoice.** The sale transaction commits a notification intent for an invoice revision. A rollback publishes nothing. Release the intent only when the exact private document is ready. A till reprint reuses the existing event. A changed invoice requires a distinct authorized revision. Failure to deliver never reverses the sale.
2. **Retail reminder.** Each due occurrence has a stable ID and expiry. Payment, void or credit can make the reminder obsolete. Retail emits the cancellation even if the original publication is delayed. Cancel the affected reminder scope without suppressing the payment receipt.
3. **Garage visit.** Rescheduling invalidates the old appointment occurrence. The new occurrence has its own ID and deadline. A multi-day job emits one event per selected transition. For a Retail-linked invoice, keys in different products do not deduplicate each other. Register one issuing product for the linked transaction and deny an unassigned or competing issuer.
4. **Shared recipient.** A customer permits invoices at one Retail merchant and appointments at one Garage merchant. Each grant works only for its stated purpose. A general STOP overrides both. A later explicit renewal for Garage appointments leaves Retail blocked.
5. **Operator intervention.** An operator pauses Retail, checks held commitments, previews an allocation change and commits it with a reason. Garage continues. Pending receipts still settle. Resuming or adding money does not resend previously rejected invoices.

See [product operations](../../phase-4.md#product-operations) for integration responsibilities. Demonstrate these journeys with product fixtures independent of changes in either product repository.

## What makes a request eligible

### Trusted ownership

Resolve environment and application from provisioned broker credentials and dedicated ingress. Compare the authenticated envelope and body against that route. Reject unknown or inactive applications, unregistered merchant relationships, wrong channel, missing template grant, changed revision or language, invalid document ownership and unapproved purpose. Derive the purpose from the approved revision. Bind customer-facing merchant values to the registered merchant. Recheck mutable decisions for every attempt.

A product may read only its own authorized merchant history. Enforce the same boundary on status routing, lookup by ID, pagination, linked documents, fault recovery and replay. A rejected forged claim must never send an event to the claimed victim. Keep unowned traffic in restricted quarantine. Accept an unmapped legacy command for migration only on a dedicated single-producer route with provable ownership. Missing required policy data still prevents submission.

### Business identity and duplicate handling

Within one environment the identity consists of application, tenant, message type and business message ID. A dispatch is the durable record of this identity. An attempt represents one possible provider submission. A broker redelivery, status replay or media upload is not a new attempt.

- Preserve the business ID, original deadline and pinned content through retries. The first valid intake fixes the dispatch ID and request digest.
- With the same identity and equivalent content, return the existing outcome without another hold or POST. Ignore transport timestamps and correlation changes. Never extend the original lifetime.
- With changed destination, consent reference, transaction, revision, ordered components, attachment, URL, occurrence or expiry, reject the conflicting request and audit it without modifying the first dispatch.
- Allow the same ID across merchants and products only after every persistence and recovery path is scoped. A stale fault cannot overwrite later evidence.

### Permission and withdrawal

Affirmative evidence identifies Sankrav, application, merchant, recipient, purpose, WhatsApp channel, notice version, source, capture time and evidence reference. The product authenticates each update. An invoice phone number or opaque reference alone is insufficient. Reject future, stale, missing, withdrawn or mismatched evidence according to the approved notice and freshness policy. A missing policy prevents enablement.

Evaluate sender-wide withdrawals first, then narrower product, merchant and purpose restrictions, then the exact active grant. Normalize recipients consistently across products. Authenticate inbound events before acting. Recognize approved localized stop phrases and button identifiers. Treat an explicit stop without reliable narrower context as sender-wide. Send ambiguous replies to restricted support for review without inferring a tenant or sending an automatic response.

A fresh opt-in must explicitly acknowledge the latest applicable withdrawal and establish new evidence. A delayed old grant, duplicate or incremented transport sequence alone cannot lift a stop. Preserve the broader withdrawal for every other scope. A new grant does not silently replace the evidence pinned to an old blocked request.

### Timing, cancellation and the submission boundary

Use the earlier of the business deadline and the permitted request lifetime. At the deadline the request is expired. Check again after any wait, retry, media preparation or operator action. A cancellation names a transaction and affected occurrence or an explicit range of superseded revisions. Retain it even when the send has yet to arrive.

The database commit that authorizes a Submitting attempt orders competing decisions. A withdrawal, cancellation, disablement or expiry observed before authorization must prevent it. If a stop is detected after commit but before any I/O, abort when non-submission can be proved and release once. Once transmission may have started, record the race, preserve coverage and process evidence. Never promise recall. Block subsequent attempts.

## Decisions visible to the product

These are proposed reason semantics for the scoped status projection. A successful publisher call proves handoff only. Expose safe reasons without phone numbers, balances of other applications or raw provider responses.

| Situation | Product result | What can happen next |
|---|---|---|
| Route untrusted or ownership unknown | No business status to a caller-selected destination | Restricted operations investigates the quarantine. |
| Authorized duplicate or changed content | Existing projection or separate conflict response | Correct the originating integration. Preserve the original history. |
| Invalid grant, permission, document or merchant | Blocked with a scoped reason | Correct the business condition. A new fact needs a new event. |
| Expired or cancelled occurrence | Blocked with Expired or Cancelled | Never reactivate that occurrence through replay. |
| Local capacity exhausted or limiter unavailable | Deferred with reason and next check when durable storage is available | Re-evaluate automatically before expiry without spending a provider retry. |
| Missing, paused, zero, frozen or insufficient funding | Blocked with BudgetExceeded and an operator-visible cause | A deliberate authorized retry of a still-valid request requires fresh checks. |
| No trustworthy effective ceiling | Blocked with PricingUnavailable and an operations alert | Repair pricing and explicitly review the request. |
| Submission may have reached the provider | Preserve the existing uncertain or accepted delivery state | Reconcile before considering another physical submission. |
| Conclusive delivery or failure evidence | Publish the versioned delivery outcome | Account separately for any unresolved pricing or conflicting facts. |

A storage outage before authorization permits no POST. If durable deferral cannot be written, retain broker or existing durable queue ownership for recovery. Do not acknowledge lost work or report an invented terminal failure.

## Capacity and spending

All replicas share four limits covering the sender, application, merchant within the application and normalized recipient across the sender. A candidate needs all four permits. Select fairly among eligible applications and merchants. Skip work that is waiting for another window. An idle application need not reserve unused throughput. A capacity permit never substitutes for spending authority.

One application shares a single WhatsApp INR allocation across its merchants in an environment. Support a fixed interval or monthly renewal at midnight Asia/Kolkata. Use inclusive start and exclusive end. Proposed defaults exclude tax, carry no unused allocation forward and never top up automatically. A one-time credit affects only its selected period. Explicitly distinguish a future renewal change from a current edit.

**Available INR** equals effective allocation less settled charges and active holds. Committed percentage includes both settled and held amounts. A positive price ceiling allows the whole number of messages that fit, rounded down. A verified free message still needs an active, positive, unfrozen allocation, consent and permits. Display no count estimate for a zero rate. An unknown price is never free.

| Retail example at ₹0.115 per message | Settled | Held | Available from ₹100 | Additional messages |
|---|---:|---:|---:|---:|
| Before activity | ₹0 | ₹0 | ₹100 | 869 |
| After 600 charges and 20 pending attempts | ₹69 | ₹2.30 | ₹28.70 | 249 |
| After 869 charges | ₹99.935 | ₹0 | ₹0.065 | 0 |

The next commitment would total ₹100.050. Show insufficient balance even though the percentage remains below 100%. Alert on upward crossings of 80%, 95% and 100%. Present fractional paise. An internal ceiling constrains commitments at known prices. External corrections and activity outside the service can still increase the provider invoice.

## Evidence and operations

Keep an original-period hold through submission, acceptance, sent-only status, lost responses and unresolved post-acceptance failures. Verified billable delivery converts the hold into spend once. Release any difference. Confirmed free delivery or proven rejection before acceptance releases once. Unknown pricing remains pending. A later read adds delivery evidence without another debit. Preserve conflicting evidence, including delivery after failure code 131026.

Operators need authoritative reads, versioned budget changes, dated rates, an append-only ledger, aged hold review and a nightly rebuild. A deficit or unexplained mismatch freezes new submissions for that application across periods. Continue evidence intake and corrections. Require documented reconciliation and deliberate recovery before reopening. The worker and webhook must enforce policy during a dashboard outage.

## Decisions required before onboarding

| Owner | Decision and evidence | Safe behavior until resolved |
|---|---|---|
| Retail and Garage owners | Merchant mapping, linked invoice issuer, transaction versions, cancellation scope and approved template purposes | Disable ambiguous routes or event types. |
| Product and privacy owners | Notice wording, expiry, renewal evidence, localized phrases, support access and retention | Deny unverifiable permission and retain applicable stops. |
| Finance | Rate source, freshness, market mapping, tax and fee rules, rounding, renewal and correction authority | Keep real spend disabled without approved coverage. |
| Operations | Per-scope capacity, review deadlines, alerts, credential rotation, recovery owner and rollback rehearsal | Keep an unverified application disabled. |

Record each decision and exercise the [acceptance criteria](acceptance-criteria.md) before promotion. Reporting and production readiness require their own evidence.
