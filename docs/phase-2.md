# Phase 2 · Utility templates and invoice delivery

This is a private test system. Customer traffic and live spending stay disabled. The operator decision on 19 December 2026 supersedes the proposed organizational login for this phase. Use local named accounts with one access level. Every enabled operator manages all products. The service records each account separately. OIDC and organizational MFA integration are deferred.

## Start the local catalog

For the complete simulated stack, run `docker compose up` and follow the
[local sign-in steps](local-development.md#sign-in). The following manual setup is an alternative
for running the host from source. Stop the Compose Admin service first if it occupies port 5187.

Build the [Angular client](../src/frontend/admin/README.md) from the repository root using Node.js 24.15+ (24.x) and Bun 1.4.5. Use a dedicated PostgreSQL 17 database and .NET SDK 10.0.302 or a compatible feature-band patch. For the default local development database, start PostgreSQL with `docker compose up -d --wait postgres`. Adjust the connection below for a separate database or changed Compose settings. Inspect counts with [the read-only inventory](../scripts/db/phase1-inventory.sql) before upgrading a populated database.

```bash
bun install --frozen-lockfile --ignore-scripts
bun run build
export Database__Host=127.0.0.1 Database__Port=5436
export Database__Database=messagebridge_dev Database__Username=dev Database__Password=dev
export MessageBridge__WhatsApp__Mode=Simulated
export Utility__Environment=local
export ASPNETCORE_URLS=https://localhost:5187
dotnet tool restore
dotnet restore MessageBridge.sln
dotnet ef database update --project src/MessageBridge.Infrastructure --configuration Release
dotnet run -c Release --project src/MessageBridge.Admin -- seed
dotnet run -c Release --project src/MessageBridge.Admin -- account operator-one
dotnet run -c Release --project src/MessageBridge.Admin
```

Supply a unique 14–256 character password on standard input to the account command. For hidden entry in zsh use the following in place of the account line.

```zsh
read -rs 'local_password?Operator password: '
printf '%s\n' "$local_password" | dotnet run -c Release --project src/MessageBridge.Admin -- account operator-one
unset local_password
```

Use the local ASP.NET Core development certificate. Open [Templates](https://localhost:5187/templates). The header should show local simulation. The HTTPS readiness route is `/health/ready`. The default Compose worker remains Disabled. The dashboard and its simulation can run without a broker.

- Repeat the account command with another lowercase identifier for a second operator. Using an existing name rotates the password, enables the account and revokes its sessions. To disable it, use `dotnet run -c Release --project src/MessageBridge.Admin -- disable operator-one`. There is no registration endpoint. Only local Compose automatically provisions the first operator.
- Defaults are 30 minutes idle and 480 minutes absolute. Set `Admin__IdleMinutes` and `Admin__AbsoluteMinutes` to override. Five failed passwords lock an account for five minutes. Foreground typing and pointer actions refresh idle time at most once per 15 seconds through a CSRF-protected activity request. It carries no draft content. A failed activity request displays a warning without taking keyboard focus. Save your work promptly if it appears. A confirmed session loss or unavailable account check still clears the protected view. Session and operation polling do not extend idle time. Activity never changes the absolute deadline. HTTPS, secure HTTP-only cookies, server-side sessions and CSRF checks apply across management routes.
- Set `Admin__KeyDirectory` to a protected, persistent, shared key directory when running multiple instances. Protect the volume at rest and restrict access to the service identity. Keep the database, TLS key, key ring and browser on private infrastructure. Treat the product outbox key ring separately. Losing it can make unpublished rows unreadable.
- The seed command creates synthetic drafts for six transaction types, two English locales, PDF and text receipts, separate Retail and Garage invoice links, and the three test applications. It grants nothing. Only the local simulation accepts this command. Example tenant is `shop-demo`. The example links begin with `https://retail.example.com/invoices/` and `https://garage.example.com/invoices/`. These prefixes, the one-hour freshness window and the predecessor policy are local test choices.

## Operator exercise

1. Open the English (US) text variant of `payment_received`. Inspect the simulated receipt and merchant values. Change an example, save and submit the saved version. A background job processes the operation. In simulation, review succeeds without contacting Meta. The separate simulated inventory contains `sample_receipt`.
2. Check the application comparison, select Retail and Garage, enter a short reason and publish. Each row has an independent concurrency version. A conflict returns 409. Review current state before retrying a failed row. Applications see only current, eligible grants in their manifest.
3. Create a successor or translation. A newer draft does not replace a published revision. Publication can be immediate or scheduled. A due activation is checked again under the catalog lock. A blocked change retains the old default. Publishing a previous eligible revision is a rollback for future intake.
4. Withdraw Garage. Unsent requests pinned under earlier Garage grants of that key, locale and variant are also blocked. Retail continues. Disable or retire the revision to block all products. These controls cannot recall a committed attempt. Use the change history and per-revision request counts to check outcomes.
5. For a PDF or image draft upload a synthetic sample only. Abandoned draft media expires after 24 hours. The provider creation flow uses the saved protected sample. The message endpoint is never called by template management. Do not put customer data, secrets or live links in examples or reasons.

## Register test products without seeding

Use the Admin command against the migrated private test database. For MetaTest, first configure the [test sender and secret references](phase-1.md) and set `Utility__Environment` to the agreed test environment. The environment, mode and WABA must match the worker. Supply each product's authorized test tenants and approved HTTPS prefixes from deployment configuration. Do not reuse the local examples.

```bash
export Utility__Bindings__retail__Tenants__0="${RETAIL_TEST_TENANT:?required}"
export Utility__Bindings__retail__Prefixes__0="${RETAIL_TEST_PREFIX:?required}"
export Utility__Bindings__garage__Tenants__0="${GARAGE_TEST_TENANT:?required}"
export Utility__Bindings__garage__Prefixes__0="${GARAGE_TEST_PREFIX:?required}"
dotnet run -c Release --project src/MessageBridge.Admin -- product retail
dotnet run -c Release --project src/MessageBridge.Admin -- product garage
```

Use consecutive numeric indices for more tenants or prefixes. At least one tenant is required. Omit all prefixes for a product without URL buttons. Each configured prefix must be an absolute HTTPS URL ending in a slash without credentials, query, fragment or storage host.

To add a second Retail shop, keep the first tenant and all approved prefixes in the configuration above. Add the next tenant and run the same command again.

```bash
export Utility__Bindings__retail__Tenants__1="${RETAIL_SECOND_TEST_TENANT:?required}"
dotnet run -c Release --project src/MessageBridge.Admin -- product retail
```

The command records an audit entry for each registration or tenant expansion. A repeat with the same values is safe. It refuses to remove tenants, change prefixes or update disabled products. New shops can use the product’s existing template grants. Include the shop in the publisher’s allowed tenant list if configured.

Registration makes no provider calls and creates no templates or grants. Configure the product credentials separately, then import or create approved test templates and publish each grant explicitly. The seed command stays restricted to local simulation.

## Worker and product configuration

Use the same environment, mode, WABA and PostgreSQL schema on the worker and admin. Give each application its own random 32-byte Base64 route secret, independent of the digest key, provider token and service credentials. Only that application and the delivery worker need its route secret. Use a secret manager outside a disposable test. Environment settings with a variable name refer to the secret in that separate variable.

| Setting | Use |
|---|---|
| `MessageBridge__Topology__EnvironmentPrefix=local` | Required nonempty publisher and worker prefix. The sample defaults to local. |
| `MessageBridge__WhatsApp__DigestKeyEnvironmentVariable=MB_DIGEST` | Worker secret reference. Use at least 32 unpredictable characters. Keep stable through the replay window. |
| `Utility__Bindings__retail__KeyVariable=MB_RETAIL_ROUTE` | Worker uses this variable for the isolated retail queue. Repeat with a separate secret for garage. |
| `Utility__Bindings__retail__Policy=Allow` | Simulated funds and eligibility. Missing policy denies. Test denial with Deny, Timeout or DenyFinal. |
| `Utility__Bindings__retail__ManifestKeyVariable=MB_RETAIL_MANIFEST` | Admin reads this bearer credential for GET /product/manifest. Use a unique secret of at least 32 characters per product. |
| `Utility__Bindings__retail__RegistrationKeyVariable=MB_RETAIL_FILES` | Admin reads a separate bearer credential for POST /product/files from a trusted scanning service. |
| `Utility__Bindings__retail__Container` and `Utility__Bindings__retail__Prefix` | Worker-only trusted HTTPS Azure Blob container without a query, followed by a single fixed path segment. |
| `Utility__FreshMinutes`, `Utility__SyncMinutes` | Local defaults 60 and 15. Manual refresh observes cooldown and backoff. |
| `Utility__MaxBytes` | Lower this to apply a stricter provider limit. The upper bounds are 10 MiB for PDF and 5 MiB for JPEG or PNG. |

Use broker ACLs to grant product send access only to its own exchange. Require TLS outside loopback. Bind `<prefix>-utility-v2-<app>` with no legacy consume topology. Restrict read access to worker queues, fault queues, backups and operator audit. A missing or unusable binding must be corrected before enabling publishers. Keep old route secrets available until their queues drain. Quarantine uncertain receipt evidence instead of replaying it.

To exercise the local **simulated** path from the default Compose broker, start the broker with `docker compose up -d --wait rabbitmq`. Use a dedicated worker process with the database and simulation variables above. Unset the Admin URL first. Choose a unique test prefix so the worker cannot share queues with the default worker. Set the same prefix on the sample. Use the same shell for this disposable demonstration.

```bash
export DOTNET_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5291
export RabbitMq__Host=127.0.0.1 RabbitMq__Username=bridge RabbitMq__Password=bridge-local
export MessageBridge__Topology__EnvironmentPrefix=utilitylocal BRIDGE_PREFIX=utilitylocal
export MessageBridge__Tenants__AllowedTenantIds=local-test
export MB_DIGEST="$(openssl rand -hex 32)" MB_RETAIL_ROUTE="$(openssl rand -base64 32)"
export MessageBridge__WhatsApp__DigestKeyEnvironmentVariable=MB_DIGEST
export Utility__Bindings__retail__KeyVariable=MB_RETAIL_ROUTE Utility__Bindings__retail__Policy=Allow
dotnet run -c Release --project src/MessageBridge.Worker &
worker_pid=$!
```

Wait for worker readiness. Publish the grant from the admin page first. Keep the expiry and message ID stable on a business retry. The sample outbox uses an in-memory product database. Restart coverage uses PostgreSQL in the integration suite.

```bash
export BRIDGE_UTILITY_KEY="$MB_RETAIL_ROUTE" BRIDGE_APP=retail BRIDGE_TEST_RECIPIENT=+12025550123
export BRIDGE_EXPIRES_UTC="$(python3 -c 'from datetime import datetime,timezone,timedelta; print((datetime.now(timezone.utc)+timedelta(hours=1)).isoformat())')"
export BRIDGE_REQUEST_ID="$(uuidgen)"
dotnet run -c Release --project samples/MessageBridge.SampleClient -- --direct --utility
export BRIDGE_REQUEST_ID="$(uuidgen)"
dotnet run -c Release --project samples/MessageBridge.SampleClient -- --outbox --utility
kill -TERM "$worker_pid"
```

## Attachment trust boundary

The product selects the number and keeps the original. Register the final scanned object in the private API with the registration bearer secret. The server derives the application. The storage path under the configured container is `<prefix>/<tenant>/<objectRef>`. Each segment is an opaque identifier. The worker accepts no custom fetch host or signed storage URL. Use Storage Blob Data Reader on the required private containers for the system-assigned managed identity. Disable anonymous access. Use private DNS and endpoints.

```json
{
  "tenant": "shop-demo",
  "objectRef": "doc-demo-1042-v1",
  "eTag": "\"opaque-azure-etag\"",
  "mime": "application/pdf",
  "length": 2048,
  "filename": "INV-1042.pdf",
  "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "expires": "2027-01-15T12:00:00Z",
  "clean": true
}
```

Replace the illustrative metadata with actual values. The registration service must verify the scan, file validity, customer pairing and ownership. Repeat an existing registration with clean set to false to quarantine it. Replacing a file requires a new reference. The delivery worker checks registration, extension, MIME, size, conditional ETag, content signatures and full digest. It holds the bounded file in memory only. It performs no malware scan or PDF rendering. A file saved by the customer cannot be recalled. A SecureLink opens in the product. MessageBridge does not probe it or record clicks.

## Compatibility and rollback

| Product and outbox | Worker and schema | Result |
|---|---|---|
| Existing v1 or previously persisted v1 row | Phase 1 or Phase 2 | Existing WhatsApp fixtures and email behavior continue. |
| Phase 2 packages sending v1 | Phase 2 | Same v1 descriptors, queues and tags 1–8. |
| Matched Phase 2 packages sending v2 | Phase 2 with UtilityCatalog and configured binding | Protected typed outbox, dedicated encrypted route and a pinned dispatch. |
| Any typed v2 work | Legacy worker only | Stop writers and quarantine the v2 queue. Never route it to a v1 consumer. |

Run inventory separately on every producer and the worker. Apply `20261219105215_UtilityCatalog` after WhatsAppDispatchEvidence. The existing protected product outbox schema needs no additional columns. Upgrade older product schemas to the Phase 1 protected outbox first. Keep the existing unique business ID restrictions. Never infer historical ownership or delivery from completion.

Deploy compatible readers, verify readiness and route isolation, then enable the private admin host and lastly the typed test writers. Build the private host using `docker build -f src/MessageBridge.Admin/Dockerfile .`. Supply the HTTPS certificate via a restricted mount and Kestrel configuration on 8443. The local Compose stack binds the simulated Admin host to loopback only. Deploy the default runtime target with your own certificate outside local development. Roll back by stopping typed writers, disabling affected revisions, draining or quarantining typed work, and restoring compatible binaries. Keep the additive schema, identity records, protected keys, decisions, original files and unresolved attempts intact.

## Runtime images

The three images use digest-pinned .NET 10 Alpine 3.25 build inputs. [The runtime preparation script](../eng/container-rootfs.sh) installs a small set of signed Alpine packages into an empty directory. It keeps the package inventory for scanning, CA certificates, ICU, time zone data and the GSS library Npgsql probes. Worker and Admin use the shared .NET runtime. The migration image runs a self-contained musl bundle.

The final stages run as UID 1654 without a shell, package manager, SDK or dump utility. Use direct commands such as `docker exec <worker> dotnet MessageBridge.Worker.dll --check-ready` for health checks. For a read-only root filesystem, mount writable temporary storage at `/tmp` and `/home/app` and provide persistent protected storage for the Admin key ring. Rebuild with fresh package indexes when refreshing the base digests. The validation workflow builds for AMD64 and ARM64 and uploads a separate AMD64 Trivy report for each image.

## Provider boundary and review

The local wording check permits invoice descriptions such as “Total after discount is final.” It continues to block promotional wording such as “discount code” and “20% off”. Meta still reviews each submission.

A real test uses the separate [Phase 1 MetaTest settings](phase-1.md), an operator-approved test recipient, the [test product registry](#register-test-products-without-seeding), test WABA and exact approved locales and prefixes. Confirm limits, predecessor behavior and product ownership before enabling it. Set `Utility__ProviderWrites=true` on Admin only for authorized test template creation. Media example upload also requires `Utility__MetaAppId`. Import and status lookup use the configured WABA. A definite refusal ends the operation and marks the frozen revision Rejected. The editor shows a safe reason with any numeric Meta codes. Use **Create corrected revision** and review the new draft before submitting. A rejected create without a provider ID has no status to refresh. Inventory errors leave the search or mapping form open.

During sample upload or template creation, HTTP 429 or a numeric Graph `error.code` of `4`, `80007` or `80008` schedules the same frozen revision for retry. The code takes precedence over the HTTP status and transient flag. A matching subcode alone does not trigger a retry. The editor shows the original HTTP status, any numeric codes and the next retry time. Backoff starts at two minutes and doubles up to one hour. A longer Retry-After delay or HTTP date takes precedence. No new revision is needed. Disable or retire the revision to stop a scheduled retry.

An uncertain create, including a lost response, stays on lookup by immutable provider name and locale. A rate limit during lookup delays only that lookup. This retry policy applies only to template management. It does not resubmit customer messages or reopen previously rejected revisions. Earlier uncertain operations have no retained HTTP refusal evidence. Verify those against Meta before making any replacement decision. Previously blocked dispatches remain terminal. Verify the block and obtain a fresh business decision with a new message ID if still appropriate.

The worker retries failed media deletes on subsequent sweeps and continues through the remaining receipts. A successful delete or 404 completes cleanup. Use the logged preparation ID to investigate persistent failures.

Review expired preparation leases, missing media receipts, pending cleanup, uncertain operations and Held attempts. A crash before the submission cutoff cannot authorize a send. The original message ID never triggers a second submission. When a media rejection is definitive, review the provider evidence and authorize a fresh product intent with a new ID if appropriate. Only that new decision prepares a new upload. Never do this after acceptance or an uncertain response. Provider acceptance is separate from receipt, read status and file access. Signed delivery updates and automated recovery belong to Phase 3. Live consent, capacity and budget controls remain later work.
