[CmdletBinding()]
param(
    [ValidateSet('Active','Disabled')][string]$Mode = 'Active',
    [ValidateSet('smoke','scale')][string]$Profile = 'smoke',
    [ValidateRange(1,5000)][int]$Arrivals = 100,
    [ValidateRange(1,3600)][int]$ArrivalWindowSeconds = 1,
    [ValidateRange(1,1000)][int]$GrantsPerSecond = 5,
    [ValidateSet(1,2,3)][int]$ApiReplicas = 2,
    [string]$CandidateImage,
    [switch]$Diagnostics
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ').ToLowerInvariant()
$project = "tixflow-wr-$stamp"
$report = Join-Path $repo "artifacts/waiting-room/$stamp-$($Mode.ToLowerInvariant())"
$private = Join-Path $report 'private'
$image = "tixflow-wr-candidate:$stamp"
$compose = @('compose','--project-name',$project,'-f','docker-compose.load.yml','-f','docker-compose.waiting-room.load.yml')
if ($ApiReplicas -eq 1) { $compose += @('-f','docker-compose.waiting-room.single-api.yml') }
if ($ApiReplicas -eq 3) { $compose += @('-f','docker-compose.waiting-room.three-api.yml') }
if ($Profile -eq 'scale') {
    if ($ApiReplicas -ne 3 -or $Arrivals -lt 20 -or $Arrivals % 20 -ne 0) {
        throw 'Scale profile requires three API replicas and arrivals divisible by 20.'
    }
    $compose += @('-f','docker-compose.waiting-room.scale.yml')
} elseif ($Arrivals -gt 1000) { throw 'Smoke profile supports at most 1,000 arrivals.' }
$names = @('IMAGE','PRIVATE','REPORT','RUN_ID','MODE','RATE','ARRIVALS','WINDOW','DIAGNOSTICS','SCRIPT')
$saved = @{}
foreach ($name in $names) {
    $key = "TIXFLOW_LOAD_$name"
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
function Invoke-Docker([string[]]$Arguments) {
    & docker @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Docker failed ($LASTEXITCODE): $($Arguments -join ' ')" }
}
function Invoke-Sql([string]$Statement) {
    $Statement | & docker @compose exec -T postgres psql -X -qAt -v ON_ERROR_STOP=1 -U load -d tixflow_load_tests
    if ($LASTEXITCODE -ne 0) { throw 'Waiting Room load database SQL failed.' }
}
Push-Location $repo
$k6Exit = -1
try {
    New-Item -ItemType Directory -Path $private -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $private 'redis') -Force | Out-Null
    if ($CandidateImage) { $image = $CandidateImage }
    $env:TIXFLOW_LOAD_IMAGE = $image
    $env:TIXFLOW_LOAD_PRIVATE = $private
    $env:TIXFLOW_LOAD_REPORT = $report
    $env:TIXFLOW_LOAD_RUN_ID = $stamp
    $env:TIXFLOW_LOAD_MODE = $Mode
    $env:TIXFLOW_LOAD_RATE = "$GrantsPerSecond"
    $env:TIXFLOW_LOAD_ARRIVALS = "$Arrivals"
    $env:TIXFLOW_LOAD_WINDOW = "$ArrivalWindowSeconds"
    $env:TIXFLOW_LOAD_DIAGNOSTICS = if ($Diagnostics) { 'true' } else { 'false' }
    $env:TIXFLOW_LOAD_SCRIPT = if ($Profile -eq 'scale') { '/scripts/waiting-room-phase09.js' } else { '/scripts/waiting-room.js' }

    $inputs = @('docker-compose.load.yml','docker-compose.waiting-room.load.yml',
        'docker-compose.waiting-room.single-api.yml','docker-compose.waiting-room.three-api.yml',
        'docker-compose.waiting-room.scale.yml',
        'infrastructure/load/nginx-waiting-room.conf',
        'infrastructure/load/nginx-waiting-room.single-api.conf',
        'infrastructure/load/nginx-waiting-room.three-api.conf',
        'infrastructure/load/nginx-waiting-room.scale.conf',
        'load/waiting-room.js','load/waiting-room-phase09.js',
        'database/load/seed.sql','database/load/verify.sql','scripts/Invoke-WaitingRoomLoad.ps1')
    $hashes = @($inputs | ForEach-Object {
        @{ path=$_; sha256=(Get-FileHash -LiteralPath $_).Hash.ToLowerInvariant() }
    })
    $sourcePaths = @(git ls-files --cached --others --exclude-standard -- src database infrastructure/baseline |
        Where-Object { $_ -match '\.(cs|csproj|sql|json)$|(^|/)Dockerfile$' })
    if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate image inputs.' }
    $sourceHashes = @($sourcePaths | Sort-Object -Unique | ForEach-Object {
        @{ path=$_; sha256=(Get-FileHash -LiteralPath $_).Hash.ToLowerInvariant() }
    })
    if (!$CandidateImage) { Invoke-Docker @('build','-f','infrastructure/baseline/Dockerfile','-t',$image,'.') }
    $imageId = (Invoke-Docker @('image','inspect',$image,'--format','{{.Id}}')).Trim()
    $manifest = [ordered]@{
        runId=$stamp; mode=$Mode; profile=$Profile; offeredArrivals=$Arrivals; arrivalWindowSeconds=$ArrivalWindowSeconds
        grantsPerSecond=$GrantsPerSecond; apiReplicas=$ApiReplicas; identityPrewarmed=($Profile -eq 'scale')
        diagnosticsEnabled=[bool]$Diagnostics
        apiCpuEach=$(if ($Profile -eq 'scale') { 1 } else { 2 / $ApiReplicas }); apiMemoryBytesEach=$(if ($Profile -eq 'scale') { 536870912 } elseif ($ApiReplicas -eq 3) { 357564416 } else { 1073741824 / $ApiReplicas })
        postgresCpu=$(if ($Profile -eq 'scale') { 2 } else { 1 }); postgresMemoryBytes=$(if ($Profile -eq 'scale') { 1073741824 } else { 536870912 })
        redisCpu=$(if ($Profile -eq 'scale') { 1 } else { 0.5 }); redisMemoryBytes=$(if ($Profile -eq 'scale') { 536870912 } else { 268435456 })
        dataset='waiting-room-load-v1'
        image=$imageId; revision=(git rev-parse HEAD).Trim(); dirty=(@(git status --porcelain).Count -gt 0)
        startedUtc=[DateTime]::UtcNow.ToString('o'); harnessInputs=$hashes; imageInputs=$sourceHashes
    }
    $manifest | ConvertTo-Json -Depth 7 | Set-Content (Join-Path $report 'manifest.json') -Encoding utf8
    Invoke-Docker ($compose + @('config')) | Set-Content (Join-Path $report 'compose.yml') -Encoding utf8
    Invoke-Docker ($compose + @('build','issuer'))
    Invoke-Docker ($compose + @('up','-d','--wait','postgres','rabbitmq','redis'))
    Invoke-Sql "CREATE EXTENSION pg_stat_statements; CREATE TABLE load_control(dataset text PRIMARY KEY); INSERT INTO load_control VALUES ('load-v2');" | Out-Null
    Invoke-Sql (Get-Content 'database/init/001_initial_schema.sql' -Raw) | Out-Null
    foreach ($migration in Get-ChildItem 'database/migrations' -Filter '*.sql' | Sort-Object Name) {
        Invoke-Sql (Get-Content -LiteralPath $migration.FullName -Raw) | Out-Null
    }
    Invoke-Sql (Get-Content 'database/load/seed.sql' -Raw) | Out-Null
    if ($Profile -eq 'scale') {
        # These customers are already logged in; align seeded local profiles with
        # their JWT claims so a join burst does not measure 5,000 first-login writes.
        Invoke-Sql "UPDATE users SET display_name = 'Load Test' WHERE identity_subject LIKE 'baseline-v1-%';" | Out-Null
        $aligned = [int](Invoke-Sql "SELECT count(*) FROM users WHERE identity_subject LIKE 'baseline-v1-%' AND display_name = 'Load Test';")
        if ($aligned -ne 10000) { throw "Expected 10,000 aligned load identities, found $aligned." }
    }
    Invoke-Sql "INSERT INTO waiting_room_policies(event_session_id,state,max_grants_per_second) VALUES ('80000000-0000-0000-0000-000000000002','$Mode',$GrantsPerSecond);" | Out-Null
    $services = @('issuer','api','worker','nginx')
    if ($ApiReplicas -ge 2) { $services += 'api-replica' }
    if ($ApiReplicas -eq 3) { $services += 'api-replica-3' }
    Invoke-Docker ($compose + @('up','-d') + $services)
    $deadline = [DateTime]::UtcNow.AddMinutes(2)
    while (!(Test-Path (Join-Path $private 'tokens.json'))) {
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Issuer did not generate tokens.' }
        Start-Sleep -Seconds 1
    }
    & docker @compose run --rm --no-deps k6 2>&1 | Tee-Object -FilePath (Join-Path $report 'k6.log')
    $k6Exit = $LASTEXITCODE
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        $verification = Invoke-Sql (Get-Content 'database/load/verify.sql' -Raw) | ConvertFrom-Json
        if ($verification.missing_paid_tickets -eq 0) { break }
        Start-Sleep -Seconds 2
    } while ([DateTime]::UtcNow -lt $deadline)
    $verification | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $report 'invariants.json') -Encoding utf8
    $statementsSql = @'
