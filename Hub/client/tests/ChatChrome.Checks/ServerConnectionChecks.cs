using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;

/// <summary>
/// 连接服务 page and connection generations (2026-11-08 server / client split), against small loopback fake
/// desktop servers (raw TCP, no URL ACL). Covers: address rule, DPAPI storage and launch defaults, 测试连接
/// not touching the live connection, unauthorized / offline states, and switching — a new factory per
/// generation, Switching before the old set is retired, calls bound to the generation they started on, and a
/// late failure from the old server not marking the new connection offline. Uses a temporary client
/// directory only; no user data, no real service.
/// </summary>
internal static class ServerConnectionChecks
{
    // Tenant tokens (hht.<tenant N>.<secret>) connect directly; anything else is an initialization token that enrolls.
    private static readonly Guid TenantA = Guid.NewGuid();
    private static readonly Guid TenantB = Guid.NewGuid();
    private static readonly string TokenA = TenantToken(TenantA, "fixed-secret-a");
    private static readonly string TokenB = TenantToken(TenantB, "fixed-secret-b");
    private const string InitToken = "fixed-initialization-token";

    // TenantProtocol requires a secret of at least 32 URL-safe characters.
    private static string TenantToken(Guid tenant, string secret) => $"hht.{tenant:N}.{secret.PadRight(40, 'x')}";

