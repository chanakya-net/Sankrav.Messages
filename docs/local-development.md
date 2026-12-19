# Local MessageBridge stack

Run from the repository root with Docker and Docker Compose 2.20.2 or later.

```sh
docker compose up
```

The first run builds the Angular production bundle inside Docker, starts PostgreSQL and RabbitMQ,
runs migrations and starts the Admin host and worker. No host SDK, Node installation, certificate
setup or manual seed step is needed. The first build requires network access. Use
`docker compose up --build -d --wait` after source changes to rebuild and wait for healthy services.
The migration job should show `Exited (0)`.

## Sign in

Open [Templates](https://localhost:5187/templates). The browser may warn about the self-signed
development certificate. Check that the address is localhost and the port matches `ADMIN_PORT`.
The certificate is generated inside the local container. Compose does not change host trust settings.

On first use with an empty local simulation, sign in as `local-admin`. Read the password in a second terminal.

```sh
docker compose exec -T admin cat /local/initial-password
```

The `admin-local` named volume holds the initial password, TLS key pair and data protection keys.
Only use this setup for local development. Anyone with Docker access can read these files.
Repeated startup preserves the account, session keys and saved revisions. The initial password
file does not track later password changes. If the simulation already has operators, use an existing
login. Startup never resets an existing password or re-enables a disabled operator. For manual
recovery, supply a new 14–256 character password on standard input to
`docker compose exec -T admin dotnet MessageBridge.Admin.dll account local-admin`.
This resets the account and revokes its sessions.

The Admin API uses simulated provider responses and local demonstration templates. The worker keeps
outbound WhatsApp disabled. Product-specific test bindings are opt-in as described in the
[Phase 2 runbook](phase-2.md). The deployment image excludes the local certificate setup and shell.

| Service | Local address | Local defaults |
| --- | --- | --- |
| Admin | [Angular UI](https://localhost:5187/templates) and [API readiness](https://localhost:5187/health/ready) | HTTPS on 5187, local simulation |
| Worker | [Readiness](http://127.0.0.1:5280/health/ready) and [liveness](http://127.0.0.1:5280/health/live) | Environment prefix `local`, tenant `local-test` |
| RabbitMQ | AMQP on 127.0.0.1 port 5672, [management](http://127.0.0.1:15672) | `bridge` / `bridge-local` |
| PostgreSQL | 127.0.0.1 port 5436 | `messagebridge_dev`, `dev` / `dev` |

All host ports bind to loopback. Override port variables in a local `.env` using [.env.example](../.env.example). The database and broker initialize their users only on first startup. Development credentials are for this local stack only.

```sh
docker compose ps -a
docker compose logs --tail 60 migrate admin worker
curl -fsS http://127.0.0.1:5280/health/ready
docker compose exec postgres psql -U dev -d messagebridge_dev -c 'SELECT * FROM "__EFMigrationsHistory";'
docker compose exec rabbitmq rabbitmqctl list_queues name consumers messages
```

Use `docker compose down` to stop the stack and retain data. Avoid `down -v` when retaining receipts or pending work.

WhatsApp defaults to Disabled. Startup never publishes a test request. The [sample](../samples/MessageBridge.SampleClient/README.md) submits an explicit command. The [Phase 1 runbook](phase-1.md) describes isolated Meta testing. Automated integration tests create their own containers.
