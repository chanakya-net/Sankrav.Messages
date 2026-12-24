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

module "foundation" {
  source          = "../../modules/dev-foundation"
  subscription_id = var.subscription_id
  tenant_id       = var.tenant_id
  target          = "messaging"
}

output "state_storage" {
  value = module.foundation.state_storage
}
