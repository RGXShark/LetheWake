namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>
    /// W2 read-only preflight vocabulary: operations, statuses, verdicts, every independent check
    /// reason, safe next-step suggestions, compression mode/fallback wording and recovery
    /// inspection/repair state labels. Both languages are added for every key unconditionally.
    /// </summary>
    private static void AddPreflightMessages(Dictionary<string, string> catalog, bool zh)
    {
        AddPreflightPair(catalog, zh, "preflight.code.snapshot_alternative", "当前日志无序号，需人工选择替代方案。", "The log has no sequence. Review the alternatives before switching.");
        AddPreflightPair(catalog, zh, "preflight.next.snapshot_verify_key", "先核实稳定唯一键。保留现有进度，在独立目标验证完整快照。", "Verify a stable unique key. Preserve the checkpoint and validate a full snapshot on a separate target.");
        AddPreflightPair(catalog, zh, "preflight.next.snapshot_reconcile_deletes", "在独立目标核对完整快照和删除差异。仅有不可变分区列时才考虑按日修复。", "Compare a separate full snapshot including deletions. Daily repair requires an immutable partition column.");
        AddPreflightPair(catalog, zh, "preflight.next.snapshot_review_time_columns", "所列时间列仅为候选。确认精度、所有修改均更新时间及可见边界。物理删除另行对账，切换前处理未结批次并回补。", "Verify timestamp precision, coverage of every update and the visibility boundary. Reconcile deletes separately. Resolve outstanding batches and backfill before switching.");
        AddPreflightPair(catalog, zh, "preflight.next.standby_reconcile_snapshot", "备库时钟减应用延迟不能证明业务提交边界。保留水位，先在独立目标核对完整快照，不清理共享日志。", "Clock minus apply lag cannot prove the standby commit boundary. Preserve the checkpoint, compare an isolated snapshot and leave shared logs intact.");
        AddPreflightPair(catalog, zh, "preflight.operation.SyncFull", "全量同步", "Full sync");
        AddPreflightPair(catalog, zh, "preflight.operation.SyncIncremental", "增量同步", "Incremental sync");
        AddPreflightPair(catalog, zh, "preflight.operation.ScheduledSync", "定时同步", "Scheduled sync");
        AddPreflightPair(catalog, zh, "preflight.operation.InspectReadOnly", "只读巡检", "Read-only inspection");
        AddPreflightPair(catalog, zh, "preflight.operation.InspectAutoHeal", "巡检并自动修复", "Inspection with auto-heal");
        AddPreflightPair(catalog, zh, "preflight.operation.RebuildPartition", "重建分区", "Partition rebuild");
        AddPreflightPair(catalog, zh, "preflight.operation.RecoveryVerify", "恢复查证", "Recovery verification");
        AddPreflightPair(catalog, zh, "preflight.operation.CreateTarget", "创建缺失目标表", "Create missing target table");

        AddPreflightPair(catalog, zh, "preflight.verdict.Ready", "就绪", "Ready");
        AddPreflightPair(catalog, zh, "preflight.verdict.Blocked", "已阻断", "Blocked");
        AddPreflightPair(catalog, zh, "preflight.verdict.NeedsVerification", "需先核实", "Needs verification");
        AddPreflightPair(catalog, zh, "preflight.verdict.AllowedWithWarnings", "允许执行但有警告", "Allowed with warnings");

        AddPreflightPair(catalog, zh, "preflight.status.Satisfied", "已满足", "Satisfied");
        AddPreflightPair(catalog, zh, "preflight.status.Unsatisfied", "不满足", "Unsatisfied");
        AddPreflightPair(catalog, zh, "preflight.status.Unknown", "未知", "Unknown");
        AddPreflightPair(catalog, zh, "preflight.status.NotChecked", "未检测", "Not checked");

        AddPreflightPair(catalog, zh, "preflight.category.binding", "执行绑定", "Execution binding");
        AddPreflightPair(catalog, zh, "preflight.category.recovery", "恢复账本", "Recovery ledger");
        AddPreflightPair(catalog, zh, "preflight.category.source", "源端能力", "Source capability");
        AddPreflightPair(catalog, zh, "preflight.category.mapping", "列映射", "Column mapping");
        AddPreflightPair(catalog, zh, "preflight.category.target", "目标端", "Target");
        AddPreflightPair(catalog, zh, "preflight.category.compression", "压缩协商", "Compression negotiation");
        AddPreflightPair(catalog, zh, "preflight.category.strategy", "增量策略", "Incremental strategy");
        AddPreflightPair(catalog, zh, "preflight.category.unknown", "其他核查", "Other check");

        // ---- Target reason codes ---------------------------------------------------------
        AddPreflightPair(catalog, zh, "preflight.code.target_ready", "目标表结构与分区元数据已满足预期。", "Target table structure and partitioning metadata match the expectation.");
        AddPreflightPair(catalog, zh, "preflight.code.target_table_missing", "目标表不存在。", "The target table does not exist.");
        AddPreflightPair(catalog, zh, "preflight.code.target_table_missing_creatable", "目标表不存在，可在受保护的新建流程中创建；新建流程不会修改既有表。", "The target table is missing and may be created by the guarded create flow; existing tables are never modified.");
        AddPreflightPair(catalog, zh, "preflight.code.target_table_already_exists", "目标表已存在；新建操作不会修改既有表。", "The target table already exists; the create flow must not modify it.");
        AddPreflightPair(catalog, zh, "preflight.code.target_database_missing", "目标数据库不存在。", "The target database does not exist.");
        AddPreflightPair(catalog, zh, "preflight.code.target_permission_denied", "当前目标账号没有所需访问或写入权限。", "The target account lacks the required access or write privilege.");
        AddPreflightPair(catalog, zh, "preflight.code.target_authentication_failed", "目标认证失败。", "Target authentication failed.");
        AddPreflightPair(catalog, zh, "preflight.code.target_connection_unavailable", "无法连接目标服务。", "The target service is unreachable.");
        AddPreflightPair(catalog, zh, "preflight.code.target_probe_timeout", "目标只读探测超时，结果未知。", "The read-only target probe timed out; the result is unknown.");
        AddPreflightPair(catalog, zh, "preflight.code.target_key_evidence_unavailable", "目标表缺少可核实的完整物理键证据，无法确认主键列的集合与顺序。", "The target table lacks verifiable full physical-key evidence; the key-column set and order cannot be confirmed.");
        AddPreflightPair(catalog, zh, "preflight.code.target_metadata_unavailable", "目标元数据不可用或为空，无法核实结构。", "Target metadata is unavailable or empty; the structure cannot be verified.");
        AddPreflightPair(catalog, zh, "preflight.code.target_probe_failed", "目标只读探测未能得出可判定结果。", "The read-only target probe did not produce a conclusive result.");
        AddPreflightPair(catalog, zh, "preflight.code.target_probe_not_supported", "目标适配器未声明只读就绪探测能力；按旧插件兼容策略记为未检测。", "The target adapter does not expose a read-only readiness probe; legacy compatibility leaves it NotChecked.");
        AddPreflightPair(catalog, zh, "preflight.code.target_probe_unavailable", "没有取得目标就绪事实，无法核实目标状态。", "No target readiness facts are available, so the target state cannot be verified.");
        AddPreflightPair(catalog, zh, "preflight.code.target_write_privilege_unknown", "目标元数据可读，但写权限尚未核实。", "Target metadata is readable, but write privilege has not been verified.");
        AddPreflightPair(catalog, zh, "preflight.code.target_columns_missing", "目标表缺少所需列。", "The target table is missing required columns.");
        AddPreflightPair(catalog, zh, "preflight.code.target_column_type_incompatible", "目标列类型与期望映射不兼容。", "A target column type is incompatible with the expected mapping.");
        AddPreflightPair(catalog, zh, "preflight.code.target_column_capacity_insufficient", "目标列的长度或精度/标度容量不足。", "A target column lacks sufficient length, precision or scale capacity.");
        AddPreflightPair(catalog, zh, "preflight.code.target_column_nullability_mismatch", "目标列可空性与期望不一致。", "A target column's nullability differs from the expectation.");
        AddPreflightPair(catalog, zh, "preflight.code.target_key_order_mismatch", "目标键列的集合或顺序与期望不一致。", "Target key columns differ in membership or order from the expectation.");
        AddPreflightPair(catalog, zh, "preflight.code.target_partition_mismatch", "目标分区键或分区策略与期望不兼容。", "The target partition key or strategy is incompatible with the expectation.");
        AddPreflightPair(catalog, zh, "preflight.code.target_schema_mismatch", "目标表结构与期望不兼容。", "The target table structure is incompatible with the expectation.");
        AddPreflightPair(catalog, zh, "preflight.code.preflight_check_invalid", "预检项缺少有效的机器码，已按无效检查处理。", "A preflight item has no valid machine code and was treated as an invalid check.");

        // ---- Guarded target creation reason codes -----------------------------------------
        AddPreflightPair(catalog, zh, "preflight.code.creation_token_expired", "建表确认令牌已过期，须重新核实目标并重新确认。", "The target-creation confirmation token has expired; verify the target again and reconfirm.");
        AddPreflightPair(catalog, zh, "preflight.code.creation_token_invalid", "建表确认令牌无效，或与已签发的确认记录不匹配。", "The target-creation confirmation token is invalid or does not match the issued confirmation.");
        AddPreflightPair(catalog, zh, "preflight.code.creation_token_replayed", "建表确认令牌已被消费，不能重复使用或重放。", "The target-creation confirmation token has already been consumed and cannot be reused or replayed.");
        AddPreflightPair(catalog, zh, "preflight.code.creation_target_mismatch", "建表确认绑定的项目、映射、目标表、配置版本或 DDL 摘要与当前请求不一致。", "The target-creation confirmation is bound to a different project, mapping, target table, config version or DDL digest than the current request.");

        // ---- Recovery ledger reason codes -------------------------------------------------
        AddPreflightPair(catalog, zh, "preflight.code.recovery_trusted_binding_missing", "缺少可信绑定或期望目标，无法核实恢复归属。", "The trusted binding or expected target is missing; recovery ownership cannot be verified.");
        AddPreflightPair(catalog, zh, "preflight.code.recovery_binding_mismatch", "请求与可信绑定、计划或目标不一致，或批次绑定已过期、冲突。", "The request disagrees with the trusted binding, plan or target, or a batch binding is stale or conflicting.");
        AddPreflightPair(catalog, zh, "preflight.code.recovery_format_unsupported", "恢复证据的格式版本或阶段不受支持。", "The recovery evidence format version or stage is unsupported.");
        AddPreflightPair(catalog, zh, "preflight.code.recovery_visible_row_mismatch", "已可见批次的行数缺失或与预期不符。", "A visible batch has missing row counts or does not match the expected count.");
        AddPreflightPair(catalog, zh, "preflight.code.recovery_unresolved_batches", "存在尚未核实的未决批次，危险动作必须停止。", "Unresolved batches remain; dangerous actions must stop.");
        AddPreflightPair(catalog, zh, "preflight.code.recovery_pending_operation_conflict", "存在他方或未归属的临时分区待办，或认领的操作不成立。", "A pending temporary-partition operation belongs to another owner or is unclaimed, or the operation claim is invalid.");
        AddPreflightPair(catalog, zh, "preflight.code.resume_sync_before_repair", "正式表仍有已核验未结批次；先恢复原同步，再重建分区。", "Verified unfinished batches remain on the formal table; resume the original sync before rebuilding partitions.");
        AddPreflightPair(catalog, zh, "preflight.code.mapping_has_unfinished_work", "同一目标存在其他映射或管道的未结工作。", "Unfinished work under another mapping or pipeline exists for the same target.");

        // ---- Source and strategy reason codes --------------------------------------------
        AddPreflightPair(catalog, zh, "preflight.code.source_numeric_mapping_unresolved", "源端存在未确认的数值列映射；全部受影响列均列于检查项。", "Source numeric column mappings remain unresolved; every affected column is listed on the check.");
        AddPreflightPair(catalog, zh, "preflight.code.source_capability_unobserved", "尚未取得源端能力事实，不能认定安全增量或清理边界。", "Source capability facts have not been observed; safe incremental or cleanup boundaries cannot be proven.");
        AddPreflightPair(catalog, zh, "preflight.code.mlog_sequence_column_missing", "Oracle MLOG 缺少可排序的序号列。", "The Oracle MLOG lacks an orderable sequence column.");
        AddPreflightPair(catalog, zh, "preflight.code.mlog_shared_not_dedicated", "Oracle MLOG 不是专属日志表，无法按独立序号推进。", "The Oracle MLOG is shared, not dedicated, so it cannot be advanced as an independent sequence.");
        AddPreflightPair(catalog, zh, "preflight.code.mlog_coverage_unobservable", "MLOG 覆盖范围不可观测。", "MLOG coverage is not observable.");
        AddPreflightPair(catalog, zh, "preflight.code.mlog_unclosed_sequence_gaps", "MLOG 存在尚未闭合的序号缺口。", "Unclosed MLOG sequence gaps remain.");
        AddPreflightPair(catalog, zh, "preflight.code.source_permission_denied", "源端账号缺少所需访问或能力探测权限。", "The source account lacks required access or capability-probe permission.");
        AddPreflightPair(catalog, zh, "preflight.code.source_read_only", "源端为只读角色；须核实角色并保留日志，不可假定可写或可清理。", "The source has a read-only role; verify its role and preserve logs instead of assuming write access or cleanup.");
        AddPreflightPair(catalog, zh, "preflight.code.replication_lag_unverified", "复制延迟或可见性边界未核实。", "Replication lag or the visibility boundary has not been verified.");
        AddPreflightPair(catalog, zh, "preflight.code.source_time_in_future", "观测到的源端时间晚于可信当前时间，时间边界不可信。", "Observed source time is ahead of trusted current time; the time boundary is not trustworthy.");
        AddPreflightPair(catalog, zh, "preflight.code.source_role_unknown", "源端数据库角色未知。", "The source database role is unknown.");
        AddPreflightPair(catalog, zh, "preflight.code.source_boundary_unavailable", "没有取得可信的源端安全可见提交边界。", "No trustworthy safe visible-commit boundary is available from the source.");
        AddPreflightPair(catalog, zh, "preflight.code.mysql_capability_facts_unavailable", "MySQL 源不支持 Oracle MLOG 所需能力探测，不能按有序 MLOG 增量处理。", "The MySQL source lacks the capability facts required for Oracle MLOG and cannot run ordered MLOG incremental processing.");
        AddPreflightPair(catalog, zh, "preflight.code.update_time_column_missing", "未配置时间列，无法按 UpdateTime 增量。", "No time column is configured, so UpdateTime incremental processing is unavailable.");
        AddPreflightPair(catalog, zh, "preflight.code.update_time_column_not_found", "配置的时间列不在源表结构或已确认映射中。", "The configured time column is not present in the source schema or confirmed mapping.");
        AddPreflightPair(catalog, zh, "preflight.code.multiple_time_columns_detected", "源端存在多个候选时间列，增量语义尚未确认。", "Several candidate time columns were detected; incremental semantics remain unconfirmed.");
        AddPreflightPair(catalog, zh, "preflight.code.source_time_column_semantics_unknown", "时间列的业务语义尚未确认。", "The business semantics of the time column remain unconfirmed.");
        AddPreflightPair(catalog, zh, "preflight.code.source_primary_key_missing", "源表缺少可用于可靠增量或去重的主键。", "The source table lacks a primary key usable for reliable incremental processing or deduplication.");
        AddPreflightPair(catalog, zh, "preflight.code.strategy_delete_capture_unsupported", "当前增量策略不能可靠捕获删除；需专属有序 MLOG 或周期性分区核对。", "The current incremental strategy cannot reliably capture deletes; use a dedicated sequenced MLOG or periodic partition reconciliation.");

        // ---- Target next-step action codes ------------------------------------------------
        AddPreflightPair(catalog, zh, "preflight.next.review_ready_target_evidence", "目标元数据已就绪；在执行点复核绑定、配置版本与写权限证据。", "Target metadata is ready; recheck binding, config version and write-privilege evidence at execution time.");
        AddPreflightPair(catalog, zh, "preflight.next.create_missing_target_table", "仅确认缺失且通过独立目标预检后，使用受保护的建表流程创建目标表。", "Only after confirming the table is missing and passing a separate target preflight, create it through the guarded create flow.");
        AddPreflightPair(catalog, zh, "preflight.next.confirm_guarded_target_creation", "核对目标、DDL、配置版本与确认令牌后，仅创建缺失表并重新探测。", "Verify the target, DDL, config version and confirmation token; create only the missing table and probe again.");
        AddPreflightPair(catalog, zh, "preflight.next.do_not_modify_existing_target", "目标表已存在：不要自动修改或替换既有表；请人工核对现有表。", "The target table already exists: do not modify or replace it automatically; review the existing table manually.");
        AddPreflightPair(catalog, zh, "preflight.next.create_or_select_target_database", "创建目标数据库，或修正连接配置指向已存在的数据库。", "Create the target database or correct the connection to an existing database.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_target_access", "核实目标账号的读取及所需写入权限（元数据可见不等于可写）。", "Verify the target account's read access and required write privileges (metadata visibility does not prove writability).");
        AddPreflightPair(catalog, zh, "preflight.next.verify_target_credentials", "核实目标用户名、凭据来源和认证配置。", "Verify the target username, credential source and authentication settings.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_target_endpoint_and_network", "核实 FE/BE 地址、查询端口、网络连通性与 TLS 配置。", "Verify FE/BE endpoints, the query port, network reachability and TLS settings.");
        AddPreflightPair(catalog, zh, "preflight.next.retry_target_probe_or_check_timeouts", "确认目标可用后重试只读探测，并检查连接与 HTTP 超时。", "Retry the read-only probe once the target is available, and check connection and HTTP timeouts.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_metadata_access", "检查数据库、表名、账号元数据可见性以及元数据读取权限。", "Check the database and table names, metadata visibility and metadata-read privileges for the account.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_probe_error", "检查只读探测的失败类型与错误号；不要将未知结果视为就绪。", "Review the read-only probe failure type and error number; never treat an unknown result as ready.");
        AddPreflightPair(catalog, zh, "preflight.next.upgrade_target_adapter_or_verify_manually", "升级到提供只读就绪探测的适配器，或按旧插件兼容策略人工核实；不要宣称已验证写权限。", "Upgrade to an adapter that provides a read-only readiness probe, or verify manually under legacy compatibility; do not claim write privilege is verified.");
        AddPreflightPair(catalog, zh, "preflight.next.run_target_readiness_probe", "先执行只读目标就绪探测，取得事实后再判断是否写入。", "Run the read-only target readiness probe and obtain facts before deciding to write.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_target_write_privilege", "单独核实目标账号的写入授权；元数据查询成功不能证明可写。", "Separately verify the target account's write grants; a successful metadata lookup does not prove writability.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_target_keys", "重新读取目标表结构与完整物理键证据，核实键列集合和顺序后再写入。", "Read the target table structure and full physical-key evidence again; verify the key-column set and order before writing.");
        AddPreflightPair(catalog, zh, "preflight.next.refresh_describe_and_reconfirm_create_target", "重新读取目标表描述并重新确认建表；旧确认不可复用，且只能创建缺失表。", "Re-read the target table description and reconfirm creation; the old confirmation cannot be reused, and only the missing table may be created.");
        AddPreflightPair(catalog, zh, "preflight.next.align_target_columns", "在目标表补充缺失列（须走受保护的显式变更流程），或调整期望映射。", "Add missing columns through a protected explicit change flow, or correct the expected mapping.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_column_types", "修正目标列类型或已确认的映射，使二者兼容；不要在预检中自动改表。", "Correct the target column type or the confirmed mapping so they are compatible; do not alter tables during preflight.");
        AddPreflightPair(catalog, zh, "preflight.next.widen_target_columns_or_fix_mapping", "扩大目标列长度、精度或标度，或修正映射与数据；必要时走受保护的显式变更。", "Widen target length, precision or scale, or fix the mapping and data; use a protected explicit change when required.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_nullability", "核对目标列可空性与源端语义，必要时通过受保护流程修正。", "Review target nullability against source semantics and correct it through a protected flow when needed.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_key_columns", "核对目标键列集合与顺序；不要在同步时自动修改键定义。", "Review the target key-column set and order; never change key definitions automatically during sync.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_partition_strategy", "核对目标分区键、分区类型与策略；不要自动重建或修改既有表。", "Review the target partition key, type and strategy; do not automatically rebuild or modify an existing table.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_schema", "核对目标表结构与期望结构，并通过受保护的显式变更或修正映射处理。", "Review the target structure against the expected schema and handle it through a protected explicit change or mapping correction.");
        AddPreflightPair(catalog, zh, "preflight.next.review_target_readiness", "查看目标只读探测事实并核实目标状态。", "Review the target's read-only probe facts and verify its state.");
        AddPreflightPair(catalog, zh, "preflight.next.review_preflight_input", "检查预检项数据；无效机器码不会被当作已满足。", "Inspect the preflight item; an invalid machine code is never treated as satisfied.");

        // ---- Source and strategy next-step action codes -----------------------------------
        AddPreflightPair(catalog, zh, "preflight.next.confirm_explicit_column_mapping", "请为每个未决数值列确认显式映射；不要依赖猜测、MAX 或新建水位。", "Confirm an explicit mapping for every unresolved numeric column; do not rely on guesses, MAX or a new watermark.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_source_capability", "在推进水位或清理源日志前，重新取得源端能力事实并确认权限与角色。", "Observe source capability facts again and verify permissions and role before advancing watermarks or cleaning logs.");
        AddPreflightPair(catalog, zh, "preflight.next.use_full_snapshot_or_add_mlog_sequence", "改用全量快照，或为 MLOG 增加专属可排序序号列后再使用 MLOG 增量。", "Use a full snapshot, or add a dedicated orderable sequence column before using MLOG incremental mode.");
        AddPreflightPair(catalog, zh, "preflight.next.use_dedicated_mlog_or_full_snapshot", "改用专属 MLOG，或使用全量快照。", "Use a dedicated MLOG, or switch to a full snapshot.");
        AddPreflightPair(catalog, zh, "preflight.next.recheck_mlog_coverage", "重新核实 MLOG 覆盖与保留范围。", "Recheck MLOG coverage and retention.");
        AddPreflightPair(catalog, zh, "preflight.next.resolve_mlog_sequence_gaps_or_use_full_snapshot", "先闭合 MLOG 序号缺口，或改用全量快照；不要跳过缺口推进水位。", "Close MLOG sequence gaps first or use a full snapshot; never skip a gap when advancing the watermark.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_source_permissions", "请核实源账号的只读查询与能力探测权限。", "Verify the source account's read-only query and capability-probe permissions.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_source_role_and_preserve_mlog", "核实源库角色并保留 MLOG；未确认前不要清理源日志。", "Verify the source role and preserve the MLOG; do not clean source logs until confirmed.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_replication_lag_and_visibility_boundary", "重新核实复制延迟与安全可见提交边界。", "Recheck replication lag and the safe visible-commit boundary.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_source_clock", "核实源端与可信时钟偏差后再确定时间边界。", "Verify source clock skew against trusted time before fixing a boundary.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_source_role", "核实源端数据库角色（主库或物理备库）。", "Verify the source database role (primary or physical standby).");
        AddPreflightPair(catalog, zh, "preflight.next.verify_source_boundary", "取得可验证的安全可见提交边界后再恢复或推进。", "Obtain a verifiable safe visible-commit boundary before recovering or advancing.");
        AddPreflightPair(catalog, zh, "preflight.next.verify_source_provider_supports_oracle_mlog", "核实源插件是否支持 Oracle MLOG；MySQL 不支持该增量策略。", "Verify whether the source plugin supports Oracle MLOG; MySQL does not support that incremental strategy.");
        AddPreflightPair(catalog, zh, "preflight.next.use_full_snapshot_or_configure_update_time_column", "配置有效时间列，或改用全量快照。", "Configure a valid time column or use a full snapshot.");
        AddPreflightPair(catalog, zh, "preflight.next.reselect_existing_update_time_column", "从源表现有列中重新选择时间列。", "Select an existing source column as the time column.");
        AddPreflightPair(catalog, zh, "preflight.next.confirm_explicit_time_column_semantics", "显式确认用于增量边界的时间列及语义。", "Explicitly confirm which time column and semantics define the incremental boundary.");
        AddPreflightPair(catalog, zh, "preflight.next.define_explicit_primary_key", "为源表定义可验证的显式主键或稳定行键映射。", "Define a verifiable explicit primary key or stable row-key mapping for the source table.");
        AddPreflightPair(catalog, zh, "preflight.next.use_sequenced_dedicated_mlog_or_periodic_partition_reconciliation", "使用带序号的专属 MLOG 捕获删除，或定期执行分区对账。", "Use a dedicated sequenced MLOG to capture deletes, or run periodic partition reconciliation.");

        // ---- Recovery next-step action keys (also full Messages keys for the 02 gate) -------
        AddPreflightPair(catalog, zh, "preflight.next.recovery_trusted_binding_missing", "恢复可信绑定或期望目标，再重新评估操作门禁。", "Restore the trusted binding or expected target, then re-evaluate the operation gate.");
        AddPreflightPair(catalog, zh, "preflight.next.recovery_binding_mismatch", "恢复原本的可信绑定、计划或目标；不要用当前请求继续旧批次。", "Restore the original trusted binding, plan or target; do not continue old batches under the current request.");
        AddPreflightPair(catalog, zh, "preflight.next.recovery_format_unsupported", "升级处理端或保留现场；不要以猜测解释不支持的证据版本。", "Upgrade the handler or preserve the scene; do not guess at an unsupported evidence version.");
        AddPreflightPair(catalog, zh, "preflight.next.recovery_visible_row_mismatch", "先核实 VISIBLE 批次的行数证据，再决定恢复或清理。", "Verify the row-count evidence for the VISIBLE batch before recovering or cleaning up.");
        AddPreflightPair(catalog, zh, "preflight.next.recovery_unresolved_batches", "先逐批核实 UNKNOWN 或未决批次；危险动作保持停止，只读查证仍可继续。", "Verify each UNKNOWN or unresolved batch; keep dangerous actions stopped while read-only inspection continues.");
        AddPreflightPair(catalog, zh, "preflight.next.recovery_pending_operation_conflict", "核实他方或未归属临时分区待办及操作归属；不要误清或重复替换。", "Verify ownership of the pending temporary-partition operation; do not drop or replace another owner's work.");
        AddPreflightPair(catalog, zh, "preflight.next.resume_sync_before_repair", "先恢复尚未完成的正式表同步，再重新评估分区重建。", "Resume the verified unfinished formal-table sync first, then re-evaluate the partition rebuild.");
        AddPreflightPair(catalog, zh, "preflight.next.mapping_has_unfinished_work", "先用原映射核实未结批次与待办，再切换映射或启动新写入。", "Resolve unfinished batches and pending work under the original mapping before switching mappings or starting new writes.");

        // ---- Compression mode, reason and fallback wording --------------------------------
        AddPreflightPair(catalog, zh, "compression.mode.Auto", "自动（仅使用已核实兼容的压缩算法）", "Auto (use only a verified compatible algorithm)");
        AddPreflightPair(catalog, zh, "compression.mode.Explicit", "显式（沿用所选压缩算法）", "Explicit (use the selected algorithm)");
        AddPreflightPair(catalog, zh, "compression.mode.Legacy", "旧配置默认（未设置模式，沿用原显式压缩算法）", "Legacy default (no mode set; keep the original explicit algorithm)");
        AddPreflightPair(catalog, zh, "compression.reason.compression_explicit", "沿用配置中显式选择的压缩方式。", "Use the compression explicitly selected in configuration.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_auto_verified", "自动压缩已核实兼容，可使用协商算法。", "Automatic compression was verified compatible; the negotiated algorithm may be used.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_auto_unsupported", "目标不支持自动压缩探测，回退到安全策略。", "The target does not support automatic-compression probing; fall back to the safe policy.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_auto_unverified", "自动压缩能力未核实，回退为不压缩。", "Automatic-compression capability is unverified; fall back to no compression.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_auto_permission_denied", "无权核实自动压缩能力，回退为不压缩。", "Permission to verify automatic compression is unavailable; fall back to no compression.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_auto_mixed_capability", "节点压缩能力不一致，自动模式回退为不压缩。", "Node compression capabilities disagree; automatic mode falls back to no compression.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_result_invalid", "压缩协商结果无效，回退为不压缩。", "The compression negotiation result is invalid; fall back to no compression.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_auto_fallback_none", "自动压缩未通过核实，本次回退为不压缩。", "Automatic compression was not verified; this run falls back to no compression.");
        AddPreflightPair(catalog, zh, "compression.reason.compression_explicit_unsupported", "目标节点已明确不支持所选显式压缩算法。", "Target nodes explicitly do not support the selected explicit compression algorithm.");
        AddPreflightPair(catalog, zh, "compression.fallback.compression_auto_unsupported", "自动压缩不受支持，已回退。", "Automatic compression is unsupported and fell back.");
        AddPreflightPair(catalog, zh, "compression.fallback.compression_auto_unverified", "压缩能力未核实，已回退为不压缩。", "Compression capability is unverified; fell back to no compression.");
        AddPreflightPair(catalog, zh, "compression.fallback.compression_auto_permission_denied", "无权限探测压缩能力，已回退为不压缩。", "Permission to probe compression capability is unavailable; fell back to no compression.");
        AddPreflightPair(catalog, zh, "compression.fallback.compression_auto_mixed_capability", "节点压缩能力不一致，已回退为不压缩。", "Node compression capabilities disagree; fell back to no compression.");
        AddPreflightPair(catalog, zh, "compression.fallback.compression_result_invalid", "协商结果无效，已回退为不压缩。", "The negotiation result is invalid; fell back to no compression.");
        AddPreflightPair(catalog, zh, "compression.fallback.compression_auto_fallback_none", "自动压缩已按安全策略回退为不压缩。", "Automatic compression fell back to no compression under the safe policy.");
        AddPreflightPair(catalog, zh, "compression.fallback.compression_explicit_unsupported", "显式压缩算法不被目标支持。", "The explicit compression algorithm is not supported by the target.");

        // ---- Recovery inspection / repair state labels ------------------------------------
        AddPreflightPair(catalog, zh, "recovery.status.inspect_read_only", "只读巡检允许继续，仍会报告未结批次。", "Read-only inspection may continue and still reports unresolved batches.");
        AddPreflightPair(catalog, zh, "recovery.status.verify_only", "仅查证操作允许继续，危险写入仍被阻断。", "Verification-only actions may continue; dangerous writes remain blocked.");
        AddPreflightPair(catalog, zh, "recovery.status.owned_temporary_partition", "当前修复自身已核验的暂存分区，不构成自锁阻断。", "The current repair's own verified temporary partition does not block itself.");
        AddPreflightPair(catalog, zh, "recovery.status.scan_complete_all_batches", "已逐批扫描全部批次；不以 COUNT 代替单批证据。", "All batches were scanned individually; COUNT is not a substitute for per-batch evidence.");
        AddPreflightPair(catalog, zh, "recovery.status.no_open_batches", "当前没有未结批次。", "There are no open batches.");
        AddPreflightPair(catalog, zh, "inspection.state.different", "存在差异", "Differences found");
        AddPreflightPair(catalog, zh, "inspection.state.not_checked", "未检测", "Not checked");
        AddPreflightPair(catalog, zh, "inspection.state.pending_verification", "待核查", "Pending verification");
        AddPreflightPair(catalog, zh, "inspection.state.swapped_pending_verification", "已替换，待验证", "Replaced, pending verification");
        AddPreflightPair(catalog, zh, "inspection.state.repaired", "已修复", "Repaired");
        AddPreflightPair(catalog, zh, "inspection.state.skipped", "已跳过", "Skipped");
        AddPreflightPair(catalog, zh, "inspection.state.failed", "失败", "Failed");
        AddPreflightPair(catalog, zh, "inspection.state.matched", "一致", "Matched");
        AddPreflightPair(catalog, zh, "repair.state.verification_pending", "修复后待验证", "Repair awaits verification");
        AddPreflightPair(catalog, zh, "repair.state.verified", "已修复并验证", "Repaired and verified");
        AddPreflightPair(catalog, zh, "repair.state.retained_original", "已保留原分区", "Original partition retained");
        AddPreflightPair(catalog, zh, "repair.state.stop_unverified", "结果未核实，已停止危险动作", "Outcome unverified; dangerous actions stopped");
    }

    private static void AddPreflightPair(
        Dictionary<string, string> catalog,
        bool zh,
        string key,
        string zhValue,
        string enValue)
    {
        catalog.Add(key, zh ? zhValue : enValue);
    }
}
