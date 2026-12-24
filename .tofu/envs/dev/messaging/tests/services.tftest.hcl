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
  mock_resource "azurerm_container_app_environment" {
    defaults = {
      id = "/subscriptions/00000000-0000-4000-8000-000000000002/resourceGroups/Sankrav-dev-Messaging/providers/Microsoft.App/managedEnvironments/mock"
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

override_data {
  target = data.azapi_resource_list.apps
  values = {
    output = { domains = [{ name = "messages.sankrav.com", bindingType = "SniEnabled", certificateId = "cert" }] }
  }
}

variables {
  tenant_id       = "00000000-0000-4000-8000-000000000001"
  subscription_id = "00000000-0000-4000-8000-000000000002"
  services_file   = "tests/services.sample.json"
  images          = { admin = "admin-1", migrate = "migrate-1", webhooks = "webhooks-1", worker = "worker-1" }
}

run "new_app_waits_for_its_release" {
  command = plan
  assert {
    condition = (
      toset(keys(azurerm_container_app.service)) == toset(["plain", "reports"]) &&
      azurerm_container_app.service["reports"].name == "ca-messaging-reports-dev" &&
      startswith(azurerm_container_app.service["reports"].template[0].container[0].image, "mcr.microsoft.com/k8se/quickstart@sha256:") &&
      azurerm_container_app.service["reports"].template[0].min_replicas == 0 &&
      length(azurerm_container_app.service["reports"].secret) == 0 &&
      !azurerm_container_app.service["reports"].ingress[0].external_enabled &&
      length(azurerm_container_app.service["plain"].ingress) == 0
    )
    error_message = "A new app must start as a private placeholder without secrets."
  }
  assert {
    condition = (
      keys(azurerm_role_assignment.service_secrets) == ["reports/reports-key"] &&
      azurerm_role_assignment.service_secrets["reports/reports-key"].role_definition_name == "Key Vault Secrets User" &&
      terraform_data.service["reports"].input.database_role == "messaging_reports" &&
      keys(terraform_data.service_secret) == ["reports/reports-key"]
    )
    error_message = "A new app may read only the secrets it lists."
  }
}

run "release_starts_the_app" {
  command = plan
  variables {
    images = { admin = "admin-2", migrate = "migrate-2", webhooks = "webhooks-2", worker = "worker-2", plain = "plain-2", reports = "reports-2" }
  }
  assert {
    condition = (
      azurerm_container_app.service["reports"].template[0].container[0].image == "reports-2" &&
      azurerm_container_app.service["reports"].template[0].min_replicas == 1 &&
      azurerm_container_app.service["reports"].template[0].container[0].readiness_probe[0].path == "/health/ready" &&
      contains([for e in azurerm_container_app.service["reports"].template[0].container[0].env : e.value], "messaging_reports") &&
      one([for e in azurerm_container_app.service["reports"].template[0].container[0].env : e.secret_name if e.name == "REPORTS_KEY"]) == "reports-key" &&
      azurerm_container_app.worker.template[0].container[0].image == "worker-2" &&
      azurerm_container_app_job.migrate.template[0].container[0].image == "migrate-2" &&
      [for c in azapi_resource.admin.body.properties.template.containers : c.image if c.name != "router"] == ["admin-2", "webhooks-2"]
    )
    error_message = "A release must run the new images with the listed settings."
  }
}

run "consents_do_not_expire_by_age" {
  command = plan
  assert {
    condition = alltrue([
      for env in [
        azurerm_container_app.worker.template[0].container[0].env,
        one([for c in azapi_resource.admin.body.properties.template.containers : c.env if c.name == "admin"])
      ] : one([for e in env : e.value if e.name == "Utility__Rules__ConsentUntilEndDate"]) == "true"
    ])
    error_message = "A consent must last until the end date sent by the product."
  }
}

run "manual_domains_survive_an_update" {
  command = plan
  assert {
    condition = (
      length(azapi_resource.admin.body.properties.configuration.ingress.customDomains) == 1 &&
      azapi_resource.admin.body.properties.configuration.ingress.customDomains[0].certificateId == "cert"
    )
    error_message = "Hand the bound domains back, or Azure drops them."
  }
}
