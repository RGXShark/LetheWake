namespace LetheWake.Contracts;

public enum VerificationMode { Auto, ReceiptOnly, Required }
public enum VerificationState { Unchecked, ReceiptOnly, ChangedKeys, Mismatch, Unavailable, Deferred, FullMatch, Inconclusive }
public enum TargetOwnership { Shared, Exclusive }

public sealed record VerificationPolicy
{
    public VerificationMode Mode { get; init; } = VerificationMode.Auto;
    public TargetOwnership Ownership { get; init; } = TargetOwnership.Shared;
    public bool AllowDegraded { get; init; }
    public bool StrictHistory { get; init; }
    public int IntervalHours { get; init; } = 24;
    public int MemoryMiB { get; init; } = 128;
    public long TempMiB { get; init; } = 8192;
    public int MaxDelayPercent { get; init; } = 10;
    public int MaxRowsPerSecond { get; init; } = 50000;
    public int? WindowStartHourUtc { get; init; }
    public int? WindowEndHourUtc { get; init; }
}

public sealed record VerificationOutcome(VerificationState State, long Keys, string Reason,
    DateTimeOffset CheckedAt, int Rules = 2);

public sealed record ExpectedRow(string[] Key, string? Digest);
public sealed record BatchExpectation(string Label, int Ordinal, string Binding, IReadOnlyList<ExpectedRow> Rows, int Rules = 2);

// Optional capabilities. Existing V1 connectors keep their original ABI.
public interface IVerificationReader
{
    IAsyncEnumerable<RowRecord> ReadKeysAsync(DorisSinkConfig sink, TableSyncConfig table,
        IReadOnlyList<string[]> keys, CancellationToken ct);
    IAsyncEnumerable<RowRecord> ScanAsync(DorisSinkConfig sink, TableSyncConfig table, CancellationToken ct);
}

public interface IVerificationStore
{
    Task SaveExpectedAsync(PipelineIdentity identity, BatchExpectation batch, CancellationToken ct);
    IAsyncEnumerable<BatchExpectation> ExpectedAsync(PipelineIdentity identity, bool deferred, CancellationToken ct);
    Task<bool> WasEnabledAsync(PipelineIdentity identity, CancellationToken ct);
    Task SetEnabledAsync(PipelineIdentity identity, CancellationToken ct);
    Task ResolveDeferredAsync(PipelineIdentity identity, CancellationToken ct);
}
