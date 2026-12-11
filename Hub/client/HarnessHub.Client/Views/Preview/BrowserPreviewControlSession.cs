namespace HarnessHub.Client.Views.Preview;

internal enum BrowserControlPhase
{
    Observing = 0,
    RequestingTakeover = 1,
    Controlling = 2,
    PausedForVerification = 3,
    Unavailable = 4
}

internal enum BrowserMouseButton
{
    Left = 0,
    Middle = 1,
    Right = 2
}

internal enum BrowserQueuedInputKind
{
    MouseMove = 0,
    MouseDown = 1,
    MouseUp = 2,
    Wheel = 3,
    KeyDown = 4,
    KeyUp = 5,
    TextInput = 6,
    ReleaseAll = 7
}

internal readonly record struct BrowserInputPayload(
    BrowserQueuedInputKind Kind,
    double X = 0,
    double Y = 0,
    BrowserMouseButton Button = BrowserMouseButton.Left,
    double DeltaX = 0,
    double DeltaY = 0,
    string? Key = null,
    string[]? Modifiers = null,
    string? Text = null,
    int? ViewportWidth = null,
    int? ViewportHeight = null);

/// <summary>Represents one in-flight input event bound to a specific preview, transport epoch, control generation, and sequence.</summary>
internal sealed class PendingBrowserInput
{
    public required Guid PreviewId { get; init; }
    public required long TransportEpoch { get; init; }
    public required long ControlGeneration { get; init; }
    public required long Sequence { get; init; }
    public required BrowserInputPayload Payload { get; init; }
    public Guid? TabId { get; init; }
    public uint? TabEpoch { get; init; }
    public bool Accepted { get; private set; }
    public bool Completed { get; private set; }
    public string? RejectionReason { get; private set; }

    internal void MarkCompleted(bool accepted, string? rejectionReason)
    {
        Completed = true;
        Accepted = accepted;
        RejectionReason = rejectionReason;
    }
}

/// <summary>
/// Tracks takeover control generation, single in-flight serialized input dispatch with move/wheel coalescing,
/// object-identity + generation ack fencing, and dispatched held button/key release on focus loss or disconnect.
/// </summary>
internal sealed class BrowserPreviewControlSession
{
    private const int MaxQueuedInputs = 64;
    private const double MaxWheelDeltaPerEvent = 2000d;

    private readonly List<BrowserInputPayload> queued = [];
    private readonly List<(bool IsMouse, BrowserMouseButton Button, string? Key)> dispatchedHeldOrder = [];
    private readonly HashSet<BrowserMouseButton> dispatchedHeldButtons = [];
    private readonly HashSet<string> dispatchedHeldKeys = new(StringComparer.Ordinal);

    private long nextInputSeq;
    private double lastPointerX;
    private double lastPointerY;
    private int? lastPointerViewportWidth;
    private int? lastPointerViewportHeight;

    public Guid? PreviewId { get; private set; }
    public long TransportEpoch { get; private set; }
    public long ControlGeneration { get; private set; }
    public Guid? TabId { get; private set; }
    public uint? TabEpoch { get; private set; }
    public BrowserControlPhase Phase { get; private set; } = BrowserControlPhase.Observing;
    public PendingBrowserInput? InFlightInput { get; private set; }
    public int QueuedCount => queued.Count;
    public IReadOnlyCollection<BrowserMouseButton> DispatchedHeldButtons => dispatchedHeldButtons;
    public IReadOnlyCollection<string> DispatchedHeldKeys => dispatchedHeldKeys;
    public bool HasDispatchedHeldInputs => dispatchedHeldButtons.Count > 0 || dispatchedHeldKeys.Count > 0;
    public bool HasPendingFlush => InFlightInput is not null || queued.Count > 0;
    public string? LastStatusReason { get; private set; }

    public void BindContext(Guid? previewId, long transportEpoch)
    {
        if (PreviewId == previewId && TransportEpoch == transportEpoch) return;
        PreviewId = previewId;
        TransportEpoch = transportEpoch;
        TabId = null;
        TabEpoch = null;
        ClearActiveControlState(BrowserControlPhase.Observing, reason: null);
    }

