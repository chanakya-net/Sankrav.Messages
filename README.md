# Sankrav Messages

Sankrav Messages is a messaging service for products that need to send WhatsApp messages and email confirmations. It provides a typed publisher for product applications, a queued delivery worker, and an operator dashboard for managing templates, delivery and access. Products choose their recipients and supply their messages or links.

## Features

- **Messaging integration:** typed .NET publisher and versioned Protobuf contracts, with direct RabbitMQ publishing or an EF Core outbox for transactional delivery.
- **WhatsApp templates and delivery:** manage utility, authentication (OTP) and marketing templates and product access, submit messages, inspect delivery history and process provider callbacks.
- **Reliability:** retries, idempotency, recovery tools, health checks and observability.
- **Operations:** dashboard reporting, application and budget controls, and delivery monitoring.
- **Operator access:** sign-in and MFA through Sankrav Identity, with locally controlled Admin and Template Manager permissions and invitations.

WhatsApp supports disabled, simulated, single-recipient MetaTest and application-scoped MetaDev modes. MetaLive remains locked by default. Email delivery is simulated. The local simulation does not send real WhatsApp messages.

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

For an authorized MetaTest operator, **Test send** opens `/test-send`. Select the application and a template published to it. The preview uses that application's published revision and its saved examples. The standard Meta greeting is available only for `metatest`. **Send Test Message** asks for confirmation before sending to the configured test number. Check status or open the timeline for delivery evidence.

## Connect an application to WhatsApp

1. As a Messages administrator, open **Applications → New application**. Check the sender, choose a permanent application ID, set sending access, message prices, a monthly balance and optional limits, and enter an audit reason. Complete fresh verification when prompted.
2. Transfer the one-time credentials directly to the calling backend's secret store. Wait for the connection to be ready before publishing. If you lose the credentials, rotate them. Rotation gives earlier active credentials up to 15 minutes of overlap. Revocation blocks sending and invalidates every version.
3. Under **Templates**, publish an approved revision to that application. Configure trusted HTTPS prefixes for links and any required budget. The calling application owns its internal permissions, recipient selection and consent evidence.
4. Configure the backend's MessageBridge publisher with `ApplicationOnly = true`, `UtilityApplication` and `EnvironmentPrefix` from the handoff. Set `UtilityConnectionVariable` to the name of an environment variable containing the private AMQPS connection URI with the issued broker username and URL-encoded password. Set `UtilityKeyVariable` to the variable name holding the base64 encryption key. Leave tenant settings empty. Keep credentials out of message headers, logs and browser code.
5. Use the manifest bearer token for `GET /product/manifest` and `GET /product/messages/{messageId}/status`. Use the control token for file registration and contact updates. Submit a `SendUtilityCommand` via `PublishUtilityAsync` with a unique application-wide message ID. Omit the tenant ID, keep the same message ID across retries and track delivery separately from broker confirmation.

**Message prices.** Each application has its own utility, OTP and marketing price in INR, including GST. A price cannot be lower than Meta's rate plus GST. Sending reserves the price from the application's monthly balance. The amount is spent when Meta reports a billable delivery and returned when the message fails or is free. A message is blocked when the balance is too low or the recipient is outside India (+91), the only country with rates. Change prices under **Applications → Settings**. A new price applies to later messages only. Applications created before prices existed keep sending without a balance check until you set prices for them; charging cannot be turned off afterwards. Administrators record Meta's rate card and GST under **Meta rates**. A higher Meta rate does not change saved prices, so review them when you add one.

**One-time platform setup.** Apply migrations and deploy Admin and Worker together. Set `Applications__VaultKey` on both to the same versioned Azure Key Vault RSA key URI. Grant their system-assigned identities access for the required wrap and unwrap operations. Keep old key versions available while credentials reference them. PostgreSQL holds wrapped application keys. Workers and test-send hosts unwrap active versions into memory on startup and when new versions appear. The Worker needs `Applications__ManagementUri` pointing to the HTTPS RabbitMQ management API ending in `/api/`, and provisioner credentials in `Applications__ManagementUser` and `Applications__ManagementPassword` (defaults to its broker credentials). Use the same environment prefix and virtual host throughout.

