#Requires -Version 7.2
[CmdletBinding()]
param(
    [ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$RunId = [guid]::NewGuid().ToString('N').Substring(0,10),
    [ValidateSet('win-x64','linux-x64')][string[]]$Platforms = @('win-x64','linux-x64'),
    [switch]$Repack
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$run = Join-Path $repo "artifacts/distributions/$RunId"
$feed = Join-Path $run 'feed'
$demo = Join-Path $run 'demo'
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
function Invoke-PackStep([string[]]$Arguments) {
    & dotnet @Arguments -p:NuGetAudit=false --nologo -v:q 2>&1 | Out-File "$run/build.log" -Append
    if ($LASTEXITCODE) { throw (Get-Content "$run/build.log" -Tail 12 | Out-String) }
}
if (!$Repack) {
    if (Test-Path $run) { throw 'Choose a fresh RunId.' }
    New-Item -ItemType Directory -Path $feed,$demo | Out-Null
    Write-Host "Preparing SDK and demo in $run"
    foreach ($p in @('src/LetheWake.Contracts','sdk/LetheWake.Sdk','sdk/LetheWake.Sdk.Testing','sdk/LetheWake.Templates')) {
        Invoke-PackStep @('pack',"$repo/$p",'-c','Release','-o',$feed,'--source',$feed,'--artifacts-path',"$run/build/sdk")
    }
    foreach ($name in @('Example.Orders','Example.Audit','Example.Status')) {
        $consumer = "$run/examples/$name"
        New-Item -ItemType Directory -Path $consumer | Out-Null
        foreach ($file in @("$name.csproj",'plugin.json','PluginFactory.cs')) {
            Copy-Item -LiteralPath "$repo/samples/plugins/$name/$file" -Destination $consumer
        }
        $folder = "$demo/plugins/" + $name.ToLowerInvariant() + '/1.0.0'
        Invoke-PackStep @('publish',$consumer,'-c','Release','--source',$feed,"-p:RestorePackagesPath=$run/packages",'-p:DebugType=None','-o',$folder)
    }
    $tool = "$run/packages/lethewake.sdk/1.0.0/tools/net11.0/LetheWake.Sdk.dll"
    & dotnet $tool lock "$demo/plugins" example.orders/1.0.0 example.audit/1.0.0 example.status/1.0.0
    if ($LASTEXITCODE) { throw 'Demo lock failed' }
    Copy-Item -LiteralPath "$repo/samples/plugins/input" -Recurse -Destination $demo
    Copy-Item -LiteralPath "$repo/samples/plugins/lethewake.v2.json" -Destination $demo
}
foreach ($rid in $Platforms) {
    $dist = Join-Path $run "LetheWake-$rid"
    if (!$Repack) {
        foreach ($kind in @('Web','Cli','Watchdog')) {
            Write-Host "Publishing $rid $kind"
            $dest = Join-Path $dist $kind.ToLowerInvariant()
            Invoke-PackStep @('publish',"$repo/src/LetheWake.Host.$kind",'-c','Release','--source',$cache,
              '--artifacts-path',"$run/build/$rid-$kind",'-r',$rid,'--self-contained','true',
              '-p:PublishReadyToRun=false','-p:DebugType=None','-p:LetheWakeTargets=all','-o',$dest)
        }
        Copy-Item -LiteralPath $demo -Destination $dist -Recurse
        foreach ($folder in @('configs','docs','deploy')) {
            New-Item -ItemType Directory "$dist/$folder" | Out-Null
        }
        Copy-Item -LiteralPath "$repo/configs/lethewake.sample.json","$repo/configs/doris-4.0-ddl-template.sql" -Destination "$dist/configs"
    }
    Copy-Item -LiteralPath "$repo/README.md","$repo/README.zh-CN.md","$repo/LICENSE","$repo/deploy/START.md" -Destination $dist
    Copy-Item -LiteralPath "$repo/deploy/UPGRADE.md","$repo/deploy/START.md" -Destination "$dist/deploy"
    Copy-Item -LiteralPath "$repo/docs/CONNECTIONS.md","$repo/docs/CONNECTIONS.zh-CN.md","$repo/docs/wordmark.svg" -Destination "$dist/docs"
    foreach ($section in 'screenshots','plugins','configuration','databases','development','getting-started','operations','reference') {
        Copy-Item -LiteralPath "$repo/docs/$section" -Recurse -Destination "$dist/docs" -Force
    }
    $startGuide = Join-Path $dist 'START.md'
    $guide = [IO.File]::ReadAllText($startGuide).Replace('(../README', '(README').Replace('(UPGRADE.md)', '(deploy/UPGRADE.md)')
    [IO.File]::WriteAllText($startGuide, $guide)
    # Keep guides local in both archives, linking source-only files to GitHub.
    $guides = @("$dist/README.md","$dist/README.zh-CN.md") + (Get-ChildItem "$dist/docs" -Filter '*.md' -Recurse -File).FullName
    foreach ($file in $guides) {
        $readme = [IO.File]::ReadAllText($file)
        $readme = $readme -replace '\]\((?:\.\./)*((?:src|samples|sdk|tests)/(?:[^)]*/)?)\)','](https://github.com/RGXShark/LetheWake/tree/main/$1)'
        $readme = $readme -replace '\]\((?:\.\./)*((?:src|samples|sdk|tests)/[^)]+|global\.json|deploy/(?!UPGRADE\.md|START\.md)[^)]+)\)','](https://github.com/RGXShark/LetheWake/blob/main/$1)'
        [IO.File]::WriteAllText($file, $readme)
    }
    Copy-Item -LiteralPath "$repo/src/LetheWake.Host.Web/wwwroot" -Recurse -Destination "$dist/web" -Force
    if ($rid -eq 'win-x64') {
        Copy-Item -LiteralPath "$repo/deploy/Start-LetheWake.cmd" -Destination $dist
        Compress-Archive -Path $dist -DestinationPath "$dist.zip" -Force
    } else {
        Copy-Item -LiteralPath "$repo/deploy/lethewake.sh" -Destination $dist
        $script = Join-Path $dist 'lethewake.sh'
        [IO.File]::WriteAllText($script,[IO.File]::ReadAllText($script).Replace("`r",""))
        & python "$repo/deploy/pack-tar.py" $dist
        if ($LASTEXITCODE) { throw 'Linux tar failed' }
    }
}
Compress-Archive -Path "$feed/*.nupkg" -DestinationPath "$run/LetheWake-plugin-sdk.zip" -Force
$checksums = Get-ChildItem -Path "$run/*.zip","$run/*.tar.gz" | Sort-Object Name | ForEach-Object {
    (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name
}
[IO.File]::WriteAllText("$run/SHA256SUMS.txt", ($checksums -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
Get-Content "$run/SHA256SUMS.txt"
