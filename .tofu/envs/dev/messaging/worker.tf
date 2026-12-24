locals {
  runtime_common = merge(local.database, {
    ASPNETCORE_ENVIRONMENT                                = "Production"
    DOTNET_ENVIRONMENT                                    = "Production"
    Utility__Environment                                  = "dev"
    Utility__ProviderWrites                               = "false"
    Utility__Rules__Enabled                               = "true"
    Utility__Rules__Notice                                = "sankrav-whatsapp-dev-v1"
    Utility__Rules__ConsentUntilEndDate                   = "true"
    Utility__Rules__ConsentDays                           = "36500" # Only for older images, which need it to start.
    Utility__Rules__SenderPerSecond                       = "1"
    Utility__Rules__RecipientPerMinute                    = "1"
    MessageBridge__WhatsApp__GraphVersion                 = "v25.0"
    MessageBridge__WhatsApp__TokenEnvironmentVariable     = "MB_META_TOKEN"
    MessageBridge__WhatsApp__DevApplications__0           = "retail"
    MessageBridge__WhatsApp__DevApplications__1           = "sankrav-garage"
    MessageBridge__WhatsApp__Mode                         = "MetaDev"
    MessageBridge__WhatsApp__DigestKeyEnvironmentVariable = "MB_DIGEST"
    MessageBridge__Topology__EnvironmentPrefix            = "dev"
    MessageBridge__Topology__Durable                      = "true"
    Applications__VaultKey                                = local.wrapper_key
  })
  worker_env = merge(local.runtime_common, {
    Database__Username                                 = "messaging_worker"
    Database__ManagedIdentityClientId                  = azurerm_user_assigned_identity.worker.client_id
    AZURE_CLIENT_ID                                    = azurerm_user_assigned_identity.worker.client_id
    Delivery__KeyDirectory                             = "/keys"
    Delivery__Enabled                                  = "true"
    Delivery__Retries                                  = "true"
    RabbitMq__VirtualHost                              = "dev"
    MessageBridge__TransportRetry__UseQuorumRedelivery = "true"
    MessageBridge__Tenants__AllowedTenantIds__0        = "dev-test"
  })
  worker_secrets = merge(local.meta_env, {
    RabbitMq__ConnectionString = "rabbitmq-connection-string"
    Applications__AgentUri     = "rabbitmq-agent-uri"
    Applications__AgentKey     = "rabbitmq-agent-key"
    MB_DIGEST                  = "sender-digest"
  })
  smb_options = "uid=1654,gid=1654,dir_mode=0700,file_mode=0600"
}

resource "azurerm_container_app" "worker" {
  name                         = "ca-messaging-worker-dev"
  resource_group_name          = local.group
  container_app_environment_id = azurerm_container_app_environment.messaging.id
  workload_profile_name        = "Consumption"
  revision_mode                = "Single"
  tags                         = local.tags
  depends_on                   = [azurerm_role_assignment.broker_secrets, azurerm_role_assignment.worker_digest, azurerm_role_assignment.meta_worker]

  identity {
    type         = "SystemAssigned, UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.worker.id]
  }

  dynamic "secret" {
    for_each = toset(values(local.worker_secrets))
    content {
      name                = secret.value
      identity            = azurerm_user_assigned_identity.worker.id
      key_vault_secret_id = "${azurerm_key_vault.messaging.vault_uri}secrets/${secret.value}"
    }
  }

  template {
    min_replicas = 1
    max_replicas = 1
    volume {
      name          = "keys"
      storage_name  = azapi_resource.mount["worker"].name
      storage_type  = "AzureFile"
      mount_options = local.smb_options
    }
    container {
      name   = "worker"
      image  = local.images["worker"]
      cpu    = 0.25
      memory = "0.5Gi"
      volume_mounts {
        name = "keys"
        path = "/keys"
      }
      dynamic "env" {
        for_each = local.worker_env
        content {
          name  = env.key
          value = env.value
        }
      }
      dynamic "env" {
        for_each = local.worker_secrets
        content {
          name        = env.key
          secret_name = env.value
        }
      }
      liveness_probe {
        transport               = "HTTP"
        port                    = 8080
        path                    = "/health/live"
        initial_delay           = 45
        interval_seconds        = 30
        timeout                 = 5
        failure_count_threshold = 5
      }
      readiness_probe {
        transport               = "HTTP"
        port                    = 8080
        path                    = "/health/ready"
        initial_delay           = 10
        interval_seconds        = 15
        timeout                 = 6
        failure_count_threshold = 4
      }
    }
  }
}

resource "azurerm_role_assignment" "worker_wrap" {
  scope                = "${azurerm_key_vault.messaging.id}/keys/application-keys"
  role_definition_name = "Key Vault Crypto Service Encryption User"
  principal_id         = azurerm_container_app.worker.identity[0].principal_id
  principal_type       = "ServicePrincipal"
}
