using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace LetheWake.Tests;

/// <summary>
/// Shared builders and raw-SQLite readers for the W1-02 (A) tests. Every database file is created under
/// its own GUID temp directory; the W0 fixtures are only ever copied to such a directory before a test
/// opens them. <see cref="Snapshot"/> reads the real file, not an in-memory model, so "no change" proofs
/// cover every table, schema object and row.
/// </summary>
internal static class W1AEvidenceTestKit
{
    public const string Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    public const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";
    public const string LogicalTable = "mes_work_order";
    public const string PhysicalTable = "ods_mes_work_order";
    public const string OtherTargetCluster = "doris-w1a-b";

    public static readonly DateTimeOffset At = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private static readonly LetheWakeConfig s_config = new()
    {
        ProjectName = "proj-a",
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["mes_oracle"] = new() { Kind = SourceKind.Oracle, InstanceId = "mes-oracle-1" }
        },
        Doris = new DorisSinkConfig
        {
            ClusterId = "doris-a",
            Database = "ods_mfg",
            QueryHost = "doris-a",
            QueryPort = 9030
        }
    };

    private static readonly LetheWakeConfig s_otherTargetConfig = s_config with
    {
        Doris = s_config.Doris with { ClusterId = OtherTargetCluster }
    };

    private static readonly TableSyncConfig s_table = new()
    {
        Name = LogicalTable,
        PipelineId = "orders-01",
        SourceName = "mes_oracle",
        SourceTable = "WORK_ORDER",
        TargetTable = PhysicalTable
    };

    public static readonly PipelineIdentity Identity = TablePlan.Create(s_config, s_table).Identity;
    public static readonly PipelineIdentity OtherTargetIdentity =
        TablePlan.Create(s_otherTargetConfig, s_table).Identity with { MappingHash = "map-hash-01" };
    public static readonly PipelineIdentity OtherMappingIdentity = Identity with { MappingHash = "map-hash-02" };

    private static readonly BatchRange s_range = new()
    {
        Split = "split-4", Ordinal = 4, ExpectedRows = 50000, SourceRowEnd = 200000
    };

    public static LetheWakeConfig Config => s_config;

    public static LetheWakeConfig ConfigFor(PipelineIdentity identity) =>
        string.Equals(identity.TargetKey, OtherTargetIdentity.TargetKey, StringComparison.Ordinal)
            ? s_otherTargetConfig
            : s_config;

    public static BatchEvidenceTarget Target(PipelineIdentity identity) =>
        BatchEvidenceTarget.FromConfig(identity, ConfigFor(identity) with { ProjectName = identity.ProjectName },
            s_table with { Name = identity.TableName, PipelineId = identity.PipelineId });

    public static BatchEvidenceStream Stream(PipelineIdentity identity, string label = Label) =>
        BatchEvidenceStream.For(identity, label);

    public static BatchEvidenceQuery Query(PipelineIdentity identity, int? attempt = null, string? digest = null,
        string label = Label) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        Label = label,
        Attempt = attempt,
        Digest = digest
    };

    public static TransferBatch Batch(
        BatchStage stage = BatchStage.Dispatched,
        string label = Label,
        string digest = Digest,
        int attemptOrdinal = 4)
    {
        var range = attemptOrdinal == 4
            ? s_range
            : new BatchRange { Split = "split-4", Ordinal = attemptOrdinal, ExpectedRows = 50000, SourceRowEnd = 200000 };
        return new TransferBatch(label, "run-01", SyncMode.Full, range.Split, range.Ordinal, digest,
            range.ExpectedRows, null, null, stage)
        {
            Binding = "binding-01",
            LayoutHash = "layout-01",
            DecisionDigest = "decision-01",
            SourceRowEnd = range.SourceRowEnd
        };
    }

    public static BatchEvidence Evidence(
        PipelineIdentity identity,
        int attempt = 1,
        BatchEvidenceStage stage = BatchEvidenceStage.Observed,
        string label = Label,
        string digest = Digest,
        string transactionId = "txn-1",
        string remoteState = "VISIBLE",
        BatchRowCounts? rows = null)
    {
        var target = Target(identity);
        return new BatchEvidence
        {
            ProjectName = identity.ProjectName,
            PipelineId = identity.PipelineId,
            MappingHash = identity.MappingHash,
            TargetKey = identity.TargetKey,
            TargetInstance = target.TargetInstance,
            TargetDatabase = target.TargetDatabase,
            TargetTable = target.TargetTable,
            Label = label,
            Digest = digest,
            Range = s_range,
            Attempt = attempt,
            Stage = stage,
            Source = BatchEvidenceSource.LoadStateQuery,
            ObservedAtUtc = At,
            RemoteState = remoteState,
            TransactionId = transactionId,
            Rows = rows ?? new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 }
        };
    }

    public static BatchEvidenceCommit Commit(
        PipelineIdentity identity,
        long expectedVersion,
        string key,
        int attempt = 1,
        BatchStage batchStage = BatchStage.Dispatched,
        BatchEvidenceStage evidenceStage = BatchEvidenceStage.Observed,
        string label = Label,
        string digest = Digest,
        string transactionId = "txn-1",
        BatchRowCounts? rows = null) => new()
    {
        Identity = identity,
        Batch = Batch(batchStage, label, digest),
        Evidence = Evidence(identity, attempt, evidenceStage, label, digest, transactionId, rows: rows),
        ExpectedTarget = Target(identity),
        ExpectedVersion = expectedVersion,
        IdempotencyKey = key
    };

    // ----- temp databases -------------------------------------------------------------------------

    public static string NewDatabasePath()
    {
        var directory = Directory.CreateTempSubdirectory("lw-w1a-").FullName;
        return Path.Combine(directory, "state.db");
    }

    public static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate LetheWake.slnx from the test output directory.");
    }

    /// <summary>
    /// Locates the read-only W0 fixture directory without writing to it. The directory is outside this
    /// package's workspace (artifacts/w0-20261218-01/Q/fixtures); tests only ever copy from it.
    /// </summary>
    public static string FindFixtureDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("LETHEWAKE_W0_FIXTURES");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return configured;
        }

        var repoRoot = FindRepoRoot();
        var candidates = new List<string>();
        for (var dir = new DirectoryInfo(repoRoot); dir is not null; dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "artifacts", "w0-20261218-01", "Q", "fixtures"));
            candidates.Add(Path.Combine(dir.FullName, "w0-20261218-01", "Q", "fixtures"));
        }

        candidates.Add(Path.Combine(repoRoot, "..", "..", "..", "w0-20261218-01", "Q", "fixtures"));
        candidates.Add(@"H:\semevia\lethewake\artifacts\w0-20261218-01\Q\fixtures");

        foreach (var candidate in candidates)
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(Path.Combine(full, "manifest.json")))
            {
                return full;
            }
        }

        throw new InvalidOperationException(
            "Could not locate the read-only w0 Q fixtures (set LETHEWAKE_W0_FIXTURES).");
    }

    /// <summary>Copies one fixture to a fresh GUID temp database; the source file is only read.</summary>
    public static string CopyFixture(string fixtureName)
    {
        var source = Path.Combine(FindFixtureDirectory(), fixtureName);
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("Missing W0 fixture", source);
        }

        var destination = NewDatabasePath();
        File.Copy(source, destination, overwrite: true);
        return destination;
    }

    public static void Cleanup(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            TestDatabase.Release(databasePath);
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup only.
        }
    }

    public static SqliteStateStore NewStore(string databasePath) => new(databasePath);

    public static async Task<SqliteStateStore> InitializedAsync(string databasePath)
    {
        var store = new SqliteStateStore(databasePath);
        await store.InitializeAsync(default);
        return store;
    }

    // ----- raw sqlite readers/writers (no fence function registered) ------------------------------

    public static SqliteConnection OpenRaw(string databasePath, bool readOnly = false)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 60
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    public static IReadOnlyList<string> ListTables(string databasePath)
    {
        using var connection = OpenRaw(databasePath, readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name";
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    public static long ScalarLong(string databasePath, string sql)
    {
        using var connection = OpenRaw(databasePath, readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public static string ScalarText(string databasePath, string sql)
    {
        using var connection = OpenRaw(databasePath, readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static long TableCount(string databasePath, string table) =>
        ScalarLong(databasePath, $"SELECT COUNT(*) FROM \"{table}\"");

    public static PipelineIdentity ReadActiveIdentity(string databasePath)
    {
        using var connection = OpenRaw(databasePath, readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT project, pipeline, mapping, target, name FROM pipeline_versions WHERE active = 1 LIMIT 1";
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new InvalidOperationException("fixture has no active pipeline_versions row");
        }

        return new PipelineIdentity(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4));
    }

    public static string[] ColumnNames(string databasePath, string table)
    {
        using var connection = OpenRaw(databasePath, readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(1));
        }

        return names.ToArray();
    }

    public static Dictionary<string, long> Counts(string databasePath)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in ListTables(databasePath))
        {
            counts[table] = TableCount(databasePath, table);
        }

        return counts;
    }

    /// <summary>
    /// Canonical full-database text: every schema object and, for every table, every row. Two equal
    /// snapshots mean no row, label, watermark, version or idempotency record changed (and no schema
    /// object appeared/disappeared). Used for zero-pollution and idempotent-migration proofs.
    /// </summary>
    public static string Snapshot(string databasePath)
    {
        using var connection = OpenRaw(databasePath, readOnly: true);
        var builder = new StringBuilder();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT type, name, COALESCE(sql, '') FROM sqlite_master ORDER BY type, name";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                builder.Append("SCHEMA|").Append(reader.GetString(0)).Append('|').Append(reader.GetString(1))
                    .Append('|').Append(reader.GetString(2).Replace("\r", "\\r").Replace("\n", "\\n")).Append('\n');
            }
        }

        foreach (var table in ListTables(connection))
        {
            AppendTable(connection, builder, table);
        }

        return builder.ToString();
    }

    /// <summary>Row-only dump of the v1.0.0 tables, sorted to ignore physical row-order effects of a rebuild.</summary>
    public static string LegacyRowDump(string databasePath)
    {
        using var connection = OpenRaw(databasePath, readOnly: true);
        var builder = new StringBuilder();
        foreach (var table in ListTables(connection))
        {
            if (table.Equals("sqlite_sequence", StringComparison.Ordinal) || table.StartsWith("batch_evidence", StringComparison.Ordinal))
            {
                continue;
            }

            var rows = new List<string>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"SELECT * FROM \"{table}\"";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var row = new StringBuilder();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        row.Append(reader.GetName(i)).Append('=').Append(RawText(reader.IsDBNull(i) ? null : reader.GetValue(i))).Append('\u001f');
                    }

                    rows.Add(row.ToString());
                }
            }

            // The three additive W6 tables have no v1.0 rows. Still include any
            // unexpected data in the dump so migrations cannot invent evidence.
            if (rows.Count == 0 && table is ("verification_runs" or "verification_enabled" or "verification_intents"))
                continue;
            rows.Sort(StringComparer.Ordinal);
            builder.Append("TABLE ").Append(table).Append('\n');
            foreach (var row in rows)
            {
                builder.Append(row).Append('\n');
            }
        }

        return builder.ToString();
    }

    public static string Sha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static IEnumerable<string> ListTables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name";
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    private static void AppendTable(SqliteConnection connection, StringBuilder builder, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM \"{table}\"";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var row = new StringBuilder();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row.Append(reader.GetName(i)).Append('=').Append(RawText(reader.IsDBNull(i) ? null : reader.GetValue(i))).Append('\u001f');
            }

            rows.Add(row.ToString());
        }

        builder.Append("TABLE|").Append(table).Append('|').Append(rows.Count).Append('\n');
        foreach (var row in rows)
        {
            builder.Append(row).Append('\n');
        }
    }

    private static string RawText(object? value) => value switch
    {
        null => "<null>",
        byte[] bytes => Convert.ToHexString(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    /// <summary>Optional evidence writer: when set, tests put JSON proof artifacts below this directory.</summary>
    public static void WriteProof(string fileName, object value)
    {
        var directory = Environment.GetEnvironmentVariable("LETHEWAKE_W1A_PROOF_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, fileName),
            JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    }
}