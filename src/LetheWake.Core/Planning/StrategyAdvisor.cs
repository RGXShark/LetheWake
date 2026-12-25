using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Planning;

/// <summary>
/// Read-only source and strategy advice for the unified preflight report. The advisor never
/// changes a table configuration, chooses a replacement watermark, creates a watermark, probes a
/// database, or performs an I/O operation. It reuses the W1 numeric mapping resolver and the
/// Fix03 source capability facts instead of inventing a second numeric or MLOG policy.
/// </summary>
public static class StrategyAdvisor
{
    public const string NumericMappingUnresolvedCode = "source_numeric_mapping_unresolved";
    public const string SourceCapabilityUnobservedCode = "source_capability_unobserved";
    public const string MlogSequenceColumnMissingCode = "mlog_sequence_column_missing";
    public const string MlogSharedNotDedicatedCode = "mlog_shared_not_dedicated";
    public const string MlogCoverageUnobservableCode = "mlog_coverage_unobservable";
    public const string MlogUnclosedSequenceGapsCode = "mlog_unclosed_sequence_gaps";
    public const string SourcePermissionDeniedCode = "source_permission_denied";
    public const string SourceReadOnlyCode = "source_read_only";
    public const string ReplicationLagUnverifiedCode = "replication_lag_unverified";
    public const string SourceTimeInFutureCode = "source_time_in_future";
    public const string SourceRoleUnknownCode = "source_role_unknown";
    public const string SourceBoundaryUnavailableCode = "source_boundary_unavailable";
    public const string MySqlCapabilityFactsUnavailableCode = "mysql_capability_facts_unavailable";
    public const string UpdateTimeColumnMissingCode = "update_time_column_missing";
    public const string UpdateTimeColumnNotFoundCode = "update_time_column_not_found";
    public const string MultipleTimeColumnsDetectedCode = "multiple_time_columns_detected";
    public const string SourceTimeColumnSemanticsUnknownCode = "source_time_column_semantics_unknown";
    public const string SourcePrimaryKeyMissingCode = "source_primary_key_missing";
    public const string StrategyDeleteCaptureUnsupportedCode = "strategy_delete_capture_unsupported";

    private const string NumericMappingEvidence = "numeric_mapping_decision_resolver";
    private const string OracleCapabilityEvidence = "oracle_capability_probe";
    private const string MySqlCapabilityEvidence = "mysql_capability_probe";
    private const string StrategyEvidence = "source_schema_and_strategy_config";
    private const string PrimaryKeyEvidence = "source_schema_primary_key";
    private const string DeleteStrategyEvidence = "source_strategy_config";

    /// <summary>
    /// Evaluates all independent source, mapping and strategy findings for one operation. The
    /// returned list contains findings only (never a "ready" boolean and never a satisfied item
    /// fabricated from absent evidence). Read-only inspection and recovery verification never
    /// receive a blocking item, but still expose every observed finding for the report.
    /// </summary>
    public static IReadOnlyList<PreflightCheckItem> Evaluate(
        TableSyncConfig table,
        TableSchema? schema,
        SourceCapabilityFacts? capabilityFacts,
        PreflightOperation operation,
        IMappingDecisionResolver? mappingResolver = null,
        bool requiresDeletes = false)
    {
        ArgumentNullException.ThrowIfNull(table);

        var checks = new List<PreflightCheckItem>();
        IReadOnlyList<ColumnSchema> projection = [];
        if (schema is not null && schema.Columns is { Count: > 0 })
        {
            projection = SchemaFingerprint.Project(schema, table);
        }

        EvaluateNumericMappings(table, schema, projection, operation, mappingResolver, checks);
        EvaluateUpdateTimeColumn(table, schema, projection, operation, checks);
        EvaluateOracleMlog(table, capabilityFacts, operation, checks);
        if (table.IncrementalStrategy == IncrementalStrategy.OracleMlog &&
            capabilityFacts is { Mlog.HasSequenceColumn: false } && !IsUnobserved(capabilityFacts) &&
            !IsMySqlMarker(capabilityFacts) && !HasPermissionDenied(capabilityFacts))
        {
            var timeColumns = projection.Where(IsTemporalColumn).Select(c => c.Name).ToArray();
            var hasKey = table.PrimaryKeys.Count > 0 || projection.Any(c => c.IsPrimaryKey);
            var next = !hasKey ? "snapshot_verify_key"
                : requiresDeletes || timeColumns.Length == 0 ? "snapshot_reconcile_deletes"
                : "snapshot_review_time_columns";
            checks.Add(new PreflightCheckItem
            {
                Code = "snapshot_alternative",
                Category = "strategy",
                Status = PreflightCheckStatus.NotChecked,
                BlocksOperation = false,
                EvidenceSource = StrategyEvidence,
                AffectedColumns = timeColumns,
                NextStepCode = next
            });
        }
        EvaluateTimeBoundary(table, capabilityFacts, operation, checks);
        EvaluatePrimaryKey(table, schema, operation, requiresDeletes, checks);
        EvaluateDeleteCapture(table, capabilityFacts, operation, requiresDeletes, checks);

        return checks.Count == 0 ? [] : checks.ToArray();
    }

