using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Translation;

namespace LetheWake.Sources.Oracle;

/// <summary>
/// One raw row of the Oracle data dictionary column metadata (USER_TAB_COLUMNS / ALL_TAB_COLUMNS).
/// Precision and scale are nullable exactly as Oracle reports them: <c>null</c> is NOT <c>0</c>.
/// </summary>
public sealed record OracleCatalogColumn
{
    public string Name { get; init; } = string.Empty;
    public string DataType { get; init; } = string.Empty;
    public bool Nullable { get; init; }
    public int? DataPrecision { get; init; }
    public int? DataScale { get; init; }
    public int? DataLength { get; init; }

    /// <summary>Maps one dictionary row (column_name, data_type, nullable, data_precision, data_scale, data_length).</summary>
    public static OracleCatalogColumn FromRow(IReadOnlyList<object?> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Count < 6)
        {
            throw new ArgumentException("oracle_catalog_row_invalid", nameof(row));
        }

        return new OracleCatalogColumn
        {
            Name = Convert.ToString(row[0], CultureInfo.InvariantCulture) ?? string.Empty,
            DataType = Convert.ToString(row[1], CultureInfo.InvariantCulture) ?? string.Empty,
            Nullable = row[2] is not null && Convert.ToString(row[2], CultureInfo.InvariantCulture)
                ?.Equals("Y", StringComparison.OrdinalIgnoreCase) == true,
            DataPrecision = ToNullableInt(row[3]),
            DataScale = ToNullableInt(row[4]),
            DataLength = ToNullableInt(row[5])
        };
    }

    private static int? ToNullableInt(object? value) =>
        value is null or DBNull ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
}

/// <summary>
/// Pure mapping from Oracle dictionary metadata to the contract <see cref="ColumnSchema"/>. The
/// native type text and precision/scale are carried through unchanged (null != 0). No target type
/// decision is made here; mapping belongs to 07-F.
/// </summary>
public static class OracleCatalogMetadata
{
    public static ColumnSchema ToColumnSchema(OracleCatalogColumn column, bool isPrimaryKey)
    {
        ArgumentNullException.ThrowIfNull(column);
        return new ColumnSchema(
            column.Name,
            OracleSqlWriter.MapNativeType(column.DataType, column.DataPrecision, column.DataScale),
            column.DataType,
            column.Nullable,
            column.DataPrecision,
            column.DataScale,
            column.DataLength,
            isPrimaryKey);
    }

    /// <summary>
    /// Builds the full (auto-discovered) table schema. Explicit <c>table.Columns</c> projections
    /// are applied with <see cref="SchemaFingerprint.Project(TableSchema, TableSyncConfig)"/> which
    /// reuses these same ColumnSchema records, so NativeType/Precision/Scale survive either path.
    /// </summary>
    public static TableSchema BuildTableSchema(
        string? schemaName,
        string tableName,
        IReadOnlyList<OracleCatalogColumn> columns,
        IReadOnlySet<string> primaryKeys)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(primaryKeys);
        var resolved = columns
            .Select(column => ToColumnSchema(column, primaryKeys.Contains(column.Name)))
            .ToArray();
        return new TableSchema(
            schemaName,
            tableName,
            resolved,
            SchemaFingerprint.Compute(schemaName, tableName, resolved));
    }

    public static TableSchema BuildTableSchema(
        string? schemaName,
        string tableName,
        IReadOnlyList<OracleCatalogColumn> columns,
        IEnumerable<string> primaryKeys) =>
        BuildTableSchema(schemaName, tableName, columns,
            new HashSet<string>(primaryKeys, StringComparer.OrdinalIgnoreCase));
}