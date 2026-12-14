using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

namespace Example.Status;

public sealed class PluginFactory : IPluginFactory
{
    public IReadOnlyList<IProvider> Providers { get; } = [new StatusConnector()];
}

public sealed class StatusConnector : ITransformConnector
{
    public ProviderDescriptor Descriptor { get; } = new("example.status.map", "transform", 1, 1, ["transform"],
        [new PluginField("Column", "string", "状态列", "Status column", Required: true)],
        "订单状态映射", "Order status mapping");

    public ITransform Create(JsonElement options) => new StatusMap(options.GetProperty("Column").GetString()!);
}

internal sealed class StatusMap(string column) : ITransform
{
    private int _index = -1;

    public TableSchema Describe(TableSchema input)
    {
        _index = input.Columns.ToList().FindIndex(c => c.Name.Equals(column, StringComparison.OrdinalIgnoreCase));
        if (_index < 0 || input.Columns[_index].CanonicalType != CanonicalType.String || input.Columns[_index].IsPrimaryKey)
            throw new InvalidOperationException("status_column_invalid");
        return input;
    }

    public object?[] Apply(IReadOnlyList<object?> values)
    {
        if (_index < 0) throw new InvalidOperationException("status_description_required");
        var mapped = values.ToArray();
        mapped[_index] = values[_index] switch
        {
            "N" => "new",
            "P" => "paid",
            "S" => "shipped",
            var original => original
        };
        return mapped;
    }

    public void Dispose() { }
}
