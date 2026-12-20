# Reporting, monthly close and launch controls

[Verification and release record](phase-5-verification.md) · [Governed cutover](phase-4.md) · [Delivery recovery](phase-3.md)

## Bring reporting online

1. Complete the governed cutover. Inventory pending producers, retry and fault queues, history and recovery jobs. Quarantine records whose owner or transport cannot be established. Keep the product outbox in its own database. Back up the worker database and apply migration `20261219195656_ReportingAndClose` as its migration owner before starting the new readers or authorization code.
2. Use separate existing PostgreSQL login roles without inherited application or DDL privileges. From the repository root, with the target database already selected, run `psql -v projector=mb_projector -v reader=mb_reader -f scripts/db/report-permissions.sql` as owner. Check effective grants, including inherited roles. Keep one trust boundary per database.
3. Configure `Reporting__Database__Host`, `Port`, `Database`, `Username` and `Password` under that same prefix for the worker projector. Configure the corresponding `Reporting__Reader__` keys for Admin. The dedicated reader is required in MetaLive. The pools are limited to two and three connections respectively. Keep the regular application connection for governance and audit. Share a protected Admin key ring among replicas of the same scope.
4. Set `Reporting__Enabled=true` on the worker for continuous refresh. The default is off. Use the same Utility environment, WhatsApp mode and WABA as the source. To backfill or recover with the projector account, run the following from a Release build.

```sh
dotnet run --project src/MessageBridge.Worker -c Release --no-build -- reports --rebuild
```

The command exits without starting message consumers. Retry a busy rebuild when the current refresh completes. Check the checkpoint generation, as-of time, outstanding changes and scoped counts against source before accepting the result. A failed transaction retains the previous generation and change notices. Incremental updates also stop on mismatched processing ownership. Investigate the scoped dispatch and processing record before retrying. Never empty the change table manually. Normal refresh processes up to 1,000 changes per transaction, polling every five seconds when caught up. Superseded rows are eligible for pruning after 20 minutes. A stale report cannot authorize a send or change an allocation.

## Operator workflow

Use a named Admin session for `/v1`. Writes require the anti-forgery cookie and `X-CSRF` header. Product credentials stay on product routes. Register a configured binding through `POST /v1/applications/{app}/register` with a short `reasonText`. Inspect `GET /v1/applications` and `GET /v1/audit`. Provision broker credentials outside Admin.

Overview and Usage and history count governed dispatches once and provider evidence by physical message. A read implies delivery and send. Contradictory evidence remains visible. The submission view attributes late outcomes to the original request. The event view groups by local event day. Dates use Asia/Kolkata. Always compare funds against the full allocation period.

[Template Managers](operator-roles.md) use only `/v1/summaries/{area}` for overview, applications,
usage and exceptions. An unavailable projection is a service interruption. Keep restricted sessions
away from message lists, exports, budgets and the audit log.

As Admin use `GET /v1/usage`, `/v1/messages`, `/v1/messages/{guid}` and `/v1/messages/export` with the same selection. Filter with `application`, `tenant`, `correlation`, `revision`, `market`, `status`, inclusive `from` and `to`, `events` and `order` (asc or desc). The default is the current business month. Use at most 93 days, 200 rows per page (default 50) and 10,000 rows per CSV. Narrow larger exports. Keep the returned snapshot for related reads and the cursor for the next page. Tokens bind the operator, scope and filter predicates for 15 minutes. Snapshots retain the original business dates across midnight and allow new page sizes and sort orders. A cursor pins the order and resumes by submission timestamp, dispatch and event day. Use either a snapshot or a cursor on a history request. Restart the search after expiry. Treat exports as restricted records.

## Close a month

Use synthetic JSON until finance approves a provider format. Replace the example account with the configured WABA. Use an empty application string for an account-wide comparison. Supply only safe references and unique line keys.

```json
{"account":"123","application":"retail","month":"2026-01-01","revision":1,"currency":"INR","reference":"example-1","lines":[{"key":"base","amount":100}],"discount":5,"adjustment":2,"tax":18,"total":115}
```

1. POST to `/v1/statements/preview`. ₹100 base less ₹5 discount plus ₹2 adjustment and ₹18 tax gives ₹115 payable. Compare the base against posted spend. A ₹100 ledger leaves zero variance. Review estimates and pending holds separately. Account-level evidence supports only internal estimates for merchants.
2. POST the same body to `/v1/statements`. Repeating identical content is safe. Changed evidence requires a higher revision. The statement and any required freeze commit together. A failed import must be retried. A variance or pending coverage blocks the application across periods, or the shared scope for account-level evidence.
3. Inspect `GET /v1/statements`. For ₹103 attributable base against ₹100 posted, investigate ₹3. With confirmed evidence, preview an original-period correction linked to its original posting. Save the reason and source, retaining the same operation ID across retries. Keep the original estimate intact. Use a new statement revision if the provider corrected its evidence.
4. Resolve holds and allocation deficits. POST `{"reasonText":"Finance verified the corrected posting"}` to `/v1/statements/{id}/release` for the latest revision. Release rechecks the ledger and coverage. Verify the actor and release time. A clean replacement alone leaves earlier freezes in place. The finance.freezes gauge counts distinct application and month pairs within the sender scope. The finance.variance gauge uses the latest revision for each frozen pair, so variance can reach zero before release.

