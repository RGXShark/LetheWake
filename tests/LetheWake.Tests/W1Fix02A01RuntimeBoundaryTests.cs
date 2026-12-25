using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1-FIX-02 / A01: the normal execution-binding entry only accepts the four pure runtime tuning
/// parameters (BatchRowCount, WriteParallelism, Parallelism, MaxBatchBytes). Every structural,
/// migration, initialization, read-window and MLOG-batch field is a protected semantic boundary field:
/// any difference, in either direction (including clearing to null/blank/0/the old default), is rejected
/// with <c>execution_binding_stale_table</c> and only the differing field name is reported.
/// </summary>
public sealed class W1Fix02A01RuntimeBoundaryMatrixTests
{
    private static readonly string[] s_protectedFields =
    [
        nameof(TableSyncConfig.ExpectedSchemaFingerprint),
        nameof(TableSyncConfig.LegacyMappingHash),
        nameof(TableSyncConfig.Initialization),
        nameof(TableSyncConfig.InitialTime),
        nameof(TableSyncConfig.InitialSequence),
        nameof(TableSyncConfig.LookbackSeconds),
        nameof(TableSyncConfig.MlogMaxBatchRows)
    ];

    private static readonly string[] s_tuningFields =
    [
        nameof(TableSyncConfig.BatchRowCount),
        nameof(TableSyncConfig.WriteParallelism),
        nameof(TableSyncConfig.Parallelism),
        nameof(TableSyncConfig.MaxBatchBytes)
    ];

    public static IEnumerable<object[]> ProtectedBoundaryFields =>
        s_protectedFields.Select(static name => new object[] { name });

    public static IEnumerable<object[]> TuningFields =>
        s_tuningFields.Select(static name => new object[] { name });

    public static IEnumerable<object[]> ClearedBoundaryValues => new[]
    {
        new object[] { nameof(TableSyncConfig.ExpectedSchemaFingerprint), "null" },
        new object[] { nameof(TableSyncConfig.ExpectedSchemaFingerprint), "blank" },
        new object[] { nameof(TableSyncConfig.LegacyMappingHash), "null" },
        new object[] { nameof(TableSyncConfig.LegacyMappingHash), "blank" },
        new object[] { nameof(TableSyncConfig.Initialization), "default" },
        new object[] { nameof(TableSyncConfig.InitialTime), "null" },
        new object[] { nameof(TableSyncConfig.InitialSequence), "null" },
        new object[] { nameof(TableSyncConfig.InitialSequence), "zero" },
        new object[] { nameof(TableSyncConfig.LookbackSeconds), "zero" },
        new object[] { nameof(TableSyncConfig.LookbackSeconds), "default" },
        new object[] { nameof(TableSyncConfig.MlogMaxBatchRows), "null" },
        new object[] { nameof(TableSyncConfig.MlogMaxBatchRows), "zero" },
        new object[] { nameof(TableSyncConfig.MlogMaxBatchRows), "default" }
    };

    public static IEnumerable<object[]> InvalidTuningValues => new[]
    {
        new object[] { nameof(TableSyncConfig.BatchRowCount) },
        new object[] { nameof(TableSyncConfig.WriteParallelism) },
        new object[] { nameof(TableSyncConfig.Parallelism) },
        new object[] { nameof(TableSyncConfig.MaxBatchBytes) }
    };

    [Fact]
    public void RuntimeParameterWhitelist_IsExactlyTheFourPureTuningFields()
    {
        foreach (var field in s_protectedFields)
        {
            Assert.False(BoundExecutionTableEquivalence.IsRuntimeParameter(field), field);
        }

        foreach (var field in s_tuningFields)
        {
            Assert.True(BoundExecutionTableEquivalence.IsRuntimeParameter(field), field);
        }

        foreach (var property in typeof(TableSyncConfig).GetProperties())
        {
            Assert.Equal(s_tuningFields.Contains(property.Name, StringComparer.Ordinal),
                BoundExecutionTableEquivalence.IsRuntimeParameter(property.Name));
        }
    }

