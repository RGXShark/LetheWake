using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// Single emission point for all Apache Doris 4.x SQL and DDL statements.
/// </summary>
public static class DorisSqlWriter
{
    public static IReadOnlyList<SqlStatement> WriteWideTableCommands(string database, WideTableConfig definition)
    {
        NameGuard.ValidateIdentifier(definition.Name, "wide table");
        if (definition.Kind == WideTableKind.AsyncMv)
        {
            return [new SqlStatement(WriteCreateAsyncMaterializedViewDdl(database, definition), [])];
        }
        if (definition.Kind != WideTableKind.SqlScript) throw new ArgumentException("invalid_wide_table_kind");
        var commands = SplitSqlStatements(definition.QuerySql);
        if (commands.Count == 0) throw new InvalidOperationException("script_empty");
        return commands.Select(sql => new SqlStatement(sql, [])).ToArray();
    }

    public static SqlStatement WritePartitionFingerprintsQuery(
        string database,
        TableSyncConfig table,
        DateOnly fromDay,
        DateOnly toDay,
        string? temporaryPartitionName = null)
    {
        if (string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            throw new InvalidOperationException(
                $"Table '{table.Name}' must define PartitionColumn to run partition inspection.");
        }

        var qualifiedTable = FormatObject(database, table.TargetTable);
        if (temporaryPartitionName is not null)
        {
            qualifiedTable += $" TEMPORARY PARTITION ({NameGuard.QuoteBacktick(temporaryPartitionName, "temporary partition")})";
        }
        var partCol = NameGuard.QuoteBacktick(table.PartitionColumn, "partition column");
        var checksumExpr = string.IsNullOrWhiteSpace(table.ChecksumNumericColumn)
            ? "NULL"
            : $"CAST(SUM({NameGuard.QuoteBacktick(table.ChecksumNumericColumn, "checksum column")}) AS DECIMAL(38,{FingerprintSqlWriter.SumScale(table)}))";
        var hashExpr = FingerprintSqlWriter.HashSum(table, FingerprintDialect.Doris);

        var sql = $"""
            SELECT DATE({partCol}) AS p_day, COUNT(*) AS row_cnt, {checksumExpr} AS chk_sum, {hashExpr} AS hash_sum
            FROM {qualifiedTable}
            WHERE {partCol} >= @fromTs AND {partCol} < @toTs
            GROUP BY DATE({partCol})
            ORDER BY p_day
            """;

        return new SqlStatement(
            sql,
            [
                new SqlParam("@fromTs", fromDay.ToDateTime(TimeOnly.MinValue)),
                new SqlParam("@toTs", toDay.AddDays(1).ToDateTime(TimeOnly.MinValue))
            ]);
    }

    public static SqlStatement WriteAddTemporaryPartition(
        string database,
        string targetTable,
        string tempPartitionName,
        DateOnly partitionDay)
    {
        var qualifiedTable = FormatObject(database, targetTable);
        var tempPart = NameGuard.QuoteBacktick(tempPartitionName, "temporary partition");
        var start = partitionDay.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss");
        var end = partitionDay.AddDays(1).ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss");

        return new SqlStatement(
            $"ALTER TABLE {qualifiedTable} ADD TEMPORARY PARTITION {tempPart} VALUES [('{start}'), ('{end}'))",
            []);
    }

    public static SqlStatement WriteAddFormalPartitionIfNotExists(
        string database,
        string targetTable,
        string formalPartitionName,
        DateOnly partitionDay)
    {
        var qualifiedTable = FormatObject(database, targetTable);
        var part = NameGuard.QuoteBacktick(formalPartitionName, "partition");
        var start = partitionDay.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss");
        var end = partitionDay.AddDays(1).ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss");

        return new SqlStatement(
            $"ALTER TABLE {qualifiedTable} ADD PARTITION IF NOT EXISTS {part} VALUES [('{start}'), ('{end}'))",
            []);
    }

    public static SqlStatement WriteReplacePartition(
        string database,
        string targetTable,
        string formalPartitionName,
        string tempPartitionName)
    {
        var qualifiedTable = FormatObject(database, targetTable);
        var formal = NameGuard.QuoteBacktick(formalPartitionName, "partition");
        var temp = NameGuard.QuoteBacktick(tempPartitionName, "temporary partition");

        return new SqlStatement(
            $"ALTER TABLE {qualifiedTable} REPLACE PARTITION ({formal}) WITH TEMPORARY PARTITION ({temp})",
            []);
    }

