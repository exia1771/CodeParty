using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Preview;

internal sealed record BrowserPreviewOutboundInput(
    Guid PreviewId,
    long TransportEpoch,
    long ControlGeneration,
    long InputSequence,
    BrowserInputPayload Payload,
    int? ViewportWidth = null,
    int? ViewportHeight = null,
    Guid? TabId = null,
    uint? TabEpoch = null);

internal sealed record BrowserPreviewControlUpdate(
    Guid PreviewId,
    string Controller,
    string AppliedController,
    long ControlGeneration,
    long AppliedGeneration,
    bool PausedForVerification = false,
    bool HeldByOtherViewer = false,
    string? Reason = null,
    bool OwnedBySelf = true);

internal sealed record BrowserPreviewControlAck(
    Guid PreviewId,
    long ControlGeneration,
    long InputSequence,
    bool Accepted,
    string? Reason = null);

internal sealed record BrowserPreviewViewportInfo(
    int ViewportWidth,
    int ViewportHeight,
    string? FrameEncoding = null);

/// <summary>
/// Client-side control and capability seam consumed by <see cref="BrowserPreviewWindow"/>.
/// Implemented directly by <see cref="StreamBrowserPreviewControlChannel"/> over <see cref="IBrowserPreviewStreamConnection"/>
/// (including <see cref="HarnessHub.Remote"/>'s <c>RemoteBrowserPreviewStream</c>) and by synthetic tests.
/// </summary>
internal interface IBrowserPreviewControlChannel
{
    bool SupportsControl { get; }
    bool SupportsOriginalQuality { get; }

    event Action<BrowserPreviewControlUpdate>? ControlStateReceived;
    event Action<BrowserPreviewControlAck>? InputAckReceived;
    event Action<BrowserPreviewViewportInfo>? ViewportInfoReceived;

    Task RequestTakeoverAsync(Guid previewId, CancellationToken cancellationToken);
    Task HandbackControlAsync(Guid previewId, long controlGeneration, string reason, CancellationToken cancellationToken);
    Task SendInputAsync(BrowserPreviewOutboundInput input, CancellationToken cancellationToken);
}