    public static void Run()
    {
        // Launch defaults from the developer's shell must not leak into these checks.
        Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
        Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        var originalLanguage = AppLocalization.Current.Choice;
        var originalSystemCulture = AppLocalization.Current.SystemCulture;
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-connection-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // These checks assert Chinese connection messages. Models with a fresh
            // preference directory follow the simulated system language, not the CI host.
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("zh-CN"));
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            CheckAddressRule();
            CheckPairingCode();
            WifiBridgeChecks.CheckDeviceChatRoutes();
            CheckStore(directory);
            CheckNotConfigured(Path.Combine(directory, "empty"));
            CheckStatesAndSwitching(Path.Combine(directory, "live"));
            CheckEnrollment(Path.Combine(directory, "enroll"));
            CheckProxyStore(Path.Combine(directory, "proxy-store"));
            CheckProxyProblemHoldsConnection(Path.Combine(directory, "proxy-problem"));
            CheckProxyChangeKeepsTenant(Path.Combine(directory, "proxy-change"));
            CheckEnrollmentKeepsProxy(Path.Combine(directory, "proxy-enroll"));
            CheckTransportFailures(Path.Combine(directory, "proxy-transport"));
            CheckEventStreamFailures(Path.Combine(directory, "event-stream"));
            CheckTestCancellation(Path.Combine(directory, "proxy-cancel"));
            CheckTrustedInitialization(Path.Combine(directory, "trusted-init"));
            CheckAddressChangeCredentialGuard(Path.Combine(directory, "address-change-guard"));
        }
        finally
        {
            AppLocalization.Current.SetSystemCultureForTesting(originalSystemCulture);
            AppLocalization.Current.Apply(originalLanguage);
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        Console.WriteLine("PASS: server connection address rule, DPAPI store, test/save/reconnect states and generation switching");
        Console.WriteLine("PASS: connection method (direct / HTTP proxy): legacy files, unreadable settings held, proxy kept through enrollment and proxy-only changes, 407/TLS held, draft test cancellation");
    }

    private static void CheckPairingCode()
    {
        const string address = "https://hub.example.test";
        Assert(LinkedDevicesPopup.CanInvite(address), "A remote HTTPS endpoint should support pairing.");
        foreach (var url in new[] { "http://192.168.1.2", "https://127.0.0.1", "https://[::1]", "https://localhost",
                     "https://user@hub.example.test", address + "/path", address + "?secret=x", address + "#x" })
            Assert(!LinkedDevicesPopup.CanInvite(url), "Unsafe or local-only pairing endpoint accepted.");
        var token = $"hhi.{TenantA:N}.{new string('b', 64)}";
        using var direct = JsonDocument.Parse(LinkedDevicesPopup.PairingPayload(address, token));
        Assert(direct.RootElement.GetProperty("version").GetInt32() == 1 &&
            direct.RootElement.EnumerateObject().Count() == 3 && !direct.RootElement.TryGetProperty("certificate_der", out _),
            "Direct HTTPS invitations must keep the original three-field format.");
        const string wifi = "https://192.168.1.2:5631";
        var certificate = Convert.ToBase64String(Enumerable.Repeat((byte)251, 420).ToArray());
        var payload = LinkedDevicesPopup.PairingPayload(wifi, token, certificate);
        using var paired = JsonDocument.Parse(payload);
        var root = paired.RootElement;
        Assert(root.EnumerateObject().Count() == 4 && root.GetProperty("version").GetInt32() == 2 &&
            root.GetProperty("server_url").GetString() == wifi && root.GetProperty("invitation_token").GetString() == token &&
            root.GetProperty("certificate_der").GetString() == certificate && payload.Contains(certificate, StringComparison.Ordinal),
            "Wi-Fi invitations require the exact address, invitation and compact public certificate.");
        var wifiCode = LinkedDevicesPopup.RenderCode(wifi, token, certificate);
        Assert(wifiCode.IsFrozen && wifiCode.PixelWidth == wifiCode.PixelHeight, "Wi-Fi QR rendering failed.");
        foreach (var invalid in new[] { (address, token), ("http://192.168.1.2", token), ("https://127.0.0.1", token), (wifi, TokenA) })
        {
            try { LinkedDevicesPopup.PairingPayload(invalid.Item1, invalid.Item2, certificate); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("Invalid Wi-Fi address or desktop token accepted.");
        }
        var code = LinkedDevicesPopup.RenderCode(address, token);
        var width = code.PixelWidth;
        var pixels = new byte[width * width];
        code.CopyPixels(pixels, width, 0);
        Assert(width == code.PixelHeight && code.IsFrozen && pixels.Contains((byte)0) &&
            pixels.All(p => p is 0 or 255), "QR code should be a frozen black-on-white matrix.");
        for (var y = 0; y < width; y++)
            for (var x = 0; x < width; x++)
                if (Math.Min(Math.Min(x, y), Math.Min(width - x - 1, width - y - 1)) < 4)
                    Assert(pixels[y * width + x] == 255, "QR quiet zone was lost.");
        try { LinkedDevicesPopup.RenderCode(address, TokenA); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("A desktop token could be embedded in a device code.");
    }

    private static void CheckAddressRule()
    {
        Assert(ServerEndpoint.NormalizeUrl(" http://127.0.0.1:5617/ ") == "http://127.0.0.1:5617", "loopback http with trailing slash is accepted and trimmed");
        Assert(ServerEndpoint.NormalizeUrl("http://localhost:5617") == "http://localhost:5617", "localhost is loopback");
        Assert(ServerEndpoint.NormalizeUrl("http://[::1]:5617") is not null, "IPv6 loopback is accepted");
        Assert(ServerEndpoint.NormalizeUrl("http://LOCALHOST.:5617") is not null, "localhost in any case with a trailing dot is loopback (Remote's rule)");
        Assert(ServerEndpoint.NormalizeUrl("http://[::ffff:127.0.0.1]:5617") is not null, "IPv4-mapped IPv6 loopback is accepted (Remote's rule)");
        Assert(ServerEndpoint.NormalizeUrl("http://192.168.1.10:5617") is null && ServerEndpoint.NormalizeUrl("http://localhost.example.test:5617") is null &&
               ServerEndpoint.NormalizeUrl("http://[::ffff:192.168.1.10]:5617") is null, "plain http to non-loopback hosts stays refused");
        Assert(ServerEndpoint.NormalizeUrl("https://hub.example.test") == "https://hub.example.test", "https remote is accepted");
        Assert(ServerEndpoint.NormalizeUrl("http://hub.example.test") is null, "plain http to a remote host is refused");
        Assert(ServerEndpoint.NormalizeUrl("http://127.0.0.1:5617/api") is null, "a path is refused");
        Assert(ServerEndpoint.NormalizeUrl("https://user:pw@hub.example.test") is null, "credentials in the URL are refused");
        Assert(ServerEndpoint.NormalizeUrl("https://hub.example.test/?a=1") is null, "a query is refused");
        Assert(ServerEndpoint.NormalizeUrl("https://hub.example.test/#x") is null, "a fragment is refused");
        Assert(ServerEndpoint.NormalizeUrl("ftp://127.0.0.1") is null && ServerEndpoint.NormalizeUrl("") is null, "other schemes / empty are refused");
    }

    private static void CheckStore(string root)
    {
        var directory = Path.Combine(root, "store");
        var store = new ServerConnectionStore(directory);
        Assert(store.Load() is null, "nothing saved and no launch defaults: not configured");

        // Launch defaults (development scripts) are the first default only.
        var tokenFile = Path.Combine(root, "desktop-access-token");
        File.WriteAllText(tokenFile, TokenA + "\r\n");
        Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, "http://127.0.0.1:6001/");
        Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, tokenFile);
        try
        {
            var bootstrap = store.Load();
            Assert(bootstrap == new ServerEndpoint("http://127.0.0.1:6001", TokenA), "launch defaults give the first endpoint (token trimmed)");

            Wait(store.SaveAsync(new ServerEndpoint("http://127.0.0.1:6002", TokenB)));
            var text = File.ReadAllText(store.FilePath);
            Assert(!text.Contains(TokenB, StringComparison.Ordinal) && !text.Contains(TokenA, StringComparison.Ordinal), "the saved file never holds the token in clear text");
            Assert(text.Contains("protected_token", StringComparison.Ordinal), "the token is saved as a protected blob");
            Assert(store.Load() is { ServerUrl: "http://127.0.0.1:6002" } reloaded && reloaded.AccessToken == TokenB && reloaded.TenantId == TenantB,
                "a saved connection wins over launch defaults, round-trips through DPAPI and knows its tenant");

            // The device identity is created once and reused (another store on the same directory sees the same id).
            var id = store.ClientId;
            Assert(id != Guid.Empty && new ServerConnectionStore(directory).ClientId == id, "the client id persists in the client directory");
            Assert(new ServerConnectionStore(Path.Combine(root, "other-client")).ClientId != id, "another client directory is another device");
            Assert(ServerEndpoint.TenantOf(TokenA) == TenantA && !ServerEndpoint.IsTenantToken(InitToken) && !ServerEndpoint.IsTenantToken("hht.notaguid.x") && !ServerEndpoint.IsTenantToken($"hht.{TenantA:N}.short-secret"),
                "tenant tokens are recognised by their hht.<tenant>.<secret> form only");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
        }

        // A damaged blob reads as "no token" (the page asks again) instead of failing start-up.
        File.WriteAllText(store.FilePath, "{\"server_url\":\"http://127.0.0.1:6003\",\"protected_token\":\"bm90LWEtZHBhcGktYmxvYg==\"}");
        Assert(store.Load() == new ServerEndpoint("http://127.0.0.1:6003", string.Empty), "an unreadable token blob keeps the address and drops the token");
    }

    private static void CheckNotConfigured(string directory)
    {
        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher);
        try
        {
            Assert(connection.State == ServerConnectionState.NotConfigured && connection.NeedsAttention, "no endpoint: not configured, needs attention");
            var failure = Catch(() => connection.Gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), CancellationToken.None));
            Assert(failure is ServerNotConnectedException, "a call without a server fails clearly instead of reaching a default address");
            Assert(UiError.From(failure!).Message.Contains("连接服务", StringComparison.Ordinal), "the error points at 全部设置 → 连接服务");

            // The window still opens: nothing loads, the setup card shows and 连接服务 is opened.
            var main = new MainWindowViewModel(connection, new AvatarStore(directory, connection), new AttachmentFiles(directory, connection));
            Wait(main.InitializeAsync());
            Assert(!main.IsLoading && main.ShowServerSetup && !main.ShowFirstRun, "offline start shows the server setup card, not 还没有群");
            Assert(main.AllSettings.IsServerCategory && main.IsAllSettingsOpen, "an unconfigured start opens 全部设置 → 连接服务");
            main.Shutdown();

            // Page validation never sends anything; page status text stays concise without redundant navigation.
            var page = new ServerConnectionViewModel(connection) { UrlDraft = "http://hub.example.test" };
            Assert(page.PageStatusText == "未连接服务" && !page.PageStatusText.Contains("全部设置", StringComparison.Ordinal),
                $"unconfigured page status text should be concise '未连接服务' (got '{page.PageStatusText}')");
            Assert(connection.StatusText.Contains("全部设置", StringComparison.Ordinal),
                "connection.StatusText for main window should keep navigation guidance");
            page.TestCommand.Execute(null);
            Assert(page.Error is { } urlError && urlError.Contains("https", StringComparison.Ordinal), "a remote http address is refused on the page");
            page.UrlDraft = "http://127.0.0.1:6010";
            page.TestCommand.Execute(null);
            Assert(page.Error?.StartsWith("请填写令牌", StringComparison.Ordinal) == true, "a missing token is refused on the page");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
        }
    }

    private static void CheckStatesAndSwitching(string directory)
    {
        using var serverA = new FakeDesktopServer(TokenA, Guid.NewGuid());
        using var serverB = new FakeDesktopServer(TokenB, Guid.NewGuid());
        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher);
        var page = new ServerConnectionViewModel(connection);
        var switches = new List<bool>();
        var connects = new List<bool>();
        connection.Switching += changed => switches.Add(changed);
        connection.Connected += changed => connects.Add(changed);
        try
        {
            // 测试连接 on a throwaway factory: success and refusal are reported, the live state is untouched.
            var ok = Wait(connection.TestAsync(new ServerEndpoint(serverA.Url, TokenA), CancellationToken.None));
            Assert(ok.Succeeded && ok.Message.Contains("连接成功", StringComparison.Ordinal), "测试连接 succeeds against a reachable server with the right token");
            var wrong = TenantToken(Guid.NewGuid(), "wrong-secret");
            var refused = Wait(connection.TestAsync(new ServerEndpoint(serverA.Url, wrong), CancellationToken.None));
            Assert(refused.State == ServerConnectionState.Unauthorized && !refused.Message.Contains("wrong-secret", StringComparison.Ordinal), "a wrong tenant token is reported as unauthorized without echoing it");
            var initial = Wait(connection.TestAsync(new ServerEndpoint(serverA.Url, InitToken), CancellationToken.None));
            Assert(initial.Succeeded && initial.Message.Contains("初始化令牌有效", StringComparison.Ordinal), "a valid initialization token is validated by the service");
            var badInitial = Wait(connection.TestAsync(new ServerEndpoint(serverA.Url, "wrong-initialization-token"), CancellationToken.None));
            Assert(badInitial.State == ServerConnectionState.Unauthorized && badInitial.Message.Contains("初始化令牌无效", StringComparison.Ordinal), "a wrong initialization token is reported");
            Assert(serverA.BootstrapCount == 2 && serverA.ProbeCount == 2 && serverA.EnrollCount == 0, "测试连接 only validates an initialization token: no probe, no enrollment");
            Assert(serverA.ClientIds.All(seen => seen == connection.ClientId.ToString("D")), "every request carries this computer's client id");
            Assert(connection.State == ServerConnectionState.NotConfigured && connection.Endpoint is null && switches.Count == 0, "测试连接 neither saves nor switches");

            // 保存并连接 → connected to A.
            page.UrlDraft = serverA.Url;
            page.TokenDraft = TokenA;
            page.SaveCommand.Execute(null);
            PumpUntil(() => connection.IsConnected && !page.IsBusy, "save and connect reaches A");
            var generationA = connection.Gateway.Generation;
            Assert(switches.SequenceEqual([true]) && connects.SequenceEqual([false]), "first save switches (another server) and connects once");
            Assert(page.TokenDraft.Length == 0 && page.HasSavedToken, "after saving the token draft is cleared and the token is kept saved");

            // A call started on A stays bound to A even when the user switches to B meanwhile.
            serverA.HoldRpc = true;
            var pending = connection.Gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), CancellationToken.None);
            PumpUntil(() => serverA.RpcCount == 1, "the held call reached A");

            page.UrlDraft = serverB.Url;
            page.TokenDraft = TokenB;
            page.SaveCommand.Execute(null);
            PumpUntil(() => connection.IsConnected && connection.Gateway.Generation != generationA && !page.IsBusy, "switch to B connects a new generation");
            Assert(switches.SequenceEqual([true, true]), "switching to another address announces a server change before retiring the old set");
            Assert(connection.Endpoint!.ServerUrl == serverB.Url && connection.Meta?.HubInstanceId == serverB.InstanceId, "the live connection is B");

            serverA.ReleaseHeld();
            var late = Catch(() => pending);
            Assert(late is not null, "the call started on A fails once its generation is retired");
            Pump(TimeSpan.FromMilliseconds(300));
            Assert(connection.State == ServerConnectionState.Connected, "a late failure from A does not mark B offline");
            Assert(serverB.RpcCount == 0, "the call started on A was never re-sent to B");

            // New calls go to B with B's token.
            serverB.HoldRpc = false;
            _ = Catch(() => connection.Gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), CancellationToken.None));
            Assert(serverB.RpcCount == 1 && serverA.RpcCount == 1, "a call after the switch goes to B only");

            // Same server, new token: still a new generation, announced as same-server.
            var generationB = connection.Gateway.Generation;
            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.IsConnected, "reconnect");
            Assert(connection.Gateway.Generation > generationB && switches[^1] == false, "重新连接 builds a new generation without a server-change reset");

            // Token refused → unauthorized, not retried.
            serverB.Token = "rotated-token";
            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.State == ServerConnectionState.Unauthorized, "rotated token is refused");
            Assert(connection.NeedsAttention && !connection.IsRetrying && connection.StatusText.Contains("租户令牌", StringComparison.Ordinal), "unauthorized needs attention and is not retried");
            Assert(page.PageStatusText == connection.StatusText, "PageStatusText must preserve real Unauthorized failure reason");
            var probes = serverB.ProbeCount;
            Pump(TimeSpan.FromSeconds(3));
            Assert(serverB.ProbeCount == probes, "an unauthorized connection does not keep probing");

            // Service goes away → offline and retried in the background.
            serverB.Token = TokenB;
            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.IsConnected, "fixed token connects again");
            serverB.Stop();
            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.State == ServerConnectionState.Offline, "a stopped service reads as offline");
            Assert(connection.IsRetrying && !connection.NeedsAttention, "offline is retried automatically");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
        }
    }

    /// <summary>
    /// One tenant per computer: an initialization token enrolls exactly once (the tenant token is saved, the
    /// initialization token is not), a restart reuses the tenant token without enrolling, a refused tenant token is
    /// reported and never triggers a new enrollment, an answer for another client id is refused and nothing is saved,
    /// and first-run launch defaults enroll automatically once. Enrollment itself is a fake (its HTTP route belongs to
    /// HarnessHub.Remote); the probes go to a loopback fake server that checks the tenant token and client id.
    /// </summary>
    private static void CheckEnrollment(string directory)
    {
        var tenant = Guid.NewGuid();
        var tenantToken = TenantToken(tenant, "fixed-enrolled-secret");
        using var server = new FakeDesktopServer(tenantToken, Guid.NewGuid());
        var enrollments = new List<(string Token, Guid ClientId, string Name)>();
        // Like the service: a client id is bound to the first enrollment key; the same id with another key is refused.
        var keys = new Dictionary<Guid, string>();
        Guid? answerClientId = null;
        TenantEnroller fake = (initial, clientId, name, key, _) =>
        {
            lock (enrollments) enrollments.Add((initial.AccessToken, clientId, name));
            if (initial.AccessToken != InitToken || key.Length < 43)
            {
                throw new HarnessHubBusinessException(BusinessErrorCodes.DesktopUnauthorized, "synthetic");
            }

            lock (keys)
            {
                if (keys.TryGetValue(clientId, out var bound) && bound != key)
                {
                    throw new HarnessHubBusinessException(BusinessErrorCodes.DesktopUnauthorized, "synthetic");
                }

                keys[clientId] = key;
            }

            return Task.FromResult(new TenantEnrollment(tenant, tenantToken, answerClientId ?? clientId, "合成电脑"));
        };

        // An answer for another computer is refused: nothing saved, still not configured.
        var refusing = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher, fake);
        try
        {
            answerClientId = Guid.NewGuid();
            var page = new ServerConnectionViewModel(refusing) { UrlDraft = server.Url, TokenDraft = InitToken };
            page.SaveCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "refused enrollment finishes");
            Assert(page.Error is { } mismatch && mismatch.Contains("不属于本机", StringComparison.Ordinal), "an enrollment answer for another client id is refused");
            Assert(!File.Exists(Path.Combine(directory, ServerConnectionStore.FileName)) && refusing.State == ServerConnectionState.NotConfigured,
                "nothing is saved when enrollment does not belong to this computer");

            // A wrong initialization token: explained, nothing saved.
            answerClientId = null;
            page.TokenDraft = "wrong-initialization-token";
            page.SaveCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "wrong initialization token finishes");
            Assert(page.Error is { } invalid && invalid.Contains("初始化令牌无效", StringComparison.Ordinal) && !File.Exists(Path.Combine(directory, ServerConnectionStore.FileName)),
                "a refused initialization token is explained and nothing is saved");
        }
        finally
        {
            Wait(refusing.DisposeAsync().AsTask());
        }

        enrollments.Clear();
        var first = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher, fake);
        Guid clientId;
        try
        {
            clientId = first.ClientId;
            var page = new ServerConnectionViewModel(first) { UrlDraft = server.Url, TokenDraft = InitToken };
            page.SaveCommand.Execute(null);
            PumpUntil(() => first.IsConnected, "first enrollment connects");
            Assert(enrollments.Count == 1 && enrollments[0].ClientId == clientId && enrollments[0].Name == ServerConnection.ClientName,
                "the first save enrolls exactly once with this computer's id and name");
            Assert(first.TenantId == tenant && page.TenantIdText == tenant.ToString("D") && page.TenantName == "合成电脑" && page.ClientIdText == clientId.ToString("D"),
                "the page shows this computer's id and tenant");
            var saved = new ServerConnectionStore(directory).Load();
            Assert(saved is { } s && s.AccessToken == tenantToken && s.TenantId == tenant && s.TenantName == "合成电脑", "the tenant token (not the initialization token) is saved");
        }
        finally
        {
            Wait(first.DisposeAsync().AsTask());
        }

        // Restart: same client id, the saved tenant token connects directly, no second enrollment.
        var restarted = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher, fake);
        try
        {
            Assert(restarted.ClientId == clientId, "a restart keeps the client id");
            restarted.Start();
            PumpUntil(() => restarted.IsConnected, "restart connects with the tenant token");
            Assert(enrollments.Count == 1, "a restart never enrolls again");
            Assert(server.ClientIds.All(seen => seen == clientId.ToString("D")), "probes carry this computer's client id");

            // The tenant token is refused later (revoked / bound elsewhere): reported, never replaced by a new enrollment.
            server.Token = TenantToken(tenant, "rotated");
            Wait(restarted.ReconnectAsync());
            PumpUntil(() => restarted.State == ServerConnectionState.Unauthorized, "a refused tenant token is unauthorized");
            Pump(TimeSpan.FromSeconds(1));
            Assert(enrollments.Count == 1 && restarted.State == ServerConnectionState.Unauthorized, "a failing tenant token does not trigger a new enrollment");
        }
        finally
        {
            Wait(restarted.DisposeAsync().AsTask());
        }

        // The enrollment key is a DPAPI blob only, never the key text, and survives restarts unchanged.
        var keyFile = Path.Combine(directory, ServerConnectionStore.EnrollmentKeyFileName);
        var keyText = new ServerConnectionStore(directory).EnrollmentKey;
        Assert(File.Exists(keyFile) && !File.ReadAllText(keyFile).Contains(keyText, StringComparison.Ordinal) && new ServerConnectionStore(directory).EnrollmentKey == keyText,
            "the enrollment key is stored DPAPI-protected and reused");
        Assert(Convert.FromBase64String(keyText.Replace('-', '+').Replace('_', '/') + "=").Length == 32, "the enrollment key has 32 random bytes");

        // Impersonation: another computer copies the public client id but has its own enrollment key → refused, nothing saved.
        var impostorDirectory = directory + "-impostor";
        Directory.CreateDirectory(impostorDirectory);
        File.Copy(Path.Combine(directory, ServerConnectionStore.ClientIdFileName), Path.Combine(impostorDirectory, ServerConnectionStore.ClientIdFileName));
        var impostor = new ServerConnection(new ServerConnectionStore(impostorDirectory), Dispatcher.CurrentDispatcher, fake);
        try
        {
            Assert(impostor.ClientId == clientId, "the impostor presents the same public client id");
            var page = new ServerConnectionViewModel(impostor) { UrlDraft = server.Url, TokenDraft = InitToken };
            page.SaveCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "impostor enrollment finishes");
            Assert(page.Error is { } refusedImpostor && refusedImpostor.Contains("注册被拒绝", StringComparison.Ordinal) && !impostor.IsConnected,
                "the same client id with a different enrollment key is refused");
            Assert(!File.Exists(Path.Combine(impostorDirectory, ServerConnectionStore.FileName)), "the impostor saves no tenant token");
        }
        finally
        {
            Wait(impostor.DisposeAsync().AsTask());
        }

        // The real computer (same id, its own key) re-enrolling gets its tenant back.
        var owner = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher, fake);
        try
        {
            server.Token = tenantToken;
            Wait(owner.SaveAndConnectAsync(new ServerEndpoint(server.Url, InitToken)));
            PumpUntil(() => owner.IsConnected, "the owner re-enrolls with its own key");
            Assert(owner.TenantId == tenant, "re-enrolling with the matching key returns the existing tenant");
        }
        finally
        {
            Wait(owner.DisposeAsync().AsTask());
        }

        // First run with launch defaults (development scripts): enrolls once automatically, then the saved tenant token wins.
        var launchDirectory = directory + "-launch";
        var tokenFile = Path.Combine(launchDirectory + "-token", "desktop-access-token");
        Directory.CreateDirectory(Path.GetDirectoryName(tokenFile)!);
        File.WriteAllText(tokenFile, InitToken);
        server.Token = tenantToken;
        enrollments.Clear();
        Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, server.Url);
        Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, tokenFile);
        try
        {
            var launched = new ServerConnection(new ServerConnectionStore(launchDirectory), Dispatcher.CurrentDispatcher, fake);
            try
            {
                launched.Start();
                PumpUntil(() => launched.IsConnected, "launch defaults enroll and connect");
                Assert(enrollments.Count == 1, "launch defaults enroll once");
            }
            finally
            {
                Wait(launched.DisposeAsync().AsTask());
            }

            var again = new ServerConnection(new ServerConnectionStore(launchDirectory), Dispatcher.CurrentDispatcher, fake);
            try
            {
                again.Start();
                PumpUntil(() => again.IsConnected, "second launch connects");
                Assert(enrollments.Count == 1, "the saved tenant token wins over launch defaults on later starts");
            }
            finally
            {
                Wait(again.DisposeAsync().AsTask());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
        }
    }

    // ---- Connection method (2026-11-08 Cloudflare Tunnel task: 直连 / HTTP 代理) ----
    // The real proxy path (CONNECT, 407, TLS) is HarnessHub.Remote's and covered by its network tests; these checks cover
    // the client's storage, mapping, generation and state rules. HTTP 代理 with a loopback server goes direct (Remote's
    // rule), which lets the fake loopback server stand in for a reachable service.

    private static readonly DesktopProxyOptions LocalProxy = new() { Mode = DesktopProxyMode.Http, Address = "http://127.0.0.1:7890" };

    private static string SavedJson(string serverUrl, string token, string extra) =>
        "{\"server_url\":" + JsonSerializer.Serialize(serverUrl) + ",\"protected_token\":" + JsonSerializer.Serialize(TokenProtector.Protect(token)) + extra + "}";

    private static void CheckProxyStore(string directory)
    {
        var store = new ServerConnectionStore(directory);
        Directory.CreateDirectory(directory);
        const string url = "http://127.0.0.1:6101";

        // A file written before the proxy option (no proxy fields at all) is direct.
        File.WriteAllText(store.FilePath, SavedJson(url, TokenA, ""));
        Assert(store.Load() is { HasProxyProblem: false, Proxy.Mode: DesktopProxyMode.Direct, Proxy.Address: null } legacy && legacy.AccessToken == TokenA && legacy.TenantId == TenantA,
            "a legacy connection.json without proxy fields reads as direct");

        // HTTP proxy round-trips normalized; the token is still only a DPAPI blob.
        var http = new ServerEndpoint("https://hub.example.test", TokenA) { Proxy = new DesktopProxyOptions { Mode = DesktopProxyMode.Http, Address = " http://proxy.example.test:8080/ " } };
        Wait(store.SaveAsync(http));
        var text = File.ReadAllText(store.FilePath);
        using (var document = JsonDocument.Parse(text))
        {
            Assert(document.RootElement.GetProperty("proxy_mode").GetString() == ServerConnectionStore.HttpMode &&
                   document.RootElement.GetProperty("proxy_address").GetString() == "http://proxy.example.test:8080",
                "HTTP proxy is saved as proxy_mode \"http\" with the normalized address");
        }

        Assert(!text.Contains(TokenA, StringComparison.Ordinal), "saving a proxy never writes the token in clear text");
        Assert(store.Load() is { HasProxyProblem: false } reloaded && reloaded.Proxy == new DesktopProxyOptions { Mode = DesktopProxyMode.Http, Address = "http://proxy.example.test:8080" } &&
               reloaded.ServerUrl == "https://hub.example.test" && reloaded.TenantId == TenantA,
            "a saved HTTP proxy reloads with the same address, server and tenant");

        // Direct drops a left-over address.
        Wait(store.SaveAsync(new ServerEndpoint(url, TokenA) { Proxy = new DesktopProxyOptions { Mode = DesktopProxyMode.Direct, Address = "http://127.0.0.1:7890" } }));
        using (var document = JsonDocument.Parse(File.ReadAllText(store.FilePath)))
        {
            Assert(document.RootElement.GetProperty("proxy_mode").GetString() == ServerConnectionStore.DirectMode &&
                   document.RootElement.GetProperty("proxy_address").ValueKind == JsonValueKind.Null,
                "direct is saved as proxy_mode \"direct\" with proxy_address null");
        }

        File.WriteAllText(store.FilePath, SavedJson(url, TokenA, ",\"proxy_mode\":\"direct\",\"proxy_address\":\"http://127.0.0.1:7890\""));
        Assert(store.Load() is { HasProxyProblem: false, Proxy.Mode: DesktopProxyMode.Direct, Proxy.Address: null }, "a left-over address under direct is ignored");

        // Unreadable settings are visible problems that keep address, token and tenant — and never fall back to launch defaults.
        var tokenFile = Path.Combine(directory, "launch-token");
        File.WriteAllText(tokenFile, TokenB);
        Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, "http://127.0.0.1:6199");
        Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, tokenFile);
        try
        {
            foreach (var (extra, what) in new[]
                     {
                         (",\"proxy_mode\":\"socks\"", "an unknown mode"),
                         (",\"proxy_mode\":null,\"proxy_address\":null", "explicit null mode and address (present fields, not a legacy file)"),
                         (",\"proxy_mode\":null", "an explicit null mode"),
                         (",\"proxy_address\":null", "an explicit null address without a mode"),
                         (",\"proxy_mode\":1", "a mode of the wrong type"),
                         (",\"proxy_address\":\"http://127.0.0.1:7890\"", "an address without a mode"),
                         (",\"proxy_mode\":\"http\",\"proxy_address\":\"http://user:pw@proxy.example.test:8080\"", "an HTTP proxy address with credentials"),
                         (",\"proxy_mode\":\"http\",\"proxy_address\":\"http://proxy.example.test\"", "an HTTP proxy address without a port"),
                         (",\"proxy_mode\":\"http\"", "HTTP without an address")
                     })
            {
                File.WriteAllText(store.FilePath, SavedJson(url, TokenA, extra));
                Assert(store.Load() is { HasProxyProblem: true, ServerUrl: url } problem && problem.AccessToken == TokenA && problem.TenantId == TenantA,
                    what + " is a visible proxy problem that keeps the address, token and tenant (no launch-default fallback)");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
        }

        File.WriteAllText(store.FilePath, SavedJson(url, TokenA, ",\"proxy_mode\":\"http\",\"proxy_address\":\"http://proxy.example.test\""));
        Assert(store.Load() is { HasProxyProblem: true, Proxy: { Mode: DesktopProxyMode.Http, Address: "http://proxy.example.test" } },
            "an invalid HTTP proxy address is kept as typed so the page can show it for correction");

        var refused = store.SaveAsync(new ServerEndpoint(url, TokenA) { HasProxyProblem = true });
        PumpUntil(() => refused.IsCompleted, "saving a problem endpoint completes");
        Assert(refused.IsFaulted, "an endpoint with an unusable proxy setting is never saved");

        // The single options mapping carries the proxy and refuses a problem endpoint.
        var id = Guid.NewGuid();
        var mapped = ServerConnection.Options(new ServerEndpoint(url, TokenA) { Proxy = LocalProxy }, id);
        Assert(mapped.Proxy == LocalProxy && mapped.ClientId == id && mapped.ServerUrl == url, "Options maps the proxy with the address and client id");
        Assert(Catch(() => Task.FromResult(ServerConnection.Options(new ServerEndpoint(url, TokenA) { HasProxyProblem = true }, id))) is InvalidOperationException,
            "Options refuses an endpoint whose proxy setting is unusable instead of mapping it to direct");
    }

    /// <summary>An unreadable saved proxy setting holds the connection: nothing is sent (not even directly) until the user chooses again.</summary>
    private static void CheckProxyProblemHoldsConnection(string directory)
    {
        using var server = new FakeDesktopServer(TokenA, Guid.NewGuid());
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ServerConnectionStore.FileName), SavedJson(server.Url, TokenA, ",\"proxy_mode\":\"socks\""));
        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher);
        try
        {
            Assert(connection.State == ServerConnectionState.ConnectionBlocked && connection.NeedsAttention && !connection.IsRetrying,
                "an unreadable proxy setting starts blocked: needs attention, not retried");
            Assert(connection.StatusText.Contains("不会改为直连", StringComparison.Ordinal) && connection.LastError == connection.StatusText && !connection.StatusText.Contains(TokenA, StringComparison.Ordinal),
                "the status says the connection is held and will not go direct");
            Assert(connection.ErrorDetail is null, "the held reason is not repeated under the status line");
            Assert(connection.TenantId == TenantA && connection.Endpoint!.AccessToken == TokenA, "the tenant and token are kept");

            connection.Start();
            Wait(connection.ReconnectAsync());
            Pump(TimeSpan.FromMilliseconds(500));
            Assert(server.ProbeCount == 0 && server.RpcCount == 0 && connection.State == ServerConnectionState.ConnectionBlocked,
                "start and 重新连接 send nothing while the proxy setting is unusable");
            Assert(Catch(() => connection.Gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), CancellationToken.None)) is ServerNotConnectedException,
                "a call while held fails clearly instead of reaching the server directly");

            var main = new MainWindowViewModel(connection, new AvatarStore(directory, connection), new AttachmentFiles(directory, connection));
            Wait(main.InitializeAsync());
            Assert(main.AllSettings.IsProxyCategory && main.IsAllSettingsOpen, "a held start opens 全部设置 → 代理");
            main.Shutdown();

            var page = new ServerConnectionViewModel(connection);
            page.Open();
            Assert(page.PageStatusText == connection.StatusText && page.PageStatusText.Contains("不会改为直连", StringComparison.Ordinal),
                "PageStatusText must preserve real ConnectionBlocked failure reason");
            Assert(page.ProxyModeDraft is null && !page.IsDirectProxy && !page.IsHttpProxy && page.HasProxyProblem, "an unknown saved mode selects neither method");
            Assert(page.Error == ServerConnectionStore.ProxyProblemText && page.PageError is null && !page.ReconnectCommand.CanExecute(null), "the page explains the problem and 重新连接 is unavailable");
            page.SaveCommand.Execute(null);
            Assert(page.Error?.StartsWith("请选择连接方式", StringComparison.Ordinal) == true && server.ProbeCount == 0, "saving without choosing a method is refused on the page");

            page.IsDirectProxy = true;
            page.SaveCommand.Execute(null);
            PumpUntil(() => connection.IsConnected, "choosing 直连 again connects");
            Assert(connection.TenantId == TenantA && connection.Endpoint is { HasProxyProblem: false, Proxy.Mode: DesktopProxyMode.Direct } && !page.HasProxyProblem,
                "the explicit choice clears the problem and keeps the tenant");
            Assert(new ServerConnectionStore(directory).Load() is { HasProxyProblem: false, Proxy.Mode: DesktopProxyMode.Direct } saved && saved.TenantId == TenantA,
                "the explicit choice is saved");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
        }
    }

    /// <summary>Changing only the proxy rebuilds the generation but keeps the server, tenant, token, client id and the views' content.</summary>
    private static void CheckProxyChangeKeepsTenant(string directory)
    {
        using var server = new FakeDesktopServer(TokenA, Guid.NewGuid());
        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher);
        var page = new ServerConnectionViewModel(connection);
        var switches = new List<bool>();
        connection.Switching += changed => switches.Add(changed);
        try
        {
            Assert(page.IsDirectProxy && !page.IsHttpProxy, "a new page defaults to 直连");
            page.UrlDraft = server.Url;
            page.TokenDraft = TokenA;
            page.SaveCommand.Execute(null);
            PumpUntil(() => connection.IsConnected && !page.IsBusy, "direct save connects");
            Assert(connection.RouteText == "连接方式：直连", "the status area names the route");
            var generation = connection.Gateway.Generation;
            var clientId = connection.ClientId;

            page.IsHttpProxy = true;
            page.ProxyAddressDraft = "http://proxy.example.test";
            page.SaveCommand.Execute(null);
            Assert(page.Error?.StartsWith("代理地址不可用", StringComparison.Ordinal) == true && connection.Gateway.Generation == generation,
                "a proxy address without a port is refused on the page and nothing switches");
            page.ProxyAddressDraft = "http://user:pw@127.0.0.1:7890";
            page.TestCommand.Execute(null);
            Assert(page.Error is { } credentialError && credentialError.StartsWith("代理地址不可用", StringComparison.Ordinal) && !credentialError.Contains("pw", StringComparison.Ordinal),
                "a proxy address with credentials is refused without echoing them");

            page.ProxyAddressDraft = " http://127.0.0.1:7890/ ";
            Assert(page.ShowProxyBypassNote, "HTTP 代理 for a local server shows that it always goes direct");
            page.SaveCommand.Execute(null);
            PumpUntil(() => connection.IsConnected && connection.Gateway.Generation != generation && !page.IsBusy, "a proxy-only change connects a new generation");
            Assert(switches.SequenceEqual([true, false]), "a proxy-only change is announced as the same server, so views keep their content");
            Assert(connection.TenantId == TenantA && connection.Endpoint!.AccessToken == TokenA && connection.ClientId == clientId && page.HasSavedToken,
                "a proxy-only change keeps the tenant, token and client id (no new enrollment)");
            Assert(connection.Endpoint!.Proxy == LocalProxy, "the saved proxy address is normalized");
            Assert(connection.RouteText!.Contains("始终直连", StringComparison.Ordinal), "the route text says a local server bypasses the proxy");
            Assert(new ServerConnectionStore(directory).Load() is { HasProxyProblem: false } saved && saved.Proxy == LocalProxy && saved.AccessToken == TokenA && saved.TenantId == TenantA,
                "the proxy is saved with the same tenant");

            page.IsDirectProxy = true;
            page.Open();
            Assert(page.IsHttpProxy && page.ProxyAddressDraft == LocalProxy.Address && page.Error is null, "reopening the page shows the saved method and address");

            page.IsDirectProxy = true;
            Assert(page.ProxyAddressDraft == LocalProxy.Address && !page.ShowProxyBypassNote, "switching to 直连 keeps the typed address in the draft");
            generation = connection.Gateway.Generation;
            page.SaveCommand.Execute(null);
            PumpUntil(() => connection.IsConnected && connection.Gateway.Generation != generation && !page.IsBusy, "back to direct connects");
            Assert(connection.Endpoint!.Proxy == new DesktopProxyOptions() && connection.TenantId == TenantA && switches[^1] == false,
                "back to direct saves no address and keeps the tenant");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
        }
    }

    /// <summary>Enrollment goes through the chosen proxy and its result keeps it (the identity is replaced, the transport is not).</summary>
    private static void CheckEnrollmentKeepsProxy(string directory)
    {
        var tenant = Guid.NewGuid();
        var tenantToken = TenantToken(tenant, "fixed-proxy-enrolled-secret");
        using var server = new FakeDesktopServer(tenantToken, Guid.NewGuid());
        DesktopProxyOptions? seen = null;
        TenantEnroller fake = (initial, clientId, _, _, _) =>
        {
            seen = initial.Proxy;
            return Task.FromResult(new TenantEnrollment(tenant, tenantToken, clientId, "合成电脑"));
        };

        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher, fake);
        try
        {
            var page = new ServerConnectionViewModel(connection) { UrlDraft = server.Url, TokenDraft = InitToken, IsHttpProxy = true, ProxyAddressDraft = LocalProxy.Address! };
            page.SaveCommand.Execute(null);
            PumpUntil(() => connection.IsConnected, "enrollment with HTTP 代理 connects");
            Assert(seen == LocalProxy, "enrollment receives the chosen proxy");
            Assert(connection.Endpoint is { } enrolled && enrolled.Proxy == LocalProxy && connection.TenantId == tenant && enrolled.AccessToken == tenantToken,
                "the enrollment result keeps the proxy alongside the new tenant token");
            Assert(new ServerConnectionStore(directory).Load() is { } saved && saved.Proxy == LocalProxy && saved.TenantId == tenant,
                "the enrolled endpoint is saved with its proxy");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
        }

        // A proxy that wants authentication during enrollment is explained as the proxy, never as a bad initialization token.
        TenantEnroller refusing = (_, _, _, _, _) =>
            throw new DesktopTransportException(DesktopTransportError.ProxyAuthenticationRequired, usesProxy: true, retryable: false, HttpStatusCode.ProxyAuthenticationRequired);
        var refusedDirectory = directory + "-407";
        var refused = new ServerConnection(new ServerConnectionStore(refusedDirectory), Dispatcher.CurrentDispatcher, refusing);
        try
        {
            var page = new ServerConnectionViewModel(refused) { UrlDraft = "https://hub.example.test", TokenDraft = InitToken, IsHttpProxy = true, ProxyAddressDraft = LocalProxy.Address! };
            page.SaveCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "enrollment through a 407 proxy finishes");
            Assert(page.Error is { } message && message.Contains("407", StringComparison.Ordinal) && !message.Contains("初始化令牌无效", StringComparison.Ordinal) && !message.Contains(InitToken, StringComparison.Ordinal),
                "a 407 during enrollment names the proxy, not the initialization token");
            Assert(!File.Exists(Path.Combine(refusedDirectory, ServerConnectionStore.FileName)) && refused.State == ServerConnectionState.NotConfigured,
                "nothing is saved when enrollment fails at the proxy");
        }
        finally
        {
            Wait(refused.DisposeAsync().AsTask());
        }
    }

    /// <summary>
    /// Transport failures on the live generation (as RPC / SSE / files / lease renewal report them through Observe): 407,
    /// TLS and a refused tunnel are held without retrying and never read as the tenant's Unauthorized; a timeout is retried;
    /// a failure from a retired generation is ignored.
    /// </summary>
    private static void CheckTransportFailures(string directory)
    {
        using var server = new FakeDesktopServer(TokenA, Guid.NewGuid());
        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher);
        try
        {
            Wait(connection.SaveAndConnectAsync(new ServerEndpoint(server.Url, TokenA)));
            PumpUntil(() => connection.IsConnected, "connected before transport failures");
            var switchCount = 0;
            connection.Switching += _ => switchCount++;

            // A held state retires its generation (factory disposed: no lease renewal, no stream reconnects), keeps the
            // endpoint and tenant, announces no switch, and gateway calls send nothing until 重新连接 / 保存并连接.
            void AssertRetired(string what, int switchesBefore)
            {
                Assert(connection.CurrentSet is null && connection.Gateway.Generation == 0, what + ": the held generation is retired");
                Assert(switchCount == switchesBefore, what + ": holding announces no server switch (views keep their content)");
                Assert(connection.Endpoint is { AccessToken: var token } && token == TokenA && connection.TenantId == TenantA, what + ": endpoint and tenant are kept");
                var rpcs = server.RpcCount;
                Assert(Catch(() => connection.Gateway.QueryAsync((queries, cancellation) => queries.GetProjectsAsync(cancellation), CancellationToken.None)) is ServerNotConnectedException &&
                       server.RpcCount == rpcs, what + ": gateway calls fail locally and send nothing");
            }

            var switches = switchCount;
            connection.Observe(new DesktopTransportException(DesktopTransportError.ProxyAuthenticationRequired, usesProxy: true, retryable: false, HttpStatusCode.ProxyAuthenticationRequired), connection.CurrentSet!);
            PumpUntil(() => connection.State == ServerConnectionState.ConnectionBlocked, "407 blocks the connection");
            AssertRetired("407", switches);
            Assert(connection.NeedsAttention && !connection.IsRetrying && connection.LastError!.Contains("407", StringComparison.Ordinal) &&
                   !connection.LastError.Contains("租户令牌被拒绝", StringComparison.Ordinal) && !connection.LastError.Contains(TokenA, StringComparison.Ordinal),
                "407 needs attention, is not retried and is not reported as a refused tenant token");
            var probes = server.ProbeCount;
            Pump(TimeSpan.FromSeconds(3));
            Assert(server.ProbeCount == probes && connection.State == ServerConnectionState.ConnectionBlocked, "a 407 connection does not keep probing");
            Assert(connection.Endpoint!.AccessToken == TokenA && connection.TenantId == TenantA, "a proxy failure never touches the tenant token");

            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.IsConnected, "重新连接 recovers after 407");

            // A late failure attributed to a retired generation does not mark the new one.
            var retired = connection.CurrentSet!;
            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.IsConnected && !ReferenceEquals(connection.CurrentSet, retired), "a new generation after reconnect");
            connection.Observe(new DesktopTransportException(DesktopTransportError.TlsFailure, usesProxy: false, retryable: false), retired);
            Pump(TimeSpan.FromMilliseconds(300));
            Assert(connection.State == ServerConnectionState.Connected, "a TLS failure from a retired generation is ignored");

            switches = switchCount;
            connection.Observe(new DesktopTransportException(DesktopTransportError.TlsFailure, usesProxy: false, retryable: false), connection.CurrentSet!);
            PumpUntil(() => connection.State == ServerConnectionState.ConnectionBlocked, "TLS failure blocks the connection");
            AssertRetired("TLS", switches);
            Assert(connection.LastError!.Contains("证书", StringComparison.Ordinal) && !connection.IsRetrying, "a TLS failure explains the certificate and is not retried");
            probes = server.ProbeCount;
            Pump(TimeSpan.FromSeconds(3));
            Assert(server.ProbeCount == probes, "a TLS failure does not keep probing");

            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.IsConnected, "重新连接 recovers after TLS");
            switches = switchCount;
            connection.Observe(new DesktopTransportException(DesktopTransportError.ProxyTunnelFailed, usesProxy: true, retryable: false, HttpStatusCode.Forbidden), connection.CurrentSet!);
            PumpUntil(() => connection.State == ServerConnectionState.ConnectionBlocked, "a refused tunnel blocks the connection");
            AssertRetired("refused tunnel", switches);
            Assert(connection.LastError!.Contains("403", StringComparison.Ordinal) && !connection.LastError.Contains("407", StringComparison.Ordinal),
                "a refused tunnel shows its status and is not called an authentication failure");

            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.IsConnected, "重新连接 recovers after a refused tunnel");
            connection.Observe(new DesktopTransportException(DesktopTransportError.Timeout, usesProxy: true, retryable: true), connection.CurrentSet!);
            PumpUntil(() => connection.State == ServerConnectionState.Offline, "a timeout reads as offline");
            Assert(connection.IsRetrying && connection.LastError!.Contains("超时", StringComparison.Ordinal), "a timeout is retried and says so");
            Assert(connection.ErrorDetail?.Contains("超时", StringComparison.Ordinal) == true && connection.StatusText.Contains("秒后重试", StringComparison.Ordinal),
                "while retrying the status line counts down and the reason stays visible underneath");

            // While offline (retry pending), the event stream / lease renewal reports 407: the retry stops, nothing is
            // probed any more and a late retry cannot turn the held state back into Connected.
            switches = switchCount;
            connection.Observe(new DesktopTransportException(DesktopTransportError.ProxyAuthenticationRequired, usesProxy: true, retryable: false, HttpStatusCode.ProxyAuthenticationRequired), connection.CurrentSet!);
            PumpUntil(() => connection.State == ServerConnectionState.ConnectionBlocked, "407 while offline blocks the connection");
            AssertRetired("407 while offline", switches);
            probes = server.ProbeCount;
            Pump(TimeSpan.FromSeconds(4));
            Assert(server.ProbeCount == probes && connection.State == ServerConnectionState.ConnectionBlocked && !connection.IsRetrying,
                "after offline → blocked the pending retry no longer probes or reconnects");

            // A timeout on its own is retried and recovers.
            Wait(connection.ReconnectAsync());
            PumpUntil(() => connection.IsConnected, "重新连接 recovers after 407 while offline");
            connection.Observe(new DesktopTransportException(DesktopTransportError.Timeout, usesProxy: true, retryable: true), connection.CurrentSet!);
            PumpUntil(() => connection.State == ServerConnectionState.Offline, "a second timeout reads as offline");
            PumpUntil(() => connection.IsConnected, "the retried probe recovers after a timeout");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
        }
    }

    private static void CheckEventStreamFailures(string directory)
    {
        using var server = new FakeDesktopServer(TokenA, Guid.NewGuid());
        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher);
        try
        {
            Wait(connection.SaveAndConnectAsync(new ServerEndpoint(server.Url, TokenA)));
            Assert(connection.IsConnected, "connected before opening event streams");
            var set = connection.CurrentSet;
            var meta = connection.Meta;
            var reconnects = 0;
            var offline = 0;
            connection.Connected += _ => reconnects++;
            connection.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(ServerConnection.State) && connection.State == ServerConnectionState.Offline) offline++;
            };

            var probes = server.ProbeCount;
            var errors = Wait(Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ReadEndedStreamAsync())));
            Assert(errors.All(code => code == BusinessErrorCodes.ServiceUnreachable), "the stream still fails for its project to retry");
            PumpUntil(() => !ReferenceEquals(connection.Meta, meta), "the isolated stream failures trigger a healthy tenant probe");
            Assert(connection.IsConnected && ReferenceEquals(connection.CurrentSet, set) && offline == 0 && reconnects == 0,
                "a healthy confirmation keeps the current connection and does not restart the desktop's live views");
            Assert(server.ProbeCount == probes + 1, "concurrent stream failures share one confirmation probe");

            server.Token = TokenB;
            Assert(Wait(ReadEndedStreamAsync()) == BusinessErrorCodes.DesktopUnauthorized, "project stream exposes rejected credentials");
            PumpUntil(() => connection.State == ServerConnectionState.Unauthorized, "stream authentication failure changes global state immediately");
            Assert(server.ProbeCount == probes + 1, "stream authentication failure does not require another probe");

            server.Token = TokenA;
            Wait(connection.ReconnectAsync());
            server.FailProbe = true;
            Assert(Wait(ReadEndedStreamAsync()) == BusinessErrorCodes.ServiceUnreachable, "a closed stream can also accompany a real outage");
            PumpUntil(() => connection.IsRetrying, "a failed confirmation probe starts global retry");
            Assert(offline == 1 && connection.StatusText.Contains("2 秒后重试", StringComparison.Ordinal),
                "confirmed unavailability retains the normal retry countdown");
            server.FailProbe = false;
            PumpUntil(() => connection.IsConnected, "global retry recovers after the service returns");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
        }

        async Task<string?> ReadEndedStreamAsync()
        {
            try
            {
                await using var stream = connection.Gateway.Events.ReadAsync(Guid.NewGuid(), 0).GetAsyncEnumerator();
                await stream.MoveNextAsync();
                return null;
            }
            catch (HarnessHubBusinessException exception)
            {
                return exception.Code;
            }
        }
    }

    /// <summary>A running 测试连接 is abandoned quietly when the page closes or the draft changes; a test never saves.</summary>
    private static void CheckTestCancellation(string directory)
    {
        // Accepts connections (OS backlog) and never answers.
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";
        var connection = new ServerConnection(new ServerConnectionStore(directory), Dispatcher.CurrentDispatcher);
        try
        {
            var page = new ServerConnectionViewModel(connection) { UrlDraft = url, TokenDraft = TokenA };
            page.TestCommand.Execute(null);
            Assert(page.IsBusy, "the test is running");
            page.Close();
            PumpUntil(() => !page.IsBusy, "closing the page abandons the test");
            Assert(page.TestResult is null && page.Error is null, "an abandoned test reports nothing");

            page.TestCommand.Execute(null);
            Assert(page.IsBusy, "the second test is running");
            page.IsHttpProxy = true;
            PumpUntil(() => !page.IsBusy, "editing the draft abandons the running test");
            Assert(page.TestResult is null && page.Error is null, "a test abandoned by an edit reports nothing");
            Assert(connection.State == ServerConnectionState.NotConfigured && connection.Endpoint is null &&
                   !File.Exists(Path.Combine(directory, ServerConnectionStore.FileName)), "测试连接 never saves or switches");
        }
        finally
        {
            Wait(connection.DisposeAsync().AsTask());
            silent.Stop();
        }
    }

    /// <summary>
    /// 初始化 button (Scheme A): fills only the draft token from HARNESSHUB_DESKTOP_TOKEN_FILE bound to its normalized
    /// target URL (or default loopback endpoint when URL is omitted), or lets ordinary portable runs pick an authorized
    /// local token file. Preserves existing tenant credentials, URL and user input on mismatch/cancel/error; never probes
    /// server data directories, never auto-enrolls, and never echoes tokens in notices or errors.
    /// </summary>
    private static void CheckTrustedInitialization(string directory)
    {
        Directory.CreateDirectory(directory);
        var validTokenFile = Path.Combine(directory, "synthetic-desktop-access-token");
        File.WriteAllText(validTokenFile, "  " + InitToken + "\r\n");

        var tenant = Guid.NewGuid();
        var tenantToken = TenantToken(tenant, "init-enrolled-secret");
        using var server = new FakeDesktopServer(tenantToken, Guid.NewGuid());
        var enrollments = 0;
        TenantEnroller fakeEnroll = (initial, clientId, name, key, _) =>
        {
            enrollments++;
            if (initial.AccessToken != InitToken)
            {
                throw new HarnessHubBusinessException(BusinessErrorCodes.DesktopUnauthorized, "synthetic");
            }

            return Task.FromResult(new TenantEnrollment(tenant, tenantToken, clientId, "合成初始化设备"));
        };

        var clientDir = Path.Combine(directory, "client-configured");
        var connection = new ServerConnection(new ServerConnectionStore(clientDir), Dispatcher.CurrentDispatcher, fakeEnroll);
        try
        {
            var page = new ServerConnectionViewModel(connection);
            var filledEvents = new List<string>();
            page.TokenFilled += filledEvents.Add;

            // 1. Explicit HARNESSHUB_SERVER_URL + HARNESSHUB_DESKTOP_TOKEN_FILE: binds to normalized URL.
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, server.Url.ToUpperInvariant() + "/");
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, validTokenFile);
            try
            {
                page.UrlDraft = server.Url + "/";
                page.InitializeCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "configured init finishes");
                Assert(page.TokenDraft == InitToken && filledEvents.Count == 1 && filledEvents[0] == InitToken,
                    "configured source matching normalized URL did not fill draft token");
                Assert(page.InitSucceeded && page.InitNotice is { Length: > 0 } && !page.InitNotice.Contains(InitToken, StringComparison.Ordinal),
                    "initialization notice missing or echoed the token");
                Assert(page.Error is null && enrollments == 0 && !File.Exists(Path.Combine(clientDir, ServerConnectionStore.FileName)),
                    "初始化 must only fill draft, never auto-enroll or save");

                // Test and Save & Connect continue through existing enrollment & DPAPI save paths.
                page.TestCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "test after configured init completes");
                Assert(page.TestSucceeded && enrollments == 0, "测试连接 after 初始化 must validate without enrolling");

                page.SaveCommand.Execute(null);
                PumpUntil(() => connection.IsConnected && !page.IsBusy, "save after configured init enrolls and connects");
                Assert(enrollments == 1 && connection.TenantId == tenant && page.HasSavedToken && page.TokenDraft.Length == 0,
                    "保存并连接 after 初始化 did not enroll and clear draft");

                // 2. Existing enrolled tenant: clicking 初始化 fills draft ONLY and leaves saved tenant untouched.
                page.InitializeCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "existing tenant init finishes");
                Assert(page.TokenDraft == InitToken && page.InitSucceeded && page.InitNotice?.Contains("保持不变", StringComparison.Ordinal) == true,
                    "existing tenant init did not fill draft with preservation notice");
                Assert(connection.IsConnected && connection.TenantId == tenant && connection.Endpoint?.AccessToken == tenantToken,
                    "初始化 modified existing saved tenant credentials");
                var savedBeforeAbandon = new ServerConnectionStore(clientDir).Load();
                Assert(savedBeforeAbandon?.AccessToken == tenantToken && savedBeforeAbandon.TenantId == tenant,
                    "初始化 overwrote DPAPI saved connection.json");

                // 3. Target address changed (custom loopback port & remote https): skips auto-fill and preserves user input.
                page.UrlDraft = "http://127.0.0.1:6543";
                page.TokenDraft = "user-typed-keep";
                page.InitializeCommand.Execute(null);
                Assert(page.TokenDraft == "user-typed-keep" && page.UrlDraft == "http://127.0.0.1:6543",
                    "target mismatch overwrote user input");
                Assert(!page.InitSucceeded && page.InitNotice is { } localMismatch && localMismatch.Contains(server.Url, StringComparison.Ordinal),
                    "local target mismatch did not explain bound server URL");

                page.UrlDraft = "https://hub.example.test";
                page.TokenDraft = "user-remote-keep";
                page.InitializeCommand.Execute(null);
                Assert(page.TokenDraft == "user-remote-keep" && !page.InitSucceeded && page.InitNotice?.Contains("远端服务", StringComparison.Ordinal) == true,
                    "remote target mismatch did not block auto-fill or preserve user input");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
                Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
            }

            // 4. Token file ONLY (no HARNESSHUB_SERVER_URL): restricted strictly to default local endpoint http://127.0.0.1:5617.
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, validTokenFile);
            try
            {
                page.UrlDraft = "http://127.0.0.1:6002";
                page.TokenDraft = "custom-port-keep";
                page.InitializeCommand.Execute(null);
                Assert(page.TokenDraft == "custom-port-keep" && !page.InitSucceeded
                    && page.InitNotice?.Contains(ServerEndpoint.DefaultServerUrl, StringComparison.Ordinal) == true,
                    "token-file-only env var leaked into a custom loopback port");

                page.UrlDraft = ServerEndpoint.DefaultServerUrl + "/";
                // Existing manual draft on matching URL must be preserved instead of overwritten.
                page.InitializeCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "manual draft check finishes");
                Assert(page.TokenDraft == "custom-port-keep" && !page.InitSucceeded
                    && page.InitNotice?.Contains("手动填写", StringComparison.Ordinal) == true,
                    "configured init overwrote an existing manual token draft");

                page.TokenDraft = string.Empty;
                page.InitializeCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "token-file-only init finishes");
                Assert(page.TokenDraft == InitToken && page.InitSucceeded,
                    "token-file-only env var failed to fill default local endpoint");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
            }

            // 5. Invalid HARNESSHUB_SERVER_URL + token file: Load() returns null and 初始化 skips auto-fill.
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, "http://hub.example.test");
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, validTokenFile);
            try
            {
                Assert(new ServerConnectionStore(Path.Combine(directory, "client-bad-env")).Load() is null,
                    "invalid HARNESSHUB_SERVER_URL must not silently bind token file to default localhost");
                page.UrlDraft = ServerEndpoint.DefaultServerUrl;
                page.TokenDraft = "keep-invalid-env";
                page.InitializeCommand.Execute(null);
                Assert(page.TokenDraft == "keep-invalid-env" && !page.InitSucceeded && page.InitNotice is { Length: > 0 },
                    "invalid HARNESSHUB_SERVER_URL did not refuse auto-fill safely");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
                Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
            }

            // 6. Ordinary portable mode (no env vars): local loopback uses authorized file picker; remote stays manual-only.
            var pickerCalls = 0;
            string? nextPick = validTokenFile;
            page.TokenFilePicker = () => { pickerCalls++; return nextPick; };

            page.UrlDraft = "https://remote.example.test";
            page.TokenDraft = "remote-manual-keep";
            page.InitializeCommand.Execute(null);
            Assert(pickerCalls == 0 && page.TokenDraft == "remote-manual-keep" && !page.InitSucceeded
                && page.InitNotice?.Contains("远端服务", StringComparison.Ordinal) == true,
                "remote server without injected source must not open local file picker");

            // Existing manual draft in portable mode is preserved without opening the file picker.
            page.UrlDraft = ServerEndpoint.DefaultServerUrl;
            page.TokenDraft = "portable-manual-keep";
            page.InitializeCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "portable manual draft check finishes");
            Assert(pickerCalls == 0 && page.TokenDraft == "portable-manual-keep" && !page.InitSucceeded
                && page.InitNotice?.Contains("手动填写", StringComparison.Ordinal) == true,
                "portable init opened picker or overwrote an existing manual draft");

            page.TokenDraft = string.Empty;
            page.InitializeCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "portable file picker init finishes");
            Assert(pickerCalls == 1 && page.TokenDraft == InitToken && page.InitSucceeded
                && !page.InitNotice!.Contains(InitToken, StringComparison.Ordinal),
                "portable file picker did not fill valid synthetic token cleanly");
            Assert(connection.Endpoint?.AccessToken == tenantToken && connection.TenantId == tenant,
                "portable file picker altered existing saved tenant credentials");

            // Cancel picker preserves current draft without reporting an error.
            nextPick = null;
            page.InitializeCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "portable cancel finishes");
            Assert(pickerCalls == 2 && page.TokenDraft == InitToken && !page.InitSucceeded && page.Error is null,
                "cancelling token file picker cleared current draft or reported an error");

            // Invalid/oversized/multiline/missing files fail clearly without overwriting draft or echoing content.
            var multilineFile = Path.Combine(directory, "bad-multiline.txt");
            File.WriteAllText(multilineFile, "secret-line-1\nsecret-line-2");
            var oversizedFile = Path.Combine(directory, "bad-oversized.txt");
            File.WriteAllText(oversizedFile, new string('a', ServerConnectionStore.MaxTokenFileBytes + 16));
            var missingFile = Path.Combine(directory, "does-not-exist-token");
            foreach (var badPath in new[] { multilineFile, oversizedFile, missingFile })
            {
                nextPick = badPath;
                page.InitializeCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "bad token file read finishes");
                Assert(page.TokenDraft == InitToken && page.Error is { Length: > 0 }
                    && !page.Error.Contains("secret-line-1", StringComparison.Ordinal),
                    $"invalid token file '{Path.GetFileName(badPath)}' overwrote draft or echoed content");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
            Wait(connection.DisposeAsync().AsTask());
        }
    }

    /// <summary>
    /// Changing ServerUrlDraft from A to B after initializing A (or while holding saved credentials for A) must never
    /// send A's initialized token or A's saved tenant token to B on 测试连接 or 保存并连接. Covers both a blank new
    /// device and an already-enrolled tenant device.
    /// </summary>
    private static void CheckAddressChangeCredentialGuard(string directory)
    {
        Directory.CreateDirectory(directory);
        var tokenFileA = Path.Combine(directory, "server-a-token");
        File.WriteAllText(tokenFileA, InitToken + "\r\n");

        var tenantA = Guid.NewGuid();
        var tenantTokenA = TenantToken(tenantA, "guard-tenant-a-secret");
        using var serverA = new FakeDesktopServer(tenantTokenA, Guid.NewGuid());
        using var serverB = new FakeDesktopServer(TokenB, Guid.NewGuid());

        var enrollCalls = new List<(string Url, string Token)>();
        TenantEnroller fakeEnroll = (initial, clientId, _, _, _) =>
        {
            lock (enrollCalls) enrollCalls.Add((initial.ServerUrl, initial.AccessToken));
            if (string.Equals(initial.ServerUrl, serverA.Url, StringComparison.OrdinalIgnoreCase) && initial.AccessToken == InitToken)
            {
                return Task.FromResult(new TenantEnrollment(tenantA, tenantTokenA, clientId, "合成设备A"));
            }

            throw new HarnessHubBusinessException(BusinessErrorCodes.DesktopUnauthorized, "synthetic");
        };

        // Case 1: Blank new device — initialize for A (injected source & portable picker), then switch address to B and Test/Save.
        var blankDir = Path.Combine(directory, "blank-device");
        var blankConn = new ServerConnection(new ServerConnectionStore(blankDir), Dispatcher.CurrentDispatcher, fakeEnroll);
        try
        {
            var page = new ServerConnectionViewModel(blankConn);
            var clearedCount = 0;
            page.TokenCleared += () => clearedCount++;

            // 1a. Configured injected source for A -> change to B -> Test & Save send nothing to B.
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, serverA.Url);
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, tokenFileA);
            try
            {
                page.UrlDraft = serverA.Url;
                page.InitializeCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "blank device configured init finishes");
                Assert(page.TokenDraft == InitToken && page.InitSucceeded && clearedCount == 0,
                    "blank device configured init for A did not populate draft");

                // Trailing slash keeps the same normalized target A without wiping the initialized token.
                page.UrlDraft = serverA.Url + "/";
                Assert(page.TokenDraft == InitToken && clearedCount == 0,
                    "trailing slash on the same address A unexpectedly cleared initialized token");

                // Changing address to B clears A's auto-filled token immediately.
                page.UrlDraft = serverB.Url;
                Assert(page.TokenDraft.Length == 0 && clearedCount == 1
                    && page.InitNotice is { Length: > 0 } && !page.InitNotice.Contains(InitToken, StringComparison.Ordinal),
                    "changing address A->B on blank device did not clear A's initialized token cleanly");

                page.TestCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "blank device test on B finishes");
                Assert(page.Error is { Length: > 0 } && !page.TestSucceeded
                    && serverB.ProbeCount == 0 && serverB.BootstrapCount == 0 && serverB.EnrollCount == 0,
                    "blank device 测试连接 after A->B leaked A's credential to B");

                page.SaveCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "blank device save on B finishes");
                Assert(page.Error is { Length: > 0 } && enrollCalls.Count == 0
                    && serverB.ProbeCount == 0 && serverB.BootstrapCount == 0 && serverB.EnrollCount == 0
                    && !File.Exists(Path.Combine(blankDir, ServerConnectionStore.FileName)),
                    "blank device 保存并连接 after A->B leaked A's credential or saved state");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
                Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
            }

            // 1b. Portable file picker for A -> change to B -> cleared and refused on Test & Save.
            page.TokenFilePicker = () => tokenFileA;
            page.UrlDraft = serverA.Url;
            page.InitializeCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "blank portable picker init finishes");
            Assert(page.TokenDraft == InitToken && page.InitSucceeded, "blank portable picker init for A failed");
            page.UrlDraft = serverB.Url;
            Assert(page.TokenDraft.Length == 0 && clearedCount == 2,
                "changing address A->B after portable file picker did not clear initialized token");
            page.TestCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "blank portable test on B finishes");
            page.SaveCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "blank portable save on B finishes");
            Assert(page.Error is { Length: > 0 } && enrollCalls.Count == 0
                && serverB.ProbeCount == 0 && serverB.BootstrapCount == 0,
                "blank portable A->B sent a request to B");

            // 1c. Async read in flight: changing address A->B, manual typing, or Close() before completion drops stale backfill.
            var fillCount = 0;
            page.TokenFilled += _ => fillCount++;
            TaskCompletionSource<ServerConnectionStore.TokenFileReadResult>? pendingRead = null;
            page.TokenFileReader = _ => (pendingRead = new TaskCompletionSource<ServerConnectionStore.TokenFileReadResult>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

            page.UrlDraft = serverA.Url;
            page.TokenDraft = string.Empty;
            page.InitializeCommand.Execute(null);
            Assert(page.IsBusy && pendingRead is not null, "async token file read did not suspend while in flight");
            page.UrlDraft = serverB.Url;
            pendingRead!.SetResult(new ServerConnectionStore.TokenFileReadResult(ServerConnectionStore.TokenFileReadStatus.Ok, InitToken));
            PumpUntil(() => !page.IsBusy, "stale A->B async read completes");
            Assert(page.TokenDraft.Length == 0 && fillCount == 0 && !page.InitSucceeded,
                "stale async token read for A backfilled after address changed to B");

            page.UrlDraft = serverA.Url;
            page.TokenDraft = string.Empty;
            page.InitializeCommand.Execute(null);
            Assert(page.IsBusy && pendingRead is not null, "second async read did not suspend");
            page.TokenDraft = "manual-typed-during-read";
            pendingRead!.SetResult(new ServerConnectionStore.TokenFileReadResult(ServerConnectionStore.TokenFileReadStatus.Ok, InitToken));
            PumpUntil(() => !page.IsBusy, "stale manual-edit async read completes");
            Assert(page.TokenDraft == "manual-typed-during-read" && fillCount == 0,
                "stale async token read overwrote token typed while file was reading");

            page.TokenDraft = string.Empty;
            page.InitializeCommand.Execute(null);
            Assert(page.IsBusy && pendingRead is not null, "third async read did not suspend");
            page.Close();
            pendingRead!.SetResult(new ServerConnectionStore.TokenFileReadResult(ServerConnectionStore.TokenFileReadStatus.Ok, InitToken));
            PumpUntil(() => !page.IsBusy, "stale closed-page async read completes");
            Assert(page.TokenDraft.Length == 0 && fillCount == 0,
                "stale async token read backfilled after Close()");
            page.TokenFileReader = null;
        }
        finally
        {
            Wait(blankConn.DisposeAsync().AsTask());
        }

        // Case 2: Existing enrolled tenant on A — initialize A then change to B (and empty draft A->B) must never leak A's
        // initialized token OR A's saved tenant token to B on Test or Save, while keeping same-address reuse intact.
        var existingDir = Path.Combine(directory, "existing-tenant");
        var existingConn = new ServerConnection(new ServerConnectionStore(existingDir), Dispatcher.CurrentDispatcher, fakeEnroll);
        try
        {
            var page = new ServerConnectionViewModel(existingConn);
            var clearedCount = 0;
            page.TokenCleared += () => clearedCount++;

            // Enroll & connect to A first.
            page.UrlDraft = serverA.Url;
            page.TokenDraft = InitToken;
            page.SaveCommand.Execute(null);
            PumpUntil(() => existingConn.IsConnected && !page.IsBusy, "existing tenant enrolls and connects to A");
            Assert(enrollCalls.Count == 1 && existingConn.TenantId == tenantA && existingConn.Endpoint?.AccessToken == tenantTokenA,
                "precondition: existing tenant did not connect to A");
            var clearsAfterSave = clearedCount;

            // Same saved address (with trailing slash) + empty draft still reuses saved tenant token A.
            page.UrlDraft = serverA.Url + "/";
            page.TestCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "same-address test with empty draft finishes");
            Assert(page.TestSucceeded && page.Error is null,
                "same saved address with empty token draft stopped reusing saved tenant token");

            // 2a. Initialize A -> change address to B -> Test & Save must NOT fall back to A's saved tenant token!
            Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, serverA.Url);
            Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, tokenFileA);
            try
            {
                page.UrlDraft = serverA.Url;
                page.InitializeCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "existing tenant init for A finishes");
                Assert(page.TokenDraft == InitToken && page.InitSucceeded, "existing tenant init for A failed");

                page.UrlDraft = serverB.Url;
                Assert(page.TokenDraft.Length == 0 && clearedCount == clearsAfterSave + 1,
                    "existing tenant A->B did not clear A's initialized token");
                Assert(page.TokenHint.Contains("不会沿用", StringComparison.Ordinal),
                    $"TokenHint did not warn that saved credential is not reused on address change: '{page.TokenHint}'");

                page.TestCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "existing tenant test on B finishes");
                Assert(page.Error is { } testErr && testErr.Contains("不会沿用", StringComparison.Ordinal)
                    && !testErr.Contains(tenantTokenA, StringComparison.Ordinal) && !testErr.Contains(InitToken, StringComparison.Ordinal)
                    && serverB.ProbeCount == 0 && serverB.BootstrapCount == 0 && serverB.EnrollCount == 0,
                    "existing tenant 测试连接 after A->B leaked A's saved or initialized credential to B");

                page.SaveCommand.Execute(null);
                PumpUntil(() => !page.IsBusy, "existing tenant save on B finishes");
                Assert(page.Error is { } saveErr && saveErr.Contains("不会沿用", StringComparison.Ordinal)
                    && enrollCalls.Count == 1 && serverB.ProbeCount == 0 && serverB.BootstrapCount == 0 && serverB.EnrollCount == 0,
                    "existing tenant 保存并连接 after A->B leaked A's credential to B");
                Assert(existingConn.IsConnected && existingConn.TenantId == tenantA && existingConn.Endpoint?.AccessToken == tenantTokenA,
                    "refused A->B mutated live connection to A");
                var persisted = new ServerConnectionStore(existingDir).Load();
                Assert(persisted?.ServerUrl == serverA.Url && persisted.AccessToken == tenantTokenA && persisted.TenantId == tenantA,
                    "refused A->B mutated persisted DPAPI credentials for A");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ServerConnectionStore.ServerUrlVariable, null);
                Environment.SetEnvironmentVariable(ServerConnectionStore.TokenFileVariable, null);
            }

            // 2b. Empty draft directly switched from saved A to B (without clicking 初始化) also refuses fallback to A's token.
            page.Open();
            Assert(page.UrlDraft == serverA.Url && page.TokenDraft.Length == 0, "Open did not restore saved address A");
            page.UrlDraft = serverB.Url;
            page.TestCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "direct empty-draft test A->B finishes");
            Assert(page.Error is { } directTestErr && directTestErr.Contains("不会沿用", StringComparison.Ordinal)
                && serverB.ProbeCount == 0 && serverB.BootstrapCount == 0,
                "empty draft A->B TestCommand reused A's saved token");
            page.SaveCommand.Execute(null);
            PumpUntil(() => !page.IsBusy, "direct empty-draft save A->B finishes");
            Assert(page.Error is { } directSaveErr && directSaveErr.Contains("不会沿用", StringComparison.Ordinal)
                && enrollCalls.Count == 1 && serverB.ProbeCount == 0 && serverB.BootstrapCount == 0
                && existingConn.IsConnected && existingConn.TenantId == tenantA,
                "empty draft A->B SaveCommand reused A's saved token or disturbed A");
        }
        finally
        {
            Wait(existingConn.DisposeAsync().AsTask());
        }
    }

    /// <summary>Just enough of /desktop/v1 for the client: the probe and an RPC endpoint that can be held open.</summary>
    internal sealed class FakeDesktopServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentBag<TcpClient> held = [];
        private int rpcCount;
        private int probeCount;

        public FakeDesktopServer(string token, Guid instanceId)
        {
            Token = token;
            InstanceId = instanceId;
            listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
            _ = AcceptAsync();
        }

        public string Url { get; }
        public Guid InstanceId { get; }
        public volatile string Token;
        public volatile bool HoldRpc;
        public volatile bool FailProbe;
        public int RpcCount => Volatile.Read(ref rpcCount);
        public int BootstrapCount => Volatile.Read(ref bootstrapCount);
        public int EnrollCount => Volatile.Read(ref enrollCount);
        private int bootstrapCount;
        private int enrollCount;

        /// <summary>The X-HarnessHub-Client-Id of every request, in arrival order.</summary>
        public ConcurrentQueue<string> ClientIds { get; } = new();
        public int ProbeCount => Volatile.Read(ref probeCount);

        public void ReleaseHeld()
        {
            foreach (var client in held) client.Dispose();
        }

        public void Stop()
        {
            stop.Cancel();
            listener.Stop();
            ReleaseHeld();
        }

        public void Dispose() => Stop();

        private async Task AcceptAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (Exception) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                var (requestLine, headers, _) = await ReadRequestAsync(stream);
                var path = requestLine.Split(' ')[1];
                ClientIds.Enqueue(headers.GetValueOrDefault("x-harnesshub-client-id") ?? "(missing)");
                var authorized = headers.TryGetValue("authorization", out var auth) && auth == "Bearer " + Token;
                if (path == DesktopProtocol.Path + "/tenants/bootstrap")
                {
                    Interlocked.Increment(ref bootstrapCount);
                    var bootstrapAuthorized = headers.TryGetValue("authorization", out var bootstrapAuth) && bootstrapAuth == "Bearer " + InitToken;
                    await RespondAsync(stream, bootstrapAuthorized ? 200 : 401, "{}");
                    return;
                }

                if (path.StartsWith(DesktopProtocol.Path + "/tenants", StringComparison.Ordinal))
                {
                    // Enrollment is never expected from 测试连接 / probe paths in these checks.
                    Interlocked.Increment(ref enrollCount);
                    await RespondAsync(stream, 401, "{}");
                    return;
                }

                if (path == LinkedDevices.Path + "?chat_send=1")
                {
                    if (!authorized) { await RespondAsync(stream, 401, "{}"); return; }
                    await RespondAsync(stream, 200, JsonSerializer.Serialize(
                        new DeviceList(LinkedDevices.Scope, [], null), HarnessJson.Options));
                    return;
                }
                if (path == DesktopProtocol.Path + "/connection")
                {
                    Interlocked.Increment(ref probeCount);
                    if (!authorized) { await RespondAsync(stream, 401, "{}"); return; }
                    if (FailProbe) { await RespondAsync(stream, 503, "{}"); return; }
                    // Confirms the tenant named by the token, as the service does (HarnessHub.Remote checks it).
                    var probe = new DesktopProbeResult(Meta(), new ApplicationInfo(ContractInfo.ProductName, ContractInfo.Version))
                    {
                        TenantId = ServerEndpoint.TenantOf(Token)
                    };
                    await RespondAsync(stream, 200, JsonSerializer.Serialize(probe, HarnessJson.Options));
                    return;
                }

                if (path.StartsWith(DesktopProtocol.Path + "/projects/", StringComparison.Ordinal) && path.Contains("/events?", StringComparison.Ordinal))
                {
                    if (!authorized) { await RespondAsync(stream, 401, "{}"); return; }
                    await RespondAsync(stream, 200, ": connected\n\n", "text/event-stream");
                    return;
                }

                if (path.StartsWith(DesktopProtocol.Path + "/rpc/", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref rpcCount);
                    if (HoldRpc)
                    {
                        // Never answered; the connection is dropped by ReleaseHeld / Stop.
                        held.Add(client);
                        return;
                    }

                    // An error body keeps the fake small: the check only cares where the call went.
                    await RespondAsync(stream, 404, "{\"error\":{\"code\":\"" + BusinessErrorCodes.NotFound + "\",\"message\":\"synthetic\",\"retryable\":false}}");
                    return;
                }

                await RespondAsync(stream, 404, "{}");
            }
            catch (Exception)
            {
                // A dropped socket is part of the scenarios.
            }
            finally
            {
                if (!held.Contains(client)) client.Dispose();
            }
        }

        private MetaView Meta() => new()
        {
            ProductName = ContractInfo.ProductName,
            ApplicationVersion = ContractInfo.ApplicationVersion,
            ContractVersion = ContractInfo.Version,
            HubInstanceId = InstanceId,
            ServerTime = DateTimeOffset.UtcNow,
            Entries = new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true },
            Limits = new MetaLimits
            {
                PageDefault = 50, PageMax = 200, TeamMembers = 50, ActiveRunsPerProject = 10,
                RootTaskDescendants = 100, SpanDepth = 8, SpansPerRun = 500, CommandBodyBytes = 1 << 20
            },
            UiCapabilities = [],
            ProtocolSupport = []
        };

        private static async Task<(string RequestLine, Dictionary<string, string> Headers, byte[] Body)> ReadRequestAsync(NetworkStream stream)
        {
            var buffer = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                if (await stream.ReadAsync(one) == 0) throw new IOException("closed");
                buffer.Add(one[0]);
                var n = buffer.Count;
                if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n') break;
            }

            var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var headers = lines.Skip(1)
                .Select(line => line.Split(':', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0].Trim().ToLowerInvariant(), parts => parts[1].Trim());
            var body = Array.Empty<byte>();
            if (headers.TryGetValue("content-length", out var lengthText) && int.TryParse(lengthText, out var length) && length > 0)
            {
                body = new byte[length];
                var read = 0;
                while (read < length)
                {
                    var got = await stream.ReadAsync(body.AsMemory(read));
                    if (got == 0) break;
                    read += got;
                }
            }

            return (lines[0], headers, body);
        }

        private static async Task RespondAsync(NetworkStream stream, int status, string text, string contentType = "application/json")
        {
            var body = Encoding.UTF8.GetBytes(text);
            var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        }
    }

    private static T Wait<T>(Task<T> task)
    {
        PumpUntil(() => task.IsCompleted, "task completes");
        return task.GetAwaiter().GetResult();
    }

    private static void Wait(Task task)
    {
        PumpUntil(() => task.IsCompleted, "task completes");
        task.GetAwaiter().GetResult();
    }

    private static Exception? Catch<T>(Func<Task<T>> call)
    {
        try
        {
            var task = call();
            PumpUntil(() => task.IsCompleted, "call completes");
            task.GetAwaiter().GetResult();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void PumpUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("Timed out: " + what);
            Pump(TimeSpan.FromMilliseconds(20));
        }
    }

    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
    }
}
