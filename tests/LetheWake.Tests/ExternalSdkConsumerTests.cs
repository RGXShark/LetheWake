using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.PluginHost;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Builds the packages into a local feed. All generated consumers live outside the
/// repository and use their own template hive and NuGet cache. No external feed,
/// database service, installed template or pre-existing build output is required.
/// </summary>
public sealed class ExternalSdkConsumerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lw-sdk-");
    private readonly string _repo = FindRepo();
    private string At(params string[] parts) => Path.Combine(_root.FullName, Path.Combine(parts));
    private string Feed => At("feed");
    private string Plugins => At("plugins");
    private string Folder(string id) => At("plugins", id, "1.0.0");

    [Fact]
    public async Task OfflineTemplates_InstallRunRecoverAndIsolatePrivateDependencies()
    {
        Directory.CreateDirectory(Feed);
        File.Copy(Path.Combine(_repo, "global.json"), At("global.json"));
        await File.WriteAllTextAsync(At("NuGet.Config"),
            """<configuration><packageSources><clear/><add key="local" value="./feed" /></packageSources></configuration>""");
        foreach (var project in new[] { "src/LetheWake.Contracts", "sdk/LetheWake.Sdk", "sdk/LetheWake.Sdk.Testing", "sdk/LetheWake.Templates" })
        {
            await DotnetAsync("pack", Path.Combine(_repo, project), "-c", "Release", "-o", Feed,
                "--source", Feed, "--artifacts-path", At("pack"), "-p:NuGetAudit=false");
        }
        await DotnetAsync("new", "install", At("feed", "LetheWake.Templates.1.0.0.nupkg"));
        foreach (var (kind, name) in new[] { ("source", "Example.Orders"), ("sink", "Example.Audit"), ("transform", "Example.Status") })
        {
            await DotnetAsync("new", "lethewake-" + kind, "--name", name, "--output", At(name), "--no-update-check");
            var file = At(name, name + ".csproj");
            var project = await File.ReadAllTextAsync(file);
            Assert.Contains("LetheWake.Sdk", project);
            Assert.DoesNotContain("ProjectReference", project);
            Assert.DoesNotContain(_repo, project);
        }

        // Exercise the independent test package against the freshly generated sources.
        await DotnetAsync("new", "lethewake-demo", "--output", _root.FullName, "--no-update-check");
        var runner = At("Conformance");
        await DotnetAsync("build", runner, "-c", "Release", "--source", Feed, "-p:NuGetAudit=false");
        var output = await DotnetAsync(At("Conformance", "bin", "Release", "net11.0", "Conformance.dll"));
        Assert.Contains("verify Passed", output);
        Assert.Contains("transform Passed", output);
        Assert.Contains("orderedSequence Passed", output);
        Assert.Contains("NotDeclared", output);

        // A same-name private DLL with different versions must not enter the default context.
        await AddPrivatePackageAsync("Example.Orders", 1);
        await AddPrivatePackageAsync("Example.Status", 2);
        foreach (var name in new[] { "Example.Orders", "Example.Audit", "Example.Status" })
        {
            var folder = Folder(name.ToLowerInvariant());
            await DotnetAsync("publish", At(name), "-c", "Release", "-o", folder, "--source", Feed, "-p:NuGetAudit=false");
            Assert.True(File.Exists(Path.Combine(folder, "plugin.json")));
            Assert.True(File.Exists(Path.Combine(folder, name + ".deps.json")));
            Assert.False(File.Exists(Path.Combine(folder, "LetheWake.Contracts.dll")));
            Assert.Empty(Directory.GetFiles(folder, "LetheWake.Sdk*"));
        }
        using (var disabled = PluginCatalog.Load(Plugins)) Assert.Empty(disabled.Entries);
        await LockAsync();
        using (var registry = OpenRegistry())
        {
            var source = Assert.IsAssignableFrom<ISourceConnector>(registry.Resolve("source", "example.orders.ndjson"));
            var transform = Assert.IsAssignableFrom<ITransformConnector>(registry.Resolve("transform", "example.status.map"));
            Assert.Equal(1, PrivateVersion(source));
            Assert.Equal(2, PrivateVersion(transform));
            Assert.DoesNotContain(AssemblyLoadContext.Default.Assemblies, a => a.GetName().Name == "Private.Marker");
        }

        var configFile = At("lethewake.v2.json");
        var inputFile = At("input", "orders.ndjson");
        var config = (await HostConfiguration.ReadAsync(configFile, default)).Config;
        var table = Assert.Single(config.Tables);
        var plan = TablePlan.Create(config, table);
        var store = new SqliteStateStore(config.StateDbPath);
        var ledger = At("output", table.TargetTable, "ledger.json");
        using (var first = OpenRegistry())
        {
            var engine = new SyncEngineService(first, store, progress: new InterruptOnce());
            var preview = await engine.PreviewTableAsync(config, table, 2, default);
            Assert.Equal(2, preview.Rows.Count);
            Assert.False(File.Exists(ledger));
            var stopped = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
            Assert.Contains("interrupted_after_write", stopped.ErrorMessage);
            Assert.Null(await store.GetCheckpointAsync(plan.Identity, default));
            Assert.Equal(BatchStage.Dispatched, Assert.Single(await store.GetOpenBatchesAsync(plan.Identity, default)).Stage);
            AssertLedger(ledger, 5, 1);
        }

        var additions = await File.ReadAllTextAsync(At("input", "append.ndjson"));
        var initial = await File.ReadAllTextAsync(inputFile);
        await File.WriteAllTextAsync(inputFile, initial.TrimEnd() + Environment.NewLine + additions);
        using (var resumed = OpenRegistry())
        {
            var engine = new SyncEngineService(resumed, new SqliteStateStore(config.StateDbPath));
            var full = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
            Assert.True(full.Succeeded, full.ErrorMessage);
            Assert.Equal(5, full.RowsLoaded);
            Assert.Equal(0, full.BatchesSent);
            AssertLedger(ledger, 5, 1);
            var incremental = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            Assert.True(incremental.Succeeded, incremental.ErrorMessage);
            Assert.Equal(2, incremental.RowsLoaded);
            AssertLedger(ledger, 7, 2);
        }
        using (var restarted = OpenRegistry())
        {
            var engine = new SyncEngineService(restarted, store);
            var empty = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            Assert.True(empty.Succeeded, empty.ErrorMessage);
            Assert.Equal(0, empty.RowsRead);
            var old = await store.GetCheckpointAsync(plan.Identity, default);
            await File.WriteAllTextAsync(inputFile, initial);
            var truncated = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            Assert.False(truncated.Succeeded);
            Assert.Equal(old, await store.GetCheckpointAsync(plan.Identity, default));
            AssertLedger(ledger, 7, 2);
        }

        var privateDll = Path.Combine(Folder("example.orders"), "Private.Marker.dll");
        File.Copy(Path.Combine(Folder("example.status"), "Private.Marker.dll"), privateDll, overwrite: true);
        await LockAsync();
        using (var incompatible = PluginCatalog.Load(Plugins))
        {
            var cause = Assert.Single(incompatible.Diagnostics);
            Assert.Equal("example.orders", cause.PackageId);
            Assert.Equal("plugin_dependency_incompatible", cause.Code);
            Assert.Equal(2, incompatible.Entries.Count);
        }

        var manifestPath = Path.Combine(Folder("example.audit"), "plugin.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        manifest["exports"]![0]!["semanticVersion"] = 2;
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        File.Delete(privateDll);
        await LockAsync();
        using var partial = PluginCatalog.Load(Plugins);
        Assert.Equal("example.status.map", Assert.Single(partial.Entries).Descriptor.Id);
        Assert.Contains(partial.Diagnostics, d => d.PackageId == "example.audit" && d.Code == "plugin_manifest_mismatch");
        Assert.Contains(partial.Diagnostics, d => d.PackageId == "example.orders" && d.Code == "plugin_dependency_missing");
    }

    private IConnectorRegistry OpenRegistry()
    {
        var result = PluginCatalog.Load(Plugins);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(3, result.Entries.Count);
        return result;
    }

    private Task<string> LockAsync() =>
        DotnetAsync(At("packages", "lethewake.sdk", "1.0.0", "tools", "net11.0", "LetheWake.Sdk.dll"), "lock",
            Plugins, "example.orders/1.0.0", "example.status/1.0.0", "example.audit/1.0.0");

    private static int PrivateVersion(IProvider provider)
    {
        var context = AssemblyLoadContext.GetLoadContext(provider.GetType().Assembly)!;
        Assert.NotSame(AssemblyLoadContext.Default, context);
        return context.Assemblies.Single(a => a.GetName().Name == "Private.Marker").GetName().Version!.Major;
    }

    private static void AssertLedger(string ledger, int expectedRows, int expectedBatches)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(ledger));
        var records = json.RootElement.GetProperty("Rows");
        Assert.Equal(expectedRows, records.EnumerateObject().Count());
        Assert.Equal(expectedBatches, json.RootElement.GetProperty("Batches").EnumerateObject().Count());
        Assert.Equal("new", records.GetProperty("1").GetProperty("status").GetString());
        Assert.Equal("paid", records.GetProperty("2").GetProperty("status").GetString());
        Assert.Equal("shipped", records.GetProperty("3").GetProperty("status").GetString());
    }

    private sealed class InterruptOnce : IProgressSink
    {
        public void Report(string table, string stage, long rows)
        {
            if (stage == "remote") throw new IOException("interrupted_after_write");
        }
    }

    private async Task AddPrivatePackageAsync(string consumer, int version)
    {
        var package = Directory.CreateDirectory(At("dependency-" + version)).FullName;
        await File.WriteAllTextAsync(Path.Combine(package, "Private.Marker.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><Version>{version}.0.0</Version></PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(package, "Marker.cs"), "namespace Private; public sealed class Marker { }");
        await DotnetAsync("pack", package, "-c", "Release", "-o", Feed, "--source", Feed, "-p:NuGetAudit=false");
        var file = At(consumer, consumer + ".csproj");
        var csproj = await File.ReadAllTextAsync(file);
        await File.WriteAllTextAsync(file, csproj.Replace("</ItemGroup>",
            $"""<PackageReference Include="Private.Marker" Version="{version}.0.0" /></ItemGroup>""", StringComparison.Ordinal));
        await File.WriteAllTextAsync(At(consumer, "UsesMarker.cs"), "public sealed class UsesMarker { public Private.Marker Value { get; } = new(); }");
    }

    private async Task<string> DotnetAsync(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = _root.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.Environment["DOTNET_CLI_HOME"] = At("cli");
        start.Environment["DOTNET_NEW_HOME"] = At("hive");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        start.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1";
        start.Environment["NUGET_PACKAGES"] = At("packages");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start SDK");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
        var output = await stdout + Environment.NewLine + await stderr;
        Assert.True(child.ExitCode == 0, $"dotnet {string.Join(' ', args)}{Environment.NewLine}{output}");
        return output;
    }

    private static string FindRepo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx"))) return dir.FullName;
        throw new DirectoryNotFoundException("LetheWake.slnx");
    }

    public void Dispose()
    {
        TestDatabase.Release(At("demo.state.db"));
        _root.Delete(true);
    }
}
