// The demonstration environment of PRD section 19 (deployment view): Azure Container Apps on the consumption plan, with
// the gateway (proxy, admin API and console in one container), the simulated provider on an internal address, the
// maintenance step as a manual job, and a nightly job that resets the demonstration data. PostgreSQL is outside Azure
// (Neon, free plan). Every secret lives in Azure Key Vault (D-61): the gateway and the jobs read it at start-up with a
// user-assigned managed identity that may only read secrets; no secret is set on a container. Images come from GitHub
// Container Registry.
//
// Deploy:   az deployment group create -g <group> -f infra/main.bicep -p infra/main.parameters.json -p <secrets>
// The pipeline (.github/workflows/deploy.yml) runs the maintenance job before the gateway gets a new image.

targetScope = 'resourceGroup'

@description('Azure region of every resource.')
param location string = resourceGroup().location

@description('Prefix of resource names.')
@minLength(3)
@maxLength(16)
param name string = 'tollgate'

@description('Gateway image with the guardrail models inside (target "release" of deploy/gateway.Dockerfile), tagged with its commit.')
param gatewayImage string

@description('Image of the maintenance and reset jobs. The pipeline sets it to the new image before the gateway moves to it.')
param jobImage string = gatewayImage

@description('Simulated provider image (deploy/fakeprovider.Dockerfile).')
param fakeProviderImage string

@description('Processors of the gateway. The PRD plans 1; the classifier needs more to answer within its time limit (docs/load-test.md).')
@allowed([ '0.5', '1.0', '1.5', '2.0', '3.0', '4.0' ])
param gatewayCpu string = '2.0'

@description('Memory of the gateway; Container Apps requires 2 GiB per processor at most and the models need about 1.5 GiB.')
@allowed([ '2Gi', '3Gi', '4Gi', '6Gi', '8Gi' ])
param gatewayMemory string = '4Gi'

@description('Demonstration traffic: model calls a minute made by the gateway to itself while it runs. 0 turns it off.')
@minValue(0)
@maxValue(60)
param demoTrafficPerMinute int = 6

@description('Nightly reset of the demonstration data, as a cron expression in UTC.')
param resetSchedule string = '0 3 * * *'

// Secrets are written to Key Vault when given, and left as they are in the vault when empty, so an operator can also set
// them there directly (az keyvault secret set) and deploy without passing them.
@description('PostgreSQL connection of the owner role, used only by the jobs (direct endpoint, SSL Mode=Require). Vault secret jobs--ConnectionStrings--Default.')
@secure()
param ownerConnectionString string = ''

@description('PostgreSQL connection of the restricted role tollgate_app, used by the gateway (pooled endpoint, SSL Mode=Require). Vault secret gateway--ConnectionStrings--Default.')
@secure()
param appConnectionString string = ''

@description('Signing key of console access tokens, at least 32 bytes. Vault secret gateway--Jwt--SigningKey.')
@secure()
param jwtSigningKey string = ''

@description('Credential the gateway sends to the simulated provider; any random string. Vault secret gateway--Providers--simulated--ApiKey.')
@secure()
param providerKey string = ''

@description('SMTP relay of account email (invitations, password resets). Empty: messages are written to a pickup directory, which only the demonstration allows.')
param smtpHost string = ''

@description('SMTP port: 587 (STARTTLS) or 465 (implicit TLS).')
param smtpPort int = 587

@description('SMTP login, such as the Gmail address. With Gmail it is also the sender.')
param smtpUsername string = ''

@description('SMTP password, such as a Gmail app password. Vault secret gateway--Email--Smtp--Password.')
@secure()
param smtpPassword string = ''

@description('Sender of account email. Empty: the SMTP login.')
param emailFromAddress string = ''

@description('Registry login, only when the images are private. Empty for public GitHub packages.')
param registryUsername string = ''

@description('Registry token (read:packages), only when the images are private.')
@secure()
param registryPassword string = ''

var registryServer = 'ghcr.io'
var privateRegistry = !empty(registryUsername)
var registries = privateRegistry ? [
  { server: registryServer, username: registryUsername, passwordSecretRef: 'registry-password' }
] : []
var registrySecrets = privateRegistry ? [ { name: 'registry-password', value: registryPassword } ] : []

// ---- secrets: Key Vault with role-based access, read by one user-assigned identity ----
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${name}-identity'
  location: location
}

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: take('${name}kv${uniqueString(resourceGroup().id)}', 24)
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 30
    enablePurgeProtection: true
    publicNetworkAccess: 'Enabled' // Container Apps on the consumption plan have no private endpoint; access is by identity only
  }
}

// Key Vault Secrets User: read secret values, nothing else
var secretsUserRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
resource readSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, identity.id, secretsUserRole)
  scope: vault
  properties: { roleDefinitionId: secretsUserRole, principalId: identity.properties.principalId, principalType: 'ServicePrincipal' }
}

var vaultSecrets = [
  { name: 'jobs--ConnectionStrings--Default', value: ownerConnectionString }
  { name: 'gateway--ConnectionStrings--Default', value: appConnectionString }
  { name: 'gateway--Jwt--SigningKey', value: jwtSigningKey }
  { name: 'gateway--Providers--simulated--ApiKey', value: providerKey }
  { name: 'gateway--Email--Smtp--Password', value: smtpPassword }
]
resource secrets 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = [for s in vaultSecrets: if (!empty(s.value)) {
  parent: vault
  name: s.name
  properties: { value: s.value, contentType: 'text/plain' }
}]

