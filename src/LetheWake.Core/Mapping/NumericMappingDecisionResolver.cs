using System.Security.Cryptography;
using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Mapping;

/// <summary>
/// Real W1-F E→F numeric mapping policy. It is the single place that turns the raw
/// <see cref="ColumnSchema"/> metadata supplied by a source adapter (null precision and null
/// scale are NOT zero) plus optional operator <see cref="MappingOverride"/> entries into a
/// per-column <see cref="MappingResolutionReport"/> for every input column, in source order.
///
/// Policy highlights:
/// * Oracle <c>NUMBER(p, s)</c> is mapped from the exact numeric metadata, never from a
///   sample and never from System.Decimal / floating point.
/// * Lossless derivations become <see cref="MappingResolutionStatus.Decided"/> with
///   RuleSource=NativeMetadata; anything that cannot be proven lossless is a
///   NeedsConfirmation candidate until an operator confirms an explicit target
///   (Confirmed=true + non-blank reason → RuleSource=Confirmed).
/// * <see cref="MappingDecision.Precision"/>/<see cref="MappingDecision.Scale"/> always carry
///   the ORIGINAL source metadata; override precision/scale only describe the target.
/// * Unknown native types are Blocked (mapping_unsupported_native_type).
/// * Every column is returned: Resolve never short-circuits on the first failure.
/// </summary>
public sealed class NumericMappingDecisionResolver : IMappingDecisionResolver
{
    public static NumericMappingDecisionResolver Default { get; } = new();

