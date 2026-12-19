# Phase 4 — Acceptance criteria for application isolation, consent and spending

[Phase 4 runbook](../../phase-4.md) · [Specification](specification.md) · [High-level design](high-level-design.md) · [Sequence diagrams](sequence-diagram.md) · [Implementation plan](implementation-plan.md) · Acceptance criteria

These checks describe required behavior. Every box starts open. Record the observed result, build, environment and redacted evidence for each check before marking it complete.

## Test environment

Use two or more worker replicas, PostgreSQL, a broker with separate Retail and Garage credentials, two merchants per application, a shared synthetic recipient, an approved utility revision and a recording provider stub. Control time and inject failures at transaction and network boundaries. Seed valid permission, sufficient capacity and active funding unless a test changes them. Run the financial cases in an isolated environment exercising the intended enforcement path. Never send the load tests to real recipients.

Count message POSTs separately from media uploads, broker deliveries, retries and callback events. Compare the provider stub journal with dispatches, attempts, permits, reservations, ledger entries, balances and scoped status events. A blocked request must be observable without exposing customer data.

## Trusted routes and merchant isolation

- [ ] When Retail publishes with its own credentials on its assigned environment route, the worker associates the request with Retail and the registered merchant from the verified command.
- [ ] When Retail credentials attempt to publish to Garage, another environment, the default exchange shortcut or a shared worker endpoint, the broker refuses the unauthorized publication and the provider receives no message.
- [ ] When a Retail command claims Garage in its payload, headers or reply address, the worker rejects the inconsistent identity without creating a Garage dispatch or publishing a Garage event.
- [ ] When an envelope has an invalid authentication tag, retired key or unrecognized binding, the service isolates the request without exposing its payload or initiating provider traffic.
- [ ] When an application is disabled while a message is queued, the worker blocks submission even if the application was enabled at intake.
- [ ] When a merchant is absent from the application's registry or loses its WhatsApp entitlement, the worker blocks the request before uploading a file or sending a message.
- [ ] When a product attempts to override the Sankrav sender, use a promotional template or supply an unapproved utility purpose, the worker rejects the request without contacting the message endpoint.
- [ ] When an operator revokes a template grant or the pinned language revision becomes invalid during preparation, the final check prevents submission and records the reason.
- [ ] When Retail supplies a Garage document reference or a reference belonging to another Retail merchant, the worker denies access without retrieving or disclosing the file.
- [ ] When a product attempts to read another product's status queue, the broker denies access and no foreign event reaches the consumer.
- [ ] When a merchant requests another merchant's history using a guessed dispatch ID, document link or copied cursor, the lookup returns no foreign records or sensitive metadata.
- [ ] When a product credential or disabled operator attempts a budget edit, cross-application lookup or manual replay, the management service denies the action and records the denied operation safely.
- [ ] When a legacy command arrives through a dedicated route with one verifiable producer, the migration process assigns only proven ownership and still requires the current dispatch checks.
- [ ] When a legacy command has ambiguous ownership, the migration process quarantines it without assigning a default merchant or initiating a send.

## Request identity, recovery and product behavior

- [ ] When two workers receive 100 concurrent copies of one eligible business request, the database contains one logical dispatch, one normal attempt and one reservation, and the provider records exactly one message POST.
- [ ] When two merchants in each of Retail and Garage independently submit the same message ID for four eligible transactions, the service creates four independent dispatches and the provider receives exactly four message POSTs.
- [ ] When identical business IDs occur in different environments or message types, each operation changes only the record with the matching complete identity.
- [ ] When a repeated request changes only its transport timestamp, correlation ID or equivalent normalized destination formatting, the service returns the original outcome without extending the deadline.
- [ ] When a repeated identity changes its destination, consent reference, transaction, expiry, template revision, ordered values, button, file identity or delivery mode, each changed request produces an audited conflict without altering the original dispatch.
- [ ] When the product rolls back a sale transaction containing an outbox intent, no notification becomes available to the worker.
- [ ] When Retail reprints an unchanged invoice, the reprint does not create another automatic WhatsApp submission.
- [ ] When the outbox dispatcher restarts after publication but before marking success, the recovered envelope retains the original application and merchant, and the worker suppresses duplicate submission.
- [ ] When a stale outbox lease holder reports success or failure after reassignment, the update cannot change another row or the new owner's result.
- [ ] When a fault from an older attempt arrives after verified delivery, the delivery history preserves the fault without downgrading the current outcome.
- [ ] When the status publisher crashes after a committed outcome, the product can consume the recovered event once by event ID and ignore older projection versions.
- [ ] When a Garage job spans multiple days, the integration fixture produces one notification per authorized transition and none for unchanged state.
- [ ] When Garage links a job to a Retail invoice, only the registered issuer can submit that invoice and an unresolved issuer prevents both products from sending it.
- [ ] When notification delivery fails, the originating sale, payment or job remains committed and the product displays the messaging failure separately.

