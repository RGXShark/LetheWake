using System.Net.Http;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

public sealed class W2Fix01P03FullPhysicalKeyTests
{
    private sealed class ProbeHarness : IDisposable
    {
        public DorisSinkConfig Config { get; }
        public W1BFakeSqlExecutor Sql { get; }
        public W1BStubHttpHandler HttpHandler { get; }
        public HttpClient Http { get; }
        public DorisStreamLoadSink Sink { get; }

        public ProbeHarness()
        {
            Config = W1BTestSupport.Sink("http://127.0.0.1:65531");
            HttpHandler = new W1BStubHttpHandler((_, _) => W1BHttpResponses.Json(200, "{}"));
            Http = new HttpClient(HttpHandler) { Timeout = Timeout.InfiniteTimeSpan };
            Sql = new W1BFakeSqlExecutor();
            Sink = new DorisStreamLoadSink(Http, sqlQuery: Sql);
        }

        public Task<TargetReadinessFacts> ProbeAsync(
            TableSyncConfig table,
            TableSchema? expectedSchema = null,
            CancellationToken ct = default) =>
            Sink.ProbeTargetReadinessAsync(Config, table, expectedSchema, ct);

        public void Dispose()
        {
            Http.Dispose();
            Sink.Dispose();
        }
    }

    private static IReadOnlyDictionary<string, string?> Column(
        string name,
        string type = "int",
        string nullable = "No",
        string key = "false") =>
        W1BTestSupport.Row(("Field", name), ("Type", type), ("Null", nullable), ("Key", key));

    private static DorisSqlQueryResult Describe(
        params IReadOnlyDictionary<string, string?>[] rows) => new() { Rows = rows };

    private static DorisSqlQueryResult ShowCreate(string createSql) => new()
    {
        Rows =
        [
            W1BTestSupport.Row(("Table", "demo"), ("Create Table", createSql))
        ]
    };

    private static TableSyncConfig Table(params string[] columns) => new()
    {
        TargetTable = "demo",
        Columns = columns.ToList()
    };

    private static ColumnSchema Src(
        string name,
        bool primaryKey = false,
        bool nullable = false,
        CanonicalType type = CanonicalType.Int32) =>
        new(name, type, type.ToString(), nullable, IsPrimaryKey: primaryKey);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("app", "SRC_TABLE", columns, "w2fix01p03-fingerprint");

    private static string ExpectedPhysicalKey(TableSyncConfig table, TableSchema? schema = null) =>
        string.Join(",", TargetKey.Resolve(table, schema));

    private const string PartitionCreateSql =
        "CREATE TABLE `demo` (`ID` int, `PART_DT` date, `QTY` int) ENGINE=OLAP " +
        "UNIQUE KEY(`ID`, `PART_DT`) AUTO PARTITION BY RANGE " +
        "(date_trunc(`PART_DT`, 'day')) () DISTRIBUTED BY HASH(`ID`) BUCKETS 1";

