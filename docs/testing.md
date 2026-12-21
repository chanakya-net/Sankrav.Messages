# Testing Guide

See [Phase 4 verification](phase-4-verification.md) for synthetic quota, policy, broker and accounting checks.

See [Phase 2 verification](phase-2-verification.md) for the historical local simulation evidence.
The browser and authentication paths now use Sankrav Account as described in [Identity federation](federation.md).

Docker-free Admin tests use fake Identity protocol/status clients but execute the real browser
initiation, callback, tab-secret completion, durable authorization and operation-proof paths.
The mock UI suite uses Playwright network fixtures; it checks frontend behavior without operational
approval or a live provider.

```bash
bun install --frozen-lockfile --ignore-scripts
bun run build
bun run test
bun run test:ui
```

For the real federation browser journey, start the disposable local simulation and Identity services
with trusted certificates, exact named origins and an independently approved synthetic account.
Set `MB_TEST_IDENTITY_IDENTIFIER`, `MB_TEST_IDENTITY_PASSWORD` and `MB_TEST_IDENTITY_TOTP_SECRET`
in the private test process. These are the central synthetic account's sign-in materials. The
browser scripts use `https://messages.sankrav.test:5187` and
`https://accounts.sankrav.test:8443`; `MB_CHROMIUM` can select an existing Chromium executable.
For a disposable pinned-TLS browser exercise, set both `MB_TEST_IDENTITY_TLS_CERT` and
`MB_TEST_ADMIN_TLS_CERT` to the reviewed local public certificate files. The helper pins only these
certificate public keys and maps the two named origins to loopback in the test Chromium process.
Otherwise configure the named DNS and CA trust before running the tests.

```bash
bun run test:browser
```

The browser command exercises the real provider sign-in, then synthetic template and operations
journeys including proof-bound actions, cross-tab sign-out, budgets and export. The setup must
be disposable simulation; never point it at MetaTest or production. Test evidence remains in the local
database.

For the separate invitation journey, enable both [simulation switches](operator-roles.md) and the
Identity Mailpit sink. Run `bun run test:operator-access` with the Admin inputs above. It generates a
fresh synthetic mailbox, retrieves the single invitation from loopback Mailpit, registers the new user, enrolls
TOTP and joins without a second login. It checks wrong-code rejection, a fixed recipient and no second registration challenge. `MB_TEST_MAILPIT_PORT` defaults to 8125. Set `MB_ACCESS_EVIDENCE` to a private
directory for sanitized screenshots. Wait for a fresh authenticator interval between independent
Admin sign-ins. Never capture browser traces, mailbox links, callback queries, authentication forms,
recovery codes or the invitation header.

Set `DOTNET_ENVIRONMENT=Test` for local integration tests. The suite uses Testcontainers and fake HTTP. To use a cached RabbitMQ delayed exchange plugin v4.0.7 set `MESSAGEBRIDGE_RABBITMQ_PLUGIN` to its absolute path. The fixture verifies the pinned SHA-256 digest. Keep the [authorized Meta test](phase-1.md) outside CI.

Complete reference for local unit tests, Docker-backed integration tests, coverage gates, CI behavior, and troubleshooting.

## Prerequisites

- **.NET 11 SDK (11.0.101 or a later 11.0.1xx patch)** (check with `dotnet --version`)
- **Git** for repository access and branch management
- **Docker Desktop** (macOS/Windows) or **Docker daemon** (Linux) for integration tests only—unit tests run without containers

### SDK Setup

Verify .NET SDK version matches the project:

```bash
dotnet --version
```

Expected output: `11.0.101` or a later 11.0.1xx patch.

Restore all project dependencies:

```bash
dotnet restore MessageBridge.sln
```

## Unit Tests (Docker-Free)

Unit tests validate business logic, domain models, and handlers in isolation without external dependencies.

### Run All Unit Tests

