#!/bin/sh
# Moves the files of RabbitMQ and the login keys between the old RabbitMQ VM, the cluster's VM and private storage. move.sh sends it to
# one of the two VMs, where it runs as root. It needs "action", the script inventory.py as "inventory", and for a transfer "url", a
# temporary address, and "sha256".
#   show-old, show-new    Prints what RabbitMQ holds.
#   free-new              Changes nothing. Fails unless files may be brought to the cluster.
#   copy-old              For the rehearsal: stops RabbitMQ, uploads a copy of its files and starts it again.
#   leave-old             Switches RabbitMQ off for good and uploads its files.
#   resume-old            Starts it again with its own files, after a switch that failed.
#   enter-new             Installs uploaded files in the cluster. The files from before stay in "previous".
#   compare-new           Compares what RabbitMQ holds with what it held when its files were copied.
#   ready-new             Changes nothing. Fails unless everything is ready for Worker.
#   give-up-old           Writes down that the cluster has taken over. The files here can never be started or copied again.
#   given-up-old          Changes nothing. Fails unless the cluster has taken over and RabbitMQ is off.
#   allow-new             Lets Worker start in the cluster.
#   forbid-new            Takes that back. It does not stop a Worker that runs.
#   clean-new             Deletes "previous".
#   leave-keys            Uploads the login keys of Admin and Worker from the cluster.
#   enter-keys            Adds login keys that are missing in the cluster. It never changes one.
# shellcheck disable=SC2016 # The scripts for "apart" are quoted, because their variables belong to them.
set -eu
umask 077
: "${action:?}" "${inventory:?}"
old=/srv/sankrav-broker
old_ledger=/var/lib/private/sankrav-provisioning
new=/data/products/broker/rabbitmq
keys=/data/products/messaging
# What the switch brought here. No pod can reach it.
record=/data/messages-move
container=sankrav-broker
# What a transfer may hold. A VM needs three times this room: for the archive, the unpacked files and the system.
most=$((2 * 1024 * 1024 * 1024))
work=$(mktemp -d)
stage=$work/staging
mkdir "$stage"
trap 'rm -rf "$work"' EXIT

fail() {
  echo "$1" >&2
  exit 1
}

require_room() {
  free=$(df --output=avail --block-size=1 "$work" | tail -n 1)
  [ "$free" -ge $((3 * most)) ] || fail "This VM has too little free room for a transfer. Nothing was changed."
}

# The pods control what is in their folders, so anything there could be a link to somewhere else. A script that reads or writes it runs
# where it sees only the app's own folder as /files, and the staging folder: no other product and no network. Never give a folder from
# inside the app's one, because systemd would follow a link there. With "ordinary" a script checks files before it copies them.
apart() { # The app's folder, "ro" or "rw", and the script
  binding=BindReadOnlyPaths
  [ "$2" = ro ] || binding=BindPaths
  printf '%s\n' "most=$most" "$ordinary" "$3" > "$stage/script"
  systemd-run --quiet --wait --pipe --collect --property=TemporaryFileSystem=/:ro \
    --property="BindReadOnlyPaths=/usr /bin /lib -/lib64" --property="$binding=$1:/files" --property="BindPaths=$stage:/staging" \
    --property=PrivateNetwork=yes --property=PrivateDevices=yes --property=NoNewPrivileges=yes \
    --property="CapabilityBoundingSet=CAP_CHOWN CAP_DAC_OVERRIDE CAP_FOWNER" --property=RuntimeMaxSec=20min \
    --property="LimitFSIZE=$most" --property=UMask=0077 /bin/sh -eu /staging/script < /dev/null
  [ -z "$(find "$stage" ! -type f ! -type d)" ] || fail "There is a link or a special file where only ordinary files belong."
}
# It counts a file with holes, or with several names, as large as its copies would be.
ordinary='ordinary() {
  [ -z "$(find "$@" ! -type f ! -type d)" ] || { echo "Links or special files where only ordinary files belong: $*" >&2; exit 1; }
  [ "$(du -cbl "$@" | tail -n 1 | cut -f 1)" -le "$most" ] || { echo "Too large to copy: $*" >&2; exit 1; }
}'

ctl_old() {
  docker exec -i "$container" rabbitmqctl -q "$@"
}

ctl_new() {
  k3s kubectl exec --stdin --namespace broker deployment/rabbitmq --container rabbitmq -- rabbitmqctl -q "$@" < /dev/null
}

