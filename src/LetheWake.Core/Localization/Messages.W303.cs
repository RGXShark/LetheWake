namespace LetheWake.Core.Localization;

public static partial class Messages
{
    static partial void AddW303Messages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("snapshot.usage", zh
            ? "独立快照用法为 recovery snapshot status|rebuild|refresh|publish|rollback --table <管道> --config <路径> [--expected <当前版本或 none> --generation <候选版本> --confirm]。空快照发布需 --allow-empty。"
            : "Use recovery snapshot status|rebuild|refresh|publish|rollback --table <pipeline> --config <path> [--expected <active ID or none> --generation <candidate ID> --confirm]. Empty publication requires --allow-empty.");
        catalog.Add("snapshot.error", zh
            ? "独立快照未确认（{0}）。先用 status 核对当前视图、版本和权限。原管道未被重置。"
            : "Snapshot unconfirmed ({0}). Check the view, generation and permissions with status. The original pipeline has not been reset.");
        catalog.Add("w3.recovery.cli.usage", zh
            ? "用法:\n  lethewake recovery list   --config <路径> [--table <表>] [--pipeline-id <id>] [--status all|verified|pending|unknown|conflict|failed] [--page <n>] [--page-size <1..100>] [--q <文本>] [--json]\n  lethewake recovery detail --config <路径> --label <完整标签> [--json]\n  lethewake recovery recheck --config <路径> --label <完整标签> [--json]\n  lethewake recovery preview --config <路径> --label <完整标签> [--json]\n  lethewake recovery audit  --config <路径> [--label <完整标签>] [--pipeline-id <id>] [--limit <1..500>] [--json]\n\n退出码: 0 = 成功, 1 = 执行失败, 2 = 参数或配置错误, 130 = 已取消"
            : "Usage:\n  lethewake recovery list   --config <path> [--table <name>] [--pipeline-id <id>] [--status all|verified|pending|unknown|conflict|failed] [--page <n>] [--page-size <1..100>] [--q <text>] [--json]\n  lethewake recovery detail --config <path> --label <full-label> [--json]\n  lethewake recovery recheck --config <path> --label <full-label> [--json]\n  lethewake recovery preview --config <path> --label <full-label> [--json]\n  lethewake recovery audit  --config <path> [--label <full-label>] [--pipeline-id <id>] [--limit <1..500>] [--json]\n\nExit codes: 0 = success, 1 = failed, 2 = invalid arguments/config, 130 = cancelled");
        catalog.Add("w3.recovery.cli.unknown_subcommand", zh ? "未知恢复子命令: {0}" : "Unknown recovery subcommand: {0}");
        catalog.Add("w3.recovery.cli.label_required", zh ? "该恢复子命令需要 --label <完整标签>。" : "This recovery subcommand requires --label <full-label>.");
        catalog.Add("w3.recovery.cli.store_unavailable", zh ? "当前状态库不支持持久恢复审计。" : "The state store does not provide durable recovery audit.");

        catalog.Add("w3.recovery.list.title", zh ? "项目 {0} | 配置版本 {1}" : "Project {0} | config version {1}");
        catalog.Add("w3.recovery.list.counts", zh
            ? "批次总计={0} | 已核验={1} | 待核查={2} | 未知={3} | 冲突={4} | 失败={5} | 已核验行数={6} | 预期行数合计={7}"
            : "Batches={0} | verified={1} | pending={2} | unknown={3} | conflict={4} | failed={5} | verified rows={6} | expected rows={7}");
        catalog.Add("w3.recovery.list.item", zh
            ? "{0} | 表={1} | 结果={2} | 已核验行数={3} | 预期行数={4}"
            : "{0} | table={1} | outcome={2} | verified rows={3} | expected rows={4}");
        catalog.Add("w3.recovery.list.page", zh
            ? "第 {0}/{1} 页 | 本页合计 {2} | 筛选后总数 {3}"
            : "Page {0}/{1} | page size {2} | filtered total {3}");
        catalog.Add("w3.recovery.list.empty", zh ? "当前筛选没有批次。" : "No batches match the current filter.");

