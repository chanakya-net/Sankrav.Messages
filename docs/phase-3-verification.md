# Phase 3 local verification

This record covers local code and synthetic data on the Phase 3 branch. Review it alongside the [acceptance criteria](implementation-plan/phase-3-delivery-and-recovery/acceptance-criteria.md) and [operator runbook](phase-3.md). A passing local test does not authorize real traffic.

## What the checks establish

| Area | Local evidence | Remaining release evidence |
|---|---|---|
| Webhook ingress | The standalone host checks exact signed bytes, duplicate headers, chunked and declared body size, challenge parameters, cache headers and TLS. A local ARM64 image served a synthetic challenge over direct TLS with a temporary certificate, kept probes on a custom port and omitted the test token from logs. TestServer exercised trusted and untrusted proxy peers, rejected header chains and verified IPv6 /64 partitions. | Confirm TLS, trusted network routing, source address isolation, redacted upstream logs and a restricted database identity at the external ingress. |
| Storage and projection | Disposable PostgreSQL databases exercised the migrations, batch insert, matching, duplicate replay, conflicting evidence, boolean work marker and receipt recovery. Tests cover multiple accepted IDs and a late parent delivery while an operator holds the submitted child row. The callback waits until projection can lock both dispatches. | Rehearse cutover on a populated copy and verify the intended historical scope. Legacy requests are excluded from new product events. |
| Recovery | Tests cover retained waiting work during sender pause, old-key lookup, lost keys, expired requests, changed files and grants, transient refusals, held evidence and a late receipt after lease recovery. A new service provider recovered a protected value from disk only for the same purpose. | Verify persistent key custody on deployed replicas. The automatic retry path is limited to simulation. A real MetaTest confirmation still permits one send. |
| Product status | Two concurrent claimers acquired disjoint batches of 50 events. A newer version remained blocked until confirmation of the previous version. Cancellation and transport failure tests retained earlier acknowledgments. The isolated RabbitMQ test verified application queue isolation. | Validate broker permissions, consumer-side scope checks, deduplication and version ordering in each product. |
| Admin | Tests cover filter limits, tied timestamps, masked destinations, actor scope, stale previews, required reasons, review, verified repair and duplicate-risk acknowledgment. Desktop and mobile browser scenarios use mocked HTTP responses. They check a single refresh on tab return and the confirmation after resuming a sender. | Verify the deployed Admin, worker and receiver together with a signed callback and a consenting recipient. |
| Operations | Tests cover missing views with retained event versions, cleanup after a transient failure and late evidence after migration of populated tables. Meter listeners verified status and quarantine counters, one opening signal per incident, aged callbacks and bound outbox age and depth and a separate unbound count. Tests exercised exact proxy addresses, IPv4 and IPv6 subnets, rejected ingress counts and probe exclusion. A second PostgreSQL session verified that a waiting scheduler respects a committed refresh decision. | Exercise rollback at deployment scale, agree retention of resolved facts and audit decisions, and validate alert routing. |

## Local results on 19 December 2026

The Release builds passed. The suites passed 661 .NET unit tests and 89 integration tests. The earlier UI run passed 8 Angular tests and 44 browser tests. No UI code changed in this review. Combined .NET coverage reached 97.3% of lines and 93.9% of branches.

| Two-worker measurement | Observed |
|---|---|
| Distinct requests delivered without conflicts | 9,000 of 9,000 |
| Provider calls by worker | 4,500 each, with no duplicate posts |
| Publication span at 10 requests per second | 899.9 seconds |
| Callback acknowledgment at the 95th percentile | 1.9 ms |
| Publication to attempt at the 95th percentile | 9.9 ms |
| RabbitMQ status events | 9,542 confirmed, one claim each |
| Time to drain after publication | 0.233 seconds |

Both latency measurements met the local targets of one second for callback acknowledgment and five seconds for publication to attempt. The two hosts shared one machine with other builds and tests. Each used a test allowance of 1,200 attempts per minute in place of the usual 60. Completion is polled at 200 ms intervals. A request may generate several status events as the timeline changes. These figures describe the local pipeline with a simulated provider. The full run used the Release application code after the claim and confirmation refactor, ingress and telemetry changes, catalog scheduling fix and worker tracking cleanup. Only tests and documentation changed after that build.

## Reproduce the two-worker check

Run from the repository root with .NET 10 and Docker available. The normal integration suite sends 30 synthetic requests in this test. The command below selects the longer run. The fixture creates disposable PostgreSQL and RabbitMQ containers and two worker hosts. A recording HTTP handler substitutes for the provider. It submits a signed callback to the in-process ASP.NET Core test server before returning an acceptance receipt. The test uses generated credentials, a synthetic destination, a unique broker prefix and an isolated application binding. Both workers enable `Delivery:Publish`.

```sh
DOTNET_ENVIRONMENT=Test MB_PHASE3_LOAD=full dotnet test tests/MessageBridge.IntegrationTests \
  -c Release --filter FullyQualifiedName~DeliveryLoadTests --logger "console;verbosity=detailed"
```

The publisher targets one request every 100 milliseconds for 9,000 requests. Test-only rate limits allow unthrottled attempts. The queue measurement begins immediately before the publisher call and ends at the recorded start of the provider attempt. Callback latency includes signature verification, parsing and database commit through the test server. Drain time runs from the end of publication until all views report delivery without a conflict and every outbox event has a recorded broker acknowledgment. The assertions require one accepted attempt per distinct request, participation by both workers and a callback for each request. The final checks require exactly one claim per outbox event and a matching RabbitMQ queue depth. The test does not measure public network latency, a real device or product consumer lag.

## Operational checks before promotion

- In New Relic, verify the [receiver and worker metrics](phase-3.md#publication-and-monitoring), including incident and backlog signals. Check a publish outage against the oldest unpublished row and restore the route before retrying. A publication retry must preserve the original event ID.
- Investigate a sender pause immediately. Review the opening code, repair credentials or permissions, verify a separately authorized canary and record the resume reason. Confirm that no expired request is replayed.
- Investigate callbacks still waiting after 15 minutes. Compare the sender and provider identifiers through authorized diagnostics. Never infer a recipient match from a phone number or time alone.
- Test the alert destination and record acknowledgment and recovery times. No external monitoring rules or recipients were changed by local verification.