    public void BindTab(Guid? tabId, uint? tabEpoch)
    {
        if (TabId == tabId && TabEpoch == tabEpoch) return;
        TabId = tabId;
        TabEpoch = tabEpoch;
        ClearActiveControlState(BrowserControlPhase.Observing, reason: null);
    }

    public void BeginTakeoverRequest()
    {
        if (PreviewId is null) return;
        Phase = BrowserControlPhase.RequestingTakeover;
        LastStatusReason = null;
    }

    public void ActivateControl(Guid previewId, long transportEpoch, long controlGeneration)
    {
        if (controlGeneration <= 0)
            throw new ArgumentOutOfRangeException(nameof(controlGeneration));

        PreviewId = previewId;
        TransportEpoch = transportEpoch;
        if (ControlGeneration != controlGeneration)
        {
            queued.Clear();
            InFlightInput = null;
            ClearHeldStateOnly();
            nextInputSeq = 0;
            ControlGeneration = controlGeneration;
        }
        Phase = BrowserControlPhase.Controlling;
        LastStatusReason = null;
    }

    public void SetPhaseWithoutControl(BrowserControlPhase phase, string? reason = null)
    {
        if (phase == BrowserControlPhase.Controlling)
            throw new ArgumentException("Use ActivateControl to enter Controlling phase.", nameof(phase));
        ClearActiveControlState(phase, reason);
    }

    public void UpdateLastPointer(double x, double y)
    {
        lastPointerX = x;
        lastPointerY = y;
    }

    /// <summary>
    /// Enqueues an input payload for serialized ordered dispatch (coalescing adjacent <c>mouse_move</c>
    /// and <c>wheel</c> events) and returns the next item to send immediately if no ack is currently in flight.
    /// </summary>
    public PendingBrowserInput? EnqueueInput(BrowserInputPayload payload)
    {
        if (!CanAcceptInput()) return null;

        if (payload.Kind is BrowserQueuedInputKind.MouseMove or BrowserQueuedInputKind.MouseDown or BrowserQueuedInputKind.MouseUp or BrowserQueuedInputKind.Wheel)
        {
            UpdateLastPointer(payload.X, payload.Y);
            lastPointerViewportWidth = payload.ViewportWidth;
            lastPointerViewportHeight = payload.ViewportHeight;
        }

        if (payload.Kind == BrowserQueuedInputKind.MouseMove &&
            queued.Count > 0 &&
            queued[^1].Kind == BrowserQueuedInputKind.MouseMove)
        {
            queued[^1] = payload;
        }
        else if (payload.Kind == BrowserQueuedInputKind.Wheel &&
                 queued.Count > 0 &&
                 queued[^1].Kind == BrowserQueuedInputKind.Wheel)
        {
            var prev = queued[^1];
            queued[^1] = prev with
            {
                X = payload.X,
                Y = payload.Y,
                ViewportWidth = payload.ViewportWidth,
                ViewportHeight = payload.ViewportHeight,
                DeltaX = Math.Clamp(prev.DeltaX + payload.DeltaX, -MaxWheelDeltaPerEvent, MaxWheelDeltaPerEvent),
                DeltaY = Math.Clamp(prev.DeltaY + payload.DeltaY, -MaxWheelDeltaPerEvent, MaxWheelDeltaPerEvent)
            };
        }
        else
        {
            if (queued.Count >= MaxQueuedInputs)
            {
                // Drop oldest coalescible move/wheel if queue is full rather than blocking user actions.
                var dropIdx = queued.FindIndex(item => item.Kind is BrowserQueuedInputKind.MouseMove or BrowserQueuedInputKind.Wheel);
                if (dropIdx >= 0) queued.RemoveAt(dropIdx);
                else return null;
            }
            if (payload.Kind == BrowserQueuedInputKind.Wheel)
            {
                payload = payload with
                {
                    DeltaX = Math.Clamp(payload.DeltaX, -MaxWheelDeltaPerEvent, MaxWheelDeltaPerEvent),
                    DeltaY = Math.Clamp(payload.DeltaY, -MaxWheelDeltaPerEvent, MaxWheelDeltaPerEvent)
                };
            }
            queued.Add(payload);
        }

        return TryDequeueForDispatch();
    }

