namespace LetheWake.Contracts;

/// <summary>Optional local editor capabilities. Existing adapters can continue to use manual table names.</summary>
public interface ITableCatalog<T>
{
    Task<IReadOnlyList<string>> ListTablesAsync(T config, string? schema, CancellationToken ct);
}

public interface IDestinationTableCreator
{
    Task CreateMissingTableAsync(DorisSinkConfig config, SqlStatement generatedDefinition, CancellationToken ct);
}

public interface ISourceConnectionBuilder
{
    string BuildConnectionString(string host, int port, string database, string username, string password,
        bool sid, string? tls, string? charset);
}

public interface ISourceConnectionUpdater
{
    string UpdateConnectionString(
        string existingConnectionString,
        string? host,
        int? port,
        string? database,
        string? username,
        string? password,
        bool? sid,
        string? tls,
        string? charset);
}

public interface ICredentialProvider
{
    string Scheme { get; }
    bool CanResolve(string reference);
    bool IsAvailable(out string? errorCode);
    string? Resolve(string reference, string? owner = null);
}
