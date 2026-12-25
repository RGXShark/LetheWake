using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

public static class DorisLoadSqlWriter
{
    public static SqlStatement WriteProbe() => new("SELECT 1", []);
    public static SqlStatement ListTables() => new("SHOW TABLES", []);

    public static SqlStatement WriteLoadHistory(string database, string label) =>
        new($"SHOW STREAM LOAD FROM {NameGuard.QuoteBacktick(database, "database")} WHERE LABEL = @label",
            [new SqlParam("@label", label)]);

    /// <summary>
    /// Exact-label transaction lookup. SHOW TRANSACTION is a read-only, label-scoped FE query; it
    /// complements (never replaces) row-count evidence from a load response or SHOW STREAM LOAD.
    /// </summary>
    public static SqlStatement WriteShowTransaction(string database, string label) =>
        new($"SHOW TRANSACTION FROM {NameGuard.QuoteBacktick(database, "database")} WHERE LABEL = @label",
            [new SqlParam("@label", label)]);

    /// <summary>Lists every BE and its metadata; callers must not assume a single FE proves cluster capability.</summary>
    public static SqlStatement WriteShowBackends() => new("SHOW BACKENDS", []);

    /// <summary>Read-only target metadata probe. The result is used for root-cause classification only.</summary>
    public static SqlStatement WriteDescribeTable(string database, string table) =>
        new($"DESC {NameGuard.QuoteBacktick(database, "database")}.{NameGuard.QuoteBacktick(table, "table")}", []);

    /// <summary>
    /// Read-only partition metadata probe. Used only to verify a configured partition column;
    /// never executes DDL and never accepts an unvalidated identifier.
    /// </summary>
    public static SqlStatement WriteShowCreateTable(string database, string table) =>
        new($"SHOW CREATE TABLE {NameGuard.QuoteBacktick(database, "database")}.{NameGuard.QuoteBacktick(table, "table")}", []);

    public static SqlStatement WriteTemporaryPartitions(string database, string table) =>
        new($"SHOW TEMPORARY PARTITIONS FROM {NameGuard.QuoteBacktick(database, "database")}.{NameGuard.QuoteBacktick(table, "table")}", []);

    // mv_infos describes the definition and last metadata state. The refresh
    // timestamp and diagnostics belong to the matching task, not to mv_infos.
    public static SqlStatement WriteListMaterializedViews(string database)
    {
        var db = NameGuard.ValidateIdentifier(database, "database");
        const string sql = """
            SELECT m.Name, m.State, m.SyncWithBaseTables AS SyncWithBaseTable,
                   m.RefreshInfo AS RefreshType,
                   COALESCE(t.Status, m.RefreshState) AS LastRefreshState,
                   UNIX_TIMESTAMP(TRY_CAST(t.FinishTime AS DATETIME)) AS FinishEpoch,
                   t.DurationMs AS LastRefreshDuration,
                   COALESCE(NULLIF(t.ErrorMsg, ''), m.SchemaChangeDetail) AS ErrorMsg
            FROM mv_infos("database" = @db) m
            LEFT JOIN (
                SELECT JobName, MvId, Status, FinishTime, DurationMs, ErrorMsg,
                       ROW_NUMBER() OVER (PARTITION BY MvId, JobName ORDER BY CreateTime DESC, TaskId DESC) AS rn
                FROM tasks("type" = "mv")
                WHERE MvDatabaseName = @db
            ) t ON t.MvId = m.Id AND t.JobName = m.JobName AND t.rn = 1
            """;
        return new SqlStatement(sql, [new SqlParam("@db", db)]);
    }

    // MERGE evaluates the DELETE condition against the input fields. The last
    // field is a temporary CSV column, not a physical column of the target.
    public static (string Columns, string DeleteCondition) WriteMergeHeaders(IReadOnlyList<string> columns)
    {
        if (columns.Count == 0)
        {
            throw new ArgumentException("missing_load_columns", nameof(columns));
        }

        var names = columns.Select(c => NameGuard.ValidateIdentifier(c, "column")).ToList();
        var flag = "_lw_delete_flag";
        for (var index = 1; names.Contains(flag, StringComparer.OrdinalIgnoreCase); index++)
        {
            flag = $"_lw_delete_flag_{index}";
        }

        names.Add(flag);
        return (string.Join(',', names), $"{flag}=1");
    }
}
