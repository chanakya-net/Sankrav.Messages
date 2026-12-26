# Messages and RabbitMQ on the cluster

Messages runs on the k3s cluster of the VM `vm-sankrav-platform-dev` (`20.207.103.206`), next to Identity, Retail and Garage. The owner
does every step in this guide. "Release" is the workflow **Release Messages** here (`release-k3s.yml`), and "Platform" is **Deploy Platform
Dev** in Sankrav.Identity.

| Part | Namespace | Approval | What it does |
|---|---|---|---|
| Admin | `messaging` | `dev-k3s` | Dashboard, Identity's events and, with the app `webhooks`, Meta's callbacks |
| Worker | `messaging` | `dev-k3s` | Takes messages from RabbitMQ and sends them. Only one may ever run |
| RabbitMQ | `broker` | `dev-k3s-broker` | Holds the messages that wait. Also runs the agent for the products' accounts |

Only Worker connects to RabbitMQ today. Before a product sends messages, the platform must first let it reach RabbitMQ.

## Release a new version

1. Open **Actions**, **[Release Messages](https://github.com/chanakya-net/Sankrav.Messages/actions/workflows/release-k3s.yml)**, **Run
   workflow**. **Release newest version** is already chosen.
2. Read what runs now, what will run and what is new. Then approve.

It takes the newest build of main. If that build still runs, it waits. If the build failed, it stops. After the approval it updates the
database first, and does not touch the apps if that fails. Then it updates Admin, and Worker if it runs, and asks the pages for
`200 303 403 204 204`. If an app does not start or a page does not answer, the versions from before come back.

**To go back,** choose **Roll back to previous version** on the same page. It puts back the images and settings from before the last
release. It goes one version back, and only a new release makes another one possible. It does not start a Worker that is stopped.

**Every database change must also work with the version that runs when it is released,** because a rollback leaves the database as it is.
Remove a column or table only when the version that runs no longer uses it. If a release updates the database and then fails, only the
version that runs stays saved, because an older one may not fit the database any more.

The other choices start with **Maintenance**:

| Choice | When |
|---|---|
| **stop Worker**, **start Worker** | Stop and start sending. It starts the version that Admin runs |
| **stop everything**, **start again** | Worker and Admin. **start again** brings back Admin, and **start Worker** brings back Worker |
| **stop RabbitMQ**, **start or update RabbitMQ** | The second one also puts changed settings or a new agent of the newest build on the cluster |
| **restore RabbitMQ from its export** | Only as in **Restore from a backup** |

- Stop Worker before RabbitMQ, and start RabbitMQ before Worker.
- While Worker is stopped, messages wait in RabbitMQ and are sent late.
- If the first build with a new image stops at **Publish the image digests**, its package is still private. Make it public on GitHub, then
  re-run the failed job.

## Check

```bash
host=messages.sankrav.com receiver=messages-receiver.sankrav.com
ask() { curl -sS --max-time 15 --output /dev/null --write-out '%{http_code} ' "$@"; }
ask "https://$host/health/ready"; ask "https://$host/auth/identity/callback"; ask "https://$host/webhooks/whatsapp"
ask --head "https://$receiver/internal/identity/events"; ask --head "https://$receiver/internal/identity/backchannel-logout"; echo
```

This must print `200 303 403 204 204`. `503` instead of `303` means that the sign-in settings from Identity's Publisher are missing.

- In **Applications**, every active connection is ready. **Usage and history** shows **Delivered** for a new message, and that comes from
  Meta's callbacks.
- `./maintain.sh show` prints the queues, the messages, the accounts and the agent's ledger. **Unknown accounts** must be `none`.
- Platform, `check`, looks at the whole cluster.

A message whose sending broke off may have arrived. Messages holds it (`WhatsApp.Interrupted`) and never sends it again by itself. Do not
send it again either, unless you know that it did not arrive.

## Rules that prevent double sending

- Two Workers, or two RabbitMQ with the same messages, must never run. A message could be sent twice.
- Worker starts only with the file `start-allowed` next to its login keys, and after an approved **start Worker**. `./maintain.sh forbid`
  takes the file away, `./maintain.sh allow` puts it back. `forbid` does not stop a Worker that runs.
- A backup of the cluster or of the disk can bring back a Worker that was stopped. So follow the steps below after every restore.
- RabbitMQ never starts empty and never uses a backup by itself. The agent's ledger keeps removed accounts from ever coming back.

## Commands for the owner

Run `./maintain.sh` in this folder with Bash, signed in to Azure with `az login`. Its actions are at the top of the file. An action has
succeeded only if the command itself does. An error is never proof that something stopped.

`keys` and `sync-keys` need the roles **Storage Blob Data Contributor** and **Storage File Data Privileged Contributor** on
`stsankravmsgkeysdev`. Give them to yourself only for that time. Then run `./maintain.sh clean-up` and remove them.

RabbitMQ's own page answers only inside its pod. A tunnel of the cluster to port `15672` opens it, for example with Freelens. The
account `viewer` is for this page: it has the tag `monitoring` and the permissions `'^$' '^$' '^$'`. If it may do more, the daily export
fails.

## Login keys

Admin and Worker keep the keys that protect sign-ins and stored data in `/data/products/messaging`, in `admin` and `worker`. Without them,
what they protected can never be read again.

- The platform saves them every night. The file shares `admin-keys` and `worker-keys` of `stsankravmsgkeysdev` hold another copy. Never
  delete these shares: a key that is missing one day can only come from there.
- `./maintain.sh keys` compares both and shows when the next key is due. The apps make their next keys from 20 March 2027 on. Run
  `./maintain.sh sync-keys` after that, so that the shares have them too.
- An app can need a day to see a key that was added. A release starts new pods, which see it at once.

## Backups

- RabbitMQ writes an export when it starts and every day at 01:00 in India, to `/data/products/broker/rabbitmq/backup` on the VM. It keeps
  three.
- The platform saves the files of `broker` and `messaging` at 01:45. That fails if the newest export is older than 26 hours. So do not
  leave RabbitMQ stopped for more than a day.
- The export holds accounts, permissions, queues and the ledger, but **no messages**. It also leaves out `viewer`.

If only the VM is lost, its data disk still has everything, also the messages. See **Recover** in the platform's README. RabbitMQ and Worker
start again by themselves and go on. A normal restart of the VM needs no step here.

If the disk is lost too, all of Messages stays stopped until the owner has decided. Then follow both parts below. What waited in RabbitMQ is
lost, and so are the changes of the ledger since the backup.

To find what was lost, compare what each product asked for with **Usage and history** and with what Meta reports. A missing entry does not
prove that a message was not sent: a request that Worker never took has none either. Never send an uncertain or held message again.

### After a restored cluster

A cluster from a backup starts the apps that ran when the backup was made. A backup of `messaging` can bring Worker's permission back too.
The cluster waits until you release it. So first bring all disks back, then take the permission away, and only then let the cluster start.

1. Do steps 1 and 2 of **After a restore** in the platform's README, for the disks of all products. Do not run `platform.sh release` yet,
   also not to look: it can start the cluster.
2. A disk that came from a backup is open now. One that you kept is not. On the VM:

   ```bash
   disk=/data/disks/messaging.img folder=/data/products/messaging
   if ! mountpoint "$folder"; then
     { e2fsck -p "$disk" || [ $? = 1 ]; } && install -d -m 755 "$folder" &&
       mount -o loop,nodev,nosuid,noatime,noinit_itable "$disk" "$folder"
   fi
   losetup --associated "$disk"   # Must print one line
   ls "$folder"                   # Must print admin and worker
   ```

3. `./maintain.sh forbid`. It must end with `forbid: OK`. If you restore `messaging` once more after this, do steps 2 and 3 again.
4. Do steps 3 and 4 of **After a restore**, with the full list of all products. Of this part it is
   `broker/rabbitmq messaging/admin messaging/worker`.
5. Release, **stop Worker**. `k3s kubectl get pods --namespace messaging` shows no Worker.
6. `./maintain.sh sync-keys` must succeed. Release, **start again**.
7. If the disk of `broker` came from a backup, go on with step 3 of the next part. Otherwise Release, **start or update RabbitMQ**.
   `./maintain.sh show` must print the ledger and the messages that you expect.
8. The owner decides. `./maintain.sh allow`. Release, **start Worker**.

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

The login keys come back with the files of `messaging`, in the same way. A backup can be older than the newest key, and it also brings
Worker's permission back. So after the files are back, and before you release Messages again: `./maintain.sh forbid`, then
`./maintain.sh sync-keys`, and `allow` only when Worker may start.

## What it is connected to

- **GitHub.** `dev-k3s` and `dev-k3s-broker` need the owner as reviewer, only the branch `main`, and no bypass for administrators. Each can
  change only its own namespace, and none may ever get an Azure identity. Both require separate peers for [private Kubernetes access](#private-kubernetes-access). Their other variables are `K3S_API_URL` and `K3S_CA_CERT` with the
  values from Sankrav.Identity, and `AZURE_TENANT_ID`. The repository's own variable `AZURE_TENANT_ID` belongs to another, older tenant.
  Leave it as it is. Releases start only while the repository variable `K3S_RELEASES` is `on`.
- **Azure.** The secrets come from the vault `kv-sankrav-msg-dev`. `.tofu/envs/dev/messaging` has the vault, the identities and the file
  shares. `.tofu/bootstrap/cluster` lets the cluster use them. Its output `client_ids` is in `cluster/products/broker.yaml` and
  `messaging.yaml` of Sankrav.Identity. A new secret needs an entry there and in `.tofu/bootstrap/cluster`.
- **Database.** `sankrav_messaging` on `psql-sankrav-common-dev`. Its firewall lets `20.207.103.206` in. Garage's repository manages it for
  all products.
- **DNS.** `messages` and `messages-receiver` are `A` records for `20.207.103.206`, without the proxy. The certificates renew over these
  three records, so keep them:

  | Name | Type | Target |
  |---|---|---|
  | `_acme-challenge.messages` | CNAME | `messages.acme.sankrav.com` |
  | `_acme-challenge.messages-receiver` | CNAME | `messages-receiver.acme.sankrav.com` |
  | `_acme-challenge.rabbitmq-dev` | CNAME | `rabbitmq-dev.acme.sankrav.com` |

- **Identity.** It sends events only to the address that was approved for the server `messages-dev-admin`. If the VM ever gets another
  address, request a **change** of this server in Identity's Admin without changing its fields. "Renew" does not work. A second operator
  compares the address and approves. Then publish Messages again, and sign in to Messages once when it asks for that. To check it, sign out
  in another product: Messages must follow within a minute.

## Private Kubernetes access

Use the usual release or rollback from main. The approved job in `dev-k3s` uses peer `10.250.64.14/32`. RabbitMQ uses a separate approval in `dev-k3s-broker` and peer `10.250.64.15/32`. Keep `K3S_API_URL` public for HTTPS probes and TLS identity. Keep `K3S_CA_CERT` unchanged.
The operator registers the peer first, sets the environment secret `WG_PRIVATE_KEY` and variable `WG_SERVER_PUBLIC_KEY`,
then selects `K3S_PRIVATE_API_URL=https://10.250.64.1:6443` last. Keep both new variables at environment level only. Only Kubernetes traffic takes the tunnel.
Private releases require a main ancestor whose release script, library and token helper match the dispatch revision.
If they differ, review and build a compatible version. Rollback uses main scripts with saved settings and images.
Approve only trusted application commits. Scripts on this sudo-enabled runner could read the active peer key.
Revoke it if exposure is suspected. Verify first because a failed release login can mark history as interrupted.

Use the matching **Verify private connection** choice (choose **Verify private RabbitMQ connection** for the broker) to check login and permissions without changing the release.
If it fails, check the peer mapping, UDP 51820, handshake and certificate. There is no automatic retry over the public route.
Missing private settings stop the job before migrations or deployment. Pause releases and repair the tunnel.
Never rerun a historical workflow. Follow the [platform recovery guide](https://github.com/chanakya-net/Sankrav.Identity/tree/main/infra/azure/platform/wireguard).
