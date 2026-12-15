// SPIC ONE — Azure platform for one environment (staging or prod).
//
// Deployed twice by deploy/azure/provision.ps1:
//   pass 1  deployApps=false   registry, database, storage, vault, logs, environment
//   pass 2  deployApps=true    the two container apps, once images exist in the registry
// deploy/azure/deploy.ps1 re-runs pass 2 with new image tags on every release.
targetScope = 'resourceGroup'

// ---------------------------------------------------------------- parameters
@allowed(['staging', 'prod'])
param envName string

param location string = resourceGroup().location

@description('False deploys only the platform. True also deploys the container apps (needs apiImage/webImage).')
param deployApps bool = false
param apiImage string = ''
param webImage string = ''

param apiMinReplicas int = 1
param apiMaxReplicas int = 2
param webMinReplicas int = 1
param webMaxReplicas int = 2
param apiCpu string = '0.5'
param apiMemory string = '1Gi'
param webCpu string = '0.5'
param webMemory string = '1Gi'
@description('Concurrent HTTP requests per replica before another replica is added.')
param httpConcurrency int = 50

param postgresSku string = 'Standard_B1ms'
@allowed(['Burstable', 'GeneralPurpose', 'MemoryOptimized'])
param postgresTier string = 'Burstable'
param postgresStorageGb int = 32
@allowed(['Disabled', 'ZoneRedundant', 'SameZone'])
param postgresHaMode string = 'Disabled'
param postgresBackupRetentionDays int = 7
param postgresVersion string = '16'

@description('Days a deleted Azure Files share can be undeleted from the portal.')
param fileShareSoftDeleteDays int = 14
@description('Image of the nightly pg_dump job (deploy.ps1 pushes spicone-backup:latest). Empty = no job.')
param backupImage string = ''
@description('Cron (UTC) of the nightly pg_dump job. 20:30 UTC = 02:00 IST.')
param backupCron string = '30 20 * * *'
@description('Days a dump copy is kept in the backup storage account before the lifecycle rule deletes it.')
param backupDumpRetentionDays int = 35

@description('Spread Container Apps replicas across availability zones (production).')
param zoneRedundant bool = false
param logRetentionDays int = 30
param keyVaultPurgeProtection bool = false

@description('Object id of the identity running the deployment. Gets Key Vault Secrets Officer so the scripts can read generated secrets.')
param deployerObjectId string = ''
@description('Optional admin client IP allowed through the PostgreSQL firewall (migrations, data copy).')
param clientIp string = ''

// Secrets. Generated on first deployment and stored in Key Vault; the scripts
// read them back and pass the same values on every later deployment.
@secure()
param postgresAdminPassword string = newGuid()
@secure()
param jwtKey string = newGuid()
@description('Shared key of X-Telemetry-Key (web host -> api/Telemetry/batch, server-attributed errors). Generated like jwtKey.')
@secure()
param telemetryIngestKey string = newGuid()
param jwtIssuer string = 'SPIC_API'
param jwtAudience string = 'SPIC_API_USERS'
@description('Lifetime of a login token in minutes.')
param jwtExpiryMinutes int = 60
@description('Password of the admin Data Explorer page. Empty = the page stays disabled.')
@secure()
param dataExplorerPassword string = ''
@secure()
param ifmsDeviceKey string = ''
@secure()
param ifmsAutomationKey string = ''
@description('Connection string of the IFMS automation database (stays on the VPS). Empty = API falls back to its own database.')
@secure()
param ifmsConnectionString string = ''
@description('Public URL the browser uses to reach the API. Empty = the API container app FQDN.')
param webApiBaseUrl string = ''
@description('Custom domain bindings already on the apps (name, certificateId, bindingType). Passed by deploy.ps1 so a template run does not remove them.')
param apiCustomDomains array = []
param webCustomDomains array = []
@description('Use an external PostgreSQL (e.g. the VPS) instead of the Azure server. Empty = Azure server.')
@secure()
param databaseConnectionString string = ''

