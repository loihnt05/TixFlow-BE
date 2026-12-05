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
