# Sankrav Messages

Products choose recipients, keep consent evidence and supply the message or link. Messages operators
control application access, approved templates and sending budgets. Simulation sends no real messages.
Use isolated MetaTest for one consenting recipient. MetaDev can reach real customers. Keep MetaLive locked.

Use the SDK in `global.json`, Node.js 24.15+ within 24.x, Bun 1.4.5, Python 3.10+, Docker Compose and Buf.
Follow the [Identity package guide](eng/identity-packages.md) before restoring or building images.

## Run locally

Use synthetic accounts with MFA. For runtime credentials instead of files, see the
[Identity Publisher guide](eng/identity-publisher.md). In a separate
[Sankrav Identity](https://github.com/chanakya-net/Sankrav.Identity) checkout, prepare the simulation.

```sh
export IDENTITY_PROJECT=identity-simulation
export OPERATOR_IDENTITY_DIRECTORY="$HOME/.local/share/sankrav-messages-simulation/identity"
bash scripts/dev/setup-local-https.sh
docker compose -p "$IDENTITY_PROJECT" -f docker-compose.yml --profile https up -d --build --wait
python3 scripts/dev/prepare-messaging.py "$IDENTITY_PROJECT" sim "$OPERATOR_IDENTITY_DIRECTORY"
```

From this repository root with the same environment variables, start Messages.

```sh
sh eng/verify-identity-feed.sh
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml up --build -d --wait
```

Resolve `accounts.sankrav.test` and `messages.sankrav.test` locally. Trust the constrained Identity CA in the
test browser. Check that the migration succeeded. Enroll MFA and sign in to the
[local dashboard](https://messages.sankrav.test:5187/templates). An independent deployment administrator
must verify the person and approve only the requested scope.

```sh
# Use the pending request, verified alias, exact scope, deployment actor and reason.
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml exec -T admin dotnet MessageBridge.Admin.dll identity-pending
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml exec -T admin dotnet MessageBridge.Admin.dll identity-approve "$REQUEST" "$ALIAS" "$SCOPE" "$DEPLOYER" "$REASON"
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml exec -T admin dotnet MessageBridge.Admin.dll identity-work
```

Use `local:Simulated:` without a WABA. Sign in again after approval and verify the Identity link and protection
receipts. Keep local credentials private. Copy `.env.example` to `.env` and add `--env-file .env` before `-f`
for overrides. To stop without deleting volumes, run the following command.

```sh
docker compose -f src/docker/docker-compose.yml -f src/docker/docker-compose.identity-sim.yml down
```

### Real-message test

1. Run `./eng/configure-metatest.sh` with an approved test sender, WABA and phone-number IDs,
   one verified consenting recipient and a scoped temporary Meta token.
2. Set a **different private** `OPERATOR_IDENTITY_DIRECTORY`. In Identity, run
   `python3 scripts/dev/prepare-messaging.py "$IDENTITY_PROJECT" metatest "$OPERATOR_IDENTITY_DIRECTORY"`.
   Register `messages-metatest-web-local` on `messages-meta.sankrav.test`. Obtain separate operator approval.
3. Start from the Messages root.

```sh
sh eng/verify-identity-feed.sh
docker compose --env-file .env.metatest -f src/docker/docker-compose.metatest.yml -f src/docker/docker-compose.identity-metatest.yml up --build -d --wait
```

In the [MetaTest dashboard](https://messages-meta.sankrav.test:5188/templates), use **Test send** with
a published revision. Confirm the destination before sending. Check the timeline and recipient device.

## Connect an application to WhatsApp

1. As a Messages administrator, open **Applications → New application**. Check the sender, choose a permanent application ID, set sending access, message prices, a monthly balance and optional limits, and enter an audit reason. Complete fresh verification when prompted.
2. Transfer the one-time credentials directly to the calling backend's secret store. Wait for the connection to be ready before publishing. If you lose the credentials, rotate them. Rotation gives earlier active credentials up to 15 minutes of overlap. Revocation blocks sending and invalidates every version.
3. Under **Templates**, publish an approved revision to that application. Configure trusted HTTPS prefixes for links and any required budget. The calling application owns its internal permissions, recipient selection and consent evidence.
4. Use [application-only publishing](src/backend/src/MessageBridge.Publisher/README.md) with the issued
   application ID and environment prefix. Set `ApplicationOnly=true`, `UtilityApplication` and `EnvironmentPrefix`.
   Leave tenant settings empty. Point `UtilityConnectionVariable` and `UtilityKeyVariable` to the names of
   separate backend secrets for the AMQPS URI with URL-encoded password and the base64 encryption key. Never place them in headers, logs or browser code.
5. Use the manifest token for templates and status, the control token for contacts and files. Keep the same
   application-wide ID across retries. See the [sample client](src/backend/samples/MessageBridge.SampleClient/README.md).

**Message prices.** Record the rate card and GST under **Meta rates**. Under **Applications → Settings**, price
utility, OTP and marketing separately in INR including GST, at least Meta's rate plus GST. Recheck saved prices
after each rate increase. Changes apply prospectively. Legacy applications bypass the balance check until priced.
Enabling charging is irreversible.
Only Indian recipients (+91) have rates. Check the available balance before sending.
Each reservation is spent on billable delivery or released on failure or free delivery.

**Platform setup.** Apply migrations and deploy Admin and Worker together. Use the same versioned Azure Key Vault
RSA URI for `Applications__VaultKey` on both. Grant wrap and unwrap to their managed identities and keep every
referenced key version available. On Dev use the [Worker agent settings](deploy/k3s/worker.yaml) and omit all three management settings.
Only for direct management without the agent, configure Worker with `Applications__ManagementUri` with the HTTPS RabbitMQ
management endpoint ending in `/api/`, plus `Applications__ManagementUser` and `Applications__ManagementPassword`.
Match the environment prefix and virtual host. For local MetaTest, start Worker before Admin and preserve
the isolated `application-keys` volume alongside the database.

## WhatsApp template categories

Choose **Templates → New template → Message category**. The template ID keeps the same category across revisions and languages. Use a new ID to change category. Existing templates and older V2 requests default to utility.

| Category | When to use it | Before sending |
| --- | --- | --- |
| Utility | An update about a specific order, transaction or service | Keep promotions out of the message. A discount already applied to an invoice is different from an offer for a future purchase. |
| Authentication | A customer requests a one-time code | Choose a copy button, a code with a purpose, or another Meta preset. Your app generates and verifies the code for each job and enforces expiry. |
| Marketing | Offers, announcements, or service updates that also promote a product | Obtain permission covering marketing, honor withdrawals and provide a working opt-out. A STOP suggestion alone does not configure a reply handler. |

Use **Browse Meta library** for Utility or Authentication. For an existing approval, choose **Import from Meta**
and **Map template**. Enter a local ID, purpose and examples. Select **Import mapping**, then **Application access**,
the application, an audit reason and **Publish selected**. Check the published ID in the application's manifest.

- Utility creates an editable copy for separate review. Set approved website prefixes, check example values and replace any unsupported actions before submission.
- Authentication uses Meta’s library name and preset wording. **Code with purpose** lets you set a fixed phrase such as “Vehicle pickup” or supply a job reference in the second field at send time. Meta tags this preset for financial services. Availability and approval depend on your account. The standard copy-code format remains available under **New template**.
- One-tap and zero-tap require a WhatsApp handshake and one to five Android package and signing-hash pairs.
  Zero-tap additionally needs a broadcast receiver and terms acceptance. Copy code needs no Android integration.
- Use a 1–90 minute expiry notice to match the product’s code lifetime. WhatsApp’s delivery timeout is separate and defaults to 600 seconds. Choose 30–900 seconds to stop retries before expiry.
- Opening the revision and its application details checks the signed-in operator online. Viewing change history, submitting, publishing and sending tests require MFA within the last 30 minutes and a one-use proof valid for at most 120 seconds.
- Run **Validate** before submission. Wording hints reflect prior rejections. Meta decides approval.
  Verify category, locale and components again before publication.

Use the V2 [publisher](src/backend/src/MessageBridge.Publisher/README.md) and [contract](src/backend/src/MessageBridge.Contracts/README.md). Deploy updated consumers before publishing the new categories. Where governance is enabled, configure rates by category and retain consent records for each template purpose. Product grants, exact locale, sender policy, approval freshness and test-recipient restrictions still apply.

See Meta’s [template API](https://developers.facebook.com/docs/graph-api/reference/whats-app-business-account/message_templates/), [authentication options](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/authentication-templates/authentication-templates/), [library settings](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/template-library/), [delivery timeout](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/time-to-live/) and [WhatsApp Business Messaging Policy](https://business.whatsapp.com/policy).

## Build and test

Run from the repository root. Build the frontend before Admin tests.

```sh
sh eng/verify-identity-feed.sh
(cd src/frontend && bun install --frozen-lockfile --ignore-scripts && bun run build)
dotnet restore src/backend/MessageBridge.sln
dotnet build src/backend/MessageBridge.sln -c Release --no-restore
dotnet test src/backend/MessageBridge.UnitTests.slnf -c Release
```

Install Chromium with `(cd src/frontend && bun x playwright install chromium)`. Keep Docker running.

```sh
(cd src/frontend && node --test quality/*.test.mjs && bun run lint && bun run test && bun run test:ui)
DOTNET_ENVIRONMENT=Test dotnet test src/backend/tests/MessageBridge.IntegrationTests/MessageBridge.IntegrationTests.csproj -c Release
(cd src/backend && buf lint)
```

The category journey runs with `(cd src/frontend && node tests/browser/categories.mjs)` against the isolated local simulation. It uses the same approved synthetic account and certificate settings as `tests/browser/identity-sign-in.mjs`. It creates, reviews and retires synthetic revisions and refuses to run against MetaTest.

Run coverage and architecture checks from the repository root.

```sh
bash eng/verify-coverage.sh
python3 scripts/quality/dependencies.py
python3 -B scripts/quality/test_dependencies.py
bash scripts/quality/test-analyzer.sh
```

## Dev deployment

The owner starts and approves [cluster releases and recovery](deploy/k3s/README.md) separately from merging.

**Add a service.** Register its Dockerfile in `scripts/infra/services.json`, for example

```json
{ "reports": { "dockerfile": "src/backend/src/MessageBridge.Reports/Dockerfile" } }
```

After the first build, complete the manual setup.

- Make the new GHCR package public. The first build stops with a message until
  then.
- Describe the app in `deploy/k3s` and add it to `release.sh`. Add it, its
  addresses and its secrets to `infra/azure/platform/cluster/products/messaging.yaml` in
  Sankrav.Identity.
- Store secret values in the vault `kv-sankrav-msg-dev`. Then add their names to
  `.tofu/bootstrap/cluster`, so that the cluster may read them.
- An app that uses the database needs its own role. The Common database owner
  adds it to `scripts/db/bootstrap-dev-messaging.sql` and runs it. Grant its
  tables in a migration like `RuntimeTableAccess`. Verify grants to Admin and Worker.

### What stays in Azure

Manage these roots in the group `Sankrav-dev-Messaging` under POC Deployments.
The owner reviews and applies each root manually.

| Root | Content | State |
| --- | --- | --- |
| `.tofu/bootstrap/messaging` | Group, state storage and the GitHub identities | `bootstrap/dev.tfstate` |
| `.tofu/bootstrap/cluster` | What the cluster may use: identities and secrets | `bootstrap/cluster.tfstate` |
| `.tofu/envs/dev/messaging` | Key vault, identities of the apps, copies of the login keys | `workload/dev.tfstate` |

Use OpenTofu 1.9+, Azure CLI and jq with your Entra account. If state is missing or the group differs,
stop and verify the subscription, tenant, backend and blob versions. Never initialize a replacement
empty state for an existing group.

Use `scripts/infra/plan-dev-bootstrap.sh` for an unsaved messaging bootstrap plan. For the other two roots
set `TF_VAR_subscription_id` and `TF_VAR_tenant_id`, then run `tofu init` and `tofu plan` in each directory.
Review the whole plan. Reject deletion or replacement of any vault, identity or storage account.

Keep the former Container Apps federation subject in `.tofu/modules/dev-foundation/federation.tf` aligned
with GitHub on transfer or rename. Keep state for the unrelated roots directly under `.tofu/bootstrap`,
`.tofu/envs/dev`, `.tofu/envs/shared` and `.tofu/envs/prod` isolated.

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

With `Utility__Rules__ConsentUntilEndDate=true`, consent lasts until the product's `Until` date.
Send an earlier date for a shorter term. Enabling this in Dev affects all applications, including Retail,
and can reactivate stored consents previously blocked by `Utility__Rules__ConsentDays`. Changing
`Utility__Rules__Notice` blocks mismatched notices. Reverting can reactivate unexpired permissions.
Review existing grants and withdrawals before either change.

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
keep `MessageBridge__Topology__Durable=true`. Use a fresh environment prefix or migrate the queues before
switching. RabbitMQ cannot convert classic queues to quorum in place. Preserve legacy plugin support for
existing local Compose deployments until migration.

## Identity delivery operations

Pause delivery before rollback. Retain the additive schema and check pending IDs and due times before
resuming, since older workers may ignore parking. Keep conflicting receipts in quarantine.

Preserve IDs and payloads on retry. Honor `Retry-After` on 429 or 503 and keep protected operations pending.
Investigate repeated 401 or 403 responses before retrying.

1. Run `psql -X -f eng/check-identity-retries.sql` every minute against the product database with a read-only
   monitoring role. Route nonzero exits to the product on-call.
2. Inspect `"IdentitySignalWork"` for `"State"='parked'` through a restricted operator connection. Record the
   incident and intended ID. Check credentials, registration and capacity. Reconcile uncertain commits and
   respect the last server delay.
3. After repair, use the maintenance role to run `psql -X -v signal_id=UUID -f eng/resume-identity-signal.sql`.
   Check the exit status. `\gset` captures the ID internally. Verify a matching committed receipt and no
   pending duplicates. Never mark a signal committed manually.

## Release MessageBridge packages

Restrict `nuget-release` to `main`. Run **Release Messages Packages** on that branch with the successful
**Main Validation** push run ID for its current commit. Use patch by default, minor for compatible features
and major for breaking changes. Release a commit once. Check that all three package pages are public,
linked to Sankrav.Messages and readable by the consuming repository's Actions token.

Only a completed release is ready for consumption. If publication stops, use **Re-run failed jobs** in the original run to reuse tested bytes. Keep the original tag and draft. The original commit must remain on main's history. If the script needs repair, use the [reviewed recovery procedure](https://github.com/chanakya-net/Sankrav.Identity/blob/main/README.md#recover-an-interrupted-publication) with Sankrav.Messages as the repository and signer. Never overwrite packages or bypass digest checks. Consumers adopt exact versions through separate PRs. Keep published NuGet versions independently of container image cleanup.
