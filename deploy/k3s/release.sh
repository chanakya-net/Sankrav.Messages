#!/bin/bash
# Changes the apps of Messages on the cluster. release-k3s.yml runs it after approval. It never touches the database.
#   release           Puts Admin of one commit on the cluster, and also Worker if it already runs here. Both always start again.
#   start-worker      Starts Worker with the commit that Admin runs. It refuses to start before "move.sh hand-over".
#   stop-worker       Removes Worker and waits until it is gone.
#   stop-all          The same for Worker and Admin.
# RabbitMQ is in its own namespace, with an approval of its own:
#   start-rabbitmq    Starts it with the files that are here, or changes the one that runs.
#   restore-rabbitmq  Starts it from the newest daily export. It refuses if there are any other files.
#   stop-rabbitmq     Removes it and waits until it is gone. Stop Worker before.
# If an app does not start, the versions that ran before come back, and an app that did not run before is removed again.
set -euo pipefail
cd "$(dirname "$0")"

namespace=messaging
if [[ ${1:-} == *-rabbitmq ]]; then
  namespace=broker
fi

kube() {
  kubectl --namespace "$namespace" "$@"
}

confirm_migration() {
  local migrated
  migrated=$(kube get namespace messaging --output json | jq -r '.metadata.annotations["platform.sankrav.com/migrated"] // empty')
  # An older commit is fine too: its migrations are part of the newer one. That is how an earlier version is put back.
  if [[ -z $migrated ]] || ! git merge-base --is-ancestor "$COMMIT" "$migrated"; then
    echo "The migration of $COMMIT has not succeeded. Run it first with Deploy Platform Dev in Sankrav.Identity. Nothing was changed." >&2
    return 1
  fi
}

image_of() {
  jq -er --arg image "$1" '.[$image]' <<< "$IMAGES"
}

revision() {
  kube get deployment "$1" --ignore-not-found --output 'jsonpath={.metadata.annotations.deployment\.kubernetes\.io/revision}'
}

remove() {
  local app=$1 left
  kube delete deployment "$app" --ignore-not-found --cascade=foreground --timeout=3m &&
    kube wait pod --selector "platform.sankrav.com/app=$app" --for=delete --timeout=3m &&
    left=$(kube get pods --selector "platform.sankrav.com/app=$app" --output name) &&
    [[ -z $left ]]
}

stop() {
  local app
  for app in "$@"; do
    if ! remove "$app"; then
      echo "$app may still run. Look at its pods before you start it anywhere else." >&2
      return 1
    fi
    echo "$app is gone."
  done
}

put_back() {
  local app incomplete=""
  for app in "$@"; do
    if [[ -z ${before[$app]} ]]; then
      remove "$app" || incomplete+=" $app"
    elif [[ $(revision "$app") != "${before[$app]}" ]]; then
      kube rollout undo "deployment/$app" --to-revision="${before[$app]}" &&
        kube rollout status "deployment/$app" --timeout=5m || incomplete+=" $app"
    fi
  done
  if [[ -n $incomplete ]]; then
    echo "Not put back:$incomplete. Look at their pods." >&2
  fi
}

# DNS may still lead to the old hosting, so this asks the cluster's own address.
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
  expect 200 messages.sankrav.com /health/ready || return 1
  # Sends the visitor back to the sign-in page. Without the sign-in settings from Identity's Publisher it answers 503.
  expect 303 messages.sankrav.com /auth/identity/callback || return 1
  # Meta's address refuses a request without Meta's token.
  expect 403 messages.sankrav.com /webhooks/whatsapp || return 1
  for path in /internal/identity/events /internal/identity/backchannel-logout; do
    expect 204 messages-receiver.sankrav.com "$path" --head || return 1
    expect 404 messages.sankrav.com "$path" --head || return 1
  done
}

deploy() {
  local app failed="" image reference
  declare -gA before
  STARTED=$(date -u +%Y%m%dT%H%M%SZ)
  export STARTED
  for image in admin webhooks worker agent; do
    reference=$(image_of "$image") || return 1
    export "${image^^}_IMAGE=$reference"
  done
  for app in "$@"; do
    # shellcheck disable=SC2016 # envsubst needs the names, not the values.
    envsubst '$AZURE_TENANT_ID $STARTED $RESTORE $ADMIN_IMAGE $WEBHOOKS_IMAGE $WORKER_IMAGE $AGENT_IMAGE' < "$app.yaml" > "$dir/$app.yaml"
    before[$app]=$(revision "$app")
  done

  # "kubectl rollout undo" leaves its own mark on what it put back, so a release has to claim these settings again.
  kube apply --server-side --force-conflicts --field-manager=release --filename "$dir" || failed="The cluster refused the new version."
  for app in "$@"; do
    [[ -n $failed ]] || kube rollout status "deployment/$app" --timeout=6m || failed="$app did not start."
  done
  [[ -n $failed || " $* " != *" admin "* ]] || answers || failed="The pages of Messages do not answer."
  if [[ -n $failed ]]; then
    echo "$failed Going back to what ran before." >&2
    put_back "$@"
    return 1
  fi
  echo "Now running the images of $COMMIT: $*"
}

release() {
  local apps=(admin) running
  confirm_migration
  running=$(revision worker)
  if [[ -n $running ]]; then
    apps+=(worker)
  else
    echo "Worker does not run here yet, so this release leaves it out."
  fi
  deploy "${apps[@]}"
}

start_worker() {
  local running wanted
  confirm_migration
  wanted=$(image_of admin)
  running=$(kube get deployment admin --ignore-not-found --output 'jsonpath={.spec.template.spec.containers[0].image}')
  if [[ $running != "$wanted" ]]; then
    echo "Admin does not run $COMMIT. Release that commit first. Nothing was changed." >&2
    return 1
  fi
  if ! deploy worker; then
    echo "It cannot start before move.sh hand-over. After that, it may have sent messages already. See deploy/k3s/README.md." >&2
    return 1
  fi
}

case ${1:-} in
  release | start-worker | start-rabbitmq | restore-rabbitmq)
    : "${COMMIT:?}" "${IMAGES:?}" "${AZURE_TENANT_ID:?}" "${API_URL:?}"
    if [[ ! $AZURE_TENANT_ID =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$ ]]; then
      echo "AZURE_TENANT_ID is not the ID of a tenant. Nothing was changed." >&2
      exit 1
    fi
    dir=$(mktemp -d)
    trap 'rm -rf "$dir"' EXIT
    case $1 in
      release) release ;;
      start-worker) start_worker ;;
      start-rabbitmq) RESTORE="" deploy rabbitmq ;;
      # The time tells a restarted pod of this restore from a second restore.
      restore-rabbitmq) RESTORE=$(date -u +%Y%m%dT%H%M%SZ) deploy rabbitmq ;;
    esac
    ;;
  stop-worker) stop worker ;;
  stop-rabbitmq) stop rabbitmq ;;
  stop-all) stop worker admin ;;
  *)
    echo "Use: release.sh release | start-worker | stop-worker | stop-all | start-rabbitmq | restore-rabbitmq | stop-rabbitmq" >&2
    exit 1
    ;;
esac
