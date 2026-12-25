using System.Collections.Concurrent;
using LetheWake.Contracts;
using LetheWake.Sink.Doris;

namespace LetheWake.Tests;

internal static class W1BTestSupport
{
    public const string Username = "root";
    public const string Password = "pw-03b";

    public static DorisSinkConfig Sink(
        string feEndpoint,
        string? beEndpoint = null,
        string database = "ods",
        int maxRetries = 0,
        int timeoutSeconds = 5,
        bool readStreamLoadHistory = false,
        CompressionKind compression = CompressionKind.None) => new()
    {
        Database = database,
        FeHttpEndpoints = feEndpoint,
        BeHttpEndpoints = beEndpoint,
        Username = Username,
        Password = Password,
        MaxRetries = maxRetries,
        HttpTimeoutSeconds = timeoutSeconds,
        ReadStreamLoadHistory = readStreamLoadHistory,
        Compression = compression
    };

    public static TableSyncConfig Table(string table = "demo") => new()
    {
        TargetTable = table,
        Columns = ["ID", "QTY"]
    };

    public static IReadOnlyDictionary<string, string?> Row(params (string Name, string? Value)[] pairs)
    {
        var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in pairs)
        {
            row[name] = value;
        }

        return row;
    }

    public static IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows(
        params IReadOnlyDictionary<string, string?>[] rows) => rows;

    public static HttpClient NoRedirectClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static readonly byte[] Payload = Enumerable.Range(0, 4096).Select(i => (byte)(i * 37 % 251)).ToArray();
}

internal sealed class W1BDiagnosticSink : IDiagnosticEventSink
{
    private readonly ConcurrentQueue<DiagnosticEvent> _events = new();
    public IReadOnlyList<DiagnosticEvent> Events => _events.ToArray();
    public void Record(DiagnosticEvent diagnosticEvent) => _events.Enqueue(diagnosticEvent);
}

internal sealed class W1BFakeSqlExecutor : IDorisSqlQueryExecutor
{
    private readonly List<SqlStatement> _statements = [];
    public IReadOnlyList<SqlStatement> Statements { get; }
    public Func<SqlStatement, DorisSqlQueryResult> Handler { get; set; } =
        _ => new DorisSqlQueryResult { Rows = Array.Empty<IReadOnlyDictionary<string, string?>>() };

    public W1BFakeSqlExecutor()
    {
        Statements = _statements;
    }

    public Task<DorisSqlQueryResult> QueryAsync(DorisSinkConfig sink, SqlStatement statement, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _statements.Add(statement);
        return Task.FromResult(Handler(statement));
    }
}

internal sealed class W1BStubHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, W1BStubRequest, HttpResponseMessage> _responder;
    private readonly List<W1BStubRequest> _requests = [];

    public W1BStubHttpHandler(Func<HttpRequestMessage, W1BStubRequest, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    public IReadOnlyList<W1BStubRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToArray();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var body = request.Content is null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(ct);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        var recorded = new W1BStubRequest(request.Method.Method, request.RequestUri!, headers, body);
        lock (_requests)
        {
            _requests.Add(recorded);
        }

        return _responder(request, recorded);
    }
}

internal sealed record W1BStubRequest(
    string Method,
    Uri Uri,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body);

internal static class W1BHttpResponses
{
    public static HttpResponseMessage Json(int status, string json)
    {
        return new HttpResponseMessage((System.Net.HttpStatusCode)status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }

    public static HttpResponseMessage Redirect(int status, string location)
    {
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)status);
        response.Headers.Location = new Uri(location);
        return response;
    }
}
