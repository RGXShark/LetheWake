using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

internal static class IsolatedRun
{
    public static string Evidence => Environment.GetEnvironmentVariable("LW_QA_EVIDENCE")!;
    public static string Database => "lw_perf_" + Environment.GetEnvironmentVariable("LW_QA_RUN");

    [ModuleInitializer]
    public static void RequireDisposableRun()
    {
        var id = Environment.GetEnvironmentVariable("LW_QA_RUN");
        if (id is null || !Regex.IsMatch(id, "^[a-f0-9]{12}$") || !Directory.Exists(Evidence) ||
            !Path.GetFullPath(Evidence).Split(Path.DirectorySeparatorChar).Contains(id))
            throw new InvalidOperationException("Start with Run-Isolated.ps1 in a new disposable network.");
    }
}
