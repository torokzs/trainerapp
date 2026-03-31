targetScope = 'subscription'

@minLength(1)
@maxLength(64)
@description('Environment name (e.g., dev, prod)')
param environmentName string

@minLength(1)
@description('Azure region for all resources (default: swedencentral)')
param location string = 'swedencentral'

@description('Resource group name (optional, defaults to rg-trainerapp-{env})')
param resourceGroupName string = ''

@description('Strava API Client ID (from https://www.strava.com/settings/api)')
param stravaClientId string

@secure()
@description('Strava API Client Secret')
param stravaClientSecret string

var rgName = empty(resourceGroupName) ? 'rg-trainerapp-${environmentName}' : resourceGroupName
var tags = {
  environment: environmentName
  app: 'trainerapp'
}

// Resource group — created if new, updated if exists (Bicep is idempotent)
resource rg 'Microsoft.Resources/resourceGroups@2023-07-01' = {
  name: rgName
  location: location
  tags: tags
}

// All resources — safe to re-run: existing resources are updated, not duplicated
module resources './modules/resources.bicep' = {
  name: 'resources-${environmentName}'
  scope: rg
  params: {
    location: location
    environmentName: environmentName
    tags: tags
    stravaClientId: stravaClientId
    stravaClientSecret: stravaClientSecret
  }
}

output RESOURCE_GROUP string = rg.name
output APP_URL string = resources.outputs.appServiceUrl
output KEY_VAULT string = resources.outputs.keyVaultName
output AI_ENDPOINT string = resources.outputs.aiEndpoint
output AI_DEPLOYMENT string = resources.outputs.aiDeploymentName
