using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HarnessHub.Contracts.Desktop;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Client.Data.Connection;

/// <summary>Opt-in LAN transport for one local Hub. Never forwards the desktop identity.</summary>
internal sealed class WifiBridge(string directory)
{
    internal const int Port = 5647;
    private const int MaxChatBytes = 128 * 1024;
    private readonly SemaphoreSlim gate = new(1, 1);
    private WebApplication? server;
    private X509Certificate2? certificate;
    internal string? Address { get; private set; }
    internal string? Url => Address is null ? null : $"https://{Address}:{Port}";
    internal string? CertificateDer => certificate is null ? null : Convert.ToBase64String(certificate.RawData);

    internal static bool IsPrivateIPv4(string address) =>
        IPAddress.TryParse(address, out var ip) && ip.ToString() == address && IsPrivate(ip);

    private static bool IsPrivate(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    private static IEnumerable<UnicastIPAddressInformation> Interfaces() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
            .OrderByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .Select(n => n.GetIPProperties())
            .Where(n => n.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(n => n.UnicastAddresses)
            .Where(a => IsPrivate(a.Address) && a.PrefixLength is >= 8 and <= 30 &&
                a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred);

    internal static IReadOnlyList<string> Addresses()
    {
        try { return Interfaces().Select(a => a.Address.ToString()).Distinct().ToArray(); }
        catch (NetworkInformationException) { return []; }
    }

    internal async Task StartAsync(ServerEndpoint endpoint, string address, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (server is not null) throw new InvalidOperationException();
            var local = ServerEndpoint.NormalizeUrl(endpoint.ServerUrl);
            if (local is null || !ServerEndpoint.IsLoopbackServer(local) ||
                ServerEndpoint.TenantOf(endpoint.AccessToken) is not { } tenant)
                throw new InvalidOperationException();
            var upstream = new Uri(local);
            var selected = Interfaces().First(a => a.Address.ToString() == address);
            var ip = selected.Address;
            var subnet = new System.Net.IPNetwork(new IPAddress(ip.GetAddressBytes()
                .Zip(selected.IPv4Mask.GetAddressBytes(), (b, mask) => (byte)(b & mask)).ToArray()), selected.PrefixLength);
            var cert = await Task.Run(() => LoadCertificate(ip, upstream.Port, tenant), token);
            WebApplication? app = null;
            try
            {
                app = CreateServer(upstream, tenant, ip, subnet, cert);
                await app.StartAsync(token);
                token.ThrowIfCancellationRequested();
                certificate = cert;
                Address = address;
                server = app;
            }
            catch
            {
                if (app != null) await app.DisposeAsync();
                cert.Dispose();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    internal async Task StopAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (server is not { } active) return;
            server = null;
            Address = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await active.StopAsync(timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            finally
            {
                await active.DisposeAsync();
                certificate?.Dispose();
                certificate = null;
            }
        }
        finally { gate.Release(); }
    }

    // One key per user, endpoint, space and LAN address. Never install a system root.
    private X509Certificate2 LoadCertificate(IPAddress ip, int port, Guid tenant)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"wifi-{tenant:N}-{port}-{ip}.dpapi");
        if (File.Exists(path))
        {
            var protectedKey = TokenProtector.Unprotect(File.ReadAllText(path)) ?? throw new CryptographicException();
            var existing = Import(protectedKey);
            if (existing.HasPrivateKey && existing.NotAfter.ToUniversalTime() > DateTime.UtcNow &&
                existing.MatchesHostname(ip.ToString(), allowCommonName: false)) return existing;
            existing.Dispose();
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Code Party Wi-Fi", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(ip);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));
        var pkcs = Convert.ToBase64String(generated.Export(X509ContentType.Pfx));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, TokenProtector.Protect(pkcs));
        File.Move(temporary, path, true);
        return Import(pkcs);
    }

    private static X509Certificate2 Import(string pkcs) =>
        X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(pkcs), null, X509KeyStorageFlags.UserKeySet);

