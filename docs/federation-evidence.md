# Messaging federation verification

20 December 2026 UTC · Local ARM64 release candidate · **Promotion on hold**

The local exercise used the Messaging tree containing this record, based on main
`e6ca9dca3511fa6625b96c1e54b90815c73d1c38`. Identity ran from
`a7b4ab739de1973a27107bcc369375bf4485adf3` on top of platform completion `0a4473c`.
The .NET 11 SDK packages came from `a91849f`, version `1.1.0-preview.4`.
[Exact artifact hashes](../eng/identity-feed/SHA256SUMS) and the [operator runbook](federation.md)
are part of the release record. Packages and images remain local. No hosted release or registry publication occurred.

## Environment and scope

The provider ran Host, Worker, PostgreSQL and test sinks. Messaging used its own PostgreSQL,
RabbitMQ, Worker, Angular and two Admin replicas. The browser used the named .test origins with
the two test public keys pinned. Service calls used the test CA. The operator had a synthetic verified
account, TOTP and a separately approved local alias in the default simulation scope with an empty WABA.
No customer data, external sends, real MetaTest or MetaLive credentials were used.

The new provider schema ends at `20261220170000_RegistrationServiceAdmission`.
Messaging moved from `20261219195656_ReportingAndClose` through six additive migrations ending at
`20261220021422_IdentityLogoutRetentionIndex`. Test setup preserved the original operator ID and exercised
legacy rows, reapproval, competing requests, scoped tombstones and lease recovery on PostgreSQL.

## Checks and limitations

Pass applies to the local check described. Blocked means some required evidence in the corresponding
Identity integration acceptance cases remains open. All deployed repetitions and owner approvals are outstanding.

| Criteria | Status | Observations and reproducible checks |
| --- | --- | --- |
| A01, A06 | Pass locally | All 19 existing targets were already .NET 11 on main. Release builds, analyzer checks, provider SQL applied twice, local migration and native runtime checks passed. |
| A02 | Pass locally | Identity `scripts/dev/verify-sdk.sh` restored the sample from a clean package cache. The adapter brought in Client and Contracts without EF or server dependencies. |
| A03, A04 | Blocked | Offline source mapping and SHA verification passed in clean restore and Docker. Hosted CI, independent publication and a second fully operated relying party remain open. |
| A05 | Blocked | All three producer packages built without SDK dependencies. Complete the producer inventory and replay customer-compatible archived outbox fixtures before release. |
| B01, B05 | Pass locally | ManagedRegistrationWorkflowTests and AdmissionPublicationRegressionTests check disabled registration, publication, explicit shutdown and authoritative admission with notifications off. |
| B02 | Blocked | Real HTTPS login, private delivery and public receiver 404 passed. Repeat certificate faults through hosted ingress. |
| B03, B04 | Pass locally | Provider separation, rotation and denial tests plus SDK validation and refresh concurrency tests passed. |
| C01, C05–C08 | Pass locally | Unapproved user, deployment approval, pending link, protection receipt and subsequent dashboard admission passed. OperatorFederationTests, AdmissionGuardTests and IdentityWorkRetryTests cover generation changes and late receipts. |
| C02–C04 | Pass locally | SDK, AttemptStoreTests and FederatedBoundaryTests exercise tab and browser binding, invalid token evidence, replay, expiry and CSRF. |
| C09, C10 | Blocked | Local scope, masking, browser and logging checks passed. Complete the second WABA and isolated MetaTest matrix and deployed telemetry review. |
| D01–D04 | Pass locally | SessionEvidenceTests, PolicyCatalogTests, AccessBoundaryTests and real browser cookies cover expiry, status age, stream gaps, endpoint classification and CSRF. |
| D05–D07 | Pass locally | Audit without proof returned 403. Altered input returned 403. Two concurrent uses of a valid proof on different replicas returned exactly one 200 and one 403. Transaction guard and revocation tests passed. |
| D08, D09 | Pass locally | Browser phase 2 and phase 5 passed template changes, cross-tab sign-out, mobile navigation, drill-down, budget changes, CSV and audit. UI tests also cover stale dialogs and cancelled requests. |
| E01–E03 | Pass locally | Stage6StatusAndSignalsIntegrationTests, SDK receiver tests and IdentityInboxTests cover bounded status, unframed HTTP bodies, signed payloads, retry and conflicts. |
| E04–E07 | Pass locally | Reconciliation, quarantine, event schema and logout-pair suites passed. A real signed delivery invalidated a live browser session. |
| E08–E10 | Blocked | Local logout and retry, recovery fencing and PostgreSQL lease expiry passed. Rehearse prolonged loss, full backup recovery and multi-product logout with the target infrastructure. |
| F01–F03 | Blocked | Migration and producer isolation tests passed. Repeat on a representative populated backup, exercise outages under load and obtain isolated MetaTest evidence. |
| F04–F06 | Blocked | Local two-replica tests and smoke measurements below. Full performance workload, alerting, rollback drill, target image attestations and signed approval remain open. |

