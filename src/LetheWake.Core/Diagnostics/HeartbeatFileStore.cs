using System.Text;
using System.Text.Json;
using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Atomic file-backed heartbeat store acting as the sole decoupled data contract between the sync daemon and watchdog process.
/// </summary>
public sealed class HeartbeatFileStore : IHeartbeatStore
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly IDiagnosticLog? _log;

    public HeartbeatFileStore(string filePath, IDiagnosticLog? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
        _log = log;
    }

    public string FilePath => _filePath;

    public static string ResolveHeartbeatPath(LetheWakeConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Watchdog.HeartbeatFilePath))
        {
            return Path.GetFullPath(config.Watchdog.HeartbeatFilePath);
        }

        var stateDir = Path.GetDirectoryName(Path.GetFullPath(config.StateDbPath));
        return Path.Combine(string.IsNullOrEmpty(stateDir) ? "." : stateDir, "lethewake.heartbeat.json");
    }

    public static string ResolveWatchdogStatePath(LetheWakeConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Watchdog.WatchdogStateFilePath))
        {
            return Path.GetFullPath(config.Watchdog.WatchdogStateFilePath);
        }

        var stateDir = Path.GetDirectoryName(Path.GetFullPath(config.StateDbPath));
        return Path.Combine(string.IsNullOrEmpty(stateDir) ? "." : stateDir, "lethewake.watchdog.state.json");
    }

    public async Task WriteAsync(DaemonHeartbeat heartbeat, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(heartbeat, s_jsonOptions);
        await WriteAtomicallyAsync(_filePath, json, ct, _log);
    }

    public Task<DaemonHeartbeat?> TryReadAsync(CancellationToken ct) =>
        ReadAsync<DaemonHeartbeat>(_filePath, ct, _log);

    public static async Task<WatchdogMonitorState> ReadMonitorStateAsync(string filePath, CancellationToken ct,
        IDiagnosticLog? log = null) =>
        await ReadAsync<WatchdogMonitorState>(filePath, ct, log) ?? new WatchdogMonitorState(false, null, null, null, 0);

    private static async Task<T?> ReadAsync<T>(string filePath, CancellationToken ct, IDiagnosticLog? log) where T : class
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // FileShare.Delete lets a daemon replace its heartbeat while the watchdog reads the prior snapshot.
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
            return await JsonSerializer.DeserializeAsync<T>(stream, s_jsonOptions, ct)
                ?? throw new JsonException("invalid_heartbeat_document");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log?.Error($"monitor_read_failed: {filePath}", ex);
            return null;
        }
    }

    public static async Task WriteMonitorStateAsync(string filePath, WatchdogMonitorState state, CancellationToken ct,
        IDiagnosticLog? log = null)
    {
        var json = JsonSerializer.Serialize(state, s_jsonOptions);
        await WriteAtomicallyAsync(Path.GetFullPath(filePath), json, ct, log);
    }

    private static async Task WriteAtomicallyAsync(string targetPath, string content, CancellationToken ct, IDiagnosticLog? log)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, content, Encoding.UTF8, ct);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log?.Error($"monitor_cleanup_failed: {tmpPath}", ex);
                }
            }
        }
    }
}
