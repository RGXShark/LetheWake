using System.Reflection;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// R3 target identity: the expected physical target comes from the trusted plan/config (never from the
/// observation being checked) and <see cref="BatchEvidenceCommitRules.ValidateCommit"/> rejects every
/// forged or blank target field with the published error code.
/// </summary>
public sealed class W0TargetIdentityTests
{
    private const string Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    private const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";
    private static readonly DateTimeOffset s_at = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, "mes_work_order", "ods_mes_work_order")]
    [InlineData(1, "wms_inventory_log", "ods_wms_inventory_log")]
    public void SampleConfig_BothRenamedTables_ProduceTrustedTarget_AndValidate(
        int index, string pipelineName, string physicalTable)
    {
        var sample = LoadSample(index);

        Assert.Equal(pipelineName, sample.Table.Name);
        Assert.Equal(pipelineName, sample.Identity.TableName);
        Assert.Equal(physicalTable, sample.Table.TargetTable);
        Assert.NotEqual(sample.Identity.TableName, sample.Table.TargetTable);

        var target = BatchEvidenceTarget.FromConfig(sample.Identity, sample.Config, sample.Table);
        Assert.Equal(sample.Target, target);
        Assert.Equal(sample.Identity.TargetKey, target.TargetKey);
        Assert.Equal("10.0.0.30", target.TargetInstance);
        Assert.Equal("ods_mfg", target.TargetDatabase);
        Assert.Equal(physicalTable, target.TargetTable);
        Assert.Equal(1, target.FormatVersion);
        Assert.Equal(BatchEvidenceTargetScopeKind.Database, target.TargetScopeKind);
        Assert.Null(target.TargetScope);

        var evidence = Evidence(sample.Identity, target);
        Assert.True(BatchEvidenceCommitRules.MatchesExpectedTarget(target, sample.Identity, evidence));
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(Commit(sample.Identity, target, evidence)));
    }

    [Fact]
    public void FromConfig_WithoutClusterId_UsesQueryHost_AndWithClusterId_PrefersTrimmedClusterId()
    {
        var sample = LoadSample(0);
        Assert.True(string.IsNullOrWhiteSpace(sample.Config.Doris.ClusterId));

        var withCluster = sample.Config with { Doris = sample.Config.Doris with { ClusterId = "  doris-cluster-a  " } };
        var identity = TablePlan.Create(withCluster, sample.Table).Identity;
        var target = BatchEvidenceTarget.FromConfig(identity, withCluster, sample.Table);

        Assert.Equal("doris-cluster-a", target.TargetInstance);
        Assert.Equal(identity.TargetKey, target.TargetKey);
        Assert.Equal(sample.Table.TargetTable, target.TargetTable);
        Assert.Equal(1, target.FormatVersion);
    }

    [Fact]
    public void FromConfig_RejectsNullArguments()
    {
        var sample = LoadSample(0);
        Assert.Throws<ArgumentNullException>(() => BatchEvidenceTarget.FromConfig(null!, sample.Config, sample.Table));
        Assert.Throws<ArgumentNullException>(() => BatchEvidenceTarget.FromConfig(sample.Identity, null!, sample.Table));
        Assert.Throws<ArgumentNullException>(() => BatchEvidenceTarget.FromConfig(sample.Identity, sample.Config, null!));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ForgedTargetInstance_IsRejected(int index)
    {
        var sample = LoadSample(index);
        AssertTargetMismatch(sample, Evidence(sample.Identity, sample.Target) with
        {
            TargetInstance = "forged-instance"
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ForgedTargetDatabase_IsRejected(int index)
    {
        var sample = LoadSample(index);
        AssertTargetMismatch(sample, Evidence(sample.Identity, sample.Target) with
        {
            TargetDatabase = "forged_database"
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ForgedTargetTable_IsRejected(int index)
    {
        var sample = LoadSample(index);
        AssertTargetMismatch(sample, Evidence(sample.Identity, sample.Target) with
        {
            TargetTable = "ods_forged_table"
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TargetTableWrittenAsLogicalPipelineName_IsRejected(int index)
    {
        var sample = LoadSample(index);
        var forged = Evidence(sample.Identity, sample.Target) with { TargetTable = sample.Identity.TableName };

        Assert.NotEqual(sample.Target.TargetTable, forged.TargetTable);
        AssertTargetMismatch(sample, forged);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ForgedEvidenceTargetKey_IsRejected(int index)
    {
        var sample = LoadSample(index);
        AssertTargetMismatch(sample, Evidence(sample.Identity, sample.Target) with
        {
            TargetKey = "forged-target-key"
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ExpectedTargetKeyNotMatchingIdentity_IsRejected(int index)
    {
        var sample = LoadSample(index);
        var commit = Commit(sample.Identity, sample.Target, Evidence(sample.Identity, sample.Target));
        var bad = commit with { ExpectedTarget = commit.ExpectedTarget with { TargetKey = "forged-target-key" } };

        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(bad.ExpectedTarget, bad.Identity, bad.Evidence));
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, BatchEvidenceCommitRules.ValidateCommit(bad));
    }

    [Fact]
    public void ExpectedTargetOfOtherSampleTable_IsRejected()
    {
        var first = LoadSample(0);
        var second = LoadSample(1);
        var bad = Commit(first.Identity, second.Target, Evidence(first.Identity, first.Target));

        Assert.NotEqual(first.Target, second.Target);
        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(bad.ExpectedTarget, bad.Identity, bad.Evidence));
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, BatchEvidenceCommitRules.ValidateCommit(bad));
    }

    [Fact]
    public void TargetComparison_IsOrdinalExact()
    {
        var sample = LoadSample(0);
        AssertTargetMismatch(sample, Evidence(sample.Identity, sample.Target) with
        {
            TargetTable = sample.Target.TargetTable.ToUpperInvariant()
        });
        AssertTargetMismatch(sample, Evidence(sample.Identity, sample.Target) with
        {
            TargetInstance = sample.Target.TargetInstance + " "
        });
        AssertTargetMismatch(sample, Evidence(sample.Identity, sample.Target) with
        {
            TargetDatabase = sample.Target.TargetDatabase.ToUpperInvariant()
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankExpectedTargetFields_AreInvalid(string blank)
    {
        var sample = LoadSample(0);
        var commit = Commit(sample.Identity, sample.Target, Evidence(sample.Identity, sample.Target));
        BatchEvidenceTarget[] forged =
        [
            commit.ExpectedTarget with { TargetKey = blank },
            commit.ExpectedTarget with { TargetInstance = blank },
            commit.ExpectedTarget with { TargetDatabase = blank },
            commit.ExpectedTarget with { TargetTable = blank }
        ];

        foreach (var expectedTarget in forged)
        {
            var bad = commit with { ExpectedTarget = expectedTarget };
            Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(expectedTarget, bad.Identity, bad.Evidence));
            Assert.Equal(BatchEvidenceCommitCodes.Invalid, BatchEvidenceCommitRules.ValidateCommit(bad));
        }
    }

    [Fact]
    public void BlankEvidenceTargetFields_AreNeverAccepted()
    {
        var sample = LoadSample(0);
        BatchEvidence[] forged =
        [
            Evidence(sample.Identity, sample.Target) with { TargetKey = " " },
            Evidence(sample.Identity, sample.Target) with { TargetInstance = "" },
            Evidence(sample.Identity, sample.Target) with { TargetDatabase = "   " },
            Evidence(sample.Identity, sample.Target) with { TargetTable = "" }
        ];

        foreach (var evidence in forged)
        {
            Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(sample.Target, sample.Identity, evidence));
            Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch,
                BatchEvidenceCommitRules.ValidateCommit(Commit(sample.Identity, sample.Target, evidence)));
        }
    }

    [Fact]
    public void MatchesExpectedTarget_ReturnsFalseForNullArguments()
    {
        var sample = LoadSample(0);
        var evidence = Evidence(sample.Identity, sample.Target);

        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(null, sample.Identity, evidence));
        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(sample.Target, null, evidence));
        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(sample.Target, sample.Identity, null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void UnsupportedFormatVersion_IsFormatUnsupported(int version)
    {
        var sample = LoadSample(0);
        var commit = Commit(sample.Identity, sample.Target, Evidence(sample.Identity, sample.Target));
        BatchEvidenceCommit[] bad =
        [
            commit with { FormatVersion = version },
            commit with { Batch = commit.Batch with { FormatVersion = version } },
            commit with { Evidence = commit.Evidence with { FormatVersion = version } },
            commit with { ExpectedTarget = commit.ExpectedTarget with { FormatVersion = version } }
        ];

        foreach (var candidate in bad)
        {
            Assert.Equal(BatchEvidenceCommitCodes.FormatUnsupported, BatchEvidenceCommitRules.ValidateCommit(candidate));
        }
    }

    [Fact]
    public void StructuralInvalidities_AreInvalid()
    {
        var sample = LoadSample(0);
        var commit = Commit(sample.Identity, sample.Target, Evidence(sample.Identity, sample.Target));

        Assert.Equal(BatchEvidenceCommitCodes.Invalid, BatchEvidenceCommitRules.ValidateCommit(null));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { IdempotencyKey = "   " }));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { ExpectedVersion = -1 }));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { Evidence = commit.Evidence with { Label = " " } }));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { Evidence = commit.Evidence with { Digest = "" } }));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { Identity = null! }));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { Batch = null! }));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { Evidence = null! }));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(commit with { ExpectedTarget = null! }));
    }

    [Theory]
    [InlineData("Identity.ProjectName")]
    [InlineData("Identity.PipelineId")]
    [InlineData("Identity.MappingHash")]
    [InlineData("Identity.TargetKey")]
    [InlineData("Evidence.ProjectName")]
    [InlineData("Evidence.PipelineId")]
    [InlineData("Evidence.MappingHash")]
    [InlineData("Evidence.Label")]
    [InlineData("Evidence.Digest")]
    [InlineData("Batch.Label")]
    [InlineData("Batch.Digest")]
    [InlineData("Range.Split")]
    [InlineData("Range.Ordinal")]
    [InlineData("Range.ExpectedRows")]
    [InlineData("Range.SourceRowEnd")]
    [InlineData("Range.Through")]
    [InlineData("Range.Boundary")]
    [InlineData("Range.TemporaryPartition")]
    public void MismatchedCommitField_IsIdentityMismatch(string field)
    {
        var sample = LoadSample(0);
        var commit = Commit(sample.Identity, sample.Target, Evidence(sample.Identity, sample.Target));
        var bad = Mutate(commit, field);

        Assert.NotEqual(commit, bad);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, BatchEvidenceCommitRules.ValidateCommit(bad));
    }

    [Fact]
    public void ExpectedTarget_IsPartOfCommitValueEquality()
    {
        var sample = LoadSample(0);
        var commit = Commit(sample.Identity, sample.Target, Evidence(sample.Identity, sample.Target));

        Assert.Equal(commit, commit with { });
        Assert.NotEqual(commit, commit with { ExpectedTarget = commit.ExpectedTarget with { TargetInstance = "other" } });
    }

    [Fact]
    public void BatchEvidenceTarget_HasNoBackfillPathFromBatchEvidence()
    {
        var type = typeof(BatchEvidenceTarget);
        Assert.True(type.IsSealed);
        Assert.Equal(
            new[]
            {
                "FormatVersion", "TargetDatabase", "TargetInstance", "TargetKey", "TargetScope", "TargetScopeKind",
                "TargetTable"
            },
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray());

        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static |
                                      BindingFlags.DeclaredOnly);
        Assert.DoesNotContain(methods, m => m.GetParameters().Any(p => UsesEvidence(p.ParameterType)));
        Assert.DoesNotContain(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            c => c.GetParameters().Any(p => UsesEvidence(p.ParameterType)));

        var factories = methods.Where(m => m.IsStatic && m.ReturnType == typeof(BatchEvidenceTarget)).ToArray();
        var factory = Assert.Single(factories);
        Assert.Equal(nameof(BatchEvidenceTarget.FromConfig), factory.Name);
        Assert.Equal(
            new[] { typeof(PipelineIdentity), typeof(LetheWakeConfig), typeof(TableSyncConfig) },
            factory.GetParameters().Select(p => p.ParameterType).ToArray());
    }

    [Fact]
    public void FromConfig_UsesNamedNonDorisConnectionIdentity_NotTheDefaultDorisTarget()
    {
        var sample = LoadSample(0);
        var connection = new PluginConnection("acme_target", "sink", "acme.sink", "sink-instance-1",
            System.Text.Json.JsonSerializer.SerializeToElement(new { Database = "acme_db" }), "");
        var config = sample.Config with
        {
            Connections = new Dictionary<string, PluginConnection>(StringComparer.OrdinalIgnoreCase)
            {
                ["acme_target"] = connection
            }
        };
        var table = sample.Table with { TargetName = "acme_target" };
        var identity = TablePlan.Create(config, table).Identity;

        var target = BatchEvidenceTarget.FromConfig(identity, config, table);

        Assert.NotEqual(sample.Identity.TargetKey, identity.TargetKey);
        Assert.Equal(identity.TargetKey, target.TargetKey);
        Assert.Equal("sink-instance-1", target.TargetInstance);
        Assert.Equal("acme_db", target.TargetDatabase);
        Assert.Equal(table.TargetTable, target.TargetTable);
        Assert.NotEqual(sample.Config.Doris.Database, target.TargetDatabase);
        Assert.Equal(BatchEvidenceTargetScopeKind.Database, target.TargetScopeKind);
        Assert.Null(target.TargetScope);
        Assert.True(BatchEvidenceCommitRules.IsExpectedTargetValid(target));
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(
            Commit(identity, target, Evidence(identity, target))));
    }

    [Fact]
    public void FromConfig_TargetNameWithoutConnection_IsRejected()
    {
        var sample = LoadSample(0);
        var table = sample.Table with { TargetName = "missing_target" };

        Assert.Throws<ArgumentException>(() => BatchEvidenceTarget.FromConfig(sample.Identity, sample.Config, table));
    }

    [Fact]
    public void TargetScopeKind_IsAppendOnly_AndDefaultsToDatabase()
    {
        Assert.Equal(0, (int)BatchEvidenceTargetScopeKind.Database);
        Assert.Equal(1, (int)BatchEvidenceTargetScopeKind.PluginNative);
        Assert.Equal(2, Enum.GetValues<BatchEvidenceTargetScopeKind>().Length);

        var sample = LoadSample(0);
        var legacyShaped = new BatchEvidenceTarget
        {
            TargetKey = sample.Target.TargetKey,
            TargetInstance = sample.Target.TargetInstance,
            TargetDatabase = sample.Target.TargetDatabase,
            TargetTable = sample.Target.TargetTable
        };

        Assert.Equal(BatchEvidenceTargetScopeKind.Database, legacyShaped.TargetScopeKind);
        Assert.Null(legacyShaped.TargetScope);
        Assert.Equal(sample.Target, legacyShaped);
        Assert.True(BatchEvidenceCommitRules.IsExpectedTargetValid(legacyShaped));
    }

    [Fact]
    public void FromConfig_SwappedSampleTablePair_IsRejected()
    {
        var first = LoadSample(0);
        var second = LoadSample(1);

        Assert.Equal(first.Config.ProjectName, second.Config.ProjectName);
        Assert.NotEqual(first.Identity.TableName, second.Table.Name);
        Assert.Throws<ArgumentException>(() =>
            BatchEvidenceTarget.FromConfig(first.Identity, second.Config, second.Table));
        Assert.Throws<ArgumentException>(() =>
            BatchEvidenceTarget.FromConfig(second.Identity, first.Config, first.Table));
    }

    [Theory]
    [InlineData("TargetTable")]
    [InlineData("Doris.Database")]
    [InlineData("Doris.ClusterId")]
    [InlineData("ProjectName")]
    [InlineData("PipelineId")]
    [InlineData("TargetName")]
    public void FromConfig_TamperedConfigOrTable_KeepsLogicalTableNameButIsRejected(string field)
    {
        var sample = LoadSample(0);
        var config = sample.Config;
        var table = sample.Table;
        switch (field)
        {
            case "TargetTable":
                table = table with { TargetTable = "ods_forged_table" };
                break;
            case "Doris.Database":
                config = config with { Doris = config.Doris with { Database = "forged_db" } };
                break;
            case "Doris.ClusterId":
                config = config with { Doris = config.Doris with { ClusterId = "forged-cluster" } };
                break;
            case "ProjectName":
                config = config with { ProjectName = "forged-project" };
                break;
            case "PipelineId":
                table = table with { PipelineId = "forged-pipeline" };
                break;
            case "TargetName":
                config = WithPluginConnection(config, "acme_target", "acme.sink", "sink-instance-1",
                    JsonSerializer.SerializeToElement(new { Database = "acme_db" }));
                table = table with { TargetName = "acme_target" };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(field), field, "unknown test field");
        }

        Assert.Equal(sample.Identity.TableName, table.Name);
        var error = Assert.Throws<ArgumentException>(() =>
            BatchEvidenceTarget.FromConfig(sample.Identity, config, table));
        Assert.NotNull(error.ParamName);
    }

    [Fact]
    public void FromConfig_TargetKeyMismatch_ReportsTargetKeyMismatch()
    {
        var sample = LoadSample(0);
        var table = sample.Table with { TargetTable = "ods_forged_table" };

        var error = Assert.Throws<ArgumentException>(() =>
            BatchEvidenceTarget.FromConfig(sample.Identity, sample.Config, table));
        Assert.StartsWith("target_key_mismatch", error.Message, StringComparison.Ordinal);
        Assert.Equal("identity", error.ParamName);
    }

    [Fact]
    public void FromConfig_PluginTargetNameChangedToAnotherConnection_IsRejected()
    {
        var plugin = LoadPluginSample();
        var table = plugin.Table with { TargetName = "orders" };

        Assert.Equal(plugin.Identity.TableName, table.Name);
        Assert.Throws<ArgumentException>(() => BatchEvidenceTarget.FromConfig(plugin.Identity, plugin.Config, table));
    }

    [Fact]
    public void FromConfig_NamedPluginDatabaseOption_IsCaseInsensitive()
    {
        var sample = LoadSample(0);
        var config = WithPluginConnection(sample.Config, "acme_target", "acme.sink", "sink-instance-1",
            JsonSerializer.SerializeToElement(new { database = "acme_db" }));
        var table = sample.Table with { TargetName = "acme_target" };
        var identity = TablePlan.Create(config, table).Identity;

        var target = BatchEvidenceTarget.FromConfig(identity, config, table);

        Assert.Equal(BatchEvidenceTargetScopeKind.Database, target.TargetScopeKind);
        Assert.Null(target.TargetScope);
        Assert.Equal("acme_db", target.TargetDatabase);
        Assert.Equal("sink-instance-1", target.TargetInstance);
        Assert.Equal(identity.TargetKey, target.TargetKey);
        var evidence = Evidence(identity, target);
        Assert.True(BatchEvidenceCommitRules.MatchesExpectedTarget(target, identity, evidence));
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(Commit(identity, target, evidence)));
    }

    [Fact]
    public void FromConfig_PipelineIdUsesTrimmedTablePipelineIdOrTableNameFallback()
    {
        var plugin = LoadPluginSample();

        var trimmedTable = plugin.Table with { PipelineId = "  orders-01  " };
        var trimmedIdentity = TablePlan.Create(plugin.Config, trimmedTable).Identity;
        Assert.Equal("orders-01", trimmedIdentity.PipelineId);
        Assert.Equal(plugin.Target,
            BatchEvidenceTarget.FromConfig(trimmedIdentity, plugin.Config, trimmedTable));

        var fallbackTable = plugin.Table with { PipelineId = "   " };
        var fallbackIdentity = TablePlan.Create(plugin.Config, fallbackTable).Identity;
        Assert.Equal(fallbackTable.Name, fallbackIdentity.PipelineId);
        Assert.Equal(plugin.Target,
            BatchEvidenceTarget.FromConfig(fallbackIdentity, plugin.Config, fallbackTable));
    }

    [Fact]
    public void FromConfig_RealPluginSample_FileTarget_UsesPluginNativeScope()
    {
        var plugin = LoadPluginSample();
        var connection = plugin.Config.Connections[plugin.Table.TargetName!];

        Assert.Equal("example.audit.ledger", connection.ProviderId);
        Assert.Equal("example-output-01", connection.InstanceId);
        Assert.Equal("orders_checked", plugin.Table.TargetTable);
        Assert.True(connection.Options.TryGetProperty("Directory", out var directory));
        Assert.False(string.IsNullOrWhiteSpace(directory.GetString()));
        Assert.False(connection.Options.TryGetProperty("Database", out _));

        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, plugin.Target.TargetScopeKind);
        Assert.Equal(string.Empty, plugin.Target.TargetDatabase);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Target.TargetScope));
        Assert.StartsWith("plugin:example.audit.ledger:", plugin.Target.TargetScope, StringComparison.Ordinal);
        Assert.Equal("example-output-01", plugin.Target.TargetInstance);
        Assert.Equal("orders_checked", plugin.Target.TargetTable);
        Assert.Equal(plugin.Identity.TargetKey, plugin.Target.TargetKey);
        Assert.True(BatchEvidenceCommitRules.IsExpectedTargetValid(plugin.Target));

        var evidence = Evidence(plugin.Identity, plugin.Target);
        Assert.Equal(string.Empty, evidence.TargetDatabase);
        Assert.True(BatchEvidenceCommitRules.MatchesExpectedTarget(plugin.Target, plugin.Identity, evidence));
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(Commit(plugin.Identity, plugin.Target, evidence)));
    }

    [Fact]
    public void FromConfig_PluginNativeScope_SeparatesDifferentDirectoryOptions()
    {
        var plugin = LoadPluginSample();
        var connection = plugin.Config.Connections[plugin.Table.TargetName!];
        var directory = connection.Options.GetProperty("Directory").GetString()!;

        var movedConfig = ReplaceConnection(plugin.Config, connection with
        {
            Options = JsonSerializer.SerializeToElement(new { Directory = directory + "-b" })
        });
        var movedIdentity = TablePlan.Create(movedConfig, plugin.Table).Identity;
        var movedTarget = BatchEvidenceTarget.FromConfig(movedIdentity, movedConfig, plugin.Table);

        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, movedTarget.TargetScopeKind);
        Assert.Equal(string.Empty, movedTarget.TargetDatabase);
        Assert.NotEqual(plugin.Target.TargetScope, movedTarget.TargetScope);
        Assert.NotEqual(plugin.Identity.MappingHash, movedIdentity.MappingHash);
        // The frozen plan target key is instance+table only; isolation comes from MappingHash and TargetScope.
        Assert.Equal(plugin.Identity.TargetKey, movedIdentity.TargetKey);
    }

    [Fact]
    public void CrossDirectoryEvidence_IsRejectedByMappingHash()
    {
        var plugin = LoadPluginSample();
        var connection = plugin.Config.Connections[plugin.Table.TargetName!];
        var directory = connection.Options.GetProperty("Directory").GetString()!;
        var movedConfig = ReplaceConnection(plugin.Config, connection with
        {
            Options = JsonSerializer.SerializeToElement(new { Directory = directory + "-b" })
        });
        var movedIdentity = TablePlan.Create(movedConfig, plugin.Table).Identity;
        var movedTarget = BatchEvidenceTarget.FromConfig(movedIdentity, movedConfig, plugin.Table);
        var originalEvidence = Evidence(plugin.Identity, plugin.Target);

        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch,
            BatchEvidenceCommitRules.ValidateCommit(Commit(movedIdentity, movedTarget, originalEvidence)));
    }

    [Theory]
    [InlineData("fake_db")]
    [InlineData(" ")]
    public void PluginNativeEvidence_WithFabricatedDatabase_IsRejected(string forgedDatabase)
    {
        var plugin = LoadPluginSample();
        var evidence = Evidence(plugin.Identity, plugin.Target) with { TargetDatabase = forgedDatabase };

        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(plugin.Target, plugin.Identity, evidence));
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch,
            BatchEvidenceCommitRules.ValidateCommit(Commit(plugin.Identity, plugin.Target, evidence)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void PluginNativeTarget_WithBlankScope_IsInvalid(string? targetScope)
    {
        var plugin = LoadPluginSample();
        var expected = plugin.Target with { TargetScope = targetScope };
        var evidence = Evidence(plugin.Identity, plugin.Target);

        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(expected));
        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(expected, plugin.Identity, evidence));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(Commit(plugin.Identity, expected, evidence)));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("fake_db")]
    [InlineData("orders_checked")]
    public void PluginNativeTarget_WithNonEmptyDatabase_IsInvalid(string database)
    {
        var plugin = LoadPluginSample();
        var expected = plugin.Target with { TargetDatabase = database };

        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(expected));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(
                Commit(plugin.Identity, expected, Evidence(plugin.Identity, plugin.Target))));
    }

    [Theory]
    [InlineData("plugin:fake:00")]
    [InlineData("scope")]
    public void DatabaseTarget_WithNonBlankScope_IsInvalid(string scope)
    {
        var sample = LoadSample(0);
        var expected = sample.Target with { TargetScope = scope };
        var evidence = Evidence(sample.Identity, sample.Target);

        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(expected));
        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(expected, sample.Identity, evidence));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(Commit(sample.Identity, expected, evidence)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void DatabaseEvidence_WithBlankDatabase_IsRejected(string blankDatabase)
    {
        var sample = LoadSample(0);
        var evidence = Evidence(sample.Identity, sample.Target) with { TargetDatabase = blankDatabase };

        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(sample.Target, sample.Identity, evidence));
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch,
            BatchEvidenceCommitRules.ValidateCommit(Commit(sample.Identity, sample.Target, evidence)));
    }

    [Fact]
    public void UnknownTargetScopeKind_IsInvalid()
    {
        var sample = LoadSample(0);
        var expectedDatabase = sample.Target with { TargetScopeKind = (BatchEvidenceTargetScopeKind)99 };
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(expectedDatabase));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(Commit(sample.Identity, expectedDatabase,
                Evidence(sample.Identity, sample.Target))));

        var plugin = LoadPluginSample();
        var expectedPlugin = plugin.Target with { TargetScopeKind = (BatchEvidenceTargetScopeKind)99 };
        var pluginEvidence = Evidence(plugin.Identity, plugin.Target);
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(expectedPlugin));
        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(expectedPlugin, plugin.Identity, pluginEvidence));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(Commit(plugin.Identity, expectedPlugin, pluginEvidence)));

        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(null!));
    }

    [Fact]
    public void CrossScopeKindShapes_AreInvalid()
    {
        var plugin = LoadPluginSample();
        var pluginEvidence = Evidence(plugin.Identity, plugin.Target);
        var nativeShapedAsDatabase = plugin.Target with
        {
            TargetScopeKind = BatchEvidenceTargetScopeKind.Database,
            TargetScope = null
        };
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(nativeShapedAsDatabase));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(
                Commit(plugin.Identity, nativeShapedAsDatabase, pluginEvidence)));

        var sample = LoadSample(0);
        var databaseShapedAsNative = sample.Target with
        {
            TargetScopeKind = BatchEvidenceTargetScopeKind.PluginNative,
            TargetScope = "plugin:lethewake.doris:not-really"
        };
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(databaseShapedAsNative));
        Assert.Equal(BatchEvidenceCommitCodes.Invalid,
            BatchEvidenceCommitRules.ValidateCommit(
                Commit(sample.Identity, databaseShapedAsNative, Evidence(sample.Identity, sample.Target))));
    }

    [Theory]
    [InlineData("{\"Database\":\"\"}")]
    [InlineData("{\"Database\":\"   \"}")]
    [InlineData("{\"database\":null}")]
    [InlineData("{\"Database\":123}")]
    [InlineData("{\"Database\":true}")]
    public void FromConfig_PluginWithPresentButInvalidDatabaseOption_IsRejected(string optionsJson)
    {
        var sample = LoadSample(0);
        var config = WithPluginConnection(sample.Config, "acme_target", "acme.sink", "sink-instance-1",
            JsonDocument.Parse(optionsJson).RootElement.Clone());
        var table = sample.Table with { TargetName = "acme_target" };

        var error = Assert.Throws<ArgumentException>(() =>
            BatchEvidenceTarget.FromConfig(sample.Identity, config, table));
        Assert.StartsWith("target_database_invalid", error.Message, StringComparison.Ordinal);
        Assert.Equal("config", error.ParamName);
    }

    [Theory]
    [InlineData("", "sink-instance-1")]
    [InlineData("   ", "sink-instance-1")]
    [InlineData("acme.sink", "")]
    [InlineData("acme.sink", "   ")]
    public void FromConfig_PluginNativeTarget_RequiresProviderAndInstance(string providerId, string instanceId)
    {
        var plugin = LoadPluginSample();
        var connection = plugin.Config.Connections["audit"];
        var config = ReplaceConnection(plugin.Config,
            connection with { ProviderId = providerId, InstanceId = instanceId });

        Assert.Throws<ArgumentException>(() =>
            BatchEvidenceTarget.FromConfig(plugin.Identity, config, plugin.Table));
    }

    [Theory]
    [InlineData("PasswordEnv")]
    [InlineData("TokenEnv")]
    [InlineData("ApiKeyEnv")]
    [InlineData("SecretEnv")]
    [InlineData("CredentialEnv")]
    [InlineData("tokenenv")]
    [InlineData("apikeyenv")]
    public void PluginNativeScope_IgnoresCredentialReferenceFields_CaseInsensitive(string credentialField)
    {
        var plugin = LoadPluginSample();
        var connection = plugin.Config.Connections[plugin.Table.TargetName!];
        var directory = connection.Options.GetProperty("Directory").GetString()!;
        var optionsJson = "{\"Directory\":" + JsonSerializer.Serialize(directory) + "," +
                          JsonSerializer.Serialize(credentialField) + ":\"SHOULD_NOT_LEAK\"}";
        var config = ReplaceConnection(plugin.Config, connection with
        {
            Options = JsonDocument.Parse(optionsJson).RootElement.Clone()
        });
        var identity = TablePlan.Create(config, plugin.Table).Identity;
        var target = BatchEvidenceTarget.FromConfig(identity, config, plugin.Table);

        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, target.TargetScopeKind);
        Assert.Equal(plugin.Target.TargetScope, target.TargetScope);
        Assert.Equal(plugin.Identity.MappingHash, identity.MappingHash);
        Assert.DoesNotContain("SHOULD_NOT_LEAK", target.TargetScope!);
        Assert.DoesNotContain(credentialField, target.TargetScope!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PluginNativeScope_CanonicalizesNestedOptionOrder_AndKeepsArrayOrder()
    {
        var plugin = LoadPluginSample();
        var connection = plugin.Config.Connections[plugin.Table.TargetName!];
        var directory = connection.Options.GetProperty("Directory").GetString()!;

        BatchEvidenceTarget TargetFor(string optionsJson)
        {
            var config = ReplaceConnection(plugin.Config, connection with
            {
                Options = JsonDocument.Parse(optionsJson).RootElement.Clone()
            });
            var identity = TablePlan.Create(config, plugin.Table).Identity;
            return BatchEvidenceTarget.FromConfig(identity, config, plugin.Table);
        }

        var baseline = TargetFor("{\"b\":1,\"a\":{\"z\":null,\"y\":[2,1]},\"c\":{\"nested\":true,\"other\":\"x\"}}");
        var reordered = TargetFor("{\"c\":{\"other\":\"x\",\"nested\":true},\"a\":{\"y\":[2,1],\"z\":null},\"b\":1}");
        Assert.Equal(baseline.TargetScope, reordered.TargetScope);

        var differentValue = TargetFor("{\"b\":1,\"a\":{\"z\":0,\"y\":[2,1]},\"c\":{\"nested\":true,\"other\":\"x\"}}");
        Assert.NotEqual(baseline.TargetScope, differentValue.TargetScope);

        var differentArrayOrder = TargetFor("{\"b\":1,\"a\":{\"z\":null,\"y\":[1,2]},\"c\":{\"nested\":true,\"other\":\"x\"}}");
        Assert.NotEqual(baseline.TargetScope, differentArrayOrder.TargetScope);

        var withNestedCredential = TargetFor("{\"Directory\":" + JsonSerializer.Serialize(directory) +
            ",\"Nested\":{\"TokenEnv\":\"SHOULD_NOT_LEAK\",\"Value\":1}}");
        var withoutNestedCredential = TargetFor("{\"Directory\":" + JsonSerializer.Serialize(directory) +
            ",\"Nested\":{\"Value\":1}}");
        Assert.Equal(withNestedCredential.TargetScope, withoutNestedCredential.TargetScope);
        Assert.DoesNotContain("SHOULD_NOT_LEAK", withNestedCredential.TargetScope!);
    }

    [Fact]
    public void CreateObservationIdempotencyKey_IsStableLogicalObservationId()
    {
        var key = BatchEvidenceCommitRules.CreateObservationIdempotencyKey("batch-label", 2, "observation-7");

        Assert.Equal("obs:batch-label:2:observation-7", key);
        Assert.Equal(key, BatchEvidenceCommitRules.CreateObservationIdempotencyKey("batch-label", 2, "observation-7"));
        Assert.Throws<ArgumentException>(() => BatchEvidenceCommitRules.CreateObservationIdempotencyKey(" ", 2, "observation-7"));
        Assert.Throws<ArgumentException>(() => BatchEvidenceCommitRules.CreateObservationIdempotencyKey("batch-label", 2, " "));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BatchEvidenceCommitRules.CreateObservationIdempotencyKey("batch-label", -1, "observation-7"));
    }

    [Fact]
    public void RequiresLegacyVerification_OnlyWhenLegacyObservationsExist()
    {
        var sample = LoadSample(0);

        Assert.False(BatchEvidenceCommitRules.RequiresLegacyVerification(null));
        Assert.False(BatchEvidenceCommitRules.RequiresLegacyVerification([]));
        Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification([Evidence(sample.Identity, sample.Target)]));
    }

    [Fact]
    public void PublishedCodesAndOutcomeValues_ArePreserved()
    {
        Assert.Equal(0, (int)BatchEvidenceCommitOutcome.Applied);
        Assert.Equal(1, (int)BatchEvidenceCommitOutcome.Duplicate);
        Assert.Equal(2, (int)BatchEvidenceCommitOutcome.Conflict);
        Assert.Equal(3, (int)BatchEvidenceCommitOutcome.Unavailable);
        Assert.Equal("evidence_version_conflict", BatchEvidenceCommitCodes.VersionConflict);
        Assert.Equal("evidence_idempotency_conflict", BatchEvidenceCommitCodes.IdempotencyConflict);
        Assert.Equal("evidence_commit_identity_mismatch", BatchEvidenceCommitCodes.IdentityMismatch);
        Assert.Equal("evidence_commit_format_unsupported", BatchEvidenceCommitCodes.FormatUnsupported);
        Assert.Equal("evidence_commit_invalid", BatchEvidenceCommitCodes.Invalid);
        Assert.Equal("evidence_commit_unavailable", BatchEvidenceCommitCodes.Unavailable);
        Assert.Equal("evidence_decision_stale_or_mismatched", BatchEvidenceCommitCodes.DecisionStaleOrMismatched);
        Assert.Equal("evidence_legacy_unverified", BatchEvidenceCommitCodes.LegacyEvidenceUnverified);
    }

    private static void AssertTargetMismatch(Sample sample, BatchEvidence evidence)
    {
        Assert.False(BatchEvidenceCommitRules.MatchesExpectedTarget(sample.Target, sample.Identity, evidence));
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch,
            BatchEvidenceCommitRules.ValidateCommit(Commit(sample.Identity, sample.Target, evidence)));
    }

    private static bool UsesEvidence(Type type) =>
        type == typeof(BatchEvidence) ||
        type == typeof(BatchEvidence[]) ||
        (type.IsGenericType && type.GetGenericArguments().Contains(typeof(BatchEvidence)));

    private static BatchEvidenceCommit Mutate(BatchEvidenceCommit commit, string field) => field switch
    {
        "Identity.ProjectName" => commit with
        {
            Identity = commit.Identity with { ProjectName = commit.Identity.ProjectName + "-forged" }
        },
        "Identity.PipelineId" => commit with
        {
            Identity = commit.Identity with { PipelineId = commit.Identity.PipelineId + "-forged" }
        },
        "Identity.MappingHash" => commit with
        {
            Identity = commit.Identity with { MappingHash = commit.Identity.MappingHash + "-forged" }
        },
        "Identity.TargetKey" => commit with
        {
            Identity = commit.Identity with { TargetKey = "forged-target-key" }
        },
        "Evidence.ProjectName" => commit with
        {
            Evidence = commit.Evidence with { ProjectName = commit.Evidence.ProjectName + "-forged" }
        },
        "Evidence.PipelineId" => commit with
        {
            Evidence = commit.Evidence with { PipelineId = commit.Evidence.PipelineId + "-forged" }
        },
        "Evidence.MappingHash" => commit with
        {
            Evidence = commit.Evidence with { MappingHash = commit.Evidence.MappingHash + "-forged" }
        },
        "Evidence.Label" => commit with
        {
            Evidence = commit.Evidence with { Label = commit.Evidence.Label + "-forged" }
        },
        "Evidence.Digest" => commit with
        {
            Evidence = commit.Evidence with { Digest = new string('a', 64) }
        },
        "Batch.Label" => commit with
        {
            Batch = commit.Batch with { Label = commit.Batch.Label + "-forged" }
        },
        "Batch.Digest" => commit with
        {
            Batch = commit.Batch with { Digest = new string('a', 64) }
        },
        "Range.Split" => commit with
        {
            Evidence = commit.Evidence with
            {
                Range = commit.Evidence.Range with { Split = commit.Evidence.Range.Split + "-forged" }
            }
        },
        "Range.Ordinal" => commit with
        {
            Evidence = commit.Evidence with
            {
                Range = commit.Evidence.Range with { Ordinal = commit.Evidence.Range.Ordinal + 1 }
            }
        },
        "Range.ExpectedRows" => commit with
        {
            Evidence = commit.Evidence with
            {
                Range = commit.Evidence.Range with { ExpectedRows = commit.Evidence.Range.ExpectedRows + 1 }
            }
        },
        "Range.SourceRowEnd" => commit with
        {
            Evidence = commit.Evidence with
            {
                Range = commit.Evidence.Range with { SourceRowEnd = commit.Evidence.Range.SourceRowEnd + 1 }
            }
        },
        "Range.Through" => commit with
        {
            Evidence = commit.Evidence with
            {
                Range = commit.Evidence.Range with { Through = "forged-through" }
            }
        },
        "Range.Boundary" => commit with
        {
            Evidence = commit.Evidence with
            {
                Range = commit.Evidence.Range with { Boundary = new SyncWatermark(null, null, s_at.AddSeconds(1)) }
            }
        },
        "Range.TemporaryPartition" => commit with
        {
            Evidence = commit.Evidence with
            {
                Range = commit.Evidence.Range with { TemporaryPartition = "forged-partition" }
            }
        },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "unknown test field")
    };

    private static Sample LoadSample(int index)
    {
        var path = Path.Combine(FindRepoRoot(), "configs", "lethewake.sample.json");
        var config = ConfigDocument.Parse(File.ReadAllText(path), path);
        var table = config.Tables[index];
        var identity = TablePlan.Create(config, table).Identity;
        var target = BatchEvidenceTarget.FromConfig(identity, config, table);
        return new Sample(config, table, identity, target);
    }

    private static Sample LoadPluginSample()
    {
        var path = Path.Combine(FindRepoRoot(), "samples", "plugins", "lethewake.v2.json");
        var config = ConfigDocument.Parse(File.ReadAllText(path), path);
        var table = config.Tables[0];
        var identity = TablePlan.Create(config, table).Identity;
        var target = BatchEvidenceTarget.FromConfig(identity, config, table);
        return new Sample(config, table, identity, target);
    }

    private static LetheWakeConfig WithPluginConnection(LetheWakeConfig config, string name, string providerId,
        string instanceId, JsonElement options) =>
        ReplaceConnection(config, new PluginConnection(name, "sink", providerId, instanceId, options, ""));

    private static LetheWakeConfig ReplaceConnection(LetheWakeConfig config, PluginConnection connection) => config with
    {
        Connections = new Dictionary<string, PluginConnection>(config.Connections, StringComparer.OrdinalIgnoreCase)
        {
            [connection.Name] = connection
        }
    };

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate LetheWake.slnx from the test output directory.");
    }

    private static BatchRange Range() => new()
    {
        Split = "split-4",
        Ordinal = 4,
        ExpectedRows = 50_000,
        SourceRowEnd = 200_000,
        Through = "2026-12-18T00:00:00Z",
        Boundary = new SyncWatermark(null, null, s_at),
        TemporaryPartition = "tmp_lw_012345"
    };

    private static BatchEvidence Evidence(PipelineIdentity identity, BatchEvidenceTarget target) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        TargetInstance = target.TargetInstance,
        TargetDatabase = target.TargetDatabase,
        TargetTable = target.TargetTable,
        Label = Label,
        Digest = Digest,
        Range = Range(),
        Attempt = 1,
        Stage = BatchEvidenceStage.Observed,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = s_at,
        RemoteState = "VISIBLE",
        TransactionId = "txn-1",
        Rows = new BatchRowCounts { LoadedRows = 50_000, FilteredRows = 0 }
    };

    private static TransferBatch Batch(BatchEvidence evidence) => new(
        evidence.Label, "run-01", SyncMode.Full, evidence.Range.Split, evidence.Range.Ordinal, evidence.Digest,
        evidence.Range.ExpectedRows, evidence.Range.TemporaryPartition, evidence.Range.Boundary, BatchStage.Dispatched)
    {
        SourceRowEnd = evidence.Range.SourceRowEnd,
        Through = evidence.Range.Through
    };

    private static BatchEvidenceCommit Commit(PipelineIdentity identity, BatchEvidenceTarget target,
        BatchEvidence evidence) => new()
    {
        Identity = identity,
        Batch = Batch(evidence),
        Evidence = evidence,
        ExpectedTarget = target,
        ExpectedVersion = 0,
        IdempotencyKey = "commit-1"
    };

    private sealed record Sample(
        LetheWakeConfig Config, TableSyncConfig Table, PipelineIdentity Identity, BatchEvidenceTarget Target);
}
