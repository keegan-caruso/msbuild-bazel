@description('Existing private subnet resource ID. Requires outbound HTTPS for installation.')
param subnetId string

@description('Routed source CIDR allowed to SSH to the VM.')
param sshSourceCidr string

@description('OpenSSH public key for the VM administrator.')
param sshPublicKey string

@description('Exact Canonical Ubuntu 24.04 LTS server-arm64 Marketplace image version.')
param ubuntuImageVersion string

@description('Region of the existing subnet.')
param location string = resourceGroup().location

@description('Stable name for this service within the resource group and region.')
@minLength(1)
param environmentName string = 'nativelink'

@description('Use an ARM64 VM size available in the subnet region.')
param vmSize string = 'Standard_D2ps_v6'

@description('Linux user with SSH access to both loopback APIs.')
param admin string = 'nativelinkadmin'

var resourceToken = uniqueString(subscription().id, resourceGroup().id, location, environmentName)
var vmName = 'azvm${resourceToken}'

// Embed the reviewed configs in first-boot data. This must contain no secrets.
var script = replace(loadTextContent('bootstrap.sh'), '__SERVER_JSON__', loadTextContent('server.json'))
var cloudInit = replace(script, '__SMOKE_JSON__', loadTextContent('smoke.json'))

// Override the default inbound VNet allow rule. Keep NativeLink ports off the VNet.
resource nsg 'Microsoft.Network/networkSecurityGroups@2026-05-01' = {
  name: 'aznsg${resourceToken}'
  location: location
  properties: {
    securityRules: [
      {
        name: 'allow-admin-ssh'
        properties: {
          access: 'Allow'
          direction: 'Inbound'
          priority: 100
          protocol: 'Tcp'
          sourceAddressPrefix: sshSourceCidr
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '22'
        }
      }
      {
        name: 'deny-other-inbound'
        properties: {
          access: 'Deny'
          direction: 'Inbound'
          priority: 110
          protocol: '*'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '*'
        }
      }
    ]
  }
}

resource nic 'Microsoft.Network/networkInterfaces@2026-05-01' = {
  name: 'aznic${resourceToken}'
  location: location
  properties: {
    networkSecurityGroup: { id: nsg.id }
    ipConfigurations: [
      {
        name: 'private'
        properties: {
          privateIPAllocationMethod: 'Dynamic'
          subnet: { id: subnetId }
        }
      }
    ]
  }
}

resource vm 'Microsoft.Compute/virtualMachines@2026-04-01' = {
  name: vmName
  location: location
  properties: {
    hardwareProfile: { vmSize: vmSize }
    storageProfile: {
      imageReference: {
        publisher: 'Canonical'
        offer: 'ubuntu-24_04-lts'
        sku: 'server-arm64'
        version: ubuntuImageVersion
      }
      // Keep the bounded cache across deallocations and discard it with this VM.
      osDisk: {
        createOption: 'FromImage'
        deleteOption: 'Delete'
        diskSizeGB: 128
        managedDisk: { storageAccountType: 'StandardSSD_LRS' }
      }
    }
    diagnosticsProfile: {
      bootDiagnostics: { enabled: true }
    }
    osProfile: {
      computerName: vmName
      adminUsername: admin
      customData: base64(cloudInit)
      linuxConfiguration: {
        disablePasswordAuthentication: true
        ssh: {
          publicKeys: [
            {
              path: '/home/${admin}/.ssh/authorized_keys'
              keyData: sshPublicKey
            }
          ]
        }
      }
    }
    networkProfile: {
      networkInterfaces: [
        {
          id: nic.id
          properties: { deleteOption: 'Delete' }
        }
      ]
    }
  }
}

output vmName string = vm.name
output privateIp string = nic.properties.ipConfigurations[0].properties.privateIPAddress
