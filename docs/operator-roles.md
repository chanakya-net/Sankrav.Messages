# Dashboard roles and invitations

See [local verification by acceptance case](operator-verification.md) for the tested scope and release checks.

An Admin grants Template Manager access in **People and access**. Enter an operator alias, the
colleague’s email address and a short non-sensitive reason. Confirm the workspace, then select
**Create invitation**. Sankrav Identity sends one private email containing the invitation link and
an eight-digit code. It expires in 24 hours. Select Refresh to see submission status and the masked
destination. Replace an offer to correct the address or revoke it to stop access. An invitation
can only be used by the verified account for the original destination.

Open the email link. New recipients choose **Create account and join**, provide their name, language,
password and consent, then enter the code from the same invitation once. Identity creates the
account and presents authenticator setup. Confirm the first authenticator code, save the recovery
codes privately and continue to Messaging. No second registration email or password login is required.
Existing users sign in to the matching account. Switch accounts if another person is signed in.

Five failed code attempts block registration with that code. An explicit resend rotates the link and code.
Reopen the latest email to resume after an interrupted browser session. When linking is still in progress,
wait for the two automatic receipts, then sign in normally. No independent manager approval is needed.

Managers share drafts, upload synthetic samples, and can send saved template content to provider review
when enabled. They see aggregate counts and current assignments. Only Admins publish, import, control
dispatch, see contact and financial data, inspect audit history or run tests. Disable a manager to end
all sessions and invalidate outstanding authorizations. Restore permits a new sign-in by the same linked
person. Central security blocks still apply. Manage Admins through [independent approval](federation.md).

## Email delivery

The local Identity worker delivers to [Mailpit](http://127.0.0.1:8125). Use synthetic addresses
ending in `@sankrav.test`. Identity may send security notices after authenticator setup. These
contain no additional registration challenge.

Messaging stores an encrypted destination until Identity acknowledges registration. Its worker
retries with the same immutable invitation ID and workspace. The credential name in the simulation
overlay is `identity--product-invitation--messages-sim-web-local`. Never grant another client this
credential. Run the matching Identity migration, then use `prepare-messaging.py --upgrade` on an
existing matching directory before restarting Messaging. See the Identity repository's
`docs/product-invitations.md` for hosted SMTP settings, service credentials and client registration.
Submitted means relay acceptance. Check the mailbox or provider event log for delivery.

Identity binds an opaque handoff to the exact product, client, workspace, invitation version, subject,
contact revision and current MFA session. The adapter carries it in a separate protected browser attempt.
The product resolves the handoff once and rechecks the offer under lock. Ordinary sign-in cannot claim
an invitation. Cancellation and replacement close access immediately in Messaging and queue cancellation
in Identity. No credentials, invitation links or raw email addresses are returned in team responses.

## Upgrade and recovery

1. Assign a recovery owner. Back up the database and protection keys. Record business and identity counts.
   Close dashboard ingress and admission. Drain writes and stop every equal-access Admin replica.
   Preserve product delivery, webhook intake and signed event processing through compatible hosts or
   durable retries. Keep both invitation switches off.
2. Apply the EF migrations through `20261220170707_SharedInvitations`. This retires outstanding
   development invitations issued without a verified target. Issue fresh invitations after upgrade. The preceding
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

Exclude request bodies, fragments, query strings and proof material from
ingress logs, APM, recordings and error reports. Keep TLS and the registered origins unchanged. Monitor
denied access events, expiry, unacknowledged signals, stream gaps and setup delays with the Admin audit
and `identity-work`. Pause invitations and admission on unexpected privileges or stale access.
