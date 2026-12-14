namespace LetheWake.Contracts.Plugins.V1;

/// <summary>Render an existing dialect from a typed intent. The host never accepts raw commands here.</summary>
public interface IReadDialect
{
    SqlStatement Select(SourceKind dialect, string? schema, string table,
        IReadOnlyList<string> columns, SplitSpec split);
}

/// <summary>Optional sharding. Split IDs are stable, non-sensitive identifiers, not query text.</summary>
public interface ISplitSourceSession
{
    Task<IReadOnlyList<string>> PlanSplitsAsync(string table, string? through, int maxReaders, CancellationToken ct);
}

public sealed record PartitionScope(string Table, string PartitionColumn, IReadOnlyList<string> Keys,
    string? NumericColumn, IReadOnlyList<string> ChecksumColumns);

/// <summary>Returned by a source that can independently attest a range of partitions.
/// ReadAsync also accepts PartitionRebuild and Day, and must emit the completion marker.</summary>
public interface IPartitionSource
{
    Task<IReadOnlyList<PartitionFingerprint>> ReadFingerprintsAsync(PartitionScope scope,
        DateOnly from, DateOnly to, CancellationToken ct);
}

public interface IPartitionInspector
{
    Task<IReadOnlyList<PartitionFingerprint>> InspectAsync(PartitionScope scope,
        DateOnly from, DateOnly to, CancellationToken ct);
}

/// <summary>The host journals the chosen temporary name before CreateAsync. A null existence
/// result means that the server could not prove whether the swap happened.</summary>
public interface IAtomicPartitionRepair : IPartitionInspector
{
    Task CreateAsync(PartitionScope scope, DateOnly day, string temporary, CancellationToken ct);
    Task<IReadOnlyList<PartitionFingerprint>> InspectTemporaryAsync(PartitionScope scope,
        DateOnly day, string temporary, CancellationToken ct);
    Task<bool?> ExistsAsync(PartitionScope scope, string temporary, CancellationToken ct);
    Task ReplaceAsync(PartitionScope scope, DateOnly day, string temporary, CancellationToken ct);
    Task DropAsync(PartitionScope scope, string temporary, CancellationToken ct);
}

/// <summary>Marker interfaces on factories permit capability checks without opening a session.</summary>
public interface IPartitionSourceConnector : ISourceConnector { }
public interface IInspectableSinkConnector : ISinkConnector { }
public interface IRepairableSinkConnector : IInspectableSinkConnector { }

public interface ICatalogStatus
{
    bool RestartRequired { get; }
}

/// <summary>Check previously committed mappings before a filtered pipeline reuses a target.
/// Caller must hold the physical target lease.</summary>
public interface ITargetHistory
{
    Task<bool> HasOtherMappingAsync(PipelineIdentity identity, CancellationToken ct);
}
