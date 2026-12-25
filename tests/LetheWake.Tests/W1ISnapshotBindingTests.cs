using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1-01: the single trusted snapshot/binding boundary. A binding is derived from one content-frozen config
/// snapshot; the caller can no longer combine an old identity with a freshly parsed config/table/target.
/// </summary>
public sealed class W1ISnapshotBindingTests
{
    private const string PluginConfigPath = "./samples/plugins/lethewake.v2.json";

    // ------------------------------------------------------------------------------------------------
    // The snapshot derives the same identity / target as the existing (unchanged) TablePlan.Create path.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void Snapshot_Bindings_EqualExistingTablePlanAndExpectedTarget()
    {
        var config = LoadSample();
        var snapshot = ExecutionSnapshot.Create(config);

        Assert.Equal(config.ProjectName, snapshot.ProjectName);
        Assert.Equal(config.Tables.Count, snapshot.TableCount);
        Assert.Equal(config.Tables.Select(t => t.Name).ToArray(), snapshot.TableNames.ToArray());
        Assert.Equal(config.Tables.Count, snapshot.Bindings.Count);

        for (var index = 0; index < config.Tables.Count; index++)
        {
            var table = config.Tables[index];
            var plan = TablePlan.Create(config, table);
            var target = BatchEvidenceTarget.FromConfig(plan.Identity, config, table);
            var binding = snapshot.Bind(index);

            Assert.Same(binding, snapshot.Bind(table));
            Assert.Same(binding, snapshot.Bind(table.Name));
            Assert.Equal(plan, binding.Plan);
            Assert.Equal(plan.Identity, binding.Identity);
            Assert.Equal(plan.Identity.MappingHash, binding.MappingHash);
            Assert.Equal(plan.Identity.TargetKey, binding.TargetKey);
            Assert.Equal(plan.SourceKey, binding.SourceKey);
            Assert.Equal(target, binding.ExpectedTarget);
            Assert.Equal(target.TargetScopeKind, binding.TargetScopeKind);
            Assert.Equal(target.TargetKey, binding.ExpectedTarget.TargetKey);
            Assert.False(string.IsNullOrWhiteSpace(binding.TargetScope));
            Assert.Equal(snapshot.SnapshotFingerprint, binding.SnapshotFingerprint);
            Assert.Same(snapshot, binding.Snapshot);

            var stream = binding.Stream("lw_test_label");
            Assert.Equal(binding.Identity.ProjectName, stream.ProjectName);
            Assert.Equal(binding.Identity.PipelineId, stream.PipelineId);
            Assert.Equal(binding.Identity.MappingHash, stream.MappingHash);
            Assert.Equal(binding.Identity.TargetKey, stream.TargetKey);
            Assert.Equal("lw_test_label", stream.Label);
        }
    }

    [Fact]
    public void Snapshot_Fingerprint_IsDeterministic_AndChangesWhenBindingsChange()
    {
        var a = ExecutionSnapshot.Create(LoadSample());
        var b = ExecutionSnapshot.Create(LoadSample());

        Assert.Equal(a.SnapshotFingerprint, b.SnapshotFingerprint);
        Assert.False(string.IsNullOrWhiteSpace(a.SnapshotFingerprint));

        var original = LoadSample();
        var changedConfig = original with { Doris = original.Doris with { Database = "another_db" } };
        var changed = ExecutionSnapshot.Create(changedConfig);
        Assert.NotEqual(a.SnapshotFingerprint, changed.SnapshotFingerprint);
        Assert.NotEqual(a.Bind(0).MappingHash, changed.Bind(0).MappingHash);
    }

