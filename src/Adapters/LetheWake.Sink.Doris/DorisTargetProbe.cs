namespace LetheWake.Sink.Doris;

public enum DorisTargetProbeState
{
    Ready,
    TableMissing,
    DatabaseMissing,
    PermissionDenied,
    AuthenticationFailed,
    ConnectionUnavailable,
    Timeout,
    SchemaMismatch,
    MetadataUnavailable,
    Unknown
}

public sealed record DorisTargetColumn(string Name, string? DataType, bool Nullable, string? Key);

public sealed record DorisTargetProbeResult(
    DorisTargetProbeState State,
    string Code,
    IReadOnlyList<DorisTargetColumn> Columns,
    IReadOnlyList<string> MissingColumns,
    int? SqlErrorNumber = null)
{
    public bool IsReady => State == DorisTargetProbeState.Ready;
    public bool BlocksWrite => !IsReady;
}

/// <summary>
/// T03 read-only target probe. It never creates a table and never sends a load PUT: only a
/// DESCRIBE statement is issued and its outcome is classified by root cause so callers can
/// block before any business payload is sent.
/// </summary>
public static class DorisTargetProbe
{
    public static DorisTargetProbeResult Evaluate(DorisSqlQueryResult result, IReadOnlyList<string>? expectedColumns = null)
    {
        if (!result.IsSuccess)
        {
            return FromFailure(result.Failure, result.MySqlErrorNumber);
        }

        if (result.Rows.Count == 0)
        {
            return Fail(DorisTargetProbeState.MetadataUnavailable, "target_metadata_unavailable");
        }

        var columns = new List<DorisTargetColumn>();
        foreach (var row in result.Rows)
        {
            var name = DorisSqlRow.Get(row, "Field", "COLUMN_NAME", "Column");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var nullText = DorisSqlRow.Get(row, "Null", "IS_NULLABLE");
            var nullable = nullText is not null &&
                (nullText.Equals("YES", StringComparison.OrdinalIgnoreCase) ||
                 nullText.Equals("true", StringComparison.OrdinalIgnoreCase) || nullText == "1");
            columns.Add(new DorisTargetColumn(name, DorisSqlRow.Get(row, "Type", "DATA_TYPE", "COLUMN_TYPE"),
                nullable, DorisSqlRow.Get(row, "Key", "COLUMN_KEY")));
        }

        if (columns.Count == 0)
        {
            return Fail(DorisTargetProbeState.MetadataUnavailable, "target_metadata_unavailable");
        }

        var missing = new List<string>();
        if (expectedColumns is not null)
        {
            foreach (var expected in expectedColumns)
            {
                if (!columns.Any(column => string.Equals(column.Name, expected, StringComparison.OrdinalIgnoreCase)))
                {
                    missing.Add(expected);
                }
            }
        }

        if (missing.Count > 0)
        {
            return new DorisTargetProbeResult(DorisTargetProbeState.SchemaMismatch,
                "target_columns_missing", columns, missing);
        }

        return new DorisTargetProbeResult(DorisTargetProbeState.Ready, "target_ready", columns, []);
    }

    public static DorisTargetProbeResult FromFailure(DorisSqlFailureKind failure, int? mysqlErrorNumber) =>
        failure switch
        {
            DorisSqlFailureKind.PermissionDenied => Fail(DorisTargetProbeState.PermissionDenied,
                "target_permission_denied", mysqlErrorNumber),
            DorisSqlFailureKind.AuthenticationFailed => Fail(DorisTargetProbeState.AuthenticationFailed,
                "target_authentication_failed", mysqlErrorNumber),
            DorisSqlFailureKind.TableMissing => Fail(DorisTargetProbeState.TableMissing,
                "target_table_missing", mysqlErrorNumber),
            DorisSqlFailureKind.DatabaseMissing => Fail(DorisTargetProbeState.DatabaseMissing,
                "target_database_missing", mysqlErrorNumber),
            DorisSqlFailureKind.ConnectionUnavailable => Fail(DorisTargetProbeState.ConnectionUnavailable,
                "target_connection_unavailable", mysqlErrorNumber),
            DorisSqlFailureKind.Timeout => Fail(DorisTargetProbeState.Timeout,
                "target_probe_timeout", mysqlErrorNumber),
            _ => Fail(DorisTargetProbeState.Unknown, "target_probe_failed", mysqlErrorNumber)
        };

    private static DorisTargetProbeResult Fail(DorisTargetProbeState state, string code, int? sqlErrorNumber = null) =>
        new(state, code, [], [], sqlErrorNumber);
}
