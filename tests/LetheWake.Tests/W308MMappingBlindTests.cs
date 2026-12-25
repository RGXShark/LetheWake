using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-05 field mapping workflow: real loopback Web host + real SQLite + synthetic Oracle-shaped
/// W3M_RATE_OPEN table. Three columns have unstated precision (NUMBER(*,20), NUMBER, NUMBER(*,6));
/// nothing here samples data or modifies an Oracle schema.
/// </summary>
public sealed class W308MMappingWorkflowTests
{
    private const string ProjectName = "w3mb_9x1-project";
    private const string TableName = "w3mb_unit_ext_9x1";
    private const string PipelineId = "pipe-ext";
    private const string SchemaFingerprint = "w3mb_9x1-unit-ext-fingerprint";

    private static readonly string[] s_expectedColumns =
        ["W3M_BIG_ID", "W3M_RATE_OPEN", "W3M_EXT_TOKEN", "W3M_REV_COUNT", "W3M_PLAIN", "W3M_UPDATE_TIME"];

    private static readonly JsonSerializerOptions s_webJson = new(JsonSerializerDefaults.Web);

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task MappingGetListsEveryColumnAndKeepsNullPrecisionDistinctFromZero()
    {
        await using var host = await MappingHost.CreateAsync(v2: false);
        using var response = await host.Client.GetAsync($"/api/tables/{TableName}/mapping");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var view = await MappingHost.JsonAsync(response);

        Assert.Equal(TableName, view["tableName"]!.GetValue<string>());
        Assert.Equal(PipelineId, view["pipelineId"]!.GetValue<string>());
        Assert.Equal(SchemaFingerprint, view["schemaFingerprint"]!.GetValue<string>());
        Assert.Equal(1, view["formatVersion"]!.GetValue<int>());
        Assert.True(view["canEdit"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(view["configVersion"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(view["catalogVersion"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(view["mappingHash"]!.GetValue<string>()));
        Assert.False(view["isDdlReady"]!.GetValue<bool>());
        Assert.Null(view["ddlPreview"]);
        Assert.Empty(view["overrides"]!.AsArray());
        Assert.True(host.Source.DescribeCount >= 1);

        var columns = view["columns"]!.AsArray();
        Assert.Equal(6, columns.Count);
        Assert.Equal(s_expectedColumns, columns.Select(c => c!["columnName"]!.GetValue<string>()).ToArray());

        var orderId = Column(view, "W3M_BIG_ID");
        Assert.Equal("Decided", orderId["status"]!.GetValue<string>());
        Assert.Equal("BIGINT", orderId["decision"]!["targetType"]!.GetValue<string>());
        Assert.Equal("NativeMetadata", orderId["ruleSource"]!.GetValue<string>());
        Assert.False(orderId["isLossy"]!.GetValue<bool>());
        Assert.Equal(18, orderId["sourcePrecision"]!.GetValue<int>());
        // 0 is a stated scale and must remain a number, never null/unstated.
        Assert.Equal(JsonValueKind.Number, orderId["sourceScale"]!.GetValueKind());
        Assert.Equal(0, orderId["sourceScale"]!.GetValue<int>());
        Assert.Null(orderId["currentOverride"]);
        Assert.Null(orderId["candidate"]);

        var unit = Column(view, "W3M_RATE_OPEN");
        Assert.True(unit.AsObject().ContainsKey("sourcePrecision"));
        Assert.Null(unit["sourcePrecision"]);
        Assert.Equal(20, unit["sourceScale"]!.GetValue<int>());
        Assert.Equal("NeedsConfirmation", unit["status"]!.GetValue<string>());
        Assert.Equal("DECIMAL(38, 20)", unit["candidate"]!["targetType"]!.GetValue<string>());
        Assert.Equal("mapping_unconstrained_integer_digits_unverified",
            unit["candidate"]!["reasonCode"]!.GetValue<string>());
        Assert.Equal("mapping_unconstrained_integer_digits_unverified", unit["reasonCode"]!.GetValue<string>());
        Assert.Equal("NativeMetadata", unit["ruleSource"]!.GetValue<string>());
        Assert.True(unit["isLossy"]!.GetValue<bool>());
        Assert.Equal("NeedsConfirmation", unit["defaultStatus"]!.GetValue<string>());

        var qty = Column(view, "W3M_EXT_TOKEN");
        Assert.Null(qty["sourcePrecision"]);
        Assert.Null(qty["sourceScale"]);
        Assert.Equal("NeedsConfirmation", qty["status"]!.GetValue<string>());
        Assert.Equal("STRING", qty["candidate"]!["targetType"]!.GetValue<string>());
        Assert.Equal("mapping_unconstrained_number_requires_confirmation", qty["reasonCode"]!.GetValue<string>());

        var amount = Column(view, "W3M_REV_COUNT");
        Assert.Null(amount["sourcePrecision"]);
        Assert.Equal(6, amount["sourceScale"]!.GetValue<int>());
        Assert.Equal("NeedsConfirmation", amount["status"]!.GetValue<string>());
        Assert.Equal("DECIMAL(38, 6)", amount["candidate"]!["targetType"]!.GetValue<string>());

        var note = Column(view, "W3M_PLAIN");
        Assert.Equal("Decided", note["status"]!.GetValue<string>());
        Assert.Equal("VARCHAR(200)", note["decision"]!["targetType"]!.GetValue<string>());
        Assert.Equal(100, note["maxLength"]!.GetValue<int>());

        var created = Column(view, "W3M_UPDATE_TIME");
        Assert.Equal("Decided", created["status"]!.GetValue<string>());
        Assert.Equal("DATETIME(6)", created["decision"]!["targetType"]!.GetValue<string>());

        // The three undecided columns are listed together as blockers; no legal column is hidden.
        Assert.Equal(new[] { "W3M_RATE_OPEN", "W3M_EXT_TOKEN", "W3M_REV_COUNT" },
            view["blockers"]!.AsArray().Select(b => b!["columnName"]!.GetValue<string>()).ToArray());

        // Restricted, closed target options only — never a free SQL template.
        var allowed = unit["allowedTargets"]!.AsArray().Select(o => o!["kind"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "DECIMAL", "BIGINT", "INT", "VARCHAR" }, allowed);
        foreach (var option in unit["allowedTargets"]!.AsArray())
        {
            var template = option!["template"]!.GetValue<string>();
            Assert.DoesNotContain("SELECT", template, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(";", template);
            Assert.DoesNotContain("DROP", template, StringComparison.OrdinalIgnoreCase);
        }

        var impact = view["impact"]!;
        Assert.False(impact["hasExistingWatermark"]!.GetValue<bool>());
        Assert.Equal(0, impact["openBatchCount"]!.GetValue<int>());
        Assert.Equal(0, impact["pendingOperationCount"]!.GetValue<int>());
        Assert.False(impact["mappingHashWillChange"]!.GetValue<bool>());

        // Unknown or duplicate persisted overrides never hide the remaining columns; here the table
        // has no persisted overrides at all.
        Assert.Null(view["errors"]);
    }

    [Fact]
    public async Task PreviewIsReadOnlyAndWithholdsDdlUntilLossyOverridesAreExplicitlyConfirmed()
    {
        await using var host = await MappingHost.CreateAsync(v2: false);
        var before = await host.GetMappingAsync();
        var beforeText = await File.ReadAllTextAsync(host.ConfigPath);
        var beforeVersion = before["configVersion"]!.GetValue<string>();

        // 1. Empty override preview: still three NeedsConfirmation columns and a null DDL preview.
        using var emptyPreview = await host.PreviewAsync(before, []);
        Assert.Equal(HttpStatusCode.OK, emptyPreview.StatusCode);
        var emptyView = await MappingHost.JsonAsync(emptyPreview);
        Assert.False(emptyView["isDdlReady"]!.GetValue<bool>());
        Assert.Null(emptyView["ddlPreview"]);
        Assert.Equal(3, emptyView["blockers"]!.AsArray().Count);
        Assert.Empty(emptyView["changes"]!.AsArray());
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));

        // 2. Unconfirmed candidate: preview accepts it but reports it as a remaining blocker.
        var unconfirmed = new MappingOverride
        {
            SourceColumn = "W3M_RATE_OPEN",
            TargetType = "DECIMAL(30, 10)",
            Confirmed = false,
            Reason = "draft only"
        };
        using var candidatePreview = await host.PreviewAsync(before, [unconfirmed]);
        Assert.Equal(HttpStatusCode.OK, candidatePreview.StatusCode);
        var candidateView = await MappingHost.JsonAsync(candidatePreview);
        Assert.False(candidateView["isDdlReady"]!.GetValue<bool>());
        Assert.Null(candidateView["ddlPreview"]);
        var candidateUnit = Column(candidateView, "W3M_RATE_OPEN");
        Assert.Equal("NeedsConfirmation", candidateUnit["status"]!.GetValue<string>());
        Assert.Equal("DECIMAL(30, 10)", candidateUnit["candidate"]!["targetType"]!.GetValue<string>());
        Assert.Equal("ExplicitConfig", candidateUnit["candidate"]!["ruleSource"]!.GetValue<string>());
        Assert.Equal("mapping_override_not_confirmed", candidateUnit["reasonCode"]!.GetValue<string>());
        Assert.Equal(3, candidateView["blockers"]!.AsArray().Count);
        Assert.Contains(candidateView["changes"]!.AsArray(),
            c => c!["sourceColumn"]!.GetValue<string>() == "W3M_RATE_OPEN" &&
                 c["projectedTargetType"]!.GetValue<string>() == "DECIMAL(30, 10)" &&
                 c["warningCode"]!.GetValue<string>() == "mapping_requires_confirmation");
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));

        // 3. Saving an unconfirmed (therefore lossy) override is rejected with 422 and full detail.
        using var rejectedSave = await host.PutAsync(before, [unconfirmed]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejectedSave.StatusCode);
        var rejectedView = await MappingHost.JsonAsync(rejectedSave);
        Assert.False(rejectedView["isDdlReady"]!.GetValue<bool>());
        Assert.Null(rejectedView["ddlPreview"]);
        Assert.Equal(6, rejectedView["columns"]!.AsArray().Count);
        var problems = rejectedView["errors"]!.AsArray();
        Assert.Contains(problems, p =>
            p!["columnName"]!.GetValue<string>() == "W3M_RATE_OPEN" &&
            p["code"]!.GetValue<string>() == "mapping_confirmation_required");
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Equal(beforeVersion, (await host.GetMappingAsync())["configVersion"]!.GetValue<string>());

        // 4. Explicitly confirmed lossy overrides (reason included) produce a safe DDL preview.
        var confirmed = ConfirmedOverrides();
        using var readyPreview = await host.PreviewAsync(before, confirmed);
        Assert.Equal(HttpStatusCode.OK, readyPreview.StatusCode);
        var readyView = await MappingHost.JsonAsync(readyPreview);
        Assert.True(readyView["isDdlReady"]!.GetValue<bool>());
        Assert.Empty(readyView["blockers"]!.AsArray());
        var ddl = readyView["ddlPreview"]!.GetValue<string>();
        Assert.Contains("`W3M_RATE_OPEN` DECIMAL(38, 20)", ddl);
        Assert.Contains("`W3M_EXT_TOKEN` DECIMAL(38, 6)", ddl);
        Assert.Contains("`W3M_REV_COUNT` DECIMAL(38, 6)", ddl);
        Assert.Contains("`W3M_BIG_ID` BIGINT", ddl);
        Assert.DoesNotContain("DROP", ddl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT", ddl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, readyView["changes"]!.AsArray().Count);
        Assert.True(readyView["impact"]!["mappingHashWillChange"]!.GetValue<bool>());
        var readyUnit = Column(readyView, "W3M_RATE_OPEN");
        Assert.Equal("Decided", readyUnit["status"]!.GetValue<string>());
        Assert.Equal("Confirmed", readyUnit["decision"]!["ruleSource"]!.GetValue<string>());
        Assert.True(readyUnit["decision"]!["isLossy"]!.GetValue<bool>());
        Assert.Equal("ops-verified unit range", readyUnit["decision"]!["confirmationReason"]!.GetValue<string>());
        // Preview never writes configuration.
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));

        // 5. Save succeeds, returns the new version/hash and persists the confirmed overrides.
        using var saveResponse = await host.PutAsync(before, confirmed);
        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
        var saved = await MappingHost.JsonAsync(saveResponse);
        Assert.True(saved["saved"]!.GetValue<bool>());
        Assert.True(saved["isDdlReady"]!.GetValue<bool>());
        Assert.Equal(ddl, saved["ddlPreview"]!.GetValue<string>());
        Assert.NotEqual(beforeVersion, saved["configVersion"]!.GetValue<string>());
        Assert.NotEqual(before["mappingHash"]!.GetValue<string>(), saved["mappingHash"]!.GetValue<string>());
        Assert.Equal(3, saved["overrides"]!.AsArray().Count);
        Assert.All(saved["columns"]!.AsArray(), c => Assert.Equal("Decided", c!["status"]!.GetValue<string>()));

        var raw = await host.SavedAsync();
        var persisted = raw["Tables"]![0]!["MappingOverrides"]!.AsArray();
        Assert.Equal(3, persisted.Count);
        Assert.Equal(new[] { "W3M_EXT_TOKEN", "W3M_RATE_OPEN", "W3M_REV_COUNT" },
            persisted.Select(o => o!["SourceColumn"]!.GetValue<string>()).ToArray());
        Assert.All(persisted, o => Assert.True(o!["Confirmed"]!.GetValue<bool>()));

        // 6. Cancel: removing every override through the ordinary save removes the JSON key and
        //    returns the table to the default policy (the three columns need confirmation again).
        var current = await host.GetMappingAsync();
        Assert.Equal(saved["configVersion"]!.GetValue<string>(), current["configVersion"]!.GetValue<string>());
        using var clearResponse = await host.PutAsync(current, []);
        Assert.Equal(HttpStatusCode.OK, clearResponse.StatusCode);
        var cleared = await MappingHost.JsonAsync(clearResponse);
        Assert.False(cleared["isDdlReady"]!.GetValue<bool>());
        Assert.Null(cleared["ddlPreview"]);
        Assert.Empty(cleared["overrides"]!.AsArray());
        Assert.Equal(3, cleared["blockers"]!.AsArray().Count);
        var clearedRaw = await host.SavedAsync();
        Assert.False(clearedRaw["Tables"]![0]!.AsObject().ContainsKey("MappingOverrides"));
        Assert.True((await host.GetMappingAsync())["columns"]!.AsArray()
            .Single(c => c!["columnName"]!.GetValue<string>() == "W3M_RATE_OPEN")!["currentOverride"] is null);
    }

    [Fact]
    public async Task ConfirmedSaveSurvivesRestartAndDescribeMappingAndDdlAgree()
    {
        await using var host = await MappingHost.CreateAsync(v2: false);
        var before = await host.GetMappingAsync();
        using var saveResponse = await host.PutAsync(before, ConfirmedOverrides());
        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
        var saved = await MappingHost.JsonAsync(saveResponse);
        var savedDdl = saved["ddlPreview"]!.GetValue<string>();
        var savedHash = saved["mappingHash"]!.GetValue<string>();
        var savedVersion = saved["configVersion"]!.GetValue<string>();

        // Restart: the host re-reads the config file, creates fresh state-store/engine/web instances.
        await host.RestartAsync();

        var reloadedTable = host.Config.Tables.Single(t => t.Name == TableName);
        Assert.Equal(3, reloadedTable.MappingOverrides.Count);
        Assert.All(reloadedTable.MappingOverrides, o => Assert.True(o.Confirmed));
        Assert.Equal("ops-verified unit range",
            reloadedTable.MappingOverrides.Single(o => o.SourceColumn == "W3M_RATE_OPEN").Reason);

        // Describe after restart: same real schema fingerprint the operator saved against.
        var schema = await host.Engine.DescribeTableAsync(host.Config, reloadedTable, default);
        Assert.Equal(saved["schemaFingerprint"]!.GetValue<string>(), schema.Fingerprint);
        Assert.Equal(6, schema.Columns.Count);
        Assert.Null(schema.Columns.Single(c => c.Name == "W3M_RATE_OPEN").Precision);
        Assert.Equal(20, schema.Columns.Single(c => c.Name == "W3M_RATE_OPEN").Scale);
        Assert.Equal(0, schema.Columns.Single(c => c.Name == "W3M_BIG_ID").Scale);

        // Mapping after restart: the endpoint reads the exact same saved decisions and hash.
        var view = await host.GetMappingAsync();
        Assert.Equal(savedVersion, view["configVersion"]!.GetValue<string>());
        Assert.Equal(savedHash, view["mappingHash"]!.GetValue<string>());
        Assert.True(view["isDdlReady"]!.GetValue<bool>());
        Assert.Equal(savedDdl, view["ddlPreview"]!.GetValue<string>());
        Assert.Equal(3, view["overrides"]!.AsArray().Count);
        Assert.Equal(6, view["columns"]!.AsArray().Count);
        var unit = Column(view, "W3M_RATE_OPEN");
        Assert.Equal("Decided", unit["status"]!.GetValue<string>());
        Assert.Equal("DECIMAL(38, 20)", unit["decision"]!["targetType"]!.GetValue<string>());
        Assert.Equal("Confirmed", unit["decision"]!["ruleSource"]!.GetValue<string>());
        Assert.True(unit["decision"]!["isLossy"]!.GetValue<bool>());
        Assert.Equal("ops-verified unit range", unit["decision"]!["confirmationReason"]!.GetValue<string>());
        Assert.Equal("DECIMAL(38, 20)", unit["currentOverride"]!["targetType"]!.GetValue<string>());
        Assert.Empty(view["blockers"]!.AsArray());

        // DDL generated from the reloaded typed config + the same resolver is byte-for-byte the
        // preview that was persisted; the mapping hash protects the same decisions.
        var identity = TablePlan.Create(host.Config, reloadedTable).Identity;
        Assert.Equal(savedHash, identity.MappingHash);
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, reloadedTable.MappingOverrides, default);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        var ddl = DorisSqlWriter.WriteCreateTableDdl(host.Config.Doris.Database, reloadedTable, schema, report);
        Assert.Equal(savedDdl, ddl);
        Assert.Contains("`W3M_EXT_TOKEN` DECIMAL(38, 6)", ddl);
        Assert.DoesNotContain("DROP", ddl, StringComparison.OrdinalIgnoreCase);

        // The file on disk is still the same saved override set (unknown fields untouched by restart).
        var raw = await host.SavedAsync();
        Assert.Equal(3, raw["Tables"]![0]!["MappingOverrides"]!.AsArray().Count);
        Assert.Equal("kept-table", raw["Tables"]![0]!["FutureTableField"]!.GetValue<string>());
    }

