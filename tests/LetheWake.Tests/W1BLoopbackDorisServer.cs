using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LetheWake.Tests;

public sealed record W1BRecordedRequest(
    string Method,
    string Target,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

public sealed record W1BResponse
{
    public int Status { get; init; } = 200;
    public string BodyText { get; init; } = string.Empty;
    public string ContentType { get; init; } = "application/json";
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public TimeSpan Delay { get; init; }
    public bool DropWithoutResponse { get; init; }
    public bool AbortConnection { get; init; }
    public bool TruncateBody { get; init; }
    public bool HoldOpen { get; init; }

    public static W1BResponse FromJson(int status, string json, IReadOnlyDictionary<string, string>? headers = null) =>
        new()
        {
            Status = status,
            BodyText = json,
            Headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };

    public static W1BResponse Redirect(string location, int status = 307) =>
        new()
        {
            Status = status,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Location"] = location }
        };
}

public static class W1BScript
{
    /// <summary>Return responses in order; the last one repeats once the script is exhausted.</summary>
    public static Func<W1BRecordedRequest, W1BResponse> Sequence(params W1BResponse[] responses)
    {
        var index = -1;
        return _ =>
        {
            var i = Interlocked.Increment(ref index);
            return i < responses.Length ? responses[i] : responses[^1];
        };
    }
}

/// <summary>
/// Independent raw-TCP HTTP/1.1 loopback server for W1B transport tests. It binds only
/// 127.0.0.0/8 on port 0, records every request (headers + raw body bytes) and can script
/// delays, dropped connections, truncated bodies and arbitrary responses. No external network
/// is reachable from this fixture.
/// </summary>
public sealed class W1BLoopbackDorisServer : IDisposable, IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<W1BRecordedRequest> _requests = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private readonly Task _acceptLoop;
    private readonly string _host;
    private int _nextConnection;
    private int _disposed;

    public W1BLoopbackDorisServer(IPAddress? address = null, Func<W1BRecordedRequest, W1BResponse>? handler = null)
    {
        var bindAddress = address ?? IPAddress.Loopback;
        _listener = new TcpListener(bindAddress, 0);
        handler ??= _ => W1BResponse.FromJson(200, "{}");
        Handler = handler;
        _listener.Start();
        var endpoint = (IPEndPoint)_listener.LocalEndpoint;
        _host = endpoint.Address.ToString();
        Port = endpoint.Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public W1BLoopbackDorisServer(Func<W1BRecordedRequest, W1BResponse> handler)
        : this(null, handler)
    {
    }

    public int Port { get; }
    public string BaseUrl => $"http://{_host}:{Port}";
    public Func<W1BRecordedRequest, W1BResponse> Handler { get; set; }
    public IReadOnlyList<W1BRecordedRequest> Requests => _requests.ToArray();
    public int RequestCount => _requests.Count;

    public async Task<bool> WaitForRequestsAsync(int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_requests.Count >= count)
            {
                return true;
            }

            await Task.Delay(20);
        }

        return _requests.Count >= count;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            var id = Interlocked.Increment(ref _nextConnection);
            _clients[id] = client;
            _ = Task.Run(() => HandleConnectionAsync(client, id));
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, int id)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, _stop.Token);
                if (request is null)
                {
                    return;
                }

                _requests.Enqueue(request);
                var response = Handler(request);
                await WriteResponseAsync(stream, client, response, _stop.Token);
            }
            catch (Exception)
            {
                // The client may have timed out or closed; the recorded request is the assertion surface.
            }
            finally
            {
                _clients.TryRemove(id, out _);
            }
        }
    }

    private static async Task<W1BRecordedRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new List<byte>(4096);
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var chunk = new byte[4096];
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                return null;
            }

            buffer.AddRange(chunk.AsSpan(0, read));
            headerEnd = FindHeaderEnd(buffer);
        }

        var headerText = Encoding.ASCII.GetString(buffer.ToArray(), 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 3)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
        }

        if (headers.TryGetValue("Expect", out var expect) &&
            expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);
            await stream.FlushAsync(ct);
        }

        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var lengthText))
        {
            _ = int.TryParse(lengthText, out contentLength);
        }

        var bodyStart = headerEnd + 4;
        while (buffer.Count < bodyStart + contentLength)
        {
            var chunk = new byte[16384];
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                break;
            }

            buffer.AddRange(chunk.AsSpan(0, read));
        }

        var body = new byte[contentLength];
        for (var i = 0; i < contentLength && bodyStart + i < buffer.Count; i++)
        {
            body[i] = buffer[bodyStart + i];
        }

        return new W1BRecordedRequest(requestLine[0], requestLine[1], headers, body);
    }

    private static int FindHeaderEnd(List<byte> bytes)
    {
        for (var i = 0; i + 3 < bytes.Count; i++)
        {
            if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10)
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream, TcpClient client, W1BResponse response, CancellationToken stop)
    {
        if (response.HoldOpen)
        {
            await Task.Delay(Timeout.Infinite, stop);
            return;
        }

        if (response.Delay > TimeSpan.Zero)
        {
            await Task.Delay(response.Delay, stop);
        }

        if (response.AbortConnection)
        {
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
            return;
        }

        if (response.DropWithoutResponse)
        {
            client.Client.Close();
            return;
        }

        var body = Encoding.UTF8.GetBytes(response.BodyText);
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(Reason(response.Status)).Append("\r\n");
        head.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        head.Append("Content-Length: ")
            .Append(response.TruncateBody ? body.Length + 64 : body.Length).Append("\r\n");
        head.Append("Connection: close\r\n");
        foreach (var header in response.Headers)
        {
            head.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), stop);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, stop);
        }

        await stream.FlushAsync(stop);
        if (response.TruncateBody)
        {
            await Task.Delay(80, stop);
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
        }
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        307 => "Temporary Redirect",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status"
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _listener.Stop();
        foreach (var client in _clients.Values)
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // Best effort fixture teardown.
            }
        }

        try
        {
            _acceptLoop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Best effort fixture teardown.
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
