@description('Azure region')
param location string

@description('Environment name')
param environmentName string

@description('Resource tags')
param tags object

@description('Strava API Client ID (from https://www.strava.com/settings/api)')
param stravaClientId string

@secure()
@description('Strava API Client Secret')
param stravaClientSecret string

var uniqueHash = substring(uniqueString(resourceGroup().id, environmentName), 0, 8)
var prefix = 'ta'

// --- Log Analytics Workspace ---
resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2022-10-01' = {
  name: '${prefix}-logs-${uniqueHash}'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

// --- Application Insights ---
resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: '${prefix}-insights-${uniqueHash}'
  location: location
  tags: tags
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logAnalytics.id
  }
}

// --- Key Vault ---
resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'ta-kv-${uniqueHash}'
  location: location
  tags: tags
  properties: {
    sku: { family: 'A', name: 'standard' }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
  }
}

// --- Azure AI Services (OpenAI) ---
resource aiServices 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: '${prefix}-ai-${uniqueHash}'
  location: location
  tags: tags
  kind: 'OpenAI'
  sku: { name: 'S0' }
  properties: {
    customSubDomainName: '${prefix}-ai-${uniqueHash}'
    publicNetworkAccess: 'Enabled'
  }
}

resource gptDeployment 'Microsoft.CognitiveServices/accounts/deployments@2024-10-01' = {
  parent: aiServices
  name: 'gpt-4o-mini'
  sku: {
    name: 'GlobalStandard'
    capacity: 10
  }
  properties: {
    model: {
      format: 'OpenAI'
      name: 'gpt-4o-mini'
      version: '2024-07-18'
    }
  }
}

// --- Key Vault Secrets (auto-populated from provisioned resources) ---
resource secretOpenAiKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'openai-apikey'
  properties: { value: aiServices.listKeys().key1 }
}

resource secretOpenAiEndpoint 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'openai-endpoint'
  properties: { value: aiServices.properties.endpoint }
}

resource secretOpenAiDeployment 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'openai-deployment'
  properties: { value: gptDeployment.name }
}

// --- Strava Secrets (from deployment parameters) ---
resource secretStravaClientId 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'strava-client-id'
  properties: { value: stravaClientId }
}

resource secretStravaClientSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'strava-client-secret'
  properties: { value: stravaClientSecret }
}

// --- App Service Plan ---
resource appServicePlan 'Microsoft.Web/serverfarms@2022-09-01' = {
  name: '${prefix}-plan-${uniqueHash}'
  location: location
  tags: tags
  sku: {
    name: 'B1'
    tier: 'Basic'
  }
  properties: {
    reserved: true // Linux
  }
}

// --- App Service ---
resource webApp 'Microsoft.Web/sites@2022-09-01' = {
  name: '${prefix}-${environmentName}-${uniqueHash}'
  location: location
  tags: tags
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: appServicePlan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|9.0'
      alwaysOn: true
      webSocketsEnabled: true // Required for Blazor Server SignalR
      healthCheckPath: '/'
      minTlsVersion: '1.2'
      appSettings: [
        {
          name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
          value: appInsights.properties.ConnectionString
        }
        {
          name: 'ApplicationInsightsAgent_EXTENSION_VERSION'
          value: '~3'
        }
        {
          name: 'ASPNETCORE_ENVIRONMENT'
          value: environmentName == 'prod' ? 'Production' : 'Development'
        }
        {
          name: 'ConnectionStrings__DefaultConnection'
          value: 'Data Source=/home/data/trainerapp.db'
        }
        // Key Vault references for secrets
        {
          name: 'Strava__ClientId'
          value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=strava-client-id)'
        }
        {
          name: 'Strava__ClientSecret'
          value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=strava-client-secret)'
        }
        {
          name: 'Strava__RedirectUri'
          value: 'https://${prefix}-${environmentName}-${uniqueHash}.azurewebsites.net/strava/callback'
        }
        // All secrets via Key Vault references (auto-populated for OpenAI, manual for Strava)
        {
          name: 'AzureOpenAI__Endpoint'
          value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=openai-endpoint)'
        }
        {
          name: 'AzureOpenAI__DeploymentName'
          value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=openai-deployment)'
        }
        {
          name: 'AzureOpenAI__ApiKey'
          value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=openai-apikey)'
        }
      ]
    }
  }
}

// --- Key Vault Access for App Service (RBAC) ---
resource kvRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(keyVault.id, webApp.id, 'Key Vault Secrets User')
  scope: keyVault
  properties: {
    principalId: webApp.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6') // Key Vault Secrets User
  }
}

// --- Ensure /home/data directory exists via startup command ---
resource webAppConfig 'Microsoft.Web/sites/config@2022-09-01' = {
  parent: webApp
  name: 'web'
  properties: {
    appCommandLine: 'mkdir -p /home/data && dotnet trainerapp.dll'
  }
}

// --- Outputs ---
output appServiceUrl string = 'https://${webApp.properties.defaultHostName}'
output keyVaultName string = keyVault.name
output appInsightsName string = appInsights.name
output aiEndpoint string = aiServices.properties.endpoint
output aiDeploymentName string = gptDeployment.name