var identities = { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }
var vaultEnv = [
  { name: 'KeyVault__Uri', value: vault.properties.vaultUri }
  { name: 'KeyVault__ClientId', value: identity.properties.clientId }
]

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${name}-logs'
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
    // a cap well inside the free monthly allowance of Log Analytics
    workspaceCapping: { dailyQuotaGb: json('0.1') }
  }
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: '${name}-env'
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
  }
}

// The simulated provider: reachable only from inside the environment, as http://<name>-fakeprovider.
resource fakeProvider 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${name}-fakeprovider'
  location: location
  identity: identities
  dependsOn: [ readSecrets, secrets ]
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      ingress: { external: false, targetPort: 8080, transport: 'http', allowInsecure: true }
      // fetched from the vault by Container Apps with the identity: the simulated provider does not read Key Vault itself
      secrets: concat([ { name: 'provider-key', keyVaultUrl: '${vault.properties.vaultUri}secrets/gateway--Providers--simulated--ApiKey', identity: identity.id } ], registrySecrets)
      registries: registries
    }
    template: {
      containers: [
        {
          name: 'fakeprovider'
          image: fakeProviderImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [ { name: 'FakeProvider__ApiKey', secretRef: 'provider-key' } ]
          probes: [ { type: 'Liveness', httpGet: { path: '/health/live', port: 8080 }, periodSeconds: 10 } ]
        }
      ]
      scale: { minReplicas: 0, maxReplicas: 1 }
    }
  }
}

var jobEnv = concat(vaultEnv, [
  { name: 'KeyVault__Prefix', value: 'jobs' }
  { name: 'Demo__Enabled', value: 'true' }
  { name: 'Demo__History', value: 'true' }
])
var jobSecrets = registrySecrets

// The maintenance step: migrations, ledger partitions, privileges of tollgate_app and the seed. Started by the pipeline.
resource migrate 'Microsoft.App/jobs@2024-03-01' = {
  name: '${name}-migrate'
  location: location
  identity: identities
  dependsOn: [ readSecrets, secrets ]
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 900
      replicaRetryLimit: 0
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      secrets: jobSecrets
      registries: registries
    }
    template: {
      containers: [
        { name: 'migrate', image: jobImage, args: [ 'migrate' ], env: jobEnv, resources: { cpu: json('0.5'), memory: '1Gi' } }
      ]
    }
  }
}

// The nightly reset: the maintenance step, then the demonstration data deleted and seeded again (PRD section 19.1).
resource reset 'Microsoft.App/jobs@2024-03-01' = {
  name: '${name}-reset'
  location: location
  identity: identities
  dependsOn: [ readSecrets, secrets ]
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 900
      replicaRetryLimit: 1
      scheduleTriggerConfig: { cronExpression: resetSchedule, parallelism: 1, replicaCompletionCount: 1 }
      secrets: jobSecrets
      registries: registries
    }
    template: {
      containers: [
        { name: 'reset', image: jobImage, args: [ 'reset-demo' ], env: jobEnv, resources: { cpu: json('0.5'), memory: '1Gi' } }
      ]
    }
  }
}

// The gateway: one replica at most, because budgets and limits are exact on one instance only (NFR-21); none when idle.
resource gateway 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${name}-gateway'
  location: location
  identity: identities
  dependsOn: [ readSecrets, secrets ]
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: { external: true, targetPort: 8080, transport: 'auto', allowInsecure: false }
      secrets: registrySecrets
      registries: registries
    }
    template: {
      containers: [
        {
          name: 'gateway'
          image: gatewayImage
          resources: { cpu: json(gatewayCpu), memory: gatewayMemory }
          env: concat(vaultEnv, [
            { name: 'KeyVault__Prefix', value: 'gateway' }
            { name: 'Demo__Enabled', value: 'true' }
            { name: 'Demo__Traffic__RequestsPerMinute', value: string(demoTrafficPerMinute) }
            { name: 'Providers__simulated__BaseUrl', value: 'http://${fakeProvider.name}/v1' }
            { name: 'Email__PublicUrl', value: 'https://${name}-gateway.${environment.properties.defaultDomain}' }
          ], empty(smtpHost) ? [
            { name: 'Email__Provider', value: 'PickupDirectory' }
            { name: 'Email__PickupDirectory', value: '/tmp/tollgate-mail' }
            { name: 'Email__FromAddress', value: empty(emailFromAddress) ? 'no-reply@tollgate.invalid' : emailFromAddress }
          ] : [
            { name: 'Email__Provider', value: 'Smtp' }
            { name: 'Email__Smtp__Host', value: smtpHost }
            { name: 'Email__Smtp__Port', value: string(smtpPort) }
            { name: 'Email__Smtp__Username', value: smtpUsername }
            { name: 'Email__FromAddress', value: empty(emailFromAddress) ? smtpUsername : emailFromAddress }
          ])
          probes: [
            // loading the models takes up to a minute on one processor
            { type: 'Startup', httpGet: { path: '/health/ready', port: 8080 }, initialDelaySeconds: 10, periodSeconds: 10, failureThreshold: 10 }
            { type: 'Readiness', httpGet: { path: '/health/ready', port: 8080 }, periodSeconds: 10, failureThreshold: 3 }
            { type: 'Liveness', httpGet: { path: '/health/live', port: 8080 }, periodSeconds: 10, failureThreshold: 3 }
          ]
        }
      ]
      scale: {
        minReplicas: 0
        maxReplicas: 1
        rules: [ { name: 'http', http: { metadata: { concurrentRequests: '200' } } } ]
      }
    }
  }
}

output gatewayUrl string = 'https://${gateway.properties.configuration.ingress.fqdn}'
output gatewayApp string = gateway.name
output migrateJob string = migrate.name
output resetJob string = reset.name
output keyVaultName string = vault.name
