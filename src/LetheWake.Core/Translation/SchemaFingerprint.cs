using System.Security.Cryptography;
using System.Text;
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
