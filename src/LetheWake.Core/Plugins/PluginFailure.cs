using System.Runtime.ExceptionServices;
using LetheWake.Contracts;

namespace LetheWake.Core.Plugins;

/// <summary>Exceptions thrown by external components can include raw rows or credentials. Keep the
/// machine code and stack frames, never embed arbitrary plugin text as an inner exception.</summary>
internal static class PluginFailure
{
    private static bool External(LetheWakeConfig config, TableSyncConfig table) =>
        table.Transforms.Any(t => !t.ProviderId.StartsWith("lethewake.", StringComparison.Ordinal)) ||
        config.Connections.TryGetValue(table.SourceName, out var source) &&
            !source.ProviderId.StartsWith("lethewake.", StringComparison.Ordinal) ||
        table.TargetName is not null && config.Connections.TryGetValue(table.TargetName, out var sink) &&
            !sink.ProviderId.StartsWith("lethewake.", StringComparison.Ordinal);

    public static Exception ForReport(LetheWakeConfig config, TableSyncConfig table, Exception exception)
    {
        if (!External(config, table)) return exception;
        var code = SafeCode(exception.Message);
        var safe = new InvalidOperationException(code);
        if (!string.IsNullOrEmpty(exception.StackTrace))
            ExceptionDispatchInfo.SetRemoteStackTrace(safe, $"{exception.GetType().Name}{Environment.NewLine}{exception.StackTrace}");
        return safe;
    }

    public static string SafeCode(string? text)
    {
        var code = text?.Split(':', 2)[0];
        return code is { Length: > 2 and < 80 } && code.Contains('_') &&
            code.All(c => char.IsAsciiLetterLower(c) || c == '_') ? code : "plugin_execution_failed";
    }
}