    [Fact]
    public async Task SingleKey_ExactMatch_IsReady()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "QTY") with { PrimaryKeys = ["ID"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
        Assert.Null(facts.WritePrivilegeVerified);
        var statement = Assert.Single(h.Sql.Statements);
        Assert.Equal("DESC `ods`.`demo`", statement.Sql);
    }

    [Fact]
    public async Task SingleKey_ExtraTargetKeyColumn_IsSchemaMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("TENANT", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "TENANT", "QTY") with { PrimaryKeys = ["ID"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        Assert.Empty(facts.MissingColumns);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("TENANT", mismatch.ColumnName);
        Assert.Equal("target_key_order_mismatch", mismatch.Code);
        Assert.Equal("ID", mismatch.Expected);
        Assert.Equal("ID,TENANT", mismatch.Actual);
        Assert.Null(facts.WritePrivilegeVerified);
    }

    [Fact]
    public async Task CompositeKey_MissingKeyColumn_IsSchemaMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("TENANT", "int", "No", "false"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "TENANT", "QTY") with { PrimaryKeys = ["ID", "TENANT"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID,TENANT", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        Assert.Empty(facts.MissingColumns);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("TENANT", mismatch.ColumnName);
        Assert.Equal("ID,TENANT", mismatch.Expected);
        Assert.Equal("ID", mismatch.Actual);
    }

    [Fact]
    public async Task CompositeKey_ReorderedKeys_IsSchemaMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("TENANT", "int", "No", "UNI"),
            Column("ID", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "TENANT", "QTY") with { PrimaryKeys = ["ID", "TENANT"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID,TENANT", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("ID", mismatch.ColumnName);
        Assert.Equal("ID,TENANT", mismatch.Expected);
        Assert.Equal("TENANT,ID", mismatch.Actual);
    }

    [Fact]
    public async Task RequiredPartitionSuffix_ExactMatch_IsReady()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "UNI"),
                Column("PART_DT", "date", "No", "DUP"),
                Column("QTY", "int", "Yes", "false"))
            : ShowCreate(PartitionCreateSql);
        var table = Table("ID", "PART_DT", "QTY") with
        {
            PrimaryKeys = ["ID"],
            PartitionColumn = "PART_DT"
        };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID,PART_DT", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
        Assert.True(facts.PartitioningCompatible);
        Assert.Equal("PART_DT", facts.PartitionColumn);
        Assert.Equal(2, h.Sql.Statements.Count);
    }

    [Fact]
    public async Task RequiredPartitionSuffix_MissingFromTargetKey_IsSchemaMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "UNI"),
                Column("PART_DT", "date", "No", "false"),
                Column("QTY", "int", "Yes", "false"))
            : ShowCreate(PartitionCreateSql);
        var table = Table("ID", "PART_DT", "QTY") with
        {
            PrimaryKeys = ["ID"],
            PartitionColumn = "PART_DT"
        };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID,PART_DT", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        Assert.True(facts.PartitioningCompatible);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("PART_DT", mismatch.ColumnName);
        Assert.Equal("ID,PART_DT", mismatch.Expected);
        Assert.Equal("ID", mismatch.Actual);
    }

    [Fact]
    public async Task RequiredPartitionSuffix_TrailingExtraKeyColumn_IsSchemaMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "UNI"),
                Column("PART_DT", "date", "No", "DUP"),
                Column("TENANT", "int", "No", "UNI"),
                Column("QTY", "int", "Yes", "false"))
            : ShowCreate(PartitionCreateSql);
        var table = Table("ID", "PART_DT", "TENANT", "QTY") with
        {
            PrimaryKeys = ["ID"],
            PartitionColumn = "PART_DT"
        };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID,PART_DT", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        Assert.True(facts.PartitioningCompatible);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("TENANT", mismatch.ColumnName);
        Assert.Equal("ID,PART_DT", mismatch.Expected);
        Assert.Equal("ID,PART_DT,TENANT", mismatch.Actual);
    }

    [Fact]
    public async Task RequiredPartitionSuffix_ExtraKeyInMiddle_IsSchemaMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "UNI"),
                Column("TENANT", "int", "No", "UNI"),
                Column("PART_DT", "date", "No", "DUP"),
                Column("QTY", "int", "Yes", "false"))
            : ShowCreate(PartitionCreateSql);
        var table = Table("ID", "TENANT", "PART_DT", "QTY") with
        {
            PrimaryKeys = ["ID"],
            PartitionColumn = "PART_DT"
        };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID,PART_DT", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("PART_DT", mismatch.ColumnName);
        Assert.Equal("ID,PART_DT", mismatch.Expected);
        Assert.Equal("ID,TENANT,PART_DT", mismatch.Actual);
    }

    [Fact]
    public async Task PartitionColumnAlreadyInPrimaryKeys_IsNotDuplicated()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "UNI"),
                Column("PART_DT", "date", "No", "DUP"),
                Column("QTY", "int", "Yes", "false"))
            : ShowCreate(PartitionCreateSql);
        var table = Table("ID", "PART_DT", "QTY") with
        {
            PrimaryKeys = ["ID", "PART_DT"],
            PartitionColumn = "PART_DT"
        };

        var facts = await h.ProbeAsync(table);

        Assert.Equal("ID,PART_DT", ExpectedPhysicalKey(table));
        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
    }

    [Fact]
    public async Task DiscoveredSchemaPrimaryKey_ExactMatch_IsReady()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("TENANT", "int", "No", "false"),
            Column("QTY", "int", "Yes", "false"));
        var schema = Schema(Src("ID", primaryKey: true), Src("TENANT"), Src("QTY", nullable: true));
        var table = Table("ID", "TENANT", "QTY");

        var facts = await h.ProbeAsync(table, schema);

        Assert.Equal("ID", ExpectedPhysicalKey(table, schema));
        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
    }

    [Fact]
    public async Task DiscoveredSchemaPrimaryKey_ExtraTargetKeyColumn_IsSchemaMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("TENANT", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var schema = Schema(Src("ID", primaryKey: true), Src("TENANT"), Src("QTY", nullable: true));
        var table = Table("ID", "TENANT", "QTY");

        var facts = await h.ProbeAsync(table, schema);

        Assert.Equal("ID", ExpectedPhysicalKey(table, schema));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("TENANT", mismatch.ColumnName);
        Assert.Equal("ID", mismatch.Expected);
        Assert.Equal("ID,TENANT", mismatch.Actual);
    }

    [Fact]
    public async Task DiscoveredCompositeSchemaPrimaryKey_UsesSchemaColumnOrder()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("TENANT", "int", "No", "UNI"),
            Column("ID", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var schema = Schema(
            Src("TENANT", primaryKey: true),
            Src("ID", primaryKey: true),
            Src("QTY", nullable: true));
        var table = Table("ID", "TENANT", "QTY");

        var facts = await h.ProbeAsync(table, schema);

        Assert.Equal("TENANT,ID", ExpectedPhysicalKey(table, schema));
        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
    }

    [Fact]
    public async Task ResolvedSchemaPrimaryKey_IsUsedWhenExpectedSchemaIsNull()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("TENANT", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var schema = Schema(Src("ID", primaryKey: true), Src("TENANT"), Src("QTY", nullable: true));
        var table = Table("ID", "TENANT", "QTY") with { ResolvedSchema = schema };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("TENANT", mismatch.ColumnName);
        Assert.Equal("ID", mismatch.Expected);
        Assert.Equal("ID,TENANT", mismatch.Actual);
    }

    [Fact]
    public async Task ExplicitPrimaryKeys_TakePrecedenceOverSchemaPrimaryKeys()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("TENANT", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var schema = Schema(
            Src("ID", primaryKey: true),
            Src("TENANT", primaryKey: true),
            Src("QTY", nullable: true));
        var table = Table("ID", "TENANT", "QTY") with { PrimaryKeys = ["ID"] };

        var facts = await h.ProbeAsync(table, schema);

        Assert.Equal("ID", ExpectedPhysicalKey(table, schema));
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("TENANT", mismatch.ColumnName);
        Assert.Equal("ID", mismatch.Expected);
        Assert.Equal("ID,TENANT", mismatch.Actual);
    }

    [Fact]
    public async Task PrimaryKeys_BlankEntriesAndCaseInsensitiveDuplicates_AreIgnoredPreservingOrder()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "QTY") with { PrimaryKeys = [" ", "ID", "id", " "] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
    }

    [Fact]
    public async Task ExpectedKey_NoKeyMarkersInDescribe_IsNeverReady()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "false"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "QTY") with { PrimaryKeys = ["ID"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.MetadataUnavailable, facts.State);
        Assert.Equal("target_key_evidence_unavailable", facts.Code);
        Assert.NotEqual(TargetReadinessState.Ready, facts.State);
        Assert.Empty(facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Null(facts.PartitioningCompatible);
    }

    [Fact]
    public async Task DiscoveredSchemaPrimaryKey_NoKeyMarkersInDescribe_IsNeverReady()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "false"),
            Column("QTY", "int", "Yes", "false"));
        var schema = Schema(Src("ID", primaryKey: true), Src("QTY", nullable: true));
        var table = Table("ID", "QTY");

        var facts = await h.ProbeAsync(table, schema);

        Assert.Equal(TargetReadinessState.MetadataUnavailable, facts.State);
        Assert.Equal("target_key_evidence_unavailable", facts.Code);
        Assert.Empty(facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
    }

    [Fact]
    public async Task RequiredPartitionSuffix_NoKeyMarkersInDescribe_IsNeverReady()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "false"),
                Column("PART_DT", "date", "No", "false"))
            : ShowCreate(PartitionCreateSql);
        var table = Table("ID", "PART_DT") with
        {
            PrimaryKeys = ["ID"],
            PartitionColumn = "PART_DT"
        };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.MetadataUnavailable, facts.State);
        Assert.Equal("target_key_evidence_unavailable", facts.Code);
        Assert.Empty(facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
        Assert.True(facts.PartitioningCompatible);
    }

    [Fact]
    public async Task MissingColumns_AreNotMaskedByUnavailableKeyEvidence()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("ID", "int", "No", "false"));
        var table = Table("ID", "EXTRA") with { PrimaryKeys = ["ID"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_columns_missing", facts.Code);
        Assert.Equal(["EXTRA"], facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
    }

    [Fact]
    public async Task TypeMismatches_AreNotMaskedByUnavailableKeyEvidence()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "false"),
            Column("QTY", "int", "Yes", "false"));
        var schema = Schema(
            Src("ID", primaryKey: true, type: CanonicalType.Int64),
            Src("QTY", nullable: true));
        var table = Table("ID", "QTY");

        var facts = await h.ProbeAsync(table, schema);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_column_capacity_insufficient", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("ID", mismatch.ColumnName);
        Assert.Equal("target_column_capacity_insufficient", mismatch.Code);
    }

    [Fact]
    public async Task NoDeclaredOrDiscoveredKey_WithoutKeyMarkers_RemainsReady()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "false"),
            Column("QTY", "int", "Yes", "false"));

        var facts = await h.ProbeAsync(Table("ID", "QTY"));

        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
    }
}