    [Fact]
    public void Snapshot_Bind_RejectsMissingOrOutOfRangeTables()
    {
        var snapshot = ExecutionSnapshot.Create(LoadSample());

        var missing = Assert.Throws<ArgumentException>(() => snapshot.Bind("no_such_table"));
        Assert.StartsWith("snapshot_table_missing", missing.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => snapshot.Bind(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => snapshot.Bind(snapshot.TableCount));
        Assert.Throws<ArgumentNullException>(() => snapshot.Bind((TableSyncConfig)null!));
    }

    [Fact]
    public void Snapshot_Create_RejectsDuplicateTableNames()
    {
        var config = LoadSample();
        var duplicate = config with
        {
            Tables = [config.Tables[0], config.Tables[0] with { PipelineId = "duplicate-pipeline" }]
        };

        var error = Assert.Throws<ArgumentException>(() => ExecutionSnapshot.Create(duplicate));
        Assert.StartsWith("duplicate_table", error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------------
    // Deep freeze: mutating the caller's config / table / JSON nodes after creation changes nothing.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void Snapshot_DeepFreeze_SurvivesCallerConfigAndTableMutation()
    {
        var config = LoadSample();
        var snapshot = ExecutionSnapshot.Create(config);
        var before = snapshot.Bind(0);
        var beforeTable = snapshot.GetTableCopy(0);
        var beforeDocument = snapshot.GetConfigCopy().DocumentV1!.ToJsonString();

        // Mutate every mutable graph reachable from the caller's config.
        config.Tables[0].Columns.Add("__INJECTED_COLUMN__");
        config.Tables[0].PrimaryKeys.Add("__INJECTED_KEY__");
        config.Tables[0].Columns[0] = "REPLACED_COLUMN";
        config.Tables[0].DownstreamMaterializedViews.Add("__mv__");
        config.Tables.RemoveAt(config.Tables.Count - 1);
        config.Sources.Clear();
        config.WideTables[0].UpstreamTables.Add("__injected_table__");
        config.DocumentV1!["ProjectName"] = "mutated-project";
        config.DocumentV1!["Doris"]!["Database"] = "mutated_db";

        var after = snapshot.Bind(0);
        Assert.Same(before, after);
        Assert.Equal(before.MappingHash, after.MappingHash);
        Assert.Equal(before.TargetKey, after.TargetKey);
        Assert.Equal(before.TargetScope, after.TargetScope);
        Assert.Equal(before.SnapshotFingerprint, after.SnapshotFingerprint);
        Assert.Equal(before.ExpectedTarget, after.ExpectedTarget);
        Assert.Equal(LoadSample().Tables.Count, snapshot.TableCount);
        Assert.Equal(beforeTable.Columns, snapshot.GetTableCopy(0).Columns);
        Assert.Equal(beforeDocument, snapshot.GetConfigCopy().DocumentV1!.ToJsonString());
        Assert.Equal("mes-doris-sync", snapshot.ProjectName);
        Assert.DoesNotContain("__INJECTED_COLUMN__", snapshot.GetTableCopy(0).Columns);
        Assert.DoesNotContain("__INJECTED_KEY__", snapshot.GetTableCopy(0).PrimaryKeys);

        // A fresh copy is independent of the snapshot, too.
        var copy = snapshot.GetConfigCopy();
        copy.Tables[0].Columns.Add("__COPY_MUTATION__");
        Assert.DoesNotContain("__COPY_MUTATION__", snapshot.GetTableCopy(0).Columns);
        Assert.Equal(before.MappingHash, snapshot.Bind(0).MappingHash);
    }

    [Fact]
    public void Snapshot_DeepFreeze_SurvivesConnectionAndJsonNodeMutation_InPluginConfig()
    {
        var config = LoadPluginConfig();
        var snapshot = ExecutionSnapshot.Create(config);
        var before = snapshot.Bind(0);
        var beforeDirectory = snapshot.GetConfigCopy().Connections["audit"].Options.GetProperty("Directory").GetString();
        var beforeDocument = snapshot.GetConfigCopy().DocumentV2!.ToJsonString();

        // Mutate JsonElement-bearing collections and the raw JSON document nodes.
        var mutated = config.Connections["audit"] with
        {
            Options = JsonDocument.Parse("{\"Directory\":\"./evil\"}").RootElement.Clone()
        };
        config.Connections["audit"] = mutated;
        config.DocumentV2!["Pipelines"]![0]!["Name"] = "mutated-pipeline";
        config.DocumentV2!["Connections"]!["audit"]!["Options"]!["Directory"] = "./evil";
        config.Tables[0].Transforms.Add(new TransformSpec("example.status.map", JsonDocument.Parse("{}").RootElement.Clone()));
        config.Tables[0].Columns.Add("__INJECTED__");
        config.Connections.Clear();

        Assert.Equal(before.MappingHash, snapshot.Bind(0).MappingHash);
        Assert.Equal(before.TargetScope, snapshot.Bind(0).TargetScope);
        Assert.Equal(before.TargetKey, snapshot.Bind(0).TargetKey);
        Assert.Equal(before.SnapshotFingerprint, snapshot.Bind(0).SnapshotFingerprint);
        Assert.Equal(beforeDirectory, snapshot.GetConfigCopy().Connections["audit"].Options.GetProperty("Directory").GetString());
        Assert.Equal(beforeDocument, snapshot.GetConfigCopy().DocumentV2!.ToJsonString());
    }

    [Fact]
    public void Snapshot_DeepFreeze_ClonesJsonElement_SoCallerDocumentMayBeDisposed()
    {
        var config = LoadPluginConfig();
        var reference = ExecutionSnapshot.Create(config);
        var expected = reference.Bind(0).MappingHash;

        ExecutionSnapshot snapshot;
        var optionsJson = config.Connections["audit"].Options.GetRawText();
        using (var document = JsonDocument.Parse(optionsJson))
        {
            Assert.True(document.RootElement.TryGetProperty("Directory", out var directory));
            var originalDirectory = directory.GetString();
            var connection = config.Connections["audit"] with { Options = document.RootElement };
            var connections = new Dictionary<string, PluginConnection>(config.Connections, StringComparer.OrdinalIgnoreCase)
            {
                ["audit"] = connection
            };
            snapshot = ExecutionSnapshot.Create(config with { Connections = connections });

            // The caller's JsonDocument is disposed after this block; the snapshot's cloned element must still be readable.
            Assert.False(string.IsNullOrWhiteSpace(originalDirectory));
        }

        Assert.Equal(expected, snapshot.Bind(0).MappingHash);
        var copy = snapshot.GetConfigCopy();
        Assert.False(string.IsNullOrWhiteSpace(copy.Connections["audit"].Options.GetProperty("Directory").GetString()));
        Assert.All(copy.Tables[0].Transforms, t => Assert.NotEqual(JsonValueKind.Undefined, t.Options.ValueKind));
    }

    [Fact]
    public void Snapshot_BindTableObject_UsesOnlyItsName_NeverItsValues()
    {
        var config = LoadSample();
        var snapshot = ExecutionSnapshot.Create(config);
        var original = snapshot.Bind(0);

        var tampered = config.Tables[0] with { TargetTable = "ods_evil_table", Columns = ["EVIL"] };
        var selected = snapshot.Bind(tampered);

        Assert.Same(original, selected);
        Assert.Equal(original.TargetKey, selected.TargetKey);
        Assert.Equal(original.Identity.MappingHash, selected.Identity.MappingHash);
        Assert.NotEqual("ods_evil_table", selected.ExpectedTarget.TargetTable);
    }

    // ------------------------------------------------------------------------------------------------
    // W1-01 reload / persisted-state comparison.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void SameSnapshot_Reference_IsSame_AndContradictingReferencesAreMismatched()
    {
        var config = LoadSample();
        var snapshot = ExecutionSnapshot.Create(config);
        var binding = snapshot.Bind(0);

        var current = ExecutionBindingReference.FromIdentity(binding.Identity, binding.ExpectedTarget);
        var same = binding.Check(current);
        Assert.Equal(ExecutionBindingVerdict.Same, same.Verdict);
        Assert.Equal(ExecutionBindingCodes.Same, same.Code);
        Assert.True(same.IsSame);

        Assert.Equal(ExecutionBindingCodes.PipelineMismatch,
            binding.Check(current with { PipelineId = "another-pipeline" }).Code);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch,
            binding.Check(current with { MappingHash = binding.MappingHash[..^1] + "0" }).Code);
        Assert.Equal(ExecutionBindingCodes.TargetKeyMismatch,
            binding.Check(current with { TargetKey = "0000" }).Code);
        Assert.Equal(ExecutionBindingCodes.TargetScopeMismatch,
            binding.Check(current with { TargetInstance = "another-instance" }).Code);
        Assert.Equal(ExecutionBindingCodes.TargetScopeMismatch,
            binding.Check(current with { TargetDatabase = "another_db" }).Code);
        Assert.Equal(ExecutionBindingCodes.TargetScopeMismatch,
            binding.Check(current with { TargetTable = "another_table" }).Code);
        Assert.Equal(ExecutionBindingCodes.TargetScopeMismatch,
            binding.Check(current with { TargetScope = "database:deadbeef" }).Code);
        Assert.Equal(ExecutionBindingCodes.TargetScopeMismatch,
            binding.Check(current with { TargetScopeKind = BatchEvidenceTargetScopeKind.PluginNative }).Code);
    }

    [Fact]
    public void MissingOrLegacyReference_RequiresReview_NeverACleanFirstWrite()
    {
        var binding = ExecutionSnapshot.Create(LoadSample()).Bind(0);

        Assert.Equal(ExecutionBindingVerdict.Review, binding.Check(null).Verdict);
        Assert.Equal(ExecutionBindingCodes.ReferenceIncomplete, binding.Check(null).Code);

        var legacy = new ExecutionBindingReference
        {
            ProjectName = binding.Identity.ProjectName,
            PipelineId = binding.Identity.PipelineId,
            MappingHash = null,
            TargetKey = binding.TargetKey
        };
        var legacyCheck = binding.Check(legacy);
        Assert.Equal(ExecutionBindingVerdict.Review, legacyCheck.Verdict);
        Assert.Equal(ExecutionBindingCodes.LegacyUnverified, legacyCheck.Code);

        var noPipeline = ExecutionBindingReference.FromIdentity(binding.Identity) with { PipelineId = null };
        Assert.Equal(ExecutionBindingCodes.ReferenceIncomplete, binding.Check(noPipeline).Code);

        var futureFormat = ExecutionBindingReference.FromIdentity(binding.Identity) with { FormatVersion = 2 };
        Assert.Equal(ExecutionBindingCodes.ReferenceFormatUnsupported, binding.Check(futureFormat).Code);

        var checkpoint = new CheckpointReference("mes_work_order", null, null);
        Assert.Equal(ExecutionBindingCodes.ReferenceIncomplete,
            binding.Check(ExecutionBindingReference.FromCheckpoint(binding.Identity.ProjectName, checkpoint)).Code);

        var oldMappingCheckpoint = new CheckpointReference("mes_work_order", binding.Identity.PipelineId, "old_mapping");
        Assert.Equal(ExecutionBindingCodes.MappingMismatch,
            binding.Check(ExecutionBindingReference.FromCheckpoint(binding.Identity.ProjectName, oldMappingCheckpoint)).Code);

        var sameMappingCheckpoint = new CheckpointReference("mes_work_order", binding.Identity.PipelineId,
            binding.Identity.MappingHash);
        Assert.True(binding.Check(ExecutionBindingReference.FromCheckpoint(binding.Identity.ProjectName, sameMappingCheckpoint))
            .IsSame);
    }

    [Fact]
    public void CrossDirectory_OldBindingReference_IsRejected_EvenThoughTargetKeyIsEqual()
    {
        var file = FindRepositoryFile(PluginConfigPath);
        var original = File.ReadAllText(file);
        var cfg1 = ConfigDocument.Parse(original, file);
        var cfg2 = ConfigDocument.Parse(original.Replace("./output", "./another-output"), file);

        var a = ExecutionSnapshot.Create(cfg1).Bind(0);
        var b = ExecutionSnapshot.Create(cfg2).Bind(0);

        Assert.Equal(a.TargetKey, b.TargetKey);
        Assert.NotEqual(a.MappingHash, b.MappingHash);
        Assert.NotEqual(a.TargetScope, b.TargetScope);
        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, a.TargetScopeKind);

        var oldReference = ExecutionBindingReference.FromIdentity(a.Identity, a.ExpectedTarget);
        var check = b.Check(oldReference);
        Assert.Equal(ExecutionBindingVerdict.Mismatch, check.Verdict);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, check.Code);

        Assert.True(b.Check(ExecutionBindingReference.FromIdentity(b.Identity, b.ExpectedTarget)).IsSame);

        var sameIdentityStaleScope = ExecutionBindingReference.FromIdentity(b.Identity, b.ExpectedTarget) with
        {
            TargetScope = a.TargetScope
        };
        Assert.Equal(ExecutionBindingCodes.TargetScopeMismatch, b.Check(sameIdentityStaleScope).Code);
    }