Claude reviewed the milestones and follow-up fixes. Gemini reviewed the integration and provider.
Follow-up work covered lock isolation, bounded transport, proof cancellation, quarantine and retry,
issuer and subject binding, MFA and passkey lifecycle, stale closure requests and service continuity.
These reviews do not confer operational approval.

## Performance evidence

A healthy event-path exercise created 1,000 synthetic provider sessions per run with one Retail
and one Messaging binding each. Six senders called the provider termination endpoint for Retail.
The end-to-end timer started before the request. Polling local revoked flags every 160 ms plus database
and process overhead gives upper bounds. This measures signed event consumption independently of
per-client logout. Each run observed 1,000 of 1,000 local denials within 30 seconds.

| Run | Issue time (s) | API p95 (ms) | Local p50 / p95 / max (s) |
| --- | ---: | ---: | --- |
| 1 | 1.796 | 16.27 | 0.14 / 0.23 / 0.25 |
| 2 | 2.329 | 20.84 | 0.18 / 0.32 / 0.42 |
| 3 | 4.331 | 74.69 | 0.19 / 0.33 / 0.52 |

After draining, 3,005 local reports matched 3,005 provider receipts, with a continuous stream and no
quarantine. Separate browser checks observed 401 after central sign-out, including 528 ms on the final
query implementation. This is a small simulation. Dispatch throughput, 50 active sessions, the proposed
three 15-minute mixed runs, deployed peaks and independent rollback sign-off remain unverified.

### Warm browser reads

Chromium fetched and decoded `GET /v1/session` sequentially over local TLS. Each of the six paired
runs below used 1,500 reads per build after 100 warmups per build. Each cell gives p50 / p95 / p99
in ms. Same host, two isolated databases, one synthetic session per build. Results include network,
browser and JSON decoding overhead. A small difference can be within the browser timer resolution.

| Pair | Main | Candidate |
| --- | --- | --- |
| 1 | 0.9 / 1.2 / 1.5 | 1.0 / 1.4 / 1.6 |
| 2 | 0.9 / 1.2 / 1.5 | 1.0 / 1.4 / 1.9 |
| 3 | 0.8 / 1.2 / 1.4 | 0.7 / 1.2 / 1.5 |
| 4 | 0.8 / 1.2 / 1.5 | 0.8 / 1.2 / 1.5 |
| 5 | 0.8 / 1.2 / 1.4 | 0.9 / 1.2 / 1.5 |
| 6 | 0.8 / 1.1 / 1.5 | 0.8 / 1.2 / 1.5 |

The initial 300-read smoke had median p95 of 2.1 ms on main and 3.5 ms on the candidate.
Combining permissions and continuity, then opting in to bounded preparation on direct local connections,
gave 1.5 and 1.8 ms in a quieter three-pair run. With the compiled EF query, six-pair median p95 was
1.2 ms on each build. Pairs 1 and 2 still missed the proposed 10% limit. Compiling caches query structure
only. No identity decision or account state is reused.

