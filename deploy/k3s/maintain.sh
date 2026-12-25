#!/bin/bash
# For the owner: looks at RabbitMQ and the login keys on the cluster's VM, and restores them. See README.md for when to use it.
#   show       Prints what RabbitMQ holds.
#   allow      Lets Worker start. Only when no other Worker or RabbitMQ can have the same messages.
#   forbid     Takes that back. It does not stop a Worker that runs.
#   keys       Compares the login keys in the cluster with their copies in storage, contents and dates. Changes nothing.
#   sync-keys  Gives each side the files that only the other one has, then compares.
#   clean-up   Deletes the container for the transfers.
# The copies are in the file shares "admin-keys" and "worker-keys" of stsankravmsgkeysdev. Every transfer has a new name, is checked with
# its SHA-256 before it is used, and is deleted afterwards, also after a failure.
set -euo pipefail
umask 077
cd "$(dirname "$0")"
storage=(--account-name stsankravmsgkeysdev --auth-mode login --only-show-errors)
container=k3s-transfer
blobs=(--container-name "$container")
blob=""

finish() {
  local status=$?
  if [[ -n $blob ]] && ! delete_blob; then
    echo "Delete $blob in the container $container of stsankravmsgkeysdev yourself." >&2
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

# Runs maintain-vm.sh on the VM. Azure's own answer says only that a script ran, so the last line of the script decides.
on_vm() { # The action, and for a transfer the address and the SHA-256
  local vm=(--resource-group Sankrav-dev-Platform --name vm-sankrav-platform-dev) result
  {
    printf "action='%s'\nurl='%s'\nsha256='%s'\ninventory='%s'\n" "$1" "${2:-}" "${3:-}" "$(base64 < inventory.py | tr -d '\n')"
    cat maintain-vm.sh
  } > "$dir/script"
  az vm run-command invoke "${vm[@]}" --command-id RunShellScript --scripts "@$dir/script" --only-show-errors \
    --query 'value[0].message' --output tsv > "$dir/answer" || fail "Azure did not run $1. Look at the VM before you go on."
  rm -f "$dir/script"
  sed -e '/^\[stdout\]$/d' -e '/^\[stderr\]$/,$d' -e '/^Enable succeeded/d' "$dir/answer" > "$dir/output"
  cat "$dir/output"
  result=$(sed '/^[[:space:]]*$/d' "$dir/output" | tail -n 1)
  if [[ $result != "$1: OK" ]]; then
    sed -n '/^\[stderr\]$/,$p' "$dir/answer" >&2
    fail "$1 failed. See above."
  fi
}

new_blob() {
  az storage container create "${storage[@]}" --name "$container" --output none
  blob=keys-$(date -u +%Y%m%dT%H%M%SZ)-$(od -An -tx1 -N8 /dev/urandom | tr -d ' \n').tar.gz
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

# The size of each file must be the one in Azure's list, so a download that broke off is noticed.
fetch_stored_keys() {
  local app name size
  for app in admin worker; do
    mkdir -p "$dir/stored/$app"
    az storage file list "${storage[@]}" --backup-intent --share-name "$app-keys" --num-results '*' --output tsv \
      --query "[?type=='file' && ends_with(name, '.xml')].[name, properties.contentLength]" > "$dir/list"
    while IFS=$'\t' read -r name size; do
      az storage file download "${storage[@]}" --backup-intent --share-name "$app-keys" --path "$name" --dest "$dir/stored/$app/$name" \
        --output none < /dev/null
      [[ $(wc -c < "$dir/stored/$app/$name") -eq $size ]] || fail "$name did not arrive completely."
    done < "$dir/list"
    [[ -n $(find "$dir/stored/$app" -name 'key-*.xml') ]] || fail "Storage has no login keys for $app."
  done
}

fetch_cluster_keys() {
  local sum url
  new_blob
  url=$(address cw)
  on_vm leave-keys "$url" > /dev/null
  sum=$(uploaded_sum)
  az storage blob download "${storage[@]}" "${blobs[@]}" --name "$blob" --file "$dir/keys.tar.gz" --output none
  [[ $(shasum -a 256 "$dir/keys.tar.gz" | cut -d' ' -f1) == "$sum" ]] || fail "The cluster's keys did not arrive completely."
  mkdir -p "$dir/cluster"
  tar -xzf "$dir/keys.tar.gz" -C "$dir/cluster"
  delete_blob
}

fetch_keys() {
  rm -rf "$dir/stored" "$dir/cluster"
  fetch_stored_keys
  fetch_cluster_keys
  (cd "$dir/stored" && find admin worker -type f | sort) > "$dir/stored-names"
  (cd "$dir/cluster" && find admin worker -type f | sort) > "$dir/cluster-names"
}

# The names that both sides have, but not with the same contents.
different_keys() {
  local name
  while read -r name; do
    cmp -s "$dir/stored/$name" "$dir/cluster/$name" || echo "$name"
  done < <(comm -12 "$dir/stored-names" "$dir/cluster-names")
}

sync_keys() {
  local name sum url
  [[ -z $(different_keys) ]] || fail "Different contents under one name. Nothing was changed: $(different_keys)"
  comm -23 "$dir/stored-names" "$dir/cluster-names" > "$dir/missing"
  if [[ -s $dir/missing ]]; then
    COPYFILE_DISABLE=1 tar --no-xattrs -czf "$dir/keys.tar.gz" -C "$dir/stored" -T "$dir/missing"
    sum=$(shasum -a 256 "$dir/keys.tar.gz" | cut -d' ' -f1)
    new_blob
    az storage blob upload "${storage[@]}" "${blobs[@]}" --name "$blob" --file "$dir/keys.tar.gz" --output none
    url=$(address r)
    on_vm enter-keys "$url" "$sum"
    delete_blob
  fi
  while read -r name; do
    az storage file upload "${storage[@]}" --backup-intent --share-name "${name%%/*}-keys" --path "${name#*/}" \
      --source "$dir/cluster/$name" --output none < /dev/null
    echo "Copied to storage: $name"
  done < <(comm -13 "$dir/stored-names" "$dir/cluster-names")
  fetch_keys
}

compare_keys() {
  local app status=0
  if ! diff -rq "$dir/stored" "$dir/cluster" > /dev/null; then
    different_keys | sed 's/^/Different contents: /'
    comm -23 "$dir/stored-names" "$dir/cluster-names" | sed 's/^/Only in storage: /'
    comm -13 "$dir/stored-names" "$dir/cluster-names" | sed 's/^/Only in the cluster: /'
    fail "The login keys differ."
  fi
  echo "Both sides have the same login keys with the same contents."
  for app in admin worker; do
    echo "$app:"
    python3 -I key-dates.py "$dir/cluster/$app" || status=1
  done
  return "$status"
}

case ${1:-} in
  show | allow | forbid) on_vm "$1" ;;
  keys)
    fetch_keys
    compare_keys
    ;;
  sync-keys)
    fetch_keys
    sync_keys
    compare_keys
    ;;
  clean-up) az storage container delete "${storage[@]}" --name "$container" --output none ;;
  *) fail "The actions are at the top of maintain.sh." ;;
esac
