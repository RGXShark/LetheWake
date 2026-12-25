using System.Text.RegularExpressions;
using LetheWake.Core.Localization;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Offline W3-06 gates for the shared console. They lock the wiring that a browser test
/// cannot isolate cheaply: optional W3 modules are lazy and null-safe, the legacy list no
/// longer truncates batches at eight or counts Verified batches as pending, and an execute
/// button can only come from a server-issued one-shot token. No rendered pixel snapshot is
/// taken here.
/// </summary>
public sealed class W306ConsoleAndRecoveryUiTests
{
    private static readonly string s_root = FindWebRoot();

    private static string Read(string name) => File.ReadAllText(Path.Combine(s_root, name));

    [Fact]
    public void Index_IncludesW3Stylesheets_AndRecoveryCssUsesThemeTokensAndContainerRules()
    {
        var html = Read("index.html");
        foreach (var cssFile in new[] { "recovery.css", "preflight.css", "mapping.css", "diagnostics.css" })
        {
            Assert.Contains($"href=\"/{cssFile}\"", html);
        }

        Assert.True(File.Exists(Path.Combine(s_root, "recovery.css")));
        var css = Read("recovery.css");
        Assert.Contains("var(--paper)", css);
        Assert.Contains("var(--ink)", css);
        Assert.Contains("var(--signal)", css);
        Assert.Contains("container-name: rp", css);
        Assert.Contains("@container rp", css);
        Assert.Contains("prefers-reduced-motion", css);
        Assert.Contains("@media (max-width: 768px)", css);
    }

    [Fact]
    public void OptionalW3Modules_AreLazilyImportedWithNullFallback_AndMountedFromSharedEntryPoints()
    {
        var detail = Read("detail-tabs.js");
        Assert.Contains("import('./mapping.js').catch(() => null)", detail);
        Assert.Contains("import('./recovery.js').catch(() => null)", detail);
        Assert.Contains("renderMappingPanel", detail);
        Assert.Contains("renderRecoveryPanel", detail);

        var app = Read("app.js");
        Assert.Contains("import('./preflight.js').catch(() => null)", app);
        Assert.Contains("openPreflightDrawer", app);
        Assert.Contains("onJump", app);
        Assert.Contains("onCreateTarget", app);
        Assert.Contains("onRunConfirmed", app);

        var operations = Read("operations.js");
        Assert.Contains("import('./diagnostics.js').catch(() => null)", operations);
        Assert.Contains("openDiagnosticsDrawer", operations);

        foreach (var file in new[] { "detail-tabs.js", "app.js", "operations.js", "views.js", "recovery.js" })
        {
            Assert.False(
                Regex.IsMatch(Read(file), @"^\s*import\s+[^;]*from\s+['""]\./(?:preflight|mapping|diagnostics)\.js['""]", RegexOptions.Multiline),
                $"{file} must not statically import an optional W3 module.");
        }
    }

    [Fact]
    public void DetailTabs_AddMappingAndRecovery_AndPipelineActionsOfferPreflight()
    {
        var detail = Read("detail-tabs.js");
        var views = Read("views.js");
        Assert.Contains("mapping: 'mapping', recovery: 'recovery'", views);
        Assert.Contains("data-action=\"preflight\"", views);
        Assert.Contains("tr('preflight')", views);
        Assert.Contains("key === 'preflight' ? null", views);
        Assert.Contains("key !== 'preflight' ? flow('busy') : reason", views);

        var app = Read("app.js");
        Assert.Contains("if (id === 'preflight') return openPreflight(row);", app);
        Assert.Contains("primarySync(row)", app);
        Assert.Contains("preflightRunActions", app);
        Assert.Contains("w3Carry", app);
        Assert.Contains("open-w3-preflight", app);

        // W3-05 mapping asks for preflight/recovery through callbacks; the tab forwards it
        // to the single app.js preflight owner or to the recovery route.
        Assert.Contains("options.onJump", detail);
        Assert.Contains("options.onNavigate", detail);
        Assert.Contains("options.onSaved", detail);
        Assert.Contains("open-w3-preflight", detail);

        var operations = Read("operations.js");
        Assert.Contains("data-w3-diagnostics", operations);
        Assert.Contains("t('web.ui.diagnostics')", operations);
        Assert.Contains("task.runId", operations);
    }

