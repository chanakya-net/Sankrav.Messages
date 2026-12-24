#!/bin/sh
# Reconcile the existing broker. Never target the application subscription for VM writes.
set -eu
umask 077
root=$(CDPATH='' cd "$(dirname "$0")/../../.." && pwd)/.tofu/envs/dev/rabbitmq
unset TF_CLI_ARGS TF_CLI_ARGS_init TF_CLI_ARGS_plan TF_DATA_DIR TF_WORKSPACE ARM_TENANT_ID
subscription='Visual Studio Professional'
account=$(az account list --all --output json --only-show-errors |
  jq -er --arg name "$subscription" '
    [.[] | select(.name==$name)] |
    if length==1 and .[0].state=="Enabled" then .[0] | [.id,.tenantId] | @tsv
    else error("Missing or ambiguous broker account") end')
read -r ARM_SUBSCRIPTION_ID TF_VAR_tenant_id <<IDS
$account
IDS
export ARM_SUBSCRIPTION_ID TF_VAR_tenant_id
export TF_VAR_subscription_id="$ARM_SUBSCRIPTION_ID"
TF_VAR_admin_public_key=$(awk 'NR==1 {print $1,$2}' "${BROKER_SSH_PUBLIC_KEY:-$HOME/.ssh/id_ed25519.pub}")
publishers=$(az containerapp list --subscription 'POC Deployments' --only-show-errors -o json \
  --query "[?name=='ca-garage-api-dev'||name=='ca-retail-api-dev'].{name:name,addresses:properties.outboundIpAddresses}" |
  jq -ce 'if (map(.name)|sort)==["ca-garage-api-dev","ca-retail-api-dev"] and all(.addresses|length>0)
    then [.[].addresses[]]|unique else error("Both publisher egress lists are required") end')
worker=$(az containerapp list --subscription 'POC Deployments' --resource-group Sankrav-dev-Messaging \
  --only-show-errors --query "[?name=='ca-messaging-worker-dev'].{name:name,addresses:properties.outboundIpAddresses}" -o json)
probe=$(az containerapp job list --subscription 'POC Deployments' --resource-group Sankrav-dev-Messaging \
  --only-show-errors --query "[?name=='caj-messaging-agent-check-dev'].{name:name,addresses:properties.outboundIpAddresses}" -o json)
TF_VAR_publisher_ips=$(jq -nce --argjson producers "$publishers" --argjson worker "$worker" --argjson probe "$probe" '
  ($worker + $probe) as $hosts |
  if ($hosts|length)>0 and ($hosts|all(.addresses|length>0))
  then ($producers + [$hosts[].addresses[]])|unique
  else error("Missing or unresolved Messaging Worker and probe egress. Refusing to drop addresses.") end')
export TF_VAR_admin_public_key TF_VAR_publisher_ips
tofu -chdir="$root" init -lockfile=readonly -input=false
tofu -chdir="$root" state list | grep -Fx 'azurerm_linux_virtual_machine.broker' >/dev/null ||
  { echo "Expected an existing broker in remote state." >&2; exit 1; }
tofu -chdir="$root" plan -input=false -detailed-exitcode
