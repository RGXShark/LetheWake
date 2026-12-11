using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Thread-safe size-rotating file logger for unattended daemon/service operation.
/// </summary>
public sealed class RollingFileLogger : IDiagnosticLog
{
    private readonly string? _logDirectory;
    private readonly string _baseFileName;
    private readonly long _maxFileBytes;
    private readonly int _retainedFiles;
    private readonly Lock _gate = new();

    public RollingFileLogger(LoggingConfig config, string baseFileName = "lethewake")
    {
        _logDirectory = string.IsNullOrWhiteSpace(config.LogDirectory) ? null : Path.GetFullPath(config.LogDirectory);
        _baseFileName = string.IsNullOrWhiteSpace(baseFileName) ? "lethewake" : baseFileName.Trim();
        _maxFileBytes = Math.Max(64 * 1024, config.MaxFileBytes);
        _retainedFiles = Math.Max(1, config.RetainedFiles);

        if (_logDirectory is not null)
        {
            Directory.CreateDirectory(_logDirectory);
        }
    }

    public string? ActiveLogFilePath => _logDirectory is null ? null : Path.Combine(_logDirectory, $"{_baseFileName}.log");

    public void Info(string message) => Write("INFO", message);

    public void Error(string message, Exception? exception = null)
    {
        var payload = exception is null
            ? message
            : $"{message}{Environment.NewLine}{exception}";
        Write("ERROR", payload);
    }

    public static string ReadTailLines(string? logDirectory, int maxLines = 30, string baseFileName = "lethewake")
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || maxLines <= 0)
        {
            return string.Empty;
        }

        var path = Path.Combine(Path.GetFullPath(logDirectory), $"{baseFileName}.log");
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            var queue = new Queue<string>(maxLines + 1);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (queue.Count == maxLines)
                {
                    queue.Dequeue();
                }

                queue.Enqueue(line);
            }

            return string.Join(Environment.NewLine, queue);
        }
        catch
        {
            return string.Empty;
        }
    }

    private void Write(string level, string message)
    {
        if (_logDirectory is null)
        {
            return;
        }

        var line = $"{DateTimeOffset.UtcNow:O} [{level}] {message}{Environment.NewLine}";
        var logFile = Path.Combine(_logDirectory, $"{_baseFileName}.log");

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

        var oldest = Path.Combine(_logDirectory!, $"{_baseFileName}.{_retainedFiles}.log");
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = _retainedFiles - 1; i >= 1; i--)
        {
            var src = Path.Combine(_logDirectory!, $"{_baseFileName}.{i}.log");
            var dst = Path.Combine(_logDirectory!, $"{_baseFileName}.{i + 1}.log");
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
            }
        }

        File.Move(logFile, Path.Combine(_logDirectory!, $"{_baseFileName}.1.log"), overwrite: true);
    }
}
