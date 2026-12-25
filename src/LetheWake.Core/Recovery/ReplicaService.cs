using LetheWake.Core.Pipeline;
using LetheWake.Core.Reconciliation;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;

namespace LetheWake.Core.Recovery;

public interface IReplicaTarget : IStreamLoader
{
    Task CreateReplicaAsync(DorisSinkConfig sink, TableSyncConfig table, TableSchema schema,
        string? previous, bool singleReplica, CancellationToken ct);
    IAsyncEnumerable<RowRecord> ReadReplicaAsync(DorisSinkConfig sink, TableSyncConfig table, CancellationToken ct);
    Task<string?> ReplicaViewAsync(DorisSinkConfig sink, string view, CancellationToken ct);
    Task PublishReplicaAsync(DorisSinkConfig sink, string view, TableSyncConfig table, bool initial, CancellationToken ct);
}

public sealed record ReplicaReceipt(string Generation, string Parent, string Binding, string SchemaFingerprint, string Digest,
    int Rows, int Upserts, int Deletes, int Batches, DateTimeOffset CreatedUtc, bool SingleReplica)
{
    public int VerificationRules { get; init; }
}
public sealed record ReplicaResult(string View, string Active, string Action, ReplicaReceipt? Receipt)
{
    public bool PublicationUnconfirmed { get; init; }
    public int? ConfirmedBuildBatches { get; init; }
    public bool BuildUnconfirmed { get; init; }
}

internal sealed record ReplicaBuild(string Binding, string Generation, int Completed, string Prefix, bool InFlight);

internal sealed record PublicationIntent(string Binding, string From, string To, string Digest, string Action);
public sealed record ReplicaCatalog(ReplicaResult Current, ReplicaReceipt? Rollback,
    IReadOnlyList<ReplicaReceipt> Candidates);

/// <summary>
/// A separate, single-owner read model. The source is read once per round. Never resolves,
/// deletes or advances anything in the original pipeline's label or watermark journal.
/// </summary>
public sealed class ReplicaService(ISourceAdapter source, IReplicaTarget target)
{
    private const string Empty = "none";
    private const int MaxBatch = 8 * 1024 * 1024;

    public static ReplicaService Resolve(IConnectorRegistry registry, LetheWakeConfig config, TableSyncConfig table)
    {
        if (registry.Resolve("source", PlanCompiler.SourceId(config, table)) is not BuiltInSource input ||
            registry.Resolve("sink", PlanCompiler.TargetId(config, table)) is not BuiltInTarget output ||
            output.Adapter is not IReplicaTarget replica)
            throw new InvalidOperationException("snapshot_provider_unsupported");
        return new ReplicaService(input.Adapter, replica);
    }

    private static string Hash(object data) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    public async Task<ReplicaCatalog> CatalogAsync(LetheWakeConfig config, TableSyncConfig table, CancellationToken ct)
    {
        ReplicaCatalog? catalog = null;
        await ExecuteAsync(config, table, "status", null, null, false, ct, false, null, value => catalog = value);
        return catalog!;
    }

    public Task<ReplicaResult> RunAsync(LetheWakeConfig config, TableSyncConfig table, string action,
        string? generation, string? expected, bool allowEmpty, CancellationToken ct, bool singleReplica = false)
        => ExecuteAsync(config, table, action, generation, expected, allowEmpty, ct, singleReplica, null, null);

    public Task<ReplicaResult> RunCheckedAsync(LetheWakeConfig config, TableSyncConfig table, string action,
        string? generation, string expected, bool allowEmpty, CancellationToken ct, bool singleReplica,
        Func<bool> stillCurrent)
        => ExecuteAsync(config, table, action, generation, expected, allowEmpty, ct, singleReplica, stillCurrent, null);