    [Fact]
    public void LegalCredentialRotation_LeavesTargetScopeMappingAndFingerprintUnchanged()
    {
        var config = LoadSample();
        var before = ExecutionSnapshot.Create(config).Bind(0);

        // Rotate the sink secret and drop the env reference: the target scope must not move.
        var rotatedSink = config with
        {
            Doris = config.Doris with { Password = "rotated-sink-secret", PasswordEnv = null, UsernameEnv = null }
        };
        var afterSink = ExecutionSnapshot.Create(rotatedSink).Bind(0);
        Assert.Equal(before.MappingHash, afterSink.MappingHash);
        Assert.Equal(before.TargetKey, afterSink.TargetKey);
        Assert.Equal(before.TargetScope, afterSink.TargetScope);
        Assert.Equal(before.ExpectedTarget, afterSink.ExpectedTarget);
        Assert.Equal(before.SnapshotFingerprint, afterSink.SnapshotFingerprint);
        Assert.True(afterSink.Check(ExecutionBindingReference.FromIdentity(before.Identity, before.ExpectedTarget)).IsSame);

        // Rotate the password inside a source connection string: host/user/owner are unchanged.
        var originalSource = new SourceConnectionConfig
        {
            Kind = SourceKind.Oracle,
            ConnectionString = "Data Source=db.example;User Id=MES;Password=old-password;",
            FetchSizeBytes = 4 * 1024 * 1024,
            CommandTimeoutSeconds = 300
        };
        var withSource = config with { Sources = ReplaceSource(config.Sources, "mes_oracle", originalSource) };
        var rotatedSource = withSource with
        {
            Sources = ReplaceSource(withSource.Sources, "mes_oracle",
                originalSource with { ConnectionString = "Data Source=db.example;User Id=MES;Password=new-password;" })
        };

        var a = ExecutionSnapshot.Create(withSource).Bind(0);
        var b = ExecutionSnapshot.Create(rotatedSource).Bind(0);
        Assert.Equal(a.MappingHash, b.MappingHash);
        Assert.Equal(a.TargetKey, b.TargetKey);
        Assert.Equal(a.TargetScope, b.TargetScope);
        Assert.Equal(a.SnapshotFingerprint, b.SnapshotFingerprint);
        Assert.True(b.Check(ExecutionBindingReference.FromIdentity(a.Identity, a.ExpectedTarget)).IsSame);
    }

