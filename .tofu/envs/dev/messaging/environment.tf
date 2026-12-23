# Default Azure networking keeps dedicated load balancers and public IPs
# out of the Messages environment. Only outbound AMQPS reaches the broker.
resource "azurerm_container_app_environment" "messaging" {
  name                = "cae-sankrav-messaging-dev"
  resource_group_name = local.group
  location            = local.region
  tags                = local.tags

  identity {
    type = "SystemAssigned"
  }

  workload_profile {
    name                  = "Consumption"
    workload_profile_type = "Consumption"
  }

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
      error_message = "The Messages environment belongs only in POC Deployments."
    }
  }
}

resource "azurerm_user_assigned_identity" "worker" {
  name                = "id-messaging-worker-dev"
  resource_group_name = local.group
  location            = local.region
  tags                = local.tags
  depends_on          = [azurerm_container_app_environment.messaging]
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
  depends_on                 = [azurerm_container_app_environment.messaging]
  lifecycle {
    prevent_destroy = true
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
