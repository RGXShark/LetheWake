using System.Text.Json;

namespace LetheWake.Contracts.Plugins.V1;

public sealed record PluginField(string Name, string Type, string LabelZh, string LabelEn,
    bool Required = false, IReadOnlyList<string>? Choices = null, double? Minimum = null, double? Maximum = null,
    bool AffectsMapping = true, string? DependsOn = null, string? EqualsValue = null);

public sealed record ProviderDescriptor(string Id, string Role, int SemanticVersion, int OptionsVersion,
    IReadOnlyList<string> Capabilities, IReadOnlyList<PluginField> Fields, string? LabelZh = null, string? LabelEn = null)
{
    public bool Has(string capability) => Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase);
}

public interface IProvider
{
    ProviderDescriptor Descriptor { get; }
}

public interface IPluginFactory
{
    IReadOnlyList<IProvider> Providers { get; }
}

public sealed record PluginEntry(IProvider Provider, string PackageId, string PackageVersion, string Digest)
{
    public ProviderDescriptor Descriptor => Provider.Descriptor;
}

public sealed record PluginDiagnostic(string PackageId, string Code, string? Detail = null);

public interface IConnectorRegistry : IDisposable
{
    IReadOnlyList<PluginEntry> Entries { get; }
    IReadOnlyList<PluginDiagnostic> Diagnostics { get; }
    string CatalogVersion { get; }

    IProvider Resolve(string role, string id) =>
        Entries.SingleOrDefault(e => e.Descriptor.Role == role && e.Descriptor.Id == id)?.Provider
        ?? throw new InvalidOperationException($"plugin_missing: {role}/{id}");
}

public sealed record TransformSpec(string ProviderId, JsonElement Options)
{
    public int SemanticVersion { get; init; } = 1;
    public int OptionsVersion { get; init; } = 1;
}
public sealed record PlanAction(string Action, bool Allowed, string? ReasonCode = null);

/// <summary>Options are local to this connection. Only resolve explicitly designated environment references.</summary>
public sealed record PluginConnection(string Name, string Role, string ProviderId, string InstanceId,
    JsonElement Options, string BaseDirectory)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadDialect? ReadDialect { get; init; }
    public string? Strategy { get; init; }
    public int SemanticVersion { get; init; } = 1;
    public int OptionsVersion { get; init; } = 1;
}

public interface ITransformConnector : IProvider
{
    ITransform Create(JsonElement options);
}

public interface ITransform : IDisposable
{
    TableSchema Describe(TableSchema input);
    object?[]? Apply(IReadOnlyList<object?> values);
}

public interface ISourceConnector : IProvider
{
    ISourceSession Open(PluginConnection connection);
}

/// <summary>Cursor is opaque to the host. An incremental source must capture a stable upper bound
/// before reading, and explicitly signal completion (including an empty range).</summary>
public sealed record SourceRange(SyncMode Mode, string? After, string? Through, DateOnly? Day = null, int? Limit = null)
{
    public string? SplitId { get; init; }
    public string? Strategy { get; init; }
}
public sealed record SourceItem(RowRecord? Row, bool End = false);

public interface ISourceSession : IAsyncDisposable
{
    Task TestConnectionAsync(CancellationToken ct);
    Task<TableSchema> DescribeAsync(string table, CancellationToken ct);
    Task<string?> CaptureAsync(string table, CancellationToken ct);
    IAsyncEnumerable<SourceItem> ReadAsync(string table, SourceRange range, CancellationToken ct);
}

public interface ISourceAcknowledgement
{
    Task AcknowledgeAsync(string table, string? after, string through, CancellationToken ct);
}

public interface ISinkConnector : IProvider
{
    IWriteSession Open(PluginConnection connection);
}

/// <summary>Each call to Detach transfers exclusive ownership of the returned memory to the engine.</summary>
public interface IEncodedBatch : IDisposable
{
    ReadOnlyMemory<byte> Memory { get; }
}

public interface IBatchEncoder : IDisposable
{
    int WrittenBytes { get; }
    void AppendRow(RowRecord row);
    IEncodedBatch Detach();
}

public sealed record WriteRequest(string TargetTable, string Label, long ExpectedRows, string Digest,
    ReadOnlyMemory<byte> Payload, IReadOnlyList<string> Columns, string? TemporaryPartition = null);

public sealed record WriteReceipt(string Label, string TargetTable, LoadState State, long? LoadedRows,
    long? FilteredRows, long? TotalRows = null, long? UnselectedRows = null, string? TransactionId = null,
    string? Code = null, int FormatVersion = 1);

/// <summary>Check an existing label without issuing another write. Counts are logical operations,
/// never the driver's possibly ambiguous affected-row count.</summary>
public interface IWriteSession : IAsyncDisposable
{
    Task TestConnectionAsync(CancellationToken ct);
    IBatchEncoder CreateEncoder(IReadOnlyList<string> columns);
    Task<WriteReceipt> WriteAsync(WriteRequest request, CancellationToken ct);
    Task<WriteReceipt> QueryAsync(string targetTable, string label, CancellationToken ct);
}

public interface ITargetSchema
{
    string CreateTableDdl(string target, TableSchema schema, IReadOnlyList<string> keys);
}

public sealed record OpenWork(string ProjectName, string PipelineId, string MappingHash, string TargetKey,
    string Label, string Kind, string? Stage = null, string? Binding = null);

public interface IRecoveryInventory
{
    Task<IReadOnlyList<OpenWork>> ListOpenWorkAsync(string projectName, CancellationToken ct);
}

public sealed record MigrationPosition(string TableName, string? PipelineId, string? MappingHash,
    DateTimeOffset? LastUpdateTime, string? LastSequence, bool HasOpaquePosition);
public sealed record MigrationInventory(bool Exists, IReadOnlyList<MigrationPosition> Positions, int OpenBatches, int Pending);
public interface IMigrationInventory
{
    Task<MigrationInventory> ReadInventoryForMigrationAsync(string projectName, CancellationToken ct);
}
