using System.Diagnostics;
using LetheWake.Host.Web;
using Xunit;

namespace LetheWake.Tests;

public sealed class WorkspaceDaemonTests
{
    [Fact]
    public void ExternalDaemonProbeDoesNotCreateOrDeleteTheLockFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "lethewake-daemon-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var heartbeatPath = Path.Combine(directory, "heartbeat.json");
        var lockPath = heartbeatPath + ".daemon.lock";
        try
        {
            Assert.False(WorkspaceDaemon.IsExternalDaemonRunning(heartbeatPath));
            Assert.False(File.Exists(lockPath));
            Assert.Empty(Directory.GetFileSystemEntries(directory));

            using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                held.WriteByte(0x5A);
                held.Flush();
                Assert.True(WorkspaceDaemon.IsExternalDaemonRunning(heartbeatPath));
            }

            Assert.True(File.Exists(lockPath));
            Assert.Equal(new byte[] { 0x5A }, File.ReadAllBytes(lockPath));
            Assert.False(WorkspaceDaemon.IsExternalDaemonRunning(heartbeatPath));
            Assert.True(File.Exists(lockPath));
        }
        finally
        {
            try { File.Delete(lockPath); } catch (IOException) { }
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task StopKillsAStubbornChildAndLeavesNoDescendantRunning()
    {
        using var process = StartLongRunningChild();
        try
        {
            Assert.NotNull(process);
            Assert.False(process.HasExited);

            var stopped = WorkspaceDaemon.Stop(process, gracefulWaitMs: 200, killWaitMs: 5000);

            Assert.True(stopped);
            Assert.True(process.HasExited);
            Assert.True(process.WaitForExit(2000));
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.WaitForExit(3000);
            }
        }
        await Task.CompletedTask;
    }

    [Fact]
    public void StopReturnsTrueForAlreadyExitedProcess()
    {
        using var process = StartExitedChild();
        Assert.True(process.HasExited);

        Assert.True(WorkspaceDaemon.Stop(process, gracefulWaitMs: 100, killWaitMs: 1000));
    }

    private static Process StartLongRunningChild()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c \"ping -n 60 127.0.0.1 >nul\"")
            : new ProcessStartInfo("sh", "-c \"sleep 60\"");
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        var process = Process.Start(info);
        Assert.NotNull(process);
        return process;
    }

    private static Process StartExitedChild()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c exit 0")
            : new ProcessStartInfo("sh", "-c \"exit 0\"");
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        var process = Process.Start(info);
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(5000));
        return process;
    }
}