    [Fact]
    public void LegacyBatchSummary_NoLongerTruncatesAtEight_AndNeverCountsVerifiedAsPending()
    {
        var detail = Read("detail-tabs.js");
        Assert.False(Regex.IsMatch(detail, @"\.slice\(\s*0\s*,\s*8\s*\)"), "The dead eight-batch truncation is still present.");
        Assert.False(Regex.IsMatch(detail, @"pending\.length\s*\+\s*batches\.length"), "Verified batches are still added to the pending notice.");
        // Fix01-06 adapts this old stage-only assertion to the single server evidence summary.
        // The two-argument call was the source of the overview 13 vs recovery 9 disagreement.
        Assert.Contains("batchSummary(batches, pending, row.recoverySummary)", detail);
        Assert.Contains("summary.pendingReviewCount", detail);
        Assert.DoesNotContain("summary.pendingTotal", detail);
        Assert.Contains("batchSummaryMarkup(row.name, summary, batches)", detail);
        Assert.Contains("web.recovery.legacy.verified", detail);
        Assert.Contains("web.recovery.legacy.pending", detail);
        Assert.Contains("web.recovery.summary.pendingVerifiedBadge", detail);
        Assert.Contains("web.recovery.summary.pendingVerifiedRowsBadge", detail);
        Assert.Contains("web.recovery.legacy.archived", detail);
        Assert.Contains("web.recovery.legacy.operations", detail);
        Assert.Contains("host.batch", detail);

        var views = Read("views.js");
        Assert.Contains("batchSummary(row.openBatches, row.pending, row.recoverySummary)", views);
        Assert.Contains("summary.verifiedCount", views);
        // Fix01-06: the verified badge now carries rows and is derived from recoverySummary, so
        // the old stage-only web.ui.verifiedBatches literal was replaced (not removed coverage).
        Assert.Contains("web.recovery.summary.pendingVerifiedRowsBadge", views);
        Assert.Contains("web.recovery.summary.archivedBadge", views);
        Assert.Contains("web.recovery.summary.operationsBadge", views);
        Assert.DoesNotContain("summary.pendingTotal", views);
        Assert.DoesNotContain("web.host.pending", views);

        var model = Read("model.js");
        Assert.Contains("export function batchSummary", model);
        Assert.Contains("String(batch?.stage ?? '').toLowerCase() === 'verified'", model);
        Assert.Contains("unresolvedCount", model);
        Assert.Contains("verifiedRowsUnknownCount", model);
        Assert.Contains("verifiedRows: unknown === 0 ? known : null", model);
        Assert.Contains("'mapping', 'recovery'", model);
        Assert.Contains("if (recoverySummary && typeof recoverySummary === 'object')", model);
        Assert.Contains("pendingReviewCount", model);
        Assert.Contains("archivedCount", model);
        Assert.Contains("evidenceStateVersion", model);
    }