    public MappingResolutionReport Resolve(TableSchema schema, IReadOnlyList<MappingOverride>? overrides, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(schema);

        var schemaColumns = schema.Columns;
        if (schemaColumns is null || schemaColumns.Count == 0)
        {
            throw new ArgumentException("schema must contain at least one column", nameof(schema));
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in schemaColumns)
        {
            ArgumentNullException.ThrowIfNull(column, nameof(schema));
            if (string.IsNullOrWhiteSpace(column.Name))
            {
                throw new ArgumentException("column names must not be blank", nameof(schema));
            }

            if (!names.Add(column.Name))
            {
                throw new ArgumentException(MappingResolutionCodes.DuplicateColumn, nameof(schema));
            }
        }

        var byColumn = new Dictionary<string, MappingOverride>(StringComparer.Ordinal);
        var conflicting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in overrides ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SourceColumn) || !names.Contains(item.SourceColumn))
            {
                throw new ArgumentException(MappingResolutionCodes.UnknownOverrideColumn, nameof(overrides));
            }

            if (!byColumn.TryAdd(item.SourceColumn, item))
            {
                conflicting.Add(item.SourceColumn);
            }
        }

        var columns = new List<MappingResolution>(schemaColumns.Count);
        foreach (var column in schemaColumns)
        {
            ct.ThrowIfCancellationRequested();
            columns.Add(conflicting.Contains(column.Name)
                ? Blocked(column, MappingResolutionCodes.InvalidCandidate, "remove_duplicate_overrides")
                : Decide(column, byColumn.GetValueOrDefault(column.Name)));
        }

        return new MappingResolutionReport
        {
            Columns = columns,
            SchemaFingerprint = schema.Fingerprint
        };
    }

    private static MappingResolution Decide(ColumnSchema column, MappingOverride? item) =>
        item is null ? DecideDefault(column) : DecideOverride(column, item);

    private static MappingResolution DecideDefault(ColumnSchema column)
    {
        if (!TryClassifyNative(column.NativeType, out var family))
        {
            return Blocked(column, MappingResolutionCodes.UnsupportedNativeType, "provide_explicit_mapping");
        }

        switch (column.CanonicalType)
        {
            case CanonicalType.Decimal:
                return family == NativeFamily.OracleNumber
                    ? DecideOracleNumber(column)
                    : DecideDecimal(column);
            case CanonicalType.Int32:
            case CanonicalType.Int64:
                if (family == NativeFamily.OracleNumber)
                {
                    return DecideOracleNumber(column);
                }

                return Decided(column,
                    column.CanonicalType == CanonicalType.Int32 ? "INT" : "BIGINT",
                    MappingRuleSource.NativeMetadata,
                    false,
                    column.CanonicalType);
            case CanonicalType.Double:
                return Decided(column, "DOUBLE", MappingRuleSource.NativeMetadata, false, CanonicalType.Double);
            case CanonicalType.Boolean:
                return Decided(column, "BOOLEAN", MappingRuleSource.NativeMetadata, false, CanonicalType.Boolean);
            case CanonicalType.Date:
                return Decided(column, "DATE", MappingRuleSource.NativeMetadata, false, CanonicalType.Date);
            case CanonicalType.DateTime:
                return Decided(column, "DATETIME(6)", MappingRuleSource.NativeMetadata, false, CanonicalType.DateTime);
            case CanonicalType.Binary:
                return Decided(column, "STRING", MappingRuleSource.NativeMetadata, false, CanonicalType.String);
            case CanonicalType.String:
                return Decided(column, VarcharTarget(column.MaxLength), MappingRuleSource.NativeMetadata, false,
                    CanonicalType.String);
            default:
                return Blocked(column, MappingResolutionCodes.UnsupportedNativeType, "provide_explicit_mapping");
        }
    }

    /// <summary>
    /// The legacy DDL sizing rule for text columns: VARCHAR(maxLength*2) clamped to
    /// [64, 65533] when the source declared a usable length, otherwise STRING.
    /// </summary>
    private static string VarcharTarget(int? maxLength)
    {
        if (maxLength is > 0 and <= 65533)
        {
            var doubled = Math.Min((long)maxLength.Value * 2, 65533L);
            return $"VARCHAR({Math.Max(64L, doubled)})";
        }

        return "STRING";
    }

    private static MappingResolution DecideDecimal(ColumnSchema column)
    {
        var precision = column.Precision;
        var scale = column.Scale;

        if (precision is null && scale is null)
        {
            return Needs(column, "STRING", NumericMappingCodes.UnconstrainedNumber);
        }

        if (precision is null)
        {
            return NeedsUnboundedIntegerDigits(column, scale!.Value);
        }

        if (precision is < 1 or > 38)
        {
            return Blocked(column, NumericMappingCodes.PrecisionExceedsLimit, "provide_explicit_mapping");
        }

        if (scale is null)
        {
            return Needs(column, $"DECIMAL({precision}, 0)", NumericMappingCodes.NumberScaleUnstated);
        }

        var p = precision.Value;
        var s = scale.Value;
        if (s < 0)
        {
            var widened = (long)p - s;
            if (widened > 38)
            {
                return Needs(column, "STRING", NumericMappingCodes.NegativeScaleExceedsLimit);
            }

            return Decided(column, $"DECIMAL({widened}, 0)", MappingRuleSource.NativeMetadata, false,
                CanonicalType.Decimal);
        }

        if (s > 38)
        {
            return Needs(column, "STRING", NumericMappingCodes.ScaleExceedsLimit);
        }

        if (s > p)
        {
            // Every value of DECIMAL(p, s) with s > p has 0 integer digits and at most s
            // fraction digits; DECIMAL(s, s) therefore holds the complete domain exactly.
            return Decided(column, $"DECIMAL({s}, {s})", MappingRuleSource.NativeMetadata, false,
                CanonicalType.Decimal);
        }

        return Decided(column, $"DECIMAL({p}, {s})", MappingRuleSource.NativeMetadata, false, CanonicalType.Decimal);
    }

    private static MappingResolution DecideOracleNumber(ColumnSchema column)
    {
        var precision = column.Precision;
        var scale = column.Scale;

        if (precision is null && scale is null)
        {
            // Unconstrained Oracle NUMBER: up to 38 significant digits and a huge exponent.
            // Nothing can be proven from metadata alone; do not guess a type.
            return Needs(column, "STRING", NumericMappingCodes.UnconstrainedNumber);
        }

        if (precision is null)
        {
            return NeedsUnboundedIntegerDigits(column, scale!.Value);
        }

        if (precision is < 1 or > 38)
        {
            return Blocked(column, NumericMappingCodes.PrecisionExceedsLimit, "provide_explicit_mapping");
        }

        if (scale is null)
        {
            return Needs(column, $"DECIMAL({precision}, 0)", NumericMappingCodes.NumberScaleUnstated);
        }

        var p = precision.Value;
        var s = scale.Value;

        if (s < 0)
        {
            var widened = (long)p - s;
            if (widened > 38)
            {
                return Needs(column, "STRING", NumericMappingCodes.NegativeScaleExceedsLimit);
            }

            return Decided(column, $"DECIMAL({widened}, 0)", MappingRuleSource.NativeMetadata, false,
                CanonicalType.Decimal);
        }

        if (s > 38)
        {
            return Needs(column, "STRING", NumericMappingCodes.ScaleExceedsLimit);
        }

        if (s > p)
        {
            return Decided(column, $"DECIMAL({s}, {s})", MappingRuleSource.NativeMetadata, false,
                CanonicalType.Decimal);
        }

        if (s == 0)
        {
            if (p <= 9)
            {
                return Decided(column, "INT", MappingRuleSource.NativeMetadata, false, CanonicalType.Int32);
            }

            if (p <= 18)
            {
                return Decided(column, "BIGINT", MappingRuleSource.NativeMetadata, false, CanonicalType.Int64);
            }

            return Decided(column, $"DECIMAL({p}, 0)", MappingRuleSource.NativeMetadata, false,
                CanonicalType.Decimal);
        }

        return Decided(column, $"DECIMAL({p}, {s})", MappingRuleSource.NativeMetadata, false, CanonicalType.Decimal);
    }

    /// <summary>
    /// Precision is unknown (NUMBER(*, s)): only the fraction digit count is known. A candidate
    /// with the maximum Doris precision is an advisory suggestion, never a safe default — the
    /// maximum number of integer digits is still unproven.
    /// </summary>
    private static MappingResolution NeedsUnboundedIntegerDigits(ColumnSchema column, int scale)
    {
        if (scale is >= 0 and <= 38)
        {
            return Needs(column, $"DECIMAL(38, {scale})", NumericMappingCodes.UnconstrainedIntegerDigits);
        }

        return Needs(column, "STRING",
            scale < 0 ? NumericMappingCodes.NegativeScaleExceedsLimit : NumericMappingCodes.ScaleExceedsLimit);
    }

    private static MappingResolution DecideOverride(ColumnSchema column, MappingOverride item)
    {
        if (item.FormatVersion != 1)
        {
            return Blocked(column, MappingResolutionCodes.InvalidCandidate, "unsupported_override_format_version");
        }

        string? candidateTarget = null;
        if (!string.IsNullOrWhiteSpace(item.TargetType))
        {
            if (!DorisTargetTypes.TryParse(item.TargetType, out var parsed))
            {
                return Blocked(column, NumericMappingCodes.InvalidTargetType, "provide_valid_target_type");
            }

            candidateTarget = parsed.Text;
        }
        else if (item.Precision.HasValue || item.Scale.HasValue)
        {
            if (!TryBuildTargetFromDimensions(column, item, out candidateTarget))
            {
                return Blocked(column, MappingResolutionCodes.InvalidCandidate, "provide_valid_target_type");
            }
        }

        if (!item.Confirmed)
        {
            if (candidateTarget is null)
            {
                var baseline = DecideDefault(column);
                if (baseline.Status == MappingResolutionStatus.Blocked)
                {
                    // The default policy is Blocked (unknown native type) and the override gives no
                    // target either — surface the same blocker rather than inventing a candidate.
                    return baseline;
                }

                candidateTarget = baseline.Status == MappingResolutionStatus.Decided
                    ? baseline.Decision!.TargetType
                    : baseline.Candidate!.TargetType;
            }

            return Needs(column, candidateTarget, NumericMappingCodes.OverrideNotConfirmed,
                "confirm_explicit_mapping", MappingRuleSource.ExplicitConfig);
        }

        if (candidateTarget is null)
        {
            return Blocked(column, NumericMappingCodes.MissingOverrideTarget, "provide_confirmed_target_type");
        }

        if (string.IsNullOrWhiteSpace(item.Reason))
        {
            // Confirmed=true without a non-blank reason is NOT a confirmation: the DDL gate
            // also rejects Confirmed decisions with a missing reason. Stay NeedsConfirmation.
            return Needs(column, candidateTarget, NumericMappingCodes.ConfirmationReasonRequired,
                "supply_confirmation_reason", MappingRuleSource.ExplicitConfig);
        }

        DorisTargetTypes.TryParse(candidateTarget, out var target);
        var lossless = LosslessDefaultTarget(column);
        var isLossy = lossless is null ||
                      !string.Equals(DorisTargetTypes.Key(lossless), target.Key, StringComparison.Ordinal);

        return Decided(column, target.Text, MappingRuleSource.Confirmed, isLossy, target.TargetCanonical,
            item.Reason.Trim());
    }

    /// <summary>
    /// The target type text the default policy proves lossless for a source column, or null when
    /// the default policy is NeedsConfirmation or Blocked. This is the single lossless baseline
    /// shared by explicit-override lossiness classification and the final DDL type boundary
    /// (<see cref="DdlTypeValidator"/>): a target whose <see cref="DorisTargetTypes.Key"/> differs
    /// from this baseline is lossy and needs an explicitly Confirmed decision with a reason.
    /// </summary>
    public static string? LosslessDefaultTarget(ColumnSchema column)
    {
        ArgumentNullException.ThrowIfNull(column);
        var baseline = DecideDefault(column);
        return baseline.Status == MappingResolutionStatus.Decided ? baseline.Decision?.TargetType : null;
    }

    private static bool TryBuildTargetFromDimensions(ColumnSchema column, MappingOverride item, out string target)
    {
        target = string.Empty;
        var precision = item.Precision ?? column.Precision;
        var scale = item.Scale ?? column.Scale;
        if (precision is null || scale is null ||
            precision is < 1 or > 38 || scale is < 0 or > 38 || scale > precision)
        {
            return false;
        }

        target = $"DECIMAL({precision}, {scale})";
        return true;
    }

    private static MappingResolution Decided(ColumnSchema column, string targetType, MappingRuleSource ruleSource,
        bool isLossy, CanonicalType? canonicalType, string? confirmationReason = null)
    {
        return new MappingResolution
        {
            Column = column,
            Status = MappingResolutionStatus.Decided,
            Decision = new MappingDecision
            {
                SourceColumn = column.Name,
                NativeType = column.NativeType,
                Precision = column.Precision,
                Scale = column.Scale,
                TargetType = targetType,
                RuleSource = ruleSource,
                IsLossy = isLossy,
                ConfirmationReason = confirmationReason,
                Fingerprint = DecisionFingerprint(column, targetType, ruleSource, isLossy, confirmationReason, canonicalType),
                TargetCanonicalType = canonicalType
            }
        };
    }

    private static MappingResolution Needs(ColumnSchema column, string targetType, string reason,
        string suggestion = "confirm_explicit_mapping", MappingRuleSource ruleSource = MappingRuleSource.NativeMetadata)
    {
        return new MappingResolution
        {
            Column = column,
            Status = MappingResolutionStatus.NeedsConfirmation,
            Candidate = new MappingCandidate
            {
                TargetType = targetType,
                Precision = column.Precision,
                Scale = column.Scale,
                RuleSource = ruleSource,
                IsLossy = true,
                ConfirmationReason = reason,
                Fingerprint = CandidateFingerprint(column, targetType, reason, ruleSource)
            },
            SuggestionCode = MappingResolutionCodes.ConfirmationRequired
        };
    }

    private static MappingResolution Blocked(ColumnSchema column, string blockerCode, string? suggestion) => new()
    {
        Column = column,
        Status = MappingResolutionStatus.Blocked,
        BlockerCode = blockerCode,
        SuggestionCode = suggestion
    };

    private static string DecisionFingerprint(ColumnSchema column, string targetType, MappingRuleSource ruleSource,
        bool isLossy, string? confirmationReason, CanonicalType? canonicalType)
    {
        var text = string.Join('\n',
            "lethewake.mapping.v1",
            column.Name,
            column.NativeType,
            column.Precision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null",
            column.Scale?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null",
            targetType,
            ((int)ruleSource).ToString(System.Globalization.CultureInfo.InvariantCulture),
            isLossy ? "lossy" : "lossless",
            confirmationReason ?? string.Empty,
            canonicalType?.ToString() ?? string.Empty);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string CandidateFingerprint(ColumnSchema column, string targetType, string reason,
        MappingRuleSource ruleSource)
    {
        var text = string.Join('\n',
            "lethewake.mapping.candidate.v1",
            column.Name,
            column.NativeType,
            column.Precision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null",
            column.Scale?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null",
            targetType,
            reason,
            ((int)ruleSource).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private enum NativeFamily
    {
        Unknown = 0,
        OracleNumber,
        Decimal,
        Integer,
        BigInt,
        Floating,
        Boolean,
        Date,
        Timestamp,
        String,
        Binary
    }

    private static bool TryClassifyNative(string? nativeType, out NativeFamily family)
    {
        family = NativeFamily.Unknown;
        if (string.IsNullOrWhiteSpace(nativeType))
        {
            return false;
        }

        var upper = nativeType.Trim().ToUpperInvariant();
        var paren = upper.IndexOf('(');
        if (paren >= 0)
        {
            upper = upper[..paren].Trim();
        }

        upper = string.Join(' ', upper.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        foreach (var attribute in new[] { " UNSIGNED", " SIGNED", " ZEROFILL" })
        {
            while (upper.EndsWith(attribute, StringComparison.Ordinal))
            {
                upper = upper[..^attribute.Length].TrimEnd();
            }
        }

        if (upper.StartsWith("TIMESTAMP", StringComparison.Ordinal))
        {
            family = NativeFamily.Timestamp;
            return true;
        }

        family = upper switch
        {
            "NUMBER" => NativeFamily.OracleNumber,
            "NUMERIC" or "DECIMAL" => NativeFamily.Decimal,
            "TINYINT" or "SMALLINT" or "MEDIUMINT" or "INT" or "INTEGER" or "INT32" => NativeFamily.Integer,
            "BIGINT" or "INT64" => NativeFamily.BigInt,
            "FLOAT" or "DOUBLE" or "REAL" or "FLOAT4" or "FLOAT8" or "BINARY_FLOAT" or "BINARY_DOUBLE" =>
                NativeFamily.Floating,
            "BIT" or "BOOL" or "BOOLEAN" => NativeFamily.Boolean,
            "DATE" => NativeFamily.Date,
            "DATETIME" or "DATETIME2" => NativeFamily.Timestamp,
            "CHAR" or "VARCHAR" or "VARCHAR2" or "NVARCHAR" or "NVARCHAR2" or "NCHAR" or "CLOB" or "NCLOB" or
                "TIME" or "LONG" or "TEXT" or "TINYTEXT" or "MEDIUMTEXT" or "LONGTEXT" or "ENUM" or "SET" or "JSON" or
                "ROWID" or "UROWID" or "STRING" => NativeFamily.String,
            "RAW" or "LONG RAW" or "BLOB" or "TINYBLOB" or "MEDIUMBLOB" or "LONGBLOB" or "BINARY" or "VARBINARY" =>
                NativeFamily.Binary,
            _ => NativeFamily.Unknown
        };
        return family != NativeFamily.Unknown;
    }
}
