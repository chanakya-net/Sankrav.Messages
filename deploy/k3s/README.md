# Move Messages and RabbitMQ to the cluster

"Old" is Azure Container Apps, and the VM `vm-rabbitmq-dev` for RabbitMQ. "New" is the cluster. Both use the same database, vault and web
addresses. The owner does every step. "Platform" is the workflow **Deploy Platform Dev** in Sankrav.Identity (environment `dev-platform`).
"Release" is **Release Messages on k3s** here. Everything with RabbitMQ in its name waits for approval on `dev-k3s-broker`, the rest on
`dev-k3s`. Each of the two can change only its own namespace, `broker` or `messaging`.

| Part | Expected interruption |
|---|---|
| Preparation | None |
| Rehearsal | RabbitMQ stops for about 2 minutes. Worker connects again by itself |
| Switch: sending messages | About 30 minutes. Nothing new is sent. Messages that still wait in RabbitMQ are sent late |
| Switch: dashboard, Meta's callbacks | None planned. Both sides answer while DNS changes |
| Switch: Identity's events | They wait until a second operator has approved the new address |

Only Worker connects to RabbitMQ today. Retail and Garage have no connection to it. Before another product sends messages, the platform
must first let it reach RabbitMQ.

## The point of no quick return

**`./move.sh hand-over`.** It writes `given-up` next to the old RabbitMQ's files, and then lets Worker start in the cluster. From then on,
messages can be sent and accounts changed that the old RabbitMQ does not know. The owner decides on it separately, after everything before
it has been checked.

- Before it: Worker cannot start in the cluster, not even by mistake. `./move.sh resume` starts the old RabbitMQ again with its own files.
- After it: `move.sh` refuses to start the old RabbitMQ or to copy its files. Messages are never copied back. **Going back** is possible
  only if no message waited at the switch and none waits in the cluster. Otherwise repair the new side.
- If the new files cannot be reached, everything stays stopped until the owner has decided. Never delete `given-up` or start the old
  RabbitMQ outside the steps of **Going back**.
- A message whose sending broke off may have arrived. Messages holds it (`WhatsApp.Interrupted`) and never sends it again by itself. Do
  not send it again either, unless you know that it did not arrive.

## Where both sides could act

| Part | What happens with two | What prevents it |
|---|---|---|
| RabbitMQ | Both hold the same messages, so each could be sent twice | `switch` disables the old one before it makes the copy, also for the daily start of its VM. `resume` refuses after `hand-over`. Before it, both may run: `resume` does not look at the new one, but only the old side's Worker can start |
| RabbitMQ in the rehearsal | The same | Worker cannot start before `hand-over`, and `hand-over` refuses every copy but the one from the switch |
| Worker | A message can be sent twice, and the sending limits count twice | The new one starts only after `hand-over` and `start-worker`. `switch` refuses while anyone is connected to the old RabbitMQ |
| Products' accounts in RabbitMQ | A copy or backup can still have an account that was retired meanwhile | They are all removed before RabbitMQ can be reached. Worker creates exactly those that the database lists as active |
| Admin | Both work on the same data. Safe: locks in the database let one act at a time, as in every release on Container Apps | The old one stops after the DNS change |
| Login keys | A key that one side makes is unknown to the other, so its sign-ins fail there | `sync-keys` compares both sides and shows when the next key is due. It fails while one can be made at any moment. Then let the old side make it, and run it again |
| Migrations and the old release workflow | Two workflows could change the database, and the old one starts the old Worker again | `deploy-dev.yml` is off from the preparation on |
| A restarted new VM | It starts its RabbitMQ and Worker again | See **If the new VM does not answer** |
| A cluster from an old backup | It can start a Worker that had been stopped, also after going back | `forbid` takes Worker's permission from the disk. A backup of the disk can bring it again, so take it away after the last disk is back. See **After a restored cluster** |

## Commands

Run them in Bash, in this folder. An error is never proof that something stopped. `move.sh` explains its actions at the top. An action has
succeeded only if the command itself does: it checks each upload before it is used and keeps the files from before.

