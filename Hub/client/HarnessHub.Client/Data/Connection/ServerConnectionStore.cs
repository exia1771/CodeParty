using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data.Connection;

/// <summary>
/// The HarnessHub service the desktop talks to and the token it uses. After enrollment (2026-11-08: one tenant per
/// computer) the token is this computer's tenant token and <paramref name="TenantId"/> names that tenant; before it,
/// the token is the service's initialization token, used once to enroll and never saved.
/// </summary>
public sealed record ServerEndpoint(string ServerUrl, string AccessToken, Guid? TenantId = null, string? TenantName = null)
{
    public const string DefaultServerUrl = "http://127.0.0.1:5617";

    /// <summary>
    /// How this Hub reaches the server (2026-11-08 Cloudflare Tunnel task): direct by default, or an explicit HTTP proxy
    /// chosen on 连接服务. Only a transport setting — it never changes the tenant identity, so every copy of an endpoint
    /// (enrollment result, saved file, page draft) must carry it along.
    /// </summary>
    public DesktopProxyOptions Proxy { get; init; } = new();

    /// <summary>
    /// The saved proxy setting could not be read (unknown mode, address without mode, invalid HTTP proxy address).
    /// Such an endpoint keeps its address, token and tenant but is never connected — not even directly — until the user
    /// chooses a connection method again on 连接服务. Client-local; never sent anywhere.
    /// </summary>
    public bool HasProxyProblem { get; init; }

    /// <summary>HTTP proxy chosen, but the server address is this computer: the transport goes direct (HarnessHub.Remote's rule).</summary>
    public bool BypassesProxy => Proxy.Mode == DesktopProxyMode.Http && IsLoopbackServer(ServerUrl);

