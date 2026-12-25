using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Oracle.ManagedDataAccess.Client;

namespace LetheWake.Sources.Oracle;

/// <summary>
/// Result of one capability probe query. Permission/visibility errors are recorded, never thrown,
/// so the probe can mark the corresponding fact Unknown (and therefore fail-closed).
/// </summary>
public sealed record OracleCapabilityQueryResult
{
    public IReadOnlyList<object?[]> Rows { get; init; } = [];
    public int? ErrorNumber { get; init; }
    public string? ErrorMessage { get; init; }
    public bool Succeeded => ErrorNumber is null;

    public static OracleCapabilityQueryResult FromRows(IReadOnlyList<object?[]> rows) => new() { Rows = rows };
    public static OracleCapabilityQueryResult FromRows(params object?[][] rows) => new() { Rows = rows };
    public static OracleCapabilityQueryResult Error(int number, string? message) =>
        new() { ErrorNumber = number, ErrorMessage = message };
}

/// <summary>Injectable, read-only source query surface used by the capability probe (offline testable).</summary>
public interface IOracleCapabilityQuery
{
    Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct);
}

/// <summary>Live implementation over an already-open Oracle connection (never used by offline tests).</summary>
public sealed class OracleConnectionCapabilityQuery : IOracleCapabilityQuery
{
    private readonly OracleConnection _connection;
    private readonly int _timeoutSeconds;

    public OracleConnectionCapabilityQuery(OracleConnection connection, int timeoutSeconds)
    {
        _connection = connection;
        _timeoutSeconds = timeoutSeconds;
    }

    public async Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct)
    {
        try
        {
            await using var command = new OracleCommand(statement.Sql, _connection)
            {
                BindByName = true,
                CommandTimeout = _timeoutSeconds
            };
            foreach (var parameter in statement.Parameters)
            {
                command.Parameters.Add(parameter.Name, parameter.Value ?? DBNull.Value);
            }

            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<object?[]>();
            while (await reader.ReadAsync(ct))
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }

            return OracleCapabilityQueryResult.FromRows(rows);
        }
        catch (OracleException ex)
        {
            return OracleCapabilityQueryResult.Error(ex.Number, ex.Message);
        }
    }
}

/// <summary>
/// Offline-testable Oracle source capability probe. It reports only observed facts: table columns,
/// primary keys, real MLOG columns and switch flags, database role/open mode and apply lag.
/// Missing evidence or insufficient permission stays Unknown and is never guessed as safe.
/// </summary>
public static class OracleSourceCapabilityProbe
{
    /// <summary>
    /// Runs the capability probe and returns the frozen 01-I contract facts for 05-C2. It only
    /// returns source facts (role, boundary, MLOG sequence facts); it never decides a watermark.
    /// </summary>
    public static async Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        IOracleCapabilityQuery query, TableSyncConfig table, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(table);
        var capability = await ProbeAsync(query, table.SourceSchema, table.SourceTable, table.OracleMlogTable, ct);

        DateTime? clock = null;
        var clockResult = await query.QueryAsync(OracleSqlWriter.WriteSourceTimeQuery(), ct);
        if (clockResult.Succeeded && clockResult.Rows.Count > 0 && clockResult.Rows[0].Length > 0 &&
            clockResult.Rows[0][0] is DateTime time)
        {
            clock = time;
        }

