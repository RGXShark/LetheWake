using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Sdk.Testing;

namespace Example.Conformance;

internal static class Program
{
    public static async Task Main()
    {
        var root = Directory.CreateTempSubdirectory("lw-conformance-");
        try
        {
            var path = Path.Combine(root.FullName, "orders.ndjson");
            await File.WriteAllTextAsync(path, """{"order_id":1,"status":"N"}""" + Environment.NewLine);
            var source = new Orders.OrdersSource();
            var sink = new Audit.AuditSink();
            var transform = new Status.StatusConnector();
            var input = new PluginConnection("orders", "source", source.Descriptor.Id, "input",
                JsonSerializer.SerializeToElement(new { Path = path }), root.FullName);
            var output = input with
            {
                Name = "audit", Role = "sink", ProviderId = sink.Descriptor.Id, InstanceId = "output",
                Options = JsonSerializer.SerializeToElement(new { Directory = "audit" })
            };
            await using var session = source.Open(input);
            var table = "orders";
            var schema = await session.DescribeAsync(table, default);
            var end = await session.CaptureAsync(table, default);
            RowRecord sample = new([1L, "N"]);
            var full = new SourceRange(SyncMode.Full, null, end);
            var checks = new Dictionary<string, Func<CancellationToken, Task>>
            {
                ["describe"] = async ct =>
                {
                    if ((await session.DescribeAsync(table, ct)).Columns.Count != 2)
                        throw new InvalidDataException();
                },
                ["preview"] = ct => PluginConformance.VerifyReadAsync(session, table, full with { Limit = 1 }, [sample], ct),
                ["full"] = ct => PluginConformance.VerifyReadAsync(session, table, full, [sample], ct),
                ["appendOnly"] = ct => PluginConformance.VerifyReadAsync(session, table, full, [sample], ct),
                ["transform"] = _ =>
                {
                    PluginConformance.VerifyTransform(transform, JsonSerializer.SerializeToElement(new { Column = "status" }),
                        schema, sample.Values, [1L, "new"]);
                    return Task.CompletedTask;
                },
                ["write"] = ct => PluginConformance.VerifyLostReplyAsync(sink, output, table, ["order_id", "status"], [sample], ct),
                ["verify"] = ct => PluginConformance.VerifyLostReplyAsync(sink, output, table, ["order_id", "status"], [sample], ct)
            };
            PluginConformance.AddOrderedReadChecks(checks, source, session, table, _ => (null, end!, [sample]));
            foreach (var provider in new IProvider[] { source, transform, sink })
            {
                if (provider == sink)
                {
                    checks["appendOnly"] = async ct =>
                    {
                        var changed = new RowRecord([1L, "different"]);
                        try
                        {
                            await PluginConformance.VerifyLostReplyAsync(sink, output, table, ["order_id", "status"], [changed], ct);
                        }
                        catch (InvalidDataException error) when (error.Message == "ledger_immutable_order_changed")
                        {
                            return;
                        }
                        throw new InvalidDataException("immutable_order_not_rejected");
                    };
                }
                foreach (var check in await PluginConformance.RunAsync(provider, checks))
                {
                    Console.WriteLine($"{provider.Descriptor.Id} {check.Capability} {check.Status}");
                    if (check.Status == CheckStatus.Failed) throw new InvalidDataException(check.Error);
                }
            }
        }
        finally
        {
            root.Delete(true);
        }
    }
}
