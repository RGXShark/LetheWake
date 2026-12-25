namespace LetheWake.Contracts;

/// <summary>
/// Read-only target readiness outcome. <see cref="SchemaMismatch"/> means the table exists but its
/// columns, types/capacity, nullability, key order or partitioning are not compatible with the
/// expected schema. <see cref="TableMissing"/> is the only state from which a guarded
/// <see cref="PreflightOperation.CreateTarget"/> may create a new table.
/// </summary>
public enum TargetReadinessState
{
    Ready = 1,
    TableMissing = 2,
    DatabaseMissing = 3,
    PermissionDenied = 4,
    AuthenticationFailed = 5,
    ConnectionUnavailable = 6,
    Timeout = 7,
    SchemaMismatch = 8,
    MetadataUnavailable = 9,
    Unknown = 10
}

/// <summary>One fact returned by a read-only target metadata probe. Never carries data samples.</summary>
public sealed record TargetColumnFact(
    string Name,
    string? DataType,
    bool Nullable,
    string? Key,
    int Ordinal,
    int? Length = null,
    int? Precision = null,
    int? Scale = null);

/// <summary>
/// One classified structural difference from the expected target schema. Codes are stable
/// machine identifiers: target_column_type_incompatible, target_column_capacity_insufficient,
/// target_column_nullability_mismatch, target_key_order_mismatch or target_partition_mismatch.
/// </summary>
public sealed record TargetSchemaMismatchFact(
    string ColumnName,
    string Code,
    string? Expected = null,
    string? Actual = null);

/// <summary>
/// Optional, metadata-only target readiness facts. A successful metadata lookup does not prove
/// write privilege: <see cref="WritePrivilegeVerified"/> must remain <c>null</c> when the probe
/// only inspected metadata. Implementations must not issue a Stream Load PUT or any DDL.
/// </summary>
public sealed record TargetReadinessFacts
{
    public required TargetReadinessState State { get; init; }
    public required string Code { get; init; }
    public bool? WritePrivilegeVerified { get; init; }
    public bool? PartitioningCompatible { get; init; }
    public string? PartitionColumn { get; init; }
    public IReadOnlyList<TargetColumnFact> Columns { get; init; } = [];
    public IReadOnlyList<string> MissingColumns { get; init; } = [];
    public IReadOnlyList<TargetSchemaMismatchFact> SchemaMismatches { get; init; } = [];
    public int? SqlErrorNumber { get; init; }
    public string EvidenceSource { get; init; } = "target_probe";
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Optional append-only capability implemented by a Doris target that can report read-only
/// readiness facts. Core detects it with <c>is ITargetReadinessProbe</c>; older plugins and test
/// doubles that do not implement it retain their legacy behaviour and are reported as NotChecked.
/// </summary>
public interface ITargetReadinessProbe
{
    Task<TargetReadinessFacts> ProbeTargetReadinessAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        TableSchema? expectedSchema,
        CancellationToken ct);
}
