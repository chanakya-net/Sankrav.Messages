# Local MessageBridge stack

Use the [private operator and local receipt instructions](phase-2.md#start-the-local-catalog) for Phase 2. The default Compose stack leaves typed test bindings absent and WhatsApp disabled.

From the repository root, with Docker and Compose v2.20 or later, run

```sh
docker compose up --build -d --wait
```

Compose starts PostgreSQL and RabbitMQ with the delayed-message plugin, applies the worker migrations and waits for the worker to become healthy. The migration container should show `Exited (0)`. No SDK, separate migration command or credentials file is required for local startup. The first build requires network access. Repeating the command picks up source changes and keeps the named data volumes.

| Service | Local address | Local defaults |
| --- | --- | --- |
| Worker | [Readiness](http://127.0.0.1:5280/health/ready) and [liveness](http://127.0.0.1:5280/health/live) | Environment prefix `local`, tenant `local-test` |
| RabbitMQ | AMQP on 127.0.0.1 port 5672, [management](http://127.0.0.1:15672) | `bridge` / `bridge-local` |
| PostgreSQL | 127.0.0.1 port 5436 | `messagebridge_dev`, `dev` / `dev` |

All host ports bind to loopback. Override port variables in a local `.env` using [.env.example](../.env.example). The database and broker initialize their users only on first startup. Development credentials are for this local stack only.

```sh
docker compose ps -a
docker compose logs --tail 60 migrate worker
curl -fsS http://127.0.0.1:5280/health/ready
docker compose exec postgres psql -U dev -d messagebridge_dev -c 'SELECT * FROM "__EFMigrationsHistory";'
docker compose exec rabbitmq rabbitmqctl list_queues name consumers messages
```

Use `docker compose down` to stop the stack and retain data. Avoid `down -v` when retaining receipts or pending work.

WhatsApp defaults to Disabled. Startup never publishes a test request. The [sample](../samples/MessageBridge.SampleClient/README.md) submits an explicit command. The [Phase 1 runbook](phase-1.md) describes isolated Meta testing. Automated integration tests create their own containers.
