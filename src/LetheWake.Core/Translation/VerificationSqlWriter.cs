using LetheWake.Contracts;
using LetheWake.Core.Mapping;

namespace LetheWake.Core.Translation;

public static class VerificationSqlWriter
{
    public static SqlStatement Read(string db, TableSyncConfig table, IReadOnlyList<string[]>? requested)
    {
        var sql = $"SELECT {Projection(table)} FROM {NameGuard.QuoteBacktick(db)}.{NameGuard.QuoteBacktick(table.TargetTable)}";
        if (requested is null) return new(sql, []);
        if (requested.Count is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(requested));
        var keys = TargetKey.Resolve(table);
        var parameters = new List<SqlParam>();
        var clauses = new List<string>();
        foreach (var values in requested)
        {
            if (values.Length != keys.Count) throw new InvalidOperationException("verification_key_invalid");
            var terms = new List<string>();
            for (int i = 0; i < keys.Count; i++)
            {
                var name = $"@v{parameters.Count}";
                parameters.Add(new(name, values[i]));
                terms.Add($"{NameGuard.QuoteBacktick(keys[i])}={name}");
            }
            clauses.Add("(" + string.Join(" AND ", terms) + ")");
        }
        return new(sql + " WHERE " + string.Join(" OR ", clauses), parameters);
    }

    public static string Projection(TableSyncConfig table)
    {
        var decisions = table.ResolvedSchema is null ? null :
            MappingExecutionPolicy.RequireDecisionsForTable(table.ResolvedSchema, table);
        return string.Join(", ", table.Columns.Select((name, i) =>
        {
            var id = NameGuard.QuoteBacktick(name);
            // MySqlDecimal cannot parse Doris scales above 30. Preserve the server digits.
            if (decisions == null || !DorisTargetTypes.TryParse(decisions[i].TargetType, out var type)) return id;
            if (type.Kind == DorisTargetKind.Decimal) return $"CAST({id} AS STRING) AS {id}";
            if (type.Kind != DorisTargetKind.Double) return id;
            // Doris text protocol rounds DOUBLE to fewer than 17 significant digits.
            // Scale by powers of two only. Two guard bits tolerate a rounded log2
            // near powers of two. Clamping keeps the divisor finite for subnormals.
            var exponent = $"CAST(GREATEST(-1022, LEAST(1023, FLOOR(LOG2(ABS({id}))))) AS INT)";
            var mantissa = $"CAST(({id} / POW(2, {exponent})) * 18014398509481984 AS BIGINT)";
            return $"CASE WHEN {id} IS NULL THEN NULL WHEN {id}=0 THEN '0:0' " +
                $"ELSE CONCAT(CAST({mantissa} AS STRING), ':', CAST(({exponent}-54) AS STRING)) END AS {id}";
        }));
    }
}
