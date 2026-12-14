#Requires -Version 7.2
<#
.SYNOPSIS
    Verify nine isolated LetheWake release combinations on a Windows build machine.
.DESCRIPTION
    Requires a .NET 11 SDK, cached NuGet/runtime packs, and a local Linux image with
    bash, ICU and coreutils. The image is started without networking and with its
    database entrypoint replaced. Only generated fixtures are exposed, read-only.
    -BuildOnly and -ContainerOnly split the phases across Docker permission boundaries.
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')]
    [string]$RunId = ('run-' + [guid]::NewGuid().ToString('N').Substring(0, 10)),
    [string]$Image = 'postgres:18',
    [switch]$BuildOnly,
    [switch]$ContainerOnly
)

$ErrorActionPreference = 'Stop'
if ($BuildOnly -and $ContainerOnly) { throw 'Choose one release phase.' }
if (!$IsWindows -and !$ContainerOnly) { throw 'The framework-dependent Windows smoke tests require a Windows build host.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$run = Join-Path $repo "artifacts/plugin-migration/release/$RunId"
$payload = Join-Path $run 'payload'
$feed = Join-Path $run 'feed'
$build = Join-Path $run 'build'
$log = Join-Path $run 'commands.log'
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }

function Invoke-ReleaseDotnet {
    param([string[]]$Arguments)
    Add-Content -LiteralPath $log -Value ('dotnet ' + ($Arguments -join ' '))
    & dotnet @Arguments 2>&1 | Out-File -FilePath $log -Append
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet failed ($LASTEXITCODE). $(Get-Content -LiteralPath $log -Tail 14 | Out-String)"
    }
}

function Assert-ReleaseCatalog {
    param([string]$Name, [string]$Stage, $Response)
    if ($Response.diagnostics.Count) { throw "$Name $Stage diagnostics: $($Response.diagnostics | ConvertTo-Json -Compress)" }
    $entries = if ($Name.StartsWith('Cli')) { $Response.providers } else { $Response.entries }
    $expected = @('lethewake.filter','lethewake.rename','lethewake.convert','lethewake.map')
    if ($Name -notlike '*-plugins') { $expected += 'lethewake.doris' }
    if ($Name -like '*-all' -or $Name -like '*-oracle+doris') { $expected += 'lethewake.oracle' }
    if ($Name -like '*-all' -or $Name -like '*-mysql+doris') { $expected += 'lethewake.mysql' }
    if ($Stage -eq 'enabled') { $expected += 'example.orders.ndjson','example.status.map','example.audit.ledger' }
    $actual = @($entries | ForEach-Object { $_.descriptor.id } | Sort-Object)
    if (($actual -join '|') -cne (($expected | Sort-Object) -join '|')) {
        throw "$Name $Stage unexpected providers: $($actual -join ', ')"
    }
    $private = @()
    if ($Stage -eq 'enabled') {
        foreach ($item in @(@('example.orders.ndjson',1),@('example.status.map',2))) {
            $id, $major = $item
            $proof = ($entries | Where-Object { $_.descriptor.id -eq $id }).descriptor.labelEn
            $pattern = if ($Name -like '*-all' -or $Name -like '*-plugins') {
                "^fixture-$major-sqlite-[0-9]{7,}$"
            } else { "^fixture-$major$" }
            if ($proof -notmatch $pattern) { throw "$Name private dependency not loaded for $id ($proof)" }
            $private += $proof
        }
    }
    if (!$Response.catalogVersion) { throw "$Name missing catalog version" }
    return [pscustomobject]@{ name=$Name; phase=$Stage; catalog=$Response.catalogVersion; ids=$actual; privateDependencies=$private }
}

