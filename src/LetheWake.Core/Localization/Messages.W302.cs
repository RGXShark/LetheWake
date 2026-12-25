namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>W3-02 numeric mapping execution copy and machine-code explanations (zh-CN / en-US).</summary>
    static partial void AddW302Messages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("w3.mapping.execution.title", zh ? "字段映射执行" : "Field Mapping Execution");
        catalog.Add("w3.mapping.execution.boundary", zh
            ? "保存的映射决定同时用于预检、建表、编码与目标就绪核对。"
            : "Saved mapping decisions drive preflight, table creation, encoding and target readiness checks.");
        catalog.Add("w3.mapping.execution.decided", zh ? "已确认" : "Decided");
        catalog.Add("w3.mapping.execution.needs_confirmation", zh ? "需要确认" : "Needs confirmation");
        catalog.Add("w3.mapping.execution.blocked", zh ? "已阻断" : "Blocked");
        catalog.Add("w3.mapping.execution.lossless", zh ? "无损映射" : "Lossless mapping");
        catalog.Add("w3.mapping.execution.lossy", zh ? "有损映射，需显式确认" : "Lossy mapping; explicit confirmation required");
        catalog.Add("w3.mapping.execution.confirmation_required", zh
            ? "该映射会改变源值语义，需要显式确认并填写原因。"
            : "This mapping changes source value semantics and requires explicit confirmation with a reason.");
        catalog.Add("w3.mapping.execution.value_blocked", zh
            ? "值超出目标类型容量或需要舍入、截断，整行与整批已阻断。"
            : "The value exceeds the target capacity or would require rounding/truncation; the row and batch are blocked.");
        catalog.Add("w3.mapping.execution.null_not_zero", zh
            ? "空值保持为空值，不会当作 0。"
            : "Null stays null and is never treated as zero.");

        catalog.Add("w3.mapping.code.mapping_unsupported_native_type", zh
            ? "该源原生类型没有可证明的安全目标类型，请提供显式映射。"
            : "This native source type has no provably safe target mapping; provide an explicit mapping.");
        catalog.Add("w3.mapping.code.mapping_confirmation_required", zh
            ? "映射尚未确认，不能执行写入或建表。"
            : "The mapping is not confirmed and cannot be used for writes or DDL.");
        catalog.Add("w3.mapping.code.mapping_not_decided", zh
            ? "存在未决定的列，执行已被阻断。"
            : "At least one column has no decided mapping; execution is blocked.");
        catalog.Add("w3.mapping.code.mapping_invalid_candidate", zh
            ? "映射候选无效，请修正后重试。"
            : "The mapping candidate is invalid; correct it and retry.");
        catalog.Add("w3.mapping.code.mapping_schema_mismatch", zh
            ? "映射结果与当前投影后的源结构不一致。"
            : "The mapping report does not match the current projected source schema.");
        catalog.Add("w3.mapping.code.mapping_duplicate_column", zh
            ? "同一源列存在重复映射。"
            : "A source column has duplicate mapping entries.");
        catalog.Add("w3.mapping.code.mapping_invalid_decision", zh
            ? "映射决定不完整或格式不受支持。"
            : "The mapping decision is incomplete or has an unsupported format.");
        catalog.Add("w3.mapping.code.mapping_unknown_override_column", zh
            ? "覆盖项引用了当前结构中不存在的列。"
            : "An override references a column that does not exist in the current schema.");

        catalog.Add("w3.mapping.code.mapping_unconstrained_number_requires_confirmation", zh
            ? "无约束 NUMBER 的值域无法由元数据证明，必须显式确认映射。"
            : "An unconstrained NUMBER value range cannot be proven from metadata and requires explicit mapping.");
        catalog.Add("w3.mapping.code.mapping_unconstrained_integer_digits_unverified", zh
            ? "NUMBER(*,s) 的整数位容量未验证，不能默认固定精度。"
            : "The integer digit capacity of NUMBER(*,s) is unverified and must not default to a fixed precision.");
        catalog.Add("w3.mapping.code.mapping_number_scale_unstated", zh
            ? "源列未声明标度，不能把它当作 0。"
            : "The source column did not state a scale; it must not be assumed to be zero.");
        catalog.Add("w3.mapping.code.mapping_number_precision_exceeds_limit", zh
            ? "源精度超过 Doris DECIMAL 的 38 位上限。"
            : "The source precision exceeds the 38-digit Doris DECIMAL limit.");
        catalog.Add("w3.mapping.code.mapping_number_scale_exceeds_limit", zh
            ? "源标度超过 Doris DECIMAL 的 38 位上限。"
            : "The source scale exceeds the 38-digit Doris DECIMAL limit.");
        catalog.Add("w3.mapping.code.mapping_negative_scale_precision_exceeds_limit", zh
            ? "负标度展开后的整数位超过 38 位上限。"
            : "Expanding the negative scale would exceed the 38-digit limit.");
        catalog.Add("w3.mapping.code.mapping_number_precision_scale_invalid", zh
            ? "源精度/标度组合无效。"
            : "The source precision/scale pair is invalid.");
        catalog.Add("w3.mapping.code.mapping_invalid_target_type", zh
            ? "目标类型不在受限的 Doris 类型白名单内。"
            : "The target type is not in the restricted Doris type whitelist.");
        catalog.Add("w3.mapping.code.mapping_override_target_missing", zh
            ? "已确认的覆盖项缺少目标类型。"
            : "A confirmed override has no target type.");
        catalog.Add("w3.mapping.code.mapping_confirmation_reason_required", zh
            ? "已确认的覆盖项必须填写非空确认原因。"
            : "A confirmed override requires a non-blank confirmation reason.");
        catalog.Add("w3.mapping.code.mapping_override_not_confirmed", zh
            ? "覆盖项尚未由操作者确认。"
            : "The override has not been confirmed by an operator.");
        catalog.Add("w3.mapping.code.mapping_value_out_of_range", zh
            ? "运行时的值超出目标类型或精度容量。"
            : "A runtime value exceeds the target type or precision capacity.");
        catalog.Add("w3.mapping.code.mapping_value_scale_exceeded", zh
            ? "运行时的值需要更多小数位，不能静默舍入。"
            : "A runtime value needs more fractional digits and cannot be silently rounded.");
        catalog.Add("w3.mapping.code.mapping_value_not_finite", zh
            ? "运行时的值不是有限数值。"
            : "A runtime value is not a finite number.");
        catalog.Add("w3.mapping.code.mapping_decimal_precision_exceeds_limit", zh
            ? "DECIMAL 的总位数超过 38 位上限。"
            : "The DECIMAL digit count exceeds the 38-digit limit.");

        catalog.Add("w3.mapping.code.mapping_ddl_source_semantic_conflict", zh
            ? "目标类型改变源值语义，但决定未标记为有损且已确认。"
            : "The target changes source semantics without being explicitly confirmed as lossy.");
        catalog.Add("w3.mapping.code.mapping_ddl_target_canonical_mismatch", zh
            ? "目标规范类型与目标类型文本相矛盾。"
            : "The target canonical type contradicts the target type text.");
        catalog.Add("w3.mapping.code.mapping_ddl_decision_alignment", zh
            ? "映射决定列表与源列顺序或元数据不一致。"
            : "The decision list does not align with the source column order or metadata.");
        catalog.Add("w3.mapping.code.fingerprint_semantics_unproven", zh
            ? "源与目标的分区指纹格式无法证明一致，已禁用自动修复。"
            : "Source/target partition fingerprint formatting is not proven consistent; automatic repair is disabled.");
        catalog.Add("w3.mapping.code.target_mapping_unresolved", zh
            ? "目标表结构核对发现保存的映射尚未形成可执行决定。"
            : "Target readiness found that the saved mapping is not yet an executable decision.");
    }
}
