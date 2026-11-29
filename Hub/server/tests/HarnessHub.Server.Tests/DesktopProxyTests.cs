using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;
using HarnessHub.Transports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace HarnessHub.Server.Tests;

public sealed class DesktopProxyTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(" http://PROXY.example:8080/ ", "http://proxy.example:8080")]
    [InlineData("http://localhost:80", "http://localhost:80")]
    [InlineData("http://[::1]:7890/", "http://[::1]:7890")]
    [InlineData("http://127.0.0.1:7890", "http://127.0.0.1:7890")]
    public void Proxy_addresses_are_normalized_without_losing_explicit_ports(string input, string expected)
    {
        Assert.True(DesktopProxyOptions.TryNormalizeAddress(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://proxy.example")]
    [InlineData("http://proxy.example:/")]
    [InlineData("http://proxy.example:0")]
    [InlineData("http://proxy.example:65536")]
    [InlineData("http://proxy.example:+80")]
    [InlineData("https://proxy.example:8080")]
    [InlineData("socks5://localhost:7890")]
    [InlineData("http://name:secret@proxy.example:8080")]
    [InlineData("http://proxy.example:8080/path")]
    [InlineData("http://proxy.example:8080/?query")]
    [InlineData("http://proxy.example:8080/#fragment")]
    [InlineData("http://proxy.example:8080//")]
    [InlineData("http://proxy.example:8080/../")]
    [InlineData("http://proxy.example:8080\\")]
    [InlineData("http://pro\nxy.example:8080")]
    [InlineData("http://::1:7890")]
    public void Unsupported_proxy_input_is_rejected(string? input)
    {
        Assert.False(DesktopProxyOptions.TryNormalizeAddress(input, out var normalized));
        Assert.Null(normalized);
    }

    [Theory]
    [InlineData("http://localhost:5617", true)]
    [InlineData("http://LOCALHOST.:5617", true)]
    [InlineData("http://127.99.1.2:5617", true)]
    [InlineData("https://[::1]:5617", true)]
    [InlineData("https://[::ffff:127.0.0.1]:5617", true)]
    [InlineData("https://localhost.example:443", false)]
    [InlineData("https://192.168.1.1:443", false)]
    [InlineData("https://hub.proxy.test:443", false)]
    public void Loopback_bypass_uses_literal_identity_and_does_not_resolve_names(string address, bool expected) =>
        Assert.Equal(expected, DesktopProxyOptions.IsLoopbackTarget(new Uri(address)));

    [Fact]
    public void Invalid_modes_fail_early_and_injected_clients_cannot_silently_ignore_proxy_settings()
    {
        Assert.Throws<ArgumentException>(() => new RemoteServiceFactory(Options("http://localhost:7890") with
        { Proxy = new DesktopProxyOptions { Mode = (DesktopProxyMode)98 } }));
        Assert.Throws<ArgumentException>(() => new RemoteServiceFactory(Options("http://name:secret@localhost:7890")));
        using var client = new HttpClient();
        Assert.Throws<ArgumentException>(() => new RemoteServiceFactory(Options("http://localhost:7890"), client));
        using var direct = new RemoteServiceFactory(Options(null) with
        { Proxy = new DesktopProxyOptions { Mode = DesktopProxyMode.Direct, Address = "ignored invalid draft" } }, client);
    }

    [Theory]
    [InlineData(407, DesktopTransportError.ProxyAuthenticationRequired, false)]
    [InlineData(403, DesktopTransportError.ProxyTunnelFailed, false)]
    [InlineData(502, DesktopTransportError.ProxyTunnelFailed, true)]
    public async Task Real_CONNECT_rejections_keep_status_and_never_become_tenant_authentication_errors(
        int status, DesktopTransportError expected, bool retryable)
    {
        await using var proxy = new ConnectProxy(0, status);
        using var remote = new RemoteServiceFactory(Options(proxy.Address));
        var error = await Assert.ThrowsAsync<DesktopTransportException>(() => remote.ValidateEnrollmentTokenAsync());
        Assert.Equal(expected, error.Error);
        Assert.Equal((HttpStatusCode)status, error.ProxyStatusCode);
        Assert.Equal(retryable, error.Retryable);
        Assert.True(error.UsesProxy);
        Assert.Equal(BusinessErrorCodes.ServiceUnreachable, error.Code);
        Assert.DoesNotContain(ServerTestFixture.DesktopToken, error.ToString());
        Assert.All(proxy.ConnectHeaders, header => Assert.DoesNotContain(ServerTestFixture.DesktopToken, header));
    }

    [Fact]
    public async Task Missing_proxy_does_not_fall_back_to_a_direct_connection()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var remote = new RemoteServiceFactory(Options($"http://127.0.0.1:{port}"));
        var error = await Assert.ThrowsAsync<DesktopTransportException>(() => remote.ValidateEnrollmentTokenAsync());
        Assert.Equal(DesktopTransportError.ProxyUnavailable, error.Error);
        Assert.True(error.Retryable);
    }

    [Fact]
    public async Task CONNECT_that_never_responds_times_out_but_user_cancellation_stays_cancellation()
    {
        await using var proxy = new ConnectProxy(0, -1);
        using var remote = new RemoteServiceFactory(Options(proxy.Address), TimeSpan.FromMilliseconds(250));
        var error = await Assert.ThrowsAsync<DesktopTransportException>(() =>
            remote.ValidateEnrollmentTokenAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(DesktopTransportError.Timeout, error.Error);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => remote.ValidateEnrollmentTokenAsync(cancellation.Token));
    }

    [Fact]
    public async Task Closing_factory_preserves_cancellation_when_a_network_error_races_with_disposal()
    {
        using var handler = new DisposalRaceHandler();
        using var client = new HttpClient(handler);
        using var remote = new RemoteServiceFactory(Options(null), client);
        var pending = remote.ValidateEnrollmentTokenAsync();
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        remote.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Background_renewal_reports_real_CONNECT_407_and_stops_retrying()
    {
        await using var world = await ProxyWorld.StartAsync();
        using var remote = world.Factory(Options(world.Proxy.Address));
        var failed = new TaskCompletionSource<DesktopTransportException>(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.TransportFailed += error => failed.TrySetResult(error);
        await remote.ProbeAsync();
        world.Proxy.RejectFurtherConnections(407);
        var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(18));
        Assert.Equal(DesktopTransportError.ProxyAuthenticationRequired, error.Error);
        Assert.False(error.Retryable);
        var attempts = world.Proxy.ConnectHeaders.Count;
        await Task.Delay(TimeSpan.FromSeconds(11));
        Assert.Equal(attempts, world.Proxy.ConnectHeaders.Count);
    }

    [Fact]
    public async Task Production_factory_rejects_untrusted_TLS_before_sending_Hub_credentials()
    {
        await using var world = await ProxyWorld.StartAsync();
        using var remote = new RemoteServiceFactory(Options(world.Proxy.Address));
        var error = await Assert.ThrowsAsync<DesktopTransportException>(() => remote.ValidateEnrollmentTokenAsync());
        Assert.Equal(DesktopTransportError.TlsFailure, error.Error);
        Assert.False(error.Retryable);
        Assert.Empty(world.Requests);
    }

    [Fact]
    public async Task Even_a_trusted_chain_cannot_bypass_TLS_hostname_validation()
    {
        await using var world = await ProxyWorld.StartAsync();
        using var remote = world.Factory(Options(world.Proxy.Address) with { ServerUrl = "https://wrong.proxy.test" });
        var error = await Assert.ThrowsAsync<DesktopTransportException>(() => remote.ValidateEnrollmentTokenAsync());
        Assert.Equal(DesktopTransportError.TlsFailure, error.Error);
        Assert.Empty(world.Requests);
    }

    [Fact]
    public async Task Loopback_target_bypasses_even_a_rejecting_explicit_proxy()
    {
        await using var world = await ProxyWorld.StartAsync();
        await using var rejecting = new ConnectProxy(0, 407);
        using var remote = new RemoteServiceFactory(Options(rejecting.Address) with { ServerUrl = world.HttpAddress });
        await remote.ValidateEnrollmentTokenAsync();
        Assert.Empty(rejecting.ConnectHeaders);
        Assert.Single(world.Requests);
    }

    [Fact]
    public async Task Real_proxy_carries_enrollment_RPC_files_and_replayable_SSE_without_a_stream_lifetime_timeout()
    {
        await using var world = await ProxyWorld.StartAsync();
        await world.AssertTlsReadyAsync();
        var options = Options(world.Proxy.Address);
        await using var remote = world.Factory(options);
        var clientId = options.ClientId!.Value;
        await remote.ValidateEnrollmentTokenAsync();
        var enrolled = await remote.EnrollTenantAsync(clientId, "Synthetic proxy client", "synthetic-enrollment-key");
        Assert.Equal(clientId, enrolled.ClientId);
        await remote.ProbeAsync();
        var admin = remote.Create<IAdminService>();
        var team = await admin.CreateTeamAsync(new CreateTeamCommand { Name = "Proxy team" }, Command());
        var agent = await admin.CreateAgentAsync(team.Data.TeamId,
            new CreateAgentCommand { Name = "Proxy member", Role = null, Responsibilities = "" }, Command());
        var project = await admin.CreateProjectAsync(team.Data.TeamId,
            new CreateProjectCommand { Name = "Proxy project", DefaultBranch = "main", MemberAgentIds = [agent.Data.AgentId] }, Command());
        var png = DesktopTransportTests.GeneratedPng(2, 2);
        var avatar = await remote.UploadAvatarAsync(png);
        Assert.Equal(png, await remote.DownloadFileAsync(avatar));

        var commands = remote.Create<ICommandService>();
        var message = new SendMessageCommand
        {
            Body = "Synthetic attachment through CONNECT", ClientMessageId = Guid.NewGuid().ToString("N"),
            Attachments = [new MessageAttachmentInput { Name = "test.png", DataBase64 = Convert.ToBase64String(png) }]
        };
        var command = Command();
        var sent = await commands.SendMessageAsync(project.Data.ProjectId, message, command);
        var replay = await commands.SendMessageAsync(project.Data.ProjectId, message, command);
        Assert.Equal(sent.Data.MessageId, replay.Data.MessageId);
        var queried = await remote.Create<IQueryService>().GetMessageAsync(project.Data.ProjectId, sent.Data.MessageId);
        Assert.Equal(png, await remote.DownloadAttachmentAsync(project.Data.ProjectId, Assert.Single(queried.Attachments).StorageRef));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var events = remote.Events.ReadAsync(project.Data.ProjectId, 0, cancellation.Token).GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        var cursor = events.Current.Seq;
        // Drain the persisted replay before measuring the live stream lifetime.
        while (cursor < sent.EventCursor)
        {
            Assert.True(await events.MoveNextAsync());
            Assert.True(events.Current.Seq > cursor);
            cursor = events.Current.Seq;
        }

        // Keep the same connection actively reading server heartbeats throughout the
        // 31-second delay, as the desktop normally does. No reconnect or retry is allowed.
        async Task<Guid> PublishLaterAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(31), cancellation.Token);
            var later = await commands.SendMessageAsync(project.Data.ProjectId,
                new SendMessageCommand { Body = "Later event", ClientMessageId = Guid.NewGuid().ToString("N") }, Command(), cancellation.Token);
            return later.Data.MessageId;
        }

        var laterMessage = PublishLaterAsync();
        async Task ConsumeLaterAsync()
        {
            while (await events.MoveNextAsync())
            {
                Assert.True(events.Current.Seq > cursor);
                cursor = events.Current.Seq;
                if (events.Current.Type != "message.created") continue;
                Assert.Equal(await laterMessage, events.Current.EntityId);
                return;
            }
            Assert.Fail("The original event stream ended before the delayed message arrived.");
        }

        var consumption = ConsumeLaterAsync();
        var first = await Task.WhenAny(laterMessage, consumption);
        if (!first.IsCompletedSuccessfully) cancellation.Cancel();
        try { await Task.WhenAll(laterMessage, consumption); }
        catch
        {
            output.WriteLine("SSE fixture diagnostics (types/status only): " + world.DiagnosticSummary());
            throw;
        }
        Assert.Single(world.Requests, r => r.Path.EndsWith("/events", StringComparison.Ordinal));
        await using var resumed = remote.Events.ReadAsync(project.Data.ProjectId, cursor, cancellation.Token).GetAsyncEnumerator();
        var next = resumed.MoveNextAsync().AsTask();
        var last = await commands.SendMessageAsync(project.Data.ProjectId,
            new SendMessageCommand { Body = "Resumed event", ClientMessageId = Guid.NewGuid().ToString("N") }, Command());
        Assert.True(await next.WaitAsync(cancellation.Token));
        Assert.Equal(last.Data.MessageId, resumed.Current.EntityId);
        Assert.True(resumed.Current.Seq > cursor);
        Assert.Equal(2, world.Requests.Count(r => r.Path.EndsWith("/events", StringComparison.Ordinal)));
        Assert.Contains(world.Requests, r => r.Path.EndsWith("/session/renew", StringComparison.Ordinal));
        Assert.All(world.Requests, r => Assert.Equal("Bearer " + ServerTestFixture.DesktopToken, r.Authorization));
        Assert.All(world.Proxy.ConnectHeaders, h => Assert.DoesNotContain(ServerTestFixture.DesktopToken, h));
        Assert.NotEmpty(world.Proxy.ConnectHeaders);
    }

    private static CommandOptions Command() => new() { IdempotencyKey = Guid.NewGuid().ToString("N") };

    // Deliberately omit exception messages, request details, payloads and credentials.
    private static string FailureKind(Exception? exception)
    {
        var kinds = new List<string>();
        for (var current = exception; current is not null && kinds.Count < 5; current = current.InnerException)
        {
            kinds.Add(current switch
            {
                SocketException socket => $"{socket.GetType().Name}:{socket.SocketErrorCode}",
                HttpIOException http => $"{http.GetType().Name}:{http.HttpRequestError}",
                Microsoft.Data.Sqlite.SqliteException sqlite => $"{sqlite.GetType().Name}:{sqlite.SqliteErrorCode}",
                _ => current.GetType().Name
            });
        }
        return kinds.Count == 0 ? "none" : string.Join("/", kinds);
    }

    private sealed class ProxyDiagnosticLogProvider(ConcurrentQueue<string> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, entries);
        public void Dispose() { }

        private sealed class Sink(string category, ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => level is >= LogLevel.Warning and < LogLevel.None;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(level)) entries.Enqueue($"{level} {category} #{id.Id} {FailureKind(exception)}");
            }
        }
    }

    private sealed class DisposalRaceHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { throw new HttpRequestException(HttpRequestError.ConnectionError, "Synthetic race"); }
            throw new InvalidOperationException();
        }
    }
    private static DesktopConnectionOptions Options(string? proxy) => new()
    {
        ServerUrl = "https://hub.proxy.test", AccessToken = ServerTestFixture.DesktopToken, ClientId = Guid.NewGuid(),
        Proxy = new DesktopProxyOptions { Mode = proxy is null ? DesktopProxyMode.Direct : DesktopProxyMode.Http, Address = proxy }
    };

    private sealed class ProxyWorld : IAsyncDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "harnesshub-proxy", Guid.NewGuid().ToString("N"));
        private readonly X509Certificate2 root;
        private readonly X509Certificate2 leaf;
        private WebApplication app = null!;
        public ConnectProxy Proxy { get; private set; } = null!;
        public string HttpAddress { get; private set; } = "";
        private int tlsPort;
        public ConcurrentQueue<(string Path, string Authorization)> Requests { get; } = new();
        private ConcurrentQueue<string> Warnings { get; } = new();
        public string DiagnosticSummary() => string.Join(" | ", Warnings.Concat(Proxy.Terminations).TakeLast(24));

        private ProxyWorld()
        {
            using var rootKey = RSA.Create(2048);
            var request = new CertificateRequest("CN=HarnessHub isolated proxy root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
            using var leafKey = RSA.Create(2048);
            var leafRequest = new CertificateRequest("CN=hub.proxy.test", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("hub.proxy.test");
            leafRequest.CertificateExtensions.Add(san.Build());
            leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            using var signed = leafRequest.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(8), RandomNumberGenerator.GetBytes(16));
            using var withKey = signed.CopyWithPrivateKey(leafKey);
            // Windows Schannel cannot use the ephemeral RSA handle produced by CopyWithPrivateKey.
            // Import a disposable key container; it is not installed in any certificate/trust store.
            leaf = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(root);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            Assert.True(chain.Build(leaf), string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation)));
        }

        public static async Task<ProxyWorld> StartAsync()
        {
            var world = new ProxyWorld();
            try
            {
                var builder = WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();
                builder.Logging.AddProvider(new ProxyDiagnosticLogProvider(world.Warnings));
                builder.WebHost.ConfigureKestrel(server =>
                {
                    server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(world.leaf));
                    server.Listen(IPAddress.Loopback, 0);
                });
                builder.Services.AddHarnessHubServer(options =>
                {
                    options.AppDataDirectory = world.directory;
                    options.AllowedHosts = ["127.0.0.1", "localhost", "hub.proxy.test"];
                });
                builder.Services.AddHarnessHubDesktopServer(ServerTestFixture.DesktopToken);
                world.app = builder.Build();
                world.app.Use(async (context, next) =>
                {
                    world.Requests.Enqueue((context.Request.Path, context.Request.Headers.Authorization.ToString()));
                    await next(context);
                });
                world.app.MapHarnessHubEndpoints();
                world.app.MapHarnessHubDesktopEndpoints();
                // These two synthetic endpoints exercise the enrollment transport, not tenant business authorization.
                world.app.MapGet("/desktop/v1/tenants/bootstrap", () => Results.Json(new { valid = true }));
                world.app.MapPost(TenantProtocol.EnrollmentPath, async (HttpContext context) =>
                {
                    var enrollment = await context.Request.ReadFromJsonAsync<TenantEnrollmentRequest>(HarnessJson.Options)
                        ?? throw new InvalidOperationException("Synthetic enrollment was missing.");
                    var tenant = Guid.NewGuid();
                    return Results.Json(new TenantEnrollmentResult
                    {
                        ClientId = enrollment.ClientId, TenantId = tenant, Name = enrollment.ClientName,
                        AccessToken = $"hht.{tenant:N}.{new string('a', 32)}"
                    }, HarnessJson.Options);
                });
                await world.app.Services.InitializeHarnessHubStorageAsync();
                await world.app.StartAsync();
                var addresses = world.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
                var https = new Uri(addresses.Single(a => a.StartsWith("https:", StringComparison.Ordinal)));
                world.tlsPort = https.Port;
                world.HttpAddress = addresses.Single(a => a.StartsWith("http:", StringComparison.Ordinal));
                world.Proxy = new ConnectProxy(https.Port);
                return world;
            }
            catch { await world.DisposeAsync(); throw; }
        }

        public RemoteServiceFactory Factory(DesktopConnectionOptions options) => new(options, TimeSpan.FromSeconds(5), root);

        public async Task AssertTlsReadyAsync()
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, tlsPort);
            using var tls = new System.Net.Security.SslStream(tcp.GetStream());
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            policy.CustomTrustStore.Add(root);
            await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = "hub.proxy.test", CertificateChainPolicy = policy
            });
        }

        public async ValueTask DisposeAsync()
        {
            if (Proxy is not null) await Proxy.DisposeAsync();
            if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
            leaf.Dispose();
            root.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Real bounded HTTP CONNECT proxy; upstream is always an isolated local test server.</summary>
    private sealed class ConnectProxy : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentBag<Task> connections = [];
        private readonly Task accepting;
        private readonly int upstreamPort;
        private int response;
        private readonly ConcurrentBag<TcpClient> sockets = [];
        public ConcurrentQueue<string> ConnectHeaders { get; } = new();
        public ConcurrentQueue<string> Terminations { get; } = new();
        public string Address { get; }

        public ConnectProxy(int upstreamPort, int response = 200)
        {
            this.upstreamPort = upstreamPort;
            this.response = response;
            listener.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
            accepting = AcceptAsync();
        }

        public void RejectFurtherConnections(int status)
        {
            Volatile.Write(ref response, status);
            foreach (var socket in sockets) socket.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                    connections.Add(HandleAsync(await listener.AcceptTcpClientAsync(stop.Token)));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }

        private async Task HandleAsync(TcpClient downstream)
        {
            sockets.Add(downstream);
            using (downstream)
            {
                try
                {
                    var stream = downstream.GetStream();
                    var bytes = new List<byte>();
                    var one = new byte[1];
                    while (bytes.Count < 16384)
                    {
                        if (await stream.ReadAsync(one, stop.Token) == 0) return;
                        bytes.Add(one[0]);
                        if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10) break;
                    }
                    var header = Encoding.ASCII.GetString(bytes.ToArray());
                    ConnectHeaders.Enqueue(header);
                    if (!header.StartsWith("CONNECT ", StringComparison.Ordinal)) return;
                    var status = Volatile.Read(ref response);
                    if (status == -1) { await Task.Delay(Timeout.Infinite, stop.Token); return; }
                    if (status != 200)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Test\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stop.Token);
                        return;
                    }
                    using var upstream = new TcpClient();
                    await upstream.ConnectAsync(IPAddress.Loopback, upstreamPort, stop.Token);
                    await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), stop.Token);
                    using var pumping = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    var a = stream.CopyToAsync(upstream.GetStream(), pumping.Token);
                    var b = upstream.GetStream().CopyToAsync(stream, pumping.Token);
                    var ended = await Task.WhenAny(a, b);
                    Terminations.Enqueue($"CONNECT {(ended == a ? "client-to-server" : "server-to-client")} {ended.Status} {FailureKind(ended.Exception)}");
                    pumping.Cancel();
                    try { await Task.WhenAll(a, b); } catch (OperationCanceledException) { }
                }
                catch (OperationCanceledException) { }
                catch (IOException exception) { Terminations.Enqueue("CONNECT I/O " + FailureKind(exception)); }
                catch (SocketException exception) { Terminations.Enqueue("CONNECT socket " + FailureKind(exception)); }
                catch (ObjectDisposedException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            await accepting;
            await Task.WhenAll(connections);
            stop.Dispose();
        }
    }
}
