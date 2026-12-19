# WhatsApp delivery and recovery

**Local test scope.** Apply DeliveryInbox, DeliveryRecovery, DeliveryHardening and DeliveryMaintenance in order before starting updated services. Customer traffic remains disabled. The [MetaTest guide](metatest.md) covers isolated sender setup and the existing Send once workflow. Starting the callback service does not subscribe a Meta app or authorize a test send.

## Required cutover procedure

Pause new producers and drain outstanding sends, retries and callback processing before applying DeliveryHardening. Wait for pending receipts, check held and unmatched work with an operator, and record unresolved requests for manual reconciliation. Drain existing publication queues, stop the old processes and take a consistent database backup. Do not proceed while in-flight requests still require automatic downstream notification.

DeliveryHardening marks every existing dispatch as historical. A callback received after migration can still change a historical timeline, but it cannot generate a product status event for that dispatch. Confirm the legacy set before restarting producers. DeliveryMaintenance adds a creation timestamp independent of the publication retry deadline and indexes maintenance queries. Check migration duration and disk headroom on a populated copy first.

## Follow a request

Sign in to Admin and open **Delivery history**. Filter by exact request ID, application, merchant, UTC request date, template revision, delivery state or conflicting evidence. Select **View timeline**. From Templates, **Check status** also offers the timeline after the worker stores a scoped dispatch. Only the initiating account can see its MetaTest requests. Unscoped historical greetings do not receive an inferred delivery state.

- **Completed** describes worker execution. **Accepted** means a provider receipt exists. **Sent** still leaves delivery unconfirmed.
- **Delivered** and **Read** require authenticated evidence. Keep the failure fact when a later delivery contradicts it. Repeated delivery notifications do not add another delivery.
- **Unknown** means submission may have occurred. Use **Exceptions and audit** to check missing receipts and aged unmatched or quarantined callbacks. Match only by verified sender and provider ID or a known opaque reference. Do not assign a callback by phone or timestamp.
- **Preview recovery** records an actor-bound preview valid for five minutes. **Record review** adds an audit entry without changing delivery. Exclude customer details and secrets from reasons. If evidence changes, review a fresh preview.

## Local webhook service

The standalone MetaTest Compose file enables projection. Callback intake is a separate optional profile. Keep the app secret and a distinct verification token in the private test environment as `MB_WEBHOOK_SECRET` and `MB_WEBHOOK_TOKEN`. These are separate from the outbound access token. Never print the resolved Compose configuration. The webhook container receives no messaging token, recipient or product key. The local database account is shared for development only.

After the isolated database has migrated, start the receiver from the repository root.

```sh
docker compose --env-file .env.metatest -f docker-compose.metatest.yml --profile callbacks up -d --build webhooks
curl -fsS http://127.0.0.1:5190/health/ready
```

Compose maps callbacks to loopback port 5189 and probes to loopback port 5190. Only this local profile enables `Webhook__LocalHttp`. Container port 8091 serves probes at up to three requests per second. To move it, set both `Webhook__ProbePort` and the corresponding listener in `ASPNETCORE_HTTP_PORTS`. Restrict it to the probe network. Each listener rejects the other listener's routes.

### Required controls for external ingress

Keep `Webhook__LocalHttp=false` and automatic ASP.NET Core forwarded headers disabled. Choose one TLS configuration.

- **Terminating proxy** — the image listens internally on HTTP ports 8080 and 8091. Set `Webhook__TrustedProxies__0` to the immediate proxy IP or a dedicated IPv4 or IPv6 CIDR such as `192.0.2.0/28` or `2001:db8:1::/64`. Use successive indices for additional peers. Use the network base address and a nonzero prefix. Only include addresses controlled by the terminating proxy. A shared workload subnet would let unrelated workloads assert client identities. Block direct access to 8080. The trusted proxy must replace incoming forwarding headers with a single `X-Forwarded-Proto: https` and a single `X-Forwarded-For` containing the verified client IP. Other peers and header chains are rejected.
- **Direct TLS** — leave the proxy list empty. Set `ASPNETCORE_HTTP_PORTS=8091` and `ASPNETCORE_HTTPS_PORTS=8443`. Mount a server certificate and configure the Kestrel default certificate path and password through the deployment secret store. Forwarded headers do not establish client identity in this mode.

