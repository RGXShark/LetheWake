using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;
using Oracle.ManagedDataAccess.Types;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// T02 / T25 source-side: native Oracle NUMBER metadata (precision/scale, null != 0) must survive
/// both auto discovery and an explicit table.Columns projection, and high-precision values must
/// never be degraded through double/float.
/// </summary>
public sealed class W1ENativeMetadataTests
{
    [Fact]
    public void F5_RawDictionaryRows_PreserveNullablePrecisionScale()
    {
        var byName = W1EFixtures.F5Columns.ToDictionary(column => column.Name, StringComparer.Ordinal);

        Assert.Equal(15, byName["ORDER_ID"].DataPrecision);
        Assert.Equal(0, byName["ORDER_ID"].DataScale);

        Assert.Null(byName["LEAK_RATE"].DataPrecision);
        Assert.Equal(20, byName["LEAK_RATE"].DataScale);

        Assert.Null(byName["UNCONSTRAINED"].DataPrecision);
        Assert.Null(byName["UNCONSTRAINED"].DataScale);

        Assert.Equal(10, byName["NEG_SCALE"].DataPrecision);
        Assert.Equal(-2, byName["NEG_SCALE"].DataScale);

        // null != 0: missing metadata must never be materialized as zero.
        Assert.True(byName["LEAK_RATE"].DataPrecision is null);
        Assert.NotEqual(0, byName["LEAK_RATE"].DataPrecision);
        Assert.True(byName["UNCONSTRAINED"].DataPrecision is null);
        Assert.True(byName["UNCONSTRAINED"].DataScale is null);
    }

    [Fact]
    public void F5_FromRow_PreservesRawNullAndNegativeScale()
    {
        var leak = OracleCatalogColumn.FromRow(
            ["LEAK_RATE", "NUMBER", "Y", null, 20, 22]);
        Assert.Equal("NUMBER", leak.DataType);
        Assert.True(leak.Nullable);
        Assert.Null(leak.DataPrecision);
        Assert.Equal(20, leak.DataScale);
        Assert.Equal(22, leak.DataLength);

        var unconstrained = OracleCatalogColumn.FromRow(
            ["UNCONSTRAINED", "NUMBER", "Y", DBNull.Value, DBNull.Value, 22]);
        Assert.Null(unconstrained.DataPrecision);
        Assert.Null(unconstrained.DataScale);

        var negative = OracleCatalogColumn.FromRow(
            ["NEG_SCALE", "NUMBER", "N", 10, -2, 22]);
        Assert.Equal(10, negative.DataPrecision);
        Assert.Equal(-2, negative.DataScale);
        Assert.False(negative.Nullable);

        var varchar = OracleCatalogColumn.FromRow(
            ["NOTE", "VARCHAR2", "Y", null, null, 64]);
        Assert.Equal(64, varchar.DataLength);
        Assert.Null(varchar.DataPrecision);
        Assert.Null(varchar.DataScale);
    }

    [Fact]
    public void F5_ColumnSchema_PreservesNativeTextPrecisionScale_ForEveryColumn()
    {
        var schema = W1EFixtures.F5Schema();

        var leak = schema.Columns.Single(column => column.Name == "LEAK_RATE");
        Assert.Equal("NUMBER", leak.NativeType);
        Assert.Null(leak.Precision);
        Assert.Equal(20, leak.Scale);
        Assert.True(leak.Nullable);

        var unconstrained = schema.Columns.Single(column => column.Name == "UNCONSTRAINED");
        Assert.Equal("NUMBER", unconstrained.NativeType);
        Assert.Null(unconstrained.Precision);
        Assert.Null(unconstrained.Scale);

        var negative = schema.Columns.Single(column => column.Name == "NEG_SCALE");
        Assert.Equal("NUMBER", negative.NativeType);
        Assert.Equal(10, negative.Precision);
        Assert.Equal(-2, negative.Scale);

        var order = schema.Columns.Single(column => column.Name == "ORDER_ID");
        Assert.Equal("NUMBER", order.NativeType);
        Assert.Equal(15, order.Precision);
        Assert.Equal(0, order.Scale);
        Assert.True(order.IsPrimaryKey);
        Assert.False(order.Nullable);

        // Every column (including the non-numeric ones) keeps its native text and null metadata.
        Assert.Equal("VARCHAR2", schema.Columns.Single(c => c.Name == "NOTE").NativeType);
        Assert.Null(schema.Columns.Single(c => c.Name == "NOTE").Precision);
        Assert.Equal("DATE", schema.Columns.Single(c => c.Name == "UPDATED_AT").NativeType);
    }

