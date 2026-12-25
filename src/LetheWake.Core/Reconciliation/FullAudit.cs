using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Reconciliation;

public sealed record AuditEntry(string KeyReference, string Kind, string[] Columns);
public sealed record AuditSummary(string RunId, string MappingHash, DateTimeOffset Started, DateTimeOffset Finished,
    ComparisonResult Counts, string State, long SpillBytes, bool Complete, string? Reason = null);
public sealed record AuditPage(AuditSummary? Audit, int Page, IReadOnlyList<AuditEntry> Items)
{
    public RepairPreview? Repair { get; init; }
}

/// <summary>Read-only comparison. A pair of independent queries cannot authorize deletion.</summary>
public sealed class FullAudit(IConnectorRegistry registry)
{
    private const int PageSize = 50;
    private static string Folder(LetheWakeConfig config, TableSyncConfig table) =>
        Path.Combine(Path.GetFullPath(config.StateDbPath) + ".audit", TablePlan.Hash(TablePlan.Create(config,table).Identity));

    public static bool InWindow(VerificationPolicy policy, DateTimeOffset now)
    {
        if (policy.WindowStartHourUtc is not { } start || policy.WindowEndHourUtc is not { } end || start == end) return true;
        var hour = now.UtcDateTime.Hour;
        return start < end ? hour >= start && hour < end : hour >= start || hour < end;
    }

    public static AuditSummary? Latest(LetheWakeConfig config, TableSyncConfig table)
    {
        var path = Path.Combine(Folder(config,table),"latest.json");
        if (!File.Exists(path)) return null;
        var current = JsonSerializer.Deserialize<AuditSummary>(File.ReadAllBytes(path));
        if (current == null || !Guid.TryParseExact(current.RunId,"N",out _) ||
            current.MappingHash != TablePlan.Create(config,table).MappingHash)
            throw new InvalidDataException("audit_binding_invalid");
        return current;
    }

    public static AuditPage Page(LetheWakeConfig config, TableSyncConfig table, int page, string? kind = null)
    {
        if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
        var summary = Latest(config,table);
        if (summary == null || summary.Counts.Equal) return new(summary,page,[]);
        if (kind is not (null or "Missing" or "Extra" or "Changed"))
            throw new ArgumentOutOfRangeException(nameof(kind));
        var dir = Path.Combine(Folder(config,table),summary.RunId);
        var entries = new List<AuditEntry>();
        long skip = (page - 1L) * PageSize;
        void Read(string prefix, long count)
        {
            if (skip >= count) { skip -= count; return; }
            while (skip < count && entries.Count < PageSize)
            {
                var file = Path.Combine(dir, $"{prefix}{skip / PageSize + 1}.json");
                var batch = JsonSerializer.Deserialize<AuditEntry[]>(File.ReadAllBytes(file));
                if (batch == null || batch.LongLength != Math.Min(PageSize, count - skip / PageSize * PageSize))
                    throw new InvalidDataException("audit_page_invalid");
                entries.AddRange(batch.Skip((int)(skip % PageSize)).Take(PageSize - entries.Count));
                skip = (skip / PageSize + 1) * PageSize;
            }
            skip = 0;
        }
        if (File.Exists(Path.Combine(dir, "1.json")))
        {
            if (kind != null) throw new InvalidOperationException("audit_requires_rescan");
            Read("", summary.Counts.Missing + summary.Counts.Extra + summary.Counts.Changed);
        }
        else
        {
            if (kind is null or "Missing") Read("Missing-", summary.Counts.Missing);
            if (kind is null or "Extra") Read("Extra-", summary.Counts.Extra);
            if (kind is null or "Changed") Read("Changed-", summary.Counts.Changed);
        }
        return new(summary,page,entries)
        {
            Repair = ControlledRepair.Preview(TablePlan.Create(config, table).Identity, summary,
                table.Verification ?? new VerificationPolicy(), false, DateTimeOffset.UtcNow)
        };
    }

