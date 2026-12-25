using LetheWake.Contracts;
using LetheWake.Core.Mapping;

namespace LetheWake.Core.Translation;

internal enum FingerprintDialect
{
    Oracle,
    MySql,
    Doris
}

/// <summary>
/// Canonical values are hashed as UTF-8. N marks null, while V followed by a
/// fixed-width digest marks a value. Separators in the original fields are harmless.
/// Native timestamp columns use the same source wall-clock as the row stream.
/// </summary>
internal static class FingerprintSqlWriter
{
    public static int SumScale(TableSyncConfig table)
    {
        FingerprintSemantics.RequireProven(table);
        var numeric = Find(table, table.ChecksumNumericColumn!);
        if (numeric is null)
        {
            return 6;
        }

        return numeric.CanonicalType switch
        {
            CanonicalType.Int32 or CanonicalType.Int64 => 0,
            CanonicalType.Decimal when numeric.Scale is >= 0 and <= 28 => numeric.Scale.Value,
            _ => throw new InvalidOperationException("unsupported_numeric_checksum")
        };
    }

    public static string HashSum(TableSyncConfig table, FingerprintDialect dialect)
    {
        FingerprintSemantics.RequireProven(table);
        if (table.ChecksumColumns.Count == 0)
        {
            return "NULL";
        }

        // Preserve count-only configurations; a field fingerprint must bind the
        // payload to its complete physical key, including an immutable partition key.
        var columns = table.ChecksumColumns.AsEnumerable();
        if (table.ResolvedSchema != null && (table.PrimaryKeys.Count != 0 ||
            table.ResolvedSchema.Columns.Any(c => c.IsPrimaryKey)))
        {
            var keys = TargetKey.Resolve(table);
            columns = keys.Concat(columns).Distinct(StringComparer.OrdinalIgnoreCase);
            FingerprintSemantics.RequireProven(table with { ChecksumColumns = columns.ToList() });
        }
        var parts = columns.Select(name =>
        {
            var column = Find(table, name);
            var id = dialect == FingerprintDialect.Oracle
                ? NameGuard.QuoteDouble(name, "checksum column")
                : NameGuard.QuoteBacktick(name, "checksum column");
            var text = FormatValue(id, column, dialect);
            var digest = dialect == FingerprintDialect.Oracle
                ? $"LOWER(RAWTOHEX(STANDARD_HASH(UTL_I18N.STRING_TO_RAW({text}, 'AL32UTF8'), 'MD5')))"
                : $"LOWER(MD5({text}))";
            return $"CASE WHEN {id} IS NULL THEN 'N' ELSE CONCAT('V', {digest}) END";
        });
        if (dialect == FingerprintDialect.Oracle)
        {
            var row = string.Join(" || '|' || ", parts);
            return $"SUM(TO_NUMBER(SUBSTR(RAWTOHEX(STANDARD_HASH(UTL_I18N.STRING_TO_RAW({row}, 'AL32UTF8'), 'MD5')), 1, 8), 'XXXXXXXX'))";
        }

        var prefix = $"CONV(SUBSTR(MD5(CONCAT_WS('|', {string.Join(", ", parts)})), 1, 8), 16, 10)";
        return dialect == FingerprintDialect.MySql
            ? $"CAST(SUM(CAST({prefix} AS DECIMAL(38,0))) AS SIGNED)"
            : $"SUM(CAST({prefix} AS BIGINT))";
    }

    private static ColumnSchema? Find(TableSyncConfig table, string name)
    {
        if (table.ResolvedSchema is null)
        {
            return null;
        }

        return table.ResolvedSchema.Columns.SingleOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"checksum_column_missing: '{name}'.");
    }

    private static string FormatValue(string id, ColumnSchema? column, FingerprintDialect dialect)
    {
        var oracle = dialect == FingerprintDialect.Oracle;
        switch (column?.CanonicalType)
        {
            case CanonicalType.DateTime:
                return oracle
                    ? $"TO_CHAR(CAST({id} AS TIMESTAMP(6)), 'YYYY-MM-DD HH24:MI:SS.FF6')"
                    : $"DATE_FORMAT({id}, '%Y-%m-%d %H:%i:%s.%f')";
            case CanonicalType.Date:
                return oracle ? $"TO_CHAR({id}, 'YYYY-MM-DD')" : $"DATE_FORMAT({id}, '%Y-%m-%d')";
            case CanonicalType.Decimal:
                if (column.Scale is not (>= 0 and <= 38))
                {
                    throw new InvalidOperationException("unsupported_decimal_checksum");
                }

                var scale = column.Scale.Value;
                if (oracle)
                {
                    var mask = new string('9', Math.Max(0, 37 - scale)) + "0" + (scale == 0 ? "" : "D" + new string('0', scale));
                    return $"TO_CHAR({id}, 'FM{mask}', 'NLS_NUMERIC_CHARACTERS=''.,''')";
                }

                id = $"CAST({id} AS DECIMAL(38,{scale}))";
                break;
            case CanonicalType.Int32:
            case CanonicalType.Int64:
                if (oracle)
                {
                    return $"TO_CHAR({id}, 'TM9', 'NLS_NUMERIC_CHARACTERS=''.,''')";
                }
                break;
            case CanonicalType.Double:
            case CanonicalType.Binary:
                throw new InvalidOperationException($"unsupported_checksum_type: '{column.Name}'.");
        }

        return dialect switch
        {
            FingerprintDialect.MySql => $"CAST({id} AS CHAR CHARACTER SET utf8mb4)",
            FingerprintDialect.Doris => $"CAST({id} AS STRING)",
            _ => id
        };
    }
}