```bash
export RABBITMQ_SUBSCRIPTION=...   # The ID of the Visual Studio subscription
new_address=20.207.103.206
old_address=ca-messaging-admin-dev.gentlesand-a727a334.centralindia.azurecontainerapps.io
group=Sankrav-dev-Messaging
apps="$(az group show --name "$group" --query id --output tsv)/providers/Microsoft.App/containerApps"
old() { az rest --method post --url "$apps/ca-messaging-$1-dev/$2?api-version=2026-07-01"; }
state() {
  az containerapp show --resource-group "$group" --name "ca-messaging-$1-dev" --query properties.runningStatus --output tsv
  az containerapp revision list --resource-group "$group" --name "ca-messaging-$1-dev" --all \
    --query "[].[name, properties.replicas]" --output tsv
}
answers() { # An address. Asks for the page, the sign-in, Meta's address and both receivers of Identity, without DNS
  local ip host=messages.sankrav.com receiver=messages-receiver.sankrav.com
  ip=$(dig +short "$1" A | tail -n 1)
  ip=${ip:-$1}
  ask() { curl -sS --max-time 15 --output /dev/null --write-out '%{http_code} ' --resolve "$1:443:$ip" "${@:3}" "https://$1$2"; }
  ask "$host" /health/ready
  ask "$host" /auth/identity/callback
  ask "$host" /webhooks/whatsapp
  ask "$receiver" /internal/identity/events --head
  ask "$receiver" /internal/identity/backchannel-logout --head
  echo
}
```

`old worker stop` stops an app and `old worker start` starts it. It is stopped when `state worker` prints `Stopped` and every revision has
0 replicas. `answers` must always print `200 303 403 204 204`.

## Preparation

1. Done: `.tofu/bootstrap/cluster` is applied. Its output `client_ids` has one ID for `broker` and one for `messaging`.
2. Let the new VM into the database: the firewall of `psql-sankrav-common-dev` needs `20.207.103.206`. Garage's repository manages it for
   all products.
3. Add these DNS records. They only prove the names to the certificate authority and lead no traffic to the cluster:

   | Name | Type | Target |
   |---|---|---|
   | `_acme-challenge.messages` | CNAME | `messages.acme.sankrav.com` |
   | `_acme-challenge.messages-receiver` | CNAME | `messages-receiver.acme.sankrav.com` |
   | `_acme-challenge.rabbitmq-dev` | CNAME | `rabbitmq-dev.acme.sankrav.com` |

4. Write down the DNS records of `messages` and `messages-receiver`: type, target, proxy setting and time to live. If the time to live is
   longer than 300 seconds, change it to 300 and wait as long as the old value.
5. Done: the GitHub environments `dev-k3s` and `dev-k3s-broker` exist here. Both need you as required reviewer, only the branch `main`, no
   bypass for administrators, and three variables: `K3S_API_URL` and `K3S_CA_CERT` with the same values as in Sankrav.Identity, and
   `AZURE_TENANT_ID`. The variable `AZURE_TENANT_ID` of the repository belongs to another, older tenant. Leave it as it is. Never give an
   environment an Azure identity.
6. Merge. The first main build stops at **Publish the image digests**, because a new package is private. Make the package
   `sankrav.messages/agent` public on GitHub, then re-run the failed job. Let the old side deploy this commit once, and write it down.
   Everything below uses this one commit.
7. `gh workflow disable deploy-dev.yml`. Cancel its runs that wait for approval, and let one that already changes something finish. The
   last execution of the migration job must have succeeded. Merges to main no longer reach the old side from now on.
8. Give yourself the roles **Storage Blob Data Contributor** and **Storage File Data Privileged Contributor** on `stsankravmsgkeysdev`.
   Write down which of them you did not have before.
9. `gh variable set K3S_RELEASES --body on`. Without it, no release starts.
10. The cluster must know `dev-k3s-broker`. Merge the change of `dev/vm/github-authentication.yaml` in Sankrav.Identity, and follow
    **Change who may sign in, without replacing the VM** in the platform's README.

