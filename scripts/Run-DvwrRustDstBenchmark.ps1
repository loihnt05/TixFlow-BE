param(
    [string]$UpstreamDir = (Join-Path $PSScriptRoot "..\benchmarks\rust-waitingroom\upstream"),
    [string]$WorkDir = (Join-Path $PSScriptRoot "..\benchmarks\rust-waitingroom\dst-rerun"),
    [string]$OutCsvPath = (Join-Path $PSScriptRoot "..\docs\reports\dvwr-rust-dst-results.csv"),
    [string]$PinnedCommit = "3d1fbeb536187937a2a0e1262352539c28b2e5e6",
    [switch]$SkipRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$UpstreamDir = [System.IO.Path]::GetFullPath($UpstreamDir)
$WorkDir = [System.IO.Path]::GetFullPath($WorkDir)
$OutCsvPath = [System.IO.Path]::GetFullPath($OutCsvPath)

if (-not (Test-Path $UpstreamDir)) {
    Write-Host "[DST-Rust] Cloning zegevlier/waitingroom (branch live-testing)..."
    New-Item -ItemType Directory -Force -Path (Split-Path $UpstreamDir) | Out-Null
    git clone --branch live-testing --single-branch https://github.com/zegevlier/waitingroom.git $UpstreamDir
    if ($LASTEXITCODE -ne 0) { throw "git clone failed" }
}

Push-Location $UpstreamDir
try {
    $currentHead = (git rev-parse HEAD).Trim()
    if ($currentHead -ne $PinnedCommit) {
        git fetch origin $PinnedCommit 2>$null
        git checkout --detach $PinnedCommit
    }
    $exePath = Join-Path $UpstreamDir "target\release\waitingroom-testing.exe"
    if (-not (Test-Path $exePath)) {
        Write-Host "[DST-Rust] Building waitingroom-testing --release..."
        cargo update -p metrics
        cargo build --release -p waitingroom-testing
        if ($LASTEXITCODE -ne 0) { throw "cargo build failed" }
    }
}
finally {
    Pop-Location
}

$resultsDir = Join-Path $WorkDir "results"
$wallClockSeconds = 0.0

if (-not $SkipRun) {
    if (Test-Path $WorkDir) {
        Remove-Item -Recurse -Force $WorkDir
    }
    New-Item -ItemType Directory -Force -Path $resultsDir | Out-Null

    Write-Host "[DST-Rust] Running 27 combinations x 1,000 seeds = 27,000 DST runs..."
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Push-Location $WorkDir
    try {
        & (Join-Path $UpstreamDir "target\release\waitingroom-testing.exe") > (Join-Path $WorkDir "run.log") 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "waitingroom-testing exited with code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }
    $sw.Stop()
    $wallClockSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    Write-Host "[DST-Rust] Completed 27,000 runs in ${wallClockSeconds}s."
}

# Load Koopmans' published out.csv for exact cross-check
$koopmansRef = @{}
$koopmansCsv = Join-Path $UpstreamDir "waitingroom-testing\out.csv"
if (Test-Path $koopmansCsv) {
    $refLines = Get-Content $koopmansCsv | Select-Object -Skip 1
    foreach ($line in $refLines) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $cols = $line -split "`t"
        $key = "$($cols[0])_$($cols[1])_$($cols[2])"
        $koopmansRef[$key] = [PSCustomObject]@{
            KendallTau = [double]$cols[3]
            TimeTakenMs = [double]$cols[4]
        }
    }
}

$targets = @(20, 100, 99999999)
$totals = @(100, 500, 2500)
$churns = @(0, 1, 5)

$rows = New-Object System.Collections.Generic.List[object]
$totalRuns = 0
$totalViolations = 0

foreach ($target in $targets) {
    foreach ($total in $totals) {
        foreach ($churn in $churns) {
            $jsonlPath = Join-Path $resultsDir "target_${target}_total_${total}_killed_${churn}.jsonl"
            if (-not (Test-Path $jsonlPath)) {
                throw "Missing DST result file: $jsonlPath"
            }
            $lines = Get-Content $jsonlPath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
            $taus = New-Object System.Collections.Generic.List[double]
            $times = New-Object System.Collections.Generic.List[double]
            $passCount = 0

            foreach ($line in $lines) {
                $obj = $line | ConvertFrom-Json
                $tau = [double]$obj.kendall_tau
                $t = [double]$obj.time_taken
                $taus.Add($tau)
                $times.Add($t)
                if ($tau -le 0.005) { $passCount++ }
                if ($obj.total_users_added -ne $obj.total_users_left) { $totalViolations++ }
            }

            $runCount = $taus.Count
            $totalRuns += $runCount
            $sortedTaus = $taus | Sort-Object
            $meanTau = ($taus | Measure-Object -Average).Average
            $maxTau = ($taus | Measure-Object -Maximum).Maximum
            $p95Idx = [math]::Min($runCount - 1, [int][math]::Round(0.95 * ($runCount - 1)))
            $p95Tau = $sortedTaus[$p95Idx]
            $meanTime = ($times | Measure-Object -Average).Average

            $refKey = "${target}_${total}_${churn}"
            $refTau = if ($koopmansRef.ContainsKey($refKey)) { $koopmansRef[$refKey].KendallTau } else { [double]::NaN }
            $refTime = if ($koopmansRef.ContainsKey($refKey)) { $koopmansRef[$refKey].TimeTakenMs } else { [double]::NaN }
            $tauDiff = if (-not [double]::IsNaN($refTau)) { [math]::Abs($meanTau - $refTau) } else { [double]::NaN }

            $targetLabel = if ($target -eq 99999999) { "INF" } else { "$target" }
            $rows.Add([PSCustomObject]@{
                CellId = "T${targetLabel}_U${total}_C${churn}"
                Target = $targetLabel
                Users = $total
                Churn = $churn
                Runs = $runCount
                PassLe005 = $passCount
                MeanTau = [math]::Round($meanTau, 10)
                P95Tau = [math]::Round($p95Tau, 10)
                MaxTau = [math]::Round($maxTau, 10)
                MeanTimeMs = [math]::Round($meanTime, 3)
                KoopmansMeanTau = [math]::Round($refTau, 10)
                KoopmansMeanTimeMs = [math]::Round($refTime, 3)
                AbsTauDelta = [math]::Round($tauDiff, 12)
            })
        }
    }
}

$outDir = Split-Path $OutCsvPath
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }
$rows | Export-Csv -Path $OutCsvPath -NoTypeInformation -Encoding UTF8

$csvHash = (Get-FileHash -Algorithm SHA256 -Path $OutCsvPath).Hash
$maxDelta = ($rows | Measure-Object -Property AbsTauDelta -Maximum).Maximum
$minMeanTau = ($rows | Measure-Object -Property MeanTau -Minimum).Minimum
$maxMeanTau = ($rows | Measure-Object -Property MeanTau -Maximum).Maximum

Write-Host "[DST-Rust] Exported $OutCsvPath (SHA256=$csvHash)"
Write-Host "[DST-Rust] TotalRuns=$totalRuns | Violations=$totalViolations | MeanTauRange=[$minMeanTau, $maxMeanTau] | MaxDeltaVsKoopmans=$maxDelta | WallClockSec=$wallClockSeconds"