    [Theory]
    [MemberData(nameof(ProtectedBoundaryFields))]
    public void OldObject_ClearingAnAuthoritativelySetBoundaryField_IsRejected(string field)
    {
        var (config, table) = NewConfig();
        var current = W1Fix02A01Boundary.Authoritative(table, field);
        config = config with { Tables = [current] };

        var error = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(config, table));

        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
        Assert.Contains(field, BoundExecutionTableEquivalence.ProtectedDifferences(current, table));
        Assert.False(BoundExecutionTableEquivalence.IsRuntimeParameter(field));
        W1Fix02A01Boundary.AssertNoValueEcho(error.Message);
    }

    [Theory]
    [MemberData(nameof(ProtectedBoundaryFields))]
    public void TamperedBoundaryValue_IsRejected(string field)
    {
        var (config, table) = NewConfig();
        var current = W1Fix02A01Boundary.Authoritative(table, field);
        config = config with { Tables = [current] };
        var tampered = W1Fix02A01Boundary.Tampered(current, field);

        var error = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(config, tampered));

        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
        W1Fix02A01Boundary.AssertNoValueEcho(error.Message);
    }

    [Theory]
    [MemberData(nameof(ProtectedBoundaryFields))]
    public void ReverseBoundaryOverride_FromDefaultConfig_IsRejected(string field)
    {
        var (config, table) = NewConfig();
        var supplied = W1Fix02A01Boundary.Authoritative(table, field);

        var error = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(config, supplied));

        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
        W1Fix02A01Boundary.AssertNoValueEcho(error.Message);
    }

    [Theory]
    [MemberData(nameof(ClearedBoundaryValues))]
    public void ClearingBoundaryValue_IsRejected_InEveryShape(string field, string shape)
    {
        var (config, table) = NewConfig();
        var current = W1Fix02A01Boundary.Authoritative(table, field);
        config = config with { Tables = [current] };
        var supplied = W1Fix02A01Boundary.Cleared(current, field, shape);
        Assert.NotEqual(W1Fix02A01Boundary.Value(current, field), W1Fix02A01Boundary.Value(supplied, field));

        var error = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(config, supplied));

        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
        W1Fix02A01Boundary.AssertNoValueEcho(error.Message);
    }

    [Theory]
    [MemberData(nameof(ProtectedBoundaryFields))]
    public void SyncedAuthoritativeBoundaryChange_WithEqualCopy_IsAccepted(string field)
    {
        var (config, table) = NewConfig();
        var current = W1Fix02A01Boundary.Authoritative(table, field);
        config = config with { Tables = [current] };

        // The caller presents a content-equal (not reference-equal) copy of the new authoritative table.
        var copy = current with { };
        Assert.NotSame(current, copy);
        var context = ExecutionBindingFactory.CreateContext(config, copy);

        var frozen = context.GetFrozenTable();
        Assert.True(BoundExecutionTableEquivalence.AreEquivalent(current, frozen));
        Assert.Equal(W1Fix02A01Boundary.Value(current, field), W1Fix02A01Boundary.Value(frozen, field));
        Assert.Equal(ExecutionSnapshot.Create(config).Bind(0).Identity, context.Identity);

        // A full JSON round trip of the new authoritative table is equally accepted.
        var roundTripped = JsonSerializer.Deserialize<TableSyncConfig>(JsonSerializer.Serialize(current))!;
        Assert.NotSame(current, roundTripped);
        var viaJson = ExecutionBindingFactory.CreateContext(config, roundTripped);
        Assert.Equal(context.Identity, viaJson.Identity);
        Assert.True(BoundExecutionTableEquivalence.AreEquivalent(current, viaJson.GetFrozenTable()));
    }

    [Fact]
    public void TuningParameters_AreApplied_WithoutMovingTheBinding()
    {
        var (config, table) = NewConfig();
        var baseline = ExecutionBindingFactory.CreateContext(config, table).Binding;
        var tuned = table with
        {
            BatchRowCount = 7,
            WriteParallelism = 3,
            Parallelism = 5,
            MaxBatchBytes = 1024 * 1024
        };

        var context = ExecutionBindingFactory.CreateContext(config, tuned);

        Assert.Equal(baseline.Identity, context.Identity);
        Assert.Equal(baseline.MappingHash, context.MappingHash);
        Assert.Equal(baseline.TargetKey, context.TargetKey);
        Assert.Equal(baseline.ExpectedTarget, context.ExpectedTarget);
        Assert.Equal(baseline.TargetScope, context.TargetScope);
        Assert.Equal(baseline.SnapshotFingerprint, context.SnapshotFingerprint);

        var frozen = context.GetFrozenTable();
        Assert.Equal(7, frozen.BatchRowCount);
        Assert.Equal(3, frozen.WriteParallelism);
        Assert.Equal(5, frozen.Parallelism);
        Assert.Equal(1024 * 1024, frozen.MaxBatchBytes);

        // The 7 protected boundary fields remain exactly the frozen configuration's values.
        Assert.Equal(table.LookbackSeconds, frozen.LookbackSeconds);
        Assert.Equal(table.MlogMaxBatchRows, frozen.MlogMaxBatchRows);
        Assert.Equal(table.Initialization, frozen.Initialization);
        Assert.Equal(table.InitialTime, frozen.InitialTime);
        Assert.Equal(table.InitialSequence, frozen.InitialSequence);
        Assert.Equal(table.ExpectedSchemaFingerprint, frozen.ExpectedSchemaFingerprint);
        Assert.Equal(table.LegacyMappingHash, frozen.LegacyMappingHash);

        // The original configuration object is untouched.
        Assert.Equal(table.BatchRowCount, config.Tables[0].BatchRowCount);
        Assert.Equal(table.Parallelism, config.Tables[0].Parallelism);

        // A protected field conflict is still rejected even when tuning parameters are also present.
        var conflicting = tuned with { TargetTable = "other_table" };
        var error = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(config, conflicting));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("TargetTable", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BatchRowCount", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(TuningFields))]
    public void EachTuningParameterAlone_IsAccepted(string field)
    {
        var (config, table) = NewConfig();
        var baseline = ExecutionBindingFactory.CreateContext(config, table).Binding;
        var tuned = W1Fix02A01Boundary.WithTuning(table, field);

        var context = ExecutionBindingFactory.CreateContext(config, tuned);

        Assert.Equal(baseline.Identity, context.Identity);
        Assert.Equal(baseline.MappingHash, context.MappingHash);
        Assert.Equal(baseline.TargetKey, context.TargetKey);
        Assert.Equal(baseline.ExpectedTarget, context.ExpectedTarget);
        Assert.Equal(baseline.TargetScope, context.TargetScope);
        Assert.Equal(W1Fix02A01Boundary.Value(tuned, field), W1Fix02A01Boundary.Value(context.GetFrozenTable(), field));
    }

    [Theory]
    [MemberData(nameof(InvalidTuningValues))]
    public void InvalidTuningValue_IsRejected_ByTheExistingLimitsValidation(string field)
    {
        var (config, table) = NewConfig();
        var invalid = W1Fix02A01Boundary.WithTuning(table, field, 0);

        var error = Assert.Throws<ArgumentException>(
            () => ExecutionBindingFactory.CreateContext(config, invalid));

        Assert.Contains("invalid_pipeline_limits", error.Message, StringComparison.Ordinal);
    }

    private static (LetheWakeConfig Config, TableSyncConfig Table) NewConfig()
    {
        var config = CreateConfig(Path.Combine(Path.GetTempPath(), $"w1fix02a01_{Guid.NewGuid():N}.db"));
        return (config, config.Tables[0]);
    }
}

