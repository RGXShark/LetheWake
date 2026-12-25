using System.Diagnostics;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-08 private blind D: same synthetic transfer batch measured with diagnostics off
/// (collector == null, no RunDiagnosticsScope) versus on (RunDiagnosticsCollector + RunDiagnosticsScope).
/// The measured readings are written to W3_D_OVERHEAD_OUT when provided by the 08 harness.
/// </summary>
public sealed class W308DOverheadBlindTests
{
    private const int Iterations = 4000;
    private static readonly DateTimeOffset Started = new(2026, 12, 22, 1, 0, 0, TimeSpan.Zero);

    private sealed record Reading(double Milliseconds, long AllocatedBytes);

    private static Reading Run(bool diagnostics)
    {
        var row = new RowRecord([12345L, "W3DB_6v3_alpha", "W3DB_6v3_payload", Started.UtcDateTime]);
        var collector = diagnostics ? new RunDiagnosticsCollector() : null;
        var summary = new RunDiagnosticSummary
        {
            RunId = "run-W3DB_6v3-overhead-" + (diagnostics ? "on" : "off"),
            ProjectName = "W3DB_6v3_alpha",
            TableName = "W3DB_6v3_orders",
            PipelineId = "W3DB_6v3_orders",
            Mode = SyncMode.Full,
            StartedAtUtc = Started
        };
        RunDiagnosticsScope.RunDiagnosticsLease? lease = null;
        if (diagnostics)
        {
            lease = RunDiagnosticsScope.Begin(collector!, summary);
        }
        try
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            using var encoder = new DorisRowEncoder();
            for (var i = 0; i < Iterations; i++)
            {
                encoder.Reset();
                encoder.AppendRow(row);
                encoder.AppendRow(row);
                _ = encoder.BuildPayload(CompressionKind.None);
                if (diagnostics)
                {
                    RunDiagnosticsScope.RecordStage(new RunStageSample
                    {
                        Stage = RunStageKind.Encode,
                        DurationMs = 0.01
                    });
                }
            }
            watch.Stop();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            return new Reading(Math.Round(watch.Elapsed.TotalMilliseconds, 3), allocated);
        }
        finally
        {
            lease?.Complete(summary with { Succeeded = true, FinishedAtUtc = Started.AddSeconds(1) });
            lease?.Dispose();
        }
    }

    [Fact]
    public void W308D_OfflineOverhead_DiagnosticsOffVsOn_RecordsMeasuredReadings()
    {
        // Warm the JIT and encoders before the measured pair.
        _ = Run(false);
        _ = Run(true);
        var off = Run(false);
        var on = Run(true);

        var result = new Dictionary<string, object?>
        {
            ["iterations"] = Iterations,
            ["rowsPerIteration"] = 2,
            ["syntheticBatchRows"] = Iterations * 2,
            ["offMilliseconds"] = off.Milliseconds,
            ["onMilliseconds"] = on.Milliseconds,
            ["deltaMilliseconds"] = Math.Round(on.Milliseconds - off.Milliseconds, 3),
            ["overheadPercent"] = off.Milliseconds > 0 ? Math.Round((on.Milliseconds - off.Milliseconds) / off.Milliseconds * 100, 1) : null,
            ["offAllocatedBytes"] = off.AllocatedBytes,
            ["onAllocatedBytes"] = on.AllocatedBytes,
            ["deltaAllocatedBytes"] = on.AllocatedBytes - off.AllocatedBytes,
            ["allocationOverheadPercent"] = off.AllocatedBytes > 0 ? Math.Round((double)(on.AllocatedBytes - off.AllocatedBytes) / off.AllocatedBytes * 100, 1) : null,
            ["offMode"] = "collector == null; no RunDiagnosticsScope; same DorisRowEncoder rows",
            ["onMode"] = "RunDiagnosticsCollector + RunDiagnosticsScope; same rows plus one stage sample per iteration",
            ["measuredAtUtc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        var outPath = Environment.GetEnvironmentVariable("W3_D_OVERHEAD_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        }

        Assert.Equal(8000, (int)result["syntheticBatchRows"]!);
        Assert.True(off.Milliseconds >= 0 && on.Milliseconds >= 0);
        Assert.True(off.AllocatedBytes > 0 && on.AllocatedBytes > 0);
        Assert.True(on.AllocatedBytes >= off.AllocatedBytes, "enabling diagnostics must not allocate less than the same off workload");
    }
}
