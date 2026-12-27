# Connecting Messages to Identity Publisher

Give each environment a separate registration, PostgreSQL database, persistent Data Protection key ring
and workload certificate. Share the ring across its replicas. Apply the additive `PublisherActivation`
migration before startup. Verify [SDK provenance](identity-packages.md).

## Choose the connection

For local `Files` credentials use the scoped directory and references in
[base Compose](../src/docker/docker-compose.yml) plus the [simulation overlay](../src/docker/docker-compose.identity-sim.yml).
For MetaTest see [its separate configuration](../src/docker/docker-compose.metatest.yml). Never mix scopes.

For Publisher simulation use [the Publisher overlay](../src/docker/docker-compose.identity-publisher.yml)
with Compose supporting `!override`. Register `messages-sim` and `messages-sim-web-local` with test Identity.
Provide the `${IDENTITY_PROJECT}_clients` network and a private directory containing `ca.pem`, `tls.crt`,
`tls.key`, `workload.crt` and `workload.key`. Cover both hosts on the server certificate.
Mount only required files. Never commit private keys.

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

Use the [ordinary operator approval procedure](../README.md) for real users. Keep all three Compose files
consistent. For isolated simulation only, run `node tests/browser/operator-access.mjs` from `src/frontend`.
Provide an approved synthetic Admin via `MB_TEST_IDENTITY_IDENTIFIER`, `MB_TEST_IDENTITY_PASSWORD`
and `MB_TEST_IDENTITY_TOTP_SECRET`. Point `MB_TEST_IDENTITY_TLS_CERT` and `MB_TEST_ADMIN_TLS_CERT` to
the server certificates. Override `MB_TEST_IDENTITY_LOOPBACK_PORT` and `MB_TEST_MAILPIT_PORT` if different
from 8443 and 8125. Stop with `messages down`.

## Hosted registration

Require one approved Publisher assignment matching issuer, workload, product and browser client.
Configure trusted TLS roots and `Admin:KeyDirectory`. Separate workload mTLS keys from server TLS.
Omit `SecretDirectory`, `CredentialReferences` and `RequiredMethods`. Keep mandatory MFA.
Enable event confirmation and application receipts. Register `openid`. Add one-day invitations if needed.
Control invitation issuance and redemption independently. Isolate MetaTest and keep MetaLive locked.

Register distinct HTTPS origins on 443. Preserve Host and HTTPS through TLS forwarding to separate
listeners. Keep the receiver private and permit Publisher HEAD probes.
Allow the SDK’s binding request to Publisher to long-poll for 200 seconds.

| Host | Registered paths |
| --- | --- |
| Public | `/auth/identity/callback`, `/auth/logout-callback`, `/join` |
| Receiver only | `/internal/identity/events`, `/internal/identity/backchannel-logout` |

Reject internal routes publicly and unrelated receiver traffic. Independently approve certificate
fingerprint and addresses in Identity. Verify generation and acknowledgment, then sign in afresh.

## Verify a temporary account

1. Set the same UTC `OperatorIdentity:ActivationUntil` deadline within 30 minutes on every replica.
   During that window unknown, uninvited users enter verification instead of normal enrollment.
   In simulation set `OPERATOR_ACTIVATION_UNTIL` and recreate Admin. Use a clean browser.
2. Start the Identity test, complete MFA and confirm the browser's Messages reference independently.
   Stop on uncertainty. Never use ordinary `identity-approve`.
3. Within ten minutes run this in the same deployment with the exact scope, authorized actor and reason.

```sh
messages exec -T admin dotnet MessageBridge.Admin.dll identity-approve-test "$REQUEST" "$SCOPE" "$ACTOR" "$REASON"
```

4. Continue sign-in to submit the link. After receipt, sign in again for fresh status within two minutes.
   Confirm no role, session cookie or API access was granted. Verify the sign-in report, closure and applied
   event receipt in Identity. Record only generation and redacted timings. A live simulation cannot exercise
   Identity Admin approval and activation.
5. Remove the deadline and recreate Admin. To cancel early use
   `identity-cancel-test "$REQUEST" "$SCOPE" "$ACTOR" "$REASON"`. Test ordinary MFA, invitations,
   revocation and logout. Never capture secrets, recovery codes or invitation payloads.

Before requesting replay, compare snapshot-only positions in `identity-work` with Identity's origin
exclusions for local logout. Acknowledge only received and applied events.

On failure pause admission and sensitive actions. Disable invitations and redemption. Preserve inbox,
key ring and pending work. Investigate with `identity-work`. Roll back to a compatible Publisher image
in the same scope and revalidate its assignment. Keep the migration and hosted credential mode.
