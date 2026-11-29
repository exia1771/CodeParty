using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HarnessHub.Transports.Http;

/// <summary>WebSocket publisher (Receiver) and subscriber (Desktop) handlers for Browser Use live streaming.</summary>
internal static class BrowserPreviewWebSockets
{
    private const WebSocketCloseStatus CloseUnauthorized = (WebSocketCloseStatus)4401;
    private const WebSocketCloseStatus CloseForbidden = (WebSocketCloseStatus)4403;
    private const WebSocketCloseStatus CloseNotFound = (WebSocketCloseStatus)4404;
    private const WebSocketCloseStatus CloseConflict = (WebSocketCloseStatus)4409;
    private const WebSocketCloseStatus CloseGone = (WebSocketCloseStatus)4410;
    private const WebSocketCloseStatus CloseValidation = (WebSocketCloseStatus)4422;

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AuthRecheckInterval = TimeSpan.FromSeconds(5);

    public static async Task<IResult> HandleReceiverAsync(Guid projectId, HttpContext context, BrowserPreviewService previews)
    {
        if (!context.WebSockets.IsWebSocketRequest)
            return ApiResults.FromError(context, Fail.Validation("A WebSocket upgrade request is required for browser preview streaming."));

        var requestedProtocols = context.WebSockets.WebSocketRequestedProtocols;
        string? acceptedProtocol = null;
        if (requestedProtocols.Count > 0)
        {
            if (!requestedProtocols.Contains(DesktopProtocol.BrowserPreviewStreamSubprotocol, StringComparer.Ordinal))
                return ApiResults.FromError(context, Fail.Validation($"Subprotocol '{DesktopProtocol.BrowserPreviewStreamSubprotocol}' is required."));
            acceptedProtocol = DesktopProtocol.BrowserPreviewStreamSubprotocol;
        }

        var principal = context.Items.TryGetValue("harnesshub.principal", out var item) && item is ExecutionPrincipal found
            ? found
            : context.RequestServices.GetRequiredService<IPrincipalAccessor>().Current;
        var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        using var socket = await context.WebSockets.AcceptWebSocketAsync(acceptedProtocol);

        BrowserPreviewPublisherSession? publisher = null;
        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            handshakeCts.CancelAfter(HandshakeTimeout);
            var (helloKind, helloBytes) = await ReceiveMessageAsync(socket, BrowserPreviewStreamProtocol.MaxControlMessageBytes, handshakeCts.Token);
            if (helloKind != WebSocketMessageType.Text || helloBytes is null)
            {
                await TryCloseAsync(socket, CloseValidation, "Expected hello text frame.");
                return Results.Empty;
            }

            BrowserPreviewStreamHello? hello;
            try { hello = JsonSerializer.Deserialize<BrowserPreviewStreamHello>(helloBytes, HarnessJson.Options); }
            catch (JsonException) { hello = null; }
            if (hello is null)
            {
                await TryCloseAsync(socket, CloseValidation, "Invalid hello payload.");
                return Results.Empty;
            }

            try
            {
                publisher = await previews.AttachPublisherAsync(projectId, principal, hello, handshakeCts.Token);
            }
            catch (BusinessException exception)
            {
                await TryCloseAsync(socket, MapCloseStatus(exception.Code), exception.Code);
                return Results.Empty;
            }

            await SendTextAsync(socket, publisher.WelcomeJson, lifetime.Token);

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, publisher.ReplacedToken);
            var sendTask = PumpPublisherControlsAsync(socket, publisher, sessionCts.Token);
            var recheckTask = RecheckPublisherLoopAsync(socket, previews, publisher, sessionCts);
            try
            {
                while (!sessionCts.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    var (messageType, payload) = await ReceiveMessageAsync(socket, BrowserPreviewStreamProtocol.MaxBinaryMessageBytes, sessionCts.Token);
                    if (messageType == WebSocketMessageType.Close) break;
                    if (payload is null)
                    {
                        await TryCloseAsync(socket, WebSocketCloseStatus.MessageTooBig, "Message exceeds size limit.");
                        break;
                    }

                    if (messageType == WebSocketMessageType.Binary)
                    {
                        var accepted = previews.AcceptPublisherFrame(publisher, payload);
                        if (accepted is BrowserPreviewFrameAcceptStatus.InvalidFormat or BrowserPreviewFrameAcceptStatus.InvalidImage)
                        {
                            await TryCloseAsync(socket, CloseValidation, "Invalid binary frame.");
                            break;
                        }
                        if (accepted == BrowserPreviewFrameAcceptStatus.StaleSession)
                        {
                            await TryCloseAsync(socket, CloseConflict, "Preview session is no longer active.");
                            break;
                        }
                    }
                    else if (messageType == WebSocketMessageType.Text)
                    {
                        if (payload.Length > BrowserPreviewStreamProtocol.MaxControlMessageBytes)
                        {
                            await TryCloseAsync(socket, WebSocketCloseStatus.MessageTooBig, "Control message too large.");
                            break;
                        }
                        if (!await HandlePublisherTextAsync(socket, previews, publisher, payload, sessionCts.Token))
                        {
                            await TryCloseAsync(socket, CloseValidation, "Invalid control message.");
                            break;
                        }
                    }
                }
            }
            finally
            {
                sessionCts.Cancel();
                await Task.WhenAll(IgnoreCancelAsync(sendTask), IgnoreCancelAsync(recheckTask));
            }