// Farmer portal (docs/farmer-portal.md "Hardening (final fix wave)"). Every value is optional: empty = the env
// entry is not added at all, so a deploy without them produces exactly today's apps. Secrets go to Key Vault on
// the first deploy that passes them; deploy/azure/common.ps1 reads them back on every later deploy.
@description('Farmer portal: shared key the web host sends with the browser IP on OTP requests (FarmerPortal__TrustedClientKey). Same value on API and web.')
@secure()
param farmerTrustedClientKey string = ''
@description('Farmer portal: pepper of the OTP hash (FarmerPortal__OtpPepper).')
@secure()
param farmerOtpPepper string = ''
@description('Farmer portal: SMS provider for OTP (Sms__Provider). Msg91 sends real SMS; empty keeps the Log provider (prod answers 503).')
param smsProvider string = ''
@description('Farmer portal: Msg91 auth key (Sms__Msg91__AuthKey).')
@secure()
param msg91AuthKey string = ''
@description('Farmer portal: Msg91 DLT flow template id (Sms__Msg91__TemplateId); its OTP variable must be named otp.')
param msg91TemplateId string = ''
@description('Farmer portal: optional 6-letter DLT sender id (Sms__Msg91__SenderId).')
param msg91SenderId string = ''
@description('Anthropic API key for SPIC AI (library and farmer assistants, leaf check): Assistant__AnthropicApiKey.')
@secure()
param anthropicApiKey string = ''
@description('Farmer portal: Open-Meteo commercial API key (FarmerPortal__WeatherApiKey); set = customer-api.open-meteo.com.')
@secure()
param farmerWeatherApiKey string = ''

@description('Help Desk voice: deploy an Azure AI Speech account (S0, pay per character) and give its key to the API.')
param deploySpeech bool = true
@description('Region of the Speech account; must offer the en-IN, ta-IN, te-IN, mr-IN and hi-IN neural voices.')
param speechLocation string = location

// ---------------------------------------------------------------- names
var envShort = envName == 'prod' ? 'prd' : 'stg'
var suffix = take(uniqueString(resourceGroup().id), 6)
var tags = { app: 'spicone', env: envName, client: 'SPIC' }

var lawName = 'log-spicone-${envShort}'
var appInsightsName = 'appi-spicone-${envShort}'
var vnetName = 'vnet-spicone-${envShort}'
var storageName = 'stspicone${envShort}${suffix}'
var backupStorageName = 'stspiconebk${envShort}${suffix}'
var backupJobName = 'caj-spicone-dbbackup-${envShort}'
var acrName = 'crspicone${envShort}${suffix}'
var uaiName = 'id-spicone-${envShort}'
var kvName = 'kv-spicone-${envShort}-${suffix}'
var pgName = 'pg-spicone-${envShort}-${suffix}'
var caeName = 'cae-spicone-${envShort}'
var apiAppName = 'ca-spicone-api-${envShort}'
var webAppName = 'ca-spicone-web-${envShort}'
var speechName = 'spch-spicone-${envShort}-${suffix}'

var pgAdminLogin = 'spicadmin'
var pgDatabaseName = 'spicone'

// Azure Files shares mounted into the apps. Quota is a ceiling, not reserved space;
// standard shares bill on used capacity only.
var shares = [
  'api-uploads'      // SpicAPI/Uploads       (dealer registration documents, sample downloads)
  'api-webuploads'   // SpicAPI/wwwroot/uploads (logistics files)
  'api-keys'         // API data-protection key ring
  'api-private'      // SpicAPI/PrivateUploads (farmer leaf photos: owner-only, no generic file route serves this root)
  'web-keys'         // Web data-protection key ring
]
var shareQuotaGb = {
  'api-uploads': 100
  'api-webuploads': 100
  'api-keys': 1
  'api-private': 50
  'web-keys': 1
}

// ---------------------------------------------------------------- logs
resource law 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: lawName
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: logRetentionDays
  }
}

