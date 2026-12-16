using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Security;

namespace LetheWake.Host.Web;

/// <summary>Local interactive host. Each switch drains the old server before opening a different
/// configuration, SQLite store and plugin registry. The browser never selects executable paths.</summary>
internal sealed class WorkspaceHost
{
    private readonly string? _root;
    private readonly string? _plugins;
    private readonly string _cli;
    private readonly string _bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    private string? _next;
    private bool _nextDemo;
    private bool _demo;
    private bool _welcome;
    private bool _readonly;
    private readonly SemaphoreSlim _writer = new(1);
    private readonly Lock _processGate = new();
    private readonly Lock _outputGate = new();
    private readonly Queue<string> _daemonOutput = new();
    private const int MaxDaemonOutputLines = 40;
    private const int MaxDaemonOutputLength = 400;
    private ConfigDocumentStore? _store;
    private Process? _daemon;
    private string? _scheduled;
    private int _interval;
    private int _inspect;
    private string? _previewVersion;

    public bool Managed => _root is not null;
    public string Address { get; private set; } = "http://127.0.0.1:0";
    public string PathName { get; private set; }
    public string? PluginPath => _demo ? Path.Combine(_bundle, "demo", "plugins") : _plugins;

    public WorkspaceHost(string? root, string? config, string? plugins, string? cli)
    {
        _root = root is null ? null : Path.GetFullPath(root);
        _plugins = plugins is null ? null : Path.GetFullPath(plugins);
        _cli = cli is null ? Path.Combine(_bundle, "cli", OperatingSystem.IsWindows() ? "lethewake.exe" : "lethewake")
            : Path.GetFullPath(cli);
        if (Managed) Directory.CreateDirectory(_root!);
        _welcome = Managed && config is null;
        PathName = Path.GetFullPath(config ?? (Managed ? Path.Combine(_root!, ".welcome.json") : "configs/lethewake.sample.json"));
        if (_welcome && !File.Exists(PathName)) WriteBlank(PathName, "LetheWake");
    }

