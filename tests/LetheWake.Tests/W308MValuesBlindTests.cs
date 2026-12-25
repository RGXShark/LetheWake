using System.Globalization;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-08 private blind inputs (from frozen evidence/08/blind-inputs.private.md, never disclosed to
/// the implementation packages): the exact 38-digit integer, negative scale, unconstrained NUMBER
/// variants, over-range row, de-DE culture and byte-exact canonical encoding.
/// </summary>
public sealed class W308MValuesBlindTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified);
    private const string WideDecimal = "123456789012345678.12345678901234567890";
    private const string Digits38 = "98765432109876543210987654321098765432";

    private static MappingOverride Confirm(string column, string target) => new()
    {
        SourceColumn = column,
        TargetType = target,
        Confirmed = true,
        Reason = "W3MB_9x1 operator explicit lossy confirmation for private blind input"
    };

    private static ColumnSchema[] Columns() =>
    [
        new("W3M_BIG_ID", CanonicalType.Decimal, "NUMBER", false, 38, 0, IsPrimaryKey: true),
        new("W3M_NEG_QTY", CanonicalType.Decimal, "NUMBER", true, 10, -2),
        new("W3M_TINY_FRAC", CanonicalType.Decimal, "NUMBER", true, 5, 8),
        new("W3M_OVER_ID", CanonicalType.Decimal, "NUMBER", true, 38, 0),
        new("W3M_RATE_OPEN", CanonicalType.Decimal, "NUMBER", true, null, 20),
        new("W3M_EXT_TOKEN", CanonicalType.Decimal, "NUMBER", true, null, null),
        new("W3M_REV_COUNT", CanonicalType.Decimal, "NUMBER", true, null, null),
        new("W3M_PLAIN", CanonicalType.String, "VARCHAR2", true, MaxLength: 200),
        new("W3M_UPDATE_TIME", CanonicalType.DateTime, "DATE", true)
    ];

    private static TableSchema Schema(ColumnSchema[] columns) =>
        new("MES", "W3MB_9X1_UNIT_EXT", columns, SchemaFingerprint.Compute("MES", "W3MB_9X1_UNIT_EXT", columns));

    private static TableSyncConfig Table(ColumnSchema[] columns, List<MappingOverride>? overrides = null) => new()
    {
        Name = "w3mb_unit_ext_9x1",
        PipelineId = "w3mb_pipe_9x1",
        SourceName = "mes_oracle",
        SourceSchema = "MES",
        SourceTable = "W3MB_9X1_UNIT_EXT",
        TargetTable = "w3mb_ods_unit_ext_9x1",
        Columns = columns.Select(c => c.Name).ToList(),
        PrimaryKeys = ["W3M_BIG_ID"],
        UpdateTimeColumn = "W3M_UPDATE_TIME",
        IncrementalStrategy = IncrementalStrategy.UpdateTime,
        Parallelism = 1,
        WriteParallelism = 1,
        BatchRowCount = 5,
        MappingOverrides = overrides ?? []
    };

    private static List<MappingOverride> ConfirmedOverrides() =>
    [
        Confirm("W3M_TINY_FRAC", "DECIMAL(8,8)"),
        Confirm("W3M_RATE_OPEN", "DECIMAL(38,20)"),
        Confirm("W3M_EXT_TOKEN", "VARCHAR(128)"),
        Confirm("W3M_REV_COUNT", "DECIMAL(38,0)")
    ];

    [Fact]
    public void W308M_PrivateUnitExt_DefaultUnresolved_ThenConfirmed_ExactDeDeBytesAndOverflow()
    {
        var columns = Columns();
        var schema = Schema(columns);
        var plain = Table(columns);
        var defaultReport = MappingExecutionPolicy.ResolveForTable(schema, plain);
        Assert.Equal(9, defaultReport.Columns.Count);
        var byName = defaultReport.Columns.ToDictionary(c => c.Column.Name, StringComparer.Ordinal);
        foreach (var column in new[] { "W3M_RATE_OPEN", "W3M_EXT_TOKEN", "W3M_REV_COUNT" })
        {
            Assert.Equal(MappingResolutionStatus.NeedsConfirmation, byName[column].Status);
            Assert.Null(byName[column].Decision);
        }

        Assert.Equal("DECIMAL(38, 20)", byName["W3M_RATE_OPEN"].Candidate!.TargetType);
        Assert.Equal("STRING", byName["W3M_EXT_TOKEN"].Candidate!.TargetType);
        Assert.Equal("STRING", byName["W3M_REV_COUNT"].Candidate!.TargetType);
        Assert.Equal("DECIMAL(38, 0)", byName["W3M_BIG_ID"].Decision!.TargetType);
        Assert.Equal("DECIMAL(12, 0)", byName["W3M_NEG_QTY"].Decision!.TargetType);
        Assert.Equal(-2, byName["W3M_NEG_QTY"].Column.Scale);
        Assert.Equal(38, byName["W3M_BIG_ID"].Column.Precision);
        Assert.Equal(0, byName["W3M_BIG_ID"].Column.Scale);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, defaultReport));

        var overrides = ConfirmedOverrides();
        var table = Table(columns, overrides);
        var confirmed = MappingExecutionPolicy.ResolveForTable(schema, table);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, confirmed));
        Assert.All(confirmed.Columns, c => Assert.Equal(MappingResolutionStatus.Decided, c.Status));

        var decisions = MappingExecutionPolicy.RequireDecisionsForTable(schema, table);
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");

            using var encoder = new DorisRowEncoder();
            encoder.AppendRow(new RowRecord(
            [
                Digits38,
                "1234567800",
                "0.12345678",
                "1",
                WideDecimal,
                "98765432109876543210",
                "9007199254740993",
                "plain",
                Day
            ]), decisions);
            var payload = Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
            var expected = string.Join("\u0001",
                Digits38, "1234567800", "0.12345678", "1", WideDecimal,
                "98765432109876543210", "9007199254740993", "plain", "2026-12-01 00:00:00.000000") + "\u00010\u0002";
            Assert.Equal(expected, payload);
            Assert.DoesNotContain("123456789012345678,", payload);
            Assert.DoesNotContain("0,12345678", payload);

            using var overflow = new DorisRowEncoder();
            var before = overflow.WrittenBytes;
            var ex = Assert.Throws<InvalidDataException>(() => overflow.AppendRow(new RowRecord(
            [
                Digits38, "1234567800", "0.12345678", "100000000000000000000000000000000000000",
                WideDecimal, "98765432109876543210", "9007199254740993", "plain", Day
            ]), decisions));
            Assert.Contains(NumericMappingCodes.ValueOutOfRange, ex.Message);
            Assert.Equal(before, overflow.WrittenBytes);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }
}
