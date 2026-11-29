using System.Net;
using System.Net.Http.Headers;
using HarnessHub.Contracts.Localization;
using HarnessHub.Contracts.Updates;

namespace HarnessHub.Remote;

/// <summary>
/// Unauthenticated HTTP client exclusively for official Code Party GitHub Releases assets.
/// Never carries Hub credentials, cookies, or Hub proxy settings, and manually validates every
/// redirect against the pinned official GitHub host/repository allowlist.
/// </summary>
public sealed class GitHubReleaseHttpClient : IDisposable
{
    private const int MaxRedirects = 5;
    private const string UserAgentProduct = "CodeParty-Desktop";
    private const string UserAgentVersion = "1.0";

    private readonly HttpClient client;
    private readonly Func<Uri, bool> allowedUriValidator;
    private readonly string? language;
    private readonly Func<string?>? languageProvider;
    private bool disposed;

    public GitHubReleaseHttpClient(string? language = null, Func<string?>? languageProvider = null)
        : this(
            CreateHandler(),
            OfficialUpdateSource.IsAllowedDownloadUri,
            language,
            languageProvider)
    {
    }

    internal GitHubReleaseHttpClient(
        Func<Uri, bool> allowedUriValidator,
        string? language = null,
        Func<string?>? languageProvider = null)
        : this(CreateHandler(), allowedUriValidator, language, languageProvider)
    {
    }

    private GitHubReleaseHttpClient(
        HttpMessageHandler handler,
        Func<Uri, bool> allowedUriValidator,
        string? language,
        Func<string?>? languageProvider)
    {
        this.allowedUriValidator = allowedUriValidator ?? throw new ArgumentNullException(nameof(allowedUriValidator));
        this.language = language;
        this.languageProvider = languageProvider;
        client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        UseProxy = true,
        ConnectTimeout = PublicHttpTransfer.DefaultConnectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    private string? CurrentLanguage() => HarnessLanguage.Normalize(languageProvider?.Invoke() ?? language);

    public Task<(HttpStatusCode StatusCode, string? Body)> GetTextAsync(
        Uri officialUri,
        int maxBytes,
        bool noCache = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateTargetUri(officialUri);
        return PublicHttpTransfer.ReadBoundedTextAsync(
            linkedToken => SendWithValidatedRedirectsAsync(officialUri, existingBytes: null, noCache, linkedToken, cancellationToken),
            maxBytes,
            CurrentLanguage,
            usesProxy: false,
            cancellationToken);
    }

    public Task DownloadToFileAsync(
        Uri officialUri,
        string partFilePath,
        long expectedSizeBytes,
        IProgress<DesktopDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateTargetUri(officialUri);
        return PublicHttpTransfer.DownloadWithRangeResumeAsync(
            (existingBytes, headerToken) => SendWithValidatedRedirectsAsync(
                officialUri,
                existingBytes > 0 ? existingBytes : null,
                noCache: false,
                headerToken,
                cancellationToken),
            partFilePath,
            expectedSizeBytes,
            CurrentLanguage,
            usesProxy: false,
            progress,
            cancellationToken);
    }

    private void ValidateTargetUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!allowedUriValidator(uri))
        {
            var currentLang = CurrentLanguage();
            throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
                "拒绝访问非官方 GitHub Releases 地址。",
                "拒绝访问非官方 GitHub Releases 地址。",
                "Refused request to an untrusted release URL."));
        }
    }

    private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        Uri initialUri,
        long? existingBytes,
        bool noCache,
        CancellationToken linkedToken,
        CancellationToken callerToken)
    {
        var currentUri = initialUri;
        var currentLang = CurrentLanguage();

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            ValidateTargetUri(currentUri);

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue(UserAgentProduct, UserAgentVersion));
            if (currentLang is not null)
            {
                request.Headers.TryAddWithoutValidation("Accept-Language", currentLang);
            }
            if (noCache)
            {
                request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            }
            if (existingBytes is > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existingBytes.Value, null);
            }

            var response = await PublicHttpTransfer.SendMappedAsync(
                client, request, linkedToken, callerToken, currentLang, usesProxy: false);
            if (!PublicHttpTransfer.IsRedirect(response.StatusCode))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (location is null)
            {
                throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
                    "GitHub Releases 返回了缺少目标位置的重定向响应。",
                    "GitHub Releases 返回了缺少目标位置的重定向响应。",
                    "GitHub Releases returned a redirect response without a Location header."));
            }

            if (!Uri.TryCreate(currentUri, location, out var nextUri) || !allowedUriValidator(nextUri))
            {
                throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
                    "GitHub Releases 重定向到不受信任的地址，已拦截。",
                    "GitHub Releases 重定向到不受信任的地址，已拦截。",
                    "Blocked redirect to an untrusted host while contacting GitHub Releases."));
            }

            currentUri = nextUri;
        }

        throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
            "GitHub Releases 重定向次数过多。",
            "GitHub Releases 重定向次数过多。",
            "Too many redirects from GitHub Releases."));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        client.Dispose();
    }
}
