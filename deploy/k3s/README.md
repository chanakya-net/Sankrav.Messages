# Messages and RabbitMQ on the cluster

The owner coordinates maintenance with the [shared platform](https://github.com/chanakya-net/Sankrav.Identity/tree/main/infra/azure/platform).
Obtain platform approval for each product's broker access before enabling delivery.

## Release a new version

Review the target main build and settings in [Release Messages](https://github.com/chanakya-net/Sankrav.Messages/actions/workflows/release-k3s.yml)
before approval. If **Publish the image digests** fails on a first build, check package visibility.
Make the intended GHCR image public before rerunning the failed job.

Keep migrations compatible with the running app. **Roll back to previous version** restores only the previous
images and settings. Check the saved version against the migrated schema after a failure.

Stop Worker before RabbitMQ. Expect delayed delivery. For a full restart use **start again** for Admin,
then **start or update RabbitMQ** before **start Worker**. Use export recovery only under
[Restore from a backup](#restore-from-a-backup).

## Check

```bash
host=messages.sankrav.com receiver=messages-receiver.sankrav.com
ask() { curl -sS --max-time 15 --output /dev/null --write-out '%{http_code} ' "$@"; }
ask "https://$host/sign-in"; ask "https://$host/health/ready"; ask "https://$host/auth/identity/callback"; ask "https://$host/webhooks/whatsapp"
ask --head "https://$receiver/internal/identity/events"; ask --head "https://$receiver/internal/identity/backchannel-logout"; echo
```

This must print `200 404 303 403 204 204`. `503` instead of `303` means that the sign-in settings from Identity's Publisher are missing.
The `404` keeps the readiness check, which asks the database, away from visitors. Kubernetes asks port 8081 of the pod instead.
After a rollback to a version from before this change, `200` in its place is right. The check is then public again, so release a newer
version soon.

- Verify every active connection is ready in **Applications**. Confirm **Delivered** in **Usage and history**
  from a Meta callback. A queue acknowledgment alone proves nothing about delivery.
- Run `./maintain.sh show`. Require **Unknown accounts** to be `none`. Run the platform `check` too.

## Rules that prevent double sending

Never run two Workers or two brokers holding the same messages. Treat `WhatsApp.Interrupted` as possibly
delivered. Never resend unless non-delivery is confirmed.

Before recovery run `./maintain.sh forbid` and stop Worker separately. Removing `start-allowed` cannot stop
a running process. A backup may restore that file or an active Worker. Repeat the checks after every restore.
Only the owner may authorize `./maintain.sh allow` followed by **start Worker**.

## Commands for the owner

Use Bash in this directory after `az login`. Check the exit status of `./maintain.sh`. An error never proves a stop.

For `keys` and `sync-keys` temporarily grant Storage Blob Data Contributor and Storage File Data Privileged
Contributor on `stsankravmsgkeysdev`. Run `./maintain.sh clean-up` and remove both grants afterwards.

Tunnel to pod port `15672` for RabbitMQ management. Keep `viewer` at `monitoring` with permissions
`'^$' '^$' '^$'`. Additional permissions break the daily export.

## Login keys

Protect `/data/products/messaging/admin` and `/data/products/messaging/worker`. Never delete the recovery
shares `admin-keys` and `worker-keys` on `stsankravmsgkeysdev`. Lost keys can make stored data unreadable.
Check rotation with `./maintain.sh keys`. From **20 March 2027**, run `./maintain.sh sync-keys` after new
keys appear. Allow a day for recognition or release fresh pods.

## Backups

Verify the 01:00 IST export in `/data/products/broker/rabbitmq/backup` before the 01:45 platform backup
of `broker` and `messaging`. Keep RabbitMQ outages under a day. An export older than 26 hours blocks backup.

With the original healthy data disk follow **Recover** in the platform guide. Avoid a second broker.
After disk loss keep Messages stopped through the checks below. **Exports contain no queued messages.**
Expect ledger changes since backup to be missing too. Compare product requests with **Usage and history**
and Meta reports. Missing history cannot establish non-delivery. Never resend uncertain or held messages.

### After a restored cluster

Keep the recovery hold until every product disk is restored and Worker permission is revoked.

1. Complete steps 1 and 2 of **After a restore** in the platform guide. Never run `platform.sh release`
   as a probe. It can start the cluster.
2. Mount a retained disk if needed. On the VM run the following checks.

   ```bash
   disk=/data/disks/messaging.img folder=/data/products/messaging
   if ! mountpoint "$folder"; then
     { e2fsck -p "$disk" || [ $? = 1 ]; } && install -d -m 755 "$folder" &&
       mount -o loop,nodev,nosuid,noatime,noinit_itable "$disk" "$folder"
   fi
   losetup --associated "$disk"   # Must print one line
   ls "$folder"                   # Must print admin and worker
   ```

3. Require `./maintain.sh forbid` to end with `forbid: OK`. Repeat steps 2–3 after any further `messaging` restore.
4. Complete the platform guide's **release** step and readiness checks for every product. Include
   `broker/rabbitmq messaging/admin messaging/worker` in the full list.
5. Choose **stop Worker**. Verify no Worker remains with `k3s kubectl get pods --namespace messaging`.
6. Require `./maintain.sh sync-keys` to succeed before **start again**.
7. If `broker` came from backup, continue at [Restore from a backup](#restore-from-a-backup) step 3 instead
   of step 8. Otherwise choose **start or update RabbitMQ** and verify the ledger and messages with `./maintain.sh show`.
8. After owner approval run `./maintain.sh allow` and choose **start Worker**.

### Restore from a backup

1. `./maintain.sh forbid`. Release, **stop Worker** and **stop RabbitMQ**. Worker must stay stopped until step 5.
2. Follow **Restore a product's files** in the platform's README for `broker`. Then only the export is there.
3. Release, **restore RabbitMQ from its export**. `./maintain.sh show` must print `0 accounts of products`, no unknown one and `viewer is
   absent`. If the password of Worker's own two accounts was changed after the backup, set the one from the vault again with `rabbitmqctl
   change_password`.
4. `./maintain.sh sync-keys` must succeed, or Worker cannot read what is stored.
5. The owner decides, because what waited in RabbitMQ is lost now. See **Backups** for how to find it. `./maintain.sh allow`. Release,
   **start Worker**. Worker creates the accounts that the database lists as active. An application that was revoked after the backup stays
   without one, and so its login is refused.
6. In **Applications** every active connection is ready. On the VM, this lists as many names `mb-...` as there are active keys, and none of
   a revoked application:

   ```bash
   k3s kubectl exec --namespace broker deployment/rabbitmq --container rabbitmq -- rabbitmqctl list_users
   ```

7. Create and revoke a test application. `./maintain.sh show` counts one more account and one more retired one. Create `viewer` again. The
   next Release of RabbitMQ is **start or update RabbitMQ** again.

After restoring `messaging` files independently, run `./maintain.sh forbid` and `./maintain.sh sync-keys`
before releasing Messages. Use `allow` only after the owner clears Worker to start.

## What it is connected to

- Require owner review, main only and no administrator bypass for `dev-k3s` and `dev-k3s-broker`.
  Grant neither an Azure identity. Set environment-level `K3S_API_URL` and `K3S_CA_CERT` from Sankrav.Identity
  and the correct `AZURE_TENANT_ID`. Preserve the repository's older tenant setting. Configure separate
  [private peers](#private-kubernetes-access) before enabling `K3S_RELEASES=on`.
- Coordinate new `kv-sankrav-msg-dev` secrets across `.tofu/bootstrap/cluster` and Sankrav.Identity's
  `cluster/products/broker.yaml` and `messaging.yaml`. Match the bootstrap `client_ids` output.
- Coordinate VM address changes with Garage, which owns the shared PostgreSQL firewall.
- Keep unproxied A records for `messages` and `messages-receiver` at the VM address (`20.207.103.206`).
  Retain these certificate renewal records.

  | Name | Type | Target |
  |---|---|---|
  | `_acme-challenge.messages` | CNAME | `messages.acme.sankrav.com` |
  | `_acme-challenge.messages-receiver` | CNAME | `messages-receiver.acme.sankrav.com` |
  | `_acme-challenge.rabbitmq-dev` | CNAME | `rabbitmq-dev.acme.sankrav.com` |

- On an IP change request **change** for `messages-dev-admin` in Identity Admin without editing the fields.
  Renewal alone is insufficient. A second operator verifies and approves the address. Republish Messages and
  sign in when prompted. Verify logout from another product reaches Messages within one minute.

## Private Kubernetes access

Register `10.250.64.14/32` for `dev-k3s` and `10.250.64.15/32` for `dev-k3s-broker`.
In each environment set its own `WG_PRIVATE_KEY` secret and `WG_SERVER_PUBLIC_KEY` variable,
then `K3S_PRIVATE_API_URL=https://10.250.64.1:6443` last. Keep the public API URL and CA for TLS and probes.

Verify peer settings before approval. Failed login can interrupt release history. Require a reviewed main
ancestor with matching release script, library and token helper. Rebuild incompatible revisions.
Approve only trusted application commits. Scripts on this sudo-enabled runner could read the active peer key.
Revoke the key if runner exposure is suspected. Never rerun historical workflows.

Pause on failure. Check UDP 51820, handshake, peer mapping and certificate. Never switch to public access.
Follow the [platform recovery guide](https://github.com/chanakya-net/Sankrav.Identity/tree/main/infra/azure/platform/wireguard).
