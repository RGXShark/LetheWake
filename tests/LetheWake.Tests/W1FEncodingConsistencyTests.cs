using System.Globalization;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>W1-F: exact decimal text, scientific notation, cultures and runtime out-of-range blocking.</summary>
public sealed class W1FEncodingConsistencyTests
{
    private static readonly CultureInfo[] s_cultures =
    [
        CultureInfo.GetCultureInfo("de-DE"),
        CultureInfo.GetCultureInfo("fr-FR"),
        CultureInfo.GetCultureInfo("zh-CN"),
        CultureInfo.GetCultureInfo("en-US"),
        CultureInfo.InvariantCulture
    ];

    private static ColumnSchema Number(string name, int? precision, int? scale) =>
        new(name, CanonicalType.Decimal, "NUMBER", true, precision, scale);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint.Compute("MES", "ORDERS", columns));

    private static string Encode(params object?[] values)
    {
        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord(values));
        return Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
    }

    [Fact]
    public void Parse_AcceptsExactScientificNotation_AndRefusesRoundingOrOverflow()
    {
        Assert.Equal(0.00000000000000000001m, ExactDecimal.Parse("1E-20"));
        Assert.Equal(0.00000000000000000001m, ExactDecimal.Parse("1.0E-20"));
        Assert.Equal(123m, ExactDecimal.Parse("1.23E+2"));
        Assert.Equal(-0.005m, ExactDecimal.Parse("-5E-3"));
        Assert.Equal(0.5m, ExactDecimal.Parse(".5"));
        Assert.Equal(-0.5m, ExactDecimal.Parse("-.5"));
        Assert.Equal(1.23m, ExactDecimal.Parse("1.2300"));
        Assert.Equal(0m, ExactDecimal.Parse("-0.0000"));
        Assert.Equal(1.5m, ExactDecimal.Parse("  1.5  "));

        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("1.23E+30"));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("1E-29"));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("1.2345678901234567890123456789012E+0"));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("12345678901234567890123456789012345678"));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("1,23"));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("NaN"));
    }

    [Fact]
    public void Normalize_DefinesOneCanonicalText_ForTrailingZerosAndScientificNotation()
    {
        Assert.Equal("1.23", ExactDecimal.Normalize("1.2300"));
        Assert.Equal("123", ExactDecimal.Normalize("1.2300E+2"));
        Assert.Equal("0", ExactDecimal.Normalize("0.000"));
        Assert.Equal("0", ExactDecimal.Normalize("-0.0000"));
        Assert.Equal("0.5", ExactDecimal.Normalize(".5"));
        Assert.Equal("-0.5", ExactDecimal.Normalize("-.5"));
        Assert.Equal("0.00000000000000000001", ExactDecimal.Normalize("1E-20"));
        Assert.Equal("123.45", ExactDecimal.Normalize("000123.4500"));
        Assert.True(ExactDecimal.AreEquivalent("1.2300", "1.23"));
        Assert.True(ExactDecimal.AreEquivalent("1E-20", "0.00000000000000000001"));
        Assert.False(ExactDecimal.AreEquivalent("1.23", "1.24"));
        Assert.False(ExactDecimal.TryNormalize("1,23", out _));
    }

    [Fact]
    public void Fits_And_FormatScaled_UseDorisDecimalCapacity_WithoutRounding()
    {
        Assert.True(ExactDecimal.Fits("1.2300", 4, 2));
        Assert.True(ExactDecimal.Fits("123.45", 5, 2));
        Assert.False(ExactDecimal.Fits("1234.5", 5, 2));
        Assert.False(ExactDecimal.Fits("1.234", 5, 2));
        Assert.False(ExactDecimal.Fits("1.234", 4, 2));
        Assert.True(ExactDecimal.Fits("0", 1, 0));
        Assert.False(ExactDecimal.Fits("12345678901234567890123456789012345678", 38, 2));
        Assert.True(ExactDecimal.Fits("12345678901234567890123456789012345678", 38, 0));
        Assert.False(ExactDecimal.Fits("123456789012345678901234567890123456789", 38, 0));
        Assert.True(ExactDecimal.Fits("123456789012345678.12345678901234567890", 38, 20));
        Assert.False(ExactDecimal.Fits("1234567890123456789.12345678901234567890", 38, 20));
        Assert.False(ExactDecimal.Fits("1", 39, 0));

        Assert.Equal("1.2000", ExactDecimal.FormatScaled("1.2", 4));
        Assert.Equal("0.00", ExactDecimal.FormatScaled("0", 2));
        Assert.Equal("-0.500", ExactDecimal.FormatScaled("-0.5", 3));
        Assert.Equal("123.45", ExactDecimal.FormatScaled("1.2345E+2", 2));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.FormatScaled("1.234", 2));
    }

    [Fact]
    public void CrossCulture_ParseNormalizeAndEncoder_NeverUseCommaAsDecimalPoint()
    {
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            var payloads = new List<string>();
            foreach (var culture in s_cultures)
            {
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;

                Assert.Equal(1.5m, ExactDecimal.Parse("1.5"));
                Assert.Equal("1234567.25", ExactDecimal.Normalize("1234567.2500"));
                Assert.True(ExactDecimal.Fits("1234567.25", 12, 2));
                Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("1,5"));
                payloads.Add(Encode(1234567.25m, 1.5d, 0.001f, "1.5000E+2"));
            }

            Assert.All(payloads, payload => Assert.Equal(payloads[0], payload));
            Assert.Contains("1234567.25\u00011.5\u00010.001\u00011.5000E+2\u00010\u0002", payloads[0]);
            Assert.DoesNotContain("1234567,25", payloads[0]);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void MappingAwareAppend_WritesTheSameBytesAsLegacy_ForValidValues()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0), Number("QTY", 10, -2), Number("RATE", 5, 8));
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, null, default);
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema, report);

        var values = new object?[] { 9007199254740993L, 123400m, "0.00012345" };
        string legacy;
        using (var encoder = new DorisRowEncoder())
        {
            encoder.AppendRow(new RowRecord(values));
            legacy = Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
        }

        using var mapped = new DorisRowEncoder();
        mapped.AppendRow(new RowRecord(values), decisions);
        Assert.Equal(legacy, Encoding.UTF8.GetString(mapped.BuildPayload(CompressionKind.None)));
        Assert.Equal("9007199254740993\u0001123400\u00010.00012345\u00010\u0002", legacy);
    }

    [Fact]
    public void MappingAwareAppend_BlocksBigintOverflowAndFraction_WithoutTouchingWrittenBytes()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema,
            NumericMappingDecisionResolver.Default.Resolve(schema, null, default));

        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord([42L]), decisions);
        var before = encoder.WrittenBytes;

        var overflow = Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord(["9223372036854775808"]), decisions));
        Assert.Contains(NumericMappingCodes.ValueOutOfRange, overflow.Message);
        Assert.Equal(before, encoder.WrittenBytes);

        var fraction = Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord([1.5m]), decisions));
        Assert.Contains(NumericMappingCodes.ValueOutOfRange, fraction.Message);
        Assert.Equal(before, encoder.WrittenBytes);

        Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord(["1.5"]), decisions));
        Assert.Equal(before, encoder.WrittenBytes);
    }

    [Fact]
    public void MappingAwareAppend_BlocksDecimalScaleAndRangeViolations()
    {
        var schema = Schema(Number("RATE", 5, 2));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema,
            NumericMappingDecisionResolver.Default.Resolve(schema, null, default));

        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord(["123.45"]), decisions);
        var before = encoder.WrittenBytes;

        var scale = Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord(["1.234"]), decisions));
        Assert.Contains(NumericMappingCodes.ValueScaleExceeded, scale.Message);
        Assert.Equal(before, encoder.WrittenBytes);

        var range = Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([1234.5m]), decisions));
        Assert.Contains(NumericMappingCodes.ValueOutOfRange, range.Message);
        Assert.Equal(before, encoder.WrittenBytes);

        // Trailing zeros are insignificant for the exact fit: "123.4500" is still 123.45.
        encoder.AppendRow(new RowRecord(["123.4500"]), decisions);
        Assert.True(encoder.WrittenBytes > before);
    }

    [Fact]
    public void MappingAwareAppend_AcceptsScientificNotation_ForDecimalTargets()
    {
        var schema = Schema(Number("LEAK_RATE", null, 20));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema,
            NumericMappingDecisionResolver.Default.Resolve(schema, new[]
            {
                new MappingOverride
                {
                    SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)", Confirmed = true, Reason = "reviewed"
                }
            }, default));

        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord(["1E-20"]), decisions);
        Assert.Equal("1E-20\u00010\u0002", Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None)));

        var tooSmall = Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord(["1E-21"]), decisions));
        Assert.Contains(NumericMappingCodes.ValueScaleExceeded, tooSmall.Message);

        var tooBig = Assert.Throws<InvalidDataException>(() =>
            encoder.AppendRow(new RowRecord(["1234567890123456789"]), decisions));
        Assert.Contains(NumericMappingCodes.ValueOutOfRange, tooBig.Message);
    }

    [Fact]
    public void MappingAwareAppend_Accepts38DigitInteger_OnlyForADecimalDecisionThatCanHoldIt()
    {
        const string digits38 = "12345678901234567890123456789012345678";
        var schema = Schema(Number("WIDE", 38, 0));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema,
            NumericMappingDecisionResolver.Default.Resolve(schema, null, default));

        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord([digits38]), decisions);
        Assert.Equal(digits38 + "\u00010\u0002", Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None)));

        var narrowed = Schema(Number("WIDE", 18, 0));
        var narrowDecisions = MappingResolutionRules.RequireDdlDecisions(narrowed,
            NumericMappingDecisionResolver.Default.Resolve(narrowed, null, default));
        Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([digits38]), narrowDecisions));
    }

    [Fact]
    public void MappingAwareAppend_RejectsNonFiniteDouble_AndLegacyPathAlsoRefusesIt()
    {
        var schema = Schema(Number("SCORE", 10, 2));
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, null, default);
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema, report);

        using var encoder = new DorisRowEncoder();
        Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([double.NaN]), decisions));
        Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([double.PositiveInfinity])));
        Assert.Equal(0, encoder.WrittenBytes);
    }

    [Fact]
    public void MappingAwareAppend_ThroughSchemaAndReport_RefusesUndecidedColumnsBeforeWriting()
    {
        var schema = Schema(Number("LEAK_RATE", null, 20));
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, null, default);
        using var encoder = new DorisRowEncoder();

        var error = Assert.Throws<InvalidOperationException>(() =>
            encoder.AppendRow(new RowRecord(["1.0"]), schema, report));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, error.Message);
        Assert.Equal(0, encoder.WrittenBytes);

        var decided = Schema(Number("ORDER_ID", 15, 0));
        var decidedReport = NumericMappingDecisionResolver.Default.Resolve(decided, null, default);
        encoder.AppendRow(new RowRecord([42L]), decided, decidedReport);
        Assert.Equal("42\u00010\u0002", Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None)));
    }

    [Fact]
    public void MappingAwareAppend_RequiresOneDecisionPerValue()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0), Number("QTY", 10, -2));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema,
            NumericMappingDecisionResolver.Default.Resolve(schema, null, default));

        using var encoder = new DorisRowEncoder();
        Assert.Throws<ArgumentException>(() => encoder.AppendRow(new RowRecord([1L]), decisions));
        Assert.Throws<ArgumentException>(() => encoder.AppendRow(new RowRecord([1L, 2L, 3L]), decisions));
        Assert.Equal(0, encoder.WrittenBytes);
    }

    [Fact]
    public void Int32Decision_ChecksTheRealInt32Range_NotOnlyLong()
    {
        var schema = Schema(Number("LINE_NO", 9, 0));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema,
            NumericMappingDecisionResolver.Default.Resolve(schema, null, default));
        Assert.Equal("INT", decisions[0].TargetType);

        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord([int.MaxValue]), decisions);
        Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([(long)int.MaxValue + 1]), decisions));
        Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([-2147483649L]), decisions));
    }

    [Fact]
    public void Encoding_DoesNotAlterTheLegacyDecimalBytes_ForTrailingZeros()
    {
        // decimal 1.2300 keeps its scale in the legacy byte output; the canonical comparison
        // (ExactDecimal.Normalize) treats it as numerically identical to 1.23.
        Assert.Equal("1.2300", Encode(1.2300m).Split('\u0001')[0]);
        Assert.Equal("1.23", Encode(1.23m).Split('\u0001')[0]);
        Assert.Equal("1.23", ExactDecimal.Normalize(Encode(1.2300m).Split('\u0001')[0]));
        Assert.True(ExactDecimal.AreEquivalent("1.2300", "1.23"));
    }
}