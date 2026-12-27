#!/bin/bash
# Changes the apps of Messages on the cluster. release-k3s.yml runs it after approval.
#   release           Updates the database, then puts Admin of one build on the cluster, and also Worker if it runs. Both start again.
#   roll-back         Puts back the images and settings from before the last release. The database stays as it is.
#   start             Starts Admin of the version that ran last, after a stop.
#   start-worker      Starts Worker of that version. It refuses to start without the file "start-allowed", see README.md.
#   stop-worker       Removes Worker and waits until it is gone.
#   stop-all          The same for Worker and Admin.
# RabbitMQ is in its own namespace, with an approval of its own:
#   start-rabbitmq    Starts it with the files that are here, or changes the one that runs.
#   restore-rabbitmq  Starts it from the newest daily export. It refuses if there are any other files.
#   stop-rabbitmq     Removes it and waits until it is gone. Stop Worker before.
# If an app does not start, the versions that ran before come back, and an app that did not run before is removed again.
set -euo pipefail
cd "$(dirname "$0")"
# shellcheck source=SCRIPTDIR/release-lib.sh
source release-lib.sh

namespace=messaging
all_apps=(admin worker)
only_if_running=(worker)
if [[ ${1:-} == *-rabbitmq ]]; then
  namespace=broker
  all_apps=(rabbitmq)
  only_if_running=()
fi
# shellcheck disable=SC2016 # envsubst needs the names, not the values.
settings='$AZURE_TENANT_ID $STARTED $RESTORE $ADMIN_IMAGE $WEBHOOKS_IMAGE $WORKER_IMAGE $AGENT_IMAGE'

# Asks the cluster's own address, so a wrong DNS record does not hide what runs here.
expect() {
  local wanted=$1 host=$2 path=$3 address=${API_URL#https://} status=""
  shift 3
  for _ in {1..20}; do
    status=$(curl -sS "$@" --max-time 15 --output /dev/null --write-out '%{http_code}' \
      --resolve "$host:443:${address%:*}" "https://$host$path") || true
    if [[ $status == "$wanted" ]]; then
      return
    fi
    sleep "${PAUSE:-5}"
  done
  echo "https://$host$path answered $status instead of $wanted." >&2
  return 1
}

answers() {
  local path
  if ! contains admin "$@"; then
    return
  fi
  # The pod's own probe has already asked for the database. Its address is not public.
  expect 200 messages.sankrav.com /sign-in || return 1
  # Sends the visitor back to the sign-in page. Without the sign-in settings from Identity's Publisher it answers 503.
  expect 303 messages.sankrav.com /auth/identity/callback || return 1
  # Meta's address refuses a request without Meta's token.
  expect 403 messages.sankrav.com /webhooks/whatsapp || return 1
  for path in /internal/identity/events /internal/identity/backchannel-logout; do
    expect 204 messages-receiver.sankrav.com "$path" --head || return 1
    expect 404 messages.sankrav.com "$path" --head || return 1
  done
}

start_worker() {
  local admin
  admin=$(exists admin) || return 1
  if [[ -z $admin ]]; then
    echo "Admin does not run. Start it first. Nothing was changed." >&2
    return 1
  fi
  if ! start_only worker; then
    echo "Without the file start-allowed it never starts. With it, it may have sent messages already. See deploy/k3s/README.md." >&2
    return 1
  fi
}

start_rabbitmq() {
  : "${IMAGES:?}"
  render && deploy rabbitmq
}

case ${1:-} in
  release | roll-back | start | start-worker | start-rabbitmq | restore-rabbitmq)
    : "${AZURE_TENANT_ID:?}" "${API_URL:?}"
    if [[ ! $AZURE_TENANT_ID =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$ ]]; then
      echo "AZURE_TENANT_ID is not the ID of a tenant. Nothing was changed." >&2
      exit 1
    fi
    dir=$(mktemp -d)
    trap 'rm -rf "$dir"' EXIT
    STARTED=$(date -u +%Y%m%dT%H%M%SZ)
    RESTORE=""
    # The time tells a restarted pod of this restore from a second restore.
    if [[ $1 == restore-rabbitmq ]]; then
      RESTORE=$STARTED
    fi
    export STARTED RESTORE
    case $1 in
      release) release ;;
      roll-back) roll_back ;;
      start) start ;;
      start-worker) start_worker ;;
      *) start_rabbitmq ;;
    esac
    ;;
  stop-worker) stop worker ;;
  stop-rabbitmq) stop rabbitmq ;;
  stop-all) stop worker admin ;;
  *)
    echo "Use: release.sh release | roll-back | start | start-worker | stop-worker | stop-all |" \
      "start-rabbitmq | restore-rabbitmq | stop-rabbitmq" >&2
    exit 1
    ;;
esac
