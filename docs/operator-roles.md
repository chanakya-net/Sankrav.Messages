# Dashboard roles and invitations

See [local verification by acceptance case](operator-verification.md) for the tested scope and release checks.

An Admin grants Template Manager access in **People and access**. Use a unique lowercase alias and a
short non-sensitive reason. Confirm the displayed workspace. Copy the private link and the 12-character
code separately. Share them through different trusted channels with the same colleague. No email is
sent. Anyone holding both credentials and an eligible unlinked account can claim the invitation first.
If either credential is lost, replace the open invitation. Revoke it if no longer needed.

Open the link in a signed-out browser within 24 hours. Enroll MFA through Sankrav Account if needed.
Five incorrect codes in 15 minutes temporarily block the invitation. The server also limits failed starts
per source. After acceptance, technical linking and history protection continue automatically. If setup
takes longer than five seconds, sign in normally after the worker catches up. A manager needs no approval.
A prior open Admin request is superseded. Explicit denials require independent resolution.

Managers share drafts, upload synthetic samples, and can send saved template content to provider review
when enabled. They see aggregate counts and current assignments. Only Admins publish, import, control
dispatch, see contact and financial data, inspect audit history or run tests. Disable a manager to end
all sessions and invalidate outstanding authorizations. Restore permits a new sign-in by the same linked
person. Central security blocks still apply. Manage Admins through [independent approval](federation.md).

## Upgrade and recovery

1. Assign a recovery owner. Back up the database and protection keys. Record business and identity counts.
   Close dashboard ingress and admission. Drain writes and stop every equal-access Admin replica.
   Preserve product delivery, webhook intake and signed event processing through compatible hosts or
   durable retries. Keep both invitation switches off.
2. Apply the EF migration ending in `20261220152701_OperatorAccess`. This invalidates pre-cutover sessions,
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
   `OperatorAccess__RedemptionEnabled`. Both default to false. Issuance covers creation and replacement.
   Redemption covers initiation and acceptance. Neither changes permissions or blocks emergency revocation.
6. To roll back, switch both off on every replica and restart. Keep a role-aware build or close dashboard
   ingress. Preserve the schema and replay revocations after any restore. Never start an equal-access
   binary against restricted accounts. Keep reconciliation and business processing running.

Exclude the X-Messaging-Invitation header, bodies, fragments, query strings and proof material from
ingress logs, APM, recordings and error reports. Keep TLS and the registered origins unchanged. Monitor
denied access events, expiry, unacknowledged signals, stream gaps and setup delays with the Admin audit
and `identity-work`. Pause invitations and admission on unexpected privileges or stale access.
