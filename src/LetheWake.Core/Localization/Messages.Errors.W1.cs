namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>W1-01 / W1 diagnostics: stable machine codes with zh-CN / en-US explanations (key parity enforced).</summary>
    private static void AddW1ErrorMessages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("error.execution_binding_same", zh
            ? "持久化身份与当前配置快照一致。"
            : "The persisted identity matches the current configuration snapshot.");
        catalog.Add("error.execution_binding_pipeline_mismatch", zh
            ? "持久化身份属于另一条管道，不能用当前配置继续。"
            : "The persisted identity belongs to another pipeline; the current configuration cannot continue it.");
        catalog.Add("error.execution_binding_mapping_mismatch", zh
            ? "映射指纹不同（配置、目录或目标已变），旧工作须先核查，禁止当作首写。"
            : "The mapping fingerprint differs (config, directory or target changed). Verify old work before any first write.");
        catalog.Add("error.execution_binding_target_key_mismatch", zh
            ? "目标身份不同，不能把旧批次写入当前目标。"
            : "The target identity differs. Old batches cannot be written to the current target.");
        catalog.Add("error.execution_binding_target_scope_mismatch", zh
            ? "目标实例、库、表或插件范围不同，已阻断自动写入。"
            : "The target instance, database, table or plugin scope differs; automatic writes are blocked.");
        catalog.Add("error.execution_binding_reference_incomplete", zh
            ? "持久化绑定缺少必要字段，须先核查后才能继续。"
            : "The persisted binding lacks required fields; verify it before continuing.");
        catalog.Add("error.execution_binding_reference_format_unsupported", zh
            ? "持久化绑定的格式版本不受支持。"
            : "The persisted binding format version is not supported.");
        catalog.Add("error.execution_binding_legacy_unverified", zh
            ? "旧工作没有映射指纹，须先核查旧证据，不能当作干净首写。"
            : "Legacy work has no mapping fingerprint. Verify the old evidence; it is not a clean first write.");
        catalog.Add("error.execution_binding_detached", zh
            ? "执行绑定未连接到不可变快照，已拒绝使用。"
            : "The execution binding is not attached to an immutable snapshot and was rejected.");
        catalog.Add("error.snapshot_table_missing", zh
            ? "配置快照中没有该名称的表。"
            : "The configuration snapshot has no table with that name.");
        catalog.Add("error.duplicate_table", zh
            ? "配置中存在重复的表名，快照选择不唯一。"
            : "Duplicate table names make snapshot selection ambiguous.");
        catalog.Add("error.compression_explicit", zh
            ? "使用显式配置的压缩，行为与旧版一致。"
            : "Using the explicitly configured compression exactly as before.");
        catalog.Add("error.compression_auto_verified", zh
            ? "压缩能力已核实兼容，可使用协商结果。"
            : "Compression capability is verified compatible; the negotiated result may be used.");
        catalog.Add("error.compression_auto_unsupported", zh
            ? "目标不支持自动压缩，保持外置的显式旧值。"
            : "The target does not support automatic compression; keep the explicit legacy value.");
        catalog.Add("error.compression_auto_unverified", zh
            ? "压缩能力未核实，Auto 已阻断，不得交给压缩器。"
            : "Compression capability is unverified. Auto is blocked and must not reach a compressor.");
        catalog.Add("error.compression_auto_permission_denied", zh
            ? "无权探测压缩能力，Auto 已阻断。"
            : "Permission to probe compression capability is unavailable; Auto is blocked.");
        catalog.Add("error.compression_auto_mixed_capability", zh
            ? "混合节点压缩能力不一致，Auto 已阻断。"
            : "Mixed node capabilities disagree; Auto is blocked.");
        catalog.Add("error.compression_result_invalid", zh
            ? "压缩协商结果无效，已被拒绝。"
            : "The compression negotiation result is invalid and was rejected.");
        catalog.Add("error.source_capability_unobserved", zh
            ? "未取得源能力事实，禁止推进序号或清理源日志。"
            : "No source capability facts were observed; advancing sequence or cleaning source logs is forbidden.");
        catalog.Add("error.diagnostic_event_id_required", zh
            ? "诊断事件缺少稳定引用 ID，已拒绝记录。"
            : "The diagnostic event has no stable reference id and was rejected.");
        catalog.Add("error.evidence_version_conflict", zh
            ? "证据版本已变化，请重读当前版本后再裁决。"
            : "The evidence version changed; re-read the current version before adjudicating.");
        catalog.Add("error.evidence_idempotency_conflict", zh
            ? "同一幂等键对应不同内容，已拒绝。"
            : "The same idempotency key was reused with different content.");
        catalog.Add("error.evidence_commit_identity_mismatch", zh
            ? "提交的身份、目标或范围与预期不一致，已拒绝。"
            : "The commit identity, target or range does not match the expectation.");
        catalog.Add("error.evidence_decision_stale_or_mismatched", zh
            ? "恢复决定与当前流或版本不匹配，须重读后重新裁决。"
            : "The recovery decision is stale or belongs to another stream or version.");
        catalog.Add("error.evidence_legacy_unverified", zh
            ? "存在未版本化的旧证据，须先核查后再提交。"
            : "Unversioned legacy evidence exists; verify it before a versioned commit.");
    }
}