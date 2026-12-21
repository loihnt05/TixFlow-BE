[CmdletBinding()]
param(
    [ValidateSet('all','flashsale','threephase','chaos')][string]$Suite = 'all',
    [string]$CandidateImage = 'tixflow-dvwr-p9:latest',
    [int]$FlashSaleReps = 3,
    [int]$FlashSaleArrivals = 5000,
    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$reportsDir = Join-Path $repo 'docs\reports'
$sessionGuid = '80000000-0000-0000-0000-000000000002'
$clusterSecret = 'dvwr-phase9-cluster-secret'
$modelSha256 = (Get-FileHash -Algorithm SHA256 -Path (Join-Path $repo 'infrastructure\load\dvwr-forecast-model.json')).Hash.ToLowerInvariant()

function Invoke-Docker {
    param([string[]]$Arguments)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & docker @Arguments 2>&1
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prev
    }
    if ($code -ne 0) {
        throw "Docker failed ($code): docker $($Arguments -join ' ')`n$($out -join "`n")"
    }
    return ($out | ForEach-Object { "$_" })
}

function Compute-KendallTauStrictFromLog {
    param([string]$LogPath)
    if (-not (Test-Path $LogPath)) { return [double]::NaN }
    $passPairs = New-Object System.Collections.Generic.List[object]
    $fairPairs = New-Object System.Collections.Generic.List[object]
    foreach ($line in (Get-Content $LogPath)) {
        if ($line -match 'DVWR_PASS\s+v1\.[^.\s]+\.([A-Za-z0-9\-_]+)\.') {
            try {
                $b64 = $Matches[1].Replace('-', '+').Replace('_', '/')
                switch ($b64.Length % 4) { 2 { $b64 += '==' }; 3 { $b64 += '=' } }
                $json = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64))
                $obj = $json | ConvertFrom-Json
                $passPairs.Add([PSCustomObject]@{ J = [int64]$obj.joinMs; A = [int64]$obj.evictMs })
            } catch {}
        } elseif ($line -match 'DVWR_FAIRNESS\s+(\d+)\s+(\d+)') {
            $fairPairs.Add([PSCustomObject]@{ J = [int64]$Matches[1]; A = [int64]$Matches[2] })
        }
    }
    if ($passPairs.Count -ge 2) {
        $pairs = $passPairs
    } else {
        $pairs = $fairPairs
    }
    $n = $pairs.Count
    if ($n -lt 2) { return 0.0 }
    # O(n log n) or fast O(n^2) for n <= 1000 (1000^2/2 = 500k ops -> <80ms in C# inline)
    if (-not ('DvwrP9TauCalc' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
public static class DvwrP9TauCalc {
    public static double StrictTau(long[] x, long[] y) {
        int n = x.Length;
        if (n < 2) return 0.0;
        long disc = 0;
        for (int i = 0; i < n; i++) {
            long xi = x[i], yi = y[i];
            for (int j = i + 1; j < n; j++) {
                if ((xi < x[j] && yi > y[j]) || (xi > x[j] && yi < y[j])) disc++;
            }
        }
        return (double)disc / ((double)n * (n - 1) / 2.0);
    }
}
"@
    }
    [long[]]$xs = $pairs | ForEach-Object { $_.J }
    [long[]]$ys = $pairs | ForEach-Object { $_.A }
    return [DvwrP9TauCalc]::StrictTau($xs, $ys)
}

function Invoke-SqlInStack {
    param([string[]]$ComposeArgs, [string]$Sql)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = $Sql | & docker @ComposeArgs exec -T postgres psql -X -qAt -v ON_ERROR_STOP=1 -U load -d tixflow_load_tests 2>&1
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prev
    }
    if ($code -ne 0) {
        throw "Postgres SQL failed ($code): $($out -join "`n")"
    }
    return (($out | ForEach-Object { "$_" }) -join "`n").Trim()
}

function Get-MetricValue {
    param($Summary, [string]$MetricName, [string]$PropName, [double]$Default = 0.0)
    if ($null -eq $Summary -or $null -eq $Summary.metrics) { return $Default }
    $mProp = $Summary.metrics.PSObject.Properties[$MetricName]
    if ($null -eq $mProp -or $null -eq $mProp.Value -or $null -eq $mProp.Value.values) { return $Default }
    $vProp = $mProp.Value.values.PSObject.Properties[$PropName]
    if ($null -eq $vProp -or $null -eq $vProp.Value) { return $Default }
    return [double]$vProp.Value
}

