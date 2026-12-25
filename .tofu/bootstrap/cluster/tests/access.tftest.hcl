mock_provider "azurerm" {
  mock_data "azurerm_resource_group" {
    defaults = { location = "centralindia" }
  }
  mock_data "azurerm_key_vault" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/test/providers/Microsoft.KeyVault/vaults/test"
    }
  }
  mock_data "azurerm_user_assigned_identity" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/test/providers/Microsoft.ManagedIdentity/userAssignedIdentities/app"
    }
  }
  mock_resource "azurerm_user_assigned_identity" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/test/providers/Microsoft.ManagedIdentity/userAssignedIdentities/new"
    }
  }
}

variables {
  subscription_id = "00000000-0000-0000-0000-000000000000"
  tenant_id       = "00000000-0000-0000-0000-000000000000"
}

run "each_identity_trusts_one_account" {
  assert {
    condition = { for name, trust in azurerm_federated_identity_credential.cluster : name => trust.subject } == {
      admin             = "system:serviceaccount:messaging:admin"
      broker-secrets    = "system:serviceaccount:broker:secret-sync"
      messaging-secrets = "system:serviceaccount:messaging:secret-sync"
      migrator          = "system:serviceaccount:messaging-ops:migrate"
      worker            = "system:serviceaccount:messaging:worker"
    }
    error_message = "Each identity must trust exactly its own account in the cluster."
  }
}

run "no_access_to_the_whole_vault" {
  assert {
    condition = alltrue([for role in merge(azurerm_role_assignment.secrets, azurerm_role_assignment.application_key) :
    can(regex("/(secrets|keys)/[a-z-]+$", role.scope))])
    error_message = "Every permission must name one secret or one key."
  }
  assert {
    condition     = length(azurerm_role_assignment.secrets) == 15
    error_message = "The cluster may read only the listed secrets."
  }
  assert {
    condition     = [for key in keys(azurerm_role_assignment.secrets) : key if startswith(key, "broker/")] == ["broker/rabbitmq-agent-key"]
    error_message = "RabbitMQ needs only the key of its agent."
  }
}
