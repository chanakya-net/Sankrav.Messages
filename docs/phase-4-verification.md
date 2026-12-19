# Phase 4 verification record

## Build and test boundary

The Phase 4 implementation on `codex/phase-4-isolation-and-budgets` is based on `548288454c9393903c52639a9c6ee28bf2c7d62e`. Local checks ran before the implementation commit. Repeat them in CI against the candidate commit before promotion. See [rollout and rollback](phase-4.md).

The Release build completed with zero errors and zero warnings. It uses .NET SDK 10.0.303 on macOS with Docker, disposable PostgreSQL and RabbitMQ instances, the delayed-message plugin and synthetic credentials. The dispatch concurrency tests run independent worker instances with separate database contexts in the same test process. Broker authorization uses separate restricted principals. The financial tests record calls at the provider submission boundary. There is no customer data, provider HTTP delivery, external billing, tax, carryover or production traffic in the baseline. Separate negative and repricing cases exercise alternative policies.

Run in a clean checkout with the [integration prerequisites](testing.md). Point `MESSAGEBRIDGE_RABBITMQ_PLUGIN` at the locally prepared plugin. Use the exact base commit for the contract comparison.

```sh
export DOTNET_ENVIRONMENT=Test
dotnet tool restore
dotnet build MessageBridge.UnitTests.slnf -c Release
unit=$(mktemp -d)
dotnet test MessageBridge.UnitTests.slnf -c Release --no-build --settings tests/coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory "$unit"
dotnet tool run reportgenerator "-reports:$unit/**/coverage.cobertura.xml" "-targetdir:$unit/report" -reporttypes:XmlSummary
bash eng/verify-coverage.sh --validate-unit "$unit/report"
dotnet test tests/MessageBridge.IntegrationTests -c Release --logger trx
dotnet ef migrations has-pending-model-changes --project src/MessageBridge.Infrastructure --configuration Release --no-build
base=$(mktemp -d)
git archive 548288454c9393903c52639a9c6ee28bf2c7d62e buf.yaml src/MessageBridge.Contracts/protos | tar xf - -C "$base"
buf lint
buf breaking --against "$base"
git diff --check
```

## Local results on 19 December 2026 UTC

| Check | Result |
|---|---|
| Release unit tests | 721 passed across eight projects. No failures or skips. |
| Unit coverage | The standalone unit report passed the existing thresholds with 95.1% line coverage and 92.1% branch coverage. Infrastructure reached 94.1% line coverage and Publisher reached 98.4%. Build before collecting coverage and keep the binaries unchanged throughout the run. |
| Release integration tests | 166 distinct cases passed across two runs. The four migration image cases passed before the disposable broker stalled during user creation. All 162 other cases passed on a fresh broker with the same Release binaries, including both hosted products and all six attachment cases. |
| Migration compatibility | Linux amd64 and arm64 images applied the schema and both rejected invalid credentials. EF reported no pending model changes. |
| Contract and source checks | Buf lint, Buf breaking against the base archive, shell syntax for the producer permission script and Git whitespace checks passed. |

A separate nine-case review run timed out during RabbitMQ fixture startup before any test body ran. The final rerun on a fresh disposable broker passed all nine cases, including the catalog lock, deferred status and stale permit cleanup check.

An early emulated amd64 migration run stalled on the ARM host. The migration test harness now selects portable .NET runtime settings for that combination only. The application image keeps its existing runtime defaults. Bootstrap ownership and sequence grants were corrected before rerunning database tests. The route handler was split to meet the repository coupling limit. The hosted tests use the local simulated environment required by the existing catalog fixture.

## Review regressions