// Application Insights (workspace-based, on the workspace above): the engineers' deep view
// (dependencies, live metrics, traces). Both container apps get its connection string; the API and
// the web host switch the SDK on only when APPLICATIONINSIGHTS_CONNECTION_STRING is set.
resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: appInsightsName
  location: location
  tags: tags
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: law.id
    IngestionMode: 'LogAnalytics'
  }
}

// ---------------------------------------------------------------- network
resource vnet 'Microsoft.Network/virtualNetworks@2024-01-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: ['10.20.0.0/16'] }
    subnets: [
      {
        name: 'aca'
        properties: {
          addressPrefix: '10.20.0.0/23'
          delegations: [
            { name: 'aca', properties: { serviceName: 'Microsoft.App/environments' } }
          ]
        }
      }
    ]
  }
}

// ---------------------------------------------------------------- storage
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageName
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
    allowSharedKeyAccess: true // Container Apps environment storage mounts use the account key
  }
}

resource fileService 'Microsoft.Storage/storageAccounts/fileServices@2023-05-01' = {
  parent: storage
  name: 'default'
  properties: {
    // A deleted share (uploads, key rings) can be undeleted for this long.
    shareDeleteRetentionPolicy: { enabled: true, days: fileShareSoftDeleteDays }
  }
}

resource fileShares 'Microsoft.Storage/storageAccounts/fileServices/shares@2023-05-01' = [for share in shares: {
  parent: fileService
  name: share
  properties: { shareQuota: shareQuotaGb[share], accessTier: 'TransactionOptimized' }
}]

// ---------------------------------------------------------------- database dump copies
// The nightly job (below, with the apps) writes a pg_dump into this account: a copy of the
// database that lives outside the PostgreSQL server and its automated backups. Dumps are
// cold blobs, expire by lifecycle rule, and deleted blobs stay recoverable for two weeks.
// In prod the account carries a delete lock so `az group delete` cannot take the copies with it.
resource backupStorage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: backupStorageName
  location: location
  tags: union(tags, { component: 'db-backup' })
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    accessTier: 'Cool'
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
    allowSharedKeyAccess: false // the job and the developers write/read with Entra identities
  }
}

resource backupBlobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: backupStorage
  name: 'default'
  properties: {
    deleteRetentionPolicy: { enabled: true, days: 14 }
    containerDeleteRetentionPolicy: { enabled: true, days: 14 }
  }
}

resource backupContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: backupBlobService
  name: 'pg-dumps'
  properties: { publicAccess: 'None' }
}

resource backupLifecycle 'Microsoft.Storage/storageAccounts/managementPolicies@2023-05-01' = {
  parent: backupStorage
  name: 'default'
  properties: {
    policy: {
      rules: [
        {
          name: 'expire-dumps'
          enabled: true
          type: 'Lifecycle'
          definition: {
            filters: { blobTypes: ['blockBlob'], prefixMatch: ['pg-dumps/'] }
            actions: { baseBlob: { delete: { daysAfterModificationGreaterThan: backupDumpRetentionDays } } }
          }
        }
      ]
    }
  }
}

resource backupLock 'Microsoft.Authorization/locks@2020-05-01' = if (envName == 'prod') {
  name: 'keep-db-dumps'
  scope: backupStorage
  properties: {
    level: 'CanNotDelete'
    notes: 'Nightly database dump copies. Remove this lock on purpose before deleting the account or the resource group.'
  }
}

// ---------------------------------------------------------------- registry + identity
resource acr 'Microsoft.ContainerRegistry/registries@2023-07-01' = {
  name: acrName
  location: location
  tags: tags
  sku: { name: 'Basic' }
  properties: { adminUserEnabled: false }
}

resource uai 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: uaiName
  location: location
  tags: tags
}

var acrPullRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
var blobDataContributorRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
var kvSecretsUserRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
var kvSecretsOfficerRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7')

