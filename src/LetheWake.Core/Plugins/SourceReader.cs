using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Plugins;

/// <summary>Per-run source binding. A source-side boundary never comes from the last writer.</summary>
internal sealed class SourceReader : IAsyncDisposable
{
    private readonly ISourceSession? _session;
    private readonly PluginConnection? _pluginConnection;
    private readonly SourceConnectionConfig? _connection;
    private readonly ISourceAdapter? _legacy;
    private TableSchema? _schema;

    public IProvider Provider { get; }
    public bool External => _session is not null;
    public bool HasBoundary => External || _legacy is ISourceBoundary;
    public bool CanAcknowledge => _legacy is not null || Provider.Descriptor.Has("acknowledge") && _session is ISourceAcknowledgement;
    /// <summary>True only when the source adapter implements the optional E capability probe.</summary>
    public bool HasCapabilityProbe => _legacy is ISourceCapabilityProbe;
    public string? Through { get; private set; }

    public SourceReader(LetheWakeConfig config, TableSyncConfig table, IConnectorRegistry registry)
    {
        Provider = registry.Resolve("source", PlanCompiler.SourceId(config, table));
        if (Provider is BuiltInSource builtIn)
        {
            _connection = config.Sources[table.SourceName];
            _legacy = builtIn.Adapter;
        }
        else
        {
            var source = config.Connections[table.SourceName] with
            {
                ReadDialect = SourceDialect.Instance, Strategy = table.StrategyId
            };
            PluginOptions.Validate(Provider.Descriptor, source.Options, source.SemanticVersion, source.OptionsVersion);
            _pluginConnection = source;
            _session = ((ISourceConnector)Provider).Open(source);
        }
    }

    public void ValidateCapabilities()
    {
        if (_legacy is not null) return;
        var d = Provider.Descriptor;
        if (d.Has("partition") && _session is not IPartitionSource ||
            d.Has("acknowledge") && _session is not ISourceAcknowledgement ||
            d.Has("splits") && _session is not ISplitSourceSession)
            throw new InvalidOperationException("plugin_manifest_mismatch");
    }

    public async Task<TableSchema> DescribeAsync(TableSyncConfig table, CancellationToken ct)
    {
        if (_legacy is not null) return await _legacy.DescribeTableAsync(_connection!, table, ct);
        var reported = await _session!.DescribeAsync(table.SourceTable, ct);
        if (!string.Equals(table.SourceTable, reported.TableName, StringComparison.OrdinalIgnoreCase) ||
            reported.Columns.Count == 0 || reported.Columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != reported.Columns.Count)
            throw new InvalidOperationException("source_schema_invalid");
        foreach (var c in reported.Columns) NameGuard.ValidateIdentifier(c.Name, "column");
        _schema = reported with { Fingerprint = SchemaFingerprint.Compute(reported.SchemaName, reported.TableName, reported.Columns) };
        return _schema;
    }

    /// <summary>
    /// E → C2 source facts. A source without the optional probe yields the conservative Unknown facts:
    /// no safe boundary, no sequence proof, cleanup not allowed.
    /// </summary>
    public async Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(TableSyncConfig table, CancellationToken ct)
    {
        if (_legacy is ISourceCapabilityProbe probe && _connection is not null)
        {
            return await probe.ProbeCapabilityFactsAsync(_connection, table, ct);
        }

        return SourceCapabilityFacts.Unknown;
    }

    public async Task<SyncWatermark> CaptureAsync(TableSyncConfig table, CancellationToken ct)
    {
        if (_legacy is ISourceBoundary clock) return await clock.CaptureBoundaryAsync(_connection!, table, ct);
        if (_session is null) throw new InvalidOperationException("source_clock_unavailable");
        var cursor = await _session.CaptureAsync(table.SourceTable, ct);
        if (table.StrategyId != "full" && string.IsNullOrWhiteSpace(cursor))
            throw new InvalidOperationException("source_boundary_required");
        return new SyncWatermark(null, null, DateTimeOffset.UtcNow) { Position = cursor };
    }

    public async Task SetRangeAsync(TableSyncConfig table, string? through, CancellationToken ct)
    {
        if (!External) return;
        Through = through ?? (await CaptureAsync(table, ct)).Position;
    }

