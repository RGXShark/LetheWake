using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1-FIX-01 / P0-2: trusted binding from one frozen configuration. The caller's table selects a frozen table
/// by name and must be deeply value-equal to it; it can never replace the current configuration's table.
/// </summary>
public sealed class W1Fix01BindingTests
{
    // ------------------------------------------------------------------------------------------------
    // Positive controls: deep value equivalence is required, reference identity is not.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void SameValues_IndependentCopies_AreAccepted()
    {
        var (config, table) = NewConfig();

        var withCopy = table with { };
        Assert.NotSame(table, withCopy);
        Assert.True(BoundExecutionTableEquivalence.AreEquivalent(table, withCopy));

        var direct = ExecutionBindingFactory.CreateContext(config, withCopy);
        Assert.Equal(config.ProjectName, direct.Identity.ProjectName);
        Assert.Equal(table.Name, direct.Binding.TableName);
        Assert.Equal(ExecutionSnapshot.Create(config).Bind(0).Identity, direct.Identity);

        // A full JSON round trip creates entirely new lists/enums/strings and must also be accepted.
        var roundTripped = JsonSerializer.Deserialize<TableSyncConfig>(JsonSerializer.Serialize(table))!;
        Assert.NotSame(table, roundTripped);
        Assert.NotSame(table.Columns, roundTripped.Columns);
        Assert.True(BoundExecutionTableEquivalence.AreEquivalent(table, roundTripped));
        var viaJson = ExecutionBindingFactory.CreateContext(config, roundTripped);
        Assert.Equal(direct.Identity, viaJson.Identity);
        Assert.Equal(direct.MappingHash, viaJson.MappingHash);
        Assert.Equal(direct.TargetKey, viaJson.TargetKey);
        Assert.Equal(direct.TargetScope, viaJson.TargetScope);
    }

    [Fact]
    public void LogicalName_DifferentFromPhysicalTable_IsAccepted()
    {
        var (config, table) = NewConfig();
        Assert.NotEqual(table.Name, table.TargetTable);
        Assert.NotEqual(table.Name, table.SourceTable);

        var context = ExecutionBindingFactory.CreateContext(config, table);

        Assert.Equal(table.Name, context.Binding.TableName);
        Assert.Equal(table.TargetTable, context.ExpectedTarget.TargetTable);
        Assert.Equal(table.SourceTable, context.GetFrozenTable().SourceTable);
        Assert.Equal(table.Name, context.Binding.Plan.Identity.TableName);
        Assert.Equal(ExecutionSnapshot.Create(config).Bind(table.Name).Identity, context.Identity);
    }

    [Fact]
    public void LegalCredentialRotation_KeepsBindingSame_AndIsAccepted()
    {
        var (config, table) = NewConfig();
        var beforeSource = new SourceConnectionConfig
        {
            Kind = SourceKind.Oracle,
            ConnectionString = "Data Source=db.example;User Id=MES;Password=old-password;"
        };
        var beforeConfig = config with { Sources = ReplaceSource(config.Sources, "mes_oracle", beforeSource) };
        var before = ExecutionBindingFactory.CreateContext(beforeConfig, beforeConfig.Tables[0]).Binding;

        var rotatedConfig = beforeConfig with
        {
            Doris = beforeConfig.Doris with { Password = "rotated-sink-secret", PasswordEnv = null, UsernameEnv = null },
            Sources = ReplaceSource(beforeConfig.Sources, "mes_oracle",
                beforeSource with { ConnectionString = "Data Source=db.example;User Id=MES;Password=new-password;" })
        };
        var after = ExecutionBindingFactory.CreateContext(rotatedConfig, rotatedConfig.Tables[0]).Binding;

        Assert.Equal(before.MappingHash, after.MappingHash);
        Assert.Equal(before.TargetKey, after.TargetKey);
        Assert.Equal(before.TargetScope, after.TargetScope);
        Assert.Equal(before.SnapshotFingerprint, after.SnapshotFingerprint);
        Assert.True(after.Check(ExecutionBindingReference.FromIdentity(before.Identity, before.ExpectedTarget)).IsSame);
        Assert.True(BoundExecutionTableEquivalence.AreEquivalent(table, rotatedConfig.Tables[0]));
    }

