using LetheWake.Contracts;

namespace LetheWake.Core.Planning;

/// <summary>
/// The single execution context bound to exactly one content-frozen <see cref="ExecutionSnapshot"/> and one of its
/// <see cref="ExecutionPlanBinding"/> instances (W1-01 / P0-2). It is created only by
/// <c>ExecutionBindingFactory.CreateContext</c>: the caller's table is never written into the snapshot, and the
/// snapshot's frozen table is the sole source of configuration for validation, leases, reads, transforms, writes,
/// downstream work and the final commit.
/// </summary>
/// <remarks>
/// Both accessors return a fresh deep copy on every call. Mutating a returned object (including nested lists,
/// dictionaries and JSON nodes) can never change this context, its snapshot or its binding. Callers that need a
/// consistent view across an asynchronous boundary should capture the values they need from one
/// <see cref="GetFrozenTable"/> instance; they must never fall back to the original caller objects.
/// </remarks>
public sealed class BoundExecutionContext
{
    internal BoundExecutionContext(ExecutionSnapshot snapshot, ExecutionPlanBinding binding)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(binding);
        if (!ReferenceEquals(binding.Snapshot, snapshot))
        {
            throw new InvalidOperationException("execution_binding_context_snapshot_mismatch");
        }

        Snapshot = snapshot;
        Binding = binding;
    }

    /// <summary>The deep-frozen snapshot from which this context was derived.</summary>
    public ExecutionSnapshot Snapshot { get; }

    /// <summary>The unique frozen binding selected for this execution.</summary>
    public ExecutionPlanBinding Binding { get; }

    /// <summary>Position of the selected table in the frozen configuration.</summary>
    public int TableIndex => Binding.TableIndex;

    /// <summary>Logical table name of the selected frozen table.</summary>
    public string TableName => Binding.TableName;

    public PipelineIdentity Identity => Binding.Identity;
    public string MappingHash => Binding.MappingHash;
    public string TargetKey => Binding.TargetKey;
    public string TargetScope => Binding.TargetScope;
    public BatchEvidenceTarget ExpectedTarget => Binding.ExpectedTarget;
    public string SnapshotFingerprint => Binding.SnapshotFingerprint;

    /// <summary>
    /// A fresh deep copy of the frozen configuration. Mutating the returned object (including its lists,
    /// dictionaries and JSON documents) cannot affect this context or its snapshot.
    /// </summary>
    public LetheWakeConfig GetFrozenConfig() => Snapshot.GetConfigCopy();

    /// <summary>
    /// A fresh deep copy of the one frozen table selected by <see cref="Binding"/>. This is the only table the
    /// execution may consume; a table passed by the caller is never used to override it.
    /// </summary>
    public TableSyncConfig GetFrozenTable() => Snapshot.GetTableCopy(Binding.TableIndex);
}