## Consent, withdrawal and cancellation

- [ ] When the recorded permission identifies Sankrav, the correct merchant, normalized recipient, purpose, notice, source and valid capture time, the worker can authorize the matching request if every other check passes.
- [ ] When a request supplies only an invoice phone number or an unresolvable consent reference, the worker blocks the message before media upload or submission.
- [ ] When consent is stale, future-dated, withdrawn or associated with another recipient, purpose, application or merchant, the worker rejects the request with a safe reason.
- [ ] When a product attempts to grant consent for another product or change the content of a previously processed consent event, the service rejects the update and preserves the original evidence.
- [ ] When a verified inbound STOP arrives without a narrower scope, the service blocks subsequent messages to that recipient across Retail and Garage even when the dashboard is unavailable.
- [ ] When a configured localized stop phrase arrives with permitted case or whitespace variations, the service recognizes the complete phrase and suppresses the next scheduled retry.
- [ ] When a verified opt-out button identifies an authorized narrow scope, the service suppresses that scope and leaves independent permissions unchanged.
- [ ] When a reply contains a stop phrase only as part of an ambiguous sentence, the service routes it to restricted support without guessing a merchant or sending an automated reply.
- [ ] When an inbound message has a forged signature or belongs to a different sender, the service leaves the customer's permission unchanged.
- [ ] When a verified stop cannot be durably recorded, the webhook withholds successful acknowledgement and the service can process the redelivery without losing the withdrawal.
- [ ] When the same stop event is delivered repeatedly, the service records one effective withdrawal and a duplicate cannot invalidate a later legitimate renewal.
- [ ] When an old opt-in arrives after a withdrawal with a newer transport timestamp, the previous consent remains ineffective.
- [ ] When the customer explicitly renews Garage appointment permission after a sender-wide stop, a new matching appointment can proceed while Retail invoices remain suppressed.
- [ ] When a stop commits during attachment preparation, the final check prevents the message POST and the service schedules unused media for cleanup.
- [ ] When a payment cancellation reaches the worker before the related reminder, the stored cancellation prevents the late reminder from being submitted while an eligible receipt remains unaffected.
- [ ] When Retail voids or credits a transaction before a pending reminder is authorized, the worker suppresses the obsolete reminder and records the relevant cancellation.
- [ ] When Garage reschedules an appointment and cancellation events arrive out of order, the old occurrence remains blocked and the independently authorized replacement can be sent once.
- [ ] When an obsolete reminder reaches its deadline while deferred, the worker records expiry without making a provider submission or consuming a retry.
- [ ] When a cancellation arrives after transmission may have started, the service records the race, retains possible liability, prevents further attempts and makes no claim that the message was recalled.
- [ ] When an operator requests replay after consent withdrawal or transaction cancellation, the worker applies current policy and refuses the obsolete contact.

## Distributed throughput and fairness

- [ ] When two replicas compete for a sender limit of ten submissions in one configured window, no more than ten attempts receive permits across both products in that window.
- [ ] When Retail has a limit of three in a window with spare sender capacity, the combined Retail workers authorize at most three attempts and Garage can still use its available capacity.
- [ ] When one merchant reaches its configured limit, another eligible merchant in the same application continues to obtain permits.
- [ ] When Retail and Garage target the same normalized recipient under a shared recipient limit of one, at most one submission is authorized for that recipient in the window.
- [ ] When any one of the four limits blocks a request, none of the other three counters is consumed for that request and no financial hold is created.
- [ ] When multiple scopes are exhausted, the worker records the latest applicable reset time and rechecks permission, expiry and funding before submission.
- [ ] When Retail remains continuously backlogged and Garage is eligible at every turn under equal round-robin scheduling, Garage receives a turn within two eligible application selections even across a sender window reset.
- [ ] When the limiter becomes unavailable, all replicas defer governed work without falling back to process-local permits or consuming provider retries.
- [ ] When a worker restarts or a quota changes during a window, already consumed capacity remains counted and the next authorization respects the effective limit.
- [ ] When an active sender incident pauses dispatch, neither spare quota nor available budget allows a new submission until the incident is resolved.

