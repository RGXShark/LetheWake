using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sources.MySql;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// MySQL regression gate: metadata query, SQL translation and lookback time increment stay exactly
/// as before. The optional capability probe is a conservative Unknown and never changes them.
/// </summary>
public sealed class W1EMySqlRegressionTests
{
    private static TableSyncConfig Table() => new()
    {
        Name = "wms_log",
        SourceSchema = "wms",
        SourceTable = "inventory_log",
        TargetTable = "ods_wms_inventory_log",
        Columns = ["id", "delta_qty", "update_time"],
        PrimaryKeys = ["id"],
        PartitionColumn = "create_time",
        ChecksumNumericColumn = "delta_qty"
    };

    [Fact]
    public void MySql_SelectTranslation_IsUnchanged_ForEverySplit()
    {
        var table = Table();

        Assert.Equal(
            "SELECT `id`, `delta_qty`, `update_time` FROM `wms`.`inventory_log`",
            MySqlSqlWriter.WriteSelect(table, new FullScanSplit("full_0")).Sql);

        Assert.Equal(
            "SELECT `id`, `delta_qty`, `update_time` FROM `wms`.`inventory_log` WHERE `id` >= @pk_start AND `id` <= @pk_end",
            MySqlSqlWriter.WriteSelect(table, new NumericRangeSplit("pk_0", "id", 100, 200)).Sql);

        var time = MySqlSqlWriter.WriteSelect(table,
            new TimeRangeSplit("time_0", "create_time",
                new DateTime(2026, 12, 1), new DateTime(2026, 12, 2)));
        Assert.Equal(
            "SELECT `id`, `delta_qty`, `update_time` FROM `wms`.`inventory_log` WHERE `create_time` >= @p_start AND `create_time` < @p_end",
            time.Sql);

        var incremental = MySqlSqlWriter.WriteSelect(table,
            new UpdateTimeSinceSplit("inc", "update_time", new DateTime(2026, 12, 1, 0, 0, 0)));
        Assert.Equal(
            "SELECT `id`, `delta_qty`, `update_time` FROM `wms`.`inventory_log` WHERE `update_time` >= @wm_since ORDER BY `update_time`",
            incremental.Sql);

        var preview = MySqlSqlWriter.WriteSelect(table, new PreviewLimitSplit("p0", 15));
        Assert.Equal(
            "SELECT `id`, `delta_qty`, `update_time` FROM `wms`.`inventory_log` LIMIT @row_limit",
            preview.Sql);
        Assert.Equal(15, preview.Parameters[0].Value);
    }

    [Fact]
    public void MySql_DescribeColumnsQuery_IsUnchanged()
    {
        var scoped = MySqlSqlWriter.WriteDescribeColumnsQuery("wms", "inventory_log");
        Assert.Contains("INFORMATION_SCHEMA.COLUMNS", scoped.Sql);
        Assert.Contains("NUMERIC_PRECISION", scoped.Sql);
        Assert.Contains("COALESCE(NUMERIC_SCALE, DATETIME_PRECISION)", scoped.Sql);
        Assert.Contains("COLUMN_TYPE", scoped.Sql);
        Assert.Contains("ORDER BY ORDINAL_POSITION", scoped.Sql);
        Assert.Equal("@schema_name", scoped.Parameters[0].Name);
        Assert.Equal("wms", scoped.Parameters[0].Value);
        Assert.Equal("inventory_log", scoped.Parameters[1].Value);

        var userScope = MySqlSqlWriter.WriteDescribeColumnsQuery(null, "inventory_log");
        Assert.Contains("TABLE_SCHEMA = DATABASE()", userScope.Sql);
        Assert.Single(userScope.Parameters);
    }

    [Fact]
    public void MySql_SourceTimeQueryAndNativeMap_AreUnchanged()
    {
        Assert.Equal("SELECT CURRENT_TIMESTAMP(6)", MySqlSqlWriter.WriteSourceTimeQuery().Sql);
        Assert.Equal(CanonicalType.Int32, MySqlSqlWriter.MapNativeType("int"));
        Assert.Equal(CanonicalType.Int64, MySqlSqlWriter.MapNativeType("bigint"));
        Assert.Equal(CanonicalType.Decimal, MySqlSqlWriter.MapNativeType("decimal"));
        Assert.Equal(CanonicalType.DateTime, MySqlSqlWriter.MapNativeType("datetime"));
        Assert.Equal(CanonicalType.String, MySqlSqlWriter.MapNativeType("varchar"));
    }

    [Fact]
    public void MySql_Lookback120TimeIncrement_IsUnchanged()
    {
        var table = Table() with { LookbackSeconds = 120 };
        var time = new DateTimeOffset(2026, 12, 10, 9, 10, 0, TimeSpan.FromHours(-6));
        var watermark = new SyncWatermark(time, null, DateTimeOffset.UtcNow);

        Assert.Equal(time.DateTime.AddSeconds(-120), SourceReadWindow.Since(table, watermark));

        var floor = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(floor.DateTime,
            SourceReadWindow.Since(table, watermark with { LastUpdateTime = DateTimeOffset.MinValue, InitialFloor = floor }));
    }

    [Fact]
    public async Task MySql_CapabilityProbe_IsConservativeUnknown_AndDoesNotChangeTimeIncrement()
    {
        var adapter = new MySqlSourceAdapter();
        Assert.IsAssignableFrom<ISourceCapabilityProbe>(adapter);

        var facts = await adapter.ProbeCapabilityFactsAsync(
            new SourceConnectionConfig { Kind = SourceKind.MySql }, new TableSyncConfig(), CancellationToken.None);

        Assert.Equal("mysql_capability_facts_unavailable", facts.BlockerCode);
        Assert.Equal(SourceDatabaseRole.Unknown, facts.TimeBoundary.DatabaseRole);
        Assert.Null(facts.TimeBoundary.SafeVisibleCommitBoundaryUtc);
        Assert.False(facts.Mlog.HasSequenceColumn);
        Assert.False(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Empty(facts.Mlog.UnclosedSequenceGaps);

        // The conservative probe does not touch the legacy lookback/current-timestamp path.
        var table = Table() with { LookbackSeconds = 120 };
        var time = new DateTimeOffset(2026, 12, 10, 9, 10, 0, TimeSpan.Zero);
        Assert.Equal(time.DateTime.AddSeconds(-120),
            SourceReadWindow.Since(table, new SyncWatermark(time, null, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public void MySql_OracleMlogStrategy_IsStillRejected()
    {
        var adapter = new MySqlSourceAdapter();
        var table = Table() with { IncrementalStrategy = IncrementalStrategy.OracleMlog };

        Assert.Throws<InvalidOperationException>(() => adapter.ReadIncrementalAsync(
            new SourceConnectionConfig { Kind = SourceKind.MySql }, table, null, CancellationToken.None));
    }
}