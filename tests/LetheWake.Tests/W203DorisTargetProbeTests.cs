using System.Net.Http;
using System.Reflection;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

public sealed class W203DorisTargetProbeTests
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
            Config = W1BTestSupport.Sink("http://127.0.0.1:65530");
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

        public void AssertReadOnly()
        {
            Assert.Empty(HttpHandler.Requests);
            foreach (var statement in Sql.Statements)
            {
                Assert.True(
                    statement.Sql.StartsWith("DESC ", StringComparison.Ordinal) ||
                    statement.Sql.StartsWith("SHOW CREATE TABLE ", StringComparison.Ordinal),
                    "Unexpected probe statement: " + statement.Sql);
                Assert.DoesNotContain(";", statement.Sql);
                Assert.Empty(statement.Parameters);
            }
        }

        public void Dispose()
        {
            Http.Dispose();
            Sink.Dispose();
        }
    }

    private sealed class LegacyProvider : IProvider
    {
        public ProviderDescriptor Descriptor { get; } = new(
            "test.legacy-sink",
            "sink",
            1,
            1,
            ["write"],
            []);
    }

    private static IReadOnlyDictionary<string, string?> Column(
        string name,
        string type = "int",
        string nullable = "Yes",
        string key = "false") =>
        W1BTestSupport.Row(("Field", name), ("Type", type), ("Null", nullable), ("Key", key));

    private static DorisSqlQueryResult Describe(
        params IReadOnlyDictionary<string, string?>[] rows) => new() { Rows = rows };

    private static DorisSqlQueryResult Failure(DorisSqlFailureKind kind, int? number = null) => new()
    {
        Failure = kind,
        MySqlErrorNumber = number
    };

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
        CanonicalType type,
        string nativeType,
        bool nullable = true,
        int? precision = null,
        int? scale = null,
        int? maxLength = null) =>
        new(name, type, nativeType, nullable, precision, scale, maxLength);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("app", "SRC_TABLE", columns, "w203-fingerprint");

    [Theory]
    [InlineData(DorisSqlFailureKind.DatabaseMissing, TargetReadinessState.DatabaseMissing,
        "target_database_missing", 1049)]
    [InlineData(DorisSqlFailureKind.TableMissing, TargetReadinessState.TableMissing,
        "target_table_missing", 1146)]
    [InlineData(DorisSqlFailureKind.PermissionDenied, TargetReadinessState.PermissionDenied,
        "target_permission_denied", 1142)]
    [InlineData(DorisSqlFailureKind.AuthenticationFailed, TargetReadinessState.AuthenticationFailed,
        "target_authentication_failed", 1045)]
    [InlineData(DorisSqlFailureKind.ConnectionUnavailable, TargetReadinessState.ConnectionUnavailable,
        "target_connection_unavailable", 2003)]
    [InlineData(DorisSqlFailureKind.Timeout, TargetReadinessState.Timeout,
        "target_probe_timeout", 1317)]
    [InlineData(DorisSqlFailureKind.Unknown, TargetReadinessState.Unknown,
        "target_probe_failed", 99999)]
    public async Task Probe_FailureKinds_AreMappedExactly_WithoutClaimingWritePrivilege(
        DorisSqlFailureKind failure,
        TargetReadinessState expectedState,
        string expectedCode,
        int errorNumber)
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Failure(failure, errorNumber);

        var facts = await h.ProbeAsync(Table("ID", "QTY"));

        Assert.Equal(expectedState, facts.State);
        Assert.Equal(expectedCode, facts.Code);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Null(facts.PartitioningCompatible);
        Assert.Null(facts.PartitionColumn);
        Assert.Equal(errorNumber, facts.SqlErrorNumber);
        Assert.Equal("doris_describe_table", facts.EvidenceSource);
        Assert.Equal(1, facts.FormatVersion);
        Assert.Empty(facts.Columns);
        Assert.Empty(facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
        var statement = Assert.Single(h.Sql.Statements);
        Assert.Equal("DESC `ods`.`demo`", statement.Sql);
        h.AssertReadOnly();
    }

    [Theory]
    [InlineData("timeout", TargetReadinessState.Timeout, "target_probe_timeout")]
    [InlineData("cancel", TargetReadinessState.Timeout, "target_probe_timeout")]
    [InlineData("io", TargetReadinessState.ConnectionUnavailable, "target_connection_unavailable")]
    [InlineData("http", TargetReadinessState.ConnectionUnavailable, "target_connection_unavailable")]
    [InlineData("unexpected", TargetReadinessState.Unknown, "target_probe_failed")]
    public async Task Probe_ExecutorExceptions_AreClassifiedConservatively(
        string kind,
        TargetReadinessState expectedState,
        string expectedCode)
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ =>
        {
            if (kind == "timeout")
            {
                throw new TimeoutException();
            }

            if (kind == "cancel")
            {
                throw new OperationCanceledException();
            }

            if (kind == "io")
            {
                throw new IOException("synthetic connection failure");
            }

            if (kind == "http")
            {
                throw new HttpRequestException("synthetic connection failure");
            }

            throw new InvalidOperationException("synthetic probe failure");
        };

        var facts = await h.ProbeAsync(Table("ID", "QTY"));

        Assert.Equal(expectedState, facts.State);
        Assert.Equal(expectedCode, facts.Code);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Null(facts.SqlErrorNumber);
        Assert.Empty(facts.Columns);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_CallerCancellation_Propagates_AndIssuesNoSql()
    {
        using var h = new ProbeHarness();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => h.ProbeAsync(Table("ID"), ct: cts.Token));

        Assert.Empty(h.Sql.Statements);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_EmptyMetadata_IsMetadataUnavailable()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => new DorisSqlQueryResult { Rows = [] };

        var facts = await h.ProbeAsync(Table("ID"));

        Assert.Equal(TargetReadinessState.MetadataUnavailable, facts.State);
        Assert.Equal("target_metadata_unavailable", facts.Code);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Empty(facts.Columns);
        Assert.Empty(facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
        Assert.Single(h.Sql.Statements);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_DescribeSuccess_ReturnsParsedFacts_AndWritePrivilegeRemainsUnknown()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "bigint", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"),
            Column("AMOUNT", "decimal(18,4)", "No", "false"),
            Column("NAME", "varchar(10)", "Yes", "false"),
            Column("FIXED", "char(4)", "Yes", "false"),
            Column("BODY", "string", "Yes", "false"),
            Column("NOTE", "text", "Yes", "false"),
            Column("DAY", "date", "Yes", "false"),
            Column("AT", "datetimev2(3)", "Yes", "false"),
            Column("RATIO", "float", "Yes", "false"),
            Column("DOUBLE_VALUE", "double", "Yes", "false"),
            Column("TINY", "tinyint", "Yes", "false"),
            Column("SMALL", "smallint", "Yes", "false"),
            Column("FLAG", "boolean", "Yes", "false"),
            Column("LARGE", "largeint", "No", "true"));

        var facts = await h.ProbeAsync(Table(
            "ID", "QTY", "AMOUNT", "NAME", "FIXED", "BODY", "NOTE", "DAY", "AT", "RATIO",
            "DOUBLE_VALUE", "TINY", "SMALL", "FLAG", "LARGE"));

        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Null(facts.PartitioningCompatible);
        Assert.Null(facts.PartitionColumn);
        Assert.Equal(15, facts.Columns.Count);
        Assert.Empty(facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);

        var byName = facts.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("BIGINT", byName["ID"].DataType);
        Assert.Equal("UNI", byName["ID"].Key);
        Assert.False(byName["ID"].Nullable);
        Assert.Equal(1, byName["ID"].Ordinal);
        Assert.Equal("INT", byName["QTY"].DataType);
        Assert.True(byName["QTY"].Nullable);
        Assert.Equal(2, byName["QTY"].Ordinal);
        Assert.Equal("DECIMAL", byName["AMOUNT"].DataType);
        Assert.Equal(18, byName["AMOUNT"].Precision);
        Assert.Equal(4, byName["AMOUNT"].Scale);
        Assert.Equal("VARCHAR", byName["NAME"].DataType);
        Assert.Equal(10, byName["NAME"].Length);
        Assert.Equal("CHAR", byName["FIXED"].DataType);
        Assert.Equal(4, byName["FIXED"].Length);
        Assert.Equal("STRING", byName["BODY"].DataType);
        Assert.Null(byName["BODY"].Length);
        Assert.Equal("TEXT", byName["NOTE"].DataType);
        Assert.Equal("DATE", byName["DAY"].DataType);
        Assert.Equal("DATETIME", byName["AT"].DataType);
        Assert.Equal("FLOAT", byName["RATIO"].DataType);
        Assert.Equal("DOUBLE", byName["DOUBLE_VALUE"].DataType);
        Assert.Equal("TINYINT", byName["TINY"].DataType);
        Assert.Equal("SMALLINT", byName["SMALL"].DataType);
        Assert.Equal("BOOLEAN", byName["FLAG"].DataType);
        Assert.Equal("LARGEINT", byName["LARGE"].DataType);
        Assert.Equal("true", byName["LARGE"].Key);
        Assert.Single(h.Sql.Statements);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_MissingColumns_CollectsExpectedProjection_AndFallsBackToCandidateSchema()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("ID"), Column("QTY"));

        var facts = await h.ProbeAsync(Table("ID", "QTY", "EXTRA"));

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_columns_missing", facts.Code);
        Assert.Equal(["EXTRA"], facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
        Assert.Null(facts.WritePrivilegeVerified);

        h.Sql.Handler = _ => Describe(Column("ID"));
        var schema = Schema(
            Src("ID", CanonicalType.Int32, "int"),
            Src("QTY", CanonicalType.Int32, "int"));
        var fallback = await h.ProbeAsync(Table(), schema);

        Assert.Equal(TargetReadinessState.SchemaMismatch, fallback.State);
        Assert.Equal("target_columns_missing", fallback.Code);
        Assert.Equal(["QTY"], fallback.MissingColumns);
        Assert.Empty(fallback.SchemaMismatches);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_ReportsAllIndependentMismatches_WithoutShortCircuiting()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "bigint", "No", "false"),
            Column("AMOUNT", "double", "Yes", "false"),
            Column("NAME", "varchar(5)", "Yes", "false"));
        var schema = Schema(
            Src("ID", CanonicalType.Int64, "BIGINT", nullable: true),
            Src("AMOUNT", CanonicalType.Decimal, "NUMBER", nullable: false,
                precision: 18, scale: 4),
            Src("NAME", CanonicalType.String, "VARCHAR2", nullable: true, maxLength: 20),
            Src("EXTRA", CanonicalType.Int32, "NUMBER", nullable: true));

        var facts = await h.ProbeAsync(Table("ID", "AMOUNT", "NAME", "EXTRA"), schema);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_columns_missing", facts.Code);
        Assert.Equal(["EXTRA"], facts.MissingColumns);
        Assert.Equal(3, facts.SchemaMismatches.Count);
        Assert.Contains(facts.SchemaMismatches,
            mismatch => mismatch.Code == "target_column_nullability_mismatch" &&
                        mismatch.ColumnName == "ID");
        Assert.Contains(facts.SchemaMismatches,
            mismatch => mismatch.Code == "target_column_type_incompatible" &&
                        mismatch.ColumnName == "AMOUNT");
        var capacity = Assert.Single(facts.SchemaMismatches,
            mismatch => mismatch.Code == "target_column_capacity_insufficient");
        Assert.Equal("NAME", capacity.ColumnName);
        Assert.Contains("20", capacity.Expected);
        Assert.Equal("VARCHAR(5)", capacity.Actual);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_NullableSourceIntoNotNullTarget_IsNullabilityMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("ID", "int", "No", "false"));
        var schema = Schema(Src("ID", CanonicalType.Int32, "int", nullable: true));

        var facts = await h.ProbeAsync(Table("ID"), schema);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_column_nullability_mismatch", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("ID", mismatch.ColumnName);
        Assert.Equal("NULL", mismatch.Expected);
        Assert.Equal("NOT NULL", mismatch.Actual);
        Assert.Null(facts.WritePrivilegeVerified);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_KeyOrderMismatch_ReportsExpectedAndActualPrefixes()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("TENANT", "int", "No", "UNI"),
            Column("ID", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "TENANT", "QTY") with { PrimaryKeys = ["ID", "TENANT"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        Assert.Empty(facts.MissingColumns);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("ID", mismatch.ColumnName);
        Assert.Equal("target_key_order_mismatch", mismatch.Code);
        Assert.Equal("ID,TENANT", mismatch.Expected);
        Assert.Equal("TENANT,ID", mismatch.Actual);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_MissingPrimaryKeyColumn_IsKeyOrderMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(
            Column("ID", "int", "No", "UNI"),
            Column("QTY", "int", "Yes", "false"));
        var table = Table("ID", "QTY") with { PrimaryKeys = ["ID", "TENANT"] };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_key_order_mismatch", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("TENANT", mismatch.ColumnName);
        Assert.Equal("ID,TENANT", mismatch.Expected);
        Assert.Equal("ID", mismatch.Actual);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_TargetKeyPrefixMayHaveExtraTrailingKeyColumns()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "UNI"),
                Column("TENANT", "int", "No", "UNI"),
                Column("PART_DT", "date", "No", "DUP"),
                Column("QTY", "int", "Yes", "false"))
            : ShowCreate(
                "CREATE TABLE `demo` (`ID` int, `TENANT` int, `PART_DT` date, `QTY` int) ENGINE=OLAP " +
                "UNIQUE KEY(`ID`, `TENANT`, `PART_DT`) AUTO PARTITION BY RANGE " +
                "(date_trunc(`PART_DT`, 'day')) () DISTRIBUTED BY HASH(`ID`) BUCKETS 1");
        var table = Table("ID", "TENANT", "PART_DT", "QTY") with
        {
            PrimaryKeys = ["ID", "TENANT"],
            PartitionColumn = "PART_DT"
        };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Empty(facts.SchemaMismatches);
        Assert.True(facts.PartitioningCompatible);
        Assert.Equal("PART_DT", facts.PartitionColumn);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Equal(2, h.Sql.Statements.Count);
        h.AssertReadOnly();
    }

    [Theory]
    [InlineData("varchar(19)", TargetReadinessState.SchemaMismatch, "target_column_capacity_insufficient")]
    [InlineData("varchar(20)", TargetReadinessState.Ready, "target_ready")]
    [InlineData("char(19)", TargetReadinessState.SchemaMismatch, "target_column_capacity_insufficient")]
    [InlineData("string", TargetReadinessState.Ready, "target_ready")]
    [InlineData("text", TargetReadinessState.Ready, "target_ready")]
    public async Task Probe_CharacterCapacity_ComparesMaxLength_AndTreatsStringTextAsUnbounded(
        string targetType,
        TargetReadinessState expectedState,
        string expectedCode)
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("NAME", targetType, "Yes", "false"));
        var schema = Schema(Src("NAME", CanonicalType.String, "VARCHAR2", nullable: true, maxLength: 20));

        var facts = await h.ProbeAsync(Table("NAME"), schema);

        Assert.Equal(expectedState, facts.State);
        Assert.Equal(expectedCode, facts.Code);
        if (expectedState == TargetReadinessState.SchemaMismatch)
        {
            var mismatch = Assert.Single(facts.SchemaMismatches);
            Assert.Equal("target_column_capacity_insufficient", mismatch.Code);
            Assert.Equal("NAME", mismatch.ColumnName);
        }
        else
        {
            Assert.Empty(facts.SchemaMismatches);
            Assert.Null(facts.WritePrivilegeVerified);
        }

        h.AssertReadOnly();
    }

    [Theory]
    [InlineData("decimal(10,4)", TargetReadinessState.SchemaMismatch, "target_column_capacity_insufficient")]
    [InlineData("decimal(17,4)", TargetReadinessState.SchemaMismatch, "target_column_capacity_insufficient")]
    [InlineData("decimal(18,2)", TargetReadinessState.SchemaMismatch, "target_column_capacity_insufficient")]
    [InlineData("decimal(18,4)", TargetReadinessState.Ready, "target_ready")]
    [InlineData("decimal(20,6)", TargetReadinessState.Ready, "target_ready")]
    [InlineData("float", TargetReadinessState.SchemaMismatch, "target_column_type_incompatible")]
    [InlineData("double", TargetReadinessState.SchemaMismatch, "target_column_type_incompatible")]
    public async Task Probe_DecimalPrecisionAndScale_DistinguishCapacityFromApproximateDowngrade(
        string targetType,
        TargetReadinessState expectedState,
        string expectedCode)
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("AMOUNT", targetType, "Yes", "false"));
        var schema = Schema(Src("AMOUNT", CanonicalType.Decimal, "NUMBER", nullable: true,
            precision: 18, scale: 4));

        var facts = await h.ProbeAsync(Table("AMOUNT"), schema);

        Assert.Equal(expectedState, facts.State);
        Assert.Equal(expectedCode, facts.Code);
        if (expectedState == TargetReadinessState.SchemaMismatch)
        {
            var mismatch = Assert.Single(facts.SchemaMismatches);
            Assert.Equal(expectedCode, mismatch.Code);
            Assert.Equal("AMOUNT", mismatch.ColumnName);
        }
        else
        {
            Assert.Empty(facts.SchemaMismatches);
            Assert.Null(facts.WritePrivilegeVerified);
        }

        h.AssertReadOnly();
    }

    [Theory]
    [InlineData(CanonicalType.Int64, "tinyint", TargetReadinessState.SchemaMismatch,
        "target_column_capacity_insufficient")]
    [InlineData(CanonicalType.Int64, "smallint", TargetReadinessState.SchemaMismatch,
        "target_column_capacity_insufficient")]
    [InlineData(CanonicalType.Int64, "int", TargetReadinessState.SchemaMismatch,
        "target_column_capacity_insufficient")]
    [InlineData(CanonicalType.Int32, "smallint", TargetReadinessState.SchemaMismatch,
        "target_column_capacity_insufficient")]
    [InlineData(CanonicalType.Int32, "int", TargetReadinessState.Ready, "target_ready")]
    [InlineData(CanonicalType.Int32, "bigint", TargetReadinessState.Ready, "target_ready")]
    [InlineData(CanonicalType.Int64, "bigint", TargetReadinessState.Ready, "target_ready")]
    [InlineData(CanonicalType.Int64, "largeint", TargetReadinessState.Ready, "target_ready")]
    public async Task Probe_IntegerWidth_UsesSourceCanonicalWidthAndAllowsOnlyLosslessTargets(
        CanonicalType sourceType,
        string targetType,
        TargetReadinessState expectedState,
        string expectedCode)
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("ID", targetType, "No", "false"));
        var schema = Schema(Src("ID", sourceType, sourceType.ToString(), nullable: false));

        var facts = await h.ProbeAsync(Table("ID"), schema);

        Assert.Equal(expectedState, facts.State);
        Assert.Equal(expectedCode, facts.Code);
        if (expectedState == TargetReadinessState.SchemaMismatch)
        {
            var mismatch = Assert.Single(facts.SchemaMismatches);
            Assert.Equal("target_column_capacity_insufficient", mismatch.Code);
            Assert.Equal("ID", mismatch.ColumnName);
        }
        else
        {
            Assert.Empty(facts.SchemaMismatches);
            Assert.Null(facts.WritePrivilegeVerified);
        }

        h.AssertReadOnly();
    }

    [Theory]
    [InlineData(CanonicalType.Date)]
    [InlineData(CanonicalType.DateTime)]
    public async Task Probe_TemporalSourceWrittenToIntegerTarget_IsTypeIncompatible(
        CanonicalType sourceType)
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("AT", "int", "Yes", "false"));
        var schema = Schema(Src("AT", sourceType, "TIMESTAMP", nullable: true));

        var facts = await h.ProbeAsync(Table("AT"), schema);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_column_type_incompatible", facts.Code);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("AT", mismatch.ColumnName);
        Assert.Equal("target_column_type_incompatible", mismatch.Code);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_PartitionColumnFoundInShowCreate_IsCompatible()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "false"),
                Column("PART_DT", "datetime", "No", "false"))
            : ShowCreate(
                "CREATE TABLE `demo` (`ID` int, `PART_DT` datetime) ENGINE=OLAP " +
                "DUPLICATE KEY(`ID`) AUTO PARTITION BY RANGE " +
                "(date_trunc(`PART_DT`, 'day')) () DISTRIBUTED BY HASH(`ID`) BUCKETS 1");
        var table = Table("ID", "PART_DT") with { PartitionColumn = "PART_DT" };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.True(facts.PartitioningCompatible);
        Assert.Equal("PART_DT", facts.PartitionColumn);
        Assert.Empty(facts.SchemaMismatches);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Equal(2, h.Sql.Statements.Count);
        Assert.Equal("DESC `ods`.`demo`", h.Sql.Statements[0].Sql);
        Assert.Equal("SHOW CREATE TABLE `ods`.`demo`", h.Sql.Statements[1].Sql);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_PartitionByDifferentColumn_IsPartitionMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "false"),
                Column("PART_DT", "datetime", "No", "false"),
                Column("OTHER", "date", "No", "false"))
            : ShowCreate(
                "CREATE TABLE `demo` (`ID` int, `PART_DT` datetime, `OTHER` date) ENGINE=OLAP " +
                "DUPLICATE KEY(`ID`) PARTITION BY (OTHER) DISTRIBUTED BY HASH(`ID`) BUCKETS 1");
        var table = Table("ID", "PART_DT", "OTHER") with { PartitionColumn = "PART_DT" };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_partition_mismatch", facts.Code);
        Assert.False(facts.PartitioningCompatible);
        Assert.Equal("PART_DT", facts.PartitionColumn);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("PART_DT", mismatch.ColumnName);
        Assert.Equal("target_partition_mismatch", mismatch.Code);
        Assert.Equal("OTHER", mismatch.Actual);
        Assert.Null(facts.WritePrivilegeVerified);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_CreateTableWithoutPartitionBy_IsPartitionMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(
                Column("ID", "int", "No", "false"),
                Column("PART_DT", "datetime", "No", "false"))
            : ShowCreate(
                "CREATE TABLE `demo` (`ID` int, `PART_DT` datetime) ENGINE=OLAP " +
                "DUPLICATE KEY(`ID`) DISTRIBUTED BY HASH(`ID`) BUCKETS 1");
        var table = Table("ID", "PART_DT") with { PartitionColumn = "PART_DT" };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_partition_mismatch", facts.Code);
        Assert.False(facts.PartitioningCompatible);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("target_partition_mismatch", mismatch.Code);
        Assert.Null(mismatch.Actual);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_MissingPartitionColumn_IsPartitionMismatch()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? Describe(Column("ID", "int", "No", "false"))
            : ShowCreate(
                "CREATE TABLE `demo` (`ID` int, `PART_DT` datetime) ENGINE=OLAP " +
                "DUPLICATE KEY(`ID`) PARTITION BY (`PART_DT`) DISTRIBUTED BY HASH(`ID`) BUCKETS 1");
        var table = Table("ID") with { PartitionColumn = "PART_DT" };

        var facts = await h.ProbeAsync(table);

        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal("target_partition_mismatch", facts.Code);
        Assert.False(facts.PartitioningCompatible);
        Assert.Equal("PART_DT", facts.PartitionColumn);
        Assert.Empty(facts.MissingColumns);
        var mismatch = Assert.Single(facts.SchemaMismatches);
        Assert.Equal("PART_DT", mismatch.ColumnName);
        Assert.Equal("target_partition_mismatch", mismatch.Code);
        Assert.Null(mismatch.Actual);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_PartitionShowCreateFailureDenialOrUnusableText_LeavesCompatibilityUnknown()
    {
        var unknownResponses = new DorisSqlQueryResult[]
        {
            Failure(DorisSqlFailureKind.PermissionDenied, 1142),
            new() { Rows = [] },
            ShowCreate("not a create-table statement")
        };

        foreach (var showResponse in unknownResponses)
        {
            using var h = new ProbeHarness();
            h.Sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                ? Describe(
                    Column("ID", "int", "No", "false"),
                    Column("PART_DT", "datetime", "No", "false"))
                : showResponse;
            var table = Table("ID", "PART_DT") with { PartitionColumn = "PART_DT" };

            var facts = await h.ProbeAsync(table);

            Assert.Equal(TargetReadinessState.Ready, facts.State);
            Assert.Equal("target_ready", facts.Code);
            Assert.Null(facts.PartitioningCompatible);
            Assert.Equal("PART_DT", facts.PartitionColumn);
            Assert.Empty(facts.SchemaMismatches);
            Assert.Null(facts.WritePrivilegeVerified);
            Assert.Equal(2, h.Sql.Statements.Count);
            h.AssertReadOnly();
        }
    }

    [Fact]
    public async Task Probe_WithoutConfiguredPartitionColumn_NeverInspectsShowCreate()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("ID", "int", "No", "false"));

        var facts = await h.ProbeAsync(Table("ID"));

        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Null(facts.PartitioningCompatible);
        Assert.Null(facts.PartitionColumn);
        Assert.Single(h.Sql.Statements);
        Assert.Equal("DESC `ods`.`demo`", h.Sql.Statements[0].Sql);
        h.AssertReadOnly();
    }

    [Fact]
    public async Task Probe_AcrossReadyFailureAndPartitionFlows_IssuesZeroHttpAndOnlyReadOnlySql()
    {
        var statements = new List<SqlStatement>();

        using (var ready = new ProbeHarness())
        {
            ready.Sql.Handler = _ => Describe(Column("ID", "int", "No", "false"));
            _ = await ready.ProbeAsync(Table("ID"));
            ready.AssertReadOnly();
            statements.AddRange(ready.Sql.Statements);
        }

        using (var missing = new ProbeHarness())
        {
            missing.Sql.Handler = _ => Failure(DorisSqlFailureKind.TableMissing, 1146);
            _ = await missing.ProbeAsync(Table("ID"));
            missing.AssertReadOnly();
            statements.AddRange(missing.Sql.Statements);
        }

        using (var partition = new ProbeHarness())
        {
            partition.Sql.Handler = statement =>
                statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                    ? Describe(
                        Column("ID", "int", "No", "false"),
                        Column("PART_DT", "datetime", "No", "false"))
                    : Failure(DorisSqlFailureKind.PermissionDenied, 1142);
            var table = Table("ID", "PART_DT") with { PartitionColumn = "PART_DT" };
            _ = await partition.ProbeAsync(table);
            partition.AssertReadOnly();
            statements.AddRange(partition.Sql.Statements);
        }

        Assert.Equal(3, statements.Count(statement =>
            statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)));
        Assert.Equal(1, statements.Count(statement =>
            statement.Sql.StartsWith("SHOW CREATE TABLE ", StringComparison.Ordinal)));
        Assert.Equal(4, statements.Count);
        Assert.DoesNotContain(statements, statement =>
            statement.Sql.Contains("INSERT", StringComparison.OrdinalIgnoreCase) ||
            statement.Sql.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase) ||
            statement.Sql.Contains("DELETE ", StringComparison.OrdinalIgnoreCase) ||
            statement.Sql.Contains("ALTER ", StringComparison.OrdinalIgnoreCase) ||
            statement.Sql.Contains("DROP ", StringComparison.OrdinalIgnoreCase) ||
            statement.Sql.Contains("TRUNCATE ", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WriteShowCreateTable_QuotesThroughNameGuard_AndRejectsInvalidIdentifiers()
    {
        var statement = DorisLoadSqlWriter.WriteShowCreateTable("ods", "demo");

        Assert.Equal("SHOW CREATE TABLE `ods`.`demo`", statement.Sql);
        Assert.Empty(statement.Parameters);
        Assert.Throws<NameGuardException>(() => DorisLoadSqlWriter.WriteShowCreateTable("ods", "bad-table"));
        Assert.Throws<NameGuardException>(() => DorisLoadSqlWriter.WriteShowCreateTable("bad-db", "demo"));
    }

    [Fact]
    public async Task BatchTargetReadinessBridge_DelegatesBuiltInAdapter_AndReturnsNullForLegacyPlugin()
    {
        using var h = new ProbeHarness();
        h.Sql.Handler = _ => Describe(Column("ID", "int", "No", "false"));
        var config = new LetheWakeConfig { Doris = h.Config };
        var table = Table("ID");
        Assert.IsAssignableFrom<ITargetReadinessProbe>(h.Sink);
        var registry = ConnectorRegistry.Create([], h.Sink);
        var provider = registry.Resolve("sink", BuiltInIds.Doris);

        var facts = await InvokeReadinessBridgeAsync(config, table, null, provider);

        Assert.NotNull(facts);
        Assert.Equal(TargetReadinessState.Ready, facts.State);
        Assert.Equal("target_ready", facts.Code);
        Assert.Null(facts.WritePrivilegeVerified);
        Assert.Single(h.Sql.Statements);

        var legacy = await InvokeReadinessBridgeAsync(config, table, null, new LegacyProvider());

        Assert.Null(legacy);
        Assert.Single(h.Sql.Statements);
        h.AssertReadOnly();
    }

    private static async Task<TargetReadinessFacts?> InvokeReadinessBridgeAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        TableSchema? expectedSchema,
        IProvider provider)
    {
        var batchTarget = typeof(RunCompressionResolver).Assembly
            .GetType("LetheWake.Core.Plugins.IBatchTarget") ??
            throw new InvalidOperationException("IBatchTarget missing");
        var method = batchTarget.GetMethod(
            "ProbeReadinessAsync",
            BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("IBatchTarget.ProbeReadinessAsync missing");
        var invoked = method.Invoke(
            null,
            new object?[] { config, table, expectedSchema, provider, CancellationToken.None });
        var task = invoked as Task<TargetReadinessFacts?> ??
            throw new InvalidOperationException("IBatchTarget.ProbeReadinessAsync did not return a facts task");
        return await task;
    }
}