**Stop here until all of this is true:** the pull request is merged, the images of the commit exist, and the owner has approved the copy to
the cluster. Then do the rest and the first four steps of the rehearsal on one day. Step 11 gives RabbitMQ its folder. From then on the
platform's daily save at 01:45 in India fails, unless there is an export from the last 26 hours, and only a running RabbitMQ writes one.

11. Put both IDs from step 1 into `cluster/products/broker.yaml` and `messaging.yaml` in Sankrav.Identity, and merge them together. Then
    Platform, `rules` and `products`. It sets up both namespaces and needs all of steps 1 to 3. Then test both sign-ins: Release,
    `stop-worker`, and Release, `stop-rabbitmq`. Nothing runs yet, so both change nothing and must succeed. On the new VM, all of these
    must print `no`:

    ```bash
    can() { k3s kubectl auth can-i "$1" deployments.apps --namespace "$2" --as "github:1290173233:$3"; }
    for verb in get create delete; do
      can $verb messaging dev-k3s-broker
      can $verb broker dev-k3s
      can $verb identity dev-k3s-broker
    done
    ```
12. Platform, `migration`, with `messaging` and the commit. The database already has these migrations, so this only proves the connection
    and records the commit for the release.

## Rehearsal without public traffic

Not after midnight in India: the platform saves files at 01:45, and the old VM turns off at 02:00.

1. `./move.sh show old`. **Unknown accounts** must be `none`, or the new RabbitMQ will refuse to start.
2. `./move.sh sync-keys`. It must be done before the first save, or the backup holds no login keys.
3. `./move.sh rehearse`. RabbitMQ on the old side stops, is copied and starts again. `state worker` must still print `Running`.
4. Release, `start-rabbitmq`, with the commit. It succeeds only when the agent has signed in with the real certificate and waits for work.
   Then `./move.sh compare`. This copy holds messages that the old Worker also sends. That is why Worker cannot start here yet.
5. Rehearse the backup. On the new VM, `ls /data/products/broker/rabbitmq/backup` must show an export from after step 4. Then run
   `platform.sh save-files`. Release, `stop-rabbitmq`. Follow **Restore a product's files** in the platform's README for `broker`. Release,
   `restore-rabbitmq`. `./move.sh show new` must print the same accounts, queues and ledger as before, without messages. Delete the disk
   that you set aside only after that.
6. Until the switch, leave RabbitMQ running, so that it writes its daily export. Right before the switch: Release, `stop-rabbitmq`. The
   switch puts its files and exports aside.
7. `./move.sh sync-keys`. Release, `release`, with the commit. It starts only Admin and asks it at the VM's own address. `answers` with
   `"$old_address"` and `"$new_address"` must both print the right numbers.
8. Add `20.207.103.206 messages.sankrav.com` to `/etc/hosts` on your computer and restart the browser. You must still be signed in. Sign
   out and in again, and look at **Applications**, **Templates** and **Usage and history**. Remove the line afterwards. The new sign-in
   must work on the old side too.

## Switch

Arrange the second operator of Identity's Admin first. Without that person's approval, events from Identity stay blocked.

**Freeze**

1. Turn off both schedules of the Automation account `aa-rabbitmq-power-dev`, so that nothing stops or starts the old VM.
2. Until the end nobody sends a test, creates or revokes an application or its keys, or releases Messages or a product that uses it.
   `gh run list --workflow deploy-dev.yml` shows no run that waits or works.
3. Let the old Worker finish. `./move.sh show old` must show no message, except in queues that end in `_error` or `_skipped`. Those stay
   and move along. A message that failed waits up to an hour for its next attempt. It counts under **Messages** and as `delayed until
   later`. If something does not finish, it moves along too: write it down. **Going back** is then not possible after `hand-over`.
4. `old worker stop`. Wait until `state worker` shows no replica. Then look at **Usage and history**. What is still `Submitting` broke off
   while it was sent. Write down each one: after step 10 it must be `Held`. Nobody sends it again.

