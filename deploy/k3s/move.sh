#!/bin/bash
# For the owner: moves RabbitMQ's files and the login keys between the old hosting and the cluster. See README.md for the order.
#   show old|new   Prints what RabbitMQ holds there.
#   rehearse       Brings a copy of the old files to the cluster. The old RabbitMQ stops for about two minutes.
#   switch         Switches the old RabbitMQ off for good and brings its files to the cluster.
#   compare        Compares what RabbitMQ holds in the cluster with what the old one held.
#   resume         Starts the old RabbitMQ again with its own files. Refuses after hand-over.
#   hand-over      The cluster takes over: gives the old RabbitMQ's files up and lets Worker start in the cluster.
#   forbid         Worker cannot start in the cluster any more. For a restored cluster. It does not stop a Worker that runs.
#   allow          Takes that back. Refuses unless the old RabbitMQ has been given up and is off.
#   keys           Compares the login keys of both sides, contents and dates. Changes nothing.
#   sync-keys      Gives each side the files that only the other one has, then compares.
#   clean-up       Deletes the copy from before the switch in the cluster, and the container for the transfers.
# Every transfer has a new name, is checked with its SHA-256 before it is used, and is deleted afterwards, also after a failure.
set -euo pipefail
umask 077
cd "$(dirname "$0")"
: "${RABBITMQ_SUBSCRIPTION:?Set it to the ID of the Visual Studio subscription}"
storage=(--account-name stsankravmsgkeysdev --auth-mode login --only-show-errors)
blobs=(--container-name k3s-move)
blob=""
hint=""

finish() {
  local status=$?
  if [[ $status != 0 && -n $hint ]]; then
    echo "$hint" >&2
  fi
  if [[ -n $blob ]] && ! delete_blob; then
    echo "Delete $blob in the container k3s-move of stsankravmsgkeysdev yourself." >&2
    status=1
  fi
  rm -rf "$dir"
  exit "$status"
}
dir=$(mktemp -d)
trap finish EXIT

fail() {
  echo "$1" >&2
  exit 1
}

# Runs move-files.sh on a VM. Azure's own answer says only that a script ran, so the last line of the script decides.
on_vm() { # old or new, the action, and for a transfer the address and the SHA-256
  local vm=(--resource-group Sankrav-dev-Platform --name vm-sankrav-platform-dev) result
  if [[ $1 == old ]]; then
    vm=(--subscription "$RABBITMQ_SUBSCRIPTION" --resource-group Sankrav-dev-RabbitMQ --name vm-rabbitmq-dev)
  fi
  {
    printf "action='%s'\nurl='%s'\nsha256='%s'\ninventory='%s'\n" "$2" "${3:-}" "${4:-}" "$(base64 < inventory.py | tr -d '\n')"
    cat move-files.sh
  } > "$dir/script"
  az vm run-command invoke "${vm[@]}" --command-id RunShellScript --scripts "@$dir/script" --only-show-errors \
    --query 'value[0].message' --output tsv > "$dir/answer" || fail "Azure did not run $2. Look at the VM before you go on."
  rm -f "$dir/script"
  sed -e '/^\[stdout\]$/d' -e '/^\[stderr\]$/,$d' -e '/^Enable succeeded/d' "$dir/answer" > "$dir/output"
  cat "$dir/output"
  result=$(sed '/^[[:space:]]*$/d' "$dir/output" | tail -n 1)
  if [[ $result != "$2: OK" ]]; then
    sed -n '/^\[stderr\]$/,$p' "$dir/answer" >&2
    fail "$2 failed. See above."
  fi
}

new_blob() {
  az storage container create "${storage[@]}" --name k3s-move --output none
  blob=$1-$(date -u +%Y%m%dT%H%M%SZ)-$(od -An -tx1 -N8 /dev/urandom | tr -d ' \n').tar.gz
}

delete_blob() {
  local exists
  exists=$(az storage blob exists "${storage[@]}" "${blobs[@]}" --name "$blob" --query exists --output tsv) || return 1
  if [[ $exists == true ]]; then
    az storage blob delete "${storage[@]}" "${blobs[@]}" --name "$blob" --output none || return 1
  fi
  blob=""
}

# An address that works for one hour. "r" is for reading, "cw" for writing.
address() {
  az storage blob generate-sas "${storage[@]}" "${blobs[@]}" --name "$blob" --permissions "$1" --https-only --as-user --full-uri \
    --expiry "$(jq -nr 'now + 3600 | todate')" --output tsv
}

uploaded_sum() {
  local sum
  sum=$(sed -n 's/^SHA-256 //p' "$dir/output")
  [[ $sum =~ ^[0-9a-f]{64}$ ]] || fail "The upload has no SHA-256."
  echo "$sum"
}

transfer() { # From old or new with an action, to old or new with an action
  local sum url
  new_blob "$2"
  url=$(address cw)
  on_vm "$1" "$2" "$url"
  sum=$(uploaded_sum)
  url=$(address r)
  on_vm "$3" "$4" "$url" "$sum"
  delete_blob
}

