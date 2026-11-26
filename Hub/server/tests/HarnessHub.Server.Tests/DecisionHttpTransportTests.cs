using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HarnessHub.Application.Decisions;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Infrastructure.Decisions;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>
/// This class temporarily changes process-wide proxy environment variables, so it must
/// never run in parallel with other HTTP or loopback tests.
/// </summary>
[CollectionDefinition("DecisionHttpTransportEnvironment", DisableParallelization = true)]
public sealed class DecisionHttpTransportEnvironmentCollection { }

[Collection("DecisionHttpTransportEnvironment")]
public sealed class DecisionHttpTransportTests
{
    [Fact]
    public async Task Direct_request_returns_status_body_retry_after_and_does_not_follow_redirects()
    {
        await using var followed = new RawHttpServer(_ => Json("{}"));
        await using var redirector = new RawHttpServer(_ => new TestResponse(
            302, Headers: new Dictionary<string, string> { ["Location"] = followed.HttpAddress + "/followed" }));
        using var transport = new DecisionHttpTransport();
        using var request = Request(redirector.HttpAddress + "/v1beta/decisions");

        var response = await transport.SendAsync(Direct(), request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Empty(response.Body);
        Assert.Empty(followed.Requests);
        Assert.Single(redirector.Requests);
    }

    [Fact]
    public async Task Response_body_and_retry_after_are_preserved()
    {
        var body = Encoding.UTF8.GetBytes("{\"error\":{\"status\":\"rate_limited\"}}");
        await using var server = new RawHttpServer(_ => new TestResponse(
            429, body, "application/json", Headers: new Dictionary<string, string> { ["Retry-After"] = "2" }));
        using var transport = new DecisionHttpTransport();
        using var request = Request(server.HttpAddress + "/v1beta/decisions");

        var response = await transport.SendAsync(Direct(), request, CancellationToken.None);

        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.Equal(body, response.Body);
        Assert.NotNull(response.RetryAfter);
        Assert.InRange(response.RetryAfter!.Value.TotalSeconds, 1, 3);
    }

    [Fact]
    public async Task Http_proxy_receives_an_absolute_target_request()
    {
        await using var proxy = new RawHttpServer(_ => Json("{}"));
        using var transport = new DecisionHttpTransport();
        using var request = Request("http://decision.invalid/v1beta/decisions");

        var response = await transport.SendAsync(Proxy(proxy.HttpAddress), request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(proxy.Requests);
        Assert.Equal("POST", forwarded.Method);
        Assert.StartsWith("http://decision.invalid/", forwarded.Target, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Missing_proxy_never_falls_back_to_a_direct_connection()
    {
        await using var target = new RawHttpServer(_ => Json("{}"));
        using var transport = new DecisionHttpTransport();
        using var request = Request(target.HttpAddress + "/v1beta/decisions");

        var error = await Assert.ThrowsAsync<DecisionProviderException>(
            () => transport.SendAsync(Proxy("http://127.0.0.1:1"), request, CancellationToken.None));

        Assert.Equal(BusinessErrorCodes.DecisionProxyError, error.Code);
        Assert.Empty(target.Requests);
    }

    [Fact]
    public async Task Http_proxy_407_is_surfaced_but_https_tunnel_failures_are_proxy_errors()
    {
        await using var proxy = new RawHttpServer(_ => new TestResponse(407));
        using var transport = new DecisionHttpTransport();

        using var httpRequest = Request("http://decision.invalid/v1beta/decisions");
        var httpResponse = await transport.SendAsync(Proxy(proxy.HttpAddress), httpRequest, CancellationToken.None);
        Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, httpResponse.StatusCode);

        using var httpsRequest = Request("https://decision.invalid/v1beta/decisions");
        var error = await Assert.ThrowsAsync<DecisionProviderException>(
            () => transport.SendAsync(Proxy(proxy.HttpAddress), httpsRequest, CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionProxyError, error.Code);
    }

    [Fact]
    public async Task Timeout_and_caller_cancellation_are_distinct()
    {
        await using var server = new RawHttpServer(_ => new TestResponse(
            200, Encoding.UTF8.GetBytes("{}"), "application/json", Delay: TimeSpan.FromSeconds(2)));
        using var transport = new DecisionHttpTransport();

        using var timedRequest = Request(server.HttpAddress + "/v1beta/decisions");
        var timeout = await Assert.ThrowsAsync<DecisionProviderException>(
            () => transport.SendAsync(Direct(timeoutMs: 100), timedRequest, CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionProviderTimeout, timeout.Code);

        using var canceledRequest = Request(server.HttpAddress + "/v1beta/decisions");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transport.SendAsync(Direct(timeoutMs: 5_000), canceledRequest, cancellation.Token));
    }

    [Fact]
    public async Task Oversized_response_is_rejected_from_the_declared_length_before_buffering()
    {
        await using var server = new RawHttpServer(_ => new TestResponse(
            200, DeclaredLength: DecisionHttpTransport.MaxResponseBytes + 1));
        using var transport = new DecisionHttpTransport();
        using var request = Request(server.HttpAddress + "/v1beta/decisions");

        var error = await Assert.ThrowsAsync<DecisionProviderException>(
            () => transport.SendAsync(Direct(), request, CancellationToken.None));

        Assert.Equal(BusinessErrorCodes.DecisionProviderProtocolError, error.Code);
    }

    [Fact]
    public async Task Environment_proxy_variables_do_not_affect_an_explicit_direct_request()
    {
        await using var target = new RawHttpServer(_ => Json("{}"));
        using var transport = new DecisionHttpTransport();
        var names = new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" };
        var previous = names.Select(name => (name, value: Environment.GetEnvironmentVariable(name))).ToArray();
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, "http://127.0.0.1:1");

            using var request = Request(target.HttpAddress + "/v1beta/decisions");
            var response = await transport.SendAsync(Direct(), request, CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(target.Requests);
        }
        finally
        {
            foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public async Task Tls_validation_stays_enabled_for_direct_requests()
    {
        await using var server = new RawHttpServer(_ => Json("{}"), CreateServerCertificate());
        using var transport = new DecisionHttpTransport();
        using var request = Request(server.HttpsAddress + "/v1beta/decisions");

        var error = await Assert.ThrowsAsync<DecisionProviderException>(
            () => transport.SendAsync(Direct(), request, CancellationToken.None));

        Assert.Equal(BusinessErrorCodes.DecisionProviderUnavailable, error.Code);
    }

    [Fact]
    public async Task Stale_proxy_or_catalog_snapshots_do_not_roll_back_the_current_generation()
    {
        await using var current = new RawHttpServer(_ => Json("{}"));
        await using var stale = new RawHttpServer(_ => Json("{}"));
        using var transport = new DecisionHttpTransport();

        using (var first = Request("http://decision.invalid/current"))
        {
            var response = await transport.SendAsync(Proxy(current.HttpAddress, proxyVersion: 2, catalogVersion: 5), first, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var late = Request("http://decision.invalid/stale"))
        {
            var response = await transport.SendAsync(Proxy(stale.HttpAddress, proxyVersion: 1, catalogVersion: 4), late, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var again = Request("http://decision.invalid/current-again"))
        {
            var response = await transport.SendAsync(Proxy(current.HttpAddress, proxyVersion: 2, catalogVersion: 5), again, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(2, current.Requests.Count);
        Assert.Single(stale.Requests);
    }

    [Fact]
    public async Task Concurrent_current_and_stale_generations_complete_without_pool_reuse_failures()
    {
        await using var current = new RawHttpServer(_ => Json("{}"));
        await using var stale = new RawHttpServer(_ => Json("{}"));
        using var transport = new DecisionHttpTransport();

        async Task SendAsync(int index)
        {
            var useCurrent = index % 2 == 0;
            var proxy = useCurrent ? current.HttpAddress : stale.HttpAddress;
            using var request = Request($"http://decision.invalid/{index}");
            var response = await transport.SendAsync(
                Proxy(proxy, proxyVersion: useCurrent ? 2 : 1, catalogVersion: useCurrent ? 5 : 4),
                request, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await Task.WhenAll(Enumerable.Range(0, 24).Select(SendAsync));

        Assert.Equal(12, current.Requests.Count);
        Assert.Equal(12, stale.Requests.Count);
    }

    [Fact]
    public async Task Invalid_proxy_configuration_fails_before_any_network_access()
    {
        using var transport = new DecisionHttpTransport();
        using var request = Request("http://decision.invalid/v1beta/decisions");

        var error = await Assert.ThrowsAsync<DecisionProviderException>(
            () => transport.SendAsync(Proxy("socks5://127.0.0.1:1"), request, CancellationToken.None));

        Assert.Equal(BusinessErrorCodes.DecisionProxyError, error.Code);
    }

    private static DecisionOutboundOptions Direct(int timeoutMs = 5_000) => new()
    {
        ProviderId = Guid.NewGuid(),
        CatalogVersion = 1,
        Proxy = new DecisionServerProxyView { Version = 1, Mode = "direct", Address = null },
        TimeoutMs = timeoutMs
    };

    private static DecisionOutboundOptions Proxy(string address, int proxyVersion = 1, int catalogVersion = 1) => new()
    {
        ProviderId = Guid.NewGuid(),
        CatalogVersion = catalogVersion,
        Proxy = new DecisionServerProxyView { Version = proxyVersion, Mode = "http", Address = address },
        TimeoutMs = 5_000
    };

    private static HttpRequestMessage Request(string url) => new(HttpMethod.Post, url)
    {
        Content = new StringContent("{\"model\":\"synthetic\"}", Encoding.UTF8, "application/json")
    };

    private static TestResponse Json(string json) => new(200, Encoding.UTF8.GetBytes(json), "application/json");

    private static X509Certificate2 CreateServerCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var selfSigned = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(10));
        return X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pfx), null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
    }

    private sealed record TestRequest(
        string Method,
        string Target,
        IReadOnlyDictionary<string, string> Headers,
        byte[] Body,
        string HttpVersion);

    private sealed record TestResponse(
        int StatusCode,
        byte[]? Body = null,
        string? ContentType = null,
        TimeSpan Delay = default,
        Dictionary<string, string>? Headers = null,
        int? DeclaredLength = null);

    private sealed class RawHttpServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<TestRequest, TestResponse> handler;
        private readonly CancellationTokenSource cancellation = new();
        private readonly Task acceptLoop;
        private readonly ConcurrentQueue<Task> clients = new();

        public RawHttpServer(Func<TestRequest, TestResponse> handler, X509Certificate2? certificate = null)
        {
            this.handler = handler;
            Certificate = certificate;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            acceptLoop = AcceptLoopAsync();
        }

        public X509Certificate2? Certificate { get; }
        public ConcurrentQueue<TestRequest> Requests { get; } = new();
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public string HttpAddress => $"http://127.0.0.1:{Port}";
        public string HttpsAddress => $"https://127.0.0.1:{Port}";

        private async Task AcceptLoopAsync()
        {
            while (!cancellation.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellation.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                var task = HandleAsync(client);
                clients.Enqueue(task);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                SslStream? ssl = null;
                try
                {
                    Stream stream = client.GetStream();
                    if (Certificate is not null)
                    {
                        ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = Certificate,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                        }, cancellation.Token);
                        stream = ssl;
                    }

                    var request = await ReadRequestAsync(stream, cancellation.Token);
                    if (request is null) return;
                    Requests.Enqueue(request);
                    var response = handler(request);
                    if (response.Delay > TimeSpan.Zero)
                        await Task.Delay(response.Delay, cancellation.Token);
                    await WriteResponseAsync(stream, response, cancellation.Token);
                }
                catch (Exception) when (cancellation.IsCancellationRequested) { }
                catch (Exception) { }
                finally
                {
                    ssl?.Dispose();
                }
            }
        }

        private static async Task<TestRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            var headerEnd = -1;
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0) return null;
                buffer.Write(chunk, 0, read);
                if (buffer.Length > 256 * 1024) throw new InvalidDataException("Request headers are too large.");
                headerEnd = FindHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
            }

            var received = buffer.ToArray();
            var headerText = Encoding.ASCII.GetString(received, 0, headerEnd);
            var lines = headerText.Split("\r\n");
            var requestLine = lines[0].Split(' ', 3);
            if (requestLine.Length < 3) throw new InvalidDataException("Invalid request line.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 1; index < lines.Length; index++)
            {
                if (lines[index].Length == 0) continue;
                var colon = lines[index].IndexOf(':');
                if (colon > 0) headers[lines[index][..colon].Trim()] = lines[index][(colon + 1)..].Trim();
            }

            var contentLength = 0;
            if (headers.TryGetValue("Content-Length", out var lengthText) &&
                (!int.TryParse(lengthText, out contentLength) || contentLength < 0))
            {
                throw new InvalidDataException("Invalid Content-Length.");
            }

            var bodyStart = headerEnd + 4;
            var body = new byte[contentLength];
            var copied = Math.Min(received.Length - bodyStart, contentLength);
            if (copied > 0) Buffer.BlockCopy(received, bodyStart, body, 0, copied);
            while (copied < contentLength)
            {
                var read = await stream.ReadAsync(body.AsMemory(copied), cancellationToken);
                if (read == 0) throw new EndOfStreamException();
                copied += read;
            }

            return new TestRequest(requestLine[0], requestLine[1], headers, body, requestLine[2]);
        }

        private static int FindHeaderEnd(byte[] data, int length)
        {
            for (var index = 0; index + 3 < length; index++)
            {
                if (data[index] == (byte)'\r' && data[index + 1] == (byte)'\n' &&
                    data[index + 2] == (byte)'\r' && data[index + 3] == (byte)'\n')
                {
                    return index;
                }
            }

            return -1;
        }

        private static async Task WriteResponseAsync(Stream stream, TestResponse response, CancellationToken cancellationToken)
        {
            var body = response.Body ?? [];
            var declaredLength = response.DeclaredLength ?? body.Length;
            var reason = response.StatusCode switch
            {
                200 => "OK",
                302 => "Found",
                400 => "Bad Request",
                407 => "Proxy Authentication Required",
                429 => "Too Many Requests",
                500 => "Internal Server Error",
                _ => "Status"
            };

            var head = new StringBuilder()
                .Append("HTTP/1.1 ").Append(response.StatusCode).Append(' ').Append(reason).Append("\r\n")
                .Append("Content-Length: ").Append(declaredLength).Append("\r\n")
                .Append("Connection: close\r\n");
            if (response.ContentType is not null)
                head.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
            if (response.Headers is not null)
            {
                foreach (var (name, value) in response.Headers)
                    head.Append(name).Append(": ").Append(value).Append("\r\n");
            }

            head.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellationToken);
            if (body.Length > 0) await stream.WriteAsync(body, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            cancellation.Cancel();
            listener.Stop();
            try { await acceptLoop; }
            catch (Exception) { }
            try { await Task.WhenAll(clients.ToArray()).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception) { }
            cancellation.Dispose();
            Certificate?.Dispose();
        }
    }
}