    private static WebApplication CreateServer(Uri hub, Guid tenant, IPAddress ip, System.Net.IPNetwork subnet,
        X509Certificate2 cert)
    {
        // No appsettings, environment URLs, cookies or redirects. Bind exactly the selected interface.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseSockets().UseKestrelCore().UseKestrelHttpsConfiguration().ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = MaxChatBytes;
            server.Limits.MaxConcurrentConnections = 48;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            server.Listen(ip, Port, listener =>
            {
                listener.Protocols = HttpProtocols.Http1AndHttp2;
                listener.UseHttps(cert);
            });
        });
        var app = builder.Build();
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        }) { BaseAddress = hub, Timeout = Timeout.InfiniteTimeSpan };
        app.Lifetime.ApplicationStopped.Register(client.Dispose);
        app.Run(async context =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Connection.RemoteIpAddress is not { } peer || !IsPrivate(peer) || !subnet.Contains(peer) ||
                context.Request.Host.Value != $"{ip}:{Port}" || context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = 403;
                return;
            }
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted, app.Lifetime.ApplicationStopping);
                using var request = MakeRequest(context.Request, tenant);
                if (request is null) { context.Response.StatusCode = 403; return; }
                stop.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                if ((int)response.StatusCode is >= 300 and < 400) { context.Response.StatusCode = 502; return; }
                var streaming = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
                if (streaming) stop.CancelAfter(Timeout.InfiniteTimeSpan);
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.ContentType = streaming ? "text/event-stream" : "application/json";
                await response.Content.CopyToAsync(context.Response.Body, stop.Token);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                if (context.Response.HasStarted) context.Abort();
                else context.Response.StatusCode = 502;
            }
        });
        return app;
    }

    // Rebuild the request from a closed allowlist. Never copy Host, forwarding,
    // tenant-worker identity or session headers from an untrusted network peer.
    internal static HttpRequestMessage? MakeRequest(HttpRequest input, Guid tenant)
    {
        var path = input.Path.Value ?? "";
        var get = HttpMethods.IsGet(input.Method);
        var post = HttpMethods.IsPost(input.Method);
        var claim = path == LinkedDevices.Path + "/claim" && post;
        var query = path == DesktopProtocol.Path + "/rpc/queries" && post;
        var deviceChat = path == DesktopProtocol.Path + "/device-chat" && (get || post);
        var stream = false;
        if (input.ContentLength > 0 && !post || input.Headers.ContainsKey("Transfer-Encoding")) return null;
        if (get && path == "/api/v1/meta" && !input.QueryString.HasValue && !input.Headers.ContainsKey("Authorization"))
            return new HttpRequestMessage(HttpMethod.Get, path);
        if (!query && !claim && !deviceChat && !(get && path == DesktopProtocol.Path + "/connection"))
        {
            if (!get || path.Split('/') is not ["", "desktop", "v1", "projects", var id, "events"] ||
                !Guid.TryParseExact(id, "D", out var project) || project == Guid.Empty ||
                input.Query.Count != 1 || !long.TryParse(input.Query["after"].ToString(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var after)) return null;
            path = $"/desktop/v1/projects/{project:D}/events?after={after.ToString(CultureInfo.InvariantCulture)}";
            stream = true;
        }
        if (!stream && input.QueryString.HasValue || input.Headers[DesktopProtocol.VersionHeader] != DesktopProtocol.Version ||
            !AuthenticationHeaderValue.TryParse(input.Headers.Authorization, out var auth) ||
            !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            !TenantProtocol.TryReadTenantId(auth.Parameter, claim ? LinkedDevices.InvitationPrefix : LinkedDevices.TokenPrefix,
                out var space) || space != tenant) return null;
        var limit = claim ? 4096 : deviceChat ? MaxChatBytes : 65536;
        if (post && (input.ContentLength is null or < 1 || input.ContentLength > limit ||
            !input.HasJsonContentType())) return null;
        var clientId = Guid.Empty;
        if (!claim && (!Guid.TryParseExact(input.Headers[DesktopProtocol.ClientIdHeader].ToString(), "D", out clientId)
            || clientId == Guid.Empty)) return null;

        var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, path);
        request.Headers.Authorization = auth;
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        if (!claim) request.Headers.Add(DesktopProtocol.ClientIdHeader, clientId.ToString("D"));
        foreach (var header in new[] { DesktopProtocol.FlatMessageTimelineHeader, DesktopProtocol.ConversationFeaturesHeader,
                     DesktopMessageReceipts.Header, DesktopMessageReceipts.EventCursorHeader })
            if (input.Headers[header] == "1") request.Headers.Add(header, "1");
        if (post)
        {
            request.Content = new StreamContent(input.Body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content.Headers.ContentLength = input.ContentLength;
        }
        return request;
    }
}