Build the Angular client first so Admin host tests can serve the dashboard. Use Node.js 24.15+ (24.x) and Bun 1.4.5 from the repository root.

```bash
bun install --frozen-lockfile --ignore-scripts
bun run build
dotnet test MessageBridge.UnitTests.slnf -c Release
```

**Expected runtime**: ~5–8 seconds  
**Applicability**: All environments (CI, local, no Docker required)

### Run Specific Unit Test Class

```bash
dotnet test MessageBridge.UnitTests.slnf -c Release --filter "FullyQualifiedName~MessageBridge.Publisher.Tests.PublisherDependencyInjectionTests"
```

### Run Specific Test Method

```bash
dotnet test MessageBridge.UnitTests.slnf -c Release --filter "FullyQualifiedName~AddMessageBridgePublisher_RegistersPublisherAndDependencies"
```

### View Verbose Output

```bash
dotnet test MessageBridge.UnitTests.slnf -c Release --logger "console;verbosity=detailed"
```

## Integration Tests (Testcontainers)

Integration tests validate end-to-end behavior: message publishing, RabbitMQ routing, PostgreSQL persistence, and error handling. Testcontainers automatically provisions isolated PostgreSQL and RabbitMQ containers per test run.

### Prerequisites for Integration Tests

- **Docker daemon running** and accessible to your user (verify: `docker ps`)
- If on Linux, ensure Docker socket has correct permissions: `ls -l /var/run/docker.sock`
- Recommended: 2+ GB available disk space for container images and volumes

### Run All Integration Tests

```bash
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj -c Release
```

**Expected runtime**: ~35–50 seconds  
**Applicability**: Local development and CI (requires Docker)

### Run Specific Integration Test Class

```bash
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~MessageBridge.IntegrationTests.RabbitMqPublishConsumeTests"
```

### Run Specific Integration Test Method

```bash
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj \
  -c Release --filter "FullyQualifiedName~PublishWhatsAppMessage_"
```

### Run Single Test with Debug Output

```bash
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj \
  -c Release --logger "console;verbosity=detailed" \
  --filter "FullyQualifiedName~PublishWhatsAppMessage_"
```

## Full Test Suite (Unit + Integration)

Run all tests in sequence—unit tests first, then integration tests:

```bash
dotnet test MessageBridge.sln -c Release
```

**Expected runtime**: ~45–65 seconds (varies by system and Docker performance)  
**Artifact location**: `artifacts/test-results/` (when run locally with coverage)

### Run Without Integration Tests

If Docker is unavailable or you want fast feedback:

```bash
dotnet test MessageBridge.UnitTests.slnf -c Release
```

## Coverage Generation and Validation

### Unit Coverage Only

Generate coverage report for unit tests without CI-enforced thresholds:

```bash
dotnet test MessageBridge.UnitTests.slnf -c Release \
  --settings tests/coverlet.runsettings \
  --collect:"XPlat Code Coverage" \
  --results-directory artifacts/coverage-unit
```

View the report:

```bash
# macOS
open artifacts/coverage-unit/coverage.cobertura.xml

# or use any XML viewer; report files are at artifacts/coverage-unit/
```

### Quality checks and coverage

Use the SDK in global.json, Docker, Python 3.10+, Node 24 and Bun 1.4.5. From the repository root run

```bash
dotnet restore MessageBridge.sln
dotnet build MessageBridge.sln -c Release --no-restore
dotnet format MessageBridge.sln --verify-no-changes --no-restore
bash scripts/quality/test-analyzer.sh
python3 scripts/quality/dependencies.py
python3 -B scripts/quality/test_dependencies.py
bun install --frozen-lockfile --ignore-scripts
node --test scripts/quality/*.test.mjs
bun run lint
bash eng/verify-coverage.sh
```

