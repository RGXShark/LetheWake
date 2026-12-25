using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// T04閳ユ彑06 / T24 F6: source capability facts are probed through an injectable read-only query
/// double (no real Oracle). Missing evidence (including permission errors) stays Unknown and the
/// destructive MLOG purge is blocked for shared logs, missing SEQUENCE$$, unknown roles and a
/// read-only Data Guard standby.
/// </summary>
public sealed class W1ESourceCapabilityTests
{
    [Fact]
    public async Task F6_SequencedPrimary_ReportsOrderedCdcUsable_AndPurgeAllowed()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.Equal(["UNIT_RRN", "SNAPTIME$$", "DMLTYPE$$", "OLD_NEW$$", "CHANGE_VECTOR$$", "XID$$"],
            capability.Columns);
        Assert.Equal(["UNIT_RRN"], capability.PrimaryKeyColumns);
        Assert.True(capability.Mlog.MetadataFound);
        Assert.True(capability.Mlog.SequenceEnabled);
        Assert.True(capability.Mlog.HasSequenceColumn);
        Assert.True(capability.Mlog.IsOrderedCdcUsable);
        Assert.Equal(SourceDatabaseRole.Primary, capability.Role.Role);
        Assert.Equal(SourceOpenMode.ReadWrite, capability.Role.OpenMode);
        Assert.True(capability.Role.IsVerified);
        // fix02 (lead-approved, review B): a contiguous visible sequence range is only an
        // observation; the unproven lower (late-commit) prefix is reported as the single unknown.
        Assert.Equal([SourceCapabilityMapping.VisibleRangeLowerPrefixUnproven], capability.Unknowns);

