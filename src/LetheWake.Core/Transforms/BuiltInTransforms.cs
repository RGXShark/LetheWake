using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Transforms;

internal static class BuiltInTransforms
{
    private static readonly PluginField s_column = new("column", "string", "字段", "Column", true);

    public static IReadOnlyList<ITransformConnector> All { get; } = Array.AsReadOnly<ITransformConnector>(
    [
        new Connector("rename", "字段改名", "Rename", [new("to", "string", "新名称", "New name", true)]),
        new Connector("convert", "类型转换", "Convert",
        [
            new("type", "enum", "目标类型", "Target type", true, Enum.GetNames<CanonicalType>()),
            new("precision", "int", "精度", "Precision", Minimum: 1, Maximum: 38, DependsOn: "type", EqualsValue: "Decimal"),
            new("scale", "int", "小数位数", "Scale", Minimum: 0, Maximum: 38, DependsOn: "type", EqualsValue: "Decimal"),
            new("maxLength", "int", "最大长度", "Maximum length", Minimum: 1, DependsOn: "type", EqualsValue: "String")
        ]),
        new Connector("map", "字典映射", "Map values", [new("values", "json", "映射字典", "Dictionary", true)]),
        new Connector("filter", "保留匹配行", "Keep matching rows", [new("equals", "string", "等于", "Equals", true)])
    ]);

    private sealed class Connector(string operation, string zh, string en, PluginField[] fields) : ITransformConnector
    {
        public ProviderDescriptor Descriptor { get; } = new("lethewake." + operation, "transform", 1, 1,
            operation == "filter" ? ["transform", "filter"] : ["transform"], [s_column, .. fields], zh, en);

        public ITransform Create(JsonElement options)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("transform_options_invalid");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in options.EnumerateObject())
            {
                if (!names.Add(field.Name) || !Descriptor.Fields.Any(f => f.Name == field.Name))
                    throw new InvalidOperationException("transform_option_invalid");
            }
            if (Descriptor.Fields.Any(f => f.Required && !names.Contains(f.Name)))
                throw new InvalidOperationException("transform_option_required");
            return new ColumnTransform(operation, options.Clone());
        }
    }

    private sealed class ColumnTransform(string operation, JsonElement options) : ITransform
    {
        private int _index = -1;
        private Func<object, object?>? _convert;
        private Func<object?, bool>? _matches;

        public TableSchema Describe(TableSchema input)
        {
            var columns = input.Columns.ToArray();
            var name = NameGuard.ValidateIdentifier(options.GetProperty("column").GetString());
            _index = Array.FindIndex(columns, c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (_index < 0) throw new InvalidOperationException("transform_column_missing");
            var source = columns[_index];
            switch (operation)
            {
                case "rename":
                    columns[_index] = source with { Name = NameGuard.ValidateIdentifier(options.GetProperty("to").GetString()) };
                    break;
                case "convert":
                    var target = ConversionSchema(source);
                    _convert = value => ConvertValue(source, target, value);
                    columns[_index] = target;
                    break;
                case "map":
                    var values = ReadDictionary(source, options.GetProperty("values"));
                    _convert = value => values.GetValueOrDefault((string)value, (string)value);
                    break;
                case "filter":
                    var equals = Literal(options.GetProperty("equals"), source);
                    _matches = value => value is null or DBNull ? equals is null :
                        string.Equals(ComparisonText(value, source), equals, StringComparison.Ordinal);
                    break;
            }
            return input with { Columns = columns };
        }

        public object?[]? Apply(IReadOnlyList<object?> values)
        {
            var value = values[_index];
            if (_matches is not null && !_matches(value)) return null;
            var result = values.ToArray();
            if (_convert is not null && value is not (null or DBNull)) result[_index] = _convert(value);
            return result;
        }

        public void Dispose() { }

        private ColumnSchema ConversionSchema(ColumnSchema source)
        {
            var name = options.GetProperty("type").GetString();
            if (!Enum.TryParse<CanonicalType>(name, true, out var type) ||
                !string.Equals(type.ToString(), name, StringComparison.OrdinalIgnoreCase) || !Enum.IsDefined(type))
                throw new InvalidOperationException("transform_type_invalid");
            int? Option(string key) => options.TryGetProperty(key, out var value) ? value.GetInt32() : null;
            var precision = Option("precision");
            var scale = Option("scale");
            var length = Option("maxLength");
            if (type != CanonicalType.Decimal && (precision.HasValue || scale.HasValue) ||
                type != CanonicalType.String && length.HasValue)
                throw new InvalidOperationException("transform_option_invalid");
            return new ColumnSchema(source.Name, type, type.ToString(), source.Nullable,
                precision, scale, length, source.IsPrimaryKey);
        }

        private static object ConvertValue(ColumnSchema source, ColumnSchema target, object value)
        {
            if (source.CanonicalType == target.CanonicalType && source.CanonicalType != CanonicalType.Decimal)
                return value;
            if (source.CanonicalType == CanonicalType.Date && target.CanonicalType == CanonicalType.DateTime)
                return TransformValue.Day(value, true).ToDateTime(TimeOnly.MinValue);
            if (source.CanonicalType == CanonicalType.DateTime && target.CanonicalType == CanonicalType.Date)
                return TransformValue.Day(value, true);

            var text = TransformValue.Text(value, source);
            if (source.CanonicalType == CanonicalType.Decimal && target.CanonicalType is CanonicalType.Int32 or CanonicalType.Int64 &&
                text.Contains('.'))
                text = text.TrimEnd('0').TrimEnd('.');
            var result = TransformValue.Parse(text, target);
            if (result is double real && source.CanonicalType is CanonicalType.Int64 or CanonicalType.Decimal)
            {
                var scale = source.CanonicalType == CanonicalType.Decimal ? source.Scale : 0;
                if (real.ToString("F" + scale, System.Globalization.CultureInfo.InvariantCulture) != text)
                    throw new InvalidOperationException("transform_precision_lost");
            }
            return result;
        }

        private static Dictionary<string, string> ReadDictionary(ColumnSchema source, JsonElement options)
        {
            if (source.CanonicalType != CanonicalType.String || options.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("transform_dictionary_invalid");
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in options.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.String || !result.TryAdd(item.Name, item.Value.GetString()!))
                    throw new InvalidOperationException("transform_dictionary_invalid");
                TransformValue.Validate(result[item.Name], source);
            }
            return result;
        }

        private static string? Literal(JsonElement value, ColumnSchema source)
        {
            if (value.ValueKind == JsonValueKind.Null) return null;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number or JsonValueKind.False or JsonValueKind.True => value.GetRawText(),
                _ => throw new InvalidOperationException("transform_filter_invalid")
            };
            return ComparisonText(TransformValue.Parse(text, source), source);
        }

        private static string ComparisonText(object value, ColumnSchema column) =>
            value is 0d or 0f ? "0" : TransformValue.Text(value, column);
    }
}