Before enabling the route, verify per-client rate limiting at the edge, source address isolation, query and body log redaction, a restricted database identity and GET/POST routing only for `/webhooks/whatsapp`. The receiver limits bodies to 1 MiB and allows 100 requests per second per IPv4 address or IPv6 /64 per instance. Test separate clients behind the proxy. Block rollout if traffic shares one bucket or a caller can supply its own identity. Set `MB_CALLBACKS=true` for the Admin indicator only after wiring and verifying the subscription.

Check the GET challenge, an authenticated test callback, the inbox match and the resulting timeline independently. An invalid signature returns 403. Oversize and malformed signed requests return 413 and 400 respectively. Durable duplicates return 200. A database failure returns 503. Signed unrecognized events stay quarantined. Template notifications schedule catalog lookups and cannot publish a revision.

## Reconcile without submitting

With the same environment, sender and database settings as the worker, run one bounded batch. Neither command starts consumers, publishes to the broker or calls Meta. The dry run rolls back its transaction. Apply can update delivery projections and queue status events for later publication. Avoid running against a live projector when comparing counts between runs.

```sh
dotnet run -c Release --project src/MessageBridge.Worker -- reconcile --dry-run
dotnet run -c Release --project src/MessageBridge.Worker -- reconcile --apply
```

Each batch checks up to 100 due inbox items and 100 changed dispatches. Unmatched items become eligible for another lookup after ten seconds. An unresolved item appears in exceptions after fifteen minutes. The command reports work items, not a count of customers or physical deliveries.

## Switches and safeguards

| Setting | Behavior |
|---|---|
| Worker `Delivery__Enabled` | Enables projection and the associated background jobs. Off unless explicitly enabled, including by the MetaTest Compose file. |
| Worker `Delivery__Publish` | Enables publication for bound applications only. Configure an isolated broker and application permissions first. Unbound application events stay unsent. |
| Worker `Delivery__Retries` | Enables the utility retry scheduler in simulation only. Tests inject explicit temporary refusals. Ordinary simulation succeeds without network access. MetaTest never retries a confirmed send automatically. |
| MetaTest Admin `MB_ENABLE_RESEND` | Off by default. Enables linked confirmations for eligible uncertain hello_world test greetings only. The confirmation can send a real message. Require separate authorization and verified test recipient. |

Temporary refusal codes 130429 and 131056 qualify for the simulated schedule when no acceptance ID exists. The delays are one, five and thirty minutes with up to fifteen seconds of jitter. Honor a longer provider wait and stop at expiry. Recheck pinned content, file, template, sender, grant, policy and existing evidence before each attempt. The fourth refusal parks the request. Timeouts and ambiguous results do not enter this scheduler.

A linked greeting requires a fresh preview, reason and explicit duplicate-risk acknowledgment. The server rechecks eligibility before broker publication and again at the worker. Inspect both request IDs in the original timeline. An ambiguous publish remains Unconfirmed. Never publish it again to resolve uncertainty. Attachments, links, changed recipients, child requests and expired messages cannot be resent through this action.

A credential, permission or sender rejection opens a sender incident. Repair the underlying issue and verify a separately authorized external canary. The Admin resume action records the operator's attestation and reason. It does not perform the canary or replay blocked requests.

## Product integration and rollback

