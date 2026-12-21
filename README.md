# MessageBridge

The [Phase 3 runbook](docs/phase-3.md) covers delivery history, signed callbacks, status publication and controlled test recovery.

The [Phase 2 guide](docs/phase-2.md) covers the private local operator dashboard, shared utility templates, typed publisher, attachment registry, product links and rollback. See [local verification](docs/phase-2-verification.md) before enabling any test assets.

WhatsApp and email confirmation messaging service built with .NET 11, RabbitMQ, and PostgreSQL.

## Quick Start

### Prerequisites

- **.NET 11 SDK (11.0.101 or a later 11.0.1xx patch)** (required)
- **Git** (required)
- **Node.js 24.15+ (24.x) and Bun 1.4.5** for the [Angular Admin client](src/frontend/admin/README.md) and Admin host tests
- **Docker & Docker Compose** (optional, for local application development; integration tests use Testcontainers)

### Running Tests

**Unit tests** use the compiled dashboard for the Admin host tests. Run from the repository root.

```bash
bun install --frozen-lockfile --ignore-scripts
bun run build
dotnet test MessageBridge.UnitTests.slnf -c Release
```

**Integration tests** (Testcontainers-backed, ~35–50 seconds, requires Docker):

```bash
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj -c Release
```

### Build and quality checks

Pull requests and pushes to main run read-only validation. CI builds the solution, samples, packages
and container images, tests the code, measures coverage and scans images. It publishes no releases
and deploys to no environments. Historical infrastructure and runbooks remain for reference.

See [**Testing Guide**](docs/testing.md) for complete instructions, coverage validation, single-test filters, and CI behavior.

### Local Development Setup

Configure the isolated Sankrav Account issuer, exact named HTTPS origin, trust and package restore using
[Identity federation](docs/federation.md). From the repository root, start the Angular dashboard,
Admin API, PostgreSQL, migrations, RabbitMQ and worker together.

```sh
docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml up
```

