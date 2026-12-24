variable "subscription_id" {
  type = string
}

variable "tenant_id" {
  type = string
}

provider "azurerm" {
  subscription_id                 = var.subscription_id
  tenant_id                       = var.tenant_id
  resource_provider_registrations = "none"
  storage_use_azuread             = true
  features {}
}

data "azurerm_subscription" "selected" {}
data "azurerm_resource_group" "messaging" {
  name = "Sankrav-dev-Messaging"
}

locals {
  group  = data.azurerm_resource_group.messaging.name
  region = "centralindia"
  tags   = { product = "messaging", environment = "dev", managed_by = "opentofu" }
}
