using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Security;
using MySqlConnector;

namespace LetheWake.Sink.Doris;

public enum DorisSqlFailureKind
{
    None,
    PermissionDenied,
    AuthenticationFailed,
    TableMissing,
    DatabaseMissing,
    ConnectionUnavailable,
    Timeout,
    Unknown
}

/// <summary>Read-only SQL query result with an explicit failure kind. Rows are string/null values.</summary>
public sealed record DorisSqlQueryResult
{
    public IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows { get; init; } =
        Array.Empty<IReadOnlyDictionary<string, string?>>();

    public string? ErrorCode { get; init; }
    public int? MySqlErrorNumber { get; init; }
    public DorisSqlFailureKind Failure { get; init; } = DorisSqlFailureKind.None;
    public bool IsSuccess => ErrorCode is null && Failure == DorisSqlFailureKind.None;
}

/// <summary>
/// Read-only SQL seam (SHOW STREAM LOAD / SHOW TRANSACTION / DESC / SHOW BACKENDS).
/// Production uses <see cref="DorisMySqlQueryExecutor"/>; tests can supply deterministic fakes.
/// </summary>
public interface IDorisSqlQueryExecutor
{
    Task<DorisSqlQueryResult> QueryAsync(DorisSinkConfig sink, SqlStatement statement, CancellationToken ct);
}

public static class DorisSqlFailures
{
    public static DorisSqlFailureKind Classify(int number) => number switch
    {
        1044 => DorisSqlFailureKind.PermissionDenied, // ER_DBACCESS_DENIED_ERROR
        1045 => DorisSqlFailureKind.AuthenticationFailed, // ER_ACCESS_DENIED_ERROR
        1142 => DorisSqlFailureKind.PermissionDenied, // ER_TABLEACCESS_DENIED_ERROR
        1143 => DorisSqlFailureKind.PermissionDenied, // ER_COLUMNACCESS_DENIED_ERROR
        1227 => DorisSqlFailureKind.PermissionDenied, // ER_SPECIFIC_ACCESS_DENIED_ERROR
        1146 => DorisSqlFailureKind.TableMissing, // ER_NO_SUCH_TABLE
        1049 => DorisSqlFailureKind.DatabaseMissing, // ER_BAD_DB_ERROR
        1042 or 1043 or 1053 or 2002 or 2003 or 2005 or 2006 or 2013 => DorisSqlFailureKind.ConnectionUnavailable,
        1317 or 3024 => DorisSqlFailureKind.Timeout, // query interrupted / max execution time
        _ => DorisSqlFailureKind.Unknown
    };

    public static string Code(DorisSqlFailureKind failure) => failure switch
    {
        DorisSqlFailureKind.PermissionDenied => "sql_permission_denied",
        DorisSqlFailureKind.AuthenticationFailed => "sql_authentication_failed",
        DorisSqlFailureKind.TableMissing => "sql_table_missing",
        DorisSqlFailureKind.DatabaseMissing => "sql_database_missing",
        DorisSqlFailureKind.ConnectionUnavailable => "sql_connection_unavailable",
        DorisSqlFailureKind.Timeout => "sql_timeout",
        DorisSqlFailureKind.None => string.Empty,
        _ => "sql_error"
    };

    public static bool IsAuthorizationFailure(DorisSqlFailureKind failure) =>
        failure is DorisSqlFailureKind.PermissionDenied or DorisSqlFailureKind.AuthenticationFailed;
}

public static class DorisSqlRow
{
    public static string? Get(IReadOnlyDictionary<string, string?> row, params string[] names)
    {
        foreach (var name in names)
        {
            foreach (var pair in row)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }

        return null;
    }

    public static long? GetCount(IReadOnlyDictionary<string, string?> row, params string[] names)
    {
        var text = Get(row, names);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}

/// <summary>Default MySqlConnector-backed read-only executor used by the Doris sink.</summary>
public sealed class DorisMySqlQueryExecutor : IDorisSqlQueryExecutor
{
    public async Task<DorisSqlQueryResult> QueryAsync(DorisSinkConfig sink, SqlStatement statement, CancellationToken ct)
    {
        try
        {
            await using var conn = new MySqlConnection(BuildConnectionString(sink));
            await conn.OpenAsync(ct);
            await using var command = new MySqlCommand(statement.Sql, conn)
            {
                CommandTimeout = Math.Clamp(sink.HttpTimeoutSeconds, 1, int.MaxValue)
            };
            foreach (var parameter in statement.Parameters)
            {
                command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
            }

            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<IReadOnlyDictionary<string, string?>>();
            while (await reader.ReadAsync(ct))
            {
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i)
                        ? null
                        : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
                }

                rows.Add(row);
            }

            return new DorisSqlQueryResult { Rows = rows };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.Timeout,
                ErrorCode = DorisSqlFailures.Code(DorisSqlFailureKind.Timeout)
            };
        }
        catch (MySqlException ex) when (!ct.IsCancellationRequested)
        {
            var failure = DorisSqlFailures.Classify(ex.Number);
            return new DorisSqlQueryResult
            {
                Failure = failure,
                MySqlErrorNumber = ex.Number,
                ErrorCode = DorisSqlFailures.Code(failure)
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException)
        {
            return new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.ConnectionUnavailable,
                ErrorCode = DorisSqlFailures.Code(DorisSqlFailureKind.ConnectionUnavailable)
            };
        }
    }

    private static string BuildConnectionString(DorisSinkConfig sink)
    {
        var (username, password) = CredentialResolver.ResolveDorisCredentials(sink);
        return new MySqlConnectionStringBuilder
        {
            Server = sink.QueryHost,
            Port = (uint)sink.QueryPort,
            UserID = username,
            Password = password,
            Database = sink.Database,
            AllowUserVariables = true,
            ConnectionTimeout = 30
        }.ConnectionString;
    }
}