function Get-WindowsReleaseCatalog {
    param([string]$Name, [string]$Stage, [string]$Directory, [string]$File)
    $root = if ($Stage -eq 'enabled') { Join-Path $payload 'plugins' } else { Join-Path $run 'missing' }
    if ($Name.StartsWith('Cli')) {
        $result = & $File plugins list --plugins $root --json
        if ($LASTEXITCODE) { throw "$Name list failed" }
        return $result | Out-String | ConvertFrom-Json -Depth 100
    }

    $start = [System.Diagnostics.ProcessStartInfo]::new($File)
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = 'Hidden'
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $cfg = Join-Path $run "$Name-empty.json"
    @{ ProjectName='release-probe'; StateDbPath=(Join-Path $run "$Name.db") } | ConvertTo-Json | Set-Content -LiteralPath $cfg
    foreach ($value in @('--config',$cfg,'--plugins',$root,'--urls','http://127.0.0.1:0')) { $start.ArgumentList.Add($value) }
    $process = [System.Diagnostics.Process]::Start($start)
    $errors = $process.StandardError.ReadToEndAsync()
    try {
        $deadline = [datetime]::UtcNow.AddSeconds(30)
        do {
            $line = $process.StandardOutput.ReadLineAsync().WaitAsync([timespan]::FromSeconds(30)).GetAwaiter().GetResult()
            if ($null -eq $line) { throw "$Name exited early: $($errors.GetAwaiter().GetResult())" }
            if ($line -match 'http://127\.0\.0\.1:\d+') {
                $url = $Matches[0]
                $null = $process.StandardOutput.ReadToEndAsync()
                $catalog = Invoke-RestMethod -Uri "$url/api/plugins" -TimeoutSec 15 -NoProxy
                $asset = Invoke-WebRequest -Uri "$url/symbols.svg" -TimeoutSec 15 -NoProxy
                if ($asset.StatusCode -ne 200) { throw "$Name static assets missing" }
                return $catalog
            }
        } while ([datetime]::UtcNow -lt $deadline)
        throw "$Name did not start listening"
    }
    finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Publish-PluginFixtures {
    $packages = Join-Path $run 'packages'
    foreach ($project in @('src/LetheWake.Contracts','sdk/LetheWake.Sdk','sdk/LetheWake.Sdk.Testing','sdk/LetheWake.Templates')) {
        Invoke-ReleaseDotnet @('pack',(Join-Path $repo $project),'-c','Release','-o',$feed,'--artifacts-path',
            (Join-Path $build 'sdk'),'--source',$feed,'-p:NuGetAudit=false','--nologo')
    }

    # Two private packages share an assembly name but have different major versions.
    # Probe a renamed, package-local native runtime asset without opening any database.
    $native = Join-Path $cache 'sqlitepclraw.lib.e_sqlite3/2.1.11/runtimes/linux-x64/native/libe_sqlite3.so'
    Add-Content -LiteralPath $log -Value ("Native test asset SHA256 " + (Get-FileHash -LiteralPath $native).Hash)
    foreach ($version in 1,2) {
        $lib = New-Item -ItemType Directory -Path (Join-Path $run "lib$version")
        Copy-Item -LiteralPath $native -Destination (Join-Path $lib 'liblw_fixture.so')
        @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework><Version>$version.0.0</Version></PropertyGroup>
  <ItemGroup>
    <None Update="liblw_fixture.so" Pack="true" PackagePath="runtimes/linux-x64/native/liblw_fixture.so" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $lib 'Release.Marker.csproj')
        @'
using System;
using System.Runtime.InteropServices;
namespace Release;
public static class Marker
{
    [DllImport("liblw_fixture.so", EntryPoint = "sqlite3_libversion_number")]
    private static extern int NativeVersion();

    public static string Verify(int expected)
    {
        var actual = typeof(Marker).Assembly.GetName().Version!.Major;
        if (expected != actual) throw new InvalidOperationException("private_version_mismatch");
        if (!OperatingSystem.IsLinux()) return $"fixture-{actual}";
        var native = NativeVersion();
        if (native < 3000000) throw new InvalidOperationException("native_version_mismatch");
        return $"fixture-{actual}-sqlite-{native}";
    }
}
'@ | Set-Content -LiteralPath (Join-Path $lib 'Marker.cs')
        Invoke-ReleaseDotnet @('pack',$lib.FullName,'-c','Release','-o',$feed,'--artifacts-path',
            (Join-Path $build "lib$version"),'--source',$feed,'-p:NuGetAudit=false','--nologo')
    }

    foreach ($name in @('Example.Orders','Example.Status','Example.Audit')) {
        $consumer = New-Item -ItemType Directory -Path (Join-Path $run $name)
        $source = Join-Path $repo "samples/plugins/$name"
        foreach ($file in @("$name.csproj",'PluginFactory.cs','plugin.json')) {
            Copy-Item -LiteralPath (Join-Path $source $file) -Destination $consumer.FullName
        }
        if ($name -ne 'Example.Audit') {
            $version = if ($name -eq 'Example.Orders') { 1 } else { 2 }
            $project = Join-Path $consumer "$name.csproj"
            $xml = Get-Content -LiteralPath $project -Raw
            $xml.Replace('</ItemGroup>', "<PackageReference Include=""Release.Marker"" Version=""$version.0.0"" /></ItemGroup>") |
                Set-Content -LiteralPath $project
            $title = if ($version -eq 1) { '"NDJSON orders"' } else { '"Order status mapping"' }
            $fixture = Join-Path $consumer 'PluginFactory.cs'
            $code = Get-Content -LiteralPath $fixture -Raw
            if (!$code.Contains($title)) { throw 'Sample descriptor changed; update private dependency fixture.' }
            $code.Replace($title, "global::Release.Marker.Verify($version)") | Set-Content -LiteralPath $fixture
        }
        $folder = Join-Path $payload ('plugins/' + $name.ToLowerInvariant() + '/1.0.0')
        Invoke-ReleaseDotnet @('publish',$consumer.FullName,'-c','Release','-o',$folder,'--artifacts-path',
            (Join-Path $build $name),'--source',$feed,"-p:RestorePackagesPath=$packages",'-p:NuGetAudit=false','--nologo')
        if (Test-Path -LiteralPath (Join-Path $folder 'LetheWake.Contracts.dll')) { throw "$name embedded Contracts" }
        if ($name -ne 'Example.Audit') {
            $identity = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $folder 'Release.Marker.dll'))
            if ($identity.Version.Major -ne $version) { throw "$name wrong private dependency" }
        }
    }
    $tool = Join-Path $packages 'lethewake.sdk/1.0.0/tools/net11.0/LetheWake.Sdk.dll'
    Invoke-ReleaseDotnet @($tool,'lock',(Join-Path $payload 'plugins'),'example.orders/1.0.0','example.audit/1.0.0','example.status/1.0.0')
    $demo = New-Item -ItemType Directory -Path (Join-Path $payload 'demo')
    Copy-Item -LiteralPath (Join-Path $repo 'samples/plugins/input') -Destination $demo.FullName -Recurse
    Copy-Item -LiteralPath (Join-Path $repo 'samples/plugins/lethewake.v2.json') -Destination $demo.FullName
}