    public static SqlStatement WriteDropTemporaryPartitionIfExists(
        string database,
        string targetTable,
        string tempPartitionName)
    {
        var qualifiedTable = FormatObject(database, targetTable);
        var temp = NameGuard.QuoteBacktick(tempPartitionName, "temporary partition");
        return new SqlStatement($"ALTER TABLE {qualifiedTable} DROP TEMPORARY PARTITION IF EXISTS {temp}", []);
    }

    public static SqlStatement WriteShowPartitions(string database, string targetTable)
    {
        return new SqlStatement($"SHOW PARTITIONS FROM {FormatObject(database, targetTable)}", []);
    }

    public static SqlStatement WriteRefreshMaterializedView(string database, string mvName)
    {
        return new SqlStatement($"REFRESH MATERIALIZED VIEW {FormatObject(database, mvName)} AUTO", []);
    }

    /// <summary>
    /// Generates an Apache Doris 4.x Unique Key (Merge-on-Write) CREATE TABLE DDL from a canonical TableSchema.
    /// Places key columns first (required by Doris) and appends AUTO PARTITION BY RANGE when PartitionColumn is set.
    /// </summary>
    public static string WriteCreateTableDdl(string database, TableSyncConfig config, TableSchema schema)
    {
        var qualifiedTable = FormatObject(database, config.TargetTable);

        var keyNames = TargetKey.Resolve(config, schema);
        var projection = SchemaFingerprint.Project(schema, config);

        // Doris requires UNIQUE KEY columns to appear first in the column list in the same order.
        var byName = projection.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var orderedColumns = new List<ColumnSchema>(projection.Count);
        foreach (var k in keyNames)
        {
            orderedColumns.Add(byName[k]);
        }

        foreach (var col in projection)
        {
            if (!keyNames.Contains(col.Name, StringComparer.OrdinalIgnoreCase))
            {
                orderedColumns.Add(col);
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {qualifiedTable} (");
        for (var i = 0; i < orderedColumns.Count; i++)
        {
            var c = orderedColumns[i];
            var isKey = keyNames.Contains(c.Name, StringComparer.OrdinalIgnoreCase);
            var dorisType = MapToDorisType(c);
            var nullClause = isKey || !c.Nullable ? "NOT NULL" : "NULL";
            var comma = i < orderedColumns.Count - 1 ? "," : string.Empty;
            sb.AppendLine($"    {NameGuard.QuoteBacktick(c.Name, "column")} {dorisType} {nullClause}{comma}");
        }

        sb.AppendLine(")");
        var quotedKeys = string.Join(", ", keyNames.Select(k => NameGuard.QuoteBacktick(k, "key column")));
        sb.AppendLine($"UNIQUE KEY({quotedKeys})");

        if (!string.IsNullOrWhiteSpace(config.PartitionColumn))
        {
            var partCol = NameGuard.QuoteBacktick(config.PartitionColumn, "partition column");
            sb.AppendLine($"AUTO PARTITION BY RANGE (date_trunc({partCol}, 'day')) ()");
        }

        var hashKey = NameGuard.QuoteBacktick(keyNames[0], "hash column");
        sb.AppendLine($"DISTRIBUTED BY HASH({hashKey}) BUCKETS AUTO");
        sb.AppendLine("PROPERTIES (");
        sb.AppendLine("    \"enable_unique_key_merge_on_write\" = \"true\"");
        sb.Append(");");

        return sb.ToString();
    }

    public static SqlStatement WriteListMaterializedViews(string database) =>
        DorisLoadSqlWriter.WriteListMaterializedViews(database);

    public static string WriteDropMaterializedView(string database, string materializedViewName)
    {
        var qualifiedMv = FormatObject(database, materializedViewName);
        return $"DROP MATERIALIZED VIEW IF EXISTS {qualifiedMv}";
    }

    public static SqlStatement WritePreviewWideTable(string database, string wideTableName, int limit)
    {
        var qualified = FormatObject(database, wideTableName);
        var bounded = Math.Clamp(limit, 1, 100);
        return new SqlStatement($"SELECT * FROM {qualified} LIMIT @limit", [new SqlParam("@limit", bounded)]);
    }

    public static string WriteCreateAsyncMaterializedViewDdl(string database, WideTableConfig wideTable)
    {
        ArgumentNullException.ThrowIfNull(wideTable);
        var qualifiedMv = FormatObject(database, wideTable.Name);
        var query = (wideTable.QuerySql ?? string.Empty).Trim().TrimEnd(';').Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException($"Wide table '{wideTable.Name}' requires a non-empty SELECT QuerySql.");
        }

        var grace = Math.Clamp(wideTable.GracePeriodSeconds, 0, 86400);
        var sb = new StringBuilder();
        sb.AppendLine($"CREATE MATERIALIZED VIEW IF NOT EXISTS {qualifiedMv}");
        sb.AppendLine("BUILD IMMEDIATE");
        sb.AppendLine("REFRESH AUTO ON MANUAL");

        if (!string.IsNullOrWhiteSpace(wideTable.PartitionColumn))
        {
            var partCol = NameGuard.QuoteBacktick(wideTable.PartitionColumn, "partition column");
            sb.AppendLine($"PARTITION BY ({partCol})");
        }

        if (!string.IsNullOrWhiteSpace(wideTable.DistributedByColumn))
        {
            var hashCol = NameGuard.QuoteBacktick(wideTable.DistributedByColumn, "distributed column");
            sb.AppendLine($"DISTRIBUTED BY HASH({hashCol}) BUCKETS AUTO");
        }
        else
        {
            sb.AppendLine("DISTRIBUTED BY RANDOM BUCKETS AUTO");
        }

        sb.AppendLine("PROPERTIES (");
        sb.AppendLine($"    \"grace_period\" = \"{grace}\"");
        sb.AppendLine(")");
        sb.AppendLine("AS");
        sb.Append(query);
        sb.Append(';');
        return sb.ToString();
    }

    public static IReadOnlyList<string> SplitSqlStatements(string script)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(script))
        {
            return list;
        }

        var sb = new StringBuilder();
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inBacktick = false;

        for (var i = 0; i < script.Length; i++)
        {
            var c = script[i];
            if (c == '\'' && !inDoubleQuote && !inBacktick)
            {
                inSingleQuote = !inSingleQuote;
                sb.Append(c);
            }
            else if (c == '"' && !inSingleQuote && !inBacktick)
            {
                inDoubleQuote = !inDoubleQuote;
                sb.Append(c);
            }
            else if (c == '`' && !inSingleQuote && !inDoubleQuote)
            {
                inBacktick = !inBacktick;
                sb.Append(c);
            }
            else if (c == ';' && !inSingleQuote && !inDoubleQuote && !inBacktick)
            {
                var stmt = sb.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(stmt))
                {
                    list.Add(stmt);
                }

                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        var tail = sb.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(tail))
        {
            list.Add(tail);
        }

        return list;
    }