Local MetaTest Compose uses the private RabbitMQ network and an isolated `application-keys` volume instead of Azure. Start Worker before Admin and preserve this volume alongside the database. Admin mounts it read-only. Existing configured applications retain their tenant restrictions. New applications require no Messages configuration changes or restarts.

## WhatsApp template categories

Choose **Templates → New template → Message category**. The template ID keeps the same category across revisions and languages. Use a new ID to change category. Existing templates and older V2 requests default to utility.

| Category | When to use it | Before sending |
| --- | --- | --- |
| Utility | An update about a specific order, transaction or service | Keep promotions out of the message. A discount already applied to an invoice is different from an offer for a future purchase. |
| Authentication | A customer requests a one-time code | Choose a copy button, a code with a purpose, or another Meta preset. Your app generates and verifies the code for each job and enforces expiry. |
| Marketing | Offers, announcements, or service updates that also promote a product | Obtain permission covering marketing, honor withdrawals and provide a working opt-out. A STOP suggestion alone does not configure a reply handler. |

In **Templates**, choose **Browse Meta library** to search Utility and Authentication by language, topic or text. You can preview examples before choosing a draft. The server reads Meta’s shared library using catalog credentials. Simulation uses local examples. **New template** opens the blank editor for all three categories.

**Import from Meta** lists approved templates in the connected WhatsApp business account. You can filter by provider name. Choose **Map template**, supply the local template ID, purpose and examples, then select **Import mapping**. A matching approved revision keeps its approval. Under **Application access**, select the application, enter a reason and choose **Publish selected** to grant access. This does not submit the template to Meta again. The calling backend uses the local template ID from its manifest.

- Utility creates an editable copy for separate review. Set approved website prefixes, check example values and replace any unsupported actions before submission.
- Authentication uses Meta’s library name and preset wording. **Code with purpose** lets you set a fixed phrase such as “Vehicle pickup” or supply a job reference in the second field at send time. Meta tags this preset for financial services. Availability and approval depend on your account. The standard copy-code format remains available under **New template**.
- Each OTP uses one WhatsApp action. Standard templates use a BUTTONS component, while presets use `library_template_button_inputs`. Copy code needs no Android integration. One-tap and zero-tap require a WhatsApp handshake and one to five Android package and app signing hash pairs. Zero-tap also requires a broadcast receiver and explicit terms acceptance.
- Use a 1–90 minute expiry notice to match the product’s code lifetime. WhatsApp’s delivery timeout is separate and defaults to 600 seconds. Choose 30–900 seconds to stop retries before expiry.
- Opening the revision and its application details checks the signed-in operator online. Viewing change history, submitting, publishing and sending tests require MFA within the last 30 minutes and a one-use proof valid for at most 120 seconds.
- Selecting a template does not submit or send anything. Approved templates must match the expected category and components before use.

**Validate** checks a draft without contacting Meta. The server also checks saved drafts automatically and repeats the checks before queuing a submission. Missing examples, invalid variables, incompatible components, sensitive information requests and clear category conflicts block submission. Wording hints are advisory. The fixed-word check is a local heuristic based on prior provider rejections. Meta makes the final decision. A category change or incompatible provider format prevents publication and sending.

Use the V2 [publisher](src/backend/src/MessageBridge.Publisher/README.md) and [contract](src/backend/src/MessageBridge.Contracts/README.md). Deploy updated consumers before publishing the new categories. Where governance is enabled, configure rates by category and retain consent records for each template purpose. Product grants, exact locale, sender policy, approval freshness and test-recipient restrictions still apply.

