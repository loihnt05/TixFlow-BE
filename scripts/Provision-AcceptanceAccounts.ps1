[CmdletBinding()]
param([string]$CredentialsPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$connection = & docker compose -p tixflow-acceptance exec -T api printenv ConnectionStrings__Postgres 2>$null
if ($LASTEXITCODE -ne 0 -or $connection -notmatch '(?i)(?:^|;)Database=tixflow_acceptance(?:;|$)') {
    throw 'The isolated tixflow-acceptance API must be running against tixflow_acceptance.'
}
$envFile = Join-Path $repo '.env'
if (-not (Test-Path -LiteralPath $envFile)) { throw 'Local .env is required for the isolated Keycloak admin account.' }

$settings = @{}
foreach ($line in Get-Content -LiteralPath $envFile) {
    if ($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)=(.*)$') {
        $value = $Matches[2].Trim()
        if ($value.Length -ge 2 -and (($value[0] -eq '"' -and $value[-1] -eq '"') -or
            ($value[0] -eq "'" -and $value[-1] -eq "'"))) { $value = $value.Substring(1, $value.Length - 2) }
        $settings[$Matches[1]] = $value
    }
}
$adminName = [string]$settings['KEYCLOAK_ADMIN_USERNAME']
$adminPassword = [string]$settings['KEYCLOAK_ADMIN_PASSWORD']
if (-not $adminName -or -not $adminPassword) { throw 'Keycloak admin credentials are missing from local .env.' }

$keycloak = 'http://localhost:8180'
$api = 'http://localhost:8080'
$realmApi = "$keycloak/admin/realms/tixflow"
function Get-AdminHeaders {
    $adminLogin = Invoke-RestMethod -Method Post -Uri "$keycloak/realms/master/protocol/openid-connect/token" `
        -ContentType 'application/x-www-form-urlencoded' -Body @{
            grant_type = 'password'; client_id = 'admin-cli'; username = $adminName; password = $adminPassword
        } -TimeoutSec 15
    return @{ Authorization = "Bearer $($adminLogin.access_token)" }
}
$headers = Get-AdminHeaders
$clientResponse = Invoke-RestMethod -Method Get -Uri "$realmApi/clients?clientId=tixflow-dev-login" `
    -Headers $headers -TimeoutSec 15
$clients = @($clientResponse | Where-Object { $null -ne $_ })
if ($clients.Count -eq 0) {
    $realmConfig = Get-Content -LiteralPath (Join-Path $repo 'infrastructure/keycloak/tixflow-realm.json') `
        -Raw | ConvertFrom-Json
    $client = @($realmConfig.clients | Where-Object clientId -eq 'tixflow-dev-login')
    if ($client.Count -ne 1) { throw 'Source realm does not define exactly one development login client.' }
    Invoke-RestMethod -Method Post -Uri "$realmApi/clients" -Headers $headers `
        -ContentType 'application/json' -Body ($client[0] | ConvertTo-Json -Depth 12) `
        -TimeoutSec 15 | Out-Null
    Write-Host 'Added the source-defined development login client to the isolated realm.'
    $clientResponse = Invoke-RestMethod -Method Get -Uri "$realmApi/clients?clientId=tixflow-dev-login" `
        -Headers $headers -TimeoutSec 15
    $clients = @($clientResponse | Where-Object { $null -ne $_ })
}
if ($clients.Count -ne 1 -or -not $clients[0].publicClient -or
    -not $clients[0].directAccessGrantsEnabled -or -not $clients[0].enabled) {
    throw 'The existing development login client does not match the expected public direct-grant settings.'
}
$existingResponse = Invoke-RestMethod -Method Get -Uri "$realmApi/users?max=100" -Headers $headers -TimeoutSec 15
$existing = @($existingResponse | Where-Object { $null -ne $_ })
$names = @('acceptance-customer-a', 'acceptance-customer-b', 'acceptance-organizer-a',
    'acceptance-organizer-b', 'acceptance-admin')
if (-not $CredentialsPath -and @($existing | Where-Object {
    $_.PSObject.Properties['email'] -and $_.email -in @($names | ForEach-Object { "${_}@example.invalid" })
}).Count -gt 0) { throw 'Acceptance users already exist; supply the original ignored credentials file to resume.' }

$roles = @{}
foreach ($name in @('Customer', 'Organizer', 'Admin', 'default-roles-tixflow')) {
    $roles[$name] = Invoke-RestMethod -Method Get -Uri "$realmApi/roles/$name" -Headers $headers -TimeoutSec 15
}
$headers = Get-AdminHeaders
$scopeUri = "$realmApi/clients/$($clients[0].id)/scope-mappings/realm"
$scopeResponse = Invoke-RestMethod -Method Get -Uri $scopeUri -Headers $headers -TimeoutSec 15
$scoped = @($scopeResponse | Where-Object { $null -ne $_ })
$missingScopes = @('Customer', 'Organizer', 'Admin') | Where-Object {
    $name = $_
    @($scoped | Where-Object { $_.name -eq $name }).Count -eq 0
}
if ($missingScopes.Count -gt 0) {
    $body = ConvertTo-Json -InputObject @($missingScopes | ForEach-Object { $roles[$_] }) -Depth 6
    Invoke-RestMethod -Method Post -Uri $scopeUri -Headers $headers `
        -ContentType 'application/json' -Body $body -TimeoutSec 15 | Out-Null
    Write-Host 'Applied the source-defined application role scopes to the local login client.'
}
$accounts = @(
    @{ label = 'customerA'; username = $names[0]; role = 'Customer' },
    @{ label = 'customerB'; username = $names[1]; role = 'Customer' },
    @{ label = 'organizerA'; username = $names[2]; role = 'Organizer' },
    @{ label = 'organizerB'; username = $names[3]; role = 'Organizer' },
    @{ label = 'admin'; username = $names[4]; role = 'Admin' }
)
if ($CredentialsPath) {
    $credentialsPath = (Resolve-Path -LiteralPath $CredentialsPath).Path
    $accounts = @(Get-Content -LiteralPath $credentialsPath -Raw | ConvertFrom-Json -AsHashtable)
    if ($accounts.Count -ne 5 -or @($accounts | Where-Object {
        $_.label -notin @('customerA','customerB','organizerA','organizerB','admin') -or
        $_.email -ne "$($_.username)@example.invalid" -or -not $_.password
    }).Count -gt 0) { throw 'Credentials file does not contain the five expected acceptance accounts.' }
}
else {
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ',
        [System.Globalization.CultureInfo]::InvariantCulture)
    $privateDir = Join-Path $repo "artifacts/acceptance/private-accounts-$stamp"
    New-Item -ItemType Directory -Path $privateDir -Force | Out-Null
    foreach ($account in $accounts) {
        $bytes = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(24)
        $account.password = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        $account.email = "$($account.username)@example.invalid"
    }
    $credentialsPath = Join-Path $privateDir 'credentials.json'
    $accounts | Select-Object label,username,email,role,password |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $credentialsPath -Encoding utf8
}

foreach ($account in $accounts) {
    $headers = Get-AdminHeaders
    $foundResponse = Invoke-RestMethod -Method Get `
        -Uri "$realmApi/users?email=$([uri]::EscapeDataString($account.email))&exact=true" `
        -Headers $headers -TimeoutSec 15
    $found = @($foundResponse | Where-Object { $null -ne $_ })
    if ($found.Count -eq 0) {
        $user = [ordered]@{
            username = $account.email; email = $account.email; enabled = $true; emailVerified = $true
            firstName = 'Acceptance'; lastName = $account.label
            credentials = @(@{ type = 'password'; value = $account.password; temporary = $false })
        }
        Invoke-RestMethod -Method Post -Uri "$realmApi/users" -Headers $headers `
            -ContentType 'application/json' -Body ($user | ConvertTo-Json -Depth 5) -TimeoutSec 15 | Out-Null
        $foundResponse = Invoke-RestMethod -Method Get `
            -Uri "$realmApi/users?email=$([uri]::EscapeDataString($account.email))&exact=true" `
            -Headers $headers -TimeoutSec 15
        $found = @($foundResponse | Where-Object { $null -ne $_ })
    }
    if ($found.Count -ne 1 -or $found[0].email -ne $account.email) {
        throw "Could not identify $($account.label) by email."
    }
    $account.id = [string]$found[0].id
    $mappingUri = "$realmApi/users/$($account.id)/role-mappings/realm"
    $directResponse = Invoke-RestMethod -Method Get -Uri $mappingUri -Headers $headers -TimeoutSec 15
    $direct = @($directResponse | Where-Object { $null -ne $_ })
    if ($account.role -ne 'Customer' -and
        @($direct | Where-Object { $_.name -eq 'default-roles-tixflow' }).Count -gt 0) {
        $default = ConvertTo-Json -InputObject @($roles['default-roles-tixflow']) -Depth 6
        Invoke-RestMethod -Method Delete -Uri $mappingUri -Headers $headers `
            -ContentType 'application/json' -Body $default -TimeoutSec 15 | Out-Null
    }
    if (@($direct | Where-Object { $_.name -eq $account.role }).Count -eq 0) {
        $role = ConvertTo-Json -InputObject @($roles[$account.role]) -Depth 6
        Invoke-RestMethod -Method Post -Uri $mappingUri -Headers $headers `
            -ContentType 'application/json' -Body $role -TimeoutSec 15 | Out-Null
    }
    Write-Host "Configured $($account.label) with $($account.role) role."
}