    internal static void RequireHistoryClear(LetheWakeConfig config, TableSyncConfig table)
    {
        if (table.Verification?.StrictHistory == true && Latest(config,table) is { Counts.Equal: false })
            throw new InvalidOperationException("verification_history_blocked");
    }

    public async Task<AuditSummary> RunAsync(LetheWakeConfig config, TableSyncConfig table, CancellationToken ct)
    {
        var context = ExecutionBindingFactory.CreateContext(config, table);
        config = context.GetFrozenConfig();
        table = context.GetFrozenTable();
        if (table.Transforms.Count != 0 || registry.Resolve("source",PlanCompiler.SourceId(config,table)) is not BuiltInSource source ||
            registry.Resolve("sink",PlanCompiler.TargetId(config,table)) is not BuiltInTarget { Adapter: IVerificationReader target })
            throw new InvalidOperationException("audit_unsupported");
        var started = DateTimeOffset.UtcNow;
        var policy = table.Verification ?? new VerificationPolicy();
        var budget = new ComparisonBudget(policy);
        if (!InWindow(policy,started)) throw new InvalidOperationException("audit_outside_window");
        var folder = Folder(config,table);
        Directory.CreateDirectory(folder);
        var root = Directory.GetParent(folder)!.FullName;
        await using var admission = new FileStream(Path.Combine(root, "comparison.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await using var lease = new FileStream(Path.Combine(folder,"scan.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var plan = context.Binding.Plan;
        var traffic = new AuditThrottle(policy, root);
        await traffic.YieldAsync(ct);
        var connection = config.Sources[table.SourceName];
        var schema = await source.Adapter.DescribeTableAsync(connection,table,ct);
        var projected = MappingExecutionPolicy.ProjectSchema(schema,table);
        var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema,table,null,ct);
        table = table with { Columns = projected.Columns.Select(c=>c.Name).ToList(), ResolvedSchema = projected };
        var keyOf = SortedRowIndex.KeySelector(table);
        var cursorKey = TablePlan.Hash(new { plan.Identity, schema.Fingerprint, table.Columns, decisions, Rules = 2 });
        var resuming = File.Exists(Path.Combine(folder, "cursor.bin"));
        using var resumed = resuming ? new AuditCursor(folder,cursorKey,budget,ct) : null;
        var id = resumed?.Saved?.Id ?? Guid.NewGuid().ToString("N");
        started = resumed?.Saved?.Started ?? started;
        var run = Directory.CreateDirectory(Path.Combine(folder,id)).FullName;
        using var expected = new SortedRowIndex(budget,run,ct);
        using var actual = new SortedRowIndex(budget,run,ct);
        using var encoder = new DorisRowEncoder();
        // A paused comparison must not spend accumulated rate credits in a burst.
        var timer = Stopwatch.StartNew();
        var quantum = Math.Clamp(policy.MaxRowsPerSecond / 20, 1, 1024);
        var checkpoint = Path.Combine(folder, "progress.json");
        void Progress(string phase, long rows)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                RunId = id, plan.MappingHash, Phase = phase, Rows = rows,
                At = DateTimeOffset.UtcNow, Resume = phase == "comparing" && File.Exists(Path.Combine(folder, "cursor.bin")) ? "sealed_cursor" : "restart_snapshot"
            });
            File.WriteAllBytes(checkpoint + ".tmp", data);
            File.Move(checkpoint + ".tmp", checkpoint, true);
        }
        if (!resuming) Progress("reading", 0);
        long n = 0;
        async Task Add(RowRecord row, bool stored)
        {
            if (stored) encoder.AppendStoredRow(row,decisions);
            else encoder.AppendReplicaRow(row,decisions);
            (stored ? actual : expected).Add(keyOf(row),encoder.DetachRawCopy());
            if (++n % 65536 == 0) Progress(stored ? "target" : "source", n);
            if (n % quantum != 0) return;
            if (!InWindow(policy,DateTimeOffset.UtcNow)) throw new InvalidOperationException("audit_outside_window");
            var delay = 1000d * quantum / policy.MaxRowsPerSecond - timer.Elapsed.TotalMilliseconds;
            if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay),ct);
            await traffic.YieldAsync(ct);
            timer.Restart();
        }
        if (!resuming)
        {
            await foreach (var row in source.Adapter.ReadSplitAsync(connection,table,new FullScanSplit("audit"),ct))
                await Add(row,false);
            await traffic.YieldAsync(ct);
            await foreach (var row in target.ScanAsync(config.Doris,table,ct)) await Add(row,true);
        }
        var pages = resumed?.Saved?.Pages ?? new Dictionary<DifferenceKind,List<AuditEntry>>();
        var numbers = resumed?.Saved?.Numbers ?? new Dictionary<DifferenceKind,long>();
        var salt = resumed?.Saved?.Salt ?? RandomNumberGenerator.GetBytes(32);
        using var fresh = !resuming && n >= 65536 ? new AuditCursor(folder,cursorKey,budget,ct) : null;
        if (fresh != null)
        {
            try
            {
                // Sealing also walks both sorted inputs. It must not monopolize
                // an HTTP or daemon worker while an incremental sync needs CPU.
                await Task.Factory.StartNew(() =>
                {
                    var pacing = new MergePacer(root);
                    fresh.Seal(id, 0, expected, pacing);
                    fresh.Seal(id, 1, actual, pacing);
                }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                fresh.Save(new(id,started,0,0,expected.Count,actual.Count,new(0,0,0,0,0),salt,pages,numbers,0));
            }
            catch
            {
                fresh.Complete(id);
                throw;
            }
        }
        var cursor = resumed ?? fresh;
        string[] changed = [];
        void Flush(DifferenceKind kind, List<AuditEntry> entries)
        {
            if (entries.Count == 0) return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
            budget.Reserve(bytes.Length);
            numbers[kind] = numbers.GetValueOrDefault(kind) + 1;
            File.WriteAllBytes(Path.Combine(run,$"{kind}-{numbers[kind]}.json"),bytes);
            entries.Clear();
        }
        bool Compare(byte[] left, byte[] right)
        {
            if (left.AsSpan().SequenceEqual(right)) return true;
            var a = Encoding.UTF8.GetString(left).Split((char)DorisRowEncoder.ColumnSeparator);
            var b = Encoding.UTF8.GetString(right).Split((char)DorisRowEncoder.ColumnSeparator);
            changed = table.Columns.Where((_,i)=>a[i]!=b[i]).ToArray();
            return false;
        }
        void Difference(DifferenceKind kind,string key)
        {
            var reference = Convert.ToHexStringLower(HMACSHA256.HashData(salt,Encoding.UTF8.GetBytes(key)));
            if (!pages.TryGetValue(kind, out var entries)) pages[kind] = entries = [];
            entries.Add(new(reference,kind.ToString(),kind==DifferenceKind.Changed ? changed : []));
            if (entries.Count >= PageSize) Flush(kind, entries);
        }
        var counts = await OrderedDiff.ContinueBackgroundAsync(cursor?.Read(0) ?? expected.Sorted(), cursor?.Read(1) ?? actual.Sorted(),
            StringComparer.Ordinal,Compare,Difference,ct, rows =>
        {
            if (rows % 65536 == 0) Progress("comparing", rows);
            if (!InWindow(policy,DateTimeOffset.UtcNow)) throw new InvalidOperationException("audit_outside_window");
        },cursor?.Saved?.Counts, cursor == null ? null : counts => cursor.Save(cursor.Saved! with { Counts = counts }),root);
        foreach (var page in pages) Flush(page.Key, page.Value);
        ct.ThrowIfCancellationRequested();
        var summary = new AuditSummary(id,plan.MappingHash,started,DateTimeOffset.UtcNow,counts,
            counts.Equal ? "observed_equal" : "observed_difference", budget.SpillBytes,true,"independent_snapshots");
        var path = Path.Combine(folder,"latest.json");
        await File.WriteAllBytesAsync(path+".tmp",JsonSerializer.SerializeToUtf8Bytes(summary),ct);
        File.Move(path+".tmp",path,true);
        cursor?.Complete(id);
        File.Delete(checkpoint);
        return summary;
    }
}
