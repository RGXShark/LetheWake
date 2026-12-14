namespace LetheWake.Contracts;

/// <summary>Called by the pipeline only when work advances, independently of the daemon's liveness timer.</summary>
public interface IProgressSink
{
    void Report(string table, string stage, long rows);
}

public sealed record DaemonTableProgress(
    string TableName,
    string Stage,
    long Rows,
    DateTimeOffset LastProgressUtc,
    DateTimeOffset? LastSuccessUtc = null,
    DateTimeOffset? LastUpdateTime = null,
    long? LastSequence = null,
    string? LastError = null,
    DateTimeOffset? LastInspectionUtc = null,
    string? LastInspectionError = null);
