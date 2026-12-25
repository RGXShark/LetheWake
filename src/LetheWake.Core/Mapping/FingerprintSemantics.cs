using LetheWake.Contracts;

namespace LetheWake.Core.Mapping;

/// <summary>
/// Source/target partition fingerprint semantics are only accepted when the decimal/date shapes
/// they rely on are proven to render identically on both sides. Anything not provable (for example
/// a negative source scale whose Oracle fixed-scale TO_CHAR mask has no proven counterpart, or a
/// scale beyond what Doris DECIMAL(38, s) can render) is refused: without this proof an automatic
/// partition repair must not run, because a formatting mismatch would masquerade as a data diff.
/// </summary>
public static class FingerprintSemantics
{
    public const string UnprovenCode = "fingerprint_semantics_unproven";

    /// <summary>Returns null when the column's fingerprint formatting is proven consistent; otherwise the reason.</summary>
    public static string? FindUnprovenReason(ColumnSchema? column)
    {
        if (column is null)
        {
            // Legacy callers without resolved schema metadata keep their previous text/hash path.
            return null;
        }

        switch (column.CanonicalType)
        {
            case CanonicalType.Decimal:
                if (column.Precision is not (>= 1 and <= 38))
                {
                    return "decimal_precision_unproven";
                }

                if (column.Scale is not (>= 0 and <= 37))
                {
                    return "decimal_scale_unproven";
                }

                if (column.Scale > column.Precision)
                {
                    // Scale greater than precision maps losslessly to DECIMAL(s, s), but the
                    // fixed-width TO_CHAR/CAST renderings differ in leading-zero handling; a
                    // mismatch would trigger an automatic repair that is not justified.
                    return "decimal_scale_greater_than_precision_unproven";
                }

                return null;
            case CanonicalType.DateTime:
                return column.Scale is > 6 ? "timestamp_precision_unproven" : null;
            case CanonicalType.Double:
            case CanonicalType.Binary:
                return "unsupported_checksum_type";
            default:
                return null;
        }
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> starting with
    /// <see cref="UnprovenCode"/> when any checksum column of the resolved table cannot be proven.
    /// A null ResolvedSchema (legacy caller without metadata) is left to the previous behavior.
    /// </summary>
    public static void RequireProven(TableSyncConfig table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var schema = table.ResolvedSchema;
        if (schema is null)
        {
            return;
        }

        if (table.MappingOverrides is { Count: > 0 } overrides)
        {
            foreach (var name in table.ChecksumColumns)
            {
                if (overrides.Any(item => item is not null &&
                        string.Equals(item.SourceColumn, name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"{UnprovenCode}: column '{name}' has an explicit MappingOverride; source/target checksum formatting for a mapped column is not proven; automatic repair disabled");
                }
            }

            if (!string.IsNullOrWhiteSpace(table.ChecksumNumericColumn) &&
                overrides.Any(item => item is not null &&
                    string.Equals(item.SourceColumn, table.ChecksumNumericColumn, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"{UnprovenCode}: column '{table.ChecksumNumericColumn}' has an explicit MappingOverride; the numeric checksum scale/format for a mapped column is not proven; automatic repair disabled");
            }
        }

        foreach (var name in table.ChecksumColumns)
        {
            var column = schema.Columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (column is null)
            {
                continue;
            }

            var reason = FindUnprovenReason(column);
            if (reason is not null)
            {
                throw new InvalidOperationException(
                    $"{UnprovenCode}: column '{column.Name}' ({column.NativeType} {column.Precision?.ToString() ?? "null"},{column.Scale?.ToString() ?? "null"}): {reason}; automatic repair disabled");
            }
        }

        if (!string.IsNullOrWhiteSpace(table.ChecksumNumericColumn))
        {
            var numeric = schema.Columns.FirstOrDefault(c =>
                c.Name.Equals(table.ChecksumNumericColumn, StringComparison.OrdinalIgnoreCase));
            if (numeric is not null)
            {
                if (numeric.CanonicalType == CanonicalType.Decimal && numeric.Scale is not (>= 0 and <= 28))
                {
                    throw new InvalidOperationException(
                        $"{UnprovenCode}: column '{numeric.Name}' decimal checksum scale is outside the proven range 0..28; automatic repair disabled");
                }
            }
        }
    }
}
