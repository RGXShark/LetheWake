using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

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

    static IBatchTarget Open(LetheWakeConfig config, TableSyncConfig table, IProvider provider) => provider switch
    {
        BuiltInTarget builtin => new DorisBatchTarget(builtin.Adapter, config.Doris, table),
        ISinkConnector connector => new ExternalBatchTarget(connector.Open(config.Connections[table.TargetName!]), table,
            connector.Descriptor.Id),
        _ => throw new InvalidOperationException("plugin_capability_unsupported: write")
    };
}

internal sealed record BatchResponse(StreamLoadResult Receipt, WriteReceipt? Evidence = null);

internal sealed class DorisBatchTarget(IDorisSink sink, DorisSinkConfig config, TableSyncConfig table) : IBatchTarget
{
    public IPartitionInspector Inspector { get; } = new DorisPartitions(sink, config, table);
    public bool Concurrent => true;
    public string ProviderId => BuiltInIds.Doris;
    public IBatchEncoder Encoder() => new DorisRowEncoder(Math.Min(table.MaxBatchBytes, 256 * 1024));
    public IEncodedBatch? Prepare(IEncodedBatch input) => config.Compression == CompressionKind.None
        ? null : DorisRowEncoder.CompressPooled(input.Memory.Span, config.Compression);

    public async Task<BatchResponse> SendAsync(TransferBatch batch, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        new(await sink.WriteStreamLoadAsync(config, table, payload, batch.Label, config.Compression, batch.TemporaryPartition, ct));

    public async Task<BatchResponse> QueryAsync(string label, CancellationToken ct) =>
        new(await sink.QueryLoadAsync(config, label, ct));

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
