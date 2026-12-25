using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// R3 (03, decision binding): a recovery decision is only usable when the producer froze it against the
/// complete evidence stream identity and the committed evidence version it was adjudicated from. Currency
/// never replaces action authorization; a missing state never waives an existing decision, while only a
/// stream with no committed state at all may perform the first decision-less registration. R4 (A):
/// explicit prohibitions are adjudicated only by <see cref="RecoveryDecisionBindingRules.IsBoundDecisionAuthorized"/>:
/// an explicit ban wins over a matching declared action, unknown prohibition bits deny conservatively, and
/// known write/resend bans never blanket-block the read-only checks.
/// </summary>
public sealed class W0DecisionBindingTests
{
    private const string Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    private const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";
    private const long Version = 7;
    private const RecoveryProhibition AllKnownProhibitions =
        RecoveryProhibition.Resend |
        RecoveryProhibition.AdvanceWatermark |
        RecoveryProhibition.AcknowledgeSourceLog |
        RecoveryProhibition.PurgeSourceLog |
        RecoveryProhibition.RefreshDownstream |
        RecoveryProhibition.ReplaceTargetPartition |
        RecoveryProhibition.DeleteEvidence |
        RecoveryProhibition.ForceSuccess;

    // Copied verbatim from ReliabilityContractTests: the frozen RecoveryDecision web JSON must not change.
    private const string RecoveryDecisionWebJson =
        """{"nextAction":"Recheck","reasonCode":"dispatch_unknown","recheckAfterUtc":"2026-12-18T09:05:00+00:00","prohibitions":"Resend, AdvanceWatermark, AcknowledgeSourceLog, PurgeSourceLog, RefreshDownstream, ReplaceTargetPartition","manualReviewRequired":true,"manualReviewCode":"visible_count_unverified","evidenceVersion":7,"formatVersion":1}""";

    private static readonly DateTimeOffset s_at = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions s_default = new();
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly RecoveryNextAction[] s_allActions =
    {
        RecoveryNextAction.Recheck,
        RecoveryNextAction.Wait,
        RecoveryNextAction.SendOriginal,
        RecoveryNextAction.CommitProgress,
        RecoveryNextAction.ManualReview,
        RecoveryNextAction.Recover
    };

