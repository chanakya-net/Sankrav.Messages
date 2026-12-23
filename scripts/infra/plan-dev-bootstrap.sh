#!/bin/sh
# Produce an unsaved plan for exactly one new Dev bootstrap root.
set -eu
umask 077
case "${1-}:$#" in
  rabbitmq:1) subscription='Visual Studio Professional'; group='Sankrav-dev-RabbitMQ' ;;
  messaging:1) subscription='POC Deployments'; group='Sankrav-dev-Messaging' ;;
  *) echo "Usage: $0 rabbitmq|messaging" >&2; exit 2 ;;
esac
root=$(CDPATH='' cd "$(dirname "$0")/../.." && pwd)/.tofu/bootstrap/$1

# Resolve the session by name, then explicitly target its subscription and tenant.
# Never change the caller's CLI default or pass through flags from a deployment job.
unset TF_CLI_ARGS TF_CLI_ARGS_init TF_CLI_ARGS_plan TF_DATA_DIR TF_WORKSPACE
account=$(az account list --all --only-show-errors --output json |
  jq -er --arg name "$subscription" '
    [.[] | select(.name == $name)] |
    if length == 1 and .[0].state == "Enabled"
    then .[0] | [.id, .tenantId] | @tsv
    else error("Expected exactly one enabled subscription named " + $name) end')
read -r ARM_SUBSCRIPTION_ID ARM_TENANT_ID <<IDS
$account
IDS
export ARM_SUBSCRIPTION_ID
export TF_VAR_subscription_id="$ARM_SUBSCRIPTION_ID" TF_VAR_tenant_id="$ARM_TENANT_ID"

az rest --method get --subscription "$ARM_SUBSCRIPTION_ID" --only-show-errors --output json \
  --url "https://management.azure.com/subscriptions/$ARM_SUBSCRIPTION_ID?api-version=2022-12-01" |
  jq -e --arg name "$subscription" --arg sub "$ARM_SUBSCRIPTION_ID" --arg tenant "$ARM_TENANT_ID" '
    .displayName == $name and .subscriptionId == $sub and .tenantId == $tenant and .state == "Enabled"
  ' >/dev/null || { echo "Azure did not confirm the expected subscription and tenant." >&2; exit 1; }

# Azure CLI backend authentication accepts one account selector. The provider
# still verifies both IDs via the TF_VAR inputs above.
unset ARM_TENANT_ID
printf 'Planning %s bootstrap in %s\n' "$1" "$subscription"
tofu -chdir="$root" init -input=false -lockfile=readonly
tofu -chdir="$root" state pull | jq -e --arg id "/subscriptions/$ARM_SUBSCRIPTION_ID/resourceGroups/$group" '
  .resources | any(
    .module == "module.foundation" and .type == "azurerm_resource_group" and
    .name == "dev" and
    (.instances[0].attributes.id | ascii_downcase) == ($id | ascii_downcase)
  )' >/dev/null || { echo "Missing or mismatched remote bootstrap state. Check the backend before planning." >&2; exit 1; }
tofu -chdir="$root" plan -input=false
