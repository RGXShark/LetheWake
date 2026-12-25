namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>
    /// W3-05 field mapping copy (Web panel + CLI). Keys use only <c>w3.mapping.*</c> outside the
    /// W3-02 owned <c>w3.mapping.code.*</c> / <c>w3.mapping.execution.*</c> prefixes.
    /// zh-CN and en-US entries are added from the same call so key parity is structural.
    /// </summary>
    static partial void AddW305Messages(Dictionary<string, string> catalog, bool zh)
    {
        void Add(string key, string zhText, string enText) => catalog.Add(key, zh ? zhText : enText);

        // ---- Web panel chrome
        Add("w3.mapping.title", "字段映射", "Field mapping");
        Add("w3.mapping.subtitle", "逐列确认精度与目标类型，再生成安全 DDL。", "Confirm precision and target types per column before generating safe DDL.");
        Add("w3.mapping.loading", "正在读取字段结构…", "Loading column metadata…");
        Add("w3.mapping.empty", "该表没有列。", "This table has no columns.");
        Add("w3.mapping.loadFailed", "无法读取字段结构或映射状态。", "Could not load column metadata or mapping state.");
        Add("w3.mapping.retry", "重试", "Retry");
        Add("w3.mapping.refresh", "刷新", "Refresh");
        Add("w3.mapping.reload", "重新读取", "Reload");
        Add("w3.mapping.preview", "预览草稿", "Preview draft");
        Add("w3.mapping.previewing", "预览中…", "Previewing…");
        Add("w3.mapping.save", "保存映射", "Save mapping");
        Add("w3.mapping.saving", "保存中…", "Saving…");
        Add("w3.mapping.saved", "映射已保存", "Mapping saved");
        Add("w3.mapping.savedDetail", "配置版本 {0} · MappingHash {1}", "Config version {0} · MappingHash {1}");
        Add("w3.mapping.unsaved", "有未保存的修改", "Unsaved changes");
        Add("w3.mapping.clean", "草稿与已保存配置一致", "Draft matches the saved configuration");
        Add("w3.mapping.readonly", "当前不可编辑映射（编辑已禁用或配置文件只读）。", "Mapping is read-only (editing is disabled or the configuration file is not writable).");
        Add("w3.mapping.tableLabel", "表", "Table");
        Add("w3.mapping.pipelineLabel", "管道", "Pipeline");
        Add("w3.mapping.versionInfo", "配置 {0} · 目录 {1}", "Config {0} · catalog {1}");
        Add("w3.mapping.columnsCount", "{0} 列", "{0} columns");
        Add("w3.mapping.nativeType", "原始类型", "Native type");
        Add("w3.mapping.canonicalType", "规范类型", "Canonical type");
        Add("w3.mapping.sourcePrecision", "原始精度", "Source precision");
        Add("w3.mapping.sourceScale", "原始标度", "Source scale");
        Add("w3.mapping.maxLength", "最大长度", "Max length");
        Add("w3.mapping.nullable", "可空", "Nullable");
        Add("w3.mapping.notNull", "非空", "Not null");
        Add("w3.mapping.primaryKey", "主键", "Primary key");
        Add("w3.mapping.unstated", "未指定（null）", "Not stated (null)");
        Add("w3.mapping.zero", "0", "0");
        Add("w3.mapping.unstatedHint", "null ≠ 0：源端没有声明该精度/标度。", "null ≠ 0: the source did not state this precision/scale.");
        Add("w3.mapping.status.decided", "已决定", "Decided");
        Add("w3.mapping.status.needs_confirmation", "待确认", "Needs confirmation");
        Add("w3.mapping.status.blocked", "已阻断", "Blocked");
        Add("w3.mapping.ruleSource", "规则来源", "Rule source");
        Add("w3.mapping.rule.NativeMetadata", "源端元数据", "Native metadata");
        Add("w3.mapping.rule.ExplicitConfig", "显式配置", "Explicit configuration");
        Add("w3.mapping.rule.ProviderRule", "提供方规则", "Provider rule");
        Add("w3.mapping.rule.Confirmed", "人工确认", "Operator confirmed");
        Add("w3.mapping.rule.Unspecified", "未指定", "Unspecified");
        Add("w3.mapping.candidate", "候选类型", "Candidate type");
        Add("w3.mapping.decision", "目标类型", "Target type");
        Add("w3.mapping.defaultTarget", "默认策略", "Default policy");
        Add("w3.mapping.blocker", "阻断原因", "Blocker");
        Add("w3.mapping.suggestion", "建议下一步", "Suggested next step");
        Add("w3.mapping.risk", "风险提示", "Risk");
        Add("w3.mapping.risk.lossy", "有损映射：目标类型与源端可证明的无损映射不同，必须显式确认并填写原因。", "Lossy mapping: the target differs from the proven lossless mapping and requires explicit confirmation and a reason.");
        Add("w3.mapping.risk.lossyConfirmed", "有损映射已显式确认。原因：{0}", "Lossy mapping explicitly confirmed. Reason: {0}");
        Add("w3.mapping.risk.none", "未发现风险。", "No risk detected.");
        Add("w3.mapping.confirmLossy", "我确认接受该有损/需确认映射", "I accept this lossy or unconfirmed mapping");
        Add("w3.mapping.reasonLabel", "确认原因（必填）", "Confirmation reason (required)");
        Add("w3.mapping.reasonPlaceholder", "例如：业务已核对值域与小数位", "e.g. value range and fraction digits verified with the business");
        Add("w3.mapping.kindDefault", "默认（不覆盖）", "Default (no override)");
        Add("w3.mapping.kindLabel", "目标类型", "Target type");
        Add("w3.mapping.precisionLabel", "目标精度", "Target precision");
        Add("w3.mapping.scaleLabel", "目标标度", "Target scale");
        Add("w3.mapping.lengthLabel", "目标长度", "Target length");
        Add("w3.mapping.resetDefault", "还原默认", "Reset to default");
        Add("w3.mapping.revertDraft", "撤销修改", "Discard edit");
        Add("w3.mapping.currentOverride", "当前覆盖", "Current override");
        Add("w3.mapping.noOverride", "无覆盖（使用默认策略）", "No override (default policy)");
        Add("w3.mapping.draft", "草稿", "Draft");
        Add("w3.mapping.overrideBadge", "已覆盖", "Overridden");
        Add("w3.mapping.lossyBadge", "有损", "Lossy");
        Add("w3.mapping.invalidDimensions", "请填写有效的 {0}。", "Enter a valid {0}.");
        Add("w3.mapping.decimalRule", "DECIMAL 精度 1–38，标度 0–38，且标度不得大于精度。", "DECIMAL precision 1–38, scale 0–38 and scale must not exceed precision.");
        Add("w3.mapping.varcharRule", "VARCHAR 长度 1–65533。", "VARCHAR length 1–65533.");
        Add("w3.mapping.reasonRequired", "确认覆盖时必须填写原因。", "A reason is required when confirming an override.");
        Add("w3.mapping.confirmRequired", "该列原为待确认/阻断或所选目标为有损映射：请勾选确认并填写原因。", "This column was unconfirmed/blocked or the target is lossy: tick confirmation and provide a reason.");
        Add("w3.mapping.freeSqlHint", "只能选择受限类型并填写数字维度，不接受自由 SQL。", "Only restricted types and numeric dimensions are accepted; free-form SQL is not.");
        Add("w3.mapping.sameAsDefault", "与默认策略相同；可直接使用“还原默认”。", "Same as the default policy; you can use Reset to default.");
        Add("w3.mapping.ddlReady", "可生成 DDL", "DDL ready");
        Add("w3.mapping.ddlBlocked", "DDL 被阻断", "DDL blocked");
        Add("w3.mapping.mappingHash", "MappingHash", "MappingHash");

        // ---- impact summary
        Add("w3.mapping.impact.title", "保存影响", "Save impact");
        Add("w3.mapping.impact.watermark", "已有水位", "Existing watermark");
        Add("w3.mapping.impact.openBatches", "未结批次 {0}", "Open batches {0}");
        Add("w3.mapping.impact.pending", "待办操作 {0}", "Pending operations {0}");
        Add("w3.mapping.impact.hashWillChange", "保存后 MappingHash 将变化", "Saving changes the MappingHash");
        Add("w3.mapping.impact.hashUnchanged", "MappingHash 不变", "MappingHash unchanged");
        Add("w3.mapping.impact.hashLine", "当前 {0} → 预计 {1}", "current {0} → projected {1}");
        Add("w3.mapping.impact.protect", "存在未结批次或待办时，配置保护会拒绝改变映射；请先在原映射下处理。", "With open batches or pending operations the configuration guard refuses a mapping change; resolve them under the current mapping first.");
        Add("w3.mapping.impact.watermarkHint", "已有水位仍绑定旧 MappingHash；改变映射会创建新的映射身份，请先核对影响。", "The existing watermark stays bound to the old MappingHash; changing the mapping creates a new identity, so review the impact first.");
        Add("w3.mapping.impact.none", "没有已保存的进度或未结工作。", "No saved progress or open work.");
        Add("w3.mapping.impact.willShowAfterPreview", "预览草稿后显示预计 MappingHash。", "Preview the draft to see the projected MappingHash.");
        Add("w3.mapping.impact.yes", "是", "Yes");
        Add("w3.mapping.impact.no", "否", "No");

        // ---- preview / changes
        Add("w3.mapping.changes.title", "变更列", "Changed columns");
        Add("w3.mapping.changes.none", "没有列发生变化。", "No columns changed.");
        Add("w3.mapping.changes.column", "列", "Column");
        Add("w3.mapping.changes.before", "当前", "Current");
        Add("w3.mapping.changes.after", "预览", "Preview");
        Add("w3.mapping.changes.status", "状态", "Status");
        Add("w3.mapping.preview.title", "草稿预览（只读）", "Draft preview (read-only)");
        Add("w3.mapping.preview.readonly", "预览不会修改任何数据。", "Preview does not modify any data.");
        Add("w3.mapping.preview.ddlReady", "全部列已决定，可以生成安全 DDL。", "All columns are decided; safe DDL can be generated.");
        Add("w3.mapping.preview.ddlBlocked", "仍有 {0} 个阻断/待确认列，DDL 预览已置空。", "{0} blocked/unconfirmed columns remain; the DDL preview is withheld.");
        Add("w3.mapping.preview.ddlLabel", "DDL 预览", "DDL preview");
        Add("w3.mapping.preview.ddlEmpty", "（尚无可执行的 DDL）", "(no executable DDL yet)");
        Add("w3.mapping.preview.stale", "草稿已变化，请重新预览。", "The draft changed; preview again.");
        Add("w3.mapping.preview.notRun", "尚未预览当前草稿。", "The current draft has not been previewed yet.");
        Add("w3.mapping.blockers.title", "阻断/待确认列", "Blocked or unconfirmed columns");
        Add("w3.mapping.blockers.count", "{0} 个阻断/待确认列", "{0} blocked or unconfirmed columns");
        Add("w3.mapping.preview.resultTitle", "预览结果", "Preview result");

        // ---- conflicts / errors
        Add("w3.mapping.conflict.version", "配置已被其他编辑更新；你的草稿仍然保留。请刷新并合并后再保存。", "The configuration was updated elsewhere; your draft is kept. Refresh and merge before saving.");
        Add("w3.mapping.conflict.catalog", "插件目录已变化；你的草稿仍然保留。请刷新并合并后再保存。", "The plugin catalog changed; your draft is kept. Refresh and merge before saving.");
        Add("w3.mapping.conflict.schema", "源端结构已变化（指纹不一致）；你的草稿仍然保留。请刷新后按新结构合并草稿。", "The source schema changed (fingerprint mismatch); your draft is kept. Refresh to merge it against the new schema.");
        Add("w3.mapping.conflict.refreshMerge", "刷新并保留草稿", "Refresh and keep draft");
        Add("w3.mapping.conflict.refreshDrop", "放弃草稿并刷新", "Discard draft and refresh");
        Add("w3.mapping.conflict.busy", "当前有任务在运行，暂不能保存；草稿已保留，请稍后重试。", "A task is running; saving is unavailable. Your draft is kept; retry later.");
        Add("w3.mapping.conflict.unfinished", "当前映射下存在未结批次或待办，配置保护拒绝本次保存；草稿已保留。", "Unfinished batches or pending work exist under the current mapping; configuration protection refused this save. Your draft is kept.");
        Add("w3.mapping.conflict.editing", "服务端已禁用映射编辑；草稿已保留。", "Mapping editing is disabled by the host; your draft is kept.");
        Add("w3.mapping.error.generic", "映射请求失败。", "The mapping request failed.");
        Add("w3.mapping.error.network", "网络请求失败；草稿仍然保留。", "The network request failed; your draft is still kept.");
        Add("w3.mapping.error.invalidDraft", "部分覆盖无效；草稿已保留，请按详情修正。", "Some overrides are invalid; the draft is kept. Fix the details shown.");
        Add("w3.mapping.error.title", "映射请求失败", "Mapping request failed");
        Add("w3.mapping.error.detail", "详细信息", "Details");
        Add("w3.mapping.info.merged", "已按最新配置刷新；你的草稿已合并保留。", "Refreshed from the latest configuration; your draft was merged and kept.");
        Add("w3.mapping.info.droppedColumns", "以下列的草稿因源端结构中已不存在而被移除：{0}", "Drafts for these columns were removed because they no longer exist in the source schema: {0}");
        Add("w3.mapping.info.draftKept", "草稿已保留。", "Your draft is kept.");
        Add("w3.mapping.info.refreshed", "已读取最新的映射状态。", "The latest mapping state was loaded.");
        Add("w3.mapping.info.refreshedWithDraft", "已读取最新的映射状态，并保留当前草稿。", "The latest mapping state was loaded and your current draft was kept.");
        Add("w3.mapping.preview.clientInvalid", "请先修正草稿中的无效维度再预览。", "Fix the invalid numeric dimensions in the draft before previewing.");
        Add("w3.mapping.save.clientInvalid", "草稿尚未满足保存条件，请按提示修正后再保存。", "The draft is not ready to save; fix the items shown and try again.");
        Add("w3.mapping.drawer.title", "字段映射 · {0}", "Field mapping · {0}");
        Add("w3.mapping.drawer.close", "关闭", "Close");
        Add("w3.mapping.jump.preflight", "查看执行前检查", "Open preflight");
        Add("w3.mapping.jump.recovery", "查看未结批次", "Open open batches");
        Add("w3.mapping.aria.panel", "字段映射面板", "Field mapping panel");
        Add("w3.mapping.aria.drawer", "字段映射抽屉", "Field mapping drawer");
        Add("w3.mapping.aria.close", "关闭字段映射", "Close field mapping");
        Add("w3.mapping.aria.targetType", "目标类型", "Target type");
        Add("w3.mapping.aria.confirmLossy", "确认映射", "Confirm mapping");
        Add("w3.mapping.aria.reason", "确认原因", "Confirmation reason");

        // ---- human explanations for machine codes (w3.mapping.reason.<code>)
        Add("w3.mapping.reason.mapping_unconstrained_number_requires_confirmation", "无约束 NUMBER：元数据无法证明值域，必须人工确认目标类型与原因。", "Unconstrained NUMBER: metadata cannot prove the value domain; confirm a target and a reason.");
        Add("w3.mapping.reason.mapping_unconstrained_integer_digits_unverified", "精度未指定（NUMBER(*,s)）：整数位上限无法证明，必须人工确认。", "Precision is unstated (NUMBER(*,s)): integer digits are unproven; an explicit target and reason are required.");
        Add("w3.mapping.reason.mapping_number_scale_unstated", "标度未声明，不能当作 0；需要确认目标类型。", "Scale was not stated and must not be treated as 0; confirm the target type.");
        Add("w3.mapping.reason.mapping_number_precision_exceeds_limit", "精度超过 Doris DECIMAL 的 38 位上限。", "Precision exceeds the Doris DECIMAL 38-digit limit.");
        Add("w3.mapping.reason.mapping_number_scale_exceeds_limit", "标度超过 Doris 的上限。", "Scale exceeds the Doris limit.");
        Add("w3.mapping.reason.mapping_negative_scale_precision_exceeds_limit", "负标度展宽后的整数位超过 38 位。", "The widened integer digits from a negative scale exceed 38.");
        Add("w3.mapping.reason.mapping_unsupported_native_type", "源端类型不在默认策略内，需要显式目标类型。", "The native type is outside the default policy and needs an explicit target type.");
        Add("w3.mapping.reason.mapping_confirmation_required", "该映射未经证明或为有损映射，必须显式确认并填写原因。", "This mapping is unproven or lossy and requires explicit confirmation with a reason.");
        Add("w3.mapping.reason.mapping_confirmation_reason_required", "确认覆盖必须填写非空原因。", "A confirmed override requires a non-blank reason.");
        Add("w3.mapping.reason.mapping_override_not_confirmed", "覆盖尚未确认，不能作为已决定映射保存。", "The override is not confirmed and cannot be saved as a decided mapping.");
        Add("w3.mapping.reason.mapping_invalid_target_type", "目标类型不在受限白名单内（不接受自由 SQL）。", "The target type is not in the restricted whitelist (free-form SQL is rejected).");
        Add("w3.mapping.reason.mapping_override_target_missing", "覆盖缺少目标类型或有效的数字维度。", "The override has no target type or valid numeric dimensions.");
        Add("w3.mapping.reason.mapping_unknown_override_column", "覆盖引用了源端结构中不存在的列。", "The override names a column that does not exist in the source schema.");
        Add("w3.mapping.reason.mapping_invalid_candidate", "覆盖内容无效。", "The override content is invalid.");
        Add("w3.mapping.reason.mapping_not_decided", "仍有列未决定，不能生成 DDL。", "Some columns are still undecided; DDL cannot be generated.");
        Add("w3.mapping.reason.mapping_duplicate_column", "同一列存在重复覆盖。", "Duplicate overrides exist for one column.");
        Add("w3.mapping.reason.mapping_invalid_decision", "映射决定不完整或与源列不一致。", "The mapping decision is incomplete or does not match the source column.");
        Add("w3.mapping.reason.mapping_ddl_source_semantic_conflict", "目标声明与源语义冲突（有损映射未标记有损）。", "The target declaration conflicts with source semantics (lossy target not marked lossy).");
        Add("w3.mapping.reason.mapping_ddl_target_canonical_mismatch", "目标规范类型与类型文本不一致。", "The target canonical type disagrees with the target text.");
        Add("w3.mapping.reason.mapping_ddl_decision_alignment", "映射决定列表与源列列表未对齐。", "The decision list is not aligned with the schema columns.");
        Add("w3.mapping.reason.mapping_schema_mismatch", "结构指纹与当前源端结构不一致。", "The schema fingerprint no longer matches the current source schema.");
        Add("w3.mapping.reason.mapping_hash_will_change", "保存会改变 MappingHash；请先核对水位与未结工作。", "Saving changes the MappingHash; review watermarks and open work first.");
        Add("w3.mapping.reason.mapping_has_unfinished_work", "存在未结批次或待办，配置保护拒绝本次变更。", "Open batches or pending operations exist; configuration protection refused this change.");
        Add("w3.mapping.reason.mapping_requires_confirmation", "预览中该列仍待确认。", "This column still needs confirmation in the preview.");
        Add("w3.mapping.reason.mapping_blocked", "预览中该列被阻断。", "This column is blocked in the preview.");
        Add("w3.mapping.reason.confirm_explicit_mapping", "填写原因并勾选确认。", "Tick confirmation and provide a reason.");
        Add("w3.mapping.reason.confirm_explicit_lossy_mapping", "确有损映射需勾选确认并填写原因。", "Explicitly confirm the lossy mapping and provide a reason.");
        Add("w3.mapping.reason.provide_explicit_mapping", "为该列选择受限目标类型。", "Choose a restricted target type for this column.");
        Add("w3.mapping.reason.remove_duplicate_overrides", "同一列只能保留一条覆盖。", "Keep exactly one override per column.");
        Add("w3.mapping.reason.schema_fingerprint_changed", "源端结构已变化，请刷新映射后再试。", "The source schema changed; refresh the mapping and try again.");
        Add("w3.mapping.reason.version_precondition_failed", "If-Match（配置版本）或 X-Catalog-Version 与当前状态不一致。", "The If-Match configuration version or X-Catalog-Version does not match the current state.");
        Add("w3.mapping.reason.precondition_required", "有损前置条件头缺失：请携带 If-Match 与 X-Catalog-Version。", "Missing precondition headers: send If-Match and X-Catalog-Version.");
        Add("w3.mapping.reason.a_task_is_running", "有任务正在运行，请等待结束后重试。", "A task is running; retry after it finishes.");
        Add("w3.mapping.reason.mapping_editing_disabled", "当前宿主不允许编辑映射。", "The host does not allow mapping edits.");

        // ---- CLI text
        Add("w3.mapping.cli.usage", "用法：lethewake mapping inspect|preview|apply --config <path> --table <name> [--override <COL=TYPE[:REASON]>] [--reset <COL>] [--confirm] [--json] [--lang <lang>]", "Usage: lethewake mapping inspect|preview|apply --config <path> --table <name> [--override <COL=TYPE[:REASON]>] [--reset <COL>] [--confirm] [--json] [--lang <lang>]");
        Add("w3.mapping.cli.unknownSubcommand", "未知 mapping 子命令：{0}（可用：inspect、preview、apply）。", "Unknown mapping subcommand: {0} (use inspect, preview or apply).");
        Add("w3.mapping.cli.tableRequired", "必须通过 --table 指定且只指定一张表。", "Specify exactly one table with --table.");
        Add("w3.mapping.cli.changesRequired", "apply 至少需要一个 --override 或 --reset 参数。", "apply requires at least one --override or --reset option.");
        Add("w3.mapping.cli.overrideInvalid", "无法解析 --override 值：{0}。格式：COL=TYPE[:REASON]，TYPE 为 DECIMAL(p,s)、BIGINT、INT 或 VARCHAR(n)。", "Cannot parse --override value: {0}. Format: COL=TYPE[:REASON] where TYPE is DECIMAL(p,s), BIGINT, INT or VARCHAR(n).");
        Add("w3.mapping.cli.optionValueRequired", "参数 {0} 缺少值。", "Option {0} requires a value.");
        Add("w3.mapping.cli.unknownOption", "未知参数：{0}。", "Unknown option: {0}.");
        Add("w3.mapping.cli.resetUnknown", "--reset 指定的列不存在：{0}。", "The column named by --reset does not exist: {0}.");
        Add("w3.mapping.cli.describeFailed", "读取源端结构失败：{0}", "Could not describe the source table: {0}");
        Add("w3.mapping.cli.invalid", "覆盖无效：列 {0}，代码 {1}，详情 {2}。", "Invalid override: column {0}, code {1}, detail {2}.");
        Add("w3.mapping.cli.configChanged", "配置文件已被其他进程修改（config_version_conflict）；请重新读取后再应用。", "The configuration file was changed by another process (config_version_conflict); re-read it before applying again.");
        Add("w3.mapping.cli.targetBusy", "目标或表正被占用（target_busy）；配置未修改。", "The target or table is busy (target_busy); configuration was not modified.");
        Add("w3.mapping.cli.unfinished", "当前映射存在未结批次或待办（mapping_has_unfinished_work）；请先在原映射下处理。配置未修改。", "Unfinished batches or pending work exist under the current mapping (mapping_has_unfinished_work); resolve them under the current mapping first. Configuration was not modified.");
        Add("w3.mapping.cli.durableRequired", "需要持久化 SQLite 状态来保护未结工作（durable_state_required）；配置未修改。", "A durable SQLite state store is required to protect unfinished work (durable_state_required); configuration was not modified.");
        Add("w3.mapping.cli.daemonRunning", "检测到外部守护进程正在运行（external_daemon_running）；配置未修改。", "An external daemon is running (external_daemon_running); configuration was not modified.");
        Add("w3.mapping.cli.conflict", "映射保存被拒绝：{0}。配置未修改，草稿可重新预览。", "Mapping save was refused: {0}. Configuration was not modified; the draft can be previewed again.");
        Add("w3.mapping.cli.writeFailed", "写入配置文件失败：{0}", "Could not write the configuration file: {0}");
        Add("w3.mapping.cli.title", "表 {0} · 管道 {1} · 格式 v{2}", "Table {0} · pipeline {1} · format v{2}");
        Add("w3.mapping.cli.meta", "结构 {0} · configVersion {1} · catalogVersion {2}", "Schema {0} · configVersion {1} · catalogVersion {2}");
        Add("w3.mapping.cli.impact", "影响：已有水位={0}，未结批次={1}，待办={2}，MappingHash 变化={3}", "Impact: existingWatermark={0}, openBatches={1}, pending={2}, mappingHashChanges={3}");
        Add("w3.mapping.cli.impactHash", "当前 MappingHash {0} → 预计 {1}", "Current MappingHash {0} → projected {1}");
        Add("w3.mapping.cli.columnsTitle", "列（{0}）：", "Columns ({0}):");
        Add("w3.mapping.cli.column", "  {0} [{1}] 原始={2} 精度={3} 标度={4} → {5} 来源={6} 有损={7}{8}", "  {0} [{1}] native={2} precision={3} scale={4} → {5} source={6} lossy={7}{8}");
        Add("w3.mapping.cli.columnDetail", "  {0} 代码={1} 建议={2}", "  {0} code={1} suggestion={2}");
        Add("w3.mapping.cli.defaultWord", "默认", "default");
        Add("w3.mapping.cli.blockersTitle", "阻断/待确认列（{0}）：", "Blocked/unconfirmed columns ({0}):");
        Add("w3.mapping.cli.blocker", "  {0} [{1}] 阻断={2} 原因={3} 建议={4}", "  {0} [{1}] blocker={2} reason={3} suggestion={4}");
        Add("w3.mapping.cli.noBlockers", "没有阻断/待确认列。", "No blocked or unconfirmed columns.");
        Add("w3.mapping.cli.changesTitle", "变更列（{0}）：", "Changed columns ({0}):");
        Add("w3.mapping.cli.changesNone", "没有列发生变化。", "No columns changed.");
        Add("w3.mapping.cli.change", "  {0}: {1} [{2}] → {3} [{4}] 有损={5} 警告={6} 阻断={7}", "  {0}: {1} [{2}] → {3} [{4}] lossy={5} warning={6} blocker={7}");
        Add("w3.mapping.cli.ddlReady", "DDL 就绪：是", "DDL ready: yes");
        Add("w3.mapping.cli.ddlBlocked", "DDL 就绪：否（尚有 {0} 个阻断/待确认列）", "DDL ready: no ({0} blocked or unconfirmed columns remain)");
        Add("w3.mapping.cli.ddlTitle", "DDL 预览：", "DDL preview:");
        Add("w3.mapping.cli.ddlEmpty", "（无可执行 DDL）", "(no executable DDL)");
        Add("w3.mapping.cli.saved", "已保存映射：表 {0} · configVersion {1} · mappingHash {2}", "Mapping saved: table {0} · configVersion {1} · mappingHash {2}");
        Add("w3.mapping.cli.inspectTitle", "映射检查完成。", "Mapping inspection complete.");
        Add("w3.mapping.cli.previewTitle", "映射预览完成（只读）。", "Mapping preview complete (read-only).");
        Add("w3.mapping.cli.invalidDraft", "映射草稿未通过校验；配置未修改，请修正后重试。", "The mapping draft failed validation; configuration was not modified. Fix it and retry.");
        Add("w3.mapping.cli.overridesTitle", "已保存覆盖（{0}）：", "Saved overrides ({0}):");
        Add("w3.mapping.cli.overrideEntry", "  {0} => {1} confirmed={2} reason={3}", "  {0} => {1} confirmed={2} reason={3}");
        Add("w3.mapping.cli.overridesNone", "没有已保存的覆盖。", "No saved overrides.");
        Add("w3.mapping.cli.alreadyDefault", "该列已是默认策略，无需额外覆盖。", "The column already follows the default policy; no extra override is needed.");
    }
}
