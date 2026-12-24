mock_provider "azurerm" {
  mock_resource "azurerm_resource_group" {
    defaults = {
      id = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/dev"
    }
  }
  mock_resource "azurerm_user_assigned_identity" {
    defaults = {
      id           = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/dev/providers/Microsoft.ManagedIdentity/userAssignedIdentities/mock"
      principal_id = "00000000-0000-4000-8000-000000000012"
    }
  }
  mock_resource "azurerm_storage_container" {
    defaults = {
      id = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/dev/providers/Microsoft.Storage/storageAccounts/teststorage/blobServices/default/containers/workload"
    }
  }
  mock_resource "azurerm_role_definition" {
    defaults = {
      role_definition_resource_id = "/subscriptions/00000000-0000-4000-8000-000000000002/providers/Microsoft.Authorization/roleDefinitions/00000000-0000-4000-8000-000000000009"
    }
  }
  mock_resource "azurerm_storage_account" {
    defaults = {
      id = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/dev/providers/Microsoft.Storage/storageAccounts/teststorage"
    }
  }
  mock_data "azurerm_client_config" {
    defaults = {
      object_id       = "00000000-0000-4000-8000-000000000003"
      tenant_id       = "00000000-0000-4000-8000-000000000001"
      subscription_id = "00000000-0000-4000-8000-000000000002"
    }
  }
  mock_data "azurerm_subscription" {
    defaults = {
      display_name    = "Visual Studio Professional"
      state           = "Enabled"
      tenant_id       = "00000000-0000-4000-8000-000000000001"
      subscription_id = "00000000-0000-4000-8000-000000000002"
    }
  }
}

variables {
  target          = "rabbitmq"
  tenant_id       = "00000000-0000-4000-8000-000000000001"
  subscription_id = "00000000-0000-4000-8000-000000000002"
}

run "private_broker_state" {
  command = plan
  assert {
    condition = (
      azurerm_resource_group.dev.name == "Sankrav-dev-RabbitMQ" &&
      startswith(azurerm_storage_account.state.name, "stsankravrmqdev") &&
      !azurerm_storage_account.state.shared_access_key_enabled &&
      !azurerm_storage_account.state.allow_nested_items_to_be_public &&
      azurerm_storage_account.state.blob_properties[0].versioning_enabled &&
      toset(keys(azurerm_storage_container.state)) == toset(["bootstrap", "workload"]) &&
      alltrue([for c in azurerm_storage_container.state : c.container_access_type == "private"]) &&
      azurerm_role_assignment.operator.role_definition_name == "Storage Blob Data Contributor"
    )
    error_message = "Keep versioned state private, with separate bootstrap and workload containers."
  }
}

run "broker_environment_isolation" {
  command = plan
  assert {
    condition = (
      length(azurerm_federated_identity_credential.github) == 2 &&
      length(azurerm_role_assignment.infra_access) == 0 &&
      azurerm_federated_identity_credential.github["plan"].subject == "repo:chanakya-net@43135504/Sankrav.Messages@1290173233:environment:dev-rabbitmq-plan" &&
      azurerm_federated_identity_credential.github["deploy"].subject == "repo:chanakya-net@43135504/Sankrav.Messages@1290173233:environment:dev-rabbitmq" &&
      alltrue([for f in azurerm_federated_identity_credential.github : f.issuer == "https://token.actions.githubusercontent.com" && toset(f.audience) == toset(["api://AzureADTokenExchange"])])
    )
    error_message = "Broker identities must use exact, distinct protected environments."
  }
  assert {
    condition = (
      azurerm_role_assignment.workload_state["plan"].role_definition_name == "Storage Blob Data Reader" &&
      azurerm_role_assignment.workload_state["deploy"].role_definition_name == "Storage Blob Data Contributor" &&
      alltrue([for a in azurerm_role_assignment.workload_state : endswith(a.scope, "/containers/workload")]) &&
      alltrue([for a in azurerm_role_assignment.read_group : a.role_definition_name == "Reader" && a.scope == azurerm_resource_group.dev.id]) &&
      azurerm_role_assignment.workload.scope == azurerm_resource_group.dev.id &&
      alltrue([for a in one(azurerm_role_definition.workload.permissions).actions : can(regex("^Microsoft[.](Network|Compute)/[a-zA-Z/]+$", a))])
    )
    error_message = "Broker state and deployment access must stay scoped to the workload."
  }
}

