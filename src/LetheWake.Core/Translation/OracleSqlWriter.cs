using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// Single emission point for all Oracle dialect SQL statements. All identifiers pass through NameGuard
/// and all runtime values are emitted exclusively as named bind parameters (:name).
/// </summary>
public static class OracleSqlWriter
{
    public static SqlStatement WriteProbe() => new("SELECT 1 FROM DUAL", []);

    public static SqlStatement ListTables(string? schema) => string.IsNullOrWhiteSpace(schema)
        ? new("SELECT table_name FROM user_tables ORDER BY table_name FETCH FIRST 500 ROWS ONLY", [])
        : new("SELECT table_name FROM all_tables WHERE owner = UPPER(:owner) ORDER BY table_name FETCH FIRST 500 ROWS ONLY",
            [new SqlParam("owner", NameGuard.ValidateIdentifier(schema, "owner"))]);

    public static SqlStatement WriteSourceTimeQuery() => new("SELECT SYSDATE FROM DUAL", []);

    /// <summary>
    /// Database role and open mode observed from V$DATABASE. Only source facts: the caller decides
    /// what they mean. A permission error (ORA-00942 / ORA-01031) must be recorded as Unknown.
    /// </summary>
    public static SqlStatement WriteDatabaseRoleQuery() =>
        new("SELECT database_role, open_mode FROM v$database", []);

    /// <summary>
    /// Data Guard lag strings from V$DATAGUARD_STATS. The view returns no rows on a primary.
    /// VALUE is an interval string such as <c>+00 00:05:00</c>; an unreadable view is Unknown.
    /// </summary>
    public static SqlStatement WriteApplyLagQuery() =>
        new("SELECT name, value FROM v$dataguard_stats WHERE LOWER(name) IN ('apply lag', 'transport lag')", []);

    /// <summary>
    /// MLOG switch facts from ALL_MVIEW_LOGS / USER_MVIEW_LOGS. SEQUENCE = YES is the only evidence
    /// that an ordered SEQUENCE$$ column was requested. No fallback for unsequenced logs exists.
    /// </summary>
    public static SqlStatement WriteMlogSwitchQuery(string? ownerSchema, string logTable)
    {
        var validTable = NameGuard.ValidateIdentifier(logTable, "table");
        if (string.IsNullOrWhiteSpace(ownerSchema))
        {
            const string userSql = """
                SELECT "SEQUENCE", "PRIMARY_KEY", "ROWIDS"
                FROM user_mview_logs
                WHERE log_table = UPPER(:log_table)
                """;
            return new SqlStatement(userSql, [new SqlParam("log_table", validTable)]);
        }

        var validOwner = NameGuard.ValidateIdentifier(ownerSchema, "schema");
        const string allSql = """
            SELECT "SEQUENCE", "PRIMARY_KEY", "ROWIDS"
            FROM all_mview_logs
            WHERE log_owner = UPPER(:owner_name)
              AND log_table = UPPER(:log_table)
            """;
        return new SqlStatement(allSql,
            [new SqlParam("owner_name", validOwner), new SqlParam("log_table", validTable)]);
    }

    /// <summary>MIN/MAX/COUNT of SEQUENCE$$ for bootstrap facts (non-zero start detection).</summary>
    public static SqlStatement WriteMlogSequenceBoundsQuery(string? ownerSchema, string logTable)
    {
        var mlog = FormatObject(ownerSchema, logTable);
        return new SqlStatement($"SELECT MIN(SEQUENCE$$), MAX(SEQUENCE$$), COUNT(*) FROM {mlog}", []);
    }

    /// <summary>
    /// Ordered list of the visible SEQUENCE$$ values after an exclusive checkpoint. This is the raw
    /// evidence for <see cref="OracleMlogSequenceRules.Evaluate"/>: the evaluator, not MAX(sequence),
    /// decides the safe advance.
    /// </summary>
    public static SqlStatement WriteMlogVisibleSequenceListQuery(
        string? ownerSchema, string logTable, long afterExclusive, int maxRows)
    {
        if (afterExclusive < 0)
        {
            throw new InvalidOperationException("mlog_range_invalid");
        }

        if (maxRows <= 0)
        {
            throw new InvalidOperationException("mlog_range_invalid");
        }

        var mlog = FormatObject(ownerSchema, logTable);
        return new SqlStatement(
            $"SELECT SEQUENCE$$ FROM {mlog} WHERE SEQUENCE$$ > :last_seq ORDER BY SEQUENCE$$ FETCH FIRST :max_rows ROWS ONLY",
            [new SqlParam("last_seq", afterExclusive), new SqlParam("max_rows", maxRows)]);
    }