| Finding | Change and regression evidence |
|---|---|
| 1–2 · Withdrawal scope and renewal | `GovernanceTestsPolicy` submits a later withdrawal for a purpose, a merchant and an application. The product reference and the old token both fail. Only a fresh grant acknowledging the combined barrier can proceed. `BudgetTests` retrieves a token over HTTP and verifies rejection for an unknown purpose. |
| 3 · Disabled applications | `BudgetTests` reads an existing status and edits funding after disablement. The product registry now distinguishes financial access from dispatch eligibility. |
| 4 · Digest rotation | `GovernanceTestsReview` retires the old wrapping key before replaying a duplicate and processing a previously suppressed, dormant recipient. `GovernanceTestsRecovery` rotates between rejection and retry. These cases start with the governed schema in this branch. |
| 5–6 · Incidents and envelope overlap | `GovernanceTestsRecovery` resumes the same deferred work after resolving a sender incident. `GovernanceTestsReview` authenticates an old envelope during overlap and rejects it after retirement. |
| 7–8 · Renewal and attachment review | `GovernanceTestsReview` pauses a credited monthly allocation, checks the original renewal and changes it explicitly. `GovernanceTestsMedia` reviews a lost budget race, archives the cleanup receipt and verifies one fresh read and one submission. |
| 9 · Restricted producers | `GovernanceTests` uses the typed publisher and isolated producer credentials with no topology permissions. `GovernanceTestsRoutes` exercises prohibited exchanges and queues. The restricted configuration uses confirmed RabbitMQ publication to a precreated MassTransit endpoint. The unrestricted bus path remains available for legacy configurations. |
| 10 · Projection lag | `GovernanceTestsRecovery` attempts a retry before projection closes the earlier hold, checks the encrypted payload survives, then projects and retries with fresh pricing and permission checks. |
| 11–12 · Contention and clock | Dedicated dispatch, projection and maintenance loops isolate provider I/O. Budget locks are per application. PostgreSQL supplies time for ready work, contact recording, rechecks and authorization. One intermediate withdrawal test used the host clock and intermittently supplied a future timestamp. Its evidence now uses database time. |
| 13 · Admin outage | The two hosted restricted publishers deliver encrypted cancellation events through the worker with no Admin host. Control events and utility envelopes use separate authenticated encryption contexts. |
| 14 · Merchant mapping | `GovernanceTestsReview` exercises a positional body field, an alternative body name and a positional header. Each rejects a substituted merchant. |
| 15 · Status, reconciliation and maintenance | `BudgetTests` covers status before projection and missing budgets. `GovernanceTestsReview` verifies correction attribution, orphan detection on a frozen account, mixed webhook batches and cancellation purpose. `GovernanceTestsCutover` inspects both compatibility indexes before contraction. Validate deployment-specific audit sinks and telemetry consumption during staging. |

## Follow-up review

| Area | Verification |
|---|---|
| Mandatory routing | With a restricted principal and an exchange with no bound queue, the original publisher already raised `PublishException` for both utility and control messages. RabbitMQ.Client 7.1.2 tracks publisher confirmations and handles mandatory returns without a custom event subscription. `GovernanceTestsRoutes` checks `IsReturn`, an unpublished outbox row with unchanged encrypted payload and a scheduled retry. |
| Product scope and metadata | After binding a queue, the test reads the broker properties and JSON headers for tenant, trace, correlation and message IDs. A product-wide withdrawal is allowed with a tenant allowlist. Wildcard grants, partial product wildcards and unrelated merchants are rejected. |
| First permission | `GovernanceTestsPolicy` starts Garage without contact grants. It obtains a token for its assigned purpose after a sender-wide STOP, records fresh consent, and confirms that Retail stays suppressed. |
| Identity lifecycle | Two first inbound requests use separate PostgreSQL contexts and leave one scope key and two withdrawal facts for the same recipient. During key overlap, reading the existing identity leaves a pending audit row unsaved and the wrapper version unchanged. Explicit rotation writes the new version with the operator audit. |
| Timing and retry | Preparation recovery, expiry review, retry eligibility, retry scheduling and history cleanup use PostgreSQL time. `GovernanceTestsRecovery` restores a legacy request with its matching revision digest and blocks a mismatched revision before another provider call. |
| Budget verification | `GovernanceTestsReview` adds an uncovered attempt before, inside and after the allocation. A later charge takes the balance negative. Repeated verification retains the ledger mismatch with one freeze posting. `GovernanceTestsFinance` replays a credit using the equivalent India time offset and verifies one posting. |
| Operator and product APIs | `BudgetTests` checks anonymous, authenticated and disabled operator audit entries for rotation. It verifies the projected next eligibility time and the pre-projection states for preparation, suppression, uncertain submission and expiry. |

## Unit coverage follow-up

The first PR run passed the tests and failed the standalone coverage check. The unit suite now exercises scoped permissions, opt-out renewal, pricing, ledger settlement, queue decisions, worker recovery, webhook parsing, migration receipts, restricted routing and metric labels. Unit tests use an in-memory transaction lifetime and a substitute RabbitMQ connection. The integration suite remains responsible for PostgreSQL locking and rollback, actual broker permissions and mandatory returns.

## Payload retention and status query checks