/// <summary>
/// Bridges an active <see cref="IBrowserPreviewStreamConnection"/> (such as <c>RemoteBrowserPreviewStream</c>)
/// into <see cref="IBrowserPreviewControlChannel"/> so capability negotiation, control transitions, input ACKs,
/// and outbound control/input frames share one path across real WebSocket streams and synthetic test channels.
/// </summary>
internal sealed class StreamBrowserPreviewControlChannel(
    Guid previewId,
    IBrowserPreviewStreamConnection stream) : IBrowserPreviewControlChannel
{
    private volatile bool supportsControl;
    private volatile bool supportsOriginalQuality;

    public bool SupportsControl => supportsControl;
    public bool SupportsOriginalQuality => supportsOriginalQuality;

    public event Action<BrowserPreviewControlUpdate>? ControlStateReceived;
    public event Action<BrowserPreviewControlAck>? InputAckReceived;
    public event Action<BrowserPreviewViewportInfo>? ViewportInfoReceived;

    public Task RequestTakeoverAsync(Guid requestedPreviewId, CancellationToken cancellationToken) =>
        stream.SendControlAsync(BrowserPreviewControlActions.Acquire, cancellationToken);

    public Task HandbackControlAsync(Guid requestedPreviewId, long controlGeneration, string reason, CancellationToken cancellationToken) =>
        stream.SendControlAsync(BrowserPreviewControlActions.Release, cancellationToken);

    public Task SendInputAsync(BrowserPreviewOutboundInput input, CancellationToken cancellationToken) =>
        stream.SendInputAsync(ToWireInputCommand(input), cancellationToken);

    internal void OnStateMessage(BrowserPreviewView? preview, BrowserPreviewStreamState? state)
    {
        if (state is not null)
        {
            supportsControl = state.ControlCapable;
            supportsOriginalQuality = HasOriginalQuality(state.SupportedQualities);
        }
        else if (preview is not null)
        {
            supportsControl = preview.ControlCapable;
        }

        var viewportWidth = state?.Stats?.Viewport is { Width: > 0, Height: > 0 } statsViewport
            ? statsViewport.Width
            : state?.Applied?.Viewport is { Width: > 0, Height: > 0 } appliedViewport
                ? appliedViewport.Width
                : state?.Applied is { Width: > 0, Height: > 0 } applied
                    ? applied.Width
                    : (preview?.Width ?? 0);
        var viewportHeight = state?.Stats?.Viewport is { Width: > 0, Height: > 0 } statsViewportH
            ? statsViewportH.Height
            : state?.Applied?.Viewport is { Width: > 0, Height: > 0 } appliedViewportH
                ? appliedViewportH.Height
                : state?.Applied is { Width: > 0, Height: > 0 } appliedH
                    ? appliedH.Height
                    : (preview?.Height ?? 0);
        var encoding = !string.IsNullOrWhiteSpace(state?.Stats?.Encoding)
            ? state!.Stats!.Encoding
            : state?.Applied?.Encoding;
        if ((viewportWidth > 0 && viewportHeight > 0) || !string.IsNullOrWhiteSpace(encoding))
        {
            ViewportInfoReceived?.Invoke(new BrowserPreviewViewportInfo(viewportWidth, viewportHeight, encoding));
        }

        if (state?.Control is { } control)
        {
            ControlStateReceived?.Invoke(ToControlUpdate(previewId, control, reasonOverride: null));
        }
    }

    internal void OnStatsMessage(BrowserPreviewStreamStats? stats)
    {
        if (stats is null) return;
        var viewportWidth = stats.Viewport is { Width: > 0, Height: > 0 } viewport ? viewport.Width : 0;
        var viewportHeight = stats.Viewport is { Width: > 0, Height: > 0 } viewportH ? viewportH.Height : 0;
        if ((viewportWidth > 0 && viewportHeight > 0) || !string.IsNullOrWhiteSpace(stats.Encoding))
        {
            ViewportInfoReceived?.Invoke(new BrowserPreviewViewportInfo(viewportWidth, viewportHeight, stats.Encoding));
        }
    }

    internal void OnControlMessage(BrowserPreviewControlState? control)
    {
        if (control is null) return;
        ControlStateReceived?.Invoke(ToControlUpdate(previewId, control, reasonOverride: null));
    }

    internal void OnControlRejectedMessage(BrowserPreviewControlRejected? rejected)
    {
        if (rejected is null) return;
        ControlStateReceived?.Invoke(ToControlUpdate(previewId, rejected.Control, reasonOverride: rejected.Reason));
    }

    internal void OnInputAckMessage(BrowserPreviewInputAck? ack)
    {
        if (ack is null) return;
        InputAckReceived?.Invoke(new BrowserPreviewControlAck(
            previewId,
            ack.ControlRevision,
            ack.InputSeq,
            ack.Accepted,
            ack.Reason));
    }

    internal static BrowserPreviewInputCommand ToWireInputCommand(BrowserPreviewOutboundInput input)
    {
        var payload = input.Payload;
        var isPointer = payload.Kind is BrowserQueuedInputKind.MouseMove
            or BrowserQueuedInputKind.MouseDown
            or BrowserQueuedInputKind.MouseUp
            or BrowserQueuedInputKind.Wheel;

        return new BrowserPreviewInputCommand
        {
            TabId = input.TabId,
            Epoch = input.TabEpoch,
            ControlRevision = input.ControlGeneration > int.MaxValue ? int.MaxValue : checked((int)input.ControlGeneration),
            InputSeq = input.InputSequence,
            Event = payload.Kind switch
            {
                BrowserQueuedInputKind.MouseMove => BrowserPreviewInputEvents.MouseMove,
                BrowserQueuedInputKind.MouseDown => BrowserPreviewInputEvents.MouseDown,
                BrowserQueuedInputKind.MouseUp => BrowserPreviewInputEvents.MouseUp,
                BrowserQueuedInputKind.Wheel => BrowserPreviewInputEvents.Wheel,
                BrowserQueuedInputKind.KeyDown => BrowserPreviewInputEvents.KeyDown,
                BrowserQueuedInputKind.KeyUp => BrowserPreviewInputEvents.KeyUp,
                BrowserQueuedInputKind.TextInput => BrowserPreviewInputEvents.TextInput,
                BrowserQueuedInputKind.ReleaseAll => BrowserPreviewInputEvents.ReleaseAll,
                _ => throw new ArgumentOutOfRangeException(nameof(input))
            },
            X = isPointer ? payload.X : null,
            Y = isPointer ? payload.Y : null,
            ViewportWidth = isPointer ? input.ViewportWidth : null,
            ViewportHeight = isPointer ? input.ViewportHeight : null,
            Button = payload.Kind is BrowserQueuedInputKind.MouseDown or BrowserQueuedInputKind.MouseUp
                ? payload.Button switch
                {
                    BrowserMouseButton.Left => BrowserPreviewMouseButtons.Left,
                    BrowserMouseButton.Middle => BrowserPreviewMouseButtons.Middle,
                    BrowserMouseButton.Right => BrowserPreviewMouseButtons.Right,
                    _ => BrowserPreviewMouseButtons.Left
                }
                : null,
            ClickCount = payload.Kind == BrowserQueuedInputKind.MouseDown ? 1 : null,
            DeltaX = payload.Kind == BrowserQueuedInputKind.Wheel ? payload.DeltaX : null,
            DeltaY = payload.Kind == BrowserQueuedInputKind.Wheel ? payload.DeltaY : null,
            Key = payload.Kind is BrowserQueuedInputKind.KeyDown or BrowserQueuedInputKind.KeyUp ? payload.Key : null,
            Modifiers = payload.Kind is BrowserQueuedInputKind.KeyDown or BrowserQueuedInputKind.KeyUp
                && payload.Modifiers is { Length: > 0 } modifiers
                ? modifiers
                : null,
            Text = payload.Kind == BrowserQueuedInputKind.TextInput ? payload.Text : null
        };
    }

    private static bool HasOriginalQuality(IReadOnlyList<string>? qualities)
    {
        if (qualities is null) return false;
        foreach (var quality in qualities)
        {
            if (string.Equals(quality, BrowserPreviewStreamQuality.Original, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static BrowserPreviewControlUpdate ToControlUpdate(
        Guid previewId,
        BrowserPreviewControlState control,
        string? reasonOverride)
    {
        var effectiveReason = !string.IsNullOrWhiteSpace(reasonOverride) ? reasonOverride : control.Reason;
        var heldByOther = string.Equals(effectiveReason, "already_controlled", StringComparison.Ordinal) ||
            (string.Equals(control.Controller, BrowserPreviewControllers.User, StringComparison.OrdinalIgnoreCase) &&
             !control.OwnedBySelf);
        var pausedForVerification = string.Equals(effectiveReason, "paused_for_verification", StringComparison.Ordinal);

        return new BrowserPreviewControlUpdate(
            previewId,
            control.Controller,
            control.AppliedController,
            control.Revision,
            control.AppliedRevision,
            PausedForVerification: pausedForVerification,
            HeldByOtherViewer: heldByOther,
            Reason: effectiveReason,
            OwnedBySelf: control.OwnedBySelf);
    }
}