The Roslyn analyzer and TypeScript lint rules limit files to 500 lines, methods or functions to 80 lines,
parameters to six, nesting to four levels and non-URL lines to 140 characters. Generated code is exempt.
The build checks complexity and coupling. The dependency check compares project references to the
allowed layer dependencies in `scripts/quality/dependencies.py`. Architecture tests verify Wolverine
dispatch wiring, FluentValidation registrations and ErrorOr handler results. Frontend checks cover
TypeScript, Angular templates and styles under `src/frontend`. ESLint requires an external HTML template
for every component and limits each TypeScript file to 20 functions, including callbacks and methods.
See the [frontend guide](../src/frontend/admin/README.md) for the Angular build, tests and browser workflow.

| Suite | Minimum line coverage | Minimum branch coverage | Minimum line coverage per project |
| --- | --- | --- | --- |
| Unit | 93% | 90% | 93% |
| Unit and integration combined | 93% | 93% | 93% |

ReportGenerator merges raw Cobertura results before the combined check. Each gate fails independently.
Open `artifacts/coverage-unit/report/summary.html`, `artifacts/coverage-integration/report/summary.html`
or `artifacts/coverage-combined/summary.html` for the reports. The standalone integration report is informational.

## Local Application Services (Docker Compose)

Docker Compose provides PostgreSQL and RabbitMQ for **local application development only**, not for integration tests. Testcontainers automatically provisions isolated containers for each integration test run.

Start the local stack:

```bash
docker-compose up -d
```

Services available at:
- **RabbitMQ** AMQP: `localhost:5672` (credentials: `guest/guest`)
- **RabbitMQ Management UI**: `http://localhost:15672` (credentials: `guest/guest`)
- **PostgreSQL**: `localhost:5432` (database: `messagebridge_dev`, credentials: `dev/dev`)

Stop services:

```bash
docker-compose down
```

Remove volumes and reset data:

```bash
docker-compose down -v
```

## Testcontainers Behavior

Integration tests use Testcontainers to provision ephemeral containers automatically—no manual Docker setup needed for test execution.

### Container Lifecycle

1. **Test start**: Testcontainers creates isolated PostgreSQL and RabbitMQ containers with unique dynamically allocated ports.
2. **Test run**: Each test gets an isolated database (via schema or separate tables) and unique RabbitMQ topology prefix to prevent collisions.
3. **Test end**: Containers are automatically stopped and removed; no manual cleanup required.

### Pinned Container Images

- **PostgreSQL**: `postgres:17-alpine` (pinned in `IntegrationEnvironmentFixture.cs`)
- **RabbitMQ**: `rabbitmq:4.0-management-alpine` with delayed-message-exchange plugin v4.0.7

Pinned versions ensure reproducible test behavior across runs and machines.

### Dynamic Ports

Containers are assigned ephemeral ports (e.g., `5432` → `32891`). Tests discover ports dynamically via Testcontainers API; hardcoding port assumptions will fail.

### Test Isolation

- **PostgreSQL**: Each test creates a fresh database schema; data does not persist between tests.
- **RabbitMQ**: Each test uses a unique topology prefix for exchanges and queues, preventing message cross-talk.

If tests are not properly isolated, verify:
1. No shared static state in test classes
2. Each test uses `CreateUniqueTopologyPrefix()` for queue names
3. Integration fixture is properly cleaned up after each test collection

### Cleanup and Disk Space

Containers are removed immediately after tests complete. However, pulled images persist locally:

```bash
# List downloaded images
docker images | grep -E "postgres|rabbitmq"

# Free up disk space (removes unused images)
docker image prune -a --force
```

## Docker Daemon Troubleshooting

### Docker not found

```
Error: Cannot connect to Docker daemon at unix:///var/run/docker.sock
```

**Solutions**:
1. Ensure Docker Desktop is running (macOS/Windows) or Docker daemon is active (Linux).
2. On Linux, verify socket permissions: `ls -l /var/run/docker.sock` should show your user in the docker group.
3. On macOS/Windows, restart Docker Desktop.

