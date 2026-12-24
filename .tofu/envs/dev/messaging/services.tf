# services.json lists every image the pipeline builds. An entry with an "app"
# block also gets its own identity, vault access and Container App from here.
variable "images" {
  description = "Image for each service. Infrastructure changes pass the running images and a release passes the new ones."
  type        = map(string)
}

variable "services_file" {
  description = "Tests read a sample list from another file."
  type        = string
  default     = "services.json"
}

locals {
  services = jsondecode(file("${path.module}/${var.services_file}"))
  apps     = { for name, service in local.services : name => service.app if can(service.app) }

  # A new app starts on this page. Its own code first runs in the approved release.
  placeholder = "mcr.microsoft.com/k8se/quickstart@sha256:3a4d93c34c6753f24765ab17a36f1754aee9b02082b7d9553d17697b9e8252c4"
  images      = { for name in keys(local.services) : name => lookup(var.images, name, local.placeholder) }
  released    = { for name in keys(local.apps) : name => contains(keys(var.images), name) }

  app_secrets = merge([
    for name, app in local.apps : {
      for secret in toset(values(try(app.secrets, {}))) : "${name}/${secret}" => { app = name, secret = secret }
    }
  ]...)
}

resource "azurerm_user_assigned_identity" "service" {
  for_each            = local.apps
  name                = "id-messaging-${each.key}-dev"
  resource_group_name = local.group
  location            = local.region
  tags                = local.tags
}

resource "azurerm_role_assignment" "service_secrets" {
  for_each                         = local.app_secrets
  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.value.secret}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.service[each.value.app].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# Records the approved settings, including those that only take effect at the
# first release. A later edit therefore always shows up as an infrastructure
# change. The pause lets Azure apply new vault access before the app needs it.
resource "terraform_data" "service" {
  for_each         = local.apps
  input            = each.value
  triggers_replace = sort(values(try(each.value.secrets, {})))
  depends_on       = [azurerm_role_assignment.service_secrets]

  provisioner "local-exec" {
    command = length(try(each.value.secrets, {})) > 0 ? "sleep 120" : "true"
  }
}

resource "azurerm_container_app" "service" {
  for_each                     = local.apps
  name                         = "ca-messaging-${each.key}-dev"
  resource_group_name          = local.group
  container_app_environment_id = azurerm_container_app_environment.messaging.id
  workload_profile_name        = "Consumption"
  revision_mode                = "Single"
  tags                         = local.tags
  depends_on                   = [terraform_data.service]

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.service[each.key].id]
  }

  # The placeholder needs no secrets. They join at the first release.
  dynamic "secret" {
    for_each = local.released[each.key] ? toset(values(try(each.value.secrets, {}))) : toset([])
    content {
      name                = secret.value
      identity            = azurerm_user_assigned_identity.service[each.key].id
      key_vault_secret_id = "${azurerm_key_vault.messaging.vault_uri}secrets/${secret.value}"
    }
  }

  dynamic "ingress" {
    for_each = can(each.value.port) ? [each.value.port] : []
    content {
      external_enabled = try(each.value.external, false)
      target_port      = ingress.value
      traffic_weight {
        latest_revision = true
        percentage      = 100
      }
    }
  }

  template {
    min_replicas = local.released[each.key] ? try(each.value.min_replicas, 1) : 0
    max_replicas = try(each.value.max_replicas, 1)
    container {
      name   = each.key
      image  = local.images[each.key]
      cpu    = try(each.value.cpu, 0.25)
      memory = try(each.value.memory, "0.5Gi")

      dynamic "env" {
        for_each = local.released[each.key] ? merge(
          {
            ASPNETCORE_ENVIRONMENT = "Production"
            DOTNET_ENVIRONMENT     = "Production"
            AZURE_CLIENT_ID        = azurerm_user_assigned_identity.service[each.key].client_id
          },
          can(each.value.database_role) ? merge(local.database, {
            Database__Username                = each.value.database_role
            Database__ManagedIdentityClientId = azurerm_user_assigned_identity.service[each.key].client_id
          }) : {},
          try(each.value.env, {})
        ) : {}
        content {
          name  = env.key
          value = env.value
        }
      }
      dynamic "env" {
        for_each = local.released[each.key] ? try(each.value.secrets, {}) : {}
        content {
          name        = env.key
          secret_name = env.value
        }
      }
      dynamic "readiness_probe" {
        for_each = local.released[each.key] && can(each.value.health_path) ? [each.value.health_path] : []
        content {
          transport               = "HTTP"
          port                    = each.value.port
          path                    = readiness_probe.value
          initial_delay           = 10
          interval_seconds        = 15
          timeout                 = 5
          failure_count_threshold = 4
        }
      }
    }
  }
}