    // ------------------------------------------------------------------------------------------------
    // P0-2: a same-name table from an older configuration must never overwrite the frozen current one.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void StaleTable_SameName_DifferentTarget_IsRejected_AndConfigStaysCurrent()
    {
        var (config, old) = NewConfig();
        config.Tables[0] = old with { TargetTable = "new_destination" };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));

        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("TargetTable", error.Message, StringComparison.Ordinal);
        Assert.Equal("new_destination", config.Tables[0].TargetTable);
        Assert.DoesNotContain("new_destination", old.TargetTable, StringComparison.Ordinal);

        // The current table still binds, and its target is the new destination (never the stale one).
        var current = ExecutionBindingFactory.CreateContext(config, config.Tables[0]);
        Assert.Equal("new_destination", current.ExpectedTarget.TargetTable);
        Assert.NotEqual(old.TargetTable, current.ExpectedTarget.TargetTable);
    }

    [Fact]
    public void StaleRejection_IsSideEffectFree()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"w1fix01_sidefree_{Guid.NewGuid():N}.db");
        var config = CreateConfig(dbPath);
        var old = config.Tables[0];
        config.Tables[0] = old with { TargetTable = "new_destination" };
        var snapshotBefore = ExecutionSnapshot.Create(config).Bind(0).Identity;

        Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));

        Assert.False(File.Exists(dbPath), "binding rejection must not touch the state store");
        Assert.Single(config.Tables);
        Assert.Equal("new_destination", config.Tables[0].TargetTable);
        Assert.Equal(snapshotBefore, ExecutionSnapshot.Create(config).Bind(0).Identity);
    }

    [Fact]
    public void SameName_DifferentSource_IsRejected()
    {
        var (config, old) = NewConfig();
        config.Tables[0] = old with { SourceTable = "OTHER_SOURCE_TABLE" };
        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("SourceTable", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SameName_DifferentPrimaryKeys_ContentOrOrder_IsRejected()
    {
        var (config, old) = NewConfig();

        var contentConfig = config with { Tables = [old with { PrimaryKeys = ["QTY"] }] };
        var contentError = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(contentConfig, old));
        Assert.StartsWith("execution_binding_stale_table", contentError.Message, StringComparison.Ordinal);
        Assert.Contains("PrimaryKeys", contentError.Message, StringComparison.Ordinal);

        var orderedConfig = config with { Tables = [old with { PrimaryKeys = ["ORDER_ID", "QTY"] }] };
        var swapped = old with { PrimaryKeys = ["QTY", "ORDER_ID"] };
        var orderError = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(orderedConfig, swapped));
        Assert.StartsWith("execution_binding_stale_table", orderError.Message, StringComparison.Ordinal);
        Assert.Contains("PrimaryKeys[0]", orderError.Message, StringComparison.Ordinal);
        Assert.NotEmpty(BoundExecutionTableEquivalence.Differences(orderedConfig.Tables[0], swapped));
    }

    [Fact]
    public void SameName_DifferentColumns_IsRejected()
    {
        var (config, old) = NewConfig();
        var reduced = old with { Columns = [.. old.Columns.Take(2)] };
        config = config with { Tables = [reduced] };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("Columns", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SameName_DifferentPartitionOrUpdateTimeColumn_IsRejected()
    {
        var (config, old) = NewConfig();
        var changed = old with { PartitionColumn = null, UpdateTimeColumn = "CREATE_TIME" };
        config = config with { Tables = [changed] };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("PartitionColumn", error.Message, StringComparison.Ordinal);
        Assert.Contains("UpdateTimeColumn", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SameName_DifferentDownstreamViews_IsRejected()
    {
        var (config, old) = NewConfig();
        config.Tables[0] = old with { DownstreamMaterializedViews = ["other_mv"] };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("DownstreamMaterializedViews", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SameName_DifferentTransformPluginOptions_IsRejected()
    {
        var (config, table) = NewConfig();
        var filtered = table with { Transforms = [Filter("QTY", 10)] };
        config.Tables[0] = filtered;
        var changed = filtered with { Transforms = [Filter("QTY", 20)] };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, changed));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("Transforms", error.Message, StringComparison.Ordinal);

        // Same options in a different JsonElement instance (another document) are still equivalent.
        var sameAgain = filtered with { Transforms = [Filter("QTY", 10)] };
        Assert.NotNull(ExecutionBindingFactory.CreateContext(config, sameAgain));
    }

    [Fact]
    public void SameName_DifferentMlogAndIncrementalStrategy_IsRejected()
    {
        var (config, old) = NewConfig();
        config.Tables[0] = old with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            PurgeOracleMlogAfterSync = true,
            Initialization = InitializationMode.FromSequence,
            InitialSequence = 0
        };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("IncrementalStrategy", error.Message, StringComparison.Ordinal);
        Assert.Contains("OracleMlogTable", error.Message, StringComparison.Ordinal);
        Assert.Contains("DedicatedOracleMlog", error.Message, StringComparison.Ordinal);
        Assert.Contains("PurgeOracleMlogAfterSync", error.Message, StringComparison.Ordinal);
        // W1-FIX-02 A01: Initialization/InitialSequence are protected boundary fields again and are
        // reported together with the other stale semantic fields.
        Assert.Contains("Initialization", error.Message, StringComparison.Ordinal);
        Assert.Contains("InitialSequence", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WhitelistedRuntimeParameters_AreApplied_WithoutChangingTheBinding()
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

        // Derived identity / mapping / target fields are exactly those of the frozen configuration's binding.
        Assert.Equal(baseline.Identity, context.Identity);
        Assert.Equal(baseline.MappingHash, context.MappingHash);
        Assert.Equal(baseline.TargetKey, context.TargetKey);
        Assert.Equal(baseline.ExpectedTarget, context.ExpectedTarget);
        Assert.Equal(baseline.TargetScope, context.TargetScope);
        Assert.Equal(baseline.SnapshotFingerprint, context.SnapshotFingerprint);

        // The execution copy takes only the explicitly whitelisted runtime parameters from the caller.
        var frozen = context.GetFrozenTable();
        Assert.Equal(7, frozen.BatchRowCount);
        Assert.Equal(3, frozen.WriteParallelism);
        Assert.Equal(5, frozen.Parallelism);
        Assert.Equal(1024 * 1024, frozen.MaxBatchBytes);

        // W1-FIX-02 A01: the seven protected boundary fields stay exactly those of the frozen configuration.
        Assert.Equal(table.LookbackSeconds, frozen.LookbackSeconds);
        Assert.Equal(table.MlogMaxBatchRows, frozen.MlogMaxBatchRows);
        Assert.Equal(table.Initialization, frozen.Initialization);
        Assert.Equal(table.InitialTime, frozen.InitialTime);
        Assert.Equal(table.InitialSequence, frozen.InitialSequence);
        Assert.Equal(table.ExpectedSchemaFingerprint, frozen.ExpectedSchemaFingerprint);
        Assert.Equal(table.LegacyMappingHash, frozen.LegacyMappingHash);
        Assert.Equal(7, context.GetFrozenConfig().Tables[0].BatchRowCount);

        // The original configuration object is untouched.
        Assert.Equal(table.BatchRowCount, config.Tables[0].BatchRowCount);
        Assert.Equal(table.Initialization, config.Tables[0].Initialization);

        // A protected field conflict is still rejected even when runtime parameters are also present.
        var conflicting = tuned with { TargetTable = "other_table" };
        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, conflicting));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("TargetTable", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BatchRowCount", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeParameterWhitelist_IsExactlyTheRulingSet()
    {
        foreach (var name in new[]
                 {
                     nameof(TableSyncConfig.BatchRowCount),
                     nameof(TableSyncConfig.WriteParallelism),
                     nameof(TableSyncConfig.Parallelism),
                     nameof(TableSyncConfig.MaxBatchBytes)
                 })
        {
            Assert.True(BoundExecutionTableEquivalence.IsRuntimeParameter(name), name);
        }

        foreach (var name in new[]
                 {
                     nameof(TableSyncConfig.SourceName),
                     nameof(TableSyncConfig.SourceSchema),
                     nameof(TableSyncConfig.SourceTable),
                     nameof(TableSyncConfig.TargetName),
                     nameof(TableSyncConfig.TargetTable),
                     nameof(TableSyncConfig.PrimaryKeys),
                     nameof(TableSyncConfig.Columns),
                     nameof(TableSyncConfig.PartitionColumn),
                     nameof(TableSyncConfig.UpdateTimeColumn),
                     nameof(TableSyncConfig.ChecksumColumns),
                     nameof(TableSyncConfig.IncrementalStrategy),
                     nameof(TableSyncConfig.StrategyId),
                     nameof(TableSyncConfig.OracleMlogTable),
                     nameof(TableSyncConfig.DedicatedOracleMlog),
                     nameof(TableSyncConfig.PurgeOracleMlogAfterSync),
                     nameof(TableSyncConfig.Transforms),
                     nameof(TableSyncConfig.DownstreamMaterializedViews),
                     nameof(TableSyncConfig.PipelineId),
                     nameof(TableSyncConfig.ChecksumNumericColumn),
                     nameof(TableSyncConfig.ResolvedSchema),
                     nameof(TableSyncConfig.LookbackSeconds),
                     nameof(TableSyncConfig.MlogMaxBatchRows),
                     nameof(TableSyncConfig.Initialization),
                     nameof(TableSyncConfig.InitialTime),
                     nameof(TableSyncConfig.InitialSequence),
                     nameof(TableSyncConfig.ExpectedSchemaFingerprint),
                     nameof(TableSyncConfig.LegacyMappingHash)
                 })
        {
            Assert.False(BoundExecutionTableEquivalence.IsRuntimeParameter(name), name);
        }
    }

    public static IEnumerable<object[]> ProtectedBoundaryFields =>
        new[]
        {
            nameof(TableSyncConfig.ExpectedSchemaFingerprint),
            nameof(TableSyncConfig.LegacyMappingHash),
            nameof(TableSyncConfig.Initialization),
            nameof(TableSyncConfig.InitialTime),
            nameof(TableSyncConfig.InitialSequence),
            nameof(TableSyncConfig.LookbackSeconds),
            nameof(TableSyncConfig.MlogMaxBatchRows)
        }.Select(static fieldName => new object[] { fieldName });

    [Theory]
    [MemberData(nameof(ProtectedBoundaryFields))]
    public void ProtectedBoundaryField_OverrideIsRejected_WithFieldName(string field)
    {
        var (config, table) = NewConfig();
        var current = W1Fix02A01Boundary.Authoritative(table, field);
        config = config with { Tables = [current] };

        var error = Assert.Throws<InvalidOperationException>(
            () => ExecutionBindingFactory.CreateContext(config, table));

        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
        Assert.False(BoundExecutionTableEquivalence.IsRuntimeParameter(field));
    }

    [Fact]
    public void SameName_DifferentPipelineId_IsRejected()
    {
        var (config, old) = NewConfig();
        config.Tables[0] = old with { PipelineId = "orders-02" };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, old));
        Assert.StartsWith("execution_binding_stale_table", error.Message, StringComparison.Ordinal);
        Assert.Contains("PipelineId", error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------------
    // Missing / conflicting identity selection.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void MissingTable_WhileConfigHasTables_IsRejected_AndNotAppended()
    {
        var (config, table) = NewConfig();
        var ghost = table with { Name = "no_such_table" };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, ghost));

        Assert.StartsWith("execution_binding_table_missing", error.Message, StringComparison.Ordinal);
        Assert.Single(config.Tables);
        Assert.Equal("mes_work_order", config.Tables[0].Name);
    }

    [Fact]
    public void MissingTable_ReusingAnotherFrozenTablePipeline_IsRejected()
    {
        var (config, table) = NewConfig();
        config.Tables[0] = table with { PipelineId = "orders-01" };
        var alias = table with { Name = "alias_table", PipelineId = "orders-01" };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(config, alias));

        Assert.StartsWith("execution_binding_table_missing", error.Message, StringComparison.Ordinal);
        Assert.Single(config.Tables);
    }

    [Fact]
    public void EmptyTableConfig_MissingTableIsRejected_AndNeverAppended()
    {
        var (config, table) = NewConfig();
        var temporary = config with { Tables = [] };

        var error = Assert.Throws<InvalidOperationException>(() => ExecutionBindingFactory.CreateContext(temporary, table));

        Assert.StartsWith("execution_binding_table_missing", error.Message, StringComparison.Ordinal);
        Assert.Empty(temporary.Tables);
    }

    // ------------------------------------------------------------------------------------------------
    // Reload identity comparisons (no old identity can be combined with a new directory).
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void OldIdentity_NewDirectory_IsMismatch()
    {
        var (config, table) = NewConfig();
        var oldContext = ExecutionBindingFactory.CreateContext(config, table);
        var newConfig = config with { Doris = config.Doris with { Database = "new_directory", ClusterId = "new-cluster" } };
        var newContext = ExecutionBindingFactory.CreateContext(newConfig, newConfig.Tables[0]);

        Assert.NotEqual(oldContext.MappingHash, newContext.MappingHash);
        Assert.NotEqual(oldContext.TargetKey, newContext.TargetKey);

        var check = newContext.Binding.Check(
            ExecutionBindingReference.FromIdentity(oldContext.Identity, oldContext.ExpectedTarget));
        Assert.True(check.IsMismatch);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, check.Code);
    }

    [Fact]
    public void SameTargetKey_DifferentMappingHash_IsMismatch()
    {
        var (config, table) = NewConfig();
        var oldContext = ExecutionBindingFactory.CreateContext(config, table);
        var changedConfig = config with { Tables = [table with { PrimaryKeys = ["ORDER_ID", "QTY"] }] };
        var changedContext = ExecutionBindingFactory.CreateContext(changedConfig, changedConfig.Tables[0]);

        Assert.Equal(oldContext.TargetKey, changedContext.TargetKey);
        Assert.NotEqual(oldContext.MappingHash, changedContext.MappingHash);

        var check = changedContext.Binding.Check(
            ExecutionBindingReference.FromIdentity(oldContext.Identity, oldContext.ExpectedTarget));
        Assert.True(check.IsMismatch);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, check.Code);
        Assert.False(changedContext.Binding.Check(
            ExecutionBindingReference.FromIdentity(changedContext.Identity, changedContext.ExpectedTarget)).IsMismatch);
    }

    [Fact]
    public void Reload_NewDirectory_ChangesTheFrozenBinding_AndOldIdentityIsMismatch()
    {
        var (config, oldTable) = NewConfig();
        var oldContext = ExecutionBindingFactory.CreateContext(config, oldTable);
        var newConfig = config with { Doris = config.Doris with { Database = "new_directory" } };

        // The table itself is unchanged (a directory lives in the config, not the table), so it is still
        // accepted - but the reloaded context must derive a new identity/target from the new frozen config.
        var newContext = ExecutionBindingFactory.CreateContext(newConfig, oldTable);
        Assert.Equal("new_directory", newContext.GetFrozenConfig().Doris.Database);
        Assert.Equal("new_directory", newContext.ExpectedTarget.TargetDatabase);
        Assert.NotEqual(oldContext.MappingHash, newContext.MappingHash);
        Assert.Equal("mes_work_order", newContext.Binding.TableName);
        Assert.True(newContext.Binding.Check(
            ExecutionBindingReference.FromIdentity(oldContext.Identity, oldContext.ExpectedTarget)).IsMismatch);

        Assert.Equal(newContext.Identity, ExecutionBindingFactory.CreateContext(newConfig, newConfig.Tables[0]).Identity);
    }

    // ------------------------------------------------------------------------------------------------
    // Deep freeze: every mutable graph node is independent; frozen copies are fresh on every call.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void Context_DeepFreeze_SurvivesCallerMutation_OfLists_Dictionaries_JsonNodes_AndOptions()
    {
        var (config, _) = NewConfig();
        config = config with
        {
            DocumentV1 = JsonNode.Parse("""{"ProjectName":"test-proj","Doris":{"Database":"ods_mfg"}}""")!.AsObject(),
            DocumentV2 = JsonNode.Parse("""{"Pipelines":[{"Name":"mes_work_order"}]}""")!.AsObject(),
            WideTables = [new WideTableConfig { Name = "wide_orders", UpstreamTables = ["mes_work_order"] }]
        };
        config.Connections["audit"] = new PluginConnection("audit", "source", "example.source", "inst-1",
            JsonDocument.Parse("""{"Directory":"./ok"}""").RootElement.Clone(), ".");
        config.Tables[0] = config.Tables[0] with { Transforms = [Filter("QTY", 10)] };

        var context = ExecutionBindingFactory.CreateContext(config, config.Tables[0]);
        var beforeIdentity = context.Identity;
        var beforeV1 = context.GetFrozenConfig().DocumentV1!.ToJsonString();
        var beforeV2 = context.GetFrozenConfig().DocumentV2!.ToJsonString();

        // Mutate every mutable node reachable from the caller's config.
        var callerTable = config.Tables[0];
        callerTable.Columns.Add("__INJECTED_COLUMN__");
        callerTable.Columns[0] = "REPLACED_COLUMN";
        callerTable.PrimaryKeys[0] = "__INJECTED_KEY__";
        callerTable.ChecksumColumns.Add("__INJECTED_CHECKSUM__");
        callerTable.DownstreamMaterializedViews[0] = "__injected_mv__";
        callerTable.Transforms.Add(Filter("QTY", 99));
        callerTable.Transforms[0] = Filter("QTY", 99);
        config.DocumentV1!["ProjectName"] = "mutated-project";
        config.DocumentV1!["Doris"]!["Database"] = "mutated_db";
        config.DocumentV2!["Pipelines"]![0]!["Name"] = "mutated";
        config.Connections["audit"] = config.Connections["audit"] with
        {
            Options = JsonDocument.Parse("""{"Directory":"./evil"}""").RootElement.Clone()
        };
        config.WideTables[0].UpstreamTables.Add("__injected_table__");
        config.Sources.Clear();
        config.Connections.Clear();
        config.Tables.RemoveAt(0);

        var frozenConfig = context.GetFrozenConfig();
        var frozenTable = context.GetFrozenTable();

        Assert.Equal(beforeIdentity, context.Identity);
        Assert.Equal(beforeIdentity.MappingHash, context.MappingHash);
        Assert.Equal(1, context.Snapshot.TableCount);
        Assert.Equal(1, frozenConfig.Tables.Count);
        Assert.Equal(new[] { "ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME" }, frozenTable.Columns);
        Assert.Equal(new[] { "ORDER_ID" }, frozenTable.PrimaryKeys);
        Assert.Empty(frozenTable.ChecksumColumns);
        Assert.Equal(new[] { "dws_mes_order_wide" }, frozenTable.DownstreamMaterializedViews);
        Assert.Single(frozenTable.Transforms);
        Assert.Equal(10, frozenTable.Transforms[0].Options.GetProperty("equals").GetInt32());
        Assert.Equal(1, frozenConfig.Sources.Count);
        Assert.Equal(1, frozenConfig.WideTables.Count);
        Assert.Equal(new[] { "mes_work_order" }, frozenConfig.WideTables[0].UpstreamTables);
        Assert.Equal("./ok", frozenConfig.Connections["audit"].Options.GetProperty("Directory").GetString());
        Assert.Equal(beforeV1, frozenConfig.DocumentV1!.ToJsonString());
        Assert.Equal(beforeV2, frozenConfig.DocumentV2!.ToJsonString());
    }

    [Fact]
    public void GetFrozenCopies_AreFresh_AndMutatingThemNeverLeaksIntoTheSnapshot()
    {
        var (config, table) = NewConfig();
        config = config with { DocumentV1 = JsonNode.Parse("""{"ProjectName":"test-proj"}""")!.AsObject() };
        var context = ExecutionBindingFactory.CreateContext(config, table);

        var firstConfig = context.GetFrozenConfig();
        var secondConfig = context.GetFrozenConfig();
        Assert.NotSame(firstConfig, secondConfig);
        Assert.NotSame(firstConfig.Tables, secondConfig.Tables);
        Assert.NotSame(firstConfig.Tables[0], secondConfig.Tables[0]);
        Assert.NotSame(firstConfig.DocumentV1, secondConfig.DocumentV1);

        var firstTable = context.GetFrozenTable();
        var secondTable = context.GetFrozenTable();
        Assert.NotSame(firstTable, secondTable);
        Assert.NotSame(firstTable.Columns, secondTable.Columns);

        firstTable.Columns.Add("__COPY_MUTATION__");
        firstTable.PrimaryKeys.Clear();
        firstTable.DownstreamMaterializedViews.Add("__copy_mv__");
        firstTable.Transforms.Clear();
        firstConfig.Tables.Clear();
        firstConfig.Sources.Clear();
        firstConfig.DocumentV1!["ProjectName"] = "copy-project";

        var freshTable = context.GetFrozenTable();
        var freshConfig = context.GetFrozenConfig();
        Assert.DoesNotContain("__COPY_MUTATION__", freshTable.Columns);
        Assert.Equal(new[] { "ORDER_ID" }, freshTable.PrimaryKeys);
        Assert.Equal(new[] { "dws_mes_order_wide" }, freshTable.DownstreamMaterializedViews);
        Assert.Equal("test-proj", freshConfig.ProjectName);
        Assert.Equal(1, freshConfig.Tables.Count);
        Assert.Equal(1, freshConfig.Sources.Count);
        Assert.NotEqual("copy-project", freshConfig.DocumentV1!["ProjectName"]!.GetValue<string>());
    }

    [Fact]
    public void Context_JsonElementOptions_SurviveCallerDocumentDisposal()
    {
        var (config, _) = NewConfig();
        var connections = new Dictionary<string, PluginConnection>(config.Connections, StringComparer.OrdinalIgnoreCase);
        BoundExecutionContext context;
        using (var document = JsonDocument.Parse("""{"Directory":"./ok"}"""))
        {
            connections["audit"] = new PluginConnection("audit", "source", "example.source", "inst-1",
                document.RootElement, ".");
            context = ExecutionBindingFactory.CreateContext(config with { Connections = connections }, config.Tables[0]);
        }

        var frozen = context.GetFrozenConfig();
        Assert.Equal("./ok", frozen.Connections["audit"].Options.GetProperty("Directory").GetString());
    }

    [Fact]
    public void Equivalence_ReportsValueDifferences_NotReferenceDifferences()
    {
        var (config, table) = NewConfig();
        var sameShape = table with
        {
            Columns = [.. table.Columns],
            PrimaryKeys = [.. table.PrimaryKeys],
            ChecksumColumns = [.. table.ChecksumColumns],
            DownstreamMaterializedViews = [.. table.DownstreamMaterializedViews],
            Transforms = [.. table.Transforms]
        };
        Assert.Empty(BoundExecutionTableEquivalence.Differences(table, sameShape));
        Assert.True(BoundExecutionTableEquivalence.AreEquivalent(table, sameShape));

        var targetChanged = table with { TargetTable = "new_destination" };
        Assert.Equal(["TargetTable"], BoundExecutionTableEquivalence.Differences(table, targetChanged));
        Assert.False(BoundExecutionTableEquivalence.AreEquivalent(table, targetChanged));

        // JSON object member order is irrelevant; array order is significant; numbers compare by value.
        Assert.True(BoundExecutionTableEquivalence.JsonEquals(
            JsonDocument.Parse("""{"a":1,"b":[1,2]}""").RootElement,
            JsonDocument.Parse("""{"b":[1,2],"a":1.0}""").RootElement));
        Assert.False(BoundExecutionTableEquivalence.JsonEquals(
            JsonDocument.Parse("""{"a":[1,2]}""").RootElement,
            JsonDocument.Parse("""{"a":[2,1]}""").RootElement));
        Assert.False(BoundExecutionTableEquivalence.JsonEquals(
            JsonDocument.Parse("""{"a":true}""").RootElement,
            JsonDocument.Parse("""{"a":"true"}""").RootElement));
    }

    // ------------------------------------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------------------------------------

    private static (LetheWakeConfig Config, TableSyncConfig Table) NewConfig()
    {
        var config = CreateConfig(Path.Combine(Path.GetTempPath(), $"w1fix01_binding_{Guid.NewGuid():N}.db"));
        return (config, config.Tables[0]);
    }

    private static TransformSpec Filter(string column, int equals) =>
        new("example.filter", JsonSerializer.SerializeToElement(new { column, equals }));

    private static Dictionary<string, SourceConnectionConfig> ReplaceSource(
        Dictionary<string, SourceConnectionConfig> sources, string name, SourceConnectionConfig replacement)
    {
        var copy = new Dictionary<string, SourceConnectionConfig>(sources, StringComparer.OrdinalIgnoreCase)
        {
            [name] = replacement
        };
        return copy;
    }
}