resource acrPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(acr.id, uai.id, 'acrpull')
  scope: acr
  properties: {
    roleDefinitionId: acrPullRoleId
    principalId: uai.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// The dump job writes blobs with the same identity the apps use.
resource backupWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(backupStorage.id, uai.id, 'blob-data-contributor')
  scope: backupStorage
  properties: {
    roleDefinitionId: blobDataContributorRoleId
    principalId: uai.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ---------------------------------------------------------------- key vault
resource kv 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: kvName
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    enablePurgeProtection: keyVaultPurgeProtection ? true : null
    publicNetworkAccess: 'Enabled'
  }
}

resource kvSecretsUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(kv.id, uai.id, 'kv-secrets-user')
  scope: kv
  properties: {
    roleDefinitionId: kvSecretsUserRoleId
    principalId: uai.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource kvSecretsOfficer 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(deployerObjectId)) {
  name: guid(kv.id, deployerObjectId, 'kv-secrets-officer')
  scope: kv
  properties: {
    roleDefinitionId: kvSecretsOfficerRoleId
    principalId: deployerObjectId
    principalType: 'User'
  }
}

// ---------------------------------------------------------------- postgresql
resource pg 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: pgName
  location: location
  tags: tags
  sku: { name: postgresSku, tier: postgresTier }
  properties: {
    version: postgresVersion
    administratorLogin: pgAdminLogin
    administratorLoginPassword: postgresAdminPassword
    storage: { storageSizeGB: postgresStorageGb, autoGrow: 'Enabled' }
    backup: { backupRetentionDays: postgresBackupRetentionDays, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: postgresHaMode }
    network: { publicNetworkAccess: 'Enabled' }
    authConfig: { passwordAuth: 'Enabled', activeDirectoryAuth: 'Disabled' }
  }
}

resource pgDb 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: pg
  name: pgDatabaseName
  properties: { charset: 'UTF8', collation: 'en_US.utf8' }
}

// Lets the container apps (Azure-internal traffic) reach the server.
resource pgFwAzure 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {
  parent: pg
  name: 'AllowAzureServices'
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
}

resource pgFwClient 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = if (!empty(clientIp)) {
  parent: pg
  name: 'AdminClient'
  properties: { startIpAddress: clientIp, endIpAddress: clientIp }
}

var azureDbConnectionString = 'Host=${pg.properties.fullyQualifiedDomainName};Port=5432;Database=${pgDatabaseName};Username=${pgAdminLogin};Password=${postgresAdminPassword};SSL Mode=Require;Trust Server Certificate=true;Include Error Detail=true'
var dbConnectionString = empty(databaseConnectionString) ? azureDbConnectionString : databaseConnectionString

// ---------------------------------------------------------------- secrets
resource secretPgPassword 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'postgres-admin-password'
  properties: { value: postgresAdminPassword }
}

resource secretDbConnection 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'db-connection'
  properties: { value: dbConnectionString }
}

// Kept separately so later deployments keep using the override until it is cleared.
resource secretDbOverride 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(databaseConnectionString)) {
  parent: kv
  name: 'db-connection-override'
  properties: { value: databaseConnectionString }
}

resource secretAzureDbConnection 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'db-connection-azure'
  properties: { value: azureDbConnectionString }
}

resource secretJwtKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'jwt-key'
  properties: { value: jwtKey }
}

resource secretTelemetryIngestKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'telemetry-ingest-key'
  properties: { value: telemetryIngestKey }
}

resource secretIfmsDeviceKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(ifmsDeviceKey)) {
  parent: kv
  name: 'ifms-device-key'
  properties: { value: ifmsDeviceKey }
}

resource secretIfmsAutomationKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(ifmsAutomationKey)) {
  parent: kv
  name: 'ifms-automation-key'
  properties: { value: ifmsAutomationKey }
}

resource secretDataExplorerPassword 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(dataExplorerPassword)) {
  parent: kv
  name: 'data-explorer-password'
  properties: { value: dataExplorerPassword }
}

resource secretIfmsConnection 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(ifmsConnectionString)) {
  parent: kv
  name: 'ifms-connection'
  properties: { value: ifmsConnectionString }
}

