[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('purchase', 'cancel', 'failed', 'timeout')][string]$Scenario,
    [Parameter(Mandatory)][string]$CredentialsPath,
    [Parameter(Mandatory)][guid]$EventId,
    [Parameter(Mandatory)][guid]$SessionId,
    [Parameter(Mandatory)][guid]$TicketTypeId,
    [switch]$CheckIn
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($CheckIn -and $Scenario -ne 'purchase') { throw 'CheckIn requires the purchase scenario.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$connection = & docker compose -p tixflow-acceptance exec -T api printenv ConnectionStrings__Postgres 2>$null
if ($LASTEXITCODE -ne 0 -or $connection -notmatch '(?i)(?:^|;)Database=tixflow_acceptance(?:;|$)') {
    throw 'The isolated tixflow-acceptance API must be running against tixflow_acceptance.'
}
$credentialsPath = (Resolve-Path -LiteralPath $CredentialsPath).Path
$privateRoot = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts/acceptance'))
if (-not $credentialsPath.StartsWith($privateRoot + [IO.Path]::DirectorySeparatorChar,
    [StringComparison]::OrdinalIgnoreCase)) {
    throw 'CredentialsPath must be inside the Git-ignored artifacts/acceptance directory.'
}
$accounts = @(Get-Content -LiteralPath $credentialsPath -Raw | ConvertFrom-Json)
$variables = [ordered]@{
    customerA = 'TIXFLOW_CUSTOMER_A_TOKEN'
    customerB = 'TIXFLOW_CUSTOMER_B_TOKEN'
    organizerA = 'TIXFLOW_ORGANIZER_A_TOKEN'
}
$previous = @{}
try {
    $labels = @('customerA', 'customerB')
    if ($CheckIn) { $labels += 'organizerA' }
    foreach ($label in $labels) {
        $account = @($accounts | Where-Object label -eq $label)
        if ($account.Count -ne 1 -or -not $account[0].email -or -not $account[0].password) {
            throw "Missing local test credentials for $label."
        }
        $login = Invoke-RestMethod -Method Post -Uri 'http://localhost:8080/api/v1/auth/login' `
            -ContentType 'application/json' -Body (@{
                usernameOrEmail = $account[0].email; password = $account[0].password
            } | ConvertTo-Json) -TimeoutSec 20
        $expectedRole = if ($label -eq 'organizerA') { 'Organizer' } else { 'Customer' }
        if (@($login.user.roles).Count -ne 1 -or $login.user.roles[0] -ne $expectedRole) {
            throw "Unexpected role for $label."
        }
        $variable = $variables[$label]
        $previous[$variable] = [Environment]::GetEnvironmentVariable($variable)
        [Environment]::SetEnvironmentVariable($variable, $login.accessToken)
    }
    Push-Location $repo
    try {
        $runnerArgs = @('scripts/Run-BookingAcceptance.mjs', '--execute', '--base-url',
            'http://localhost:8080', '--event', $EventId.ToString(), '--session',
            $SessionId.ToString(), '--ticket', $TicketTypeId.ToString(), '--scenario', $Scenario)
        if ($CheckIn) { $runnerArgs += '--checkin' }
        & node @runnerArgs
        if ($LASTEXITCODE -ne 0) { throw "Booking acceptance $Scenario failed; inspect its report.json." }
    }
    finally { Pop-Location }
}
finally {
    foreach ($variable in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($variable, $previous[$variable])
    }
}