        var verdict = SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, dedicatedOracleMlog: true);
        Assert.True(verdict.Allowed);
        Assert.Equal("allowed", verdict.ReasonCode);
        Assert.True(SourceCapabilityPolicy.IsOracleOrderedMlogUsable(capability));
    }

    [Fact]
    public async Task F6_MlogWithoutSequenceColumn_IsNotOrderedCdc_AndPurgeBlocked()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: false, withSequenceColumn: false);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.False(capability.Mlog.SequenceEnabled);
        Assert.False(capability.Mlog.HasSequenceColumn);
        Assert.True(capability.Mlog.HasDmlTypeColumn);
        Assert.False(capability.Mlog.IsOrderedCdcUsable);
        Assert.False(SourceCapabilityPolicy.IsOracleOrderedMlogUsable(capability));

        var verdict = SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, dedicatedOracleMlog: true);
        Assert.False(verdict.Allowed);
        Assert.Contains("mlog_sequence_disabled", verdict.Blockers);
        Assert.Contains("mlog_sequence_column_missing", verdict.Blockers);
        Assert.Equal("mlog_sequence_disabled", verdict.ReasonCode);
    }

    [Fact]
    public async Task F6_SequenceSwitchNo_WithSequenceColumnPresent_IsStillNotUsable()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: false, withSequenceColumn: true);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.True(capability.Mlog.HasSequenceColumn);
        Assert.False(capability.Mlog.SequenceEnabled);
        Assert.False(capability.Mlog.IsOrderedCdcUsable);
        Assert.False(SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, true).Allowed);
    }

    [Fact]
    public async Task F6_SharedMlog_PurgeIsForbidden()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        var verdict = SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, dedicatedOracleMlog: false);
        Assert.False(verdict.Allowed);
        Assert.Contains("mlog_shared_log", verdict.Blockers);
    }

    [Fact]
    public async Task F6_StandbyReadOnlyWithLag300_ReportsLag_AndBlocksPurge()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true,
            role: "PHYSICAL STANDBY", openMode: "READ ONLY WITH APPLY", lagValue: "+00 00:05:00");
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.Equal(SourceDatabaseRole.PhysicalStandby, capability.Role.Role);
        Assert.Equal(SourceOpenMode.ReadOnlyWithApply, capability.Role.OpenMode);
        Assert.True(capability.Role.IsReadOnly);
        Assert.Equal(TimeSpan.FromSeconds(300), capability.Role.ApplyLag);

        var verdict = SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, dedicatedOracleMlog: true);
        Assert.False(verdict.Allowed);
        Assert.Contains("source_read_only", verdict.Blockers);
        Assert.Contains("source_not_primary", verdict.Blockers);

        var boundary = SourceReadWindow.ResolveUpperBound(capability.Role, W1EFixtures.Clock);
        Assert.True(boundary.IsVerified);
        Assert.Equal(W1EFixtures.Clock - TimeSpan.FromSeconds(300), boundary.SafeUpperExclusive);
    }

    [Fact]
    public async Task F6_RolePermissionDenied_StaysUnknown_AndBlocksPurge()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true, roleError: 942);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.Equal(SourceDatabaseRole.Unknown, capability.Role.Role);
        Assert.False(capability.Role.IsVerified);
        Assert.Contains("ora_942", capability.Role.UnknownReason);
        Assert.Contains(capability.Unknowns, unknown => unknown.StartsWith("source_role_unknown", StringComparison.Ordinal));

        var verdict = SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, dedicatedOracleMlog: true);
        Assert.False(verdict.Allowed);
        Assert.Contains("source_role_unknown", verdict.Blockers);

        Assert.Equal("source_role_unknown",
            SourceReadWindow.ResolveUpperBound(capability.Role, W1EFixtures.Clock).ReasonCode);
    }

    [Fact]
    public async Task F6_LagPermissionDenied_StandbyLagIsUnknown_NeverZero()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true,
            role: "PHYSICAL STANDBY", openMode: "READ ONLY WITH APPLY", lagError: 1031);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.Equal(SourceDatabaseRole.PhysicalStandby, capability.Role.Role);
        Assert.Null(capability.Role.ApplyLag);
        Assert.Contains("dg_lag_unverified", capability.Role.UnknownReason);

        var boundary = SourceReadWindow.ResolveUpperBound(capability.Role, W1EFixtures.Clock);
        Assert.False(boundary.IsVerified);
        Assert.Equal("dg_lag_unverified", boundary.ReasonCode);
        Assert.Null(boundary.SafeUpperExclusive);
    }

    [Fact]
    public async Task F6_ColumnPermissionDenied_LeavesColumnsUnknown_NotSafe()
    {
        var query = new W1EFakeOracleQuery(statement =>
        {
            if (W1EFakeOracleQuery.Contains(statement, "_tab_columns"))
            {
                return OracleCapabilityQueryResult.Error(942, "ORA-00942: table or view does not exist");
            }

            if (W1EFakeOracleQuery.Contains(statement, "constraints"))
            {
                return OracleCapabilityQueryResult.Error(942, "ORA-00942: table or view does not exist");
            }

            if (W1EFakeOracleQuery.Contains(statement, "v$database"))
            {
                return OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { "PRIMARY", "READ WRITE" } });
            }

            return null;
        });

        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, null, CancellationToken.None);

        Assert.Empty(capability.Columns);
        Assert.Empty(capability.PrimaryKeyColumns);
        Assert.Contains(capability.Unknowns, unknown => unknown.StartsWith("table_metadata_unavailable", StringComparison.Ordinal));
        Assert.Contains(capability.Unknowns, unknown => unknown.StartsWith("primary_key_metadata_unavailable", StringComparison.Ordinal));
        Assert.False(capability.Mlog.MetadataFound);
    }

    [Fact]
    public async Task F6_MlogMetadataMissing_DoesNotAssumeSequenced()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true, mlogSwitchHasRow: false);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.False(capability.Mlog.MetadataFound);
        Assert.Null(capability.Mlog.SequenceEnabled);
        Assert.False(capability.Mlog.IsOrderedCdcUsable);
        Assert.Contains("mlog_metadata_missing", capability.Unknowns);
        Assert.False(SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, true).Allowed);
    }

    [Fact]
    public async Task F6_NonZeroStart_BoundsFactsAreReported()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true,
            minimumSequence: 5001, maximumSequence: 5010, rowCount: 10);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.Equal(5001, capability.Mlog.MinimumSequence);
        Assert.Equal(5010, capability.Mlog.MaximumSequence);
        Assert.Equal(10, capability.Mlog.RowCount);
        Assert.Equal(5000, OracleMlogSequenceRules.StartExclusive(5001));

        var verdict = OracleMlogSequenceRules.Evaluate(5000,
            [5001, 5002, 5003, 5004, 5005, 5006, 5007, 5008, 5009, 5010], null, DateTimeOffset.UnixEpoch);
        Assert.False(verdict.BlockedByGap);
        Assert.Equal(5010, verdict.SafeAdvanceExclusive);
    }

    [Fact]
    public async Task F6_ProbeIssuesOnlyReadOnlySelectStatements()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true,
            role: "PHYSICAL STANDBY", openMode: "READ ONLY WITH APPLY");
        _ = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        Assert.NotEmpty(query.Statements);
        Assert.All(query.Statements, statement =>
        {
            Assert.StartsWith("SELECT", statement.Sql.TrimStart(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DELETE", statement.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UPDATE ", statement.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("INSERT", statement.Sql, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("PRIMARY", SourceDatabaseRole.Primary)]
    [InlineData("physical standby", SourceDatabaseRole.PhysicalStandby)]
    [InlineData("LOGICAL STANDBY", SourceDatabaseRole.Unknown)]
    [InlineData("SNAPSHOT STANDBY", SourceDatabaseRole.Unknown)]
    [InlineData("", SourceDatabaseRole.Unknown)]
    [InlineData(null, SourceDatabaseRole.Unknown)]
    public void CapabilityText_ParsesRoleOrLeavesUnknown(string? text, SourceDatabaseRole expected)
    {
        Assert.Equal(expected, OracleCapabilityText.ParseDatabaseRole(text));
    }

    [Theory]
    [InlineData("READ WRITE", SourceOpenMode.ReadWrite)]
    [InlineData("READ ONLY", SourceOpenMode.ReadOnly)]
    [InlineData("READ ONLY WITH APPLY", SourceOpenMode.ReadOnlyWithApply)]
    [InlineData("MOUNTED", SourceOpenMode.Mounted)]
    [InlineData("??", SourceOpenMode.Unknown)]
    [InlineData(null, SourceOpenMode.Unknown)]
    public void CapabilityText_ParsesOpenModeOrLeavesUnknown(string? text, SourceOpenMode expected)
    {
        Assert.Equal(expected, OracleCapabilityText.ParseOpenMode(text));
    }

    [Theory]
    [InlineData("+00 00:05:00", 300)]
    [InlineData("+00 00:00:21", 21)]
    [InlineData("00 00:00:00", 0)]
    [InlineData("1 02:03:04", 93784)]
    [InlineData("-00 00:05:00", null)]
    [InlineData("garbage", null)]
    [InlineData(null, null)]
    public void CapabilityText_ParsesApplyLagIntervalOrLeavesUnknown(string? text, int? seconds)
    {
        var lag = OracleCapabilityText.ParseApplyLag(text);
        if (seconds is null)
        {
            Assert.Null(lag);
        }
        else
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds.Value), lag);
        }
    }

}