# The size of each file must be the one in Azure's list, so a download that broke off is noticed.
fetch_old_keys() {
  local app name size
  for app in admin worker; do
    mkdir -p "$dir/old/$app"
    az storage file list "${storage[@]}" --backup-intent --share-name "$app-keys" --num-results '*' --output tsv \
      --query "[?type=='file' && ends_with(name, '.xml')].[name, properties.contentLength]" > "$dir/list"
    while IFS=$'\t' read -r name size; do
      az storage file download "${storage[@]}" --backup-intent --share-name "$app-keys" --path "$name" --dest "$dir/old/$app/$name" \
        --output none < /dev/null
      [[ $(wc -c < "$dir/old/$app/$name") -eq $size ]] || fail "$name did not arrive completely."
    done < "$dir/list"
    [[ -n $(find "$dir/old/$app" -name 'key-*.xml') ]] || fail "The old side has no login keys for $app."
  done
}

fetch_new_keys() {
  local sum url
  new_blob keys
  url=$(address cw)
  on_vm new leave-keys "$url" > /dev/null
  sum=$(uploaded_sum)
  az storage blob download "${storage[@]}" "${blobs[@]}" --name "$blob" --file "$dir/keys.tar.gz" --output none
  [[ $(shasum -a 256 "$dir/keys.tar.gz" | cut -d' ' -f1) == "$sum" ]] || fail "The cluster's keys did not arrive completely."
  mkdir -p "$dir/new"
  tar -xzf "$dir/keys.tar.gz" -C "$dir/new"
  delete_blob
}

fetch_keys() {
  rm -rf "$dir/old" "$dir/new"
  fetch_old_keys
  fetch_new_keys
  (cd "$dir/old" && find admin worker -type f | sort) > "$dir/old-names"
  (cd "$dir/new" && find admin worker -type f | sort) > "$dir/new-names"
}

# The names that both sides have, but not with the same contents.
different_keys() {
  local name
  while read -r name; do
    cmp -s "$dir/old/$name" "$dir/new/$name" || echo "$name"
  done < <(comm -12 "$dir/old-names" "$dir/new-names")
}

sync_keys() {
  local name sum url
  [[ -z $(different_keys) ]] || fail "Different contents under one name. Nothing was changed: $(different_keys)"
  comm -23 "$dir/old-names" "$dir/new-names" > "$dir/missing"
  if [[ -s $dir/missing ]]; then
    COPYFILE_DISABLE=1 tar --no-xattrs -czf "$dir/keys.tar.gz" -C "$dir/old" -T "$dir/missing"
    sum=$(shasum -a 256 "$dir/keys.tar.gz" | cut -d' ' -f1)
    new_blob keys
    az storage blob upload "${storage[@]}" "${blobs[@]}" --name "$blob" --file "$dir/keys.tar.gz" --output none
    url=$(address r)
    on_vm new enter-keys "$url" "$sum"
    delete_blob
  fi
  while read -r name; do
    az storage file upload "${storage[@]}" --backup-intent --share-name "${name%%/*}-keys" --path "${name#*/}" \
      --source "$dir/new/$name" --output none < /dev/null
    echo "Copied to the old side: $name"
  done < <(comm -13 "$dir/old-names" "$dir/new-names")
  fetch_keys
}

compare_keys() {
  local app status=0
  if ! diff -rq "$dir/old" "$dir/new" > /dev/null; then
    different_keys | sed 's/^/Different contents: /'
    comm -23 "$dir/old-names" "$dir/new-names" | sed 's/^/Only on the old side: /'
    comm -13 "$dir/old-names" "$dir/new-names" | sed 's/^/Only in the cluster: /'
    fail "The login keys differ."
  fi
  echo "Both sides have the same login keys with the same contents."
  for app in admin worker; do
    echo "$app:"
    python3 -I key-dates.py "$dir/new/$app" || status=1
  done
  return "$status"
}

case ${1:-} in
  show)
    [[ ${2:-} == old || ${2:-} == new ]] || fail "Use: move.sh show old | new"
    on_vm "$2" "show-$2"
    ;;
  rehearse)
    on_vm new free-new
    transfer old copy-old new enter-new
    ;;
  switch)
    on_vm new free-new
    hint="Unless it says that nothing was changed, the old RabbitMQ is off now. Run this again, or start the old one: move.sh resume"
    transfer old leave-old new enter-new
    ;;
  compare) on_vm new compare-new ;;
  resume) on_vm old resume-old ;;
  hand-over)
    on_vm new ready-new
    sum=$(uploaded_sum)
    hint="If the old RabbitMQ was given up already, run this again. Until it succeeds, Worker starts nowhere."
    on_vm old give-up-old "" "$sum"
    on_vm new allow-new
    ;;
  forbid) on_vm new forbid-new ;;
  allow)
    on_vm old given-up-old
    on_vm new allow-new
    ;;
  keys)
    fetch_keys
    compare_keys
    ;;
  sync-keys)
    fetch_keys
    sync_keys
    compare_keys
    ;;
  clean-up)
    on_vm new clean-new
    az storage container delete "${storage[@]}" --name k3s-move --output none
    ;;
  *) fail "The actions are at the top of move.sh." ;;
esac
