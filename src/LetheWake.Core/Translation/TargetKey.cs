using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// The Doris key used by DDL, projection and change records. A partition column by itself
/// is never evidence of uniqueness. Explicit logical keys remain a caller assertion.
/// </summary>
public static class TargetKey
{
    public static List<string> Resolve(TableSyncConfig table, TableSchema? schema = null)
    {
        schema ??= table.ResolvedSchema;
        var keys = table.PrimaryKeys.Count > 0
            ? table.PrimaryKeys.ToList()
            : schema?.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList() ?? [];
        if (keys.Count == 0 || keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Count)
        {
            throw new InvalidOperationException($"target_key_required: '{table.Name}'.");
        }

        if (!string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            if (table.PartitionColumn.Equals(table.UpdateTimeColumn, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"mutable_partition_column: '{table.Name}'.");
            }

            if (!keys.Contains(table.PartitionColumn, StringComparer.OrdinalIgnoreCase))
            {
                keys.Add(table.PartitionColumn);
            }
        }

        foreach (var key in keys)
        {
            NameGuard.ValidateIdentifier(key, "target key");
            if ((table.Columns.Count > 0 && !table.Columns.Contains(key, StringComparer.OrdinalIgnoreCase)) ||
                (schema is not null && !schema.Columns.Any(c => c.Name.Equals(key, StringComparison.OrdinalIgnoreCase))))
            {
                throw new InvalidOperationException($"target_key_missing: '{table.Name}.{key}'.");
            }
        }

        return keys;
    }

    public static Action<RowRecord> CreateValidator(TableSyncConfig table)
    {
        var keys = Resolve(table);
        var ordinals = keys.Select(key => table.Columns.FindIndex(c =>
            c.Equals(key, StringComparison.OrdinalIgnoreCase))).ToArray();

        return row =>
        {
            for (var i = 0; i < ordinals.Length; i++)
            {
                var ordinal = ordinals[i];
                if ((uint)ordinal >= (uint)row.Values.Length || row.Values[ordinal] is null or DBNull)
                {
                    throw new InvalidOperationException($"target_key_missing: '{table.Name}.{keys[i]}'.");
                }
            }
        };
    }

    public static void ValidateRow(TableSyncConfig table, RowRecord row) => CreateValidator(table)(row);
}