SELECT coalesce(json_agg(t), '[]'::json)
FROM (
  SELECT queryid, calls, round(total_exec_time::numeric, 2) AS total_ms,
    round(mean_exec_time::numeric, 2) AS mean_ms,
    round(max_exec_time::numeric, 2) AS max_ms, rows,
    left(regexp_replace(query, '[[:space:]]+', ' ', 'g'), 500) AS query
  FROM pg_stat_statements
  WHERE dbid = (SELECT oid FROM pg_database WHERE datname = 'tixflow_load_tests')
    AND query NOT LIKE '%pg_stat_statements%'
  ORDER BY total_exec_time DESC LIMIT 20
) t;
'@
    $statementsPath = Join-Path $report 'pg-stat-statements.json'
    Invoke-Sql $statementsSql | Out-File -LiteralPath $statementsPath -Encoding utf8
    $null = Get-Content -LiteralPath $statementsPath -Raw | ConvertFrom-Json
    $queueSize = [int](Invoke-Docker ($compose + @('exec','-T','redis','redis-cli','ZCARD','wr:queue:80000000-0000-0000-0000-000000000002')))
    $logServices = @('api','worker','redis','nginx')
    if ($ApiReplicas -ge 2) { $logServices += 'api-replica' }
    if ($ApiReplicas -eq 3) { $logServices += 'api-replica-3' }
    Invoke-Docker ($compose + @('logs','--no-color') + $logServices) |
        Set-Content (Join-Path $report 'services.log') -Encoding utf8
    $violations = @($verification.PSObject.Properties |
        Where-Object { $_.Name -notin @('inventory','paid_orders','tickets') -and $_.Value -ne 0 })
    $changed = @($hashes | Where-Object { (Get-FileHash -LiteralPath $_.path).Hash.ToLowerInvariant() -ne $_.sha256 })
    $scaleCounts = $null
    $scalePassed = $true
    if ($Profile -eq 'scale') {
        $summary = Get-Content (Join-Path $report 'summary.json') -Raw | ConvertFrom-Json
        $followed = $Arrivals / 5
        $expectedHolds = [Math]::Min($followed, 50)
        $scaleCounts = [ordered]@{
            joins=$summary.metrics.wr09_joins.values.count
            admitted=$summary.metrics.wr09_admitted.values.count
            abandoned=$summary.metrics.wr09_abandoned.values.count
            holds=$summary.metrics.wr09_holds.values.count
            conflicts=$summary.metrics.wr09_capacity_conflicts.values.count
            technicalRate=$summary.metrics.wr09_technical_errors.values.rate
            failedChecks=$summary.metrics.checks.values.fails
            droppedIterations=$summary.metrics.dropped_iterations.values.count
        }
        $expectedAdmitted = if ($Mode -eq 'Active') { $followed } else { 0 }
        $expectedAbandoned = if ($Mode -eq 'Active') { $Arrivals - $followed } else { 0 }
        $scalePassed = $scaleCounts.joins -eq $Arrivals -and $scaleCounts.admitted -eq $expectedAdmitted `
            -and $scaleCounts.abandoned -eq $expectedAbandoned -and $scaleCounts.holds -eq $expectedHolds `
            -and $scaleCounts.conflicts -eq ($followed - $expectedHolds) `
            -and $scaleCounts.technicalRate -eq 0 -and $scaleCounts.failedChecks -eq 0 `
            -and $scaleCounts.droppedIterations -eq 0
    }
    $result = [ordered]@{
        passed=($k6Exit -eq 0 -and $violations.Count -eq 0 -and $queueSize -eq 0 -and $changed.Count -eq 0 -and $scalePassed)
        k6Exit=$k6Exit; invariantViolations=@($violations | ForEach-Object Name)
        queueRemaining=$queueSize; changedHarnessInputs=@($changed | ForEach-Object path); scaleCounts=$scaleCounts
        finishedUtc=[DateTime]::UtcNow.ToString('o')
    }
    $result | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $report 'result.json') -Encoding utf8
    if (!$result.passed) { throw "Waiting Room load gate failed. See $report" }
    Write-Host "PASS $stamp $Mode; report: $report"
}
catch {
    $_.Exception.Message | Set-Content (Join-Path $report 'runner-error.txt') -Encoding utf8
    if ($env:TIXFLOW_LOAD_IMAGE) {
        & docker @compose logs --no-color postgres rabbitmq redis 2>&1 |
            Set-Content (Join-Path $report 'startup-failure.log') -Encoding utf8
    }
    if (!(Test-Path (Join-Path $report 'result.json'))) {
        @{passed=$false;error=$_.Exception.Message;finishedUtc=[DateTime]::UtcNow.ToString('o')} |
            ConvertTo-Json | Set-Content (Join-Path $report 'result.json') -Encoding utf8
    }
    throw
}
finally {
    if ($env:TIXFLOW_LOAD_IMAGE) { & docker @compose down --remove-orphans 2>&1 | Out-Null }
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key]) }
    Pop-Location
}
