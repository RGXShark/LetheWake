using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Transforms;
using LetheWake.Core.Translation;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class TransformParityTests
{
    private static readonly DateTime s_day = new(2026, 12, 1);
    private static readonly DateOnly s_partition = DateOnly.FromDateTime(s_day);
    private static readonly ColumnSchema[] s_columns =
    [
        new("ID", CanonicalType.Int64, "BIGINT", false, IsPrimaryKey: true),
        new("CREATED", CanonicalType.DateTime, "DATETIME", false),
        new("QTY", CanonicalType.Decimal, "DECIMAL", true, 18, 2),
        new("NOTE", CanonicalType.String, "VARCHAR", true, MaxLength: 80),
        new("WIDE_NUMBER", CanonicalType.Decimal, "DECIMAL", true, 38, 0),
        new("UPDATED", CanonicalType.DateTime, "DATETIME", true)
    ];
    private static readonly TableSchema s_schema = new("MES", "ORDERS", s_columns,
        SchemaFingerprint.Compute("MES", "ORDERS", s_columns));
    private static readonly TableSyncConfig s_table = new()
    {
        Name = "orders", SourceTable = "ORDERS", TargetTable = "ods_orders",
        PrimaryKeys = ["ID"], PartitionColumn = "CREATED", UpdateTimeColumn = "UPDATED",
        Columns = s_columns.Select(c => c.Name).ToList(), ResolvedSchema = s_schema,
        ChecksumNumericColumn = "QTY", ChecksumColumns = s_columns.Select(c => c.Name).ToList()
    };

    private static RowRecord Row(string? note = "active", long id = 1) =>
        new([id, s_day, 50.40m, note, "12345678901234567890123456789012345678", s_day.AddSeconds(100).AddTicks(10)],
            WatermarkTime: new DateTimeOffset(s_day, TimeSpan.Zero), WatermarkSequence: id);

    private static TransformSpec Spec(string operation, object options) =>
        new("lethewake." + operation, JsonSerializer.SerializeToElement(options));

    private static TransformSpec Filter(object? value) => Spec("filter", new { column = "NOTE", equals = value });

    private static TransformChain Chain(params TransformSpec[] transforms) =>
        TransformChain.Compile(s_table with { Transforms = [.. transforms] }, s_schema, new Registry(), false, true);

    private static async IAsyncEnumerable<RowRecord> Read(params RowRecord[] rows)
    {
        await Task.Yield();
        foreach (var row in rows) yield return row;
    }

    [Fact]
    public void EmptyChainPreservesOriginalSchemaRowAndEncoding()
    {
        using var chain = Chain();
        var row = Row();
        Assert.Same(s_schema, chain.OutputSchema);
        Assert.Same(row, chain.Apply(row));
        Assert.Same(row, chain.Apply(row, snapshot: true));
    }

    [Fact]
    public void OrderedMappingRecomputesOnlyOutputSchemaAndChecksumReferences()
    {
        using var chain = Chain(
            Spec("rename", new { column = "NOTE", to = "STATUS" }),
            Spec("map", new { column = "STATUS", values = new { active = "已激活", closed = "关闭" } }),
            Spec("filter", new { column = "STATUS", equals = "已激活" }),
            Spec("rename", new { column = "QTY", to = "AMOUNT" }),
            Spec("rename", new { column = "UPDATED", to = "MODIFIED" }));
        var input = Row();
        var output = Assert.IsType<RowRecord>(chain.Apply(input));
        Assert.Equal("已激活", output.Values[3]);
        Assert.Equal("active", input.Values[3]);
        Assert.Equal(input.WatermarkSequence, output.WatermarkSequence);
        Assert.Equal(input.WatermarkTime, output.WatermarkTime);
        Assert.Equal("NOTE", s_schema.Columns[3].Name);
        Assert.Equal("QTY", s_table.ChecksumNumericColumn);
        Assert.NotEqual(s_schema.Fingerprint, chain.OutputSchema.Fingerprint);
        Assert.Same(chain.OutputSchema, chain.OutputTable.ResolvedSchema);
        Assert.Equal(SchemaFingerprint.ComputeProjection(chain.OutputSchema, chain.OutputTable), chain.OutputSchema.Fingerprint);
        Assert.Equal(new[] { "ID", "CREATED", "AMOUNT", "STATUS", "WIDE_NUMBER", "MODIFIED" }, chain.OutputTable.Columns);
        Assert.Equal(chain.OutputTable.Columns, chain.OutputTable.ChecksumColumns);
        Assert.Equal("AMOUNT", chain.OutputTable.ChecksumNumericColumn);
        Assert.Equal("MODIFIED", chain.OutputTable.UpdateTimeColumn);
        Assert.Contains("`STATUS`", DorisSqlWriter.WriteCreateTableDdl("db", chain.OutputTable, chain.OutputSchema));
    }

    [Fact]
    public void FromMatchingToExcludedEmitsOriginalCompositeKeyAndRealDeleteNeverRunsFilters()
    {
        using var chain = Chain(Filter("active"), Spec("convert", new { column = "NOTE", type = "String", maxLength = 12 }));
        var active = Row();
        var closed = Row("closed", 2);
        Assert.Equal(RowOperation.Upsert, chain.Apply(active)!.Operation);
        Assert.Null(chain.Apply(closed, snapshot: true));
        var deletion = Assert.IsType<RowRecord>(chain.Apply(closed));
        Assert.Equal(RowOperation.Delete, deletion.Operation);
        Assert.Equal(closed.WatermarkSequence, deletion.WatermarkSequence);
        Assert.Equal(new object?[] { 2L, s_day, null, null, null, null }, deletion.Values);
        var physical = new RowRecord([2L, s_day, null, null, null, null], RowOperation.Delete, WatermarkSequence: 7);
        var deleted = Assert.IsType<RowRecord>(chain.Apply(physical));
        Assert.Equal(physical.Values, deleted.Values);
        Assert.Equal(7, deleted.WatermarkSequence);
        Assert.Equal(RowOperation.Upsert, chain.Apply(Row("active", 2))!.Operation);
        physical.Values[1] = null;
        Assert.Throws<InvalidOperationException>(() => chain.Apply(physical));
    }

    [Fact]
    public void OnlyImmutableInputsMaySkipInIncrementalModeWithoutDeleteSupport()
    {
        var table = s_table with { Transforms = [Filter("active")] };
        Assert.Throws<InvalidOperationException>(() => TransformChain.Compile(table, s_schema, new Registry(), false, false));
        using var chain = TransformChain.Compile(table, s_schema, new Registry(), true, false);
        Assert.Null(chain.Apply(Row("closed")));
        Assert.Throws<InvalidOperationException>(() => chain.Apply(Row() with { Operation = RowOperation.Delete }));
    }

    [Fact]
    public void InvalidNamesKeyEditsAndAmbiguousOptionsFailBeforeReading()
    {
        Assert.Throws<InvalidOperationException>(() => Chain(Spec("rename", new { column = "ID", to = "KEY" })));
        Assert.Throws<InvalidOperationException>(() => Chain(Spec("rename", new { column = "CREATED", to = "OTHER" })));
        Assert.Throws<InvalidOperationException>(() => Chain(Spec("rename", new { column = "NOTE", to = "qty" })));
        Assert.Throws<InvalidOperationException>(() => Chain(Spec("map", new { column = "MISSING", values = new { } })));
        Assert.Throws<InvalidOperationException>(() => Chain(Spec("filter", new { column = "NOTE", equal = "x" })));
        Assert.Throws<InvalidOperationException>(() =>
            Chain(Spec("convert", new { column = "NOTE", type = "Decimal", precision = 5, scale = 6 })));
        Assert.Throws<InvalidOperationException>(() =>
            Chain(Spec("convert", new { column = "NOTE", type = "Decimal", precision = 39, scale = 0 })));
        Assert.Throws<InvalidOperationException>(() => Chain(Filter("active") with { SemanticVersion = 2 }));
        Assert.Throws<InvalidOperationException>(() => Chain(Filter("active") with { OptionsVersion = 2 }));
    }

    [Fact]
    public void MappingPinsTransformOrderVersionsAndDictionaryContentsButNotJsonPropertyOrder()
    {
        var config = CreateConfig("unused");
        var table = s_table with { SourceName = config.Tables.Single().SourceName };
        string Identity(params TransformSpec[] steps) =>
            TablePlan.Create(config, table with { Transforms = [.. steps] }).MappingHash;
        var first = Spec("map", new { column = "NOTE", values = new { a = "a", b = "b" } });
        var second = Spec("rename", new { column = "QTY", to = "AMOUNT" });
        Assert.Equal(Identity(first), Identity(Spec("map", new { values = new { b = "b", a = "a" }, column = "NOTE" })));
        Assert.NotEqual(Identity(first), Identity(Spec("map", new { column = "NOTE", values = new { a = "x", b = "b" } })));
        Assert.NotEqual(Identity(first), Identity(first with { SemanticVersion = 2 }));
        Assert.NotEqual(Identity(first, second), Identity(second, first));
    }

    [Fact]
    public void ExactDecimalAndTimestampConversionsAreInvariantAndNeverRound()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            var options = Spec("convert", new { column = "NOTE", type = "Decimal", precision = 38, scale = 2 });
            var bytes = new List<byte[]>();
            foreach (var locale in new[] { "en-US", "de-DE", "zh-CN" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(locale);
                using var chain = Chain(options);
                const string text = "123456789012345678901234567890123456.78";
                var converted = chain.Apply(Row(text))!;
                Assert.Equal(text, converted.Values[3]);
                using var encoder = new DorisRowEncoder();
                encoder.AppendRow(converted);
                bytes.Add(encoder.DetachRawCopy());
                Assert.Throws<InvalidOperationException>(() => chain.Apply(Row("1,25")));
                Assert.Throws<InvalidOperationException>(() => chain.Apply(Row("1.234")));
                Assert.Throws<InvalidOperationException>(() => chain.Apply(Row("1" + text)));
                Assert.Equal("0.00", chain.Apply(Row("-.00"))!.Values[3]);
            }
            Assert.All(bytes, payload => Assert.Equal(bytes[0], payload));
            using var time = Chain(Spec("convert", new { column = "NOTE", type = "DateTime" }));
            Assert.Equal(s_day.AddTicks(10), time.Apply(Row("2026-12-01 00:00:00.000001"))!.Values[3]);
            Assert.Throws<InvalidOperationException>(() => time.Apply(Row("2026-12-01 00:00:00.0000001")));
            Assert.Throws<InvalidOperationException>(() => time.Apply(Row("2026-12-01T00:00:00+08:00")));
            using var approximate = Chain(Spec("convert", new { column = "WIDE_NUMBER", type = "Double" }));
            Assert.Throws<InvalidOperationException>(() => approximate.Apply(Row()));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void NullEmptyAndUnknownDictionaryKeysRemainDistinct()
    {
        using var map = Chain(Spec("map", new { column = "NOTE", values = new Dictionary<string, string> { [""] = "empty" } }));
        Assert.Null(map.Apply(Row(null))!.Values[3]);
        Assert.Equal("empty", map.Apply(Row(""))!.Values[3]);
        Assert.Equal("unknown", map.Apply(Row("unknown"))!.Values[3]);
        using var filter = Chain(Filter(null));
        Assert.NotNull(filter.Apply(Row(null), true));
        Assert.Null(filter.Apply(Row(""), true));
    }

    [Theory]
    [InlineData("-0.0", "0")]
    [InlineData("+0.00000", "-0")]
    [InlineData("1.2500e+2", "125")]
    [InlineData("0.100", "1e-1")]
    public void EquivalentFloatingPointSpellingsNeverGenerateADelete(string text, string expected)
    {
        using var chain = Chain(Spec("convert", new { column = "NOTE", type = "Double" }), Filter(expected));
        Assert.Equal(RowOperation.Upsert, chain.Apply(Row(text))!.Operation);
        Assert.Equal(RowOperation.Upsert, chain.Apply(Row(text), true)!.Operation);
    }

    [Theory]
    [InlineData("9007199254740993")]
    [InlineData("1000000000000000100")]
    [InlineData("1e23")]
    [InlineData("0.10000000000000001")]
    [InlineData("1e-400")]
    [InlineData("42\0")]
    public void LossyNumericInputsAndPredicatesFailBeforeTheyCanSilentlyMatch(string text)
    {
        var convert = Spec("convert", new { column = "NOTE", type = "Double" });
        using var chain = Chain(convert, Filter("0"));
        Assert.Throws<InvalidOperationException>(() => chain.Apply(Row(text)));
        Assert.Throws<InvalidOperationException>(() => Chain(convert, Filter(text)));
    }

    [Fact]
    public async Task IndependentScanMatchesKnownOracleMySqlDorisFingerprint()
    {
        // These rows and checksums were measured on all three databases. The input note
        // differs; only after the map will this independent pass reproduce the reference.
        using var chain = Chain(
            Spec("map", new { column = "NOTE", values = new { active = "中文|A" } }),
            Spec("rename", new { column = "QTY", to = "AMOUNT" }));
        var second = new RowRecord([2L, s_day, "-.28", null, "-1", s_day.AddHours(23).AddSeconds(40).AddTicks(20)]);
        var expected = new PartitionFingerprint(s_partition, 2, 50.12m, 3340019376L);
        Assert.Equal(expected, await chain.FingerprintAsync(Read(Row(), second), s_partition, default));
        Assert.Equal(expected, await chain.FingerprintAsync(Read(second, Row()), s_partition, default));
        Assert.NotEqual(expected, await chain.FingerprintAsync(Read(Row("changed"), second), s_partition, default));
    }

    [Theory]
    [InlineData(100, 90)]
    [InlineData(100, 0)]
    [InlineData(0, 0)]
    public async Task SnapshotCountsOutputsAndPreservesEmptySqlSums(int read, int kept)
    {
        using var chain = Chain(Filter("active"));
        var rows = Enumerable.Range(0, read).Select(i => Row(i < kept ? "active" : "closed", i)).ToArray();
        var actual = await chain.FingerprintAsync(Read(rows), s_partition, default);
        Assert.Equal(kept, actual.RowCount);
        Assert.Equal(kept == 0 ? null : kept * 50.40m, actual.NumericChecksum);
        Assert.Equal(kept == 0, actual.HashChecksum is null);
        Assert.Equal(kept, rows.Count(row => chain.Apply(row, true) is not null));
    }

    [Fact]
    public async Task WrongDayDeleteCancellationAndPluginErrorsCannotProveAnEmptyPartition()
    {
        using var chain = Chain(Filter("active"));
        var wrong = Row("closed");
        wrong.Values[1] = s_day.AddDays(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => chain.FingerprintAsync(Read(wrong), s_partition, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            chain.FingerprintAsync(Read(Row("closed") with { Operation = RowOperation.Delete }), s_partition, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            chain.FingerprintAsync(Read(), s_partition, new CancellationToken(true)));
        using var broken = External(new Plugin(_ => throw new ArithmeticException()));
        await Assert.ThrowsAsync<ArithmeticException>(() => broken.FingerprintAsync(Read(Row()), s_partition, default));
        var withoutChecksum = s_table with { ChecksumColumns = [], ChecksumNumericColumn = null, Transforms = [Filter("active")] };
        using var noProof = TransformChain.Compile(withoutChecksum, s_schema, new Registry(), false, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => noProof.FingerprintAsync(Read(), s_partition, default));
    }

    [Fact]
    public async Task SumPreservesCancellationBeyondSystemDecimalAndNeverRoundsAnOversizedResult()
    {
        var table = s_table with { ChecksumNumericColumn = "WIDE_NUMBER", Transforms = [Filter("active")] };
        using var chain = TransformChain.Compile(table, s_schema, new Registry(), false, true);
        var a = Row();
        var b = Row(id: 2);
        b.Values[4] = "-12345678901234567890123456789012345677";
        var exact = await chain.FingerprintAsync(Read(a, b), s_partition, default);
        Assert.Equal(1m, exact.NumericChecksum);
        await Assert.ThrowsAsync<InvalidOperationException>(() => chain.FingerprintAsync(Read(a), s_partition, default));
    }

    [Fact]
    public void ExternalStepCannotRewriteKeySkipWithoutCapabilityOrRetainAnOutputBuffer()
    {
        using var key = External(new Plugin(v => { var row = v.ToArray(); row[0] = 2L; return row; }));
        Assert.Throws<InvalidOperationException>(() => key.Apply(Row()));
        using var skip = External(new Plugin(_ => null));
        Assert.Throws<InvalidOperationException>(() => skip.Apply(Row()));
        using var badType = External(new Plugin(v => { var row = v.ToArray(); row[3] = 42; return row; }));
        Assert.Throws<InvalidOperationException>(() => badType.Apply(Row()));
        object?[]? retained = null;
        using var valid = External(new Plugin(v =>
        {
            Assert.False(v is object?[]);
            return retained = v.ToArray();
        }));
        var output = valid.Apply(Row())!;
        retained![0] = -1;
        Assert.Equal(1L, output.Values[0]);
    }

    [Fact]
    public void ExternalBinaryFieldsAreDetachedOnBothSidesOfTheCallback()
    {
        byte[]? retained = null;
        var plugin = new Plugin(values =>
        {
            retained = (byte[])values[3]!;
            retained[0] = 3;
            return values.ToArray();
        });
        var columns = s_columns.ToArray();
        columns[3] = new("NOTE", CanonicalType.Binary, "RAW", true);
        var table = s_table with { Transforms = [new(plugin.Descriptor.Id, JsonSerializer.SerializeToElement(new { }))] };
        using var chain = TransformChain.Compile(table, s_schema with { Columns = columns }, new Registry(plugin), false, true);
        var row = Row();
        row.Values[3] = new byte[] { 1, 2 };
        var output = chain.Apply(row)!;
        retained![0] = 4;
        Assert.Equal(new byte[] { 1, 2 }, row.Values[3]);
        Assert.Equal(new byte[] { 3, 2 }, output.Values[3]);
    }

    [Fact]
    public void ExternalInstancesAreSerializedAndDisposedExactlyOnceAlsoWhenDescriptionFails()
    {
        var active = 0;
        var plugin = new Plugin(values =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            try { Thread.SpinWait(500); return values.ToArray(); }
            finally { Interlocked.Decrement(ref active); }
        });
        var chain = External(plugin);
        Parallel.For(0, 200, i => Assert.Equal((long)i, chain.Apply(Row(id: i))!.Values[0]));
        chain.Dispose();
        chain.Dispose();
        Assert.Equal(1, plugin.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => chain.Apply(Row()));
        var broken = new Plugin(v => v.ToArray()) { FailOnDescribe = true };
        Assert.Throws<InvalidOperationException>(() => External(broken));
        Assert.Equal(1, broken.DisposeCount);
    }

    private static TransformChain External(Plugin plugin) =>
        TransformChain.Compile(s_table with { Transforms = [new(plugin.Descriptor.Id, JsonSerializer.SerializeToElement(new { }))] },
            s_schema, new Registry(plugin), false, true);

    private sealed class Registry(params IProvider[] extra) : IConnectorRegistry
    {
        public IReadOnlyList<PluginEntry> Entries { get; } = TransformChain.BuiltIns.Concat(extra)
            .Select(p => new PluginEntry(p, "test", "1", "test-digest")).ToArray();
        public IReadOnlyList<PluginDiagnostic> Diagnostics => [];
        public string CatalogVersion => "test";
        public void Dispose() { }
    }

    private sealed class Plugin(Func<IReadOnlyList<object?>, object?[]?> apply) : ITransformConnector, ITransform
    {
        public ProviderDescriptor Descriptor => new("sample.test", "transform", 1, 1, ["transform"], []);
        public bool FailOnDescribe { get; init; }
        public int DisposeCount { get; private set; }
        public ITransform Create(JsonElement options) => this;
        public TableSchema Describe(TableSchema input) => FailOnDescribe ? throw new InvalidOperationException() : input;
        public object?[]? Apply(IReadOnlyList<object?> values) => apply(values);
        public void Dispose() => DisposeCount++;
    }

    [Theory]
    [InlineData(90, false)]
    [InlineData(0, false)]
    [InlineData(90, true)]
    public async Task EngineVerifiesEmittedRowsAndCommitsOnlyProvenBatches(int kept, bool shortWrite)
    {
        using var fixture = new EngineFixture();
        fixture.Source.Kept = kept;
        fixture.Sink.ShortWrite = shortWrite;
        var preview = await fixture.Engine.PreviewTableAsync(fixture.Config, fixture.Table, 4, default);
        Assert.Equal("AMOUNT", preview.Columns[1]);
        Assert.Equal(Math.Min(kept, 4), preview.Rows.Count);
        Assert.Empty(fixture.Sink.StreamLoads);
        var report = await fixture.Engine.RunTableSyncAsync(fixture.Config, fixture.Table, SyncMode.Full, default);
        Assert.Equal(!shortWrite, report.Succeeded);
        Assert.Equal(100, report.RowsRead);
        Assert.Equal(100 - kept, report.RowsSkippedByTransform);
        Assert.Equal(kept, report.RowsEmitted);
        Assert.Equal(shortWrite ? 0 : kept, report.RowsVerified);
        Assert.Equal(kept > 0 ? 1 : 0, fixture.Sink.StreamLoads.Count);
        var reopened = new SqliteStateStore(fixture.Config.StateDbPath);
        var stored = await reopened.GetCheckpointAsync(fixture.Identity, default);
        if (shortWrite)
        {
            Assert.Null(stored);
            Assert.Empty(fixture.Sink.RefreshedMvs);
            Assert.Equal(0, fixture.Source.AckCount);
            Assert.Single(await reopened.GetOpenBatchesAsync(fixture.Identity, default));
            return;
        }
        Assert.NotNull(stored);
        Assert.Equal(EngineSource.Boundary, stored.LastUpdateTime);
        Assert.Empty(await reopened.GetOpenBatchesAsync(fixture.Identity, default));
        Assert.Equal(kept > 0 ? 1 : 0, fixture.Sink.RefreshedMvs.Count);
        var history = Assert.Single(await reopened.GetRecentSyncReportsAsync(fixture.Table.Name, 5, default));
        Assert.Equal(report.RowsRead, history.RowsRead);
        Assert.Equal(report.RowsSkippedByTransform, history.RowsSkippedByTransform);
        Assert.Equal(report.RowsEmitted, history.RowsEmitted);
        Assert.Equal(report.RowsVerified, history.RowsVerified);
    }

    [Fact]
    public async Task EngineDeletesRowsLeavingThePredicateAndRetainsTheInputPosition()
    {
        using var fixture = new EngineFixture();
        var full = await fixture.Engine.RunTableSyncAsync(fixture.Config, fixture.Table, SyncMode.Full, default);
        Assert.True(full.Succeeded, full.ErrorMessage);
        fixture.Sink.Rows.Clear();
        var incremental = await fixture.Engine.RunTableSyncAsync(fixture.Config, fixture.Table, SyncMode.Incremental, default);
        Assert.True(incremental.Succeeded, incremental.ErrorMessage);
        Assert.Equal(2, incremental.RowsRead);
        Assert.Equal(2, incremental.RowsVerified);
        Assert.Equal(0, incremental.RowsSkippedByTransform);
        Assert.Equal(new[] { "2", "3" }, fixture.Sink.Rows.Select(fields => fields[0]));
        Assert.All(fixture.Sink.Rows, fields =>
        {
            Assert.StartsWith("2026-12-10 ", fields[2]);
            Assert.Equal("1", fields[^1]);
        });
        var stored = await fixture.Store.GetCheckpointAsync(fixture.Identity, default);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), stored!.LastUpdateTime);
    }

    [Fact]
    public async Task RepeatedFilteredFullDeletesDepartedKeysAndAChangedRuleCannotReuseTheTarget()
    {
        using var fixture = new EngineFixture();
        var first = await fixture.Engine.RunTableSyncAsync(fixture.Config, fixture.Table, SyncMode.Full, default);
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.Equal(90, first.RowsVerified);
        fixture.Sink.Rows.Clear();
        fixture.Source.Kept = 0;
        var repeated = await fixture.Engine.RunTableSyncAsync(fixture.Config, fixture.Table, SyncMode.Full, default);
        Assert.True(repeated.Succeeded, repeated.ErrorMessage);
        Assert.Equal(100, repeated.RowsVerified);
        Assert.All(fixture.Sink.Rows, row => Assert.Equal("1", row[^1]));
        var changed = fixture.Table with
        {
            Transforms = [fixture.Table.Transforms[0], Spec("filter", new { column = "AMOUNT", equals = 15 })]
        };
        var checkpoint = await fixture.Store.GetCheckpointAsync(fixture.Identity, default);
        var blocked = await fixture.Engine.RunTableSyncAsync(fixture.Config with { Tables = [changed] }, changed, SyncMode.Full, default);
        Assert.Equal("filter_target_requires_rebuild", blocked.ErrorMessage);
        Assert.Equal(0, blocked.BatchesSent);
        Assert.Equal(checkpoint, await fixture.Store.GetCheckpointAsync(fixture.Identity, default));
    }

    [Fact]
    public async Task InspectionAndRebuildUseIndependentTransformedSourcePasses()
    {
        using var fixture = new EngineFixture();
        var inspection = await fixture.Engine.RunInspectionAsync(fixture.Config, fixture.Table, false, default);
        Assert.True(inspection.Succeeded, inspection.ErrorMessage);
        Assert.Empty(inspection.Mismatches);
        Assert.Empty(fixture.Sink.StreamLoads);
        Assert.Empty(fixture.Sink.ReplacedPartitions);
        var before = fixture.Source.PartitionReads;
        Assert.True(before > 0);
        var report = await fixture.Engine.RebuildPartitionAsync(fixture.Config, fixture.Table, s_partition, default);
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(100, report.RowsRead);
        Assert.Equal(10, report.RowsSkippedByTransform);
        Assert.Equal(90, report.RowsVerified);
        Assert.Equal(90, fixture.Sink.Rows.Count);
        Assert.Single(fixture.Sink.ReplacedPartitions);
        // Expected source, actual transfer, check immediately before swap, check after swap.
        Assert.True(fixture.Source.PartitionReads - before >= 4);
        Assert.Null(await fixture.Store.GetCheckpointAsync(fixture.Identity, default));
    }

    [Fact]
    public async Task EqualCountsButWrongTransformedChecksumCannotReplaceTheFormalPartition()
    {
        using var fixture = new EngineFixture();
        fixture.Sink.WrongTemporarySum = true;
        var report = await fixture.Engine.RebuildPartitionAsync(fixture.Config, fixture.Table, s_partition, default);
        Assert.False(report.Succeeded);
        Assert.Single(fixture.Sink.StreamLoads);
        Assert.Empty(fixture.Sink.ReplacedPartitions);
        Assert.Empty(fixture.Sink.RefreshedMvs);
        Assert.Equal(1, fixture.Sink.DropCount);
    }

    private sealed class EngineFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lethewake-transform-");
        public LetheWakeConfig Config { get; }
        public TableSyncConfig Table => Config.Tables.Single();
        public PipelineIdentity Identity => TablePlan.Create(Config, Table).Identity;
        public EngineSource Source { get; } = new();
        public EngineSink Sink { get; } = new();
        public SqliteStateStore Store { get; }
        public SyncEngineService Engine { get; }

        public EngineFixture()
        {
            var config = CreateConfig(Path.Combine(_directory.FullName, "state.db"));
            var table = config.Tables.Single() with
            {
                BatchRowCount = 1000, WriteParallelism = 1, ChecksumNumericColumn = "QTY",
                Transforms =
                [
                    Spec("rename", new { column = "QTY", to = "AMOUNT" }),
                    Spec("filter", new { column = "AMOUNT", equals = 10 })
                ]
            };
            Config = config with
            {
                Tables = [table], Doris = config.Doris with { Compression = CompressionKind.None },
                Inspection = config.Inspection with { HotWindowDays = 1 }
            };
            Store = new SqliteStateStore(Config.StateDbPath);
            Engine = new SyncEngineService([Source], Sink, Store);
        }

        public void Dispose()
        {
            TestDatabase.Release(Config.StateDbPath);
            _directory.Delete(true);
        }
    }

    private sealed class EngineSource : FakeSourceAdapter, ISourceBoundary
    {
        public static readonly DateTimeOffset Boundary = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public int Kept { get; set; } = 90;
        public int PartitionReads { get; private set; }
        public Task<SyncWatermark> CaptureBoundaryAsync(SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult(new SyncWatermark(Boundary, null, Boundary));

        public override IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SplitSpec split, CancellationToken ct) => Generate(table, Boundary.Date, split.SplitId == "s1" ? 0 : 100, ct);

        public override IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection, TableSyncConfig table,
            DateOnly partitionDay, CancellationToken ct)
        {
            PartitionReads++;
            return Generate(table, partitionDay.ToDateTime(TimeOnly.MinValue), 100, ct);
        }

        private async IAsyncEnumerable<RowRecord> Generate(TableSyncConfig table, DateTime day, int count,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Assert.Equal("QTY", table.Columns[1]);
            await Task.Yield();
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var observed = Boundary.AddMinutes(1);
                yield return new RowRecord([(long)i, i < Kept ? 10m : 20m, day, observed.DateTime], WatermarkTime: observed);
            }
        }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            throw new InvalidOperationException("raw_source_checksum_cannot_verify_transformed_rows");
    }

    private sealed class EngineSink : FakeDorisSink
    {
        public bool ShortWrite { get; set; }
        public bool WrongTemporarySum { get; set; }
        public int DropCount { get; private set; }
        public List<string[]> Rows { get; } = [];

        public override async Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporaryPartitionName, CancellationToken ct)
        {
            Assert.Equal("AMOUNT", table.Columns[1]);
            Assert.Equal("AMOUNT", table.ResolvedSchema!.Columns[1].Name);
            var text = Encoding.UTF8.GetString(payload.Span);
            Rows.AddRange(text.Split((char)DorisRowEncoder.LineDelimiter, StringSplitOptions.RemoveEmptyEntries)
                .Select(row => row.Split((char)DorisRowEncoder.ColumnSeparator)));
            var result = await base.WriteStreamLoadAsync(sink, table, payload, label, compression, temporaryPartitionName, ct);
            return ShortWrite ? result with { LoadedRows = result.LoadedRows - 1 } : result;
        }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(DorisSinkConfig sink,
            TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct)
        {
            Assert.Equal("AMOUNT", table.ChecksumNumericColumn);
            return Task.FromResult<IReadOnlyList<PartitionFingerprint>>([new(toDay, 90, 900m)]);
        }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(DorisSinkConfig sink,
            TableSyncConfig table, DateOnly day, string name, CancellationToken ct)
        {
            Assert.Equal("AMOUNT", table.ChecksumNumericColumn);
            var sum = Rows.Sum(fields => decimal.Parse(fields[1], CultureInfo.InvariantCulture));
            return Task.FromResult<IReadOnlyList<PartitionFingerprint>>([new(day, Rows.Count, WrongTemporarySum ? sum - 1 : sum)]);
        }

        public override Task DropTemporaryPartitionIfExistsAsync(DorisSinkConfig sink, TableSyncConfig table, string name, CancellationToken ct)
        {
            DropCount++;
            return Task.CompletedTask;
        }
    }
}
