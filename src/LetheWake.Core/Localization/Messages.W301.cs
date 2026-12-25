namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>W3 common shared copy (module names, outcome labels and generic boundary text).</summary>
    static partial void AddW301Messages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("w3.common.module.preflight", zh ? "执行前检查" : "Preflight");
        catalog.Add("w3.common.module.mapping", zh ? "字段映射" : "Field Mapping");
        catalog.Add("w3.common.module.recovery", zh ? "批次恢复" : "Recovery");
        catalog.Add("w3.common.module.diagnostics", zh ? "运行诊断" : "Run Diagnostics");

        catalog.Add("w3.common.status.ready", zh ? "可执行" : "Ready");
        catalog.Add("w3.common.status.blocked", zh ? "已阻断" : "Blocked");
        catalog.Add("w3.common.status.warning", zh ? "提醒" : "Warning");
        catalog.Add("w3.common.status.unknown", zh ? "未知" : "Unknown");
        catalog.Add("w3.common.status.not_collected", zh ? "未采集" : "Not collected");

        catalog.Add("w3.common.action.preview", zh ? "预览" : "Preview");
        catalog.Add("w3.common.action.recheck", zh ? "重新检查" : "Recheck");
        catalog.Add("w3.common.action.export", zh ? "导出" : "Export");

        catalog.Add("w3.common.error.invalid_request", zh ? "请求参数无效。" : "The request is invalid.");
        catalog.Add("w3.common.error.not_found", zh ? "未找到请求的对象。" : "The requested object was not found.");
        catalog.Add("w3.common.error.conflict", zh
            ? "状态已变化，请刷新后重试。"
            : "The state changed. Refresh and try again.");
        catalog.Add("w3.common.error.forbidden", zh ? "当前操作无权执行。" : "This operation is not permitted.");
        catalog.Add("w3.common.error.internal", zh
            ? "操作失败，请查看运行诊断。"
            : "The operation failed. See run diagnostics.");

        catalog.Add("w3.common.retention.process", zh
            ? "仅本进程内有效，重启后清空。"
            : "In-process only; cleared on restart.");
        catalog.Add("w3.common.boundary.readonly_preview", zh
            ? "预览不会修改任何数据。"
            : "Preview does not modify any data.");
        catalog.Add("w3.common.truncated", zh
            ? "仅显示前 {0} 项，共 {1} 项。"
            : "Showing the first {0} of {1} items.");
    }
}