# A copy never disturbs the agent. If the agent writes meanwhile, the copy can be damaged, and describe notices that.
copy_ledger() { # old or new
  rm -rf "$stage/agent"
  mkdir "$stage/agent"
  root=$old_ledger ledger=.
  [ "$1" = old ] || root=$new ledger=agent
  apart "$root" ro "ledger=$ledger"'
    [ ! -L "/files/$ledger" ] || { echo "The folder of the ledger is a link." >&2; exit 1; }
    cd "/files/$ledger"
    set -- registry.sqlite3
    [ ! -e registry.sqlite3-wal ] && [ ! -L registry.sqlite3-wal ] || set -- "$@" registry.sqlite3-wal
    ordinary "$@"
    cp --no-dereference "$@" /staging/agent/'
}

# See inventory.py.
describe() { # old or new
  "ctl_$1" export_definitions - > "$stage/definitions" < /dev/null
  "ctl_$1" list_queues -p dev --formatter json name messages messages_ready messages_unacknowledged > "$stage/queues" < /dev/null
  copy_ledger "$1"
  echo "$inventory" | base64 --decode > "$stage/inventory.py"
  apart "$stage" ro 'python3 -I /staging/inventory.py'
}

# An open connection can still take a message, or bring one that the copy would miss. RabbitMQ counts its messages only every few seconds,
# so the numbers are right a moment after the last connection has ended.
require_no_clients() {
  for _ in $(seq 1 10); do
    ctl_old list_connections --no-table-headers user < /dev/null > "$work/clients"
    grep -vx mb-agent "$work/clients" > "$work/others" || true
    if [ ! -s "$work/others" ]; then
      sleep 10
      return 0
    fi
    sleep 3
  done
  fail "Still connected: $(sort -u "$work/others" | paste -sd ' ' -). Stop Worker first."
}

upload() {
  : "${url:?}"
  gzip -t "$work/files.tar.gz"
  printf 'url = "%s"\n' "$url" | curl -sSf --retry 3 --config - -H 'x-ms-blob-type: BlockBlob' -T "$work/files.tar.gz"
  sum=$(sha256sum "$work/files.tar.gz" | cut -d' ' -f1)
  echo "SHA-256 $sum"
}

upload_broker() { # The old one has stopped, and $work/inventory describes it.
  copy_ledger old
  cp "$work/inventory" "$stage/inventory"
  apart "$old" ro 'ordinary /files/data /staging/agent
    tar -czf /staging/files.tar.gz --hard-dereference -C /files data -C /staging agent inventory'
  mv "$stage/files.tar.gz" "$work/"
  check_archive "$broker_files"
  upload
}

broker_files='data/.*|data|agent/(registry\.sqlite3(-wal)?)?|agent|inventory'
key_files='(admin|worker)/([A-Za-z0-9_-]+\.xml)?|admin|worker'

# Only ordinary files and folders, only with the expected names, and not too large.
check_archive() {
  tar -tvzf "$work/files.tar.gz" > "$work/list"
  tar -tzf "$work/files.tar.gz" > "$work/names"
  if grep -q '^[^-d]' "$work/list" || grep -qE '(^|/)\.\.(/|$)' "$work/names" || grep -qvxE "$1" "$work/names"; then
    fail "The archive holds something that does not belong there. Nothing was changed."
  fi
  [ "$(awk '{ sum += $3 } END { printf "%.0f", sum }' "$work/list")" -le "$most" ] || fail "The archive is too large. Nothing was changed."
}

download() { # The names that it may hold
  : "${url:?}" "${sha256:?}"
  printf 'url = "%s"\n' "$url" | curl -sSf --retry 3 --config - -o "$work/files.tar.gz"
  echo "$sha256  $work/files.tar.gz" | sha256sum --check --status || fail "The download is not what was uploaded. Nothing was changed."
  check_archive "$1"
  tar -xzf "$work/files.tar.gz" --no-same-owner -C "$stage"
}

download_broker() {
  download "$broker_files"
  if [ ! -d "$stage/data/mnesia" ] || [ ! -s "$stage/agent/registry.sqlite3" ] || [ ! -s "$stage/inventory" ]; then
    fail "The upload is not complete. Nothing was changed."
  fi
}

# --- The old VM. "given-up" says that the cluster has taken over. See "Going back" in README.md.

broker_state() {
  docker inspect --format '{{.State.Running}} {{.State.ExitCode}}' "$container"
}

require_not_given_up() {
  [ ! -e "$old/given-up" ] || fail "The cluster has taken over from this RabbitMQ, so its files are outdated. Nothing was changed."
}

require_given_up() {
  [ -e "$old/given-up" ] || fail "The cluster has not taken over from this RabbitMQ. Nothing was changed."
  require_off_old
}