Open [Templates](https://messages.sankrav.test:5187/templates) and select **Continue with Sankrav Account**.
Admin accounts require independent approval. An approved Admin can invite Template Managers from
**People and access** by email. In local simulation, open [Mailpit](http://127.0.0.1:8125) for the
single invitation email and its verification code. Invitation acceptance, MFA and both automatic Identity receipts complete
manager access. See the [role cutover and invitation runbook](docs/operator-roles.md) before upgrading.

Use `docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml up --build -d --wait` to rebuild after source changes and wait for readiness in the background.
The migration job exits successfully. The four long-running services stay healthy.
The Admin API simulates template operations and the worker keeps WhatsApp dispatch disabled.
See [local development](docs/local-development.md) for operator access, ports and shutdown.

For a separate real test sender, see [MetaTest setup and Send Test Message](docs/metatest.md).
The simulation stack stays isolated from MetaTest.

## Architecture Overview

```text
┌─────────────────────────────────────────────────────┐
│  Application Code                                   │
│  └─ IMessageBridgePublisher (DI)                    │
└─────────────────────────────────────────────────────┘
           │
    ┌──────▼──────┐
    │  Publisher  │  (DI registration, routing key setup)
    └──────┬──────┘
           │
    ┌──────▼──────────────────────────┐
    │  Transport Layer                │
    │  ├─ Direct Mode                 │
    │  │  └─ MassTransit/AMQP         │
    │  └─ Outbox Mode                 │
    │     ├─ Database Outbox Table    │
    │     └─ Async Dispatcher         │
    └──────┬──────────────────────────┘
           │
    ┌──────▼──────────────────────────┐
    │  RabbitMQ                       │
    │  ├─ Endpoint exchanges           │
    │  ├─ WhatsApp Queue              │
    │  └─ Email Confirmation Queue    │
    └──────────────────────────────────┘
           │
    ┌──────▼──────────────────────────┐
    │  Worker Service                 │
    │  ├─ Message Handlers            │
    │  ├─ Health Checks               │
    │  └─ Observability               │
    └──────────────────────────────────┘
```

## Documentation

- **[Testing Guide](docs/testing.md)** — Unit tests, integration tests, Testcontainers, coverage validation, CI behavior
- **[Local Development](docs/local-development.md)** — Docker Compose setup for application development, service verification
- **[Identity Federation](docs/federation.md)** — Sankrav Account registration, operator approval and recovery
- **[Message Contracts](docs/contracts.md)** — Protobuf definitions, versioning, breaking-change checks
- **[Publisher Guide](docs/publisher.md)** — Direct & outbox modes, registration, usage examples
- **[Sample Client](samples/MessageBridge.SampleClient/README.md)** — Complete working example (direct & outbox)
- **[Operations](docs/operations.md)** — Health checks, retries, error queues, idempotency, cleanup
- **[Archived deployment notes](docs/deployment.md)** — Container configuration, CloudAMQP setup, secrets, production decisions

## Publishing Messages

### Direct Mode

Register a MassTransit RabbitMQ bus with publisher confirmations and start it before publishing. Use the same prefix as the worker.

```csharp
services.AddMessageBridgePublisher(opts =>
{
    opts.DefaultTenantId = "local-test";
    opts.EnvironmentPrefix = "local";
    opts.ExchangeName = "messagebridge.commands";
    opts.WhatsAppRoutingKey = "whatsapp.send";
    opts.EmailRoutingKey = "email.confirmation";
});

var publisher = serviceProvider.GetRequiredService<IMessageBridgePublisher>();

await publisher.PublishWhatsAppMessageAsync(new SendWhatsAppMessageRequest
{
    TenantId = "local-test",
    PhoneNumber = "+1234567890",
    TemplateId = "hello_world",
    LanguageCode = "en-US"
});
```

### Outbox Mode

For durable intent, register the publisher above plus the product context and outbox services.

```csharp
services.AddDbContextFactory<AppDbContext>(opts => opts.UseNpgsql(...));
services.AddMessageBridgeOutboxPublisher<AppDbContext>(opts =>
{
    opts.BatchSize = 100;
    opts.Concurrency = 4;
    opts.PollIntervalMilliseconds = 500;
    opts.MaxRetryAttempts = 3;
    opts.RetryDelayMilliseconds = 50;
    opts.RetryBackoffMultiplier = 2.0;
    opts.CleanupEnabled = true;
    opts.CleanupRetentionHours = 24;
    opts.CleanupBatchSize = 500;
});
```

Messages are written to the outbox table atomically with your business transaction, then dispatched asynchronously by a background worker.

## Key Features

- **Typed API** — request DTOs validated before publish
- **Multi-tenant** — tenant ID required on every publish call
- **RabbitMQ** — direct and EF outbox paths share typed command routing
- **Protobuf contracts** — versioned, breaking-change detected at build time
- **Built-in retries** — exponential backoff with configurable limits
- **Idempotency** — reuse the same business message ID across retries
- **Observable** — structured logging, distributed tracing, health endpoints

### Provider delivery status

WhatsApp supports Disabled, Simulated and allowlisted MetaTest modes. MetaLive remains locked. Email stays simulated. See [Phase 1 verification](docs/phase-1.md) for provider evidence, rollback and retention.

## Important Security Notes

⚠️ **Credentials & Secrets**

- **Never commit credentials** to version control (`.gitignore` protects `.env` files)
- **Local development** uses placeholder credentials (`bridge/bridge-local` for RabbitMQ, `dev/dev` for PostgreSQL)
- **CloudAMQP credentials** → use a secrets provider (e.g. Azure Key Vault, Kubernetes Secrets, environment variables)
- **Credential rotation** → update secrets in your provider; running instances must restart to pick up new values
- **No credential logging** — the framework never logs connection strings, tokens, or sensitive payload data

The [deployment notes](docs/deployment.md) describe the previous production configuration.

## Project Structure

```text
├── src/
│   ├── MessageBridge.Contracts/          # Protobuf definitions
│   ├── MessageBridge.Domain/             # Business logic (dependency-free)
│   ├── MessageBridge.Application/        # Use cases & handlers
│   ├── MessageBridge.Infrastructure/     # RabbitMQ, PostgreSQL, outbox
│   ├── MessageBridge.Publisher/          # Public NuGet package
│   └── MessageBridge.Worker/             # Hosted Worker Service
├── samples/
│   └── MessageBridge.SampleClient/       # Example usage (direct & outbox)
├── tests/
│   ├── MessageBridge.*.Tests/            # Unit tests per module
│   └── MessageBridge.IntegrationTests/   # End-to-end tests
├── docs/                                 # Developer & operations guides
├── docker-compose.yml                    # Local dev services
├── MessageBridge.sln                     # Solution file
└── README.md                             # This file
```

## Building & Testing

### Build

```bash
dotnet build MessageBridge.sln
```

### Run All Tests

```bash
dotnet test MessageBridge.sln
```

### Run Tests by Category

```bash
# Unit tests only
dotnet test tests/MessageBridge.Domain.Tests/MessageBridge.Domain.Tests.csproj --filter Category=Unit --logger "console;verbosity=detailed"

# Integration tests only (requires a running Docker daemon; Testcontainers starts its own services)
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj
```

### Run the Sample Client

```bash
dotnet run --project samples/MessageBridge.SampleClient/MessageBridge.SampleClient.csproj
```

### Documentation Validation

```bash
markdownlint README.md docs/*.md samples/MessageBridge.SampleClient/README.md
lychee README.md docs/*.md samples/MessageBridge.SampleClient/README.md
```

Use the markdown and link checks above before publishing doc-only changes.

## Commands Reference

| Command | Purpose |
| --- | --- |
| `docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml up --build -d --wait` | Start the local stack |
| `docker compose down` | Stop services |
| `docker compose ps` | Check service status & health |
| `dotnet build MessageBridge.sln` | Compile all projects |
| `dotnet test MessageBridge.sln` | Run all tests |
| `dotnet publish src/MessageBridge.Worker -c Release` | Build worker for deployment |
| `buf lint` | Check protobuf contract syntax |
| `buf breaking --against '.git#branch=main'` | Detect breaking contract changes |

## Troubleshooting

**Build fails with "project not found"**
→ Ensure Docker Compose is running: `docker compose ps`

**RabbitMQ management UI unreachable**
→ Check container: `docker compose logs rabbitmq`

**PostgreSQL connection timeout**
→ Wait 10–15 seconds for health check, then retry. Check logs: `docker compose logs postgres`

**Tests fail with "address already in use"**
→ Ports 5436, 5672, 15672, 5280 in use. Run `lsof -i :5436` (macOS/Linux) or `netstat -ano | findstr :5436` (Windows)

## Contributing

- Follow [Clean Architecture](https://blog.cleancoder.com/uncle-bob/2012/08/13/the-clean-architecture.html)
- Keep modules focused & dependency-free where possible
- Always write tests before implementation (red → green → refactor)
- Verify contract changes: `buf breaking --against '.git#branch=main'`

## Package Distribution

**MessageBridge.Publisher** is published to a private NuGet feed. See [Deployment](docs/deployment.md) for feed configuration.

## Next Steps

- [Set up local development](docs/local-development.md)
- [Review message contracts](docs/contracts.md)
- [Run the sample client](samples/MessageBridge.SampleClient/README.md)
- [Deploy to production](docs/deployment.md)

## License

See [LICENSE](LICENSE) file.