    public async Task<IReadOnlyList<SplitSpec>> PlanFullAsync(TableSyncConfig table, CancellationToken ct)
    {
        if (_legacy is not null) return await _legacy.PlanFullSplitsAsync(_connection!, table, ct);
        if (!Provider.Descriptor.Has("splits")) return [new FullScanSplit("snapshot")];
        if (_session is not ISplitSourceSession source) throw new InvalidOperationException("plugin_capability_unsupported: splits");
        var shards = await source.PlanSplitsAsync(table.SourceTable, Through, table.Parallelism, ct);
        if (shards.Any(string.IsNullOrWhiteSpace) || shards.Count != shards.Distinct(StringComparer.Ordinal).Count())
            throw new InvalidOperationException("invalid_split_plan");
        return shards.Select(id => (SplitSpec)new FullScanSplit(id)).ToArray();
    }

    public IAsyncEnumerable<RowRecord> Full(TableSyncConfig table, SplitSpec split, CancellationToken ct) =>
        _legacy?.ReadSplitAsync(_connection!, table, split, ct)
        ?? ReadAsync(table, new SourceRange(SyncMode.Full, null, Through, Limit: (split as PreviewLimitSplit)?.Limit)
            { SplitId = split is FullScanSplit && Provider.Descriptor.Has("splits") ? split.SplitId : null }, ct);

    public IAsyncEnumerable<RowRecord> Incremental(TableSyncConfig table, SyncWatermark checkpoint, CancellationToken ct) =>
        _legacy?.ReadIncrementalAsync(_connection!, table, checkpoint, ct)
        ?? ReadAsync(table, new SourceRange(SyncMode.Incremental, checkpoint.Position, Through), ct);

    private async IAsyncEnumerable<RowRecord> ReadAsync(TableSyncConfig table, SourceRange range,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var schema = _schema ?? throw new InvalidOperationException("source_schema_required");
        var columns = schema.Columns.Select((c, i) => (c.Name, i)).ToDictionary(x => x.Name, x => x.i,
            StringComparer.OrdinalIgnoreCase);
        var picks = table.Columns.Select(c => columns[c]).ToArray();
        // Sessions are serial unless a factory explicitly provides separate per-shard readers.
        await using var shard = range.SplitId is null ? null : ((ISourceConnector)Provider).Open(_pluginConnection!);
        bool ended = false;
        await foreach (var item in (shard ?? _session!).ReadAsync(table.SourceTable,
            range with { Strategy = table.StrategyId }, ct).WithCancellation(ct))
        {
            if (ended || item.End != (item.Row is null)) throw new InvalidOperationException("source_stream_invalid");
            if (item.End)
            {
                ended = true;
                continue;
            }
            var row = item.Row!;
            if (range.Mode == SyncMode.Incremental && range.After == range.Through)
                throw new InvalidOperationException("source_position_unchanged");
            if (row.Values.Length != columns.Count) throw new InvalidOperationException("projection_mismatch");
            if (!Enum.IsDefined(row.Operation) || row.Operation == RowOperation.Delete &&
                (!Provider.Descriptor.Has("delete") || Provider.Descriptor.Has("appendOnly")))
                throw new InvalidOperationException("undeclared_source_operation");
            yield return new RowRecord(picks.Select(i => row.Values[i]).ToArray(), row.Operation);
        }
        if (!ended) throw new InvalidOperationException("source_range_incomplete");
    }

    public Task AcknowledgeAsync(TableSyncConfig table, SyncWatermark checkpoint, CancellationToken ct)
    {
        if (_legacy is not null) return _legacy.AcknowledgeWatermarkAsync(_connection!, table, checkpoint, ct);
        if (_session is not ISourceAcknowledgement source || checkpoint.Position is null)
            throw new InvalidOperationException("source_ack_unavailable");
        return source.AcknowledgeAsync(table.SourceTable, checkpoint.PreviousPosition, checkpoint.Position, ct);
    }

    public IAsyncEnumerable<RowRecord> Partition(TableSyncConfig table, DateOnly day, CancellationToken ct) =>
        _legacy?.ReadPartitionAsync(_connection!, table, day, ct)
        ?? (_session is IPartitionSource
            ? ReadAsync(table, new SourceRange(SyncMode.PartitionRebuild, null, null, day), ct)
            : throw new InvalidOperationException("plugin_capability_unsupported: partition"));

    public Task<IReadOnlyList<PartitionFingerprint>> FingerprintsAsync(TableSyncConfig table, DateOnly from, DateOnly to,
        CancellationToken ct) => _legacy?.ComputePartitionFingerprintsAsync(_connection!, table, from, to, ct)
        ?? (_session is IPartitionSource source
            ? source.ReadFingerprintsAsync(PartitionScopes.For(table, table.SourceTable), from, to, ct)
            : throw new InvalidOperationException("plugin_capability_unsupported: inspect"));

    public ValueTask DisposeAsync() => _session?.DisposeAsync() ?? ValueTask.CompletedTask;
}