    private async Task<ReplicaResult> ExecuteAsync(LetheWakeConfig config, TableSyncConfig table, string action,
        string? generation, string? expected, bool allowEmpty, CancellationToken ct, bool singleReplica,
        Func<bool>? stillCurrent, Action<ReplicaCatalog>? readCatalog)
    {
        void CheckContext()
        {
            ct.ThrowIfCancellationRequested();
            if (stillCurrent?.Invoke() == false) throw new InvalidOperationException("config_version_conflict");
        }
        CheckContext();
        if (action is not ("status" or "rebuild" or "refresh" or "publish" or "rollback"))
            throw new InvalidOperationException("snapshot_invalid_action");
        if (source.Kind != SourceKind.Oracle || table.Transforms.Count != 0 ||
            table.PurgeOracleMlogAfterSync || !config.Sources.TryGetValue(table.SourceName, out var connection) ||
            connection.Kind != SourceKind.Oracle)
            throw new InvalidOperationException("snapshot_provider_unsupported");

        var plan = TablePlan.Create(config, table);
        var sink = config.Doris;
        var binding = Hash(new { config.ProjectName, plan.PipelineId, plan.SourceKey, plan.TargetKey,
            plan.MappingHash, table.SourceSchema, table.SourceTable, sink.QueryHost, sink.QueryPort, sink.Database });
        var prefix = "lw5_" + binding[..20] + "_";
        var view = prefix + "current";
        if (config.Tables.Any(t => t.TargetTable.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("snapshot_reserved_namespace");
        var folder = Path.GetFullPath(config.StateDbPath) + ".replicas";
        var intentPath = Path.Combine(folder, view + ".intent");
        string Name(string id) => Regex.IsMatch(id, @"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant)
            ? prefix + id : throw new InvalidOperationException("snapshot_invalid_generation");
        string PathFor(string id) => Path.Combine(folder, Name(id) + ".json");
        ReplicaReceipt Receipt(string id)
        {
            var path = PathFor(id);
            if (!File.Exists(path)) throw new InvalidOperationException("snapshot_receipt_missing");
            var r = JsonSerializer.Deserialize<ReplicaReceipt>(File.ReadAllBytes(path));
            if (r is null || r.Generation != id || r.Binding != binding || r.VerificationRules is not (0 or 2))
                throw new InvalidOperationException("snapshot_receipt_mismatch");
            return r;
        }

        async Task<string> Active()
        {
            var sql = await target.ReplicaViewAsync(sink, view, ct);
            if (sql is null) return Empty;
            var matches = Regex.Matches(sql, @"\b" + prefix + @"([a-f0-9]{32})\b", RegexOptions.CultureInvariant);
            var ids = matches.Select(m => m.Groups[1].Value).Distinct().ToArray();
            if (ids.Length != 1) throw new InvalidOperationException("snapshot_foreign_view");
            return ids[0];
        }

        var buildPath = Path.Combine(folder, view + ".build");
        if (action == "status")
        {
            ReplicaBuild? building = null;
            try
            {
                using var fileStream = new FileStream(buildPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                building = JsonSerializer.Deserialize<ReplicaBuild>(fileStream);
            }
            catch (FileNotFoundException) { building = null; }
            catch (DirectoryNotFoundException) { building = null; }
            var current = await Active();
            var status = new ReplicaResult(view, current, action, current == Empty ? null : Receipt(current))
            {
                PublicationUnconfirmed = File.Exists(intentPath),
                ConfirmedBuildBatches = building?.Completed,
                BuildUnconfirmed = building?.InFlight == true
            };
            if (readCatalog is not null)
            {
                var parent = status.Receipt?.Parent;
                var priorPath = parent is not null && parent != Empty ? PathFor(parent) : null;
                var candidates = new List<ReplicaReceipt>();
                if (Directory.Exists(folder))
                {
                    foreach (var path in Directory.EnumerateFiles(folder, prefix + "*.json")
                        .OrderByDescending(File.GetLastWriteTimeUtc).Take(256))
                    {
                        ct.ThrowIfCancellationRequested();
                        var token = Path.GetFileNameWithoutExtension(path)[prefix.Length..];
                        if (token == current || token == parent || !Guid.TryParseExact(token, "N", out _)) continue;
                        var candidate = Receipt(token);
                        if (candidate.Parent == current) candidates.Add(candidate);
                        if (candidates.Count == 20) break;
                    }
                }
                readCatalog(new(status, priorPath != null && File.Exists(priorPath) ? Receipt(parent!) : null, candidates));
            }
            return status;
        }

        Directory.CreateDirectory(folder);
        await using var lease = new FileStream(Path.Combine(folder, view + ".lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var active = await Active();
        if (expected != active) throw new InvalidOperationException("snapshot_stale_generation");
        var prior = active == Empty ? null : Receipt(active);
        var schema = await source.DescribeTableAsync(connection, table, ct);
        if (!string.IsNullOrEmpty(table.ExpectedSchemaFingerprint) && schema.Fingerprint != table.ExpectedSchemaFingerprint)
            throw new InvalidOperationException("source_schema_changed");
        var projected = MappingExecutionPolicy.ProjectSchema(schema, table);
        var keys = schema.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList();
        if (keys.Count == 0 || (table.PrimaryKeys.Count != 0 &&
            !table.PrimaryKeys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(keys)))
            throw new InvalidOperationException("snapshot_primary_key_required");
        var columns = projected.Columns.Select(c => c.Name).ToList();
        if (keys.Any(k => !columns.Contains(k, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException("snapshot_primary_key_required");
        var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema, table, null, ct);
        var replica = table with
        {
            Columns = columns, PrimaryKeys = keys, PartitionColumn = null,
            OracleMlogTable = null, UpdateTimeColumn = null, ResolvedSchema = projected,
            IncrementalStrategy = IncrementalStrategy.UpdateTime, DownstreamMaterializedViews = []
        };
        using var encoder = new DorisRowEncoder();
        byte[] Encode(RowRecord row, bool stored = false)
        {
            if (stored) encoder.AppendStoredRow(row, decisions);
            else encoder.AppendReplicaRow(row, decisions);
            return encoder.DetachRawCopy();
        }
        var keyOf = SortedRowIndex.KeySelector(replica);
        var budget = new ComparisonBudget(table.Verification ?? new VerificationPolicy());
        async Task Fill(SortedRowIndex index, string name)
        {
            await foreach (var row in target.ReadReplicaAsync(sink, replica with { TargetTable = name }, ct))
                index.Add(keyOf(row), Encode(row, stored: true));
        }

        async Task Verify(string name, ReplicaReceipt receipt)
        {
            using var actual = new SortedRowIndex(budget, folder, ct);
            await Fill(actual, name);
            if (actual.Count != receipt.Rows || Digest(actual) != receipt.Digest)
                throw new InvalidOperationException("snapshot_check_failed");
        }

        // Reconcile an interrupted DDL against the actual view. Never replay
        // an ambiguous switch just because a previous client lost its response.
        if (File.Exists(intentPath))
        {
            var intent = JsonSerializer.Deserialize<PublicationIntent>(await File.ReadAllBytesAsync(intentPath, ct));
            if (intent == null || intent.Binding != binding || intent.To != active ||
                intent.Digest != prior?.Digest || prior?.SchemaFingerprint != schema.Fingerprint)
                throw new InvalidOperationException("snapshot_publication_unknown");
            await Verify(view, prior!);
            if (await Active() != active) throw new InvalidOperationException("snapshot_publication_unknown");
            File.Delete(intentPath);
        }

        if (action is "publish" or "rollback")
        {
            var receipt = Receipt(generation ?? "");
            if (receipt.SchemaFingerprint != schema.Fingerprint) throw new InvalidOperationException("snapshot_schema_changed");
            if (receipt.Rows == 0 && !allowEmpty) throw new InvalidOperationException("snapshot_empty_confirmation");
            await Verify(Name(receipt.Generation), receipt);
            if (active != receipt.Generation)
            {
                if (action == "publish" ? receipt.Parent != active :
                    prior?.Parent != receipt.Generation)
                    throw new InvalidOperationException("snapshot_invalid_transition");
                if (await Active() != active) throw new InvalidOperationException("snapshot_stale_generation");
                CheckContext();
                var intent = new PublicationIntent(binding, active, receipt.Generation, receipt.Digest, action);
                using (var fileStream = new FileStream(intentPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(fileStream, intent);
                    fileStream.Flush(flushToDisk: true);
                }
                CheckContext();
                File.Move(intentPath + ".tmp", intentPath);
                await target.PublishReplicaAsync(sink, view,
                    replica with { TargetTable = Name(receipt.Generation) }, active == Empty, ct);
            }
            if (await Active() != receipt.Generation) throw new InvalidOperationException("snapshot_publication_unknown");
            await Verify(view, receipt);
            if (await Active() != receipt.Generation) throw new InvalidOperationException("snapshot_publication_unknown");
            File.Delete(intentPath);
            return new(view, receipt.Generation, action, receipt);
        }

        var buildKey = Hash(new { binding, active, action, singleReplica, schema.Fingerprint,
            table.BatchRowCount, table.MaxBatchBytes, Rules = 2 });
        var saved = File.Exists(buildPath)
            ? JsonSerializer.Deserialize<ReplicaBuild>(File.ReadAllBytes(buildPath))
                ?? throw new InvalidDataException("snapshot_receipt_mismatch")
            : null;
        // A timed-out writer might still commit. Quarantine that shadow instead
        // of ever sending a second request to its table under a fresh label.
        if (saved != null && (saved.InFlight || saved.Binding != buildKey ||
            File.Exists(PathFor(saved.Generation)) || saved.Generation == active))
        {
            File.Move(buildPath, buildPath + "." + Guid.NewGuid().ToString("N") + ".retired");
            saved = null;
        }
        var id = saved?.Generation ?? Guid.NewGuid().ToString("N");
        var shadow = replica with { TargetTable = Name(id) };
        void PersistBuild(ReplicaBuild state)
        {
            using (var stream = new FileStream(buildPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(true);
            }
            File.Move(buildPath + ".tmp", buildPath, true);
        }
        var previous = action == "refresh" && active != Empty ? Name(active) : null;
        if (previous != null && prior?.SchemaFingerprint != schema.Fingerprint)
            throw new InvalidOperationException("snapshot_schema_changed");
        CheckContext();
        if (saved == null)
            await target.CreateReplicaAsync(sink, shadow, projected, previous, singleReplica, ct);
        using var remaining = new SortedRowIndex(budget, folder, ct);
        if (previous != null)
        {
            await Fill(remaining, saved == null ? shadow.TargetTable : previous);
            if (Digest(remaining) != prior!.Digest) throw new InvalidOperationException("snapshot_base_changed");
        }

        using var expectedRows = new SortedRowIndex(budget, folder, ct);
        var upserts = 0;
        var batches = 0;
        var batchSize = Math.Min(MaxBatch, table.MaxBatchBytes);
        using var buffer = new MemoryStream();
        int count = 0;
        var prefixDigest = "";
        void RetireChanged()
        {
            File.Move(buildPath, buildPath + "." + Guid.NewGuid().ToString("N") + ".retired");
            throw new InvalidOperationException("recovery_content_changed");
        }
        async Task Flush()
        {
            if (count == 0) return;
            var label = $"lw5_{id}_{batches++}";
            var payload = buffer.ToArray();
            prefixDigest = Hash(new { prefixDigest, label, count, digest = Convert.ToHexStringLower(SHA256.HashData(payload)) });
            if (saved != null && batches <= saved.Completed)
            {
                if (batches == saved.Completed && prefixDigest != saved.Prefix) RetireChanged();
                count = 0;
                buffer.SetLength(0);
                return;
            }
            CheckContext();
            PersistBuild(new(buildKey, id, batches - 1, prefixDigest, true));
            var reply = await BatchDelivery.SendAsync(target, sink, shadow, payload, label,
                CompressionKind.None, null, ct);
            if (!BatchDelivery.Accepts(reply.Receipt, label, count, shadow.TargetTable))
                throw new InvalidOperationException("snapshot_unverified_batch");
            PersistBuild(new(buildKey, id, batches, prefixDigest, false));
            count = 0;
            buffer.SetLength(0);
        }
        async Task Append(byte[] bytes)
        {
            if (bytes.Length > batchSize) throw new InvalidOperationException("snapshot_oversize_row");
            if (buffer.Length + bytes.Length > batchSize || count >= table.BatchRowCount) await Flush();
            buffer.Write(bytes);
            count++;
        }

        // One cursor gives a statement-consistent Oracle image, including on a readable standby.
        await foreach (var row in source.ReadSplitAsync(connection, replica, new FullScanSplit("replica"), ct))
            expectedRows.Add(keyOf(row), Encode(row));

        var deletes = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var old = remaining.Sorted().GetEnumerator();
        var hasOld = old.MoveNext();
        async Task DeleteCurrent()
        {
            var deletion = old.Current.Value;
            deletion[^2] = (byte)'1';
            await Append(deletion);
            deletes++;
            hasOld = old.MoveNext();
        }
        foreach (var row in expectedRows.Sorted())
        {
            digest.AppendData(SHA256.HashData(row.Value));
            while (hasOld && StringComparer.Ordinal.Compare(old.Current.Key, row.Key) < 0)
                await DeleteCurrent();
            if (hasOld && old.Current.Key == row.Key)
            {
                var same = old.Current.Value.AsSpan().SequenceEqual(row.Value);
                hasOld = old.MoveNext();
                if (same) continue;
            }
            await Append(row.Value);
            upserts++;
        }
        while (hasOld) await DeleteCurrent();
        await Flush();
        if (saved != null && batches < saved.Completed) RetireChanged();
        var result = new ReplicaReceipt(id, active, binding, schema.Fingerprint, Convert.ToHexStringLower(digest.GetHashAndReset()),
            checked((int)expectedRows.Count), upserts, deletes, batches, DateTimeOffset.UtcNow, singleReplica) { VerificationRules = 2 };
        try
        {
            await Verify(shadow.TargetTable, result);
        }
        catch (InvalidOperationException ex) when (ex.Message == "snapshot_check_failed" && File.Exists(buildPath))
        {
            File.Move(buildPath, buildPath + "." + Guid.NewGuid().ToString("N") + ".retired");
            throw;
        }
        if (await Active() != active) throw new InvalidOperationException("snapshot_stale_generation");
        var file = PathFor(id);
        await File.WriteAllBytesAsync(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(result), ct);
        File.Move(file + ".tmp", file);
        File.Delete(buildPath);
        return new(view, active, action, result);
    }

    private static string Digest(SortedRowIndex rows)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in rows.Sorted()) digest.AppendData(SHA256.HashData(row.Value));
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }
}
