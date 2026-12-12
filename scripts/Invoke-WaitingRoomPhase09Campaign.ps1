[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateImage,
    [ValidateRange(1,3)][int]$Repetitions = 3,
    [ValidateRange(20,5000)][int]$Arrivals = 5000,
    [ValidateRange(1,1000)][int]$GrantsPerSecond = 25,
    [switch]$Diagnostics
)
$ErrorActionPreference = 'Stop'
if ($Arrivals % 20 -ne 0) { throw 'Arrivals must be divisible by 20.' }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ').ToLowerInvariant()
$campaign = Join-Path $repo "artifacts/waiting-room/phase09-campaign-$stamp"
New-Item -ItemType Directory -Path $campaign -Force | Out-Null
$runs = [System.Collections.Generic.List[object]]::new()
$statusPath = Join-Path $campaign 'status.json'
function Save-Status([string]$State, [string]$ErrorText = '') {
    [ordered]@{
        state=$State; startedUtc=$stamp; candidateImage=$CandidateImage
        arrivals=$Arrivals; grantsPerSecond=$GrantsPerSecond; repetitions=$Repetitions
        diagnosticsEnabled=[bool]$Diagnostics
        runnerSha256=(Get-FileHash (Join-Path $PSScriptRoot 'Invoke-WaitingRoomLoad.ps1')).Hash.ToLowerInvariant()
        runs=@($runs); error=$ErrorText; updatedUtc=[DateTime]::UtcNow.ToString('o')
    } | ConvertTo-Json -Depth 6 | Set-Content $statusPath -Encoding utf8
}
Save-Status 'running'
try {
    for ($pair = 1; $pair -le $Repetitions; $pair++) {
        $modes = if ($pair % 2 -eq 1) { @('Active','Disabled') } else { @('Disabled','Active') }
        foreach ($mode in $modes) {
            $started = [DateTime]::UtcNow
            & (Join-Path $PSScriptRoot 'Invoke-WaitingRoomLoad.ps1') -Profile scale -Mode $mode `
                -Arrivals $Arrivals -GrantsPerSecond $GrantsPerSecond -ApiReplicas 3 `
                -CandidateImage $CandidateImage -Diagnostics:$Diagnostics
            $candidates = @(Get-ChildItem (Join-Path $repo 'artifacts/waiting-room') -Directory |
                Where-Object { $_.Name.EndsWith("-$($mode.ToLowerInvariant())") -and $_.CreationTimeUtc -ge $started.AddSeconds(-2) } |
                Sort-Object CreationTimeUtc -Descending)
            if ($candidates.Count -ne 1) { throw "Could not identify exactly one $mode run for pair $pair." }
            $result = Get-Content (Join-Path $candidates[0].FullName 'result.json') -Raw | ConvertFrom-Json
            if (!$result.passed) { throw "Run failed: $($candidates[0].FullName)" }
            $runs.Add([ordered]@{ pair=$pair; mode=$mode; directory=$candidates[0].FullName })
            Save-Status 'running'
        }
    }
    Save-Status 'measured'
    Write-Host "Measured Phase 09 campaign: $campaign"
}
catch {
    Save-Status 'failed' $_.Exception.Message
    throw
}
