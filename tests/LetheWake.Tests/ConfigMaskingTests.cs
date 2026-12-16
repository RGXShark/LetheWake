using LetheWake.Host.Web;
using Xunit;

namespace LetheWake.Tests;

public sealed class ConfigMaskingTests
{
    [Theory]
    [InlineData("http://admin:url-secret@doris.example.com:8030/api", "url-secret")]
    [InlineData("Server=db;User ID=reader;Password=pw-secret;Database=wms", "pw-secret")]
    [InlineData("Server=db;Pwd=pwd-secret;Database=wms", "pwd-secret")]
    [InlineData("Endpoint=https://api.example;Secret=top-secret;Token=tok-secret;ApiKey=key-secret", "top-secret")]
    [InlineData("Endpoint=https://api.example;Token=tok-secret;ApiKey=key-secret", "tok-secret")]
    [InlineData("Endpoint=https://api.example;ApiKey=key-secret", "key-secret")]
    public void MaskConnectionStringHidesEmbeddedCredentialsAndSecretKeys(string raw, string secret)
    {
        var masked = ConfigDocumentStore.MaskConnectionString(raw);

        Assert.DoesNotContain(secret, masked, StringComparison.Ordinal);
        Assert.Contains("******", masked, StringComparison.Ordinal);
    }

    [Fact]
    public void MaskConnectionStringMasksAllSecretKeyFormsTogether()
    {
        const string raw = "Endpoint=https://user:url-secret@host/api;Password=pw;Secret=sc;Token=tk;ApiKey=ak";
        var masked = ConfigDocumentStore.MaskConnectionString(raw);

        foreach (var secret in new[] { "url-secret", "pw", "sc", "tk", "ak" })
            Assert.DoesNotContain(secret, masked, StringComparison.Ordinal);
        Assert.Contains("https://user:******@host/api", masked, StringComparison.Ordinal);
    }
}