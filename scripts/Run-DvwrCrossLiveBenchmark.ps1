param(
    [string]$NodeCountsCsv = "3,8,16",
    [string]$TargetsCsv = "rust-direct,tixflow-node",
    [int]$Users = 5000,
    [int]$Concurrency = 500,
    [int]$RunsPerConfig = 3,
    [int]$Batches = 5,
    [int]$BatchStaggerMs = 1000,
    [string]$OutCsvPath = (Join-Path $PSScriptRoot "..\docs\reports\dvwr-rust-live-results.csv"),
    [string]$WorkDir = (Join-Path $PSScriptRoot "..\benchmarks\rust-waitingroom\live-runs")
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

[int[]]$NodeCounts = @($NodeCountsCsv -split "," | ForEach-Object { [int]$_.Trim() } | Where-Object { $_ -gt 0 })
[string[]]$Targets = @($TargetsCsv -split "," | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" })

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$rustNodeExe = Join-Path $repoRoot "benchmarks\rust-waitingroom\upstream\target\release\waitingroom-http.exe"
$harnessExe = Join-Path $repoRoot "benchmarks\rust-waitingroom\harness\target\release\dvwr-load-harness.exe"
$tixNodeExe = Join-Path $repoRoot "src\TixFlow.WaitingRoom.Node\bin\Release\net8.0\TixFlow.WaitingRoom.Node.exe"

if (-not (Test-Path $harnessExe)) {
    throw "Missing dvwr-load-harness.exe at $harnessExe. Build benchmarks/rust-waitingroom/harness with --release first."
}
if (($Targets -contains "rust-direct") -and (-not (Test-Path $rustNodeExe))) {
    throw "Missing waitingroom-http.exe at $rustNodeExe."
}
if (($Targets -contains "tixflow-node") -and (-not (Test-Path $tixNodeExe))) {
    Write-Host "[Live-Bench] Building TixFlow.WaitingRoom.Node in Release..."
    dotnet build (Join-Path $repoRoot "src\TixFlow.WaitingRoom.Node\TixFlow.WaitingRoom.Node.csproj") -c Release
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
}

$WorkDir = [System.IO.Path]::GetFullPath($WorkDir)
$OutCsvPath = [System.IO.Path]::GetFullPath($OutCsvPath)
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null

function Stop-NodeProcesses {
    param([System.Diagnostics.Process[]]$Procs)
    foreach ($p in $Procs) {
        if ($null -ne $p) {
            try {
                if (-not $p.HasExited) {
                    $p.Kill()
                    $p.WaitForExit(5000) | Out-Null
                }
            } catch {}
            try { $p.Dispose() } catch {}
        }
    }
    Start-Sleep -Milliseconds 500
}

function Sample-ProcessMetrics {
    param([System.Diagnostics.Process[]]$Procs)
    $totalRamBytes = [int64]0
    $totalCpuSec = [double]0.0
    foreach ($p in $Procs) {
        try {
            $p.Refresh()
            if (-not $p.HasExited) {
                $totalRamBytes += $p.WorkingSet64
                $totalCpuSec += $p.TotalProcessorTime.TotalSeconds
            }
        } catch {}
    }
    return [PSCustomObject]@{
        RamMb = [math]::Round($totalRamBytes / 1MB, 2)
        CpuSec = [math]::Round($totalCpuSec, 3)
    }
}

function Start-RustCluster {
    param([int]$NodeCount, [string]$RunDir)
    $locksDir = Join-Path $RunDir ".locks"
    if (Test-Path $locksDir) { Remove-Item -Recurse -Force $locksDir }
    New-Item -ItemType Directory -Force -Path $locksDir | Out-Null

    $procs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]
    $nodeUrls = New-Object System.Collections.Generic.List[string]

    for ($i = 1; $i -le $NodeCount; $i++) {
        $port = 8000 + $i
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $rustNodeExe
        $psi.Arguments = "$port 8001"
        $psi.WorkingDirectory = $RunDir
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.EnvironmentVariables["RUST_LOG"] = "error"

        $proc = [System.Diagnostics.Process]::Start($psi)
        $null = $proc.StandardOutput.ReadToEndAsync()
        $null = $proc.StandardError.ReadToEndAsync()
        $procs.Add($proc)
        $nodeUrls.Add("http://127.0.0.1:$port")
        Start-Sleep -Milliseconds 250
    }

    # Wait until node 8001 /debug shows all NodeCount members joined
    $deadline = (Get-Date).AddSeconds(30)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        try {
            $dbg = Invoke-RestMethod -Uri "http://127.0.0.1:8001/debug" -TimeoutSec 2
            $memberMatch = [regex]::Match($dbg, "network_members:\s*\[([^\]]+)\]")
            if ($memberMatch.Success) {
                $members = ($memberMatch.Groups[1].Value -split "," | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" })
                if ($members.Count -ge $NodeCount) {
                    $ready = $true
                    break
                }
            }
        } catch {}
        Start-Sleep -Milliseconds 250
    }

    if (-not $ready) {
        Stop-NodeProcesses -Procs $procs.ToArray()
        throw "Rust cluster ($NodeCount nodes) failed to converge within 30s."
    }

    # Extra settle time for QPID weight updates after tree build
    Start-Sleep -Seconds 2
    return [PSCustomObject]@{
        Procs = $procs.ToArray()
        NodeArgs = ($nodeUrls -join ",")
    }
}

function Start-TixFlowCluster {
    param([int]$NodeCount, [string]$SessionId, [string]$ClusterSecret)
    $procs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]
    $nodeArgs = New-Object System.Collections.Generic.List[string]

    $peerMap = @{}
    for ($i = 1; $i -le $NodeCount; $i++) {
        $peerMap[$i] = "http://127.0.0.1:$(5200 + $i)"
    }

    try {
        for ($i = 1; $i -le $NodeCount; $i++) {
            $port = 5200 + $i
            $url = $peerMap[$i]
            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = $tixNodeExe
            $psi.WorkingDirectory = (Split-Path $tixNodeExe)
            $psi.UseShellExecute = $false
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true

            $psi.EnvironmentVariables["ASPNETCORE_URLS"] = $url
            $psi.EnvironmentVariables["Logging__LogLevel__Default"] = "Error"
            $psi.EnvironmentVariables["Logging__LogLevel__Microsoft.AspNetCore"] = "Error"
            $psi.EnvironmentVariables["DvwrNode__NodeId"] = "$i"
            $psi.EnvironmentVariables["DvwrNode__PublicUrl"] = $url
            $psi.EnvironmentVariables["DvwrNode__BootstrapPeerUrl"] = ""
            $psi.EnvironmentVariables["DvwrNode__ClusterSecret"] = $ClusterSecret
            $psi.EnvironmentVariables["DvwrNode__ActiveSigningKeyId"] = "dvwr-bench-k1"
            $psi.EnvironmentVariables["DvwrNode__SigningKeys__dvwr-bench-k1"] = "tixflow-dvwr-phase8-benchmark-key-32b!"
            # Match Koopmans waitingroom-http Table 6.2 parameters 1:1
            $psi.EnvironmentVariables["DvwrNode__DefaultDesiredUserCount"] = "1000000"
            $psi.EnvironmentVariables["DvwrNode__EvictionIntervalMs"] = "5000"
            $psi.EnvironmentVariables["DvwrNode__TicketRefreshIntervalMs"] = "10000"
            $psi.EnvironmentVariables["DvwrNode__TicketExpiryMs"] = "60000"
            $psi.EnvironmentVariables["DvwrNode__PassExpiryMs"] = "2000"
            $psi.EnvironmentVariables["DvwrNode__FaultDetectionPeriodMs"] = "10000"
            $psi.EnvironmentVariables["DvwrNode__FaultDetectionTimeoutMs"] = "3000"
            $psi.EnvironmentVariables["DvwrNode__CleanupIntervalMs"] = "10000"
            $psi.EnvironmentVariables["DvwrNode__HttpTimeoutMs"] = "5000"

            foreach ($peerId in $peerMap.Keys) {
                $psi.EnvironmentVariables["DvwrNode__Peers__$peerId"] = $peerMap[$peerId]
            }

            $proc = [System.Diagnostics.Process]::Start($psi)
            $null = $proc.StandardOutput.ReadToEndAsync()
            $null = $proc.StandardError.ReadToEndAsync()
            $procs.Add($proc)
            $nodeArgs.Add("$i=$url")
            Start-Sleep -Milliseconds 150
        }

        # Wait until all N nodes respond /health
        $deadline = (Get-Date).AddSeconds(60)
        $headers = @{ "X-Cluster-Secret" = $ClusterSecret }
        for ($i = 1; $i -le $NodeCount; $i++) {
            $url = $peerMap[$i]
            $ok = $false
            while ((Get-Date) -lt $deadline) {
                try {
                    $h = Invoke-RestMethod -Uri "$url/health" -TimeoutSec 5
                    if ($h.status -eq "ok") { $ok = $true; break }
                } catch {}
                Start-Sleep -Milliseconds 200
            }
            if (-not $ok) {
                throw "TixFlow node $i ($url) failed health check."
            }
        }

        # Pre-initialize the identical spanning tree across all N nodes for this session
        $policyBody = '{"desiredUserCount":1000000,"fastPathSlotBudget":0,"refreshIntervalMs":10000}'
        for ($i = 1; $i -le $NodeCount; $i++) {
            $url = $peerMap[$i]
            $posted = $false
            for ($attempt = 1; $attempt -le 5; $attempt++) {
                try {
                    Invoke-RestMethod -Method Post -Uri "$url/cluster/sessions/$SessionId/policy" `
                        -Headers $headers -ContentType "application/json" -Body $policyBody -TimeoutSec 10 | Out-Null
                    $posted = $true
                    break
                } catch {
                    Start-Sleep -Milliseconds 300
                }
            }
            if (-not $posted) {
                throw "Failed to initialize policy on TixFlow node $i ($url)."
            }
        }

        # Verify QPID parent election converged on all nodes (exact 1 root)
        $converged = $false
        $convDeadline = (Get-Date).AddSeconds(45)
        while ((Get-Date) -lt $convDeadline) {
            try {
                $roots = 0
                $waiting = 0
                for ($i = 1; $i -le $NodeCount; $i++) {
                    $st = Invoke-RestMethod -Uri "$($peerMap[$i])/cluster/sessions/$SessionId/status" -Headers $headers -TimeoutSec 10
                    if ($st.isRoot) { $roots++ }
                    if ($st.isWaitingForParentElection) { $waiting++ }
                }
                if ($roots -eq 1 -and $waiting -eq 0) {
                    $converged = $true
                    break
                }
            } catch {}
            Start-Sleep -Milliseconds 300
        }

        if (-not $converged) {
            throw "TixFlow cluster ($NodeCount nodes) failed QPID parent convergence."
        }

        return [PSCustomObject]@{
            Procs = $procs.ToArray()
            NodeArgs = ($nodeArgs -join ",")
        }
    }
    catch {
        Stop-NodeProcesses -Procs $procs.ToArray()
        throw
    }
}

$allRows = New-Object System.Collections.Generic.List[object]
$clusterSecret = "dvwr-phase8-bench-secret"

foreach ($target in $Targets) {
    foreach ($nodeCount in $NodeCounts) {
        for ($runIdx = 1; $runIdx -le $RunsPerConfig; $runIdx++) {
            $runLabel = "${target}_${nodeCount}nodes_run${runIdx}"
            $runDir = Join-Path $WorkDir $runLabel
            New-Item -ItemType Directory -Force -Path $runDir | Out-Null
            $jsonOut = Join-Path $runDir "report.json"
            $sessionId = [guid]::NewGuid().ToString()

            Write-Host ""
            Write-Host "================================================================="
            Write-Host "[Live-Bench] Starting $runLabel (Users=$Users, Concurrency=$Concurrency)"
            Write-Host "================================================================="

            $cluster = $null
            try {
                if ($target -eq "rust-direct") {
                    $cluster = Start-RustCluster -NodeCount $nodeCount -RunDir $runDir
                } else {
                    $cluster = Start-TixFlowCluster -NodeCount $nodeCount -SessionId $sessionId -ClusterSecret $clusterSecret
                }

                $baselineMetrics = Sample-ProcessMetrics -Procs $cluster.Procs
                $peakRamMb = $baselineMetrics.RamMb

                $harnessArgs = @(
                    "--target", $target,
                    "--nodes", $cluster.NodeArgs,
                    "--users", "$Users",
                    "--concurrency", "$Concurrency",
                    "--batches", "$Batches",
                    "--batch-stagger-ms", "$BatchStaggerMs",
                    "--run-index", "$runIdx",
                    "--output", $jsonOut
                )
                if ($target -eq "tixflow-node") {
                    $harnessArgs += @("--session-id", $sessionId, "--desired-user-count", "1000000", "--cluster-secret", $clusterSecret)
                }

                $hPsi = New-Object System.Diagnostics.ProcessStartInfo
                $hPsi.FileName = $harnessExe
                $hPsi.Arguments = ($harnessArgs -join " ")
                $hPsi.UseShellExecute = $false
                $hPsi.RedirectStandardOutput = $true
                $hPsi.RedirectStandardError = $true

                $hProc = [System.Diagnostics.Process]::Start($hPsi)
                $stdoutTask = $hProc.StandardOutput.ReadToEndAsync()
                $stderrTask = $hProc.StandardError.ReadToEndAsync()

                $ramSamples = New-Object System.Collections.Generic.List[double]
                while (-not $hProc.HasExited) {
                    $m = Sample-ProcessMetrics -Procs $cluster.Procs
                    $ramSamples.Add($m.RamMb)
                    if ($m.RamMb -gt $peakRamMb) { $peakRamMb = $m.RamMb }
                    Start-Sleep -Milliseconds 500
                }
                $hProc.WaitForExit()
                $hExit = $hProc.ExitCode
                $endMetrics = Sample-ProcessMetrics -Procs $cluster.Procs
                if ($endMetrics.RamMb -gt $peakRamMb) { $peakRamMb = $endMetrics.RamMb }

                $stderrText = $stderrTask.Result
                if ($hExit -ne 0) {
                    throw "Harness failed (exit=$hExit): $stderrText"
                }

                $report = Get-Content $jsonOut -Raw | ConvertFrom-Json
                $cpuUsedSec = [math]::Max(0.0, [math]::Round($endMetrics.CpuSec - $baselineMetrics.CpuSec, 3))
                $avgRamMb = if ($ramSamples.Count -gt 0) { [math]::Round(($ramSamples | Measure-Object -Average).Average, 2) } else { $peakRamMb }
                $avgCpuCores = [math]::Round($cpuUsedSec / [math]::Max(0.001, [double]$report.elapsed_seconds), 3)

                Write-Host ("[Live-Bench] DONE {0}: completed={1}/{2} failed={3} elapsed={4:N2}s throughput={5:N2} users/s tau_evict_strict={6:E3} tau_e2e_strict={7:E3} req_p95={8:N2}ms peak_ram={9:N1}MB cpu_sec={10:N2}s ({11:N2} cores)" -f `
                    $runLabel, $report.completed_users, $report.total_users, $report.failed_users, `
                    $report.elapsed_seconds, $report.throughput_users_per_sec, `
                    $report.kendall_tau_eviction_strict, $report.kendall_tau_e2e_strict, `
                    $report.req_latency_ms_p95, $peakRamMb, $cpuUsedSec, $avgCpuCores)

                $allRows.Add([PSCustomObject]@{
                    Target = $target
                    Nodes = $nodeCount
                    RunIndex = $runIdx
                    TotalUsers = $report.total_users
                    Concurrency = $report.max_concurrency
                    CompletedUsers = $report.completed_users
                    FailedUsers = $report.failed_users
                    TotalHttpRequests = $report.total_http_requests
                    Retries = $report.retries
                    Requeues = $report.requeues
                    ElapsedSec = [math]::Round([double]$report.elapsed_seconds, 3)
                    ThroughputUsersPerSec = [math]::Round([double]$report.throughput_users_per_sec, 3)
                    RequestsPerSec = [math]::Round([double]$report.requests_per_sec, 2)
                    TauEvictStrict = $report.kendall_tau_eviction_strict
                    TauEvictKoopmans = $report.kendall_tau_eviction_koopmans
                    TauE2eStrict = $report.kendall_tau_e2e_strict
                    TauE2eKoopmans = $report.kendall_tau_e2e_koopmans
                    WaitP50Ms = [math]::Round([double]$report.wait_ms_p50, 1)
                    WaitP95Ms = [math]::Round([double]$report.wait_ms_p95, 1)
                    ReqP50Ms = [math]::Round([double]$report.req_latency_ms_p50, 3)
                    ReqP95Ms = [math]::Round([double]$report.req_latency_ms_p95, 3)
                    ReqP99Ms = [math]::Round([double]$report.req_latency_ms_p99, 3)
                    PeakClusterRamMb = $peakRamMb
                    AvgClusterRamMb = $avgRamMb
                    PerNodePeakRamMb = [math]::Round($peakRamMb / $nodeCount, 2)
                    ClusterCpuSec = $cpuUsedSec
                    AvgCpuCoresUsed = $avgCpuCores
                })

                $outDirInc = Split-Path $OutCsvPath
                if (-not (Test-Path $outDirInc)) { New-Item -ItemType Directory -Force -Path $outDirInc | Out-Null }
                $allRows | Export-Csv -Path $OutCsvPath -NoTypeInformation -Encoding UTF8
            }
            finally {
                if ($null -ne $cluster) {
                    Stop-NodeProcesses -Procs $cluster.Procs
                }
            }
        }
    }
}

$outDir = Split-Path $OutCsvPath
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }
$allRows | Export-Csv -Path $OutCsvPath -NoTypeInformation -Encoding UTF8
$hash = (Get-FileHash -Algorithm SHA256 -Path $OutCsvPath).Hash
Write-Host ""
Write-Host "[Live-Bench] Exported consolidated results to $OutCsvPath (SHA256=$hash)"