# Off now, and also after a restart of the VM.
require_off_old() {
  state=$(broker_state) || fail "Docker does not say whether RabbitMQ runs. Nothing was changed."
  [ "${state% *}" = false ] || fail "The old RabbitMQ still runs. Nothing was changed."
  for question in is-enabled is-active; do
    systemctl "$question" sankrav-broker sankrav-provisioning || true
  done > "$work/units"
  [ "$(sed 's/^failed$/inactive/' "$work/units" | sort -u | paste -sd ' ' -)" = "disabled inactive" ] ||
    fail "The old RabbitMQ or its agent still runs, or would start again with the VM. Nothing was changed."
}

stop_old() {
  require_room
  state=$(broker_state) || fail "Docker does not say whether RabbitMQ runs. Nothing was copied."
  if [ "${state% *}" = true ]; then
    describe old > "$old/inventory"
  fi
  systemctl stop sankrav-provisioning sankrav-broker
  state=$(broker_state) || fail "Docker does not say whether RabbitMQ stopped. Nothing was copied."
  [ "$state" = "false 0" ] || fail "RabbitMQ did not stop cleanly ($state). Nothing was copied."
  cp "$old/inventory" "$work/inventory"
  upload_broker
}

await_old() {
  for _ in $(seq 1 45); do
    if docker exec "$container" rabbitmq-diagnostics -q check_running > /dev/null 2>&1; then return 0; fi
    sleep 2
  done
  fail "RabbitMQ did not start."
}

# From now on the copy in the cluster is outdated, so "copied" goes first.
resume_old() {
  require_not_given_up
  rm -f "$old/copied"
  systemctl start sankrav-broker
  await_old
  systemctl start sankrav-provisioning
  systemctl enable sankrav-broker sankrav-provisioning
  for _ in $(seq 1 30); do
    if PYTHONPATH=/opt/sankrav-provisioning python3 -B -c 'from provision import CONTROL, REQUEST, manage
raise SystemExit(not manage("GET", f"queues/{CONTROL}/{REQUEST}").get("consumers"))' 2> /dev/null; then return 0; fi
    sleep 2
  done
  fail "The agent did not start to work."
}

copy_old() {
  require_not_given_up
  rm -f "$old/copied"
  trap 'systemctl start sankrav-broker sankrav-provisioning; rm -rf "$work"' EXIT
  stop_old
}

leave_old() {
  require_not_given_up
  rm -f "$old/copied"
  state=$(broker_state) || fail "Docker does not say whether RabbitMQ runs. Nothing was changed."
  [ "${state% *}" = false ] || require_no_clients
  systemctl disable sankrav-provisioning sankrav-broker
  stop_old
  echo "$sum" > "$old/copied"
}

give_up_old() {
  : "${sha256:?}"
  if [ ! -e "$old/copied" ] || [ "$(cat "$old/copied")" != "$sha256" ]; then
    fail "The cluster does not have the last copy of this RabbitMQ. Run switch again. Nothing was changed."
  fi
  require_off_old
  touch "$old/given-up"
  sync
}

# --- The cluster's VM

require_disks() {
  for product in "$@"; do
    mountpoint -q "/data/products/$product" || fail "The disk of $product is not mounted."
  done
}

require_no_worker() {
  k3s kubectl get deployments,pods --namespace messaging --output name > "$work/names"
  ! grep -qE '/worker(-|$)' "$work/names" || fail "Worker still runs in the cluster. Nothing was changed."
}

is_allowed() {
  [ -e "$keys/worker/start-allowed" ] || [ -L "$keys/worker/start-allowed" ]
}

require_free_new() {
  require_disks broker messaging
  require_room
  [ -d "$new" ] || fail "$new is missing."
  ! is_allowed || fail "The cluster has taken over from the old RabbitMQ. Nothing was changed."
  require_no_worker
  k3s kubectl get deployments,pods --namespace broker --output name > "$work/names"
  [ ! -s "$work/names" ] || fail "RabbitMQ still runs in the cluster. Nothing was changed."
}

# The mark "arrived" comes last, so half a copy never counts as RabbitMQ's data. The exports from before move away too, so that an old
# one is never saved as the newest.
enter_new() {
  require_free_new
  rm -rf "$record"
  download_broker
  apart "$new" rw '
    rm -rf /files/previous
    mkdir /files/previous
    for name in complete arrived data agent backup; do
      if [ -e "/files/$name" ] || [ -L "/files/$name" ]; then mv "/files/$name" /files/previous/; fi
    done
    cp -R /staging/data /staging/agent /files/
    chown -R -h 999:999 /files/previous /files/data /files/agent
    sync
    install -o 999 -g 999 -m 600 /dev/null /files/arrived'
  mkdir "$record"
  cp "$stage/inventory" "$record/inventory"
  echo "$sha256" > "$record/copied"
}

