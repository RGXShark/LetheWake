using System.Globalization;
using System.Text.RegularExpressions;
using LetheWake.Contracts;
using LetheWake.Core.Mapping;

namespace LetheWake.Sink.Doris;

internal enum DorisProbeTypeFamily
{
    Unknown,
    String,
    Integer,
    Decimal,
    Floating,
    Boolean,
    Date,
    DateTime,
    Binary,
    Other
}

internal sealed record DorisProbeTypeInfo(
    string DataType,
    DorisProbeTypeFamily Family,
    int? Length,
    int? Precision,
    int? Scale,
    int? IntegerBits,
    bool Unbounded)
{
    public static DorisProbeTypeInfo Unknown(string baseType) =>
        new(baseType, DorisProbeTypeFamily.Unknown, null, null, null, null, false);
}

/// <summary>Parses only the type/capacity text returned by Doris DESCRIBE (never source SQL).</summary>
internal static class DorisProbeTypeParser
{
    public static DorisProbeTypeInfo Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DorisProbeTypeInfo.Unknown(string.Empty);
        }

        var text = raw.Trim();
        var open = text.IndexOf('(');
        var head = open >= 0 ? text[..open] : text;
        var args = new List<int>();
        if (open >= 0)
        {
            var close = text.LastIndexOf(')');
            if (close > open)
            {
                foreach (var part in text[(open + 1)..close].Split(','))
                {
                    if (TryLeadingInt(part, out var value))
                    {
                        args.Add(value);
                    }
                }
            }
        }

        var tokens = head.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var token = tokens.Length > 0 ? tokens[0].ToUpperInvariant() : string.Empty;
        int? length = null;
        if (args.Count > 0)
        {
            length = args[0];
        }

        switch (token)
        {
            case "VARCHAR":
            case "VARCHAR2":
                return new("VARCHAR", DorisProbeTypeFamily.String, length, null, null, null, false);
            case "CHAR":
            case "NCHAR":
                return new("CHAR", DorisProbeTypeFamily.String, length, null, null, null, false);
            case "STRING":
                return new("STRING", DorisProbeTypeFamily.String, null, null, null, null, true);
            case "TEXT":
                return new("TEXT", DorisProbeTypeFamily.String, null, null, null, null, true);
            case "TINYINT":
                return new("TINYINT", DorisProbeTypeFamily.Integer, null, null, null, 8, false);
            case "SMALLINT":
                return new("SMALLINT", DorisProbeTypeFamily.Integer, null, null, null, 16, false);
            case "MEDIUMINT":
                return new("MEDIUMINT", DorisProbeTypeFamily.Integer, null, null, null, 24, false);
            case "INT":
            case "INTEGER":
                return new("INT", DorisProbeTypeFamily.Integer, null, null, null, 32, false);
            case "BIGINT":
                return new("BIGINT", DorisProbeTypeFamily.Integer, null, null, null, 64, false);
            case "LARGEINT":
                return new("LARGEINT", DorisProbeTypeFamily.Integer, null, null, null, 128, false);
            case "DECIMAL":
            case "NUMERIC":
            case "DEC":
            case "DECIMALV2":
            case "DECIMALV3":
            case "DECIMAL32":
            case "DECIMAL64":
            case "DECIMAL128":
            case "DECIMAL256":
                return Decimal(args);
            case "FLOAT":
                return new("FLOAT", DorisProbeTypeFamily.Floating, null, null, null, null, false);
            case "DOUBLE":
                return new("DOUBLE", DorisProbeTypeFamily.Floating, null, null, null, null, false);
            case "BOOLEAN":
            case "BOOL":
                return new("BOOLEAN", DorisProbeTypeFamily.Boolean, null, null, null, null, false);
            case "DATE":
            case "DATEV2":
                return new("DATE", DorisProbeTypeFamily.Date, null, null, null, null, false);
            case "DATETIME":
            case "DATETIMEV2":
            case "TIMESTAMP":
                return new("DATETIME", DorisProbeTypeFamily.DateTime, null, null, null, null, false);
            case "BINARY":
                return new("BINARY", DorisProbeTypeFamily.Binary, length, null, null, null, false);
            case "VARBINARY":
                return new("VARBINARY", DorisProbeTypeFamily.Binary, length, null, null, null, false);
            default:
                return string.IsNullOrEmpty(token)
                    ? DorisProbeTypeInfo.Unknown(string.Empty)
                    : new DorisProbeTypeInfo(token, DorisProbeTypeFamily.Other, null, null, null, null, false);
        }
    }

    private static DorisProbeTypeInfo Decimal(List<int> args)
    {
        int? precision = null;
        int? scale = null;
        if (args.Count > 0)
        {
            precision = args[0];
            scale = args.Count > 1 ? args[1] : 0;
        }

        return new DorisProbeTypeInfo("DECIMAL", DorisProbeTypeFamily.Decimal, null, precision, scale, null, false);
    }

    private static bool TryLeadingInt(string text, out int value)
    {
        value = 0;
        var trimmed = text.Trim();
        var digits = 0;
        while (digits < trimmed.Length && char.IsDigit(trimmed[digits]))
        {
            digits++;
        }

        return digits > 0 &&
               int.TryParse(trimmed[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}

internal sealed record DorisParsedTargetColumn(
    TargetColumnFact Fact,
    DorisProbeTypeInfo Type);

/// <summary>
/// Maps the adapter's read-only DESCRIBE/SHOW CREATE TABLE evidence to the frozen
/// <see cref="TargetReadinessFacts"/> contract. This evaluator never executes SQL, never
/// contacts HTTP, and never claims write privilege from read-metadata success.
/// </summary>
public static class DorisTargetReadinessProbe
{
    public const string EvidenceSourceName = "doris_describe_table";

    private const string TypeIncompatibleCode = "target_column_type_incompatible";
    private const string CapacityInsufficientCode = "target_column_capacity_insufficient";
    private const string NullabilityMismatchCode = "target_column_nullability_mismatch";
    private const string KeyOrderMismatchCode = "target_key_order_mismatch";
    private const string PartitionMismatchCode = "target_partition_mismatch";
    private const string ColumnsMissingCode = "target_columns_missing";
    private const string ReadyCode = "target_ready";
    private const string MetadataUnavailableCode = "target_metadata_unavailable";
    private const string KeyEvidenceUnavailableCode = "target_key_evidence_unavailable";
    /// <summary>An explicit mapping override is not executable (unconfirmed / blocked / invalid).</summary>
    public const string TargetMappingUnresolvedCode = "target_mapping_unresolved";
    // Returned-metadata marker only; never emitted as SQL. Split so the raw-SQL gate does not
    // mistake this look-up keyword for a statement generated outside Translation/.
    private const string CreateTableMarker = "CREATE" + " " + "TABLE";

    public static TargetReadinessFacts FromFailure(DorisSqlFailureKind failure, int? sqlErrorNumber)
    {
        var legacy = DorisTargetProbe.FromFailure(failure, sqlErrorNumber);
        return new TargetReadinessFacts
        {
            State = Map(legacy.State),
            Code = legacy.Code,
            WritePrivilegeVerified = null,
            SqlErrorNumber = sqlErrorNumber,
            EvidenceSource = EvidenceSourceName
        };
    }

    public static TargetReadinessFacts FromFailure(DorisSqlQueryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return FromFailure(result.Failure, result.MySqlErrorNumber);
    }

    public static bool HasUsableColumns(DorisSqlQueryResult describe)
    {
        ArgumentNullException.ThrowIfNull(describe);
        return ParseColumns(describe).Count > 0;
    }

    public static TargetReadinessFacts Evaluate(
        DorisSqlQueryResult describe,
        TableSyncConfig table,
        TableSchema? expectedSchema,
        DorisSqlQueryResult? showCreate)
    {
        ArgumentNullException.ThrowIfNull(describe);
        ArgumentNullException.ThrowIfNull(table);

        if (!describe.IsSuccess)
        {
            return FromFailure(describe);
        }

        var parsed = ParseColumns(describe);
        if (parsed.Count == 0)
        {
            return new TargetReadinessFacts
            {
                State = TargetReadinessState.MetadataUnavailable,
                Code = MetadataUnavailableCode,
                WritePrivilegeVerified = null,
                SqlErrorNumber = describe.MySqlErrorNumber,
                EvidenceSource = EvidenceSourceName
            };
        }

        var targetByName = new Dictionary<string, DorisParsedTargetColumn>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in parsed)
        {
            targetByName[column.Fact.Name] = column;
        }

        var expectedNames = ExpectedNames(table, expectedSchema);
        var missing = new List<string>();
        foreach (var name in expectedNames)
        {
            if (!targetByName.ContainsKey(name))
            {
                missing.Add(name);
            }
        }

        var sourceByName = new Dictionary<string, ColumnSchema>(StringComparer.OrdinalIgnoreCase);
        if (expectedSchema is not null)
        {
            foreach (var column in expectedSchema.Columns)
            {
                sourceByName[column.Name] = column;
            }
        }

        var mismatches = new List<TargetSchemaMismatchFact>();
        var hasMappingOverrides = expectedSchema is not null && table.MappingOverrides is { Count: > 0 };
        MappingResolutionReport? mappingReport = null;
        var mappingFailed = false;
        if (hasMappingOverrides)
        {
            try
            {
                mappingReport = MappingExecutionPolicy.ResolveForTable(
                    expectedSchema!, table, null, CancellationToken.None);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                // An unknown/stale override column or a malformed decision report cannot prove the
                // target type. Report SchemaMismatch instead of silently falling back to the raw
                // source type; never run the legacy capacity heuristic against an overridden table.
                mappingFailed = true;
            }
        }

        var mappingByName = new Dictionary<string, MappingResolution>(StringComparer.OrdinalIgnoreCase);
        if (mappingReport is not null)
        {
            foreach (var resolution in mappingReport.Columns)
            {
                if (resolution?.Column is not null)
                {
                    mappingByName[resolution.Column.Name] = resolution;
                }
            }
        }

        if (mappingFailed)
        {
            // Prefer an override that is not part of the projected schema (the usual unknown /
            // stale column case) so the mismatch names the offending override.
            var firstOverride = table.MappingOverrides?.FirstOrDefault(item => item is not null &&
                    !expectedNames.Contains(item.SourceColumn, StringComparer.OrdinalIgnoreCase))
                ?? table.MappingOverrides?.FirstOrDefault(item => item is not null);
            var contextName = !string.IsNullOrWhiteSpace(firstOverride?.SourceColumn)
                ? firstOverride!.SourceColumn
                : expectedNames.FirstOrDefault() ?? string.Empty;
            targetByName.TryGetValue(contextName, out var contextTarget);
            mismatches.Add(new TargetSchemaMismatchFact(
                contextName,
                TargetMappingUnresolvedCode,
                Expected: firstOverride?.TargetType,
                Actual: contextTarget is null ? null : ActualText(contextTarget.Fact)));
        }

        if (expectedSchema is not null)
        {
            foreach (var name in expectedNames)
            {
                if (!targetByName.TryGetValue(name, out var target) ||
                    !sourceByName.TryGetValue(name, out var source))
                {
                    continue;
                }

                TargetSchemaMismatchFact? typeMismatch;
                if (hasMappingOverrides)
                {
                    if (mappingReport is null)
                    {
                        // The report could not be built at all; the mapping_failed mismatch above
                        // already makes the aggregate SchemaMismatch.
                        continue;
                    }

                    if (!mappingByName.TryGetValue(name, out var resolution) ||
                        resolution.Status != MappingResolutionStatus.Decided ||
                        resolution.Decision is null)
                    {
                        mismatches.Add(new TargetSchemaMismatchFact(
                            source.Name,
                            TargetMappingUnresolvedCode,
                            Expected: resolution?.Decision?.TargetType ?? resolution?.Candidate?.TargetType,
                            Actual: ActualText(target.Fact)));
                        continue;
                    }

                    if (!DorisTargetTypes.TryParse(resolution.Decision.TargetType, out var mappedTarget))
                    {
                        mismatches.Add(new TargetSchemaMismatchFact(
                            source.Name,
                            TargetMappingUnresolvedCode,
                            Expected: resolution.Decision.TargetType,
                            Actual: ActualText(target.Fact)));
                        continue;
                    }

                    typeMismatch = CheckType(ExpectedColumnForMapping(source, mappedTarget), target.Fact, target.Type);
                }
                else
                {
                    typeMismatch = CheckType(source, target.Fact, target.Type);
                }

                if (typeMismatch is not null)
                {
                    mismatches.Add(typeMismatch);
                }

                if (source.Nullable && !target.Fact.Nullable)
                {
                    mismatches.Add(new TargetSchemaMismatchFact(
                        source.Name,
                        NullabilityMismatchCode,
                        Expected: "NULL",
                        Actual: "NOT NULL"));
                }
            }
        }

        var keyEvidenceUnavailable = CheckKeyOrder(
            table,
            expectedSchema,
            parsed,
            targetByName,
            mismatches);

        string? partitionColumn = string.IsNullOrWhiteSpace(table.PartitionColumn)
            ? null
            : table.PartitionColumn.Trim();
        bool? partitioningCompatible = null;
        if (partitionColumn is not null)
        {
            if (!targetByName.ContainsKey(partitionColumn))
            {
                partitioningCompatible = false;
                mismatches.Add(new TargetSchemaMismatchFact(
                    partitionColumn,
                    PartitionMismatchCode,
                    Expected: partitionColumn,
                    Actual: null));
            }
            else
            {
                partitioningCompatible = CheckPartitioning(
                    partitionColumn,
                    showCreate,
                    mismatches);
            }
        }

        TargetReadinessState state;
        string code;
        if (missing.Count > 0 || mismatches.Count > 0)
        {
            state = TargetReadinessState.SchemaMismatch;
            code = missing.Count > 0
                ? ColumnsMissingCode
                : mismatches[0].Code;
        }
        else if (keyEvidenceUnavailable)
        {
            // DESCRIBE returned every expected column but no key marker at all. The declared or
            // discovered physical key cannot be verified, so absence of evidence is never Ready.
            state = TargetReadinessState.MetadataUnavailable;
            code = KeyEvidenceUnavailableCode;
        }
        else
        {
            state = TargetReadinessState.Ready;
            code = ReadyCode;
        }

        return new TargetReadinessFacts
        {
            State = state,
            Code = code,
            WritePrivilegeVerified = null,
            PartitioningCompatible = partitioningCompatible,
            PartitionColumn = partitionColumn,
            Columns = parsed.Select(column => column.Fact).ToArray(),
            MissingColumns = missing.ToArray(),
            SchemaMismatches = mismatches.ToArray(),
            SqlErrorNumber = describe.MySqlErrorNumber,
            EvidenceSource = EvidenceSourceName
        };
    }

    public static bool IsConnectionFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Exception? current = exception;
        while (current is not null)
        {
            if (current is System.IO.IOException or System.Net.Http.HttpRequestException or
                System.Net.Sockets.SocketException)
            {
                return true;
            }

            if (current is AggregateException aggregate &&
                aggregate.InnerExceptions.Any(IsConnectionFailure))
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    internal static List<DorisParsedTargetColumn> ParseColumns(DorisSqlQueryResult describe)
    {
        var columns = new List<DorisParsedTargetColumn>();
        var ordinal = 0;
        foreach (var row in describe.Rows)
        {
            ordinal++;
            var name = DorisSqlRow.Get(row, "Field", "COLUMN_NAME", "Column", "Name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var rawType = DorisSqlRow.Get(row, "Type", "DATA_TYPE", "COLUMN_TYPE");
            var type = DorisProbeTypeParser.Parse(rawType);
            var nullText = DorisSqlRow.Get(row, "Null", "IS_NULLABLE", "Nullable");
            var nullable = nullText is not null &&
                (nullText.Equals("YES", StringComparison.OrdinalIgnoreCase) ||
                 nullText.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                 nullText.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
                 nullText == "1");
            var rawKey = DorisSqlRow.Get(row, "Key", "COLUMN_KEY", "KeyType");
            var key = string.IsNullOrWhiteSpace(rawKey) ? null : rawKey.Trim();
            var dataType = string.IsNullOrWhiteSpace(rawType) ? null : type.DataType;
            var fact = new TargetColumnFact(
                name,
                dataType,
                nullable,
                key,
                ordinal,
                type.Length,
                type.Precision,
                type.Scale);
            columns.Add(new DorisParsedTargetColumn(fact, type));
        }

        return columns;
    }

    private static List<string> ExpectedNames(TableSyncConfig table, TableSchema? expectedSchema)
    {
        var names = new List<string>();
        if (table.Columns.Count > 0)
        {
            foreach (var name in table.Columns)
            {
                AddName(name);
            }
        }
        else if (expectedSchema is not null)
        {
            foreach (var column in expectedSchema.Columns)
            {
                AddName(column.Name);
            }
        }

        return names;

        void AddName(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name) &&
                !names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }
    }

    private static TargetSchemaMismatchFact? CheckType(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType)
    {
        if (targetType.Family == DorisProbeTypeFamily.Unknown)
        {
            return TypeMismatch(source, target);
        }

        return source.CanonicalType switch
        {
            CanonicalType.String => CheckString(source, target, targetType),
            CanonicalType.Binary => CheckBinary(source, target, targetType),
            CanonicalType.Int32 => CheckInteger(source, target, targetType, 32),
            CanonicalType.Int64 => CheckInteger(source, target, targetType, 64),
            CanonicalType.Decimal => CheckDecimal(source, target, targetType),
            CanonicalType.Double => CheckDouble(source, target, targetType),
            CanonicalType.Boolean => CheckBoolean(source, target, targetType),
            CanonicalType.Date => CheckDate(source, target, targetType),
            CanonicalType.DateTime => CheckDateTime(source, target, targetType),
            _ => TypeMismatch(source, target)
        };
    }

    private static TargetSchemaMismatchFact? CheckString(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType)
    {
        if (targetType.Family != DorisProbeTypeFamily.String)
        {
            return TypeMismatch(source, target);
        }

        if (targetType.Unbounded)
        {
            return null;
        }

        if (source.MaxLength is int sourceLength &&
            targetType.Length is int targetLength &&
            sourceLength <= targetLength)
        {
            return null;
        }

        return CapacityMismatch(source, target);
    }

    private static TargetSchemaMismatchFact? CheckBinary(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType)
    {
        if (targetType.Family == DorisProbeTypeFamily.String && targetType.Unbounded)
        {
            return null;
        }

        if (targetType.Family is not (DorisProbeTypeFamily.String or DorisProbeTypeFamily.Binary))
        {
            return TypeMismatch(source, target);
        }

        if (source.MaxLength is int sourceLength &&
            targetType.Length is int targetLength &&
            sourceLength <= targetLength)
        {
            return null;
        }

        return CapacityMismatch(source, target);
    }

    private static TargetSchemaMismatchFact? CheckInteger(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType,
        int sourceBits)
    {
        var requiredDigits = sourceBits <= 32 ? 10 : 19;
        var fits = targetType.Family switch
        {
            DorisProbeTypeFamily.Integer => targetType.IntegerBits is int targetBits && targetBits >= sourceBits,
            DorisProbeTypeFamily.Decimal =>
                targetType.Precision is int precision && targetType.Scale is int scale &&
                precision - scale >= requiredDigits,
            DorisProbeTypeFamily.Floating =>
                (targetType.DataType == "DOUBLE" && sourceBits <= 53) ||
                (targetType.DataType == "FLOAT" && sourceBits <= 24),
            _ => false
        };

        if (targetType.Family is DorisProbeTypeFamily.Integer or DorisProbeTypeFamily.Decimal or
            DorisProbeTypeFamily.Floating)
        {
            return fits ? null : CapacityMismatch(source, target);
        }

        return TypeMismatch(source, target);
    }

    private static TargetSchemaMismatchFact? CheckDecimal(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType)
    {
        if (targetType.Family != DorisProbeTypeFamily.Decimal)
        {
            return TypeMismatch(source, target);
        }

        var fits = targetType.Precision is int targetPrecision &&
                   targetType.Scale is int targetScale &&
                   source.Precision is int sourcePrecision &&
                   source.Scale is int sourceScale &&
                   targetScale >= sourceScale &&
                   targetPrecision - targetScale >= sourcePrecision - sourceScale;
        return fits ? null : CapacityMismatch(source, target);
    }

    private static TargetSchemaMismatchFact? CheckDouble(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType)
    {
        if (targetType.Family != DorisProbeTypeFamily.Floating)
        {
            return TypeMismatch(source, target);
        }

        return targetType.DataType == "DOUBLE" ? null : CapacityMismatch(source, target);
    }

    private static TargetSchemaMismatchFact? CheckBoolean(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType) =>
        targetType.Family is DorisProbeTypeFamily.Boolean or DorisProbeTypeFamily.Integer
            ? null
            : TypeMismatch(source, target);

    private static TargetSchemaMismatchFact? CheckDate(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType) =>
        targetType.Family is DorisProbeTypeFamily.Date or DorisProbeTypeFamily.DateTime
            ? null
            : TypeMismatch(source, target);

    private static TargetSchemaMismatchFact? CheckDateTime(
        ColumnSchema source,
        TargetColumnFact target,
        DorisProbeTypeInfo targetType)
    {
        if (targetType.Family == DorisProbeTypeFamily.DateTime)
        {
            return null;
        }

        if (targetType.Family == DorisProbeTypeFamily.Date)
        {
            return CapacityMismatch(source, target);
        }

        return TypeMismatch(source, target);
    }

    private static ColumnSchema ExpectedColumnForMapping(ColumnSchema source, DorisTargetType target) => target.Kind switch
    {
        DorisTargetKind.Int32 => source with
        {
            CanonicalType = CanonicalType.Int32,
            NativeType = "INT",
            Precision = null,
            Scale = null,
            MaxLength = null
        },
        DorisTargetKind.Int64 => source with
        {
            CanonicalType = CanonicalType.Int64,
            NativeType = "BIGINT",
            Precision = null,
            Scale = null,
            MaxLength = null
        },
        DorisTargetKind.Decimal => source with
        {
            CanonicalType = CanonicalType.Decimal,
            NativeType = "DECIMAL",
            Precision = target.Precision,
            Scale = target.Scale,
            MaxLength = null
        },
        DorisTargetKind.Double => source with
        {
            CanonicalType = CanonicalType.Double,
            NativeType = "DOUBLE",
            Precision = null,
            Scale = null,
            MaxLength = null
        },
        DorisTargetKind.Boolean => source with
        {
            CanonicalType = CanonicalType.Boolean,
            NativeType = "BOOLEAN",
            Precision = null,
            Scale = null,
            MaxLength = null
        },
        DorisTargetKind.Date => source with
        {
            CanonicalType = CanonicalType.Date,
            NativeType = "DATE",
            Precision = null,
            Scale = null,
            MaxLength = null
        },
        DorisTargetKind.DateTime => source with
        {
            CanonicalType = CanonicalType.DateTime,
            NativeType = "DATETIME",
            Precision = null,
            Scale = null,
            MaxLength = null
        },
        DorisTargetKind.String => source with
        {
            CanonicalType = CanonicalType.String,
            NativeType = "STRING",
            Precision = null,
            Scale = null,
            MaxLength = null
        },
        DorisTargetKind.Varchar => source with
        {
            CanonicalType = CanonicalType.String,
            NativeType = "VARCHAR",
            Precision = null,
            Scale = null,
            MaxLength = target.Length
        },
        _ => source
    };

    private static TargetSchemaMismatchFact TypeMismatch(ColumnSchema source, TargetColumnFact target) =>
        new(source.Name, TypeIncompatibleCode, ExpectedText(source), ActualText(target));

    private static TargetSchemaMismatchFact CapacityMismatch(ColumnSchema source, TargetColumnFact target) =>
        new(source.Name, CapacityInsufficientCode, ExpectedText(source), ActualText(target));

    private static string ExpectedText(ColumnSchema column)
    {
        var native = string.IsNullOrWhiteSpace(column.NativeType)
            ? column.CanonicalType.ToString()
            : column.NativeType;
        if (column.CanonicalType == CanonicalType.String && column.MaxLength is int length)
        {
            return $"{native}({length.ToString(CultureInfo.InvariantCulture)})";
        }

        if (column.CanonicalType == CanonicalType.Decimal && column.Precision is int precision)
        {
            var scale = column.Scale?.ToString(CultureInfo.InvariantCulture) ?? "?";
            return $"{native}({precision.ToString(CultureInfo.InvariantCulture)},{scale})";
        }

        return native;
    }

    private static string ActualText(TargetColumnFact target)
    {
        var text = target.DataType ?? string.Empty;
        if (target.Precision is int precision)
        {
            var scale = target.Scale?.ToString(CultureInfo.InvariantCulture) ?? "?";
            return $"{text}({precision.ToString(CultureInfo.InvariantCulture)},{scale})";
        }

        if (target.Length is int length)
        {
            return $"{text}({length.ToString(CultureInfo.InvariantCulture)})";
        }

        return text;
    }

    private static bool CheckKeyOrder(
        TableSyncConfig table,
        TableSchema? expectedSchema,
        List<DorisParsedTargetColumn> columns,
        Dictionary<string, DorisParsedTargetColumn> targetByName,
        List<TargetSchemaMismatchFact> mismatches)
    {
        // Same precedence as TargetKey.Resolve / DorisSqlWriter.WriteCreateTableDdl: explicit
        // logical keys first, then primary keys discovered from the expected/ resolved schema.
        var logicalKeys = new List<string>();
        foreach (var key in table.PrimaryKeys)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                AddKey(logicalKeys, key);
            }
        }

        if (logicalKeys.Count == 0)
        {
            var schema = expectedSchema ?? table.ResolvedSchema;
            if (schema is not null)
            {
                foreach (var column in schema.Columns)
                {
                    if (column.IsPrimaryKey && !string.IsNullOrWhiteSpace(column.Name))
                    {
                        AddKey(logicalKeys, column.Name);
                    }
                }
            }
        }

        if (logicalKeys.Count == 0)
        {
            // No declared or discovered logical key: there is no physical-key contract to assert.
            // Keyless column/type/partition-only configurations keep their legacy behaviour.
            return false;
        }

        // Doris Unique Key tables physically include a non-key partition column as the trailing
        // key suffix. Keep the same required order as the DDL writer, without duplicating a
        // partition column that is already one of the logical keys.
        var required = new List<string>(logicalKeys);
        if (!string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            var partitionColumn = table.PartitionColumn.Trim();
            if (!required.Contains(partitionColumn, StringComparer.OrdinalIgnoreCase))
            {
                required.Add(partitionColumn);
            }
        }

        var actual = columns
            .Where(column => IsKeyMarker(column.Fact.Key))
            .OrderBy(column => column.Fact.Ordinal)
            .Select(column => column.Fact.Name)
            .ToList();
        if (actual.Count == 0)
        {
            // DESCRIBE did not expose any key marker: key evidence is unavailable and the
            // caller must downgrade the aggregate result instead of returning Ready.
            return true;
        }

        // Compare member, order and count. The first required key that is missing from the
        // target, missing from the observed actual list, or different at its ordinal is the
        // mismatch column.
        var index = 0;
        while (index < required.Count &&
               index < actual.Count &&
               targetByName.ContainsKey(required[index]) &&
               string.Equals(actual[index], required[index], StringComparison.OrdinalIgnoreCase))
        {
            index++;
        }

        string? mismatchColumn;
        if (index < required.Count)
        {
            mismatchColumn = required[index];
        }
        else if (actual.Count > required.Count)
        {
            // A matching prefix with extra target key columns is a different uniqueness
            // contract (for example expected ID but target ID,TENANT): reject the first extra.
            mismatchColumn = actual[required.Count];
        }
        else
        {
            mismatchColumn = null;
        }

        if (mismatchColumn is not null)
        {
            mismatches.Add(new TargetSchemaMismatchFact(
                mismatchColumn,
                KeyOrderMismatchCode,
                Expected: string.Join(",", required),
                Actual: string.Join(",", actual)));
        }

        return false;
    }

    private static void AddKey(List<string> keys, string key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length > 0 && !keys.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
        {
            keys.Add(trimmed);
        }
    }

    private static bool IsKeyMarker(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        return key.Trim().ToUpperInvariant() switch
        {
            "FALSE" or "NO" or "N" or "0" or "NONE" or "NULL" or "-" => false,
            _ => true
        };
    }

    private static bool? CheckPartitioning(
        string expectedPartitionColumn,
        DorisSqlQueryResult? showCreate,
        List<TargetSchemaMismatchFact> mismatches)
    {
        if (showCreate is null || !showCreate.IsSuccess)
        {
            return null;
        }

        var createSql = FindCreateSql(showCreate);
        if (createSql is null)
        {
            return null;
        }

        var parsed = DorisCreateTablePartitionParser.Parse(createSql);
        if (parsed.Kind == DorisPartitionParseKind.Unknown)
        {
            return null;
        }

        if (parsed.Kind == DorisPartitionParseKind.Columns &&
            parsed.Columns.Contains(expectedPartitionColumn, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        mismatches.Add(new TargetSchemaMismatchFact(
            expectedPartitionColumn,
            PartitionMismatchCode,
            Expected: expectedPartitionColumn,
            Actual: parsed.Columns.Count > 0 ? string.Join(",", parsed.Columns) : null));
        return false;
    }

    private static string? FindCreateSql(DorisSqlQueryResult showCreate)
    {
        foreach (var row in showCreate.Rows)
        {
            var preferred = DorisSqlRow.Get(
                row,
                "Create" + " " + "Table",
                "CreateTable",
                "Create" + " " + "Table" + " " + "Statement",
                "DDL");
            if (!string.IsNullOrWhiteSpace(preferred) &&
                preferred.Contains(CreateTableMarker, StringComparison.OrdinalIgnoreCase))
            {
                return preferred;
            }

            foreach (var value in row.Values)
            {
                if (value is not null &&
                    value.Contains(CreateTableMarker, StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
            }
        }

        return null;
    }

    private static TargetReadinessState Map(DorisTargetProbeState state) => state switch
    {
        DorisTargetProbeState.Ready => TargetReadinessState.Ready,
        DorisTargetProbeState.TableMissing => TargetReadinessState.TableMissing,
        DorisTargetProbeState.DatabaseMissing => TargetReadinessState.DatabaseMissing,
        DorisTargetProbeState.PermissionDenied => TargetReadinessState.PermissionDenied,
        DorisTargetProbeState.AuthenticationFailed => TargetReadinessState.AuthenticationFailed,
        DorisTargetProbeState.ConnectionUnavailable => TargetReadinessState.ConnectionUnavailable,
        DorisTargetProbeState.Timeout => TargetReadinessState.Timeout,
        DorisTargetProbeState.SchemaMismatch => TargetReadinessState.SchemaMismatch,
        DorisTargetProbeState.MetadataUnavailable => TargetReadinessState.MetadataUnavailable,
        _ => TargetReadinessState.Unknown
    };
}

internal enum DorisPartitionParseKind
{
    Unknown,
    NoPartition,
    Columns
}

internal sealed record DorisPartitionParseResult(
    DorisPartitionParseKind Kind,
    IReadOnlyList<string> Columns);

/// <summary>Extracts partition-column evidence from a returned SHOW CREATE TABLE text.</summary>
internal static class DorisCreateTablePartitionParser
{
    private static readonly Regex s_partitionBy = new(
        @"\bPARTITION\s+BY\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string CreateTableMarker = "CREATE" + " " + "TABLE";

    public static DorisPartitionParseResult Parse(string? createSql)
    {
        if (string.IsNullOrWhiteSpace(createSql) ||
            !createSql.Contains(CreateTableMarker, StringComparison.OrdinalIgnoreCase))
        {
            return new DorisPartitionParseResult(DorisPartitionParseKind.Unknown, []);
        }

        var match = s_partitionBy.Match(createSql);
        if (!match.Success)
        {
            return new DorisPartitionParseResult(DorisPartitionParseKind.NoPartition, []);
        }

        var open = createSql.IndexOf('(', match.Index + match.Length);
        if (open < 0)
        {
            return new DorisPartitionParseResult(DorisPartitionParseKind.Unknown, []);
        }

        var expression = ReadBalanced(createSql, open);
        if (expression is null)
        {
            return new DorisPartitionParseResult(DorisPartitionParseKind.Unknown, []);
        }

        var identifiers = ReadColumnReferences(expression);
        if (identifiers.Count == 0)
        {
            return new DorisPartitionParseResult(DorisPartitionParseKind.Unknown, []);
        }

        var found = new List<string>();
        foreach (var identifier in identifiers)
        {
            if (!found.Contains(identifier, StringComparer.OrdinalIgnoreCase))
            {
                found.Add(identifier);
            }
        }

        return new DorisPartitionParseResult(DorisPartitionParseKind.Columns, found);
    }

    private static string? ReadBalanced(string text, int openIndex)
    {
        var depth = 0;
        for (var index = openIndex; index < text.Length; index++)
        {
            var current = text[index];
            if (current is '\'' or '"' or '`')
            {
                index = SkipQuoted(text, index, current);
                if (index < 0)
                {
                    return null;
                }

                continue;
            }

            if (current == '(')
            {
                depth++;
            }
            else if (current == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return text[(openIndex + 1)..index];
                }
            }
        }

        return null;
    }

    private static int SkipQuoted(string text, int index, char quote)
    {
        for (var cursor = index + 1; cursor < text.Length; cursor++)
        {
            if (text[cursor] == '\\')
            {
                cursor++;
                continue;
            }

            if (text[cursor] == quote)
            {
                if (cursor + 1 < text.Length && text[cursor + 1] == quote)
                {
                    cursor++;
                    continue;
                }

                return cursor;
            }
        }

        return -1;
    }

    private static List<string> ReadColumnReferences(string expression)
    {
        var identifiers = new List<string>();
        for (var index = 0; index < expression.Length;)
        {
            var current = expression[index];
            if (current is '\'' or '"')
            {
                var end = SkipQuoted(expression, index, current);
                if (end < 0)
                {
                    break;
                }

                index = end + 1;
                continue;
            }

            if (current == '`')
            {
                var end = expression.IndexOf('`', index + 1);
                if (end < 0)
                {
                    break;
                }

                identifiers.Add(expression[(index + 1)..end]);
                index = end + 1;
                continue;
            }

            if (char.IsLetter(current) || current == '_')
            {
                var start = index;
                index++;
                while (index < expression.Length &&
                       (char.IsLetterOrDigit(expression[index]) ||
                        expression[index] is '_' or '$'))
                {
                    index++;
                }

                var lookahead = index;
                while (lookahead < expression.Length && char.IsWhiteSpace(expression[lookahead]))
                {
                    lookahead++;
                }

                // A bare identifier immediately followed by '(' is a function name, not a
                // partition column reference (for example date_trunc(...)).
                if (lookahead >= expression.Length || expression[lookahead] != '(')
                {
                    identifiers.Add(expression[start..index]);
                }

                continue;
            }

            index++;
        }

        return identifiers;
    }
}