function Publish-ReleaseMatrix {
    $reports = @()
    foreach ($kind in @('Cli','Web','Watchdog')) {
        $targets = if ($kind -eq 'Watchdog') { @('all') } else { @('all','mysql+doris','oracle+doris','plugins') }
        foreach ($target in $targets) {
            $name = "$kind-$target"
            $work = Join-Path $build $name
            $linux = $target -in 'plugins','all'
            $folder = Join-Path $(if ($linux) { $payload } else { $run }) $name
            $binary = switch ($kind) { 'Cli' { 'lethewake' } 'Web' { 'lethewake-web' } 'Watchdog' { 'lethewake-watchdog' } }
            $parameters = @('publish',(Join-Path $repo "src/LetheWake.Host.$kind"),'-c','Release','-o',$folder,
                '--artifacts-path',$work,'--source',$cache,'-p:NuGetAudit=false','-p:PublishReadyToRun=false','--nologo')
            if ($linux) {
                $parameters += '-r','linux-x64','--self-contained','true','-p:PublishSingleFile=true',
                    '-p:EnableCompressionInSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true'
            } else {
                $parameters += '-r','win-x64','--self-contained','false'
            }
            if ($kind -ne 'Watchdog') { $parameters += "-p:LetheWakeTargets=$target" }
            if ($target -eq 'plugins') { $parameters += '-p:EnableDorisSink=false' }
            Write-Host "Publishing $name"
            Invoke-ReleaseDotnet $parameters
            $file = Join-Path $folder $(if ($linux) { $binary } else { "$binary.exe" })
            $hash = (Get-FileHash -LiteralPath $file).Hash
            $deps = if ($linux) {
                Get-ChildItem -LiteralPath (Join-Path $work "obj/LetheWake.Host.$kind") -Recurse -Filter "$binary.deps.json"
            } else {
                Get-Item -LiteralPath (Join-Path $folder "$binary.deps.json")
            }
            $deps = @($deps)
            if ($deps.Count -ne 1) { throw "$name dependency manifest missing or ambiguous" }
            $manifest = Get-Content -Raw -LiteralPath $deps[0].FullName | ConvertFrom-Json -Depth 100 -AsHashtable
            $libraries = @($manifest.libraries.Keys | ForEach-Object { $_.Split('/')[0] })
            $oracle = $kind -ne 'Watchdog' -and $target -in 'all','oracle+doris'
            $mysql = $kind -ne 'Watchdog' -and $target -in 'all','mysql+doris'
            $doris = $kind -ne 'Watchdog' -and $target -ne 'plugins'
            $expected = @{
                'LetheWake.Sources.Oracle' = $oracle; 'Oracle.ManagedDataAccess.Core' = $oracle
                'LetheWake.Sources.MySql' = $mysql; 'MySqlConnector' = $doris
                'LetheWake.Sink.Doris' = $doris; 'LetheWake.PluginHost' = $kind -ne 'Watchdog'
                'LetheWake.Storage.Sqlite' = $kind -ne 'Watchdog'; 'Microsoft.Data.Sqlite' = $kind -ne 'Watchdog'
                'LetheWake.Sdk.Testing' = $false
            }
            foreach ($item in $expected.GetEnumerator()) {
                if (($libraries -contains $item.Key) -ne $item.Value) { throw "$name unexpected dependency set for $($item.Key)" }
            }
            if ($kind -eq 'Web') {
                foreach ($asset in Get-ChildItem -LiteralPath (Join-Path $repo 'src/LetheWake.Host.Web/wwwroot') -File) {
                    $served = (Get-FileHash -LiteralPath (Join-Path $folder "wwwroot/$($asset.Name)")).Hash
                    if ($served -ne (Get-FileHash -LiteralPath $asset.FullName).Hash) { throw "$name stale or missing $($asset.Name)" }
                }
            }
            $catalogs = @()
            $managed = $null
            if (!$linux) {
                $primary = Join-Path $folder "$binary.dll"
                $managed = (Get-FileHash -LiteralPath $primary).Hash
                foreach ($stage in @('empty','enabled','removed')) {
                    $response = Get-WindowsReleaseCatalog $name $stage $folder $file
                    $catalogs += Assert-ReleaseCatalog $name $stage $response
                }
                if ((Get-FileHash -LiteralPath $file).Hash -ne $hash -or (Get-FileHash -LiteralPath $primary).Hash -ne $managed) {
                    throw "$name application changed while loading plugins"
                }
            }
            $reports += [pscustomobject]@{
                Name=$name; Platform=$(if ($linux) { 'linux-x64' } else { 'win-x64' })
                Size=(Get-Item -LiteralPath $file).Length; Sha256=$hash; ManagedSha256=$managed
                Dependencies=$expected; Catalogs=$catalogs
            }
        }
    }
    $reports | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $run 'matrix.json')
}

