# Operator sign-in through Sankrav Account

MessageBridge.Admin is the only relying party. Product endpoints, webhook signatures, recipient encryption,
the RabbitMQ publisher, dispatch and reporting workers do not authenticate with operator sessions.
Deployment staff verify named Admins. Admin approval is an independent decision within the exact
`environment:sender-mode:WABA` scope. A contact match, shared alias or membership of another product
cannot authorize anyone. Stop a rollout if the approval owner or independent recovery operator is missing.

## Package and migration boundary

Use SDK 11.0.101. The local read-only feed in `eng/identity-feed` carries the three 1.1.0-preview.4
artifacts built from Sankrav.Identity `a91849fb221994b13a7010a6f1091c83ece0cb4f`. NuGet.Config maps
`Sankrav.Identity.*` to this source. Check the approved hashes before restoring. An offline copy
means untrusted builds need no private registry token. Review any change to the feed and its manifest
against the independent release record. Never overwrite a published version. For the next version, build
from a clean committed provider tree, run `scripts/dev/verify-sdk.sh`, compare the dependency graph and
replace the artifacts, SHA256SUMS, sample and exact version pin together. No registry publication is
part of local verification. Keep the older producer packages available for .NET 10 clients.

Inventory the target schema and deployment before applying the additive EF migrations. Record counts of
operators by state, live sessions, audits, pending sends and receipts, balances and open statements in a
restricted location. Take and rehearse a backup, including the Data Protection ring and recipient keys.
Check scope and WABA, independently verify the immutable owner behind every login and retain ambiguous
aliases as disabled history. The additive migrations preserve IDs and prior rows. A password hash is now
nullable. The federated host has no local password sign-in or password reset command. Remove legacy hash
material only after verified rollback and the retention window. Do not log authentication inputs.

### Cutover order

Do not roll old and federated Admin binaries side by side. Close dashboard ingress, drain active requests
and stop **every** password-capable Admin replica. Verify the replica count is zero before applying the additive
migration. With traffic still closed, revoke every legacy session using the following deployment-owner update
once the new column exists. Verify zero rows remain eligible, then start only the federated image, check
readiness, verify receiver operation, approval and denial, and reopen the approved cohort. Queue retries for
Admin-served product and receiver paths during the pause. Continue compatible dispatch workers and webhooks.

```sql
BEGIN;
UPDATE "OperatorSession" SET "Revoked"=true, "RevokedAt"=now(), "RevocationReason"='federation_cutover'
WHERE "IdentityLinkId" IS NULL AND NOT "Revoked";
SELECT count(*) FROM "OperatorSession" WHERE "IdentityLinkId" IS NULL AND NOT "Revoked";
COMMIT;
```

## Disposable local simulation

Use separate private directories for the pilot and the two databases. Check for existing Compose projects,
occupied ports and certificate files before startup. The simulated issuer is
`https://accounts.sankrav.test:8443`. The callback is
`https://messages.sankrav.test:5187/auth/identity/callback` and the signed-out landing is
`https://messages.sankrav.test:5187/auth/logout-callback`. Use the exact names, including in browser DNS.
Trust only the local constrained CA in the test browser profile. Do not disable certificate validation.
The Identity Worker and Admin share an internal network. Host port 5187 maps to the web listener on 8443.
The Worker uses the internal Admin listener on 5187. Browser requests to the receiver paths return 404.

In the Identity repository use a fresh synthetic project. The setup command creates a constrained CA.
The handoff script issues a product-specific leaf and writes only four scoped credentials plus TLS
files under a new operator-private directory. Do not place it inside either build context.

```sh
export IDENTITY_PROJECT=identity-simulation
export OPERATOR_IDENTITY_DIRECTORY="$HOME/.local/share/sankrav-messages-simulation/identity"
bash scripts/dev/setup-local-https.sh
docker compose -p "$IDENTITY_PROJECT" -f docker-compose.yml -f docker-compose.messages.yml \
  --profile https up -d --build --wait
python3 scripts/dev/prepare-messaging.py "$IDENTITY_PROJECT" sim "$OPERATOR_IDENTITY_DIRECTORY"
```

