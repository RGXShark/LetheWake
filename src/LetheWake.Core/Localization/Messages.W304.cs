namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>
    /// W3-04 preflight operator vocabulary. The Web panel uses the w3.preflight.* keys; the
    /// explicit CLI command uses cli.preflight.*. Both languages are added for every key.
    /// </summary>
    static partial void AddW304Messages(Dictionary<string, string> catalog, bool zh)
    {
        // ---- Web panel chrome and labels ------------------------------------------------
        AddW304Pair(catalog, zh, "w3.preflight.title", "运行前预检", "Preflight");
        AddW304Pair(catalog, zh, "w3.preflight.operationLabel", "操作", "Operation");
        AddW304Pair(catalog, zh, "w3.preflight.recheck", "重新检查", "Check again");
        AddW304Pair(catalog, zh, "w3.preflight.loading", "正在执行只读预检…", "Running read-only preflight…");
        AddW304Pair(catalog, zh, "w3.preflight.errorTitle", "预检未能完成", "Preflight could not be completed");
        AddW304Pair(catalog, zh, "w3.preflight.retry", "重试", "Retry");
        AddW304Pair(catalog, zh, "w3.preflight.empty", "尚未取得预检结果。", "No preflight report is available yet.");
        AddW304Pair(catalog, zh, "w3.preflight.summary", "预检结论", "Preflight verdict");
        AddW304Pair(catalog, zh, "w3.preflight.verdictLabel", "判定", "Verdict");
        AddW304Pair(catalog, zh, "w3.preflight.canProceedYes", "可继续", "Can proceed");
        AddW304Pair(catalog, zh, "w3.preflight.canProceedNo", "不可继续", "Cannot proceed");
        AddW304Pair(catalog, zh, "w3.preflight.nextStep", "下一步", "Next step");
        AddW304Pair(catalog, zh, "w3.preflight.checkedAt", "检查时间", "Checked at");
        AddW304Pair(catalog, zh, "w3.preflight.traceId", "追踪 ID", "Trace ID");
        AddW304Pair(catalog, zh, "w3.preflight.runConfirmed", "确认并运行", "Confirm and run");
        AddW304Pair(catalog, zh, "w3.preflight.objects", "受影响对象", "Affected objects");
        AddW304Pair(catalog, zh, "w3.preflight.field.project", "项目", "Project");
        AddW304Pair(catalog, zh, "w3.preflight.field.table", "配置表", "Table");
        AddW304Pair(catalog, zh, "w3.preflight.field.targetTable", "目标表", "Target table");
        AddW304Pair(catalog, zh, "w3.preflight.field.pipeline", "管道", "Pipeline");
        AddW304Pair(catalog, zh, "w3.preflight.field.mapping", "映射指纹", "Mapping hash");
        AddW304Pair(catalog, zh, "w3.preflight.field.targetKey", "目标键", "Target key");
        AddW304Pair(catalog, zh, "w3.preflight.field.configVersion", "配置版本", "Config version");
        AddW304Pair(catalog, zh, "w3.preflight.field.catalogVersion", "目录版本", "Catalog version");
        AddW304Pair(catalog, zh, "w3.preflight.field.evidence", "证据来源", "Evidence source");
        AddW304Pair(catalog, zh, "w3.preflight.field.nextStepCode", "下一步码", "Next-step code");
        AddW304Pair(catalog, zh, "w3.preflight.field.detail", "检查详情", "Check detail");
        AddW304Pair(catalog, zh, "w3.preflight.technical", "技术信息", "Technical details");
        AddW304Pair(catalog, zh, "w3.preflight.nextActions", "跳转与确认", "Jump and confirm");
        AddW304Pair(catalog, zh, "w3.preflight.actions", "下一步操作", "Next actions");
        AddW304Pair(catalog, zh, "w3.preflight.jumpHint", "跳转会携带项目、表、管道、映射指纹、目标键及配置/目录版本，并保留当前草稿。", "The jump carries the project, table, pipeline, mapping hash, target key and config/catalog versions, and keeps the current draft.");
        AddW304Pair(catalog, zh, "w3.preflight.jumpTo", "前往{0}", "Go to {0}");
        AddW304Pair(catalog, zh, "w3.preflight.minimalFix", "最小修复步骤", "Smallest repair step");
        AddW304Pair(catalog, zh, "w3.preflight.groups", "检查分组", "Check groups");
        AddW304Pair(catalog, zh, "w3.preflight.checkCount", "{0} 项检查", "{0} checks");
        AddW304Pair(catalog, zh, "w3.preflight.affectedColumns", "受影响列", "Affected columns");
        AddW304Pair(catalog, zh, "w3.preflight.noNextStep", "没有可用的下一步建议，请查看检查详情。", "No next-step suggestion is available; inspect the check detail.");
        AddW304Pair(catalog, zh, "w3.preflight.noPrimaryReason", "没有主要结论说明，请查看检查详情。", "No primary explanation is available; inspect the check detail.");
        AddW304Pair(catalog, zh, "w3.preflight.checkFallback", "未找到此检查码的说明（{0}）。", "No explanation is available for this check code ({0}).");
        AddW304Pair(catalog, zh, "w3.preflight.checkReasonFallback", "未找到此检查码的说明（{0}）。", "No explanation is available for this check code ({0}).");
        AddW304Pair(catalog, zh, "w3.preflight.readyReason", "引擎预检没有发现需要处理的事项。", "The engine preflight found no items requiring attention.");
        AddW304Pair(catalog, zh, "w3.preflight.readyNextStep", "仍请在实际执行点重新核实绑定、配置版本、权限与目标状态。", "Still recheck the binding, config version, privileges and target state at execution time.");
        AddW304Pair(catalog, zh, "w3.preflight.error.tableNotFound", "当前配置中找不到指定的表。", "The requested table is not present in the current configuration.");
        AddW304Pair(catalog, zh, "w3.preflight.error.invalidOperation", "不支持的操作名；请选择预检面板列出的操作。", "Unsupported operation name; choose one listed by the preflight panel.");
        AddW304Pair(catalog, zh, "w3.preflight.error.noTables", "当前项目没有可预检的表。", "The current project has no tables to preflight.");
        AddW304Pair(catalog, zh, "w3.preflight.error.invalidRequest", "预检请求格式无效。", "The preflight request format is invalid.");
        AddW304Pair(catalog, zh, "w3.preflight.error.requestFailed", "预检请求失败（{0}）。", "The preflight request failed ({0}).");
        AddW304Pair(catalog, zh, "w3.preflight.conflict.config", "配置已经变化，当前预检版本过期；请重新加载配置并重新检查。", "The configuration changed and this preflight version is stale; reload the config and check again.");
        AddW304Pair(catalog, zh, "w3.preflight.conflict.catalog", "插件目录已经变化，当前预检版本过期；请重新加载并重新检查。", "The plugin catalog changed and this preflight version is stale; reload and check again.");

        // ---- Operations, verdicts, statuses, categories ---------------------------------
        AddW304Pair(catalog, zh, "w3.preflight.op.syncFull", "全量同步", "Full sync");
        AddW304Pair(catalog, zh, "w3.preflight.op.syncInc", "增量同步", "Incremental sync");
        AddW304Pair(catalog, zh, "w3.preflight.op.scheduledSync", "定时同步", "Scheduled sync");
        AddW304Pair(catalog, zh, "w3.preflight.op.inspectReadonly", "只读巡检", "Read-only inspection");
        AddW304Pair(catalog, zh, "w3.preflight.op.inspectHeal", "巡检并自动修复", "Inspection with auto-heal");
        AddW304Pair(catalog, zh, "w3.preflight.op.rebuildPartition", "分区重建", "Partition rebuild");
        AddW304Pair(catalog, zh, "w3.preflight.op.createTarget", "创建缺失目标表", "Create missing target table");
        AddW304Pair(catalog, zh, "w3.preflight.verdict.Ready", "就绪", "Ready");
        AddW304Pair(catalog, zh, "w3.preflight.verdict.Blocked", "已阻断", "Blocked");
        AddW304Pair(catalog, zh, "w3.preflight.verdict.Warning", "提醒", "Warning");
        AddW304Pair(catalog, zh, "w3.preflight.verdict.Unknown", "未知", "Unknown");
        AddW304Pair(catalog, zh, "w3.preflight.status.Satisfied", "已满足", "Satisfied");
        AddW304Pair(catalog, zh, "w3.preflight.status.Unsatisfied", "不满足", "Unsatisfied");
        AddW304Pair(catalog, zh, "w3.preflight.status.Unknown", "未知", "Unknown");
        AddW304Pair(catalog, zh, "w3.preflight.status.NotChecked", "未检测", "Not checked");
        AddW304Pair(catalog, zh, "w3.preflight.category.binding", "执行绑定", "Execution binding");
        AddW304Pair(catalog, zh, "w3.preflight.category.recovery", "恢复账本", "Recovery ledger");
        AddW304Pair(catalog, zh, "w3.preflight.category.source", "源端能力", "Source capability");
        AddW304Pair(catalog, zh, "w3.preflight.category.mapping", "列映射", "Column mapping");
        AddW304Pair(catalog, zh, "w3.preflight.category.target", "目标端", "Target");
        AddW304Pair(catalog, zh, "w3.preflight.category.compression", "压缩协商", "Compression negotiation");
        AddW304Pair(catalog, zh, "w3.preflight.category.strategy", "增量策略", "Incremental strategy");
        AddW304Pair(catalog, zh, "w3.preflight.category.unknown", "其他核查", "Other check");
        AddW304Pair(catalog, zh, "w3.preflight.category.other", "其他核查", "Other check");
        AddW304Pair(catalog, zh, "w3.preflight.group.blockers", "阻断", "Blockers");
        AddW304Pair(catalog, zh, "w3.preflight.group.warnings", "提醒", "Warnings");
        AddW304Pair(catalog, zh, "w3.preflight.group.ready", "可执行", "Ready");
        AddW304Pair(catalog, zh, "w3.preflight.group.unknown", "未知", "Unknown");
        AddW304Pair(catalog, zh, "w3.preflight.group.none.blockers", "没有阻断项。", "No blockers.");
        AddW304Pair(catalog, zh, "w3.preflight.group.none.warnings", "没有提醒项。", "No warnings.");
        AddW304Pair(catalog, zh, "w3.preflight.group.none.ready", "没有已满足项。", "No satisfied items.");
        AddW304Pair(catalog, zh, "w3.preflight.group.none.unknown", "没有未知或未检测项。", "No unknown or not-checked items.");
        AddW304Pair(catalog, zh, "w3.preflight.jump.connection", "连接管理", "Connection management");
        AddW304Pair(catalog, zh, "w3.preflight.jump.mapping", "映射配置", "Mapping configuration");
        AddW304Pair(catalog, zh, "w3.preflight.jump.recovery", "异常批次", "Unresolved batches");
        AddW304Pair(catalog, zh, "w3.preflight.jump.createTarget", "建表确认", "Create-target confirmation");
        AddW304Pair(catalog, zh, "w3.preflight.jump.tableEditor", "表配置", "Table editor");

        // ---- Compression intent vs decision ---------------------------------------------
        AddW304Pair(catalog, zh, "w3.preflight.compression.title", "压缩：配置意图与实际决策", "Compression: intent and actual decision");
        AddW304Pair(catalog, zh, "w3.preflight.compression.intentLabel", "配置意图", "Configured intent");
        AddW304Pair(catalog, zh, "w3.preflight.compression.configured", "配置算法", "Configured algorithm");
        AddW304Pair(catalog, zh, "w3.preflight.compression.effectiveLabel", "本次实际决策", "Actual decision");
        AddW304Pair(catalog, zh, "w3.preflight.compression.verified", "决策可用且已核实", "Decision usable and verified");
        AddW304Pair(catalog, zh, "w3.preflight.compression.unverified", "决策未核实", "Decision unverified");
        AddW304Pair(catalog, zh, "w3.preflight.compression.degraded", "已降级", "Degraded");
        AddW304Pair(catalog, zh, "w3.preflight.compression.notDegraded", "未降级", "Not degraded");
        AddW304Pair(catalog, zh, "w3.preflight.compression.probeMissing", "目标无压缩探针", "Target has no compression probe");
        AddW304Pair(catalog, zh, "w3.preflight.compression.probeAvailable", "目标压缩探针可用", "Target compression probe available");
        AddW304Pair(catalog, zh, "w3.preflight.compression.degradedReason", "降级原因", "Degradation reason");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reasonUnknown", "未提供压缩降级原因。", "No compression-degradation reason is available.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.mode.Auto", "自动（仅用已核实兼容的算法）", "Auto (verified compatible algorithms only)");
        AddW304Pair(catalog, zh, "w3.preflight.compression.mode.Explicit", "显式（沿用所选算法）", "Explicit (use the selected algorithm)");
        AddW304Pair(catalog, zh, "w3.preflight.compression.mode.Legacy", "旧配置默认（未设置模式，沿用显式算法）", "Legacy default (no mode set; keep the explicit algorithm)");
        AddW304Pair(catalog, zh, "w3.preflight.compression.actual.Auto", "实际模式：自动协商", "Actual mode: automatic negotiation");
        AddW304Pair(catalog, zh, "w3.preflight.compression.actual.Explicit", "实际模式：显式", "Actual mode: explicit");
        AddW304Pair(catalog, zh, "w3.preflight.compression.actual.unknown", "实际模式：未知", "Actual mode: unknown");
        AddW304Pair(catalog, zh, "w3.preflight.compression.autoVerified", "自动压缩能力已核实", "Automatic capability verified");
        AddW304Pair(catalog, zh, "w3.preflight.compression.autoUnverified", "自动压缩能力未核实", "Automatic capability unverified");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_auto_verified", "自动压缩已核实兼容，可使用协商算法。", "Automatic compression was verified compatible; the negotiated algorithm may be used.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_auto_unsupported", "目标不支持自动压缩探测，回退到安全策略。", "The target does not support automatic-compression probing; fall back to the safe policy.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_auto_unverified", "自动压缩能力未核实，回退为不压缩。", "Automatic-compression capability is unverified; fall back to no compression.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_auto_permission_denied", "无权核实自动压缩能力，回退为不压缩。", "Permission to verify automatic compression is unavailable; fall back to no compression.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_auto_mixed_capability", "节点压缩能力不一致，自动模式回退为不压缩。", "Node compression capabilities disagree; automatic mode falls back to no compression.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_result_invalid", "压缩协商结果无效，回退为不压缩。", "The compression negotiation result is invalid; fall back to no compression.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_auto_fallback_none", "自动压缩未通过核实，本次回退为不压缩。", "Automatic compression was not verified; this run falls back to no compression.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_explicit", "沿用配置中显式选择的压缩方式。", "Use the compression explicitly selected in configuration.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_explicit_unsupported", "目标节点已明确不支持所选显式压缩算法。", "Target nodes explicitly do not support the selected explicit compression algorithm.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_auto_probe_not_supported", "目标适配器没有压缩能力探针；按旧插件语义沿用显式配置算法。", "The target adapter has no compression-capability probe; legacy behavior keeps the explicitly configured algorithm.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_resolution_failed", "无法取得可用的压缩决策，预检将其视为阻断。", "A usable compression decision could not be obtained; preflight treats it as blocking.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_mode_invalid", "配置的压缩模式不是有效值。", "The configured compression mode is not a valid value.");
        AddW304Pair(catalog, zh, "w3.preflight.compression.reason.compression_not_negotiated", "运行前未取得已核实的压缩协商结果。", "No verified compression negotiation result exists for the run.");

        // ---- Create-target / source probe ------------------------------------------------
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.title", "建表是另一次有时效的确认", "Table creation is a separate, time-limited confirmation");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.defaultHint", "创建缺失目标表需要另一次独立的、有时效的确认；本次预检不执行 DDL，也不修改既有表。", "Creating the missing target requires a separate, time-limited confirmation; this preflight executes no DDL and never modifies an existing table.");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.hint", "目标表 '{0}' 的创建需要另一次独立的、有时效的确认；本次预检不执行 DDL，也不修改既有表。", "Creating target table '{0}' requires a separate, time-limited confirmation; this preflight executes no DDL and never modifies an existing table.");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.missing", "目标表缺失", "Target table is missing");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.notMissing", "目标表并非缺失状态", "Target table is not in the missing state");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.separate", "须另行确认（有时效）", "Separate confirmation required (time-limited)");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.sameStep", "不需要另行确认", "No separate confirmation");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.ddlZero", "本次预检：DDL = 0，未创建/替换/刷新任何目标对象，未推进水位或确认源日志。", "This preflight: DDL = 0; no target object was created, replaced or refreshed, and no watermark or source log was advanced or acknowledged.");
        AddW304Pair(catalog, zh, "w3.preflight.createTarget.action", "前往建表确认", "Go to create-target confirmation");
        AddW304Pair(catalog, zh, "w3.preflight.sourceProbe.title", "源端能力探针与 MLOG 序号状态", "Source capability probe and MLOG sequence state");
        AddW304Pair(catalog, zh, "w3.preflight.sourceProbe.hasProbe", "能力探针", "Capability probe");
        AddW304Pair(catalog, zh, "w3.preflight.sourceProbe.probeYes", "适配器提供探针", "Adapter exposes a probe");
        AddW304Pair(catalog, zh, "w3.preflight.sourceProbe.probeNo", "旧适配器无探针", "Legacy adapter has no probe");
        AddW304Pair(catalog, zh, "w3.preflight.sourceProbe.mlogState", "MLOG 序号状态", "MLOG sequence state");
        AddW304Pair(catalog, zh, "w3.preflight.sourceProbe.hint", "已调用能力探针；探针返回未知仍按未知显示，不会被当作已满足。", "The capability probe was called; an unknown answer is still shown as unknown and is never treated as satisfied.");
        AddW304Pair(catalog, zh, "w3.preflight.sourceProbe.legacyHint", "这是没有能力探针的旧适配器：未取得事实，不是探针返回 Unknown，也不能宣称 MLOG 有序可读。", "This legacy adapter has no capability probe: no facts were obtained, it is not a probe that returned Unknown, and MLOG ordered readability cannot be claimed.");
        AddW304Pair(catalog, zh, "w3.preflight.mlog.notApplicable", "不适用（未使用 Oracle MLOG 增量）", "Not applicable (Oracle MLOG incremental is not used)");
        AddW304Pair(catalog, zh, "w3.preflight.mlog.probeNotSupported", "无探针的旧适配器（未取得事实）", "Legacy adapter without a probe (no facts obtained)");
        AddW304Pair(catalog, zh, "w3.preflight.mlog.probeUnknown", "有探针，但返回 Unknown", "Probe exists and returned Unknown");
        AddW304Pair(catalog, zh, "w3.preflight.mlog.observed", "探针已取得 MLOG 事实", "The probe returned MLOG facts");
        AddW304Pair(catalog, zh, "w3.preflight.mlog.blocked", "探针事实指出 MLOG 序号/覆盖阻断", "Probe facts show a blocking MLOG sequence/coverage finding");
        AddW304Pair(catalog, zh, "w3.preflight.mlog.unknown", "MLOG 序号状态未知", "MLOG sequence state is unknown");

        // ---- Additional W3 machine-code messages ----------------------------------------
        AddW304Pair(catalog, zh, "w3.preflight.code.compression_explicit_unsupported", "目标节点已明确不支持所选显式压缩算法，写入在编码/发送前会被阻断。", "Target nodes explicitly do not support the selected explicit compression algorithm; the write is blocked before encoding/sending.");
        AddW304Pair(catalog, zh, "w3.preflight.code.compression_resolution_failed", "无法取得可用的压缩协商结果，写入前预检阻断该操作。", "No usable compression negotiation result could be obtained; the preflight blocks this write operation.");
        AddW304Pair(catalog, zh, "w3.preflight.code.compression_mode_invalid", "配置的压缩模式不是有效值。", "The configured compression mode is not a valid value.");
        AddW304Pair(catalog, zh, "w3.preflight.code.compression_not_negotiated", "运行前未取得已核实的压缩协商结果。", "No verified compression negotiation result exists for the run.");
        AddW304Pair(catalog, zh, "w3.preflight.code.update_column_missing", "配置的增量更新列在源表结构或投影中不存在。", "The configured incremental update column is not present in the source schema or projection.");
        AddW304Pair(catalog, zh, "w3.preflight.next.update_column_missing", "在表配置中选择源表实际存在的更新时间列后再预检，或改用全量快照；不要创建水位或跳过该列。", "Select an existing update-time column in the table configuration and preflight again, or use a full snapshot; do not create a watermark or skip the column.");
        AddW304Pair(catalog, zh, "w3.preflight.code.primary_key_missing", "表配置或源表结构缺少可用于可靠增量与去重的主键或行键。", "The table configuration or source schema lacks a primary key or row key usable for reliable incremental processing and deduplication.");
        AddW304Pair(catalog, zh, "w3.preflight.next.primary_key_missing", "在表配置中指定可验证的显式主键或稳定行键后重新预检。", "Define a verifiable explicit primary key or stable row key in the table configuration, then preflight again.");
        AddW304Pair(catalog, zh, "w3.preflight.code.partition_column_missing", "配置的分区列在源表结构或投影中不存在。", "The configured partition column is not present in the source schema or projection.");
        AddW304Pair(catalog, zh, "w3.preflight.next.partition_column_missing", "选择源表实际存在的分区列或修正分区策略后重新预检。", "Select an existing partition column or correct the partition strategy, then preflight again.");
        AddW304Pair(catalog, zh, "w3.preflight.code.source_schema_changed", "源表结构已与配置或期望结构指纹不一致。", "The source schema has drifted from the configuration or expected schema fingerprint.");
        AddW304Pair(catalog, zh, "w3.preflight.next.source_schema_changed", "核对源表结构变更、列投影与期望指纹后重新预检。", "Review the source schema change, column projection and expected fingerprint, then preflight again.");
        AddW304Pair(catalog, zh, "w3.preflight.code.column_not_found", "配置引用的列在源表结构或投影中不存在。", "A column referenced by the configuration is not present in the source schema or projection.");
        AddW304Pair(catalog, zh, "w3.preflight.next.column_not_found", "在表配置或字段映射中修正不存在的列后重新预检。", "Correct the missing column reference in the table configuration or mapping, then preflight again.");
        AddW304Pair(catalog, zh, "w3.preflight.code.preflight_ready", "没有阻断或未核实的发现。", "There are no blocking or unverified findings.");
        AddW304Pair(catalog, zh, "w3.preflight.next.compression_explicit_unsupported", "改用 None 或目标已核实兼容的压缩算法，或确认自动协商能取得已验证结果。", "Switch to None or a verified-compatible target compression algorithm, or confirm that automatic negotiation yields a verified result.");
        AddW304Pair(catalog, zh, "w3.preflight.next.compression_resolution_failed", "核实目标连接与压缩能力探测后重新预检；不要直接执行写入。", "Verify target connectivity and the compression-capability probe, then preflight again; do not execute the write.");
        AddW304Pair(catalog, zh, "w3.preflight.next.compression_mode_invalid", "修正压缩模式为 Auto 或 Explicit 后重新预检。", "Correct the compression mode to Auto or Explicit and preflight again.");
        AddW304Pair(catalog, zh, "w3.preflight.next.compression_not_negotiated", "重新预检确认已取得压缩协商结果后再执行。", "Preflight again and confirm a compression negotiation result exists before running.");

        // ---- CLI preflight text output ---------------------------------------------------
        AddW304Pair(catalog, zh, "cli.preflight.invalidOp", "[LetheWake] 无效的预检操作 '{0}'；可选: full|inc|scheduled|inspect|heal|rebuild|create-target。", "[LetheWake] Invalid preflight operation '{0}'; choose full|inc|scheduled|inspect|heal|rebuild|create-target.");
        AddW304Pair(catalog, zh, "cli.preflight.invalidTable", "[LetheWake] 表 '{0}' 不在当前配置中。", "[LetheWake] Table '{0}' is not present in the current configuration.");
        AddW304Pair(catalog, zh, "cli.preflight.verdict", "判定: {0} | 可继续: {1}", "Verdict: {0} | Can proceed: {1}");
        AddW304Pair(catalog, zh, "cli.preflight.operation", "操作: {0}", "Operation: {0}");
        AddW304Pair(catalog, zh, "cli.preflight.table", "表: {0} → {1}", "Table: {0} → {1}");
        AddW304Pair(catalog, zh, "cli.preflight.checkedAt", "检查时间: {0}", "Checked at: {0}");
        AddW304Pair(catalog, zh, "cli.preflight.traceId", "追踪 ID: {0}", "Trace ID: {0}");
        AddW304Pair(catalog, zh, "cli.preflight.primary", "主要发现: [{0}] {1}", "Primary finding: [{0}] {1}");
        AddW304Pair(catalog, zh, "cli.preflight.nextStep", "下一步: {0}", "Next step: {0}");
        AddW304Pair(catalog, zh, "cli.preflight.group", "{0} ({1})", "{0} ({1})");
        AddW304Pair(catalog, zh, "cli.preflight.groupEmpty", "（无）", "(none)");
        AddW304Pair(catalog, zh, "cli.preflight.checkLine", "  - [{0}] {1} — {2}", "  - [{0}] {1} — {2}");
        AddW304Pair(catalog, zh, "cli.preflight.checkNext", "      下一步: {0}", "      Next step: {0}");
        AddW304Pair(catalog, zh, "cli.preflight.checkColumns", "      受影响列: {0}", "      Affected columns: {0}");
        AddW304Pair(catalog, zh, "cli.preflight.compression", "压缩: 意图={0} ({1}) → 实际={2} ({3})", "Compression: intent={0} ({1}) → actual={2} ({3})");
        AddW304Pair(catalog, zh, "cli.preflight.compressionDegraded", "  降级: 是 — {0} [{1}]", "  Degraded: yes — {0} [{1}]");
        AddW304Pair(catalog, zh, "cli.preflight.compressionNotDegraded", "  降级: 否", "  Degraded: no");
        AddW304Pair(catalog, zh, "cli.preflight.compressionVerified", "  已核实: {0}（自动能力={1}）", "  Verified: {0} (auto capability={1})");
        AddW304Pair(catalog, zh, "cli.preflight.yes", "是", "yes");
        AddW304Pair(catalog, zh, "cli.preflight.no", "否", "no");
        AddW304Pair(catalog, zh, "cli.preflight.createTarget", "建表: 目标缺失={0} | 需另行有时效确认={1} | 本次 DDL=0", "Create target: targetMissing={0} | separate time-limited confirmation={1} | this preflight DDL=0");
        AddW304Pair(catalog, zh, "cli.preflight.sourceProbe", "源端探针: hasCapabilityProbe={0} | MLOG序号状态={1}", "Source probe: hasCapabilityProbe={0} | MLOG sequence state={1}");
        AddW304Pair(catalog, zh, "cli.preflight.batchSummary", "批量预检: 共 {0} 张表 | 判定={1} | 可继续={2}", "Batch preflight: {0} tables | verdict={1} | canProceed={2}");
    }

    private static void AddW304Pair(
        Dictionary<string, string> catalog,
        bool zh,
        string key,
        string zhValue,
        string enValue)
    {
        catalog.Add(key, zh ? zhValue : enValue);
    }
}