// Farmer portal secrets (optional).
resource secretFarmerTrustedClientKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(farmerTrustedClientKey)) {
  parent: kv
  name: 'farmer-trusted-client-key'
  properties: { value: farmerTrustedClientKey }
}

resource secretFarmerOtpPepper 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(farmerOtpPepper)) {
  parent: kv
  name: 'farmer-otp-pepper'
  properties: { value: farmerOtpPepper }
}

resource secretMsg91AuthKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(msg91AuthKey)) {
  parent: kv
  name: 'msg91-auth-key'
  properties: { value: msg91AuthKey }
}

resource secretAnthropicApiKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(anthropicApiKey)) {
  parent: kv
  name: 'assistant-anthropic-key'
  properties: { value: anthropicApiKey }
}

resource secretFarmerWeatherApiKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(farmerWeatherApiKey)) {
  parent: kv
  name: 'farmer-weather-key'
  properties: { value: farmerWeatherApiKey }
}

// ---------------------------------------------------------------- Help Desk voice (Azure AI Speech)
// Text to speech for the Help Desk Listen button. The API generates each clip once and saves it
// under Uploads/Help/audio, so this is billed only for new or changed guide text.
resource speech 'Microsoft.CognitiveServices/accounts@2024-10-01' = if (deploySpeech) {
  name: speechName
  location: speechLocation
  tags: tags
  kind: 'SpeechServices'
  sku: { name: 'S0' }
  properties: {
    customSubDomainName: speechName
    publicNetworkAccess: 'Enabled'
  }
}

resource secretHelpSpeechKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (deploySpeech) {
  parent: kv
  name: 'help-speech-key'
  // Deployed only together with the Speech account (same condition), so it always exists here.
  properties: { value: speech!.listKeys().key1 }
}

// ---------------------------------------------------------------- container apps environment
resource cae 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: caeName
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: law.properties.customerId
        sharedKey: law.listKeys().primarySharedKey
      }
    }
    vnetConfiguration: {
      infrastructureSubnetId: vnet.properties.subnets[0].id
      internal: false
    }
    workloadProfiles: [
      { name: 'Consumption', workloadProfileType: 'Consumption' }
    ]
    zoneRedundant: zoneRedundant
  }
}

resource caeStorages 'Microsoft.App/managedEnvironments/storages@2024-03-01' = [for (share, i) in shares: {
  parent: cae
  name: share
  properties: {
    azureFile: {
      accountName: storage.name
      accountKey: storage.listKeys().keys[0].value
      shareName: share
      accessMode: 'ReadWrite'
    }
  }
  dependsOn: [fileShares[i]]
}]

// ---------------------------------------------------------------- container apps
var probes = [
  { type: 'Startup', httpGet: { path: '/health', port: 8080 }, initialDelaySeconds: 5, periodSeconds: 5, failureThreshold: 30 }
  { type: 'Readiness', httpGet: { path: '/health', port: 8080 }, initialDelaySeconds: 5, periodSeconds: 10, failureThreshold: 3 }
  { type: 'Liveness', httpGet: { path: '/health', port: 8080 }, initialDelaySeconds: 15, periodSeconds: 30, failureThreshold: 3 }
]

var apiSecretsBase = [
  { name: 'db-connection', keyVaultUrl: secretDbConnection.properties.secretUri, identity: uai.id }
  { name: 'jwt-key', keyVaultUrl: secretJwtKey.properties.secretUri, identity: uai.id }
  { name: 'telemetry-ingest-key', keyVaultUrl: secretTelemetryIngestKey.properties.secretUri, identity: uai.id }
]
// Optional secrets are addressed by name under the vault URI so the template never
// dereferences a conditionally-deployed resource.
var apiSecretsIfms = concat(
  empty(ifmsDeviceKey) ? [] : [{ name: 'ifms-device-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/ifms-device-key', identity: uai.id }],
  empty(ifmsAutomationKey) ? [] : [{ name: 'ifms-automation-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/ifms-automation-key', identity: uai.id }],
  empty(ifmsConnectionString) ? [] : [{ name: 'ifms-connection', keyVaultUrl: '${kv.properties.vaultUri}secrets/ifms-connection', identity: uai.id }],
  empty(dataExplorerPassword) ? [] : [{ name: 'data-explorer-password', keyVaultUrl: '${kv.properties.vaultUri}secrets/data-explorer-password', identity: uai.id }]
)

