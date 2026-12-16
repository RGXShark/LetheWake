using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;

namespace LetheWake.Host.Web;

/// <summary>
/// Serializes structural configuration and credential mutations against running daemons and web tasks.
/// The exclusive heartbeat lock file is opened non-blocking and never deleted on dispose, so a
/// concurrent external probe can reliably observe the running host.
/// </summary>
internal sealed class DaemonOperationGuard : IDisposable
{
    private readonly FileStream _stream;

    private DaemonOperationGuard(FileStream stream)
    {
        _stream = stream;
    }

    internal static DaemonOperationGuard Acquire(ConfigDocumentStore store, WebTaskManager? tasks, LetheWakeConfig config)
    {
        ThrowIfWebBusy(store, tasks);
        var lockPath = Path.GetFullPath(HeartbeatFileStore.ResolveHeartbeatPath(config)) + ".daemon.lock";
        try
        {
            var directory = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                ThrowIfWebBusy(store, tasks);
                return new DaemonOperationGuard(stream);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (IOException)
        {
            throw new InvalidOperationException("external_daemon_running");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("external_daemon_running");
        }
    }

    private static void ThrowIfWebBusy(ConfigDocumentStore store, WebTaskManager? tasks)
    {
        if (store.Workspace?.IsManagedRunning == true ||
            tasks?.ListRecent(100).Any(task => string.Equals(task.Status, "Running", StringComparison.OrdinalIgnoreCase)) == true)
        {
            throw new InvalidOperationException("target_busy");
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
    }
}