    [Fact]
    public async Task FreeSqlAndUnknownColumnOverridesAreRejectedWithoutTouchingTheConfiguration()
    {
        await using var host = await MappingHost.CreateAsync(v2: false);
        var before = await host.GetMappingAsync();
        var beforeText = await File.ReadAllTextAsync(host.ConfigPath);
        var beforeVersion = before["configVersion"]!.GetValue<string>();

        var freeSql = new MappingOverride
        {
            SourceColumn = "W3M_RATE_OPEN",
            TargetType = "DECIMAL(38, 6); DROP TABLE ods_w3mb_unit_ext_9x1",
            Confirmed = true,
            Reason = "malicious injection attempt"
        };
        using var rejected = await host.PutAsync(before, [freeSql]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        var rejectedView = await MappingHost.JsonAsync(rejected);
        Assert.Null(rejectedView["ddlPreview"]);
        Assert.False(rejectedView["isDdlReady"]!.GetValue<bool>());
        Assert.Equal(6, rejectedView["columns"]!.AsArray().Count);
        Assert.Contains(rejectedView["errors"]!.AsArray(), p =>
            p!["columnName"]!.GetValue<string>() == "W3M_RATE_OPEN" &&
            p["code"]!.GetValue<string>() == "mapping_invalid_target_type");
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.DoesNotContain("DROP TABLE", await File.ReadAllTextAsync(host.ConfigPath), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeVersion, (await host.GetMappingAsync())["configVersion"]!.GetValue<string>());

        // Preview rejects the same non-whitelist text; it never becomes a DDL preview.
        using var rejectedPreview = await host.PreviewAsync(before, [freeSql]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejectedPreview.StatusCode);
        var previewView = await MappingHost.JsonAsync(rejectedPreview);
        Assert.Null(previewView["ddlPreview"]);
        Assert.Contains(previewView["errors"]!.AsArray(), p =>
            p!["code"]!.GetValue<string>() == "mapping_invalid_target_type");
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));

