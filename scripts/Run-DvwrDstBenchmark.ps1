<#
.SYNOPSIS
    Runs the DVWR-P5 Deterministic Simulation Testing (DST) benchmark suite in Release mode,
    exporting raw CSV results, Markdown summary tables, and TRX SHA-256 verification evidence.
#>
param(
    [int]$SeedsPerCell = 20,
    [string]$OutputDir = "docs/reports",
    [string]$TrxFileName = "dvwr-dst-phase5-20261219.trx",
    [switch]$SkipFullSuite
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $simProj = "tests/TixFlow.WaitingRoom.SimTests/TixFlow.WaitingRoom.SimTests.csproj"
    $resolvedOutputDir = Join-Path $repoRoot $OutputDir

    Write-Host "[1/3] Building TixFlow.WaitingRoom.SimTests (Release)..." -ForegroundColor Cyan
    dotnet build $simProj -c Release
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host "[2/3] Exporting 27-cell Koopmans DST matrix + Advanced DST (SeedsPerCell=$SeedsPerCell)..." -ForegroundColor Cyan
    $env:DVWR_DST_OUTPUT_DIR = $resolvedOutputDir
    $env:DVWR_DST_SEEDS_PER_CELL = "$SeedsPerCell"
    try {
        dotnet test $simProj -c Release --no-build `
            --filter "FullyQualifiedName~DstBenchmarkExportTests" `
            --logger "console;verbosity=normal"
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    finally {
        Remove-Item Env:DVWR_DST_OUTPUT_DIR -ErrorAction SilentlyContinue
        Remove-Item Env:DVWR_DST_SEEDS_PER_CELL -ErrorAction SilentlyContinue
    }

    if (-not $SkipFullSuite) {
        Write-Host "[3/3] Running full TixFlow.WaitingRoom.SimTests Release suite with TRX logger..." -ForegroundColor Cyan
        dotnet test $simProj -c Release --no-build `
            --filter "Category!=Benchmark" `
            --logger "trx;LogFileName=$TrxFileName" `
            --logger "console;verbosity=normal"
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        $trxPath = Join-Path $repoRoot "tests/TixFlow.WaitingRoom.SimTests/TestResults/$TrxFileName"
        if (Test-Path $trxPath) {
            $hash = (Get-FileHash -Algorithm SHA256 -Path $trxPath).Hash
            Write-Host "TRX Path  : $trxPath" -ForegroundColor Green
            Write-Host "TRX SHA256: $hash" -ForegroundColor Green
        }
    }

    $csvPath = Join-Path $resolvedOutputDir "dvwr-dst-results.csv"
    if (Test-Path $csvPath) {
        $csvHash = (Get-FileHash -Algorithm SHA256 -Path $csvPath).Hash
        Write-Host "CSV Path  : $csvPath" -ForegroundColor Green
        Write-Host "CSV SHA256: $csvHash" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