An earlier fixed-order version of the [browser harness](../tests/browser/session-latency.mjs) also ran during image builds and
integration tests. Main p95 was 10.2, 3.1, 4.0, 1.5, 1.5 and 1.4 ms. Candidate p95 was 5.1, 5.5,
2.0, 1.4, 1.6 and 1.2 ms. This noisy sample is retained to show variability. These results cannot
establish compliance with the proposed sustained performance gate.

The final harness alternates the leading build. The six paired runs below followed completion of
the test suite. Median p95 was 2.6 ms on main and 2.0 ms on the candidate. Pairs 3 and 5 missed
the proposed limit. No request failed in either six-pair sample.

| Alternating pair | Main p50 / p95 / p99 (ms) | Candidate p50 / p95 / p99 (ms) |
| --- | --- | --- |
| 1 | 1.1 / 2.6 / 3.2 | 0.9 / 1.3 / 1.5 |
| 2 | 1.1 / 3.4 / 4.2 | 1.0 / 1.9 / 3.0 |
| 3 | 1.1 / 2.6 / 3.4 | 1.5 / 3.5 / 4.4 |
| 4 | 1.2 / 2.8 / 3.6 | 1.1 / 1.6 / 2.1 |
| 5 | 1.0 / 1.7 / 2.1 | 1.1 / 2.1 / 2.7 |
| 6 | 1.2 / 2.6 / 3.5 | 1.2 / 2.7 / 3.5 |

## Local verification results

- Main passed 760 unit and 172 integration tests, 13 frontend tests and 50 browser tests.
  The first baseline run rejected the simulated broker URI outside the Test environment.
  The complete rerun with `DOTNET_ENVIRONMENT=Test` passed. The production TLS requirement is unchanged.
- Messaging passed 914 unit tests and 177 integration tests. Combined line coverage was 97.4% and
  branch coverage was 93.4%. Both the separate unit gate and all per-assembly gates passed.
  Both repositories passed .NET formatting checks.
- Identity passed 540 .NET tests with 92.6% handwritten line coverage. All measured assemblies exceeded
  90%. The provider migration script applied twice and the runtime grants check passed.
- Messaging Angular production build and lint passed, as did 22 frontend tests and 88 Playwright tests.
  The real simulation ran separately using `tests/browser/phase2.mjs` and `phase5.mjs`.
- First-start validation passed with a fresh named volume and a read-only root. The native runtime image
  checks passed for all four Messaging images. The production Admin image seeded the migrated database.
- Trivy 0.77.0 with its 19 December 2026 UTC database reported zero high or critical findings in each
  of these local ARM64 images after the Ubuntu updates and removal of BusyBox from local Admin.
  The scanner warned that Alpine 3.25 was absent from its EOL list. Rebuild with refreshed base layers
  and rescan each target architecture before release. IDs are local image configuration hashes.

| Image | SHA-256 |
| --- | --- |
| Messaging Admin | `2e0821f8423dc200a6edc996fddff0a5d78f552f15b84f9e94c6153fc5395b82` |
| Messaging Worker | `53ac42a2892c75f671b5bb08ea22a921d3d34130f331f6fff2dd2586e2f7f346` |
| Messaging Webhooks | `5ae1d54d258ec1f109e57bcf28e986b41af80caaa64651b2fa5b27660bfba1e5` |
| Messaging migration | `29f2f31147aa9c395157cdb013e2f70f32174cdc8f6995121c4260ffca393d0a` |
| Messaging local Admin | `f60a5958c9fbd323cc07910a5bd05694395e1a7590372931fac6e2f3005b57ce` |
| Identity Admin | `b4d3e252279618ac94c07beea5e749aed8b38090371bc50f689fbfd231298b0c` |
| Identity Host | `a9b2ba9feedc44c12c12fece7ebfd73f19069ed1c9be09b1c5e673d9b3175799` |
| Identity Worker | `ae9ed7a5c1344f341e078af29f7f5c8b7470d5ccc3dc1f63a9dab1906968a44f` |
| Identity migration | `c37b8af147e7438a731da6fd7ee731e54154cd5b8b03ffbfce9b08bf5bda0258` |
