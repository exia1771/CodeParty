using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Updates;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Updates;
using HarnessHub.Domain;
using HarnessHub.Transports;

namespace HarnessHub.Service;

internal sealed partial class TenantGateway(NativeCredentialResolver credentials, LinkedDeviceRegistry devices)
{
    private const long BodyLimit = 64L * 1024 * 1024;
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Host", "Content-Length", TenantCredential.WorkerHeader, TenantCredential.LinkedHeader, TenantCredential.ChatSendHeader,
        "Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto"
    };

    public static void Map(WebApplication host, ServerSettings settings)
    {
        host.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                ValidateHostAndOrigin(context, settings);
                if (context.Request.ContentLength > BodyLimit)
                    throw new GatewayFailure(413, "PAYLOAD_TOO_LARGE", "The request exceeds the gateway body limit.");
                await next(context);
            }
            catch (GatewayFailure failure)
            {
                await WriteLocalizedErrorAsync(context, failure.StatusCode, failure.Code, failure.Message);
            }
            catch (JsonException)
            {
                await WriteLocalizedErrorAsync(context, 422, "VALIDATION_ERROR", "The request is not valid contract JSON.");
            }
            catch (BadHttpRequestException failure)
            {
                await WriteLocalizedErrorAsync(context, failure.StatusCode == 413 ? 413 : 422, "VALIDATION_ERROR", "The request body could not be read.");
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested || host.Lifetime.ApplicationStopping.IsCancellationRequested)
            { context.Abort(); }
            catch (Exception)
            {
                await WriteLocalizedErrorAsync(context, 503, "SERVICE_UNREACHABLE", "The tenant service is unavailable; retry shortly.");
            }
        });

        static Task WriteLocalizedErrorAsync(HttpContext context, int statusCode, string code, string message)
        {
            var lang = HarnessHub.Contracts.Localization.HarnessLanguage.ParseAcceptLanguage(
                context.Request.Headers.AcceptLanguage.ToString());
            return WriteErrorAsync(context, statusCode, code, ServiceText.LocalizeGatewayMessage(message, lang));
        }

        host.MapGet("/health/live", () => Results.Json(new { status = "alive", mode = "tenant_gateway" }, HarnessJson.Options));
        host.MapGet("/health/ready", () => Results.Json(new { status = "ready", mode = "tenant_gateway", database = "not_applicable" }, HarnessJson.Options));

        // The gateway owns the public release files; checking for an update must not start a
        // tenant worker or require a tenant credential.
        var updates = new UpdateCatalog(new HarnessHubServerOptions());
        host.MapGet("/updates/latest.json", (HttpContext context) => UpdateEndpoints.Latest(updates, context));
        host.MapGet(UpdateManifest.PortablePath, (HttpContext context) => UpdateEndpoints.Latest(updates, context, portable: true));
        host.MapGet("/updates/packages/{fileName}", (string fileName, HttpContext context) => UpdateEndpoints.Package(updates, fileName, context));

        host.MapGet("/api/v1/meta", async (HttpContext context, TenantRegistry registry, TenantWorkers workers, TenantGateway gateway) =>
        {
            if (!context.Request.Headers.ContainsKey("Authorization"))
            {
                var advertiseUpdates =
                    context.Request.Headers[DesktopProtocol.UpdatesHeader] == DesktopProtocol.UpdatesVersion;
                await Results.Json(new { request_id = "req-" + Guid.NewGuid().ToString("N"), data = PublicMeta(advertiseUpdates) }, HarnessJson.Options).ExecuteAsync(context);
                return;
            }
            await gateway.RouteAsync(context, registry, workers, host.Lifetime);
        });
        host.MapGet("/desktop/v1/tenants/bootstrap", (HttpContext context, TenantRegistry registry) =>
        {
            RequireVersion(context);
            if (!registry.IsEnrollmentToken(Bearer(context)))
                throw new GatewayFailure(401, "DESKTOP_UNAUTHORIZED", "A server enrollment credential is required.");
            return Results.Json(new { valid = true, mode = "tenant_gateway" }, HarnessJson.Options);
        });
        host.MapPost("/desktop/v1/tenants/enroll", async (HttpContext context, TenantRegistry registry) =>
        {
            RequireVersion(context);
            if (context.Request.ContentLength > 4096)
                throw new GatewayFailure(413, "PAYLOAD_TOO_LARGE", "The enrollment request exceeds 4 KiB.");
            using var bounded = new MemoryStream();
            var buffer = new byte[1024];
            while (true)
            {
                var read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted);
                if (read == 0) break;
                if (bounded.Length + read > 4096)
                    throw new GatewayFailure(413, "PAYLOAD_TOO_LARGE", "The enrollment request exceeds 4 KiB.");
                await bounded.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
            }
            var request = JsonSerializer.Deserialize<TenantEnrollmentRequest>(bounded.ToArray(), HarnessJson.Options)
                ?? throw new GatewayFailure(422, "VALIDATION_ERROR", "An enrollment request is required.");
            if (context.Request.Headers.ContainsKey(DesktopProtocol.ClientIdHeader) && ClientId(context) != request.ClientId)
                throw new GatewayFailure(403, "FORBIDDEN", "The enrollment header and client identity do not match.");
            var result = await registry.EnrollAsync(request, Bearer(context), context.RequestAborted);
            await Results.Json(result, HarnessJson.Options).ExecuteAsync(context);
        });
        MapDevices(host);
        host.MapFallback("/{**path}", async (HttpContext context, TenantRegistry registry, TenantWorkers workers, TenantGateway gateway) =>
            await gateway.RouteAsync(context, registry, workers, host.Lifetime));
    }

    private async Task RouteAsync(HttpContext context, TenantRegistry registry, TenantWorkers workers, IHostApplicationLifetime lifetime)
    {
        var desktop = context.Request.Path.StartsWithSegments("/desktop/v1");
        var native = context.Request.Path.StartsWithSegments("/api/v1") || context.Request.Path.StartsWithSegments("/mcp");
        if (!desktop && !native) throw new GatewayFailure(404, "NOT_FOUND", "The requested endpoint does not exist.");
        var token = Bearer(context);
        CancellationToken revoked = default;
        var chatSend = false;
        TenantRecord? tenant;
        if (desktop)
        {
            RequireVersion(context);
            var clientId = ClientId(context);
            tenant = registry.AuthenticateDesktop(token, clientId) ?? devices.Authenticate(token, clientId, out revoked, out chatSend);
            if (revoked.CanBeCanceled && context.WebSockets.IsWebSocketRequest)
                throw new GatewayFailure(403, "FORBIDDEN", "Device access is read-only.");
        }
        else
        {
            tenant = await credentials.ResolveAsync(token, context.Request.Path, context.RequestAborted);
        }
        if (tenant is null)
            throw new GatewayFailure(401, desktop ? "DESKTOP_UNAUTHORIZED" : "UNAUTHENTICATED", "The credential does not authorize this tenant route.");
        using var disconnect = revoked.Register(context.Abort);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping, revoked);
        var worker = await workers.GetAsync(tenant, cancellation.Token);
        if (context.WebSockets.IsWebSocketRequest)
        {
            await ProxyWebSocketAsync(context, worker, cancellation.Token);
            return;
        }
        // Concatenate only onto a fixed, validated loopback authority. No request-supplied
        // host, forwarded header or absolute URI can become a proxy destination.
        var target = new Uri(worker.Address.GetLeftPart(UriPartial.Authority) + context.Request.Path + context.Request.QueryString);
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding") ||
            context.Request.Method is "POST" or "PUT" or "PATCH")
            request.Content = new StreamContent(context.Request.Body);
        var connectionHeaders = context.Request.Headers.Connection.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var header in context.Request.Headers)
        {
            if (revoked.CanBeCanceled && header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) continue;
            if (HopHeaders.Contains(header.Key) || connectionHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase)) continue;
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()) && request.Content is not null)
                request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
        if (request.Content is not null && context.Request.ContentLength is { } length)
            request.Content.Headers.ContentLength = length;
        request.Headers.TryAddWithoutValidation(TenantCredential.WorkerHeader, worker.InternalKey);
        if (revoked.CanBeCanceled)
        {
            request.Headers.Add(TenantCredential.LinkedHeader, ClientId(context).ToString("D"));
            if (chatSend) request.Headers.Add(TenantCredential.ChatSendHeader, "1");
        }
        using var response = await worker.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
        context.Response.StatusCode = (int)response.StatusCode;
        var responseConnection = response.Headers.TryGetValues("Connection", out var values)
            ? values.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToArray()
            : Array.Empty<string>();
        foreach (var header in response.Headers.Concat(response.Content.Headers))
        {
            if (HopHeaders.Contains(header.Key) || responseConnection.Contains(header.Key, StringComparer.OrdinalIgnoreCase)) continue;
            context.Response.Headers[header.Key] = header.Value.ToArray();
        }
        if (response.IsSuccessStatusCode && context.Request.Path.Equals("/desktop/v1/connection", StringComparison.OrdinalIgnoreCase))
        {
            var probe = await JsonSerializer.DeserializeAsync<DesktopProbeResult>(await response.Content.ReadAsStreamAsync(cancellation.Token),
                HarnessJson.Options, cancellation.Token) ?? throw new InvalidOperationException("The tenant handshake is invalid.");
            if (probe.TenantId != tenant.TenantId)
                throw new GatewayFailure(503, "SERVICE_UNREACHABLE", "The tenant worker identity did not match its route.");
            await context.Response.WriteAsJsonAsync(probe, HarnessJson.Options, cancellation.Token);
            return;
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
        var bytes = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(bytes, cancellation.Token);
            if (read == 0) break;
            await context.Response.Body.WriteAsync(bytes.AsMemory(0, read), cancellation.Token);
            await context.Response.Body.FlushAsync(cancellation.Token);
        }
    }

    private static async Task ProxyWebSocketAsync(HttpContext context, TenantWorker worker, CancellationToken cancellationToken)
    {
        var wsUri = new UriBuilder(worker.Address)
        {
            Scheme = "wss",
            Path = context.Request.Path,
            Query = context.Request.QueryString.HasValue ? context.Request.QueryString.Value!.TrimStart('?') : string.Empty
        }.Uri;

        using var upstream = new ClientWebSocket();
        upstream.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        foreach (var protocol in context.WebSockets.WebSocketRequestedProtocols)
            upstream.Options.AddSubProtocol(protocol);

        var connectionHeaders = context.Request.Headers.Connection.ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var header in context.Request.Headers)
        {
            if (HopHeaders.Contains(header.Key) ||
                header.Key.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase) ||
                connectionHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
                continue;
            upstream.Options.SetRequestHeader(header.Key, header.Value.ToString());
        }
        upstream.Options.SetRequestHeader(TenantCredential.WorkerHeader, worker.InternalKey);

        try
        {
            await upstream.ConnectAsync(wsUri, worker.Client, cancellationToken);
        }
        catch (WebSocketException)
        {
            throw new GatewayFailure(502, "SERVICE_UNREACHABLE", "The tenant WebSocket endpoint rejected the connection.");
        }

        var maxBinaryMessageBytes =
            context.Request.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] == DesktopProtocol.Version
                ? BrowserPreviewStreamProtocol.MaxLargeBinaryMessageBytes
                : BrowserPreviewStreamProtocol.MaxBinaryMessageBytes;

        using var downstream = await context.WebSockets.AcceptWebSocketAsync(upstream.SubProtocol);
        using var bridgeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var upToDown = PumpWebSocketAsync(upstream, downstream, maxBinaryMessageBytes, bridgeCts.Token);
        var downToUp = PumpWebSocketAsync(downstream, upstream, maxBinaryMessageBytes, bridgeCts.Token);
        await Task.WhenAny(upToDown, downToUp);
        bridgeCts.Cancel();
        try { await Task.WhenAll(upToDown, downToUp); }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
    }

    private static async Task PumpWebSocketAsync(WebSocket source, WebSocket destination, long maxBinaryMessageBytes, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            long messageBytes = 0;
            while (!cancellationToken.IsCancellationRequested && source.State == WebSocketState.Open)
            {
                var result = await source.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (destination.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await destination.CloseOutputAsync(
                            source.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                            source.CloseStatusDescription ?? string.Empty,
                            closeTimeout.Token);
                    }
                    break;
                }

                messageBytes += result.Count;
                var limit = result.MessageType == WebSocketMessageType.Binary
                    ? maxBinaryMessageBytes
                    : BrowserPreviewStreamProtocol.MaxControlMessageBytes;
                if (messageBytes > limit)
                {
                    if (destination.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await destination.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Message too big.", closeTimeout.Token);
                    }
                    break;
                }

                if (destination.State != WebSocketState.Open) break;
                await destination.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, cancellationToken);
                if (result.EndOfMessage) messageBytes = 0;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ValidateHostAndOrigin(HttpContext context, ServerSettings settings)
    {
        if (!settings.AllowedHosts.Contains(context.Request.Host.Host, StringComparer.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(context.Request.Headers.Origin))
            throw new GatewayFailure(403, "FORBIDDEN", "The request Host or browser Origin is not allowed.");
    }

    private static string Bearer(HttpContext context)
    {
        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter) || header.Parameter.Length > 512)
            throw new GatewayFailure(401, "DESKTOP_UNAUTHORIZED", "A bearer credential is required.");
        return header.Parameter;
    }

    private static Guid ClientId(HttpContext context) =>
        Guid.TryParse(context.Request.Headers[DesktopProtocol.ClientIdHeader], out var clientId) && clientId != Guid.Empty
            ? clientId : throw new GatewayFailure(401, "DESKTOP_UNAUTHORIZED", "A stable client installation identity is required.");

    private static void RequireVersion(HttpContext context)
    {
        if (context.Request.Headers[DesktopProtocol.VersionHeader] != DesktopProtocol.Version)
            throw new GatewayFailure(409, "UNSUPPORTED_CONTRACT_VERSION", "Desktop protocol version 1 is required.");
    }

    private static MetaView PublicMeta(bool advertiseUpdates) => new()
    {
        ProductName = ContractInfo.ProductName,
        ApplicationVersion = ContractInfo.ApplicationVersion,
        ContractVersion = ContractInfo.Version,
        HubInstanceId = null,
        ServerTime = DateTimeOffset.UtcNow,
        Entries = new MetaEntriesView
        {
            Http = true, Mcp = true, EventStream = true, A2a = false, DelegationRetired = true,
            Updates = advertiseUpdates
        },
        Limits = new MetaLimits
        {
            PageDefault = BusinessLimits.DefaultPageSize, PageMax = BusinessLimits.MaxPageSize,
            TeamMembers = BusinessLimits.TeamMembers, ActiveRunsPerProject = BusinessLimits.ActiveRunsPerProject,
            RootTaskDescendants = BusinessLimits.RootTaskDescendants, SpanDepth = BusinessLimits.SpanDepth,
            SpansPerRun = BusinessLimits.SpansPerRun, CommandBodyBytes = BusinessLimits.CommandBodyBytes
        },
        UiCapabilities = Array.Empty<string>(),
        ProtocolSupport = new[] { "http/business-1.0", "desktop/1", "tenant-gateway/1" }
    };

    private static async Task WriteErrorAsync(HttpContext context, int status, string code, string message)
    {
        if (context.Response.HasStarted) { context.Abort(); return; }
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new
        {
            request_id = "req-" + Guid.NewGuid().ToString("N"),
            error = new { code, message, retryable = status == 503 }
        }, HarnessJson.Options, context.RequestAborted);
    }

}
