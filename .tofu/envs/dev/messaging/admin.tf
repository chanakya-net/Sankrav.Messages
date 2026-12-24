locals {
  admin_env = merge(local.runtime_common, {
    Database__Username                                 = "messaging_admin"
    Database__ManagedIdentityClientId                  = azurerm_user_assigned_identity.database["admin"].client_id
    AZURE_CLIENT_ID                                    = azurerm_user_assigned_identity.database["admin"].client_id
    Admin__KeyDirectory                                = "/keys"
    ASPNETCORE_URLS                                    = "https://127.0.0.1:8443;https://127.0.0.1:5187"
    ASPNETCORE_Kestrel__Certificates__Default__Path    = "/identity/local-tls-cert"
    ASPNETCORE_Kestrel__Certificates__Default__KeyPath = "/identity/local-tls-key"
    Utility__ProviderWrites                            = "true"
    OperatorIdentity__Mode                             = "Publisher"
    OperatorIdentity__Issuer                           = "https://identity.sankrav.com"
    OperatorIdentity__Publisher                        = "https://ca-id-publisher-dev.blackdune-a8fc923c.centralindia.azurecontainerapps.io"
    OperatorIdentity__Product                          = "messages-dev"
    OperatorIdentity__ClientId                         = "messages-dev-web-dev"
    OperatorIdentity__Workload                         = "messages-dev-admin"
    OperatorIdentity__PublicOrigin                     = "https://messages.sankrav.com"
    OperatorIdentity__ReceiverOrigin                   = "https://messages-receiver.sankrav.com"
    OperatorIdentity__ReceiverPort                     = "5187"
    OperatorIdentity__ReportApplication                = "true"
    OperatorIdentity__ClientCertificate                = "/identity/workload-cert"
    OperatorIdentity__ClientPrivateKey                 = "/identity/workload-key"
    OperatorAccess__IssuanceEnabled                    = "false"
    OperatorAccess__RedemptionEnabled                  = "false"
  })
}

# The custom domains and certificates are bound by hand. An update replaces the
# whole ingress block, so it hands back whatever is bound at that moment.
data "azapi_resource_list" "apps" {
  type      = "Microsoft.App/containerApps@2025-01-01"
  parent_id = data.azurerm_resource_group.messaging.id
  response_export_values = {
    domains = "value[?name=='ca-messaging-admin-dev'] | [0].properties.configuration.ingress.customDomains"
  }
}

locals {
  manual_domains = [
    for domain in coalesce(try(data.azapi_resource_list.apps.output.domains, null), []) :
    { for key in ["name", "bindingType", "certificateId"] : key => domain[key] if can(domain[key]) }
  ]
}

resource "azapi_resource" "admin" {
  type                      = "Microsoft.App/containerApps@2025-01-01"
  name                      = "ca-messaging-admin-dev"
  parent_id                 = data.azurerm_resource_group.messaging.id
  location                  = local.region
  tags                      = local.tags
  schema_validation_enabled = false
  response_export_values    = ["properties.configuration.ingress.fqdn", "properties.customDomainVerificationId"]
  depends_on                = [azurerm_role_assignment.admin_secrets, azurerm_role_assignment.meta_admin]
  identity {
    type         = "SystemAssigned, UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.database["admin"].id]
  }

  body = {
    properties = {
      managedEnvironmentId = azurerm_container_app_environment.messaging.id
      workloadProfileName  = "Consumption"
      configuration = {
        activeRevisionsMode = "Single"
        ingress = {
          external      = true
          targetPort    = 8080
          allowInsecure = false
          transport     = "Auto"
          traffic       = [{ latestRevision = true, weight = 100 }]
          customDomains = local.manual_domains
        }
        secrets = [for name in sort(tolist(setunion(local.admin_secrets, values(local.callback_env), values(local.catalog_env)))) : {
          name        = name
          keyVaultUrl = "${azurerm_key_vault.messaging.vault_uri}secrets/${name}"
          identity    = azurerm_user_assigned_identity.database["admin"].id
        }]
      }
      template = {
        scale = { minReplicas = 1, maxReplicas = 1 }
        volumes = [
          { name = "keys", storageType = "AzureFile", storageName = azapi_resource.mount["admin"].name, mountOptions = local.smb_options },
          { name = "identity", storageType = "Secret", secrets = [
            for name in ["local-tls-cert", "local-tls-key", "workload-cert", "workload-key"] : { secretRef = name, path = name }
          ] },
          { name = "trust", storageType = "Secret", secrets = [{ secretRef = "local-tls-cert", path = "local-tls-cert" }] }
        ]
        containers = [
          {
            name      = "admin"
            image     = local.images["admin"]
            resources = { cpu = 0.5, memory = "1Gi" }
            env       = concat([for k, v in local.admin_env : { name = k, value = v }], [for k, v in local.catalog_env : { name = k, secretRef = v }])
            volumeMounts = [
              { volumeName = "keys", mountPath = "/keys" },
              { volumeName = "identity", mountPath = "/identity" }
            ]
          },
          {
            name      = "webhooks"
            image     = local.images["webhooks"]
            resources = { cpu = 0.25, memory = "0.5Gi" }
            env = concat([for k, v in merge(local.runtime_common, {
              ASPNETCORE_URLS                   = "http://127.0.0.1:8090;http://0.0.0.0:8091"
              Database__Username                = "messaging_admin"
              Database__ManagedIdentityClientId = azurerm_user_assigned_identity.database["admin"].client_id
              Database__MaxPoolSize             = "3"
              Webhook__TrustedProxies__0        = "127.0.0.1"
              Webhook__ProbePort                = "8091"
            }) : { name = k, value = v }], [for k, v in local.callback_env : { name = k, secretRef = v }])
            probes = [{
              type                = "Readiness"
              httpGet             = { port = 8091, path = "/health/ready" }
              initialDelaySeconds = 10
              timeoutSeconds      = 5
              periodSeconds       = 15
              failureThreshold    = 4
            }]
          },
          {
            name         = "router"
            image        = "docker.io/nginxinc/nginx-unprivileged:stable-alpine@sha256:f5116ed4606f3eb015dd4a8e28cb9b351476dc0ad4bc6e9f93b19cec130cdf03"
            resources    = { cpu = 0.25, memory = "0.5Gi" }
            command      = ["/bin/sh", "-ec"]
            args         = ["echo ${filebase64("${path.module}/nginx.conf")} | base64 -d > /tmp/nginx.conf && exec nginx -c /tmp/nginx.conf -g 'daemon off;'"]
            volumeMounts = [{ volumeName = "trust", mountPath = "/trust" }]
            probes = [{
              type = "Readiness"
              httpGet = {
                port        = 8080
                path        = "/health/ready"
                httpHeaders = [{ name = "Host", value = "messages.sankrav.com" }]
              }
              initialDelaySeconds = 10
              timeoutSeconds      = 6
              periodSeconds       = 15
              failureThreshold    = 5
            }]
          }
        ]
      }
    }
  }
}

resource "azurerm_role_assignment" "admin_wrap" {
  scope                = "${azurerm_key_vault.messaging.id}/keys/application-keys"
  role_definition_name = "Key Vault Crypto Service Encryption User"
  principal_id         = azapi_resource.admin.identity[0].principal_id
  principal_type       = "ServicePrincipal"
}