    /// <summary>
    /// Completes the in-flight input only when the object reference AND (preview, transport epoch, control generation, sequence)
    /// match the active context. Stale callbacks from previous generations or disconnected transports have zero side effects.
    /// </summary>
    public bool TryCompletePending(PendingBrowserInput pending, bool accepted, string? reason, out PendingBrowserInput? nextToDispatch)
    {
        ArgumentNullException.ThrowIfNull(pending);
        nextToDispatch = null;

        if (PreviewId != pending.PreviewId ||
            TransportEpoch != pending.TransportEpoch ||
            ControlGeneration != pending.ControlGeneration ||
            ControlGeneration <= 0 ||
            !ReferenceEquals(InFlightInput, pending))
        {
            return false;
        }

        return FinalizeInFlight(accepted, reason, out nextToDispatch);
    }

    /// <summary>
    /// Completes by wire ack fields; ignores stale preview/epoch/generation even if <paramref name="sequence"/> equals the active generation's seq.
    /// </summary>
    public bool TryCompleteByWireAck(
        Guid previewId,
        long transportEpoch,
        long controlGeneration,
        long sequence,
        bool accepted,
        string? reason,
        out PendingBrowserInput? nextToDispatch)
    {
        nextToDispatch = null;
        if (PreviewId != previewId ||
            TransportEpoch != transportEpoch ||
            ControlGeneration != controlGeneration ||
            ControlGeneration <= 0 ||
            InFlightInput is null ||
            InFlightInput.Sequence != sequence)
        {
            return false;
        }

        return FinalizeInFlight(accepted, reason, out nextToDispatch);
    }

    /// <summary>
    /// Clears unsent queued inputs and builds deterministic LIFO release actions for any mouse buttons/keys already
    /// dispatched in the active generation (plus clears local held sets so repeated focus-loss events never double-release).
    /// </summary>
    public IReadOnlyList<PendingBrowserInput> ReleaseHeldInputs(bool emitRemoteReleases, bool useSingleReleaseAll = false)
    {
        if (!emitRemoteReleases)
        {
            queued.Clear();
            ClearHeldStateOnly();
            return [];
        }

        // Preserve any already-queued release commands while discarding unsent moves/presses/wheels.
        queued.RemoveAll(item => item.Kind is not (BrowserQueuedInputKind.MouseUp or BrowserQueuedInputKind.KeyUp or BrowserQueuedInputKind.ReleaseAll));

        if (dispatchedHeldOrder.Count == 0)
        {
            return [];
        }

        var snapshot = dispatchedHeldOrder.ToArray();
        ClearHeldStateOnly();

        if (!CanAcceptInput())
        {
            return [];
        }

        if (useSingleReleaseAll)
        {
            queued.Add(new BrowserInputPayload(BrowserQueuedInputKind.ReleaseAll));
        }
        else
        {
            for (var i = snapshot.Length - 1; i >= 0; i--)
            {
                var entry = snapshot[i];
                queued.Add(entry.IsMouse
                    ? new BrowserInputPayload(BrowserQueuedInputKind.MouseUp, X: lastPointerX, Y: lastPointerY, Button: entry.Button,
                        ViewportWidth: lastPointerViewportWidth, ViewportHeight: lastPointerViewportHeight)
                    : new BrowserInputPayload(BrowserQueuedInputKind.KeyUp, Key: entry.Key));
            }
        }

        var ready = new List<PendingBrowserInput>(1);
        if (TryDequeueForDispatch() is { } immediate)
        {
            ready.Add(immediate);
        }
        return ready;
    }

    /// <summary>
    /// Clears queued inputs and held tracking on an uncertain-delivery abort, returning a single
    /// <see cref="BrowserQueuedInputKind.ReleaseAll"/> event with the next sequence when control is still active.
    /// </summary>
    public PendingBrowserInput? PrepareUncertainAbortReleaseAll()
    {
        queued.Clear();
        ClearHeldStateOnly();
        if (!CanAcceptInput())
        {
            return null;
        }

        InFlightInput = null;
        return new PendingBrowserInput
        {
            PreviewId = PreviewId!.Value,
            TransportEpoch = TransportEpoch,
            ControlGeneration = ControlGeneration,
            Sequence = ++nextInputSeq,
            TabId = TabId,
            TabEpoch = TabEpoch,
            Payload = new BrowserInputPayload(BrowserQueuedInputKind.ReleaseAll)
        };
    }

