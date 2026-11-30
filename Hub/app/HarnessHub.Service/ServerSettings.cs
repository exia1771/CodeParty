using HarnessHub.Application;

namespace HarnessHub.Service;

internal sealed record ServerSettings(
    string ServerUrl,
    string DataDirectory,
    string TokenFile,
    IReadOnlyList<string> AllowedHosts,
    bool HasExplicitDataDirectory,
    string? DecisionSecretKeyFile,
    string? KeyVaultSecretKeyFile)
{
    public static ServerSettings Parse(string[] args)
    {
        var directory = Argument(args, "--data-dir")
            ?? Environment.GetEnvironmentVariable("HARNESSHUB_DATA_DIR");
        var explicitDirectory = !string.IsNullOrWhiteSpace(directory);
        directory = new HarnessHubServerOptions { AppDataDirectory = directory }.ResolveDataDirectory();
        var url = Argument(args, "--urls")
            ?? Environment.GetEnvironmentVariable("HARNESSHUB_SERVER_URL")
            ?? "http://127.0.0.1:5617";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("Configure one absolute HTTP(S) listener URL.");
        }
        if (uri.Scheme == "http" && !uri.IsLoopback)
            throw new ArgumentException("Non-loopback listeners require HTTPS and a configured server certificate.");

        var tokenFile = Argument(args, "--desktop-token-file")
            ?? Environment.GetEnvironmentVariable("HARNESSHUB_DESKTOP_TOKEN_FILE")
            ?? Path.Combine(directory, "desktop-access-token");
        var decisionSecretKeyFile = Argument(args, "--decision-secret-key-file")
            ?? Environment.GetEnvironmentVariable("HARNESSHUB_DECISION_SECRET_KEY_FILE");
        // Keep the raw configured value. Path normalization and the containment check
        // are deliberately deferred to ResolveDecisionSecretKeyPath so an invalid
        // Decision-only setting cannot stop the gateway or tenant worker from starting.
        decisionSecretKeyFile = string.IsNullOrWhiteSpace(decisionSecretKeyFile)
            ? null
            : decisionSecretKeyFile.Trim();
        var keyVaultSecretKeyFile = Argument(args, "--key-vault-secret-key-file")
            ?? Environment.GetEnvironmentVariable("HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE");
        keyVaultSecretKeyFile = string.IsNullOrWhiteSpace(keyVaultSecretKeyFile)
            ? null
            : keyVaultSecretKeyFile.Trim();
        var allowedHosts = (Argument(args, "--allowed-hosts")
                ?? Environment.GetEnvironmentVariable("HARNESSHUB_ALLOWED_HOSTS")
                ?? $"127.0.0.1;localhost;[::1];{uri.Host}")
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new ServerSettings(url.TrimEnd('/'), directory, Path.GetFullPath(tokenFile), allowedHosts,
            explicitDirectory, decisionSecretKeyFile, keyVaultSecretKeyFile);
    }

    public static string? Argument(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        if (index < 0) return null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"A value is required for {key}.");
        return args[index + 1];
    }
}
