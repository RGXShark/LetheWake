using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// Computes a deterministic SHA-256 fingerprint over a table's canonical schema so source drift
/// (column additions, removals, renames, or type changes) is detected reliably.
/// </summary>
public static class SchemaFingerprint
{
    public static string Compute(string? schemaName, string tableName, IReadOnlyList<ColumnSchema> columns)
    {
        // Structured metadata preserves native precision, scale, length and column order.
        var signature = JsonSerializer.SerializeToUtf8Bytes(new { schemaName, tableName, columns });
        return "v2:" + Convert.ToHexStringLower(SHA256.HashData(signature));
    }

    public static string ComputeProjection(TableSchema schema, TableSyncConfig table)
    {
        var columns = Project(schema, table);
        return Compute(schema.SchemaName, schema.TableName, columns);
    }

    public static IReadOnlyList<ColumnSchema> Project(TableSchema schema, TableSyncConfig table)
    {
        if (table.Columns.Count == 0)
        {
            return schema.Columns;
        }

        var byName = schema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ColumnSchema>(table.Columns.Count);
        foreach (var name in table.Columns)
        {
            if (!used.Add(name) || !byName.TryGetValue(name, out var column))
            {
                throw new InvalidOperationException($"source_schema_changed: missing or repeated column '{name}'.");
            }

            result.Add(column);
        }

        return result;
    }

    public static bool Matches(string expected, TableSchema schema, TableSyncConfig table) =>
        string.Equals(expected, schema.Fingerprint, StringComparison.OrdinalIgnoreCase)
        || string.Equals(expected, ComputeProjection(schema, table), StringComparison.OrdinalIgnoreCase)
        || (expected.Length == 64 && string.Equals(expected,
            ComputeLegacy(schema.SchemaName, schema.TableName, schema.Columns), StringComparison.OrdinalIgnoreCase));

    // The pre-v2 hash is accepted only for migration of a previously known schema.
    public static string ComputeLegacy(string? schemaName, string tableName, IReadOnlyList<ColumnSchema> columns)
    {
        var sb = new StringBuilder(256);
        sb.Append(schemaName?.ToUpperInvariant() ?? string.Empty);
        sb.Append('.');
        sb.Append(tableName.ToUpperInvariant());
        sb.Append('|');

        for (var i = 0; i < columns.Count; i++)
        {
            var c = columns[i];
            if (i > 0)
            {
                sb.Append(';');
            }

            sb.Append(c.Name.ToUpperInvariant())
              .Append(':')
              .Append(c.CanonicalType)
              .Append(':')
              .Append(c.Nullable ? "null" : "notnull")
              .Append(':')
              .Append(c.IsPrimaryKey ? "pk" : "col");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash);
    }
}