        // Unknown columns and duplicate overrides are rejected with their own machine codes.
        var unknown = new MappingOverride
        {
            SourceColumn = "NOT_A_COLUMN",
            TargetType = "BIGINT",
            Confirmed = true,
            Reason = "test"
        };
        using var unknownResponse = await host.PutAsync(before, [unknown]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownResponse.StatusCode);
        var unknownView = await MappingHost.JsonAsync(unknownResponse);
        Assert.Contains(unknownView["errors"]!.AsArray(), p =>
            p!["columnName"]!.GetValue<string>() == "NOT_A_COLUMN" &&
            p["code"]!.GetValue<string>() == "mapping_unknown_override_column");

        var duplicate = new MappingOverride
        {
            SourceColumn = "W3M_RATE_OPEN",
            TargetType = "DECIMAL(38, 6)",
            Confirmed = true,
            Reason = "duplicate"
        };
        using var duplicateResponse = await host.PutAsync(before, [duplicate, duplicate]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, duplicateResponse.StatusCode);
        var duplicateView = await MappingHost.JsonAsync(duplicateResponse);
        Assert.Contains(duplicateView["errors"]!.AsArray(), p =>
            p!["columnName"]!.GetValue<string>() == "W3M_RATE_OPEN" &&
            p["code"]!.GetValue<string>() == "mapping_duplicate_column");

