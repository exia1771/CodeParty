using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Localization;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Remote;

/// <summary>Desktop HTTP proxies with one connection lifetime. No database or server implementation dependency.</summary>
public sealed partial class RemoteServiceFactory : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan DefaultEventStreamIdleTimeout = TimeSpan.FromSeconds(45);
    private readonly DesktopConnectionOptions options;
    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly bool usesProxy;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Guid sessionId = Guid.NewGuid();
    private readonly object heartbeatGate = new();
    private readonly SemaphoreSlim foregroundGate = new(1, 1);
    private readonly Dictionary<Guid, IReadOnlyList<Guid>> foreground = [];
    private Task? heartbeat;
    private DesktopProbeResult? probe;
    private bool disposed;
    internal Func<Uri, IReadOnlyDictionary<string, string>, string, CancellationToken, Task<WebSocket>>? WebSocketConnector { get; init; }

    public RemoteServiceFactory(DesktopConnectionOptions options, HttpClient? client = null)
        : this(options, client, TimeSpan.FromSeconds(10), null, DefaultEventStreamIdleTimeout) { }

    public RemoteServiceFactory(Func<DesktopConnectionOptions> options, HttpClient? client = null)
        : this((options ?? throw new ArgumentNullException(nameof(options)))(), client) { }

    // Only the test assembly can provide an ephemeral trust root or shorten the connection deadline.
    // TLS hostname/chain validation still runs; no trust store or certificate callback is modified.
    internal RemoteServiceFactory(DesktopConnectionOptions options, TimeSpan connectTimeout, X509Certificate2? trustedRoot = null)
        : this(options, null, connectTimeout, trustedRoot, DefaultEventStreamIdleTimeout) { }

    internal RemoteServiceFactory(DesktopConnectionOptions options, HttpClient client, TimeSpan eventStreamIdleTimeout,
        TimeProvider? eventClock = null)
        : this(options, client, TimeSpan.FromSeconds(10), null, eventStreamIdleTimeout, eventClock) { }

    private RemoteServiceFactory(DesktopConnectionOptions options, HttpClient? client,
        TimeSpan connectTimeout, X509Certificate2? trustedRoot, TimeSpan eventStreamIdleTimeout, TimeProvider? eventClock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var language = HarnessLanguage.Normalize(options.LanguageProvider?.Invoke() ?? options.Language);
        var proxyOptions = options.Proxy ?? throw new ArgumentException(
            HarnessLanguage.Pick(language, "代理配置无效。", "The proxy configuration is invalid."), nameof(options));
        if (proxyOptions.Mode == DesktopProxyMode.Http && !DesktopProxyOptions.TryNormalizeAddress(proxyOptions.Address, out _))
            throw new ArgumentException(
                HarnessLanguage.Pick(language, "HTTP 代理配置无效。", "The HTTP proxy configuration is invalid."), nameof(options));
        var proxy = proxyOptions.Normalize();
        if (client is not null && proxy.Mode == DesktopProxyMode.Http)
            throw new ArgumentException(
                HarnessLanguage.Pick(language, "注入的 HTTP 客户端不能同时配置代理。", "An injected HTTP client cannot also configure a proxy."), nameof(client));
        this.options = options with { Proxy = proxy };
        usesProxy = proxy.Mode == DesktopProxyMode.Http && Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var target) &&
            !DesktopProxyOptions.IsLoopbackTarget(target);
        ownsClient = client is null;
        if (client is not null) this.client = client;
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = usesProxy,
                Proxy = usesProxy ? new WebProxy(proxy.Address!) { UseDefaultCredentials = false } : null,
                ConnectTimeout = connectTimeout,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            if (trustedRoot is not null)
            {
                var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
                policy.CustomTrustStore.Add(trustedRoot);
                handler.SslOptions.CertificateChainPolicy = policy;
            }
            this.client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
        Events = new RemoteEvents(this, eventStreamIdleTimeout, eventClock ?? TimeProvider.System);
    }

    public IEventStreamService Events { get; }

    /// <summary>Capabilities from the last successful probe on this connection.</summary>
    public MetaView? ProbedMeta => probe?.Meta;

    /// <summary>Reports background lease transport failures, including failures requiring user action.</summary>
    public event Action<DesktopTransportException>? TransportFailed;

    public T Create<T>() where T : class
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var service = DesktopProtocol.Services.SingleOrDefault(pair => pair.Value == typeof(T));
        if (service.Key is null) throw new NotSupportedException(
            HarnessLanguage.Pick(CurrentLanguage(), "此契约不是桌面端服务。", "This contract is not a desktop service."));
        var result = DispatchProxy.Create<T, RemoteServiceProxy>();
        ((RemoteServiceProxy)(object)result).Initialize(this, service.Key);
        return result;
    }

    public async Task<DesktopProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, DesktopProtocol.Path + "/connection", null, cancellationToken);
        var result = await ReadJsonAsync<DesktopProbeResult>(response, cancellationToken);
        var language = CurrentLanguage();
        if (result.Meta.ContractVersion != ContractInfo.Version || result.ApplicationInfo.ContractVersion != ContractInfo.Version)
            throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedContractVersion,
                HarnessLanguage.Pick(language, "服务端契约版本与当前客户端不兼容。", "The server contract version is incompatible with this client."));
        var device = TenantProtocol.TryReadTenantId(options.AccessToken, LinkedDevices.TokenPrefix, out var tenantId);
        if ((device || TenantProtocol.TryReadTenantId(options.AccessToken, TenantProtocol.DesktopPrefix, out tenantId)) && result.TenantId != tenantId)
            throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedContractVersion,
                HarnessLanguage.Pick(language, "服务端未确认当前凭据所选的租户。", "The server did not confirm the tenant selected by this credential."));
        probe = result;
        if (!device) lock (heartbeatGate) heartbeat ??= Task.Run(RenewSessionAsync);
        return result;
    }

    public async Task<MetaView> TestConnectionAsync(CancellationToken cancellationToken = default) =>
        (await ProbeAsync(cancellationToken)).Meta;

    public async Task<TenantEnrollmentResult> EnrollTenantAsync(Guid clientId, string clientName, string enrollmentKey,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new TenantEnrollmentRequest
        {
            ClientId = clientId,
            ClientName = clientName,
            EnrollmentKey = enrollmentKey
        }, options: HarnessJson.Options);
        using var response = await SendAsync(HttpMethod.Post, TenantProtocol.EnrollmentPath, content, cancellationToken);
        var result = await ReadJsonAsync<TenantEnrollmentResult>(response, cancellationToken);
        if (result.ClientId != clientId || !TenantProtocol.TryReadTenantId(result.AccessToken, TenantProtocol.DesktopPrefix, out var tenantId) ||
            result.TenantId != tenantId)
            throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedContractVersion,
                HarnessLanguage.Pick(CurrentLanguage(), "服务端返回了无效的租户注册响应。", "The server returned an invalid tenant enrollment."));
        return result;
    }

    public async Task ValidateEnrollmentTokenAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, DesktopProtocol.Path + "/tenants/bootstrap", null, cancellationToken);
    }

    public Task<byte[]> DownloadFileAsync(string storageRef, CancellationToken cancellationToken = default) =>
        DownloadBytesAsync(DesktopProtocol.Path + "/files?storage_ref=" + Uri.EscapeDataString(storageRef), cancellationToken);

    public Task<byte[]> DownloadAttachmentAsync(Guid projectId, string storageRef, CancellationToken cancellationToken = default) =>
        DownloadBytesAsync(DesktopProtocol.Path + $"/projects/{projectId}/attachments?storage_ref=" + Uri.EscapeDataString(storageRef), cancellationToken);

    private async Task<byte[]> DownloadBytesAsync(string path, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, linked.Token, streaming: true);
            return await ReadBytesAsync(response, linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
        { throw TimedOut(); }
    }

    public async Task UploadAvatarAsync(string avatarRef, byte[] bytes, CancellationToken cancellationToken = default)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var response = await SendAsync(HttpMethod.Put,
            DesktopProtocol.Path + "/avatars/" + Uri.EscapeDataString(avatarRef), content, cancellationToken);
    }

    public async Task<string> UploadAvatarAsync(byte[] bytes, CancellationToken cancellationToken = default)
    {
        var reference = "avatar:" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..32] + ".png";
        await UploadAvatarAsync(reference, bytes, cancellationToken);
        return reference;
    }

    public async Task<IBrowserPreviewStreamConnection> ConnectBrowserPreviewStreamAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var path = DesktopProtocol.Path + $"/projects/{projectId}/branches/{branchId}/browser-previews/{previewId}/stream";
        using var prototype = Request(HttpMethod.Get, path, null);
        var httpUri = prototype.RequestUri!;
        var wsUri = new UriBuilder(httpUri)
        {
            Scheme = string.Equals(httpUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws"
        }.Uri;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(15));
        if (WebSocketConnector is { } connector)
        {
            var headers = prototype.Headers.ToDictionary(
                pair => pair.Key,
                pair => string.Join(", ", pair.Value),
                StringComparer.OrdinalIgnoreCase);
            var injected = await connector(wsUri, headers, DesktopProtocol.BrowserPreviewStreamSubprotocol, linked.Token);
            return new RemoteBrowserPreviewStream(injected);
        }

        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.AddSubProtocol(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        foreach (var header in prototype.Headers)
            socket.Options.SetRequestHeader(header.Key, string.Join(", ", header.Value));
        try
        {
            await socket.ConnectAsync(wsUri, client, linked.Token);
            return new RemoteBrowserPreviewStream(socket);
        }
        catch (WebSocketException)
        {
            socket.Dispose();
            ThrowIfCanceled(cancellationToken);
            throw Unreachable();
        }
        catch (HttpRequestException exception)
        {
            socket.Dispose();
            ThrowIfCanceled(cancellationToken);
            throw TransportFailure(exception);
        }
        catch (IOException)
        {
            socket.Dispose();
            ThrowIfCanceled(cancellationToken);
            throw Unreachable();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            socket.Dispose();
            throw TimedOut();
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal object Cached(MethodInfo method) => method.DeclaringType == typeof(IMetaQuery)
        ? (probe ?? throw NotProbed()).Meta
        : (probe ?? throw NotProbed()).ApplicationInfo;

    private InvalidOperationException NotProbed() => new(
        HarnessLanguage.Pick(CurrentLanguage(), "读取服务端元数据前必须先成功执行 ProbeAsync。", "ProbeAsync must succeed before reading server metadata."));

    internal async Task<T> CallAsync<T>(string service, MethodInfo method, object?[] arguments)
    {
        var cancellationToken = arguments.OfType<CancellationToken>().FirstOrDefault();
        var parameters = method.GetParameters();
        var call = new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(method),
            Arguments = parameters.Select((parameter, i) => (parameter, i))
                .Where(item => item.parameter.ParameterType != typeof(CancellationToken))
                .Select(item => JsonSerializer.SerializeToElement(arguments[item.i], item.parameter.ParameterType, HarnessJson.Options))
                .ToArray()
        };
        using var content = JsonContent.Create(call, options: HarnessJson.Options);
        using var response = await SendAsync(HttpMethod.Post, DesktopProtocol.Path + "/rpc/" + service, content, cancellationToken);
        if (typeof(T) == typeof(MessageView) || typeof(T) == typeof(PageResult<MessageView>))
            return await ReadMessageResultAsync<T>(response, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<T> ReadMessageResultAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var json = await ReadJsonAsync<JsonElement>(response, cancellationToken);
        try
        {
            if (json.ValueKind != JsonValueKind.Object) throw new JsonException();
            // Older servers ignore the opt-in header and keep returning the original business DTO.
            if (!json.TryGetProperty(DesktopMessageReceipts.VersionProperty, out _))
                return json.Deserialize<T>(HarnessJson.Options) ?? throw new JsonException();
            var receipt = json.Deserialize<DesktopMessageReadResult<T>>(HarnessJson.Options) ?? throw new JsonException();
            if (receipt.Version != DesktopMessageReceipts.Version) throw new JsonException();
            MessageView Attach(MessageView message) => message with
            {
                ClientMessageId = receipt.ClientMessageIds.GetValueOrDefault(message.MessageId),
                DesktopInteraction = receipt.HistoryCards?.GetValueOrDefault(message.MessageId)
            };
            return receipt.Data switch
            {
                MessageView message => (T)(object)Attach(message),
                PageResult<MessageView> page => (T)(object)(page with { Items = page.Items.Select(Attach).ToArray(), EventCursor = receipt.EventCursor }),
                _ => throw new JsonException()
            };
        }
        catch (JsonException)
        {
            throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedContractVersion,
                HarnessLanguage.Pick(CurrentLanguage(), "服务端响应与当前客户端不兼容。", "The server response is incompatible with this client."));
        }
    }

    internal async Task CallVoidAsync(string service, MethodInfo method, object?[] arguments)
    {
        if (service != "admin" || method.Name != nameof(IAdminService.SetForegroundBranchesAsync))
        {
            _ = await CallAsync<JsonElement>(service, method, arguments);
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            arguments.OfType<CancellationToken>().FirstOrDefault(), lifetime.Token);
        await foregroundGate.WaitAsync(linked.Token);
        try
        {
            _ = await CallAsync<JsonElement>(service, method, arguments);
            var projectId = (Guid)arguments[0]!;
            var branches = (IReadOnlyList<Guid>)arguments[1]!;
            if (branches.Count == 0) foreground.Remove(projectId);
            else foreground[projectId] = branches.ToArray();
        }
        finally { foregroundGate.Release(); }
    }

    internal string? CurrentLanguage() => HarnessLanguage.Normalize(options.LanguageProvider?.Invoke() ?? options.Language);

    private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var current = options;
        var language = CurrentLanguage();
        if (!Uri.TryCreate(current.ServerUrl, UriKind.Absolute, out var server) ||
            server.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(server.UserInfo) ||
            !string.IsNullOrEmpty(server.Query) || !string.IsNullOrEmpty(server.Fragment) ||
            server.AbsolutePath != "/" || (server.Scheme != "https" && !DesktopProxyOptions.IsLoopbackTarget(server)))
            throw new HarnessHubBusinessException(BusinessErrorCodes.ValidationError,
                HarnessLanguage.Pick(language,
                    "请使用 HTTP 回环地址，或不包含路径、凭据、查询参数及片段的 HTTPS 服务器地址。",
                    "Use an HTTP loopback address or an HTTPS server address without a path, credentials, query or fragment."));
        if (string.IsNullOrWhiteSpace(current.AccessToken))
            throw new HarnessHubBusinessException(BusinessErrorCodes.DesktopUnauthorized,
                HarnessLanguage.Pick(language, "需要桌面端管理令牌。", "A desktop administration token is required."));
        var request = new HttpRequestMessage(method, new Uri(server, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);
        if (language is not null) request.Headers.TryAddWithoutValidation("Accept-Language", language);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopMessageReceipts.Header, DesktopMessageReceipts.Version);
        request.Headers.Add(DesktopMessageReceipts.HistoryCardsHeader, DesktopMessageReceipts.Version);
        request.Headers.Add(DesktopMessageReceipts.EventCursorHeader, DesktopMessageReceipts.Version);
        request.Headers.Add(AttachmentUploadProtocol.Header, AttachmentUploadProtocol.Version);
        request.Headers.Add(DesktopProtocol.ModelServiceTiersHeader, DesktopProtocol.ModelServiceTiersVersion);
        request.Headers.Add(DesktopProtocol.NewConversationServiceTierHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.NativeModelDefaultsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ReceiverModelCatalogRefreshHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ReceiverModelSettingsIntentReadHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BackgroundTaskHistoryHeader, DesktopProtocol.BackgroundTaskHistoryVersion);
        request.Headers.Add(DesktopProtocol.BackgroundTaskDetailsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BackgroundTaskTargetsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.RouteModelSessionHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.RouteModelAppliedHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ConversationFeaturesHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BranchWorkspaceHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ConversationReceiverWorkspacesHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ReceiverGroupWorkflowsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ReceiverDirectoryV2Header, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BrowserPreviewsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BrowserPreviewStreamHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BrowserPreviewInteractiveHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BrowserPreviewTabsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.UnifiedExtensionsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BuiltinExtensionMentionsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ReceiverDisplayMetadataHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.DecisionRuleTargetsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.DecisionRuleMultiTargetsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.KeyVaultHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.KeyVaultUsernamesHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.KeyVaultWebsiteAccountsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.KeyVaultDeviceBindingsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.FriendDefaultConnectorHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ReceiverTurnProgressHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.RequestUsageHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.TimelineActivitiesHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.FlatMessageTimelineHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ActivityAttributionsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.BranchUsageHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.MemberTurnHistoryHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.MemberTurnSnapshotsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ChatActivitySnapshotsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ChatActivitySnapshotContextHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ChatDisplayAnchorHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.ChatDisplayAnchorsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.CacheUsageHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.MemorySettingsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.SideQuestionStartHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.NewBranchStartHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.DeferredGroupBranchHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.NewBranchModelsHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.UpdatesHeader, DesktopProtocol.UpdatesVersion);
        request.Headers.Add(DesktopProtocol.SessionHeader, sessionId.ToString());
        if (current.ClientId is { } clientId) request.Headers.Add(DesktopProtocol.ClientIdHeader, clientId.ToString());
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content,
        CancellationToken cancellationToken, bool streaming = false, string? idempotencyKey = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = Request(method, path, content);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request,
                streaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, linked.Token);
        }
        catch (HttpRequestException exception) { ThrowIfCanceled(cancellationToken); throw TransportFailure(exception); }
        catch (IOException) { ThrowIfCanceled(cancellationToken); throw Unreachable(); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
        { throw TimedOut(); }

        if (response.IsSuccessStatusCode) return response;
        try
        {
            var language = CurrentLanguage();
            if (usesProxy && response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
                throw new DesktopTransportException(DesktopTransportError.ProxyAuthenticationRequired, true, false, response.StatusCode, language);
            CommandErrorResponse? failure = null;
            try { failure = await response.Content.ReadFromJsonAsync<CommandErrorResponse>(HarnessJson.Options, linked.Token); }
            catch (Exception exception) when (exception is JsonException or NotSupportedException) { }
            catch (IOException) { ThrowIfCanceled(cancellationToken); throw Unreachable(); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
            { throw TimedOut(); }
            if (failure?.Error is { } error)
                throw new HarnessHubBusinessException(error.Code, error.Message, NormalizeDetails(error.Details), error.Retryable);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new HarnessHubBusinessException(BusinessErrorCodes.DesktopUnauthorized,
                    HarnessLanguage.Pick(language, "桌面端管理令牌被服务端拒绝。", "The desktop administration token was rejected."));
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedContractVersion,
                    HarnessLanguage.Pick(language, "此服务端不支持桌面端连接协议。", "This server does not support the desktop connection protocol."));
            throw Unreachable();
        }
        finally { response.Dispose(); }
    }

    private async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(HarnessJson.Options, cancellationToken)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedContractVersion,
                HarnessLanguage.Pick(CurrentLanguage(), "服务端响应与当前客户端不兼容。", "The server response is incompatible with this client."));
        }
        catch (HttpRequestException exception) { ThrowIfCanceled(cancellationToken); throw TransportFailure(exception); }
        catch (IOException) { ThrowIfCanceled(cancellationToken); throw Unreachable(); }
    }

    private async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // Server-side files are at most 10 MiB. Refuse a faulty or unrelated server's unbounded response.
        try
        {
            await response.Content.LoadIntoBufferAsync(10 * 1024 * 1024, cancellationToken);
            return await response.Content.ReadAsByteArrayAsync(cancellationToken);
        }
        catch (HttpRequestException exception) { ThrowIfCanceled(cancellationToken); throw TransportFailure(exception); }
        catch (IOException) { ThrowIfCanceled(cancellationToken); throw Unreachable(); }
    }

    private void ThrowIfCanceled(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (lifetime.IsCancellationRequested)
            throw new OperationCanceledException(HarnessLanguage.Pick(CurrentLanguage(), "连接已关闭。", "The connection was closed."));
    }

    private DesktopTransportException Unreachable() => new(DesktopTransportError.ServiceUnavailable, usesProxy, true, null, CurrentLanguage());
    private DesktopTransportException TimedOut() => new(DesktopTransportError.Timeout, usesProxy, true, null, CurrentLanguage());

    private DesktopTransportException TransportFailure(HttpRequestException exception)
    {
        var language = CurrentLanguage();
        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError)
            return new(DesktopTransportError.TlsFailure, usesProxy, false, null, language);
        if (usesProxy && exception.HttpRequestError == HttpRequestError.ProxyTunnelError)
        {
            var status = exception.StatusCode;
            if (status == HttpStatusCode.ProxyAuthenticationRequired)
                return new(DesktopTransportError.ProxyAuthenticationRequired, true, false, status, language);
            var retryable = status is null || (int)status is 408 or 429 or >= 500;
            return new(DesktopTransportError.ProxyTunnelFailed, true, retryable, status, language);
        }
        if (usesProxy && exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
            return new(DesktopTransportError.ProxyUnavailable, true, true, null, language);
        return Unreachable();
    }

    private static IReadOnlyDictionary<string, object?>? NormalizeDetails(IReadOnlyDictionary<string, object?>? details) =>
        details?.ToDictionary(pair => pair.Key, pair => NormalizeValue(pair.Value), StringComparer.Ordinal);

    private static object? NormalizeValue(object? value) => value is not JsonElement element ? value : element.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number when element.TryGetDecimal(out var number) => number,
        JsonValueKind.Array => element.EnumerateArray().Select(item => NormalizeValue(item)).ToArray(),
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(property => property.Name, property => NormalizeValue(property.Value), StringComparer.Ordinal),
        _ => element.Clone()
    };

    private async Task RenewSessionAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), lifetime.Token);
                try
                {
                    using var response = await SendAsync(HttpMethod.Post, DesktopProtocol.Path + "/session/renew", null, lifetime.Token);
                    await RenewForegroundAsync(lifetime.Token);
                }
                catch (DesktopTransportException exception)
                {
                    TransportFailed?.Invoke(exception);
                    if (!exception.Retryable) return;
                }
                catch (HarnessHubBusinessException) { /* The foreground lease expires if the connection remains unavailable. */ }
                catch (ObjectDisposedException) { return; }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task RenewForegroundAsync(CancellationToken cancellationToken)
    {
        // Re-report the current windows as well as renewing the lease. A lost lease or a
        // restarted server has forgotten its reports even if no window selection changed.
        // Serialize with explicit reports so a late heartbeat cannot resurrect a hidden window.
        await foregroundGate.WaitAsync(cancellationToken);
        try
        {
            var method = typeof(IAdminService).GetMethod(nameof(IAdminService.SetForegroundBranchesAsync))!;
            foreach (var (projectId, branches) in foreground.ToArray())
            {
                try { _ = await CallAsync<JsonElement>("admin", method, [projectId, branches, cancellationToken]); }
                catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
                { foreground.Remove(projectId); }
            }
        }
        finally { foregroundGate.Release(); }
    }

    private sealed class RemoteEvents(RemoteServiceFactory owner, TimeSpan idleTimeout, TimeProvider clock) : IEventStreamService
    {
        public async IAsyncEnumerable<ProjectEventView> ReadAsync(Guid projectId, long after,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner.lifetime.Token);
            using var response = await owner.SendAsync(HttpMethod.Get,
                DesktopProtocol.Path + $"/projects/{projectId}/events?after={after}", null, linked.Token, streaming: true);
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
            using var reader = new StreamReader(stream);
            while (true)
            {
                var line = await ReadLineAsync(reader, linked.Token);
                if (line is null) throw owner.Unreachable();
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                var item = JsonSerializer.Deserialize<ProjectEventView>(line.AsSpan(6), HarnessJson.Options)
                    ?? throw owner.Unreachable();
                yield return item;
            }
        }

        private async ValueTask<string?> ReadLineAsync(StreamReader reader, CancellationToken cancellationToken)
        {
            // Every received line (including a heartbeat) begins a fresh idle window.
            // The public factory always uses the system clock; tests can advance it deterministically.
            using var idle = new CancellationTokenSource(idleTimeout, clock);
            using var readLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
            try { return await reader.ReadLineAsync(readLifetime.Token); }
            catch (OperationCanceledException) when (idle.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { throw owner.TimedOut(); }
            catch (IOException) { cancellationToken.ThrowIfCancellationRequested(); throw owner.Unreachable(); }
            catch (HttpRequestException exception) { cancellationToken.ThrowIfCancellationRequested(); throw owner.TransportFailure(exception); }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        if (ownsClient) client.Dispose();
        lifetime.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        lifetime.Cancel();
        if (heartbeat is { } running) await running;
        try
        {
            // Releasing presence is best effort; the bounded server lease also handles crashes
            // and network loss. It never stops the independent server or native sessions.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var request = Request(HttpMethod.Delete, DesktopProtocol.Path + "/session", null);
            using var response = await client.SendAsync(request, timeout.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
            or ObjectDisposedException or HarnessHubBusinessException) { }
        finally { Dispose(); }
    }
}

/// <summary>DispatchProxy requires a public, non-sealed proxy with a public default constructor.</summary>
public class RemoteServiceProxy : DispatchProxy
{
    private RemoteServiceFactory factory = null!;
    private string service = null!;

    internal void Initialize(RemoteServiceFactory factory, string service) { this.factory = factory; this.service = service; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod ?? throw new MissingMethodException();
        if (!DesktopProtocol.IsDesktopMethod(method))
            throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability,
                HarnessLanguage.Pick(factory.CurrentLanguage(), "桌面端暂不支持此方法。", "This method is not available to desktop clients."));
        if (!typeof(Task).IsAssignableFrom(method.ReturnType)) return factory.Cached(method);
        if (method.ReturnType == typeof(Task)) return factory.CallVoidAsync(service, method, args ?? []);
        return typeof(RemoteServiceFactory).GetMethod("CallAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(factory, [service, method, args ?? []]);
    }
}
