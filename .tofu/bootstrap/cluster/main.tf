# Lets the apps of Messages on the k3s cluster use their existing Azure identities. The owner applies this, because whoever may change
# these rules can act as any app. The pipelines have no right to it.
locals {
  group = "Sankrav-dev-Messaging"

  # Identity => service account, as NAMESPACE:NAME.
  accounts = {
    admin    = "messaging:admin"
    migrator = "messaging-ops:migrate"
    worker   = "messaging:worker"
  }
  trust = merge(
    { for app, account in local.accounts : app => {
      identity_id = data.azurerm_user_assigned_identity.app[app].id
      account     = account
    } },
    { for namespace in keys(local.secrets) : "${namespace}-secrets" => {
      identity_id = azurerm_user_assigned_identity.secrets[namespace].id
      account     = "${namespace}:secret-sync"
    } },
  )

  # Namespace => what External Secrets copies into it. RabbitMQ has a namespace and an approval of its own. The key that protects the
  # products' credentials never leaves the vault.
  secrets = {
    broker = ["rabbitmq-agent-key"]
    messaging = [
      "local-tls-cert", "local-tls-key", "meta-access-token", "meta-app-id", "meta-phone-id", "meta-waba-id", "meta-webhook-secret",
      "meta-webhook-verify", "rabbitmq-agent-key", "rabbitmq-agent-uri", "rabbitmq-connection-string", "sender-digest", "workload-cert",
      "workload-key",
    ]
  }
  permissions = merge([for namespace, names in local.secrets : {
    for name in names : "${namespace}/${name}" => { namespace = namespace, name = name }
  }]...)
}

provider "azurerm" {
  subscription_id                 = var.subscription_id
  tenant_id                       = var.tenant_id
  resource_provider_registrations = "none"
  storage_use_azuread             = true
  features {}
}

data "azurerm_resource_group" "messaging" {
  name = local.group
}

data "azurerm_key_vault" "messaging" {
  name                = "kv-sankrav-msg-dev"
  resource_group_name = local.group
}

data "azurerm_user_assigned_identity" "app" {
  for_each = local.accounts

  name                = "id-messaging-${each.key}-dev"
  resource_group_name = local.group
}

resource "azurerm_user_assigned_identity" "secrets" {
  for_each = local.secrets

  name                = "id-${each.key}-cluster-secrets-dev"
  resource_group_name = local.group
  location            = data.azurerm_resource_group.messaging.location
}

resource "azurerm_role_assignment" "secrets" {
  for_each = local.permissions

  scope                = "${data.azurerm_key_vault.messaging.id}/secrets/${each.value.name}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.secrets[each.value.namespace].principal_id
  principal_type       = "ServicePrincipal"
}

# On Container Apps the apps open the products' credentials with a second identity, which exists only there.
resource "azurerm_role_assignment" "application_key" {
  for_each = toset(["admin", "worker"])

  scope                = "${data.azurerm_key_vault.messaging.id}/keys/application-keys"
  role_definition_name = "Key Vault Crypto Service Encryption User"
  principal_id         = data.azurerm_user_assigned_identity.app[each.value].principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_federated_identity_credential" "cluster" {
  for_each = local.trust

  name                      = "k3s"
  user_assigned_identity_id = each.value.identity_id
  audience                  = ["api://AzureADTokenExchange"]
  issuer                    = "https://stsankravoidcdev.blob.core.windows.net/k3s"
  subject                   = "system:serviceaccount:${each.value.account}"
}

output "client_ids" {
  description = "For cluster/products/broker.yaml and messaging.yaml in Sankrav.Identity."
  value       = { for namespace, identity in azurerm_user_assigned_identity.secrets : namespace => identity.client_id }
}
