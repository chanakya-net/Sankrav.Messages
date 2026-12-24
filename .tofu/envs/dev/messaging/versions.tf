terraform {
  required_version = ">= 1.9.0"

  required_providers {
    azapi = { source = "Azure/azapi", version = "~> 2.13" }
    azurerm = {
      source  = "hashicorp/azurerm"
      version = "~> 4.0"
    }
  }
}

provider "azapi" {
  subscription_id = var.subscription_id
  tenant_id       = var.tenant_id
}
