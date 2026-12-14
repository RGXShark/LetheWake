#Requires -Version 7.2
[CmdletBinding()]
param(
    [ValidateSet('both','baseline','current')][string] $Flavor = 'both',
    [ValidateRange(0, 5000)][int] $SoakRounds = 600,
    [ValidateRange(0, 60000)][int] $PauseMs = 650,
    [ValidateRange(1, 8)][int] $Runs = 3,
    [switch] $SkipPerf,
    [switch] $SkipHistory,
    [switch] $IncludeTransform,
    [switch] $Paired,
    [string] $WideStatusCatalog
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($Paired -and ($Flavor -ne 'both' -or $SkipPerf -or $IncludeTransform -or $SoakRounds -ne 0)) {
    throw 'Use -Paired -SoakRounds 0 with both flavors. Stress and transform tests are separate runs.'
}
if ($WideStatusCatalog) {
    if ($Paired -or $SkipPerf -or $Flavor -eq 'baseline') { throw 'wide_requires_current' }
    $WideStatusCatalog = (Resolve-Path -LiteralPath $WideStatusCatalog).Path
    $Flavor = 'current'
    $SkipHistory = $true
}
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$id = [guid]::NewGuid().ToString('N').Substring(0,12)
$network = "lw-qa-$id"
$mysql = "lw-mysql-$id"
$oracle = "lw-ora-$id"
$doris = "lw-doris-$id"
$evidence = Join-Path $root "artifacts/plugin-migration/live/$id"
$null = New-Item -ItemType Directory -Path $evidence
$transcript = Join-Path $evidence 'run.txt'
$flavors = if ($Flavor -eq 'both') { 'baseline','current' } else { $Flavor }
$started = [System.Collections.Generic.List[string]]::new()
$failed = [System.Collections.Generic.List[string]]::new()
$envNames = 'MYSQL_PASSWORD','MYSQL_ROOT_PASSWORD','APP_USER_PASSWORD','ORACLE_PASSWORD','LW_QA_MYSQL','LW_QA_ORA','LW_QA_RUN','LW_QA_EVIDENCE'
$prior = @{}
foreach ($name in $envNames) { $prior[$name] = [Environment]::GetEnvironmentVariable($name) }

function Write-RunLog([string]$Text) {
    "$(Get-Date -Format o) $Text" | Tee-Object -FilePath $transcript -Append
}

function Use-Flavor([string]$Name) {
    $env:LW_QA_EVIDENCE = Join-Path $evidence $Name
    $null = New-Item -ItemType Directory -Path $env:LW_QA_EVIDENCE -Force
}

function New-TemporaryPassword {
    'Lw9' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(12)).ToLowerInvariant()
}

function Start-TestContainer([string]$Name, [string[]]$Options) {
    $null = docker run --rm --detach --pull never --name $Name --network $network --label "lethewake.qa=$id" @Options
    if ($LASTEXITCODE -ne 0) { throw "container_start_failed $Name" }
    $started.Add($Name)
    Write-RunLog "Started $Name"
}

function Invoke-Harness([string]$Harness, [string]$Label, [string[]]$Parameters) {
    $log = Join-Path $env:LW_QA_EVIDENCE "$Label.txt"
    $dll = Join-Path $PSScriptRoot "bin/$variant/$Harness/net11.0/LetheWake.Qa.$Harness.dll"
    Write-RunLog "Starting $variant/$Label"
    & dotnet $dll @Parameters *> $log
    if ($LASTEXITCODE -ne 0) {
        $failed.Add("$variant/$Label")
        Write-RunLog "FAIL $variant/$Label ($LASTEXITCODE)"
    } else {
        Write-RunLog "PASS $variant/$Label"
    }
}

function Build-Harness([string]$Harness) {
    $log = Join-Path $env:LW_QA_EVIDENCE "build-$Harness.txt"
    & dotnet build "$PSScriptRoot/Integration.csproj" -c Release "-p:Flavor=$variant" "-p:Harness=$Harness" -v:q *> $log
    if ($LASTEXITCODE -ne 0) { throw "harness_build_failed $variant/$Harness" }
    $output = Join-Path $PSScriptRoot "bin/$variant/$Harness/net11.0"
    $hashes = Get-ChildItem -LiteralPath $output -Filter 'LetheWake.*.dll' | Get-FileHash -Algorithm SHA256
    $hashes | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath "$env:LW_QA_EVIDENCE/hashes-$Harness.json"
}