## Pricing and budget boundaries

- [ ] When a budget is missing, paused, zero, expired or frozen, the worker blocks new submissions for that application even if another application has funds.
- [ ] When two merchants share a Retail allocation, their combined holds and charges consume the same balance while Garage retains its independent allocation.
- [ ] When a production-style budget is configured in the test harness, email, simulation and separate test-sender activity cannot change that budget.
- [ ] When a caller supplies a cost or balance that conflicts with the trusted price and ledger, the worker uses only the server's authoritative values.
- [ ] When an applicable paid rate is missing, stale, ambiguous or in a different currency, the worker records PricingUnavailable, alerts operations and makes no message POST.
- [ ] When the approved rate, tax or fee policy changes after queueing, the worker reserves the effective amount at authorization and preserves earlier attempts’ original price snapshots.
- [ ] When a verified free delivery is eligible under a positive active allocation, the service still checks consent and all quotas, records zero monetary exposure and presents no division-based message estimate.
- [ ] When an operator submits a negative amount, floating-point money, excess decimal precision, an out-of-range value, wrong currency or overlapping period, the service rejects the input without changing the ledger.
- [ ] When 1,000 distinct eligible requests compete across replicas for ₹100 at ₹0.115 each with no releases and ample quota, exactly 869 reserve ₹99.935 in total, 131 receive BudgetExceeded, ₹0.065 remains and the provider records exactly 869 message POSTs.
- [ ] When exactly ₹0.115 remains and two requests each need ₹0.115, exactly one reserves the remaining amount and the other produces no message POST.
- [ ] When ₹0.11499999 remains and a request needs ₹0.115, the worker rejects the request without rounding the balance upward.
- [ ] When ₹69 has settled and ₹2.30 remains held against ₹100, the authoritative balance shows ₹28.70 available and 249 additional messages at ₹0.115 each.
- [ ] When ₹0.065 remains against ₹100 and the next quote is ₹0.115, the service reports insufficient balance without falsely reporting that the 100% threshold was reached.
- [ ] When differently priced requests race with a cap edit and a second application's traffic, every authorized commitment fits its own locked allocation at the decision instant and every message POST has matching coverage.
- [ ] When preflight already shows inadequate funds for an attachment, the worker records the block without uploading the document.
- [ ] When another worker consumes the last funds during media upload, the final check denies the message, leaves no hold for the denied attempt and schedules unused media for cleanup.

## Submission, delivery and reconciliation

- [ ] When the authorization transaction fails after tentative writes, PostgreSQL rolls back all permit counts, reservation changes, attempt records and financial entries for that operation and the provider receives no message.
- [ ] When database access fails before authorization, the worker retains recoverable work and never calls the message endpoint without a confirmed commit.
- [ ] When a worker loses the commit response or crashes with a committed Submitting attempt, recovery preserves the original hold and makes no automatic second submission.
- [ ] When the provider accepts a message or reports only sent status, the original reservation remains open and settled spend does not increase.
- [ ] When a network timeout or expired worker lease leaves delivery uncertain, the service retains the hold and exposes the unresolved attempt for review.
- [ ] When a provider conclusively rejects an attempt before acceptance, the service releases its hold exactly once even if the rejection is processed again.
- [ ] When a legitimate retry follows a definitive rejection, the worker obtains fresh permission, permits and coverage at the current rate before making another POST.
- [ ] When a verified billable delivery costs ₹0.100 against a ₹0.115 hold, the ledger removes ₹0.115 from held, adds ₹0.100 to settled and returns ₹0.015 to available funds.
- [ ] When the first verified delivery evidence is a read receipt with conclusive billing information, the service settles once and a later delivery event adds no second charge.
- [ ] When verified delivery precedes the HTTP response, the late acceptance merges with the existing evidence without reversing delivery or creating another debit.
- [ ] When the provider reports failure code 131026 after acceptance and later confirms billable delivery, the service retains the conflict and settles the original hold exactly once.
- [ ] When a confirmed free delivery closes a paid reservation, the full held amount becomes available once and settled spend remains unchanged.
- [ ] When delivery is confirmed but billing remains unclear, the product sees delivery while finance sees an unresolved amount until authoritative clarification arrives.
- [ ] When a callback cannot be matched safely to a sender and attempt, the service preserves it for repair without changing an unrelated balance.
- [ ] When duplicate callbacks, replayed projections and a later read describe the same charge, the ledger contains exactly one settlement for that economic event.
- [ ] When a second provider ID suggests an additional physical submission, the service retains both facts for review without charging the original hold twice or discarding the possible extra liability.
- [ ] When monthly renewal occurs at midnight Asia/Kolkata, the new period opens only once, unused funds do not carry forward and an outstanding hold remains assigned to its original period.
- [ ] When an attempt is authorized exactly at a fixed period's exclusive end, that expired period cannot fund the attempt and no automatic renewal is created.
- [ ] When a previous month's message becomes billable after rollover, the service settles the original period and displays the posting date separately without debiting the new allocation.
- [ ] When a verified late charge exceeds coverage, the ledger records the full correction, finance receives an alert and the affected application remains frozen across periods while other applications continue.
- [ ] When a hold exceeds its review deadline, the operator can inspect its age and evidence and the service does not release it merely because time elapsed.

