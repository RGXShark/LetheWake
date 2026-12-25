using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// F5/F6 SQL translation counterexamples: the new Oracle capability queries are parameterized,
/// read-only and NameGuard-checked, and ORA-00904 is classified by the named identifier instead
/// of being blanket-mapped to a missing SEQUENCE$$ column.
/// </summary>
public sealed class W1ESqlTranslationTests
{
    [Fact]
    public void CapabilityRoleAndLagQueries_AreReadOnlyAndParameterless()
    {
        var role = OracleSqlWriter.WriteDatabaseRoleQuery();
        Assert.Equal("SELECT database_role, open_mode FROM v$database", role.Sql);
        Assert.Empty(role.Parameters);

        var lag = OracleSqlWriter.WriteApplyLagQuery();
        Assert.Contains("v$dataguard_stats", lag.Sql);
        Assert.Contains("apply lag", lag.Sql);
        Assert.Empty(lag.Parameters);
    }

    [Fact]
    public void MlogSwitchQuery_IsSchemaScopedAndParameterized()
    {
        var scoped = OracleSqlWriter.WriteMlogSwitchQuery("MES", "MLOG$_UNIT");
        Assert.Contains("all_mview_logs", scoped.Sql);
        Assert.Equal(2, scoped.Parameters.Count);
        Assert.Equal("MES", scoped.Parameters[0].Value);
        Assert.Equal("MLOG$_UNIT", scoped.Parameters[1].Value);
        Assert.Contains("\"SEQUENCE\"", scoped.Sql);
        Assert.Contains("\"PRIMARY_KEY\"", scoped.Sql);

        var userScope = OracleSqlWriter.WriteMlogSwitchQuery(null, "MLOG$_UNIT");
        Assert.Contains("user_mview_logs", userScope.Sql);
        Assert.Single(userScope.Parameters);
        Assert.Equal("MLOG$_UNIT", userScope.Parameters[0].Value);
    }

    [Theory]
    [InlineData("MES", "bad name")]
    [InlineData("bad schema", "MLOG$_UNIT")]
    [InlineData(null, "x; DROP TABLE t")]
    public void MlogSwitchQuery_RejectsUnsafeIdentifiers(string? schema, string table)
    {
        Assert.Throws<NameGuardException>(() => OracleSqlWriter.WriteMlogSwitchQuery(schema, table));
    }

    [Fact]
    public void MlogBoundsAndVisibleSequenceList_AreParameterized()
    {
        var bounds = OracleSqlWriter.WriteMlogSequenceBoundsQuery("MES", "MLOG$_UNIT");
        Assert.Contains("FROM \"MES\".\"MLOG$_UNIT\"", bounds.Sql);
        Assert.Contains("MIN(SEQUENCE$$)", bounds.Sql);
        Assert.Contains("MAX(SEQUENCE$$)", bounds.Sql);
        Assert.Empty(bounds.Parameters);

        var list = OracleSqlWriter.WriteMlogVisibleSequenceListQuery("MES", "MLOG$_UNIT", 99, 1000);
        Assert.Contains("SEQUENCE$$ > :last_seq", list.Sql);
        Assert.Equal(99L, list.Parameters[0].Value);
        Assert.Equal(1000, list.Parameters[1].Value);
        Assert.Contains("\"MES\".\"MLOG$_UNIT\"", list.Sql);

        Assert.Throws<InvalidOperationException>(() =>
            OracleSqlWriter.WriteMlogVisibleSequenceListQuery("MES", "MLOG$_UNIT", -1, 10));
        Assert.Throws<InvalidOperationException>(() =>
            OracleSqlWriter.WriteMlogVisibleSequenceListQuery("MES", "MLOG$_UNIT", 0, 0));
    }

    [Fact]
    public void Ora00904_NamesTheActuallyMissingColumn_NotAlwaysSequence()
    {
        Assert.Equal("mlog_sequence_column_missing",
            OracleErrorClassifier.ClassifyMlogInvalidIdentifier(
                "ORA-00904: \"SEQUENCE$$\": invalid identifier"));
        Assert.Equal("mlog_sequence_column_missing",
            OracleErrorClassifier.ClassifyMlogInvalidIdentifier(
                "ORA-00904: \"MLOG$_UNIT\".\"SEQUENCE$$\": invalid identifier"));
        Assert.Equal("mlog_required_column_missing:UNIT_RRN",
            OracleErrorClassifier.ClassifyMlogInvalidIdentifier(
                "ORA-00904: \"MLOG$_UNIT\".\"UNIT_RRN\": invalid identifier"));
        Assert.Equal("mlog_required_column_missing:DMLTYPE$$",
            OracleErrorClassifier.ClassifyMlogInvalidIdentifier(
                "ORA-00904: \"DMLTYPE$$\": invalid identifier"));
        Assert.Equal("mlog_invalid_identifier",
            OracleErrorClassifier.ClassifyMlogInvalidIdentifier("ORA-00904: invalid identifier"));
    }

    [Fact]
    public void Ora00904_ExtractsLastQuotedIdentifier()
    {
        Assert.Equal("SEQUENCE$$",
            OracleErrorClassifier.MissingIdentifier(
                "ORA-00904: \"MLOG$_UNIT\".\"SEQUENCE$$\": invalid identifier"));
        Assert.Null(OracleErrorClassifier.MissingIdentifier("ORA-00904: invalid identifier"));
        Assert.Null(OracleErrorClassifier.MissingIdentifier("ORA-00942: table or view does not exist"));
        Assert.Null(OracleErrorClassifier.MissingIdentifier(null));
    }

    [Fact]
    public void Ora00904_ExtractsTheErrorNumber()
    {
        Assert.Equal(904, OracleErrorClassifier.ExtractErrorNumber("ORA-00904: \"X\": invalid identifier"));
        Assert.Equal(942, OracleErrorClassifier.ExtractErrorNumber("ORA-00942: table or view does not exist"));
        Assert.Null(OracleErrorClassifier.ExtractErrorNumber("plain failure"));
    }

    [Theory]
    [InlineData(942, true)]
    [InlineData(1031, true)]
    [InlineData(1039, true)]
    [InlineData(904, false)]
    [InlineData(1, false)]
    [InlineData(null, false)]
    public void PermissionErrors_AreRecognizedAsVisibilityDenied(int? errorNumber, bool expected)
    {
        Assert.Equal(expected, OracleErrorClassifier.IsPermissionOrVisibilityDenied(errorNumber));
    }

    [Fact]
    public void AllNewOracleCapabilityStatements_AreSelects_NoMutation()
    {
        var statements = new[]
        {
            OracleSqlWriter.WriteDatabaseRoleQuery(),
            OracleSqlWriter.WriteApplyLagQuery(),
            OracleSqlWriter.WriteMlogSwitchQuery("MES", "MLOG$_UNIT"),
            OracleSqlWriter.WriteMlogSequenceBoundsQuery("MES", "MLOG$_UNIT"),
            OracleSqlWriter.WriteMlogVisibleSequenceListQuery("MES", "MLOG$_UNIT", 5, 10)
        };

        Assert.All(statements, statement =>
        {
            Assert.StartsWith("SELECT", statement.Sql.TrimStart(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DELETE", statement.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UPDATE ", statement.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("INSERT", statement.Sql, StringComparison.OrdinalIgnoreCase);
        });
    }
}