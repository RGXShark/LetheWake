using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-02: one saved mapping decision is consumed by preflight, CREATE TABLE DDL, strict row
/// encoding, the real transfer pipeline and target readiness. All fixtures are synthetic and
/// offline; no database or network is contacted.
/// </summary>
public sealed class W302MappingExecutionTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified);

    private static ColumnSchema Number(string name, int? precision, int? scale, bool primaryKey = false) =>
        new(name, CanonicalType.Decimal, "NUMBER", Nullable: !primaryKey, precision, scale, IsPrimaryKey: primaryKey);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint.Compute("MES", "ORDERS", columns));

    private static TableSchema UnitExtSchema()
    {
        ColumnSchema[] columns =
        [
            Number("ORDER_ID", 15, 0, primaryKey: true),
            new("UPDATE_TIME", CanonicalType.DateTime, "DATE", Nullable: false),
            Number("LEAK_RATE", null, 20),
            Number("CONFIRM_TRANS_RRN", null, null),
            Number("INV_CLEAN_VERSION", null, null)
        ];
        return new TableSchema("MES", "UNIT_EXT", columns,
            SchemaFingerprint.Compute("MES", "UNIT_EXT", columns));
    }

    private static MappingOverride Confirmed(string column, string targetType) => new()
    {
        SourceColumn = column,
        TargetType = targetType,
        Confirmed = true,
        Reason = "w3-02 synthetic operator review"
    };

    private static List<MappingOverride> UnitExtOverrides() =>
    [
        Confirmed("LEAK_RATE", "DECIMAL(38, 20)"),
        Confirmed("CONFIRM_TRANS_RRN", "VARCHAR(128)"),
        Confirmed("INV_CLEAN_VERSION", "DECIMAL(38, 0)")
    ];

    private static TableSyncConfig UnitExtTable() => new()
    {
        Name = "unit_ext_sync",
        SourceName = "mes_oracle",
        SourceSchema = "MES",
        SourceTable = "UNIT_EXT",
        TargetTable = "ods_unit_ext",
        Columns = [],
        PrimaryKeys = ["ORDER_ID"],
        UpdateTimeColumn = "UPDATE_TIME",
        Initialization = InitializationMode.RequireFull,
        Parallelism = 1,
        WriteParallelism = 1,
        BatchRowCount = 1,
        MaxBatchBytes = 1024 * 1024,
        MappingOverrides = UnitExtOverrides()
    };

    [Fact]
    public void ResolveForTable_ProjectsInOrder_KeepsNullMetadata_AndAllStatusesVisible()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable() with
        {
            Columns = ["LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION", "ORDER_ID"],
            MappingOverrides =
            [
                Confirmed("LEAK_RATE", "DECIMAL(38,20)"),
                new MappingOverride
                {
                    SourceColumn = "CONFIRM_TRANS_RRN",
                    TargetType = "VARCHAR(128)",
                    Confirmed = false
                },
                Confirmed("INV_CLEAN_VERSION", "DECIMAL(39,0)")
            ]
        };

        var projected = MappingExecutionPolicy.ProjectSchema(schema, table);
        Assert.Equal(new[] { "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION", "ORDER_ID" },
            projected.Columns.Select(column => column.Name));
        Assert.Null(projected.Columns[0].Precision);
        Assert.Equal(20, projected.Columns[0].Scale!.Value);
        Assert.Null(projected.Columns[1].Precision);
        Assert.Null(projected.Columns[1].Scale);
        Assert.Equal(schema.Fingerprint, projected.Fingerprint);

        var report = MappingExecutionPolicy.ResolveForTable(schema, table);

        Assert.Equal(4, report.Columns.Count);
        Assert.Equal(projected.Columns, report.Columns.Select(column => column.Column));
        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[0].Status);
        Assert.Equal("DECIMAL(38, 20)", report.Columns[0].Decision!.TargetType);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, report.Columns[1].Status);
        Assert.Null(report.Columns[1].Decision);
        Assert.Equal(NumericMappingCodes.OverrideNotConfirmed,
            report.Columns[1].Candidate!.ConfirmationReason);
        Assert.Equal(MappingResolutionStatus.Blocked, report.Columns[2].Status);
        Assert.Equal(NumericMappingCodes.InvalidTargetType, report.Columns[2].BlockerCode);
        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[3].Status);
        Assert.Equal("BIGINT", report.Columns[3].Decision!.TargetType);
        Assert.False(MappingResolutionRules.IsDdlReady(projected, report));

        var gate = Assert.Throws<InvalidOperationException>(() =>
            MappingExecutionPolicy.RequireDecisionsForTable(schema, table));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, gate.Message);
        Assert.Contains("CONFIRM_TRANS_RRN", gate.Message);

        var unknown = table with
        {
            MappingOverrides = [Confirmed("DOES_NOT_EXIST", "VARCHAR(10)")]
        };
        var unknownError = Assert.Throws<ArgumentException>(() =>
            MappingExecutionPolicy.ResolveForTable(schema, unknown));
        Assert.Contains(MappingResolutionCodes.UnknownOverrideColumn, unknownError.Message);
    }

    [Fact]
    public void ResolveForTable_EmptyOverrides_PreservesDefaultNullPassThrough_OnProjectedSchema()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable() with
        {
            MappingOverrides = [],
            Columns = ["LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION", "ORDER_ID"]
        };
        var projected = MappingExecutionPolicy.ProjectSchema(schema, table);
        var expected = NumericMappingDecisionResolver.Default.Resolve(projected, null, CancellationToken.None);

        var actual = MappingExecutionPolicy.ResolveForTable(schema, table);

        Assert.Equal(expected.Columns.Count, actual.Columns.Count);
        for (var i = 0; i < expected.Columns.Count; i++)
        {
            Assert.Equal(expected.Columns[i].Column, actual.Columns[i].Column);
            Assert.Equal(expected.Columns[i].Status, actual.Columns[i].Status);
            Assert.Equal(expected.Columns[i].Decision, actual.Columns[i].Decision);
            Assert.Equal(expected.Columns[i].Candidate, actual.Columns[i].Candidate);
            Assert.Equal(expected.Columns[i].BlockerCode, actual.Columns[i].BlockerCode);
        }

        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, actual.Columns[0].Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, actual.Columns[1].Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, actual.Columns[2].Status);
        Assert.Equal(MappingResolutionStatus.Decided, actual.Columns[3].Status);
    }

    [Fact]
    public void RequireDecisionsForTable_DrivesCreateTableDdl_WithSavedOverrides()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable();

        var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema, table);
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", table, schema);

        Assert.Equal("BIGINT", decisions.Single(decision => decision.SourceColumn == "ORDER_ID").TargetType);
        Assert.Equal("DECIMAL(38, 20)", decisions.Single(decision => decision.SourceColumn == "LEAK_RATE").TargetType);
        Assert.Equal("VARCHAR(128)", decisions.Single(decision => decision.SourceColumn == "CONFIRM_TRANS_RRN").TargetType);
        Assert.Equal("DECIMAL(38, 0)", decisions.Single(decision => decision.SourceColumn == "INV_CLEAN_VERSION").TargetType);
        var losslessOrderId = decisions.Single(decision => decision.SourceColumn == "ORDER_ID");
        Assert.False(losslessOrderId.IsLossy);
        Assert.Equal(MappingRuleSource.NativeMetadata, losslessOrderId.RuleSource);
        var lossyLeakRate = decisions.Single(decision => decision.SourceColumn == "LEAK_RATE");
        Assert.True(lossyLeakRate.IsLossy);
        Assert.Equal(MappingRuleSource.Confirmed, lossyLeakRate.RuleSource);
        Assert.Equal("w3-02 synthetic operator review", lossyLeakRate.ConfirmationReason);
        Assert.Contains("`ORDER_ID` BIGINT NOT NULL", ddl);
        Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", ddl);
        Assert.Contains("`CONFIRM_TRANS_RRN` VARCHAR(128) NULL", ddl);
        Assert.Contains("`INV_CLEAN_VERSION` DECIMAL(38, 0) NULL", ddl);
        Assert.False(ddl.Contains("DOUBLE", StringComparison.OrdinalIgnoreCase));

        var unconfirmed = table with
        {
            MappingOverrides =
            [
                Confirmed("LEAK_RATE", "DECIMAL(38,20)") with { Confirmed = false },
                Confirmed("CONFIRM_TRANS_RRN", "VARCHAR(128)"),
                Confirmed("INV_CLEAN_VERSION", "DECIMAL(38,0)")
            ]
        };
        var blocked = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", unconfirmed, schema));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, blocked.Message);
        Assert.Contains("LEAK_RATE", blocked.Message);

        var invalid = table with
        {
            MappingOverrides = [Confirmed("LEAK_RATE", "DECIMAL(39,0)")]
        };
        Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", invalid, schema));

        var unknown = table with
        {
            MappingOverrides = [Confirmed("MISSING", "VARCHAR(10)")]
        };
        var unknownError = Assert.Throws<ArgumentException>(() =>
            DorisSqlWriter.WriteCreateTableDdl("ods_mfg", unknown, schema));
        Assert.Contains(MappingResolutionCodes.UnknownOverrideColumn, unknownError.Message);

        // The explicit projection is resolved first; a column outside the projection no longer
        // blocks a three-argument DDL when a saved override exists for the projected numeric set.
        var projected = table with
        {
            Columns = ["ORDER_ID", "LEAK_RATE"],
            MappingOverrides = [Confirmed("LEAK_RATE", "DECIMAL(38,20)")]
        };
        var projectedDdl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", projected, schema);
        Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", projectedDdl);
        Assert.DoesNotContain("CONFIRM_TRANS_RRN", projectedDdl);
    }

    [Fact]
    public void ConfirmedOverride_CanUseExplicitPrecisionAndScaleOnly()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable() with
        {
            Columns = ["ORDER_ID", "LEAK_RATE"],
            MappingOverrides =
            [
                new MappingOverride
                {
                    SourceColumn = "LEAK_RATE",
                    Precision = 38,
                    Scale = 20,
                    Confirmed = true,
                    Reason = "explicit precision/scale plan"
                }
            ]
        };
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", table, schema);
        Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", ddl);
        var decision = NumericMappingDecisionResolver.Default.Resolve(
            MappingExecutionPolicy.ProjectSchema(schema, table), table.MappingOverrides,
            CancellationToken.None).Columns.Single(column => column.Column.Name == "LEAK_RATE").Decision!;
        Assert.Equal(schema.Columns.Single(column => column.Name == "LEAK_RATE").Precision, decision.Precision);
        Assert.Equal(20, decision.Scale!.Value);
    }

    [Fact]
    public void StrategyAdvisor_PassesConfirmedOverrides_AndBlocksUnconfirmedInvalidUnknownAndStale()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable();
        var facts = new SourceCapabilityFacts
        {
            BlockerCode = "mysql_capability_facts_unavailable"
        };

        foreach (var operation in new[]
        {
            PreflightOperation.SyncFull,
            PreflightOperation.SyncIncremental,
            PreflightOperation.ScheduledSync,
            PreflightOperation.CreateTarget,
            PreflightOperation.RebuildPartition
        })
        {
            var checks = StrategyAdvisor.Evaluate(table, schema, facts, operation);
            Assert.DoesNotContain(checks, check => check.Code == StrategyAdvisor.NumericMappingUnresolvedCode);
        }

        var unconfirmed = table with
        {
            MappingOverrides =
            [
                Confirmed("LEAK_RATE", "DECIMAL(38,20)") with { Confirmed = false },
                Confirmed("CONFIRM_TRANS_RRN", "VARCHAR(128)"),
                Confirmed("INV_CLEAN_VERSION", "DECIMAL(38,0)")
            ]
        };
        foreach (var operation in new[]
        {
            PreflightOperation.SyncFull,
            PreflightOperation.SyncIncremental,
            PreflightOperation.ScheduledSync,
            PreflightOperation.CreateTarget,
            PreflightOperation.RebuildPartition
        })
        {
            var check = Assert.Single(
                StrategyAdvisor.Evaluate(unconfirmed, schema, null, operation),
                item => item.Code == StrategyAdvisor.NumericMappingUnresolvedCode);
            Assert.True(check.BlocksOperation);
            Assert.Equal(new[] { "LEAK_RATE" }, check.AffectedColumns);
        }

        var invalid = table with
        {
            MappingOverrides = [Confirmed("LEAK_RATE", "DECIMAL(39,0)")]
        };
        var invalidCheck = Assert.Single(
            StrategyAdvisor.Evaluate(invalid, schema, null, PreflightOperation.SyncIncremental),
            item => item.Code == StrategyAdvisor.NumericMappingUnresolvedCode);
        Assert.True(invalidCheck.BlocksOperation);

        var unknown = table with
        {
            MappingOverrides = [Confirmed("NOT_A_COLUMN", "VARCHAR(20)")]
        };
        var unknownCheck = Assert.Single(
            StrategyAdvisor.Evaluate(unknown, schema, null, PreflightOperation.CreateTarget),
            item => item.Code == StrategyAdvisor.NumericMappingUnresolvedCode);
        Assert.True(unknownCheck.BlocksOperation);
        Assert.Contains("NOT_A_COLUMN", unknownCheck.AffectedColumns);

        var staleProjection = table with { Columns = ["ORDER_ID", "MISSING_COLUMN"] };
        Assert.Throws<InvalidOperationException>(() =>
            StrategyAdvisor.Evaluate(staleProjection, schema, null, PreflightOperation.SyncFull));
    }

    [Fact]
    public void Encoder_UsesCanonicalDecimalText_ForNullNegativeScale38DigitsAndDeDe()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable();
        var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema, table);
        var wideDecimal = "123456789012345678.12345678901234567890";
        const string digits38 = "12345678901234567890123456789012345678";

        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");

            using var encoder = new DorisRowEncoder();
            encoder.AppendRow(new RowRecord(
            [
                9007199254740993L,
                Day,
                wideDecimal,
                "1.2345000E+5",
                digits38
            ]), decisions);
            encoder.AppendRow(new RowRecord(
            [
                2L,
                Day,
                null,
                digits38,
                "0"
            ]), decisions);
            var payload = Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
            var expected =
                "9007199254740993\u00012026-12-01 00:00:00.000000\u0001" + wideDecimal +
                "\u0001123450\u0001" + digits38 + "\u00010\u0002" +
                "2\u00012026-12-01 00:00:00.000000\u0001\\N\u0001" + digits38 + "\u00010\u00010\u0002";
            Assert.Equal(expected, payload);
            Assert.DoesNotContain("123456789012345678,", payload);

            using var negativeView = new DorisRowEncoder();
            negativeView.AppendRow(new RowRecord([1L, Day, "0", "1", "1"]), decisions);
            var before = negativeView.WrittenBytes;
            var overflow = Assert.Throws<InvalidDataException>(() =>
                negativeView.AppendRow(new RowRecord(
                [
                    1L, Day, "1E-21", "1", "1"
                ]), decisions));
            Assert.Contains(NumericMappingCodes.ValueScaleExceeded, overflow.Message);
            Assert.Equal(before, negativeView.WrittenBytes);

            var range = Assert.Throws<InvalidDataException>(() =>
                negativeView.AppendRow(new RowRecord(
                [
                    1L, Day, "1", "1", "123456789012345678901234567890123456789"
                ]), decisions));
            Assert.Contains(NumericMappingCodes.ValueOutOfRange, range.Message);
            Assert.Equal(before, negativeView.WrittenBytes);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    [Fact]
    public void Encoder_NegativeScale_UsesExactNormalizedDecimalText_AndBlocksFractionalValue()
    {
        var schema = Schema(Number("AMOUNT", 10, -2));
        var table = new TableSyncConfig
        {
            Name = "negative_scale",
            SourceTable = "T",
            TargetTable = "ods_t",
            MappingOverrides = []
        };
        var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema, table);
        Assert.Equal("DECIMAL(12, 0)", decisions.Single().TargetType);

        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord(["1.234E+5"]), decisions);
        Assert.Equal("123400\u00010\u0002",
            Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None)));

        var before = encoder.WrittenBytes;
        var fraction = Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord(["123400.01"]), decisions));
        Assert.Contains(NumericMappingCodes.ValueScaleExceeded, fraction.Message);
        Assert.Equal(before, encoder.WrittenBytes);

        var tooWide = Schema(Number("AMOUNT", 37, -2));
        var tooWideTable = new TableSyncConfig
        {
            Name = "negative_scale_overflow",
            SourceTable = "T",
            TargetTable = "ods_t",
            MappingOverrides = []
        };
        var report = MappingExecutionPolicy.ResolveForTable(tooWide, tooWideTable);
        var resolution = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, resolution.Status);
        Assert.Equal(NumericMappingCodes.NegativeScaleExceedsLimit,
            resolution.Candidate!.ConfirmationReason);
        Assert.Throws<InvalidOperationException>(() =>
            MappingExecutionPolicy.RequireDecisionsForTable(tooWide, tooWideTable));
    }

    [Fact]
    public void Encoder_VarcharLengthAndInvalidCandidate_AreBlockedWholeRow()
    {
        var schema = Schema(Number("WIDE", null, null));
        var table = new TableSyncConfig
        {
            Name = "varchar_mapping",
            SourceTable = "T",
            TargetTable = "ods_t",
            MappingOverrides = [Confirmed("WIDE", "VARCHAR(8)")]
        };
        var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema, table);
        Assert.Equal("VARCHAR(8)", Assert.Single(decisions).TargetType);

        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord(["1.2300E+4"]), decisions);
        Assert.Equal("12300\u00010\u0002",
            Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None)));

        var before = encoder.WrittenBytes;
        var tooLong = Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord(["123456789"]), decisions));
        Assert.Contains(NumericMappingCodes.ValueOutOfRange, tooLong.Message);
        Assert.Equal(before, encoder.WrittenBytes);

        var nonFinite = Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord(["NaN"]), decisions));
        Assert.Contains(NumericMappingCodes.NonFiniteValue, nonFinite.Message);
        Assert.Equal(before, encoder.WrittenBytes);

        var invalidDecision = Assert.Single(decisions) with { TargetType = "DROP TABLE" };
        using var guarded = new DorisRowEncoder();
        var invalid = Assert.Throws<InvalidOperationException>(() =>
            guarded.AppendRow(new RowRecord(["1"]), new[] { invalidDecision }));
        Assert.Contains(MappingResolutionCodes.InvalidDecision, invalid.Message);
        Assert.Equal(0, guarded.WrittenBytes);
    }

    [Fact]
    public void Encoder_UnconfirmedOrBlockedReport_BlocksBeforeWriting()
    {
        var schema = Schema(Number("LEAK_RATE", null, 20));
        var table = new TableSyncConfig
        {
            Name = "unconfirmed",
            SourceTable = "T",
            TargetTable = "ods_t",
            MappingOverrides = [Confirmed("LEAK_RATE", "DECIMAL(38,20)") with { Confirmed = false }]
        };
        var report = MappingExecutionPolicy.ResolveForTable(schema, table);
        using var encoder = new DorisRowEncoder();
        var error = Assert.Throws<InvalidOperationException>(() =>
            encoder.AppendRow(new RowRecord(["1.0"]), schema, report));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, error.Message);
        Assert.Contains("LEAK_RATE", error.Message);
        Assert.Equal(0, encoder.WrittenBytes);
    }

    private static IReadOnlyDictionary<string, string?> TargetRow(
        string name, string type, string nullable, string key) =>
        new Dictionary<string, string?>
        {
            ["Field"] = name,
            ["Type"] = type,
            ["Null"] = nullable,
            ["Key"] = key
        };

    private static DorisSqlQueryResult Describe(
        string leakRateType = "decimalv3(38,20)",
        string confirmType = "varchar(128)",
        string invType = "decimalv3(38,0)") => new()
    {
        Rows =
        [
            TargetRow("ORDER_ID", "bigint", "No", "true"),
            TargetRow("UPDATE_TIME", "datetimev2(6)", "No", "false"),
            TargetRow("LEAK_RATE", leakRateType, "Yes", "false"),
            TargetRow("CONFIRM_TRANS_RRN", confirmType, "Yes", "false"),
            TargetRow("INV_CLEAN_VERSION", invType, "Yes", "false")
        ]
    };

    [Fact]
    public void TargetReadiness_ComparesActualDescribedTypes_WithSavedMappingDecisions()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable();

        var ready = DorisTargetReadinessProbe.Evaluate(Describe(), table, schema, null);
        Assert.Equal(TargetReadinessState.Ready, ready.State);
        Assert.Equal("target_ready", ready.Code);
        Assert.Empty(ready.SchemaMismatches);

        var wrongDouble = DorisTargetReadinessProbe.Evaluate(
            Describe(leakRateType: "double"), table, schema, null);
        Assert.Equal(TargetReadinessState.SchemaMismatch, wrongDouble.State);
        var doubleMismatch = Assert.Single(wrongDouble.SchemaMismatches,
            mismatch => mismatch.ColumnName == "LEAK_RATE");
        Assert.Equal("target_column_type_incompatible", doubleMismatch.Code);
        Assert.Equal("DECIMAL(38,20)", doubleMismatch.Expected);
        Assert.Equal("DOUBLE", doubleMismatch.Actual);

        var narrowDecimal = DorisTargetReadinessProbe.Evaluate(
            Describe(leakRateType: "decimal(10,2)"), table, schema, null);
        Assert.Equal(TargetReadinessState.SchemaMismatch, narrowDecimal.State);
        var decimalMismatch = Assert.Single(narrowDecimal.SchemaMismatches,
            mismatch => mismatch.ColumnName == "LEAK_RATE");
        Assert.Equal("target_column_capacity_insufficient", decimalMismatch.Code);

        var wrongVarchar = DorisTargetReadinessProbe.Evaluate(
            Describe(confirmType: "double"), table, schema, null);
        Assert.Equal(TargetReadinessState.SchemaMismatch, wrongVarchar.State);
        var varcharMismatch = Assert.Single(wrongVarchar.SchemaMismatches,
            mismatch => mismatch.ColumnName == "CONFIRM_TRANS_RRN");
        Assert.Equal("target_column_type_incompatible", varcharMismatch.Code);
        Assert.Equal("VARCHAR(128)", varcharMismatch.Expected);

        var shortVarchar = DorisTargetReadinessProbe.Evaluate(
            Describe(confirmType: "varchar(64)"), table, schema, null);
        Assert.Equal(TargetReadinessState.SchemaMismatch, shortVarchar.State);
        Assert.Contains(shortVarchar.SchemaMismatches,
            mismatch => mismatch.ColumnName == "CONFIRM_TRANS_RRN" &&
                        mismatch.Code == "target_column_capacity_insufficient");
    }

    [Fact]
    public void TargetReadiness_UnconfirmedOrUnknownOverride_IsSchemaMismatchNotRawFallback()
    {
        var schema = UnitExtSchema();
        var table = UnitExtTable();
        var overrides = UnitExtOverrides();
        overrides[0] = overrides[0] with { Confirmed = false };
        var unconfirmed = table with { MappingOverrides = overrides };

        var facts = DorisTargetReadinessProbe.Evaluate(Describe(), unconfirmed, schema, null);
        Assert.Equal(TargetReadinessState.SchemaMismatch, facts.State);
        Assert.Equal(DorisTargetReadinessProbe.TargetMappingUnresolvedCode, facts.Code);
        Assert.Contains(facts.SchemaMismatches,
            mismatch => mismatch.ColumnName == "LEAK_RATE" &&
                        mismatch.Code == DorisTargetReadinessProbe.TargetMappingUnresolvedCode);
        Assert.DoesNotContain(facts.SchemaMismatches,
            mismatch => mismatch.Code == "target_column_type_incompatible");

        var unknown = table with
        {
            MappingOverrides = [Confirmed("NOT_A_COLUMN", "VARCHAR(10)")]
        };
        var unknownFacts = DorisTargetReadinessProbe.Evaluate(Describe(), unknown, schema, null);
        Assert.Equal(TargetReadinessState.SchemaMismatch, unknownFacts.State);
        Assert.Contains(unknownFacts.SchemaMismatches,
            mismatch => mismatch.ColumnName == "NOT_A_COLUMN" &&
                        mismatch.Code == DorisTargetReadinessProbe.TargetMappingUnresolvedCode);

        // Without saved overrides, the legacy raw-schema readiness path is unchanged.
        var legacy = table with { MappingOverrides = [] };
        var legacyFacts = DorisTargetReadinessProbe.Evaluate(Describe(), legacy, schema, null);
        Assert.Contains(legacyFacts.SchemaMismatches,
            mismatch => mismatch.ColumnName == "LEAK_RATE" &&
                        mismatch.Code == "target_column_capacity_insufficient");
    }

    [Fact]
    public void FingerprintAutoRepair_IsBlockedForAMappedChecksumColumn()
    {
        var schema = Schema(Number("QTY", 18, 2));
        var table = new TableSyncConfig
        {
            Name = "fingerprint_mapping",
            SourceTable = "ORDERS",
            TargetTable = "ods_orders",
            PartitionColumn = "DAY",
            ResolvedSchema = schema,
            ChecksumColumns = ["QTY"],
            MappingOverrides = [Confirmed("QTY", "DECIMAL(18,2)")]
        };
        var day = DateOnly.FromDateTime(Day);

        var error = Assert.Throws<InvalidOperationException>(() => FingerprintSemantics.RequireProven(table));
        Assert.StartsWith(FingerprintSemantics.UnprovenCode, error.Message);
        Assert.Contains("QTY", error.Message);
        Assert.Contains("automatic repair disabled", error.Message);
        Assert.Throws<InvalidOperationException>(() =>
            OracleSqlWriter.WritePartitionFingerprintsQuery(table, day, day));
        Assert.Throws<InvalidOperationException>(() =>
            MySqlSqlWriter.WritePartitionFingerprintsQuery(table, day, day));
        Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WritePartitionFingerprintsQuery("ods", table, day, day));
    }

    [Fact]
    public void MappingExecutionMessages_MappingExecutionAndCodeKeysAreBilingual()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        var keys = zh.Keys
            .Where(key => key.StartsWith("w3.mapping.execution.", StringComparison.Ordinal) ||
                          key.StartsWith("w3.mapping.code.", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.True(en.TryGetValue(key, out var english), "missing en-US key " + key);
            Assert.False(string.IsNullOrWhiteSpace(english));
            Assert.False(string.IsNullOrWhiteSpace(zh[key]));
        }

        Assert.Contains("w3.mapping.code.mapping_unknown_override_column", keys);
        Assert.Contains("w3.mapping.code.target_mapping_unresolved", keys);
    }

    [Fact]
    public async Task SavedMapping_IsConsumedByPreflightDdlEncoderSimulatedWriteAndReadiness()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_w302_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new UnitExtEngineSource();
            var sink = new CapturingSink();
            var collector = new StageCollector();
            var engine = new SyncEngineService([source], sink, store, null, null, null, collector);
            var config = SyncEngineServiceTests.CreateConfig(dbPath);
            var table = UnitExtTable();
            config = config with
            {
                Tables = [table],
                Doris = config.Doris with { Compression = CompressionKind.None }
            };

            // Preflight uses the same saved overrides (already asserted in the direct test above).
            var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull,
                CancellationToken.None);
            Assert.DoesNotContain(preflight.Checks,
                check => check.Code == StrategyAdvisor.NumericMappingUnresolvedCode);

            var schema = UnitExtSchema();
            var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema, table);
            var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", table, schema);
            Assert.Contains("`LEAK_RATE` DECIMAL(38, 20) NULL", ddl);
            Assert.Contains("`CONFIRM_TRANS_RRN` VARCHAR(128) NULL", ddl);
            Assert.Equal(decisions.Select(decision => decision.TargetType),
                MappingResolutionRules.RequireDdlDecisions(
                    MappingExecutionPolicy.ProjectSchema(schema, table),
                    MappingExecutionPolicy.ResolveForTable(schema, table))
                    .Select(decision => decision.TargetType));

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Full,
                CancellationToken.None);
            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(2, report.RowsRead);
            Assert.Equal(2, report.RowsLoaded);
            Assert.Equal(0, source.ReadIncrementalCount);
            Assert.Equal(2, sink.Payloads.Count);

            const string digits38 = "12345678901234567890123456789012345678";
            var expected =
                "9007199254740993\u00012026-12-01 00:00:00.000000\u0001" +
                "123456789012345678.12345678901234567890" + "\u0001123450\u0001" + digits38 +
                "\u00010\u0002" +
                "2\u00012026-12-01 00:00:00.000000\u0001\\N\u0001" + digits38 +
                "\u00010\u00010\u0002";
            var actual = string.Concat(sink.Payloads.Select(payload => Encoding.UTF8.GetString(payload)));
            Assert.Equal(expected, actual);

            // Target readiness consumes the same saved decision and matches the described Doris types.
            var readiness = DorisTargetReadinessProbe.Evaluate(Describe(), table, schema, null);
            Assert.Equal(TargetReadinessState.Ready, readiness.State);
            Assert.Empty(readiness.SchemaMismatches);

            Assert.Contains(collector.Samples, sample =>
                sample.Stage == RunStageKind.Read && sample.DurationMs >= 0 && sample.Rows == 1);
            Assert.Contains(collector.Samples, sample =>
                sample.Stage == RunStageKind.Encode && sample.DurationMs >= 0 && sample.RawBytes > 0);
            Assert.Contains(collector.Samples, sample =>
                sample.Stage == RunStageKind.Upload && sample.Attempt == 1 && sample.Label is not null);
            Assert.Contains(collector.Samples, sample =>
                sample.Stage == RunStageKind.Confirm && sample.Rows == 1);
            Assert.Contains(collector.Samples, sample => sample.Stage == RunStageKind.Persist);
            Assert.DoesNotContain(collector.Samples, sample => sample.Stage == RunStageKind.Compress);
            Assert.All(collector.Samples, sample =>
            {
                Assert.True(double.IsFinite(sample.DurationMs));
                Assert.True(sample.DurationMs >= 0);
            });
            Assert.NotNull(collector.LastCompleted);
            Assert.True(collector.LastCompleted!.Succeeded);
            Assert.True(collector.LastCompleted.RunId.StartsWith("run-", StringComparison.Ordinal));
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task UnconfirmedSavedMapping_BlocksBeforeAnyBusinessReadPutOrWatermark()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_w302_block_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new UnitExtEngineSource();
            var sink = new CapturingSink();
            var engine = new SyncEngineService([source], sink, store);
            var config = SyncEngineServiceTests.CreateConfig(dbPath);
            var overrides = UnitExtOverrides();
            overrides[0] = overrides[0] with { Confirmed = false };
            var table = UnitExtTable() with { MappingOverrides = overrides };
            config = config with
            {
                Tables = [table],
                Doris = config.Doris with { Compression = CompressionKind.None }
            };

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Full,
                CancellationToken.None);

            Assert.False(report.Succeeded);
            Assert.Contains(StrategyAdvisor.NumericMappingUnresolvedCode, report.ErrorMessage ?? string.Empty);
            Assert.Equal(0, source.ReadFullCount);
            Assert.Empty(sink.Payloads);
            Assert.Empty(sink.StreamLoads);
            Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, CancellationToken.None));
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    private sealed class CapturingSink : SyncEngineServiceTests.FakeDorisSink
    {
        public List<byte[]> Payloads { get; } = [];

        public override Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            ReadOnlyMemory<byte> payload,
            string label,
            CompressionKind compression,
            string? temporaryPartitionName,
            CancellationToken ct)
        {
            lock (Payloads)
            {
                Payloads.Add(payload.ToArray());
            }

            return base.WriteStreamLoadAsync(sink, table, payload, label, compression,
                temporaryPartitionName, ct);
        }
    }

    private sealed class StageCollector : IRunDiagnosticsCollector
    {
        private readonly Lock _gate = new();
        private readonly List<RunStageSample> _samples = [];
        private RunDiagnosticSummary? _last;

        public IReadOnlyList<RunStageSample> Samples
        {
            get
            {
                lock (_gate)
                {
                    return _samples.ToArray();
                }
            }
        }

        public RunDiagnosticSummary? LastCompleted
        {
            get
            {
                lock (_gate)
                {
                    return _last;
                }
            }
        }

        public void BeginRun(RunDiagnosticSummary summary)
        {
            lock (_gate)
            {
                _last = summary;
            }
        }

        public void RecordEvent(string runId, DiagnosticEvent diagnosticEvent)
        {
        }

        public void RecordStage(string runId, RunStageSample sample)
        {
            lock (_gate)
            {
                _samples.Add(sample);
            }
        }

        public RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary)
        {
            lock (_gate)
            {
                _last = summary;
                return summary;
            }
        }

        public RunDiagnosticSummary? GetRun(string runId)
        {
            lock (_gate)
            {
                return _last?.RunId == runId ? _last : null;
            }
        }

        public IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100)
        {
            lock (_gate)
            {
                return _last is null ? Array.Empty<RunDiagnosticSummary>() : new[] { _last! };
            }
        }

        public RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null,
            DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null) =>
            new() { CapturedAtUtc = DateTimeOffset.UtcNow };
    }

    private sealed class UnitExtEngineSource : ISourceAdapter
    {
        public SourceKind Kind => SourceKind.Oracle;
        public int ReadFullCount;
        public int ReadIncrementalCount;

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) => Task.FromResult(UnitExtSchema());

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SplitSpec>>([new FullScanSplit("unit_ext")]);

        public async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            ReadFullCount++;
            await Task.Yield();
            const string digits38 = "12345678901234567890123456789012345678";
            var when = new DateTimeOffset(Day, TimeSpan.Zero);
            yield return new RowRecord(
            [
                9007199254740993L,
                Day,
                "123456789012345678.12345678901234567890",
                "1.2345000E+5",
                digits38
            ], RowOperation.Upsert, when);
            yield return new RowRecord(
            [
                2L,
                Day,
                null,
                digits38,
                "0"
            ], RowOperation.Upsert, when);
        }

        public async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ReadIncrementalCount++;
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection,
            TableSyncConfig table, DateOnly partitionDay,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>(Array.Empty<PartitionFingerprint>());

        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark watermark, CancellationToken ct) => Task.CompletedTask;
    }
}