        catalog.Add("w3.recovery.detail.title", zh
            ? "{0} | 表={1} | 结果={2} | 本地阶段={3}"
            : "{0} | table={1} | outcome={2} | local stage={3}");
        catalog.Add("w3.recovery.detail.anchor", zh
            ? "Pipeline={0} | Mapping={1} | Target={2} | Digest={3} | 预期行数={4}"
            : "Pipeline={0} | Mapping={1} | Target={2} | Digest={3} | expected rows={4}");
        catalog.Add("w3.recovery.detail.decision", zh
            ? "引擎裁决={0} | 原因={1} | 证据版本={2} | 状态版本={3}"
            : "Engine decision={0} | reason={1} | evidence version={2} | state revision={3}");
        catalog.Add("w3.recovery.detail.timeline", zh
            ? "证据时间线条目数={0} | 首错={1} | 冲突={2}"
            : "Timeline entries={0} | first error={1} | conflict={2}");
        catalog.Add("w3.recovery.detail.availability", zh
            ? "可核查={0} | 可预览替换={1} | 可执行安全动作={2} | 允许动作={3}"
            : "Can recheck={0} | can preview replacement={1} | can execute safe action={2} | allowed actions={3}");
        catalog.Add("w3.recovery.detail.none", zh ? "无" : "none");
        catalog.Add("w3.recovery.detail.action_line", zh
            ? "  [{0}] {1} 远态={2} 行数={3} 事务={4} 首错={5}"
            : "  [{0}] {1} remote={2} rows={3} txn={4} first error={5}");

        catalog.Add("w3.recovery.recheck.done", zh
            ? "核查完成：{0} | 本地副作用={1} | 入账={2} | 重复抑制={3} | 证据版本={4} | 审计={5}"
            : "Recheck finished: {0} | local effect={1} | appended={2} | duplicate suppressed={3} | evidence version={4} | audit={5}");
        catalog.Add("w3.recovery.recheck.failed", zh
            ? "核查未完成：{0} | 保留原结果与首错 | 证据版本={1} | 审计={2}"
            : "Recheck unavailable: {0} | original outcome and first error retained | evidence version={1} | audit={2}");

        catalog.Add("w3.recovery.preview.title", zh
            ? "{0} | 可签发令牌={1} | 原因={2} | 证据版本={3}"
            : "{0} | approval issuable={1} | reason={2} | evidence version={3}");
        catalog.Add("w3.recovery.preview.safe_action", zh
            ? "安全动作={0} | 允许={1} | 原因={2} | 缺失前提={3}"
            : "Safe action={0} | allowed={1} | reason={2} | missing prerequisites={3}");
        catalog.Add("w3.recovery.preview.replacement", zh
            ? "替换预览就绪={0} | 停止原因={1} | 是否执行切换={2}"
            : "Replacement preview ready={0} | stop reasons={1} | executed any switch={2}");
        catalog.Add("w3.recovery.preview.token", zh
            ? "单次审批令牌={0} | 过期={1} | 操作者={2}"
            : "One-shot approval token={0} | expires={1} | operator={2}");
        catalog.Add("w3.recovery.preview.no_token", zh ? "未签发令牌：{0}" : "No approval issued: {0}");
        catalog.Add("w3.recovery.preview.blocked", zh ? "禁止项={0}" : "Prohibitions={0}");

        catalog.Add("w3.recovery.audit.title", zh
            ? "项目 {0} | 最近 {1} 条审计记录"
            : "Project {0} | latest {1} audit records");
        catalog.Add("w3.recovery.audit.item", zh
            ? "{0} | {1} | {2} | {3} | 标签={4} | 操作者={5} | 原因={6}"
            : "{0} | {1} | {2} | {3} | label={4} | operator={5} | reason={6}");
        catalog.Add("w3.recovery.audit.empty", zh ? "暂无恢复审计记录。" : "No recovery audit records.");

        catalog.Add("w3.recovery.error.code", zh ? "操作失败：{0}" : "Operation failed: {0}");
        catalog.Add("w3.recovery.status.verified", zh ? "已核验" : "Verified");
        catalog.Add("w3.recovery.status.pending", zh ? "待核查" : "Pending");
        catalog.Add("w3.recovery.status.unknown", zh ? "未知" : "Unknown");
        catalog.Add("w3.recovery.status.conflict", zh ? "冲突" : "Conflict");
        catalog.Add("w3.recovery.status.failed", zh ? "失败" : "Failed");
    }
}
