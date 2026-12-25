using LetheWake.Contracts;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

// 08-owned private blind inputs (see evidence/08/blind-inputs.private.md). Do not copy these
// identities into public worker fixtures; they are deliberately distinct from every W2 value.
internal static class W2Fix01P08Fixtures
{
    public const string RProject = "fx8r_blind_7b31";
    public const string SProject = "fx8s_blind_2d94";
    public const string ZProject = "fx8z_blind_5c72";
    public const string KProject = "fx8k_blind_9e14";

    public static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    public static LetheWakeConfig RepairConfig(string db)
    {
        var baseline = CreateConfig(db);
        var table = baseline.Tables.Single() with
        {
            Name = "ship_lot_fx8r",
            PipelineId = "ship_lot_fx8r-pipe-7b31",
            SourceName = "mes_fx8r",
            SourceTable = "SHIP_LOT_FX8R",
            TargetTable = "ods_ship_lot_fx8r",
            BatchRowCount = 100,
            DownstreamMaterializedViews = ["dws_ship_lot_fx8r_wide"]
        };
        return baseline with
        {
            ProjectName = RProject,
            Doris = baseline.Doris with { Database = "ods_fx8r" },
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["mes_fx8r"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, InstanceId = "fx8r-ora" }
            },
            Tables = [table],
            Inspection = baseline.Inspection with { HotWindowDays = 1 }
        };
    }

    public static LetheWakeConfig MlogConfig(string db, long? initialSequence = 10420)
    {
        var baseline = W1Fix02QConfig.Mlog(db, initialSequence: initialSequence);
        var table = baseline.Tables.Single() with
        {
            Name = "step_line_fx8s",
            PipelineId = "step_line_fx8s-pipe-2d94",
            SourceName = "mes_fx8s",
            SourceTable = "STEP_LINE_FX8S",
            TargetTable = "ods_step_line_fx8s",
            OracleMlogTable = "MLOG$_STEP_LINE_FX8S"
        };
        return baseline with
        {
            ProjectName = SProject,
            Doris = baseline.Doris with { Database = "ods_fx8s" },
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["mes_fx8s"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, InstanceId = "fx8s-ora" }
            },
            Tables = [table]
        };
    }

    public static LetheWakeConfig CreationConfig(string db)
    {
        var table = new TableSyncConfig
        {
            Name = "lading_bill_fx8z",
            PipelineId = "lading_bill_fx8z-pipe-5c72",
            SourceName = "ora",
            SourceTable = "LADING_BILL_FX8Z",
            TargetTable = "ods_lading_bill_fx8z",
            Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
            PrimaryKeys = ["ORDER_ID"],
            UpdateTimeColumn = "UPDATE_TIME"
        };
        var other = new TableSyncConfig
        {
            Name = "lading_bill_fx8z_other",
            PipelineId = "lading_bill_fx8z-other-5c72",
            SourceName = "ora",
            SourceTable = "LADING_BILL_OTHER_FX8Z",
            TargetTable = "ods_lading_bill_fx8z_other",
            Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
            PrimaryKeys = ["ORDER_ID"],
            UpdateTimeColumn = "UPDATE_TIME"
        };
        return new LetheWakeConfig
        {
            ProjectName = ZProject,
            StateDbPath = db,
            Doris = new DorisSinkConfig
            {
                Database = "ods_fx8z",
                QueryHost = "doris.example",
                QueryPort = 9030,
                FeHttpEndpoints = "http://doris.example:8030",
                Username = "writer"
            },
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["ora"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, InstanceId = "fx8z-ora" }
            },
            Tables = [table, other]
        };
    }
}

/// <summary>Private fact factory used only by the Wave C blind tests.</summary>
internal static class W2Fix01P08Facts
{
    public static TargetReadinessFacts Ready => new()
    {
        State = TargetReadinessState.Ready,
        Code = "target_ready",
        WritePrivilegeVerified = true
    };

    public static TargetReadinessFacts PermissionDenied => new()
    {
        State = TargetReadinessState.PermissionDenied,
        Code = "target_permission_denied",
        WritePrivilegeVerified = false
    };

    public static TargetReadinessFacts SchemaMismatch(string code, string column, string actual) => new()
    {
        State = TargetReadinessState.SchemaMismatch,
        Code = code,
        WritePrivilegeVerified = true,
        SchemaMismatches =
        [
            new TargetSchemaMismatchFact(column, code, "ORDER_ID,CREATE_TIME", actual)
        ]
    };

    public static TargetReadinessFacts KeyEvidenceUnavailable => new()
    {
        State = TargetReadinessState.MetadataUnavailable,
        Code = "target_key_evidence_unavailable",
        WritePrivilegeVerified = null
    };
}

/// <summary>
/// Counting target readiness probe with controllable named temporary partitions. Kept private to
/// the 08 blind tests and driven through the real SyncEngineService + real temp SQLite state.
/// </summary>
internal sealed class W2Fix01P08GateTarget : FakeDorisSink, ITargetReadinessProbe, INamedPartitionSink
{
    private readonly HashSet<string> _temporary = new(StringComparer.Ordinal);

    public TargetReadinessFacts FactsOverride { get; set; } = W2Fix01P08Facts.Ready;
    public int Probes { get; private set; }
    public List<string> Created { get; } = [];
    public List<string> Dropped { get; } = [];
    public Action? AfterCreate { get; set; }

    public Task<TargetReadinessFacts> ProbeTargetReadinessAsync(DorisSinkConfig sink, TableSyncConfig table,
        TableSchema? expectedSchema, CancellationToken ct)
    {
        Probes++;
        return Task.FromResult(FactsOverride);
    }

    public Task CreateNamedPartitionAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly day,
        string name, CancellationToken ct)
    {
        Assert.True(_temporary.Add(name));
        Created.Add(name);
        AfterCreate?.Invoke();
        return Task.CompletedTask;
    }

    public override Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
        DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PartitionFingerprint>>(
            _temporary.Contains(name) ? [new PartitionFingerprint(day, 100, 1000m)] : []);

    public override Task<bool?> TemporaryPartitionExistsAsync(DorisSinkConfig sink, TableSyncConfig table,
        string name, CancellationToken ct) => Task.FromResult<bool?>(_temporary.Contains(name));

    public override Task ReplacePartitionWithTemporaryAsync(DorisSinkConfig sink, TableSyncConfig table,
        DateOnly partitionDay, string temporaryPartitionName, CancellationToken ct)
    {
        Assert.True(_temporary.Remove(temporaryPartitionName));
        return base.ReplacePartitionWithTemporaryAsync(sink, table, partitionDay, temporaryPartitionName, ct);
    }

    public override Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(
        DorisSinkConfig sink, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DorisMaterializedViewStatus>>(
        [
            new("dws_ship_lot_fx8r_wide", sink.Database, "NORMAL", true, "AUTO", "SUCCESS",
                DateTimeOffset.UtcNow.ToString("O"), null, null)
        ]);

    public override Task DropTemporaryPartitionIfExistsAsync(DorisSinkConfig sink, TableSyncConfig table,
        string temporaryPartitionName, CancellationToken ct)
    {
        _temporary.Remove(temporaryPartitionName);
        Dropped.Add(temporaryPartitionName);
        return Task.CompletedTask;
    }
}
