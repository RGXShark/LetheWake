using LetheWake.Contracts;

namespace LetheWake.Core.Security;

/// <summary>
/// Resolves sensitive credentials from environment variables first so production configs never store plaintext secrets.
/// </summary>
public static class CredentialResolver
{
    public static bool Ready(LetheWakeConfig config)
    {
        try
        {
            foreach (var source in config.Sources.Values)
                if (string.IsNullOrWhiteSpace(ResolveConnectionString(source))) return false;
            if (config.DocumentV2 is null || config.Connections.Values.Any(c => c.ProviderId == "lethewake.doris"))
                _ = ResolveDorisCredentials(config.Doris);
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    public static string ResolveConnectionString(SourceConnectionConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.ConnectionStringEnv))
        {
            var envVal = LocalCredentialStore.Read(config.ConnectionStringEnv, LocalCredentialStore.SourceScope(config));
            if (string.IsNullOrWhiteSpace(envVal))
            {
                throw new InvalidOperationException(
                    $"missing_secret_env: environment variable '{config.ConnectionStringEnv}' is not set.");
            }

            return envVal;
        }

        return config.ConnectionString;
    }

    public static (string Username, string Password) ResolveDorisCredentials(DorisSinkConfig config)
    {
        var user = ResolveOptionalEnv(config.UsernameEnv, config.Username);
        var pass = ResolveOptionalEnv(config.PasswordEnv, config.Password, LocalCredentialStore.Scope(config));
        return (user, pass);
    }

    public static string? ResolveWebhookUrl(AlertConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.WebhookUrlEnv))
        {
            return Environment.GetEnvironmentVariable(config.WebhookUrlEnv);
        }

        return config.WebhookUrl;
    }

    public static string? ResolveDeadMansSwitchUrl(WatchdogConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.DeadMansSwitchUrlEnv))
        {
            return Environment.GetEnvironmentVariable(config.DeadMansSwitchUrlEnv);
        }

        return config.DeadMansSwitchUrl;
    }

    private static string ResolveOptionalEnv(string? envName, string fallback, string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(envName))
        {
            return fallback;
        }

        var value = scope is null ? Environment.GetEnvironmentVariable(envName) : LocalCredentialStore.Read(envName, scope);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"missing_secret_env: environment variable '{envName}' is not set.");
        }

        return value;
    }
}
