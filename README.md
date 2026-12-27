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

- [Sankrav Identity](https://github.com/chanakya-net/Sankrav.Identity) provides the shared Sankrav Account, authentication, MFA and invitation services. Sankrav Messages maintains its own product access and operator roles. The Admin host uses [Identity SDK](eng/identity-packages.md) from the local feed. Run `sh eng/verify-identity-feed.sh` before restoring.
- **PostgreSQL** stores application state, delivery records and the outbox. **RabbitMQ** transports messages to the worker.
- **Meta WhatsApp Cloud API** and an approved test sender are required for real MetaTest delivery. MetaTest setup requires the appropriate provider credentials and an isolated test environment.
- Development requires the **.NET 11 SDK** pinned in `global.json`, **Node.js 24.15+ (24.x)**, **Bun 1.4.5**, and **Docker with Compose**. Integration tests use Testcontainers. Buf is used for Protobuf checks.

## Run locally

Use the file-based setup below for local development. The [Identity Publisher guide](eng/identity-publisher.md) covers runtime credentials, isolated simulation, verification-only approval and rollout checks. Both modes require MFA.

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

For an isolated real-message MetaTest setup, run `./eng/configure-metatest.sh` from the repository root and provide the test WABA and phone-number IDs, verified consenting recipient, and a suitably scoped temporary Meta token. In the Identity checkout, use `python3 scripts/dev/prepare-messaging.py "$IDENTITY_PROJECT" metatest "$OPERATOR_IDENTITY_DIRECTORY"` with a different private output directory for MetaTest. Configure the separate `messages-metatest-web-local` registration and its trusted `messages-meta.sankrav.test` origin. Simulation approval does not carry over. Run `sh eng/verify-identity-feed.sh` before building. Start with `docker compose --env-file .env.metatest -f src/docker/docker-compose.metatest.yml -f src/docker/docker-compose.identity-metatest.yml up --build -d --wait`. The dashboard is at `https://messages-meta.sankrav.test:5188/templates`. Sending a test is an explicit action and can deliver a real message.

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

## Dev deployment

Messages and RabbitMQ run on the shared k3s cluster. [The guide](deploy/k3s/README.md)
describes releases, approvals, checks, backups and restores. Merges to `main`
only build and publish the images. Every release is started and approved by the
owner.

**Add an application.** CI fails when a Dockerfile in `src/backend/src` is
missing from `scripts/infra/services.json`:

```json
"reports": { "dockerfile": "src/backend/src/MessageBridge.Reports/Dockerfile" }
```

From then on every build publishes its image. The rest is done by hand:

- Make the new GHCR package public. The first build stops with a message until
  then.
- Describe the app in `deploy/k3s` and add it to `release.sh`. Add it, its
  addresses and its secrets to `cluster/products/messaging.yaml` in
  Sankrav.Identity.
- Store secret values in the vault `kv-sankrav-msg-dev`. Then add their names to
  `.tofu/bootstrap/cluster`, so that the cluster may read them.
- An app that uses the database needs its own role. The Common database owner
  adds it to `scripts/db/bootstrap-dev-messaging.sql` and runs it. Grant its
  tables in a migration like `RuntimeTableAccess`. The Admin and Worker roles
  need nothing: the migration gives them access to every table it creates.

### What stays in Azure

Everything is in the group `Sankrav-dev-Messaging` under POC Deployments. No
workflow changes it. The owner plans and applies each root by hand:

| Root | Content | State |
| --- | --- | --- |
| `.tofu/bootstrap/messaging` | Group, state storage and the GitHub identities | `bootstrap/dev.tfstate` |
| `.tofu/bootstrap/cluster` | What the cluster may use: identities and secrets | `bootstrap/cluster.tfstate` |
| `.tofu/envs/dev/messaging` | Key vault, identities of the apps, copies of the login keys | `workload/dev.tfstate` |

Use OpenTofu 1.9 or newer, Azure CLI and jq. Each root uses its own Azure Blob
state and the signed-in operator's Entra credentials. The state storage account
is versioned. The backend selects the subscription, while the provider checks
the tenant and subscription together. If state is missing or the group does not
match, stop and verify the subscription, backend and blob versions before
recovery. Never start over with an empty state for an existing group.

`scripts/infra/plan-dev-bootstrap.sh` shows an unsaved plan for
`.tofu/bootstrap/messaging`. It checks the subscription against Azure and leaves
the CLI default unchanged. For the other two, set `TF_VAR_subscription_id` and
`TF_VAR_tenant_id`, then run `tofu init` and `tofu plan` in the folder. Read the
whole plan before you apply it. A plan that deletes or replaces the vault, an
identity or a storage account is wrong.

The GitHub identities and their environments `dev-messaging-plan`,
`dev-messaging` and `dev-messaging-infra` are from the time when workflows
released to Azure Container Apps. No workflow uses them now. Keep the immutable
subject prefix in `.tofu/modules/dev-foundation/federation.tf` aligned with
GitHub when renaming or transferring this repository.

The older roots directly in `.tofu/bootstrap`, `.tofu/envs/dev`,
`.tofu/envs/shared` and `.tofu/envs/prod` describe a separate deployment that
nothing here uses. Keep their state isolated.

To test without Azure credentials, run

```sh
tofu -chdir=.tofu/modules/dev-foundation init -backend=false -lockfile=readonly
tofu -chdir=.tofu/modules/dev-foundation test
```

### Sending in Dev

**MetaDev sends real WhatsApp messages.** The Dev deployment uses a dedicated
sender and an application allowlist. Each product selects opted-in recipients.
Use application-only commands with an approved template revision, consent and
transaction references. Check consent, suppression, rate and budget settings
before enabling any publisher. Local Compose keeps its existing defaults.

Consents in Dev do not expire by age, because
`Utility__Rules__ConsentUntilEndDate` is `true`. Each consent ends on the `Until`
date that the product sent with it, so a product that wants a shorter consent
must send an earlier date. The setting covers every application, including
Retail, and consents that are already stored: one that an earlier age limit had
blocked is valid again until its own `Until` date. Without the setting, a consent
also ends `Utility__Rules__ConsentDays` days after it was given.

Messages compares the notice of each consent with `Utility__Rules__Notice` at
every send. Changing that setting blocks all consents given under another notice.
Changing it back makes them valid again if they have not ended.

The Common database owner provisions `sankrav_messaging` and the required
network access separately. Use the database bootstrap in
`scripts/db/bootstrap-dev-messaging.sql` and run the migration before starting
the application. Import Meta credentials interactively with
`python3 scripts/infra/enter-meta-dev.py` in a private terminal. Verify removal
of the temporary vault role after an interrupted import.

Follow the [hosted Identity procedure](eng/identity-publisher.md) with the
product, client and workload from `deploy/k3s/admin.yaml`. The verification
account uses `identity-approve-test`. Grant permanent operator access
separately. Configure the Meta callback on the dashboard host at
`/webhooks/whatsapp` and verify signed callbacks before sending. Broker
acceptance alone does not prove delivery.

### Dev RabbitMQ

See [RabbitMQ accounts](scripts/infra/rabbitmq/README.md) for the access of
products and the agent that manages it.

For a new RabbitMQ 4.4+ deployment set
`MessageBridge__TransportRetry__UseQuorumRedelivery=true` on the Worker and
keep `MessageBridge__Topology__Durable=true`. The automatically registered
consumers use quorum queues and RabbitMQ's native delivery timestamp. Existing
retry counts, intervals and error queues still apply. The separately managed
utility dispatch routes keep their existing database-backed recovery.

Use a fresh environment prefix or migrate the queues before switching modes.
RabbitMQ cannot change the type of an existing classic queue in place.
Existing local Compose deployments retain the legacy plugin mode by default.
The integration suite runs against the same RabbitMQ 4.4.2 image as Dev
without installing the delayed exchange plugin.

## Repository layout

```text
src/backend/   .NET solution, projects, tests, sample and Buf configuration
src/frontend/  Angular workspace, frontend tooling and browser tests
src/docker/    Local Compose configurations
eng/           Build, identity feed and deployment tooling
```

See the [sample client](src/backend/samples/MessageBridge.SampleClient/README.md) for publisher examples.

## Identity delivery operations

Use the [verified Identity package set](eng/identity-packages.md) for local testing. The existing queue stores the attempt count and parked state. Conflicting receipts remain quarantined separately.
Keep the additive schema during application rollback. Older workers may not respect parking. Pause delivery before rollback and verify pending IDs and due times before resuming.

Signal and review submissions can return 429 or 503. Keep the same ID and payload, observe Retry-After and leave protected operations pending. Credential refusals can be transient. Investigate repeated 401 or 403 responses before retrying. Twelve unsuccessful background attempts park the work.

Run `psql -X -f eng/check-identity-retries.sql` each minute against this product database under a monitoring role with read access. Route nonzero exits to the product on-call. Inspect `"IdentitySignalWork"` for `"State"='parked'` using a restricted operator connection. Check credentials, product registration and Identity capacity, reconcile any uncertain commit, and respect the last server delay. Record the incident and intended item. After correcting the cause, run `psql -X -v signal_id=UUID -f eng/resume-identity-signal.sql` under the maintenance role. Expect one returned ID. Verify a matching committed receipt and no pending duplicates. Never manually mark the work committed.

## Release MessageBridge packages

From Actions, run **Release Messages Packages** on main. Enter the run ID from a successful **Main Validation** push of the current commit. The first package release is 2.1.0. Later releases default to a patch increase. Choose minor for compatible features or major for breaking changes. One source commit can be released once. This workflow does not deploy the application.

Contracts, Publisher and Publisher.EntityFrameworkCore ship together. The release rebuilds and tests with the chosen version, checks exact internal dependencies, attests the archives, stages a draft and publishes to GitHub Packages under chanakya-net. It downloads and verifies the registry bytes and builds a clean consumer before publishing the matching GitHub Release. For the first release, verify all three package pages are public and linked to Sankrav.Messages, then check the consumer can read them. The nuget-release environment must allow only the main branch.

Only a completed release is ready for consumption. If publication stops, use **Re-run failed jobs** in the original run to reuse tested bytes. Keep the original tag and draft. The original commit must remain on main's history. If the script needs repair, use the [reviewed recovery procedure](https://github.com/chanakya-net/Sankrav.Identity/blob/main/README.md#recover-an-interrupted-publication) with Sankrav.Messages as the repository and signer. Never overwrite packages or bypass digest checks. Consumers adopt exact versions through separate PRs. Keep published NuGet versions independently of container image cleanup.
