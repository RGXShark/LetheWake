using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Plugins;

internal sealed class SourceDialect : IReadDialect
{
    public static readonly SourceDialect Instance = new();

    public SqlStatement Select(SourceKind dialect, string? schema, string table,
        IReadOnlyList<string> columns, SplitSpec split)
    {
        var projection = new TableSyncConfig { SourceSchema = schema, SourceTable = table, Columns = [.. columns] };
        return dialect switch
        {
            SourceKind.MySql => MySqlSqlWriter.WriteSelect(projection, split),
            SourceKind.Oracle => OracleSqlWriter.WriteSelect(projection, split),
            _ => throw new InvalidOperationException("plugin_capability_unsupported: dialect")
        };
    }
}
