using LetheWake.Core.Security;
using Xunit;

namespace LetheWake.Tests;

[Collection("Isolated credential home")]
public sealed class CredentialStoreReadOnlyTests : IDisposable
{
    private const string Home = "LETHEWAKE_CREDENTIAL_HOME";
    private readonly string? _homeBefore = Environment.GetEnvironmentVariable(Home);
    private readonly string? _keyBefore = Environment.GetEnvironmentVariable("LETHEWAKE_KEY_FILE");
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("lw-credential-probe-");

    public CredentialStoreReadOnlyTests()
    {
        Environment.SetEnvironmentVariable("LETHEWAKE_KEY_FILE", null);
    }

    [Fact]
    public void AvailableDoesNotCreateDirectoriesOrKeyFilesForFreshHome()
    {
        var fresh = Path.Combine(_temp.FullName, "fresh", "home");
        Environment.SetEnvironmentVariable(Home, fresh);

        Assert.True(LocalCredentialStore.Available());

        Assert.Empty(Directory.GetFileSystemEntries(_temp.FullName));
        Assert.False(Directory.Exists(fresh));
        Assert.False(Directory.Exists(Path.Combine(fresh, "LetheWake")));
        Assert.False(Directory.Exists(Path.Combine(fresh, "keys-v2")));
        Assert.False(File.Exists(Path.Combine(fresh, "LetheWake", "credentials-v1", "wrapped-key")));
    }

    [Fact]
    public void AvailableDoesNotCreateStoreForExistingEmptyHome()
    {
        var existing = Path.Combine(_temp.FullName, "existing");
        Directory.CreateDirectory(existing);
        Environment.SetEnvironmentVariable(Home, Path.Combine(existing, "nested-home"));

        Assert.True(LocalCredentialStore.Available());

        Assert.Empty(Directory.GetFileSystemEntries(existing));
        Assert.False(Directory.Exists(Path.Combine(existing, "nested-home", "LetheWake")));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Home, _homeBefore);
        Environment.SetEnvironmentVariable("LETHEWAKE_KEY_FILE", _keyBefore);
        _temp.Delete(true);
    }
}