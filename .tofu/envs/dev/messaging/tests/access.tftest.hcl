mock_provider "azurerm" {
  mock_data "azurerm_subscription" {
    defaults = {
      display_name    = "POC Deployments"
      state           = "Enabled"
      tenant_id       = "00000000-0000-4000-8000-000000000001"
      subscription_id = "00000000-0000-4000-8000-000000000002"
    }
  }
  mock_data "azurerm_resource_group" {
    defaults = {
      id       = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/Sankrav-dev-Messaging"
      location = "centralindia"
    }
  }
  mock_resource "azurerm_user_assigned_identity" {
    defaults = {
      id           = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/Sankrav-dev-Messaging/providers/Microsoft.ManagedIdentity/userAssignedIdentities/mock"
      principal_id = "00000000-0000-4000-8000-000000000012"
      client_id    = "00000000-0000-4000-8000-000000000013"
    }
  }
  mock_resource "azurerm_key_vault" {
    defaults = {
      id        = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/Sankrav-dev-Messaging/providers/Microsoft.KeyVault/vaults/mock"
      vault_uri = "https://mock.vault.azure.net/"
    }
  }
}

mock_provider "azapi" {
  mock_resource "azapi_resource" {
    defaults = {
      id = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/Sankrav-dev-Messaging/providers/Microsoft.Storage/storageAccounts/mock"
    }
  }
}

variables {
  tenant_id       = "00000000-0000-4000-8000-000000000001"
  subscription_id = "00000000-0000-4000-8000-000000000002"
}

run "each_app_reads_only_its_own_secrets" {
  command = plan
  assert {
    condition = (
      toset(concat(
        keys(azurerm_role_assignment.broker_secrets), keys(azurerm_role_assignment.meta_worker), ["sender-digest"]
        )) == toset([
        "meta-access-token", "meta-phone-id", "meta-waba-id", "rabbitmq-agent-key", "rabbitmq-agent-uri", "rabbitmq-connection-string",
        "sender-digest",
      ]) &&
      toset(concat(keys(azurerm_role_assignment.admin_secrets), keys(azurerm_role_assignment.meta_admin))) == toset([
        "local-tls-cert", "local-tls-key", "meta-access-token", "meta-app-id", "meta-phone-id", "meta-waba-id", "meta-webhook-secret",
        "meta-webhook-verify", "sender-digest", "workload-cert", "workload-key",
      ])
    )
    error_message = "Worker and Admin may read only the secrets that they use."
  }
  assert {
    condition = alltrue([
      for role in concat(
        values(azurerm_role_assignment.broker_secrets), values(azurerm_role_assignment.meta_worker), [azurerm_role_assignment.worker_digest],
        values(azurerm_role_assignment.admin_secrets), values(azurerm_role_assignment.meta_admin)
      ) : role.role_definition_name == "Key Vault Secrets User" && can(regex("/vaults/mock/secrets/[a-z-]+$", role.scope))
    ])
    error_message = "Every permission must name one secret."
  }
}

run "the_vault_and_the_login_keys_stay_private" {
  command = plan
  assert {
    condition = (
      azurerm_key_vault.messaging.rbac_authorization_enabled &&
      azurerm_key_vault.messaging.purge_protection_enabled &&
      !azapi_resource.rings.body.properties.allowBlobPublicAccess &&
      !azapi_resource.rings.body.properties.allowSharedKeyAccess &&
      toset([for share in azurerm_storage_share.rings : share.name]) == toset(["admin-keys", "worker-keys"])
    )
    error_message = "Keep the vault protected and the login keys private."
  }
}

run "another_subscription_is_refused" {
  command = plan
  variables { subscription_id = "00000000-0000-4000-8000-000000000005" }
  expect_failures = [azurerm_key_vault.messaging]
}
