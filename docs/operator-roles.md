# Dashboard roles and invitations

See [local verification by acceptance case](operator-verification.md) for the tested scope and release checks.

An Admin grants Template Manager access in **People and access**. Enter an operator alias, the
colleague’s email address and a short non-sensitive reason. Confirm the workspace, then select
**Create invitation**. Messaging emails a private, single-use link that expires in 24 hours.
Refresh to see whether the mail server accepted it. If the address was wrong or the email is lost,
replace the open invitation with the correct address. Replacing or revoking immediately invalidates
the original link. Existing manually shared invitations still require their original activation codes.

Keep the message private. The link proves possession of the emailed credential. The openid-only
Identity adapter strips email claims, so Messaging cannot compare the sign-in email with the recipient.
A forwarded link could be claimed by a different eligible account. The permanent binding uses the
verified issuer and subject of the first account to complete the flow.

Open **Accept invitation** in a signed-out browser. Leave that tab open. New users select **Create a
Sankrav Account**, verify the email sent by Identity and sign in. Use **Set up an authenticator** in
the invitation to open Account security. Save the recovery codes privately. Return to the original tab
and sign in with MFA. Users who already have an authenticator can proceed directly. If Identity requests
enrollment during sign-in, finish setup and use **Retry with Sankrav Account** in the same tab within
15 minutes. After that, reopen the original email. Five invalid attempts in 15 minutes temporarily
block the invitation. Messaging also limits failed starts
per source. After acceptance, technical linking and history protection continue automatically. If setup
takes longer than five seconds, sign in normally after the worker catches up. A manager needs no approval.
A prior open Admin request is superseded. Explicit denials require independent resolution.

Managers share drafts, upload synthetic samples, and can send saved template content to provider review
when enabled. They see aggregate counts and current assignments. Only Admins publish, import, control
dispatch, see contact and financial data, inspect audit history or run tests. Disable a manager to end
all sessions and invalidate outstanding authorizations. Restore permits a new sign-in by the same linked
person. Central security blocks still apply. Manage Admins through [independent approval](federation.md).

## Email delivery

The local Identity simulation overlay sends to the existing Mailpit SMTP listener on
`host.docker.internal:1125`. Open [Mailpit](http://127.0.0.1:8125) for both the invitation and the
separate Identity verification email. Use `@sankrav.test` addresses. This is a shared local test
mailbox. Never use it for production. The overlay requires the Identity loopback proxy to be running.

For real delivery configure the Admin host through its environment or secret manager. Do not use
the local overlay for hosted instances. Set the registered public HTTPS origin first.

| Setting | Value |
|---|---|
| `OperatorAccess__Mail__Host` and `OperatorAccess__Mail__Port` | SMTP server hostname and explicit port |
| `OperatorAccess__Mail__Security` | `StartTls` (default) or `SslOnConnect` for implicit TLS |
| `OperatorAccess__Mail__From` | Verified sender mailbox without a display name |
| `OperatorAccess__Mail__Username` | SMTP login |
| `OperatorAccess__Mail__PasswordFile` | Absolute path to the mounted SMTP password. Alternatively inject `OperatorAccess__Mail__Password` directly. Set only one. |

The outbox saves an encrypted address and link in the same transaction as the invitation. Keep
the Data Protection ring shared and persistent. Submission happens outside the transaction.
Up to three attempts reuse the same link. An interrupted acknowledgement can cause duplicate email
but cannot create a second membership. Submission means SMTP acceptance. Check relay events for
delivery or bounces. The queued payload is erased on submission, final failure or closure. A failed
invitation can be replaced. Keep tracking and link rewriting disabled on the mail relay to preserve
the fragment. Identity owns its own account verification mail configuration.

## Upgrade and recovery

1. Assign a recovery owner. Back up the database and protection keys. Record business and identity counts.
   Close dashboard ingress and admission. Drain writes and stop every equal-access Admin replica.
   Preserve product delivery, webhook intake and signed event processing through compatible hosts or
   durable retries. Keep both invitation switches off.
2. Apply the EF migrations through `20261220161803_OperatorInvitationMail`. The preceding
   `20261220152701_OperatorAccess` migration invalidates pre-cutover sessions,
   attempts and proofs across the database. All existing roles start held. Restart hosts to clear prepared plans.
3. Review each scope using the inventory below. Verify each person independently against their approval,
   generation, issuer, product, client registration and link. Supply one reviewed account UUID and current
   link UUID per invocation. Use the exact deployed values. Run the inventory again after mapping.

```sh
psql -X -v ON_ERROR_STOP=1 -v scope="$SCOPE" -v issuer="$ISSUER" -v product="$PRODUCT" \
  -f scripts/db/operator-inventory.sql
psql -X -v ON_ERROR_STOP=1 -v scope="$SCOPE" -v issuer="$ISSUER" -v product="$PRODUCT" \
  -v account="$ACCOUNT_ID" -v link="$LINK_ID" -f scripts/db/operator-map-admin.sql
```

4. Confirm a single mapping or an already mapped Admin. Zero changes on a held row require investigation.
   Active links require both receipts. Approved or provisioning links still need normal sign-in and receipts.
   Keep ambiguous, disabled and disconnected rows held. Never bulk-assign roles. For a verified legacy
   recovery use the existing deployment disable, enable and independent reapproval steps. Never use
   those commands to modify an invited manager. A deployment disable cancels unused invites permanently.
5. Reopen with role-aware hosts only after verifying Admin access, receiver readiness, reconciliation,
   denied manager actions, business counts and old-session rejection. For isolated simulation export
   `OPERATOR_INVITATIONS=true` and `OPERATOR_REDEMPTION=true` before starting the Identity overlay.
   The corresponding host settings are `OperatorAccess__IssuanceEnabled` and
   `OperatorAccess__RedemptionEnabled`. Both default to false. Issuance covers creation, replacement and queued submission.
   Redemption covers initiation and acceptance. Neither changes permissions or blocks emergency revocation.
6. To roll back, switch both off on every replica and restart. Keep a role-aware build or close dashboard
   ingress. Preserve the schema and replay revocations after any restore. Never start an equal-access
   binary against restricted accounts. Keep reconciliation and business processing running.

Exclude the X-Messaging-Invitation header, bodies, fragments, query strings and proof material from
ingress logs, APM, recordings and error reports. Keep TLS and the registered origins unchanged. Monitor
denied access events, expiry, unacknowledged signals, stream gaps and setup delays with the Admin audit
and `identity-work`. Pause invitations and admission on unexpected privileges or stale access.