### Testcontainers hangs on startup

**Symptoms**: Test hangs for >2 minutes during container startup.

**Solutions**:
1. Check system resources: `docker stats` (running containers consume CPU/memory).
2. Verify disk space: `df -h` (need at least 500 MB free).
3. Restart Docker daemon: `docker restart` or restart Docker Desktop.
4. Check Docker logs: On macOS, `log stream --predicate 'process=="Docker"'`.

### Docker resource contention

Testcontainers uses dynamically allocated host ports, so Docker Compose is not a
prerequisite and can remain running. If Docker is under-resourced, stop unused
local application services before running integration tests:

```bash
docker-compose down
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj -c Release
```

## CI Behavior

GitHub Actions pipelines validate all pull requests and merges to main. This section documents actual CI behavior, timeouts, job names, artifact locations, and retention.

### PR Validation (`pr-validation.yml`)

**Trigger**: Pull request opened, reopened, synchronized, or marked ready for
review against `main`.

**Concurrency**: Cancels in-progress runs for the same PR when a new commit is pushed.

**Jobs** (via `_validation.yml`):

| Job | Timeout | Purpose |
| --- | --- | --- |
| format | — | Code formatting compliance (dotnet format) |
| build | — | Release build without tests |
| unit-tests | 20 min | Unit tests with coverage validation |
| integration-tests | 45 min | Testcontainers-backed integration tests |
| buf-checks | — | Protobuf schema linting and breaking-change detection |
| samples | — | Build the sample client application |
| package-generation | — | Generate NuGet packages |
| quality | — | Layer dependencies, ESLint, Stylelint and rule tests |
| coverage | — | Merge unit and integration reports and enforce thresholds |
| workflow-contracts | 5 min | Image build and vulnerability policy checks |
| admin-image | 60 min | Multi-platform admin build, database smoke test and Trivy |
| worker-image | 60 min | Multi-platform worker build, smoke test and Trivy |
| migration-image | 60 min | Multi-platform migration build, smoke test and Trivy |

These jobs have read-only repository permissions. CI builds packages and images locally and uploads
test and scan artifacts. It has no release, deployment or infrastructure jobs.

**Runtime targets** (not enforced; informational):
- Unit tests: ~5–10 minutes
- Integration tests: ~30–40 minutes

**Artifacts**:
- `unit-test-results`: Test results (`*.trx`) and HTML coverage report
- `integration-test-results`: Test results and coverage report
- `integration-container-logs`: Sanitized container logs (only on failure)

**Artifact retention**: 14 days

**Failure handling**: If any job fails, the PR is marked red. Subsequent pushes trigger a new validation run; in-progress runs are cancelled.

### Main Branch Validation (`main-validation.yml`)

**Trigger**: Direct push to `main`.

**Concurrency**: Does NOT cancel in-progress runs (strict serialization to prevent race conditions).

**Jobs**: Same as PR validation (via `_validation.yml`).

**Artifact retention**: 14 days

**On failure**: Inspect the failed check and submit a fix through a pull request.

### Artifact Locations in CI

Artifacts are uploaded to GitHub Actions and retained for 14 days:

```
https://github.com/chanakya-net/whatsapp-messaging/actions/runs/<RUN_ID>/attempts/<ATTEMPT>
```

Inside each run:
- **unit-test-results**: Contains `artifacts/test-results/unit/*.trx` and `artifacts/coverage-unit/report/summary.html`
- **integration-test-results**: Contains `artifacts/test-results/integration/*.trx` and `artifacts/coverage-integration/report/summary.html`
- **integration-container-logs**: Contains `artifacts/container-logs/*.log` (PostgreSQL and RabbitMQ logs, sanitized for credentials)

### Failure Logs

Container diagnostics are uploaded when integration tests fail:

1. Navigate to the failed run on GitHub Actions.
2. Expand the **integration-container-logs** artifact.
3. Download `PostgreSQL.log` and `RabbitMQ.log`.
4. Search for error messages, deadlocks, or connection failures.

