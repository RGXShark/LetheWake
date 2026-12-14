using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Transforms;

/// <summary>
/// The engine owns operations, progress and the complete original key. Transforms
/// only see projected values. One chain may be shared by concurrent split readers.
/// </summary>
public sealed class TransformChain : IDisposable
{
    private sealed record Step(ITransform Transform, TableSchema Schema, bool CanFilter, bool BuiltIn);

    private readonly Lock _gate = new();
    private readonly List<Step> _steps = [];
    private readonly int[] _keys;
    private readonly bool _appendOnly;
    private readonly bool _allowsDelete;
    private readonly TableSchema _input;
    private bool _requiresLock;
    private volatile bool _disposed;

    public static IReadOnlyList<ITransformConnector> BuiltIns => BuiltInTransforms.All;
    public TableSyncConfig OutputTable { get; private set; }
    public TableSchema OutputSchema { get; private set; }

    private TransformChain(TableSyncConfig table, TableSchema input, bool appendOnly, bool allowsDelete)
    {
        _appendOnly = appendOnly;
        _allowsDelete = allowsDelete;
        OutputTable = table;
        _input = OutputSchema = input;
        if (table.Transforms.Count == 0)
        {
            _keys = [];
            return;
        }
        _input = OutputSchema = Freeze(input, input.Columns);
        if (input.Columns.Count == 0 || table.Columns.Count > 0 &&
            !table.Columns.SequenceEqual(input.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("projection_mismatch");
        _keys = TargetKey.Resolve(table, _input).Select(key => Index(_input, key)).ToArray();
    }

    public static TransformChain Compile(TableSyncConfig table, TableSchema projectedInput,
        IConnectorRegistry registry, bool appendOnly, bool allowsDelete)
    {
        var chain = new TransformChain(table, projectedInput, appendOnly, allowsDelete);
        if (table.Transforms.Count == 0) return chain;
        try
        {
            foreach (var spec in table.Transforms)
            {
                if (registry.Resolve("transform", spec.ProviderId) is not ITransformConnector connector ||
                    !connector.Descriptor.Has("transform") || connector.Descriptor.SemanticVersion < 1 ||
                    connector.Descriptor.SemanticVersion != spec.SemanticVersion ||
                    connector.Descriptor.OptionsVersion != spec.OptionsVersion)
                    throw new InvalidOperationException("transform_provider_invalid");
                chain.AddStep(connector, spec);
            }
            var output = chain.OutputSchema;
            string Rename(string name) => output.Columns[Index(projectedInput, name)].Name;
            chain.OutputTable = table with
            {
                Columns = output.Columns.Select(c => c.Name).ToList(),
                PrimaryKeys = table.PrimaryKeys.Count == 0
                    ? output.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList()
                    : [.. table.PrimaryKeys],
                ResolvedSchema = output,
                ChecksumColumns = table.ChecksumColumns.Select(Rename).ToList(),
                ChecksumNumericColumn = string.IsNullOrWhiteSpace(table.ChecksumNumericColumn)
                    ? null : Rename(table.ChecksumNumericColumn),
                UpdateTimeColumn = string.IsNullOrWhiteSpace(table.UpdateTimeColumn)
                    ? null : Rename(table.UpdateTimeColumn)
            };
            return chain;
        }
        catch (Exception error)
        {
            try { chain.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            throw;
        }
    }

    private void AddStep(ITransformConnector connector, TransformSpec spec)
    {
        var canFilter = connector.Descriptor.Has("filter");
        if (canFilter && !_appendOnly && !_allowsDelete)
            throw new InvalidOperationException("transform_delete_required");
        var builtIn = BuiltIns.Any(c => ReferenceEquals(c, connector));
        _requiresLock |= !builtIn;
        var transform = connector.Create(spec.Options.Clone());
        // Register ownership before Describe so failures in third-party planning also release the instance.
        _steps.Add(new Step(transform, OutputSchema, canFilter, builtIn));
        var described = transform.Describe(OutputSchema);
        if (described?.Columns is null || described.Columns.Count != _input.Columns.Count)
            throw new InvalidOperationException("transform_projection_mismatch");
        var next = Freeze(_input, described.Columns);
        foreach (var i in _keys)
        {
            if (next.Columns[i] != _input.Columns[i] ||
                builtIn && spec.ProviderId == "lethewake.map" &&
                _input.Columns[i].Name.Equals(spec.Options.GetProperty("column").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("transform_key_changed");
        }
        for (var i = 0; i < next.Columns.Count; i++)
        {
            if (next.Columns[i].IsPrimaryKey != _input.Columns[i].IsPrimaryKey)
                throw new InvalidOperationException("transform_key_changed");
        }
        _steps[^1] = _steps[^1] with { Schema = next };
        OutputSchema = next;
    }

    private static TableSchema Freeze(TableSchema input, IReadOnlyList<ColumnSchema> columns)
    {
        var copy = Array.AsReadOnly(columns.ToArray());
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in copy)
        {
            if (!names.Add(NameGuard.ValidateIdentifier(column.Name)))
                throw new InvalidOperationException("transform_duplicate_column");
            TransformValue.ValidateSchema(column);
        }
        return input with
        {
            Columns = copy,
            Fingerprint = SchemaFingerprint.Compute(input.SchemaName, input.TableName, copy)
        };
    }

    private static int Index(TableSchema schema, string name)
    {
        for (var i = 0; i < schema.Columns.Count; i++)
        {
            if (name.Equals(schema.Columns[i].Name, StringComparison.OrdinalIgnoreCase)) return i;
        }
        throw new InvalidOperationException("transform_column_missing");
    }

    public RowRecord? Apply(RowRecord input, bool snapshot = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_steps.Count == 0) return input;
        // Official steps are immutable after Describe. External sessions default to serial access.
        if (!_requiresLock) return ApplyCore(input, snapshot);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ApplyCore(input, snapshot);
        }
    }

    private RowRecord? ApplyCore(RowRecord input, bool snapshot)
    {
        if (input.Values.Length != _input.Columns.Count) throw new InvalidOperationException("projection_mismatch");
        foreach (var i in _keys)
        {
            if (input.Values[i] is null or DBNull) throw new InvalidOperationException("target_key_missing");
            TransformValue.Validate(input.Values[i], _input.Columns[i]);
        }
        // A physical deletion has no guaranteed non-key values. Never run a filter or
        // conversion against this sparse record, and never synthesize the old partition.
        if (input.Operation == RowOperation.Delete) return Delete(input);
        if (input.Operation != RowOperation.Upsert) throw new InvalidOperationException("transform_operation_invalid");
        Validate(input.Values, _input);
        var values = input.Values;
        foreach (var step in _steps)
        {
            // External implementations may retain arrays and binary fields. Do not
            // let such references point into the source record or a later encoded row.
            var next = step.Transform.Apply(step.BuiltIn ? values : Array.AsReadOnly(Copy(values)));
            if (next is null)
            {
                if (!step.CanFilter) throw new InvalidOperationException("transform_unexpected_filter");
                return snapshot || _appendOnly ? null : Delete(input);
            }
            if (next.Length != _input.Columns.Count) throw new InvalidOperationException("transform_projection_mismatch");
            values = step.BuiltIn ? next : Copy(next);
            foreach (var i in _keys)
            {
                var same = input.Values[i] is byte[] original && values[i] is byte[] current
                    ? original.AsSpan().SequenceEqual(current) : Equals(input.Values[i], values[i]);
                if (!same) throw new InvalidOperationException("transform_key_changed");
            }
            Validate(values, step.Schema);
        }
        return input with { Values = values };
    }

    private RowRecord Delete(RowRecord original)
    {
        if (!_allowsDelete || _appendOnly) throw new InvalidOperationException("transform_delete_required");
        var key = new object?[original.Values.Length];
        foreach (var i in _keys) key[i] = original.Values[i];
        return original with { Values = key, Operation = RowOperation.Delete };
    }

    private static object?[] Copy(object?[] values)
    {
        var copy = (object?[])values.Clone();
        for (var i = 0; i < copy.Length; i++)
        {
            if (copy[i] is byte[] bytes) copy[i] = bytes.Clone();
        }
        return copy;
    }

    private static void Validate(object?[] values, TableSchema schema)
    {
        for (var i = 0; i < values.Length; i++) TransformValue.Validate(values[i], schema.Columns[i]);
    }

    public async Task<PartitionFingerprint> FingerprintAsync(
        IAsyncEnumerable<RowRecord> rows, DateOnly day, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        var accumulator = new PartitionAccumulator(OutputTable, day);
        await foreach (var row in rows.WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            accumulator.CheckInput(row);
            if (Apply(row, snapshot: true) is { } output) accumulator.Add(output);
        }
        ct.ThrowIfCancellationRequested();
        return accumulator.Finish();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            List<Exception>? errors = null;
            for (var i = _steps.Count - 1; i >= 0; i--)
            {
                try { _steps[i].Transform.Dispose(); }
                catch (Exception error) { (errors ??= []).Add(error); }
            }
            if (errors is not null) throw new AggregateException(errors);
        }
    }
}