    /// <summary>The loopback rule HarnessHub.Remote uses to keep local targets off the proxy; false for an unusable address.</summary>
    public static bool IsLoopbackServer(string? serverUrl) =>
        Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) && DesktopProxyOptions.IsLoopbackTarget(uri);

    /// <summary>
    /// A tenant token (<c>hht.&lt;tenant guid N&gt;.&lt;secret&gt;</c>) connects directly; anything else is treated as the
    /// service's initialization token and only used to enroll this computer.
    /// </summary>
    public static bool IsTenantToken(string? token) => TenantOf(token) is not null;

    /// <summary>
    /// The tenant a tenant token belongs to; null for any other token. Uses the contract's own rule
    /// (<see cref="HarnessHub.Contracts.Desktop.TenantProtocol"/>), so the client and HarnessHub.Remote never disagree
    /// on what counts as a tenant token.
    /// </summary>
    public static Guid? TenantOf(string? token) =>
        HarnessHub.Contracts.Desktop.TenantProtocol.TryReadTenantId(token?.Trim(), HarnessHub.Contracts.Desktop.TenantProtocol.DesktopPrefix, out var tenant)
            ? tenant
            : null;

    public bool HasTenantToken => IsTenantToken(AccessToken);

    /// <summary>
    /// Trimmed root URL without a trailing slash, following the desktop protocol's rule (HarnessHub.Remote):
    /// a bare root address without path, credentials, query or fragment; plain HTTP only for loopback,
    /// any other host must use HTTPS. Null when the text breaks that rule.
    /// </summary>
    public static string? NormalizeUrl(string? value)
    {
        var text = value?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(text) ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/" ||
            // HarnessHub.Remote's own loopback rule (localhost incl. trailing dot, 127/8, ::1 and its IPv4-mapped form),
            // so the page and the transport never disagree about which address may use plain HTTP.
            (uri.Scheme == Uri.UriSchemeHttp && !DesktopProxyOptions.IsLoopbackTarget(uri)))
        {
            return null;
        }

        return text;
    }

    public bool IsSameServer(ServerEndpoint? other) =>
        other is not null && string.Equals(ServerUrl, other.ServerUrl, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Saves the connection in the client's own directory (<c>connection.json</c>); the token only as a
/// DPAPI blob for the current Windows user. With nothing saved yet, the development launch variables
/// HARNESSHUB_SERVER_URL / HARNESSHUB_DESKTOP_TOKEN_FILE give a first default; a saved connection wins.
/// The token never appears in logs or error text.
/// </summary>
public sealed class ServerConnectionStore(string clientDirectory)
{
    public const string FileName = "connection.json";
    public const string ServerUrlVariable = "HARNESSHUB_SERVER_URL";
    public const string TokenFileVariable = "HARNESSHUB_DESKTOP_TOKEN_FILE";

    public const string ClientIdFileName = "client-id";
    public const string EnrollmentKeyFileName = "enrollment-key";
    public const int MaxTokenFileBytes = 4096;

    public enum TokenFileReadStatus
    {
        Ok,
        Missing,
        Unreadable,
        InvalidFormat
    }

    public sealed record TokenFileReadResult(TokenFileReadStatus Status, string? Token = null);

    public enum InjectedTokenSourceStatus
    {
        None,
        InvalidServerUrl,
        Available
    }

    public sealed record InjectedTokenSource(
        InjectedTokenSourceStatus Status,
        string? BoundServerUrl = null,
        string? TokenFilePath = null,
        bool HasExplicitServerUrl = false);

    private string? enrollmentKey;

    /// <summary>
    /// This computer's secret proof for enrollment (32 random bytes, base64url), created once and kept only as a DPAPI
    /// blob in <c>enrollment-key</c>. The client id is public, so re-enrolling the same id only returns the existing
    /// tenant when this key matches (the service keeps just its hash). Never shown, logged or sent anywhere else.
    /// </summary>
    public string EnrollmentKey => enrollmentKey ??= LoadOrCreateEnrollmentKey();

    private string LoadOrCreateEnrollmentKey()
    {
        var path = Path.Combine(Path.GetDirectoryName(FilePath)!, EnrollmentKeyFileName);
        try
        {
            if (File.Exists(path))
            {
                // A blob of another Windows user (or a damaged one) cannot prove this computer; never silently replace it,
                // since a new key could no longer recover the tenant enrolled with the old one.
                return TokenProtector.Unprotect(File.ReadAllText(path).Trim())
                    ?? throw new InvalidOperationException(Loc.T("Conn.0078"));
            }

            var created = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, TokenProtector.Protect(created), new UTF8Encoding(false));
            try
            {
                File.Move(temporary, path, overwrite: false);
                return created;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another process created it first; use theirs.
                File.Delete(temporary);
                return TokenProtector.Unprotect(File.ReadAllText(path).Trim())
                    ?? throw new InvalidOperationException(Loc.T("Conn.0079"));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Loc.T("Conn.0080"), exception);
        }
    }

    public const string DirectMode = "direct";
    public const string HttpMode = "http";

    /// <summary>
    /// <c>proxy_mode</c> / <c>proxy_address</c> are read as raw JSON so a wrong type (number, object…) becomes a visible
    /// proxy problem instead of a parse failure that would fall back to launch defaults and connect directly. Plain
    /// (non-nullable) JsonElement keeps "field missing" (ValueKind Undefined) apart from an explicit JSON null.
    /// </summary>
    private sealed record Saved(
        [property: JsonPropertyName("server_url")] string? ServerUrl,
        [property: JsonPropertyName("protected_token")] string? ProtectedToken,
        [property: JsonPropertyName("tenant_id")] Guid? TenantId = null,
        [property: JsonPropertyName("tenant_name")] string? TenantName = null,
        [property: JsonPropertyName("proxy_mode")] JsonElement ProxyMode = default,
        [property: JsonPropertyName("proxy_address")] JsonElement ProxyAddress = default);

    public string FilePath { get; } = Path.Combine(clientDirectory, FileName);

    private readonly string clientIdPath = Path.Combine(clientDirectory, ClientIdFileName);
    private Guid? clientId;

    /// <summary>
    /// This computer's persistent random identity (<c>client-id</c> beside the connection), sent with every request as
    /// X-HarnessHub-Client-Id and used to enroll its tenant. Created once; a separate HARNESSHUB_CLIENT_DIR gets its own.
    /// Not a secret, so it is stored in clear text.
    /// </summary>
    public Guid ClientId => clientId ??= LoadOrCreateClientId();

    private Guid LoadOrCreateClientId()
    {
        try
        {
            if (File.Exists(clientIdPath) && Guid.TryParse(File.ReadAllText(clientIdPath).Trim(), out var existing) && existing != Guid.Empty)
            {
                return existing;
            }

            var created = Guid.NewGuid();
            Directory.CreateDirectory(Path.GetDirectoryName(clientIdPath)!);
            var temporary = clientIdPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, created.ToString("D"), new UTF8Encoding(false));
            try
            {
                // Never replace an identity another process wrote meanwhile.
                File.Move(temporary, clientIdPath, overwrite: false);
                return created;
            }
            catch (IOException) when (File.Exists(clientIdPath))
            {
                File.Delete(temporary);
                return Guid.Parse(File.ReadAllText(clientIdPath).Trim());
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
        {
            // Without a writable client directory the identity cannot persist, so an enrollment would not survive a restart.
            throw new InvalidOperationException(Loc.T("Conn.0081"), exception);
        }
    }

    /// <summary>What to connect to at start; null when neither a saved connection nor launch defaults exist.</summary>
    public ServerEndpoint? Load()
    {
        if (ReadSaved() is { } saved)
        {
            return saved;
        }

        var rawUrl = Environment.GetEnvironmentVariable(ServerUrlVariable);
        var hasExplicitUrl = !string.IsNullOrWhiteSpace(rawUrl);
        var url = ServerEndpoint.NormalizeUrl(rawUrl);
        if (hasExplicitUrl && url is null)
        {
            return null;
        }

        var token = ReadTokenFile(Environment.GetEnvironmentVariable(TokenFileVariable));
        if (url is null && token is null)
        {
            return null;
        }

        return new ServerEndpoint(url ?? ServerEndpoint.DefaultServerUrl, token ?? string.Empty);
    }

    /// <summary>
    /// Inspects launch environment variables (<c>HARNESSHUB_DESKTOP_TOKEN_FILE</c> and optional <c>HARNESSHUB_SERVER_URL</c>)
    /// without probing any server data directory. An explicit URL binds auto-fill to that normalized address; when only the
    /// token file is configured, auto-fill is restricted to <see cref="ServerEndpoint.DefaultServerUrl"/>.
    /// </summary>
    public static InjectedTokenSource InspectInjectedTokenSource()
    {
        var tokenFile = Environment.GetEnvironmentVariable(TokenFileVariable)?.Trim();
        if (string.IsNullOrEmpty(tokenFile))
        {
            return new InjectedTokenSource(InjectedTokenSourceStatus.None);
        }

        var rawUrl = Environment.GetEnvironmentVariable(ServerUrlVariable);
        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            var normalized = ServerEndpoint.NormalizeUrl(rawUrl);
            if (normalized is null)
            {
                return new InjectedTokenSource(InjectedTokenSourceStatus.InvalidServerUrl, TokenFilePath: tokenFile, HasExplicitServerUrl: true);
            }

            var uri = new Uri(normalized, UriKind.Absolute);
            var canonical = $"{uri.Scheme}://{uri.Authority}";
            return new InjectedTokenSource(InjectedTokenSourceStatus.Available, canonical, tokenFile, HasExplicitServerUrl: true);
        }

        return new InjectedTokenSource(InjectedTokenSourceStatus.Available, ServerEndpoint.DefaultServerUrl, tokenFile, HasExplicitServerUrl: false);
    }

    /// <summary>
    /// Safely reads a bounded, single-line authorization token file (e.g. <c>desktop-access-token</c>).
    /// Never logs or echoes token contents in errors.
    /// </summary>
    public static TokenFileReadResult ReadAuthorizedTokenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new TokenFileReadResult(TokenFileReadStatus.Missing);
        }

        try
        {
            var trimmedPath = path.Trim();
            if (!File.Exists(trimmedPath))
            {
                return new TokenFileReadResult(TokenFileReadStatus.Missing);
            }

            var info = new FileInfo(trimmedPath);
            if (info.Length == 0 || info.Length > MaxTokenFileBytes)
            {
                return new TokenFileReadResult(TokenFileReadStatus.InvalidFormat);
            }

            var raw = File.ReadAllText(trimmedPath, Encoding.UTF8);
            var token = raw.Trim().TrimStart('\uFEFF');
            if (!IsValidTokenText(token))
            {
                return new TokenFileReadResult(TokenFileReadStatus.InvalidFormat);
            }

            return new TokenFileReadResult(TokenFileReadStatus.Ok, token);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new TokenFileReadResult(TokenFileReadStatus.Unreadable);
        }
    }

    private static bool IsValidTokenText(string token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        foreach (var ch in token)
        {
            if (ch < 0x21 || ch > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    public async Task SaveAsync(ServerEndpoint endpoint)
    {
        // Only a usable proxy setting is written: direct saves no address, HTTP saves the normalized address.
        string mode;
        string? address = null;
        if (endpoint.HasProxyProblem)
        {
            throw new InvalidOperationException(ProxyProblemText);
        }

        switch (endpoint.Proxy.Mode)
        {
            case DesktopProxyMode.Direct:
                mode = DirectMode;
                break;
            case DesktopProxyMode.Http when DesktopProxyOptions.TryNormalizeAddress(endpoint.Proxy.Address, out var normalized):
                mode = HttpMode;
                address = normalized;
                break;
            default:
                throw new InvalidOperationException(ProxyProblemText);
        }

        var saved = new Saved(
            endpoint.ServerUrl,
            string.IsNullOrEmpty(endpoint.AccessToken) ? null : TokenProtector.Protect(endpoint.AccessToken),
            endpoint.TenantId,
            endpoint.TenantName,
            JsonSerializer.SerializeToElement(mode),
            JsonSerializer.SerializeToElement(address));
        var json = JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true });
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            File.Move(temporary, FilePath, overwrite: true);
        });
    }

    private ServerEndpoint? ReadSaved()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath));
            if (ServerEndpoint.NormalizeUrl(saved?.ServerUrl) is not { } url)
            {
                return null;
            }

            // A blob from another Windows user (or a damaged one) reads as "no token"; the page asks for it again.
            var token = saved!.ProtectedToken is { Length: > 0 } blob ? TokenProtector.Unprotect(blob) : null;
            var (proxy, problem) = ReadProxy(saved.ProxyMode, saved.ProxyAddress);
            return new ServerEndpoint(url, token ?? string.Empty, saved.TenantId ?? ServerEndpoint.TenantOf(token), saved.TenantName)
            {
                Proxy = proxy,
                HasProxyProblem = problem
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Shown when the saved proxy setting cannot be used; the connection is held, never made directly instead.</summary>
    public static string ProxyProblemText => Loc.T("Conn.0082");

    /// <summary>
    /// Only a file with neither proxy field present (written before the proxy option) reads as direct. Once either field
    /// is present — even as an explicit null — the mode must be "direct" or "http": a null / unknown / non-string mode,
    /// an address without a mode or an invalid HTTP proxy address is a problem, so the endpoint is kept but not
    /// connected. An invalid HTTP address is kept as typed so the page can show it for correction.
    /// </summary>
    private static (DesktopProxyOptions Proxy, bool Problem) ReadProxy(JsonElement mode, JsonElement address)
    {
        if (mode.ValueKind == JsonValueKind.Undefined && address.ValueKind == JsonValueKind.Undefined)
        {
            return (new DesktopProxyOptions(), false);
        }

        if (mode.ValueKind != JsonValueKind.String)
        {
            return (new DesktopProxyOptions(), true);
        }

        var addressText = address.ValueKind == JsonValueKind.String ? address.GetString() : null;
        switch (mode.GetString())
        {
            case DirectMode:
                // A left-over address under direct is ignored (the task's rule), never used.
                return (new DesktopProxyOptions(), false);
            case HttpMode when DesktopProxyOptions.TryNormalizeAddress(addressText, out var normalized):
                return (new DesktopProxyOptions { Mode = DesktopProxyMode.Http, Address = normalized }, false);
            case HttpMode:
                return (new DesktopProxyOptions { Mode = DesktopProxyMode.Http, Address = addressText }, true);
            default:
                return (new DesktopProxyOptions(), true);
        }
    }

    private static string? ReadTokenFile(string? path) =>
        ReadAuthorizedTokenFile(path) is { Status: TokenFileReadStatus.Ok, Token: { } token } ? token : null;
}
