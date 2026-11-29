using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using HarnessHub.Contracts.Localization;

namespace HarnessHub.Remote;

/// <summary>Byte progress reported by <see cref="DesktopPublicHttpClient.DownloadToFileAsync"/>.</summary>
public readonly record struct DesktopDownloadProgress(long BytesReceived, long TotalBytes);

/// <summary>Non-success HTTP status from a public desktop resource (such as update manifests or packages).</summary>
public sealed class DesktopPublicHttpException(HttpStatusCode statusCode, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

/// <summary>
/// Unauthenticated HTTP client for public server resources (such as <c>/updates/latest.json</c> and
/// <c>/updates/packages/...</c>). Reuses the desktop protocol's exact loopback, HTTPS, explicit HTTP
/// proxy, strict TLS and no-redirect guarantees, without sending tenant or desktop credentials.
/// </summary>
public sealed class DesktopPublicHttpClient : IDisposable
{
    private readonly Uri serverRoot;
    private readonly HttpClient client;
    private readonly bool usesProxy;
    private readonly string? language;
    private readonly Func<string?>? languageProvider;
    private bool disposed;

    public DesktopPublicHttpClient(string serverUrl, DesktopProxyOptions? proxy = null)
        : this(serverUrl, proxy, language: null, languageProvider: null)
    {
    }

    public DesktopPublicHttpClient(string serverUrl, DesktopProxyOptions? proxy, string? language, Func<string?>? languageProvider = null)
        : this(serverUrl, proxy ?? new DesktopProxyOptions(), PublicHttpTransfer.DefaultConnectTimeout, trustedRoot: null, language, languageProvider)
    {
    }

    internal DesktopPublicHttpClient(string serverUrl, DesktopProxyOptions proxy, TimeSpan connectTimeout,
        X509Certificate2? trustedRoot = null, string? language = null, Func<string?>? languageProvider = null)
    {
        this.language = language;
        this.languageProvider = languageProvider;
        var currentLang = CurrentLanguage();
        if (!TryValidateServerRoot(serverUrl, out serverRoot))
            throw new ArgumentException(
                HarnessLanguage.Pick(currentLang,
                    "请使用 HTTP 回环地址，或不包含路径、凭据、查询参数及片段的 HTTPS 服务器地址。",
                    "Use an HTTP loopback address or an HTTPS server address without a path, credentials, query or fragment."),
                nameof(serverUrl));

        ArgumentNullException.ThrowIfNull(proxy);
        if (proxy.Mode == DesktopProxyMode.Http && !DesktopProxyOptions.TryNormalizeAddress(proxy.Address, out _))
            throw new ArgumentException(HarnessLanguage.Pick(currentLang, "HTTP 代理配置无效。", "The HTTP proxy configuration is invalid."), nameof(proxy));
        var normalizedProxy = proxy.Normalize();
        usesProxy = normalizedProxy.Mode == DesktopProxyMode.Http && !DesktopProxyOptions.IsLoopbackTarget(serverRoot);

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = usesProxy,
            Proxy = usesProxy ? new WebProxy(normalizedProxy.Address!) { UseDefaultCredentials = false } : null,
            ConnectTimeout = connectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        if (trustedRoot is not null)
        {
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            policy.CustomTrustStore.Add(trustedRoot);
            handler.SslOptions.CertificateChainPolicy = policy;
        }

        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private string? CurrentLanguage() => HarnessLanguage.Normalize(languageProvider?.Invoke() ?? language);

    public static bool TryValidateServerRoot(string? serverUrl, out Uri root)
    {
        if (!Uri.TryCreate(serverUrl?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/" ||
            (uri.Scheme != "https" && !DesktopProxyOptions.IsLoopbackTarget(uri)))
        {
            root = null!;
            return false;
        }

        root = uri;
        return true;
    }

    public async Task<(HttpStatusCode StatusCode, string? Body)> GetTextAsync(
        string relativePath,
        int maxBytes,
        bool noCache = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var currentLang = CurrentLanguage();
        var target = ResolveSameOriginUri(relativePath);
        return await PublicHttpTransfer.ReadBoundedTextAsync(
            async linkedToken =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                if (currentLang is not null) request.Headers.TryAddWithoutValidation("Accept-Language", currentLang);
                if (noCache)
                {
                    request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                }

                var response = await PublicHttpTransfer.SendMappedAsync(
                    client, request, linkedToken, cancellationToken, currentLang, usesProxy);
                if (PublicHttpTransfer.IsRedirect(response.StatusCode))
                {
                    response.Dispose();
                    throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
                        "服务端返回了未授权的重定向响应。", "服务端返回了未授权的重定向响应。", "The server returned an unauthorized redirect response."));
                }

                return response;
            },
            maxBytes,
            CurrentLanguage,
            usesProxy,
            cancellationToken);
    }

    public async Task DownloadToFileAsync(
        string relativePath,
        string partFilePath,
        long expectedSizeBytes,
        IProgress<DesktopDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var target = ResolveSameOriginUri(relativePath);
        await PublicHttpTransfer.DownloadWithRangeResumeAsync(
            async (existingBytes, headerToken) =>
            {
                var currentLang = CurrentLanguage();
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                if (currentLang is not null) request.Headers.TryAddWithoutValidation("Accept-Language", currentLang);
                if (existingBytes > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(existingBytes, null);
                }

                var response = await PublicHttpTransfer.SendMappedAsync(
                    client, request, headerToken, cancellationToken, currentLang, usesProxy);
                if (PublicHttpTransfer.IsRedirect(response.StatusCode))
                {
                    response.Dispose();
                    throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
                        "服务端返回了未授权的重定向响应。", "服务端返回了未授权的重定向响应。", "The server returned an unauthorized redirect response."));
                }

                return response;
            },
            partFilePath,
            expectedSizeBytes,
            CurrentLanguage,
            usesProxy,
            progress,
            cancellationToken);
    }

    private Uri ResolveSameOriginUri(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            !relativePath.StartsWith('/') ||
            relativePath.StartsWith("//", StringComparison.Ordinal) ||
            relativePath.Contains('\\') ||
            !Uri.TryCreate(serverRoot, relativePath, out var resolved) ||
            !string.Equals(resolved.GetLeftPart(UriPartial.Authority), serverRoot.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                HarnessLanguage.Pick(CurrentLanguage(), "只允许同源相对路径。", "Only same-origin relative paths are permitted."),
                nameof(relativePath));
        }

        return resolved;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        client.Dispose();
    }
}
