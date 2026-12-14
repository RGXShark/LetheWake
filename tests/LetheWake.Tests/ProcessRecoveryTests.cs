using System.Diagnostics;
using System.Text.Json;
using LetheWake.Contracts;
using Xunit;
using Probe = LetheWake.RecoveryProbe.Program;

namespace LetheWake.Tests;

/// <summary>
/// A crash here is an OS process kill, not a thrown exception or a replacement engine instance.
/// The sandbox contains only a real SQLite state file and durable simulated service receipts.
/// </summary>
public sealed class ProcessRecoveryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("lethewake-kill-").FullName;

    [Theory]
    [InlineData("prepared")]
    [InlineData("remote")]
    [InlineData("committed")]
    [InlineData("acknowledged")]
    [InlineData("refresh-submitted")]
    public async Task RestartResumesFromDurableStageWithoutDuplicatingSideEffects(string stage)
    {
        await CrashAsync(stage);
        var restored = await ResumeAsync(stage);
        Assert.True(restored.Report.Succeeded, restored.Report.ErrorMessage);
        var before = restored.Before;

        if (stage is "prepared" or "remote")
        {
            Assert.Equal(0, before.Sequence);
            Assert.Equal(stage == "prepared" ? BatchStage.Prepared : BatchStage.Dispatched, Assert.Single(before.Batches));
            Assert.Empty(before.Operations);
            Assert.Equal(1, restored.Report.RowsRead);
        }
        else
        {
            Assert.Equal(1, before.Sequence);
            Assert.Empty(before.Batches);
            Assert.Equal(0, restored.Report.RowsRead);
            Assert.Equal(stage == "committed" ? 2 : 1, before.Operations.Length);
            Assert.All(before.Operations, state =>
                Assert.Equal(stage == "refresh-submitted" ? OperationState.Submitted : OperationState.Waiting, state));
        }

        Assert.Equal(1, restored.After.Sequence);
        Assert.Empty(restored.After.Batches);
        Assert.Empty(restored.After.Operations);

        // One additional empty process run proves that both acknowledgements are durable.
        var empty = await ResumeAsync(stage);
        Assert.True(empty.Report.Succeeded, empty.Report.ErrorMessage);
        Assert.Equal(0, empty.Report.RowsRead);
        Assert.Equal(1, empty.After.Sequence);
        Assert.Empty(empty.After.Operations);

        var events = ReadEvents();
        var put = Assert.Single(events, e => e.StartsWith("put:", StringComparison.Ordinal));
        Assert.Single(events, e => e == "ack:1");
        Assert.Single(events, e => e == "refresh:" + Probe.View);
        Assert.Contains("status", events);
        if (stage == "remote")
        {
            Assert.Contains("query:" + put[4..], events);
        }
    }

    [Fact]
    public async Task KilledBetweenDispatchedAndRemoteWrite_NeverInventsAReceiptOrResends()
    {
        const string stage = "dispatched";
        await CrashAsync(stage);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await ResumeAsync(stage);
            Assert.False(result.Report.Succeeded);
            Assert.Contains("load_pending", result.Report.ErrorMessage);
            Assert.Equal(0, result.After.Sequence);
            Assert.Equal(BatchStage.Dispatched, Assert.Single(result.After.Batches));
            Assert.Empty(result.After.Operations);
            Assert.Equal(0, result.Report.BatchesSent);
        }
        var events = ReadEvents();
        var queries = events.Where(e => e.StartsWith("query:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, queries.Length);
        Assert.Equal(queries[0], queries[1]);
        Assert.DoesNotContain(events, e => e.StartsWith("put:", StringComparison.Ordinal) ||
            e.StartsWith("ack:", StringComparison.Ordinal) || e.StartsWith("refresh:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InterruptedNonIdempotentScriptRequiresManualReviewAfterRestart()
    {
        await CrashAsync(Probe.ScriptStage);
        var retry = await ResumeAsync(Probe.ScriptStage);
        Assert.Equal(1, retry.Before.Sequence);
        Assert.Equal(OperationState.Manual, Assert.Single(retry.Before.Operations));
        Assert.False(retry.Report.Succeeded);
        Assert.Contains("manual_review_required", retry.Report.ErrorMessage);
        Assert.Equal(OperationState.Manual, Assert.Single(retry.After.Operations));
        var events = ReadEvents();
        Assert.Single(events, e => e == "script");
        Assert.Single(events, e => e.StartsWith("put:", StringComparison.Ordinal));
        Assert.Single(events, e => e == "ack:1");
    }

    [Fact]
    public async Task RestartAfterReplaceRechecksFormalPartitionWithoutSwappingAgain()
    {
        await CrashAsync(Probe.ReplaceStage);
        Assert.Single(ReadEvents(), e => e == "replace");
        Assert.DoesNotContain("verify-formal", ReadEvents());
        var restored = await ResumeAsync(Probe.ReplaceStage);
        Assert.True(restored.Report.Succeeded, restored.Report.ErrorMessage);
        Assert.Equal(OperationState.Replacing, Assert.Single(restored.Before.Operations));
        Assert.Equal(BatchStage.Verified, Assert.Single(restored.Before.Batches));
        Assert.Empty(restored.After.Batches);
        Assert.Empty(restored.After.Operations);
        var events = ReadEvents();
        Assert.Single(events, e => e == "create-staged");
        Assert.Single(events, e => e == "verify-staged");
        Assert.Single(events, e => e == "replace");
        Assert.Single(events, e => e == "check-existing");
        Assert.Single(events, e => e == "verify-formal");
        Assert.Single(events, e => e == "refresh:" + Probe.View);
        Assert.Single(events, e => e.StartsWith("put:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherProcessHonorsPhysicalTargetAndSharedCapacityUntilOwnerExits()
    {
        await CrashAsync("prepared", async () =>
        {
            var alias = await ResumeAsync("alias");
            Assert.False(alias.Report.Succeeded);
            Assert.Contains("target_busy", alias.Report.ErrorMessage);

            var other = await ResumeAsync("other-target");
            Assert.False(other.Report.Succeeded);
            Assert.Contains("budget_busy", other.Report.ErrorMessage);
            Assert.DoesNotContain(ReadEvents(), e => e.StartsWith("put:", StringComparison.Ordinal));
        });

        var resumed = await ResumeAsync("prepared");
        Assert.True(resumed.Report.Succeeded, resumed.Report.ErrorMessage);
        Assert.Single(ReadEvents(), e => e.StartsWith("put:", StringComparison.Ordinal));
    }

    private string[] ReadEvents() => File.ReadAllLines(Path.Combine(_directory, "events.log"));

    private Process Start(string scenario, bool stop)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = _directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // The regular project reference copies the executable, runtimeconfig and deps file;
        // never invoke dotnet run or restore during test execution.
        start.ArgumentList.Add(typeof(Probe).Assembly.Location);
        start.ArgumentList.Add(_directory);
        start.ArgumentList.Add(stop ? scenario : "resume");
        start.ArgumentList.Add(scenario);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not launch recovery probe.");
    }

    private async Task CrashAsync(string stage, Func<Task>? whileSuspended = null)
    {
        using var process = Start(stage, stop: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var marker = Path.Combine(_directory, "ready");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            while (!File.Exists(marker))
            {
                if (process.HasExited)
                {
                    Assert.Fail($"Probe exited before {stage}. {await output} {await errors}");
                }

                await Task.Delay(20, timeout.Token);
            }

            if (whileSuspended is not null) await whileSuspended();
            process.Kill();
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            await EnsureExitedAsync(process);
        }
    }

    private async Task<Probe.ProbeResult> ResumeAsync(string scenario)
    {
        using var process = Start(scenario, stop: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, await errors);
            return JsonSerializer.Deserialize<Probe.ProbeResult>(await output) ?? throw new InvalidDataException("Missing probe result.");
        }
        finally
        {
            await EnsureExitedAsync(process);
        }
    }

    private static async Task EnsureExitedAsync(Process process)
    {
        if (process.HasExited) return;
        process.Kill();
        await process.WaitForExitAsync();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
