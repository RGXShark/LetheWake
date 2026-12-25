namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>
    /// W3 Fix01-06 vocabulary for the unified recovery evidence summary. Evidence-verified and
    /// locally archived are separate concepts, and independent pending operations never join the
    /// batch-review count. Every key exists in both catalogs.
    /// </summary>
    static partial void AddW3Fix0106Messages(Dictionary<string, string> catalog, bool zh)
    {
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.archived",
            "已归档批次", "Archived batches");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.archivedNote",
            "已核验但尚未本地归档：{0} 批", "Verified in evidence, not yet archived locally: {0} batches");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.archivedBadge",
            "已核验未归档 {0} 批", "Verified, not archived: {0} batches");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.operations",
            "待处理操作", "Pending operations");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.operationsNote",
            "独立于批次待核查，不并入待核查批次数。", "Separate from pending-review batches; never added to them.");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.operationsBadge",
            "待处理操作 {0} 项", "{0} pending operations");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.pendingOnlyBadge",
            "待核查 {0} 批", "{0} pending review batches");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.pendingVerifiedBadge",
            "待核查 {0}（已核验 {1}）", "{0} pending review (verified {1})");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.pendingVerifiedRowsBadge",
            "待核查 {0}（已核验 {1}，{2} 行）", "{0} pending review (verified {1}, {2} rows)");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.verifiedRowsBadge",
            "已核验 {0} 批 · {1} 行", "Verified {0} batches · {1} rows");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.verifiedRowsBadgeAtLeast",
            "已核验 {0} 批 · 至少 {1} 行", "Verified {0} batches · at least {1} rows");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.verifiedRowsBadgeUnknown",
            "已核验 {0} 批 · 行数未知", "Verified {0} batches · rows unknown");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.pendingWithUnknown",
            "待核查 {0} 批（含未知 {1}）", "Pending review {0} batches (unknown {1} included)");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.unknownCount",
            "未知 {0} 批（含于待核查）", "Unknown {0} batches (included in pending review)");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.conflictCount",
            "冲突 {0} 批", "Conflict {0} batches");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.failedCount",
            "失败 {0} 批", "Failed {0} batches");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.summary.expectedRowsTotal",
            "预期行数合计 {0}", "Expected rows total {0}");

        AddW3Fix0106Pair(catalog, zh, "web.recovery.legacy.archived",
            "已核验但尚未本地归档 {0} 批", "Verified but not yet archived locally: {0} batches");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.legacy.operations",
            "待处理操作 {0} 项（独立于批次待核查）", "{0} pending operations (separate from batch review)");
        AddW3Fix0106Pair(catalog, zh, "web.recovery.legacy.pendingWithUnknown",
            "待核查批次 {0}（含未知 {1}）", "Pending batches {0} (unknown {1} included)");
    }

    private static void AddW3Fix0106Pair(
        Dictionary<string, string> catalog,
        bool zh,
        string key,
        string zhValue,
        string enValue)
    {
        catalog.Add(key, zh ? zhValue : enValue);
    }
}
