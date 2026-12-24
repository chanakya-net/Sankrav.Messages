locals {
  # From the repository OIDC customization endpoint. GitHub uses immutable IDs
  # for this repository. A rename or transfer must trigger a fresh review.
  github_subject = "repo:chanakya-net@43135504/Sankrav.Messages@1290173233"
  environments = {
    plan   = "dev-${var.target}-plan"
    deploy = "dev-${var.target}"
  }
  network_writes = [
    "Microsoft.Network/virtualNetworks/write",
    "Microsoft.Network/virtualNetworks/subnets/write",
    "Microsoft.Network/virtualNetworks/subnets/join/action",
    "Microsoft.Network/networkSecurityGroups/write",
    "Microsoft.Network/networkSecurityGroups/join/action",
    "Microsoft.Network/networkSecurityGroups/securityRules/write",
  ]
  workload_writes = {
    rabbitmq = [
      "Microsoft.Network/networkInterfaces/write",
      "Microsoft.Network/networkInterfaces/join/action",
      "Microsoft.Network/publicIPAddresses/write",
      "Microsoft.Network/publicIPAddresses/join/action",
      "Microsoft.Compute/disks/write",
      "Microsoft.Compute/virtualMachines/write",
    ]
    messaging = [
      "Microsoft.App/managedEnvironments/write",
      "Microsoft.App/managedEnvironments/join/action",
      "Microsoft.App/containerApps/write",
      "Microsoft.App/jobs/write",
      "Microsoft.App/jobs/start/action",
    ]
  }
}

resource "azurerm_user_assigned_identity" "github" {
  for_each            = local.environments
  name                = "id-${var.target}-${each.key}-dev"
  location            = azurerm_resource_group.dev.location
  resource_group_name = azurerm_resource_group.dev.name
  tags                = merge(local.tags, { purpose = each.key })
}

resource "azurerm_federated_identity_credential" "github" {
  for_each                  = local.environments
  name                      = "github-${each.value}"
  user_assigned_identity_id = azurerm_user_assigned_identity.github[each.key].id
  issuer                    = "https://token.actions.githubusercontent.com"
  audience                  = ["api://AzureADTokenExchange"]
  subject                   = "${local.github_subject}:environment:${each.value}"
}

resource "azurerm_role_assignment" "read_group" {
  for_each                         = local.environments
  scope                            = azurerm_resource_group.dev.id
  role_definition_name             = "Reader"
  principal_id                     = azurerm_user_assigned_identity.github[each.key].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# Preview uses a read-only snapshot with no lease. Apply acquires a lease and
# recomputes the plan. Neither identity may access the bootstrap container.
resource "azurerm_role_assignment" "workload_state" {
  for_each                         = local.environments
  scope                            = azurerm_storage_container.state["workload"].id
  role_definition_name             = each.key == "plan" ? "Storage Blob Data Reader" : "Storage Blob Data Contributor"
  principal_id                     = azurerm_user_assigned_identity.github[each.key].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# Bootstrap operators retain IAM, identity, secrets and peering administration.
resource "azurerm_role_definition" "workload" {
  name              = "Sankrav Dev ${var.target} workload updates"
  scope             = azurerm_resource_group.dev.id
  assignable_scopes = [azurerm_resource_group.dev.id]
  description       = "Create or update the ${var.target} Dev workload and its local network."
  permissions {
    actions = concat(local.network_writes, local.workload_writes[var.target])
  }
}

resource "azurerm_role_assignment" "workload" {
  scope                            = azurerm_resource_group.dev.id
  role_definition_id               = azurerm_role_definition.workload.role_definition_resource_id
  principal_id                     = azurerm_user_assigned_identity.github["deploy"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