function Invoke-WideBenchmark {
    # Only install the explicitly pinned sample transform. No other package
    # selected in the development catalog is copied or loaded by the harness.
    $selection = Get-Content -LiteralPath (Join-Path $WideStatusCatalog 'enabled.json') -Raw | ConvertFrom-Json
    $pinned = @($selection.packages | Where-Object { $_.packageId -ceq 'example.status' -and $_.packageVersion -ceq '1.0.0' })
    if ($pinned.Count -ne 1 -or $pinned[0].sha256 -notmatch '^[0-9a-f]{64}$') { throw 'missing_pinned_status' }
    $package = Join-Path $WideStatusCatalog 'example.status/1.0.0'
    $catalog = Join-Path $env:LW_QA_EVIDENCE 'plugins'
    $copy = Join-Path $catalog 'example.status/1.0.0'
    $null = New-Item -ItemType Directory -Path $copy
    foreach ($file in 'Example.Status.dll','Example.Status.deps.json','Example.Status.pdb','plugin.json') {
        if (Test-Path -LiteralPath (Join-Path $package $file)) {
            Copy-Item -LiteralPath (Join-Path $package $file) -Destination $copy
        }
    }
    @{ packages = $pinned } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $catalog 'enabled.json')
    Build-Harness Perf
    Invoke-Harness Perf wide-seed @('wide','seed')
    if ($failed.Count) { throw 'wide_seed_failed' }
    $modes = @('plain','builtin','external')
    for ($i=0; $i -le $Runs; $i++) {
        foreach ($j in 0,1,2) {
            $mode = $modes[($i + $j) % 3]
            $label = if ($i) { "wide-$mode-$i" } else { "wide-$mode-warmup" }
            Invoke-Harness Perf $label @('wide',$mode)
            if ($failed.Count) { throw "wide_load_failed $label" }
        }
    }
    $results = Get-ChildItem -LiteralPath $env:LW_QA_EVIDENCE -Filter 'wide_*.json' |
        ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json }
    $hashes = @($results | Where-Object { $_.mode -in 'builtin','external' } |
        Select-Object -ExpandProperty fullRowSha256 -Unique)
    if ($hashes.Count -ne 1 -or $results.Count -ne 3*($Runs+1)) { throw 'status_output_mismatch' }
    Write-RunLog "PASS identical mapped hashes $($hashes[0])"
}

function Set-TemporaryHistoryRate([int]$Seconds, [int]$Size) {
    # The disposable FE otherwise polls once per 120s. The default 50-record
    # batch can leave a label behind thousands of unrelated benchmark PUTs.
    if ($doris -ne "lw-doris-$id" -or !$started.Contains($doris)) { throw 'unknown_test_container' }
    $sql = 'ADMIN SET FRONTEND CONFIG ("fetch_stream_load_record_interval_second" = "' + $Seconds + '");'
    $null = docker exec $doris mysql -uroot '--host=127.0.0.1' -P9030 -e $sql
    if ($LASTEXITCODE -ne 0) { throw 'history_interval_failed' }
    $response = docker exec $doris curl -fsS -X POST "http://127.0.0.1:8040/api/update_config?stream_load_record_batch_size=$Size"
    if ($LASTEXITCODE -ne 0 -or ($response | ConvertFrom-Json).status -ne 'OK') { throw 'history_batch_failed' }
    Write-RunLog "Local history interval=$Seconds batch=$Size"
}

