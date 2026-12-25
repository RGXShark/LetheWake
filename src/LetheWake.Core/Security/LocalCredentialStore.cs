using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Security;

/// <summary>Immutable, user-scoped credentials. A new reference publishes with the configuration
/// so running tasks and the daemon's previous snapshot keep their original connection.</summary>
public static class LocalCredentialStore
{
    private const string Prefix = "LETHEWAKE_LOCAL_";

    public static bool IsLocal(string? name) => name?.StartsWith(Prefix, StringComparison.Ordinal) == true &&
        Guid.TryParseExact(name[(name.StartsWith(BoundPrefix, StringComparison.Ordinal) ? BoundPrefix.Length : Prefix.Length)..], "N", out _);

    private const string BoundPrefix = Prefix + "V2_";
    public static string Owner(string project, string role, string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(new[] { project, role, name.ToUpperInvariant() }))));

    public static string Purpose(string? id, string original, string? owner) =>
        id?.StartsWith(BoundPrefix, StringComparison.Ordinal) == true ? owner + ":" + original : original;

    public static string SourceScope(SourceConnectionConfig source) =>
        Purpose(source.ConnectionStringEnv, source.Kind.ToString(), source.CredentialOwner);

    public static bool Available()
    {
        try
        {
            var root = RootPath();
            var configured = Environment.GetEnvironmentVariable("LETHEWAKE_KEY_FILE");
            if (!string.IsNullOrEmpty(configured))
            {
                var keyFile = ReadKeyFile(configured);
                CryptographicOperations.ZeroMemory(keyFile);
                ValidateStore(root);
                return true;
            }

            ValidateStore(root);
            if (OperatingSystem.IsWindows())
            {
                const string name = "LetheWake.Credentials.v2";
                var file = Path.Combine(root, "wrapped-key");
                if (!File.Exists(file)) return true;
                if (!CngKey.Exists(name)) return false;
                using var wrapping = CngKey.Open(name);
                using var rsa = new RSACng(wrapping);
                var material = rsa.Decrypt(File.ReadAllBytes(file), RSAEncryptionPadding.OaepSHA256);
                var valid = material.Length == 32;
                CryptographicOperations.ZeroMemory(material);
                return valid;
            }

            var keyDir = Path.Combine(Path.GetDirectoryName(root)!, "keys-v2");
            if (!Directory.Exists(keyDir)) return true;
            ValidateDirectoryPermissions(new DirectoryInfo(keyDir));
            var keyPath = Path.Combine(keyDir, "key");
            if (!File.Exists(keyPath)) return true;
            if (new FileInfo(keyPath).LinkTarget is not null ||
                (File.GetUnixFileMode(keyPath) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                throw new IOException("credential_store_permissions");
            var key = File.ReadAllBytes(keyPath);
            var keyValid = key.Length == 32;
            CryptographicOperations.ZeroMemory(key);
            return keyValid;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    // A replacement is eligible only after a rollback window. Never sweep unowned
    // files or a credential referenced again by the current document.
    public static void Retire(string id, string owner)
    {
        if (!id.StartsWith(BoundPrefix, StringComparison.Ordinal) || !IsLocal(id)) return;
        var marker = Path.Combine(Root(), id + "." + owner + ".retired");
        File.WriteAllText(marker, "");
    }

    public static int Collect(IEnumerable<string> owners, IEnumerable<string?> active)
    {
        var allowed = owners.ToHashSet(StringComparer.Ordinal);
        var keep = active.ToHashSet(StringComparer.Ordinal);
        var root = Root();
        int count = 0;
        foreach (var marker in new DirectoryInfo(root).EnumerateFiles("*.retired"))
        {
            var parts = marker.Name.Split('.');
            if (parts.Length != 3 || !IsLocal(parts[0]) || !allowed.Contains(parts[1]) || keep.Contains(parts[0]) ||
                marker.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-30)) continue;
            Discard(parts[0]);
            marker.Delete();
            count++;
        }
        return count;
    }

    private static byte[] ReadKeyFile(string configured)
    {
        if (!Path.IsPathFullyQualified(configured) || new FileInfo(configured).LinkTarget is not null ||
            (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(configured) &
                ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0))
            throw new IOException("credential_store_permissions");
        var supplied = File.ReadAllBytes(configured);
        if (supplied.Length != 32) throw new IOException("credential_store_unavailable");
        return supplied;
    }

    private static void ValidateDirectoryPermissions(DirectoryInfo dir)
    {
        if (dir.LinkTarget is not null) throw new IOException("credential_store_permissions");
        if (OperatingSystem.IsWindows())
        {
            var access = dir.GetAccessControl();
            using var current = WindowsIdentity.GetCurrent();
            if (!access.AreAccessRulesProtected) throw new IOException("credential_store_permissions");
            foreach (FileSystemAccessRule rule in access.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(current.User))
                    throw new IOException("credential_store_permissions");
            }
        }
        else
        {
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if ((File.GetUnixFileMode(dir.FullName) & ~owner) != 0) throw new IOException("credential_store_permissions");
        }
    }

    private static void ValidateStore(string path)
    {
        var dir = new DirectoryInfo(path);
        if (dir.Exists)
        {
            ValidateDirectoryPermissions(dir);
            return;
        }

        if (File.Exists(path)) throw new IOException("credential_store_unavailable");
        var ancestor = dir.Parent;
        while (ancestor is not null && !ancestor.Exists)
        {
            if (File.Exists(ancestor.FullName)) throw new IOException("credential_store_unavailable");
            ancestor = ancestor.Parent;
        }
        if (ancestor is null) throw new IOException("credential_store_unavailable");
        // Exercise read access on the nearest existing ancestor without creating any directories or key files.
        _ = ancestor.GetFileSystemInfos();
    }

    private static byte[] RecordKey(string root, bool create)
    {
        var configured = Environment.GetEnvironmentVariable("LETHEWAKE_KEY_FILE");
        if (!string.IsNullOrEmpty(configured))
        {
            return ReadKeyFile(configured);
        }

        var keyDir = Path.Combine(Path.GetDirectoryName(root)!, "keys-v2");
        if (!OperatingSystem.IsWindows())
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (create)
            {
                Directory.CreateDirectory(keyDir, mode);
            }
            else if (!Directory.Exists(keyDir))
            {
                throw new IOException("credential_store_unavailable");
            }
            if (new DirectoryInfo(keyDir).LinkTarget != null || (File.GetUnixFileMode(keyDir) & ~mode) != 0)
                throw new IOException("credential_store_permissions");
            return Key(keyDir, create);
        }

        // Windows CNG keeps the asymmetric wrapping key in the current user's profile.
        var file = Path.Combine(root, "wrapped-key");
        const string name = "LetheWake.Credentials.v2";
        if (create && !CngKey.Exists(name))
        {
            try
            {
                using var generated = CngKey.Create(CngAlgorithm.Rsa, name, new CngKeyCreationParameters
                {
                    KeyUsage = CngKeyUsages.Decryption,
                    Parameters = { new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None) }
                });
            }
            catch (CryptographicException) when (CngKey.Exists(name)) { /* Created concurrently. */ }
        }
        using var wrapping = CngKey.Open(name);
        using var rsa = new RSACng(wrapping);
        if (create && !File.Exists(file))
        {
            var tmp = file + "." + Guid.NewGuid().ToString("N");
            var material = RandomNumberGenerator.GetBytes(32);
            try
            {
                WriteNew(tmp, rsa.Encrypt(material, RSAEncryptionPadding.OaepSHA256));
                try { File.Move(tmp, file); }
                catch (IOException) when (File.Exists(file)) { /* Another process won the race. */ }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(material);
                File.Delete(tmp);
            }
        }
        return rsa.Decrypt(File.ReadAllBytes(file), RSAEncryptionPadding.OaepSHA256);
    }

    public static string Scope(DorisSinkConfig sink) => Purpose(sink.PasswordEnv, Destination(sink), sink.CredentialOwner);
    public static string Destination(DorisSinkConfig sink) => System.Text.Json.JsonSerializer.Serialize(new
    {
        sink.QueryHost, sink.QueryPort, sink.FeHttpEndpoints, sink.DirectToBe, sink.BeHttpEndpoints,
        sink.Database, sink.Username, sink.UsernameEnv
    });

    private static string RootPath()
    {
        var home = Environment.GetEnvironmentVariable("LETHEWAKE_CREDENTIAL_HOME") ??
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(home)) throw new IOException("credential_store_unavailable");
        return Path.Combine(home, "LetheWake", "credentials-v1");
    }

    private static string Root()
    {
        var path = RootPath();
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var dir = new DirectoryInfo(path);
            if (!dir.Exists)
            {
                using var identity = WindowsIdentity.GetCurrent();
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                dir.Create(acl);
            }
            ValidateDirectoryPermissions(dir);
        }
        else
        {
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(path, owner);
            if ((File.GetUnixFileMode(path) & ~owner) != 0) throw new IOException("credential_store_permissions");
            if (new DirectoryInfo(path).LinkTarget is not null) throw new IOException("credential_store_permissions");
        }
        return path;
    }

    private static void WriteNew(string file, byte[] content)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(file, options);
        stream.Write(content);
        stream.Flush(true);
    }

    private static byte[] Key(string root, bool create)
    {
        var path = Path.Combine(root, "key");
        if (create && !File.Exists(path))
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                WriteNew(tmp, RandomNumberGenerator.GetBytes(32));
                try { File.Move(tmp, path); }
                catch (IOException) when (File.Exists(path)) { /* Another host initialized this account. */ }
            }
            finally { File.Delete(tmp); }
        }
        return File.ReadAllBytes(path);
    }

    internal static byte[] AuditKey(string binding, bool create)
    {
        var key = RecordKey(Root(), create);
        try
        {
            return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("LetheWake/audit/v1/" + binding));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static string Save(string scope, string value, string? owner = null)
    {
        var root = Root();
        var id = (owner is null ? Prefix : BoundPrefix) + Guid.NewGuid().ToString("N");
        scope = Purpose(id, scope, owner);
        var plain = Encoding.UTF8.GetBytes(value);
        var key = owner is null ? Key(root, true) : RecordKey(root, true);
        try
        {
            var blob = new byte[28 + plain.Length];
            RandomNumberGenerator.Fill(blob.AsSpan(0, 12));
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(blob.AsSpan(0, 12), plain, blob.AsSpan(28), blob.AsSpan(12, 16), Encoding.UTF8.GetBytes(id + scope));
            WriteNew(Path.Combine(root, id), blob);
            return id;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static string? Read(string name, string scope)
    {
        if (!IsLocal(name)) return Environment.GetEnvironmentVariable(name);
        try
        {
            var root = RootPath();
            var dir = new DirectoryInfo(root);
            if (!dir.Exists) return null;
            ValidateDirectoryPermissions(dir);
            var blob = File.ReadAllBytes(Path.Combine(root, name));
            if (blob.Length < 28) return null;
            var plain = new byte[blob.Length - 28];
            var key = name.StartsWith(BoundPrefix, StringComparison.Ordinal) ? RecordKey(root, false) : Key(root, false);
            try
            {
                using var cipher = new AesGcm(key, 16);
                cipher.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(name + scope));
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            // Unavailable credentials must not prevent opening the configuration editor.
            return null;
        }
    }

    public static void Discard(string id)
    {
        if (!IsLocal(id)) throw new ArgumentException("invalid_credential_reference");
        File.Delete(Path.Combine(Root(), id));
    }
}
