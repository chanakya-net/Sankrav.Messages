# Local MessageBridge stack

Run from the repository root with Docker and Docker Compose 2.20.2 or later.
Configure the simulation product, credentials, private receivers and named HTTPS trust first using
[Identity federation](federation.md).

```sh
docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml up
```

The first run builds the Angular production bundle inside Docker, starts PostgreSQL and RabbitMQ,
runs migrations and starts the Admin host and worker. The first build requires access to the configured
package source. Identity must be reachable from the browser, Admin and worker. Use
`docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml up --build -d --wait` after source changes to rebuild and wait for healthy services.
The migration job should show `Exited (0)`.

## Sign in

Open [Templates](https://messages.sankrav.test:5187/templates) with a trusted certificate matching
that hostname. Identity's exact callback registration does not accept loopback addresses.

Select **Continue with Sankrav Account** and authenticate using an enrolled synthetic account.
First-time access creates a pending enrollment reference for an independent deployment administrator.
Use the [approved operator procedure](federation.md) for that reference. Sign in again after approval
and committed link/history-protection receipts. The approval binds the central subject to a named local
operator in the configured simulation scope.

The persistent Admin data-protection keys, database and operator mappings survive restarts. The bootstrap
creates synthetic products and templates only. For operator loss or disable, use the deployment-owned
identity procedures, preserving history and separate authority across simulation and MetaTest.
Sign out on this device requests termination of the shared Sankrav session across connected products.
If the provider is unavailable, local access ends immediately and termination retries durably.
Use the Sankrav Account device page for sign-out everywhere.

The Admin API uses simulated provider responses and local demonstration templates. The worker keeps
outbound WhatsApp disabled. Product-specific test bindings are opt-in as described in the
[Phase 2 runbook](phase-2.md). The deployment image excludes the local certificate setup and shell.

| Service | Local address | Local defaults |
| --- | --- | --- |
| Admin | [Angular UI](https://messages.sankrav.test:5187/templates) and [API readiness](https://messages.sankrav.test:5187/health/ready) | HTTPS on 5187, local simulation |
| Worker | [Readiness](http://127.0.0.1:5280/health/ready) and [liveness](http://127.0.0.1:5280/health/live) | Environment prefix `local`, tenant `local-test` |
| RabbitMQ | AMQP on 127.0.0.1 port 5672, [management](http://127.0.0.1:15672) | `bridge` / `bridge-local` |
| PostgreSQL | 127.0.0.1 port 5436 | `messagebridge_dev`, `dev` / `dev` |

Host service ports can remain bound to loopback while the browser and containers resolve the approved named HTTPS origin.
Override transport ports in a local `.env` using [.env.example](../.env.example); the exact Admin origin and callback registration must match. The database and broker initialize their users only on first startup. Development credentials are for this local stack only.

```sh
docker compose ps -a
docker compose logs --tail 60 migrate admin worker
curl -fsS http://127.0.0.1:5280/health/ready
docker compose exec postgres psql -U dev -d messagebridge_dev -c 'SELECT * FROM "__EFMigrationsHistory";'
docker compose exec rabbitmq rabbitmqctl list_queues name consumers messages
```

Use `docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml down` to stop the stack and retain data. Avoid `down -v` when retaining receipts or pending work.

WhatsApp defaults to Disabled. Startup never publishes a test request. The [sample](../samples/MessageBridge.SampleClient/README.md) submits an explicit command. The [Phase 1 runbook](phase-1.md) describes isolated Meta testing. Automated integration tests create their own containers.
