using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// Single emission point for all MySQL dialect SQL statements. All identifiers pass through NameGuard
/// and all runtime values are emitted exclusively as @name parameters.
/// </summary>
public static class MySqlSqlWriter
{
    public static SqlStatement WriteSelect(TableSyncConfig table, SplitSpec split)
    {
        if (table.Columns.Count == 0)
        {
            throw new InvalidOperationException($"Table '{table.Name}' has no resolved columns.");
        }

        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var selectCols = string.Join(", ", table.Columns.Select(c => NameGuard.QuoteBacktick(c, "column")));

        return split switch
        {
            FullScanSplit => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable}",
                []),

            NumericRangeSplit range => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} WHERE {NameGuard.QuoteBacktick(range.ColumnName, "column")} >= @pk_start AND {NameGuard.QuoteBacktick(range.ColumnName, "column")} <= @pk_end",
                [
                    new SqlParam("@pk_start", range.StartInclusive),
                    new SqlParam("@pk_end", range.EndInclusive)
                ]),

            TimeRangeSplit range => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} WHERE {NameGuard.QuoteBacktick(range.ColumnName, "column")} >= @p_start AND {NameGuard.QuoteBacktick(range.ColumnName, "column")} < @p_end",
                [
                    new SqlParam("@p_start", range.StartInclusive),
                    new SqlParam("@p_end", range.EndExclusive)
                ]),

            UpdateTimeSinceSplit inc => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} WHERE {NameGuard.QuoteBacktick(inc.ColumnName, "column")} >= @wm_since ORDER BY {NameGuard.QuoteBacktick(inc.ColumnName, "column")}",
                [
                    new SqlParam("@wm_since", inc.SinceInclusive)
                ]),

            PreviewLimitSplit preview => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} LIMIT @row_limit",
                [new SqlParam("@row_limit", Math.Clamp(preview.Limit, 1, 200))]),

            _ => throw new NotSupportedException($"MySqlSqlWriter does not support split type '{split.GetType().Name}'.")
        };
    }

    public static SqlStatement WritePrimaryKeyBoundsQuery(TableSyncConfig table, string pkColumn)
    {
        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var pk = NameGuard.QuoteBacktick(pkColumn, "primary key");
        return new SqlStatement($"SELECT MIN({pk}), MAX({pk}) FROM {qualifiedTable}", []);
    }

    public static SqlStatement WriteDescribeColumnsQuery(string? schemaName, string tableName)
    {
        var validTable = NameGuard.ValidateIdentifier(tableName, "table");
        if (string.IsNullOrWhiteSpace(schemaName))
        {
            const string sql = """
                SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE, NUMERIC_PRECISION, NUMERIC_SCALE, CHARACTER_MAXIMUM_LENGTH, COLUMN_KEY
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @table_name
                ORDER BY ORDINAL_POSITION
                """;
            return new SqlStatement(sql, [new SqlParam("@table_name", validTable)]);
        }

        var validSchema = NameGuard.ValidateIdentifier(schemaName, "schema");
        const string scopedSql = """
            SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE, NUMERIC_PRECISION, NUMERIC_SCALE, CHARACTER_MAXIMUM_LENGTH, COLUMN_KEY
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = @schema_name
              AND TABLE_NAME = @table_name
            ORDER BY ORDINAL_POSITION
            """;
        return new SqlStatement(
            scopedSql,
            [new SqlParam("@schema_name", validSchema), new SqlParam("@table_name", validTable)]);
    }

    public static SqlStatement WritePartitionFingerprintsQuery(TableSyncConfig table, DateOnly fromDay, DateOnly toDay)
    {
        if (string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            throw new InvalidOperationException($"Table '{table.Name}' requires PartitionColumn for inspection.");
        }

        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var partCol = NameGuard.QuoteBacktick(table.PartitionColumn, "partition column");
        var checksumExpr = string.IsNullOrWhiteSpace(table.ChecksumNumericColumn)
            ? "NULL"
            : $"CAST(SUM({NameGuard.QuoteBacktick(table.ChecksumNumericColumn, "checksum column")}) AS DECIMAL(38,6))";
        var hashExpr = BuildMd5HashSumExpr(table.ChecksumColumns);

        var sql = $"""
            SELECT DATE({partCol}) AS p_day, COUNT(*) AS row_cnt, {checksumExpr} AS chk_sum, {hashExpr} AS hash_sum
            FROM {qualifiedTable}
            WHERE {partCol} >= @from_ts AND {partCol} < @to_ts
            GROUP BY DATE({partCol})
            ORDER BY p_day
            """;

        return new SqlStatement(
            sql,
            [
                new SqlParam("@from_ts", fromDay.ToDateTime(TimeOnly.MinValue)),
                new SqlParam("@to_ts", toDay.AddDays(1).ToDateTime(TimeOnly.MinValue))
            ]);
    }

    private static string BuildMd5HashSumExpr(IReadOnlyList<string> columns)
    {
        if (columns.Count == 0)
        {
            return "NULL";
        }

        var parts = columns.Select(c => $"IFNULL(CAST({NameGuard.QuoteBacktick(c, "checksum column")} AS CHAR), '')");
        var concat = $"CONCAT_WS('|', {string.Join(", ", parts)})";
        return $"CAST(SUM(CONV(SUBSTR(MD5({concat}), 1, 8), 16, 10)) AS SIGNED)";
    }

    public static CanonicalType MapNativeType(string nativeType)
    {
        return nativeType.ToLowerInvariant() switch
        {
            "tinyint" or "smallint" or "mediumint" or "int" or "integer" => CanonicalType.Int32,
            "bigint" => CanonicalType.Int64,
            "decimal" or "numeric" => CanonicalType.Decimal,
            "float" or "double" => CanonicalType.Double,
            "bit" or "bool" or "boolean" => CanonicalType.Boolean,
            "date" => CanonicalType.Date,
            "datetime" or "timestamp" => CanonicalType.DateTime,
            "binary" or "varbinary" or "blob" or "mediumblob" or "longblob" => CanonicalType.Binary,
            _ => CanonicalType.String
        };
    }

    private static string FormatObject(string? schema, string name)
    {
        return string.IsNullOrWhiteSpace(schema)
            ? NameGuard.QuoteBacktick(name, "table")
            : $"{NameGuard.QuoteBacktick(schema, "schema")}.{NameGuard.QuoteBacktick(name, "table")}";
    }
}