**RabbitMQ**

5. `./move.sh switch`. It refuses while anyone is connected. The old RabbitMQ stays off from now on. If it fails, follow what it says.
6. Release, `start-rabbitmq`. Then `./move.sh compare` must succeed: the same queues, messages, accounts and ledger as on the old side.
   A message that was delayed may be ready now, but the total of its queue is the same. If not: `./move.sh resume`, `old worker start`,
   and Release, `stop-rabbitmq`.
7. `./move.sh sync-keys`. Then Release, `release`, also if no key was added.
8. On the new VM, `ls /data/products/broker/rabbitmq/backup` must show an export. Then run `platform.sh save-files`. It reads every backup
   again itself and must print `Saved broker/...` and `Saved messaging/...`.
9. **The owner decides.** Everything above has succeeded, and the old Worker has no replica. `./move.sh hand-over`. It first checks steps 5
   to 8 again: this very copy, its export and all login keys are saved.
10. Release, `start-worker`. It waits until RabbitMQ and its agent are ready. In **Applications** every connection is ready after a minute.
    Every message from step 4 is `Held`. Send a message with **Test send**, and see it in **Usage and history**.

**Web addresses**

11. `answers "$new_address"` must print `200 303 403 204 204`. At the DNS provider, replace the `CNAME` of `messages` with an `A` record
    for `20.207.103.206`, with 300 seconds and without the proxy.
12. Wait until `dig +short messages.sankrav.com @1.1.1.1` and `@8.8.8.8` show only the new address, and then 10 more minutes. Sign in.
13. Do the same with `messages-receiver`. **From here on, Identity refuses to send events,** because it sends them only to the address
    that was approved for this server.
14. When `dig` shows only the new address for `messages-receiver` too, open Identity's Admin. Request a **change** of the server
    `messages-dev-admin` without changing its fields. "Renew" does not work, because the addresses are different. A second operator
    approves it and compares the address: `20.207.103.206`.
15. Publish Messages again in Admin: the active registration that belongs to `messages-dev-admin`. Sign in to Messages once when it asks
    for that. Only this step tells Identity's Worker the new address.
16. Sign out in another product. Messages must follow within a minute. In Identity's Admin, no event for Messages may be waiting any more.
    An event that failed several times can wait longer until its next attempt. A `204` from `answers` does not prove any of this.
17. `old admin stop`, and check it with `state admin`.

## Checks after the switch

- **Usage and history** shows **Delivered** for a new message. That comes from Meta over the new address.
- Create a test application, wait until its connection is ready, and revoke it. `./move.sh show new` must count one more account and one
  more retired one. This is the agent's work.
- On the next morning, `ls /data/products/broker/rabbitmq/backup` on the new VM shows a new export, the Platform choice `check` succeeds,
  and the platform has saved the files of `broker` and `messaging`.
- If applications send attachments, one from the new Worker arrives.

Then `./move.sh clean-up`, and remove the roles that you did not have before. Keep the file shares `admin-keys` and `worker-keys`, also
when you delete the old side: a key that is missing one day can only come from there.

Keep `deploy-dev.yml` off for good. Stop the old VM, with the schedules off, and keep it and the stopped apps until you no longer want
to go back.

## Going back

Before `hand-over`: if `switch` was done, `./move.sh resume` and Release, `stop-rabbitmq`. Then `old worker start`, and go on with step 8
below. Leave out the steps for parts that you had not reached.

After it, this needs the owner's decision. It is possible only if no message waited at the switch and none waits in the cluster, because the
old RabbitMQ starts with its own files from before the switch. Do the steps by hand and in this order. If one does not succeed, stop there:
until step 7 nothing is sent.

1. Check that the old side can still work:
   - The old Publisher of Identity still runs. The old Admin cannot start without it.
   - The certificates of Container Apps end on 23 June 2027 and are renewed only while DNS leads to the old side.
   - The old RabbitMQ VM runs, with its schedules off. Its own certificate is renewed only while the VM runs. This must print
     `Certificate will not expire` there: `openssl x509 -noout -checkend 86400 -in /srv/sankrav-broker/tls/fullchain.pem`.