    [Fact]
    public void F5_ExplicitColumnProjection_KeepsExactNativeMetadata()
    {
        var schema = W1EFixtures.F5Schema();
        var table = W1EFixtures.TableWithLookback120() with
        {
            Columns = ["LEAK_RATE", "UNCONSTRAINED", "NEG_SCALE", "ORDER_ID"]
        };

        var projected = SchemaFingerprint.Project(schema, table);

        Assert.Equal(
            ["LEAK_RATE", "UNCONSTRAINED", "NEG_SCALE", "ORDER_ID"],
            projected.Select(column => column.Name).ToArray());

        // The projected ColumnSchema records are the original records (no type-text rebuild).
        Assert.Equal(schema.Columns.Single(column => column.Name == "LEAK_RATE"), projected[0]);
        Assert.Null(projected[0].Precision);
        Assert.Equal(20, projected[0].Scale);
        Assert.Null(projected[1].Precision);
        Assert.Null(projected[1].Scale);
        Assert.Equal(10, projected[2].Precision);
        Assert.Equal(-2, projected[2].Scale);
        Assert.Equal(15, projected[3].Precision);
        Assert.Equal(0, projected[3].Scale);

        Assert.Equal(
            SchemaFingerprint.ComputeProjection(schema, table),
            SchemaFingerprint.Compute(schema.SchemaName, schema.TableName, projected));
        Assert.NotEqual(schema.Fingerprint, SchemaFingerprint.ComputeProjection(schema, table));
        Assert.True(SchemaFingerprint.Matches(SchemaFingerprint.ComputeProjection(schema, table), schema, table));
    }

    [Fact]
    public void F5_AutoDiscoveredSchema_IsTheFullColumnSet()
    {
        var schema = W1EFixtures.F5Schema();
        Assert.Equal(
            ["ORDER_ID", "LEAK_RATE", "UNCONSTRAINED", "NEG_SCALE", "QTY", "NOTE", "UPDATED_AT"],
            schema.Columns.Select(column => column.Name).ToArray());
        Assert.Equal(W1EFixtures.F5Columns.Length, schema.Columns.Count);
        Assert.StartsWith("v2:", schema.Fingerprint);
        Assert.Equal(schema.Fingerprint, W1EFixtures.F5Schema().Fingerprint);
    }

    [Theory]
    [InlineData("NUMBER", 15, 0, CanonicalType.Int64)]
    [InlineData("NUMBER", 9, 0, CanonicalType.Int32)]
    [InlineData("NUMBER", null, 20, CanonicalType.Decimal)]
    [InlineData("NUMBER", null, 0, CanonicalType.Decimal)]
    [InlineData("NUMBER", null, null, CanonicalType.Decimal)]
    [InlineData("NUMBER", 10, -2, CanonicalType.Decimal)]
    [InlineData("NUMBER", 38, 0, CanonicalType.Decimal)]
    public void MapNativeType_DoesNotTreatNullPrecisionAsZero(string native, int? precision, int? scale, CanonicalType expected)
    {
        Assert.Equal(expected, OracleSqlWriter.MapNativeType(native, precision, scale));
    }

    [Theory]
    [InlineData(W1EFixtures.Decimal38Text)]
    [InlineData("-12345678901234567890123456789012345678")]
    [InlineData("0.0000000000000000000000000000001")]
    public void F5_OracleDecimalBeyondSystemDecimal_IsKeptAsExactInvariantText(string text)
    {
        var normalized = OracleNumericValues.Normalize(OracleDecimal.Parse(text));

        var exact = Assert.IsType<string>(normalized);
        Assert.Equal(text, exact);
        Assert.DoesNotContain(",", exact);
        Assert.NotEqual(0, exact.Length);
    }

    [Theory]
    [InlineData("0.5", "0.5")]
    [InlineData("-0.5", "-0.5")]
    [InlineData("12345.67", "12345.67")]
    [InlineData("1234567890123456789012345678", "1234567890123456789012345678")]
    public void F5_OracleDecimalThatFits_IsReturnedAsExactDecimal_NotFloatingPoint(string text, string expected)
    {
        var normalized = OracleNumericValues.Normalize(OracleDecimal.Parse(text));

        var value = Assert.IsType<decimal>(normalized);
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), value);
        Assert.IsNotType<double>(normalized);
        Assert.IsNotType<float>(normalized);
    }

    [Fact]
    public void F5_HighPrecisionState_IsNotChangedByDeDeCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var big = OracleNumericValues.Normalize(OracleDecimal.Parse(W1EFixtures.Decimal38Text));
            Assert.Equal(W1EFixtures.Decimal38Text, Assert.IsType<string>(big));

            var fits = OracleNumericValues.Normalize(OracleDecimal.Parse("12345.67"));
            Assert.Equal(12345.67m, Assert.IsType<decimal>(fits));
            Assert.Equal("12345.67", OracleNumericValues.ToInvariantText(12345.67m));

            // The OracleDecimal text keeps a period regardless of the thread culture.
            Assert.Equal("12345.67", OracleDecimal.Parse("12345.67").ToString());
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}