using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

/// <summary>Support for W1 fix 03 redirect tests. All credentials here are synthetic.</summary>
internal static class W1Fix03Support
{
    public const string Username = "w1fix03_synthetic_user";
    public const string Password = "w1fix03_synthetic_pass";
    public const string SuccessBody =
        """{"Label":"batch_1","Status":"Success","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2,"NumberUnselectedRows":0}""";
    public const string UnknownJson = """{"code":0,"data":"UNKNOWN"}""";

    public static string AuthorizationHeader =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}"));

    public static DorisSinkConfig Sink(string feEndpoint, string? beEndpoint = null, bool directToBe = false) =>
        W1BTestSupport.Sink(feEndpoint, beEndpoint) with
        {
            Username = Username,
            Password = Password,
            DirectToBe = directToBe
        };

    public static HttpClient Client()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            UseProxy = false
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static void AssertListenerReceivedNothing(W1BLoopbackDorisServer listener)
    {
        Assert.Equal(0, listener.RequestCount);
        Assert.Equal(0, listener.Requests.Count(r => r.Header("Authorization") is not null));
        Assert.Equal(0, listener.Requests.Sum(r => r.Body.Length));
    }

    public static void AssertNoCredentialLeak(IReadOnlyList<DiagnosticEvent> events, BatchTransportOutcome outcome)
    {
        var dump = JsonSerializer.Serialize(events) + Environment.NewLine + JsonSerializer.Serialize(outcome);
        Assert.DoesNotContain("Authorization", dump, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Basic ", dump, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(AuthorizationHeader, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(Username, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, dump, StringComparison.Ordinal);
    }
}