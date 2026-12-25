namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>
    /// W3-06 console vocabulary. The recovery panel and the shared detail-tab chrome read
    /// web.recovery.* / web.ui.* keys; every key is added for both languages.
    /// </summary>
    static partial void AddW306Messages(Dictionary<string, string> catalog, bool zh)
    {
        // ---- Panel chrome and summary -------------------------------------------------
        AddW306Pair(catalog, zh, "web.recovery.title", "异常批次", "Recovery batches");
        AddW306Pair(catalog, zh, "web.recovery.summaryLabel", "批次摘要", "Batch summary");
        AddW306Pair(catalog, zh, "web.recovery.summary.verified", "已核验批次", "Verified batches");
        AddW306Pair(catalog, zh, "web.recovery.summary.verifiedRows", "已核验行数", "Verified rows");
        AddW306Pair(catalog, zh, "web.recovery.summary.pending", "待核查", "Pending check");
        AddW306Pair(catalog, zh, "web.recovery.summary.unknown", "未知", "Unknown");
        AddW306Pair(catalog, zh, "web.recovery.summary.conflict", "冲突", "Conflict");
        AddW306Pair(catalog, zh, "web.recovery.summary.failed", "失败", "Failed");
        AddW306Pair(catalog, zh, "web.recovery.summary.pendingIncludesUnknown", "含未知", "includes unknown");
        AddW306Pair(catalog, zh, "web.recovery.summary.expected", "预期 {0} 行", "of {0} expected");
        AddW306Pair(catalog, zh, "web.recovery.summary.scopeTotal", "全部批次 {0}", "Total batches {0}");
        AddW306Pair(catalog, zh, "web.recovery.summary.expectedTotal", "预期行数合计 {0}", "Expected rows total {0}");
        AddW306Pair(catalog, zh, "web.recovery.summaryUnavailable", "未取得摘要（不会用零代替）。", "Summary unavailable (zero is never substituted).");
        AddW306Pair(catalog, zh, "web.recovery.meta", "项目 {0} · {1} · 评估于 {2} · 配置 {3}", "Project {0} · {1} · evaluated {2} · config {3}");
        AddW306Pair(catalog, zh, "web.recovery.loading", "正在读取…", "Loading…");
        AddW306Pair(catalog, zh, "web.recovery.refresh", "刷新", "Refresh");
        AddW306Pair(catalog, zh, "web.recovery.retry", "重试", "Retry");
        AddW306Pair(catalog, zh, "web.recovery.empty", "没有符合条件的批次。", "No matching batches.");
        AddW306Pair(catalog, zh, "web.recovery.unavailable", "批次列表不可用。", "The batch list is unavailable.");
        AddW306Pair(catalog, zh, "web.recovery.views", "恢复视图", "Recovery views");
        AddW306Pair(catalog, zh, "web.recovery.tab.batches", "批次台账", "Batch ledger");
        AddW306Pair(catalog, zh, "web.recovery.tab.audit", "审计记录", "Audit log");
        AddW306Pair(catalog, zh, "web.recovery.tab.detail", "批次详情", "Batch detail");
        AddW306Pair(catalog, zh, "web.recovery.detailViews", "详情与审计", "Detail and audit");
        AddW306Pair(catalog, zh, "web.recovery.status.label", "状态筛选", "Status filter");
        AddW306Pair(catalog, zh, "web.recovery.searchLabel", "搜索批次", "Search batches");
        AddW306Pair(catalog, zh, "web.recovery.searchPlaceholder", "标签 / 表 / 管道", "Label, table or pipeline");
        AddW306Pair(catalog, zh, "web.recovery.pageSize", "每页条数", "Rows per page");
        AddW306Pair(catalog, zh, "web.recovery.scope", "范围", "Scope");
        AddW306Pair(catalog, zh, "web.recovery.scope.table", "当前表 {0}", "This table {0}");
        AddW306Pair(catalog, zh, "web.recovery.scope.all", "全部项目批次", "All project batches");
        AddW306Pair(catalog, zh, "web.recovery.caption", "批次台账（服务器分页）", "Batch ledger (server-paged)");
        AddW306Pair(catalog, zh, "web.recovery.col.label", "批次标签（完整）", "Batch label (complete)");
        AddW306Pair(catalog, zh, "web.recovery.col.status", "状态", "Status");
        AddW306Pair(catalog, zh, "web.recovery.col.rows", "行数（预期 / 已加载 / 过滤）", "Rows (expected / loaded / filtered)");
        AddW306Pair(catalog, zh, "web.recovery.col.transaction", "事务 ID", "Transaction ID");
        AddW306Pair(catalog, zh, "web.recovery.col.actions", "操作", "Actions");
        AddW306Pair(catalog, zh, "web.recovery.rows.expected", "预期", "Expected");
        AddW306Pair(catalog, zh, "web.recovery.rows.loaded", "已加载", "Loaded");
        AddW306Pair(catalog, zh, "web.recovery.rows.filtered", "过滤", "Filtered");
        AddW306Pair(catalog, zh, "web.recovery.rows.expectedShort", "行", "rows");

        // ---- Actions, ledger values and their strict missing-value wording ------------
        AddW306Pair(catalog, zh, "web.recovery.detail", "详情", "Details");
        AddW306Pair(catalog, zh, "web.recovery.recheck", "重新核查", "Recheck");
        AddW306Pair(catalog, zh, "web.recovery.recheckShort", "重核", "Recheck");
        AddW306Pair(catalog, zh, "web.recovery.recheckTitle", "重新核查批次", "Recheck batch");
        AddW306Pair(catalog, zh, "web.recovery.recheckNote", "仅追加本地可信证据，不重发 PUT、不推进水位、不刷新下游。", "Appends local trusted evidence only. It does not resend a PUT, advance a watermark or refresh downstream.");
        AddW306Pair(catalog, zh, "web.recovery.recheckNoteShort", "仅追加本地可信证据，不重发 PUT。", "Appends local trusted evidence only; no PUT is resent.");
        AddW306Pair(catalog, zh, "web.recovery.recheckQuestion", "将只读查询远端状态并为标签 {0} 追加本地证据。不会重发 PUT。是否继续？", "This queries the remote state read-only and appends local evidence for label {0}. No PUT is resent. Continue?");
        AddW306Pair(catalog, zh, "web.recovery.recheckRunning", "正在核查…", "Rechecking…");
        AddW306Pair(catalog, zh, "web.recovery.recheckDone", "重新核查：{0}", "Recheck: {0}");
        AddW306Pair(catalog, zh, "web.recovery.recheckResult", "重新核查结果", "Recheck result");
        AddW306Pair(catalog, zh, "web.recovery.plan", "恢复预览", "Recovery preview");
        AddW306Pair(catalog, zh, "web.recovery.previewTitle", "恢复预览", "Recovery preview");
        AddW306Pair(catalog, zh, "web.recovery.planTitle", "恢复预览", "Recovery preview");
        AddW306Pair(catalog, zh, "web.recovery.planNote", "只读预览不会修改任何数据，也不等同于已执行。", "A read-only preview changes no data and is not an execution.");
        AddW306Pair(catalog, zh, "web.recovery.planQuestion", "生成只读恢复预览（标签 {0}）？只有服务端认为存在安全动作时才会签发单次确认令牌。", "Build a read-only recovery preview for label {0}? The server issues a one-shot confirmation token only when it finds a safe action.");
        AddW306Pair(catalog, zh, "web.recovery.previewRunning", "正在生成预览…", "Building preview…");
        AddW306Pair(catalog, zh, "web.recovery.allowed", "允许", "Allowed");
        AddW306Pair(catalog, zh, "web.recovery.blocked", "已阻断", "Blocked");
        AddW306Pair(catalog, zh, "web.recovery.none", "无", "None");
        AddW306Pair(catalog, zh, "web.recovery.yes", "是", "Yes");
        AddW306Pair(catalog, zh, "web.recovery.no", "否", "No");
        AddW306Pair(catalog, zh, "web.recovery.unknown", "未知", "Unknown");
        AddW306Pair(catalog, zh, "web.recovery.notObserved", "未检测", "Not observed");
        AddW306Pair(catalog, zh, "web.recovery.notObservedWhy", "远端或服务端未返回该值，不能当作零。", "The remote or server returned no value; it is not zero.");
        AddW306Pair(catalog, zh, "web.recovery.missing", "缺值", "Missing value");
        AddW306Pair(catalog, zh, "web.recovery.missingWhy", "字段在服务端响应中缺失，不能当作零。", "The field is missing from the server response; it is not zero.");
        AddW306Pair(catalog, zh, "web.recovery.unknownAvailability", "可用性未知（未检测）。", "Availability unknown (not observed).");
        AddW306Pair(catalog, zh, "web.recovery.actionDisabled", "当前不可用：{0}", "Not available: {0}");
        AddW306Pair(catalog, zh, "web.recovery.untrusted", "不受信", "Not trusted");
        AddW306Pair(catalog, zh, "web.recovery.untrustedHint", "批次绑定未通过可信计划校验。", "The batch binding did not pass the trusted-plan check.");
        AddW306Pair(catalog, zh, "web.recovery.labelToggle", "展开或折叠完整标签", "Expand or collapse the complete label");
        AddW306Pair(catalog, zh, "web.recovery.copyLabel", "复制完整标签", "Copy full label");
        AddW306Pair(catalog, zh, "web.recovery.copied", "已复制。", "Copied.");
        AddW306Pair(catalog, zh, "web.recovery.copyFailed", "剪贴板不可用，请手动复制标签。", "Clipboard unavailable; copy the label manually.");
        AddW306Pair(catalog, zh, "web.recovery.noProhibitions", "未返回禁止项。注意：缺少标记不代表允许操作。", "No prohibitions were returned. Note: absence of a flag is not permission.");
        AddW306Pair(catalog, zh, "web.recovery.prohibitionsNote", "禁止项不是权限；只有服务端允许的安全动作才可以执行。", "Prohibitions are not permissions; only the server-allowed safe action may run.");

        // ---- Pager -------------------------------------------------------------------
        AddW306Pair(catalog, zh, "web.recovery.pager.label", "批次分页", "Batch pagination");
        AddW306Pair(catalog, zh, "web.recovery.pager.prev", "上一页", "Previous page");
        AddW306Pair(catalog, zh, "web.recovery.pager.next", "下一页", "Next page");
        AddW306Pair(catalog, zh, "web.recovery.pager.page", "第 {0} / {1} 页", "Page {0} / {1}");
        AddW306Pair(catalog, zh, "web.recovery.pager.info", "第 {0}–{1} 条，筛选后共 {2} 条 · 全部批次 {3}", "Items {0}–{1} of {2} filtered · {3} batches total");
        AddW306Pair(catalog, zh, "web.recovery.pager.unknown", "分页信息未检测。", "Pagination information was not observed.");

        // ---- Failure / reason vocabulary ----------------------------------------------
        AddW306Pair(catalog, zh, "web.recovery.machineCode", "机器码", "Machine code");
        AddW306Pair(catalog, zh, "web.recovery.reason", "原因", "Reason");
        AddW306Pair(catalog, zh, "web.recovery.nextStep", "下一步", "Next step");
        AddW306Pair(catalog, zh, "web.recovery.noReasonCode", "服务端未提供原因码。", "The server supplied no reason code.");
        AddW306Pair(catalog, zh, "web.recovery.unknownReason", "控制台未收录机器码 {0} 的本地化解释，请以机器码为准。", "The console has no localized explanation for machine code {0}; treat the machine code as authoritative.");
        AddW306Pair(catalog, zh, "web.recovery.actionFailed", "操作失败", "Operation failed");
        AddW306Pair(catalog, zh, "web.recovery.loadFailed", "读取批次失败", "Could not load batches");
        AddW306Pair(catalog, zh, "web.recovery.detailFailed", "读取批次详情失败", "Could not load the batch detail");
        AddW306Pair(catalog, zh, "web.recovery.auditFailed", "读取审计记录失败", "Could not load audit records");
        AddW306Pair(catalog, zh, "web.recovery.nextNewPreview", "刷新批次详情并重新生成恢复预览，取得新的单次确认令牌后再执行。", "Refresh the batch detail, build a new recovery preview and only then execute with the new one-shot token.");
        AddW306Pair(catalog, zh, "web.recovery.nextRefresh", "刷新批次详情并核对最新证据后再操作。", "Refresh the batch detail and review the latest evidence before acting.");
        AddW306Pair(catalog, zh, "web.recovery.nextPermissions", "确认当前会话允许编辑且操作者标识可靠后重试。", "Confirm this session may edit and the operator identity is reliable, then retry.");
        AddW306Pair(catalog, zh, "web.recovery.nextReload", "重新加载批次列表，确认该批次仍然存在。", "Reload the batch list and confirm the batch still exists.");
        AddW306Pair(catalog, zh, "web.recovery.nextStorage", "检查状态存储与审计存储是否可用。", "Check that the state and audit stores are available.");
        AddW306Pair(catalog, zh, "web.recovery.nextRequest", "修正请求中的字段后重试。", "Correct the request fields and retry.");
        AddW306Pair(catalog, zh, "web.recovery.nextGeneric", "按机器码修正后重试；如仍失败，请查看运行诊断。", "Address the machine code and retry; if it still fails, see run diagnostics.");

        // ---- Batch detail, identity, availability and evidence -----------------------
        AddW306Pair(catalog, zh, "web.recovery.detailTitle", "异常批次详情", "Batch detail");
        AddW306Pair(catalog, zh, "web.recovery.detailHint", "只读查看批次证据；任何写入只会在你明确确认操作后发生。", "Batch evidence is read-only here; any write happens only after you explicitly confirm an operation.");
        AddW306Pair(catalog, zh, "web.recovery.detailLoading", "正在读取批次详情…", "Loading batch detail…");
        AddW306Pair(catalog, zh, "web.recovery.detailNotFound", "未找到该完整标签的批次（可能需要刷新列表）。", "No batch has this complete label (refresh the list).");
        AddW306Pair(catalog, zh, "web.recovery.firstErrorTitle", "首错（保留）", "First error (preserved)");
        AddW306Pair(catalog, zh, "web.recovery.firstErrorHint", "最先记录的错误引用单独保留；后续成功或补查不会覆盖它。", "The first recorded error reference is kept separately; later successes or rechecks never overwrite it.");
        AddW306Pair(catalog, zh, "web.recovery.badge.firstError", "首错", "First error");
        AddW306Pair(catalog, zh, "web.recovery.badge.conflict", "冲突证据", "Conflicting evidence");
        AddW306Pair(catalog, zh, "web.recovery.badge.legacy", "旧证据", "Legacy evidence");
        AddW306Pair(catalog, zh, "web.recovery.identity", "批次身份", "Batch identity");
        AddW306Pair(catalog, zh, "web.recovery.availability", "操作可用性", "Operation availability");
        AddW306Pair(catalog, zh, "web.recovery.availability.recheck", "重新核查", "Recheck");
        AddW306Pair(catalog, zh, "web.recovery.availability.preview", "恢复预览", "Recovery preview");
        AddW306Pair(catalog, zh, "web.recovery.availability.execute", "受控执行", "Controlled execution");
        AddW306Pair(catalog, zh, "web.recovery.identity.project", "项目", "Project");
        AddW306Pair(catalog, zh, "web.recovery.identity.pipeline", "管道 ID", "Pipeline ID");
        AddW306Pair(catalog, zh, "web.recovery.identity.table", "表", "Table");
        AddW306Pair(catalog, zh, "web.recovery.identity.mappingHash", "映射指纹", "Mapping fingerprint");
        AddW306Pair(catalog, zh, "web.recovery.identity.targetKey", "目标键", "Target key");
        AddW306Pair(catalog, zh, "web.recovery.identity.target", "目标", "Target");
        AddW306Pair(catalog, zh, "web.recovery.identity.label", "批次标签", "Batch label");
        AddW306Pair(catalog, zh, "web.recovery.identity.digest", "摘要", "Digest");
        AddW306Pair(catalog, zh, "web.recovery.identity.range", "批次范围", "Batch range");
        AddW306Pair(catalog, zh, "web.recovery.identity.expectedRows", "预期行数", "Expected rows");
        AddW306Pair(catalog, zh, "web.recovery.identity.confirmedRows", "已确认行数", "Confirmed rows");
        AddW306Pair(catalog, zh, "web.recovery.identity.localStage", "本地阶段", "Local stage");
        AddW306Pair(catalog, zh, "web.recovery.identity.outcome", "判定", "Outcome");
        AddW306Pair(catalog, zh, "web.recovery.identity.trusted", "可信绑定", "Trusted binding");
        AddW306Pair(catalog, zh, "web.recovery.identity.trusted.yes", "可信绑定", "Trusted binding");
        AddW306Pair(catalog, zh, "web.recovery.identity.trusted.no", "不受信", "Not trusted");
        AddW306Pair(catalog, zh, "web.recovery.identity.bindingWarning", "绑定警告", "Binding warning");
        AddW306Pair(catalog, zh, "web.recovery.identity.reasonCode", "原因码", "Reason code");
        AddW306Pair(catalog, zh, "web.recovery.identity.configVersion", "配置版本", "Config version");
        AddW306Pair(catalog, zh, "web.recovery.identity.evidenceVersion", "证据版本", "Evidence version");
        AddW306Pair(catalog, zh, "web.recovery.identity.evidenceStateVersion", "证据状态版本", "Evidence state version");
        AddW306Pair(catalog, zh, "web.recovery.identity.attempt", "尝试 / 下次尝试", "Attempt / next attempt");
        AddW306Pair(catalog, zh, "web.recovery.identity.evidenceCount", "证据数 · 旧证据数", "Evidence count · legacy count");
        AddW306Pair(catalog, zh, "web.recovery.evidenceTitle", "证据时间线", "Evidence timeline");
        AddW306Pair(catalog, zh, "web.recovery.evidenceCount", "{0} 条证据", "{0} evidence records");
        AddW306Pair(catalog, zh, "web.recovery.evidenceEmpty", "没有证据记录。", "No evidence records.");
        AddW306Pair(catalog, zh, "web.recovery.evidence.attempt", "尝试", "Attempt");
        AddW306Pair(catalog, zh, "web.recovery.evidence.digest", "批次摘要", "Digest");
        AddW306Pair(catalog, zh, "web.recovery.evidence.firstErrorRef", "首错引用", "First error reference");
        AddW306Pair(catalog, zh, "web.recovery.evidence.remoteState", "远端状态", "Remote state");
        AddW306Pair(catalog, zh, "web.recovery.evidence.rows", "观测行数（已加载 / 过滤 / 总数 / 未选）", "Observed rows (loaded / filtered / total / unselected)");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source", "来源", "Source");
        AddW306Pair(catalog, zh, "web.recovery.evidence.transaction", "事务 ID", "Transaction ID");
        AddW306Pair(catalog, zh, "web.recovery.prohibitions", "禁止项", "Prohibitions");

        // ---- Results, previews and one-shot approval ---------------------------------
        AddW306Pair(catalog, zh, "web.recovery.reasonCode", "原因码", "Reason code");
        AddW306Pair(catalog, zh, "web.recovery.localEffect", "本地影响", "Local effect");
        AddW306Pair(catalog, zh, "web.recovery.evidenceAppended", "已追加证据", "Evidence appended");
        AddW306Pair(catalog, zh, "web.recovery.duplicateSuppressed", "重复已抑制", "Duplicate suppressed");
        AddW306Pair(catalog, zh, "web.recovery.remoteState", "远端状态", "Remote state");
        AddW306Pair(catalog, zh, "web.recovery.observedRows", "观测行数", "Observed rows");
        AddW306Pair(catalog, zh, "web.recovery.evidenceVersion", "证据版本", "Evidence version");
        AddW306Pair(catalog, zh, "web.recovery.action", "动作", "Action");
        AddW306Pair(catalog, zh, "web.recovery.tokenConsumed", "令牌已消费", "Token consumed");
        AddW306Pair(catalog, zh, "web.recovery.operator", "操作者", "Operator");
        AddW306Pair(catalog, zh, "web.recovery.executionResult", "执行结果", "Execution result");
        AddW306Pair(catalog, zh, "web.recovery.field.executed", "已执行", "Executed");
        AddW306Pair(catalog, zh, "web.recovery.field.applied", "已应用", "Applied");
        AddW306Pair(catalog, zh, "web.recovery.safeAction", "安全动作", "Safe action");
        AddW306Pair(catalog, zh, "web.recovery.stopPoint", "安全停点", "Safe stop point");
        AddW306Pair(catalog, zh, "web.recovery.executedAnySwitch", "已执行任何切换", "Any switch executed");
        AddW306Pair(catalog, zh, "web.recovery.missingPrerequisites", "前置缺失项", "Missing prerequisites");
        AddW306Pair(catalog, zh, "web.recovery.prerequisites", "前置条件（{0} 项）", "Prerequisites ({0})");
        AddW306Pair(catalog, zh, "web.recovery.prerequisitesMet", "没有缺失的前置条件。", "No prerequisite is missing.");
        AddW306Pair(catalog, zh, "web.recovery.previewReady", "预览可用", "Preview ready");
        AddW306Pair(catalog, zh, "web.recovery.previewReason", "预览原因码", "Preview reason code");
        AddW306Pair(catalog, zh, "web.recovery.stopReasons", "停点原因", "Stop reasons");
        AddW306Pair(catalog, zh, "web.recovery.affectedLabels", "受影响批次", "Affected labels");
        AddW306Pair(catalog, zh, "web.recovery.previewSteps", "预览步骤", "Preview steps");
        AddW306Pair(catalog, zh, "web.recovery.approval", "单次确认", "One-shot confirmation");
        AddW306Pair(catalog, zh, "web.recovery.approvalIssued", "已签发单次确认令牌（仅保存在本页内存中）。", "A one-shot confirmation token was issued (kept in this page's memory only).");
        AddW306Pair(catalog, zh, "web.recovery.approvalNotIssued", "未签发确认令牌。", "No confirmation token was issued.");
        AddW306Pair(catalog, zh, "web.recovery.approvalHint", "确认令牌由服务端绑定本批次、配置、映射、证据版本、操作者与期限，只能使用一次。", "The server binds the token to this batch, config, mapping, evidence version, operator and expiry. It can be used once.");
        AddW306Pair(catalog, zh, "web.recovery.approvalAction", "批准动作", "Approved action");
        AddW306Pair(catalog, zh, "web.recovery.approvalExpires", "有效至", "Valid until");
        AddW306Pair(catalog, zh, "web.recovery.execute", "确认并执行（单次）", "Confirm and execute (one-shot)");
        AddW306Pair(catalog, zh, "web.recovery.executing", "正在执行…", "Executing…");
        AddW306Pair(catalog, zh, "web.recovery.executeTitle", "单次确认执行", "One-shot execution");
        AddW306Pair(catalog, zh, "web.recovery.executeConfirm", "确认执行", "Confirm execution");
        AddW306Pair(catalog, zh, "web.recovery.executeQuestion", "将执行服务端允许的安全动作 '{0}'（标签 {1}）。令牌只能使用一次，且只会对账本地收尾证据，不会重发 PUT 或切换分区。是否继续？", "This runs the server-allowed safe action '{0}' for label {1}. The token is single-use; it only reconciles local closing evidence and never resends a PUT or switches partitions. Continue?");
        AddW306Pair(catalog, zh, "web.recovery.executed", "执行结果：{0}", "Execution result: {0}");
        AddW306Pair(catalog, zh, "web.recovery.newPreviewRequired", "令牌已过期、已消费或状态已变化。如需再次执行，请刷新详情并重新生成预览。", "The token expired, was consumed or the state changed. To execute again, refresh the detail and build a new preview.");

        // ---- Audit tab ----------------------------------------------------------------
        AddW306Pair(catalog, zh, "web.recovery.auditId", "审计记录 ID", "Audit ID");
        AddW306Pair(catalog, zh, "web.recovery.auditEmpty", "没有审计记录。", "No audit records.");
        AddW306Pair(catalog, zh, "web.recovery.auditUnavailable", "审计存储不可用：{0}", "Audit store unavailable: {0}");
        AddW306Pair(catalog, zh, "web.recovery.auditCount", "共 {0} 条审计记录", "{0} audit records");
        AddW306Pair(catalog, zh, "web.recovery.audit.labelFilter", "批次标签筛选", "Batch label filter");
        AddW306Pair(catalog, zh, "web.recovery.audit.filter", "筛选", "Filter");
        AddW306Pair(catalog, zh, "web.recovery.audit.clear", "清除", "Clear");

        // ---- Status, stage, outcome, evidence stage and source values ----------------
        AddW306Pair(catalog, zh, "web.recovery.status.all", "全部", "All");
        AddW306Pair(catalog, zh, "web.recovery.status.verified", "已核验", "Verified");
        AddW306Pair(catalog, zh, "web.recovery.status.pending", "待核查", "Pending");
        AddW306Pair(catalog, zh, "web.recovery.status.unknown", "未知", "Unknown");
        AddW306Pair(catalog, zh, "web.recovery.status.conflict", "冲突", "Conflict");
        AddW306Pair(catalog, zh, "web.recovery.status.failed", "失败", "Failed");
        AddW306Pair(catalog, zh, "web.recovery.stage.Prepared", "已准备", "Prepared");
        AddW306Pair(catalog, zh, "web.recovery.stage.Dispatched", "已派发", "Dispatched");
        AddW306Pair(catalog, zh, "web.recovery.stage.Verified", "已核验", "Verified");
        AddW306Pair(catalog, zh, "web.recovery.stage.Failed", "失败", "Failed");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Unknown", "未知", "Unknown");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Verified", "已核验", "Verified");
        AddW306Pair(catalog, zh, "web.recovery.outcome.VisibleCountsMissing", "VISIBLE 但缺行数", "VISIBLE with missing row counts");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Committed", "已提交，待可见", "Committed, not yet visible");
        AddW306Pair(catalog, zh, "web.recovery.outcome.InPreparation", "准备中", "In preparation");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Aborted", "已中止", "Aborted");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Failed", "失败", "Failed");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Conflict", "冲突", "Conflict");
        AddW306Pair(catalog, zh, "web.recovery.outcome.LegacyUnverified", "旧证据未核验", "Legacy evidence unverified");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Invalid", "证据无效", "Invalid evidence");
        AddW306Pair(catalog, zh, "web.recovery.outcome.PreparedNotSent", "已准备未发送", "Prepared, not sent");
        AddW306Pair(catalog, zh, "web.recovery.outcome.DispatchedUnverified", "已派发未判定", "Dispatched, unresolved");
        AddW306Pair(catalog, zh, "web.recovery.outcome.Superseded", "已替代", "Superseded");
        AddW306Pair(catalog, zh, "web.recovery.outcome.CountMismatch", "行数不一致", "Row count mismatch");
        AddW306Pair(catalog, zh, "web.recovery.evidence.stage.Unspecified", "未指定", "Unspecified");
        AddW306Pair(catalog, zh, "web.recovery.evidence.stage.Observed", "已观测", "Observed");
        AddW306Pair(catalog, zh, "web.recovery.evidence.stage.Verified", "已核验", "Verified");
        AddW306Pair(catalog, zh, "web.recovery.evidence.stage.Failed", "失败", "Failed");
        AddW306Pair(catalog, zh, "web.recovery.evidence.stage.Conflict", "冲突", "Conflict");
        AddW306Pair(catalog, zh, "web.recovery.evidence.stage.Superseded", "已替代", "Superseded");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.Unknown", "未知", "Unknown");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.LocalJournal", "本地日志", "Local journal");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.PutResponse", "PUT 响应", "PUT response");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.LoadStateQuery", "加载状态查询", "Load state query");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.TransactionQuery", "事务查询", "Transaction query");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.StreamLoadHistoryQuery", "Stream Load 历史查询", "Stream Load history query");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.PluginReceipt", "插件回执", "Plugin receipt");
        AddW306Pair(catalog, zh, "web.recovery.evidence.source.ManualAttestation", "人工核验", "Manual attestation");
        AddW306Pair(catalog, zh, "web.recovery.audit.outcome.applied", "已应用", "Applied");
        AddW306Pair(catalog, zh, "web.recovery.audit.outcome.denied", "已拒绝", "Denied");
        AddW306Pair(catalog, zh, "web.recovery.audit.outcome.duplicate", "重复", "Duplicate");
        AddW306Pair(catalog, zh, "web.recovery.audit.outcome.recorded", "已记录", "Recorded");

        // ---- Prohibition names --------------------------------------------------------
        AddW306Pair(catalog, zh, "web.recovery.prohibition.Resend", "禁止重发", "No resend");
        AddW306Pair(catalog, zh, "web.recovery.prohibition.AdvanceWatermark", "禁止推进水位", "No watermark advance");
        AddW306Pair(catalog, zh, "web.recovery.prohibition.AcknowledgeSourceLog", "禁止确认源日志", "No source-log acknowledgement");
        AddW306Pair(catalog, zh, "web.recovery.prohibition.PurgeSourceLog", "禁止清理源日志", "No source-log purge");
        AddW306Pair(catalog, zh, "web.recovery.prohibition.RefreshDownstream", "禁止刷新下游", "No downstream refresh");
        AddW306Pair(catalog, zh, "web.recovery.prohibition.ReplaceTargetPartition", "禁止替换目标分区", "No target-partition replacement");
        AddW306Pair(catalog, zh, "web.recovery.prohibition.DeleteEvidence", "禁止删除证据", "No evidence deletion");
        AddW306Pair(catalog, zh, "web.recovery.prohibition.ForceSuccess", "禁止强制成功", "No forced success");

        // ---- Safe-action prerequisites ------------------------------------------------
        AddW306Pair(catalog, zh, "web.recovery.prereq.review_store_available", "批次台账存储可用", "Review ledger store available");
        AddW306Pair(catalog, zh, "web.recovery.prereq.audit_store_available", "审计存储可用", "Audit store available");
        AddW306Pair(catalog, zh, "web.recovery.prereq.local_reconciliation_store_available", "本地对账存储可用", "Local reconciliation store available");
        AddW306Pair(catalog, zh, "web.recovery.prereq.trusted_binding", "批次绑定可信", "Trusted batch binding");
        AddW306Pair(catalog, zh, "web.recovery.prereq.current_plan_binding", "与当前计划绑定一致", "Matches the current plan binding");
        AddW306Pair(catalog, zh, "web.recovery.prereq.verified_evidence", "证据已全部核验", "Evidence fully verified");
        AddW306Pair(catalog, zh, "web.recovery.prereq.engine_commit_progress_decision", "引擎裁决允许提交进度", "Engine decision allows committing progress");
        AddW306Pair(catalog, zh, "web.recovery.prereq.local_stage_requires_reconciliation", "本地阶段需要收尾对账", "Local stage needs closing reconciliation");
        AddW306Pair(catalog, zh, "web.recovery.prereq.project_ledger_clear", "项目无其他未结批次", "Project ledger clear of unresolved batches");
        AddW306Pair(catalog, zh, "web.recovery.prereq.no_pending_operations", "无同管线待处理操作", "No pending operation for this pipeline");
        AddW306Pair(catalog, zh, "web.recovery.prereq.no_incompatible_work", "无不兼容的未结工作", "No incompatible unfinished work");
        AddW306Pair(catalog, zh, "web.recovery.prereq.no_conflicting_prohibitions", "无冲突禁止项", "No conflicting prohibitions");
        AddW306Pair(catalog, zh, "web.recovery.prereq.editing_enabled", "当前会话允许编辑", "Editing enabled in this session");
        AddW306Pair(catalog, zh, "web.recovery.prereq.reliable_operator", "操作者标识可靠", "Reliable operator identity");

        // ---- Preview stop reasons -----------------------------------------------------
        AddW306Pair(catalog, zh, "web.recovery.stop.old_writers_not_isolated", "旧写入者未隔离", "Old writers are not isolated");
        AddW306Pair(catalog, zh, "web.recovery.stop.source_boundary_unproven", "源边界未证实", "Source boundary not proven");
        AddW306Pair(catalog, zh, "web.recovery.stop.target_identity_unproven", "目标身份未证实", "Target identity not proven");
        AddW306Pair(catalog, zh, "web.recovery.stop.trusted_binding_unavailable", "可信绑定不可用", "Trusted binding unavailable");

        // ---- Recovery machine reasons (the machine code stays visible next to these) -
        AddW306Pair(catalog, zh, "web.recovery.reason.acknowledge_verified_batch_available", "已核验，可对账本地收尾进度（受控安全动作）", "Verified; local closing progress may be reconciled (controlled safe action)");
        AddW306Pair(catalog, zh, "web.recovery.reason.batch_verified", "该批次证据已核验通过", "The batch evidence passed verification");
        AddW306Pair(catalog, zh, "web.recovery.reason.acknowledged_verified_batch", "已核验批次的本地进度已对账", "Local progress for the verified batch was reconciled");
        AddW306Pair(catalog, zh, "web.recovery.reason.batch_not_verified", "证据尚未全部核验通过", "The evidence is not fully verified yet");
        AddW306Pair(catalog, zh, "web.recovery.reason.batch_already_locally_verified", "本地阶段已是已核验，无需再对账", "The local stage is already verified; no further reconciliation is needed");
        AddW306Pair(catalog, zh, "web.recovery.reason.local_stage_not_reconcilable", "本地阶段不适用该安全动作", "The local stage does not support this safe action");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_commit_progress_not_authorized", "当前裁决不允许提交进度", "The current decision does not permit committing progress");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_binding_mismatch", "批次绑定与当前可信计划不一致", "The batch binding differs from the current trusted plan");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_target_mismatch", "目标身份与当前配置不一致", "The target identity differs from the current configuration");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_trusted_target_unavailable", "无法取得可信目标", "The trusted target is unavailable");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_unresolved_batches", "项目仍有未结批次", "The project still has unresolved batches");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_pending_operation_conflict", "存在同管线的待处理操作", "A pending operation exists for this pipeline");
        AddW306Pair(catalog, zh, "web.recovery.reason.mapping_has_unfinished_work", "映射变更前仍有未结工作", "Unfinished work predates the mapping change");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_prohibition_conflict", "裁决包含与安全动作冲突的禁止项", "The decision contains a prohibition conflicting with the safe action");
        AddW306Pair(catalog, zh, "web.recovery.reason.editing_disabled", "当前会话不允许编辑", "Editing is disabled in this session");
        AddW306Pair(catalog, zh, "web.recovery.reason.operator_required", "缺少可靠的操作者标识", "A reliable operator identity is required");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_review_store_unavailable", "批次台账存储不可用", "The batch review store is unavailable");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_audit_unavailable", "审计存储不可用", "The audit store is unavailable");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_reconciliation_store_unavailable", "本地对账存储不可用", "The local reconciliation store is unavailable");
        AddW306Pair(catalog, zh, "web.recovery.reason.controlled_recovery_blocked", "受控恢复预览已被阻断", "The controlled recovery preview is blocked");
        AddW306Pair(catalog, zh, "web.recovery.reason.controlled_recovery_preview_ready", "受控恢复预览可用（不等同于已执行）", "The controlled recovery preview is ready (not executed)");
        AddW306Pair(catalog, zh, "web.recovery.reason.recheck_evidence_appended", "已追加新的本地证据", "New local evidence was appended");
        AddW306Pair(catalog, zh, "web.recovery.reason.recheck_duplicate_suppressed", "相同证据已存在，未重复入账", "The same evidence already exists; nothing was recorded twice");
        AddW306Pair(catalog, zh, "web.recovery.reason.recheck_available", "可执行只读重新核查", "Read-only recheck is available");
        AddW306Pair(catalog, zh, "web.recovery.reason.readonly_target_query_failed_no_evidence_appended", "只读远端查询失败，未追加证据", "The read-only remote query failed; no evidence was appended");
        AddW306Pair(catalog, zh, "web.recovery.reason.readonly_query_result_not_identity_trusted", "远端结果未通过身份绑定校验", "The remote result did not pass binding validation");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_recheck_not_available", "当前批次不可再次核查", "This batch cannot be rechecked now");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_recheck_decision_unavailable", "当前裁决不授权重新核查", "The current decision does not authorise a recheck");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_readonly_query_failed", "只读查询失败", "The read-only query failed");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_batch_not_found", "未找到该完整标签的批次", "No batch matches this complete label");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_label_ambiguous", "该标签在项目中对应多个批次", "The label identifies more than one batch in this project");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_batch_state_conflict", "批次状态已变化", "The batch state has changed");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_batch_missing", "锁内找不到该批次", "The batch is missing under the lock");
        AddW306Pair(catalog, zh, "web.recovery.reason.config_version_conflict", "配置版本已变化", "The config version has changed");
        AddW306Pair(catalog, zh, "web.recovery.reason.evidence_version_conflict", "证据版本已变化", "The evidence version has changed");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_evidence_or_config_version_conflict", "证据或配置版本已变化", "The evidence or config version has changed");
        AddW306Pair(catalog, zh, "web.recovery.reason.target_busy", "目标正被其他任务占用", "The target is busy with another task");
        AddW306Pair(catalog, zh, "web.recovery.reason.target_lock_unavailable", "无法取得目标锁", "The target lock is unavailable");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_token_expired", "单次确认令牌已过期", "The one-shot confirmation token expired");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_token_invalid", "单次确认令牌无效", "The one-shot confirmation token is invalid");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_token_replayed", "单次确认令牌已被使用", "The one-shot confirmation token was already used");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_operator_mismatch", "操作者与令牌绑定不一致", "The operator differs from the token binding");
        AddW306Pair(catalog, zh, "web.recovery.reason.locked_config_version_changed", "锁内配置版本已变化", "The config version changed under the lock");
        AddW306Pair(catalog, zh, "web.recovery.reason.locked_expectation_changed", "锁内预期已变化", "The expectation changed under the lock");
        AddW306Pair(catalog, zh, "web.recovery.reason.locked_approval_context_changed", "锁内审批上下文已变化", "The approval context changed under the lock");
        AddW306Pair(catalog, zh, "web.recovery.reason.locked_batch_missing", "锁内找不到批次", "The batch is missing under the lock");
        AddW306Pair(catalog, zh, "web.recovery.reason.locked_safe_action_not_allowed", "锁内安全动作已不再允许", "The safe action is no longer allowed under the lock");
        AddW306Pair(catalog, zh, "web.recovery.reason.durable_state_required", "需要可持久化的状态存储", "A durable state store is required");

        // ---- Detail-tab chrome and local (legacy) batch summary ---------------------
        AddW306Pair(catalog, zh, "web.ui.mapping", "字段映射", "Field Mapping");
        AddW306Pair(catalog, zh, "web.ui.recovery", "异常批次", "Recovery");
        AddW306Pair(catalog, zh, "web.ui.preflight", "运行前检查", "Preflight");
        AddW306Pair(catalog, zh, "web.ui.diagnostics", "运行诊断", "Run diagnostics");
        AddW306Pair(catalog, zh, "web.ui.preflightUnavailable", "此服务未提供运行前检查。", "Preflight is not available on this host.");
        AddW306Pair(catalog, zh, "web.ui.preflightCreateHint", "已打开表结构页；请核对 DDL 后使用建表确认。", "The schema tab is open; review the DDL and use the create-target confirmation.");
        AddW306Pair(catalog, zh, "web.ui.preflightNoDirectRun", "该操作没有直接的手动任务入口；请按既有调度或 CLI 流程执行。", "This operation has no direct manual task entry; use the existing schedule or CLI flow.");
        AddW306Pair(catalog, zh, "web.ui.mappingUnavailable", "此宿主未安装字段映射模块。", "The field mapping module is not installed on this host.");
        AddW306Pair(catalog, zh, "web.ui.mappingFailed", "字段映射面板未能加载。", "The field mapping panel could not be loaded.");
        AddW306Pair(catalog, zh, "web.ui.recoveryUnavailable", "此宿主未安装异常批次模块。", "The recovery module is not installed on this host.");
        AddW306Pair(catalog, zh, "web.ui.recoveryFailed", "异常批次面板未能加载。", "The recovery panel could not be loaded.");
        AddW306Pair(catalog, zh, "web.ui.diagnosticsUnavailable", "此宿主未安装运行诊断模块。", "Run diagnostics is not available on this host.");
        AddW306Pair(catalog, zh, "web.ui.verifiedBatches", "已核验 {0} 批", "{0} verified batches");

        AddW306Pair(catalog, zh, "web.recovery.verifiedRowsAtLeast", "至少 {0}", "at least {0}");
        AddW306Pair(catalog, zh, "web.recovery.legacy.verified", "已核验批次 {0} · 已核验行数 {1}", "Verified batches {0} · verified rows {1}");
        AddW306Pair(catalog, zh, "web.recovery.legacy.pending", "待核查批次 {0}", "Pending batches {0}");
        AddW306Pair(catalog, zh, "web.recovery.openPanel", "查看全部异常批次", "Open all recovery batches");

        // ---- Failure codes that are raised directly by the recovery API --------------
        AddW306Pair(catalog, zh, "web.recovery.reason.request_validation_failed", "请求参数校验失败", "The request validation failed");
        AddW306Pair(catalog, zh, "web.recovery.reason.execute_validation_failed", "执行请求校验失败", "The execute request validation failed");
        AddW306Pair(catalog, zh, "web.recovery.reason.approval_validation_failed", "确认令牌校验失败", "The confirmation token validation failed");
        AddW306Pair(catalog, zh, "web.recovery.reason.locked_request_validation_failed", "锁内请求校验失败", "The in-lock request validation failed");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_recheck_store_unavailable", "重新核查所需存储不可用", "The recheck store is unavailable");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_target_receipt_mismatch", "目标回执与批次绑定不一致", "The target receipt differs from the batch binding");
        AddW306Pair(catalog, zh, "web.recovery.reason.recovery_query_source_untrusted", "查询来源不可信", "The query source is not trusted");
        AddW306Pair(catalog, zh, "web.recovery.reason.same_logical_observation_already_present", "相同逻辑证据已存在", "The same logical observation is already present");
    }

    private static void AddW306Pair(
        Dictionary<string, string> catalog,
        bool zh,
        string key,
        string zhValue,
        string enValue)
    {
        catalog.Add(key, zh ? zhValue : enValue);
    }
}
