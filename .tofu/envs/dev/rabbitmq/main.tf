variable "subscription_id" {
  type = string
}

variable "tenant_id" {
  type = string
}

provider "azurerm" {
  subscription_id                 = var.subscription_id
  tenant_id                       = var.tenant_id
  resource_provider_registrations = "none"
  storage_use_azuread             = true
  features {}
}

data "azurerm_subscription" "selected" {}
data "azurerm_resource_group" "broker" {
  name = "Sankrav-dev-RabbitMQ"
}

locals {
  group    = data.azurerm_resource_group.broker.name
  region   = "centralindia"
  tags     = { product = "rabbitmq", environment = "dev", managed_by = "opentofu" }
  hostname = "rabbitmq-dev.sankrav.com"
}

variable "admin_public_key" {
  type = string
  validation {
    condition     = can(regex("^ssh-(rsa|ed25519) [A-Za-z0-9+/=]+$", var.admin_public_key))
    error_message = "Provide only the SSH public key type and base64 data."
  }
}

variable "publisher_ips" {
  type = set(string)
  validation {
    condition = length(var.publisher_ips) > 0 && alltrue([
      for addr in var.publisher_ips : can(cidrnetmask("${addr}/32")) && addr != "0.0.0.0"
    ])
    error_message = "Provide individual IPv4 egress addresses for the authorised applications."
  }
}

resource "azurerm_virtual_network" "broker" {
  name                = "vnet-rabbitmq-dev"
  location            = local.region
  resource_group_name = local.group
  address_space       = ["10.82.0.0/24"]
  tags                = local.tags
  lifecycle {
    precondition {
      condition = (
        data.azurerm_subscription.selected.display_name == "Visual Studio Professional" &&
        data.azurerm_subscription.selected.tenant_id == var.tenant_id &&
        data.azurerm_subscription.selected.subscription_id == var.subscription_id &&
        data.azurerm_subscription.selected.state == "Enabled" &&
        data.azurerm_resource_group.broker.location == local.region
      )
      error_message = "This VM must be in the Visual Studio Professional Dev broker group."
    }
  }
}

resource "azurerm_subnet" "broker" {
  name                 = "broker"
  resource_group_name  = local.group
  virtual_network_name = azurerm_virtual_network.broker.name
  address_prefixes     = ["10.82.0.0/27"]
}

resource "azurerm_public_ip" "broker" {
  name                = "pip-rabbitmq-dev"
  resource_group_name = local.group
  location            = local.region
  sku                 = "Standard"
  allocation_method   = "Static"
  tags                = local.tags
  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_network_security_group" "broker" {
  name                = "nsg-rabbitmq-dev"
  location            = local.region
  resource_group_name = local.group
  tags                = local.tags
  # Only certbot listens on 80 during HTTP-01 issuance and renewal.
  security_rule {
    name                       = "acme-http-01"
    priority                   = 110
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "Tcp"
    source_port_range          = "*"
    destination_port_range     = "80"
    source_address_prefix      = "Internet"
    destination_address_prefix = "*"
  }
  security_rule {
    name                       = "publisher-amqps"
    priority                   = 120
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "Tcp"
    source_port_range          = "*"
    destination_port_range     = "5671"
    source_address_prefixes    = sort(tolist(var.publisher_ips))
    destination_address_prefix = "*"
  }
  security_rule {
    name                       = "deny-other-inbound"
    priority                   = 4000
    direction                  = "Inbound"
    access                     = "Deny"
    protocol                   = "*"
    source_port_range          = "*"
    destination_port_range     = "*"
    source_address_prefix      = "*"
    destination_address_prefix = "*"
  }
}

resource "azurerm_network_interface" "broker" {
  name                = "nic-rabbitmq-dev"
  location            = local.region
  resource_group_name = local.group
  tags                = local.tags
  ip_configuration {
    name                          = "broker"
    subnet_id                     = azurerm_subnet.broker.id
    private_ip_address_allocation = "Static"
    private_ip_address            = "10.82.0.4"
    public_ip_address_id          = azurerm_public_ip.broker.id
  }
}

resource "azurerm_network_interface_security_group_association" "broker" {
  network_interface_id      = azurerm_network_interface.broker.id
  network_security_group_id = azurerm_network_security_group.broker.id
}

resource "azurerm_linux_virtual_machine" "broker" {
  name                            = "vm-rabbitmq-dev"
  location                        = local.region
  resource_group_name             = local.group
  size                            = "Standard_B2als_v2"
  admin_username                  = "brokerops"
  disable_password_authentication = true
  network_interface_ids           = [azurerm_network_interface.broker.id]
  tags                            = local.tags
  depends_on                      = [azurerm_network_interface_security_group_association.broker]

  admin_ssh_key {
    username   = "brokerops"
    public_key = var.admin_public_key
  }
  os_disk {
    name                 = "os-rabbitmq-dev"
    storage_account_type = "StandardSSD_LRS"
    caching              = "ReadWrite"
    disk_size_gb         = 32
  }
  source_image_reference {
    publisher = "Canonical"
    offer     = "ubuntu-24_04-lts"
    sku       = "server"
    version   = "24.04.202612220"
  }
  boot_diagnostics {}
  lifecycle {
    prevent_destroy = true
  }
}

output "broker_ip" {
  value = azurerm_public_ip.broker.ip_address
}
