# Copies of the login keys of Admin and Worker. The ones in use are on the cluster, see deploy/k3s/README.md. A key that is missing there
# one day can only come from here. The account has no public access, and its own keys cannot be used to log in.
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
