# Sankrav Messages

Sankrav Messages is a messaging service with an operator dashboard. Existing namespaces, project names and executables use `MessageBridge`. The root README contains setup, run and test commands.

## Architecture and layout

- `src/backend/` contains the .NET solution, projects, tests, sample, NuGet configuration and Buf configuration. `src/frontend/` contains the Bun workspace, Angular Admin UI and browser tests. Compose files are in `src/docker/`.
- `Domain` holds domain rules, `Application` the use cases, and `Contracts` the versioned Protobuf messages. `Publisher` provides direct publishing; `Publisher.EntityFrameworkCore` adds a transactional outbox. Product applications choose recipients and supply messages or links.
- `Infrastructure` implements persistence, transport and provider integration. `Worker` handles dispatch, recovery and reporting; `Webhooks` handles provider callbacks. `Admin` serves the API and Angular dashboard. The frontend build writes assets to `src/backend/src/MessageBridge.Admin/wwwroot`.
- [Sankrav Identity](https://github.com/chanakya-net/Sankrav.Identity) supplies shared accounts, authentication, MFA and invitations. Sankrav Messages owns its scoped operator approvals and roles. PostgreSQL stores state; RabbitMQ transports messages.
- Every database change must also work with the version that runs when it is released, because a rollback leaves the database as it is. Remove a column or table only when the version that runs no longer uses it.
- WhatsApp supports disabled, simulated and allowlisted MetaTest modes; MetaLive is locked. Email is simulated. A queue acknowledgment does not establish provider delivery.

## Dependencies and verification

- Root `global.json` pins .NET SDK 11.0.101 with patch roll-forward. Package versions are centrally managed in `src/backend/Directory.Packages.props`; use it as the source of truth. Main dependencies include EF Core/Npgsql, MassTransit/RabbitMQ.Client, WolverineFx, Protobuf/Grpc.Tools, FluentValidation, Azure Identity/Blob Storage and OpenTelemetry. Tests use xUnit, Testcontainers, Shouldly, NSubstitute and coverlet.
- `src/backend/NuGet.Config` maps `Sankrav.Identity.*` to `eng/identity-feed`; the pinned Identity packages are 1.1.0-preview.10. Run `sh eng/verify-identity-feed.sh` before restore and preserve feed provenance and checksums.
- The UI uses Angular 22, NgRx Signals, RxJS, Spartan, Tailwind, Lucide and Chart.js. Use Node.js 24.15+ (24.x) and Bun 1.4.5. Frontend manifests and `bun.lock` under `src/frontend/` are authoritative. Install dependencies there, not at the repository root.
- Follow the README for commands. Admin tests require the built frontend; integration tests require Docker and `DOTNET_ENVIRONMENT=Test`; UI tests require Playwright Chromium. CI checks are defined in `.github/workflows/_validation.yml`. Docker uses the repository root as its build context.
- Preserve the project dependency directions checked by `scripts/quality/dependencies.py`. Update Buf and CI paths when moving contracts. `docs/` is local-only and ignored by Git; do not depend on it in a fresh checkout or commit secrets and generated assets.

## CodeGraph

When `.codegraph/` exists, use CodeGraph tools for symbol lookup, call relationships, context and impact analysis. If absent at the start of a session, ask whether to run `codegraph init -i`. Tell any Explore agent working in a CodeGraph-enabled project to use its tools.
