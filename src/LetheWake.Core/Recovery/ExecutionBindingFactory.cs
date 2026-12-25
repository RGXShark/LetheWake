using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Builds the single trusted <see cref="BoundExecutionContext"/> for a run from one content-frozen
/// <see cref="ExecutionSnapshot"/> (W1-01 / P0-2). The current configuration is frozen first and is the only
/// source of the selected table: a caller-supplied table is verified against the frozen table by deep value
/// equality and can never replace the protected fields of a table that the frozen configuration already defines.
/// </summary>
/// <remarks>
/// Lead ruling w1-fix-01-20261221: the protected semantic/identity/target/downstream set must be deeply equal;
/// only the explicitly whitelisted non-semantic runtime parameters (see
/// <see cref="BoundExecutionTableEquivalence.IsRuntimeParameter"/>) may be taken from the caller's table, and only
/// after the derived Identity/MappingHash/TargetKey/ExpectedTarget/TargetScope are verified unchanged.
/// Lead ruling w1-fix-02-20261221 A01 narrows that whitelist to the four pure execution-tuning fields
/// (BatchRowCount, WriteParallelism, Parallelism, MaxBatchBytes). Structure protection, legacy migration
/// ownership, initialization/initial position, lookback window and MLOG batch size are always taken from the
/// frozen configuration: any caller-side difference is rejected with <c>execution_binding_stale_table</c>.
/// </remarks>
public static class ExecutionBindingFactory
{
    /// <summary>
    /// Selects the frozen binding for <paramref name="table"/> by its exact logical name. When the frozen
    /// configuration contains a table with that name every protected public field must be deeply value-equal; a
    /// conflict is rejected with <c>execution_binding_stale_table</c> and nothing is written anywhere. Only the
    /// four pure execution-tuning parameters may differ and are applied on top of the frozen copy after proving
    /// that the derived binding is unchanged. A name absent from the frozen configuration is rejected with
    /// <c>execution_binding_table_missing</c> (never appended).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="config"/> or <paramref name="table"/> is null.</exception>
    /// <exception cref="ArgumentException">The configuration is invalid, or <paramref name="table"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">
    /// The frozen configuration has no such table (<c>execution_binding_table_missing</c>), the caller's table
    /// conflicts with the frozen same-name table in a protected field (<c>execution_binding_stale_table</c>), or
    /// whitelisted runtime parameters unexpectedly moved the derived binding
    /// (<c>execution_binding_runtime_parameter_drift</c>).
    /// </exception>
    public static BoundExecutionContext CreateContext(LetheWakeConfig config, TableSyncConfig table)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.Name);

        var snapshot = ExecutionSnapshot.Create(config);
        for (var index = 0; index < snapshot.TableCount; index++)
        {
            if (!string.Equals(snapshot.TableNames[index], table.Name, StringComparison.Ordinal))
            {
                continue;
            }

            var frozen = snapshot.GetTableCopy(index);
            var frozenBinding = snapshot.Bind(index);

            var protectedDifferences = BoundExecutionTableEquivalence.ProtectedDifferences(frozen, table);
            if (protectedDifferences.Count != 0)
            {
                throw StaleTable(table.Name, protectedDifferences);
            }

            var differences = BoundExecutionTableEquivalence.Differences(frozen, table);
            if (differences.Count == 0)
            {
                return new BoundExecutionContext(snapshot, frozenBinding);
            }

            // Only whitelisted runtime parameters differ now. Apply exactly those fields to the frozen table and
            // prove that the derived identity / mapping / target / scope did not move.
            var executionTable = BoundExecutionTableEquivalence.ApplyRuntimeParameters(frozen, table);
            var executionConfig = snapshot.GetConfigCopy();
            executionConfig.Tables[index] = executionTable;
            var executionSnapshot = ExecutionSnapshot.Create(executionConfig);
            var executionBinding = executionSnapshot.Bind(index);

            var drift = BindingDifferences(frozenBinding, executionBinding);
            if (drift.Count != 0)
            {
                throw new InvalidOperationException(
                    $"execution_binding_runtime_parameter_drift: table '{table.Name}' runtime parameters changed the derived binding in {string.Join(", ", drift)}");
            }

            return new BoundExecutionContext(executionSnapshot, executionBinding);
        }

        throw new InvalidOperationException(
            $"execution_binding_table_missing: table '{table.Name}' is not part of the frozen configuration");
    }

    /// <summary>Source-compatible accessor: the binding of <see cref="CreateContext"/>'s single context.</summary>
    public static ExecutionPlanBinding Bind(LetheWakeConfig config, TableSyncConfig table) =>
        CreateContext(config, table).Binding;

    private static InvalidOperationException StaleTable(string name, IReadOnlyList<string> differences)
    {
        var shown = string.Join(", ", differences.Take(8));
        var more = differences.Count > 8 ? $" (+{differences.Count - 8} more)" : string.Empty;
        return new InvalidOperationException(
            $"execution_binding_stale_table: table '{name}' conflicts with the frozen configuration in {shown}{more}");
    }

    private static IReadOnlyList<string> BindingDifferences(ExecutionPlanBinding frozen, ExecutionPlanBinding execution)
    {
        var differences = new List<string>();
        if (!Equals(frozen.Identity, execution.Identity))
        {
            differences.Add("Identity");
        }

        if (!string.Equals(frozen.MappingHash, execution.MappingHash, StringComparison.Ordinal))
        {
            differences.Add("MappingHash");
        }

        if (!string.Equals(frozen.TargetKey, execution.TargetKey, StringComparison.Ordinal))
        {
            differences.Add("TargetKey");
        }

        if (!Equals(frozen.ExpectedTarget, execution.ExpectedTarget))
        {
            differences.Add("ExpectedTarget");
        }

        if (!string.Equals(frozen.TargetScope, execution.TargetScope, StringComparison.Ordinal))
        {
            differences.Add("TargetScope");
        }

        return differences;
    }
}
