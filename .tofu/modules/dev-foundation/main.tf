terraform {
  required_providers {
    azurerm = {
      source  = "hashicorp/azurerm"
      version = ">= 4.81.0"
    }
  }
}

variable "target" {
  type = string
  validation {
    condition     = contains(["messaging", "rabbitmq"], var.target)
    error_message = "Choose a Dev bootstrap target."
  }
}

variable "subscription_id" {
  type = string
}

variable "tenant_id" {
  type = string
}

locals {
  targets = {
    rabbitmq  = { subscription = "Visual Studio Professional", group = "Sankrav-dev-RabbitMQ", prefix = "stsankravrmqdev" }
    messaging = { subscription = "POC Deployments", group = "Sankrav-dev-Messaging", prefix = "stsankravmsgdev" }
  }
  target = local.targets[var.target]
  tags   = { product = var.target, environment = "dev", managed_by = "opentofu" }
}

data "azurerm_subscription" "current" {}
data "azurerm_client_config" "current" {}

resource "azurerm_resource_group" "dev" {
  name     = local.target.group
  location = "centralindia"
  tags     = local.tags

  lifecycle {
    prevent_destroy = true

    precondition {
      condition = (
        data.azurerm_subscription.current.display_name == local.target.subscription &&
        data.azurerm_subscription.current.state == "Enabled" &&
        lower(data.azurerm_subscription.current.subscription_id) == lower(var.subscription_id) &&
        lower(data.azurerm_client_config.current.subscription_id) == lower(var.subscription_id) &&
        lower(data.azurerm_subscription.current.tenant_id) == lower(var.tenant_id) &&
        lower(data.azurerm_client_config.current.tenant_id) == lower(var.tenant_id)
      )
      error_message = "The active subscription, tenant or status does not match the selected Dev target."
    }
  }
}

resource "azurerm_storage_account" "state" {
  name                            = "${local.target.prefix}${substr(sha256(lower(var.subscription_id)), 0, 8)}"
  resource_group_name             = azurerm_resource_group.dev.name
  location                        = azurerm_resource_group.dev.location
  account_tier                    = "Standard"
  account_replication_type        = "LRS"
  shared_access_key_enabled       = false
  allow_nested_items_to_be_public = false
  https_traffic_only_enabled      = true
  min_tls_version                 = "TLS1_2"
  default_to_oauth_authentication = true
  tags                            = local.tags

  blob_properties {
    versioning_enabled = true
    delete_retention_policy {
      days = 14
    }
    container_delete_retention_policy {
      days = 14
    }
  }

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_storage_container" "state" {
  for_each              = toset(["bootstrap", "workload"])
  name                  = each.key
  storage_account_id    = azurerm_storage_account.state.id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

# Only the bootstrap operator migrates the local state. Workload identities
# will be restricted to the workload container in the federation step.
resource "azurerm_role_assignment" "operator" {
  scope                = azurerm_storage_account.state.id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = data.azurerm_client_config.current.object_id

  # A different signed-in operator must not silently replace the original grant.
  lifecycle {
    prevent_destroy = true
  }
}

output "state_storage" {
  value = {
    resource_group  = azurerm_resource_group.dev.name
    storage_account = azurerm_storage_account.state.name
    containers      = keys(azurerm_storage_container.state)
  }
}