    public static SqlStatement WriteSelect(TableSyncConfig table, SplitSpec split)
    {
        if (table.Columns.Count == 0)
        {
            throw new InvalidOperationException($"Table '{table.Name}' has no resolved columns.");
        }

        var qualifiedTable = FormatObject(table.SourceSchema, table.SourceTable);
        var selectCols = string.Join(", ", table.Columns.Select(c =>
            ProjectValue(table, c, NameGuard.QuoteDouble(c, "column"))));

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
                    SELECT relative_fno, block_id, blocks, partition_name,
                           NTILE(:buckets) OVER (ORDER BY relative_fno, block_id) AS grp
                    FROM user_extents
                    WHERE segment_name = UPPER(:table_name)
                      AND segment_type LIKE 'TABLE%'
                ) e
                JOIN user_objects o
                  ON o.object_name = UPPER(:table_name)
                 AND (o.subobject_name = e.partition_name OR (o.subobject_name IS NULL AND e.partition_name IS NULL))
                 AND o.object_type IN ('TABLE', 'TABLE PARTITION', 'TABLE SUBPARTITION')
                 AND o.data_object_id IS NOT NULL
                WHERE e.grp IS NOT NULL
                ORDER BY o.data_object_id, e.relative_fno, e.block_id
                """;
            return new SqlStatement(userSql, [new SqlParam("buckets", buckets), new SqlParam("table_name", validTable)]);
        }

        var validOwner = NameGuard.ValidateIdentifier(ownerSchema, "schema");
        const string dbaSql = """
            SELECT
                DBMS_ROWID.ROWID_CREATE(1, o.data_object_id, e.relative_fno, e.block_id, 0) AS start_rid,
                DBMS_ROWID.ROWID_CREATE(1, o.data_object_id, e.relative_fno, e.block_id + e.blocks - 1, 32767) AS end_rid
            FROM (
                SELECT relative_fno, block_id, blocks, partition_name,
                       NTILE(:buckets) OVER (ORDER BY relative_fno, block_id) AS grp
                FROM dba_extents
                WHERE owner = UPPER(:owner_name)
                  AND segment_name = UPPER(:table_name)
                  AND segment_type LIKE 'TABLE%'
            ) e
            JOIN all_objects o
              ON o.owner = UPPER(:owner_name)
             AND o.object_name = UPPER(:table_name)
             AND (o.subobject_name = e.partition_name OR (o.subobject_name IS NULL AND e.partition_name IS NULL))
             AND o.object_type IN ('TABLE', 'TABLE PARTITION', 'TABLE SUBPARTITION')
             AND o.data_object_id IS NOT NULL
            WHERE e.grp IS NOT NULL
            ORDER BY o.data_object_id, e.relative_fno, e.block_id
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
        return new SqlStatement($"SELECT MIN({col}), MAX({col}), COUNT(*) - COUNT({col}) FROM {qualifiedTable}", []);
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
            : $"TO_CHAR(CAST(SUM({NameGuard.QuoteDouble(table.ChecksumNumericColumn, "checksum column")}) AS NUMBER(38,{FingerprintSqlWriter.SumScale(table)})), 'TM9', 'NLS_NUMERIC_CHARACTERS=''.,''')";
        var hashExpr = FingerprintSqlWriter.HashSum(table, FingerprintDialect.Oracle);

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

