using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.Sdk.Testing;

public enum CheckStatus
{
    Passed,
    Failed,
    NotDeclared
}

public sealed record CheckResult(string Capability, CheckStatus Status, string? Error = null);

/// <summary>
/// Callbacks run only against a test fixture supplied by the plugin developer.
/// Missing coverage for any advertised capability fails the suite.
/// </summary>
public static class PluginConformance
{
    public static async Task<IReadOnlyList<CheckResult>> RunAsync(IProvider provider,
        IReadOnlyDictionary<string, Func<CancellationToken, Task>> checks, CancellationToken ct = default)
    {
        var results = new List<CheckResult>();
        foreach (var name in provider.Descriptor.Capabilities.Union(checks.Keys, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!provider.Descriptor.Has(name))
            {
                results.Add(new CheckResult(name, CheckStatus.NotDeclared));
                continue;
            }
            if (!checks.TryGetValue(name, out var run))
            {
                results.Add(new CheckResult(name, CheckStatus.Failed, "fixture_missing"));
                continue;
            }
            try
            {
                await run(ct);
                results.Add(new CheckResult(name, CheckStatus.Passed));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                results.Add(new CheckResult(name, CheckStatus.Failed, ex.GetType().Name));
            }
        }
        return results;
    }

    public static async Task VerifyReadAsync(ISourceSession session, string table, SourceRange range,
        IReadOnlyList<RowRecord> expected, CancellationToken ct = default)
    {
        var count = 0;
        var ended = false;
        await foreach (var item in session.ReadAsync(table, range, ct).WithCancellation(ct))
        {
            if (ended || item.End != (item.Row is null)) throw new InvalidDataException("stream_protocol_invalid");
            ended = item.End;
            if (ended) continue;
            if (count >= expected.Count || expected[count].Operation != item.Row!.Operation ||
                !JsonSerializer.SerializeToUtf8Bytes(expected[count].Values).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(item.Row.Values)))
                throw new InvalidDataException("unexpected_source_row");
            count++;
        }
        if (!ended || count != expected.Count) throw new InvalidDataException("stream_incomplete");
    }

    /// <summary>
    /// Register one independent test per ordered strategy. Each strategy must read its own
    /// pinned interval twice in the same order and produce only the end marker for (upper, upper].
    /// </summary>
    public static void AddOrderedReadChecks(IDictionary<string, Func<CancellationToken, Task>> checks,
        ISourceConnector provider, ISourceSession session, string table,
        Func<string, (string? After, string Through, IReadOnlyList<RowRecord> Rows)> fixture)
    {
        foreach (var capability in provider.Descriptor.Capabilities)
        {
            if (capability != "orderedSequence" && !capability.StartsWith("strategy.", StringComparison.Ordinal)) continue;
            checks.Add(capability, async ct =>
            {
                var (after, through, rows) = fixture(capability);
                if (string.IsNullOrWhiteSpace(through)) throw new InvalidDataException("source_boundary_required");
                var range = new SourceRange(SyncMode.Incremental, after, through) { Strategy = capability };
                await VerifyReadAsync(session, table, range, rows, ct);
                await VerifyReadAsync(session, table, range, rows, ct);
                await VerifyReadAsync(session, table, range with { After = through }, [], ct);
            });
        }
    }

    public static void VerifyTransform(ITransformConnector provider, JsonElement options, TableSchema schema,
        IReadOnlyList<object?> input, IReadOnlyList<object?>? expected)
    {
        var original = JsonSerializer.SerializeToUtf8Bytes(input);
        var wanted = JsonSerializer.SerializeToUtf8Bytes(expected);
        for (var pass = 0; pass < 2; pass++)
        {
            using var transform = provider.Create(options);
            var output = transform.Describe(schema);
            var row = transform.Apply(input);
            if (row is null && !provider.Descriptor.Has("filter") ||
                row is not null && row.Length != output.Columns.Count ||
                !JsonSerializer.SerializeToUtf8Bytes(row).AsSpan().SequenceEqual(wanted) ||
                !JsonSerializer.SerializeToUtf8Bytes(input).AsSpan().SequenceEqual(original))
                throw new InvalidDataException("transform_mismatch");
        }
    }

    /// <summary>Writes to the supplied isolated target. Discards the PUT reply and queries a fresh session.</summary>
    public static async Task VerifyLostReplyAsync(ISinkConnector sink, PluginConnection connection,
        string table, IReadOnlyList<string> columns, IReadOnlyList<RowRecord> rows, CancellationToken ct = default)
    {
        var label = "lw_contract_" + Guid.NewGuid().ToString("N");
        await using (var write = sink.Open(connection))
        {
            var absent = await write.QueryAsync(table, label, ct);
            if (absent.State is LoadState.Visible or LoadState.Committed)
                throw new InvalidDataException("unknown_label_accepted");
            using var encoder = write.CreateEncoder(columns);
            foreach (var row in rows) encoder.AppendRow(row);
            using var batch = encoder.Detach();
            if (batch.Memory.IsEmpty || encoder.WrittenBytes != 0) throw new InvalidDataException("batch_detach_invalid");
            var digest = Convert.ToHexStringLower(SHA256.HashData(batch.Memory.Span));
            var request = new WriteRequest(table, label, rows.Count, digest, batch.Memory, columns);
            _ = await write.WriteAsync(request, ct);
        }
        await using var query = sink.Open(connection);
        var receipt = await query.QueryAsync(table, label, ct);
        if (receipt.Label != label || receipt.TargetTable != table || receipt.State != LoadState.Visible ||
            receipt.LoadedRows != rows.Count || receipt.FilteredRows != 0 ||
            receipt.UnselectedRows is not (null or 0) || receipt.TotalRows is { } total && total != rows.Count)
            throw new InvalidDataException("unverified_batch");
    }
}