In the Messaging repository with the same exported environment, start the matching stack.

```sh
sh eng/verify-identity-feed.sh
dotnet restore MessageBridge.sln
docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml up -d --build --wait
```

Opening the bare Compose project can exercise infrastructure and the worker. The identity overlay supplies
the TLS names, private listener, CA, credentials and service network needed for operator access.
Confirm the simulated sender and exact scope before testing. Use only test identities and isolated sinks.
Enroll an authenticator in the account portal before the first login. A failed MFA requirement returns
the enrollment instruction and cannot grant access.

## Independent approval for Admins

The commands here apply to Admins. For an existing deployment first follow the
[role cutover procedure](operator-roles.md). Invited Template Managers sign in from the private link.
They never need a deployment command or an approval reference.

1. Start sign-in from the dashboard. After valid MFA and online status, an unknown subject gets a ten-minute
   opaque request. There is no session or link signal yet. Use `identity-pending` on the private deployment host.
2. Independently verify the person and proposed named local alias. The deployment actor must be distinct.
   Never approve a request on the strength of a contact, HTTP header, screenshot or request ID alone.
   Run only through restricted, attributable deployment access. Record the deployment job and immutable
   administrator identity separately from the supplied audit alias.
3. Supply the exact scope from the approved configuration. The default simulation with an empty WABA uses
   `local:Simulated:`. A WABA of 123 uses `local:Simulated:123`. A mismatch must fail.
4. Require a new login. The durable worker sends LinkEstablished and then ProtectedBusinessHistoryEstablished
   with distinct stable IDs. Until both matching receipts commit, the dashboard remains closed.
   Recheck `identity-work` and sign in again after protection completes.
5. Disable locally to stop dashboard access without disabling dispatch. Re-enable only after a new
   independent review. Old sessions remain invalid and a new approval is required.

Run these commands with the same Compose project and overlay. Values below are shell variables. Keep
reasons short and non-sensitive. Access to Docker itself is a privileged deployment capability.

```sh
operator_command() {
  docker compose -f docker-compose.yml -f docker-compose.identity-sim.yml exec -T admin \
    dotnet MessageBridge.Admin.dll "$@"
}
operator_command identity-pending
operator_command identity-approve "$REQUEST" "$ALIAS" "$SCOPE" "$DEPLOYER" "$REASON"
operator_command identity-work
operator_command identity-deny "$OTHER_REQUEST" "$SCOPE" "$DEPLOYER" "$REASON"
operator_command identity-disable "$ALIAS" "$SCOPE" "$DEPLOYER" "$REASON"
operator_command identity-enable "$ALIAS" "$SCOPE" "$DEPLOYER" "$REASON"
```

## Security boundaries and failure handling

- Configure OperatorIdentity under a single pinned issuer, public origin, client, product and four independent
  credential references. The references are checked against the client and product. Use a read-only secret
  directory with one exact file per reference. Rotate through a coordinated change and confirm denial of retired
  material. A denied key ID remains rejected even while a JWKS snapshot is cached.
- Use the host-only Strict local cookie and Strict CSRF cookie. The transient Lax correlation cookie contains
  a random handle. Verifier and evidence live in protected storage, with a five-minute attempt and at most
  two minutes to complete. Only the original tab knows the completion secret. Strip callback queries at ingress.
- The default local limits are 30 idle minutes and eight hours absolute, capped by provider expiry.
  Polling never extends idle expiry. Explicit activity is coalesced for up to one minute or a quarter of
  the idle window, whichever is less. Business transactions keep their existing lock order.
  The operator commit guard takes a separate identity lock last. Reconciliation never takes dispatch locks.
- Ordinary reads may reuse a current status for less than 300 seconds. Writes require online status.
  Sensitive reads and writes also require MFA less than five minutes old and a one-use proof lasting at
  most 120 seconds. Never retry an irreversible request automatically after reauthentication.
