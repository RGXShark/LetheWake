using System.Text;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix 07 (P1-2): the final DDL output boundary whitelists and normalizes every target type
/// through DorisTargetTypes and rejects invalid, over-limit, unconfirmed-lossy or source-conflicting
/// decisions before any CREATE TABLE text is produced.
/// </summary>
public sealed class W1Fix07DdlTypeBoundaryTests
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
        string targetType) =>
        WithDecision(report, column, decision => decision with { TargetType = targetType });

    private static MappingResolutionReport WithDecision(MappingResolutionReport report, string column,
        Func<MappingDecision, MappingDecision> change) => report with
    {
        Columns = report.Columns.Select(row =>
            string.Equals(row.Column.Name, column, StringComparison.Ordinal)
                ? row with { Decision = change(row.Decision!) }
                : row).ToArray()
    };

    [Fact]
    public void ExplicitReport_WithTamperedTargetType_IsBlockedBeforeDdl()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true));
        var config = ConfigFor(schema);
        var original = Resolve(schema);
        var row = Assert.Single(original.Columns);
        Assert.NotNull(row.Decision);
        Assert.Equal("BIGINT", row.Decision!.TargetType);

        var baseline = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, original);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", baseline);

        var report = WithTargetType(original, "ORDER_ID", "INVALID_TEST_TYPE");

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report));
        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Theory]
    [InlineData("INVALID_TEST_TYPE")]
    [InlineData("UNKNOWN_DORIS_TYPE")]
    [InlineData("DROP TABLE x")]
    [InlineData("BIGINT; DROP TABLE x")]
    [InlineData("BIGINT) --")]
    [InlineData("BIGINT -- comment")]
    [InlineData("BIGINT\nDROP TABLE x")]
    [InlineData("BIGINT\u0000")]
    [InlineData("/* comment */ BIGINT")]
    [InlineData("DECIMAL(10, 0); DROP TABLE x")]
    [InlineData("DECIMAL(10, 0))")]
    [InlineData("VARCHAR(64) UNION SELECT 1")]
    [InlineData("INTEGER(10)")]
    [InlineData("DOUBLE(5)")]
    [InlineData("STRING(10)")]
    [InlineData("VARCHAR")]
    [InlineData("BIGINT, BIGINT")]
    [InlineData("BIGINT/*x*/")]
    public void ExplicitReport_InvalidTargetType_IsBlockedByWhitelist_WithColumnAndCode(string targetType)
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = WithTargetType(Resolve(schema), "ORDER_ID", targetType);

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report));

        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
        Assert.DoesNotContain("DROP TABLE", error.Message);
    }

    [Theory]
    [InlineData("DECIMAL(39,0)")]
    [InlineData("DECIMAL(39, 2)")]
    [InlineData("DECIMAL(10,12)")]
    [InlineData("DECIMAL(0,0)")]
    [InlineData("DECIMAL(38,39)")]
    [InlineData("DECIMAL(-1,0)")]
    [InlineData("DECIMAL(10,-1)")]
    [InlineData("DATETIME(7)")]
    [InlineData("DATETIME(-1)")]
    [InlineData("VARCHAR(0)")]
    [InlineData("VARCHAR(65534)")]
    [InlineData("VARCHAR(10.5)")]
    [InlineData("DECIMAL(10.5,0)")]
    public void OutOfRangePrecisionScaleAndLength_AreBlockedByTheWhitelist(string targetType)
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = WithTargetType(Resolve(schema), "ORDER_ID", targetType);

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report));

        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void BlankTargetType_IsRejectedByTheWhitelist_AndByTheDdlGate(string targetType)
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var original = Resolve(schema);
        var decision = original.Columns.Single().Decision! with { TargetType = targetType };

        var direct = Assert.Throws<InvalidOperationException>(() =>
            DdlTypeValidator.ValidateAndNormalize(schema, [decision]));
        Assert.Contains(NumericMappingCodes.InvalidTargetType, direct.Message);
        Assert.Contains("ORDER_ID", direct.Message);

        var report = WithTargetType(original, "ORDER_ID", targetType);
        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Theory]
    [InlineData("INT")]
    [InlineData("DECIMAL(15, 0)")]
    [InlineData("DOUBLE")]
    [InlineData("STRING")]
    public void TamperedTarget_ThatDiffersFromLosslessBaseline_WithoutConfirmation_IsRejected(string targetType)
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = WithTargetType(Resolve(schema), "ORDER_ID", targetType);

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report));

        Assert.Contains(MappingResolutionCodes.ConfirmationRequired, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Fact]
    public void TamperedTarget_WithConfirmedRuleAndReasonButIsLossyFalse_IsADeclaredSourceConflict()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var row = Assert.Single(Resolve(schema).Columns);
        var decision = row.Decision! with
        {
            TargetType = "DECIMAL(9, 4)",
            RuleSource = MappingRuleSource.Confirmed,
            ConfirmationReason = "reviewed",
            IsLossy = false
        };
        var report = WithDecision(Resolve(schema), "ORDER_ID", _ => decision);

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report));

        Assert.Contains(DdlTypeValidationCodes.SourceSemanticConflict, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Fact]
    public void TamperedLossyFlag_WithoutConfirmedRuleAndReason_IsRejectedByTheW0Gate()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = WithDecision(Resolve(schema), "ORDER_ID",
            decision => decision with { TargetType = "INT", IsLossy = true });

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report));

        Assert.StartsWith(MappingResolutionCodes.NotDecided, error.Message);
        Assert.Contains(MappingResolutionCodes.ConfirmationRequired, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Fact]
    public void TamperedTargetCanonicalType_ContradictingTheWhitelistedTarget_IsRejected()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = "DECIMAL(9, 4)",
            Confirmed = true,
            Reason = "operator accepted narrower target"
        });
        var row = report.Columns.Single();
        var tampered = report with
        {
            Columns =
            [
                row with
                {
                    Decision = row.Decision! with { TargetCanonicalType = CanonicalType.Double }
                }
            ]
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, tampered));

        Assert.Contains(DdlTypeValidationCodes.TargetCanonicalMismatch, error.Message);
        Assert.Contains("ORDER_ID", error.Message);
    }

    [Fact]
    public void ErrorMessage_NamesTheColumnAndCode_ButNeverEchoesReasonOrRowValues()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = "DECIMAL(9, 4)",
            Confirmed = true,
            Reason = "confidential_operator_note SECRET_ROW_VALUE_42"
        });
        var tampered = WithTargetType(report, "ORDER_ID", "INVALID_TEST_TYPE SECRET_ROW_VALUE_42");

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, tampered));

        Assert.Contains("ORDER_ID", error.Message);
        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
        Assert.DoesNotContain("confidential_operator_note", error.Message);
        Assert.DoesNotContain("SECRET_ROW_VALUE_42", error.Message);
    }

    [Fact]
    public void InvalidTargetOnTheLastColumn_BlocksTheWholeDdl_NotJustAPrefix()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, isPrimaryKey: true),
            Number("QTY", 18, 2),
            Number("STATUS", 15, 0));
        var report = WithTargetType(Resolve(schema), "STATUS", "INVALID_TEST_TYPE");
        string? ddl = null;

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report);
        });

        Assert.Null(ddl);
        Assert.Contains("STATUS", error.Message);
        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
    }

    [Fact]
    public void ConfirmedOverrides_AreStillEmitted_AndTheDdlUsesTheNormalizedSpelling()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true),
            Number("LEAK_RATE", null, 20));
        var report = Resolve(schema,
            new MappingOverride
            {
                SourceColumn = "LEAK_RATE",
                TargetType = "DECIMAL(38, 20)",
                Confirmed = true,
                Reason = "operator reviewed value range"
            },
            new MappingOverride
            {
                SourceColumn = "ORDER_ID",
                TargetType = "decimal(9,4)",
                Confirmed = true,
                Reason = "operator accepted narrower target"
            });
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report);

        Assert.Contains("`ORDER_ID` DECIMAL(9, 4) NOT NULL", ddl);
        Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", ddl);
    }

    [Fact]
    public void ValidateAndNormalize_ReplacesNonCanonicalTextWithCanonicalWhitelistSpelling()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true));
        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = "DECIMAL(9, 4)",
            Confirmed = true,
            Reason = "operator accepted narrower target"
        });
        var decision = report.Columns.Single().Decision!;
        var tampered = decision with { TargetType = " decimal ( 9 , 4 ) " };

        var normalized = DdlTypeValidator.ValidateAndNormalize(schema, [tampered]);

        Assert.Equal("DECIMAL(9, 4)", normalized[0].TargetType);
        Assert.Equal(" decimal ( 9 , 4 ) ", tampered.TargetType);
        Assert.Equal(tampered.Fingerprint, normalized[0].Fingerprint);

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema,
            WithTargetType(report, "ORDER_ID", tampered.TargetType));
        Assert.Contains("`ORDER_ID` DECIMAL(9, 4) NOT NULL", ddl);
        Assert.DoesNotContain("decimal (", ddl);
    }

    [Fact]
    public void ConfirmedDecision_ForTheLosslessBaseline_IsStillAccepted()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = "BIGINT",
            Confirmed = true,
            Reason = "verified lossless target"
        });
        var row = report.Columns.Single();
        Assert.Equal(MappingRuleSource.Confirmed, row.Decision!.RuleSource);
        Assert.False(row.Decision.IsLossy);

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", ddl);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(15)]
    [InlineData(18)]
    public void NumberWithoutFraction_UpTo18Digits_StillMapsToBigInt(int precision)
    {
        var schema = Schema(Number("ORDER_ID", precision, 0, isPrimaryKey: true));
        var config = ConfigFor(schema);

        var viaThreeArgs = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema);
        var viaReport = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, Resolve(schema));

        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", viaThreeArgs);
        Assert.Equal(viaReport, viaThreeArgs);
    }

    [Fact]
    public void BothEntryPoints_RejectTheSameUndecidedSchema_WithIdenticalGateFailure()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, isPrimaryKey: true),
            Number("LEAK_RATE", null, 20));
        var config = ConfigFor(schema);
        var explicitReport = Resolve(schema);

        var explicitError = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, explicitReport));
        var implicitError = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema));

        Assert.StartsWith(MappingResolutionCodes.NotDecided, explicitError.Message);
        Assert.Equal(explicitError.Message, implicitError.Message);
        Assert.Contains("LEAK_RATE", implicitError.Message);
    }

    [Fact]
    public void BothEntryPoints_ProduceIdenticalBytes_ForAValidSchema()
    {
        var schema = Schema(
            Number("ORDER_ID", 18, 0, nullable: false, isPrimaryKey: true),
            Number("QTY", 18, 4),
            new ColumnSchema("CREATED", CanonicalType.DateTime, "DATE", false));
        var config = ConfigFor(schema, partition: "CREATED");
        var report = Resolve(schema);

        var implicitDdl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema);
        var explicitDdl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report);

        Assert.Equal(explicitDdl, implicitDdl);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", implicitDdl);
        Assert.Contains("`QTY` DECIMAL(18, 4) NULL", implicitDdl);
        Assert.Contains("`CREATED` DATETIME(6) NOT NULL", implicitDdl);
    }

    [Fact]
    public void NumberWithUnconstrainedPrecision_NeedsConfirmation_ThenConfirmedOverrideEmitsDecimal38()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true),
            Number("LEAK_RATE", null, 20));
        var config = ConfigFor(schema);

        var defaultReport = Resolve(schema);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, defaultReport.Columns[1].Status);
        Assert.Throws<InvalidOperationException>(() => DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema));
        Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, defaultReport));

        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "LEAK_RATE",
            TargetType = "DECIMAL(38, 20)",
            Confirmed = true,
            Reason = "operator reviewed value range"
        });
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report);
        Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", ddl);
    }

    [Fact]
    public void NullPrecisionOrScale_StaysNeedsConfirmation_UntilExplicitlyConfirmed()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, nullable: false, isPrimaryKey: true),
            Number("NO_SCALE", 15, null),
            Number("LEAK_RATE", null, 20),
            Number("UNCONSTRAINED", null, null));
        var config = ConfigFor(schema);
        var defaultReport = Resolve(schema);

        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, defaultReport.Columns[1].Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, defaultReport.Columns[2].Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, defaultReport.Columns[3].Status);
        var blocked = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, defaultReport));
        Assert.Contains("NO_SCALE", blocked.Message);

        var report = Resolve(schema,
            new MappingOverride
            {
                SourceColumn = "NO_SCALE", TargetType = "DECIMAL(15, 0)", Confirmed = true,
                Reason = "operator confirmed scale zero"
            },
            new MappingOverride
            {
                SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)", Confirmed = true,
                Reason = "operator reviewed value range"
            },
            new MappingOverride
            {
                SourceColumn = "UNCONSTRAINED", TargetType = "STRING", Confirmed = true,
                Reason = "exact decimal text plan"
            });
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report);
        Assert.Contains("`NO_SCALE` DECIMAL(15, 0) NULL", ddl);
        Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", ddl);
        Assert.Contains("`UNCONSTRAINED` STRING NULL", ddl);
        Assert.Equal(15, report.Columns[1].Column.Precision);
        Assert.Null(report.Columns[1].Column.Scale);
        Assert.Null(report.Columns[2].Column.Precision);
    }

    [Fact]
    public void F5ConfirmedOverrides_AllNineColumns_AreEmittedInSchemaOrder_WithAllThreeAnomaliesListed()
    {
        ColumnSchema[] columns =
        [
            Number("ORDER_ID", 15, 0),
            Number("LINE_NO", 3, 0),
            Number("UNIT_PRICE", 12, 4),
            Number("AMOUNT", 18, 2),
            Number("TAX_RATE", 5, 8),
            Number("QTY", 10, -2),
            Number("LEAK_RATE", null, 20),
            Number("CONFIRM_TRANS_RRN", null, null),
            Number("INV_CLEAN_VERSION", null, null)
        ];
        var schema = Schema(columns);
        var config = ConfigFor(schema);

        var defaultReport = Resolve(schema);
        Assert.Equal(9, defaultReport.Columns.Count);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, defaultReport));
        Assert.Throws<InvalidOperationException>(() => DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema));
        Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, defaultReport));

        var report = Resolve(schema,
            new MappingOverride
            {
                SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)", Confirmed = true,
                Reason = "operator reviewed value range"
            },
            new MappingOverride
            {
                SourceColumn = "CONFIRM_TRANS_RRN", TargetType = "STRING", Confirmed = true,
                Reason = "exact decimal text plan"
            },
            new MappingOverride
            {
                SourceColumn = "INV_CLEAN_VERSION", TargetType = "DECIMAL(38, 0)", Confirmed = true,
                Reason = "operator reviewed value range"
            });
        Assert.Equal(9, report.Columns.Count);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report);
        string[] expected =
        [
            "`ORDER_ID` BIGINT NOT NULL",
            "`LINE_NO` INT NULL",
            "`UNIT_PRICE` DECIMAL(12, 4) NULL",
            "`AMOUNT` DECIMAL(18, 2) NULL",
            "`TAX_RATE` DECIMAL(8, 8) NULL",
            "`QTY` DECIMAL(12, 0) NULL",
            "`LEAK_RATE` DECIMAL(38, 20) NULL",
            "`CONFIRM_TRANS_RRN` STRING NULL",
            "`INV_CLEAN_VERSION` DECIMAL(38, 0) NULL"
        ];
        var positions = expected.Select(fragment => ddl.IndexOf(fragment, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, position => Assert.True(position >= 0, $"missing column fragment; ddl:\n{ddl}"));
        Assert.Equal(positions.OrderBy(position => position), positions);
        Assert.Equal(9, ddl.Split('\n').Count(line => line.TrimStart().StartsWith('`')));
    }

    [Theory]
    [InlineData("DECIMAL(38, 38)")]
    [InlineData("VARCHAR(65533)")]
    [InlineData("VARCHAR(1)")]
    [InlineData("DATETIME(0)")]
    [InlineData("DATETIME(6)")]
    [InlineData("DECIMAL(1, 0)")]
    public void ConfirmedOverride_ToAWhitelistedBoundaryType_IsAccepted(string targetType)
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = targetType,
            Confirmed = true,
            Reason = "operator confirmed boundary target"
        });
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.True(DorisTargetTypes.TryParse(targetType, out var parsed));

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report);

        Assert.Contains($"`ORDER_ID` {parsed.Text} NOT NULL", ddl);
    }

    [Fact]
    public void ResolvedDecisions_AlreadyUseTheCanonicalDorisTargetTypesSpelling()
    {
        ColumnSchema[] columns =
        [
            Number("ORDER_ID", 18, 0, nullable: false, isPrimaryKey: true),
            new("LINE_NO", CanonicalType.Int32, "INT", true),
            new("SCORE", CanonicalType.Double, "BINARY_DOUBLE", true),
            new("ACTIVE", CanonicalType.Boolean, "BIT", true),
            new("DAY", CanonicalType.Date, "DATE", true),
            new("CREATED", CanonicalType.DateTime, "DATE", false),
            new("RAW_BODY", CanonicalType.Binary, "BLOB", true),
            new("NOTE", CanonicalType.String, "VARCHAR2", true, MaxLength: 50)
        ];
        var schema = Schema(columns);
        var report = Resolve(schema);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema, report);

        var normalized = DdlTypeValidator.ValidateAndNormalize(schema, decisions);

        Assert.Equal(decisions.Select(decision => decision.TargetType), normalized.Select(decision => decision.TargetType));
        Assert.All(normalized, decision => Assert.True(DorisTargetTypes.TryParse(decision.TargetType, out _)));
        Assert.Null(DorisTargetDiagnostics.CompareStructure(normalized,
            normalized.Select(decision => new DorisTargetColumn(decision.SourceColumn, decision.TargetType)).ToArray()));

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report);
        Assert.Contains("`LINE_NO` INT NULL", ddl);
        Assert.Contains("`SCORE` DOUBLE NULL", ddl);
        Assert.Contains("`ACTIVE` BOOLEAN NULL", ddl);
        Assert.Contains("`DAY` DATE NULL", ddl);
        Assert.Contains("`CREATED` DATETIME(6) NOT NULL", ddl);
        Assert.Contains("`RAW_BODY` STRING NULL", ddl);
        Assert.Contains("`NOTE` VARCHAR(100) NULL", ddl);
    }

    [Fact]
    public void NormalizedDdlType_IsTheSameGrammarTheEncoderEnforces()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var report = Resolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = "DECIMAL(9, 4)",
            Confirmed = true,
            Reason = "operator accepted narrower target"
        });
        var decisions = DdlTypeValidator.ValidateAndNormalize(schema,
            MappingResolutionRules.RequireDdlDecisions(schema, report));

        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", ConfigFor(schema), schema, report);
        Assert.Contains("`ORDER_ID` DECIMAL(9, 4) NOT NULL", ddl);

        using var encoder = new DorisRowEncoder();
        var error = Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord(["1234567890"]), decisions));
        Assert.Contains(NumericMappingCodes.ValueOutOfRange, error.Message);
        Assert.Equal(0, encoder.WrittenBytes);

        encoder.AppendRow(new RowRecord(["12345.67"]), decisions);
        Assert.Contains("12345.67", Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None)));
    }

    [Fact]
    public void ValidateAndNormalize_RejectsMisalignedDecisionLists()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0, isPrimaryKey: true));
        var decision = Resolve(schema).Columns.Single().Decision!;

        var tooFew = Assert.Throws<InvalidOperationException>(() =>
            DdlTypeValidator.ValidateAndNormalize(schema, []));
        Assert.Contains(DdlTypeValidationCodes.DecisionAlignment, tooFew.Message);

        var wrongName = Assert.Throws<InvalidOperationException>(() =>
            DdlTypeValidator.ValidateAndNormalize(schema, [decision with { SourceColumn = "OTHER" }]));
        Assert.Contains(DdlTypeValidationCodes.DecisionAlignment, wrongName.Message);
        Assert.Contains("ORDER_ID", wrongName.Message);

        var wrongMetadata = Assert.Throws<InvalidOperationException>(() =>
            DdlTypeValidator.ValidateAndNormalize(schema, [decision with { Precision = 16 }]));
        Assert.Contains(DdlTypeValidationCodes.DecisionAlignment, wrongMetadata.Message);
        Assert.Contains("ORDER_ID", wrongMetadata.Message);
    }

    [Fact]
    public void UnprojectedTamperedColumn_StillBlocksTheWholeDdl()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, isPrimaryKey: true),
            Number("QTY", 18, 2),
            Number("STATUS", 15, 0));
        var report = WithTargetType(Resolve(schema), "STATUS", "INVALID_TEST_TYPE");
        var config = ConfigFor(schema) with { Columns = ["ORDER_ID", "QTY"] };

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema, report));

        Assert.Contains("STATUS", error.Message);
        Assert.Contains(NumericMappingCodes.InvalidTargetType, error.Message);
    }
}
