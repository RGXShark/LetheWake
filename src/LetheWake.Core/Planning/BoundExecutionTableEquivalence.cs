using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using LetheWake.Contracts;

namespace LetheWake.Core.Planning;

/// <summary>
/// Deep value equivalence between a frozen <see cref="TableSyncConfig"/> and a caller-supplied table (W1-01 /
/// P0-2). The comparison is purely structural: it never uses reference equality to accept a table, it walks every
/// public field (including list order, nested schemas, transform options and JSON nodes), and it reports the
/// differing field paths without echoing configuration values. Two independent objects with the same values
/// (for example <c>table with { }</c> or a deserialized copy) are equivalent.
/// </summary>
public static class BoundExecutionTableEquivalence
{
    private static readonly PropertyInfo[] s_tableProperties = typeof(TableSyncConfig)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.GetIndexParameters().Length == 0)
        .OrderBy(p => p.Name, StringComparer.Ordinal)
        .ToArray();

    /// <summary>
    /// The explicit, narrow whitelist of pure execution-tuning parameters a caller may vary on an otherwise
    /// value-equal frozen table (lead ruling w1-fix-01-20261221 §2 P0-2, tightened by lead ruling
    /// w1-fix-02-20261221 A01). Only these four fields are runtime-selectable: every structural, migration,
    /// initialization, read-window and MLOG-batch field is protected and any difference is rejected.
    /// </summary>
    private static readonly string[] s_runtimeParameters =
    [
        nameof(TableSyncConfig.BatchRowCount),
        nameof(TableSyncConfig.WriteParallelism),
        nameof(TableSyncConfig.Parallelism),
        nameof(TableSyncConfig.MaxBatchBytes)
    ];

    private static readonly HashSet<string> s_runtimeParameterSet = new(s_runtimeParameters, StringComparer.Ordinal);

    public static bool AreEquivalent(TableSyncConfig left, TableSyncConfig right) =>
        Differences(left, right).Count == 0;

    /// <summary>
    /// Deep differences restricted to the protected semantic/identity/target/downstream fields: every public
    /// field except the explicit <see cref="s_runtimeParameters"/> whitelist. Any entry must reject the table.
    /// </summary>
    public static IReadOnlyList<string> ProtectedDifferences(TableSyncConfig left, TableSyncConfig right) =>
        Differences(left, right).Where(difference => !s_runtimeParameterSet.Contains(RootField(difference))).ToList();

    /// <summary>True when <paramref name="fieldName"/> is one of the explicit runtime-parameter whitelist fields.</summary>
    public static bool IsRuntimeParameter(string fieldName) => s_runtimeParameterSet.Contains(RootField(fieldName));

    /// <summary>
    /// Builds the execution copy: starts from the deep-frozen table and applies only the four whitelisted
    /// pure execution-tuning parameters from the caller's table. All protected fields - including
    /// <c>ExpectedSchemaFingerprint</c>, <c>LegacyMappingHash</c>, <c>Initialization</c>, <c>InitialTime</c>,
    /// <c>InitialSequence</c>, <c>LookbackSeconds</c> and <c>MlogMaxBatchRows</c> - remain those of the
    /// frozen configuration.
    /// </summary>
    public static TableSyncConfig ApplyRuntimeParameters(TableSyncConfig frozen, TableSyncConfig supplied)
    {
        ArgumentNullException.ThrowIfNull(frozen);
        ArgumentNullException.ThrowIfNull(supplied);
        if (!string.Equals(frozen.Name, supplied.Name, StringComparison.Ordinal))
        {
            throw new ArgumentException("runtime_parameters_require_same_table_name", nameof(supplied));
        }

        return frozen with
        {
            BatchRowCount = supplied.BatchRowCount,
            WriteParallelism = supplied.WriteParallelism,
            Parallelism = supplied.Parallelism,
            MaxBatchBytes = supplied.MaxBatchBytes
        };
    }

    private static string RootField(string path)
    {
        var cut = path.IndexOfAny(['[', '.']);
        return cut < 0 ? path : path[..cut];
    }

    /// <summary>Returns the sorted field paths whose values differ; empty when the two tables are equivalent.</summary>
    public static IReadOnlyList<string> Differences(TableSyncConfig left, TableSyncConfig right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var differences = new List<string>();
        foreach (var property in s_tableProperties)
        {
            Compare(property.Name, property.GetValue(left), property.GetValue(right), differences);
        }

        return differences;
    }

    private static void Compare(string path, object? left, object? right, List<string> differences)
    {
        if (ReferenceEquals(left, right))
        {
            return;
        }

        if (left is null || right is null)
        {
            differences.Add(path);
            return;
        }

        switch (left)
        {
            case JsonElement leftJson:
                if (right is not JsonElement rightJson || !JsonEquals(leftJson, rightJson))
                {
                    differences.Add(path);
                }

                return;
            case string leftString:
                if (right is not string rightString ||
                    !string.Equals(leftString, rightString, StringComparison.Ordinal))
                {
                    differences.Add(path);
                }

                return;
            case IEnumerable leftSequence:
                if (right is not IEnumerable rightSequence)
                {
                    differences.Add(path);
                    return;
                }

                var leftItems = leftSequence.Cast<object?>().ToList();
                var rightItems = rightSequence.Cast<object?>().ToList();
                if (leftItems.Count != rightItems.Count)
                {
                    differences.Add(path + ".Count");
                    return;
                }

                for (var index = 0; index < leftItems.Count; index++)
                {
                    Compare($"{path}[{index}]", leftItems[index], rightItems[index], differences);
                }

                return;
        }

        var type = left.GetType();
        if (type != right.GetType())
        {
            differences.Add(path);
            return;
        }

        // Contract records (TableSchema, ColumnSchema, TransformSpec, ...) must be compared member by member:
        // their compiler-generated Equals compares nested lists and JsonElement by reference/position.
        if (type.Assembly == typeof(TableSyncConfig).Assembly && type.IsClass)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(p => p.GetIndexParameters().Length == 0)
                         .OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                Compare(path + "." + property.Name, property.GetValue(left), property.GetValue(right), differences);
            }

            return;
        }

        if (!Equals(left, right))
        {
            differences.Add(path);
        }
    }

    /// <summary>
    /// Structural JSON equality: object member order is irrelevant, array order and duplicate member order are
    /// significant, numbers are compared by numeric value. Undefined equals only undefined.
    /// </summary>
    public static bool JsonEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return true;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return NumberEquals(left, right);
            case JsonValueKind.Array:
            {
                if (left.GetArrayLength() != right.GetArrayLength())
                {
                    return false;
                }

                var leftItems = left.EnumerateArray();
                var rightItems = right.EnumerateArray();
                while (leftItems.MoveNext() && rightItems.MoveNext())
                {
                    if (!JsonEquals(leftItems.Current, rightItems.Current))
                    {
                        return false;
                    }
                }

                return true;
            }
            case JsonValueKind.Object:
            {
                var leftGroups = GroupProperties(left);
                var rightGroups = GroupProperties(right);
                if (leftGroups.Count != rightGroups.Count)
                {
                    return false;
                }

                foreach (var (name, leftValues) in leftGroups)
                {
                    if (!rightGroups.TryGetValue(name, out var rightValues) ||
                        leftValues.Count != rightValues.Count)
                    {
                        return false;
                    }

                    for (var index = 0; index < leftValues.Count; index++)
                    {
                        if (!JsonEquals(leftValues[index], rightValues[index]))
                        {
                            return false;
                        }
                    }
                }

                return true;
            }
            default:
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
        }
    }

    private static Dictionary<string, List<JsonElement>> GroupProperties(JsonElement element)
    {
        var groups = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!groups.TryGetValue(property.Name, out var values))
            {
                values = [];
                groups.Add(property.Name, values);
            }

            values.Add(property.Value);
        }

        return groups;
    }

    private static bool NumberEquals(JsonElement left, JsonElement right)
    {
        var leftText = left.GetRawText();
        var rightText = right.GetRawText();
        if (string.Equals(leftText, rightText, StringComparison.Ordinal))
        {
            return true;
        }

        if (decimal.TryParse(leftText, NumberStyles.Float, CultureInfo.InvariantCulture, out var leftDecimal) &&
            decimal.TryParse(rightText, NumberStyles.Float, CultureInfo.InvariantCulture, out var rightDecimal))
        {
            return leftDecimal == rightDecimal;
        }

        return double.TryParse(leftText, NumberStyles.Float, CultureInfo.InvariantCulture, out var leftDouble) &&
               double.TryParse(rightText, NumberStyles.Float, CultureInfo.InvariantCulture, out var rightDouble) &&
               leftDouble.Equals(rightDouble);
    }
}