var apiEnvBase = [
  { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
  { name: 'ConnectionStrings__DefaultConnection', secretRef: 'db-connection' }
  { name: 'Jwt__Key', secretRef: 'jwt-key' }
  { name: 'Jwt__Issuer', value: jwtIssuer }
  { name: 'Jwt__Audience', value: jwtAudience }
  { name: 'Jwt__ExpiryMinutes', value: string(jwtExpiryMinutes) }
  { name: 'DataProtection__KeysPath', value: '/app/keys' }
  // Metrics & error telemetry (docs/metrics-telemetry-plan.md section 6).
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
  { name: 'Telemetry__IngestKey', secretRef: 'telemetry-ingest-key' }
  // Cost controls (Dec 2026). EF Core logged every SQL command at Information, which was nearly
  // all of the Log Analytics ingestion.
  { name: 'Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command', value: 'Warning' }
  // The appsettings file watcher registers every folder under /app on start, including the
  // mounted Azure Files shares; each replica start cost tens of thousands of share operations.
  { name: 'DOTNET_hostBuilder__reloadConfigOnChange', value: 'false' }
]
var apiEnvIfms = concat(
  empty(ifmsDeviceKey) ? [] : [{ name: 'IfmsAutomation__DeviceKey', secretRef: 'ifms-device-key' }],
  empty(ifmsAutomationKey) ? [] : [{ name: 'IfmsAutomation__AutomationKey', secretRef: 'ifms-automation-key' }],
  empty(ifmsConnectionString) ? [] : [{ name: 'ConnectionStrings__IfmsConnection', secretRef: 'ifms-connection' }],
  empty(dataExplorerPassword) ? [] : [{ name: 'DataExplorer__Password', secretRef: 'data-explorer-password' }]
)
// Farmer portal (optional; addressed by name like the IFMS secrets).
var apiSecretsFarmer = concat(
  empty(farmerTrustedClientKey) ? [] : [{ name: 'farmer-trusted-client-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/farmer-trusted-client-key', identity: uai.id }],
  empty(farmerOtpPepper) ? [] : [{ name: 'farmer-otp-pepper', keyVaultUrl: '${kv.properties.vaultUri}secrets/farmer-otp-pepper', identity: uai.id }],
  empty(msg91AuthKey) ? [] : [{ name: 'msg91-auth-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/msg91-auth-key', identity: uai.id }],
  empty(anthropicApiKey) ? [] : [{ name: 'assistant-anthropic-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/assistant-anthropic-key', identity: uai.id }],
  empty(farmerWeatherApiKey) ? [] : [{ name: 'farmer-weather-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/farmer-weather-key', identity: uai.id }]
)
var apiEnvFarmer = concat(
  empty(farmerTrustedClientKey) ? [] : [{ name: 'FarmerPortal__TrustedClientKey', secretRef: 'farmer-trusted-client-key' }],
  empty(farmerOtpPepper) ? [] : [{ name: 'FarmerPortal__OtpPepper', secretRef: 'farmer-otp-pepper' }],
  empty(smsProvider) ? [] : [{ name: 'Sms__Provider', value: smsProvider }],
  empty(msg91AuthKey) ? [] : [{ name: 'Sms__Msg91__AuthKey', secretRef: 'msg91-auth-key' }],
  empty(msg91TemplateId) ? [] : [{ name: 'Sms__Msg91__TemplateId', value: msg91TemplateId }],
  empty(msg91SenderId) ? [] : [{ name: 'Sms__Msg91__SenderId', value: msg91SenderId }],
  empty(anthropicApiKey) ? [] : [{ name: 'Assistant__AnthropicApiKey', secretRef: 'assistant-anthropic-key' }],
  empty(farmerWeatherApiKey) ? [] : [{ name: 'FarmerPortal__WeatherApiKey', secretRef: 'farmer-weather-key' }]
)
var webSecretsFarmer = empty(farmerTrustedClientKey) ? [] : [{ name: 'farmer-trusted-client-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/farmer-trusted-client-key', identity: uai.id }]
var webEnvFarmer = empty(farmerTrustedClientKey) ? [] : [{ name: 'FarmerPortal__TrustedClientKey', secretRef: 'farmer-trusted-client-key' }]
var apiSecretsHelp = deploySpeech
  ? [{ name: 'help-speech-key', keyVaultUrl: '${kv.properties.vaultUri}secrets/help-speech-key', identity: uai.id }]
  : []
var apiEnvHelp = deploySpeech
  ? [
      { name: 'Help__SpeechKey', secretRef: 'help-speech-key' }
      { name: 'Help__SpeechRegion', value: speechLocation }
    ]
  : []

resource apiApp 'Microsoft.App/containerApps@2024-03-01' = if (deployApps) {
  name: apiAppName
  location: location
  tags: union(tags, { component: 'api' })
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${uai.id}': {} }
  }
  properties: {
    managedEnvironmentId: cae.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        customDomains: apiCustomDomains
      }
      registries: [
        { server: acr.properties.loginServer, identity: uai.id }
      ]
      secrets: concat(apiSecretsBase, apiSecretsIfms, apiSecretsHelp, apiSecretsFarmer)
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: { cpu: json(apiCpu), memory: apiMemory }
          env: concat(apiEnvBase, apiEnvIfms, apiEnvHelp, apiEnvFarmer)
          probes: probes
          volumeMounts: [
            { volumeName: 'uploads', mountPath: '/app/Uploads' }
            { volumeName: 'private', mountPath: '/app/PrivateUploads' }
            { volumeName: 'webuploads', mountPath: '/app/wwwroot/uploads' }
            { volumeName: 'keys', mountPath: '/app/keys' }
          ]
        }
      ]
      scale: {
        minReplicas: apiMinReplicas
        maxReplicas: apiMaxReplicas
        rules: [
          { name: 'http-concurrency', http: { metadata: { concurrentRequests: string(httpConcurrency) } } }
        ]
      }
      volumes: [
        { name: 'uploads', storageType: 'AzureFile', storageName: 'api-uploads' }
        { name: 'private', storageType: 'AzureFile', storageName: 'api-private' }
        { name: 'webuploads', storageType: 'AzureFile', storageName: 'api-webuploads' }
        { name: 'keys', storageType: 'AzureFile', storageName: 'api-keys' }
      ]
    }
  }
  dependsOn: [acrPull, kvSecretsUser, caeStorages, secretIfmsDeviceKey, secretIfmsAutomationKey, secretIfmsConnection, secretDataExplorerPassword, secretFarmerTrustedClientKey, secretFarmerOtpPepper, secretMsg91AuthKey, secretAnthropicApiKey, secretFarmerWeatherApiKey]
}

