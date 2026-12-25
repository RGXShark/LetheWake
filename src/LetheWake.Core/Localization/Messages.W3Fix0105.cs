namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>
    /// W3 Fix01 P0-2 vocabulary: local-write protection, the explicit recovery approval step and
    /// server-verified local operator sessions. Every key exists in both catalogs.
    /// </summary>
    static partial void AddW3Fix0105Messages(Dictionary<string, string> catalog, bool zh)
    {
        AddW3Fix0105Pair(catalog, zh, "w3.fix01.security.localEditorOnly",
            "仅本机管理界面可保存映射。请使用回环地址，通过同源的本机编辑页面重试；当前草稿已保留。",
            "Mapping can only be saved from the local console. Retry from a same-origin local-editor page over the loopback address; your draft is preserved.");

        AddW3Fix0105Pair(catalog, zh, "web.recovery.code.local_editor_only",
            "仅本机管理界面允许该恢复写操作。请使用回环地址，通过同源的本机编辑页面操作。",
            "This recovery write is allowed only from the local console over loopback from a same-origin local-editor page.");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.code.recovery_session_required",
            "需要先建立本机操作会话，请重新签发审批令牌。",
            "A local operator session is required. Issue a new approval token.");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.code.recovery_session_expired",
            "本机操作会话已过期，请重新签发审批令牌。",
            "The local operator session has expired. Issue a new approval token.");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.code.recovery_session_invalid",
            "本机操作会话无效，或会话标识与服务端会话不一致。",
            "The local operator session is invalid or its session id does not match the server-side session.");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.code.recovery_session_mismatch",
            "该审批令牌绑定的是另一个本机操作会话，当前会话不能执行。",
            "This approval token is bound to a different local operator session and cannot execute here.");

        AddW3Fix0105Pair(catalog, zh, "web.recovery.issueApproval",
            "签发审批令牌", "Issue approval token");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.issueApprovalTitle",
            "签发单次审批令牌", "Issue a one-shot approval token");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.issueApprovalQuestion",
            "为批次 {1} 的动作 {0} 签发仅可执行一次的本机审批令牌？令牌会绑定当前本机操作会话与当前证据版本。",
            "Issue a single-use local approval token for action {0} on batch {1}? It is bound to the current local operator session and evidence version.");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.issueApprovalConfirm",
            "签发", "Issue approval");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.issueApprovalRunning",
            "正在签发…", "Issuing…");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.issueApprovalHint",
            "预览只读，不会签发令牌。确认资格后可显式签发单次审批令牌；执行前仍需再次确认。",
            "Preview is read-only and never issues a token. After checking eligibility, explicitly issue a one-shot approval token; a second confirmation is still required before execution.");

        AddW3Fix0105Pair(catalog, zh, "web.recovery.sessionReestablish",
            "请重新签发审批令牌，以建立新的本机操作会话。",
            "Issue a new approval token to establish a fresh local operator session.");
        AddW3Fix0105Pair(catalog, zh, "web.recovery.sessionLocalEditorOnly",
            "仅本机控制台可执行该操作；请通过回环地址并保持同源后重试。",
            "Only the local console can perform this action; retry over loopback from a same-origin page.");
    }

    private static void AddW3Fix0105Pair(
        Dictionary<string, string> catalog,
        bool zh,
        string key,
        string zhValue,
        string enValue)
    {
        catalog.Add(key, zh ? zhValue : enValue);
    }
}