    private static string MapToDorisType(ColumnSchema column)
    {
        return column.CanonicalType switch
        {
            CanonicalType.Boolean => "BOOLEAN",
            CanonicalType.Int32 => "INT",
            CanonicalType.Int64 => "BIGINT",
            CanonicalType.Double => "DOUBLE",
            CanonicalType.Date => "DATE",
            CanonicalType.DateTime => "DATETIME(6)",
            CanonicalType.Decimal => FormatDecimalType(column.Precision, column.Scale),
            CanonicalType.Binary => "STRING",
            _ => column.MaxLength is > 0 and <= 65533
                ? $"VARCHAR({Math.Clamp(column.MaxLength.Value * 2, 64, 65533)})"
                : "STRING"
        };
    }

    private static string FormatDecimalType(int? precision, int? scale)
    {
        if (precision is not (>= 1 and <= 38) || scale is not (>= 0 and <= 38))
        {
            throw new InvalidOperationException("decimal_mapping_requires_explicit_precision");
        }

        var p = Math.Max(precision.Value, scale.Value);
        var s = scale.Value;
        return $"DECIMAL({p}, {s})";
    }

    private static string FormatObject(string database, string name)
    {
        return $"{NameGuard.QuoteBacktick(database, "database")}.{NameGuard.QuoteBacktick(name, "table")}";
    }
}