            if (publisher.ReplacedToken.IsCancellationRequested && socket.State == WebSocketState.Open)
                await TryCloseAsync(socket, CloseConflict, "Stream replaced or closed.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            if (publisher is not null)
            {
                previews.DetachPublisher(publisher);
                publisher.Dispose();
            }
        }

        return Results.Empty;
    }

    public static async Task<IResult> HandleDesktopAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        HttpContext context,
        BrowserPreviewService previews)
    {
        if (!context.WebSockets.IsWebSocketRequest)
            return ApiResults.FromError(context, Fail.Validation("A WebSocket upgrade request is required for desktop preview observation."));

        var requestedProtocols = context.WebSockets.WebSocketRequestedProtocols;
        string? acceptedProtocol = null;
        if (requestedProtocols.Count > 0)
        {
            if (!requestedProtocols.Contains(DesktopProtocol.BrowserPreviewStreamSubprotocol, StringComparer.Ordinal))
                return ApiResults.FromError(context, Fail.Validation($"Subprotocol '{DesktopProtocol.BrowserPreviewStreamSubprotocol}' is required."));
            acceptedProtocol = DesktopProtocol.BrowserPreviewStreamSubprotocol;
        }

        BrowserPreviewDesktopSubscription subscription;
        try
        {
            subscription = await previews.SubscribeDesktopAsync(projectId, branchId, previewId, context.RequestAborted);
        }
        catch (BusinessException exception)
        {
            return ApiResults.FromError(context, exception);
        }

        var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        Guid? desktopSessionId = Guid.TryParse(context.Request.Headers[DesktopProtocol.SessionHeader], out var parsedSession) && parsedSession != Guid.Empty
            ? parsedSession
            : null;
        var presence = context.RequestServices.GetService<DesktopSessionPresence>();

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(acceptedProtocol);
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var sendTask = PumpDesktopOutboundAsync(socket, subscription, sessionCts);
            var recheckTask = RecheckDesktopLoopAsync(socket, previews, subscription, presence, desktopSessionId, sessionCts);

            try
            {
                while (!sessionCts.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    var (messageType, payload) = await ReceiveMessageAsync(socket, BrowserPreviewStreamProtocol.MaxControlMessageBytes, sessionCts.Token);
                    if (messageType == WebSocketMessageType.Close) break;
                    if (payload is null)
                    {
                        await TryCloseAsync(socket, WebSocketCloseStatus.MessageTooBig, "Control message too large.");
                        break;
                    }
                    if (messageType != WebSocketMessageType.Text) continue;
                    HandleDesktopControl(previews, subscription, payload);
                }
            }
            finally
            {
                sessionCts.Cancel();
                await Task.WhenAll(IgnoreCancelAsync(sendTask), IgnoreCancelAsync(recheckTask));
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            previews.UnsubscribeDesktop(subscription);
            subscription.Dispose();
        }

        return Results.Empty;
    }

    private static async Task PumpPublisherControlsAsync(WebSocket socket, BrowserPreviewPublisherSession publisher, CancellationToken ct)
    {
        await foreach (var json in publisher.OutboundControlReader.ReadAllAsync(ct))
        {
            if (socket.State != WebSocketState.Open) break;
            await SendTextAsync(socket, json, ct);
        }
    }

    private static async Task RecheckPublisherLoopAsync(
        WebSocket socket,
        BrowserPreviewService previews,
        BrowserPreviewPublisherSession publisher,
        CancellationTokenSource sessionCts)
    {
        using var timer = new PeriodicTimer(AuthRecheckInterval);
        while (await timer.WaitForNextTickAsync(sessionCts.Token))
        {
            if (socket.State != WebSocketState.Open) break;
            var ok = await previews.RevalidatePublisherAsync(publisher, sessionCts.Token);
            if (!ok)
            {
                await TryCloseAsync(socket, CloseConflict, "Preview authorization or route is no longer valid.");
                sessionCts.Cancel();
                break;
            }
        }
    }

    private sealed record PublisherStatsEnvelope(
        string Type,
        double ActualFps,
        int Width,
        int Height,
        string Quality,
        int JpegQuality,
        long Dropped,
        long BufferedBytes);

    private sealed record DesktopSettingsEnvelope(
        string Type,
        int Fps,
        int Height,
        string Quality);

    private static async Task<bool> HandlePublisherTextAsync(
        WebSocket socket,
        BrowserPreviewService previews,
        BrowserPreviewPublisherSession publisher,
        byte[] payload,
        CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
                return false;
            var type = typeProp.GetString();
            switch (type)
            {
                case "applied":
                {
                    if (!doc.RootElement.TryGetProperty("revision", out var revProp) || !revProp.TryGetInt32(out var revision) ||
                        !doc.RootElement.TryGetProperty("actual", out var actualProp))
                        return false;
                    var actual = actualProp.Deserialize<BrowserPreviewStreamActual>(HarnessJson.Options);
                    return actual is not null && previews.AcceptPublisherApplied(publisher, revision, actual);
                }
                case "stats":
                {
                    var envelope = doc.RootElement.Deserialize<PublisherStatsEnvelope>(HarnessJson.Options);
                    if (envelope is null) return false;
                    var stats = new BrowserPreviewStreamStats
                    {
                        ActualFps = envelope.ActualFps,
                        Width = envelope.Width,
                        Height = envelope.Height,
                        Quality = envelope.Quality,
                        JpegQuality = envelope.JpegQuality,
                        Dropped = envelope.Dropped,
                        BufferedBytes = envelope.BufferedBytes
                    };
                    return previews.AcceptPublisherStats(publisher, stats);
                }
                case "ping":
                    previews.TouchPublisherAlive(publisher);
                    await SendTextAsync(socket, "{\"type\":\"pong\"}", ct);
                    return true;
                case "pong":
                    previews.TouchPublisherAlive(publisher);
                    return true;
                default:
                    return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task PumpDesktopOutboundAsync(
        WebSocket socket,
        BrowserPreviewDesktopSubscription subscription,
        CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        var controlWait = subscription.ControlReader.WaitToReadAsync(ct).AsTask();
        var frameWait = subscription.FrameReader.WaitToReadAsync(ct).AsTask();
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var drained = false;
            while (subscription.ControlReader.TryRead(out var json))
            {
                drained = true;
                await SendTextAsync(socket, json, ct);
            }
            if (subscription.FrameReader.TryRead(out var packet))
            {
                drained = true;
                if (!subscription.IsPaused)
                    await socket.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, ct);
            }
            if (drained) continue;

            if (controlWait.IsCompleted)
            {
                if (!await controlWait) break;
                controlWait = subscription.ControlReader.WaitToReadAsync(ct).AsTask();
                continue;
            }
            if (frameWait.IsCompleted)
            {
                if (!await frameWait) break;
                frameWait = subscription.FrameReader.WaitToReadAsync(ct).AsTask();
                continue;
            }

            var completed = await Task.WhenAny(controlWait, frameWait);
            if (completed == controlWait)
            {
                if (!await controlWait) break;
                controlWait = subscription.ControlReader.WaitToReadAsync(ct).AsTask();
            }
            else
            {
                if (!await frameWait) break;
                frameWait = subscription.FrameReader.WaitToReadAsync(ct).AsTask();
            }
        }

        if (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            while (subscription.ControlReader.TryRead(out var tail))
                await SendTextAsync(socket, tail, ct);
            await TryCloseAsync(socket, CloseGone, "Preview closed.");
            sessionCts.Cancel();
        }
    }

    private static async Task RecheckDesktopLoopAsync(
        WebSocket socket,
        BrowserPreviewService previews,
        BrowserPreviewDesktopSubscription subscription,
        DesktopSessionPresence? presence,
        Guid? desktopSessionId,
        CancellationTokenSource sessionCts)
    {
        using var timer = new PeriodicTimer(AuthRecheckInterval);
        while (await timer.WaitForNextTickAsync(sessionCts.Token))
        {
            if (socket.State != WebSocketState.Open) break;
            if (presence is not null && desktopSessionId is { } sid)
                await presence.TouchAsync(sid, sessionCts.Token);
            var ok = await previews.RevalidateSubscriberAsync(subscription, sessionCts.Token);
            if (!ok)
            {
                await TryCloseAsync(socket, CloseGone, "Preview expired or invalidated.");
                sessionCts.Cancel();
                break;
            }
        }
    }

    private static void HandleDesktopControl(
        BrowserPreviewService previews,
        BrowserPreviewDesktopSubscription subscription,
        byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
                return;
            switch (typeProp.GetString())
            {
                case "settings":
                {
                    var envelope = doc.RootElement.Deserialize<DesktopSettingsEnvelope>(HarnessJson.Options);
                    var request = envelope is null
                        ? null
                        : new BrowserPreviewStreamSettingsRequest
                        {
                            Fps = envelope.Fps,
                            Height = envelope.Height,
                            Quality = envelope.Quality
                        };
                    if (request is not null && BrowserPreviewStreamProtocol.TryValidateSettings(request))
                    {
                        try { _ = previews.ApplyRequestedSettings(subscription.ProjectId, subscription.BranchId, subscription.PreviewId, request); }
                        catch (BusinessException) { /* Legacy snapshot previews ignore settings requests cleanly. */ }
                    }
                    break;
                }
                case "pause":
                {
                    if (doc.RootElement.TryGetProperty("paused", out var pausedProp) &&
                        pausedProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        previews.SetSubscriberPaused(subscription, pausedProp.GetBoolean());
                    }
                    break;
                }
            }
        }
        catch (JsonException) { }
    }

    private static async Task<(WebSocketMessageType Type, byte[]? Payload)> ReceiveMessageAsync(
        WebSocket socket,
        int maxBytes,
        CancellationToken ct)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        using var buffer = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(chunk.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    return (WebSocketMessageType.Close, null);
                if (buffer.Length + result.Count > maxBytes)
                    return (result.MessageType, null);
                if (result.Count > 0) buffer.Write(chunk, 0, result.Count);
                if (result.EndOfMessage)
                    return (result.MessageType, buffer.ToArray());
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static Task SendTextAsync(WebSocket socket, string json, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, ct);

    private static async Task TryCloseAsync(WebSocket socket, WebSocketCloseStatus status, string description)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(status, description, cts.Token);
        }
        catch { }
    }

    private static WebSocketCloseStatus MapCloseStatus(string code) => code switch
    {
        BusinessErrorCodes.TokenRevoked or BusinessErrorCodes.Unauthenticated or BusinessErrorCodes.DesktopUnauthorized => CloseUnauthorized,
        BusinessErrorCodes.Forbidden => CloseForbidden,
        BusinessErrorCodes.NotFound => CloseNotFound,
        BusinessErrorCodes.ParticipationStale or BusinessErrorCodes.ResourceBusy => CloseConflict,
        _ => CloseValidation
    };

    private static async Task IgnoreCancelAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
