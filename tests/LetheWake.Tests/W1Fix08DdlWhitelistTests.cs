using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 08 independent cross-package counter-proof for P1-2 (07 fix): the DDL output boundary must
/// reject an invalid explicit TargetType, over-limit precision/scale, and an unconfirmed lossy
/// target BEFORE any SQL text is produced. Legal BIGINT and confirmed NUMBER(*,20) still work.
/// </summary>
public sealed class W1Fix08DdlWhitelistTests
{
    private static ColumnSchema Number(string name, int? precision, int? scale, bool nullable = true,
        bool isPrimaryKey = false) =>
        new(name, CanonicalType.Decimal, "NUMBER", nullable, precision, scale, IsPrimaryKey: isPrimaryKey);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "WORK_ORDER", columns, SchemaFingerprint.Compute("MES", "WORK_ORDER", columns));

    private static TableSyncConfig ConfigFor(TableSchema schema, string? partition = null) => new()
    {
        Name = "mes_work_order",
        SourceSchema = "MES",
        SourceTable = "WORK_ORDER",
        TargetTable = "ods_mes_work_order",
        Columns = schema.Columns.Select(column => column.Name).ToList(),
        PrimaryKeys = [schema.Columns[0].Name],
        PartitionColumn = partition
    };

    private static MappingResolutionReport Resolve(TableSchema schema, params MappingOverride[] overrides) =>
        NumericMappingDecisionResolver.Default.Resolve(schema, overrides.Length == 0 ? null : overrides, default);

    private static MappingResolutionReport WithTargetType(MappingResolutionReport report, string column,
        string targetType) => report with
    {
        Columns = report.Columns.Select(row =>
            string.Equals(row.Column.Name, column, StringComparison.Ordinal)
                ? row with { Decision = row.Decision! with { TargetType = targetType } }
                : row).ToArray()
    };

    [Fact]
    public void W1Fix08_Ddl_ExplicitInvalidTargetType_BlockedAndNoDdlReturned()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true));
        var config = ConfigFor(schema);
        var original = Resolve(schema);
        var baseline = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, original);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", baseline);

        var tampered = WithTargetType(original, "ORDER_ID", "INVALID_TEST_TYPE");
        string? ddl = null;

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, tampered);
        });

        Assert.Null(ddl);
        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Theory]
    [InlineData("DECIMAL(39, 2)")]
    [InlineData("VARCHAR(65534)")]
    [InlineData("DECIMAL(10, 12)")]
    [InlineData("BIGINT; DROP TABLE x")]
    public void W1Fix08_Ddl_OutOfRangeOrInjectionTargetType_IsBlockedByWhitelist(string targetType)
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = WithTargetType(Resolve(schema), "ORDER_ID", targetType);

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report));

        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
        Assert.DoesNotContain("DROP TABLE", error.Message);
    }

    [Fact]
    public void W1Fix08_Ddl_UnconfirmedLossyTarget_Blocked_ThenConfirmedOverridePasses()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true));
        var config = ConfigFor(schema);
        var original = Resolve(schema);
        var row = original.Columns.Single();
        var unconfirmed = WithTargetType(original, "ORDER_ID", "DECIMAL(9, 4)");

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, unconfirmed));
        Assert.Contains(MappingResolutionCodes.ConfirmationRequired, error.Message);
        Assert.Contains("ORDER_ID", error.Message);

        var confirmed = Resolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = "DECIMAL(9, 4)",
            Confirmed = true,
            Reason = "w1fix08 operator accepted narrower target"
        });
        Assert.True(MappingResolutionRules.IsDdlReady(schema, confirmed));
        Assert.Equal("BIGINT", row.Decision!.TargetType);

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, confirmed);
        Assert.Contains("`ORDER_ID` DECIMAL(9, 4) NOT NULL", ddl);
        Assert.DoesNotContain("BIGINT", ddl);
    }

    [Fact]
    public void W1Fix08_Ddl_NumberStar20_NeedsConfirmation_ThenConfirmedEmitsDecimal38()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true),
            Number("LEAK_RATE", null, 20));
        var config = ConfigFor(schema);
        var defaultReport = Resolve(schema);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, defaultReport.Columns[1].Status);

        var implicitError = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema));
        var explicitError = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, defaultReport));
        Assert.Contains("LEAK_RATE", implicitError.Message);
        Assert.Equal(implicitError.Message, explicitError.Message);

        var confirmed = Resolve(schema, new MappingOverride
        {
            SourceColumn = "LEAK_RATE",
            TargetType = "DECIMAL(38, 20)",
            Confirmed = true,
            Reason = "w1fix08 operator reviewed full value range"
        });
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, confirmed);
        Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", ddl);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", ddl);
    }

    [Fact]
    public void W1Fix08_Ddl_LegalBigInt_ImplicitAndExplicitProduceIdenticalBytes()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true));
        var config = ConfigFor(schema);

        var implicitDdl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema);
        var explicitDdl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, Resolve(schema));

        Assert.Equal(explicitDdl, implicitDdl);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", implicitDdl);
    }
}