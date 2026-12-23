# Sankrav Messages

Sankrav Messages is a messaging service for products that need to send WhatsApp messages and email confirmations. It provides a typed publisher for product applications, a queued delivery worker, and an operator dashboard for managing templates, delivery and access. Products choose their recipients and supply their messages or links.

## Features

- **Messaging integration:** typed .NET publisher and versioned Protobuf contracts, with direct RabbitMQ publishing or an EF Core outbox for transactional delivery.
- **WhatsApp templates and delivery:** manage utility templates and product access, submit messages, inspect delivery history and process provider callbacks.
- **Reliability:** retries, idempotency, recovery tools, health checks and observability.
- **Operations:** dashboard reporting, application and budget controls, and delivery monitoring.
- **Operator access:** sign-in and MFA through Sankrav Identity, with locally controlled Admin and Template Manager permissions and invitations.

WhatsApp delivery supports disabled, simulated and allowlisted MetaTest modes; MetaLive remains locked. Email delivery is simulated. The local simulation does not send real WhatsApp messages.

## Dependencies

- [Sankrav Identity](https://github.com/chanakya-net/Sankrav.Identity) provides the shared Sankrav Account, authentication, MFA and invitation services. Sankrav Messages maintains its own product access and operator roles. The Admin host uses [Identity SDK 1.1.0-preview.10](eng/identity-packages.md) from the local feed. Run `sh eng/verify-identity-feed.sh` before restoring.
- **PostgreSQL** stores application state, delivery records and the outbox. **RabbitMQ** transports messages to the worker.
- **Meta WhatsApp Cloud API** and an approved test sender are required for real MetaTest delivery. MetaTest setup requires the appropriate provider credentials and an isolated test environment.
- Development requires the **.NET 11 SDK** pinned in `global.json`, **Node.js 24.15+ (24.x)**, **Bun 1.4.5**, and **Docker with Compose**. Integration tests use Testcontainers. Buf is used for Protobuf checks.

## Run locally

Use the file-based setup below for local development. The [Identity Publisher guide](eng/identity-publisher.md) covers runtime credentials, isolated simulation, verification-only approval and rollout checks. Both modes require MFA. The current SDK is a CI candidate pending official release.

The dashboard uses a separate local Sankrav Identity instance, a named HTTPS origin and scoped credentials. In the Sankrav Identity checkout, prepare the simulation first:

```sh
export IDENTITY_PROJECT=identity-simulation
export OPERATOR_IDENTITY_DIRECTORY="$HOME/.local/share/sankrav-messages-simulation/identity"
bash scripts/dev/setup-local-https.sh
docker compose -p "$IDENTITY_PROJECT" -f docker-compose.yml --profile https up -d --build --wait
python3 scripts/dev/prepare-messaging.py "$IDENTITY_PROJECT" sim "$OPERATOR_IDENTITY_DIRECTORY"
```

With the same environment variables, from the Sankrav Messages repository root:

```sh
sh eng/verify-identity-feed.sh
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml up --build -d --wait
```

Configure local name resolution for `accounts.sankrav.test` and `messages.sankrav.test` to reach the local Identity and Sankrav Messages hosts, and trust the constrained CA created by Identity in the test browser. Enroll MFA for the synthetic account. Open [the local dashboard](https://messages.sankrav.test:5187/templates) and sign in with a synthetic Sankrav Account. The migration job should complete successfully; the Admin, worker, PostgreSQL and RabbitMQ services remain running. A first sign-in creates a pending request. An independent deployment administrator must verify the person and approve the request for the exact scope; access opens after sign-in and the Identity link and history-protection receipts are committed. From the Sankrav Messages root, inspect and approve with:

```sh
# Use the pending request, verified alias, exact scope, deployment actor and reason.
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml exec -T admin dotnet MessageBridge.Admin.dll identity-pending
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml exec -T admin dotnet MessageBridge.Admin.dll identity-approve "$REQUEST" "$ALIAS" "$SCOPE" "$DEPLOYER" "$REASON"
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml exec -T admin dotnet MessageBridge.Admin.dll identity-work
```

For the default simulation the scope is `local:Simulated:` when no WABA is configured. Sign in again after approval. PostgreSQL listens on loopback port 5436, RabbitMQ on 5672 (management on 15672), the worker on 5280 and Admin on 5187. Local defaults are `dev`/`dev` for PostgreSQL and `bridge`/`bridge-local` for RabbitMQ. These defaults are for local development only. Copy `.env.example` to a private `.env` and pass `--env-file .env` before the `-f` arguments to override them. To stop while retaining volumes:

```sh
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml down
```

For an isolated real-message MetaTest setup, run `./eng/configure-metatest.sh` from the repository root and provide the test WABA and phone-number IDs, verified consenting recipient, and a suitably scoped temporary Meta token. In the Identity checkout, use `python3 scripts/dev/prepare-messaging.py "$IDENTITY_PROJECT" metatest "$OPERATOR_IDENTITY_DIRECTORY"` with a different private output directory for MetaTest. Configure the separate `messages-metatest-web-local` registration and its trusted `messages-meta.sankrav.test` origin. Simulation approval does not carry over. Start with `docker compose --env-file .env.metatest -f src/docker/docker-compose.metatest.yml -f src/docker/docker-compose.identity-metatest.yml up --build -d --wait`. The dashboard is at `https://messages-meta.sankrav.test:5188/templates`. Sending a test is an explicit action and can deliver a real message.

## Build and test

From the repository root:

```sh
sh eng/verify-identity-feed.sh
(cd src/frontend && bun install --frozen-lockfile --ignore-scripts && bun run build)
dotnet restore src/backend/MessageBridge.sln
dotnet build src/backend/MessageBridge.sln -c Release --no-restore
dotnet test src/backend/MessageBridge.UnitTests.slnf -c Release
```

The frontend build supplies the static assets used by the Admin tests. For the frontend checks and Docker-backed integration tests:

```sh
(cd src/frontend && node --test quality/*.test.mjs && bun run lint && bun run test && bun run test:ui)
DOTNET_ENVIRONMENT=Test dotnet test src/backend/tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj -c Release
(cd src/backend && buf lint)
```

The browser suite uses mocked API responses and requires Playwright Chromium; install it with `(cd src/frontend && bun x playwright install chromium)`. Integration tests start isolated PostgreSQL and RabbitMQ containers and require Docker. For coverage and architecture checks run `bash eng/verify-coverage.sh`, `python3 scripts/quality/dependencies.py`, `python3 -B scripts/quality/test_dependencies.py` and `bash scripts/quality/test-analyzer.sh`.

## Repository layout

```text
src/backend/   .NET solution, projects, tests, sample and Buf configuration
src/frontend/  Angular workspace, frontend tooling and browser tests
src/docker/    Local Compose configurations
eng/           Build, identity feed and deployment tooling
```

See the [sample client](src/backend/samples/MessageBridge.SampleClient/README.md) for publisher examples.