function Invoke-SingleDockerRun {
    param(
        [string]$RunTag,
        [string]$Variant,
        [string]$ScriptPath,
        [int]$NodeCount = 3,
        [int]$Arrivals = 5000,
        [int]$DesiredUsers = 100,
        [int]$GrantsPerSec = 25,
        [int]$PassExpiryMs = 4000,
        [bool]$ChaosEnabled = $false,
        [scriptblock]$ChaosHook = $null
    )

    $stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ').ToLowerInvariant()
    $project = "tixflow-p9-$stamp"
    $reportDir = Join-Path $repo "artifacts\dvwr-p9\$stamp-$RunTag"
    $privateDir = Join-Path $reportDir 'private'
    New-Item -ItemType Directory -Force -Path $privateDir | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $privateDir 'redis') | Out-Null

    $isDistributed = $Variant -in @('DistributedQpidStatic', 'DistributedQpidAi')
    $isAi = $Variant -eq 'DistributedQpidAi'
    $policyMode = if ($Variant -eq 'Disabled') { 'Disabled' } else { 'Active' }
    $adaptiveSql = if ($isAi) { 'true' } else { 'false' }

    # Generate dynamic API nodes override if NodeCount > 3
    $extraCompose = @()
    if ($isDistributed -and $NodeCount -gt 3) {
        $nodesOverridePath = Join-Path $privateDir 'nodes-override.yml'
        $nodeEnvLines = New-Object System.Collections.Generic.List[string]
        for ($i = 1; $i -le $NodeCount; $i++) {
            $nodeEnvLines.Add("      WaitingRoom__Distributed__Nodes__${i}: http://dvwr-node-${i}:8080")
        }
        $envBlock = ($nodeEnvLines -join "`n")
        $yaml = @"
services:
  api:
    environment:
$envBlock
  api-replica:
    environment:
$envBlock
  api-replica-3:
    environment:
$envBlock
"@
        Set-Content -Path $nodesOverridePath -Value $yaml -Encoding utf8
        $extraCompose = @('-f', $nodesOverridePath)
    }

    $profileName = "nodes-$NodeCount"
    $compose = @(
        'compose', '--project-name', $project,
        '-f', 'docker-compose.load.yml',
        '-f', 'docker-compose.waiting-room.load.yml',
        '-f', 'docker-compose.waiting-room.three-api.yml',
        '-f', 'docker-compose.waiting-room.scale.yml',
        '-f', 'docker-compose.dvwr.scale.yml'
    ) + $extraCompose
    if ($isDistributed) {
        $compose = @('compose', '--project-name', $project, '--profile', $profileName) + $compose[3..($compose.Length - 1)]
    }

    # Configure environment for docker compose
    $env:TIXFLOW_LOAD_IMAGE = $CandidateImage
    $env:TIXFLOW_LOAD_PRIVATE = $privateDir
    $env:TIXFLOW_LOAD_REPORT = $reportDir
    $env:TIXFLOW_LOAD_RUN_ID = $stamp
    $env:TIXFLOW_LOAD_MODE = $policyMode
    $env:TIXFLOW_LOAD_ARRIVALS = "$Arrivals"
    $env:TIXFLOW_LOAD_RATE = "$GrantsPerSec"
    $env:TIXFLOW_LOAD_SCRIPT = $ScriptPath
    $env:TIXFLOW_DVWR_VARIANT = $Variant
    $env:TIXFLOW_DVWR_SECRET = $clusterSecret
    $env:TIXFLOW_DVWR_DESIRED_USERS = "$DesiredUsers"
    $env:TIXFLOW_DVWR_EVICTION_MS = '1000'
    $env:TIXFLOW_DVWR_REFRESH_MS = '2000'
    $env:TIXFLOW_DVWR_TICKET_EXPIRY_MS = '25000'
    $env:TIXFLOW_DVWR_PASS_EXPIRY_MS = "$PassExpiryMs"
    $env:TIXFLOW_DVWR_SWIM_PERIOD_MS = '1000'
    $env:TIXFLOW_DVWR_SWIM_TIMEOUT_MS = '1500'
    $env:TIXFLOW_WR_ENGINE = if ($isDistributed) { 'DistributedQpid' } else { 'RedisFifo' }
    $env:TIXFLOW_WR_ABUSE_ENABLED = 'false'
    $env:TIXFLOW_CHAOS_ENABLED = if ($ChaosEnabled) { 'true' } else { 'false' }

    if ($isAi) {
        $env:TIXFLOW_AI_SHADOW = 'true'
        $env:TIXFLOW_AI_BOUNDED_AUTO = 'true'
        $env:TIXFLOW_AI_CONTROL_MODE = 'BoundedAuto'
        $env:TIXFLOW_AI_MODEL_PATH = '/models/dvwr-forecast-model.json'
        $env:TIXFLOW_AI_MODEL_SHA256 = $modelSha256
        $env:TIXFLOW_AI_ALERT_JPS = '15'
        $env:TIXFLOW_AI_LOW_JPS = '5'
        $env:TIXFLOW_AI_FASTPATH_SLOTS = '25'
        $env:TIXFLOW_AI_BASE_REFRESH_MS = '2000'
        $env:TIXFLOW_AI_SURGE_REFRESH_MS = '3500'
    } else {
        $env:TIXFLOW_AI_SHADOW = 'false'
        $env:TIXFLOW_AI_BOUNDED_AUTO = 'false'
        $env:TIXFLOW_AI_CONTROL_MODE = 'Disabled'
        $env:TIXFLOW_AI_MODEL_PATH = ''
        $env:TIXFLOW_AI_MODEL_SHA256 = ''
        $env:TIXFLOW_AI_FASTPATH_SLOTS = '0'
    }

    Push-Location $repo
    $k6Exit = -1
    $chaosResult = $null
    try {
        $displayNodes = if ($isDistributed) { $NodeCount } else { 0 }
        Write-Host ""
        Write-Host "================================================================="
        Write-Host "[DVWR-P9] Run: $RunTag | Variant=$Variant | Nodes=$displayNodes | Script=$ScriptPath"
        Write-Host "================================================================="

        $imageId = (Invoke-Docker @('image', 'inspect', $CandidateImage, '--format', '{{.Id}}')).Trim()
        $manifest = [ordered]@{
            runId = $stamp
            runTag = $RunTag
            variant = $Variant
            engine = $env:TIXFLOW_WR_ENGINE
            nodeCount = if ($isDistributed) { $NodeCount } else { 0 }
            arrivals = $Arrivals
            desiredUsers = $DesiredUsers
            grantsPerSec = $GrantsPerSec
            aiEnabled = $isAi
            modelSha256 = if ($isAi) { $modelSha256 } else { '' }
            chaosEnabled = $ChaosEnabled
            image = $imageId
            revision = (git rev-parse HEAD).Trim()
            startedUtc = [DateTime]::UtcNow.ToString('o')
        }
        $manifest | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $reportDir 'manifest.json') -Encoding utf8

        Invoke-Docker ($compose + @('up', '-d', '--wait', 'postgres', 'rabbitmq', 'redis')) | Out-Null

        Invoke-SqlInStack $compose "CREATE EXTENSION pg_stat_statements; CREATE TABLE load_control(dataset text PRIMARY KEY); INSERT INTO load_control VALUES ('load-v2');" | Out-Null
        Invoke-SqlInStack $compose (Get-Content 'database\init\001_initial_schema.sql' -Raw) | Out-Null
        foreach ($mig in (Get-ChildItem 'database\migrations' -Filter '*.sql' | Sort-Object Name)) {
            Invoke-SqlInStack $compose (Get-Content -LiteralPath $mig.FullName -Raw) | Out-Null
        }
        Invoke-SqlInStack $compose (Get-Content 'database\load\seed.sql' -Raw) | Out-Null
        Invoke-SqlInStack $compose "UPDATE users SET display_name = 'Load Test' WHERE identity_subject LIKE 'baseline-v1-%';" | Out-Null
        $dbMaxConcurrent = if ($isDistributed) { $DesiredUsers } else { 1000 }
        Invoke-SqlInStack $compose "INSERT INTO waiting_room_policies(event_session_id,state,max_grants_per_second,max_concurrent_admissions,adaptive_enabled) VALUES ('$sessionGuid','$policyMode',$GrantsPerSec,$dbMaxConcurrent,$adaptiveSql);" | Out-Null

        if ($isDistributed) {
            $dvwrServices = @()
            for ($i = 1; $i -le $NodeCount; $i++) { $dvwrServices += "dvwr-node-$i" }
            Invoke-Docker ($compose + @('up', '-d') + $dvwrServices) | Out-Null

            # Wait for all DVWR nodes to bootstrap and converge peer directory
            $bootDeadline = [DateTime]::UtcNow.AddSeconds(45)
            $nodesReady = $false
            $prevInit = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                while ([DateTime]::UtcNow -lt $bootDeadline) {
                    try {
                        $allHavePeers = $true
                        for ($n = 1; $n -le $NodeCount; $n++) {
                            $statusJson = & docker @compose exec -T "dvwr-node-$n" bash -lc "curl -sf -H 'X-Cluster-Secret: $clusterSecret' http://127.0.0.1:8080/cluster/status" 2>$null
                            if ($LASTEXITCODE -ne 0 -or -not $statusJson) { $allHavePeers = $false; break }
                            $stObj = ($statusJson -join '') | ConvertFrom-Json
                            $peerCount = @($stObj.knownPeers.PSObject.Properties).Count
                            if ($peerCount -lt $NodeCount) { $allHavePeers = $false; break }
                        }
                        if ($allHavePeers) {
                            $nodesReady = $true
                            break
                        }
                    } catch {}
                    Start-Sleep -Milliseconds 500
                }
                if (-not $nodesReady) {
                    throw "DVWR cluster ($NodeCount nodes) failed to converge knownPeers within 45s."
                }
                # Pre-initialize session policy on all N nodes so identical spanning tree converges before k6 starts
                $initBody = "{`"desiredUserCount`":$DesiredUsers,`"fastPathSlotBudget`":0,`"refreshIntervalMs`":2000}"
                for ($i = 1; $i -le $NodeCount; $i++) {
                    & docker @compose exec -T "dvwr-node-$i" bash -lc "curl -sf -X POST -H 'Content-Type: application/json' -H 'X-Cluster-Secret: $clusterSecret' -d '$initBody' http://127.0.0.1:8080/cluster/sessions/$sessionGuid/policy" > $null 2>&1
                }
            }
            finally {
                $ErrorActionPreference = $prevInit
            }
            Start-Sleep -Seconds 2
        }

        $appServices = @('issuer', 'api', 'api-replica', 'api-replica-3', 'worker', 'nginx')
        Invoke-Docker ($compose + @('up', '-d') + $appServices) | Out-Null

        $tokDeadline = [DateTime]::UtcNow.AddMinutes(2)
        while (-not (Test-Path (Join-Path $privateDir 'tokens.json'))) {
            if ([DateTime]::UtcNow -gt $tokDeadline) { throw 'Issuer did not generate tokens.json.' }
            Start-Sleep -Seconds 1
        }

        # Give API replicas 3 seconds to warm up health & initial controller tick
        Start-Sleep -Seconds 3

        $k6LogPath = Join-Path $reportDir 'k6.log'
        $sw = [System.Diagnostics.Stopwatch]::StartNew()

        if ($null -ne $ChaosHook) {
            # Start k6 asynchronously so ChaosHook can inject faults mid-flight
            $k6ArgList = $compose + @('run', '--rm', '--no-deps', 'k6')
            $k6Psi = New-Object System.Diagnostics.ProcessStartInfo
            $k6Psi.FileName = 'docker'
            $k6Psi.Arguments = ($k6ArgList | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } }) -join ' '
            $k6Psi.WorkingDirectory = $repo
            $k6Psi.UseShellExecute = $false
            $k6Psi.RedirectStandardOutput = $true
            $k6Psi.RedirectStandardError = $true
            $k6Proc = [System.Diagnostics.Process]::Start($k6Psi)
            $outTask = $k6Proc.StandardOutput.ReadToEndAsync()
            $errTask = $k6Proc.StandardError.ReadToEndAsync()

            $chaosResult = & $ChaosHook $compose $NodeCount $sessionGuid $clusterSecret

            $k6Proc.WaitForExit()
            $k6Exit = $k6Proc.ExitCode
            ($outTask.Result + "`n" + $errTask.Result) | Set-Content -Path $k6LogPath -Encoding utf8
        } else {
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & docker @compose run --rm --no-deps k6 > $k6LogPath 2>&1
                $k6Exit = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $prevEap
            }
        }
        $sw.Stop()

        # Verify PostgreSQL invariants (oversold == 0, etc.)
        $verification = Invoke-SqlInStack $compose (Get-Content 'database\load\verify.sql' -Raw) | ConvertFrom-Json
        $verification | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $reportDir 'invariants.json') -Encoding utf8

        $oversold = 0
        if ($null -ne $verification.PSObject.Properties['oversold_ticket_types']) {
            $oversold = [int]$verification.oversold_ticket_types
        }
        $invViolations = @($verification.PSObject.Properties | Where-Object { $_.Name -notin @('inventory','paid_orders','tickets') -and $_.Value -ne 0 }).Count

        $summaryPath = Join-Path $reportDir 'summary.json'
        $summary = if (Test-Path $summaryPath) { Get-Content $summaryPath -Raw | ConvertFrom-Json } else { $null }
        $tauE2e = Compute-KendallTauStrictFromLog -LogPath $k6LogPath

        Write-Host ("[DVWR-P9] DONE {0}: k6Exit={1} wall={2:N1}s invViolations={3} oversold={4} tau_e2e={5:E3}" -f `
            $RunTag, $k6Exit, $sw.Elapsed.TotalSeconds, $invViolations, $oversold, $tauE2e)

        return [PSCustomObject]@{
            RunId = $stamp
            RunTag = $RunTag
            Variant = $Variant
            Nodes = if ($isDistributed) { $NodeCount } else { 0 }
            K6Exit = $k6Exit
            WallSec = [math]::Round($sw.Elapsed.TotalSeconds, 2)
            InvViolations = $invViolations
            Oversold = $oversold
            TauE2e = $tauE2e
            Summary = $summary
            Chaos = $chaosResult
            ReportDir = $reportDir
        }
    }
    finally {
        $prevFin = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { & docker @compose down -v --remove-orphans > $null 2>&1 } catch {}
        $ErrorActionPreference = $prevFin
        Pop-Location
    }
}

# Build candidate image once if needed
Push-Location $repo
try {
    if (-not $SkipBuild) {
        Write-Host "[DVWR-P9] Building candidate image $CandidateImage (infrastructure/baseline/Dockerfile)..."
        Invoke-Docker @('build', '-f', 'infrastructure/baseline/Dockerfile', '-t', $CandidateImage, '.') | Out-Null
        # Ensure issuer image is built too
        $env:TIXFLOW_LOAD_IMAGE = $CandidateImage
        $env:TIXFLOW_LOAD_PRIVATE = (Join-Path $repo 'artifacts\dvwr-p9\tmp-p')
        $env:TIXFLOW_LOAD_REPORT = (Join-Path $repo 'artifacts\dvwr-p9\tmp-r')
        $env:TIXFLOW_LOAD_RUN_ID = 'build'
        $env:TIXFLOW_LOAD_MODE = 'Active'
        New-Item -ItemType Directory -Force -Path $env:TIXFLOW_LOAD_PRIVATE,$env:TIXFLOW_LOAD_REPORT | Out-Null
        Invoke-Docker @('compose', '-f', 'docker-compose.load.yml', 'build', 'issuer') | Out-Null
    }
}
finally {
    Pop-Location
}

New-Item -ItemType Directory -Force -Path $reportsDir | Out-Null

# ============================================================================
# SUITE 1: 4-Variant Flash Sale Benchmark (5,000 joins / 1,000 buyers / 50 tickets x 3 reps)
# ============================================================================
if ($Suite -in @('all', 'flashsale')) {
    $flashRows = New-Object System.Collections.Generic.List[object]
    $flashCsv = Join-Path $reportsDir 'dvwr-phase9-flashsale.csv'
    $variants = @('Disabled', 'RedisFifo', 'DistributedQpidStatic', 'DistributedQpidAi')

    for ($rep = 1; $rep -le $FlashSaleReps; $rep++) {
        foreach ($v in $variants) {
            $res = Invoke-SingleDockerRun `
                -RunTag "flash_${v}_rep${rep}" `
                -Variant $v `
                -ScriptPath '/scripts/dvwr-phase9-flashsale.js' `
                -NodeCount 3 `
                -Arrivals $FlashSaleArrivals `
                -DesiredUsers 250 `
                -GrantsPerSec 25 `
                -PassExpiryMs 10000

            $s = $res.Summary
            $row = [PSCustomObject]@{
                Variant = $v
                Rep = $rep
                Nodes = $res.Nodes
                K6Exit = $res.K6Exit
                WallSec = $res.WallSec
                Joins = [int](Get-MetricValue $s 'wr09_joins' 'count')
                Admitted = [int](Get-MetricValue $s 'wr09_admitted' 'count')
                FastPath = [int](Get-MetricValue $s 'dvwr_fastpath_granted' 'count')
                Holds = [int](Get-MetricValue $s 'wr09_holds' 'count')
                CapacityConflicts = [int](Get-MetricValue $s 'wr09_capacity_conflicts' 'count')
                TechErrorRate = [math]::Round((Get-MetricValue $s 'wr09_technical_errors' 'rate'), 6)
                JoinP95Ms = [math]::Round((Get-MetricValue $s 'wr09_join_latency_ms' 'p(95)'), 2)
                StatusP95Ms = [math]::Round((Get-MetricValue $s 'wr09_status_latency_ms' 'p(95)'), 2)
                HoldP50Ms = [math]::Round((Get-MetricValue $s 'wr09_hold_latency_ms' 'med'), 2)
                HoldP95Ms = [math]::Round((Get-MetricValue $s 'wr09_hold_latency_ms' 'p(95)'), 2)
                HoldP99Ms = [math]::Round((Get-MetricValue $s 'wr09_hold_latency_ms' 'p(99)'), 2)
                DecisionP95Ms = [math]::Round((Get-MetricValue $s 'wr09_join_to_decision_ms' 'p(95)'), 1)
                ThroughputUsersPerSec = [math]::Round((Get-MetricValue $s 'wr09_admitted' 'count') / [math]::Max(0.1, $res.WallSec), 2)
                TauE2eStrict = $res.TauE2e
                HighSurgeObs = [int](Get-MetricValue $s 'dvwr_regime_high_surge' 'count')
                InvViolations = $res.InvViolations
                Oversold = $res.Oversold
            }
            $flashRows.Add($row)
            $flashRows | Export-Csv -Path $flashCsv -NoTypeInformation -Encoding UTF8
        }
    }
    $hash = (Get-FileHash -Algorithm SHA256 -Path $flashCsv).Hash
    Write-Host "[DVWR-P9] Exported Flash Sale CSV: $flashCsv (SHA256=$hash)"
}

# ============================================================================
# SUITE 2: 3-Phase Dynamic Traffic Regime (Low -> Flash Surge -> Post-Surge Low)
# ============================================================================
if ($Suite -in @('all', 'threephase')) {
    $tpRows = New-Object System.Collections.Generic.List[object]
    $tpCsv = Join-Path $reportsDir 'dvwr-phase9-three-phase.csv'
    $variants = @('Disabled', 'RedisFifo', 'DistributedQpidStatic', 'DistributedQpidAi')

    foreach ($v in $variants) {
        $res = Invoke-SingleDockerRun `
            -RunTag "threephase_${v}" `
            -Variant $v `
            -ScriptPath '/scripts/dvwr-phase9-three-phase.js' `
            -NodeCount 3 `
            -Arrivals 600 `
            -DesiredUsers 200 `
            -GrantsPerSec 25 `
            -PassExpiryMs 10000

        $s = $res.Summary
        $row = [PSCustomObject]@{
            Variant = $v
            Nodes = $res.Nodes
            K6Exit = $res.K6Exit
            WallSec = $res.WallSec
            P1LowJoins = [int](Get-MetricValue $s 'p1_low_joins' 'count')
            P1LowFastPath = [int](Get-MetricValue $s 'p1_low_fastpath' 'count')
            P1LowWaitP50Ms = [math]::Round((Get-MetricValue $s 'p1_low_wait_ms' 'med'), 1)
            P1LowWaitP95Ms = [math]::Round((Get-MetricValue $s 'p1_low_wait_ms' 'p(95)'), 1)
            P2SurgeJoins = [int](Get-MetricValue $s 'p2_surge_joins' 'count')
            P2SurgeHolds = [int](Get-MetricValue $s 'p2_surge_holds' 'count')
            P2SurgeConflicts = [int](Get-MetricValue $s 'p2_surge_conflicts' 'count')
            P2SurgeHoldP50Ms = [math]::Round((Get-MetricValue $s 'p2_surge_hold_ms' 'med'), 2)
            P2SurgeHoldP95Ms = [math]::Round((Get-MetricValue $s 'p2_surge_hold_ms' 'p(95)'), 2)
            P2SurgeDecisionP95Ms = [math]::Round((Get-MetricValue $s 'p2_surge_decision_ms' 'p(95)'), 1)
            P2HighSurgeObs = [int](Get-MetricValue $s 'p2_regime_high_surge' 'count')
            P3RecJoins = [int](Get-MetricValue $s 'p3_recovery_joins' 'count')
            P3RecFastPath = [int](Get-MetricValue $s 'p3_recovery_fastpath' 'count')
            P3RecWaitP50Ms = [math]::Round((Get-MetricValue $s 'p3_recovery_wait_ms' 'med'), 1)
            P3RecWaitP95Ms = [math]::Round((Get-MetricValue $s 'p3_recovery_wait_ms' 'p(95)'), 1)
            P3LowRegimeObs = [int](Get-MetricValue $s 'p3_regime_low' 'count')
            TechErrorRate = [math]::Round((Get-MetricValue $s 'dvwr3p_technical_errors' 'rate'), 6)
            InvViolations = $res.InvViolations
            Oversold = $res.Oversold
        }
        $tpRows.Add($row)
        $tpRows | Export-Csv -Path $tpCsv -NoTypeInformation -Encoding UTF8
    }
    $hash = (Get-FileHash -Algorithm SHA256 -Path $tpCsv).Hash
    Write-Host "[DVWR-P9] Exported 3-Phase CSV: $tpCsv (SHA256=$hash)"
}

# ============================================================================
# SUITE 3: Chaos / No-SPOF Failover Drills (Kill QPID Root, Kill 2 Nodes, Kill Redis SPOF)
# ============================================================================
if ($Suite -in @('all', 'chaos')) {
    $chaosRows = New-Object System.Collections.Generic.List[object]
    $chaosCsv = Join-Path $reportsDir 'dvwr-phase9-chaos.csv'

    # Helper scriptblock to find live QPID root and kill 1 or 2 nodes mid-flash-crowd
    $makeNodeKillHook = {
        param([int]$KillCount)
        return {
            param($composeArgs, $nodeCount, $sessGuid, $secret)
            Start-Sleep -Seconds 4
            $rootId = 1
            $prevC = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                for ($i = 1; $i -le $nodeCount; $i++) {
                    $raw = & docker @composeArgs exec -T "dvwr-node-$i" bash -lc "curl -sf -H 'X-Cluster-Secret: $secret' http://127.0.0.1:8080/cluster/sessions/$sessGuid/status" 2>$null
                    if ($LASTEXITCODE -eq 0 -and $raw) {
                        $st = ($raw -join '') | ConvertFrom-Json
                        if ($st.isRoot) { $rootId = $i; break }
                    }
                }
                $killTargets = @($rootId)
                if ($KillCount -ge 2) {
                    $second = if ($rootId -eq $nodeCount) { $nodeCount - 1 } else { $rootId + 1 }
                    $killTargets += $second
                }
                $survivors = @(1..$nodeCount | Where-Object { $_ -notin $killTargets })
                $expectedMembers = $survivors.Count

                Write-Host "[Chaos] Identified QPID Root = dvwr-node-$rootId. Killing: $($killTargets -join ', ')..."
                $killSw = [System.Diagnostics.Stopwatch]::StartNew()
                foreach ($id in $killTargets) {
                    & docker @composeArgs kill "dvwr-node-$id" > $null 2>&1
                }

                $detectMs = -1
                $convergeMs = -1
                $newRoot = -1
                $deadline = [DateTime]::UtcNow.AddSeconds(25)
                while ([DateTime]::UtcNow -lt $deadline) {
                    $allConverged = $true
                    $rootsFound = @()
                    foreach ($sid in $survivors) {
                        $raw = & docker @composeArgs exec -T "dvwr-node-$sid" bash -lc "curl -sf -H 'X-Cluster-Secret: $secret' http://127.0.0.1:8080/cluster/sessions/$sessGuid/status" 2>$null
                        if ($LASTEXITCODE -ne 0 -or -not $raw) { $allConverged = $false; continue }
                        $st = ($raw -join '') | ConvertFrom-Json
                        if ($st.members.Count -lt $nodeCount -and $detectMs -lt 0) {
                            $detectMs = [math]::Round($killSw.Elapsed.TotalMilliseconds, 0)
                        }
                        if ($st.members.Count -ne $expectedMembers -or $st.isWaitingForParentElection) {
                            $allConverged = $false
                        }
                        if ($st.isRoot) { $rootsFound += $sid }
                    }
                    if ($allConverged -and $rootsFound.Count -eq 1) {
                        $convergeMs = [math]::Round($killSw.Elapsed.TotalMilliseconds, 0)
                        $newRoot = $rootsFound[0]
                        break
                    }
                    Start-Sleep -Milliseconds 150
                }
            }
            finally {
                $ErrorActionPreference = $prevC
            }
            Write-Host "[Chaos] SWIM detect=${detectMs}ms | Tree+Root converge=${convergeMs}ms | NewRoot=dvwr-node-$newRoot"
            return [PSCustomObject]@{
                KilledTargets = ($killTargets | ForEach-Object { "dvwr-node-$_" }) -join '+'
                SwimDetectMs = $detectMs
                TreeConvergeMs = $convergeMs
                NewRoot = "dvwr-node-$newRoot"
            }
        }.GetNewClosure()
    }

    # Drill 1: Kill QPID Root on 5-node DVWR cluster mid-2,000-user flash crowd
    $r1 = Invoke-SingleDockerRun -RunTag 'chaos_dvwr_kill_root' -Variant 'DistributedQpidStatic' `
        -ScriptPath '/scripts/dvwr-phase9-flashsale.js' -NodeCount 5 -Arrivals 2000 -DesiredUsers 100 -GrantsPerSec 25 -PassExpiryMs 4000 `
        -ChaosEnabled $true -ChaosHook (& $makeNodeKillHook 1)

    # Drill 2: Kill 2 nodes (Root + Non-Root = 40% loss) on 5-node DVWR cluster mid-2,000-user flash crowd
    $r2 = Invoke-SingleDockerRun -RunTag 'chaos_dvwr_kill_2nodes' -Variant 'DistributedQpidStatic' `
        -ScriptPath '/scripts/dvwr-phase9-flashsale.js' -NodeCount 5 -Arrivals 2000 -DesiredUsers 100 -GrantsPerSec 25 -PassExpiryMs 4000 `
        -ChaosEnabled $true -ChaosHook (& $makeNodeKillHook 2)

    # Drill 3: Kill Redis mid-flash-crowd on DistributedQpid (No-SPOF verification!)
    $redisKillHook = {
        param($composeArgs, $nodeCount, $sessGuid, $secret)
        Start-Sleep -Seconds 3
        Write-Host "[Chaos] Killing Redis container mid-flash-crowd..."
        $prevR = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { & docker @composeArgs kill redis > $null 2>&1 } finally { $ErrorActionPreference = $prevR }
        return [PSCustomObject]@{ KilledTargets = 'redis'; SwimDetectMs = 0; TreeConvergeMs = 0; NewRoot = 'unchanged' }
    }
    $r3 = Invoke-SingleDockerRun -RunTag 'chaos_dvwr_kill_redis' -Variant 'DistributedQpidStatic' `
        -ScriptPath '/scripts/dvwr-phase9-flashsale.js' -NodeCount 3 -Arrivals 1000 -DesiredUsers 100 -GrantsPerSec 25 -PassExpiryMs 4000 `
        -ChaosEnabled $false -ChaosHook $redisKillHook

    # Drill 4: Kill Redis mid-flash-crowd on RedisFifo (SPOF failure demonstration!)
    $r4 = Invoke-SingleDockerRun -RunTag 'chaos_redisfifo_kill_redis' -Variant 'RedisFifo' `
        -ScriptPath '/scripts/dvwr-phase9-flashsale.js' -NodeCount 0 -Arrivals 1000 -DesiredUsers 100 -GrantsPerSec 25 -PassExpiryMs 4000 `
        -ChaosEnabled $false -ChaosHook $redisKillHook

    foreach ($dr in @($r1, $r2, $r3, $r4)) {
        $s = $dr.Summary
        $chaosRows.Add([PSCustomObject]@{
            Scenario = $dr.RunTag
            Variant = $dr.Variant
            Nodes = $dr.Nodes
            KilledTargets = $dr.Chaos.KilledTargets
            SwimDetectMs = $dr.Chaos.SwimDetectMs
            TreeConvergeMs = $dr.Chaos.TreeConvergeMs
            NewRoot = $dr.Chaos.NewRoot
            K6Exit = $dr.K6Exit
            WallSec = $dr.WallSec
            Joins = [int](Get-MetricValue $s 'wr09_joins' 'count')
            Admitted = [int](Get-MetricValue $s 'wr09_admitted' 'count')
            Holds = [int](Get-MetricValue $s 'wr09_holds' 'count')
            FailoverRequeues = [int](Get-MetricValue $s 'dvwr_failover_requeues' 'count')
            ChaosRetries = [int](Get-MetricValue $s 'dvwr_chaos_retries' 'count')
            TechErrorRate = [math]::Round((Get-MetricValue $s 'wr09_technical_errors' 'rate'), 6)
            TauE2eStrict = $dr.TauE2e
            InvViolations = $dr.InvViolations
            Oversold = $dr.Oversold
        })
    }
    $chaosRows | Export-Csv -Path $chaosCsv -NoTypeInformation -Encoding UTF8
    $hash = (Get-FileHash -Algorithm SHA256 -Path $chaosCsv).Hash
    Write-Host "[DVWR-P9] Exported Chaos CSV: $chaosCsv (SHA256=$hash)"
}
