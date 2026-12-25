using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// T25 source side: the visible commit boundary comes from role + measured apply lag, never from a
/// raw SYSDATE. A 300s standby lag with a 120s lookback narrows the window; a 2099 future value is
/// capped; an old watermark above the boundary is clamped; unproven lag / role stays Unknown.
/// </summary>
public sealed class W1ESourceReadWindowTests
{
    private static readonly DateTime Clock = W1EFixtures.Clock;

    [Fact]
    public void T25_StandbyLag300_SubtractsLagFromClock_ClockIsNotTheBoundary()
    {
        var boundary = SourceReadWindow.ResolveUpperBound(W1EFixtures.StandbyReadOnlyWithLag300, Clock);

        Assert.True(boundary.IsVerified);
        Assert.Equal(Clock - TimeSpan.FromSeconds(300), boundary.SafeUpperExclusive);
        Assert.NotEqual(Clock, boundary.SafeUpperExclusive);
        Assert.Null(boundary.ReasonCode);
    }

    [Fact]
    public void T25_StandbyLag300_Lookback120_ClampsOldWatermarkAndWidensSince()
    {
        var table = W1EFixtures.TableWithLookback120();
        var watermark = new SyncWatermark(new DateTimeOffset(Clock), null, DateTimeOffset.UtcNow);

        var window = SourceReadWindow.ResolveTimeWindow(
            table, watermark, W1EFixtures.StandbyReadOnlyWithLag300, Clock);

        Assert.True(window.IsVerified);
        Assert.Equal(Clock - TimeSpan.FromSeconds(300), window.UpperExclusive);
        Assert.True(window.ClampedToUpper);
        Assert.Equal(Clock - TimeSpan.FromSeconds(300 + 120), window.SinceInclusive);
        Assert.True(window.SinceInclusive < window.UpperExclusive);
        Assert.Equal("UNSPECIFIED", window.SinceInclusive.Kind.ToString().ToUpperInvariant());
    }

    [Fact]
    public void T25_Lookback120_IsAppliedToTheClampedWatermark()
    {
        var table = W1EFixtures.TableWithLookback120();
        var watermark = new SyncWatermark(new DateTimeOffset(Clock - TimeSpan.FromSeconds(400)), null, DateTimeOffset.UtcNow);

        var window = SourceReadWindow.ResolveTimeWindow(
            table, watermark, W1EFixtures.StandbyReadOnlyWithLag300, Clock);

        Assert.True(window.IsVerified);
        Assert.False(window.ClampedToUpper);
        Assert.Equal(Clock - TimeSpan.FromSeconds(400 + 120), window.SinceInclusive);
        Assert.Equal(Clock - TimeSpan.FromSeconds(300), window.UpperExclusive);
    }

    [Fact]
    public void T25_FutureDirtyTimestamp2099_IsCapped_NeverAdoptedIntoWatermark()
    {
        var boundary = SourceReadWindow.ResolveUpperBound(W1EFixtures.StandbyReadOnlyWithLag300, Clock);
        var future = new DateTime(2099, 1, 1);

        Assert.Equal(boundary.SafeUpperExclusive, SourceReadWindow.CapObserved(future, boundary));
        Assert.NotEqual(future, SourceReadWindow.CapObserved(future, boundary));

        var previous = Clock - TimeSpan.FromSeconds(400);
        Assert.Equal(boundary.SafeUpperExclusive, SourceReadWindow.CapWatermark(previous, future, boundary));

        // A normal observed time below the boundary is kept exactly.
        var normal = Clock - TimeSpan.FromSeconds(330);
        Assert.Equal(normal, SourceReadWindow.CapObserved(normal, boundary));
        Assert.Equal(normal, SourceReadWindow.CapWatermark(previous, normal, boundary));
    }

