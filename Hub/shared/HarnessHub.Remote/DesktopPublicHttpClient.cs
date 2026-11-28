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
    private const int ReadBufferBytes = 64 * 1024;
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestHeaderTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(30);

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
        : this(serverUrl, proxy ?? new DesktopProxyOptions(), DefaultConnectTimeout, trustedRoot: null, language, languageProvider)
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
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        if (currentLang is not null) request.Headers.TryAddWithoutValidation("Accept-Language", currentLang);
        if (noCache)
        {
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(RequestHeaderTimeout);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token, cancellationToken);

        if (IsRedirect(response.StatusCode))
            throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
                "服务端返回了未授权的重定向响应。", "服务端返回了未授权的重定向响应。", "The server returned an unauthorized redirect response."));

        if (response.StatusCode == HttpStatusCode.NotFound)
            return (HttpStatusCode.NotFound, null);

        if (!response.IsSuccessStatusCode)
            throw new DesktopPublicHttpException(response.StatusCode, HarnessLanguage.PickOrBaseline(currentLang,
                $"请求失败（HTTP {(int)response.StatusCode}）。",
                $"请求失败（HTTP {(int)response.StatusCode}）。",
                $"Request failed (HTTP {(int)response.StatusCode})."));

        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
            throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                $"响应体积超过限制（{maxBytes} 字节）。",
                $"响应体积超过限制（{maxBytes} 字节）。",
                $"Response size exceeds the limit ({maxBytes} bytes)."));

        await using var stream = await ReadStreamAsync(response, linked.Token, cancellationToken);
        using var bounded = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await ReadWithIdleTimeoutAsync(stream, buffer, linked.Token, cancellationToken);
            if (read == 0) break;
            if (bounded.Length + read > maxBytes)
                throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                    $"响应体积超过限制（{maxBytes} 字节）。",
                    $"响应体积超过限制（{maxBytes} 字节）。",
                    $"Response size exceeds the limit ({maxBytes} bytes)."));
            bounded.Write(buffer, 0, read);
        }

        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(bounded.GetBuffer(), 0, (int)bounded.Length));
    }

    public async Task DownloadToFileAsync(
        string relativePath,
        string partFilePath,
        long expectedSizeBytes,
        IProgress<DesktopDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedSizeBytes);
        var target = ResolveSameOriginUri(relativePath);
        var directory = Path.GetDirectoryName(partFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var retriedAfterRangeReset = false;
        while (true)
        {
            long existingBytes = 0;
            if (File.Exists(partFilePath))
            {
                existingBytes = new FileInfo(partFilePath).Length;
                if (existingBytes == expectedSizeBytes)
                {
                    progress?.Report(new DesktopDownloadProgress(expectedSizeBytes, expectedSizeBytes));
                    return;
                }

                if (existingBytes > expectedSizeBytes)
                {
                    File.Delete(partFilePath);
                    existingBytes = 0;
                }
            }

            var currentLang = CurrentLanguage();
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (currentLang is not null) request.Headers.TryAddWithoutValidation("Accept-Language", currentLang);
            if (existingBytes > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existingBytes, null);
            }

            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerTimeout.CancelAfter(RequestHeaderTimeout);
            using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token, cancellationToken);

            if (IsRedirect(response.StatusCode))
                throw new InvalidOperationException(HarnessLanguage.PickOrBaseline(currentLang,
                    "服务端返回了未授权的重定向响应。", "服务端返回了未授权的重定向响应。", "The server returned an unauthorized redirect response."));

            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0 && !retriedAfterRangeReset)
            {
                File.Delete(partFilePath);
                retriedAfterRangeReset = true;
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new DesktopPublicHttpException(response.StatusCode, HarnessLanguage.PickOrBaseline(currentLang,
                    $"下载失败（HTTP {(int)response.StatusCode}）。",
                    $"下载失败（HTTP {(int)response.StatusCode}）。",
                    $"Download failed (HTTP {(int)response.StatusCode})."));

            var append = false;
            long written = 0;
            if (response.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0)
            {
                var range = response.Content.Headers.ContentRange;
                if (range is not { From: { } from } || from != existingBytes ||
                    (range.Length is { } totalLength && totalLength != expectedSizeBytes))
                {
                    if (!retriedAfterRangeReset)
                    {
                        File.Delete(partFilePath);
                        retriedAfterRangeReset = true;
                        continue;
                    }

                    throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                        "服务端返回的分段范围与本地断点不一致。",
                        "服务端返回的分段范围与本地断点不一致。",
                        "The byte range returned by the server does not match the local resume offset."));
                }

                append = true;
                written = existingBytes;
            }
            else if (response.Content.Headers.ContentLength is { } contentLength && contentLength != expectedSizeBytes)
            {
                throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                    "更新包大小与清单声明不一致。",
                    "更新包大小与清单声明不一致。",
                    "The package size does not match the size declared in the manifest."));
            }

            progress?.Report(new DesktopDownloadProgress(written, expectedSizeBytes));
            await using var remoteStream = await ReadStreamAsync(response, headerTimeout.Token, cancellationToken);
            await using var fileStream = new FileStream(
                partFilePath,
                append ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                ReadBufferBytes,
                useAsync: true);

            var buffer = new byte[ReadBufferBytes];
            while (true)
            {
                using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idleTimeout.CancelAfter(StreamIdleTimeout);
                var read = await ReadWithIdleTimeoutAsync(remoteStream, buffer, idleTimeout.Token, cancellationToken);
                if (read == 0) break;

                if (written + read > expectedSizeBytes)
                {
                    await fileStream.DisposeAsync();
                    try { File.Delete(partFilePath); } catch (IOException) { }
                    throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                        "更新包实际字节数超过清单声明的大小。",
                        "更新包实际字节数超过清单声明的大小。",
                        "The downloaded package exceeds the size declared in the manifest."));
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                written += read;
                progress?.Report(new DesktopDownloadProgress(written, expectedSizeBytes));
            }

            await fileStream.FlushAsync(cancellationToken);
            return;
        }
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

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        HttpCompletionOption completionOption,
        CancellationToken linkedToken,
        CancellationToken callerToken)
    {
        try
        {
            var response = await client.SendAsync(request, completionOption, linkedToken);
            if (usesProxy && response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            {
                response.Dispose();
                throw new DesktopTransportException(DesktopTransportError.ProxyAuthenticationRequired, true, false, response.StatusCode, CurrentLanguage());
            }

            return response;
        }
        catch (DesktopTransportException)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw TransportFailure(exception);
        }
        catch (IOException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw Unreachable();
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw TimedOut();
        }
    }

    private async Task<Stream> ReadStreamAsync(HttpResponseMessage response, CancellationToken linkedToken, CancellationToken callerToken)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(linkedToken);
        }
        catch (HttpRequestException exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw TransportFailure(exception);
        }
        catch (IOException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw Unreachable();
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw TimedOut();
        }
    }

    private async Task<int> ReadWithIdleTimeoutAsync(Stream stream, byte[] buffer, CancellationToken linkedToken, CancellationToken callerToken)
    {
        try
        {
            return await stream.ReadAsync(buffer.AsMemory(), linkedToken);
        }
        catch (HttpRequestException exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw TransportFailure(exception);
        }
        catch (IOException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw Unreachable();
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw TimedOut();
        }
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        (int)status is >= 300 and < 400;

    private DesktopTransportException Unreachable() => new(DesktopTransportError.ServiceUnavailable, usesProxy, true, null, CurrentLanguage());
    private DesktopTransportException TimedOut() => new(DesktopTransportError.Timeout, usesProxy, true, null, CurrentLanguage());

    private DesktopTransportException TransportFailure(HttpRequestException exception)
    {
        var currentLang = CurrentLanguage();
        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError)
            return new(DesktopTransportError.TlsFailure, usesProxy, false, null, currentLang);
        if (usesProxy && exception.HttpRequestError == HttpRequestError.ProxyTunnelError)
        {
            var status = exception.StatusCode;
            if (status == HttpStatusCode.ProxyAuthenticationRequired)
                return new(DesktopTransportError.ProxyAuthenticationRequired, true, false, status, currentLang);
            var retryable = status is null || (int)status is 408 or 429 or >= 500;
            return new(DesktopTransportError.ProxyTunnelFailed, true, retryable, status, currentLang);
        }

        if (usesProxy && exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
            return new(DesktopTransportError.ProxyUnavailable, true, true, null, currentLang);

        return Unreachable();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        client.Dispose();
    }
}