A status event and the effective state change commit atomically. Delivery to the broker is at least once. Follow the [consumer contract](contracts.md#whatsapp-delivery-status) and check queue permissions before enabling publication. Inspect the oldest pending outbox row and the projection lag during an outage.

For rollback, first stop submissions, linked publishing and scheduled retries. Preserve authenticated intake. If projection is faulty, disable the worker job, retain the database and restore compatible readers. Do not drop the evidence tables or replay send commands to rebuild history. Reconcile due items before resuming. Use the shadow comparison before a rebuild. Stop all active projectors for a stable comparison. Keep callback intake running and reconcile pending inbox items afterward.

## Repair and rebuild

Use `reconcile --preview DISPATCH_ID` to inspect one scoped dispatch. Admin shows the same evidence counts, current and proposed status and any blocker under **Preview recovery**. The verified repair action requires a reason and a current preview. It recomputes status using recorded facts and records the decision. It cannot submit a message or assign an unmatched callback.

For a scoped rebuild, run the first command below and inspect the correction count before applying. Apply commits in pages of 100. Both rebuild modes default to 30 minutes. Set `Delivery__RebuildTimeoutMinutes` to a whole number from 1 to 1440 for larger scopes. Other reconcile commands retain the one-minute timeout. A busy dispatch stops a rebuild. Inspect earlier pages and repeat the comparison after any interruption. Unchanged states retain their product version and produce no event. The migration marks pre-cutover rows as historical and suppresses notification for those rows. Historical holds without verified evidence display **Unverified**.

```sh
dotnet run -c Release --project src/MessageBridge.Worker -- reconcile --rebuild --dry-run
dotnet run -c Release --project src/MessageBridge.Worker -- reconcile --rebuild --apply
```

## Key custody and retention

The MetaTest worker stores its Data Protection ring in the private `worker-keys` volume. For other environments configure `Delivery__KeyDirectory` on persistent storage shared only by replicas in the same trust boundary. Secure the volume and backups. Each utility binding has a positive `KeyVersion` and `KeyVariable`. For rotation, keep the former key in a separate environment variable and map its version through `PreviousKeyVariables` until outstanding payloads expire. Missing keys block the retry.

When processing history cleanup is enabled, each sweep removes a bounded number of published events and scheduled template notifications older than 30 days, plus expired unlinked previews. It keeps matched evidence, unresolved joins, audit decisions and unpublished events. Archival of resolved message facts and audit decisions requires an agreed retention period and a rebuild baseline.

## Publication and monitoring

Workers claim at most 50 events at a time and skip rows held by other publishers. A dispatch's next version waits until all lower versions have a recorded acknowledgment. Workers release database locks before contacting RabbitMQ. Claims expire after one minute. A graceful shutdown gets a separate ten-second window to persist confirmations. A crash between broker acceptance and the database update can still replay an event. Consumers must deduplicate by event ID and ignore stale projection versions.

Set `OTEL_EXPORTER_OTLP_ENDPOINT` on the receiver and supply authentication through the deployment secret store. Verify that the collector receives only metrics from this pipeline. Inspect `webhook.responses` by numeric `status` for malformed requests (400), bad verification or signatures (403), ingress or route rejections (404), oversized payloads (413), throttling (429) and storage failures (503). Alert on a sustained rise in 404s with a drop in successful callbacks. Check the listener port, immediate peer, forwarding headers and TLS configuration. Probe paths are excluded from these counts. Track `webhook.quarantined` for signed quarantine items received, including repeat deliveries.

The worker exports `delivery.projection.duration`, `delivery.errors` and `delivery.published`. It samples the following gauges every 15 seconds. Use the maximum across replicas serving the same scope, since they share a database.

- Use the `delivery.incidents.opened` counter for new incidents. Only the worker that inserts the incident increments it. Use `delivery.incidents.open` above zero to detect an ongoing pause after a restart. Group by environment and configured sender, suppress repeats until resolution, and confirm the resume audit entry.
- Investigate `delivery.callbacks.aged` above zero for unmatched callbacks outstanding for at least 15 minutes.
- Compare `delivery.outbox.depth` and `delivery.outbox.oldest` (seconds since event creation) against the expected drain rate. Both include only unpublished events for configured application bindings, including delayed retries. Check publication switches and broker access before replaying anything.
- Monitor `delivery.outbox.unbound` separately. It counts retained unpublished events without a configured application binding. Check unexpected growth against test traffic and missing bindings. Adding a binding can make retained events eligible for publication, so confirm the intended consumer before enabling it.

Verify the alert destination and recovery notification before promotion.

## Remaining promotion work

The local implementation does not provision a public callback domain, deploy cloud identities, configure Meta subscriptions or modify product repositories. Verify the external route, real provider evidence, device behavior, product consumption, load, retention and operational alerts before promotion. Keep production disabled.

See the [local verification record](phase-3-verification.md) for the test boundaries and reproducible load command.
