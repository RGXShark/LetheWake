using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

public sealed class W1BTargetProbeTests
{
    private static readonly string[] s_expected = ["ID", "QTY"];

    private static IReadOnlyDictionary<string, string?> Column(
        string name, string type = "int", string nullable = "Yes", string key = "false") =>
        W1BTestSupport.Row(("Field", name), ("Type", type), ("Null", nullable), ("Key", key));

    [Fact]
    public void T03_DescribeRowsWithExpectedColumns_IsReady()
    {
        var result = DorisTargetProbe.Evaluate(new DorisSqlQueryResult
        {
            Rows = [Column("ID", nullable: "No", key: "true"), Column("QTY")]
        }, s_expected);

        Assert.True(result.IsReady);
        Assert.False(result.BlocksWrite);
        Assert.Equal("target_ready", result.Code);
        Assert.Equal(DorisTargetProbeState.Ready, result.State);
        Assert.Equal(2, result.Columns.Count);
        Assert.False(result.Columns[0].Nullable);
        Assert.True(result.Columns[1].Nullable);
        Assert.Equal("true", result.Columns[0].Key);
        Assert.Equal("int", result.Columns[0].DataType);
        Assert.Empty(result.MissingColumns);
    }

    [Fact]
    public void T03_MissingExpectedColumns_IsSchemaMismatchAndBlocks()
    {
        var result = DorisTargetProbe.Evaluate(new DorisSqlQueryResult
        {
            Rows = [Column("ID")]
        }, s_expected);

        Assert.Equal(DorisTargetProbeState.SchemaMismatch, result.State);
        Assert.Equal("target_columns_missing", result.Code);
        Assert.True(result.BlocksWrite);
        Assert.Equal(["QTY"], result.MissingColumns);
    }

    [Fact]
    public void T03_EmptyMetadata_IsMetadataUnavailable()
    {
        var result = DorisTargetProbe.Evaluate(new DorisSqlQueryResult { Rows = [] }, s_expected);

        Assert.Equal(DorisTargetProbeState.MetadataUnavailable, result.State);
        Assert.Equal("target_metadata_unavailable", result.Code);
        Assert.True(result.BlocksWrite);
    }

    [Theory]
    [InlineData(DorisSqlFailureKind.PermissionDenied, DorisTargetProbeState.PermissionDenied, "target_permission_denied")]
    [InlineData(DorisSqlFailureKind.AuthenticationFailed, DorisTargetProbeState.AuthenticationFailed, "target_authentication_failed")]
    [InlineData(DorisSqlFailureKind.TableMissing, DorisTargetProbeState.TableMissing, "target_table_missing")]
    [InlineData(DorisSqlFailureKind.DatabaseMissing, DorisTargetProbeState.DatabaseMissing, "target_database_missing")]
    [InlineData(DorisSqlFailureKind.ConnectionUnavailable, DorisTargetProbeState.ConnectionUnavailable, "target_connection_unavailable")]
    [InlineData(DorisSqlFailureKind.Timeout, DorisTargetProbeState.Timeout, "target_probe_timeout")]
    [InlineData(DorisSqlFailureKind.Unknown, DorisTargetProbeState.Unknown, "target_probe_failed")]
    public void T03_SqlFailures_AreClassifiedByRootCause(
        DorisSqlFailureKind failure, DorisTargetProbeState state, string code)
    {
        var result = DorisTargetProbe.Evaluate(new DorisSqlQueryResult
        {
            Failure = failure,
            MySqlErrorNumber = 1142
        }, s_expected);

        Assert.Equal(state, result.State);
        Assert.Equal(code, result.Code);
        Assert.True(result.BlocksWrite);
        Assert.Equal(1142, result.SqlErrorNumber);
    }

    [Theory]
    [InlineData(1146, DorisTargetProbeState.TableMissing)]
    [InlineData(1049, DorisTargetProbeState.DatabaseMissing)]
    [InlineData(1044, DorisTargetProbeState.PermissionDenied)]
    [InlineData(1142, DorisTargetProbeState.PermissionDenied)]
    [InlineData(1143, DorisTargetProbeState.PermissionDenied)]
    [InlineData(1045, DorisTargetProbeState.AuthenticationFailed)]
    [InlineData(2003, DorisTargetProbeState.ConnectionUnavailable)]
    [InlineData(99999, DorisTargetProbeState.Unknown)]
    public void T03_MySqlErrorNumbers_AreMappedConservatively(int number, DorisTargetProbeState state)
    {
        var failure = DorisSqlFailures.Classify(number);
        var result = DorisTargetProbe.FromFailure(failure, number);

        Assert.Equal(state, result.State);
        Assert.Equal(number, result.SqlErrorNumber);
    }

    [Fact]
    public async Task T03_SinkProbe_OnlyDescribes_AndIssuesZeroHttpRequests()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, "{}"));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows = [Column("ID", nullable: "No", key: "true"), Column("QTY")]
            }
        };
        using var sink = new DorisStreamLoadSink(http, sqlQuery: sql);

        var result = await sink.ProbeTargetAsync(W1BTestSupport.Sink(server.BaseUrl), W1BTestSupport.Table(), default);

        Assert.True(result.IsReady);
        Assert.Equal(0, server.RequestCount);
        var statement = Assert.Single(sql.Statements);
        Assert.Equal("DESC `ods`.`demo`", statement.Sql);
        Assert.Empty(statement.Parameters);
    }

    [Fact]
    public async Task T03_SinkProbe_MissingTable_BlocksBeforeAnyHttpRequest()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, "{}"));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.TableMissing,
                MySqlErrorNumber = 1146,
                ErrorCode = "sql_table_missing"
            }
        };
        using var sink = new DorisStreamLoadSink(http, sqlQuery: sql);

        var result = await sink.ProbeTargetAsync(W1BTestSupport.Sink(server.BaseUrl), W1BTestSupport.Table(), default);

        Assert.Equal(DorisTargetProbeState.TableMissing, result.State);
        Assert.Equal("target_table_missing", result.Code);
        Assert.True(result.BlocksWrite);
        Assert.Equal(0, server.RequestCount);
        Assert.Single(sql.Statements);
    }

    [Fact]
    public void T03_NewSqlWriters_QuoteIdentifiersAndBindLabel()
    {
        Assert.Equal("SHOW BACKENDS", DorisLoadSqlWriter.WriteShowBackends().Sql);

        var transaction = DorisLoadSqlWriter.WriteShowTransaction("ods", "batch_1");
        Assert.Equal("SHOW TRANSACTION FROM `ods` WHERE LABEL = @label", transaction.Sql);
        Assert.DoesNotContain("batch_1", transaction.Sql, StringComparison.Ordinal);
        Assert.Equal("batch_1", Assert.Single(transaction.Parameters).Value);
        Assert.Throws<NameGuardException>(() => DorisLoadSqlWriter.WriteShowTransaction("bad-db", "batch_1"));

        var describe = DorisLoadSqlWriter.WriteDescribeTable("ods", "demo");
        Assert.Equal("DESC `ods`.`demo`", describe.Sql);
        Assert.Throws<NameGuardException>(() => DorisLoadSqlWriter.WriteDescribeTable("ods", "bad-table"));
        Assert.Throws<NameGuardException>(() => DorisLoadSqlWriter.WriteDescribeTable("bad-db", "demo"));
    }
}
