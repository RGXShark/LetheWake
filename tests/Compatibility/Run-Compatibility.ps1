param(
    [string] $Baseline = 'artifacts/plugin-migration/baseline',
    [string] $Configuration = 'Release',
    [string] $Results = 'artifacts/plugin-migration/compat'
)
# Run from the repository root. Baseline must contain the frozen Tests, Cli and Web directories.
$ErrorActionPreference = 'Stop'
$baselineDir = (Resolve-Path -LiteralPath $Baseline).Path
$root = (Get-Location).Path
$run = (New-Item -Path (Join-Path $Results ([guid]::NewGuid().ToString('N'))) -ItemType Directory -Force).FullName
$old = Join-Path $run 'old'
$new = Join-Path $run 'upgraded'
$v1 = Join-Path $run 'v1.json'
$v2 = Join-Path $run 'v2.json'
$db = Join-Path $run 'state.db'
$backup = Join-Path $run 'offline-backup.db'
$oldCli = Join-Path $baselineDir 'Cli/lethewake.dll'
$newCli = Join-Path $root "src/LetheWake.Host.Cli/bin/$Configuration/net11.0/lethewake.dll"
$newTests = Join-Path $root "tests/LetheWake.Tests/bin/$Configuration/net11.0"
$watchdog = Join-Path $root "src/LetheWake.Host.Watchdog/bin/$Configuration/net11.0/lethewake-watchdog.dll"
Write-Host "Evidence: $run"
function Invoke-Recorded([string]$name, [string]$dll, [string[]]$parameters) {
    $lines = & dotnet $dll @parameters
    if ($LASTEXITCODE -ne 0) { throw "Command failed at $name" }
    $lines | Set-Content -LiteralPath (Join-Path $run "$name.txt") -Encoding utf8
    return $lines
}
function Read-Consumer([string]$name,[string]$folder,[string]$action) {
    $output = Invoke-Recorded $name (Join-Path $folder 'LegacyConsumer.dll') @($run,$action)
    return ($output | ConvertFrom-Json)
}
function Assert-OfflineCopy {
    foreach ($suffix in @('-wal','-shm','-journal')) {
        if (Test-Path -LiteralPath ($db + $suffix)) { throw "SQLite has active sidecar $suffix" }
    }
}
function Assert-SameState($expected, $actual) {
    foreach ($key in @('MappingHash','TargetKey','SourceKey','PipelineId','sequence','legacy','history','cursor','pending')) {
        if (($expected.$key -join '|') -cne ($actual.$key -join '|')) { throw "State mismatch $key" }
    }
}
function Read-Hash([string]$path) { return (Get-FileHash -LiteralPath $path).Hash }

# No reference to the active source tree or projects; all referenced libraries are frozen.
& dotnet build (Join-Path $PSScriptRoot 'LegacyConsumer.csproj') -c Release -o $old "-p:Baseline=$baselineDir/Tests" -clp:ErrorsOnly --nologo
if ($LASTEXITCODE -ne 0) { throw 'Cannot compile the frozen consumer.' }
Copy-Item -LiteralPath $old -Destination $new -Recurse
$assemblies = @('LetheWake.Contracts.dll','LetheWake.Core.dll','lethewake-web.dll','LetheWake.Storage.Sqlite.dll',
    'LetheWake.Sink.Doris.dll','LetheWake.Sources.MySql.dll','LetheWake.Sources.Oracle.dll')
$hashes = @{}
foreach ($file in $assemblies) {
    $original = Read-Hash (Join-Path $old $file)
    if ($original -ne (Read-Hash (Join-Path $baselineDir "Tests/$file"))) { throw "Did not use baseline $file" }
    Copy-Item -LiteralPath (Join-Path $newTests $file) -Destination $new -Force
    $hashes[$file] = @{ old = $original; upgraded = (Read-Hash (Join-Path $new $file)) }
}
Copy-Item -LiteralPath (Join-Path $newTests 'LetheWake.PluginHost.dll') -Destination $new
$consumerHash = Read-Hash (Join-Path $old 'LegacyConsumer.dll')
if ($consumerHash -ne (Read-Hash (Join-Path $new 'LegacyConsumer.dll'))) { throw 'Consumer was replaced.' }
$oldApiCount = Invoke-Recorded 'old-api-count' (Join-Path $old 'LegacyConsumer.dll') @($run,'api','old')
$newApiCount = Invoke-Recorded 'new-api-count' (Join-Path $new 'LegacyConsumer.dll') @($run,'api','new')
$api = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($line in Get-Content (Join-Path $run 'new-api.txt')) { [void]$api.Add($line) }
$missing = @(Get-Content (Join-Path $run 'old-api.txt') | Where-Object { !$api.Contains($_) })
if ($missing.Count -ne 0) { $missing | Set-Content (Join-Path $run 'missing-api.txt'); throw "Missing legacy signatures: $($missing.Count)" }