        var facts = SourceCapabilityMapping.ToCapabilityFacts(capability, table, clock);
        // V$DATAGUARD_STATS is useful for diagnosis, but SYSDATE minus a sampled
        // lag does not prove that every earlier business update has committed.
        if (capability.Role.IsPhysicalStandby && table.IncrementalStrategy == IncrementalStrategy.UpdateTime)
        {
            return facts with
            {
                TimeBoundary = facts.TimeBoundary with
                {
                    SafeVisibleCommitBoundaryUtc = null,
                    BlockerCode = "source_boundary_unavailable"
                },
                BlockerCode = facts.BlockerCode ?? "source_boundary_unavailable"
            };
        }
        return facts;
    }

    public static async Task<OracleSourceCapability> ProbeAsync(
        IOracleCapabilityQuery query,
        string? schema,
        string table,
        string? mlogTable,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var unknowns = new List<string>();
        var permissionDenied = false;

        var columns = new List<string>();
        var columnRows = await query.QueryAsync(OracleSqlWriter.WriteDescribeColumnsQuery(schema, table), ct);
        if (columnRows.Succeeded)
        {
            AddFirstColumnNames(columnRows.Rows, columns);
            if (columns.Count == 0)
            {
                unknowns.Add("table_columns_empty");
            }
        }
        else
        {
            permissionDenied |= OracleErrorClassifier.IsPermissionOrVisibilityDenied(columnRows.ErrorNumber);
            unknowns.Add($"table_metadata_unavailable:ora_{columnRows.ErrorNumber}");
        }

        var primaryKeys = new List<string>();
        var pkRows = await query.QueryAsync(OracleSqlWriter.WritePrimaryKeysQuery(schema, table), ct);
        if (pkRows.Succeeded)
        {
            AddFirstColumnNames(pkRows.Rows, primaryKeys);
        }
        else
        {
            permissionDenied |= OracleErrorClassifier.IsPermissionOrVisibilityDenied(pkRows.ErrorNumber);
            unknowns.Add($"primary_key_metadata_unavailable:ora_{pkRows.ErrorNumber}");
        }

        var mlog = OracleMlogFacts.Unknown;
        if (!string.IsNullOrWhiteSpace(mlogTable))
        {
            var mlogFacts = await ProbeMlogAsync(query, schema, mlogTable, unknowns, ct);
            mlog = mlogFacts.Facts;
            permissionDenied |= mlogFacts.PermissionDenied;
        }

        var role = await ProbeRoleAsync(query, ct);
        permissionDenied |= role.PermissionDenied;
        if (!role.IsVerified)
        {
            unknowns.Add(role.UnknownReason is { Length: > 0 } reason ? reason : "source_role_unknown");
        }

        return new OracleSourceCapability
        {
            Schema = schema,
            Table = table,
            Columns = columns,
            PrimaryKeyColumns = primaryKeys,
            Mlog = mlog,
            Role = role,
            Unknowns = unknowns,
            PermissionDenied = permissionDenied
        };
    }

    /// <summary>Reads role/open mode (and the apply lag for a physical standby) from the source.</summary>
    public static async Task<SourceRoleFacts> ProbeRoleAsync(IOracleCapabilityQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var result = await query.QueryAsync(OracleSqlWriter.WriteDatabaseRoleQuery(), ct);
        if (!result.Succeeded)
        {
            return new SourceRoleFacts
            {
                UnknownReason = $"source_role_unknown:ora_{result.ErrorNumber}",
                PermissionDenied = OracleErrorClassifier.IsPermissionOrVisibilityDenied(result.ErrorNumber)
            };
        }

        if (result.Rows.Count == 0)
        {
            return new SourceRoleFacts { UnknownReason = "source_role_unknown:no_rows" };
        }

        var row = result.Rows[0];
        var role = OracleCapabilityText.ParseDatabaseRole(Text(row, 0));
        var openMode = OracleCapabilityText.ParseOpenMode(Text(row, 1));
        var facts = new SourceRoleFacts { Role = role, OpenMode = openMode };

        if (role == SourceDatabaseRole.PhysicalStandby)
        {
            var lagResult = await query.QueryAsync(OracleSqlWriter.WriteApplyLagQuery(), ct);
            if (!lagResult.Succeeded)
            {
                facts = facts with
                {
                    UnknownReason = $"dg_lag_unverified:ora_{lagResult.ErrorNumber}",
                    PermissionDenied = OracleErrorClassifier.IsPermissionOrVisibilityDenied(lagResult.ErrorNumber)
                };
            }
            else
            {
                TimeSpan? lag = null;
                foreach (var lagRow in lagResult.Rows)
                {
                    var name = Text(lagRow, 0);
                    if (name is not null && name.Trim().Equals("apply lag", StringComparison.OrdinalIgnoreCase))
                    {
                        lag = OracleCapabilityText.ParseApplyLag(lagRow.Length > 1 ? lagRow[1] : null);
                        break;
                    }
                }

                facts = facts with
                {
                    ApplyLag = lag,
                    UnknownReason = lag is null ? "dg_lag_unverified:no_apply_lag_row" : null
                };
            }
        }

        if (role == SourceDatabaseRole.Unknown || openMode == SourceOpenMode.Unknown)
        {
            facts = facts with
            {
                UnknownReason = role == SourceDatabaseRole.Unknown
                    ? "source_role_unknown:unrecognized_role"
                    : "source_open_mode_unknown:unrecognized_open_mode"
            };
        }

        return facts;
    }

    private static async Task<(OracleMlogFacts Facts, bool PermissionDenied)> ProbeMlogAsync(
        IOracleCapabilityQuery query,
        string? schema,
        string mlogTable,
        List<string> unknowns,
        CancellationToken ct)
    {
        var permissionDenied = false;
        var columnRows = await query.QueryAsync(OracleSqlWriter.WriteDescribeColumnsQuery(schema, mlogTable), ct);
        var columns = new List<string>();
        if (columnRows.Succeeded)
        {
            AddFirstColumnNames(columnRows.Rows, columns);
            if (columns.Count == 0)
            {
                unknowns.Add("mlog_columns_empty");
            }
        }
        else
        {
            permissionDenied |= OracleErrorClassifier.IsPermissionOrVisibilityDenied(columnRows.ErrorNumber);
            unknowns.Add($"mlog_metadata_unavailable:ora_{columnRows.ErrorNumber}");
        }

        var switchRows = await query.QueryAsync(OracleSqlWriter.WriteMlogSwitchQuery(schema, mlogTable), ct);
        if (!switchRows.Succeeded)
        {
            unknowns.Add($"mlog_metadata_unavailable:ora_{switchRows.ErrorNumber}");
            return (new OracleMlogFacts
            {
                TableName = mlogTable,
                Columns = columns,
                UnknownReason = $"mlog_metadata_unavailable:ora_{switchRows.ErrorNumber}"
            }, permissionDenied | OracleErrorClassifier.IsPermissionOrVisibilityDenied(switchRows.ErrorNumber));
        }

        if (switchRows.Rows.Count == 0)
        {
            unknowns.Add("mlog_metadata_missing");
            return (new OracleMlogFacts
            {
                TableName = mlogTable,
                Columns = columns,
                UnknownReason = "mlog_metadata_missing"
            }, permissionDenied);
        }

        var row = switchRows.Rows[0];
        var sequenceEnabled = YesNo(row.Length > 0 ? row[0] : null);
        var primaryKeyEnabled = YesNo(row.Length > 1 ? row[1] : null);
        var rowIdsEnabled = YesNo(row.Length > 2 ? row[2] : null);

        long? minimum = null;
        long? maximum = null;
        long? count = null;
        var bounds = await query.QueryAsync(OracleSqlWriter.WriteMlogSequenceBoundsQuery(schema, mlogTable), ct);
        if (!bounds.Succeeded)
        {
            permissionDenied |= OracleErrorClassifier.IsPermissionOrVisibilityDenied(bounds.ErrorNumber);
            // RowCount stays null: the mapping marks the range observation unavailable.
            unknowns.Add($"mlog_sequence_bounds_unavailable:ora_{bounds.ErrorNumber}");
        }
        else if (bounds.Rows.Count == 0 || bounds.Rows[0].Length < 3)
        {
            // A successful query with no row (or an unexpected shape) is not an empty log:
            // the observation could not be taken, so RowCount stays null for the mapping.
            unknowns.Add("mlog_sequence_bounds_unavailable");
        }
        else
        {
            var boundRow = bounds.Rows[0];
            minimum = NullableLong(boundRow[0]);
            maximum = NullableLong(boundRow[1]);
            count = NullableLong(boundRow[2]);
            if (!IsValidBounds(minimum, maximum, count))
            {
                // Never hand an internally inconsistent range to the mapping as if it were an
                // observation: clearing RowCount makes ObservedRangeUnavailable true.
                minimum = null;
                maximum = null;
                count = null;
                unknowns.Add("mlog_sequence_bounds_unavailable");
            }
        }

        // Record (never resolve by MAX) an incomplete visible range: count != MAX - MIN + 1 means
        // an unclosed hole (rollback, still-open earlier transaction / late commit, purge). A
        // contiguous visible range is still only an observation: it cannot prove that no lower
        // sequence is in an open transaction and will commit later (late-commit prefix). Neither
        // an incomplete nor a contiguous observation derives a safe start (MIN-1 is never a
        // proof); the mapping keeps SafeNonZeroStartSequence null.
        if (minimum is { } minSeen && maximum is { } maxSeen && count is { } rowsSeen && rowsSeen > 0)
        {
            unknowns.Add(rowsSeen != maxSeen - minSeen + 1
                ? "mlog_visible_sequence_range_incomplete"
                : SourceCapabilityMapping.VisibleRangeLowerPrefixUnproven);
        }
        else if (count == 0)
        {
            unknowns.Add("mlog_sequence_range_empty");
        }

        return (new OracleMlogFacts
        {
            TableName = mlogTable,
            MetadataFound = true,
            SequenceEnabled = sequenceEnabled,
            PrimaryKeyEnabled = primaryKeyEnabled,
            RowIdsEnabled = rowIdsEnabled,
            Columns = columns,
            MinimumSequence = minimum,
            MaximumSequence = maximum,
            RowCount = count
        }, permissionDenied);
    }

    /// <summary>
    /// A bounds row is a usable observation only when COUNT is non-negative, an empty log
    /// (COUNT = 0) carries no bounds, and a non-empty log has both bounds with MIN &lt;= MAX.
    /// A non-contiguous but well-formed range (COUNT != MAX - MIN + 1) is still an observation
    /// and is reported by the existing incomplete-range marker rather than discarded here.
    /// </summary>
    private static bool IsValidBounds(long? minimum, long? maximum, long? count)
    {
        if (count is not { } rows || rows < 0)
        {
            return false;
        }

        if (rows == 0)
        {
            return minimum is null && maximum is null;
        }

        if (minimum is not { } minSeen || maximum is not { } maxSeen)
        {
            return false;
        }

        return minSeen <= maxSeen;
    }

    private static void AddFirstColumnNames(IReadOnlyList<object?[]> rows, List<string> target)
    {
        foreach (var row in rows)
        {
            var name = Text(row, 0);
            if (!string.IsNullOrWhiteSpace(name))
            {
                target.Add(name);
            }
        }
    }

    private static string? Text(object?[]? row, int ordinal) =>
        row is null || ordinal >= row.Length || row[ordinal] is null or DBNull
            ? null
            : Convert.ToString(row[ordinal], CultureInfo.InvariantCulture);

    private static bool? YesNo(object? value)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        if (string.Equals(text, "YES", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(text, "NO", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    private static long? NullableLong(object? value)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        try
        {
            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }
}