    [Fact]
    public void RecoveryPanel_IsReadOnlyUntilExplicitActions_AndOnlyAServerIssuedOneShotTokenEnablesExecute()
    {
        var js = Read("recovery.js");

        // No timer-based polling and no direct fetch calls: the ledger reads are GETs and
        // the only five POST literals are the explicit recheck/plan/approve/execute helpers plus
        // the server-verified local session bootstrap (W3 Fix01-05). The old count of three
        // predates the session/approve security fix; coverage of "no other POST" is preserved.
        Assert.False(js.Contains("setInterval(", StringComparison.Ordinal), "Recovery panel must not poll.");
        Assert.False(js.Contains("fetch(", StringComparison.Ordinal), "Recovery panel must use the shared api() helper.");
        Assert.Equal(5, Regex.Matches(js, @"method:\s*'POST'").Count);
        Assert.Equal(1, Regex.Matches(js, @"\bsetTimeout\(").Count);
        Assert.Contains("/recheck", js);
        Assert.Contains("/plan", js);
        Assert.Contains("/approve", js);
        Assert.Contains("/execute", js);
        Assert.Contains("/api/recovery/session", js);
        Assert.Contains("/api/recovery/batches", js);
        Assert.Contains("/api/recovery/audit", js);
        Assert.Contains("data-rp-approve", js);
        Assert.Contains("async function postApprove(", js);
        Assert.Contains("function notifyRecoveryRefresh(", js);
        Assert.Contains("source: 'recovery'", js);
        Assert.Contains("'X-LetheWake-Editor': '1'", js);
        Assert.Contains("'X-LetheWake-Session-Id'", js);

        // The execute gate is derived from the freshly returned plan and its one-shot token.
        Assert.Contains("function executableToken(plan)", js);
        Assert.Contains("plan.issuedApproval !== true", js);
        Assert.Contains("safe.allowed !== true", js);
        Assert.Contains("safe.executed === true", js);
        Assert.Contains("plan.executedAnySwitch === true", js);
        Assert.Contains("return token ? plan.token : null;", js);
        Assert.Contains("d.token = executableToken(data)", js);
        Assert.Contains("d.token !== token", js);
        Assert.Contains("function forgetApproval(d)", js);
        Assert.Contains("confirmAction({", js);
        Assert.Contains("data-rp-execute", js);
        Assert.Contains("data-rp-recheck", js);
        Assert.Contains("data-rp-plan", js);

        // Requests carry only expectations and the token; client code never posts an allow claim.
        var recheck = Regex.Match(js, @"async function postRecheck\([^)]*\) \{.*?\n\}", RegexOptions.Singleline).Value;
        Assert.Contains("body: JSON.stringify({ expectation })", recheck);
        Assert.DoesNotContain("allowed", recheck);
        // Fix01-05: a write recheck must carry the server-verified local session.
        Assert.Contains("withOperatorSession", recheck);
        Assert.Contains("editorHeaders(sessionId)", recheck);
        var plan = Regex.Match(js, @"async function postPlan\([^)]*\) \{.*?\n\}", RegexOptions.Singleline).Value;
        Assert.Contains("body: JSON.stringify(expectation)", plan);
        Assert.DoesNotContain("allowed", plan);
        // The read-only plan stays outside the session boundary and never issues a token by itself.
        Assert.DoesNotContain("editorHeaders", plan);
        Assert.DoesNotContain("sessionId", plan);
        var approve = Regex.Match(js, @"async function postApprove\([^)]*\) \{.*?\n\}", RegexOptions.Singleline).Value;
        Assert.Contains("body: JSON.stringify(expectation)", approve);
        Assert.DoesNotContain("allowed", approve);
        Assert.Contains("withOperatorSession", approve);
        var execute = Regex.Match(js, @"async function postExecute\([^)]*\) \{.*?\n\}", RegexOptions.Singleline).Value;
        Assert.Contains("body: JSON.stringify({ token, expectation })", execute);
        Assert.DoesNotContain("allowed", execute);
        Assert.Contains("editorHeaders(sessionId)", execute);
        Assert.Contains("sessionId", execute);

        // Every POST helper is reached through a confirmation and a user action, never a timer.
        Assert.False(Regex.IsMatch(js, @"setTimeout\([\s\S]{0,400}(?:postRecheck|postPlan|postApprove|postExecute)"), "A timer must not submit a POST.");
        Assert.False(Regex.IsMatch(js, @"onPanelClick[^}]*?postRecheck", RegexOptions.Singleline), "The row click handler must go through rowAction with confirmation.");

        // The long label stays complete and copyable; there is no eight-item slice in this module.
        Assert.Contains("data-rp-copy", js);
        Assert.Contains("aria-expanded", js);
        Assert.Contains("data-rp-label-toggle", js);
        Assert.Contains("overflow-wrap", Read("recovery.css"));
        Assert.False(Regex.IsMatch(js, @"\.slice\(\s*0\s*,\s*\d+\s*\)"), "The recovery ledger must use server paging, not a local cap.");
        Assert.Contains("encodeURIComponent(label)", js);
    }

    [Fact]
    public void RequestTokensProjectCapturesAndDoubleSubmitGuards_ArePresent()
    {
        var js = Read("recovery.js");
        Assert.Contains("++panel.generation", js);
        Assert.Contains("++panel.scopeGeneration", js);
        Assert.Contains("++panel.auditGeneration", js);
        Assert.Contains("++d.generation", js);
        Assert.Contains("++d.auditGeneration", js);
        Assert.Contains("panel.listController?.abort()", js);
        Assert.Contains("panel.scopeController?.abort()", js);
        Assert.Contains("panel.auditController?.abort()", js);
        Assert.Contains("d.generation !== token", js);
        Assert.Contains("d.auditGeneration !== token", js);
        Assert.Contains("panelCurrent(panel, token, projectAtStart", js);
        Assert.Contains("sameProjectName(projectAtStart, presentProject())", js);
        Assert.Contains("d.busy = 'recheck'", js);
        Assert.Contains("d.busy = 'plan'", js);
        Assert.Contains("d.busy = 'execute'", js);
        Assert.Contains("if (!batch || d.busy || !isDrawerCurrent(d)) return;", js);
        Assert.Contains("panel.busy = `${kind}:${label}`", js);
    }

