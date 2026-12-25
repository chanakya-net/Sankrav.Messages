#!/bin/sh
# Works with the files of RabbitMQ and the login keys on the cluster's VM. maintain.sh sends it there, where it runs as root. It needs
# "action", the script inventory.py as "inventory", and for a transfer "url", a temporary address, and "sha256".
#   show          Prints what RabbitMQ holds.
#   allow         Lets Worker start.
#   forbid        Takes that back. It does not stop a Worker that runs.
#   leave-keys    Uploads the login keys of Admin and Worker.
#   enter-keys    Adds login keys that are missing here. It never changes one.
# shellcheck disable=SC2016 # The scripts for "apart" are quoted, because their variables belong to them.
set -eu
umask 077
: "${action:?}" "${inventory:?}"
broker=/data/products/broker/rabbitmq
keys=/data/products/messaging
# The most that a script or a transfer may write.
most=$((2 * 1024 * 1024 * 1024))
work=$(mktemp -d)
stage=$work/staging
mkdir "$stage"
trap 'rm -rf "$work"' EXIT

fail() {
  echo "$1" >&2
  exit 1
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

ctl() {
  k3s kubectl exec --stdin --namespace broker deployment/rabbitmq --container rabbitmq -- rabbitmqctl -q "$@" < /dev/null
}

# A copy never disturbs the agent. If the agent writes meanwhile, the copy can be damaged, and show notices that.
copy_ledger() {
  mkdir "$stage/agent"
  apart "$broker" ro '
    [ ! -L /files/agent ] || { echo "The folder of the ledger is a link." >&2; exit 1; }
    cd /files/agent
    set -- registry.sqlite3
    [ ! -e registry.sqlite3-wal ] && [ ! -L registry.sqlite3-wal ] || set -- "$@" registry.sqlite3-wal
    ordinary "$@"
    cp --no-dereference "$@" /staging/agent/'
}

# See inventory.py.
show() {
  require_disks broker
  ctl export_definitions - > "$stage/definitions"
  ctl list_queues -p dev --formatter json name messages messages_ready messages_unacknowledged > "$stage/queues"
  copy_ledger
  echo "$inventory" | base64 --decode > "$stage/inventory.py"
  apart "$stage" ro 'python3 -I /staging/inventory.py'
}

upload() {
  : "${url:?}"
  gzip -t "$work/files.tar.gz"
  printf 'url = "%s"\n' "$url" | curl -sSf --retry 3 --config - -H 'x-ms-blob-type: BlockBlob' -T "$work/files.tar.gz"
  sum=$(sha256sum "$work/files.tar.gz" | cut -d' ' -f1)
  echo "SHA-256 $sum"
}

# Only ordinary files and folders, only with the expected names, and not too large.
check_archive() {
  names='(admin|worker)/([A-Za-z0-9_-]+\.xml)?|admin|worker'
  tar -tvzf "$work/files.tar.gz" > "$work/list"
  tar -tzf "$work/files.tar.gz" > "$work/names"
  if grep -q '^[^-d]' "$work/list" || grep -qE '(^|/)\.\.(/|$)' "$work/names" || grep -qvxE "$names" "$work/names"; then
    fail "The archive holds something that does not belong there. Nothing was changed."
  fi
  [ "$(awk '{ sum += $3 } END { printf "%.0f", sum }' "$work/list")" -le "$most" ] || fail "The archive is too large. Nothing was changed."
}

download() {
  : "${url:?}" "${sha256:?}"
  printf 'url = "%s"\n' "$url" | curl -sSf --retry 3 --config - -o "$work/files.tar.gz"
  echo "$sha256  $work/files.tar.gz" | sha256sum --check --status || fail "The download is not what was uploaded. Nothing was changed."
  check_archive
  tar -xzf "$work/files.tar.gz" --no-same-owner -C "$stage"
}

require_disks() {
  for product in "$@"; do
    mountpoint -q "/data/products/$product" || fail "The disk of $product is not mounted."
  done
}

# Worker refuses to start without this file, see worker.yaml. It is on the disk and not in the cluster's database, so an old backup of the
# cluster cannot bring it back. An old backup of the disk can: see "After a restored cluster" in README.md.
allow() {
  require_disks messaging
  apart "$keys/worker" rw 'install -o 1654 -g 1654 -m 600 /dev/null /files/start-allowed.new
    mv -T /files/start-allowed.new /files/start-allowed'
}

forbid() {
  require_disks messaging
  apart "$keys/worker" rw 'rm -f /files/start-allowed; sync'
  [ ! -e "$keys/worker/start-allowed" ] && [ ! -L "$keys/worker/start-allowed" ] || fail "The file is still there."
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
  check_archive
  upload
}

# The apps ignore a name that does not end in .xml, so they never read half a file.
enter_keys() {
  require_disks messaging
  download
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
  show) show ;;
  allow) allow ;;
  forbid) forbid ;;
  leave-keys) leave_keys ;;
  enter-keys) enter_keys ;;
  *) fail "Unknown action: $action" ;;
esac
echo "$action: OK"