var apiBaseUrl = !empty(webApiBaseUrl) ? webApiBaseUrl : (deployApps ? 'https://${apiApp.properties.configuration.ingress.fqdn}/' : '')

resource webApp 'Microsoft.App/containerApps@2024-03-01' = if (deployApps) {
  name: webAppName
  location: location
  tags: union(tags, { component: 'web' })
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${uai.id}': {} }
  }
  properties: {
    managedEnvironmentId: cae.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        // Blazor Server keeps a live circuit per browser tab; the same replica must
        // serve every request of that circuit.
        stickySessions: { affinity: 'sticky' }
        customDomains: webCustomDomains
      }
      registries: [
        { server: acr.properties.loginServer, identity: uai.id }
      ]
      secrets: concat([
        { name: 'telemetry-ingest-key', keyVaultUrl: secretTelemetryIngestKey.properties.secretUri, identity: uai.id }
      ], webSecretsFarmer)
    }
    template: {
      containers: [
        {
          name: 'web'
          image: webImage
          resources: { cpu: json(webCpu), memory: webMemory }
          env: concat([
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'DetailedErrors', value: 'false' }
            { name: 'ApiBaseUrl', value: apiBaseUrl }
            { name: 'DataProtection__KeysPath', value: '/app/keys' }
            // Metrics & error telemetry: App Insights + the key its logger provider posts with.
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
            { name: 'Telemetry__IngestKey', secretRef: 'telemetry-ingest-key' }
          ], webEnvFarmer)
          probes: probes
          volumeMounts: [
            { volumeName: 'keys', mountPath: '/app/keys' }
          ]
        }
      ]
      scale: {
        minReplicas: webMinReplicas
        maxReplicas: webMaxReplicas
        rules: [
          { name: 'http-concurrency', http: { metadata: { concurrentRequests: string(httpConcurrency) } } }
        ]
      }
      volumes: [
        { name: 'keys', storageType: 'AzureFile', storageName: 'web-keys' }
      ]
    }
  }
  dependsOn: [acrPull, kvSecretsUser, caeStorages, secretFarmerTrustedClientKey]
}

