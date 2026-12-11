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
                    var (messageType, payload) = await ReceiveMessageAsync(socket, publisher.MaxBinaryMessageBytes, sessionCts.Token);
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
                if (publisher is not null) previews.DetachPublisher(publisher);
            }

            if (publisher.ReplacedToken.IsCancellationRequested && socket.State == WebSocketState.Open)
                await TryCloseAsync(socket, CloseConflict, "Stream replaced or closed.");
            else if (socket.State == WebSocketState.CloseReceived)
                await TryCloseAsync(socket, socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure, socket.CloseStatusDescription ?? string.Empty);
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

        var supportsInteractive = context.Request.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] == DesktopProtocol.Version;
        var supportsTabs = context.Request.Headers[DesktopProtocol.BrowserPreviewTabsHeader] == DesktopProtocol.Version;
        BrowserPreviewDesktopSubscription subscription;
        try
        {
            subscription = await previews.SubscribeDesktopAsync(projectId, branchId, previewId, supportsInteractive, supportsTabs, context.RequestAborted);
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
                previews.UnsubscribeDesktop(subscription);
            }

            if (socket.State == WebSocketState.CloseReceived)
                await TryCloseAsync(socket, socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure, socket.CloseStatusDescription ?? string.Empty);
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
        var controlWait = publisher.OutboundControlReader.WaitToReadAsync(ct).AsTask();
        var inputWait = publisher.OutboundInputReader.WaitToReadAsync(ct).AsTask();
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var drained = false;
            while (publisher.OutboundControlReader.TryRead(out var controlJson))
            {
                drained = true;
                await SendTextAsync(socket, controlJson, ct);
            }
            if (publisher.OutboundInputReader.TryRead(out var inputJson))
            {
                drained = true;
                publisher.OnInputDequeued();
                await SendTextAsync(socket, inputJson, ct);
            }
            if (drained) continue;

            if (controlWait.IsCompleted)
            {
                if (!await controlWait) break;
                controlWait = publisher.OutboundControlReader.WaitToReadAsync(ct).AsTask();
                continue;
            }
            if (inputWait.IsCompleted)
            {
                if (!await inputWait) break;
                inputWait = publisher.OutboundInputReader.WaitToReadAsync(ct).AsTask();
                continue;
            }

            var completed = await Task.WhenAny(controlWait, inputWait);
            if (completed == controlWait)
            {
                if (!await controlWait) break;
                controlWait = publisher.OutboundControlReader.WaitToReadAsync(ct).AsTask();
            }
            else
            {
                if (!await inputWait) break;
                inputWait = publisher.OutboundInputReader.WaitToReadAsync(ct).AsTask();
            }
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

    private sealed record PublisherStatsEnvelope
    {
        public required string Type { get; init; }
        public double ActualFps { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public required string Quality { get; init; }
        public string? Encoding { get; init; }
        public BrowserPreviewViewport? Viewport { get; init; }
        public int JpegQuality { get; init; }
        public long Dropped { get; init; }
        public long BufferedBytes { get; init; }
    }

    private sealed record PublisherInputAckEnvelope
    {
        public required string Type { get; init; }
        public Guid? PreviewId { get; init; }
        public int ControlRevision { get; init; }
        public long InputSeq { get; init; }
        public bool Accepted { get; init; }
        public string? Reason { get; init; }
    }

    private sealed record PublisherBrowserLoginPreparedEnvelope
    {
        public required string Type { get; init; }
        public Guid UsageId { get; init; }
        public Guid PreviewId { get; init; }
        public bool Ready { get; init; }
        public long PageGeneration { get; init; }
        public int ControlRevision { get; init; }
        public string? Controller { get; init; }
        public string? DocumentOrigin { get; init; }
        public string? FormOrigin { get; init; }
        public bool HasPasswordField { get; init; }
        public bool HasCrossOriginIframe { get; init; }
        public string? Reason { get; init; }
    }

    private sealed record PublisherBrowserLoginResultEnvelope
    {
        public required string Type { get; init; }
        public Guid UsageId { get; init; }
        public Guid PreviewId { get; init; }
        public required string Status { get; init; }
        public string? OutcomeCode { get; init; }
        public string? ActualOrigin { get; init; }
    }

    private sealed record DesktopSettingsEnvelope
    {
        public required string Type { get; init; }
        public int Fps { get; init; }
        public int Height { get; init; }
        public required string Quality { get; init; }
    }

    private sealed record DesktopInputEnvelope
    {
        public required string Type { get; init; }
        public int ControlRevision { get; init; }
        public long InputSeq { get; init; }
        public Guid? TabId { get; init; }
        public uint? Epoch { get; init; }
        public required string Event { get; init; }
        public double? X { get; init; }
        public double? Y { get; init; }
        public int? ViewportWidth { get; init; }
        public int? ViewportHeight { get; init; }
        public string? Button { get; init; }
        public int? ClickCount { get; init; }
        public double? DeltaX { get; init; }
        public double? DeltaY { get; init; }
        public string? Key { get; init; }
        public string? Code { get; init; }
        public bool Repeat { get; init; }
        public IReadOnlyList<string>? Modifiers { get; init; }
        public string? Text { get; init; }
    }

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
                        Encoding = envelope.Encoding,
                        Viewport = envelope.Viewport,
                        JpegQuality = envelope.JpegQuality,
                        Dropped = envelope.Dropped,
                        BufferedBytes = envelope.BufferedBytes
                    };
                    return previews.AcceptPublisherStats(publisher, stats);
                }
                case "navigation_notice":
                    return doc.RootElement.TryGetProperty("reason", out var navigationReason) &&
                        navigationReason.ValueKind == JsonValueKind.String &&
                        previews.AcceptPublisherNavigationNotice(publisher, navigationReason.GetString());
                case "tabs_state":
                    return doc.RootElement.Deserialize<BrowserPreviewTabsState>(HarnessJson.Options) is { } tabs &&
                        previews.AcceptPublisherTabsState(publisher, tabs);
                case "tab_action_ack":
                    return doc.RootElement.Deserialize<BrowserPreviewTabActionAck>(HarnessJson.Options) is { } tabAck &&
                        previews.AcceptPublisherTabActionAck(publisher, tabAck);
                case "control_state":
                {
                    if (!doc.RootElement.TryGetProperty("controller", out var ctrlProp) || ctrlProp.ValueKind != JsonValueKind.String ||
                        !doc.RootElement.TryGetProperty("revision", out var revProp) || !revProp.TryGetInt32(out var revision))
                        return false;
                    if (doc.RootElement.TryGetProperty("preview_id", out var pidProp) && pidProp.ValueKind != JsonValueKind.Null &&
                        (pidProp.ValueKind != JsonValueKind.String || !Guid.TryParse(pidProp.GetString(), out var controlPreviewId) || controlPreviewId != publisher.PreviewId))
                        return false;
                    var applied = true;
                    if (doc.RootElement.TryGetProperty("applied", out var appProp))
                    {
                        if (appProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                        applied = appProp.GetBoolean();
                    }
                    string? reason = null;
                    if (doc.RootElement.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind != JsonValueKind.Null)
                    {
                        if (reasonProp.ValueKind != JsonValueKind.String) return false;
                        reason = reasonProp.GetString();
                    }
                    return previews.AcceptPublisherControlState(publisher, ctrlProp.GetString()!, revision, applied, reason);
                }
                case "input_ack":
                {
                    if (!doc.RootElement.TryGetProperty("control_revision", out _) ||
                        !doc.RootElement.TryGetProperty("input_seq", out _) ||
                        !doc.RootElement.TryGetProperty("accepted", out _))
                        return false;
                    var envelope = doc.RootElement.Deserialize<PublisherInputAckEnvelope>(HarnessJson.Options);
                    if (envelope is null) return false;
                    if (envelope.PreviewId is { } ackPreviewId && ackPreviewId != publisher.PreviewId)
                        return false;
                    var ack = new BrowserPreviewInputAck
                    {
                        ControlRevision = envelope.ControlRevision,
                        InputSeq = envelope.InputSeq,
                        Accepted = envelope.Accepted,
                        Reason = envelope.Reason
                    };
                    return previews.AcceptPublisherInputAck(publisher, ack);
                }
                case "browser_login_prepared":
                {
                    var envelope = doc.RootElement.Deserialize<PublisherBrowserLoginPreparedEnvelope>(HarnessJson.Options);
                    if (envelope is null) return false;
                    return previews.AcceptPublisherBrowserLoginPrepared(publisher, new BrowserPreviewLoginPrepared
                    {
                        UsageId = envelope.UsageId,
                        PreviewId = envelope.PreviewId,
                        Ready = envelope.Ready,
                        PageGeneration = envelope.PageGeneration,
                        ControlRevision = envelope.ControlRevision,
                        Controller = envelope.Controller,
                        DocumentOrigin = envelope.DocumentOrigin,
                        FormOrigin = envelope.FormOrigin,
                        HasPasswordField = envelope.HasPasswordField,
                        HasCrossOriginIframe = envelope.HasCrossOriginIframe,
                        Reason = envelope.Reason
                    });
                }
                case "login_result":
                {
                    var envelope = doc.RootElement.Deserialize<PublisherBrowserLoginResultEnvelope>(HarnessJson.Options);
                    if (envelope is null) return false;
                    return previews.AcceptPublisherBrowserLoginResult(publisher, new BrowserPreviewLoginResult
                    {
                        UsageId = envelope.UsageId,
                        PreviewId = envelope.PreviewId,
                        Status = envelope.Status,
                        OutcomeCode = envelope.OutcomeCode,
                        ActualOrigin = envelope.ActualOrigin
                    });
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
        var ackWait = subscription.InputAckReader.WaitToReadAsync(ct).AsTask();
        var frameWait = subscription.FrameReader.WaitToReadAsync(ct).AsTask();
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var drained = false;
            while (subscription.ControlReader.TryRead(out var json))
            {
                drained = true;
                await SendTextAsync(socket, json, ct);
            }
            while (subscription.InputAckReader.TryRead(out var ackJson))
            {
                drained = true;
                await SendTextAsync(socket, ackJson, ct);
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
            if (ackWait.IsCompleted)
            {
                if (!await ackWait) break;
                ackWait = subscription.InputAckReader.WaitToReadAsync(ct).AsTask();
                continue;
            }
            if (frameWait.IsCompleted)
            {
                if (!await frameWait) break;
                frameWait = subscription.FrameReader.WaitToReadAsync(ct).AsTask();
                continue;
            }

            var completed = await Task.WhenAny(controlWait, ackWait, frameWait);
            if (completed == controlWait)
            {
                if (!await controlWait) break;
                controlWait = subscription.ControlReader.WaitToReadAsync(ct).AsTask();
            }
            else if (completed == ackWait)
            {
                if (!await ackWait) break;
                ackWait = subscription.InputAckReader.WaitToReadAsync(ct).AsTask();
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
            while (subscription.InputAckReader.TryRead(out var ackTail))
                await SendTextAsync(socket, ackTail, ct);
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
                        catch (BusinessException ex) when (subscription.SupportsInteractive && ex.Code == BusinessErrorCodes.UnsupportedCapability)
                        {
                            previews.NotifySubscriberError(subscription, ex.Code, ex.Message);
                        }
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
                case "control":
                {
                    if (doc.RootElement.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.String)
                    {
                        previews.RequestControl(subscription, actionProp.GetString()!);
                    }
                    break;
                }
                case "input":
                {
                    var envelope = doc.RootElement.Deserialize<DesktopInputEnvelope>(HarnessJson.Options);
                    var input = envelope is null
                        ? null
                        : new BrowserPreviewInputCommand
                        {
                            ControlRevision = envelope.ControlRevision,
                            InputSeq = envelope.InputSeq,
                            TabId = envelope.TabId,
                            Epoch = envelope.Epoch,
                            Event = envelope.Event,
                            X = envelope.X,
                            Y = envelope.Y,
                            ViewportWidth = envelope.ViewportWidth,
                            ViewportHeight = envelope.ViewportHeight,
                            Button = envelope.Button,
                            ClickCount = envelope.ClickCount,
                            DeltaX = envelope.DeltaX,
                            DeltaY = envelope.DeltaY,
                            Key = envelope.Key,
                            Code = envelope.Code,
                            Repeat = envelope.Repeat,
                            Modifiers = envelope.Modifiers,
                            Text = envelope.Text
                        };
                    previews.ForwardDesktopInput(subscription, input);
                    break;
                }
                case "tab_action":
                    previews.RequestTabAction(subscription, doc.RootElement.Deserialize<BrowserPreviewTabActionCommand>(HarnessJson.Options));
                    break;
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
