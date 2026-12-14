using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Plugins;

internal static class PartitionScopes
{
    public static PartitionScope For(TableSyncConfig table, string name) =>
        new(name, table.PartitionColumn ?? throw new InvalidOperationException("partition_required"),
            TargetKey.Resolve(table).AsReadOnly(), table.ChecksumNumericColumn, table.ChecksumColumns.AsReadOnly());
}

/// <summary>Only legacy injected sinks may choose their own partition name during creation.</summary>
internal interface ILegacyTemporaryName
{
    bool RequiresAllocation { get; }
    Task<string> AllocateAsync(DateOnly day, CancellationToken ct);
}

internal sealed class DorisPartitions(IPartitionManager manager, DorisSinkConfig config, TableSyncConfig table)
    : IAtomicPartitionRepair, ILegacyTemporaryName
{
    public bool RequiresAllocation => manager is not INamedPartitionSink;

    public Task<string> AllocateAsync(DateOnly day, CancellationToken ct) =>
        manager.CreateTemporaryPartitionAsync(config, table, day, ct);

    public Task CreateAsync(PartitionScope scope, DateOnly day, string temporary, CancellationToken ct) =>
        ((INamedPartitionSink)manager).CreateNamedPartitionAsync(config, table, day, temporary, ct);

    public Task<IReadOnlyList<PartitionFingerprint>> InspectAsync(PartitionScope scope, DateOnly from, DateOnly to, CancellationToken ct) =>
        manager.ComputePartitionFingerprintsAsync(config, table, from, to, ct);

    public Task<IReadOnlyList<PartitionFingerprint>> InspectTemporaryAsync(PartitionScope scope, DateOnly day, string temporary, CancellationToken ct) =>
        manager.ComputeTemporaryFingerprintsAsync(config, table, day, temporary, ct);

    public Task<bool?> ExistsAsync(PartitionScope scope, string temporary, CancellationToken ct) =>
        manager.TemporaryPartitionExistsAsync(config, table, temporary, ct);

    public Task ReplaceAsync(PartitionScope scope, DateOnly day, string temporary, CancellationToken ct) =>
        manager.ReplacePartitionWithTemporaryAsync(config, table, day, temporary, ct);

    public Task DropAsync(PartitionScope scope, string temporary, CancellationToken ct) =>
        manager.DropTemporaryPartitionIfExistsAsync(config, table, temporary, ct);
}
