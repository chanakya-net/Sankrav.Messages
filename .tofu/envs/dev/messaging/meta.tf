# The access token stays in Key Vault. Callback credentials are mounted only
# into the signed webhook receiver, never into the publisher or the router.
locals {
  meta_env = {
    MessageBridge__WhatsApp__WabaId        = "meta-waba-id"
    MessageBridge__WhatsApp__PhoneNumberId = "meta-phone-id"
    MB_META_TOKEN                          = "meta-access-token"
  }
  catalog_env = merge(local.meta_env, {
    Utility__MetaAppId = "meta-app-id"
    MB_DIGEST          = "sender-digest"
  })
  callback_env = {
    MessageBridge__WhatsApp__WabaId        = "meta-waba-id"
    MessageBridge__WhatsApp__PhoneNumberId = "meta-phone-id"
    Webhook__Token                         = "meta-webhook-verify"
    Webhook__Secret                        = "meta-webhook-secret"
    MB_DIGEST                              = "sender-digest"
  }
}
resource "azurerm_role_assignment" "meta_worker" {
  for_each                         = toset(values(local.meta_env))
  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.worker.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
resource "azurerm_role_assignment" "meta_admin" {
  for_each                         = setsubtract(setunion(values(local.catalog_env), values(local.callback_env)), ["sender-digest"])
  scope                            = "${azurerm_key_vault.messaging.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.database["admin"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
