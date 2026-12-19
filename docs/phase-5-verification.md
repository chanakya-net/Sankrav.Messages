# Phase 5 verification and release record

**Decision — hold customer traffic.** Local engineering evidence covers synthetic traffic only. No provider, finance, privacy or on-call sign-off is implied. Deployment automation and Azure resources are separate work.

## Compatibility

The integrated base is `f7c0a1824c599428a3cd4b62793eb6fb4d2c07ef` (PR 82). Changes since the plan baseline `d64c3e2` include the restricted producer and verification updates. Keep the restricted producer in the path.

| Component | Compatibility and sequence |
|---|---|
| Contracts, Publisher, Publisher.EntityFrameworkCore | Existing governed wire format and product outbox schema. No new package version required for reports. Live commands must pin a revision. |
| Database | Upgrade from GovernedRecovery to ReportingAndClose first. Preserve previous schema, scoped identities and ledger. |
| Worker, Admin and Webhooks | Use a matched build and scope. Older authorization code cannot enforce statement freezes. Keep sends off during version changes. |
| Angular | Ship with the matching Admin API. Verify any fallback UI against that API before restoring access. |

## Local evidence on 19 December 2026 UTC

- .NET SDK 10.0.303, Release solution build clean. 738 unit tests passed. Combined coverage was 94.5% lines and 90.2% branches. Each project cleared 93% lines.
- 172 Docker integration tests passed, including advisory lock contention, incremental ownership mismatch rollback and execution of the reporting permissions script against PostgreSQL. No pending EF model change. Buf lint and breaking checks passed against the exported main schema.
- Frontend lint, production build, 11 tests and both Chromium journeys passed. The 360-pixel journey covers keyboard navigation, six screens, product drill-down, CSV download, merchant switch, budget preview, cancellation, save and audit. The browser suite also verified stale snapshot retention after a failed refresh, user activity on product switch, statement freeze, replacement and explicit release in local simulated account 123.
- Admin tests cover midnight in India, chronological paging, snapshot reuse across sort and size changes, HTTP 410 expiry, and CSV acceptance at 10,000 rows and rejection at 10,001.
- PostgreSQL fixtures in `ReportingTests` allocate ₹0.230 to Retail and ₹0.345 to Garage. Four requests result in three provider calls, three reads implying delivery, ₹0.230 and ₹0.115 settled respectively. Earlier snapshot counts survive late reads. No additional calls result from rebuild. Another fixture checks preview, replay, duplicate keys, conflicting revisions, product freeze, independent Garage traffic and manual release.
- A populated migration and injected rebuild failure preserved prior rows and outstanding changes. A competing PostgreSQL advisory lock now rejects an explicit rebuild. A separate local custom-format dump restored to a fresh database retained the ₹0.230 allocation and ledger entry. Rebuild with a dedicated projector and browser checks with a separate report reader succeeded on the restore.

## Synthetic pilot

With Docker, the pinned SDK and the delayed exchange plugin configured as in [testing](testing.md), run from the repository root.

```sh
MESSAGEBRIDGE_PILOT=full dotnet test tests/MessageBridge.IntegrationTests -c Release \
  --filter FullyQualifiedName~PilotTests --logger "console;verbosity=detailed"
```

The initial 10/s run took 15 minutes and 0.112 s. All 9,000 inputs, attempts, mock submissions and projected deliveries were accounted for. Processing record creation to first attempt p95 was 187.706 ms. Signature verification through durable inbox write p95 was 1.1742 ms. The final drain iteration took 152.1753 ms.

The pilot uses two concurrent worker loops, PostgreSQL, direct governed intake, a mock provider and signed synthetic callbacks. It excludes broker transit, HTTP acknowledgment and separately hosted replicas. The full run preceded the timer, telemetry and callback selection edits. The short 20-input variant passed subsequently. Recheck the final release candidate end to end before accepting deployment latency or capacity.

## Evidence still required

Assign named operations, incident, finance, privacy and release owners. Set the callback deadline and escalation time. Verify retention and cleanup against a restored copy, product queues and replay protection, export saturation, query plans at production volume, complete trace redaction, credential rotation, permission boundaries and notification delivery and recovery. Rehearse prior UI and workload rollback with zero extra contacts. Use the [stop procedure](phase-5.md#monitor-and-stop).

Obtain evidence of sender registration, number, display name, app mode, business verification, approved utility revision, subscription, billing currency, tier, pricing, payment settings, spend approval and authorized recipient. Verify provider statement mapping with finance. Keep simulated and test evidence separate.

Advance only by recorded decision at each step.

1. Verify compatible readers, disabled worker, signed inbox and private access.
2. Rehearse load, provider downtime, failure, incident stops and rollback in isolation.
3. Authorize one internal transaction. Verify receipt, merchant, document revision, returned status and actual cost.
4. Authorize one opted-in Retail merchant transaction. Verify one correct PDF, queued through delivered status, and a separate controlled failure without business reversal.
5. Admit Garage only after independent consent, ownership, allocation and ledger checks.
6. Review actual statements, exceptions, privacy, volume and costs before each expansion.

For every decision record the owner, UTC window, environment, commit, image digests, migration, exact scope, approvals, measured outcomes, redacted evidence references, exceptions, rollback result and explicit go or hold. Leave approval open while provider proof or safety findings are outstanding.
