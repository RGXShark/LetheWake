using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// Single emission point for all Oracle dialect SQL statements. All identifiers pass through NameGuard
/// and all runtime values are emitted exclusively as named bind parameters (:name).
/// </summary>
public static class OracleSqlWriter
{
    public static SqlStatement WriteSelect(TableSyncConfig table, SplitSpec split)
    {
        if (table.Columns.Count == 0)
        {
            throw new InvalidOperationException($"Table '{table.Name}' has no resolved columns.");
        }

        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var selectCols = string.Join(", ", table.Columns.Select(c => NameGuard.QuoteDouble(c, "column")));

        return split switch
        {
            FullScanSplit => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable}",
                []),

            OracleRowIdRangeSplit rowId => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} WHERE ROWID BETWEEN CHARTOROWID(:rid_start) AND CHARTOROWID(:rid_end)",
                [
                    new SqlParam("rid_start", rowId.StartRowId),
                    new SqlParam("rid_end", rowId.EndRowId)
                ]),

            NumericRangeSplit range => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} WHERE {NameGuard.QuoteDouble(range.ColumnName, "column")} >= :pk_start AND {NameGuard.QuoteDouble(range.ColumnName, "column")} <= :pk_end",
                [
                    new SqlParam("pk_start", range.StartInclusive),
                    new SqlParam("pk_end", range.EndInclusive)
                ]),

            TimeRangeSplit range => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} WHERE {NameGuard.QuoteDouble(range.ColumnName, "column")} >= :p_start AND {NameGuard.QuoteDouble(range.ColumnName, "column")} < :p_end",
                [
                    new SqlParam("p_start", range.StartInclusive),
                    new SqlParam("p_end", range.EndExclusive)
                ]),

            UpdateTimeSinceSplit inc => new SqlStatement(
                $"SELECT {selectCols} FROM {qualifiedTable} WHERE {NameGuard.QuoteDouble(inc.ColumnName, "column")} >= :wm_since ORDER BY {NameGuard.QuoteDouble(inc.ColumnName, "column")}",
                [
                    new SqlParam("wm_since", inc.SinceInclusive)
                ]),

            OracleMlogSinceSplit mlog => WriteMlogSelect(table, mlog),

            PreviewLimitSplit preview => new SqlStatement(
                $"SELECT * FROM (SELECT {selectCols} FROM {qualifiedTable}) WHERE ROWNUM <= :row_limit",
                [new SqlParam("row_limit", Math.Clamp(preview.Limit, 1, 200))]),

            _ => throw new NotSupportedException($"OracleSqlWriter does not support split type '{split.GetType().Name}'.")
        };
    }

    public static SqlStatement WriteExtentRangesQuery(string? ownerSchema, string tableName, int buckets)
    {
        var validTable = NameGuard.ValidateIdentifier(tableName, "table");
        if (string.IsNullOrWhiteSpace(ownerSchema))
        {
            const string userSql = """
                SELECT
                    DBMS_ROWID.ROWID_CREATE(1, o.data_object_id, e.relative_fno, e.block_id, 0) AS start_rid,
                    DBMS_ROWID.ROWID_CREATE(1, o.data_object_id, e.relative_fno, e.block_id + e.blocks - 1, 32767) AS end_rid
                FROM (
                    SELECT relative_fno, block_id, blocks,
                           NTILE(:buckets) OVER (ORDER BY relative_fno, block_id) AS grp
                    FROM user_extents
                    WHERE segment_name = UPPER(:table_name)
                      AND segment_type LIKE 'TABLE%'
                ) e
                JOIN user_objects o
                  ON o.object_name = UPPER(:table_name)
                 AND o.data_object_id IS NOT NULL
                WHERE e.grp IS NOT NULL
                """;
            return new SqlStatement(userSql, [new SqlParam("buckets", buckets), new SqlParam("table_name", validTable)]);
        }

        var validOwner = NameGuard.ValidateIdentifier(ownerSchema, "schema");
        const string dbaSql = """
            SELECT
                DBMS_ROWID.ROWID_CREATE(1, o.data_object_id, e.relative_fno, e.block_id, 0) AS start_rid,
                DBMS_ROWID.ROWID_CREATE(1, o.data_object_id, e.relative_fno, e.block_id + e.blocks - 1, 32767) AS end_rid
            FROM (
                SELECT relative_fno, block_id, blocks,
                       NTILE(:buckets) OVER (ORDER BY relative_fno, block_id) AS grp
                FROM dba_extents
                WHERE owner = UPPER(:owner_name)
                  AND segment_name = UPPER(:table_name)
                  AND segment_type LIKE 'TABLE%'
            ) e
            JOIN all_objects o
              ON o.owner = UPPER(:owner_name)
             AND o.object_name = UPPER(:table_name)
             AND o.data_object_id IS NOT NULL
            WHERE e.grp IS NOT NULL
            """;

        return new SqlStatement(
            dbaSql,
            [
                new SqlParam("buckets", buckets),
                new SqlParam("owner_name", validOwner),
                new SqlParam("table_name", validTable)
            ]);
    }

    public static SqlStatement WriteDescribeColumnsQuery(string? ownerSchema, string tableName)
    {
        var validTable = NameGuard.ValidateIdentifier(tableName, "table");
        if (string.IsNullOrWhiteSpace(ownerSchema))
        {
            const string sql = """
                SELECT column_name, data_type, nullable, data_precision, data_scale, data_length
                FROM user_tab_columns
                WHERE table_name = UPPER(:table_name)
                ORDER BY column_id
                """;
            return new SqlStatement(sql, [new SqlParam("table_name", validTable)]);
        }

        var validOwner = NameGuard.ValidateIdentifier(ownerSchema, "schema");
        const string allSql = """
            SELECT column_name, data_type, nullable, data_precision, data_scale, data_length
            FROM all_tab_columns
            WHERE owner = UPPER(:owner_name)
              AND table_name = UPPER(:table_name)
            ORDER BY column_id
            """;
        return new SqlStatement(
            allSql,
            [new SqlParam("owner_name", validOwner), new SqlParam("table_name", validTable)]);
    }

    public static SqlStatement WritePrimaryKeysQuery(string? ownerSchema, string tableName)
    {
        var validTable = NameGuard.ValidateIdentifier(tableName, "table");
        if (string.IsNullOrWhiteSpace(ownerSchema))
        {
            const string sql = """
                SELECT cols.column_name
                FROM user_constraints cons
                JOIN user_cons_columns cols
                  ON cons.constraint_name = cols.constraint_name
                WHERE cons.constraint_type = 'P'
                  AND cons.table_name = UPPER(:table_name)
                ORDER BY cols.position
                """;
            return new SqlStatement(sql, [new SqlParam("table_name", validTable)]);
        }

        var validOwner = NameGuard.ValidateIdentifier(ownerSchema, "schema");
        const string allSql = """
            SELECT cols.column_name
            FROM all_constraints cons
            JOIN all_cons_columns cols
              ON cons.owner = cols.owner
             AND cons.constraint_name = cols.constraint_name
            WHERE cons.constraint_type = 'P'
              AND cons.owner = UPPER(:owner_name)
              AND cons.table_name = UPPER(:table_name)
            ORDER BY cols.position
            """;
        return new SqlStatement(
            allSql,
            [new SqlParam("owner_name", validOwner), new SqlParam("table_name", validTable)]);
    }

    public static SqlStatement WriteTimeBoundsQuery(TableSyncConfig table, string timeColumn)
    {
        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var col = NameGuard.QuoteDouble(timeColumn, "partition column");
        return new SqlStatement($"SELECT MIN({col}), MAX({col}) FROM {qualifiedTable}", []);
    }

    public static SqlStatement WritePrimaryKeyBoundsQuery(TableSyncConfig table, string pkColumn)
    {
        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var pk = NameGuard.QuoteDouble(pkColumn, "primary key");
        return new SqlStatement($"SELECT MIN({pk}), MAX({pk}) FROM {qualifiedTable}", []);
    }

    public static SqlStatement WritePartitionFingerprintsQuery(TableSyncConfig table, DateOnly fromDay, DateOnly toDay)
    {
        if (string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            throw new InvalidOperationException($"Table '{table.Name}' requires PartitionColumn for inspection.");
        }

        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var partCol = NameGuard.QuoteDouble(table.PartitionColumn, "partition column");
        var checksumExpr = string.IsNullOrWhiteSpace(table.ChecksumNumericColumn)
            ? "NULL"
            : $"SUM({NameGuard.QuoteDouble(table.ChecksumNumericColumn, "checksum column")})";
        var hashExpr = BuildMd5HashSumExpr(table.ChecksumColumns);

        var sql = $"""
            SELECT TRUNC({partCol}) AS p_day, COUNT(*) AS row_cnt, {checksumExpr} AS chk_sum, {hashExpr} AS hash_sum
            FROM {qualifiedTable}
            WHERE {partCol} >= :from_ts AND {partCol} < :to_ts
            GROUP BY TRUNC({partCol})
            ORDER BY p_day
            """;

        return new SqlStatement(
            sql,
            [
                new SqlParam("from_ts", fromDay.ToDateTime(TimeOnly.MinValue)),
                new SqlParam("to_ts", toDay.AddDays(1).ToDateTime(TimeOnly.MinValue))
            ]);
    }

    public static SqlStatement WritePurgeMlogStatement(string? ownerSchema, string mlogTable, long lastSequenceInclusive)
    {
        var mlog = FormatObject(ownerSchema, mlogTable);
        return new SqlStatement(
            $"DELETE FROM {mlog} WHERE SEQUENCE$$ <= :last_seq",
            [new SqlParam("last_seq", lastSequenceInclusive)]);
    }

    public static CanonicalType MapNativeType(string nativeType, int? precision, int? scale)
    {
        var upper = nativeType.ToUpperInvariant();
        if (upper.StartsWith("TIMESTAMP", StringComparison.Ordinal) || upper == "DATE")
        {
            return CanonicalType.DateTime;
        }

        if (upper is "NUMBER" or "NUMERIC" or "DECIMAL")
        {
            if (scale is 0 && precision is <= 9)
            {
                return CanonicalType.Int32;
            }

            if (scale is 0 && precision is <= 18)
            {
                return CanonicalType.Int64;
            }

            return CanonicalType.Decimal;
        }

        if (upper is "BINARY_FLOAT" or "BINARY_DOUBLE" or "FLOAT")
        {
            return CanonicalType.Double;
        }

        if (upper is "RAW" or "LONG RAW" or "BLOB")
        {
            return CanonicalType.Binary;
        }

        return CanonicalType.String;
    }

    private static SqlStatement WriteMlogSelect(TableSyncConfig table, OracleMlogSinceSplit mlog)
    {
        if (mlog.PrimaryKeys.Count == 0)
        {
            throw new InvalidOperationException($"Table '{table.Name}' requires PrimaryKeys for OracleMlog sync.");
        }

        var baseTable = FormatObject(table.SourceSchema, table.SourceTable);
        var mlogTable = FormatObject(table.SourceSchema, mlog.MlogTableName);
        var pkList = string.Join(", ", mlog.PrimaryKeys.Select(pk => NameGuard.QuoteDouble(pk, "primary key")));
        var joinCond = string.Join(" AND ", mlog.PrimaryKeys.Select(pk =>
            $"b.{NameGuard.QuoteDouble(pk, "primary key")} = c.{NameGuard.QuoteDouble(pk, "primary key")}"));

        var pkSet = new HashSet<string>(mlog.PrimaryKeys, StringComparer.OrdinalIgnoreCase);
        var selectCols = string.Join(", ", table.Columns.Select(col =>
        {
            var q = NameGuard.QuoteDouble(col, "column");
            return pkSet.Contains(col) ? $"COALESCE(b.{q}, c.{q}) AS {q}" : $"b.{q}";
        }));

        var innerSql = $"""
            WITH latest_changes AS (
                SELECT {pkList}, DMLTYPE$$, SEQUENCE$$,
                       ROW_NUMBER() OVER (PARTITION BY {pkList} ORDER BY SEQUENCE$$ DESC) AS rn
                FROM {mlogTable}
                WHERE SEQUENCE$$ > :last_seq
            )
            SELECT {selectCols}, c.DMLTYPE$$, c.SEQUENCE$$
            FROM latest_changes c
            LEFT JOIN {baseTable} b ON {joinCond}
            WHERE c.rn = 1
            ORDER BY c.SEQUENCE$$
            """;

        if (mlog.MaxRows is > 0)
        {
            var boundedSql = $"SELECT * FROM ({innerSql}) WHERE ROWNUM <= :max_rows";
            return new SqlStatement(
                boundedSql,
                [new SqlParam("last_seq", mlog.LastSequenceExclusive), new SqlParam("max_rows", mlog.MaxRows.Value)]);
        }

        return new SqlStatement(innerSql, [new SqlParam("last_seq", mlog.LastSequenceExclusive)]);
    }

    private static string BuildMd5HashSumExpr(IReadOnlyList<string> columns)
    {
        if (columns.Count == 0)
        {
            return "NULL";
        }

        var parts = columns.Select(c => $"NVL(TO_CHAR({NameGuard.QuoteDouble(c, "checksum column")}), '')");
        var concat = string.Join(" || '|' || ", parts);
        return $"SUM(TO_NUMBER(SUBSTR(RAWTOHEX(STANDARD_HASH({concat}, 'MD5')), 1, 8), 'XXXXXXXX'))";
    }

    private static string FormatObject(string? schema, string name)
    {
        return string.IsNullOrWhiteSpace(schema)
            ? NameGuard.QuoteDouble(name, "table")
            : $"{NameGuard.QuoteDouble(schema, "schema")}.{NameGuard.QuoteDouble(name, "table")}";
    }
}
