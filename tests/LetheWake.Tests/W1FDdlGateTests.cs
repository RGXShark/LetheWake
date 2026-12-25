using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>W1-F: DDL generation is gated by the original-TableSchema MappingResolutionRules double-argument gate.</summary>
public sealed class W1FDdlGateTests
{
    private static ColumnSchema Number(string name, int? precision, int? scale, bool nullable = true) =>
        new(name, CanonicalType.Decimal, "NUMBER", nullable, precision, scale);

    private static ColumnSchema Date(string name) => new(name, CanonicalType.DateTime, "DATE", false);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint.Compute("MES", "ORDERS", columns));

    private static TableSyncConfig Config(string? partition = null) => new()
    {
        Name = "orders",
        SourceSchema = "MES",
        SourceTable = "ORDERS",
        TargetTable = "ods_orders",
        PrimaryKeys = ["ORDER_ID"],
        PartitionColumn = partition
    };

    private static MappingResolutionReport Resolve(TableSchema schema, params MappingOverride[] overrides) =>
        NumericMappingDecisionResolver.Default.Resolve(schema, overrides.Length == 0 ? null : overrides, default);

    [Fact]
    public void ReportOverload_UsesDecisionTargetTypes_AndEmitsTheLegacyKeywordOrdering()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, nullable: false),
            Number("QTY", 10, -2),
            Number("RATE", 5, 8),
            Date("CREATED"));
        var report = Resolve(schema);
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", Config("CREATED"), schema, report);

        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", ddl);
        Assert.Contains("`QTY` DECIMAL(12, 0) NULL", ddl);
        Assert.Contains("`RATE` DECIMAL(8, 8) NULL", ddl);
        Assert.Contains("`CREATED` DATETIME(6) NOT NULL", ddl);
        Assert.Contains("UNIQUE KEY(`ORDER_ID`, `CREATED`)", ddl);
        Assert.Contains("AUTO PARTITION BY RANGE (date_trunc(`CREATED`, 'day')) ()", ddl);
        Assert.EndsWith(");", ddl);
    }

    [Fact]
    public void ThreeArgumentOverload_RoutesThroughResolverAndGate_WithIdenticalBytes()
    {
        var schema = Schema(
            Number("ORDER_ID", 18, 0, nullable: false),
            Number("QTY", 18, 4),
            Date("CREATED"));
        var config = Config("CREATED");
        var report = Resolve(schema);

        var viaThreeArgs = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema);
        var viaReport = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report);

        Assert.Equal(viaReport, viaThreeArgs);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", viaThreeArgs);
        Assert.Contains("`QTY` DECIMAL(18, 4) NULL", viaThreeArgs);
    }

    [Fact]
    public void NeedsConfirmationReport_IsRejectedByBothDdlOverloads_AndNoDdlTextIsProduced()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false), Number("LEAK_RATE", null, 20), Date("CREATED"));
        var report = Resolve(schema);
        var config = Config("CREATED");

        var fromReport = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report));
        var fromDefaultResolve = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema));

        Assert.StartsWith(MappingResolutionCodes.NotDecided, fromReport.Message);
        Assert.Contains("LEAK_RATE", fromReport.Message);
        Assert.StartsWith(MappingResolutionCodes.NotDecided, fromDefaultResolve.Message);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void ConfirmLossyOverride_ThenDdlIsGeneratedFromTheConfirmedTargetType()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false), Number("LEAK_RATE", null, 20), Date("CREATED"));
        var config = Config("CREATED");
        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "LEAK_RATE",
            TargetType = "STRING",
            Confirmed = true,
            Reason = "exact decimal text plan"
        });

        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report);
        Assert.Contains("`LEAK_RATE` STRING NULL", ddl);
        Assert.DoesNotContain("DECIMAL(38, 20)", ddl);
    }

    [Fact]
    public void ReportFromDifferentSchema_IsRejectedByTheSchemaGate_NotTrusted()
    {
        var original = Schema(Number("ORDER_ID", 15, 0, nullable: false), Date("CREATED"));
        var other = Schema(Number("ORDER_ID", 16, 0, nullable: false), Date("CREATED"));
        var otherReport = Resolve(other);

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", Config("CREATED"), original, otherReport));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, error.Message);
        Assert.Contains(MappingResolutionCodes.SchemaMismatch, error.Message);
    }

    [Fact]
    public void NullReport_IsRejectedWithMappingNotDecided()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false), Date("CREATED"));
        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", Config("CREATED"), schema, null!));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, error.Message);
    }

    [Fact]
    public void ProjectionSubset_StillRequiresAndUsesTheFullSchemaReport()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, nullable: false),
            Number("QTY", 18, 4),
            Number("LEAK_RATE", null, 20),
            Date("CREATED"));
        var config = Config() with { Columns = ["ORDER_ID", "QTY"] };

        var blocked = Resolve(schema);
        Assert.Throws<InvalidOperationException>(() => DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, blocked));

        var confirmed = Resolve(schema, new MappingOverride
        {
            SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)", Confirmed = true, Reason = "reviewed"
        });
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, confirmed);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", ddl);
        Assert.Contains("`QTY` DECIMAL(18, 4) NULL", ddl);
        Assert.DoesNotContain("LEAK_RATE", ddl);
        Assert.DoesNotContain("CREATED", ddl);
    }

    [Fact]
    public void DdlForNumericMatrix_ContainsNoSilentlyTruncatedTypes()
    {
        var schema = Schema(
            Number("A", 5, 8),
            Number("B", 10, -2),
            Number("C", 38, 20),
            Number("D", 38, 0),
            Date("CREATED"));
        var report = Resolve(schema);
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", Config("CREATED") with { PrimaryKeys = ["A"] }, schema, report);

        Assert.Contains("`A` DECIMAL(8, 8) NOT NULL", ddl);
        Assert.Contains("`B` DECIMAL(12, 0) NULL", ddl);
        Assert.Contains("`C` DECIMAL(38, 20) NULL", ddl);
        Assert.Contains("`D` DECIMAL(38, 0) NULL", ddl);
    }

    [Fact]
    public void DdlGateRejects_BlockedUnknownNativeTypeColumns()
    {
        var schema = Schema(
            new ColumnSchema("GEO", CanonicalType.String, "SDO_GEOMETRY", true),
            Date("CREATED"));
        var report = Resolve(schema);
        Assert.Equal(MappingResolutionStatus.Blocked, report.Columns[0].Status);
        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", Config("CREATED"), schema, report));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, error.Message);
        Assert.Contains("GEO", error.Message);
    }

    [Fact]
    public void DdlGeneratedFromReport_EqualsTheLegacyDdlForTheExistingFidelitySchema()
    {
        ColumnSchema[] columns =
        [
            new("ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
            new("CREATED", CanonicalType.DateTime, "DATE", false),
            new("QTY", CanonicalType.Decimal, "NUMBER", true, 18, 2),
            new("NOTE", CanonicalType.String, "VARCHAR2", true, MaxLength: 50)
        ];
        var schema = Schema(columns);
        var config = new TableSyncConfig
        {
            Name = "orders", SourceSchema = "MES", SourceTable = "ORDERS", TargetTable = "ods_orders",
            Columns = ["ID", "CREATED", "QTY", "NOTE"], PrimaryKeys = ["ID"], PartitionColumn = "CREATED"
        };

        var report = Resolve(schema);
        var generated = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report);

        Assert.Contains("`ID` BIGINT NOT NULL", generated);
        Assert.Contains("`CREATED` DATETIME(6) NOT NULL", generated);
        Assert.Contains("`QTY` DECIMAL(18, 2) NULL", generated);
        Assert.Contains("`NOTE` VARCHAR(100) NULL", generated);
        Assert.Contains("UNIQUE KEY(`ID`, `CREATED`)", generated);
    }
}