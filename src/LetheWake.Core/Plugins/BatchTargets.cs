using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Mapping;

namespace LetheWake.Core.Plugins;

/// <summary>Bind the wire protocol once per run. Core owns labels, leases and commit decisions.</summary>
internal interface IBatchTarget : IAsyncDisposable
{
    IBatchEncoder Encoder();
    IEncodedBatch? Prepare(IEncodedBatch input);
    bool Concurrent { get; }
    string ProviderId { get; }
    IPartitionInspector? Inspector { get; }
    Task<BatchResponse> SendAsync(TransferBatch batch, ReadOnlyMemory<byte> payload, CancellationToken ct);
    Task<BatchResponse> QueryAsync(string label, CancellationToken ct);

    static IBatchTarget Open(
        LetheWakeConfig config,
        TableSyncConfig table,
        IProvider provider,
        CompressionNegotiationResult? negotiatedCompression = null) => provider switch
    {
        BuiltInTarget builtin => new DorisBatchTarget(builtin.Adapter, config.Doris, table, negotiatedCompression),
        ISinkConnector connector => new ExternalBatchTarget(connector.Open(config.Connections[table.TargetName!]), table,
            connector.Descriptor.Id),
        _ => throw new InvalidOperationException("plugin_capability_unsupported: write")
    };

    /// <summary>
    /// Optional target-readiness capability bridge. Old plugins and test doubles that do not
    /// implement <see cref="ITargetReadinessProbe"/> return null (unknown), never a fabricated
    /// ready/blocked result; existing required interface members and the v1 ABI stay unchanged.
    /// </summary>
    static async Task<TargetReadinessFacts?> ProbeReadinessAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        TableSchema? expectedSchema,
        IProvider provider,
        CancellationToken ct)
    {
        if (provider is BuiltInTarget builtIn && builtIn.Adapter is ITargetReadinessProbe probe)
        {
            return await probe.ProbeTargetReadinessAsync(config.Doris, table, expectedSchema, ct);
        }

        return null;
    }
}

/// <summary>
/// W3 optional batch-target capability: a target whose encoder can consume the resolved,
/// normalized mapping decisions. Existing plugin targets keep the legacy <see cref="IBatchTarget"/>
/// ABI and simply do not implement this interface.
/// </summary>
internal interface IMappingAwareBatchTarget
{
    IBatchEncoder Encoder(IReadOnlyList<MappingDecision> decisions);
}

/// <summary>Positions one resolved MappingDecision beside every row value before encoding.</summary>
internal sealed class MappedDorisBatchEncoder(DorisRowEncoder inner, IReadOnlyList<MappingDecision> decisions)
    : IBatchEncoder
{
    public int WrittenBytes => inner.WrittenBytes;
    public void AppendRow(RowRecord row) => inner.AppendRow(row, decisions);
    public IEncodedBatch Detach() => inner.DetachPooledRaw();
    public void Dispose() => inner.Dispose();
}

internal sealed record BatchResponse(
    StreamLoadResult Receipt,
    WriteReceipt? Evidence = null,
    BatchTransportOutcome? Transport = null);