$owned = $false
try {
    Write-RunLog "Isolation $id. Results $evidence"
    Write-RunLog "Flavor=$Flavor Runs=$Runs Paired=$Paired Transform=$IncludeTransform SoakRounds=$SoakRounds PauseMs=$PauseMs"
    $null = docker network create --label "lethewake.qa=$id" $network
    if ($LASTEXITCODE -ne 0) { throw 'network_start_failed' }
    $owned = $true
    $env:LW_QA_RUN = $id
    $env:MYSQL_ROOT_PASSWORD = New-TemporaryPassword
    $env:MYSQL_PASSWORD = New-TemporaryPassword
    $env:APP_USER_PASSWORD = New-TemporaryPassword
    $env:ORACLE_PASSWORD = New-TemporaryPassword
    Start-TestContainer $mysql @('-p','127.0.0.1:23306:3306','-e','MYSQL_DATABASE=lw_qa','-e','MYSQL_USER=lw_qa','-e','MYSQL_PASSWORD','-e','MYSQL_ROOT_PASSWORD','mysql:8.4')
    if (!$WideStatusCatalog) {
        Start-TestContainer $oracle @('-p','127.0.0.1:21521:1521','-e','APP_USER=LW_QA','-e','APP_USER_PASSWORD','-e','ORACLE_PASSWORD','gvenzl/oracle-free:23-slim-faststart')
    }
    Start-TestContainer $doris @('-p','127.0.0.1:29030:9030','-p','127.0.0.1:28030:8030','-p','127.0.0.1:28040:8040','--ulimit','nofile=1048576:1048576','apache/doris:all-in-one-4.1.3')
    $env:LW_QA_MYSQL = "Server=127.0.0.1;Port=23306;User ID=lw_qa;Password=$env:MYSQL_PASSWORD;Database=lw_qa;SslMode=Disabled;AllowPublicKeyRetrieval=true"
    $env:LW_QA_ORA = "Data Source=127.0.0.1:21521/FREEPDB1;User Id=LW_QA;Password=$env:APP_USER_PASSWORD"
    foreach ($key in 'MYSQL_PASSWORD','MYSQL_ROOT_PASSWORD','APP_USER_PASSWORD','ORACLE_PASSWORD') { [Environment]::SetEnvironmentVariable($key,$null) }
    $until = [DateTime]::UtcNow.AddMinutes(5)
    do {
        Start-Sleep -Seconds 4
        $null = docker exec $mysql bash -lc 'MYSQL_PWD="$MYSQL_PASSWORD" mysql -ulw_qa lw_qa -Nse "SELECT 1"' 2>$null
        $myReady = $LASTEXITCODE -eq 0
        $oraReady = 'unused'
        if (!$WideStatusCatalog) {
            $null = docker exec $oracle healthcheck.sh 2>$null
            $oraReady = $LASTEXITCODE -eq 0
        }
        $doReady = (docker inspect --format '{{.State.Health.Status}}' $doris) -eq 'healthy'
        Write-RunLog "MySQL=$myReady Oracle=$oraReady Doris=$doReady"
        if ([DateTime]::UtcNow -gt $until) { throw 'isolation_timeout' }
    } until ($myReady -and $oraReady -and $doReady)
    $containerNames = $started.ToArray()
    docker inspect --format '{{.Name}} {{.Image}} {{json .NetworkSettings.Ports}}' @containerNames | Set-Content -LiteralPath "$evidence/containers.txt"
    if (!$SkipHistory) {
        # Enable history only on this run's disposable BE, never on an existing server.
        $result = docker exec $doris curl -fsS -X POST 'http://127.0.0.1:8040/api/update_config?enable_stream_load_record=true'
        Write-RunLog "Local history setting $result"
    }
    $seeded = $false
    foreach ($variant in $flavors) {
        Use-Flavor $variant
        if ($WideStatusCatalog) {
            Invoke-WideBenchmark
            continue
        }
        foreach ($h in 'Live','Delay','Protocol','Perf') { Build-Harness $h }
        Invoke-Harness Live scenarios @('mysql','oracle','mlog','mysql-cold','oracle-cold','mysql-window','oracle-window','mlog-purge')
        Invoke-Harness Delay delay @()
        if ($SkipHistory) { Invoke-Harness Protocol protocol @() }
        else {
            Set-TemporaryHistoryRate 5 5000
            try { Invoke-Harness Protocol protocol @('wait') }
            finally { Set-TemporaryHistoryRate 120 50 }
        }
        if (!$SkipPerf -and !$Paired) {
            if (!$seeded) {
                Invoke-Harness Perf seed @('seed')
                if ($failed.Contains("$variant/seed")) { throw 'seed_failed' }
                $seeded = $true
            }
            $modes = @($variant)
            if ($IncludeTransform -and $variant -eq 'current') { $modes += 'transform' }
            foreach ($mode in $modes) {
                Invoke-Harness Perf "$mode-warmup" @($mode)
                for ($i=1; $i -le $Runs; $i++) { Invoke-Harness Perf "$mode-$i" @($mode) }
            }
            Invoke-Harness Perf slow @($variant,100)
            if ($SoakRounds -gt 0) { Invoke-Harness Perf soak @('soak',$SoakRounds,25,$PauseMs) }
        }
    }
    if ($Paired) {
        $variant = 'baseline'
        Use-Flavor $variant
        Invoke-Harness Perf seed @('seed')
        if ($failed.Contains('baseline/seed')) { throw 'seed_failed' }
        # Each executable is frozen in its own output directory before warmup.
        # Reverse pair order each round to balance start order and compaction.
        for ($i = 0; $i -le $Runs; $i++) {
            $pair = if ($i % 2 -eq 0) { 'baseline','current' } else { 'current','baseline' }
            foreach ($variant in $pair) {
                Use-Flavor $variant
                $label = if ($i -eq 0) { "$variant-warmup" } else { "$variant-$i" }
                Invoke-Harness Perf $label @($variant)
            }
        }
    }
    if ($failed.Count) { throw "failed_checks $($failed -join ', ')" }
} finally {
    foreach ($name in $started) {
        $null = docker stop --time 8 $name
        Write-RunLog "Stopped $name (exit $LASTEXITCODE)"
    }
    if ($owned) {
        $null = docker network rm $network
        Write-RunLog "Removed network $network (exit $LASTEXITCODE)"
    }
    foreach ($name in $envNames) { [Environment]::SetEnvironmentVariable($name, $prior[$name]) }
    $remaining = docker ps -a --filter "label=lethewake.qa=$id" --format '{{.Names}}'
    if ($LASTEXITCODE -ne 0 -or $remaining) { throw "incomplete_container_cleanup $remaining" }
    $networks = docker network ls --filter "label=lethewake.qa=$id" --format '{{.Name}}'
    if ($LASTEXITCODE -ne 0 -or $networks) { throw "incomplete_network_cleanup $networks" }
    Write-RunLog 'No test containers or networks remain.'
}
