using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;

namespace LetheWake.Tests;

/// <summary>
/// F5 (Oracle NUMBER metadata) and F6 (Oracle MLOG / Data Guard) synthetic fixtures for the
/// W1-E source capability tests. All values are synthetic; no real Oracle connection exists.
/// </summary>
internal static class W1EFixtures
{
    public const string Decimal38Text = "12345678901234567890123456789012345678";
    public const string TableName = "UNIT";
    public const string MlogTableName = "MLOG$_UNIT";

    /// <summary>F5 raw dictionary columns: nullable precision/scale, null != 0, negative scale.</summary>
    public static readonly OracleCatalogColumn[] F5Columns =
    [
        new OracleCatalogColumn
        {
            Name = "ORDER_ID", DataType = "NUMBER", Nullable = false, DataPrecision = 15, DataScale = 0, DataLength = 22
        },
        new OracleCatalogColumn
        {
            Name = "LEAK_RATE", DataType = "NUMBER", Nullable = true, DataPrecision = null, DataScale = 20, DataLength = 22
        },
        new OracleCatalogColumn
        {
            Name = "UNCONSTRAINED", DataType = "NUMBER", Nullable = true, DataPrecision = null, DataScale = null, DataLength = 22
        },
        new OracleCatalogColumn
        {
            Name = "NEG_SCALE", DataType = "NUMBER", Nullable = true, DataPrecision = 10, DataScale = -2, DataLength = 22
        },
        new OracleCatalogColumn
        {
            Name = "QTY", DataType = "NUMBER", Nullable = true, DataPrecision = 18, DataScale = 4, DataLength = 22
        },
        new OracleCatalogColumn
        {
            Name = "NOTE", DataType = "VARCHAR2", Nullable = true, DataPrecision = null, DataScale = null, DataLength = 64
        },
        new OracleCatalogColumn
        {
            Name = "UPDATED_AT", DataType = "DATE", Nullable = true, DataPrecision = null, DataScale = null, DataLength = 7
        }
    ];

    public static readonly string[] F5PrimaryKeys = ["ORDER_ID"];

    /// <summary>F6 UNIT columns (no SEQUENCE$$) exactly as the shared MLOG fixture reports them.</summary>
    public static readonly string[] F6UnitColumns =
        ["UNIT_RRN", "SNAPTIME$$", "DMLTYPE$$", "OLD_NEW$$", "CHANGE_VECTOR$$", "XID$$"];

    public static readonly string[] F6MlogColumnsWithoutSequence =
        ["UNIT_RRN", "SNAPTIME$$", "DMLTYPE$$", "OLD_NEW$$", "CHANGE_VECTOR$$", "XID$$"];

    public static readonly string[] F6MlogColumnsWithSequence =
        ["UNIT_RRN", "SNAPTIME$$", "DMLTYPE$$", "OLD_NEW$$", "CHANGE_VECTOR$$", "XID$$", "SEQUENCE$$"];