    public static SqlStatement WritePurgeMlogStatement(
        string? ownerSchema, string mlogTable, long afterSequence, long lastSequenceInclusive)
    {
        if (afterSequence < 0 || afterSequence >= lastSequenceInclusive)
        {
            throw new InvalidOperationException("mlog_ack_range_invalid");
        }

        var mlog = FormatObject(ownerSchema, mlogTable);
        return new SqlStatement(
            $"DELETE FROM {mlog} WHERE SEQUENCE$$ > :after_seq AND SEQUENCE$$ <= :last_seq",
            [new SqlParam("after_seq", afterSequence), new SqlParam("last_seq", lastSequenceInclusive)]);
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

        if (mlog.LastSequenceExclusive < 0 || mlog.MaxRows is <= 0)
        {
            throw new InvalidOperationException("mlog_range_invalid");
        }

        var baseTable = FormatObject(table.SourceSchema, table.SourceTable);
        var mlogTable = FormatObject(table.SourceSchema, mlog.MlogTableName);
        var keys = TargetKey.Resolve(table with { PrimaryKeys = mlog.PrimaryKeys.ToList() });
        var logColumns = keys.Select(key => NameGuard.QuoteDouble(key, "target key")).ToArray();
        var keyList = string.Join(", ", logColumns);
        var joinCond = string.Join(" AND ", logColumns.Select(q => $"b.{q} = c.{q}"));
        var selectCols = string.Join(", ", table.Columns.Select(col =>
        {
            var q = NameGuard.QuoteDouble(col, "column");
            return ProjectValue(table, col, keys.Contains(col, StringComparer.OrdinalIgnoreCase) ? $"c.{q}" : $"b.{q}");
        }));

        // Verify a bounded prefix of visible raw events BEFORE deduplication. Reading
        // one additional sequence detects a duplicate straddling a batch boundary.
        // On a gap (e.g. a still-open earlier transaction), fail the WHOLE prefix.
        // Log columns must include the old partition value, even for deleted keys.
        var ordered = $"""
            SELECT {keyList}, SEQUENCE$$
            FROM {mlogTable}
            WHERE SEQUENCE$$ > :last_seq OR SEQUENCE$$ IS NULL
            ORDER BY SEQUENCE$$ NULLS FIRST
            """;
        var sample = mlog.MaxRows.HasValue
            ? $"SELECT * FROM ({ordered}) WHERE ROWNUM <= :max_rows + 1"
            : ordered;
        var limit = mlog.MaxRows.HasValue ? "WHERE lw_pos <= :max_rows" : string.Empty;
        // Re-read each touched target key at the same statement snapshot. A base
        // row still present means upsert, even after delete/reinsert of the same key.
        var sql = $"""
            WITH numbered AS (
                SELECT {keyList}, SEQUENCE$$,
                       ROW_NUMBER() OVER (ORDER BY SEQUENCE$$ NULLS FIRST) AS lw_pos,
                       LEAD(SEQUENCE$$) OVER (ORDER BY SEQUENCE$$ NULLS FIRST) AS lw_next
                FROM ({sample})
            ), latest_changes AS (
                SELECT {keyList}, SEQUENCE$$,
                       MIN(CASE WHEN SEQUENCE$$ = :last_seq + lw_pos
                                     AND (lw_next IS NULL OR lw_next > SEQUENCE$$)
                                THEN 1 ELSE 0 END) OVER () AS lw_complete,
                       ROW_NUMBER() OVER (PARTITION BY {keyList} ORDER BY SEQUENCE$$ DESC) AS lw_rank
                FROM numbered
                {limit}
            )
            SELECT {selectCols},
                   CASE WHEN c.lw_complete = 0 THEN 'G'
                        WHEN b.{logColumns[0]} IS NULL THEN 'D' ELSE 'U' END AS lw_action,
                   c.SEQUENCE$$
            FROM latest_changes c
            LEFT JOIN {baseTable} b ON {joinCond}
            WHERE c.lw_rank = 1
            ORDER BY c.SEQUENCE$$
            """;
        var parameters = new List<SqlParam> { new("last_seq", mlog.LastSequenceExclusive) };
        if (mlog.MaxRows.HasValue)
        {
            parameters.Add(new SqlParam("max_rows", mlog.MaxRows.Value));
        }

        return new SqlStatement(sql, parameters);
    }

    private static string ProjectValue(TableSyncConfig table, string name, string value)
    {
        var column = table.ResolvedSchema?.Columns.FirstOrDefault(c =>
            c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (column is null)
        {
            return value;
        }

        var alias = NameGuard.QuoteDouble(name, "column");
        if (column.NativeType.Equals("BINARY_FLOAT", StringComparison.OrdinalIgnoreCase))
            return $"CAST({value} AS BINARY_DOUBLE) AS {alias}";

        if (column.CanonicalType == CanonicalType.Decimal)
        {
            // Avoid any round-trip through System.Decimal or a session-dependent decimal separator.
            return $"TO_CHAR({value}, 'TM9', 'NLS_NUMERIC_CHARACTERS=''.,''') AS {alias}";
        }

        if (column.CanonicalType == CanonicalType.DateTime)
        {
            if (column.Scale > 6)
            {
                throw new InvalidOperationException("timestamp_precision_exceeded");
            }

            if (column.NativeType.Contains("TIME ZONE", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("timestamp_zone_mapping_required");
            }
        }

        return value;
    }

    private static string FormatObject(string? schema, string name)
    {
        return string.IsNullOrWhiteSpace(schema)
            ? NameGuard.QuoteDouble(name, "table")
            : $"{NameGuard.QuoteDouble(schema, "schema")}.{NameGuard.QuoteDouble(name, "table")}";
    }
}