compare_new() {
  [ -s "$record/copied" ] || fail "There is no complete copy from the old RabbitMQ here."
  # The files can still have accounts that were retired meanwhile, so RabbitMQ's start must have removed those of the products.
  ctl_new list_users --no-table-headers > "$work/users"
  [ "$(cut -f1 "$work/users" | sort | paste -sd ' ' -)" = "mb-agent mb-controller sankrav-provisioner sankrav-worker" ] ||
    fail "RabbitMQ does not have exactly its own four accounts."
  grep -v '^Now' "$record/inventory" > "$work/before"
  for _ in $(seq 1 6); do
    if describe new > "$work/now"; then
      grep -v '^Now' "$work/now" > "$work/after"
      if cmp -s "$work/before" "$work/after"; then
        cat "$work/now"
        return 0
      fi
    fi
    sleep 5
  done
  diff "$work/before" "$work/after" || true
  fail "RabbitMQ does not hold what it held when its files were copied."
}

# The platform writes this file when it has saved the files of every product.
ready_new() {
  saved=/data/last-save-files
  require_disks broker messaging
  require_no_worker
  compare_new
  for app in admin worker; do
    [ -n "$(find "$keys/$app" -maxdepth 1 -type f -name 'key-*.xml')" ] || fail "$app has no login keys here. Run sync-keys."
  done
  [ -e "$saved" ] || fail "The platform has never saved the files. Run platform.sh save-files."
  [ -n "$(find "$new/backup" -mindepth 1 -maxdepth 1 -type d -name '2*Z' ! -newer "$saved")" ] ||
    fail "No export of this RabbitMQ is saved yet. Wait until there is one in $new/backup, then run platform.sh save-files."
  [ -z "$(find "$keys/admin" "$keys/worker" -name '*.xml' -newer "$saved")" ] ||
    fail "There are newer login keys than in the last save. Run platform.sh save-files."
  echo "SHA-256 $(cat "$record/copied")"
}

# Worker refuses to start without this file, see worker.yaml. It is on the disk and not in the cluster's database, so an old backup of the
# cluster cannot bring it back. An old backup of the disk can: see "After a restored cluster" in README.md.
allow_new() {
  require_disks messaging
  apart "$keys/worker" rw 'install -o 1654 -g 1654 -m 600 /dev/null /files/start-allowed.new
    mv -T /files/start-allowed.new /files/start-allowed'
}

forbid_new() {
  require_disks messaging
  apart "$keys/worker" rw 'rm -f /files/start-allowed; sync'
  ! is_allowed || fail "The file is still there."
}

leave_keys() {
  require_disks messaging
  apart "$keys" ro 'cd /files
    ordinary admin worker
    for app in admin worker; do
      mkdir "/staging/$app"
      find "$app" -maxdepth 1 -name "*.xml" -exec cp --no-dereference -R -t "/staging/$app" {} +
    done'
  tar -czf "$work/files.tar.gz" -C "$stage" admin worker
  check_archive "$key_files"
  upload
}

# The apps ignore a name that does not end in .xml, so they never read half a file.
enter_keys() {
  require_disks messaging
  download "$key_files"
  apart "$keys" rw 'cd /staging
    for key in admin/*.xml worker/*.xml; do
      [ -e "$key" ] || continue
      if [ -e "/files/$key" ] || [ -L "/files/$key" ]; then
        cmp -s "$key" "/files/$key" && continue
        echo "The cluster has another file with this name: $key" >&2
        exit 1
      fi
      install -o 1654 -g 1654 -m 600 "$key" "/files/$key.new"
      mv -T "/files/$key.new" "/files/$key"
      echo "Added $key"
    done'
}

case "$action" in
  show-old)
    [ ! -e "$old/given-up" ] || echo "Given up: the cluster has taken over."
    describe old
    ;;
  show-new) describe new ;;
  free-new) require_free_new ;;
  copy-old) copy_old ;;
  leave-old) leave_old ;;
  resume-old) resume_old ;;
  enter-new) enter_new ;;
  compare-new) compare_new ;;
  ready-new) ready_new ;;
  give-up-old) give_up_old ;;
  given-up-old) require_given_up ;;
  allow-new) allow_new ;;
  forbid-new) forbid_new ;;
  clean-new) apart "$new" rw 'rm -rf /files/previous' ;;
  leave-keys) leave_keys ;;
  enter-keys) enter_keys ;;
  *) fail "Unknown action: $action" ;;
esac
echo "$action: OK"