    private bool FinalizeInFlight(bool accepted, string? reason, out PendingBrowserInput? nextToDispatch)
    {
        var completed = InFlightInput!;
        InFlightInput = null;
        completed.MarkCompleted(accepted, reason);

        if (!accepted)
        {
            LastStatusReason = reason;
            if (completed.Payload.Kind == BrowserQueuedInputKind.MouseDown)
                RemoveHeldButton(completed.Payload.Button);
            else if (completed.Payload.Kind == BrowserQueuedInputKind.KeyDown && !string.IsNullOrEmpty(completed.Payload.Key))
                RemoveHeldKey(completed.Payload.Key);
        }

        nextToDispatch = TryDequeueForDispatch();
        return true;
    }

    private PendingBrowserInput? TryDequeueForDispatch()
    {
        if (InFlightInput is not null || queued.Count == 0 || !CanAcceptInput())
        {
            return null;
        }

        var payload = queued[0];
        queued.RemoveAt(0);
        ApplyDispatchedHeldTransition(payload);

        var pending = new PendingBrowserInput
        {
            PreviewId = PreviewId!.Value,
            TransportEpoch = TransportEpoch,
            ControlGeneration = ControlGeneration,
            Sequence = ++nextInputSeq,
            TabId = TabId,
            TabEpoch = TabEpoch,
            Payload = payload
        };
        InFlightInput = pending;
        return pending;
    }

    private void ApplyDispatchedHeldTransition(BrowserInputPayload payload)
    {
        switch (payload.Kind)
        {
            case BrowserQueuedInputKind.MouseDown:
                if (dispatchedHeldButtons.Add(payload.Button))
                    dispatchedHeldOrder.Add((true, payload.Button, null));
                break;
            case BrowserQueuedInputKind.MouseUp:
                RemoveHeldButton(payload.Button);
                break;
            case BrowserQueuedInputKind.KeyDown when !string.IsNullOrEmpty(payload.Key):
                if (dispatchedHeldKeys.Add(payload.Key))
                    dispatchedHeldOrder.Add((false, default, payload.Key));
                break;
            case BrowserQueuedInputKind.KeyUp when !string.IsNullOrEmpty(payload.Key):
                RemoveHeldKey(payload.Key);
                break;
            case BrowserQueuedInputKind.ReleaseAll:
                ClearHeldStateOnly();
                break;
        }
    }

    private bool CanAcceptInput() =>
        PreviewId is not null && ControlGeneration > 0 && Phase == BrowserControlPhase.Controlling;

    private void ClearActiveControlState(BrowserControlPhase nextPhase, string? reason)
    {
        ControlGeneration = 0;
        nextInputSeq = 0;
        InFlightInput = null;
        queued.Clear();
        ClearHeldStateOnly();
        Phase = nextPhase;
        LastStatusReason = reason;
    }

    private void ClearHeldStateOnly()
    {
        dispatchedHeldOrder.Clear();
        dispatchedHeldButtons.Clear();
        dispatchedHeldKeys.Clear();
    }

    private void RemoveHeldButton(BrowserMouseButton button)
    {
        dispatchedHeldButtons.Remove(button);
        for (var i = dispatchedHeldOrder.Count - 1; i >= 0; i--)
        {
            if (dispatchedHeldOrder[i].IsMouse && dispatchedHeldOrder[i].Button == button)
            {
                dispatchedHeldOrder.RemoveAt(i);
                break;
            }
        }
    }

    private void RemoveHeldKey(string key)
    {
        dispatchedHeldKeys.Remove(key);
        for (var i = dispatchedHeldOrder.Count - 1; i >= 0; i--)
        {
            if (!dispatchedHeldOrder[i].IsMouse && string.Equals(dispatchedHeldOrder[i].Key, key, StringComparison.Ordinal))
            {
                dispatchedHeldOrder.RemoveAt(i);
                break;
            }
        }
    }
}
