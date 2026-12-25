using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Reconciliation;

/// <summary>Materialize only the expected key, operation and row digest before dispatch.</summary>
internal sealed class ChangedKeyVerifier
{
    private readonly IVerificationStore _store;
    private readonly IVerificationReader _reader;
    private readonly PipelineIdentity _identity;
    private readonly DorisSinkConfig _sink;
    private readonly TableSyncConfig _table;
    private readonly int[] _keyColumns;
    private readonly IReadOnlyList<MappingDecision> _decisions;
    private readonly string _binding;
    private readonly VerificationPolicy _policy;
    private readonly Dictionary<string, ExpectedRow> _expected = new(StringComparer.Ordinal);
    private long _bytes;

    private ChangedKeyVerifier(IVerificationStore store, IVerificationReader reader, PipelineIdentity identity,
        DorisSinkConfig sink, TableSyncConfig table, string binding, VerificationPolicy policy)
    {
        _store = store;
        _reader = reader;
        _identity = identity;
        _sink = sink;
        _table = table;
        _binding = binding;
        _policy = policy;
        _keyColumns = TargetKey.Resolve(table).Select(k => table.Columns.FindIndex(c =>
            c.Equals(k, StringComparison.OrdinalIgnoreCase))).ToArray();
        _decisions = MappingExecutionPolicy.RequireDecisionsForTable(table.ResolvedSchema!, table);
    }

    public static async Task<ChangedKeyVerifier?> StartAsync(IVerificationStore? store, IVerificationReader? reader,
        PipelineIdentity identity, DorisSinkConfig sink, TableSyncConfig table, string binding,
        VerificationPolicy policy, CancellationToken ct)
    {
        _ = new ComparisonBudget(policy);
        if (policy.Mode == VerificationMode.ReceiptOnly)
        {
            if (store != null)
            {
                await foreach (var _ in store.ExpectedAsync(identity, true, ct))
                    throw new InvalidOperationException("verification_debt_pending");
                await foreach (var _ in store.ExpectedAsync(identity, false, ct))
                    throw new InvalidOperationException("verification_debt_pending");
            }
            return null;
        }
        var required = policy.Mode == VerificationMode.Required ||
            store != null && await store.WasEnabledAsync(identity, ct);
        if (store == null || reader == null || table.ResolvedSchema == null)
        {
            if (required) throw new InvalidOperationException("verification_unavailable");
            return null;
        }
        var verifier = new ChangedKeyVerifier(store, reader, identity, sink, table, binding, policy);
        // On first upgrade, probe SELECT without interpreting an empty result as proof.
        if (!required)
        {
            try
            {
                await foreach (var _ in reader.ReadKeysAsync(sink, table,
                    [verifier._keyColumns.Select(_ => "0").ToArray()], ct)) break;
            }
            catch (System.Data.Common.DbException) { return null; }
        }
        await store.SetEnabledAsync(identity, ct);
        return verifier;
    }

    internal static string KeyValue(object? value) => value switch
    {
        null or DBNull => throw new InvalidOperationException("verification_key_invalid"),
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        byte[] b => Convert.ToBase64String(b),
        bool b => b ? "1" : "0",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };

    private string[] Key(RowRecord row) => _keyColumns.Select(i => KeyValue(row.Values[i])).ToArray();

    public ExpectedRow Capture(RowRecord row, DorisRowEncoder encoder)
    {
        var key = Key(row);
        if (row.Operation == RowOperation.Delete) return new(key, null);
        encoder.AppendReplicaRow(row, _decisions);
        return new(key, Convert.ToHexStringLower(SHA256.HashData(encoder.DetachRawCopy())));
    }

    public Task SaveAsync(TransferBatch batch, IReadOnlyList<ExpectedRow> rows, CancellationToken ct) =>
        _store.SaveExpectedAsync(_identity, new BatchExpectation(batch.Label, batch.Ordinal, _binding, rows), ct);

    private async Task LoadAsync(bool deferred, HashSet<string>? labels, CancellationToken ct)
    {
        var seenOrdinals = new HashSet<int>();
        var positions = new Dictionary<string,int>(StringComparer.Ordinal);
        await foreach (var batch in _store.ExpectedAsync(_identity, deferred, ct))
        {
            if (batch.Binding != _binding || batch.Rules != 2 || labels != null && !labels.Remove(batch.Label))
                throw new InvalidOperationException("verification_binding_changed");
            if (!deferred && !seenOrdinals.Add(batch.Ordinal)) throw new InvalidOperationException("verification_order_conflict");
            foreach (var row in batch.Rows)
            {
                var id = JsonSerializer.Serialize(row.Key);
                if (!deferred)
                {
                    if (positions.TryGetValue(id, out var latest) && latest > batch.Ordinal) continue;
                    positions[id] = batch.Ordinal;
                }
                if (!_expected.ContainsKey(id))
                    _bytes += 320L + 4L * id.Length;
                if (_bytes > _policy.MemoryMiB * 1048576L)
                    throw new InvalidOperationException("verification_budget_exceeded");
                _expected[id] = row;
            }
        }
        if (labels?.Count > 0) throw new InvalidOperationException("verification_evidence_missing");
    }

    public async Task<VerificationOutcome> VerifyAsync(IRecoveryStore journal, CancellationToken ct)
    {
        var open = await journal.GetOpenBatchesAsync(_identity, ct);
        var labels = open.Where(b => b.TemporaryPartition == null && b.Mode == SyncMode.Incremental)
            .Select(b => b.Label).ToHashSet(StringComparer.Ordinal);
        await LoadAsync(true, null, ct);
        var hadDebt = _expected.Count != 0;
        await LoadAsync(false, labels, ct);
        using var encoder = new DorisRowEncoder();
        foreach (var page in _expected.Values.Chunk(128))
        {
            for (var attempt = 0; ; attempt++)
            {
                var pending = page.ToDictionary(x => JsonSerializer.Serialize(x.Key));
                try
                {
                    await foreach (var actual in _reader.ReadKeysAsync(_sink, _table, page.Select(x => x.Key).ToArray(), ct))
                    {
                        var id = JsonSerializer.Serialize(Key(actual));
                        if (!pending.Remove(id, out var row) || row.Digest == null)
                            throw new InvalidOperationException("verification_mismatch");
                        encoder.AppendStoredRow(actual, _decisions);
                        if (row.Digest != Convert.ToHexStringLower(SHA256.HashData(encoder.DetachRawCopy())))
                            throw new InvalidOperationException("verification_mismatch");
                    }
                    if (pending.Values.Any(x => x.Digest != null))
                        throw new InvalidOperationException("verification_mismatch");
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is System.Data.Common.DbException or TimeoutException or IOException or OperationCanceledException)
                {
                    if (attempt < 2)
                    {
                        await Task.Delay(100 * (attempt + 1), ct);
                        continue;
                    }
                    if (!_policy.AllowDegraded) throw new InvalidOperationException("verification_unavailable", ex);
                    return new(VerificationState.Deferred, 0, "verification_deferred", DateTimeOffset.UtcNow);
                }
            }
        }
        if (hadDebt) await _store.ResolveDeferredAsync(_identity, ct);
        return new(VerificationState.ChangedKeys, _expected.Count, "changed_keys_only", DateTimeOffset.UtcNow);
    }
}
