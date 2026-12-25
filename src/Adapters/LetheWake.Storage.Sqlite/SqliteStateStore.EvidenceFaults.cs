using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("LetheWake.Tests")]

namespace LetheWake.Storage.Sqlite;

/// <summary>
/// Deterministic fault-injection points for W1A tests only. The flow is asynchronous and each test runs
/// in its own execution context, so the hook is ambient (<see cref="AsyncLocal{T}"/>) and cannot leak into
/// another test. Production code never sets a hook, which makes <see cref="Trigger"/> a cheap no-op.
/// </summary>
internal static class SqliteEvidenceFaults
{
    public const string BeforeApply = "before-apply";
    public const string AfterApply = "after-apply";
    public const string BeforeCommit = "before-commit";
    public const string BeforeMigrationCommit = "before-migration-commit";

    private static readonly AsyncLocal<Func<string, Exception?>?> s_hook = new();

    internal static Func<string, Exception?>? Hook
    {
        get => s_hook.Value;
        set => s_hook.Value = value;
    }

    internal static void Trigger(string point)
    {
        if (s_hook.Value?.Invoke(point) is { } failure)
        {
            throw failure;
        }
    }
}