    private static void WriteBlank(string path, string name)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, new { FormatVersion = 2, ProjectName = name, StateDbPath = "./state.db",
            Logging = new { LogDirectory = "./logs" }, Connections = new { }, Pipelines = Array.Empty<string>() });
    }

    public bool Advance()
    {
        if (_next is null) return false;
        PathName = _next;
        _next = null;
        _demo = _nextDemo;
        _welcome = false;
        _previewVersion = null;
        return true;
    }

    public void Started(WebApplication app, bool launch)
    {
        Address = app.Urls.Single();
        Console.WriteLine(Address);
        if (!launch) return;
        try { Process.Start(new ProcessStartInfo(Address) { UseShellExecute = true }); }
        catch (Exception ex) { Console.Error.WriteLine($"browser_open_failed ({ex.GetType().Name}) {Address}"); }
    }

    private bool Running { get { lock (_processGate) return _daemon is { HasExited: false }; } }
    internal bool IsManagedRunning => Running;

    private bool ExternalDaemonLockHeld()
    {
        var config = _store?.Current;
        if (config is null) return false;
        try
        {
            return WorkspaceDaemon.IsExternalDaemonRunning(HeartbeatFileStore.ResolveHeartbeatPath(config));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    public object Describe()
    {
        lock (_processGate)
        {
            var running = _daemon is { HasExited: false };
            return new
            {
                managed = Managed, welcome = _welcome, demo = _demo, readOnly = _readonly, canSchedule = File.Exists(_cli),
                running, scheduled = _scheduled, interval = _interval, inspect = _inspect,
                externalDaemonRunning = !running && ExternalDaemonLockHeld(),
                error = _daemon is { HasExited: true, ExitCode: not 0 } ? "daemon_failed" : null,
                orders = _demo ? LedgerCount() : 0,
                appended = _demo && File.Exists(Path.Combine(Path.GetDirectoryName(PathName)!, "input", "appended"))
            };
        }
    }

    private void AppendDaemonOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        var masked = ConfigDocumentStore.MaskConnectionString(line.Trim());
        if (masked.Length > MaxDaemonOutputLength) masked = masked[..MaxDaemonOutputLength];
        lock (_outputGate)
        {
            _daemonOutput.Enqueue(masked);
            while (_daemonOutput.Count > MaxDaemonOutputLines) _daemonOutput.Dequeue();
        }
    }

    private int LedgerCount()
    {
        var file = Path.Combine(Path.GetDirectoryName(PathName)!, "output", "orders_checked", "ledger.json");
        if (!File.Exists(file)) return 0;
        try
        {
            using var ledger = JsonDocument.Parse(File.ReadAllBytes(file));
            return ledger.RootElement.GetProperty("Rows").EnumerateObject().Count();
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException)
        {
            return -1;
        }
    }

    private IEnumerable<string> Projects() => !Managed ? [] :
        Directory.EnumerateDirectories(_root!).Where(p => !Path.GetFileName(p).StartsWith('.') &&
            new DirectoryInfo(p).LinkTarget is null && File.Exists(Path.Combine(p, "project.json")) &&
            new FileInfo(Path.Combine(p, "project.json")).LinkTarget is null)
            .Select(p => Path.GetFileName(p)!).OrderBy(x => x);

    private string NewProject(string name)
    {
        if (!Regex.IsMatch(name, @"^[\p{L}\p{N}_-][\p{L}\p{N} _-]{0,63}$") || name != name.Trim())
            throw new ArgumentException("invalid_project");
        var dir = Path.Combine(_root!, name);
        if (Directory.Exists(dir)) throw new IOException("project_exists");
        var tmp = Directory.CreateDirectory(Path.Combine(_root!, ".new-" + Guid.NewGuid().ToString("N")));
        WriteBlank(Path.Combine(tmp.FullName, "project.json"), name);
        Directory.Move(tmp.FullName, dir);
        return Path.Combine(dir, "project.json");
    }

    private string NewDemo()
    {
        var source = Path.Combine(_bundle, "demo");
        var dir = Path.Combine(_root!, ".demo-" + Guid.NewGuid().ToString("N"));
        if (!File.Exists(Path.Combine(source, "lethewake.v2.json"))) throw new IOException("demo_unavailable");
        Directory.CreateDirectory(Path.Combine(dir, "input"));
        var file = Path.Combine(dir, "project.json");
        File.Copy(Path.Combine(source, "lethewake.v2.json"), file);
        File.Copy(Path.Combine(source, "input", "orders.ndjson"), Path.Combine(dir, "input", "orders.ndjson"));
        return file;
    }

    private async Task AppendAsync(LetheWakeConfig config, IStateStore store, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetDirectoryName(PathName)!, "input");
        var input = Path.Combine(dir, "orders.ndjson");
        var plan = TablePlan.Create(config, config.Tables.Single());
        await using var guard = await store.TryAcquireTableLockAsync("target", plan.TargetKey, ct)
            ?? throw new InvalidOperationException("target_busy");
        if (store is not IRecoveryStore recovery || await recovery.GetCheckpointAsync(plan.Identity, ct) is null)
            throw new InvalidOperationException("initialization_required");
        var fixture = Path.Combine(_bundle, "demo", "input");
        var initial = File.ReadAllText(Path.Combine(fixture, "orders.ndjson"));
        var seven = initial.TrimEnd() + "\n" + File.ReadAllText(Path.Combine(fixture, "append.ndjson"));
        var actual = File.ReadAllText(input);
        if (actual != initial && actual != seven) throw new IOException("demo_changed");
        if (actual != seven)
        {
            var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N"));
            File.WriteAllText(tmp, seven);
            File.Move(tmp, input, true);
        }
        File.WriteAllText(Path.Combine(dir, "appended"), "7");
    }

    internal void Attach(WebApplication app, IConnectorRegistry registry, IStateStore state, bool disabled)
    {
        var store = app.Services.GetRequiredService<ConfigDocumentStore>();
        var jobs = app.Services.GetRequiredService<WebTaskManager>();
        _store = store;
        _readonly = disabled;
        store.Workspace = this;
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            try { StopDaemon(); }
            catch (Exception error) { app.Logger.LogError(error, "daemon_shutdown_failed"); }
        });
        if (Managed)
        {
            app.Use(async (http, next) =>
            {
                var path = http.Request.Path;
                if (!HttpMethods.IsGet(http.Request.Method) && !path.StartsWithSegments("/api/workspace") &&
                    (_welcome || _demo && !path.StartsWithSegments("/api/tasks") && path != "/api/check"))
                {
                    http.Response.StatusCode = 403;
                    return;
                }
                await next();
            });
        }
        var group = app.MapGroup("/api/workspace").AddEndpointFilter(async (ctx, next) =>
        {
            if (!LetheWakeWebApp.IsLocalEditor(ctx.HttpContext)) return Results.StatusCode(403);
            await _writer.WaitAsync(ctx.HttpContext.RequestAborted);
            try { return await next(ctx); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var code = ex.Message.Split(':')[0];
                return Results.Conflict(new { error = Regex.IsMatch(code, "^[a-z]+(_[a-z]+)+$") ? code : "workspace_failed" });
            }
            finally { _writer.Release(); }
        });
        group.MapGet("", () => new { items = Projects().ToArray(), status = Describe() });
        group.MapPost("/{operation}", async (HttpContext http, string operation, WorkspaceRequest request, CancellationToken ct) =>
        {
            if (disabled)
                return Results.Json(new { error = "editing_disabled", code = "editing_disabled" }, statusCode: 403);
            if (operation == "stop")
            {
                StopDaemon();
                return Results.Ok(Describe());
            }
            var snapshot = store.Snapshot;
            if (_next is not null || snapshot.Version != request.Version ||
                (await HostConfiguration.ReadAsync(PathName, ct)).Version != snapshot.Version)
                return Results.Conflict(new { error = "config_version_conflict" });
            if (Running || jobs.ListRecent(100).Any(x => x.Status == "Running"))
                return Results.Conflict(new { error = "target_busy" });
            if (operation == "start" && !_welcome)
            {
                await StartDaemonAsync(snapshot, request, state, registry, ct);
                return Results.Ok(Describe());
            }
            if (operation == "append" && _demo)
            {
                await AppendAsync(snapshot.Config, state, ct);
                return Results.Ok(Describe());
            }
            if (operation is "preview" or "migrate" && snapshot.Config.DocumentV2 is null)
                return await MigrateAsync(snapshot, operation == "migrate", state, registry, ct);
            if (!Managed) return Results.NotFound();
            var file = operation switch
            {
                "demo" => NewDemo(),
                "new" => NewProject(request.Name),
                "open" when Projects().Contains(request.Name) => Path.Combine(_root!, request.Name, "project.json"),
                _ => throw new ArgumentException("invalid_project")
            };
            var project = await HostConfiguration.ReadAsync(file, ct);
            project.Validate();
            _next = file;
            _nextDemo = operation == "demo";
            http.Response.OnCompleted(() =>
            {
                app.Lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Results.Ok(new { switching = true, project.Version });
        });
    }

    private async Task<IResult> MigrateAsync(HostConfiguration current, bool save, IStateStore store,
        IConnectorRegistry registry, CancellationToken ct)
    {
        if (store is not IMigrationInventory inventory) throw new InvalidOperationException("migration_unavailable");
        var before = current.Config;
        var output = Path.ChangeExtension(PathName, ".v2.json");
        var json = ConfigDocument.Migrate(before).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var candidate = new HostConfiguration(ConfigDocument.Parse(json, output));
        candidate.Validate(registry);
        var checks = before.Tables.Zip(candidate.Config.Tables, (a, b) =>
        {
            var old = TablePlan.Create(before, a);
            var next = TablePlan.Create(candidate.Config, b);
            return new { a.Name, old.PipelineId, old.MappingHash, old.SourceKey, old.TargetKey, compatible = old == next };
        }).ToArray();
        var work = await inventory.ReadInventoryForMigrationAsync(before.ProjectName, ct);
        var valid = checks.Length == before.Tables.Count && checks.All(x => x.compatible)
            && Path.GetFullPath(before.StateDbPath) == Path.GetFullPath(candidate.Config.StateDbPath)
            && work.OpenBatches == 0 && work.Pending == 0 && !File.Exists(output);
        if (save)
        {
            if (!valid || _previewVersion != current.Version) throw new InvalidOperationException("migration_blocked");
            var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, json, ct);
                if ((await HostConfiguration.ReadAsync(PathName, ct)).Version != current.Version)
                    throw new InvalidOperationException("config_version_conflict");
                File.Move(temp, output);
            }
            finally { File.Delete(temp); }
        }
        else _previewVersion = valid ? current.Version : null;
        var unknownFields = ConfigDocument.FindUnknownV1Fields(before);
        return Results.Ok(new { output, valid, checks, work, state = candidate.Config.StateDbPath, saved = save, unknownFields });
    }

    private async Task StartDaemonAsync(HostConfiguration snapshot, WorkspaceRequest request, IStateStore store,
        IConnectorRegistry registry, CancellationToken ct)
    {
        if (IsManagedRunning) throw new InvalidOperationException("target_busy");
        if (ExternalDaemonLockHeld()) throw new InvalidOperationException("external_daemon_running");
        if (!File.Exists(_cli) || request.Interval is < 5 or > 86400 || request.Inspect is < 1 or > 525600)
            throw new ArgumentException("invalid_schedule");
        var config = snapshot.Config;
        var table = config.Tables.FirstOrDefault(t => t.Name == request.Name)
            ?? throw new ArgumentException("invalid_schedule");
        if (table.Name.StartsWith('-')) throw new ArgumentException("invalid_schedule");
        CheckCredentials(config, table);
        PlanCompiler.Require(config, table, registry, "sync-inc");
        if (table.StrategyId == "full" || (table.Initialization.ToString() == "RequireFull" &&
            (store is not IRecoveryStore recovery || await recovery.GetCheckpointAsync(TablePlan.Create(config, table).Identity, ct) is null)))
            throw new InvalidOperationException("initialization_required");
        var start = new ProcessStartInfo(_cli.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : _cli)
        {
            WorkingDirectory = Environment.CurrentDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (start.FileName == "dotnet") start.ArgumentList.Add(_cli);
        foreach (var part in new[] { "daemon", "--config", PathName, "--table", table.Name,
            "--interval-seconds", request.Interval.ToString(), "--inspect-minutes", request.Inspect.ToString(), "--parent-stdin" })
            start.ArgumentList.Add(part);
        if (PluginPath != null)
        {
            start.ArgumentList.Add("--plugins");
            start.ArgumentList.Add(PluginPath);
        }
        lock (_processGate)
        {
            _daemon?.Dispose();
            _daemon = null;
            _scheduled = null;
            _interval = 0;
            _inspect = 0;
            lock (_outputGate) _daemonOutput.Clear();
            Process? process = null;
            try
            {
                process = Process.Start(start) ?? throw new InvalidOperationException("daemon_failed");
                process.OutputDataReceived += (_, e) => AppendDaemonOutput(e.Data);
                process.ErrorDataReceived += (_, e) => AppendDaemonOutput(e.Data);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (process.WaitForExit(250))
                    throw new InvalidOperationException("daemon_failed");
                _daemon = process;
                _scheduled = table.Name;
                _interval = request.Interval;
                _inspect = request.Inspect;
            }
            catch
            {
                if (process is not null)
                {
                    WorkspaceDaemon.Stop(process, 500, 1000);
                    process.Dispose();
                }
                throw;
            }
        }
    }

    private static void CheckCredentials(LetheWakeConfig config, TableSyncConfig table)
    {
        if (config.Sources.TryGetValue(table.SourceName, out var source))
            _ = CredentialResolver.ResolveConnectionString(source);
        if (PlanCompiler.TargetId(config, table) == BuiltInIds.Doris)
            _ = CredentialResolver.ResolveDorisCredentials(config.Doris);
    }

    internal void StopDaemon()
    {
        lock (_processGate)
        {
            if (_daemon is null) return;
            var process = _daemon;
            _daemon = null;
            _scheduled = null;
            _interval = 0;
            _inspect = 0;
            try
            {
                if (!WorkspaceDaemon.Stop(process, 8000, 3000))
                    throw new InvalidOperationException("daemon_stop_failed");
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    internal sealed record WorkspaceRequest(string Version, string Name = "", int Interval = 60, int Inspect = 30);
}

/// <summary>Process and lock helpers for the managed scheduled daemon.</summary>
public static class WorkspaceDaemon
{
    /// <summary>
    /// Probes the daemon lock without creating or deleting it. The CLI daemon holds the lock file
    /// with <see cref="FileShare.None"/>, so a sharing violation indicates an external daemon.
    /// </summary>
    public static bool IsExternalDaemonRunning(string heartbeatPath)
    {
        if (string.IsNullOrWhiteSpace(heartbeatPath)) return false;
        var lockPath = Path.GetFullPath(heartbeatPath) + ".daemon.lock";
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Closes stdin and waits for an orderly exit, then kills the whole process tree if the child
    /// is still alive. Returns whether the process exited within the kill grace period.
    /// </summary>
    public static bool Stop(Process process, int gracefulWaitMs = 8000, int killWaitMs = 3000)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            if (process.HasExited) return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException
            or NotSupportedException)
        {
        }
        try
        {
            if (process.WaitForExit(gracefulWaitMs)) return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException
            or ObjectDisposedException)
        {
        }
        try
        {
            return process.WaitForExit(killWaitMs);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
