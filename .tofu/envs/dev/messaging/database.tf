resource "azurerm_user_assigned_identity" "database" {
  for_each            = toset(["admin", "migrator"])
  name                = "id-messaging-${each.key}-dev"
  resource_group_name = local.group
  location            = local.region
  tags                = local.tags
  depends_on          = [azurerm_container_app_environment.messaging]
}

locals {
  database = {
    Database__Host         = "psql-sankrav-common-dev.postgres.database.azure.com"
    Database__Port         = "5432"
    Database__Database     = "sankrav_messaging"
    Database__UseEntraAuth = "true"
    Database__MaxPoolSize  = "6"
  }
}

resource "azurerm_container_app_job" "migrate" {
  name                         = "caj-messaging-migrate-dev"
  location                     = local.region
  resource_group_name          = local.group
  container_app_environment_id = azurerm_container_app_environment.messaging.id
  workload_profile_name        = "Consumption"
  replica_timeout_in_seconds   = 600
  replica_retry_limit          = 0
  tags                         = local.tags

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.database["migrator"].id]
  }
  manual_trigger_config {
    parallelism              = 1
    replica_completion_count = 1
  }
  template {
    container {
      name   = "migrate"
      image  = local.images["migrate"]
      cpu    = 0.5
      memory = "1Gi"
      dynamic "env" {
        for_each = merge(local.database, {
          Database__Username                = "messaging_migrator"
          Database__MaxPoolSize             = "2"
          Database__ManagedIdentityClientId = azurerm_user_assigned_identity.database["migrator"].client_id
          AZURE_CLIENT_ID                   = azurerm_user_assigned_identity.database["migrator"].client_id
        })
        content {
          name  = env.key
          value = env.value
        }
      }
    }
  }
}