See Meta’s [template API](https://developers.facebook.com/docs/graph-api/reference/whats-app-business-account/message_templates/), [authentication options](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/authentication-templates/authentication-templates/), [library settings](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/template-library/), [delivery timeout](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/time-to-live/) and [WhatsApp Business Messaging Policy](https://business.whatsapp.com/policy).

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

The category journey runs with `(cd src/frontend && node tests/browser/categories.mjs)` against the isolated local simulation. It uses the same approved synthetic account and certificate settings as `tests/browser/identity-sign-in.mjs`. It creates, reviews and retires synthetic revisions and refuses to run against MetaTest.

The Playwright UI suite uses mocked API responses and requires Playwright Chromium; install it with `(cd src/frontend && bun x playwright install chromium)`. Integration tests start isolated PostgreSQL and RabbitMQ containers and require Docker. For coverage and architecture checks run `bash eng/verify-coverage.sh`, `python3 scripts/quality/dependencies.py`, `python3 -B scripts/quality/test_dependencies.py` and `bash scripts/quality/test-analyzer.sh`.

## Preview the Azure Dev bootstrap

Use OpenTofu 1.9 or newer, Azure CLI and jq. Sign in to the tenant for the
target you want to inspect. The accounts can have different usernames.
From the repository root, run either command independently.

```sh
scripts/infra/plan-dev-bootstrap.sh rabbitmq
scripts/infra/plan-dev-bootstrap.sh messaging
```

| Target | Subscription | Resource group |
| --- | --- | --- |
| `rabbitmq` | Visual Studio Professional | `Sankrav-dev-RabbitMQ` |
| `messaging` | POC Deployments | `Sankrav-dev-Messaging` |

The script checks the selected subscription against Azure, leaves the CLI
default unchanged and produces an unsaved plan. Each root under
`.tofu/bootstrap/` uses its own Azure Blob backend and the signed-in operator's
Entra credentials. The backend selects the subscription, while the provider
checks the tenant and subscription together. The parent bootstrap and the older
shared and Dev roots describe a separate deployment. Keep their state isolated.

The existing Dev groups each contain one versioned storage account with
private `bootstrap` and `workload` containers. The bootstrap operator has
Storage Blob Data Contributor on that account. The bootstrap state key is
`bootstrap/dev.tfstate`. If state is missing or the group does not match,
stop and verify the subscription, backend and blob versions before recovery.
Never start over with an empty state for an existing group. This preview does
not deploy a VM, configure DNS or apply changes.

To test the subscription guards locally without Azure credentials, run

```sh
tofu -chdir=.tofu/modules/dev-foundation init -backend=false -lockfile=readonly
tofu -chdir=.tofu/modules/dev-foundation test
```

### Deploy to Dev

Every validated merge to `main` starts **Deploy Messages Dev**. It builds the
images, then asks for approval in two separate steps:

| Step | Approval environment | What it does |
| --- | --- | --- |
| 1a. Infrastructure, RabbitMQ | `dev-rabbitmq` | Broker VM and network changes |
| 1b. Infrastructure, Messages | `dev-messaging-infra` | Containers, identities and vault access |
| 2. Application deployment | `dev-messaging` | Database migration, then the new images |

An infrastructure step without changes needs no approval. The run summary lists
each change before you approve it, and only those exact changes are applied. The
application step cannot start until infrastructure is done, and it stops if
anything other than an image would change. Only the newest validated commit can
be approved. Reject an older run that still waits, because it can hold up the
newer one. Revert a commit to go back. Run the workflow by hand to deploy the
newest commit again. The broker VM is off from 02:00 to 06:20 India time, so
approve releases outside those hours.

**Add an application.** Add its Dockerfile and one entry to
`.tofu/envs/dev/messaging/services.json`:

```json
"reports": {
  "dockerfile": "src/backend/src/MessageBridge.Reports/Dockerfile",
  "app": {
    "port": 8080,
    "external": false,
    "health_path": "/health/ready",
    "env": { "Reports__Days": "7" },
    "secrets": { "REPORTS_KEY": "reports-key" }
  }
}
```

Every setting in `app` is optional. `cpu`, `memory`, `min_replicas` and
`max_replicas` default to 0.25, `0.5Gi`, 1 and 1. The infrastructure step creates
`ca-messaging-reports-dev`, its identity and read access to the listed secrets,
running a placeholder page. The application step then starts the real image. CI
fails when a Dockerfile in `src/backend/src` is missing from the list.

Some things stay manual:

- Store secret values in the vault `kv-sankrav-msg-dev` before you approve the
  infrastructure step. Azure grants access only to secrets that exist.
- Custom domains and certificates are bound by hand. The pipeline leaves them as
  they are.
- A new app that uses the database needs its own role. The Common database owner
  adds it to `scripts/db/bootstrap-dev-messaging.sql` and runs it. Set
  `database_role` to that name, and grant its tables in a migration like
  `RuntimeTableAccess`. The Admin and Worker roles need nothing: the migration
  job gives them access to every table it creates.
- GHCR packages must be public. The first release of a new image stops with a
  message if its package is private.
- The bootstrap operator applies vault settings, the key storage account and
  `.tofu/bootstrap`. The pipeline refuses to change them.

### GitHub federation

Each environment has its own identity and accepts only the `main` branch. The
`dev-rabbitmq-plan` and `dev-messaging-plan` environments are read-only and need
no review, so that changes are visible before approval. The `dev-rabbitmq`,
`dev-messaging-infra` and `dev-messaging` environments require owner review.
`dev-messaging` can write container apps and jobs, and the pipeline limits it to
their images. Only `dev-messaging-infra` can manage identities, delete apps,
change the container environment, and grant the two Key Vault roles listed in
`.tofu/modules/dev-foundation/federation.tf`. The operator manages the
bootstrap state and IAM independently. Keep the immutable subject prefix in
`.tofu/modules/dev-foundation/federation.tf` aligned with GitHub when renaming
or transferring this repository.

Each environment supplies `DEV_AZURE_TENANT_ID`, `DEV_AZURE_SUBSCRIPTION_ID`,
`DEV_AZURE_CLIENT_ID` and `DEV_STATE_STORAGE_ACCOUNT`. Once the workflow is on
main, manually run **Verify Azure Dev federation** to test token exchange, the
expected resource group, managed identity and workload container. It does not
read blob contents or deploy resources.

### Azure Dev messaging

**MetaDev sends real WhatsApp messages.** The Azure deployment uses a dedicated
sender and an application allowlist. Each product selects opted-in recipients.
Use application-only commands with an approved template revision, consent and
transaction references. Check consent, suppression, rate and budget settings
before enabling any publisher. Local Compose keeps its existing defaults.

Consents in Azure Dev do not expire by age, because
`Utility__Rules__ConsentUntilEndDate` is `true`. Each consent ends on the `Until`
date that the product sent with it, so a product that wants a shorter consent
must send an earlier date. The setting covers every application, including
Retail, and consents that are already stored: one that an earlier age limit had
blocked is valid again until its own `Until` date. Without the setting, a consent
also ends `Utility__Rules__ConsentDays` days after it was given.

Messages compares the notice of each consent with `Utility__Rules__Notice` at
every send. Changing that setting blocks all consents given under another notice.
Changing it back makes them valid again if they have not ended.

The workload root is `.tofu/envs/dev/messaging`. The Common database owner
provisions `sankrav_messaging` and the required network access separately.
Use the database bootstrap in `scripts/db/bootstrap-dev-messaging.sql` and
run the migration job before starting the application. The Dev deployment
references Key Vault secrets by name. Import Meta credentials interactively
with `python3 scripts/infra/enter-meta-dev.py` in a private terminal. Verify
removal of the temporary vault role after an interrupted import.

Configure DNS and managed certificates for the dashboard and the Identity
receiver. Follow the [hosted Identity procedure](eng/identity-publisher.md)
with the product, client and workload from `admin.tf`. The verification account
uses `identity-approve-test`. Grant permanent operator access separately.
Configure the Meta callback on the dashboard host at `/webhooks/whatsapp`
and verify signed callbacks before sending. Broker acceptance alone does
not prove delivery.

### Dev RabbitMQ

See [RabbitMQ operations](scripts/infra/rabbitmq/README.md) for the independent
VM workload, certificate renewal, access boundaries and the recovery check.

For a new RabbitMQ 4.4+ deployment set
`MessageBridge__TransportRetry__UseQuorumRedelivery=true` on the Worker and
keep `MessageBridge__Topology__Durable=true`. The automatically registered
consumers use quorum queues and RabbitMQ's native delivery timestamp. Existing
retry counts, intervals and error queues still apply. The separately managed
utility dispatch routes keep their existing database-backed recovery.

Use a fresh environment prefix or migrate the queues before switching modes.
RabbitMQ cannot change the type of an existing classic queue in place.
Existing local Compose deployments retain the legacy plugin mode by default.
The integration suite runs against the same RabbitMQ 4.4.2 image as the VM
without installing the delayed exchange plugin.

## Repository layout

```text
src/backend/   .NET solution, projects, tests, sample and Buf configuration
src/frontend/  Angular workspace, frontend tooling and browser tests
src/docker/    Local Compose configurations
eng/           Build, identity feed and deployment tooling
```

See the [sample client](src/backend/samples/MessageBridge.SampleClient/README.md) for publisher examples.