        // Nothing above changed the persisted file or its version.
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Equal(beforeVersion, (await host.GetMappingAsync())["configVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task StaleConfigVersionMissingPreconditionAndWrongCatalogAreRejected()
    {
        await using var host = await MappingHost.CreateAsync(v2: false);
        var before = await host.GetMappingAsync();
        var oldVersion = before["configVersion"]!.GetValue<string>();
        var catalog = before["catalogVersion"]!.GetValue<string>();

        using var first = await host.PutAsync(before, ConfirmedOverrides());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var saved = await MappingHost.JsonAsync(first);
        var newVersion = saved["configVersion"]!.GetValue<string>();
        Assert.NotEqual(oldVersion, newVersion);
        var savedText = await File.ReadAllTextAsync(host.ConfigPath);

        // Same (now stale) If-Match with the full valid override list is rejected: 409 + current version.
        using var stale = await host.PutAsync(before, ConfirmedOverrides());
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var staleView = await MappingHost.JsonAsync(stale);
        Assert.Equal("config_version_conflict", staleView["code"]!.GetValue<string>());
        Assert.Equal(newVersion, staleView["configVersion"]!.GetValue<string>());
        Assert.Equal(savedText, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Equal(3, (await host.GetMappingAsync())["overrides"]!.AsArray().Count);

        // Missing If-Match is a precondition failure (428), not a silent write.
        using var missing = await host.PutRawAsync(
            $"/api/tables/{TableName}/mapping", bodyJson: host.MappingBody(saved, []),
            ifMatch: null, catalog: catalog);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        Assert.Equal("config_version_conflict", (await MappingHost.JsonAsync(missing))["code"]!.GetValue<string>());
        Assert.Equal(savedText, await File.ReadAllTextAsync(host.ConfigPath));

        // Wrong catalog version is a 409 catalog conflict even with the current config version.
        using var wrongCatalog = await host.PutRawAsync(
            $"/api/tables/{TableName}/mapping", bodyJson: host.MappingBody(saved, []),
            ifMatch: newVersion, catalog: "bogus-catalog-version");
        Assert.Equal(HttpStatusCode.Conflict, wrongCatalog.StatusCode);
        Assert.Equal("catalog_version_conflict", (await MappingHost.JsonAsync(wrongCatalog))["code"]!.GetValue<string>());
        Assert.Equal(savedText, await File.ReadAllTextAsync(host.ConfigPath));

        // A schema fingerprint that is not the described source schema also fails with 409.
        using var mismatchBody = new HttpRequestMessage(HttpMethod.Put, $"/api/tables/{TableName}/mapping")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { schemaFingerprint = "stale-schema-fp", overrides = Array.Empty<MappingOverride>() }),
                Encoding.UTF8, "application/json")
        };
        mismatchBody.Headers.TryAddWithoutValidation("If-Match", "\"" + newVersion + "\"");
        mismatchBody.Headers.TryAddWithoutValidation("X-Catalog-Version", catalog);
        using var mismatch = await host.Client.SendAsync(mismatchBody);
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        var mismatchView = await MappingHost.JsonAsync(mismatch);
        Assert.Equal("mapping_schema_mismatch", mismatchView["code"]!.GetValue<string>());
        Assert.Equal(SchemaFingerprint, mismatchView["schemaFingerprint"]!.GetValue<string>());
        Assert.Equal(savedText, await File.ReadAllTextAsync(host.ConfigPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V1AndV2SavesPreserveUnknownFieldsAndCredentialReferences(bool v2)
    {
        await using var host = await MappingHost.CreateAsync(v2);
        var before = await host.GetMappingAsync();
        Assert.Equal(v2 ? 2 : 1, before["formatVersion"]!.GetValue<int>());

        using var savedResponse = await host.PutAsync(before, ConfirmedOverrides());
        Assert.Equal(HttpStatusCode.OK, savedResponse.StatusCode);
        var saved = await MappingHost.JsonAsync(savedResponse);
        Assert.True(saved["isDdlReady"]!.GetValue<bool>());
        var raw = await host.SavedAsync();
        Assert.Equal(25, raw["Future"]!["v"]!.GetValue<int>());

        if (!v2)
        {
            var table = raw["Tables"]![0]!.AsObject();
            Assert.Equal("kept-table", table["FutureTableField"]!.GetValue<string>());
            Assert.Equal("LETHEWAKE_W308M_ORACLE",
                raw["Sources"]!["src"]!["ConnectionStringEnv"]!.GetValue<string>());
            Assert.Equal("LETHEWAKE_W308M_DORIS", raw["Doris"]!["PasswordEnv"]!.GetValue<string>());
            Assert.Equal("root", raw["Doris"]!["Username"]!.GetValue<string>());
            var overrides = table["MappingOverrides"]!.AsArray();
            Assert.Equal(3, overrides.Count);
            Assert.Equal(new[] { "W3M_EXT_TOKEN", "W3M_RATE_OPEN", "W3M_REV_COUNT" },
                overrides.Select(o => o!["SourceColumn"]!.GetValue<string>()).ToArray());
            Assert.All(overrides, o => Assert.True(o!["Confirmed"]!.GetValue<bool>()));
        }
        else
        {
            var sourceOptions = raw["Connections"]!["source"]!["Options"]!;
            Assert.Equal("LETHEWAKE_W308M_ORACLE", sourceOptions["ConnectionStringEnv"]!.GetValue<string>());
            Assert.Equal("LETHEWAKE_W308M_TOKEN", sourceOptions["TokenEnv"]!.GetValue<string>());
            Assert.Equal("future-sensitive-value", sourceOptions["UnknownFutureField"]!.GetValue<string>());
            var sinkOptions = raw["Connections"]!["doris"]!["Options"]!;
            Assert.Equal("LETHEWAKE_W308M_DORIS", sinkOptions["PasswordEnv"]!.GetValue<string>());
            Assert.Equal("kept-doris", sinkOptions["FutureDorisOption"]!.GetValue<string>());
            var pipeline = raw["Pipelines"]![0]!.AsObject();
            Assert.True(pipeline["FutureFlag"]!.GetValue<bool>());
            Assert.Equal(PipelineId, pipeline["PipelineId"]!.GetValue<string>());
            var overrides = pipeline["MappingOverrides"]!.AsArray();
            Assert.Equal(3, overrides.Count);
            Assert.Equal(new[] { "W3M_EXT_TOKEN", "W3M_RATE_OPEN", "W3M_REV_COUNT" },
                overrides.Select(o => o!["SourceColumn"]!.GetValue<string>()).ToArray());
            Assert.All(overrides, o => Assert.True(o!["Confirmed"]!.GetValue<bool>()));
        }

        // The saved V1/V2 projection yields the same DDL: source facts plus confirmed overrides.
        Assert.Contains("`W3M_RATE_OPEN` DECIMAL(38, 20)", saved["ddlPreview"]!.GetValue<string>());

        // Reset every override: the MappingOverrides key must disappear from the raw JSON while all
        // unknown fields and environment-variable references stay byte-for-byte present.
        var current = await host.GetMappingAsync();
        using var clearedResponse = await host.PutAsync(current, []);
        Assert.Equal(HttpStatusCode.OK, clearedResponse.StatusCode);
        var rawCleared = await host.SavedAsync();
        Assert.Equal(25, rawCleared["Future"]!["v"]!.GetValue<int>());
        if (!v2)
        {
            var table = rawCleared["Tables"]![0]!.AsObject();
            Assert.False(table.ContainsKey("MappingOverrides"));
            Assert.Equal("kept-table", table["FutureTableField"]!.GetValue<string>());
            Assert.Equal("LETHEWAKE_W308M_ORACLE",
                rawCleared["Sources"]!["src"]!["ConnectionStringEnv"]!.GetValue<string>());
            Assert.Equal("LETHEWAKE_W308M_DORIS", rawCleared["Doris"]!["PasswordEnv"]!.GetValue<string>());
        }
        else
        {
            var pipeline = rawCleared["Pipelines"]![0]!.AsObject();
            Assert.False(pipeline.ContainsKey("MappingOverrides"));
            Assert.True(pipeline["FutureFlag"]!.GetValue<bool>());
            Assert.Equal("LETHEWAKE_W308M_TOKEN",
                rawCleared["Connections"]!["source"]!["Options"]!["TokenEnv"]!.GetValue<string>());
            Assert.Equal("future-sensitive-value",
                rawCleared["Connections"]!["source"]!["Options"]!["UnknownFutureField"]!.GetValue<string>());
            Assert.Equal("LETHEWAKE_W308M_DORIS",
                rawCleared["Connections"]!["doris"]!["Options"]!["PasswordEnv"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ExistingWatermarkOpenBatchAndPendingWorkAreReportedAndBlockChanges()
    {
        await using var host = await MappingHost.CreateAsync(v2: false);
        var cfg = host.Config;
        var table = cfg.Tables.Single(t => t.Name == TableName);
        var plan = TablePlan.Create(cfg, table);
        await host.Store.InitializeAsync(default);
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        await host.Store.SaveWatermarkAsync(cfg.ProjectName, table.Name,
            new SyncWatermark(now.AddMinutes(-5), 42, now), default);
        await host.Store.RecordBatchAsync(plan.Identity, new TransferBatch(
            "w3mb_unit_ext_9x1__inc__0001", "run-w3mb_9x1-1", SyncMode.Incremental, "split-0", 0, "digest-w3mb_9x1", 10,
            null, null, BatchStage.Dispatched), default);
        await host.Store.SaveOperationAsync(plan.Identity, new PendingOperation(
            "op-w3mb_9x1-1", OperationKind.Refresh, "mv_w3mb_unit_ext_9x1", OperationState.Waiting), default);

        var view = await host.GetMappingAsync();
        var impact = view["impact"]!;
        Assert.True(impact["hasExistingWatermark"]!.GetValue<bool>());
        Assert.Equal(1, impact["openBatchCount"]!.GetValue<int>());
        Assert.Equal(1, impact["pendingOperationCount"]!.GetValue<int>());
        Assert.False(impact["mappingHashWillChange"]!.GetValue<bool>());
        Assert.Equal("mapping_has_unfinished_work", impact["warningCode"]!.GetValue<string>());
        Assert.Equal(plan.MappingHash, impact["currentMappingHash"]!.GetValue<string>());

        // The read-only preview shows the hash change and the existing progress before saving.
        using var previewResponse = await host.PreviewAsync(view, ConfirmedOverrides());
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = await MappingHost.JsonAsync(previewResponse);
        Assert.True(preview["isDdlReady"]!.GetValue<bool>());
        var previewImpact = preview["impact"]!;
        Assert.True(previewImpact["mappingHashWillChange"]!.GetValue<bool>());
        Assert.Equal("mapping_hash_will_change", previewImpact["warningCode"]!.GetValue<string>());
        Assert.True(previewImpact["hasExistingWatermark"]!.GetValue<bool>());
        Assert.Equal(1, previewImpact["openBatchCount"]!.GetValue<int>());
        Assert.Equal(1, previewImpact["pendingOperationCount"]!.GetValue<int>());
        Assert.NotEqual(plan.MappingHash, previewImpact["projectedMappingHash"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(preview["ddlPreview"]!.GetValue<string>()));

        // Existing protection refuses the mapping change while open work belongs to the old mapping.
        var beforeText = await File.ReadAllTextAsync(host.ConfigPath);
        using var rejected = await host.PutAsync(view, ConfirmedOverrides());
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var rejectedView = await MappingHost.JsonAsync(rejected);
        Assert.Equal("mapping_has_unfinished_work", rejectedView["code"]!.GetValue<string>());
        Assert.Equal(view["configVersion"]!.GetValue<string>(), rejectedView["configVersion"]!.GetValue<string>());
        Assert.Equal(beforeText, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Empty((await host.GetMappingAsync())["overrides"]!.AsArray());
        Assert.Single(await host.Store.GetOpenBatchesAsync(plan.Identity, default));
        Assert.Single(await host.Store.GetPendingAsync(plan.Identity, default));
    }

    // ---------------------------------------------------------------- fixture helpers

    private static MappingOverride[] ConfirmedOverrides() =>
    [
        new MappingOverride
        {
            SourceColumn = "W3M_RATE_OPEN",
            TargetType = "DECIMAL(38, 20)",
            Confirmed = true,
            Reason = "ops-verified unit range"
        },
        new MappingOverride
        {
            SourceColumn = "W3M_EXT_TOKEN",
            TargetType = "DECIMAL(38, 6)",
            Confirmed = true,
            Reason = "ops-verified quantity range"
        },
        new MappingOverride
        {
            SourceColumn = "W3M_REV_COUNT",
            TargetType = "DECIMAL(38, 6)",
            Confirmed = true,
            Reason = "ops-verified amount range"
        }
    ];

    private static JsonNode Column(JsonNode view, string columnName) =>
        view["columns"]!.AsArray().Single(c => c!["columnName"]!.GetValue<string>() == columnName)!;

    private static TableSchema Schema() => new(
        "MES",
        "W3MB_9X1_W3M_RATE_OPEN",
        [
            new ColumnSchema("W3M_BIG_ID", CanonicalType.Decimal, "NUMBER", false, 18, 0, IsPrimaryKey: true),
            new ColumnSchema("W3M_RATE_OPEN", CanonicalType.Decimal, "NUMBER", true, null, 20),
            new ColumnSchema("W3M_EXT_TOKEN", CanonicalType.Decimal, "NUMBER", true, null, null),
            new ColumnSchema("W3M_REV_COUNT", CanonicalType.Decimal, "NUMBER", true, null, 6),
            new ColumnSchema("W3M_PLAIN", CanonicalType.String, "VARCHAR2", true, MaxLength: 100),
            new ColumnSchema("W3M_UPDATE_TIME", CanonicalType.DateTime, "DATE", false)
        ],
        SchemaFingerprint);

    private static string V1ConfigJson() => """
        {
          "FormatVersion": 1,
          "ProjectName": "w3mb_9x1-project",
          "StateDbPath": "__STATE_DB__",
          "Doris": {
            "Database": "w3mb_9x1_db",
            "PasswordEnv": "LETHEWAKE_W308M_DORIS",
            "Username": "root",
            "QueryHost": "127.0.0.1",
            "QueryPort": 9030,
            "FeHttpEndpoints": "http://127.0.0.1:8030",
            "Compression": "None"
          },
          "Sources": {
            "src": {
              "Kind": "Oracle",
              "InstanceId": "w3mb_9x1-oracle",
              "ConnectionStringEnv": "LETHEWAKE_W308M_ORACLE",
              "FetchSizeBytes": 4194304,
              "CommandTimeoutSeconds": 300
            }
          },
          "Tables": [
            {
              "Name": "w3mb_unit_ext_9x1",
              "PipelineId": "pipe-ext",
              "SourceName": "src",
              "SourceTable": "W3MB_9X1_W3M_RATE_OPEN",
              "TargetTable": "ods_w3mb_unit_ext_9x1",
              "PrimaryKeys": ["W3M_BIG_ID"],
              "Parallelism": 1,
              "WriteParallelism": 1,
              "BatchRowCount": 100,
              "FutureTableField": "kept-table",
              "MappingOverrides": []
            }
          ],
          "Future": { "v": 25 }
        }
        """;

    private static string V2ConfigJson() => """
        {
          "FormatVersion": 2,
          "ProjectName": "w3mb_9x1-project",
          "StateDbPath": "__STATE_DB__",
          "Future": { "v": 25 },
          "Connections": {
            "source": {
              "Role": "source",
              "ProviderId": "lethewake.oracle",
              "InstanceId": "w3mb_9x1-oracle",
              "Options": {
                "ConnectionStringEnv": "LETHEWAKE_W308M_ORACLE",
                "TokenEnv": "LETHEWAKE_W308M_TOKEN",
                "UnknownFutureField": "future-sensitive-value"
              }
            },
            "doris": {
              "Role": "sink",
              "ProviderId": "lethewake.doris",
              "InstanceId": "w3mb_9x1-doris",
              "Options": {
                "Database": "w3mb_9x1_db",
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "FeHttpEndpoints": "http://127.0.0.1:8030",
                "Username": "root",
                "PasswordEnv": "LETHEWAKE_W308M_DORIS",
                "FutureDorisOption": "kept-doris"
              }
            }
          },
          "Pipelines": [
            {
              "PipelineId": "pipe-ext",
              "Name": "w3mb_unit_ext_9x1",
              "Source": "source",
              "SourceTable": "W3MB_9X1_W3M_RATE_OPEN",
              "Target": "doris",
              "TargetTable": "ods_w3mb_unit_ext_9x1",
              "Strategy": "UpdateTime",
              "PrimaryKeys": ["W3M_BIG_ID"],
              "Parallelism": 1,
              "WriteParallelism": 1,
              "BatchRowCount": 100,
              "FutureFlag": true,
              "MappingOverrides": []
            }
          ]
        }
        """;

    private sealed class UnitExtSource : ISourceAdapter
    {
        public SourceKind Kind => SourceKind.Oracle;
        public int DescribeCount { get; private set; }

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) => Task.CompletedTask;

        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct)
        {
            DescribeCount++;
            return Task.FromResult(Schema());
        }

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SplitSpec>>([new FullScanSplit("all")]);

        public IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SplitSpec split, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, CancellationToken ct) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection,
            TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) => throw new NotSupportedException();

        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark watermark, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class MappingHost : IAsyncDisposable
    {
        private readonly string _directory;

        private MappingHost(string directory)
        {
            _directory = directory;
            ConfigPath = Path.Combine(directory, "config.json");
            StateDbPath = Path.Combine(directory, "state.db");
        }

        internal string ConfigPath { get; }
        internal string StateDbPath { get; }
        internal UnitExtSource Source { get; } = new();
        internal SyncEngineServiceTests.FakeDorisSink Sink { get; } = new();
        internal SqliteStateStore Store { get; private set; } = null!;
        internal SyncEngineService Engine { get; private set; } = null!;
        internal LetheWakeConfig Config { get; private set; } = null!;
        internal WebApplication App { get; private set; } = null!;
        internal HttpClient Client { get; private set; } = null!;

        internal static async Task<MappingHost> CreateAsync(bool v2)
        {
            var directory = Path.Combine(Path.GetTempPath(), "lw-w3mb_9x1-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var host = new MappingHost(directory);
            var json = (v2 ? V2ConfigJson() : V1ConfigJson())
                .Replace("__STATE_DB__", host.StateDbPath.Replace('\\', '/'), StringComparison.Ordinal);
            await File.WriteAllTextAsync(host.ConfigPath, json, new UTF8Encoding(false));
            await host.StartAsync();
            return host;
        }

        internal async Task StartAsync()
        {
            Config = (await HostConfiguration.ReadAsync(ConfigPath, default)).Config;
            Store ??= new SqliteStateStore(Config.StateDbPath);
            var registry = ConnectorRegistry.Create(new ISourceAdapter[] { Source }, Sink);
            Engine = new SyncEngineService(registry, Store);
            App = LetheWakeWebApp.Create(registry,
                ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
                Config, Engine, Store, [], configFilePath: ConfigPath);
            await App.StartAsync();
            Client = new HttpClient { BaseAddress = new Uri(App.Urls.First()) };
            Client.DefaultRequestHeaders.Add("X-LetheWake-Format", "2");
            Client.DefaultRequestHeaders.Add("X-LetheWake-Editor", "1");
        }

        /// <summary>Re-read the saved config file and rebuild every runtime instance.</summary>
        internal async Task RestartAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            Config = (await HostConfiguration.ReadAsync(ConfigPath, default)).Config;
            TestDatabase.Release(Config.StateDbPath);
            Store = new SqliteStateStore(Config.StateDbPath);
            await StartAsync();
        }

        internal async Task<JsonNode> GetMappingAsync()
        {
            using var response = await Client.GetAsync($"/api/tables/{TableName}/mapping");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await JsonAsync(response);
        }

        internal async Task<JsonNode> SavedAsync() => JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!;

        internal string MappingBody(JsonNode view, IReadOnlyList<MappingOverride> overrides) =>
            JsonSerializer.Serialize(new
            {
                schemaFingerprint = view["schemaFingerprint"]!.GetValue<string>(),
                overrides
            });

        internal async Task<HttpResponseMessage> PreviewAsync(JsonNode view, IReadOnlyList<MappingOverride> overrides)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tables/{TableName}/mapping/preview")
            {
                Content = new StringContent(MappingBody(view, overrides), Encoding.UTF8, "application/json")
            };
            return await Client.SendAsync(request);
        }

        internal Task<HttpResponseMessage> PutAsync(JsonNode view, IReadOnlyList<MappingOverride> overrides) =>
            PutRawAsync($"/api/tables/{TableName}/mapping", MappingBody(view, overrides),
                view["configVersion"]!.GetValue<string>(), view["catalogVersion"]!.GetValue<string>());

        internal async Task<HttpResponseMessage> PutRawAsync(string route, string bodyJson, string? ifMatch,
            string? catalog)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, route)
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
            };
            if (ifMatch is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", "\"" + ifMatch + "\"");
            }

            if (catalog is not null)
            {
                request.Headers.TryAddWithoutValidation("X-Catalog-Version", catalog);
            }

            return await Client.SendAsync(request);
        }

        internal static async Task<JsonNode> JsonAsync(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(text), $"Expected a JSON body, got HTTP {(int)response.StatusCode}");
            return JsonNode.Parse(text)!;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                Client?.Dispose();
                if (App is not null)
                {
                    try
                    {
                        await App.StopAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    await App.DisposeAsync();
                }
            }
            finally
            {
                TestDatabase.Release(StateDbPath);
                try
                {
                    Directory.Delete(_directory, true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
