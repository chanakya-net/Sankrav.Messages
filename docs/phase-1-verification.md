# Phase 1 verification · 18 December 2026

Local branch `phase-1-real-send` based on `cb9da33fc4066991f00f178be4b76ef1f74d30f1`. Working tree build using .NET SDK 10.0.303, Release, macOS arm64, Docker 29.8.2, RabbitMQ 4.0 and PostgreSQL 17. CI and cloud rollout were outside this run.

| Check | Result |
| --- | --- |
| Baseline | The private payload exchange had no binding to the typed worker. The real publisher fixture timed out without a processing record. |
| Unit tests | 360 passed, 0 failed, 0 skipped. Combined line coverage 89.2%, branch coverage 81.1%. All project thresholds passed. |
| Integration tests | 64 passed, 0 failed, 0 skipped. Includes real publisher, rollback, concurrent leases, unbound restart, migration images on amd64 and arm64, HTTP fixtures and expired attempt recovery. |
| Contracts and migrations | Buf lint and breaking comparison against main passed. EF detected no pending model changes. Restore drill shell tests passed. |
| Compose | Clean startup and second startup succeeded. Both worker migrations were present. Migration job exited 0. Worker, RabbitMQ and PostgreSQL were healthy. |
| Rollback and safety | Transaction rollback emitted nothing. A simulated request recorded no receipt. The default worker blocked a synthetic outbox request. The isolated MetaTest worker stopped after one submission. The regular stack remains Disabled. |

## Initial Hello World observation

All times below are UTC. The sender matched the supplied test asset and the account listed an approved zero-variable `hello_world` template for `en_US`. The direct sample publisher and isolated production worker used the local broker and migrated PostgreSQL database.

| Time | Observation |
| --- | --- |
| 08:07:37.331 | Attempt started for redacted correlation `0f6ded05…c901`. |
| 08:07:38.402 | One provider ID and acceptance timestamp persisted. Meta returned `held_for_quality_assessment`. |
| 08:08:29 | The developer console later showed a matching failed webhook, error 10 (application permission denied). The submission receipt remains separate from this manual observation. |
| Device | The authorized recipient reported no message. The supplied number matches the sole authorized destination. |
| 08:24 UTC follow-up | The sender was connected with a green rating. The approved utility template had an unknown quality score. Meta returned no analytics data points for the interval. The database still held one attempt, no provider error and no scheduled retry. |

## Separately authorized Order Confirmation test

The new test uses `jaspers_market_order_confirmation_v1` with English (US) and the dashboard's three synthetic body fields. The new build passed 362 unit tests, 16 targeted integration tests and Buf checks. Combined unit coverage was 89.3% lines and 81.7% branches.

| Time | Observation |
| --- | --- |
| 08:34:42.737 | Started one new request with redacted correlation `d04eb43a…4e3a`. |
| 08:34:43.799 | Meta returned a distinct provider ID and `held_for_quality_assessment`. The isolated worker stopped after the receipt was persisted. |
| 08:35:34 | Meta's test console displayed a matching failed webhook with error 10. The recipient confirmed non-receipt. |
| 08:36:54.257 | The recipient authorized another test with a replacement token. The account and sender matched, and both WhatsApp permissions were granted. A new request started with redacted correlation `e9950afe…2f16`. |
| 08:36:55.182 | Meta issued a new provider ID with `held_for_quality_assessment`. The test worker stopped. The recipient reported no message at the first check. |
| 08:37:45 | The replacement token's provider ID matched the failed developer-console webhook. Error 10 again reported that the application did not have permission for the action. The event did not name the missing permission. |

## Independent Postman check

One separately authorized POST through Postman Cloud Agent used the dashboard's Order Confirmation body and the same sender and test recipient, omitting the worker callback field. Meta returned HTTP 200 with a distinct ID and `held_for_quality_assessment`. The final Postman webhook and device delivery were unverified at handoff. The temporary request variable was cleared. This was outside the worker and its attempt table.

**Status at the end of the initial run.** Each attempt was separately authorized. No automatic resends were scheduled. Webhook observations here are manual. The Phase 1 database stores selected receipt fields from the initial API responses.

## Follow-up on 19 December 2026

The recipient confirmed receipt of both Hello World and Order Confirmation sent through MessageBridge
in the test environment. These checks preceded the quality refactor. They establish test delivery only.
The current CI pipeline runs offline provider fixtures and has no promotion or deployment step.

See the [deployment and recovery runbook](phase-1.md).

### Build-only verification on 19 December

The local Release build completed without warnings or errors. Running `bash eng/verify-coverage.sh`
with Docker and the cached RabbitMQ plugin passed 411 unit tests and 65 integration tests with no skips.
Unit coverage reached 97.0% of lines and 91.6% of branches. Combined coverage reached 99.0% of lines
and 95.8% of branches. Each of the seven production projects exceeded 93% line coverage in both reports.
The worker and migration image contracts passed locally for Linux AMD64 and ARM64.
No live Meta requests or deployments were part of this run.
