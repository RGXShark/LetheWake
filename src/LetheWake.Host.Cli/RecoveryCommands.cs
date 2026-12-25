using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Core.Localization;
using LetheWake.Core.Recovery;

namespace LetheWake.Host.Cli;

internal static partial class Program
{
    private static readonly JsonSerializerOptions s_recoveryCliJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    static partial void TryDispatchW3Recovery(CliCommandContext ctx, ref Task<int>? task)
    {
        if (string.Equals(ctx.Command, "recovery", StringComparison.OrdinalIgnoreCase))
        {
            task = RunRecoveryAsync(ctx);
        }
    }

    private static async Task<int> RunRecoveryAsync(CliCommandContext ctx)
    {
        var lang = ctx.Language;
        if (ctx.Args.Length < 2)
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.usage"));
            Console.Error.WriteLine(Messages.Get(lang, "snapshot.usage"));
            return 2;
        }

        var sub = ctx.Args[1].Trim().ToLowerInvariant();
        if (sub == "dg-probe")
        {
            if (ctx.Targets.Count != 1 || string.IsNullOrWhiteSpace(ctx.TableFilter)) return 2;
            try
            {
                var facts = await ctx.Engine.ProbeOracleAsync(ctx.Config,ctx.Targets.Single(),ctx.CancellationToken);
                var time = facts.TimeBoundary;
                var readable = time.DatabaseRole == LetheWake.Contracts.SourceDatabaseRole.PhysicalStandby &&
                    time.IsReadOnly == true && !time.PermissionDenied;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    observedAtUtc = DateTimeOffset.UtcNow, time.DatabaseRole, time.IsReadOnly,
                    time.ReplicationLagSeconds, time.VisibilityLagSeconds, time.PermissionDenied,
                    boundaryProved = time.SafeVisibleCommitBoundaryUtc.HasValue,
                    facts.Mlog.HasSequenceColumn, facts.Mlog.DedicatedMlog, facts.Mlog.SourceLogCleanupAllowed,
                    standbyObserved = readable, acceptance = "not_evaluated"
                }, s_recoveryCliJson));
                return readable ? 0 : 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(Messages.Get(lang, "web.audit.failed"));
                return 1;
            }
        }
        if (sub is "compare" or "differences")
        {
            if (ctx.Targets.Count != 1 || string.IsNullOrWhiteSpace(ctx.TableFilter) ||
                !TryRecoveryInt(ctx.Args, "--page", 1, out var page) || page < 1) return 2;
            try
            {
                var table = ctx.Targets.Single();
                if (sub == "compare")
                    await ctx.Engine.Audit.RunAsync(ctx.Config, table, ctx.CancellationToken);
                Console.WriteLine(JsonSerializer.Serialize(LetheWake.Core.Reconciliation.FullAudit.Page(ctx.Config, table, page),
                    s_recoveryCliJson));
                return 0;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Console.Error.WriteLine(Messages.Get(lang, "web.audit.failed"));
                return 1;
            }
        }
        if (sub == "snapshot")
        {
            var action = ctx.Args.ElementAtOrDefault(2);
            if (ctx.Targets.Count != 1 || string.IsNullOrWhiteSpace(ctx.TableFilter) ||
                action is not ("status" or "rebuild" or "refresh" or "publish" or "rollback") ||
                action != "status" && !HasFlag(ctx.Args, "--confirm"))
            {
                Console.Error.WriteLine(Messages.Get(lang, "snapshot.usage"));
                return 2;
            }
            try
            {
                var table = ctx.Targets.Single();
                var replica = ReplicaService.Resolve(ctx.Registry, ctx.Config, table);
                var report = await replica.RunAsync(ctx.Config, table, action,
                    GetOption(ctx.Args, "--generation"), GetOption(ctx.Args, "--expected"),
                    HasFlag(ctx.Args, "--allow-empty"), ctx.CancellationToken, HasFlag(ctx.Args, "--single-replica"));
                Console.WriteLine(JsonSerializer.Serialize(report, s_recoveryCliJson));
                return 0;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                var code = e is InvalidOperationException && e.Message.StartsWith("snapshot_", StringComparison.Ordinal)
                    && e.Message.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? e.Message : "snapshot_failed";
                var detail = e is System.Data.Common.DbException db
                    ? $"{e.GetType().Name}/{db.ErrorCode}/{db.SqlState}" : e.GetType().Name;
                Console.Error.WriteLine(Messages.Format(lang, "snapshot.error", code + " · " + detail));
                return 1;
            }
        }
        try
        {
            var service = new RecoveryReviewService(ctx.StateStore, ctx.Registry);
            var operatorId = RecoveryOperator(ctx.Args);
            var expectation = RecoveryExpectation(ctx.Args);
            var json = HasFlag(ctx.Args, "--json");
            switch (sub)
            {
                case "list":
                {
                    if (!TryRecoveryInt(ctx.Args, "--page", 1, out var page) ||
                        !TryRecoveryInt(ctx.Args, "--page-size", 20, out var pageSize))
                    {
                        Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.usage"));
                        return 2;
                    }

                    var result = await service.ListAsync(ctx.Config, ctx.Initial.Version, new RecoveryReviewQuery
                    {
                        Table = GetOption(ctx.Args, "--table") ?? ctx.TableFilter,
                        PipelineId = GetOption(ctx.Args, "--pipeline-id"),
                        Status = GetOption(ctx.Args, "--status"),
                        Page = page,
                        PageSize = pageSize,
                        Q = GetOption(ctx.Args, "--q")
                    }, true, operatorId, ctx.CancellationToken).ConfigureAwait(false);
                    if (json)
                    {
                        WriteRecoveryJson(ctx, result);
                    }
                    else
                    {
                        PrintRecoveryList(lang, result);
                    }

                    return 0;
                }
                case "detail":
                {
                    var label = RecoveryLabel(ctx.Args);
                    if (label is null)
                    {
                        Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.label_required"));
                        return 2;
                    }

                    var batch = await service.GetAsync(ctx.Config, ctx.Initial.Version, label, true, operatorId,
                        ctx.CancellationToken).ConfigureAwait(false);
                    if (batch is null)
                    {
                        Console.Error.WriteLine(Messages.Format(lang, "w3.recovery.error.code", "recovery_batch_not_found"));
                        return 2;
                    }

                    if (json)
                    {
                        WriteRecoveryJson(ctx, batch);
                    }
                    else
                    {
                        PrintRecoveryDetail(lang, batch);
                    }

                    return 0;
                }
                case "recheck":
                {
                    var label = RecoveryLabel(ctx.Args);
                    if (label is null)
                    {
                        Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.label_required"));
                        return 2;
                    }

                    var result = await service.RecheckAsync(ctx.Config, ctx.Initial.Version, label, expectation, true,
                        operatorId, null, ctx.CancellationToken).ConfigureAwait(false);
                    if (json)
                    {
                        WriteRecoveryJson(ctx, result);
                    }
                    else if (result.RecheckSucceeded)
                    {
                        Console.WriteLine(Messages.Format(lang, "w3.recovery.recheck.done", label, result.LocalEffect,
                            result.EvidenceAppended, result.DuplicateSuppressed, result.EvidenceVersion,
                            result.AuditId ?? "-"));
                    }
                    else
                    {
                        Console.Error.WriteLine(Messages.Format(lang, "w3.recovery.recheck.failed", result.ReasonCode,
                            result.EvidenceVersion ?? "-", result.AuditId ?? "-"));
                    }

                    return result.RecheckSucceeded ? 0 : 1;
                }
                case "preview":
                {
                    var label = RecoveryLabel(ctx.Args);
                    if (label is null)
                    {
                        Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.label_required"));
                        return 2;
                    }

                    var approvals = new RecoveryApprovalStore();
                    var result = await service.PlanAsync(ctx.Config, ctx.Initial.Version, label, expectation,
                        approvals, true, operatorId, ctx.CancellationToken).ConfigureAwait(false);
                    if (json)
                    {
                        WriteRecoveryJson(ctx, result);
                    }
                    else
                    {
                        Console.WriteLine(Messages.Format(lang, "w3.recovery.preview.title", label,
                            result.IssuedApproval, result.ApprovalBlockedReason ?? "-", result.EvidenceVersion));
                        Console.WriteLine(Messages.Format(lang, "w3.recovery.preview.safe_action",
                            result.SafeAction.Action, result.SafeAction.Allowed, result.SafeAction.ReasonCode,
                            string.Join(",", result.SafeAction.MissingPrerequisites)));
                        Console.WriteLine(Messages.Format(lang, "w3.recovery.preview.replacement",
                            result.ReplacementPreview.PreviewReady, string.Join(",", result.ReplacementPreview.StopReasons),
                            result.ReplacementPreview.ExecutedAnySwitch));
                        if (result.IssuedApproval)
                        {
                            Console.WriteLine(Messages.Format(lang, "w3.recovery.preview.token", result.Token,
                                result.ExpiresAtUtc?.ToString("O") ?? "-", result.OperatorId ?? "-"));
                        }
                        else
                        {
                            Console.WriteLine(Messages.Format(lang, "w3.recovery.preview.no_token",
                                result.ApprovalBlockedReason ?? result.SafeAction.ReasonCode));
                        }

                        Console.WriteLine(Messages.Format(lang, "w3.recovery.preview.blocked",
                            string.Join(",", result.Prohibitions)));
                    }

                    return 0;
                }
                case "audit":
                {
                    if (ctx.StateStore is not LetheWake.Contracts.IRecoveryAuditStore audit)
                    {
                        Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.store_unavailable"));
                        return 1;
                    }

                    if (!TryRecoveryInt(ctx.Args, "--limit", 100, out var limit))
                    {
                        Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.usage"));
                        return 2;
                    }

                    var items = await audit.ListRecoveryAuditAsync(ctx.Config.ProjectName,
                        GetOption(ctx.Args, "--pipeline-id"), GetOption(ctx.Args, "--label"),
                        Math.Clamp(limit, 1, 500), ctx.CancellationToken).ConfigureAwait(false);
                    if (json)
                    {
                        WriteRecoveryJson(ctx, new
                        {
                            projectName = ctx.Config.ProjectName,
                            count = items.Count,
                            items
                        });
                    }
                    else
                    {
                        Console.WriteLine(Messages.Format(lang, "w3.recovery.audit.title", ctx.Config.ProjectName,
                            items.Count));
                        if (items.Count == 0)
                        {
                            Console.WriteLine(Messages.Get(lang, "w3.recovery.audit.empty"));
                        }
                        foreach (var item in items)
                        {
                            Console.WriteLine(Messages.Format(lang, "w3.recovery.audit.item",
                                item.AuditId, item.OccurredAtUtc.ToString("O"), item.Action, item.Outcome,
                                item.Label ?? "-", item.OperatorId ?? "-", item.ReasonCode ?? "-"));
                        }
                    }

                    return 0;
                }
                default:
                    Console.Error.WriteLine(Messages.Format(lang, "w3.recovery.cli.unknown_subcommand", sub));
                    Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.usage"));
                    return 2;
            }
        }
        catch (RecoveryReviewException ex)
        {
            Console.Error.WriteLine(Messages.Format(lang, "w3.recovery.error.code", ex.Code));
            return ex.StatusCode is 400 or 404 ? 2 : 1;
        }
        catch (FormatException)
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.recovery.cli.usage"));
            return 2;
        }
    }

    private static string? RecoveryLabel(string[] args)
    {
        var label = GetOption(args, "--label");
        if (!string.IsNullOrWhiteSpace(label))
        {
            return label;
        }

        return args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal) ? args[2] : null;
    }

    private static string? RecoveryOperator(string[] args)
    {
        var raw = GetOption(args, "--operator");
        if (raw is null)
        {
            return "local-cli";
        }

        var trimmed = raw.Trim();
        return RecoveryReviewService.IsReliableOperator(trimmed) ? trimmed : null;
    }

    private static RecoveryReviewExpectation RecoveryExpectation(string[] args) => new()
    {
        ProjectName = GetOption(args, "--project") ?? GetOption(args, "--project-name"),
        PipelineId = GetOption(args, "--pipeline-id"),
        MappingHash = GetOption(args, "--mapping-hash"),
        TargetKey = GetOption(args, "--target-key"),
        ConfigVersion = GetOption(args, "--expected-config-version") ?? GetOption(args, "--config-version"),
        EvidenceVersion = GetOption(args, "--expected-evidence-version") ?? GetOption(args, "--evidence-version")
    };

    private static bool TryRecoveryInt(string[] args, string name, int fallback, out int value)
    {
        var raw = GetOption(args, name);
        if (raw is null)
        {
            value = fallback;
            return true;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static void WriteRecoveryJson(CliCommandContext ctx, object value) =>
        Console.WriteLine(JsonSerializer.Serialize(value, s_recoveryCliJson));

    private static string RecoveryOutcomeText(AppLanguage lang, RecoveryReviewBatch batch)
    {
        var key = "w3.recovery.status." + batch.Status;
        return Messages.Get(lang, key);
    }

    private static void PrintRecoveryList(AppLanguage lang, RecoveryReviewPage page)
    {
        Console.WriteLine(Messages.Format(lang, "w3.recovery.list.title", page.ProjectName, page.ConfigVersion));
        Console.WriteLine(Messages.Format(lang, "w3.recovery.list.counts", page.TotalBatches, page.VerifiedCount,
            page.PendingCount, page.UnknownCount, page.ConflictCount, page.FailedCount, page.VerifiedRows,
            page.ExpectedRows));
        if (page.Items.Count == 0)
        {
            Console.WriteLine(Messages.Get(lang, "w3.recovery.list.empty"));
        }

        foreach (var item in page.Items)
        {
            Console.WriteLine(Messages.Format(lang, "w3.recovery.list.item", item.Label, item.TableName,
                RecoveryOutcomeText(lang, item), item.ConfirmedRows, item.ExpectedRows));
        }

        Console.WriteLine(Messages.Format(lang, "w3.recovery.list.page", page.Page, page.TotalPages,
            page.PageSize, page.Total));
    }

    private static void PrintRecoveryDetail(AppLanguage lang, RecoveryReviewBatch batch)
    {
        Console.WriteLine(Messages.Format(lang, "w3.recovery.detail.title", batch.Label, batch.TableName,
            RecoveryOutcomeText(lang, batch), batch.LocalStage));
        Console.WriteLine(Messages.Format(lang, "w3.recovery.detail.anchor", batch.Anchor.Identity.PipelineId,
            batch.Anchor.Identity.MappingHash, batch.Anchor.Identity.TargetKey, batch.Anchor.Digest,
            batch.Anchor.Range.ExpectedRows));
        Console.WriteLine(Messages.Format(lang, "w3.recovery.detail.decision", batch.Decision.NextAction,
            batch.ReasonCode, batch.EvidenceVersion, batch.EvidenceStateVersion));
        Console.WriteLine(Messages.Format(lang, "w3.recovery.detail.timeline", batch.Timeline.Count,
            batch.FirstErrorRef ?? "-", batch.HasConflict));
        Console.WriteLine(Messages.Format(lang, "w3.recovery.detail.availability", batch.Availability.CanRecheck,
            batch.Availability.CanPreviewReplacement, batch.Availability.CanExecuteSafeAction,
            batch.AllowedSafeActions.Count == 0
                ? Messages.Get(lang, "w3.recovery.detail.none")
                : string.Join(",", batch.AllowedSafeActions)));
        foreach (var entry in batch.Timeline)
        {
            Console.WriteLine(Messages.Format(lang, "w3.recovery.detail.action_line", entry.Index,
                entry.Stage, entry.RemoteState ?? "-", entry.Rows?.LoadedRows?.ToString(CultureInfo.InvariantCulture) ?? "-",
                entry.TransactionId ?? "-", entry.FirstErrorRef ?? "-"));
        }
    }
}
