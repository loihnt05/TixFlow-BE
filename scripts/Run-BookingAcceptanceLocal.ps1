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