run "reject_swapped_target" {
  command = plan
  variables { target = "messaging" }
  expect_failures = [azurerm_resource_group.dev]
}

run "reject_wrong_tenant" {
  command = plan
  variables { tenant_id = "00000000-0000-4000-8000-000000000004" }
  expect_failures = [azurerm_resource_group.dev]
}

run "reject_wrong_subscription" {
  command = plan
  variables { subscription_id = "00000000-0000-4000-8000-000000000005" }
  expect_failures = [azurerm_resource_group.dev]
}

run "reject_disabled_subscription" {
  command = plan
  override_data {
    target = data.azurerm_subscription.current
    values = {
      display_name    = "Visual Studio Professional"
      state           = "Disabled"
      tenant_id       = "00000000-0000-4000-8000-000000000001"
      subscription_id = "00000000-0000-4000-8000-000000000002"
    }
  }
  expect_failures = [azurerm_resource_group.dev]
}

run "independent_application_state" {
  command = plan
  variables { target = "messaging" }
  override_data {
    target = data.azurerm_subscription.current
    values = {
      display_name    = "POC Deployments"
      state           = "Enabled"
      tenant_id       = "00000000-0000-4000-8000-000000000001"
      subscription_id = "00000000-0000-4000-8000-000000000002"
    }
  }
  assert {
    condition     = azurerm_resource_group.dev.name == "Sankrav-dev-Messaging" && startswith(azurerm_storage_account.state.name, "stsankravmsgdev")
    error_message = "Application infrastructure must use its own group and backend."
  }
  assert {
    condition = (
      azurerm_federated_identity_credential.github["plan"].subject == "repo:chanakya-net@43135504/Sankrav.Messages@1290173233:environment:dev-messaging-plan" &&
      azurerm_federated_identity_credential.github["deploy"].subject == "repo:chanakya-net@43135504/Sankrav.Messages@1290173233:environment:dev-messaging" &&
      azurerm_federated_identity_credential.github["infra"].subject == "repo:chanakya-net@43135504/Sankrav.Messages@1290173233:environment:dev-messaging-infra"
    )
    error_message = "Messages plans, infrastructure changes and releases need separate protected environments."
  }
  assert {
    condition = alltrue([
      for a in one(azurerm_role_definition.workload.permissions).actions :
      startswith(a, "Microsoft.App/") || a == "Microsoft.ManagedIdentity/userAssignedIdentities/assign/action"
      ]) && length([
      for a in one(azurerm_role_definition.workload.permissions).actions : a
      if endswith(a, "/delete") || a == "Microsoft.App/managedEnvironments/write"
    ]) == 0
    error_message = "A release may update apps and jobs but never delete them or change the environment."
  }
  assert {
    condition = (
      length([for a in one(azurerm_role_definition.infra[0].permissions).actions : a if can(regex("Authorization|KeyVault", a))]) == 0 &&
      azurerm_role_assignment.infra_access[0].role_definition_name == "Role Based Access Control Administrator" &&
      azurerm_role_assignment.infra_access[0].condition_version == "2.0" &&
      strcontains(azurerm_role_assignment.infra_access[0].condition, "GuidEquals {4633458b-17de-408a-b874-0445c86b69e6, e147488a-f6f5-4113-8e2d-b22465e65bf6}") &&
      strcontains(azurerm_role_assignment.infra_access[0].condition, "PrincipalId] ForAnyOfAllValues:GuidNotEquals {")
    )
    error_message = "Infrastructure changes may grant only the two vault roles, and never to the pipeline itself."
  }
}
