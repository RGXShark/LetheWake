using System.Text.Json;
using LetheWake.Contracts;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1-FIX-03 / A01: append-only compatibility for the two optional observation surfaces. Adding the
/// new init properties must leave the legacy constructors, FormatVersion, record equality and the
/// persisted JSON of unobserved records unchanged, while observed admission evidence survives a
/// <c>transfer_batches.boundary</c>-style serialize/deserialize round trip.
/// </summary>
public sealed class W1Fix03A01ContractCompatibilityTests
{
    private static readonly DateTimeOffset s_from = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset s_to = new(2026, 12, 21, 9, 30, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web);

    // Shape written by the pre-W1-Fix03 SyncWatermark serializer under default options.
    private const string LegacyWatermarkJson =
        """{"LastUpdateTime":"2026-12-21T08:00:00+00:00","LastSequence":4000,"UpdatedAtUtc":"2026-12-21T09:30:00+00:00","SchemaFingerprint":null,"AcknowledgeAfterSequence":null,"InitialFloor":null}""";

    // Shape stored by earlier builds; also present in ReliabilityContractTests' frozen web snapshot.
    private const string LegacyWatermarkWebJson =
        """{"lastUpdateTime":"2026-12-17T00:00:00+00:00","lastSequence":99,"updatedAtUtc":"2026-12-18T00:00:00+00:00","schemaFingerprint":null,"acknowledgeAfterSequence":null,"initialFloor":null}""";

    // Shape stored by earlier builds; none of the three new observation members existed.
    private const string LegacyMlogJson =
        """{"HasSequenceColumn":true,"DedicatedMlog":true,"SafeNonZeroStartSequence":null,"MaxObservedSequence":5010,"UnclosedSequenceGaps":[],"SourceLogCleanupAllowed":true,"BlockerCode":null,"FormatVersion":1}""";

    [Fact]
    public void SourceMlogSequenceFacts_LegacyJson_LeavesTheNewObservationsUnobserved()
    {
        var facts = JsonSerializer.Deserialize<SourceMlogSequenceFacts>(LegacyMlogJson)!;

        Assert.True(facts.HasSequenceColumn);
        Assert.True(facts.DedicatedMlog);
        Assert.Null(facts.SafeNonZeroStartSequence);
        Assert.Equal(5010, facts.MaxObservedSequence);
        Assert.Empty(facts.UnclosedSequenceGaps);
        Assert.True(facts.SourceLogCleanupAllowed);
        Assert.Null(facts.BlockerCode);
        Assert.Equal(1, facts.FormatVersion);

        // Missing new keys mean "not observed", never an empty range and never a proven safe start.
        Assert.Null(facts.MinObservedSequence);
        Assert.Null(facts.ObservedRowCount);
        Assert.False(facts.ObservedRangeUnavailable);
        Assert.Null(facts.SafeNonZeroStartSequence);
    }

    [Fact]
    public void SourceMlogSequenceFacts_NewObservations_RoundTrip_AndStayIndependentOfTheSafeStart()
    {
        var observed = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = null,
            MaxObservedSequence = 5010,
            MinObservedSequence = 4001,
            ObservedRowCount = 1010,
            ObservedRangeUnavailable = false,
            UnclosedSequenceGaps = [new SourceSequenceGap(1001, 1002)],
            SourceLogCleanupAllowed = true,
            FormatVersion = 1
        };