- Set `OperatorIdentity__AdmissionPaused=true` or `OperatorIdentity__SensitiveActionsPaused=true` to freeze
  the affected surface. Keep the central client on admission hold during recovery so its authenticated
  status, snapshot and termination calls continue. Disabling a sole client stops those service calls too.
- Preserve prior denials across gaps. An exact event replay is acknowledged after its prior transaction.
  A conflicting payload, missing history or unknown outcome requires investigation. Use `identity-work` to
  inspect pending signals, terminations, quarantine, review gaps and application receipts. Preserve the last
  proven position. A snapshot cannot replace a missing case payload. Request bounded provider replay.
- If history cannot be reconstructed, stop admission and verify the baseline independently against retained
  events, snapshots and prior denials. Run
  `operator_command identity-reconcile "$SCOPE" "$VERIFIED_POSITION" "$DEPLOYER" "$REASON"` only on an
  uncertain stream. This invalidates affected local sessions and attempts, keeps security floors and
  tombstones, resets the lease and requires another reconciliation before admission. Never jump blindly to head.
- Local sign-out commits a local denial and termination work before deleting the cookie. If Identity is
  unavailable, termination stays pending. Sign-out everywhere is a separate account portal decision.

## MetaTest, hosted deployment and rollback

Use `prepare-messaging.py "$IDENTITY_PROJECT" metatest "$OPERATOR_IDENTITY_DIRECTORY"` with a different
private output directory. Use only `docker compose -f docker-compose.metatest.yml -f docker-compose.identity-metatest.yml`
with an independently configured isolated MetaTest WABA and the `messages-metatest-web-local` registration.
Its origin is `https://messages-meta.sankrav.test:5188`. Keep writes off. This client is seeded disabled.
For application receipts, enable the product on Identity via SessionsEvents__ApplicationReceivers first.
Only then enable OperatorIdentity__ReportApplication on Messaging. Both local overlays enable the matching
pair. An unnegotiated receiver leaves enforcement unknown. Check identity-work before calling it healthy.
Apply a central admission hold before enabling it for service readiness. Confirm both DNS directions,
the private receiver and exact service-purpose separation before releasing the hold. Do not send a message
or change a template as a side effect of this verification.

Hosted test and production clients start disabled. Configure `OperatorIdentity__ReceiverOrigin` to the
separate private HTTPS name in the reviewed registration and `OperatorIdentity__ReceiverPort` to its
private Kestrel port. Route only the two signed receiver POST paths there. Block public access at ingress.
Production uses `messages-web-production`, product `messages`, and a production issuer and WABA.
Use a shared protected Data Protection ring across Admin replicas. Keep the published image read-only.

Before promotion, rehearse failure of each identity dependency, credential retirement and post-restore
denial replay. Require a security review, accountable operators, two-replica tests and rollback evidence.
Freeze link approval and admission and leave receipt delivery and reconciliation running during rollback.
Advancing the recovery position requires a matching provider snapshot and fails closed if it cannot be read.
Use a tested adapter-compatible image or keep the dashboard closed while the machine paths continue.
Never revert to a password-enabled build to reopen the dashboard.

## Verification

See [local results and release gates](federation-evidence.md). The two local overlays enable
`Database__PrepareFrequentQueries` on Admin for direct PostgreSQL connections. This setting defaults
to false and allows at most 32 prepared statements per connection. Leave it off for transaction-mode
poolers without prepared-statement support. Restart Admin after a schema change to discard cached plans.
Authorization decisions always read current database state.

For the paired session smoke, start an isolated pre-cutover simulation at `https://localhost:15187`
with its own data and keys. Provide `MB_BASELINE_CERT` and `MB_BASELINE_PASSWORD_FILE` as private file
paths for that disposable instance. Set the approved synthetic account and certificate variables from
[testing](testing.md) for the candidate. Run `node tests/browser/session-latency.mjs` on an idle machine.
Each process uses separate browser contexts and scoped keys. The script checks simulation on every
response and reports milliseconds only. Destroy the two test profiles and temporary inputs after use.