2. Cancel the runs of `release-k3s.yml` and of **Deploy Platform Dev** that wait for approval, and let one that changes something finish.
   Freeze as in the switch.
3. If you have removed your roles on `stsankravmsgkeysdev`, give them to yourself again. `move.sh` makes the container again.
4. Both Workers must be off: `state worker` shows `Stopped` and no replica. Release, `stop-worker`. The job **Release after approval** must
   have succeeded, not been skipped. Write down what is still `Submitting`, as in step 4 of the switch. Then `./move.sh show new` must
   print `Messages: 0`. **If it prints another number, or fails, do not go back.** The old RabbitMQ does not have these messages. Release,
   `start-worker`, and repair the new side.
5. `./move.sh forbid`. It must end with `forbid-new: OK`. Release, `stop-rabbitmq`. On the new VM,
   `k3s kubectl get deployments,pods --namespace broker` must find nothing.
6. Only now, on the old VM as root, let the old RabbitMQ start again. This does nothing if messages waited at the switch, because the
   cluster has sent them since. Then do not go back.

   ```bash
   cd /srv/sankrav-broker && grep -x 'Messages: 0' inventory && rm given-up
   ```

   Then `./move.sh resume`. The old RabbitMQ does not know which keys were revoked since the switch. So remove the accounts of the products
   there. The old Worker creates those that the database lists as active:

   ```bash
   docker exec sankrav-broker rabbitmqctl -q list_users --no-table-headers | cut -f1 | grep -xE 'mb-[0-9a-f]{32}' |
     while read -r user; do docker exec sankrav-broker rabbitmqctl -q delete_user "$user"; done
   ```

   `./move.sh show old` must print `Messages: 0` and `0 accounts of products`. `./move.sh sync-keys` must succeed: the old side cannot
   read newer data without the new keys.
7. `old worker start` and `old admin start`. Go on when both print `Running`, every connection in **Applications** is ready and
   `answers "$old_address"` prints `200 303 403 204 204`.
8. Put the old DNS records of `messages` and `messages-receiver` back as you wrote them down. Wait until `1.1.1.1` and `8.8.8.8` show the
   old target for both, and then 10 more minutes. Sign in once more.
9. Only if you had requested the change of `messages-dev-admin` in Identity's Admin:
   - Not approved yet: withdraw the request. Nothing else changed.
   - Approved: request a **change** again without changing the fields. The second operator compares the address with
     `dig +short "$old_address"` and approves. Publish Messages again and sign in when it asks for that.

   Then do step 16 of **Switch**.
10. Release, `stop-all`. Then `gh variable set K3S_RELEASES --body off` and `gh workflow enable deploy-dev.yml`. Turn the schedules of
    `aa-rabbitmq-power-dev` on again. Remove the roles as after the switch.
11. The new RabbitMQ writes no export any more, so the platform's daily save fails after a day. If you will not try again soon, copy the
    newest backup of `broker` and the version of `files-key` in its name to another private place. Then remove `broker` as in **Restore a
    product's files** in the platform's README, where it describes how to remove a product with files for good.

### If the new VM does not answer

Identity runs there too, so bring the VM back first. See **Recover** in the platform's README. RabbitMQ and Worker start again by
themselves and go on with what is on the disk.

Do not start the old RabbitMQ or the old Worker meanwhile. The old RabbitMQ only has the messages from before the switch: those that were
already sent would be sent again, and newer ones would be missing. If only the VM is lost, its disk still has everything. The new VM uses
it. If the cluster's database came from a backup, go on with the next part.

The old Admin may run at any time: `old admin start` and step 8 of **Going back** keep Meta's callbacks. New sign-ins need Identity.

If the disk is lost too, all of Messages stays stopped until the owner has decided. Then follow both parts below. What waited in RabbitMQ is
lost, and so are the changes of the ledger since then. **Usage and history** shows what was not sent. Send it again only on
purpose.

