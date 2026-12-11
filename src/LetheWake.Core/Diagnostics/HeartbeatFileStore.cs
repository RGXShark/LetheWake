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

    public HeartbeatFileStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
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
        await WriteAtomicallyAsync(_filePath, json, ct);
    }

    public async Task<DaemonHeartbeat?> TryReadAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_filePath, Encoding.UTF8, ct);
            return JsonSerializer.Deserialize<DaemonHeartbeat>(json, s_jsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<WatchdogMonitorState> ReadMonitorStateAsync(string filePath, CancellationToken ct)
    {
        if (!File.Exists(filePath))
        {
            return new WatchdogMonitorState(false, null, null, null, 0);
        }

        try
        {
            var json = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct);
            return JsonSerializer.Deserialize<WatchdogMonitorState>(json, s_jsonOptions)
                ?? new WatchdogMonitorState(false, null, null, null, 0);
        }
        catch
        {
            return new WatchdogMonitorState(false, null, null, null, 0);
        }
    }

    public static async Task WriteMonitorStateAsync(string filePath, WatchdogMonitorState state, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(state, s_jsonOptions);
        await WriteAtomicallyAsync(Path.GetFullPath(filePath), json, ct);
    }

    private static async Task WriteAtomicallyAsync(string targetPath, string content, CancellationToken ct)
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
                catch
                {
                    // Ignore best-effort temp cleanup errors.
                }
            }
        }
    }
}
