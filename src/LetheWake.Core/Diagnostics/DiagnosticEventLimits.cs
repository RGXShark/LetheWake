namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Hard, conservative limits applied to every <see cref="LetheWake.Contracts.DiagnosticEvent"/> before it is
/// retained by a diagnostic sink. They bound exported text and event volume without changing any frozen
/// contract field or enum.
/// </summary>
public static class DiagnosticEventLimits
{
    /// <summary>Maximum length of the whitelisted <c>Summary</c> text.</summary>
    public const int MaxSummaryLength = 240;
    public const int MaxErrorCodeLength = 96;
    public const int MaxReasonCodeLength = 64;
    public const int MaxIdentifierLength = 128;
    public const int MaxLabelLength = 200;
    public const int MaxTransactionIdLength = 128;
    public const int MaxNodeCodeLength = 64;
    public const int MaxRemoteStateLength = 64;
    public const int MaxExceptionTypeLength = 128;

    /// <summary>Maximum length of a recursively redacted free-text value in an exported diagnostics report.</summary>
    public const int MaxExportTextLength = 512;

    /// <summary>Maximum length of a flattened, redacted exception chain.</summary>
    public const int MaxExceptionChainLength = 512;

    /// <summary>Default number of events retained by <see cref="DiagnosticEventBuffer"/>.</summary>
    public const int DefaultCapacity = 1024;
    public const int MinimumCapacity = 2;

    /// <summary>True when a value of <paramref name="length"/> can be kept (null is always acceptable).</summary>
    public static string? Truncate(string? value, int maxLength)
    {
        if (value is null) return null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength].TrimEnd();
    }
}
