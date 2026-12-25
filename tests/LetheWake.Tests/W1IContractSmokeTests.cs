using LetheWake.Contracts;
using Xunit;

namespace LetheWake.Tests;

/// <summary>Shape/semantics smoke tests for the new W1 optional contracts (append-only; no old enum changed).</summary>
public sealed class W1IContractSmokeTests
{
    [Fact]
    public void FrozenCompressionKind_IsUnchanged_AndHasNoAutoMember()
    {
        Assert.Equal(0, (int)CompressionKind.None);
        Assert.Equal(1, (int)CompressionKind.Gzip);
        Assert.Equal(2, (int)CompressionKind.Zstd);
        Assert.DoesNotContain("Auto", Enum.GetNames<CompressionKind>());
        Assert.Equal(0, (int)CompressionSelectionMode.Explicit);
        Assert.Equal(1, (int)CompressionSelectionMode.Auto);
    }

    [Fact]
    public void CompressionNegotiation_UnverifiedAutoCannotReachACompressor()
    {
        var explicitResult = CompressionNegotiationRules.ForExplicit(CompressionKind.Gzip);
        Assert.True(CompressionNegotiationRules.CanCompress(explicitResult));
        Assert.Equal(CompressionKind.Gzip, explicitResult.Effective);
        Assert.Equal(CompressionSelectionMode.Explicit, explicitResult.Mode);

        var blocked = CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified);
        Assert.True(blocked.Blocked);
        Assert.False(blocked.IsVerified);
        Assert.Equal(CompressionKind.None, blocked.Effective);
        Assert.Equal(CompressionSelectionMode.Auto, blocked.Mode);
        Assert.False(CompressionNegotiationRules.CanCompress(blocked));

        var verifiedAuto = new CompressionNegotiationResult
        {
            Mode = CompressionSelectionMode.Auto,
            Effective = CompressionKind.Zstd,
            IsVerified = true,
            Blocked = false,
            ReasonCode = CompressionNegotiationCodes.AutoVerified
        };
        Assert.True(CompressionNegotiationRules.CanCompress(verifiedAuto));

        // Auto must carry the verified reason; an unknown/mixed/permission reason is never usable.
        Assert.False(CompressionNegotiationRules.CanCompress(verifiedAuto with
        {
            ReasonCode = CompressionNegotiationCodes.AutoMixedCapability
        }));
        Assert.False(CompressionNegotiationRules.CanCompress(verifiedAuto with { IsVerified = false }));
        Assert.False(CompressionNegotiationRules.CanCompress(verifiedAuto with { Blocked = true }));
        Assert.False(CompressionNegotiationRules.CanCompress(verifiedAuto with { Effective = (CompressionKind)99 }));
        Assert.False(CompressionNegotiationRules.CanCompress(null));
    }

    [Fact]
    public void BatchTransportOutcome_KeepsNullableCountsAndRawState()
    {
        var outcome = new BatchTransportOutcome
        {
            Receipt = new StreamLoadResult("lw_label", "UNKNOWN", null, null, 0, null),
            HttpStatus = null,
            TransactionId = "264",
            RemoteStateRaw = "UNKNOWN",
            Rows = null,
            Source = BatchEvidenceSource.LoadStateQuery,
            IsAmbiguous = true,
            RequestRejected = false,
            CountsVerified = false,
            RedirectRejected = false,
            ErrorCode = "state_query_timeout",
            FirstErrorRef = "evt-1"
        };

        Assert.Null(outcome.HttpStatus);
        Assert.Null(outcome.Rows);
        Assert.Equal("UNKNOWN", outcome.RemoteStateRaw);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal(1, outcome.FormatVersion);
        Assert.Null(outcome.Rows?.LoadedRows);

        // A non-null rows object with missing counts still means "not observed", not zero.
        var partial = outcome with { Rows = new BatchRowCounts { LoadedRows = 0 } };
        Assert.Equal(0, partial.Rows!.LoadedRows);
        Assert.Null(partial.Rows.FilteredRows);
    }

    [Fact]
    public void SourceCapabilityFacts_DefaultsAreConservative()
    {
        var unknown = SourceCapabilityFacts.Unknown;
        Assert.Equal(SourceDatabaseRole.Unknown, unknown.TimeBoundary.DatabaseRole);
        Assert.Null(unknown.TimeBoundary.SafeVisibleCommitBoundaryUtc);
        Assert.False(unknown.TimeBoundary.FutureTimestampObserved);
        Assert.False(unknown.Mlog.HasSequenceColumn);
        Assert.Empty(unknown.Mlog.UnclosedSequenceGaps);
        Assert.False(unknown.Mlog.SourceLogCleanupAllowed);
        Assert.False(string.IsNullOrWhiteSpace(unknown.BlockerCode));

        Assert.Equal(0, (int)SourceDatabaseRole.Unknown);
        Assert.Equal(1, (int)SourceDatabaseRole.Primary);
        Assert.Equal(2, (int)SourceDatabaseRole.PhysicalStandby);
        var gap = new SourceSequenceGap(5, 7);
        Assert.Equal(5, gap.FromInclusive);
        Assert.Equal(7, gap.ToInclusive);
    }

    [Fact]
    public void RecoveryCoordinationResult_CarriesOnlyAnAuthorisedAction()
    {
        var identity = new PipelineIdentity("proj", "pipe", "mapping", "target", "table");
        var request = new RecoveryCoordinationRequest
        {
            Identity = identity,
            ExpectedTarget = new BatchEvidenceTarget
            {
                TargetKey = "target",
                TargetInstance = "instance",
                TargetDatabase = "db",
                TargetTable = "table"
            },
            Mode = SyncMode.Full,
            RunId = "run-1"
        };
        Assert.Equal(identity, request.Identity);
        Assert.Null(request.Outcome);
        Assert.Equal(1, request.FormatVersion);

        var result = new RecoveryCoordinationResult
        {
            Action = RecoveryNextAction.SendOriginal,
            ReasonCode = "proven_not_sent",
            EvidenceVersion = 3
        };
        Assert.Equal(RecoveryNextAction.SendOriginal, result.Action);
        Assert.Empty(result.VerifiedLabels);
        Assert.Null(result.BoundDecision);
        Assert.Equal(RecoveryProhibition.None, result.Prohibitions);
    }
}