internal sealed class DorisBatchTarget(
    IDorisSink sink,
    DorisSinkConfig config,
    TableSyncConfig table,
    CompressionNegotiationResult? negotiatedCompression = null)
    : IBatchTarget, IEvidenceAwareBatchSink, IMappingAwareBatchTarget
{
    // Fail closed before the encoder: only a result accepted by the frozen single compression gate
    // can reach DorisRowEncoder. Explicit legacy values pass unchanged; undefined numeric values and
    // unverified Auto results are rejected before the compressor is touched. An Auto configuration
    // opened without a RunCompressionResolver result is never silently sent as the legacy Zstd default.
    private readonly CompressionKind _effectiveCompression = Effective(config, negotiatedCompression);

    private static CompressionKind Effective(DorisSinkConfig config, CompressionNegotiationResult? negotiatedCompression)
    {
        if (negotiatedCompression is not null)
        {
            return DorisCompressionGate.RequireUsable(negotiatedCompression);
        }

        if (config.CompressionMode == CompressionSelectionMode.Auto)
        {
            throw new InvalidOperationException("compression_not_negotiated");
        }

        return DorisCompressionGate.RequireUsable(
            CompressionNegotiationRules.ForExplicit(config.Compression));
    }

    public IPartitionInspector Inspector { get; } = new DorisPartitions(sink, config, table);
    public bool Concurrent => true;
    public string ProviderId => BuiltInIds.Doris;
    public IBatchEncoder Encoder()
    {
        var encoder = new DorisRowEncoder(Math.Min(table.MaxBatchBytes, 256 * 1024));
        if (table.ResolvedSchema is not null)
        {
            // The target table's saved mapping is part of its wire contract. Any target with a
            // resolved schema gets decisions up front; unresolved / invalid columns throw here
            // before a single row (or preview byte) is encoded, never silently falling back to
            // the legacy untyped encoder.
            var decisions = MappingExecutionPolicy.RequireDecisionsForTable(
                table.ResolvedSchema, table, null, CancellationToken.None);
            return new MappedDorisBatchEncoder(encoder, decisions);
        }

        return encoder;
    }

    IBatchEncoder IMappingAwareBatchTarget.Encoder(IReadOnlyList<MappingDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        return new MappedDorisBatchEncoder(
            new DorisRowEncoder(Math.Min(table.MaxBatchBytes, 256 * 1024)), decisions);
    }

    public IEncodedBatch? Prepare(IEncodedBatch input) => _effectiveCompression == CompressionKind.None
        ? null : DorisRowEncoder.CompressPooled(input.Memory.Span, _effectiveCompression);

    public CompressionKind EffectiveCompression => _effectiveCompression;

    public async Task<BatchResponse> SendAsync(TransferBatch batch, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var outcome = await SendWithEvidenceAsync(batch, payload, ct);
        return new BatchResponse(outcome.Receipt, Transport: outcome);
    }

    public async Task<BatchResponse> QueryAsync(string label, CancellationToken ct)
    {
        var outcome = await QueryWithEvidenceAsync(label, ct);
        return new BatchResponse(outcome.Receipt, Transport: outcome);
    }

    public async Task<BatchTransportOutcome> SendWithEvidenceAsync(
        TransferBatch batch, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var outcome = await Pipeline.BatchDelivery.SendAsync(sink, config, table, payload, batch.Label,
            _effectiveCompression, batch.TemporaryPartition, ct);
        return outcome with
        {
            CountsVerified = outcome.CountsVerified &&
                DorisTransportEvidenceRules.MatchesExpected(outcome.Receipt, batch.ExpectedRows)
        };
    }

    public async Task<BatchTransportOutcome> QueryWithEvidenceAsync(string label, CancellationToken ct) =>
        sink is IDorisTransportDetailProvider detail
            ? await detail.QueryLoadDetailedAsync(config, label, ct)
            : Legacy(await sink.QueryLoadAsync(config, label, ct), BatchEvidenceSource.LoadStateQuery);

    /// <summary>Fallback when an older sink has no detailed-observation capability.</summary>
    internal static BatchTransportOutcome Legacy(StreamLoadResult receipt, BatchEvidenceSource source) => new()
    {
        Receipt = receipt,
        Source = source,
        RemoteStateRaw = receipt.Message == "load_label_mismatch" ? null : receipt.Status,
        Rows = RowsOf(receipt),
        IsAmbiguous = receipt.State is LoadState.Pending or LoadState.Committed,
        CountsVerified = DorisTransportEvidenceRules.CountsObserved(receipt)
    };

    private static BatchRowCounts? RowsOf(StreamLoadResult receipt) =>
        receipt.LoadedRows.HasValue || receipt.FilteredRows.HasValue || receipt.TotalRows.HasValue ||
        receipt.UnselectedRows.HasValue
            ? new BatchRowCounts
            {
                LoadedRows = receipt.LoadedRows,
                FilteredRows = receipt.FilteredRows,
                TotalRows = receipt.TotalRows,
                UnselectedRows = receipt.UnselectedRows
            }
            : null;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class ExternalBatchTarget(IWriteSession session, TableSyncConfig table, string providerId) : IBatchTarget
{
    private readonly Lock _encoderGate = new();
    public string ProviderId => providerId;
    public IPartitionInspector? Inspector => session as IPartitionInspector;
    public bool Concurrent => false;
    public IBatchEncoder Encoder()
    {
        lock (_encoderGate) return session.CreateEncoder(table.Columns.AsReadOnly());
    }
    public IEncodedBatch? Prepare(IEncodedBatch input) => null;

    private static BatchResponse Response(WriteReceipt item, long bytes)
    {
        if (item.FormatVersion != 1 || !Enum.IsDefined(item.State))
            throw new InvalidOperationException("recovery_format_unsupported");
        if (string.IsNullOrWhiteSpace(item.TargetTable)) throw new InvalidOperationException("target_receipt_missing");
        if (item.Code is not null) item = item with { Code = PluginFailure.SafeCode(item.Code) };
        return new BatchResponse(new StreamLoadResult(item.Label, item.State.ToString(), item.LoadedRows,
            item.FilteredRows, bytes, item.Code, item.State, TotalRows: item.TotalRows,
            UnselectedRows: item.UnselectedRows, TargetTable: item.TargetTable), item);
    }

    public async Task<BatchResponse> SendAsync(TransferBatch batch, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (batch.TemporaryPartition is not null && Inspector is not IAtomicPartitionRepair)
            throw new InvalidOperationException("plugin_capability_unsupported: repair");
        var request = new WriteRequest(table.TargetTable, batch.Label, batch.ExpectedRows, batch.Digest, payload,
            table.Columns.AsReadOnly(), batch.TemporaryPartition);
        return Response(await session.WriteAsync(request, ct), payload.Length);
    }

    public async Task<BatchResponse> QueryAsync(string label, CancellationToken ct) =>
        Response(await session.QueryAsync(table.TargetTable, label, ct), 0);
    public ValueTask DisposeAsync() => session.DisposeAsync();
}
