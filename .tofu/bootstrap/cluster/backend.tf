terraform {
  backend "azurerm" {
    subscription_id      = var.subscription_id
    storage_account_name = "stsankravmsgdev${substr(sha256(lower(var.subscription_id)), 0, 8)}"
    container_name       = "bootstrap"
    key                  = "cluster.tfstate"
    use_azuread_auth     = true
  }
}
