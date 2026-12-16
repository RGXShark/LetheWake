using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;

namespace LetheWake.Host.Cli;

internal static partial class Program
{
    private static void Json(object value) => Console.WriteLine(JsonSerializer.Serialize(value,
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

    private static int PluginCommand(string[] args, AppLanguage lang, IConnectorRegistry registry)
    {
        var verb = args.ElementAtOrDefault(1);
        if (verb is not ("list" or "describe" or "validate"))
        {
            Console.Error.WriteLine(Messages.Get(lang, "plugins.help"));
            return 2;
        }
        var entries = registry.Entries.Where(e => verb != "describe" || e.Descriptor.Id == args.ElementAtOrDefault(2)).ToList();
        if (HasFlag(args, "--json"))
            Json(new { registry.CatalogVersion, providers = entries.Select(e =>
                new { e.PackageId, e.PackageVersion, e.Digest, e.Descriptor }), registry.Diagnostics });
        else
        {
            Console.WriteLine(Messages.Format(lang, "plugins.catalog", registry.CatalogVersion, entries.Count));
            foreach (var entry in entries)
            {
                var d = entry.Descriptor;
                Console.WriteLine($"{d.Role}  {d.Id}  {entry.PackageVersion}  {string.Join(", ", d.Capabilities)}");
                if (verb == "describe")
                    foreach (var field in d.Fields)
                        Console.WriteLine($"  {field.Name} ({field.Type})  {(lang == AppLanguage.ZhCn ? field.LabelZh : field.LabelEn)}");
            }
            foreach (var error in registry.Diagnostics) Console.Error.WriteLine($"{error.PackageId}: {error.Code}");
        }
        return verb == "validate" && registry.Diagnostics.Count != 0 || verb == "describe" && entries.Count == 0 ? 2 : 0;
    }

    private static async Task<int> MigrateAsync(string[] args, AppLanguage lang, HostConfiguration original,
        IConnectorRegistry registry, IMigrationInventory stateStore, CancellationToken ct)
    {
        var output = GetOption(args, "--output");
        var dry = HasFlag(args, "--dry-run");
        if (args.ElementAtOrDefault(1) != "migrate" || dry == !string.IsNullOrWhiteSpace(output))
        {
            Console.Error.WriteLine(Messages.Get(lang, "plugins.help"));
            return 2;
        }

        original.Validate();
        var before = original.Config;
        var unknownFields = ConfigDocument.FindUnknownV1Fields(before);
        var json = ConfigDocument.Migrate(before).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var candidate = ConfigDocument.Parse(json, output ?? GetOption(args, "--config") ?? "configs/lethewake.sample.json");
        new HostConfiguration(candidate).Validate(registry);
        var checks = before.Tables.Zip(candidate.Tables, (a, b) =>
        {
            var old = TablePlan.Create(before, a);
            var next = TablePlan.Create(candidate, b);
            return new { a.Name, next.PipelineId, next.MappingHash, next.TargetKey, next.SourceKey,
                compatible = old == next, actions = PlanCompiler.Actions(candidate, b, registry) };
        }).ToList();
        if (checks.Count != before.Tables.Count || checks.Any(c => !c.compatible)
            || Path.GetFullPath(before.StateDbPath) != Path.GetFullPath(candidate.StateDbPath))
        {
            Console.Error.WriteLine(Messages.Get(lang, "plugins.mismatch"));
            return 2;
        }

        // Read-only migration diagnostics must not initialize or upgrade a live state database.
        var snapshot = await stateStore.ReadInventoryForMigrationAsync(before.ProjectName, ct);
        if (output is not null)
        {
            await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(json.AsMemory(), ct);
        }
        if (HasFlag(args, "--json")) Json(new { dryRun = dry, output, restart = true, unknownFields, checks, state = snapshot });
        else
        {
            Console.WriteLine(Messages.Format(lang, "plugins.migration", output ?? "--dry-run", checks.Count));
            Json(new { unknownFields, checks, state = snapshot });
        }
        return 0;
    }

    private static async Task<int> AllPendingAsync(string[] args, AppLanguage lang, LetheWakeConfig config,
        IStateStore store, CancellationToken ct)
    {
        await store.InitializeAsync(ct);
        if (store is not IRecoveryInventory inventory) throw new InvalidOperationException("durable_state_required");
        var list = await inventory.ListOpenWorkAsync(config.ProjectName, ct);
        if (HasFlag(args, "--json")) Json(list);
        else foreach (var item in list) Console.WriteLine(Messages.Format(lang, "plugins.open", item.PipelineId,
            item.MappingHash, item.Kind, item.Stage, item.Label));
        return 0;
    }

    private static async Task<int> CheckConnectionsAsync(AppLanguage lang, LetheWakeConfig config,
        IConnectorRegistry registry, CancellationToken ct)
    {
        var code = 0;
        foreach (var conn in config.Connections.Values)
        {
            try
            {
                await PlanCompiler.TestConnectionAsync(config, conn.Name, registry, ct);
                Console.WriteLine(Messages.Format(lang, "plugins.check", conn.Name));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(Messages.Format(lang, "check.source_fail", conn.Name, conn.ProviderId, ex.GetType().Name));
                code = 1;
            }
        }
        return code;
    }
}