    private static void EvaluateNumericMappings(
        TableSyncConfig table,
        TableSchema? schema,
        IReadOnlyList<ColumnSchema> projection,
        PreflightOperation operation,
        IMappingDecisionResolver? mappingResolver,
        List<PreflightCheckItem> checks)
    {
        if (schema is null || projection.Count == 0)
        {
            return;
        }

        var hasOverrides = table.MappingOverrides is { Count: > 0 };
        var checkedColumns = new List<ColumnSchema>();
        foreach (var column in projection)
        {
            // Every numeric column is governed by the mapping policy. A non-numeric column that
            // carries an explicit override is governed too: an unconfirmed / invalid override
            // must not disappear merely because its source type is not numeric.
            if (IsNumericColumn(column) || HasOverride(table, column.Name))
            {
                checkedColumns.Add(column);
            }
        }

        if (checkedColumns.Count == 0 && !hasOverrides)
        {
            return;
        }

        var projectedSchema = new TableSchema(
            schema.SchemaName, schema.TableName, projection, schema.Fingerprint);
        MappingResolutionReport? report;
        try
        {
            report = MappingExecutionPolicy.ResolveForTable(
                schema, table, mappingResolver ?? NumericMappingDecisionResolver.Default, CancellationToken.None);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // A resolver that cannot provide a validated report has not confirmed any column.
            // Keep the affected columns visible instead of dropping them or guessing a type.
            report = null;
        }

        var unresolved = new List<string>();
        foreach (var column in checkedColumns)
        {
            if (!HasDecidedMapping(column, report, projectedSchema))
            {
                unresolved.Add(column.Name);
            }
        }

        if (report is null && hasOverrides)
        {
            // An unknown override column is thrown by the resolver as mapping_unknown_override_column.
            // Surface its name as affected evidence instead of silently discarding the bad entry.
            foreach (var item in table.MappingOverrides)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.SourceColumn) ||
                    projection.Any(column => string.Equals(column.Name, item.SourceColumn, StringComparison.Ordinal)) ||
                    unresolved.Contains(item.SourceColumn, StringComparer.Ordinal))
                {
                    continue;
                }

