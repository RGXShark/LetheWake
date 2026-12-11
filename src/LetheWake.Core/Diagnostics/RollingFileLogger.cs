using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Thread-safe size-rotating file logger for unattended daemon/service operation.
/// </summary>
public sealed class RollingFileLogger
{
    private readonly string? _logDirectory;
    private readonly long _maxFileBytes;
    private readonly int _retainedFiles;
    private readonly Lock _gate = new();

    public RollingFileLogger(LoggingConfig config)
    {
        _logDirectory = string.IsNullOrWhiteSpace(config.LogDirectory) ? null : Path.GetFullPath(config.LogDirectory);
        _maxFileBytes = Math.Max(64 * 1024, config.MaxFileBytes);
        _retainedFiles = Math.Max(1, config.RetainedFiles);

        if (_logDirectory is not null)
        {
            Directory.CreateDirectory(_logDirectory);
        }
    }

    public void Info(string message) => Write("INFO", message);

    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        if (_logDirectory is null)
        {
            return;
        }

        var line = $"{DateTimeOffset.UtcNow:O} [{level}] {message}{Environment.NewLine}";
        var logFile = Path.Combine(_logDirectory, "lethewake.log");

        lock (_gate)
        {
            RotateIfNeeded(logFile);
            File.AppendAllText(logFile, line, Encoding.UTF8);
        }
    }

    private void RotateIfNeeded(string logFile)
    {
        if (!File.Exists(logFile))
        {
            return;
        }

        var info = new FileInfo(logFile);
        if (info.Length < _maxFileBytes)
        {
            return;
        }

        var oldest = Path.Combine(_logDirectory!, $"lethewake.{_retainedFiles}.log");
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = _retainedFiles - 1; i >= 1; i--)
        {
            var src = Path.Combine(_logDirectory!, $"lethewake.{i}.log");
            var dst = Path.Combine(_logDirectory!, $"lethewake.{i + 1}.log");
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
            }
        }

        File.Move(logFile, Path.Combine(_logDirectory!, "lethewake.1.log"), overwrite: true);
    }
}