// ---------------------------------------------------------------- nightly database dump job
// Runs deploy/azure/backup/backup.sh on the schedule: pg_dump of the Azure server into the
// backup storage account. Always dumps the Azure server, even while db-connection-override
// points the API at an external database.
resource backupJob 'Microsoft.App/jobs@2024-03-01' = if (deployApps && !empty(backupImage)) {
  name: backupJobName
  location: location
  tags: union(tags, { component: 'db-backup' })
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${uai.id}': {} }
  }
  properties: {
    environmentId: cae.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Schedule'
      scheduleTriggerConfig: { cronExpression: backupCron, parallelism: 1, replicaCompletionCount: 1 }
      replicaTimeout: 3600
      replicaRetryLimit: 1
      registries: [
        { server: acr.properties.loginServer, identity: uai.id }
      ]
      secrets: [
        { name: 'pg-password', keyVaultUrl: secretPgPassword.properties.secretUri, identity: uai.id }
      ]
    }
    template: {
      containers: [
        {
          name: 'backup'
          image: backupImage
          // 1 vCPU gives 4 GiB of ephemeral disk for the dump file before upload.
          resources: { cpu: json('1'), memory: '2Gi' }
          env: [
            { name: 'PGHOST', value: pg.properties.fullyQualifiedDomainName }
            { name: 'PGUSER', value: pgAdminLogin }
            { name: 'PGDATABASE', value: pgDatabaseName }
            { name: 'PGPASSWORD', secretRef: 'pg-password' }
            { name: 'STORAGE_ACCOUNT', value: backupStorage.name }
            { name: 'CONTAINER', value: backupContainer.name }
            { name: 'AZURE_CLIENT_ID', value: uai.properties.clientId }
          ]
        }
      ]
    }
  }
  dependsOn: [acrPull, kvSecretsUser, backupWriter]
}

// ---------------------------------------------------------------- outputs
output resourceGroupName string = resourceGroup().name
output acrName string = acr.name
output acrLoginServer string = acr.properties.loginServer
output keyVaultName string = kv.name
output storageAccountName string = storage.name
output backupStorageAccountName string = backupStorage.name
output backupJobName string = backupJobName
output postgresServerName string = pg.name
output postgresFqdn string = pg.properties.fullyQualifiedDomainName
output postgresDatabase string = pgDatabaseName
output postgresAdminLogin string = pgAdminLogin
output environmentName string = cae.name
output logAnalyticsName string = law.name
output appInsightsName string = appInsights.name
output apiAppName string = apiAppName
output webAppName string = webAppName
output speechName string = deploySpeech ? speechName : ''
output apiFqdn string = deployApps ? apiApp.properties.configuration.ingress.fqdn : ''
output webFqdn string = deployApps ? webApp.properties.configuration.ingress.fqdn : ''