## Live controls

Leave sending disabled until the [release record](phase-5-verification.md) is approved. Never use the test greeting or a legacy command for a live transaction.

- Require `Utility:Environment=production`, `Utility:Rules:Enabled=true` and no migration application. Under `MessageBridge:WhatsApp` use `Mode=MetaLive`, `GraphVersion=v25.0`, matching `Live:Account` and `WabaId`, matching `Live:Sender` and `PhoneNumberId`, and empty test allowlists.
- Supply distinct worker send-token and digest-key environment references via `TokenEnvironmentVariable` and `DigestKeyEnvironmentVariable`. Admin uses `Live:CatalogTokenVariable`. Isolate the webhook verification token and signing secret. Verify actual provider permission boundaries and rotation before approval.
- A release requires `Live:Enabled`, a nonempty `Live:Release` matching the independent worker variable `MESSAGEBRIDGE_LIVE_RELEASE` and a time-limited `Live:Approvals` entry with exact Application, Tenant, Revision GUID, ConsentRef, MessageId and Until timestamp. Pin the approved template in the command. Recheck consent, access, grant, sender, funding and a fresh explicit Utility market rate with tier and source. Live rate fee and tax fields must be zero. Keep live resend closed.
- Verify signed callback persistence and product status publishing with `Delivery:Publish` enabled. Unknown outcomes retain coverage pending review. Do not replay an uncertain submission.

## Monitor and stop

Chart worker readiness separately from provider outcomes. In New Relic, verify exported names against the collector. Start with `SELECT percentile(provider.duration, 95) FROM Metric FACET outcome TIMESERIES` and `SELECT latest(report.age), latest(report.lag), latest(delivery.outbox.oldest), latest(dispatch.due.age) FROM Metric TIMESERIES`. Alert on absent telemetry as well as bad samples.

| Signal | Response |
|---|---|
| Unauthorized contact, credential rejection or open sender incident | Stop immediately, page on-call, preserve evidence and verify access |
| Provider latency, error codes or throttling, continuous queue growth for 10 minutes | Inspect broker depth, due age, outbox binding and provider availability before changing capacity |
| Signature failures, quarantined callbacks, delivery.callbacks.aged above zero (15 minutes), conflicts or unknowns | Check subscription and sender identity, inspect saved facts and use recovery preview |
| Paused templates or rising withdrawal lag | Review approval and consent propagation before permitting new sends |
| report.age over 60 seconds or negative, rising report.lag | Check projector credentials, oldest change and checkpoint, then retry refresh |
| finance.variance, finance.freezes, ledger divergence or unexpected held funds | Notify finance and investigate original-period evidence before release |

Correlate receive, submit and status spans using trace context. Keep raw payloads, signed links, phone numbers, secrets and documents out of logs. Keep message and merchant identifiers out of metric dimensions. Exercise both alert and recovery notification paths in isolation.

For wrong recipient, duplicate, unexpected cost, suppression failure or overdue callback, stop affected submissions, retries and linked publishing. If scope is uncertain, stop the shared sender. With Admin unavailable an authorized incident operator can use the following in psql with verified `scope` (environment:mode:WABA) and `sender` (phone number ID). Record the incident owner, reason and time externally. Code 0 denotes a manual stop here.

```sql
BEGIN;
SELECT pg_advisory_xact_lock(hashtextextended(:'scope', 0));
INSERT INTO sender_incident ("Id","Scope","Sender","Code","Opened")
VALUES (gen_random_uuid(), :'scope', :'sender', 0, now()) ON CONFLICT DO NOTHING;
SELECT "Id", "Opened" FROM sender_incident
WHERE "Scope" = :'scope' AND "Sender" = :'sender' AND "Resumed" IS NULL;
COMMIT;
```

Verify an open incident and zero new submissions. Revoke the release switch across workers and inventory calls already in flight. Preserve signed callbacks, withdrawals, cancellations, holds and audit records. Quarantine incompatible work before restoring compatible binaries with outbound traffic disabled. Keep the expanded schema. Run `reconcile --dry-run` and `reconcile --preview DISPATCH_ID` on the worker, verify status and ledger evidence, then use the audited recovery controls. Require fresh approval and a successful internal canary before broadening scope.