function Invoke-LinuxMatrix {
    $probe = @'
set -euo pipefail
export HOME=/tmp DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/.net TZ=Asia/Shanghai DOTNET_NOLOGO=1
export LC_ALL=C
cd /tmp
test -n "$(find /usr/lib -name 'libicuuc.so.*' -print -quit)"
printf 'ICU\t%s\n' "$(find /usr/lib -name 'libicuuc.so.*' -print -quit)"
printf '{"ProjectName":"release-test","StateDbPath":"/tmp/empty.db"}' > /tmp/empty.json
emit() { printf 'CATALOG\t%s\t%s\t%s\n' "$1" "$2" "$(tr -d '\n\r' < "$3")"; }
request() {
  local method="$1" path="$2" response
  { exec 7<>/dev/tcp/127.0.0.1/5728; } 2>/dev/null || return 1
  printf '%s %s HTTP/1.0\r\nHost: 127.0.0.1\r\nX-LetheWake-Format: 2\r\nContent-Length: 0\r\nConnection: close\r\n\r\n' "$method" "$path" >&7
  response=$(cat <&7)
  exec 7>&-
  [[ "$response" == HTTP/*" 200 "* ]] || { echo "$response" >&2; return 1; }
  printf '%s' "${response#*$'\r\n\r\n'}"
}
append_orders() {
  local src="$1/input/orders.ndjson"
  [[ -z $(tail -c 1 "$src") ]] || echo >> "$src"
  cat "$1/input/append.ndjson" >> "$src"
}
sync_web() {
  local result
  result=$(request POST "/api/tables/orders/$1")
  echo "$result"
  [[ "$result" == *'"succeeded":true'* && "$result" == *"\"rowsLoaded\":$2"* ]]
}
for name in Cli-all Web-all Cli-plugins Web-plugins Watchdog-all; do
  case "$name" in
    Cli-*) bin=lethewake ;;
    Web-*) bin=lethewake-web ;;
    Watchdog-*) bin=lethewake-watchdog ;;
  esac
  root="/tmp/$name"
  mkdir -p "$root"
  cp -r "/release/$name/." "$root/"
  cp -r /release/demo "$root/demo"
  cd "$root"
  chmod +x "$bin"
  original=$(sha256sum "$bin" | cut -d' ' -f1)
  for stage in empty enabled removed; do
    # Switch one explicit deployment directory and retain the same binary.
    if [[ "$stage" == enabled ]]; then
      cp -r /release/plugins "$root/plugins"
    elif [[ "$stage" == removed ]]; then
      mv "$root/plugins" "$root/inactive"
    fi
    cfg=/tmp/empty.json
    if [[ "$stage" == enabled || "$bin" == lethewake-watchdog ]]; then cfg="$root/demo/lethewake.v2.json"; fi
    case "$bin" in
      lethewake)
        ./"$bin" plugins validate --json > catalog.json
        emit "$name" "$stage" catalog.json
        if [[ "$stage" == enabled ]]; then
          ./"$bin" check --config "$cfg"
          ./"$bin" preview --config "$cfg" --table orders --limit 2
          ./"$bin" sync-full --config "$cfg" --table orders
          append_orders "$root/demo"
          ./"$bin" sync-inc --config "$cfg" --table orders
          ./"$bin" sync-inc --config "$cfg" --table orders
          ./"$bin" pending --config "$cfg" --all-mappings --json > pending.json
          [[ "$(tr -d '[:space:]' < pending.json)" == '[]' ]]
        else
          ./"$bin" pending --config "$cfg" --all-mappings --json > pending.json
        fi
        ;;
      lethewake-web)
        ./"$bin" --config "$cfg" --urls http://127.0.0.1:5728 > web.log 2>&1 &
        webpid=$!
        for i in $(seq 1 100); do
          if request GET /api/plugins > catalog.json; then break; fi
          if ! kill -0 "$webpid" 2>/dev/null; then break; fi
          sleep .15
        done
        if ! test -s catalog.json; then cat web.log; exit 1; fi
        emit "$name" "$stage" catalog.json
        request GET / > index.html
        grep -q 'app.js' index.html
        request GET /api/overview > overview.json
        request GET /symbols.svg > symbols.svg
        if [[ "$stage" == enabled ]]; then
          request GET '/api/tables/orders/preview?limit=2' > preview.json
          grep -q '"rows":' preview.json
          sync_web sync-full 5
          append_orders "$root/demo"
          sync_web sync-inc 2
          sync_web sync-inc 0
        fi
        kill -TERM "$webpid"
        wait "$webpid"
        ;;
      lethewake-watchdog)
        # A missing heartbeat correctly returns 1. A config or loader error must never masquerade as health.
        rc=0
        ./"$bin" check --config "$cfg" --lang en-US > watchdog.log 2>&1 || rc=$?
        cat watchdog.log
        test "$rc" -eq 1
        grep -qi 'heartbeat' watchdog.log
        ./"$bin" notify-crash --config "$cfg" --lang en-US --log-tail-lines 0 </dev/null
        printf 'WATCHDOG\t%s\t%s\n' "$name" "$stage"
        ;;
    esac
    sum=$(sha256sum "$bin" | cut -d' ' -f1)
    test "$original" = "$sum"
    printf 'BINARY\t%s\t%s\t%s\n' "$name" "$stage" "$sum"
  done
  if [[ "$bin" != lethewake-watchdog ]]; then
    printf 'LEDGER\t%s\t%s\n' "$name" "$(cat "$root/demo/output/orders_checked/ledger.json")"
  fi
done
'@
    $probe.Replace("`r","") | Set-Content -LiteralPath (Join-Path $payload 'probe.sh') -Encoding utf8NoBOM -NoNewline
    $shellLog = Join-Path $run 'linux.log'
    $digest = & docker image inspect $Image --format '{{ .Id }}'
    if ($LASTEXITCODE -ne 0) { throw "Image is not cached: $Image" }
    $argsForDocker = @('run','--rm','--network','none','--pull=never','--read-only','--tmpfs','/tmp:exec,size=1152m',
        '--entrypoint','/bin/bash','--mount',"type=bind,src=$payload,dst=/release,readonly",$digest,'/release/probe.sh')
    Add-Content -LiteralPath $log -Value ('docker ' + ($argsForDocker -join ' '))
    & docker @argsForDocker 2>&1 | Out-File -LiteralPath $shellLog -Encoding utf8
    if ($LASTEXITCODE) { throw "Linux probe failed. $(Get-Content -LiteralPath $shellLog -Tail 9 | Out-String)" }

    $matrix = @(Get-Content -LiteralPath (Join-Path $run 'matrix.json') -Raw | ConvertFrom-Json -Depth 100)
    if ($matrix.Count -ne 9) { throw 'Missing release combinations' }
    $catalogs = @($matrix | ForEach-Object { $_.Catalogs })
    $binaries = @()
    $ledgers = @()
    $watchdog = @()
    foreach ($line in Get-Content -LiteralPath $shellLog) {
        $part = $line.Split("`t")
        switch ($part[0]) {
            'CATALOG' {
                $catalogs += Assert-ReleaseCatalog $part[1] $part[2] ($part[3] | ConvertFrom-Json -Depth 100)
            }
            'BINARY' {
                $hostRow = $matrix | Where-Object { $_.Name -eq $part[1] }
                if ($hostRow.Sha256 -ne $part[3]) { throw "Runtime hash mismatch for $($part[1])" }
                $binaries += "$($part[1])/$($part[2])"
            }
            'WATCHDOG' { $watchdog += $part[2] }
            'LEDGER' {
                $ledger = $part[2] | ConvertFrom-Json -Depth 100 -AsHashtable
                if ($ledger.Rows.Count -ne 7 -or $ledger.Batches.Count -ne 2 -or $ledger.Rows['1'].status -ne 'new' -or
                    $ledger.Rows['6'].status -ne 'paid' -or $ledger.Rows['7'].status -ne 'shipped') {
                    throw "$($part[1]) ledger count or transform mismatch"
                }
                $ledgers += [pscustomobject]@{ name=$part[1]; rows=$ledger.Rows.Count; batches=$ledger.Batches.Count }
            }
        }
    }
    if ($catalogs.Count -ne 24 -or $binaries.Count -ne 15 -or $watchdog.Count -ne 3 -or $ledgers.Count -ne 4) {
        throw 'Incomplete runtime matrix'
    }
    foreach ($target in 'all','oracle+doris','mysql+doris','plugins') {
        $phases = @{}
        foreach ($stage in 'empty','enabled','removed') {
            $pair = @($catalogs | Where-Object { $_.phase -eq $stage -and $_.name -in @("Cli-$target","Web-$target") })
            if ($pair.Count -ne 2 -or $pair[0].catalog -cne $pair[1].catalog) { throw "$target $stage host catalogs disagree" }
            $phases[$stage] = $pair[0].catalog
        }
        if ($phases['empty'] -ne $phases['removed'] -or $phases['enabled'] -eq $phases['empty']) {
            throw "$target installation did not produce distinct and reversible catalog versions"
        }
    }

    $summary = [ordered]@{
        RunId=$RunId; Sdk=(& dotnet --version); Image=$digest; Icu=(Get-Content -LiteralPath $shellLog -First 1)
        Packages=$matrix.Count; Catalogs=$catalogs; HashChecks=$binaries; Watchdog=$watchdog; Ledgers=$ledgers
    }
    $summary | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $run 'verified.json')
    Write-Host "PASS: 9 packages, $($catalogs.Count) catalog snapshots, 4 ledgers, 3 watchdog cases. $run"
}

if (!$ContainerOnly) {
    if (Test-Path -LiteralPath $run) { throw "Choose a fresh -RunId: $run" }
    $null = New-Item -ItemType Directory -Path $run,$feed,$payload -Force
    Write-Host "Release run $RunId"
    Publish-PluginFixtures
    Publish-ReleaseMatrix
}
if (!$BuildOnly) { Invoke-LinuxMatrix }