        var json = JsonSerializer.Serialize(observed);

        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            Assert.Equal(4001, root.GetProperty(nameof(SourceMlogSequenceFacts.MinObservedSequence)).GetInt64());
            Assert.Equal(1010, root.GetProperty(nameof(SourceMlogSequenceFacts.ObservedRowCount)).GetInt64());
            Assert.False(root.GetProperty(nameof(SourceMlogSequenceFacts.ObservedRangeUnavailable)).GetBoolean());
            Assert.Equal(1, root.GetProperty(nameof(SourceMlogSequenceFacts.FormatVersion)).GetInt32());
        }

        var back = JsonSerializer.Deserialize<SourceMlogSequenceFacts>(json)!;

        AssertMlogEqual(observed, back);
        Assert.Equal(4001, back.MinObservedSequence);
        Assert.Equal(1010, back.ObservedRowCount);
        Assert.False(back.ObservedRangeUnavailable);
        Assert.Null(back.SafeNonZeroStartSequence);
        Assert.Equal(5010, back.MaxObservedSequence);

        // A lowest visible observation never becomes a proven safe start, and setting one never moves the other.
        Assert.Null(observed.SafeNonZeroStartSequence);
        var withSafeStart = observed with { SafeNonZeroStartSequence = 9000 };
        Assert.Equal(9000, withSafeStart.SafeNonZeroStartSequence);
        Assert.Equal(4001, withSafeStart.MinObservedSequence);
        Assert.Null(observed.SafeNonZeroStartSequence);

        var safeStartBack = JsonSerializer.Deserialize<SourceMlogSequenceFacts>(
            JsonSerializer.Serialize(withSafeStart))!;
        Assert.Equal(4001, safeStartBack.MinObservedSequence);
        Assert.Equal(9000, safeStartBack.SafeNonZeroStartSequence);
        Assert.Equal(5010, safeStartBack.MaxObservedSequence);
        Assert.Equal(1010, safeStartBack.ObservedRowCount);

        // The observations survive nested capability JSON as well (the probe's actual return value).
        var capability = new SourceCapabilityFacts { Mlog = observed };
        var capabilityBack = JsonSerializer.Deserialize<SourceCapabilityFacts>(
            JsonSerializer.Serialize(capability))!;
        Assert.Equal(capability.TimeBoundary, capabilityBack.TimeBoundary);
        Assert.Equal(capability.BlockerCode, capabilityBack.BlockerCode);
        Assert.Equal(capability.FormatVersion, capabilityBack.FormatVersion);
        AssertMlogEqual(observed, capabilityBack.Mlog);
        Assert.Equal(4001, capabilityBack.Mlog.MinObservedSequence);
    }

    [Fact]
    public void SourceMlogSequenceFacts_ZeroRowsAndUnavailableRange_AreDistinctFromUnobserved()
    {
        var observedEmpty = new SourceMlogSequenceFacts { ObservedRowCount = 0 };

        var emptyBack = JsonSerializer.Deserialize<SourceMlogSequenceFacts>(
            JsonSerializer.Serialize(observedEmpty))!;

        // 0 means "observed empty"; null means "unobserved". The distinction must survive JSON.
        Assert.Equal(0, emptyBack.ObservedRowCount);
        Assert.Null(emptyBack.MinObservedSequence);
        Assert.Null(emptyBack.MaxObservedSequence);
        Assert.False(emptyBack.ObservedRangeUnavailable);
        AssertMlogEqual(observedEmpty, emptyBack);

        var unavailable = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            ObservedRangeUnavailable = true,
            ObservedRowCount = null,
            MaxObservedSequence = null,
            FormatVersion = 1
        };

        var json = JsonSerializer.Serialize(unavailable);

        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            Assert.True(root.GetProperty(nameof(SourceMlogSequenceFacts.ObservedRangeUnavailable)).GetBoolean());
            Assert.Equal(JsonValueKind.Null,
                root.GetProperty(nameof(SourceMlogSequenceFacts.ObservedRowCount)).ValueKind);
        }

        var unavailableBack = JsonSerializer.Deserialize<SourceMlogSequenceFacts>(json)!;

        AssertMlogEqual(unavailable, unavailableBack);
        Assert.True(unavailableBack.ObservedRangeUnavailable);
        Assert.Null(unavailableBack.ObservedRowCount);
        Assert.Null(unavailableBack.MinObservedSequence);
        Assert.Null(unavailableBack.MaxObservedSequence);
        Assert.Null(unavailableBack.ObservedRowCount);
        Assert.Equal(1, unavailableBack.FormatVersion);
    }

    [Fact]
    public void SourceCapabilityFacts_Unknown_KeepsItsConservativeDefaults()
    {
        var unknown = SourceCapabilityFacts.Unknown;

        Assert.Equal(1, unknown.FormatVersion);
        Assert.Equal("source_capability_unobserved", unknown.BlockerCode);
        Assert.Equal(1, unknown.Mlog.FormatVersion);
        Assert.Null(unknown.Mlog.SafeNonZeroStartSequence);
        Assert.Null(unknown.Mlog.MaxObservedSequence);
        Assert.Null(unknown.Mlog.MinObservedSequence);
        Assert.Null(unknown.Mlog.ObservedRowCount);
        Assert.False(unknown.Mlog.ObservedRangeUnavailable);
        Assert.False(unknown.Mlog.HasSequenceColumn);
        Assert.False(unknown.Mlog.DedicatedMlog);
        Assert.False(unknown.Mlog.SourceLogCleanupAllowed);
        Assert.Equal(SourceDatabaseRole.Unknown, unknown.TimeBoundary.DatabaseRole);
        Assert.Equal(1, unknown.TimeBoundary.FormatVersion);
    }

    [Fact]
    public void SyncWatermark_WithoutObservations_SerializesTheLegacyShapeByteForByte()
    {
        var watermark = new SyncWatermark(s_from, 4000, s_to);

        var json = JsonSerializer.Serialize(watermark);

        Assert.Equal(LegacyWatermarkJson, json);
        using (var document = JsonDocument.Parse(json))
        {
            Assert.False(document.RootElement.TryGetProperty(
                nameof(SyncWatermark.ObservedMinSequence), out _));
            Assert.False(document.RootElement.TryGetProperty(
                nameof(SyncWatermark.ObservedMaxSequence), out _));
            Assert.False(document.RootElement.TryGetProperty(
                nameof(SyncWatermark.ObservedRowCount), out _));
            Assert.False(document.RootElement.TryGetProperty(nameof(SyncWatermark.Position), out _));
            Assert.False(document.RootElement.TryGetProperty(nameof(SyncWatermark.PreviousPosition), out _));
            Assert.False(document.RootElement.TryGetProperty(nameof(SyncWatermark.OutputFingerprint), out _));
        }

        // Record equality and hashing keep their legacy results when the observations are absent.
        Assert.Equal(watermark, watermark with { });
        Assert.Equal(watermark.GetHashCode(), (watermark with { }).GetHashCode());
        Assert.Equal(watermark, new SyncWatermark(s_from, 4000, s_to));
        Assert.Equal(watermark, JsonSerializer.Deserialize<SyncWatermark>(json)!);
        Assert.Null(watermark.ObservedMinSequence);
        Assert.Null(watermark.ObservedMaxSequence);
        Assert.Null(watermark.ObservedRowCount);

        // Existing optional position fields remain in their old order and are unaffected by the append.
        var withOldOptionalFields = new SyncWatermark(s_from, 4000, s_to, "fp-old", 4000, s_from)
        {
            Position = "p-1",
            PreviousPosition = "p-0",
            OutputFingerprint = "out-1"
        };
        const string legacyWithOptionalFields =
            """{"LastUpdateTime":"2026-12-21T08:00:00+00:00","LastSequence":4000,"UpdatedAtUtc":"2026-12-21T09:30:00+00:00","SchemaFingerprint":"fp-old","AcknowledgeAfterSequence":4000,"InitialFloor":"2026-12-21T08:00:00+00:00","Position":"p-1","PreviousPosition":"p-0","OutputFingerprint":"out-1"}""";
        Assert.Equal(legacyWithOptionalFields, JsonSerializer.Serialize(withOldOptionalFields));
    }

    [Fact]
    public void SyncWatermark_LegacyJson_RoundTripsUnchanged_AndReadsAsUnobserved()
    {
        var watermark = JsonSerializer.Deserialize<SyncWatermark>(LegacyWatermarkWebJson, s_web)!;

        Assert.Equal(99, watermark.LastSequence);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero), watermark.LastUpdateTime);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero), watermark.UpdatedAtUtc);
        Assert.Null(watermark.SchemaFingerprint);
        Assert.Null(watermark.AcknowledgeAfterSequence);
        Assert.Null(watermark.InitialFloor);
        Assert.Null(watermark.ObservedMinSequence);
        Assert.Null(watermark.ObservedMaxSequence);
        Assert.Null(watermark.ObservedRowCount);

        Assert.Equal(LegacyWatermarkWebJson, JsonSerializer.Serialize(watermark, s_web));
    }

    [Fact]
    public void SyncWatermark_ObservedRange_RoundTripsExactly_ForAPersistedAdmissionBoundary()
    {
        var admitted = new SyncWatermark(
            s_from,
            4000,
            s_to,
            SchemaFingerprint: "fp-w1fix03",
            AcknowledgeAfterSequence: 4000) with
        {
            ObservedMinSequence = 4001,
            ObservedMaxSequence = 5010,
            ObservedRowCount = 1010
        };

        var json = JsonSerializer.Serialize(admitted);

        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            Assert.Equal(4001, root.GetProperty(nameof(SyncWatermark.ObservedMinSequence)).GetInt64());
            Assert.Equal(5010, root.GetProperty(nameof(SyncWatermark.ObservedMaxSequence)).GetInt64());
            Assert.Equal(1010, root.GetProperty(nameof(SyncWatermark.ObservedRowCount)).GetInt64());
            Assert.Equal(4000, root.GetProperty(nameof(SyncWatermark.LastSequence)).GetInt64());
            Assert.Equal("fp-w1fix03", root.GetProperty(nameof(SyncWatermark.SchemaFingerprint)).GetString());
        }

        // Only the serialized string survives a restart; the reloaded boundary must retain the admission
        // observations and must still be distinguishable from a shorter later range.
        var restarted = JsonSerializer.Deserialize<SyncWatermark>(json)!;

        Assert.Equal(admitted, restarted);
        Assert.Equal(4001, restarted.ObservedMinSequence);
        Assert.Equal(5010, restarted.ObservedMaxSequence);
        Assert.Equal(1010, restarted.ObservedRowCount);
        Assert.Equal(4000, restarted.LastSequence);
        Assert.NotEqual(admitted, restarted with { ObservedMinSequence = 5001 });
        Assert.NotEqual(admitted, admitted with { ObservedMaxSequence = null });
        Assert.NotEqual(admitted, admitted with { ObservedRowCount = null });
    }

    [Fact]
    public void SyncWatermark_ObservedEmptyRowCount_RoundTripsAsZero_AndNotAsUnobserved()
    {
        var observedEmpty = new SyncWatermark(s_from, 4000, s_to)
        {
            ObservedMinSequence = null,
            ObservedMaxSequence = null,
            ObservedRowCount = 0
        };

        var json = JsonSerializer.Serialize(observedEmpty);

        using (var document = JsonDocument.Parse(json))
        {
            Assert.Equal(0, document.RootElement.GetProperty(
                nameof(SyncWatermark.ObservedRowCount)).GetInt64());
            Assert.False(document.RootElement.TryGetProperty(
                nameof(SyncWatermark.ObservedMinSequence), out _));
            Assert.False(document.RootElement.TryGetProperty(
                nameof(SyncWatermark.ObservedMaxSequence), out _));
        }

        var back = JsonSerializer.Deserialize<SyncWatermark>(json)!;

        Assert.Equal(0, back.ObservedRowCount);
        Assert.Null(back.ObservedMinSequence);
        Assert.Null(back.ObservedMaxSequence);
        Assert.Equal(observedEmpty, back);
        Assert.NotEqual(new SyncWatermark(s_from, 4000, s_to), back);
    }

    [Fact]
    public void TransferBatch_PersistedBoundary_KeepsAdmissionObservationsAcrossRestart()
    {
        var boundary = new SyncWatermark(s_from, 4000, s_to)
        {
            ObservedMinSequence = 4001,
            ObservedMaxSequence = 5050,
            ObservedRowCount = 1050
        };
        var batch = new TransferBatch(
            "lw_w1fix03_boundary", "run-w1fix03", SyncMode.Full, "full-0", 1, "digest-w1fix03", 1050,
            null, boundary, BatchStage.Verified);

        // transfer_batches.data stores JsonSerializer.Serialize(batch); only the stored string survives.
        var persisted = JsonSerializer.Serialize(batch);
        var reloaded = JsonSerializer.Deserialize<TransferBatch>(persisted)!;

        Assert.Equal(batch, reloaded);
        Assert.NotNull(reloaded.Boundary);
        Assert.Equal(4001, reloaded.Boundary!.ObservedMinSequence);
        Assert.Equal(5050, reloaded.Boundary.ObservedMaxSequence);
        Assert.Equal(1050, reloaded.Boundary.ObservedRowCount);
        Assert.Equal(4000, reloaded.Boundary.LastSequence);

        // An old persisted batch without observations still reads and writes exactly as before.
        var legacyBatch = batch with { Boundary = new SyncWatermark(s_from, 4000, s_to) };
        var legacyJson = JsonSerializer.Serialize(legacyBatch);

        Assert.DoesNotContain(nameof(SyncWatermark.ObservedMinSequence), legacyJson, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(SyncWatermark.ObservedMaxSequence), legacyJson, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(SyncWatermark.ObservedRowCount), legacyJson, StringComparison.Ordinal);

        var legacyBack = JsonSerializer.Deserialize<TransferBatch>(legacyJson)!;

        Assert.Equal(legacyBatch, legacyBack);
        Assert.NotNull(legacyBack.Boundary);
        Assert.Null(legacyBack.Boundary!.ObservedMinSequence);
        Assert.Null(legacyBack.Boundary.ObservedMaxSequence);
        Assert.Null(legacyBack.Boundary.ObservedRowCount);
    }

    [Fact]
    public void LegacyConstructors_AndFormatVersions_AreUnchanged()
    {
        Assert.Equal(
            new[]
            {
                "LastUpdateTime", "LastSequence", "UpdatedAtUtc", "SchemaFingerprint",
                "AcknowledgeAfterSequence", "InitialFloor"
            },
            typeof(SyncWatermark).GetConstructors().Single().GetParameters().Select(p => p.Name));

        Assert.NotNull(typeof(SyncWatermark).GetProperty(nameof(SyncWatermark.ObservedMinSequence)));
        Assert.NotNull(typeof(SyncWatermark).GetProperty(nameof(SyncWatermark.ObservedMaxSequence)));
        Assert.NotNull(typeof(SyncWatermark).GetProperty(nameof(SyncWatermark.ObservedRowCount)));
        Assert.NotNull(typeof(SyncWatermark).GetProperty(nameof(SyncWatermark.Position)));
        Assert.NotNull(typeof(SyncWatermark).GetProperty(nameof(SyncWatermark.PreviousPosition)));
        Assert.NotNull(typeof(SyncWatermark).GetProperty(nameof(SyncWatermark.OutputFingerprint)));
        Assert.NotNull(typeof(SourceMlogSequenceFacts).GetProperty(
            nameof(SourceMlogSequenceFacts.MinObservedSequence)));
        Assert.NotNull(typeof(SourceMlogSequenceFacts).GetProperty(
            nameof(SourceMlogSequenceFacts.ObservedRowCount)));
        Assert.NotNull(typeof(SourceMlogSequenceFacts).GetProperty(
            nameof(SourceMlogSequenceFacts.ObservedRangeUnavailable)));
        Assert.NotNull(typeof(SourceMlogSequenceFacts).GetProperty(
            nameof(SourceMlogSequenceFacts.SafeNonZeroStartSequence)));
        Assert.NotNull(typeof(SourceMlogSequenceFacts).GetProperty(
            nameof(SourceMlogSequenceFacts.MaxObservedSequence)));

        Assert.Equal(1, new SourceCapabilityFacts().FormatVersion);
        Assert.Equal(1, new SourceCapabilityFacts().TimeBoundary.FormatVersion);
        Assert.Equal(1, new SourceCapabilityFacts().Mlog.FormatVersion);
        Assert.Equal(1, new SourceMlogSequenceFacts().FormatVersion);
        Assert.Equal(1, new SourceTimeBoundaryFacts().FormatVersion);
    }

    // SourceMlogSequenceFacts holds an IReadOnlyList; a record's generated Equals compares that list by
    // reference. Compare every member explicitly, with structural comparison for the gap sequence.
    private static void AssertMlogEqual(SourceMlogSequenceFacts expected, SourceMlogSequenceFacts actual)
    {
        Assert.Equal(expected.HasSequenceColumn, actual.HasSequenceColumn);
        Assert.Equal(expected.DedicatedMlog, actual.DedicatedMlog);
        Assert.Equal(expected.SafeNonZeroStartSequence, actual.SafeNonZeroStartSequence);
        Assert.Equal(expected.MaxObservedSequence, actual.MaxObservedSequence);
        Assert.Equal(expected.MinObservedSequence, actual.MinObservedSequence);
        Assert.Equal(expected.ObservedRowCount, actual.ObservedRowCount);
        Assert.Equal(expected.ObservedRangeUnavailable, actual.ObservedRangeUnavailable);
        Assert.Equal(expected.UnclosedSequenceGaps.Count, actual.UnclosedSequenceGaps.Count);
        for (var i = 0; i < expected.UnclosedSequenceGaps.Count; i++)
        {
            Assert.Equal(expected.UnclosedSequenceGaps[i], actual.UnclosedSequenceGaps[i]);
        }
        Assert.Equal(expected.SourceLogCleanupAllowed, actual.SourceLogCleanupAllowed);
        Assert.Equal(expected.BlockerCode, actual.BlockerCode);
        Assert.Equal(expected.FormatVersion, actual.FormatVersion);
    }
}