    public static DateTime Clock { get; } = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Unspecified);

    public static TimeSpan ApplyLag300 => TimeSpan.FromSeconds(300);

    public static SourceRoleFacts StandbyReadOnlyWithLag300 => new()
    {
        Role = SourceDatabaseRole.PhysicalStandby,
        OpenMode = SourceOpenMode.ReadOnlyWithApply,
        ApplyLag = ApplyLag300
    };

    public static SourceRoleFacts PrimaryReadWrite => new()
    {
        Role = SourceDatabaseRole.Primary,
        OpenMode = SourceOpenMode.ReadWrite
    };

    public static TableSchema F5Schema() =>
        OracleCatalogMetadata.BuildTableSchema("MES", "UNIT_EXT", F5Columns, F5PrimaryKeys);

    public static TableSyncConfig TableWithLookback120() => new()
    {
        Name = "unit_ext",
        SourceSchema = "MES",
        SourceTable = "UNIT_EXT",
        TargetTable = "ods_unit_ext",
        Columns = ["ORDER_ID", "LEAK_RATE", "UNCONSTRAINED", "NEG_SCALE", "QTY", "NOTE", "UPDATED_AT"],
        PrimaryKeys = ["ORDER_ID"],
        UpdateTimeColumn = "UPDATED_AT",
        LookbackSeconds = 120
    };

    public static object?[][] ColumnRows(IEnumerable<OracleCatalogColumn> columns) =>
        columns.Select(column => new object?[]
        {
            column.Name,
            column.DataType,
            column.Nullable ? "Y" : "N",
            column.DataPrecision,
            column.DataScale,
            column.DataLength
        }).ToArray();

    public static object?[][] NameRows(IEnumerable<string> names) =>
        names.Select(name => new object?[] { name }).ToArray();

    public static object?[] SwitchRow(string sequence, string primaryKey, string rowIds) =>
        [sequence, primaryKey, rowIds];

    public static TableSyncConfig OracleMlogTable(bool dedicated = true) => new()
    {
        Name = "unit",
        SourceSchema = "MES",
        SourceTable = TableName,
        TargetTable = "ods_unit",
        Columns = ["UNIT_RRN"],
        PrimaryKeys = ["UNIT_RRN"],
        IncrementalStrategy = IncrementalStrategy.OracleMlog,
        OracleMlogTable = MlogTableName,
        DedicatedOracleMlog = dedicated,
        PurgeOracleMlogAfterSync = dedicated,
        LookbackSeconds = 120
    };

    public static W1EFakeOracleQuery UnitOracleQuery(
        bool sequenceEnabled = true,
        bool withSequenceColumn = true,
        string role = "PRIMARY",
        string openMode = "READ WRITE",
        int? roleError = null,
        int? lagError = null,
        string lagValue = "+00 00:05:00",
        bool mlogSwitchHasRow = true,
        long minimumSequence = 1001,
        long maximumSequence = 1003,
        long rowCount = 3)
    {
        return new W1EFakeOracleQuery(statement =>
        {
            if (W1EFakeOracleQuery.Contains(statement, "_tab_columns"))
            {
                var table = W1EFakeOracleQuery.Parameter(statement, "table_name");
                if (string.Equals(table, MlogTableName, StringComparison.OrdinalIgnoreCase))
                {
                    var mlogColumns = withSequenceColumn
                        ? F6MlogColumnsWithSequence
                        : F6MlogColumnsWithoutSequence;
                    return OracleCapabilityQueryResult.FromRows(NameRows(mlogColumns));
                }

                return OracleCapabilityQueryResult.FromRows(NameRows(F6UnitColumns));
            }

            if (W1EFakeOracleQuery.Contains(statement, "constraints"))
            {
                return OracleCapabilityQueryResult.FromRows(NameRows(["UNIT_RRN"]));
            }

            if (W1EFakeOracleQuery.Contains(statement, "mview_logs"))
            {
                return mlogSwitchHasRow
                    ? OracleCapabilityQueryResult.FromRows(new object?[][]
                    {
                        SwitchRow(sequenceEnabled ? "YES" : "NO", "YES", "NO")
                    })
                    : OracleCapabilityQueryResult.FromRows();
            }

            if (W1EFakeOracleQuery.Contains(statement, "MIN(SEQUENCE$$)"))
            {
                return withSequenceColumn
                    ? OracleCapabilityQueryResult.FromRows(new object?[][]
                    {
                        new object?[] { minimumSequence, maximumSequence, rowCount }
                    })
                    : OracleCapabilityQueryResult.Error(904, "ORA-00904: \"SEQUENCE$$\": invalid identifier");
            }

            if (W1EFakeOracleQuery.Contains(statement, "v$database"))
            {
                if (roleError is { } errorNumber)
                {
                    return OracleCapabilityQueryResult.Error(errorNumber, "ORA-00942: table or view does not exist");
                }

                return OracleCapabilityQueryResult.FromRows(new object?[][]
                {
                    new object?[] { role, openMode }
                });
            }

            if (W1EFakeOracleQuery.Contains(statement, "v$dataguard_stats"))
            {
                if (lagError is { } errorNumber)
                {
                    return OracleCapabilityQueryResult.Error(errorNumber, "ORA-01031: insufficient privileges");
                }

                return OracleCapabilityQueryResult.FromRows(new object?[][]
                {
                    new object?[] { "apply lag", lagValue }
                });
            }

            if (W1EFakeOracleQuery.Contains(statement, "SYSDATE"))
            {
                return OracleCapabilityQueryResult.FromRows(new object?[][]
                {
                    new object?[] { Clock }
                });
            }

            return null;
        });
    }
}

/// <summary>Scripted, read-only capability query double (no real Oracle dependency).</summary>
internal sealed class W1EFakeOracleQuery : IOracleCapabilityQuery
{
    private readonly Func<SqlStatement, OracleCapabilityQueryResult?> _handler;

    public W1EFakeOracleQuery(Func<SqlStatement, OracleCapabilityQueryResult?> handler)
    {
        _handler = handler;
    }

    public List<SqlStatement> Statements { get; } = [];

    public Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct)
    {
        Statements.Add(statement);
        return Task.FromResult(_handler(statement) ?? OracleCapabilityQueryResult.FromRows());
    }

    public static bool Contains(SqlStatement statement, string fragment) =>
        statement.Sql.Contains(fragment, StringComparison.OrdinalIgnoreCase);

    public static string? Parameter(SqlStatement statement, string name) =>
        statement.Parameters.FirstOrDefault(parameter =>
            string.Equals(parameter.Name.TrimStart(':', '@'), name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
}