    [Fact]
    public void T25_DelayedRowIsInsideNextWindow_AndFutureValueIsOutside()
    {
        var table = W1EFixtures.TableWithLookback120();
        var watermark = new SyncWatermark(new DateTimeOffset(Clock), null, DateTimeOffset.UtcNow);
        var window = SourceReadWindow.ResolveTimeWindow(
            table, watermark, W1EFixtures.StandbyReadOnlyWithLag300, Clock);

        // Updated at 11:54:50, applied late (lag 300s): the next window [11:53, 11:55) captures it.
        var delayed = Clock - TimeSpan.FromSeconds(310);
        Assert.True(window.SinceInclusive <= delayed && delayed < window.UpperExclusive!.Value);

        var future = new DateTime(2099, 1, 1);
        Assert.False(window.SinceInclusive <= future && future < window.UpperExclusive!.Value);
    }

    [Fact]
    public void T25_StandbyLagUnmeasured_IsUnknown_NoAdvanceEvidence()
    {
        var role = new SourceRoleFacts
        {
            Role = SourceDatabaseRole.PhysicalStandby,
            OpenMode = SourceOpenMode.ReadOnlyWithApply,
            ApplyLag = null
        };
        var boundary = SourceReadWindow.ResolveUpperBound(role, Clock);

        Assert.False(boundary.IsVerified);
        Assert.Equal("dg_lag_unverified", boundary.ReasonCode);
        Assert.Null(boundary.SafeUpperExclusive);

        var watermark = new SyncWatermark(new DateTimeOffset(Clock), null, DateTimeOffset.UtcNow);
        var window = SourceReadWindow.ResolveTimeWindow(
            W1EFixtures.TableWithLookback120(), watermark, role, Clock);
        Assert.False(window.IsVerified);
        Assert.Null(window.UpperExclusive);
        Assert.Equal("dg_lag_unverified", window.ReasonCode);

        Assert.Null(SourceReadWindow.CapObserved(Clock, boundary));
        Assert.Null(SourceReadWindow.CapWatermark(Clock, Clock, boundary));
    }

    [Fact]
    public void T25_RoleUnknown_IsUnknown()
    {
        var boundary = SourceReadWindow.ResolveUpperBound(SourceRoleFacts.Unknown, Clock);
        Assert.False(boundary.IsVerified);
        Assert.Equal("source_role_unknown", boundary.ReasonCode);
        Assert.Null(boundary.SafeUpperExclusive);
    }

    [Fact]
    public void T25_PrimaryReadWrite_Verified_UsesObservedSourceClock()
    {
        var boundary = SourceReadWindow.ResolveUpperBound(W1EFixtures.PrimaryReadWrite, Clock);
        Assert.True(boundary.IsVerified);
        Assert.Equal(Clock, boundary.SafeUpperExclusive);
    }

    [Fact]
    public void T25_PrimaryReadOnly_OpenModeIsNotVerified_IsUnknown()
    {
        var role = new SourceRoleFacts { Role = SourceDatabaseRole.Primary, OpenMode = SourceOpenMode.ReadOnly };
        var boundary = SourceReadWindow.ResolveUpperBound(role, Clock);
        Assert.False(boundary.IsVerified);
        Assert.Equal("source_open_mode_unverified", boundary.ReasonCode);
    }

    [Fact]
    public void T25_InitialFloor_IsRespectedByTheClampedWindow()
    {
        var floor = Clock - TimeSpan.FromSeconds(110);
        var watermark = new SyncWatermark(
            new DateTimeOffset(Clock - TimeSpan.FromSeconds(300)), null, DateTimeOffset.UtcNow,
            InitialFloor: new DateTimeOffset(floor));

        var window = SourceReadWindow.ResolveTimeWindow(
            W1EFixtures.TableWithLookback120(), watermark, W1EFixtures.StandbyReadOnlyWithLag300, Clock);

        Assert.True(window.IsVerified);
        Assert.Equal(floor, window.SinceInclusive);
    }

    [Fact]
    public void T25_ResolveTimeWindow_RequiresWatermark()
    {
        Assert.Throws<InvalidOperationException>(() => SourceReadWindow.ResolveTimeWindow(
            W1EFixtures.TableWithLookback120(), null, W1EFixtures.PrimaryReadWrite, Clock));
    }
}