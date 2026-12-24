locals {
  daily = {
    stop  = { time = "02:00", method = "deallocate", goal = "deallocated" }
    start = { time = "06:20", method = "start", goal = "running" }
  }
}

resource "azurerm_automation_account" "power" {
  name                         = "aa-rabbitmq-power-dev"
  location                     = local.region
  resource_group_name          = local.group
  sku_name                     = "Basic"
  local_authentication_enabled = false
  tags                         = local.tags
  identity {
    type = "SystemAssigned"
  }
}

resource "azurerm_role_definition" "power" {
  name              = "Sankrav Dev RabbitMQ power"
  scope             = data.azurerm_resource_group.broker.id
  assignable_scopes = [data.azurerm_resource_group.broker.id]
  permissions {
    actions = [
      "Microsoft.Compute/virtualMachines/read",
      "Microsoft.Compute/virtualMachines/instanceView/read",
      "Microsoft.Compute/virtualMachines/start/action",
      "Microsoft.Compute/virtualMachines/deallocate/action",
    ]
  }
}

resource "azurerm_role_assignment" "power" {
  scope                            = azurerm_linux_virtual_machine.broker.id
  principal_id                     = azurerm_automation_account.power.identity[0].principal_id
  role_definition_id               = azurerm_role_definition.power.role_definition_resource_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_automation_runbook" "power" {
  for_each                = local.daily
  name                    = "${each.key}-rabbitmq-dev"
  resource_group_name     = local.group
  automation_account_name = azurerm_automation_account.power.name
  location                = local.region
  runbook_type            = "PowerShell"
  log_progress            = false
  log_verbose             = false
  tags                    = local.tags
  content = templatefile("${path.module}/power.ps1.tftpl", {
    vm_id  = azurerm_linux_virtual_machine.broker.id
    method = each.value.method
    goal   = each.value.goal
  })
}

resource "azurerm_automation_schedule" "daily" {
  for_each                = local.daily
  name                    = "daily-${each.key}-rabbitmq-dev"
  resource_group_name     = local.group
  automation_account_name = azurerm_automation_account.power.name
  frequency               = "Day"
  interval                = 1
  timezone                = "Asia/Kolkata"
  start_time              = "2026-12-24T${each.value.time}:00+05:30"
}

resource "azurerm_automation_job_schedule" "daily" {
  for_each                = local.daily
  resource_group_name     = local.group
  automation_account_name = azurerm_automation_account.power.name
  runbook_name            = azurerm_automation_runbook.power[each.key].name
  schedule_name           = azurerm_automation_schedule.daily[each.key].name
  depends_on              = [azurerm_role_assignment.power]
}
