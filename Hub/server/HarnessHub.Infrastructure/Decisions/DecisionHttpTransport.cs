using System.Buffers;
using System.Net;
using System.Net.Http;
using HarnessHub.Application.Decisions;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Network;

namespace HarnessHub.Infrastructure.Decisions;

/// <summary>
/// Dedicated outbound HTTP stack for Decision providers. It deliberately ignores the process
/// default proxy and HTTP(S)_PROXY variables, never follows redirects, keeps TLS validation
/// enabled and bounds the response body before it can reach the provider adapter.
/// </summary>
public sealed class DecisionHttpTransport : IDecisionHttpTransport, IDisposable
{
    /// <summary>Large enough for 50 questions with 255 choice options, small enough to bound memory.</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2);

    private readonly object gate = new();
    private readonly Dictionary<string, Pool> pools = new(StringComparer.Ordinal);
    private int maxProxyVersion = -1;
    private int maxCatalogVersion = -1;
    private volatile bool disposed;

    public async Task<DecisionHttpResponse> SendAsync(
        DecisionOutboundOptions options,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);
        if (disposed) throw new ObjectDisposedException(nameof(DecisionHttpTransport));

        var proxy = ParseProxy(options.Proxy);
        var lease = Lease(proxy, options.Proxy.Version, options.CatalogVersion);
        var timeoutMs = options.TimeoutMs > 0 ? options.TimeoutMs : DecisionContract.DefaultTimeoutMs;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

        try
        {
            using var response = await lease.Pool.Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            var body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
            return new DecisionHttpResponse(response.StatusCode, body, ReadRetryAfter(response));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderTimeout,
                "The Decision provider request timed out.");
        }
        catch (HttpRequestException exception)
        {
            throw MapRequestException(exception, proxy);
        }
        catch (IOException)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderUnavailable,
                "The Decision provider connection ended before a complete response was received.");
        }
        finally
        {
            Release(lease);
        }
    }

    private static ProxySelection ParseProxy(DecisionServerProxyView view)
    {
        if (view is null)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProxyError,
                "The Decision proxy configuration is missing.");
        }

        if (string.Equals(view.Mode, "direct", StringComparison.Ordinal))
        {
            return new ProxySelection(false, null);
        }

        if (!string.Equals(view.Mode, "http", StringComparison.Ordinal) ||
            !HttpProxyAddress.TryNormalize(view.Address, out var address) || address is null)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProxyError,
                "The Decision proxy configuration is invalid.");
        }

        return new ProxySelection(true, new Uri(address, UriKind.Absolute));
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent? content, CancellationToken cancellationToken)
    {
        if (content is null) return [];

        if (content.Headers.ContentLength is long declaredLength && declaredLength > MaxResponseBytes)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderProtocolError,
                "The Decision provider response exceeded the configured size limit.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MaxResponseBytes)
                {
                    throw new DecisionProviderException(
                        BusinessErrorCodes.DecisionProviderProtocolError,
                        "The Decision provider response exceeded the configured size limit.");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        if (retryAfter?.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        return null;
    }

    private static DecisionProviderException MapRequestException(HttpRequestException exception, ProxySelection proxy)
    {
        var error = exception.HttpRequestError;
        if (error == HttpRequestError.ProxyTunnelError)
        {
            return new DecisionProviderException(
                BusinessErrorCodes.DecisionProxyError,
                "The configured Decision proxy rejected or failed the proxy tunnel.");
        }

        if (proxy.UseProxy && error is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
        {
            return new DecisionProviderException(
                BusinessErrorCodes.DecisionProxyError,
                "The configured Decision proxy is unavailable.");
        }

        if (error == HttpRequestError.SecureConnectionError)
        {
            return new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderUnavailable,
                "The Decision provider TLS connection could not be established.");
        }

        if (error == HttpRequestError.InvalidResponse)
        {
            return new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderProtocolError,
                "The Decision provider returned an invalid HTTP response.");
        }

        return new DecisionProviderException(
            BusinessErrorCodes.DecisionProviderUnavailable,
            "The Decision provider is unreachable.");
    }

    private PoolLease Lease(ProxySelection proxy, int proxyVersion, int catalogVersion)
    {
        var proxyKey = proxy.UseProxy ? "http|" + proxy.Address!.AbsoluteUri : "direct";
        var key = $"{proxyKey}|{proxyVersion}|{catalogVersion}";
        List<Pool>? idle = null;
        PoolLease lease;
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(DecisionHttpTransport));

            // Generations only move forward. A late request carrying an older proxy or
            // catalog snapshot gets its own short-lived pool; it must never roll the
            // current generation back or cause a retired pool to be reused.
            if (proxyVersion > maxProxyVersion) maxProxyVersion = proxyVersion;
            if (catalogVersion > maxCatalogVersion) maxCatalogVersion = catalogVersion;
            var isCurrent = proxyVersion == maxProxyVersion && catalogVersion == maxCatalogVersion;

            foreach (var pair in pools.ToArray())
            {
                if (pair.Value.ProxyVersion == maxProxyVersion && pair.Value.CatalogVersion == maxCatalogVersion) continue;
                pair.Value.Retired = true;
                pools.Remove(pair.Key);
                if (pair.Value.Leases == 0) (idle ??= []).Add(pair.Value);
            }

            if (!pools.TryGetValue(key, out var current))
            {
                current = new Pool(key, CreateClient(proxy), proxyVersion, catalogVersion)
                {
                    Cached = isCurrent
                };
                if (isCurrent) pools[key] = current;
            }

            current.Leases++;
            lease = new PoolLease(current);
        }

        if (idle is not null)
        {
            foreach (var pool in idle) pool.Client.Dispose();
        }

        return lease;
    }

    private void Release(PoolLease lease)
    {
        Pool? dispose = null;
        lock (gate)
        {
            var pool = lease.Pool;
            pool.Leases--;
            if ((pool.Retired || !pool.Cached) && pool.Leases == 0)
            {
                dispose = pool;
                if (pools.TryGetValue(pool.Key, out var current) && ReferenceEquals(current, pool))
                {
                    pools.Remove(pool.Key);
                }
            }
        }

        dispose?.Client.Dispose();
    }

    private static HttpClient CreateClient(ProxySelection proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy.UseProxy,
            Proxy = proxy.UseProxy ? new WebProxy(proxy.Address) { UseDefaultCredentials = false } : null,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = PooledConnectionLifetime,
            PooledConnectionIdleTimeout = PooledConnectionIdleTimeout,
            MaxConnectionsPerServer = 4
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose()
    {
        Pool[] pending;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pending = pools.Values.ToArray();
            pools.Clear();
            foreach (var pool in pending) pool.Retired = true;
        }

        foreach (var pool in pending)
        {
            if (Volatile.Read(ref pool.Leases) == 0) pool.Client.Dispose();
        }
    }

    private readonly record struct ProxySelection(bool UseProxy, Uri? Address);

    private readonly record struct PoolLease(Pool Pool);

    private sealed class Pool(string key, HttpClient client, int proxyVersion, int catalogVersion)
    {
        public string Key { get; } = key;
        public HttpClient Client { get; } = client;
        public int ProxyVersion { get; } = proxyVersion;
        public int CatalogVersion { get; } = catalogVersion;
        public bool Cached { get; init; }
        public int Leases;
        public bool Retired;
    }
}