                unresolved.Add(item.SourceColumn);
            }
        }

        if (unresolved.Count == 0)
        {
            return;
        }

        var blocks = operation is PreflightOperation.SyncFull
            or PreflightOperation.SyncIncremental
            or PreflightOperation.ScheduledSync
            or PreflightOperation.CreateTarget
            or PreflightOperation.RebuildPartition
            or PreflightOperation.InspectAutoHeal;
        AddOnce(checks, new PreflightCheckItem
        {
            Code = NumericMappingUnresolvedCode,
            Category = "mapping",
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = MayBlock(operation, blocks),
            EvidenceSource = NumericMappingEvidence,
            AffectedColumns = unresolved.ToArray(),
            NextStepCode = "confirm_explicit_column_mapping",
            Detail = "Numeric source columns have no complete validated mapping decision. No lossless " +
                     "target type is assumed and no BIGINT, DOUBLE, or DECIMAL fallback is fabricated. " +
                     "Affected columns: " + string.Join(", ", unresolved) + "."
        });
    }

    private static bool HasOverride(TableSyncConfig table, string columnName)
    {
        if (table.MappingOverrides is not { Count: > 0 } overrides)
        {
            return false;
        }

        foreach (var item in overrides)
        {
            if (item is not null &&
                string.Equals(item.SourceColumn, columnName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDecidedMapping(
        ColumnSchema column,
        MappingResolutionReport? report,
        TableSchema projectedSchema)
    {
        if (report?.Columns is null)
        {
            return false;
        }

        MappingResolution? match = null;
        foreach (var resolution in report.Columns)
        {
            if (resolution?.Column is null ||
                !string.Equals(resolution.Column.Name, column.Name, StringComparison.Ordinal))
            {
                continue;
            }

            if (match is not null)
            {
                // Duplicate resolutions are ambiguous and never count as a confirmation.
                return false;
            }

            match = resolution;
        }

        if (match is null)
        {
            return false;
        }

        var oneColumnSchema = new TableSchema(
            projectedSchema.SchemaName, projectedSchema.TableName, [column], projectedSchema.Fingerprint);
        var oneColumnReport = new MappingResolutionReport
        {
            Columns = [match],
            SchemaFingerprint = report.SchemaFingerprint,
            FormatVersion = report.FormatVersion
        };

        // Reuse the shared DDL gate for the exact record equality, native metadata, status and
        // confirmed/lossy validation. A NeedsConfirmation candidate, a Blank blocker, an unconfirmed
        // override, or a target type with missing confirmation reason is not a confirmed decision.
        return MappingResolutionRules.IsDdlReady(oneColumnSchema, oneColumnReport);
    }

    private static void EvaluateUpdateTimeColumn(
        TableSyncConfig table,
        TableSchema? schema,
        IReadOnlyList<ColumnSchema> projection,
        PreflightOperation operation,
        List<PreflightCheckItem> checks)
    {
        if (table.IncrementalStrategy != IncrementalStrategy.UpdateTime)
        {
            return;
        }

        var blocks = MayBlock(operation, BlocksIncremental(operation));
        var configuredName = table.UpdateTimeColumn?.Trim();
        if (string.IsNullOrWhiteSpace(configuredName))
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = UpdateTimeColumnMissingCode,
                Category = "strategy",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = blocks,
                EvidenceSource = StrategyEvidence,
                AffectedColumns = [],
                NextStepCode = "use_full_snapshot_or_configure_update_time_column",
                Detail = "IncrementalStrategy.UpdateTime requires an explicit UpdateTimeColumn. " +
                         "Incremental and scheduled watermark reads are unsafe. Use a full snapshot or " +
                         "configure an explicit time column; the strategy is not changed and no watermark is created."
            });
        }

        ColumnSchema? selected = null;
        if (configuredName is not null && schema is not null)
        {
            foreach (var column in projection)
            {
                if (string.Equals(column.Name, configuredName, StringComparison.OrdinalIgnoreCase))
                {
                    selected = column;
                    break;
                }
            }

            if (selected is null)
            {
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = UpdateTimeColumnNotFoundCode,
                    Category = "strategy",
                    Status = PreflightCheckStatus.Unsatisfied,
                    BlocksOperation = blocks,
                    EvidenceSource = StrategyEvidence,
                    AffectedColumns = [configuredName],
                    NextStepCode = "reselect_existing_update_time_column",
                    Detail = $"UpdateTimeColumn '{configuredName}' is not present in the source schema/projection. " +
                             "Incremental reads cannot resolve the timestamp ordinals. Select an existing " +
                             "date/time column explicitly; no automatic column switch or strategy change is made."
                });
            }
        }

        if (schema is null)
        {
            return;
        }

        var temporalNames = new List<string>();
        foreach (var column in projection)
        {
            if (IsTemporalColumn(column))
            {
                temporalNames.Add(column.Name);
            }
        }

        if (temporalNames.Count > 1)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = MultipleTimeColumnsDetectedCode,
                Category = "strategy",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = StrategyEvidence,
                AffectedColumns = temporalNames.ToArray(),
                NextStepCode = "confirm_explicit_time_column_semantics",
                Detail = "Multiple date/time columns are projected (" + string.Join(", ", temporalNames) +
                         "). The selected UpdateTimeColumn is '" + (configuredName ?? "<not configured>") +
                         "'. Metadata alone does not prove last-modified semantics; no column is switched automatically."
            });

            var semanticColumns = selected is not null ? new[] { selected.Name } : temporalNames.ToArray();
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceTimeColumnSemanticsUnknownCode,
                Category = "strategy",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = StrategyEvidence,
                AffectedColumns = semanticColumns,
                NextStepCode = "confirm_explicit_time_column_semantics",
                Detail = "UpdateTimeColumn semantics are unproven because multiple date/time candidates exist. " +
                         "Confirm the chosen column represents last-modified time before incremental sync; " +
                         "no automatic column switch or strategy change is made."
            });
        }
        else if (selected is not null && !IsTemporalColumn(selected))
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceTimeColumnSemanticsUnknownCode,
                Category = "strategy",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = StrategyEvidence,
                AffectedColumns = [selected.Name],
                NextStepCode = "confirm_explicit_time_column_semantics",
                Detail = $"The explicitly selected UpdateTimeColumn '{selected.Name}' has a non-temporal " +
                         "metadata type. Confirm its last-modified time semantics; no automatic column switch " +
                         "or strategy change is made."
            });
        }
    }

    private static void EvaluateOracleMlog(
        TableSyncConfig table,
        SourceCapabilityFacts? facts,
        PreflightOperation operation,
        List<PreflightCheckItem> checks)
    {
        if (table.IncrementalStrategy != IncrementalStrategy.OracleMlog)
        {
            return;
        }

        var blocks = MayBlock(operation, BlocksSyncWrite(operation));
        if (facts is null)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceCapabilityUnobservedCode,
                Category = "source",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "verify_source_capability",
                Detail = "No source capability facts were provided for Oracle MLOG. Sequence ordering, " +
                         "dedicated ownership, range coverage and permission are unverified. No safe start " +
                         "or boundary is inferred and the strategy is not changed."
            });
            return;
        }

        if (IsMySqlMarker(facts))
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = MySqlCapabilityFactsUnavailableCode,
                Category = "source",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = MySqlCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "verify_source_provider_supports_oracle_mlog",
                Detail = "The capability facts carry mysql_capability_facts_unavailable, which does not " +
                         "support Oracle SEQUENCE$$ ordering, dedicated MLOG ownership, or a Data Guard " +
                         "visibility boundary. The unknown marker is not treated as satisfied."
            });
            return;
        }

        if (IsUnobserved(facts))
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceCapabilityUnobservedCode,
                Category = "source",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "verify_source_capability",
                Detail = "The source capability facts are the conservative unobserved marker. MLOG " +
                         "ordering, ownership and coverage are unverified; absence is not taken as a " +
                         "confirmed negative observation or as safe evidence."
            });
            return;
        }

        var permissionDenied = HasPermissionDenied(facts);
        var sequenceMissing = !facts.Mlog.HasSequenceColumn ||
                              IsCode(facts.Mlog.BlockerCode, MlogSequenceColumnMissingCode);
        var shared = !facts.Mlog.DedicatedMlog ||
                     IsCode(facts.Mlog.BlockerCode, "mlog_shared_log") ||
                     IsCode(facts.Mlog.BlockerCode, "mlog_shared_log_forbidden");
        var coverageUnavailable = facts.Mlog.ObservedRangeUnavailable ||
                                  IsCode(facts.Mlog.BlockerCode, MlogCoverageUnobservableCode);
        var hasGaps = facts.Mlog.UnclosedSequenceGaps is { Count: > 0 } ||
                      IsCode(facts.Mlog.BlockerCode, MlogUnclosedSequenceGapsCode);

        if (permissionDenied)
        {
            AddPermissionCheck(facts.TimeBoundary.PermissionDenied, OracleCapabilityEvidence, blocks, checks);
        }

        if (sequenceMissing && !permissionDenied)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = MlogSequenceColumnMissingCode,
                Category = "source",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "use_full_snapshot_or_add_mlog_sequence",
                Detail = "The configured Oracle MLOG has no usable SEQUENCE$$ column (SEQUENCE=NO or " +
                         "the column is absent). Ordered incremental reads and automatic cleanup are unsafe. " +
                         "Do not fall back to MAX(SEQUENCE$$), MIN-1, or an invented watermark. Use a full " +
                         "snapshot or add an enabled sequence column."
            });
        }

        if (shared)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = MlogSharedNotDedicatedCode,
                Category = "source",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "use_dedicated_mlog_or_full_snapshot",
                Detail = "The configured Oracle MLOG is shared rather than dedicated. Automatic consumption " +
                         "or cleanup could steal another consumer's rows. Use a dedicated MLOG or a full " +
                         "snapshot; the strategy is not changed and no cleanup permission is inferred."
            });
        }

        if (coverageUnavailable)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = MlogCoverageUnobservableCode,
                Category = "source",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "recheck_mlog_coverage",
                Detail = "The MLOG sequence range could not be observed, so coverage and a safe ordering " +
                         "boundary are unproven. Recheck the read-only probe before an ordered MLOG sync; " +
                         "Fix03 coverage evidence is preserved and no boundary is guessed."
            });
        }

        if (hasGaps)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = MlogUnclosedSequenceGapsCode,
                Category = "source",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "resolve_mlog_sequence_gaps_or_use_full_snapshot",
                Detail = "Fix03 reports one or more still-open MLOG sequence gaps. A larger observed " +
                         "maximum never closes a gap. Resolve or recheck the gap before an ordered MLOG " +
                         "sync, or use the full-snapshot alternative; no sequence is skipped or fabricated."
            });
        }
    }

    private static void EvaluateTimeBoundary(
        TableSyncConfig table,
        SourceCapabilityFacts? facts,
        PreflightOperation operation,
        List<PreflightCheckItem> checks)
    {
        if (facts is not null && IsMySqlMarker(facts))
        {
            if (table.IncrementalStrategy == IncrementalStrategy.UpdateTime)
            {
                // MySQL's conservative marker is "not applicable" to the legacy update-time
                // path, exactly as in RecoveryEngineIntegration. Expose that fact as NotChecked
                // (which does not block legacy compatibility) and never as Satisfied.
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = MySqlCapabilityFactsUnavailableCode,
                    Category = "source",
                    Status = PreflightCheckStatus.NotChecked,
                    BlocksOperation = false,
                    EvidenceSource = MySqlCapabilityEvidence,
                    AffectedColumns = [],
                    NextStepCode = null,
                    Detail = "The source capability probe returned mysql_capability_facts_unavailable. " +
                             "MySQL has no Oracle SEQUENCE$$ MLOG or Data Guard visibility boundary, " +
                             "so this marker is not applicable to the legacy UpdateTime path rather than " +
                             "a failure. It is not claimed as Satisfied and does not block timestamp sync."
                });
            }

            // For OracleMlog, EvaluateOracleMlog already surfaced the marker as a blocking Unknown.
            return;
        }

        if (facts is null)
        {
            return;
        }

        var boundary = facts.TimeBoundary;
        var blocks = MayBlock(operation, TimeBoundaryBlocks(table, operation));
        if (table.IncrementalStrategy == IncrementalStrategy.UpdateTime &&
            boundary.DatabaseRole == SourceDatabaseRole.PhysicalStandby &&
            !string.IsNullOrWhiteSpace(table.UpdateTimeColumn) &&
            (boundary.IsReadOnly != true || boundary.SafeVisibleCommitBoundaryUtc is null ||
             !ValidLag(boundary.ReplicationLagSeconds) || !ValidLag(boundary.VisibilityLagSeconds)))
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceBoundaryUnavailableCode,
                Category = "source",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = BlocksSyncWrite(operation),
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [table.UpdateTimeColumn],
                NextStepCode = "standby_reconcile_snapshot"
            });
        }

        // A provider can prove a visible boundary independently of sampled lag.
        static bool ValidLag(double? value) => value is null || value >= 0 && double.IsFinite(value.Value);

        if (IsUnobserved(facts))
        {
            if (table.IncrementalStrategy == IncrementalStrategy.UpdateTime)
            {
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = SourceCapabilityUnobservedCode,
                    Category = "source",
                    Status = PreflightCheckStatus.Unknown,
                    BlocksOperation = blocks,
                    EvidenceSource = OracleCapabilityEvidence,
                    AffectedColumns = [],
                    NextStepCode = "verify_source_capability",
                    Detail = "The conservative source capability marker leaves role, visibility lag and " +
                             "safe time boundary unverified. No boundary is guessed and no watermark is created."
                });
            }

            return;
        }

        var permissionDenied = HasPermissionDenied(facts);
        if (permissionDenied)
        {
            AddPermissionCheck(boundary.PermissionDenied, OracleCapabilityEvidence, blocks, checks);
        }

        var futureTimestamp = boundary.FutureTimestampObserved ||
                              HasTimeCode(facts, SourceTimeInFutureCode);
        if (futureTimestamp)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceTimeInFutureCode,
                Category = "source",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "verify_source_clock",
                Detail = "The source time boundary reports a future timestamp. Advancing a time watermark " +
                         "from unverified future data is unsafe. Verify the source clock and visibility " +
                         "boundary; no fallback watermark is created."
            });
        }

        bool? readOnly = boundary.IsReadOnly;
        if (HasAnyCode(facts, SourceReadOnlyCode))
        {
            readOnly = true;
        }

        var boundaryUnavailable = HasTimeCode(facts, "source_boundary_unavailable") ||
                                  HasTimeCode(facts, "source_clock_unavailable");
        var lagUnverified = !boundaryUnavailable && IsReplicationLagUnverified(facts);

        if (boundary.DatabaseRole == SourceDatabaseRole.PhysicalStandby)
        {
            if (readOnly == true)
            {
                var purgeBlocks = MayBlock(operation,
                    table.IncrementalStrategy == IncrementalStrategy.OracleMlog &&
                    table.PurgeOracleMlogAfterSync && BlocksSyncWrite(operation));
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = SourceReadOnlyCode,
                    Category = "source",
                    Status = PreflightCheckStatus.Unsatisfied,
                    BlocksOperation = purgeBlocks,
                    EvidenceSource = OracleCapabilityEvidence,
                    AffectedColumns = [],
                    NextStepCode = "verify_source_role_and_preserve_mlog",
                    Detail = "The source is a read-only physical standby. Automatic MLOG purge/cleanup " +
                             "is not safe; Fix03 cleanup evidence is preserved. An ordered read with a " +
                             "proven boundary is not invented here, and read-only cleanup is refused."
                });
            }
            else if (readOnly is null)
            {
                var unverifiedReadOnlyBlocks = MayBlock(operation,
                    table.IncrementalStrategy == IncrementalStrategy.OracleMlog &&
                    BlocksSyncWrite(operation));
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = SourceReadOnlyCode,
                    Category = "source",
                    Status = PreflightCheckStatus.Unknown,
                    BlocksOperation = unverifiedReadOnlyBlocks,
                    EvidenceSource = OracleCapabilityEvidence,
                    AffectedColumns = [],
                    NextStepCode = "verify_source_role_and_preserve_mlog",
                    Detail = "The source role is a physical standby but read-only state is unverified. " +
                             "No MLOG cleanup or safe visibility boundary is assumed; preserve Fix03 " +
                             "evidence and verify the role/open mode on a fresh probe."
                });
            }

            if (lagUnverified)
            {
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = ReplicationLagUnverifiedCode,
                    Category = "source",
                    Status = PreflightCheckStatus.Unknown,
                    BlocksOperation = blocks,
                    EvidenceSource = OracleCapabilityEvidence,
                    AffectedColumns = [],
                    NextStepCode = "verify_replication_lag_and_visibility_boundary",
                    Detail = "The physical standby apply/visibility lag or safe visible commit boundary " +
                             "is unverified (including null values or a replication_lag_unverified blocker). " +
                             "Do not assume zero lag or client time; Fix03 evidence is preserved and the " +
                             "boundary remains unproven until a fresh probe."
                });
            }
        }
        else
        {
            if (readOnly == true)
            {
                var purgeBlocks = MayBlock(operation,
                    table.IncrementalStrategy == IncrementalStrategy.OracleMlog &&
                    table.PurgeOracleMlogAfterSync && BlocksSyncWrite(operation));
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = SourceReadOnlyCode,
                    Category = "source",
                    Status = PreflightCheckStatus.Unsatisfied,
                    BlocksOperation = purgeBlocks,
                    EvidenceSource = OracleCapabilityEvidence,
                    AffectedColumns = [],
                    NextStepCode = "verify_source_role_and_preserve_mlog",
                    Detail = "The source is read-only. Automatic MLOG purge/cleanup is not safe; Fix03 " +
                             "cleanup evidence is preserved and no safe visibility boundary is guessed."
                });
            }

            if (lagUnverified)
            {
                AddOnce(checks, new PreflightCheckItem
                {
                    Code = ReplicationLagUnverifiedCode,
                    Category = "source",
                    Status = PreflightCheckStatus.Unknown,
                    BlocksOperation = blocks,
                    EvidenceSource = OracleCapabilityEvidence,
                    AffectedColumns = [],
                    NextStepCode = "verify_replication_lag_and_visibility_boundary",
                    Detail = "Replication/visibility lag or the safe visible commit boundary is " +
                             "unverified. No zero lag or client wall-clock boundary is assumed; preserve " +
                             "Fix03 evidence and recheck before advancing a watermark."
                });
            }
        }

        var roleUnknown = boundary.DatabaseRole == SourceDatabaseRole.Unknown;
        if (roleUnknown)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceRoleUnknownCode,
                Category = "source",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "verify_source_role",
                Detail = "The source database role is explicitly unknown, so the physical/standby and " +
                         "visibility boundary is unproven. Verify v$database/role on a fresh probe; " +
                         "no safe boundary or cleanup permission is guessed."
            });
        }

        if (boundaryUnavailable)
        {
            AddOnce(checks, new PreflightCheckItem
            {
                Code = SourceBoundaryUnavailableCode,
                Category = "source",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = blocks,
                EvidenceSource = OracleCapabilityEvidence,
                AffectedColumns = [],
                NextStepCode = "verify_source_boundary",
                Detail = "The safe visible commit boundary or source clock is unavailable. No client " +
                         "clock, zero lag, or guessed boundary replaces it; preserve Fix03 evidence and " +
                         "re-probe before a time-sensitive write."
            });
        }
    }

    private static void AddPermissionCheck(
        bool flagObserved,
        string evidenceSource,
        bool blocks,
        List<PreflightCheckItem> checks)
    {
        AddOnce(checks, new PreflightCheckItem
        {
            Code = SourcePermissionDeniedCode,
            Category = "source",
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = blocks,
            EvidenceSource = evidenceSource,
            AffectedColumns = [],
            NextStepCode = "verify_source_permissions",
            Detail = "Source metadata/Data Guard visibility was denied or carries permission_denied. " +
                     (flagObserved
                         ? "The PermissionDenied flag is set; "
                         : "The PermissionDenied flag is false but the blocker still reports denial; ") +
                     "visibility or a successful lookup is not proof of a safe boundary or extra permission. " +
                     "Verify the source privileges, or use a safe alternative that does not guess the boundary."
        });
    }

    private static void EvaluatePrimaryKey(
        TableSyncConfig table,
        TableSchema? schema,
        PreflightOperation operation,
        bool requiresDeletes,
        List<PreflightCheckItem> checks)
    {
        var configured = table.PrimaryKeys.Any(key => !string.IsNullOrWhiteSpace(key));
        var schemaDeclared = schema?.Columns?.Any(column => column.IsPrimaryKey) == true;
        if (configured || schemaDeclared)
        {
            return;
        }

        var blocks = operation is PreflightOperation.SyncFull
            or PreflightOperation.SyncIncremental
            or PreflightOperation.ScheduledSync
            or PreflightOperation.CreateTarget
            or PreflightOperation.RebuildPartition
            or PreflightOperation.InspectAutoHeal
            || requiresDeletes;
        AddOnce(checks, new PreflightCheckItem
        {
            Code = SourcePrimaryKeyMissingCode,
            Category = "source",
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = MayBlock(operation, blocks),
            EvidenceSource = PrimaryKeyEvidence,
            AffectedColumns = [],
            NextStepCode = "define_explicit_primary_key",
            Detail = "No configured primary key and no schema-declared primary key are available. " +
                     "Deduplication, incremental reconciliation and delete handling are ambiguous. " +
                     "Configure an explicit verified key; no primary key is invented from a sample or an ordinal."
        });
    }

    private static void EvaluateDeleteCapture(
        TableSyncConfig table,
        SourceCapabilityFacts? capabilityFacts,
        PreflightOperation operation,
        bool requiresDeletes,
        List<PreflightCheckItem> checks)
    {
        if (!requiresDeletes)
        {
            return;
        }

        var sequencedDedicatedMlog = table.IncrementalStrategy == IncrementalStrategy.OracleMlog &&
                                     capabilityFacts is not null &&
                                     !IsMySqlMarker(capabilityFacts) &&
                                     !IsUnobserved(capabilityFacts) &&
                                     capabilityFacts.Mlog.HasSequenceColumn &&
                                     capabilityFacts.Mlog.DedicatedMlog;
        if (sequencedDedicatedMlog)
        {
            return;
        }

        AddOnce(checks, new PreflightCheckItem
        {
            Code = StrategyDeleteCaptureUnsupportedCode,
            Category = "strategy",
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = MayBlock(operation, BlocksSyncWrite(operation)),
            EvidenceSource = DeleteStrategyEvidence,
            AffectedColumns = [],
            NextStepCode = "use_sequenced_dedicated_mlog_or_periodic_partition_reconciliation",
            Detail = "requiresDeletes is set, but the strategy is not a sequenced, dedicated Oracle MLOG. " +
                     "UpdateTime cannot capture physical deletes. Use a sequenced dedicated MLOG or periodic " +
                     "partition reconciliation; the incremental strategy is not changed automatically and " +
                     "no delete watermark or sequence is fabricated."
        });
    }

    private static bool HasPermissionDenied(SourceCapabilityFacts facts) =>
        facts.TimeBoundary.PermissionDenied ||
        IsPermissionCode(facts.TimeBoundary.BlockerCode) ||
        IsPermissionCode(facts.BlockerCode) ||
        IsPermissionCode(facts.Mlog.BlockerCode);

    private static bool IsPermissionCode(string? code) =>
        code is "permission_denied" or "mlog_permission_denied" or "source_permission_denied" or
            "source_capability_permission_denied";

    private static bool IsReplicationLagUnverified(SourceCapabilityFacts facts)
    {
        var boundary = facts.TimeBoundary;
        if (IsCode(boundary.BlockerCode, ReplicationLagUnverifiedCode) ||
            IsCode(facts.BlockerCode, ReplicationLagUnverifiedCode))
        {
            return true;
        }

        if (boundary.DatabaseRole == SourceDatabaseRole.PhysicalStandby &&
            (boundary.ReplicationLagSeconds is null || boundary.VisibilityLagSeconds is null))
        {
            return true;
        }

        // A missing safe visible-commit boundary is never replaced with client time or zero lag.
        return boundary.SafeVisibleCommitBoundaryUtc is null;
    }

    internal static bool IsUnobserved(SourceCapabilityFacts facts) =>
        IsCode(facts.BlockerCode, SourceCapabilityUnobservedCode) ||
        IsCode(facts.TimeBoundary.BlockerCode, SourceCapabilityUnobservedCode) ||
        IsCode(facts.Mlog.BlockerCode, SourceCapabilityUnobservedCode);

    private static bool IsMySqlMarker(SourceCapabilityFacts facts) =>
        IsCode(facts.BlockerCode, MySqlCapabilityFactsUnavailableCode);

    private static bool HasAnyCode(SourceCapabilityFacts facts, string code) =>
        IsCode(facts.TimeBoundary.BlockerCode, code) ||
        IsCode(facts.BlockerCode, code) ||
        IsCode(facts.Mlog.BlockerCode, code);

    private static bool HasTimeCode(SourceCapabilityFacts facts, string code) =>
        IsCode(facts.TimeBoundary.BlockerCode, code) || IsCode(facts.BlockerCode, code);

    private static bool IsCode(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.Ordinal);

    private static bool TimeBoundaryBlocks(TableSyncConfig table, PreflightOperation operation) =>
        table.IncrementalStrategy == IncrementalStrategy.OracleMlog
            ? BlocksSyncWrite(operation)
            : BlocksIncremental(operation);

    private static bool BlocksSyncWrite(PreflightOperation operation) =>
        operation is PreflightOperation.SyncFull
            or PreflightOperation.SyncIncremental
            or PreflightOperation.ScheduledSync;

    private static bool BlocksIncremental(PreflightOperation operation) =>
        operation is PreflightOperation.SyncIncremental or PreflightOperation.ScheduledSync;

    private static bool MayBlock(PreflightOperation operation, bool wouldBlock) =>
        wouldBlock && operation is not (PreflightOperation.InspectReadOnly or PreflightOperation.RecoveryVerify);

    private static bool IsNumericColumn(ColumnSchema column)
    {
        if (column.CanonicalType is CanonicalType.Int32 or CanonicalType.Int64 or CanonicalType.Decimal
            or CanonicalType.Double)
        {
            return true;
        }

        return NativeBase(column.NativeType) is "NUMBER" or "NUMERIC" or "DECIMAL" or "DEC" or "FIXED"
            or "TINYINT" or "SMALLINT" or "MEDIUMINT" or "INT" or "INTEGER" or "INT32" or "BIGINT"
            or "INT64" or "FLOAT" or "DOUBLE" or "REAL" or "FLOAT4" or "FLOAT8" or "BINARY_FLOAT"
            or "BINARY_DOUBLE";
    }

    private static bool IsTemporalColumn(ColumnSchema column)
    {
        if (column.CanonicalType is CanonicalType.Date or CanonicalType.DateTime)
        {
            return true;
        }

        var native = NativeBase(column.NativeType);
        if (native is "DATE" or "DATETIME" or "DATETIME2" or "TIMESTAMPTZ" or "TIMESTAMP_LTZ"
            or "TIMESTAMP_NTZ")
        {
            return true;
        }

        return native.StartsWith("TIMESTAMP", StringComparison.Ordinal);
    }

    private static string NativeBase(string? nativeType)
    {
        if (string.IsNullOrWhiteSpace(nativeType))
        {
            return string.Empty;
        }

        var text = nativeType.Trim().ToUpperInvariant();
        var paren = text.IndexOf('(');
        if (paren >= 0)
        {
            text = text[..paren].Trim();
        }

        text = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        foreach (var suffix in new[] { " UNSIGNED", " SIGNED", " ZEROFILL" })
        {
            while (text.EndsWith(suffix, StringComparison.Ordinal))
            {
                text = text[..^suffix.Length].TrimEnd();
            }
        }

        return text;
    }

    private static void AddOnce(List<PreflightCheckItem> checks, PreflightCheckItem item)
    {
        if (checks.Any(existing => string.Equals(existing.Code, item.Code, StringComparison.Ordinal)))
        {
            return;
        }

        checks.Add(item);
    }
}
