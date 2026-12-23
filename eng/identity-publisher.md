# Connecting Messages to Identity Publisher

Use a separate registration, PostgreSQL database, durable Data Protection key ring and workload certificate per environment. Keep the key ring available to every replica of that deployment. Apply the additive `PublisherActivation` migration before starting either mode. Check [SDK provenance](identity-packages.md) before release.

## Choose the connection

`OperatorIdentity:Mode` defaults to `Files` for existing local installs. Files uses the scoped secret directory and credential references described in the [README](../README.md). Publisher gets short-lived configuration and credentials from the SDK using mTLS. Configure a single active assignment. A missing or mismatched assignment blocks admission and operator APIs and defers remote work. Local sign-out, diagnostics and emergency disable remain available. Start a new sign-in after a generation change.

The [Publisher overlay](../src/docker/docker-compose.identity-publisher.yml) is a complete simulation example. Its environment replaces the file configuration. It requires Compose with `!override` support. Supply a local Identity test registration for `messages-sim` and `messages-sim-web-local` matching that overlay, a shared `${IDENTITY_PROJECT}_clients` Docker network, and a private directory with `ca.pem`, `tls.crt`, `tls.key`, `workload.crt` and `workload.key`. The server certificate must cover both Messages hosts. Mount only the required material. Never commit private keys.

```sh
# From the Messages root with IDENTITY_PROJECT and OPERATOR_IDENTITY_DIRECTORY set
sh eng/verify-identity-feed.sh
messages() {
  docker compose -f src/docker/docker-compose.yml \
    -f src/docker/docker-compose.identity-sim.yml \
    -f src/docker/docker-compose.identity-publisher.yml "$@"
}
export OPERATOR_INVITATIONS=true OPERATOR_REDEMPTION=true
messages up --build -d --wait
messages exec -T admin dotnet MessageBridge.Admin.dll identity-work
```

Use the normal operator approval process in the README for real operators. Use the same three Compose files for all commands. To run the browser journey from `src/frontend`, configure an approved synthetic Admin through `MB_TEST_IDENTITY_IDENTIFIER`, `MB_TEST_IDENTITY_PASSWORD` and `MB_TEST_IDENTITY_TOTP_SECRET`. Set `MB_TEST_IDENTITY_TLS_CERT` and `MB_TEST_ADMIN_TLS_CERT` to the server certificate files. Set `MB_TEST_IDENTITY_LOOPBACK_PORT` and `MB_TEST_MAILPIT_PORT` if the loopback ports differ from 8443 and 8125. Run `node tests/browser/operator-access.mjs` in an isolated simulation only. Use `messages down` to stop Messages.

## Hosted registration

Set these keys under `OperatorIdentity` using double underscores in environment variables.

| Setting | Requirement |
| --- | --- |
| Mode, Issuer, Publisher, Workload | `Publisher`, exact Identity issuer, approved Publisher HTTPS origin and registered workload ID |
| Product, ClientId | Exact assigned product and browser client for the configured WhatsApp mode |
| PublicOrigin, ReceiverOrigin, ReceiverPort | Distinct HTTPS origins and the private listener's local port |
| ClientCertificate, ClientPrivateKey | Paths to the workload PEM certificate and key, separate from server TLS |
| ReportApplication | `true`, with event confirmation enabled on the assignment |

Set `Admin:KeyDirectory` and configure trusted TLS roots. Omit `SecretDirectory`, `CredentialReferences` and `RequiredMethods` in Publisher mode. Keep the SDK's mandatory MFA policy. Register `openid`, one-day invitations if needed and application receipts. Enable issuance and redemption independently under `OperatorAccess`. Keep MetaTest separate and MetaLive locked.

Use approved HTTPS addresses on port 443 for hosted registration. Preserve the original Host and HTTPS through the proxy, forwarding over TLS to separate Kestrel listeners. Keep the receiver private. Allow Publisher's HEAD probes. Allow the SDK binding request to long-poll for 200 seconds.

| Host | Registered paths |
| --- | --- |
| Public | `/auth/identity/callback`, `/auth/logout-callback`, `/join` |
| Receiver only | `/internal/identity/events`, `/internal/identity/backchannel-logout` |

Reject internal routes on public ingress and every other route on receiver ingress. Have Identity independently approve the workload certificate fingerprint and application addresses. Check the generation and acknowledgment before testing. A ready process alone cannot establish an assignment or a successful sign-in.

## Verify a temporary account

1. During a controlled rollout, set `OperatorIdentity:ActivationUntil` on every replica to the same UTC deadline within 30 minutes. In simulation use `OPERATOR_ACTIVATION_UNTIL` and recreate Admin. During this window, unknown uninvited subjects enter verification instead of standard enrollment. Use a clean browser with the Identity test account.
2. Start the Identity test, complete MFA and correlate the exact Messages reference with that browser through an independent channel. Stop if the reference cannot be verified. Never use ordinary `identity-approve` for this request.
3. Within ten minutes, run the following command from the same deployment with its exact scope, authorized actor and reason.

```sh
messages exec -T admin dotnet MessageBridge.Admin.dll identity-approve-test "$REQUEST" "$SCOPE" "$ACTOR" "$REASON"
```

4. Continue sign-in again to submit the link. When the link receipt arrives, sign in once more for fresh status verification. The confirmation page grants no operator role, session cookie or API access. The verification record lasts up to two more minutes. Check the successful sign-in report, closure and applied event receipt in Identity. Record the generation and redacted timings. An already-live simulation cannot exercise Identity Admin's built-in approval and activation workflow.
5. Remove the deadline and recreate Admin after the test. To stop a test early use `identity-cancel-test "$REQUEST" "$SCOPE" "$ACTOR" "$REASON"`. Check ordinary operator MFA, invitation, access revocation and logout before rollout. Never record secrets, recovery codes or the invitation payload.

The `identity-work` count of positions known only from snapshots can include a logout initiated by Messages itself. Compare with Identity's origin exclusions before requesting replay. Only acknowledge events actually received and applied.

If verification fails, pause admission and sensitive actions, disable invitation issuance and redemption, preserve the inbox, key ring and pending work, and investigate with `identity-work`. Roll back to a compatible Publisher image with the same scope and validate its assignment. Keep the additive migration and avoid switching a hosted installation to local file credentials.