    [Fact]
    public void W306Messages_ExistInBothCatalogs_AndEveryBrowserLiteralKeyIsRegistered()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        Assert.Equal(zh.Count, en.Count);
        Assert.Equal(zh.Keys.OrderBy(k => k, StringComparer.Ordinal), en.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("异常批次", zh["web.recovery.title"]);
        Assert.Equal("Recovery batches", en["web.recovery.title"]);
        Assert.Equal("已核验行数", zh["web.recovery.summary.verifiedRows"]);
        Assert.Equal("Verified rows", en["web.recovery.summary.verifiedRows"]);
        Assert.Equal("仅追加本地可信证据，不重发 PUT、不推进水位、不刷新下游。", zh["web.recovery.recheckNote"]);
        Assert.Contains("does not resend a PUT", en["web.recovery.recheckNote"]);

        var dynamicKeys = new[]
        {
            "web.recovery.summary.verified", "web.recovery.summary.verifiedRows", "web.recovery.summary.pending",
            "web.recovery.summary.unknown", "web.recovery.summary.conflict", "web.recovery.summary.failed",
            "web.recovery.status.all", "web.recovery.status.verified", "web.recovery.status.pending",
            "web.recovery.status.unknown", "web.recovery.status.conflict", "web.recovery.status.failed",
            "web.recovery.stage.Verified", "web.recovery.outcome.Verified", "web.recovery.outcome.VisibleCountsMissing",
            "web.recovery.evidence.stage.Verified", "web.recovery.evidence.source.LoadStateQuery",
            "web.recovery.audit.outcome.applied", "web.recovery.audit.outcome.denied", "web.recovery.audit.outcome.duplicate",
            "web.recovery.prohibition.Resend", "web.recovery.prohibition.ForceSuccess",
            "web.recovery.prereq.trusted_binding", "web.recovery.prereq.no_conflicting_prohibitions",
            "web.recovery.stop.old_writers_not_isolated", "web.recovery.stop.target_identity_unproven",
            "web.recovery.reason.recovery_token_expired", "web.recovery.reason.recheck_evidence_appended",
            "web.recovery.reason.readonly_target_query_failed_no_evidence_appended",
            "web.recovery.reason.controlled_recovery_blocked",
        };
        foreach (var key in dynamicKeys)
        {
            Assert.True(zh.ContainsKey(key) && en.ContainsKey(key), $"Missing bilingual W306 key '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(zh[key]));
            Assert.False(string.IsNullOrWhiteSpace(en[key]));
        }

        var missing = new List<string>();
        foreach (var file in new[] { "recovery.js", "detail-tabs.js", "views.js", "app.js", "operations.js" })
        {
            var source = Read(file);
            foreach (Match match in Regex.Matches(source, @"\b(?:rt|kv)\(\s*'([^']+)'"))
            {
                var key = match.Groups[1].Value;
                if (key.EndsWith(".", StringComparison.Ordinal)) continue; // rt('summary.' + key) is checked above.
                var full = key.StartsWith("web.", StringComparison.Ordinal) ? key : "web.recovery." + key;
                if (!zh.ContainsKey(full)) missing.Add($"{file}:{full}");
            }

            foreach (Match match in Regex.Matches(source, @"\bt\(\s*'(web\.[^']+)'"))
            {
                var key = match.Groups[1].Value;
                // t('web.recovery.' + key) / t('web.ui.' + key) are dynamic prefixes, not literal keys;
                // the concrete members are checked via the dynamic list above.
                if (key.EndsWith(".", StringComparison.Ordinal)) continue;
                if (!zh.ContainsKey(key)) missing.Add($"{file}:{key}");
            }

            if (file is "views.js" or "app.js")
            {
                foreach (Match match in Regex.Matches(source, @"\btr\(\s*'([^']+)'"))
                {
                    var prefix = match.Groups[1].Value;
                    if (prefix.EndsWith(".", StringComparison.Ordinal)) continue; // tr('web.ui.' + key) is dynamic.
                    var key = "web.ui." + prefix;
                    if (!zh.ContainsKey(key)) missing.Add($"{file}:{key}");
                }
            }
        }

        Assert.True(missing.Count == 0, "Browser literals without a W306/registered message key: " + string.Join(", ", missing));
    }

    [Fact]
    public void RecoveryPanel_KeyClasses_AreOwnedByTheNewStyleSheetAndUseNoExternalResources()
    {
        var css = Read("recovery.css");
        Assert.Contains(".rp-summary", css);
        Assert.Contains(".rp-label-text", css);
        Assert.Contains(".rp-evidence.is-first-error", css);
        Assert.Contains(".rp-plan", css);
        Assert.Contains(".rp-approval", css);
        Assert.Contains(".rp-audit-item", css);
        Assert.Contains(".rp-legacy-summary", css);
        Assert.DoesNotContain("@import", css);
        Assert.DoesNotContain("url(http", css);
        Assert.DoesNotContain("http://", css);
        Assert.DoesNotContain("https://", css);
    }

    private static string FindWebRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            {
                return Path.Combine(dir.FullName, "src", "LetheWake.Host.Web", "wwwroot");
            }
        }
        throw new InvalidOperationException("Could not locate LetheWake.slnx from the test output directory.");
    }
}