## Management, audit and recovery

- [ ] When an enabled operator reads a budget, the response includes the period, timezone, renewal rule, currency, effective limit, settled amount, held amount, available balance, version, next reset and alert state.
- [ ] When an operator previews a budget change, the service returns the projected balance and renewal impact without writing a financial entry or changing spending authority.
- [ ] When a competing reservation changes the balance after preview, the stale edit fails and the operator must refresh the version before committing a new decision.
- [ ] When an operator lowers the allocation below existing commitments, the service rejects the edit and preserves every existing hold.
- [ ] When an operator applies a one-time credit, only the selected period changes and the next renewal retains its previously approved base.
- [ ] When an operator repeats an identical financial operation after losing the response, the service returns the original receipt without applying the amount again.
- [ ] When an operator reuses an operation ID with different values or omits the required reason, the service rejects the mutation without altering prior entries.
- [ ] When an operator funds an exhausted application, previously rejected messages remain blocked until an authorized review requests a fresh eligibility check.
- [ ] When committed usage crosses 80%, 95% and 100% in a single update, the service records one alert per crossed threshold and repeated processing creates no duplicate alerts.
- [ ] When a release drops committed usage below a threshold and a later reservation crosses it again, the service records one new alert for the new crossing.
- [ ] When an operator pages through the ledger during concurrent postings, each entry in the original snapshot appears once and the cursor cannot retrieve another application's entries.
- [ ] When an operator inspects a financial correction, the immutable history shows the original entry, actor, reason, operation ID, UTC time, before and after values and applicable dispatch and price references.
- [ ] When the nightly verification job rebuilds balances from valid history, the reconstructed allocation, spend and held amounts match the authoritative balances and open reservations at the same cutoff.
- [ ] When an unexplained discrepancy is introduced into a test balance, verification freezes the affected application, alerts operations and permits reopening only after documented repair, clean verification and authorized release.
- [ ] When the dashboard is offline, the worker continues enforcing grants, withdrawals, cancellations, quotas and spending limits and the webhook continues collecting evidence.

## Migration, privacy and release evidence

- [ ] When the migration runs on populated databases with pending outbox rows and ambiguous history, proven records remain recoverable and unknown ownership stays isolated.
- [ ] When incompatible consumers are still active, the deployment keeps cross-application ID reuse disabled until all lookup, fault, batch and cleanup paths are safe.
- [ ] When the recipient matching key rotates, a previously suppressed recipient remains blocked throughout backfill and after retirement of the old key.
- [ ] When cleanup runs past the configured retention window, it removes eligible temporary content while preserving active suppression, unresolved liabilities and necessary replay protection.
- [ ] When an expired command is replayed after its deduplication record has been removed, the original deadline still prevents submission.
- [ ] When reviewers inspect logs, alerts, ledger rows and status events, they find no plaintext phone numbers, message bodies, signed URLs, sensitive filenames, consent artifacts or credentials.
- [ ] When the affected application is disabled during rollback, new submissions stop, other authorized applications remain operational and callbacks continue to resolve existing liabilities.
- [ ] When the previous compatible release is restored against the expanded schema, the service preserves scoped history and cannot bypass authorization or reactivate unrestricted publishing.
- [ ] When the release owner reviews the [verification record](../../phase-4-verification.md), the record includes the commit, environment, test totals, failures, redacted timelines, balance comparisons, rollback outcome and unresolved decisions.

Promotion requires recorded evidence for the applicable checks and resolution of any failure affecting isolation, contact permission, financial conservation or safe recovery. Customer traffic remains disabled pending the separate production launch decision.
