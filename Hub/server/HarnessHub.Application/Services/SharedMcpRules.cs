using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class SharedMcpRules
{
    private const string Prefix = "shared-mcp-";
    private static readonly Regex SharedId = new("\\Ashared-mcp-([0-9a-f]{32})-v([1-9][0-9]*)\\z", RegexOptions.CultureInvariant);
    private static readonly Regex EnvironmentName = new("\\A[A-Za-z_][A-Za-z0-9_]{0,127}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex HeaderName = new("\\A[!#$%&'*+.^_`|~0-9A-Za-z-]{1,128}\\z", RegexOptions.CultureInvariant);
    // Matches Receiver common/extensions.mjs. An invalid shared definition must not
    // make every receiver in the team reject the shared library during sync.
    private static readonly HashSet<string> ReservedReferences = new(StringComparer.OrdinalIgnoreCase)
    {
        "HARNESSHUB_TOKEN", "HARNESSHUB_RECEIVER_CREDENTIAL", "HARNESSHUB_CODEX_TOKEN",
        "CODEX_HOME", "DSH_HOME", "WSLENV", "PATH", "HOME", "USERPROFILE", "NODE_OPTIONS",
        "NODE_PATH", "SHELL", "COMSPEC", "SYSTEMROOT"
    };

    internal static McpConfiguration Validate(McpConfiguration? configuration)
    {
        if (configuration is null || configuration.Transport is not ("http" or "stdio"))
            throw Fail.Validation("MCP transport must be http or stdio.", "mcp.transport");
        if (configuration.Args is null || configuration.Args.Count > 64)
            throw Fail.Validation("MCP args must contain at most 64 strings.", "mcp.args");
        foreach (var argument in configuration.Args) ReceiverModelSettingsRules.Text(argument, "mcp.args", 4096, true);
        var env = References(configuration.Env, "mcp.env", 64, false);
        var headers = References(configuration.HeadersEnv, "mcp.headers_env", 32, true);
        if (configuration.BearerTokenEnv is not null && (!EnvironmentName.IsMatch(configuration.BearerTokenEnv) || ReservedReferences.Contains(configuration.BearerTokenEnv)))
            throw Fail.Validation("MCP credentials must reference a receiver environment variable name.", "mcp.bearer_token_env");
        if (configuration.Transport == "http")
        {
            if (configuration.Command is not null || configuration.Args.Count != 0 || env.Count != 0)
                throw Fail.Validation("HTTP MCP definitions cannot contain a program, arguments or child environment.", "mcp");
            ReceiverModelSettingsRules.Text(configuration.Url, "mcp.url", 4096, false);
            if (!Uri.TryCreate(configuration.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                configuration.Url!.Contains('?') || configuration.Url.Contains('#'))
                throw Fail.Validation("HTTP MCP needs an absolute HTTP URL without credentials, query or fragment.", "mcp.url");
            if (configuration.BearerTokenEnv is not null && headers.Keys.Any(key => string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase)))
                throw Fail.Validation("Choose either a bearer token reference or an Authorization header reference.", "mcp.headers_env");
            return configuration with { Url = uri.AbsoluteUri.TrimEnd('/'), Args = [], HeadersEnv = headers, Env = env };
        }
        if (configuration.Url is not null || configuration.BearerTokenEnv is not null || headers.Count != 0)
            throw Fail.Validation("Stdio MCP definitions cannot contain a URL or HTTP authentication fields.", "mcp");
        if (configuration.Command is { } command)
        {
            ReceiverModelSettingsRules.Text(command, "mcp.command", 4096, false);
            var absolute = command.StartsWith('/') || command.StartsWith("\\\\", StringComparison.Ordinal) ||
                (command.Length >= 3 && char.IsAsciiLetter(command[0]) && command[1] == ':' && command[2] is '\\' or '/');
            if (!absolute) throw Fail.Validation("Use an absolute MCP program path or leave it unset for a receiver binding.", "mcp.command");
        }
        return configuration with { Args = configuration.Args.ToArray(), HeadersEnv = headers, Env = env };
    }

    private static IReadOnlyDictionary<string, string> References(IReadOnlyDictionary<string, string>? references, string field, int maximum, bool headers)
    {
        if (references is null || references.Count > maximum) throw Fail.Validation("Too many MCP environment references.", field);
        var names = new HashSet<string>(headers ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var normalized = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, source) in references)
        {
            if (name is null || source is null || !(headers ? HeaderName : EnvironmentName).IsMatch(name) ||
                !EnvironmentName.IsMatch(source) || ReservedReferences.Contains(source) || (!headers && ReservedReferences.Contains(name)) || !names.Add(name))
                throw Fail.Validation("MCP environment fields accept valid names and receiver variable references only.", field);
            normalized.Add(name, source);
        }
        return normalized;
    }

    internal static string ExtensionId(SharedMcp row) => $"{Prefix}{row.Id:N}-v{row.Version.ToString(CultureInfo.InvariantCulture)}";

    internal static string DefinitionVersion(McpConfiguration configuration) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ReceiverModelSettingsRules.Json(configuration))));

    internal static SharedMcpView View(SharedMcp row, bool includeUnifiedMetadata = true)
    {
        var mcp = ReceiverModelSettingsRules.Read<McpConfiguration>(row.ConfigurationJson)!;
        return new SharedMcpView
        {
            McpId = row.Id,
            TeamId = row.TeamId,
            Version = row.Version,
            ExtensionId = ExtensionId(row),
            DisplayName = row.DisplayName,
            Description = row.Description,
            Enabled = includeUnifiedMetadata ? row.Enabled : null,
            DefinitionVersion = includeUnifiedMetadata ? DefinitionVersion(mcp) : null,
            Mcp = mcp
        };
    }

    internal static IReadOnlyList<SharedMcpView> Catalog(IDataSession session, Guid teamId, bool enabledOnly = false, bool includeUnifiedMetadata = true) =>
        session.QueryNoTracking<SharedMcp>()
            .Where(row => row.TeamId == teamId && row.DeletedAt == null && (!enabledOnly || row.Enabled))
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
            .ToList()
            .Select(row => View(row, includeUnifiedMetadata))
            .ToArray();

    internal static Guid ConnectorTeam(IDataSession session, Guid connectorId)
    {
        var connector = session.Query<Connector>().Single(item => item.Id == connectorId);
        return session.Query<Agent>().Where(item => item.Id == connector.AgentId).Select(item => item.TeamId).Single();
    }

    private static bool Parse(string id, out Guid mcpId, out int version)
    {
        mcpId = Guid.Empty; version = 0;
        var match = SharedId.Match(id);
        return match.Success && Guid.TryParseExact(match.Groups[1].Value, "N", out mcpId) &&
            int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out version) && version > 0;
    }

    /// <summary>Allow this team's obsolete versions during sync so the receiver can fetch their replacements.</summary>
    internal static void ValidateAdvertised(IDataSession session, Guid connectorId, ReceiverExtensionCatalog catalog)
    {
        var shared = catalog.Entries.Where(entry => entry.ExtensionId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (shared.Length == 0) return;
        var parsed = shared.Select(entry => (Entry: entry, Valid: Parse(entry.ExtensionId, out var id, out var version), Id: id, Version: version)).ToArray();
        if (parsed.Any(entry => !entry.Valid || entry.Entry.Kind != "mcp"))
            throw Fail.Validation("A shared MCP entry requires a canonical versioned MCP identity.", "catalog.entries");
        var teamId = ConnectorTeam(session, connectorId);
        var ids = parsed.Select(entry => entry.Id).Distinct().ToArray();
        var rows = session.QueryNoTracking<SharedMcp>().Where(row => row.TeamId == teamId && ids.Contains(row.Id)).ToDictionary(row => row.Id);
        foreach (var entry in parsed)
            if (!rows.TryGetValue(entry.Id, out var row) || entry.Version > row.Version)
                throw Fail.Validation("A shared MCP entry must belong to this receiver's team and a known definition version.", "catalog.entries");
    }

    internal static bool IsCurrentSelection(IDataSession session, Guid connectorId, IReadOnlyList<string> ids, ReceiverExtensionCatalog catalog)
    {
        var shared = ids.Where(id => id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (shared.Length == 0) return true;
        var parsed = shared.Select(value => (Value: value, Valid: Parse(value, out var id, out var version), Id: id, Version: version)).ToArray();
        if (parsed.Any(entry => !entry.Valid)) return false;
        var teamId = ConnectorTeam(session, connectorId);
        var requestedIds = parsed.Select(entry => entry.Id).Distinct().ToArray();
        var rows = session.QueryNoTracking<SharedMcp>().Where(row => row.TeamId == teamId && row.DeletedAt == null && row.Enabled && requestedIds.Contains(row.Id)).ToDictionary(row => row.Id);
        return parsed.All(entry => rows.TryGetValue(entry.Id, out var row) && row.Version == entry.Version &&
            catalog.Entries.Any(option => option.ExtensionId == entry.Value && option.Kind == "mcp"));
    }
}