$seed = Read-Consumer 'seed' $old 'seed'
if ($seed.sequence -ne 1 -or $seed.legacy -ne 77 -or $seed.pending.Count -ne 2) { throw 'Fixture did not seed all records.' }
Assert-SameState $seed (Read-Consumer 'old-host' $old 'host')
$null = Invoke-Recorded 'old-pending-before' $oldCli @('pending','--config',$v1)
$null = Invoke-Recorded 'old-confirm' $oldCli @('confirm-script','--config',$v1,'--table','orders','--operation','approved','--mapping',$seed.MappingHash,'--confirm-applied')
$original = Read-Consumer 'old-after-confirm' $old 'read'
if ($original.pending.Count -ne 1 -or $original.pending[0] -ne 'pending') { throw 'Legacy CLI did not persist approval.' }
Assert-OfflineCopy
Copy-Item -LiteralPath $db -Destination $backup
$sha = Read-Hash $db
if ($sha -ne (Read-Hash $backup)) { throw 'Inconsistent offline backup.' }
$dry = (Invoke-Recorded 'dry-run' $newCli @('config','migrate','--config',$v1,'--dry-run','--json')) | ConvertFrom-Json
if ((Read-Hash $db) -ne $sha -or !$dry.dryRun -or (Test-Path -LiteralPath $v2)) { throw 'Dry run mutated state.' }
$migration = (Invoke-Recorded 'migrate' $newCli @('config','migrate','--config',$v1,'--output',$v2,'--json')) | ConvertFrom-Json
$check = $migration.checks[0]
if (!$check.compatible -or $check.mappingHash -ne $original.MappingHash -or $check.targetKey -ne $original.TargetKey -or
    $check.sourceKey -ne $original.SourceKey -or (Read-Hash $db) -ne $sha) { throw 'Changed identity or state before activation.' }
Assert-SameState $original (Read-Consumer 'upgraded-legacy-host' $new 'host')
Assert-SameState $original (Read-Consumer 'upgraded-v2' $new 'v2')
$open = @((Invoke-Recorded 'new-pending' $newCli @('pending','--all-mappings','--config',$v2,'--json')) | ConvertFrom-Json)
if ($open.Count -ne 1 -or $open[0].label -ne 'pending') { throw 'Open work mismatch.' }
$null = Invoke-Recorded 'new-confirm' $newCli @('confirm-script','--config',$v2,'--table','orders','--operation','pending','--mapping',$seed.MappingHash,'--confirm-applied')
$advanced = Read-Consumer 'upgraded-advance' $new 'advance'
if ($advanced.sequence -ne 2 -or $advanced.pending.Count -ne 0 -or $advanced.history -ne 2) { throw 'Upgrade did not advance.' }
Assert-OfflineCopy
Copy-Item -LiteralPath $db -Destination (Join-Path $run 'upgraded.db')
Copy-Item -LiteralPath $backup -Destination $db -Force
if ((Read-Hash $db) -ne $sha) { throw 'Restore hash mismatch.' }
$restored = Read-Consumer 'restored-old' $old 'read'
Assert-SameState $original $restored
$null = Invoke-Recorded 'restored-old-pending' $oldCli @('pending','--config',$v1)

# Unknown source enumeration and malformed unrelated plugin options must not disable monitoring.
$monitorConfig = Join-Path $run 'isolated-monitor.json'
$monitor = @{ FormatVersion=2; ProjectName='monitor'; StateDbPath='monitor.db'; Sources=@{ broken=@{ Kind='FutureProvider' } }
    Connections='malformed-plugin-data'; Pipelines=@(45); Logging=@{LogDirectory='monitor-logs'}
    Watchdog=@{ HeartbeatFilePath='pulse.json'; WatchdogStateFilePath='watch-state.json'; CheckProcessAlive=$false }}
$monitor | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $monitorConfig -Encoding utf8NoBOM
$now = [DateTimeOffset]::UtcNow.ToString('o')
@{ ProjectName='monitor'; ProcessId=$PID; MachineName='demo'; State='Running'; StartedAtUtc=$now; LastBeatUtc=$now;
    CycleCount=1; IntervalSeconds=10; ConsecutiveFailures=0 } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $run 'pulse.json') -Encoding utf8NoBOM
$null = Invoke-Recorded 'watchdog' $watchdog @('check','--config',$monitorConfig,'--lang','en-US')
if (!(Test-Path -LiteralPath (Join-Path $run 'watch-state.json')) -or (Test-Path -LiteralPath (Join-Path $run 'monitor.db'))) {
    throw 'Watchdog resolved the wrong path or created a database.'
}
$report = [ordered]@{ status='PASS'; run=$run; legacyConsumerSha256=$consumerHash; oldSignatures=[int]$oldApiCount;
    newSignatures=[int]$newApiCount; missingSignatures=$missing.Count; identity=$check; restored=$restored;
    backupAndRestoredSha256=$sha; advanced=$advanced; watchdog='healthy_with_invalid_plugin_options'; assemblies=$hashes;
    limitations='Loopback ASP.NET Core, SQLite and stub source/sink. The advanced position is a local commit, not a live database migration.' }
$output = $report | ConvertTo-Json -Depth 9
$output | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
$output | Set-Content -LiteralPath (Join-Path $Results 'latest.json') -Encoding utf8
Write-Host "PASS. Frozen signatures $oldApiCount. New signatures $newApiCount. Backup $sha."