/// <summary>
/// W1-FIX-02 / A01 engine-level controls: the real <see cref="SyncEngineService"/> + SQLite path must not
/// let a stale caller table clear a pinned schema fingerprint or move a frozen initial sequence. The
/// matching-fingerprint and current-table controls prove the rejections are not achieved by failing
/// everything, and the reverse override proves a caller cannot inject a new pin or boundary value either.
/// </summary>
public sealed class W1Fix02A01EngineBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw_w1fix02a01_");
    private string Db => Path.Combine(_directory.FullName, "state.db");

    public void Dispose()
    {
        TestDatabase.Release(Db);
        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task SchemaPin_StaleOldTable_CannotClearTheFrozenFingerprint()
    {
        var config = CreateConfig(Db);
        var before = config.Tables.Single();
        config.Tables[0] = before with { ExpectedSchemaFingerprint = "v2:" + new string('a', 64) };
        var store = new SqliteStateStore(Db);
        var sink = new FakeDorisSink();

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(config, before, SyncMode.Full, default);

        var watermark = await store.GetWatermarkAsync(config.ProjectName, before.Name, default);
        Assert.False(report.Succeeded, $"a stale table cleared the pinned fingerprint: {report.ErrorMessage}");
        Assert.Contains("execution_binding_stale_table", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ExpectedSchemaFingerprint", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(watermark);
    }

    [Fact]
    public async Task SchemaPin_CurrentTableWithMismatchedPin_IsRejected_WithZeroWrites()
    {
        var config = CreateConfig(Db);
        var current = config.Tables[0] = config.Tables[0] with { ExpectedSchemaFingerprint = "v2:" + new string('a', 64) };
        var store = new SqliteStateStore(Db);
        var sink = new FakeDorisSink();

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(config, current, SyncMode.Full, default);

        var watermark = await store.GetWatermarkAsync(config.ProjectName, current.Name, default);
        Assert.False(report.Succeeded);
        Assert.Contains("source_schema_changed", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(watermark);
    }

    [Fact]
    public async Task SchemaPin_MatchingFingerprint_StillSucceeds()
    {
        var config = CreateConfig(Db);
        var current = config.Tables[0] = config.Tables[0] with { ExpectedSchemaFingerprint = "fake-fp" };
        var store = new SqliteStateStore(Db);
        var sink = new FakeDorisSink();

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(config, current, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.NotNull(await store.GetWatermarkAsync(config.ProjectName, current.Name, default));
    }

    [Fact]
    public async Task SchemaPin_CallerCannotInjectANewPin_ByArgumentOnly()
    {
        var config = CreateConfig(Db);
        var table = config.Tables[0];
        var store = new SqliteStateStore(Db);
        var sink = new FakeDorisSink();

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(config, table with { ExpectedSchemaFingerprint = "fake-fp" }, SyncMode.Full, default);

        var watermark = await store.GetWatermarkAsync(config.ProjectName, table.Name, default);
        Assert.False(report.Succeeded);
        Assert.Contains("execution_binding_stale_table", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ExpectedSchemaFingerprint", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(watermark);
    }

    [Fact]
    public async Task ExplicitSequence_StaleOldTable_CannotMoveTheFrozenStart()
    {
        var config = CreateConfig(Db);
        var frozen = config.Tables[0] = config.Tables[0] with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = 9000
        };
        var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([source], sink, store)
            .RunTableSyncAsync(config, frozen with { InitialSequence = 9009 }, SyncMode.Full, default);

        var watermark = await store.GetWatermarkAsync(config.ProjectName, frozen.Name, default);
        Assert.False(report.Succeeded, $"a stale table moved the initial sequence: {report.ErrorMessage}");
        Assert.Contains("execution_binding_stale_table", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("InitialSequence", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(watermark);
        Assert.Equal(0, source.ProbeCount);
        Assert.Equal(0, source.FullSplitReads);
    }

    [Fact]
    public async Task ExplicitSequence_CurrentTable_UsesTheFrozenStart()
    {
        var config = CreateConfig(Db);
        var frozen = config.Tables[0] = config.Tables[0] with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = 9000
        };
        var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([source], sink, store)
            .RunTableSyncAsync(config, frozen, SyncMode.Full, default);

        var watermark = await store.GetWatermarkAsync(config.ProjectName, frozen.Name, default);
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(9000, watermark?.LastSequence);
        Assert.NotEmpty(sink.StreamLoads);
    }

    [Fact]
    public async Task NormalTuning_StillRunsEndToEnd()
    {
        var config = CreateConfig(Db);
        var table = config.Tables[0];
        var tuned = table with
        {
            BatchRowCount = 3,
            WriteParallelism = 1,
            Parallelism = 3,
            MaxBatchBytes = 8 * 1024 * 1024
        };
        var store = new SqliteStateStore(Db);
        var sink = new FakeDorisSink();

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(config, tuned, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.NotNull(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
    }
}

/// <summary>
/// Shared boundary value generators for the W1-FIX-02 / A01 matrix. Values are synthetic markers; the
/// rejection message must contain only the field path and never echo these values.
/// </summary>
internal static class W1Fix02A01Boundary
{
    public const string AuthoritativeFingerprint = "w1fix02-authoritative-fingerprint-marker";
    public const string TamperedFingerprint = "w1fix02-tampered-fingerprint-marker";
    public const string AuthoritativeLegacyMappingHash = "w1fix02-authoritative-legacy-hash-marker";
    public const string TamperedLegacyMappingHash = "w1fix02-tampered-legacy-hash-marker";

    public static readonly DateTimeOffset AuthoritativeInitialTime = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    public static readonly DateTimeOffset TamperedInitialTime = new(2025, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public static TableSyncConfig Authoritative(TableSyncConfig table, string field) => field switch
    {
        nameof(TableSyncConfig.ExpectedSchemaFingerprint) => table with { ExpectedSchemaFingerprint = AuthoritativeFingerprint },
        nameof(TableSyncConfig.LegacyMappingHash) => table with { LegacyMappingHash = AuthoritativeLegacyMappingHash },
        nameof(TableSyncConfig.Initialization) => table with { Initialization = InitializationMode.FromNow },
        nameof(TableSyncConfig.InitialTime) => table with { InitialTime = AuthoritativeInitialTime },
        nameof(TableSyncConfig.InitialSequence) => table with { InitialSequence = 9000 },
        nameof(TableSyncConfig.LookbackSeconds) => table with { LookbackSeconds = 600 },
        nameof(TableSyncConfig.MlogMaxBatchRows) => table with { MlogMaxBatchRows = 500_000 },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "not a protected boundary field")
    };

    public static TableSyncConfig Tampered(TableSyncConfig table, string field) => field switch
    {
        nameof(TableSyncConfig.ExpectedSchemaFingerprint) => table with { ExpectedSchemaFingerprint = TamperedFingerprint },
        nameof(TableSyncConfig.LegacyMappingHash) => table with { LegacyMappingHash = TamperedLegacyMappingHash },
        nameof(TableSyncConfig.Initialization) => table with { Initialization = InitializationMode.FromTime },
        nameof(TableSyncConfig.InitialTime) => table with { InitialTime = TamperedInitialTime },
        nameof(TableSyncConfig.InitialSequence) => table with { InitialSequence = 9009 },
        nameof(TableSyncConfig.LookbackSeconds) => table with { LookbackSeconds = 33 },
        nameof(TableSyncConfig.MlogMaxBatchRows) => table with { MlogMaxBatchRows = 1234 },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "not a protected boundary field")
    };

    public static TableSyncConfig Cleared(TableSyncConfig table, string field, string shape) => (field, shape) switch
    {
        (nameof(TableSyncConfig.ExpectedSchemaFingerprint), "null") => table with { ExpectedSchemaFingerprint = null },
        (nameof(TableSyncConfig.ExpectedSchemaFingerprint), "blank") => table with { ExpectedSchemaFingerprint = "   " },
        (nameof(TableSyncConfig.LegacyMappingHash), "null") => table with { LegacyMappingHash = null },
        (nameof(TableSyncConfig.LegacyMappingHash), "blank") => table with { LegacyMappingHash = "   " },
        (nameof(TableSyncConfig.Initialization), "default") => table with { Initialization = InitializationMode.RequireFull },
        (nameof(TableSyncConfig.InitialTime), "null") => table with { InitialTime = null },
        (nameof(TableSyncConfig.InitialSequence), "null") => table with { InitialSequence = null },
        (nameof(TableSyncConfig.InitialSequence), "zero") => table with { InitialSequence = 0 },
        (nameof(TableSyncConfig.LookbackSeconds), "zero") => table with { LookbackSeconds = 0 },
        (nameof(TableSyncConfig.LookbackSeconds), "default") => table with { LookbackSeconds = 120 },
        (nameof(TableSyncConfig.MlogMaxBatchRows), "null") => table with { MlogMaxBatchRows = null },
        (nameof(TableSyncConfig.MlogMaxBatchRows), "zero") => table with { MlogMaxBatchRows = 0 },
        (nameof(TableSyncConfig.MlogMaxBatchRows), "default") => table with { MlogMaxBatchRows = 200_000 },
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown cleared shape")
    };

    public static TableSyncConfig WithTuning(TableSyncConfig table, string field, int? value = null) => field switch
    {
        nameof(TableSyncConfig.BatchRowCount) => table with { BatchRowCount = value ?? 7 },
        nameof(TableSyncConfig.WriteParallelism) => table with { WriteParallelism = value ?? 3 },
        nameof(TableSyncConfig.Parallelism) => table with { Parallelism = value ?? 5 },
        nameof(TableSyncConfig.MaxBatchBytes) => table with { MaxBatchBytes = value ?? 1024 * 1024 },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "not a tuning field")
    };

    public static object? Value(TableSyncConfig table, string field) => field switch
    {
        nameof(TableSyncConfig.ExpectedSchemaFingerprint) => table.ExpectedSchemaFingerprint,
        nameof(TableSyncConfig.LegacyMappingHash) => table.LegacyMappingHash,
        nameof(TableSyncConfig.Initialization) => table.Initialization,
        nameof(TableSyncConfig.InitialTime) => table.InitialTime,
        nameof(TableSyncConfig.InitialSequence) => table.InitialSequence,
        nameof(TableSyncConfig.LookbackSeconds) => table.LookbackSeconds,
        nameof(TableSyncConfig.MlogMaxBatchRows) => table.MlogMaxBatchRows,
        nameof(TableSyncConfig.BatchRowCount) => table.BatchRowCount,
        nameof(TableSyncConfig.WriteParallelism) => table.WriteParallelism,
        nameof(TableSyncConfig.Parallelism) => table.Parallelism,
        nameof(TableSyncConfig.MaxBatchBytes) => table.MaxBatchBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "unknown field")
    };

    /// <summary>The rejection text must name field paths only and must never echo configuration values.</summary>
    public static void AssertNoValueEcho(string message)
    {
        Assert.DoesNotContain(AuthoritativeFingerprint, message, StringComparison.Ordinal);
        Assert.DoesNotContain(TamperedFingerprint, message, StringComparison.Ordinal);
        Assert.DoesNotContain(AuthoritativeLegacyMappingHash, message, StringComparison.Ordinal);
        Assert.DoesNotContain(TamperedLegacyMappingHash, message, StringComparison.Ordinal);
    }
}