    [Fact]
    public void ValidBinding_PassesCurrentAndAuthorized_ForBothConstructionEntrances()
    {
        var state = State();
        var decision = Decision();

        var bound = BoundRecoveryDecision.FromState(state, decision);

        Assert.Equal(state.Stream, bound.Stream);
        Assert.Equal(state.Version, bound.EvidenceVersion);
        Assert.Equal(decision, bound.Decision);
        Assert.Equal(1, bound.FormatVersion);

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.Recheck));
        // A separately constructed but field-identical trusted stream is the same stream.
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(), state, RecoveryNextAction.Recheck));

        var viaConvenience = decision.BindTo(state);
        Assert.Equal(bound, viaConvenience);
        Assert.Equal(decision, viaConvenience.Decision);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(viaConvenience, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            viaConvenience, Stream(), state, RecoveryNextAction.Recheck));
    }

    [Fact]
    public void RecoveryDecision_Json_RemainsFrozen_AndBoundDecisionRoundTripsInBothProfiles()
    {
        var frozen = FrozenDecision();
        Assert.Equal(RecoveryDecisionWebJson, JsonSerializer.Serialize(frozen, s_web));
        Assert.Equal(frozen, JsonSerializer.Deserialize<RecoveryDecision>(RecoveryDecisionWebJson, s_web));

        var state = State();
        var bound = frozen.BindTo(state);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));

        // BindTo adds nothing to the serialized payload.
        Assert.Equal(RecoveryDecisionWebJson, JsonSerializer.Serialize(bound.Decision, s_web));

        Assert.Equal(bound, JsonSerializer.Deserialize<BoundRecoveryDecision>(
            JsonSerializer.Serialize(bound, s_web), s_web));
        Assert.Equal(bound, JsonSerializer.Deserialize<BoundRecoveryDecision>(
            JsonSerializer.Serialize(bound, s_default), s_default));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(frozen, s_web));
        Assert.Equal(
            new[]
            {
                "nextAction", "reasonCode", "recheckAfterUtc", "prohibitions", "manualReviewRequired",
                "manualReviewCode", "evidenceVersion", "formatVersion"
            },
            document.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
    }

    [Fact]
    public void RecoveryDecision_PublicSerializedMembers_AreUnchanged()
    {
        var names = typeof(RecoveryDecision).GetProperties()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "EvidenceVersion", "FormatVersion", "ManualReviewCode", "ManualReviewRequired", "NextAction",
                "Prohibitions", "ReasonCode", "RecheckAfterUtc"
            },
            names);

        var bindTo = typeof(RecoveryDecision).GetMethod(nameof(RecoveryDecision.BindTo));
        Assert.NotNull(bindTo);
        Assert.Equal(typeof(BoundRecoveryDecision), bindTo!.ReturnType);
        Assert.Equal(
            new[] { typeof(BatchEvidenceCommittedState) },
            bindTo.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
    }

    [Theory]
    [InlineData("ProjectName", "proj-b")]
    [InlineData("PipelineId", "orders-02")]
    [InlineData("MappingHash", "map-hash-02")]
    [InlineData("TargetKey", "target-key-02")]
    [InlineData("Label", "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_fedcba9876543210")]
    public void SameVersion_SingleStreamFieldChanged_IsRejected_ForCurrentAndAuthorized(
        string field, string changedValue)
    {
        var state = State();
        var bound = Decision().BindTo(state);
        var mutatedStream = ChangeStreamField(state.Stream, field, changedValue);
        var otherState = state with { Stream = mutatedStream };

        Assert.Equal(state.Version, otherState.Version);
        Assert.Equal(state.Version, bound.EvidenceVersion);
        Assert.Equal(state.Version, bound.Decision.EvidenceVersion);
        Assert.NotEqual(state.Stream, mutatedStream);
        Assert.True(RecoveryDecisionBindingRules.IsStreamValid(mutatedStream));

        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, otherState));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, otherState.Stream, otherState, RecoveryNextAction.Recheck));
        // A trusted expected stream from the other stream with the original state is also rejected.
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, mutatedStream, state, RecoveryNextAction.Recheck));

        // The reverse direction: a decision bound to the other stream cannot be replayed on the original.
        var reversed = Decision().BindTo(otherState);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(reversed, otherState));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(reversed, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            reversed, state.Stream, state, RecoveryNextAction.Recheck));
    }

    [Fact]
    public void MissingState_RejectsAnExistingDecision_AndOnlyNullStateAllowsInitialRegistration()
    {
        var state = State();
        var bound = Decision().BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, null));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, null, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(null, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            null, state.Stream, state, RecoveryNextAction.Recheck));

        Assert.True(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(null));
        Assert.False(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(state));
        Assert.False(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(state with { Version = 0 }));

        // A foreign decision carrying a large version (77) cannot substitute for a missing state.
        var foreignState = State(77);
        var foreign = BoundRecoveryDecision.FromState(foreignState, Decision() with { EvidenceVersion = 77 });
        Assert.Equal(77, foreign.EvidenceVersion);
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(foreign, null));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            foreign, foreignState.Stream, null, RecoveryNextAction.Recheck));
    }

    [Fact]
    public void FromState_RejectsInvalidStateOrDecision()
    {
        var state = State();
        var decision = Decision();

        Assert.Throws<ArgumentNullException>(() => BoundRecoveryDecision.FromState(null!, decision));
        Assert.Throws<ArgumentNullException>(() => BoundRecoveryDecision.FromState(state, null!));
        Assert.Throws<ArgumentNullException>(() => decision.BindTo(null!));

        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state with { FormatVersion = 2 }, decision));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state with { FormatVersion = 0 }, decision));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { FormatVersion = 2 }));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { FormatVersion = 0 }));

        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state with { Stream = state.Stream with { ProjectName = " " } }, decision));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state with { Stream = state.Stream with { Label = "" } }, decision));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state with { Stream = null! }, decision));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BoundRecoveryDecision.FromState(state with { Version = 0 }, decision with { EvidenceVersion = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BoundRecoveryDecision.FromState(state with { Version = -1 }, decision with { EvidenceVersion = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BoundRecoveryDecision.FromState(state with { Version = 0 }, decision));

        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { EvidenceVersion = null }));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { EvidenceVersion = state.Version + 1 }));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { NextAction = (RecoveryNextAction)999 }));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { ReasonCode = " " }));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { ReasonCode = "" }));
        Assert.ThrowsAny<ArgumentException>(() =>
            BoundRecoveryDecision.FromState(state, decision with { ReasonCode = null! }));
    }

    [Fact]
    public void MissingEvidenceVersion_IsNeverCurrentOrAuthorized()
    {
        var state = State();
        var bound = RawBound(state, Decision() with { EvidenceVersion = null });

        Assert.Null(bound.Decision.EvidenceVersion);
        AssertRejected(bound, state);
    }

    [Fact]
    public void ZeroVersion_IsRejected()
    {
        var zeroState = State() with { Version = 0 };
        var bound = RawBound(zeroState, Decision() with { EvidenceVersion = 0 });

        Assert.Equal(0, bound.EvidenceVersion);
        AssertRejected(bound, zeroState);
    }

    [Fact]
    public void OuterAndInnerEvidenceVersions_MustBothMatchTheStateVersion()
    {
        var state = State();

        var innerOff = RawBound(state, Decision() with { EvidenceVersion = state.Version + 1 });
        AssertRejected(innerOff, state);

        var outerOff = RawBound(state, Decision(), evidenceVersion: state.Version + 1);
        AssertRejected(outerOff, state);

        // Outer and inner agree with each other but not with the state: still not current for this state.
        var bothOff = RawBound(state, Decision() with { EvidenceVersion = state.Version + 1 },
            evidenceVersion: state.Version + 1);
        AssertRejected(bothOff, state);
    }

    [Fact]
    public void StaleVersion_IsRejected_AfterTheStreamAdvances()
    {
        var state = State();
        var bound = Decision().BindTo(state);
        var advanced = State() with { Version = state.Version + 1 };

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        AssertRejected(bound, advanced);
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, advanced.Stream, advanced, RecoveryNextAction.Recheck));
    }

    [Fact]
    public void UnknownNextAction_IsRejected()
    {
        var state = State();
        var bound = RawBound(state, Decision() with { NextAction = (RecoveryNextAction)999 });

        Assert.False(Enum.IsDefined(bound.Decision.NextAction));
        AssertRejected(bound, state);
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, (RecoveryNextAction)999));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\r\n")]
    public void BlankReasonCode_IsRejected(string reasonCode)
    {
        var state = State();
        var bound = RawBound(state, Decision() with { ReasonCode = reasonCode });

        AssertRejected(bound, state);
    }

    [Fact]
    public void NullReasonCode_IsRejected()
    {
        var state = State();
        var bound = RawBound(state, Decision() with { ReasonCode = null! });

        AssertRejected(bound, state);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(99)]
    public void UnsupportedFormatVersions_AreRejected(int formatVersion)
    {
        var state = State();
        var decision = Decision();
        var bound = decision.BindTo(state);

        AssertRejected(bound with { FormatVersion = formatVersion }, state);
        AssertRejected(bound with { Decision = decision with { FormatVersion = formatVersion } }, state);
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(
            bound, state with { FormatVersion = formatVersion }));
    }

    [Fact]
    public void NullDecisionInsideABoundRecord_IsRejected()
    {
        var state = State();
        var bound = RawBound(state) with { Decision = null! };

        AssertRejected(bound, state);
    }

    [Theory]
    [InlineData("ProjectName", " ")]
    [InlineData("PipelineId", "")]
    [InlineData("MappingHash", " ")]
    [InlineData("TargetKey", "")]
    [InlineData("Label", " ")]
    public void StreamValidity_RequiresEveryIdentityFieldToBeNonBlank(string field, string value)
    {
        var invalidStream = ChangeStreamField(Stream(), field, value);
        var invalidState = State() with { Stream = invalidStream };

        Assert.False(RecoveryDecisionBindingRules.IsStreamValid(invalidStream));
        AssertRejected(RawBound(invalidState, Decision()), invalidState);

        // A valid state paired with a binding whose own stream is invalid is also rejected.
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(
            RawBound(State()) with { Stream = invalidStream }, State()));
    }

    [Fact]
    public void StreamValidity_RejectsNull_AndAcceptsTheCompleteFiveFieldStream()
    {
        Assert.False(RecoveryDecisionBindingRules.IsStreamValid(null));
        Assert.True(RecoveryDecisionBindingRules.IsStreamValid(Stream()));

        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(
            RawBound(State()) with { Stream = null! }, State()));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(
            RawBound(State()), State() with { Stream = null! }));
    }

    [Fact]
    public void CurrentRecheckDecision_DoesNotAuthorizeDifferentActions()
    {
        var state = State();
        var bound = Decision().BindTo(state);

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.CommitProgress));

        foreach (var other in new[]
                 {
                     RecoveryNextAction.Wait, RecoveryNextAction.SendOriginal,
                     RecoveryNextAction.CommitProgress, RecoveryNextAction.ManualReview,
                     RecoveryNextAction.Recover
                 })
        {
            Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
                bound, state.Stream, state, other), other.ToString());
        }
    }

    [Fact]
    public void ManualReviewRequired_Decision_OnlyAuthorizesManualReview()
    {
        var state = State();
        var requiresReview = Decision() with
        {
            ManualReviewRequired = true,
            ManualReviewCode = "visible_count_unverified"
        };

        var recheck = requiresReview.BindTo(state);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(recheck, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            recheck, state.Stream, state, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            recheck, state.Stream, state, RecoveryNextAction.SendOriginal));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            recheck, state.Stream, state, RecoveryNextAction.ManualReview));

        var manual = (requiresReview with { NextAction = RecoveryNextAction.ManualReview }).BindTo(state);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(manual, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            manual, state.Stream, state, RecoveryNextAction.ManualReview));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            manual, state.Stream, state, RecoveryNextAction.Recheck));
    }

    [Fact]
    public void ManualReviewRequired_BlocksAnOtherwiseMatchingAutomaticAction()
    {
        var state = State();
        var sendOriginal = (Decision() with
        {
            NextAction = RecoveryNextAction.SendOriginal,
            ManualReviewRequired = true,
            ManualReviewCode = "identity_unproven"
        }).BindTo(state);

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(sendOriginal, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            sendOriginal, state.Stream, state, RecoveryNextAction.SendOriginal));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            sendOriginal, state.Stream, state, RecoveryNextAction.ManualReview));
    }

    [Fact]
    public void NonManualDecision_AuthorizesOnlyItsOwnDeclaredAction()
    {
        var state = State();
        var sendOriginal = (Decision() with { NextAction = RecoveryNextAction.SendOriginal }).BindTo(state);

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(sendOriginal, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            sendOriginal, state.Stream, state, RecoveryNextAction.SendOriginal));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            sendOriginal, state.Stream, state, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            sendOriginal, state.Stream, state, RecoveryNextAction.CommitProgress));
    }

    [Fact]
    public void Authorized_RequiresTheTrustedExpectedStreamToBeValidAndEqual()
    {
        var state = State();
        var bound = Decision().BindTo(state);

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(), state, RecoveryNextAction.Recheck));

        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, null, state, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream with { TargetKey = "target-key-02" }, state, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream with { Label = " " }, state, RecoveryNextAction.Recheck));

        var foreignState = State() with { Stream = Stream() with { PipelineId = "orders-02" } };
        var foreignDecision = (Decision() with { EvidenceVersion = foreignState.Version }).BindTo(foreignState);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(foreignDecision, foreignState));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            foreignDecision, state.Stream, foreignState, RecoveryNextAction.Recheck));
    }

    [Fact]
    public void Authorized_RejectsNoneAndUndefinedRequiredActions()
    {
        var state = State();
        var bound = Decision().BindTo(state);
        var none = (Decision() with { NextAction = RecoveryNextAction.None }).BindTo(state);

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(none, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            none, state.Stream, state, RecoveryNextAction.None));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.None));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, (RecoveryNextAction)999));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, (RecoveryNextAction)(-1)));
    }

    [Fact]
    public void Authorized_RejectsANullBindingOrNullState()
    {
        var state = State();
        var bound = Decision().BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            null, state.Stream, state, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, null, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            null, null, null, RecoveryNextAction.Recheck));
    }

    [Fact]
    public void ActionProhibitionRule_RecognizesTheKnownMask_AndRejectsNoneUndefinedAndUnknownFlags()
    {
        foreach (var known in new[]
                 {
                     RecoveryProhibition.Resend, RecoveryProhibition.AdvanceWatermark,
                     RecoveryProhibition.AcknowledgeSourceLog, RecoveryProhibition.PurgeSourceLog,
                     RecoveryProhibition.RefreshDownstream, RecoveryProhibition.ReplaceTargetPartition,
                     RecoveryProhibition.DeleteEvidence, RecoveryProhibition.ForceSuccess
                 })
        {
            Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(known), known.ToString());
        }

        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(RecoveryProhibition.None));
        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(AllKnownProhibitions));
        Assert.True(RecoveryDecisionBindingRules.HasUnknownProhibitions((RecoveryProhibition)(1 << 8)));
        Assert.True(RecoveryDecisionBindingRules.HasUnknownProhibitions((RecoveryProhibition)(-1)));

        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.None, RecoveryProhibition.None));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(
            (RecoveryNextAction)999, RecoveryProhibition.None));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(
            (RecoveryNextAction)(-1), RecoveryProhibition.None));

        foreach (var action in s_allActions)
        {
            Assert.False(
                RecoveryDecisionBindingRules.IsActionProhibited(action, RecoveryProhibition.None), action.ToString());
        }
    }

    [Theory]
    [InlineData(RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryProhibition.ForceSuccess)]
    [InlineData(RecoveryProhibition.AdvanceWatermark | RecoveryProhibition.Resend)]
    [InlineData(RecoveryProhibition.ForceSuccess | RecoveryProhibition.DeleteEvidence)]
    [InlineData(RecoveryProhibition.Resend | RecoveryProhibition.PurgeSourceLog | RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryProhibition.AdvanceWatermark | RecoveryProhibition.ForceSuccess)]
    [InlineData(AllKnownProhibitions)]
    public void CommitProgress_ExplicitProhibitionWins_WhileBindingRemainsCurrent(RecoveryProhibition prohibitions)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = RecoveryNextAction.CommitProgress,
            Prohibitions = prohibitions
        };
        var bound = decision.BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.CommitProgress, prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(bound, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.CommitProgress));
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.CommitProgress));
    }

    [Theory]
    [InlineData(RecoveryProhibition.None)]
    [InlineData(RecoveryProhibition.Resend)]
    [InlineData(RecoveryProhibition.AcknowledgeSourceLog)]
    [InlineData(RecoveryProhibition.PurgeSourceLog)]
    [InlineData(RecoveryProhibition.RefreshDownstream)]
    [InlineData(RecoveryProhibition.ReplaceTargetPartition)]
    [InlineData(RecoveryProhibition.DeleteEvidence)]
    [InlineData(RecoveryProhibition.Resend | RecoveryProhibition.DeleteEvidence | RecoveryProhibition.PurgeSourceLog |
                RecoveryProhibition.RefreshDownstream | RecoveryProhibition.AcknowledgeSourceLog |
                RecoveryProhibition.ReplaceTargetPartition)]
    public void CommitProgress_WithoutWatermarkOrForceSuccessProhibition_IsAuthorized(RecoveryProhibition prohibitions)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = RecoveryNextAction.CommitProgress,
            Prohibitions = prohibitions
        };
        var bound = decision.BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(prohibitions));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.CommitProgress, prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.CommitProgress));
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.CommitProgress));
    }

    [Theory]
    [InlineData(RecoveryProhibition.Resend)]
    [InlineData(RecoveryProhibition.Resend | RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryProhibition.Resend | RecoveryProhibition.DeleteEvidence)]
    [InlineData(RecoveryProhibition.Resend | RecoveryProhibition.ForceSuccess | RecoveryProhibition.PurgeSourceLog)]
    [InlineData(AllKnownProhibitions)]
    public void SendOriginal_ExplicitResendProhibitionWins(RecoveryProhibition prohibitions)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = RecoveryNextAction.SendOriginal,
            Prohibitions = prohibitions
        };
        var bound = decision.BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.SendOriginal, prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.SendOriginal));
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.SendOriginal));
    }

    [Theory]
    [InlineData(RecoveryProhibition.None)]
    [InlineData(RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryProhibition.DeleteEvidence)]
    [InlineData(RecoveryProhibition.AdvanceWatermark | RecoveryProhibition.ForceSuccess |
                RecoveryProhibition.DeleteEvidence)]
    [InlineData(AllKnownProhibitions & ~RecoveryProhibition.Resend)]
    public void SendOriginal_WithoutResendProhibition_IsAuthorized_AndInitialRegistrationStaysDecisionless(
        RecoveryProhibition prohibitions)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = RecoveryNextAction.SendOriginal,
            Prohibitions = prohibitions
        };
        var bound = decision.BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(prohibitions));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.SendOriginal, prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.SendOriginal));
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.SendOriginal));

        // A proven-never-sent first send is not a resend; only a null state (no decision yet) is initial.
        Assert.True(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(null));
        Assert.False(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(state));
    }

    [Theory]
    [InlineData(RecoveryNextAction.Recheck)]
    [InlineData(RecoveryNextAction.Wait)]
    [InlineData(RecoveryNextAction.Recover)]
    public void ReadOnlyActions_AreNotBlockedByAllKnownProhibitions(RecoveryNextAction action)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = action,
            Prohibitions = AllKnownProhibitions,
            ManualReviewRequired = false
        };
        var bound = decision.BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(decision.Prohibitions));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(action, decision.Prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(bound, state.Stream, state, action));
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(bound, state.Stream, state, action));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualReview_IsNotBlockedByAllKnownProhibitions_ForEitherManualFlag(bool manualReviewRequired)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = RecoveryNextAction.ManualReview,
            Prohibitions = AllKnownProhibitions,
            ManualReviewRequired = manualReviewRequired,
            ManualReviewCode = manualReviewRequired ? "visible_count_unverified" : null
        };
        var bound = decision.BindTo(state);

        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(decision.Prohibitions));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.ManualReview, decision.Prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.ManualReview));
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.ManualReview));
    }

    [Theory]
    [InlineData((RecoveryProhibition)(1 << 8))]
    [InlineData((RecoveryProhibition)(1 << 15))]
    [InlineData((RecoveryProhibition)(-1))]
    [InlineData(RecoveryProhibition.Resend | (RecoveryProhibition)(1 << 9))]
    [InlineData(AllKnownProhibitions | (RecoveryProhibition)(1 << 8))]
    public void UnknownProhibitionBits_AreConservativelyRejected_ForEveryAction(RecoveryProhibition prohibitions)
    {
        Assert.True(RecoveryDecisionBindingRules.HasUnknownProhibitions(prohibitions));

        foreach (var action in s_allActions)
        {
            var state = State();
            var decision = Decision() with
            {
                NextAction = action,
                Prohibitions = prohibitions
            };
            var bound = decision.BindTo(state);

            Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state), action.ToString());
            Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(action, prohibitions), action.ToString());
            Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
                bound, state.Stream, state, action), action.ToString());
            Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
                bound, state.Stream, state, action), action.ToString());
        }
    }

    [Theory]
    [InlineData(RecoveryNextAction.CommitProgress, RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryNextAction.CommitProgress, RecoveryProhibition.ForceSuccess)]
    [InlineData(RecoveryNextAction.SendOriginal, RecoveryProhibition.Resend)]
    public void ProducerFactories_DoNotThrowOnProhibitionConflict_AndOnlyAuthorizationRejectsIt(
        RecoveryNextAction action, RecoveryProhibition prohibitions)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = action,
            Prohibitions = prohibitions
        };

        var viaBindTo = decision.BindTo(state);
        var viaFromState = BoundRecoveryDecision.FromState(state, decision);

        foreach (var bound in new[] { viaBindTo, viaFromState })
        {
            Assert.Equal(state.Stream, bound.Stream);
            Assert.Equal(state.Version, bound.EvidenceVersion);
            Assert.Equal(decision, bound.Decision);
            Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
            Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
                bound, state.Stream, state, action));
            Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
                bound, state.Stream, state, action));
        }
    }

    [Theory]
    [InlineData(RecoveryNextAction.CommitProgress, RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryNextAction.CommitProgress, RecoveryProhibition.ForceSuccess)]
    [InlineData(RecoveryNextAction.SendOriginal, RecoveryProhibition.Resend)]
    [InlineData(RecoveryNextAction.Recheck, (RecoveryProhibition)(1 << 8))]
    public void DirectObjectConstruction_IsRejectedByTheSameSoleAuthorizationEntry(
        RecoveryNextAction action, RecoveryProhibition prohibitions)
    {
        var state = State();
        var bound = new BoundRecoveryDecision
        {
            Stream = state.Stream,
            EvidenceVersion = state.Version,
            Decision = Decision() with
            {
                NextAction = action,
                Prohibitions = prohibitions
            }
        };

        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(action, prohibitions));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state.Stream, state, action));
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, state.Stream, state, action));
    }

    [Theory]
    [InlineData(RecoveryNextAction.CommitProgress, RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryNextAction.CommitProgress, RecoveryProhibition.ForceSuccess)]
    [InlineData(RecoveryNextAction.SendOriginal, RecoveryProhibition.Resend)]
    public void JsonDeserializedConflicts_BothProfiles_AreRejectedByTheSameSoleAuthorizationEntry(
        RecoveryNextAction action, RecoveryProhibition prohibitions)
    {
        var state = State();
        var decision = Decision() with
        {
            NextAction = action,
            Prohibitions = prohibitions
        };
        var bound = decision.BindTo(state);

        var numericJson = JsonSerializer.Serialize(bound, s_default);
        var stringJson = JsonSerializer.Serialize(bound, s_web);
        using (var document = JsonDocument.Parse(numericJson))
        {
            Assert.Equal(
                JsonValueKind.Number,
                document.RootElement.GetProperty(nameof(BoundRecoveryDecision.Decision))
                    .GetProperty(nameof(RecoveryDecision.Prohibitions)).ValueKind);
        }

        using (var document = JsonDocument.Parse(stringJson))
        {
            Assert.Equal(
                JsonValueKind.String,
                document.RootElement.GetProperty("decision").GetProperty("prohibitions").ValueKind);
        }

        var fromNumeric = JsonSerializer.Deserialize<BoundRecoveryDecision>(numericJson, s_default)!;
        var fromString = JsonSerializer.Deserialize<BoundRecoveryDecision>(stringJson, s_web)!;

        foreach (var deserialized in new[] { fromNumeric, fromString })
        {
            Assert.Equal(decision, deserialized.Decision);
            Assert.Equal(bound, deserialized);
            Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(deserialized, state));
            Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(action, deserialized.Decision.Prohibitions));
            Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
                deserialized, state.Stream, state, action));
            Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
                deserialized, state.Stream, state, action));
        }
    }

    [Theory]
    [InlineData(256)]
    [InlineData(-1)]
    public void JsonDeserializedUnknownProhibitionBits_BothProfiles_AreConservativelyRejected(int rawProhibitions)
    {
        var state = State();
        var unknown = (RecoveryProhibition)rawProhibitions;

        foreach (var options in new[] { s_default, s_web })
        {
            foreach (var action in s_allActions)
            {
                var template = (Decision() with { NextAction = action }).BindTo(state);
                var deserialized = DeserializeWithRawProhibitions(template, options, rawProhibitions);

                Assert.Equal(unknown, deserialized.Decision.Prohibitions);
                Assert.Equal(action, deserialized.Decision.NextAction);
                Assert.True(RecoveryDecisionBindingRules.HasUnknownProhibitions(deserialized.Decision.Prohibitions));
                Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(deserialized, state));
                Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(action, unknown), action.ToString());
                Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
                    deserialized, state.Stream, state, action), action.ToString());
                Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
                    deserialized, state.Stream, state, action), action.ToString());
            }
        }
    }

    private static void AssertRejected(
        BoundRecoveryDecision? bound,
        BatchEvidenceCommittedState? state,
        RecoveryNextAction requiredAction = RecoveryNextAction.Recheck)
    {
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, state?.Stream, state, requiredAction));
    }

    private static BatchEvidenceStream Stream() => new()
    {
        ProjectName = "proj-a",
        PipelineId = "orders-01",
        MappingHash = "map-hash-01",
        TargetKey = "target-key-01",
        Label = Label
    };

    private static BatchEvidenceCommittedState State(long version = Version) => new()
    {
        Stream = Stream(),
        Version = version,
        Evidence = new BatchEvidence
        {
            ProjectName = "proj-a",
            PipelineId = "orders-01",
            MappingHash = "map-hash-01",
            TargetKey = "target-key-01",
            TargetInstance = "doris-a",
            TargetDatabase = "ods_mfg",
            TargetTable = "ods_mes_work_order",
            Label = Label,
            Digest = Digest,
            Range = new BatchRange { Split = "split-4", Ordinal = 4, ExpectedRows = 50000 },
            Attempt = 2,
            Stage = BatchEvidenceStage.Verified,
            Source = BatchEvidenceSource.LoadStateQuery,
            ObservedAtUtc = s_at
        },
        Batch = new TransferBatch(Label, "run-01", SyncMode.Full, "split-4", 4, Digest, 50000, null, null,
            BatchStage.Verified),
        CommittedAtUtc = s_at
    };

    private static RecoveryDecision Decision() => new()
    {
        NextAction = RecoveryNextAction.Recheck,
        ReasonCode = "dispatch_unknown",
        EvidenceVersion = Version
    };

    private static RecoveryDecision FrozenDecision() => new()
    {
        NextAction = RecoveryNextAction.Recheck,
        ReasonCode = "dispatch_unknown",
        RecheckAfterUtc = new DateTimeOffset(2026, 12, 18, 9, 5, 0, TimeSpan.Zero),
        Prohibitions = RecoveryProhibition.Resend | RecoveryProhibition.AdvanceWatermark |
                        RecoveryProhibition.AcknowledgeSourceLog | RecoveryProhibition.PurgeSourceLog |
                        RecoveryProhibition.RefreshDownstream | RecoveryProhibition.ReplaceTargetPartition,
        ManualReviewRequired = true,
        ManualReviewCode = "visible_count_unverified",
        EvidenceVersion = 7
    };

    private static BoundRecoveryDecision RawBound(
        BatchEvidenceCommittedState state,
        RecoveryDecision? decision = null,
        long? evidenceVersion = null,
        int formatVersion = 1) => new()
    {
        Stream = state.Stream,
        EvidenceVersion = evidenceVersion ?? state.Version,
        Decision = decision ?? Decision(),
        FormatVersion = formatVersion
    };

    private static BatchEvidenceStream ChangeStreamField(BatchEvidenceStream stream, string field, string value) =>
        field switch
        {
            nameof(BatchEvidenceStream.ProjectName) => stream with { ProjectName = value },
            nameof(BatchEvidenceStream.PipelineId) => stream with { PipelineId = value },
            nameof(BatchEvidenceStream.MappingHash) => stream with { MappingHash = value },
            nameof(BatchEvidenceStream.TargetKey) => stream with { TargetKey = value },
            nameof(BatchEvidenceStream.Label) => stream with { Label = value },
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "unknown_stream_field")
        };

    private static BoundRecoveryDecision DeserializeWithRawProhibitions(
        BoundRecoveryDecision template, JsonSerializerOptions options, int rawProhibitions)
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(template, options))!.AsObject();
        var decision = FindJsonProperty(node, nameof(BoundRecoveryDecision.Decision))!.AsObject();
        decision[FindJsonPropertyName(decision, nameof(RecoveryDecision.Prohibitions))] = rawProhibitions;
        return JsonSerializer.Deserialize<BoundRecoveryDecision>(node.ToJsonString(), options)!;
    }

    private static JsonNode? FindJsonProperty(JsonObject json, string name)
    {
        foreach (var property in json)
        {
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string FindJsonPropertyName(JsonObject json, string name)
    {
        foreach (var property in json)
        {
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Key;
            }
        }

        throw new InvalidOperationException($"JSON property '{name}' was not found.");
    }
}
