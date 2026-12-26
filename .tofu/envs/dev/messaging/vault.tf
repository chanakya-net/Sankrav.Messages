# What Messages keeps in Azure: its vault, the identities of its apps, and what each may read. The apps run on the k3s cluster, see
# deploy/k3s. .tofu/bootstrap/cluster lets them use these identities there. The owner plans and applies this root by hand.
resource "azurerm_user_assigned_identity" "worker" {
  name                = "id-messaging-worker-dev"
  resource_group_name = local.group
  location            = local.region
  tags                = local.tags
}

resource "azurerm_user_assigned_identity" "database" {
  for_each            = toset(["admin", "migrator"])
  name                = "id-messaging-${each.key}-dev"
  resource_group_name = local.group
  location            = local.region
  tags                = local.tags
}

resource "azurerm_key_vault" "messaging" {
  name                       = "kv-sankrav-msg-dev"
  location                   = local.region
  resource_group_name        = local.group
  tenant_id                  = var.tenant_id
  sku_name                   = "standard"
  rbac_authorization_enabled = true
  soft_delete_retention_days = 30
  purge_protection_enabled   = true
  tags                       = local.tags

  lifecycle {
    prevent_destroy = true
    precondition {
      condition = (
        data.azurerm_subscription.selected.display_name == "POC Deployments" &&
        data.azurerm_subscription.selected.tenant_id == var.tenant_id &&
        data.azurerm_subscription.selected.subscription_id == var.subscription_id &&
        data.azurerm_subscription.selected.state == "Enabled" &&
        data.azurerm_resource_group.messaging.location == local.region
      )
      error_message = "Messages belongs only in POC Deployments."
    }
  }
}

# Secret values are transferred separately and never enter deployment state.
resource "azurerm_role_assignment" "broker_secrets" {
  for_each = toset(["rabbitmq-connection-string", "rabbitmq-agent-uri", "rabbitmq-agent-key"])

  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.worker.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "worker_digest" {
  scope                            = "${azurerm_key_vault.messaging.id}/secrets/sender-digest"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.worker.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "meta_worker" {
  for_each = toset(["meta-access-token", "meta-phone-id", "meta-waba-id"])

  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.worker.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "admin_secrets" {
  for_each = toset(["local-tls-cert", "local-tls-key", "sender-digest", "workload-cert", "workload-key"])

  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.database["admin"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "meta_admin" {
  for_each = toset([
    "meta-access-token", "meta-app-id", "meta-phone-id", "meta-waba-id", "meta-webhook-secret", "meta-webhook-verify",
  ])

  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.database["admin"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
