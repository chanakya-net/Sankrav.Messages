# Match Garage's identity-authenticated SMB mounts. The storage account
# has no public blob access and its account keys cannot be used to log in.
resource "azapi_resource" "rings" {
  type      = "Microsoft.Storage/storageAccounts@2025-08-01"
  name      = "stsankravmsgkeysdev"
  parent_id = data.azurerm_resource_group.messaging.id
  location  = local.region
  tags      = local.tags
  body = {
    sku  = { name = "Standard_LRS" }
    kind = "StorageV2"
    properties = {
      supportsHttpsTrafficOnly = true
      allowBlobPublicAccess    = false
      allowSharedKeyAccess     = false
      minimumTlsVersion        = "TLS1_2"
      azureFilesIdentityBasedAuthentication = {
        directoryServiceOptions = "None"
        smbOAuthSettings        = { isSmbOAuthEnabled = true }
      }
    }
  }
  depends_on = [azurerm_container_app_environment.messaging]
  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_storage_share" "rings" {
  for_each           = toset(["admin", "worker"])
  name               = "${each.key}-keys"
  storage_account_id = azapi_resource.rings.id
  enabled_protocol   = "SMB"
  quota              = 1
  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_role_assignment" "environment_rings" {
  scope                = azapi_resource.rings.id
  role_definition_name = "Storage File Data SMB MI Admin"
  principal_id         = azurerm_container_app_environment.messaging.identity[0].principal_id
  principal_type       = "ServicePrincipal"
}

resource "azapi_resource" "mount" {
  for_each                  = toset(["admin", "worker"])
  locks                     = [azurerm_container_app_environment.messaging.id]
  type                      = "Microsoft.App/managedEnvironments/storages@2026-03-02-preview"
  name                      = azurerm_storage_share.rings[each.key].name
  parent_id                 = azurerm_container_app_environment.messaging.id
  schema_validation_enabled = false
  body = {
    properties = {
      azureFile = {
        accountName = azapi_resource.rings.name
        shareName   = azurerm_storage_share.rings[each.key].name
        accessMode  = "ReadWrite"
        identity    = "system"
      }
    }
  }
  depends_on = [azurerm_role_assignment.environment_rings]
}

locals {
  admin_secrets = toset(["sender-digest", "workload-cert", "workload-key", "local-tls-cert", "local-tls-key"])
  wrapper_key   = "https://kv-sankrav-msg-dev.vault.azure.net/keys/application-keys/1705f870ef0847c4927f960664cc15d2"
}
resource "azurerm_role_assignment" "admin_secrets" {
  for_each                         = local.admin_secrets
  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.database["admin"].principal_id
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