### After a restored cluster

A cluster from a backup starts the apps that ran when the backup was made. That can be a Worker that was stopped since, for example to go
back. A backup of `messaging` can bring Worker's permission back too. The cluster waits until you release it. So first bring all disks back,
then take the permission away, and only then let the cluster start.

1. Do steps 1 and 2 of **After a restore** in the platform's README, for the disks of all products. If the old side of Messages is in use
   again, it goes on working. If not, leave it off. Do not run `platform.sh release` yet, also not to look: it can start the cluster.
2. A disk that came from a backup is open now. One that you kept is not. On the new VM:

   ```bash
   disk=/data/disks/messaging.img folder=/data/products/messaging
   if ! mountpoint "$folder"; then
     { e2fsck -p "$disk" || [ $? = 1 ]; } && install -d -m 755 "$folder" &&
       mount -o loop,nodev,nosuid,noatime,noinit_itable "$disk" "$folder"
   fi
   losetup --associated "$disk"   # Must print one line
   ls "$folder"                   # Must print admin and worker
   ```

3. `./move.sh forbid`. It must end with `forbid-new: OK`. If you restore `messaging` once more after this, do steps 2 and 3 again.
4. Do steps 3 and 4 of **After a restore**, with the full list of all products. Of this part it is
   `broker/rabbitmq messaging/admin messaging/worker`.
5. Release, `stop-worker`. `k3s kubectl get pods --namespace messaging` shows no Worker. If the old side is in use, Release, `stop-all` and
   `stop-rabbitmq`, and stop here.
6. `./move.sh sync-keys` must succeed. Release, `release`, with the commit that ran last.
7. If the disk of `broker` came from a backup, go on with step 3 of the next part. Otherwise Release, `start-rabbitmq`.
   `./move.sh show new` must print the ledger and the messages that you expect.
8. The owner decides. `./move.sh allow`. It refuses unless the old RabbitMQ was given up and is off. Release, `start-worker`.

If the old VM does not exist any more, no other RabbitMQ has these messages. Then create the permission on the new VM instead of
`./move.sh allow`: `install -o 1654 -g 1654 -m 600 /dev/null /data/products/messaging/worker/start-allowed`.

A normal restart of the VM needs none of this.

## Restore from a backup

The daily backup holds accounts, permissions, queues and the agent's ledger, but **no messages**. It also leaves out `viewer`, the owner's
account for RabbitMQ's own page: create it again after a restore. RabbitMQ never uses a backup by itself, and never over other files.

1. `./move.sh forbid`. Release, `stop-worker` and `stop-rabbitmq`. Worker must stay stopped until step 5.
2. Follow **Restore a product's files** in the platform's README for `broker`. Then only the export is there.
3. Release, `restore-rabbitmq`. `./move.sh show new` must print `0 accounts of products` and no unknown one. If the
   password of Worker's own two accounts was changed after the backup, set the one from the vault again with
   `rabbitmqctl change_password`.
4. `./move.sh sync-keys` must succeed, or Worker cannot read what is stored.
5. The owner decides, also after an earlier decision, because what waited in RabbitMQ is lost now. **Usage and history** shows what was not
   sent. `./move.sh allow`. Release, `start-worker`. Worker creates the accounts that the database lists as active. An application that was
   revoked after the backup stays without one, and so its login is refused.
6. In **Applications** every active connection is ready. On the new VM, this lists as many names `mb-...` as there are active keys, and none
   of a revoked application:

   ```bash
   k3s kubectl exec --namespace broker deployment/rabbitmq --container rabbitmq -- rabbitmqctl list_users
   ```

7. Create and revoke a test application. The next Release of RabbitMQ is `start-rabbitmq` again.

The login keys come back with the files of `messaging`, in the same way. A backup can be older than the newest key, and it also brings
Worker's permission back. So after the files are back, and before you release Messages again: `./move.sh forbid`, then
`./move.sh sync-keys`, and `allow` only when Worker may start.