- `GovernanceTestsMedia` checks the ready queue from a separate database context immediately after processing. With the original code, both a withdrawal during upload and a change to the assigned template left the encrypted command in the queue. The tests require immediate deletion for both cases and preserve the separate media cleanup receipt. A lost budget race or unavailable price must retain the command for operator review. The reviewed budget case also verifies removal after successful submission.
- `BudgetTests` checks SQL generated by the Npgsql provider without connecting to a database. The original query selected the destination digest. The regression test requires the state mapping in SQL and excludes both digests and the transaction reference. HTTP tests exercise the projected status and the fallback states, including a scheduled retry and an exhausted retry.

## Redacted timelines and balances

| Scenario | Observed sequence and invariant |
|---|---|
| Retail competition | Two workers drained 1,000 distinct eligible requests at ₹0.115 against ₹100. The stub received 869 calls. The database held 869 attempts and reservations, ₹99.935 held and ₹0.065 available. The remaining 131 requests recorded BudgetExceeded. Garage retained ₹100. |
| Last fraction | Two contenders shared ₹0.115 and only one proceeded. ₹0.11499999 authorized neither request. ₹69 settled and ₹2.30 held left ₹28.70, enough for 249 more messages. ₹0.065 left the last crossed threshold at 95 percent. |
| Duplicates | One hundred copies for a merchant and three independent merchants using the same ID yielded four calls and four holds. Mutating the original destination recorded a conflict. |
| Attachment race | A missing budget blocked file access. A withdrawal, lost grant or competing commitment during preparation prevented submission after the file read. The unused media entered cleanup and the blocked request had no reservation. |
| Transaction failure | A test constraint rejected the hold. Attempts, permit counts, ledger debits, holds and provider calls stayed at zero. Removing the fault and recovering the expired preparation enabled one submission. |
| Uncertain result | The stub timed out after dispatch committed. Duplicate intake saw Submitting. Lease recovery kept coverage and prevented resubmission. A definitive rejection released once. A later eligible retry used the new price. |
| Delivery | A confirmed delivery with unknown billing retained its hold. Reconciliation at ₹0.100 removed ₹0.115 held and returned ₹0.015. Read, free and delayed billing cases exercised duplicate projection and original-period posting. |
| Midnight and repair | Monthly renewal used midnight in Asia/Kolkata and opened once. A charge exceeding available funds froze the affected application. A subsequent ledger mismatch prevented unfreeze. A fixed period stopped at its exclusive end. |
| Migration | A disposable database was reversed, expanded with both compatibility indexes, then upgraded to the final schema. Proven dispatches were recovered. Ambiguous ownership stayed quarantined. The product SQL aborted on unpublished legacy work with the payload intact, then succeeded twice after resolution. |

## Coverage of the 119 checklist statements

Line ranges refer to the [acceptance criteria](implementation-plan/phase-4-isolation-and-budgets/acceptance-criteria.md) as reviewed. Each row describes the exercised scope. Release sign-off requires the additional evidence below. Test classes are in [integration tests](../tests/MessageBridge.IntegrationTests/) and [admin tests](../tests/MessageBridge.Admin.Tests/BudgetTests.cs).

