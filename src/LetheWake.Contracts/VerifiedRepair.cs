namespace LetheWake.Contracts;

/// <summary>The latest verified replacement of a single day under an exact pipeline mapping.</summary>
public sealed record VerifiedRepair(
    string PipelineId, string MappingHash, string TargetKey, DateOnly Day, DateTimeOffset VerifiedAtUtc);

/// <summary>Optional read model. The original inspection reports remain unchanged.</summary>
public interface IVerifiedRepairStore
{
    /// <summary>Returns recent distinct days, newest verification first.</summary>
    Task<IReadOnlyList<VerifiedRepair>> GetVerifiedRepairsAsync(string projectName, CancellationToken ct);

    /// <summary>Use the earliest displayed inspection time as the inclusive lower bound.</summary>
    Task<IReadOnlyList<VerifiedRepair>> GetVerifiedRepairsAsync(
        string projectName, DateTimeOffset sinceUtc, CancellationToken ct) =>
        GetVerifiedRepairsAsync(projectName, ct);
}