$tokenVariables = @{
    customerA = 'TIXFLOW_CUSTOMER_A_TOKEN'; customerB = 'TIXFLOW_CUSTOMER_B_TOKEN'
    organizerA = 'TIXFLOW_ORGANIZER_A_TOKEN'; organizerB = 'TIXFLOW_ORGANIZER_B_TOKEN'
    admin = 'TIXFLOW_ADMIN_TOKEN'
}
$previous = @{}
try {
    foreach ($account in $accounts) {
        $login = Invoke-RestMethod -Method Post -Uri "$api/api/v1/auth/login" `
            -ContentType 'application/json' -Body (@{
                usernameOrEmail = $account.email; password = $account.password
            } | ConvertTo-Json) -TimeoutSec 20
        if (@($login.user.roles).Count -ne 1 -or $login.user.roles[0] -ne $account.role) {
            throw "Unexpected application role for $($account.label)."
        }
        $variable = $tokenVariables[$account.label]
        $previous[$variable] = [Environment]::GetEnvironmentVariable($variable)
        [Environment]::SetEnvironmentVariable($variable, $login.accessToken)
    }
    & (Join-Path $PSScriptRoot 'Test-AcceptanceAccounts.ps1') `
        -BaseUrl $api -ExpectedIssuer "$keycloak/realms/tixflow"
    & (Join-Path $PSScriptRoot 'Test-AcceptanceAuthAccess.ps1') -BaseUrl $api
}
finally {
    foreach ($variable in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($variable, $previous[$variable])
    }
}
Write-Host "Test credentials (ignored by Git): $credentialsPath"
