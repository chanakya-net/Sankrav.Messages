locals {
  project      = "messagebridge"
  location     = "centralindia"
  region_token = "cin"
  environments = toset(["bootstrap", "shared", "dev", "prod"])

  storage_account_name = "${local.project}tfstate${var.bootstrap_serial}"
  resource_group_names = {
    for environment in local.environments :
    environment => "rg-${local.project}-${environment}-${local.location}-${var.bootstrap_serial}"
  }

  mandatory_tags = {
    project    = local.project
    location   = local.location
    repository = var.repository
    managed_by = "opentofu-bootstrap"
  }

  # Only deployment environments may authenticate to the state backend.
  workflow_environments = toset(["shared", "dev", "prod"])

  subscription_scope = "/subscriptions/${var.subscription_id}"
  custom_role_definition_ids = {
    shared      = "760e27aa-7413-4f13-8e34-44059cf44b8c"
    environment = "5fa366da-fb95-4f6e-b57c-0cbb6a9d13ef"
  }
  custom_role_ids = {
    for purpose, role_id in local.custom_role_definition_ids :
    purpose => "${local.subscription_scope}/providers/Microsoft.Authorization/roleDefinitions/${role_id}"
  }
  builtin_role_ids = {
    blob_contributor = "${local.subscription_scope}/providers/Microsoft.Authorization/roleDefinitions/ba92f5b4-2d11-453d-a403-e96b0029c9fe"
  }
  control_scopes = {
    for environment in local.workflow_environments :
    environment => "${local.subscription_scope}/resourceGroups/${local.resource_group_names[environment]}"
  }
  state_scopes = {
    for environment in local.workflow_environments :
    environment => "${azurerm_storage_account.state.id}/blobServices/default/containers/${environment}"
  }
  apply_control_assignments = {
    for environment in local.workflow_environments : "${environment}-control" => {
      principal_key      = environment
      scope              = local.control_scopes[environment]
      role_definition_id = environment == "shared" ? local.custom_role_ids.shared : local.custom_role_ids.environment
    }
  }
  apply_state_assignments = {
    for environment in local.workflow_environments : "${environment}-state" => {
      principal_key      = environment
      scope              = local.state_scopes[environment]
      role_definition_id = local.builtin_role_ids.blob_contributor
    }
  }
  role_assignments = merge(
    local.apply_control_assignments,
    local.apply_state_assignments
  )

  state_backends = {
    for environment in local.environments : environment => {
      resource_group_name  = local.resource_group_names.bootstrap
      storage_account_name = local.storage_account_name
      container_name       = environment
      key                  = "${local.project}/${environment}.tfstate"
      use_azuread_auth     = true
    }
  }
}
