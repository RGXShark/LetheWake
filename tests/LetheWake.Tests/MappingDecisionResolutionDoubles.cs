using LetheWake.Contracts;

namespace LetheWake.Tests;

/// <summary>
/// Scripted W0 stand-in for the E→F numeric boundary. It only demonstrates the contract states and the
/// DDL gate; it is NOT the W1 conversion policy. The real implementation belongs to F.
/// </summary>
internal sealed class StubMappingDecisionResolver(Func<ColumnSchema, MappingOverride?, MappingResolution> rule)
    : IMappingDecisionResolver
{
    public MappingResolutionReport Resolve(TableSchema schema, IReadOnlyList<MappingOverride>? overrides, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Columns is null || schema.Columns.Count == 0)
        {
            throw new ArgumentException("schema must contain at least one column", nameof(schema));
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in schema.Columns)
        {
            ArgumentNullException.ThrowIfNull(column);
            if (string.IsNullOrWhiteSpace(column.Name))
            {
                throw new ArgumentException("column names must not be blank", nameof(schema));
            }

            if (!names.Add(column.Name))
            {
                throw new ArgumentException(MappingResolutionCodes.DuplicateColumn);
            }
        }

        var byColumn = new Dictionary<string, MappingOverride>(StringComparer.Ordinal);
        var conflicting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in overrides ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SourceColumn) || !names.Contains(item.SourceColumn))
            {
                throw new ArgumentException(MappingResolutionCodes.UnknownOverrideColumn);
            }

            if (!byColumn.TryAdd(item.SourceColumn, item))
            {
                conflicting.Add(item.SourceColumn);
            }
        }

        var columns = new List<MappingResolution>(schema.Columns.Count);
        foreach (var column in schema.Columns)
        {
            if (conflicting.Contains(column.Name))
            {
                columns.Add(new MappingResolution
                {
                    Column = column,
                    Status = MappingResolutionStatus.Blocked,
                    BlockerCode = MappingResolutionCodes.InvalidCandidate
                });
                continue;
            }

            var resolution = rule(column, byColumn.GetValueOrDefault(column.Name));
            columns.Add(resolution with { Column = column });
        }

        return new MappingResolutionReport
        {
            Columns = columns,
            SchemaFingerprint = schema.Fingerprint
        };
    }

    public static StubMappingDecisionResolver Demo() => new(DemoRule);

    /// <summary>
    /// R4 fixture-only named rule: an operator-confirmed lossy override. It is a separate factory and is
    /// never used by Demo(), so the existing W0 demo results stay unchanged. The decision keeps the source
    /// column's Precision/Scale; the override's target Precision/Scale never replace them. The confirmation
    /// reason is taken verbatim from <see cref="MappingOverride.Reason"/>: a missing/blank reason therefore
    /// yields a decision that the DDL gate must reject (the fixture never fabricates confirmation evidence).
    /// </summary>
    public static StubMappingDecisionResolver ConfirmedLossyDemo() => new(ConfirmedLossyRule);

    private static MappingResolution DemoRule(ColumnSchema column, MappingOverride? item)
    {
        if (item is not null)
        {
            return item.Confirmed && !string.IsNullOrWhiteSpace(item.TargetType)
                ? Decided(column, item.TargetType, MappingRuleSource.ExplicitConfig, false, null)
                : new MappingResolution
                {
                    Column = column,
                    Status = item.Confirmed ? MappingResolutionStatus.Blocked : MappingResolutionStatus.NeedsConfirmation,
                    Candidate = item.Confirmed ? null : Candidate(column, item.TargetType ?? "DECIMAL", "override_not_confirmed"),
                    BlockerCode = item.Confirmed ? MappingResolutionCodes.InvalidCandidate : null,
                    SuggestionCode = "provide_confirmed_target_type"
                };
        }

        if (string.Equals(column.NativeType, "NUMBER", StringComparison.OrdinalIgnoreCase))
        {
            if (column.Precision == 15 && column.Scale == 0)
                return Decided(column, "BIGINT", MappingRuleSource.NativeMetadata, false, CanonicalType.Int64);

            if (column.Precision is null && column.Scale == 20)
                return NeedsConfirmation(column, "DECIMAL(38,20)", "unconstrained_integer_digits_unverified");

            if (column.Precision is null && column.Scale is null)
                return NeedsConfirmation(column, "STRING", "unconstrained_number_requires_explicit_plan");

            if (column.Scale < 0 && column.Precision is int precision && precision - column.Scale <= 38)
                return Decided(column, $"DECIMAL({precision - column.Scale},0)", MappingRuleSource.NativeMetadata, false,
                    CanonicalType.Decimal);
        }

        return new MappingResolution
        {
            Column = column,
            Status = MappingResolutionStatus.Blocked,
            BlockerCode = MappingResolutionCodes.UnsupportedNativeType,
            SuggestionCode = "provide_explicit_mapping"
        };
    }

    private static MappingResolution ConfirmedLossyRule(ColumnSchema column, MappingOverride? item)
    {
        var targetType = item?.TargetType;
        if (item is null || !item.Confirmed || string.IsNullOrWhiteSpace(targetType))
        {
            return DemoRule(column, item);
        }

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
                RuleSource = MappingRuleSource.Confirmed,
                IsLossy = true,
                ConfirmationReason = item.Reason,
                Fingerprint = $"stub-confirmed-lossy:{column.Name}:{column.NativeType}:{targetType}"
            }
        };
    }

    private static MappingResolution Decided(ColumnSchema column, string targetType, MappingRuleSource source,
        bool isLossy, CanonicalType? canonical) => new()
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
            RuleSource = source,
            IsLossy = isLossy,
            Fingerprint = $"stub:{column.Name}:{column.NativeType}:{targetType}",
            TargetCanonicalType = canonical
        }
    };

    private static MappingResolution NeedsConfirmation(ColumnSchema column, string targetType, string reason) => new()
    {
        Column = column,
        Status = MappingResolutionStatus.NeedsConfirmation,
        Candidate = Candidate(column, targetType, reason),
        SuggestionCode = "confirm_explicit_mapping"
    };

    private static MappingCandidate Candidate(ColumnSchema column, string targetType, string reason) => new()
    {
        TargetType = targetType,
        Precision = column.Precision,
        Scale = column.Scale,
        RuleSource = MappingRuleSource.NativeMetadata,
        IsLossy = true,
        ConfirmationReason = reason,
        Fingerprint = $"stub-candidate:{column.Name}:{column.NativeType}:{targetType}"
    };
}

/// <summary>Small fixture helpers for the R2 boundary tests.</summary>
internal static class MappingDecisionResolutionFixtures
{
    public static ColumnSchema Number(string name, int? precision, int? scale) =>
        new(name, CanonicalType.Decimal, "NUMBER", true, precision, scale);

    public static ColumnSchema Native(string name, string nativeType, CanonicalType canonical = CanonicalType.String) =>
        new(name, canonical, nativeType, true);

    public static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, "schema-fp-01");
}