| Lines | Checks and evidence |
|---|---|
| 15–18 | `GovernanceTestsRoutes` checks both products against foreign, default, other-environment and worker exchanges. `GovernanceTestsWindows` exercises inconsistent headers, return addresses, authenticated route mismatch and merchant spoofing. `UtilityRouteTests` exercises encrypted restart and replay. `GovernanceTests` also runs both hosted publishers through RabbitMQ with governance enabled, checking duplicate intake, one reservation and an untouched separate sender allocation. |
| 19–23 | `GovernanceTestsRecovery` changes application, tenant, grant and sender state while queued. `GovernanceTestsMedia` checks document scope, preflight and the final grant check. Catalog and utility validation suites cover supported components and template eligibility. |
| 24–26 | `GovernanceTestsRoutes` checks cross-queue denial. `BudgetTests` exercises scoped status, cursor protection, session checks, disabled actors and CSRF rejection. The product backend remains responsible for authenticating its merchant. |
| 27–28 | `GovernanceTestsCutover` verifies legacy receipt deduplication, unbound producer rejection, missing evidence and quarantine. No legacy request acquires sending authority. |
| 32–36 | `GovernanceTests` and `GovernanceTestsWindows` exercise concurrent duplication, four merchant identities, correlation changes and altered content. The wire contract requires canonical destinations. A separate environment is rejected on the wrong route. |
| 37–40 | `UtilityRouteTests` rolls back the producer transaction and restores an encrypted outbox. `GovernanceTestsCutover` checks repeated business occurrences, concurrent leases and scoped indexes. |
| 41–42 | `DeliveryCallbackTests` and `DeliveryOutboxTests` exercise delayed faults, event identity, recovery and ordered confirmation. Consumer deduplication in each real product remains a deployment check. |
| 43–45 | `GovernanceTestsCutover` models stable Garage job revisions. `GovernanceTestsPolicy` checks issuer authority. Product UI, accounting transactions and days-long workflows are represented by synthetic commands and outbox boundaries only. |
| 49–52 | `GovernanceTestsPolicy` exercises missing or invalid evidence, event conflicts, recipient matching, tenant isolation and issuer checks. `BudgetTests` checks product identity. |
| 53–61 | `GovernanceTestsPolicy`, `GovernanceTestsRecovery` and `WebhookHostTests` cover verified inbound handling, signature rejection, wrong sender, exact localized phrases, scoped buttons, support routing, outage, duplicate stops and narrow renewal. |
| 62–68 | `GovernanceTestsMedia` interrupts preparation. `GovernanceTestsPolicy` tests cancellation, replacement and late occurrence handling. `GovernanceTestsRecovery` and `GovernanceTestsFinance` exercise expiry, withdrawal before retry and explicit review after funding. |
| 72–77 | `GovernanceTestsWindows` uses controlled time and separate transactions to exercise the sender, application, merchant and recipient counters. `GovernanceTestsPolicy` checks all-or-nothing consumption and the next permitted window. |
| 78–81 | `GovernanceTestsPolicy` recreates workers and checks fair selection. `GovernanceTestsRecovery` covers transactional failures and a sender incident. An actual fleet outage across a window reset remains a staging exercise. |
| 85–92 | `GovernanceTestsFinance`, `GovernanceTestsRecovery` and `BudgetTests` cover missing and paused allocations, zero funding, stale, ambiguous and foreign rates, revised fees, free quotes and invalid amounts. Authority comes from server configuration. A production sender was never provisioned. |
| 93–98 | `GovernanceTests`, `GovernanceTestsFinance` and `GovernanceTestsCutover` assert the amounts above, mixed market rates, cap edits, separate allocations and recorded submissions. |
| 99–100 | `GovernanceTestsMedia` distinguishes a blocked preflight from the loss of funding after a file read. |
| 104–110 | `GovernanceTestsRecovery` injects failed writes, lost responses and rejection. It compares the durable attempt, permits, postings and stub calls. Lease expiry models a worker loss. |
| 111–119 | `GovernanceTestsFinance` and `DeliveryCallbackTests` cover paid, free and unknown billing, read-first evidence, late acceptance, conflicts, failure code 131026, orphan evidence and replays. Billing amounts below the snapshot require authoritative reconciliation. |
| 120–124 | `GovernanceTestsFinance` checks renewal, fixed expiry, late settlement, deficit, cross-period freeze and hold visibility. The API exposes creation times for aging review. |
| 128–134 | `BudgetTests` and `GovernanceTestsFinance` cover read access, preview without mutation, optimistic concurrency, existing commitments, credits and operation replay. |
| 135–139 | `GovernanceTestsFinance` checks manual review, threshold crossings, rearming, immutable entries and balance history. `BudgetTests` checks concurrent pagination across a protected snapshot. |
| 140–142 | `GovernanceTestsFinance` invokes the same verification routine as the scheduled worker and introduces drift. Worker and webhook tests operate without the admin host. Broker cancellation also runs without the admin host. Alert evidence resides in persisted state and the API. |
| 146–147 | `MigrationTests` and `GovernanceTestsCutover` exercise migration images, populated histories, pending outboxes and downgrade protection. Stopping incompatible binaries is an operational cutover step. |
| 148–151 | `GovernanceTestsPolicy` checks suppression during key overlap and after retirement. `ProcessingHistoryCleanupTests`, `DeliveryCallbackTests`, `GovernanceTestsCutover` and `GovernanceTestsFinance` check retention, expired input and selected redacted outputs. Review deployed logs separately. |
| 152–154 | `GovernanceTestsRecovery` and `GovernanceTestsFinance` check disablement, independent application operation and refused ungoverned intake. The schema reversal used disposable data. Restoring an older binary in a deployed fleet is unverified. |

## Release evidence still required

Keep customer traffic disabled. Repeat the broker checks with the exact producer hosts and deployment credentials, confirm outbox inventories and restore a compatible binary against an isolated expanded-schema backup. Exercise product screens, real merchant access control and consumer-side deduplication during that rehearsal. Review restricted error queues, logs and alert delivery. Confirm owners for support, finance and production onboarding. Obtain separate approval before any real recipient test. The automated results establish local behavior only.