    [Fact]
    public void EvidenceReference_OnlyComparesAgainstBinding_NeverSuppliesTheExpectation()
    {
        var config = LoadSample();
        var snapshot = ExecutionSnapshot.Create(config);
        var binding = snapshot.Bind(0);

        var evidence = Evidence(binding.Identity, binding.ExpectedTarget);
        var reference = ExecutionBindingReference.FromEvidence(evidence);
        Assert.True(binding.Check(reference).IsSame);

        // An old-directory style observation (different mapping) must be mismatched, not adopted.
        var stale = evidence with { MappingHash = "stale-mapping" };
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, binding.Check(ExecutionBindingReference.FromEvidence(stale)).Code);
        Assert.Equal(binding.Identity.MappingHash, binding.MappingHash);
        Assert.Equal(binding.Identity.TargetKey, binding.TargetKey);
    }

    // ------------------------------------------------------------------------------------------------
    // 18 frozen v1.0.0 golden cases: TablePlan hashes are byte-for-byte unchanged through the snapshot.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void Frozen18GoldenMappingHashes_AreUnchanged_AndSnapshotAgreesWithTablePlan()
    {
        Assert.Equal(18, W1IGoldenFixtures.Cases.Length);
        foreach (var golden in W1IGoldenFixtures.Cases)
        {
            var config = ConfigDocument.Parse(golden.ConfigJson, Path.Combine("w0q-goldens", golden.Id + ".json"));
            var table = Assert.Single(config.Tables);

            var plan = TablePlan.Create(config, table);
            Assert.Equal(golden.MappingHash, plan.MappingHash);
            Assert.Equal(golden.SourceKey, plan.SourceKey);
            Assert.Equal(golden.TargetKey, plan.TargetKey);

            var snapshot = ExecutionSnapshot.Create(config);
            var binding = snapshot.Bind(0);
            Assert.Equal(table.Name, binding.TableName);
            Assert.Equal(golden.MappingHash, binding.MappingHash);
            Assert.Equal(golden.SourceKey, binding.SourceKey);
            Assert.Equal(golden.TargetKey, binding.TargetKey);
            Assert.Equal(golden.MappingHash, binding.Identity.MappingHash);
            Assert.True(binding.Check(ExecutionBindingReference.FromIdentity(binding.Identity, binding.ExpectedTarget)).IsSame);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------------------------------------

    private static LetheWakeConfig LoadSample() =>
        ConfigDocument.Parse(File.ReadAllText(FindRepositoryFile(Path.Combine("configs", "lethewake.sample.json"))),
            null);

    private static LetheWakeConfig LoadPluginConfig()
    {
        var file = FindRepositoryFile(PluginConfigPath);
        return ConfigDocument.Parse(File.ReadAllText(file), file);
    }

    private static string FindRepositoryFile(string relative)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new InvalidOperationException("Could not locate " + relative + " from " + AppContext.BaseDirectory);
    }

    private static Dictionary<string, SourceConnectionConfig> ReplaceSource(
        Dictionary<string, SourceConnectionConfig> sources, string name, SourceConnectionConfig replacement)
    {
        var copy = new Dictionary<string, SourceConnectionConfig>(sources, StringComparer.OrdinalIgnoreCase)
        {
            [name] = replacement
        };
        return copy;
    }

    private static BatchEvidence Evidence(PipelineIdentity identity, BatchEvidenceTarget target) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        TargetInstance = target.TargetInstance,
        TargetDatabase = target.TargetDatabase,
        TargetTable = target.TargetTable,
        Label = "lw_test_label",
        Digest = new string('a', 64),
        Range = new BatchRange { Split = "split-0", Ordinal = 0, ExpectedRows = 1 },
        Attempt = 1,
        Stage = BatchEvidenceStage.Observed,
        Source = BatchEvidenceSource.PutResponse,
        ObservedAtUtc = DateTimeOffset.UnixEpoch
    };
}