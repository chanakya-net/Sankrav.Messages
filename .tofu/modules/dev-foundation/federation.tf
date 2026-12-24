locals {
  # From the repository OIDC customization endpoint. GitHub uses immutable IDs
  # for this repository. A rename or transfer must trigger a fresh review.
  github_subject = "repo:chanakya-net@43135504/Sankrav.Messages@1290173233"
  environments = merge(
    {
      plan   = "dev-${var.target}-plan"
      deploy = "dev-${var.target}"
    },
    # Messages separates infrastructure changes from application releases.
    var.target == "messaging" ? { infra = "dev-messaging-infra" } : {}
  )
  network_writes = [
    "Microsoft.Network/virtualNetworks/write",
    "Microsoft.Network/virtualNetworks/subnets/write",
    "Microsoft.Network/virtualNetworks/subnets/join/action",
    "Microsoft.Network/networkSecurityGroups/write",
    "Microsoft.Network/networkSecurityGroups/join/action",
    "Microsoft.Network/networkSecurityGroups/securityRules/write",
  ]
  # The deploy identity of each target. For Messages it only releases images.
  workload_writes = {
    rabbitmq = concat(local.network_writes, [
      "Microsoft.Network/networkInterfaces/write",
      "Microsoft.Network/networkInterfaces/join/action",
      "Microsoft.Network/publicIPAddresses/write",
      "Microsoft.Network/publicIPAddresses/join/action",
      "Microsoft.Compute/disks/write",
      "Microsoft.Compute/virtualMachines/write",
    ])
    messaging = concat(local.app_updates, ["Microsoft.App/jobs/start/action"])
  }
  # The provider reads an app's secret list whenever it updates that app.
  app_updates = [
    "Microsoft.App/managedEnvironments/join/action",
    "Microsoft.App/containerApps/write",
    "Microsoft.App/containerApps/listSecrets/action",
    "Microsoft.App/jobs/write",
    "Microsoft.App/jobs/listSecrets/action",
    "Microsoft.ManagedIdentity/userAssignedIdentities/assign/action",
  ]
  infra_writes = concat(local.app_updates, [
    "Microsoft.App/managedEnvironments/write",
    "Microsoft.App/managedEnvironments/storages/write",
    "Microsoft.App/containerApps/delete",
    "Microsoft.App/jobs/delete",
    "Microsoft.ManagedIdentity/userAssignedIdentities/write",
    "Microsoft.ManagedIdentity/userAssignedIdentities/delete",
    "Microsoft.Storage/storageAccounts/fileServices/shares/write",
  ])
  # Built-in roles the infrastructure identity may hand to an application.
  grantable_roles = join(", ", [
    "4633458b-17de-408a-b874-0445c86b69e6", # Key Vault Secrets User
    "e147488a-f6f5-4113-8e2d-b22465e65bf6", # Key Vault Crypto Service Encryption User
  ])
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

# Bootstrap operators retain vault settings, secret values, peering and these
# pipeline permissions.
resource "azurerm_role_definition" "workload" {
  name              = "Sankrav Dev ${var.target} workload updates"
  scope             = azurerm_resource_group.dev.id
  assignable_scopes = [azurerm_resource_group.dev.id]
  description       = "Create or update the ${var.target} Dev workload and its local network."
  permissions {
    actions = local.workload_writes[var.target]
  }
}

resource "azurerm_role_assignment" "workload" {
  scope                            = azurerm_resource_group.dev.id
  role_definition_id               = azurerm_role_definition.workload.role_definition_resource_id
  principal_id                     = azurerm_user_assigned_identity.github["deploy"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_definition" "infra" {
  count             = var.target == "messaging" ? 1 : 0
  name              = "Sankrav Dev messaging infrastructure"
  scope             = azurerm_resource_group.dev.id
  assignable_scopes = [azurerm_resource_group.dev.id]
  description       = "Create, update and retire Messages container apps, jobs and their identities."
  permissions {
    actions = local.infra_writes
  }
}

resource "azurerm_role_assignment" "infra" {
  count                            = var.target == "messaging" ? 1 : 0
  scope                            = azurerm_resource_group.dev.id
  role_definition_id               = azurerm_role_definition.infra[0].role_definition_resource_id
  principal_id                     = azurerm_user_assigned_identity.github["infra"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# A new app needs access to its vault secrets. The condition limits grants to
# the two roles above and blocks direct grants to the pipeline identities. An
# app with vault access can still read its secrets, so review each change.
resource "azurerm_role_assignment" "infra_access" {
  count                            = var.target == "messaging" ? 1 : 0
  scope                            = azurerm_resource_group.dev.id
  role_definition_name             = "Role Based Access Control Administrator"
  principal_id                     = azurerm_user_assigned_identity.github["infra"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
  condition_version                = "2.0"
  condition                        = <<-EOT
    (
      (!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'}))
      OR
      (
        @Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${local.grantable_roles}}
        AND
        @Request[Microsoft.Authorization/roleAssignments:PrincipalType] ForAnyOfAnyValues:StringEqualsIgnoreCase {'ServicePrincipal'}
        AND
        @Request[Microsoft.Authorization/roleAssignments:PrincipalId] ForAnyOfAllValues:GuidNotEquals {${join(", ", [for key in keys(local.environments) : azurerm_user_assigned_identity.github[key].principal_id])}}
      )
    )
    AND
    (
      (!(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'}))
      OR
      (
        @Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${local.grantable_roles}}
      )
    )
  EOT
}