Logs are automatically sanitized to remove passwords and connection strings.

### Re-running CI

To re-run a failed CI job without pushing a new commit:

1. Navigate to the workflow run on GitHub Actions.
2. Click **Re-run all jobs** or **Re-run failed jobs**.
3. Monitor the new run until completion.

## Expected Local Runtimes

These are approximate runtimes on a modern development machine (4+ CPU cores, 8+ GB RAM, SSD):

| Command | Time | Notes |
|---------|------|-------|
| `dotnet test MessageBridge.UnitTests.slnf -c Release` | 5–8s | No external dependencies |
| `dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj -c Release` | 35–50s | Includes container startup |
| `bash eng/verify-coverage.sh` | 3–5min | Unit + integration + report generation |
| `dotnet build MessageBridge.sln -c Release` | 10–20s | Incremental builds are faster |

On first run, pulling container images (`postgres:17-alpine`, `rabbitmq:4.0-management-alpine`) adds 30–60 seconds. Subsequent runs use cached images.

## Continuous Integration Resource Targets

- **Unit tests CI timeout**: 20 minutes (target: 8–10 minutes)
- **Integration tests CI timeout**: 45 minutes (target: 30–40 minutes)
- The combined coverage job waits for both test jobs.
- **Artifact retention**: 14 days

If CI jobs consistently exceed targets, investigate:
1. New test additions (slow test suite growth)
2. Testcontainers image pull times (large container images)
3. Coverage report generation time (increasing codebase)

## Tips and Patterns

### Skip Integration Tests During Development

If Docker is unavailable or you want instant feedback:

```bash
dotnet test MessageBridge.UnitTests.slnf -c Release --watch
```

This runs unit tests in watch mode—they re-run whenever you save a file.

### Watch Mode for Development

```bash
dotnet watch test MessageBridge.UnitTests.slnf
```

### Filter by Test Category or Behavior

```bash
# Run only publisher registration tests
dotnet test MessageBridge.UnitTests.slnf -c Release --filter "FullyQualifiedName~PublisherDependencyInjectionTests"

# Run only tests for error handling
dotnet test MessageBridge.UnitTests.slnf -c Release --filter "FullyQualifiedName~ErrorSanitizer"
```

### Debugging a Single Test

```bash
# Enable debug output and run a specific test
dotnet test tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj \
  --filter "FullyQualifiedName~PublishWhatsAppMessage_" \
  --logger "console;verbosity=detailed" \
  -c Release
```

### Check Test Count

```bash
# List the unit-test cases in the solution and count them
dotnet test MessageBridge.UnitTests.slnf --no-build \
  -c Release --list-tests \
  | grep -E '^\s+MessageBridge\.' \
  | wc -l
```

## Related Documentation

- [Local Development](local-development.md) — Docker Compose setup for application infrastructure
- [Deployment](deployment.md) — Container image configuration and production decisions
- [Message Contracts](contracts.md) — Protobuf versioning and breaking-change validation
- [Operations](operations.md) — Health checks, retries, and error handling

## Next Steps for Contributors

1. **Run unit tests** to verify your changes don't break existing logic.
2. **Run integration tests** to validate end-to-end behavior (requires Docker).
3. **Check coverage** with `bash eng/verify-coverage.sh` before submitting a PR.
4. **Review CI logs** if a PR validation job fails—artifacts are linked in the GitHub Actions run.

See the [Phase 5 pilot and verification record](phase-5-verification.md#synthetic-pilot). The browser command now runs both template and operations journeys. Use only a disposable local Simulated Admin with Retail and Garage bindings and the shop-demo merchant. The test writes an allocation. Set `MessageBridge__WhatsApp__WabaId=123` on both local seed and Admin in Simulated mode to exercise statement import, freeze, replacement and release against a disposable database.
