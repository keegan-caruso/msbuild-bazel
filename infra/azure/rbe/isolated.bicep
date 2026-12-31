// Optional entry point for a dedicated build network without an existing subnet.
param location string = resourceGroup().location
@minLength(1)
param environmentName string = 'nativelink'
param sshPublicKey string
param ubuntuImageVersion string
param vmSize string = 'Standard_D2ps_v6'
param admin string = 'nativelinkadmin'

@description('IPv4 address space for the dedicated virtual network.')
param networkPrefix string = '10.73.0.0/24'

@description('A subnet within networkPrefix. SSH is restricted to this subnet.')
param subnetPrefix string = '10.73.0.0/26'

var token = uniqueString(subscription().id, resourceGroup().id, location, environmentName)

resource network 'Microsoft.Network/virtualNetworks@2026-05-01' = {
  name: 'azvnt${token}'
  location: location
  properties: {
    addressSpace: { addressPrefixes: [networkPrefix] }
    subnets: [
      {
        name: 'build'
        properties: {
          addressPrefix: subnetPrefix
          // Bootstrap and Tailscale need outbound connectivity. No public NIC address.
          defaultOutboundAccess: true
        }
      }
    ]
  }
}

module service 'main.bicep' = {
  name: '${environmentName}-service'
  params: {
    location: location
    environmentName: environmentName
    vmSize: vmSize
    admin: admin
    sshPublicKey: sshPublicKey
    ubuntuImageVersion: ubuntuImageVersion
    subnetId: '${network.id}/subnets/build'
    sshSourceCidr: subnetPrefix
  }
}

output vmName string = service.outputs.vmName
output privateIp string = service.outputs.privateIp
