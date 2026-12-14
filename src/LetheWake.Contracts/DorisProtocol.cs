namespace LetheWake.Contracts;

public enum LoadState
{
    Pending,
    Failed,
    Committed,
    Visible
}

/// <summary>
/// Reconciliation operations must fail closed on sinks that cannot verify a load
/// or cannot inspect temporary partitions independently from formal data.
/// </summary>
public interface IDorisRecovery
{
    Task<bool?> TemporaryPartitionExistsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        string temporaryPartitionName,
        CancellationToken ct) =>
        Task.FromResult<bool?>(null);

    Task<StreamLoadResult> QueryLoadAsync(
        DorisSinkConfig sink,
        string label,
        CancellationToken ct) =>
        Task.FromResult(new StreamLoadResult(label, "UNKNOWN", null, null, 0, "load_query_unavailable"));

    Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly day,
        string temporaryPartitionName,
        CancellationToken ct) =>
        throw new NotSupportedException("temporary_partition_check_unavailable");
}
