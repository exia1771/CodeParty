using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Contracts.Desktop;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>Opt-in only: binds the first LAN interface to an isolated, synthetic loopback fixture.</summary>
internal static class WifiBridgeChecks
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Client = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static string Token(string prefix) => $"{prefix}.{Tenant:N}.{new string('x', 64)}";
    private static void Require(bool ok) { if (!ok) throw new InvalidOperationException("Wi-Fi check failed."); }

    // In-memory checks run with --server-connection-only and do not open a LAN listener.
    internal static void CheckDeviceChatRoutes()
    {
        const string chat = DesktopProtocol.Path + "/device-chat";
        bool Allowed(string method, string path = chat, string prefix = "hhd", int length = 0, string query = "")
        {
            var input = new DefaultHttpContext().Request;
            input.Method = method;
            input.Path = path;
            input.QueryString = new QueryString(query);
            input.ContentLength = length;
            input.ContentType = "application/json";
            input.Headers[DesktopProtocol.VersionHeader] = DesktopProtocol.Version;
            input.Headers[DesktopProtocol.ClientIdHeader] = Client.ToString();
            input.Headers.Authorization = "Bearer " + Token(prefix);
            input.Headers[DesktopProtocol.SessionHeader] = "untrusted";
            using var request = WifiBridge.MakeRequest(input, Tenant);
            if (request is null) return false;
            Require(request.Method.Method == method && request.RequestUri?.OriginalString == path &&
                request.Headers.Authorization?.Parameter == Token("hhd") &&
                !request.Headers.Contains(DesktopProtocol.SessionHeader) &&
                (request.Content?.Headers.ContentLength ?? 0) == length);
            return true;
        }
        Require(Allowed("GET") && Allowed("POST", length: 131072));
        Require(!Allowed("GET", length: 1) && !Allowed("GET", query: "?other=1") &&
            !Allowed("DELETE") && !Allowed("POST") && !Allowed("POST", length: 131073));
        Require(!Allowed("GET", prefix: "hht") && !Allowed("POST", prefix: "hhi", length: 1));
        Require(!Allowed("POST", $"{LinkedDevices.Path}/{Client}/chat-send/true", length: 1) &&
            !Allowed("POST", DesktopProtocol.Path + "/rpc/queries", length: 65537) &&
            !Allowed("POST", DesktopProtocol.Path + "/rpc/commands", length: 1));
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        var address = WifiBridge.Addresses().First();
        var temp = Directory.CreateTempSubdirectory("CodeParty-WifiTest-");
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseSockets().UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var fixture = builder.Build();
        fixture.Run(async http =>
        {
            var path = http.Request.Path.Value;
            var auth = http.Request.Headers.Authorization.ToString();
            if (http.Request.Headers.ContainsKey("X-Forwarded-Host")) { http.Response.StatusCode = 400; return; }
            if (path == "/api/v1/meta" && auth.Length == 0)
                await http.Response.WriteAsJsonAsync(new { data = new { protocol_support = new[] { "desktop/1", "tenant-gateway/1" }, application_version = "fixture" } });
            else if (path == LinkedDevices.Path + "/claim" && auth == "Bearer " + Token("hhi") &&
                http.Request.ContentLength > 0 && (await http.Request.ReadFromJsonAsync<DeviceClaim>())?.Name == "Synthetic")
                await http.Response.WriteAsJsonAsync(new { tenant_id = Tenant, client_id = Client, access_token = Token("hhd"),
                    code = "012345", expires_at = DateTimeOffset.UtcNow.AddSeconds(90) });
            else if (auth == "Bearer " + Token("hhd") && http.Request.Headers[DesktopProtocol.ClientIdHeader] == Client.ToString())
            {
                if (path == DesktopProtocol.Path + "/connection")
                    await http.Response.WriteAsJsonAsync(new { tenant_id = Tenant, meta = new { hub_instance_id = Tenant, entries = new { flat_message_timeline = true } } });
                else if (path == DesktopProtocol.Path + "/rpc/queries" && http.Request.ContentLength > 0)
                    await http.Response.WriteAsJsonAsync(new { projects = new object[] { } });
                else if (path == $"{DesktopProtocol.Path}/projects/{Tenant:D}/events" && http.Request.Query["after"] == "17")
                {
                    http.Response.ContentType = "text/event-stream";
                    await http.Response.WriteAsync(": connected\n\n");
                    await http.Response.Body.FlushAsync();
                    await Task.Delay(5000, http.RequestAborted);
                }
                else http.Response.StatusCode = 404;
            }
            else http.Response.StatusCode = 401;
        });
        await fixture.StartAsync();
        var endpoint = new ServerEndpoint(fixture.Urls.Single(), Token("hht"));
        var bridge = new WifiBridge(temp.FullName);
        try
        {
            await bridge.StartAsync(endpoint, address, CancellationToken.None);
            var certificate = bridge.CertificateDer!;
            await bridge.StopAsync();
            await bridge.StartAsync(endpoint, address, CancellationToken.None);
            Require(certificate == bridge.CertificateDer);
            using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certificate));
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            policy.CustomTrustStore.Add(cert);
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false, AllowAutoRedirect = false, SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy }
            }) { BaseAddress = new Uri(bridge.Url!), Timeout = TimeSpan.FromSeconds(8) };
            await client.GetStringAsync("/api/v1/meta");
            async Task Verify(string path, string credential, HttpStatusCode expected, bool post = false)
            {
                using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, path);
                request.Headers.Add(DesktopProtocol.VersionHeader, "1");
                request.Headers.Add(DesktopProtocol.ClientIdHeader, Client.ToString());
                request.Headers.Add("X-Forwarded-Host", "untrusted.example");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                if (post) request.Content = new StringContent("{\"name\":\"Synthetic\"}", System.Text.Encoding.UTF8, "application/json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                Require(response.StatusCode == expected);
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
                    Require(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2)) == ": connected");
                }
            }
            await Verify(LinkedDevices.Path + "/claim", Token("hhi"), HttpStatusCode.OK, true);
            await Verify(DesktopProtocol.Path + "/connection", Token("hhd"), HttpStatusCode.OK);
            await Verify(DesktopProtocol.Path + "/rpc/queries", Token("hhd"), HttpStatusCode.OK, true);
            await Verify(DesktopProtocol.Path + "/connection", Token("hht"), HttpStatusCode.Forbidden);
            await Verify(DesktopProtocol.Path + "/connection", Token("hhd").Replace('a','c'), HttpStatusCode.Forbidden);
            await Verify(LinkedDevices.Path + "/invitations", Token("hht"), HttpStatusCode.Forbidden, true);
            await Verify(DesktopProtocol.Path + "/rpc/commands", Token("hhd"), HttpStatusCode.Forbidden, true);
            await Verify($"{DesktopProtocol.Path}/projects/{Tenant:D}/events?after=17", Token("hhd"), HttpStatusCode.OK);
            Console.WriteLine("PASS: Wi-Fi TLS, restart, claim, read RPC, streaming and tenant/method restrictions");
            var index = Array.IndexOf(args, "--tablet-fixture");
            if (index >= 0)
            {
                // Only the public address and public certificate. No invitation or device credentials.
                var path = args[index + 1];
                await File.WriteAllLinesAsync(path, [bridge.Url!, certificate]);
                for (var i = 0; i < 180 && !File.Exists(path + ".done"); i++) await Task.Delay(500);
                File.Delete(path);
            }
        }
        finally
        {
            await bridge.StopAsync();
            await fixture.StopAsync();
            temp.Delete(true);
        }
        Require(bridge.Url is null && bridge.CertificateDer is null);
        return 0;
    }
}
