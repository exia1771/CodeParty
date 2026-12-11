using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Preview;

public partial class BrowserPreviewWindow
{
    private static readonly TimeSpan DefaultInputAckTimeout = TimeSpan.FromSeconds(5);
    internal static TimeSpan? InputAckTimeoutOverride { get; set; }

    private readonly BrowserPreviewControlSession controlSession = new();
    private readonly BrowserPreviewImeTracker imeTracker = new();
    private readonly object controlChannelGate = new();

    private IBrowserPreviewControlChannel? subscribedControlChannel;
    private Action<BrowserPreviewControlUpdate>? controlStateHandler;
    private Action<BrowserPreviewControlAck>? inputAckHandler;
    private Action<BrowserPreviewViewportInfo>? viewportInfoHandler;
    private CancellationTokenSource? inFlightAckTimeoutCts;

    private int logicalViewportWidth;
    private int logicalViewportHeight;
    private string? lastFrameEncoding;
    private bool heldByOtherViewer;
    private bool pausedForVerification;
    private bool isDraggingPointer;
    private Point? routedPointerPositionForTest;
    private bool pendingHandbackAfterRelease;
    private string? pendingHandbackReason;
    private string? controlFeedbackNotice;
    private bool controlFeedbackIsAccent;

    internal BrowserControlPhase ControlPhaseForTest => controlSession.Phase;
    internal long ControlGenerationForTest => controlSession.ControlGeneration;
    internal int LogicalViewportWidthForTest => logicalViewportWidth;
    internal int LogicalViewportHeightForTest => logicalViewportHeight;
    internal string? FrameEncodingForTest => lastFrameEncoding;
    internal bool IsTakeoverEnabledForTest => TakeoverToggleButton.IsEnabled;
    internal string TakeoverButtonTextForTest => TakeoverToggleText.Text;
    internal string LiveModeBadgeTextForTest => LiveModeBadgeText.Text;
    internal bool IsOriginalQualityEnabledForTest => QualityOriginalRadio.IsEnabled;
    internal bool IsOriginalQualityCheckedForTest => QualityOriginalRadio.IsChecked == true;
    internal bool HasDispatchedHeldInputsForTest => controlSession.HasDispatchedHeldInputs;
    internal PendingBrowserInput? InFlightInputForTest => controlSession.InFlightInput;
    internal bool IsImeComposingForTest => imeTracker.IsComposing;

    private IBrowserPreviewControlChannel? ActiveControlChannel
    {
        get { lock (controlChannelGate) return subscribedControlChannel; }
    }

    private bool SupportsOriginalQuality =>
        ActiveControlChannel is { SupportsOriginalQuality: true }
        && currentStreamState?.Capable == true;

    private bool SupportsControl =>
        isStreamMode
        && currentStreamState?.Capable == true
        && ActiveControlChannel is { SupportsControl: true };

    private int EffectiveViewportWidth => logicalViewportWidth > 0 ? logicalViewportWidth : displayedWidth;
    private int EffectiveViewportHeight => logicalViewportHeight > 0 ? logicalViewportHeight : displayedHeight;

    private void InitializeControlHost()
    {
        TextCompositionManager.AddPreviewTextInputStartHandler(ViewportSurface, OnViewportTextInputStart);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(ViewportSurface, OnViewportTextInputUpdate);
        TextCompositionManager.AddPreviewTextInputHandler(ViewportSurface, OnViewportTextInput);
        Deactivated += OnWindowDeactivated;
        IsVisibleChanged += OnWindowIsVisibleChanged;
        UpdateControlUi();
    }

    private void DisposeControlHost()
    {
        Deactivated -= OnWindowDeactivated;
        IsVisibleChanged -= OnWindowIsVisibleChanged;
        TextCompositionManager.RemovePreviewTextInputStartHandler(ViewportSurface, OnViewportTextInputStart);
        TextCompositionManager.RemovePreviewTextInputUpdateHandler(ViewportSurface, OnViewportTextInputUpdate);
        TextCompositionManager.RemovePreviewTextInputHandler(ViewportSurface, OnViewportTextInput);
        CancelInFlightAckTimeout();
        DetachControlChannel(subscribedControlChannel);
        ReleaseControlInputs(emitRemoteReleases: false);
    }

    private void AttachControlChannel(IBrowserPreviewControlChannel? channel, Guid previewId, long connectionEpoch)
    {
        lock (controlChannelGate)
        {
            DetachControlChannelLocked(subscribedControlChannel);
            if (channel is null) return;

            subscribedControlChannel = channel;
            controlStateHandler = update =>
                _ = Dispatcher.BeginInvoke(() => HandleRemoteControlUpdate(previewId, connectionEpoch, update));
            inputAckHandler = ack =>
                _ = Dispatcher.BeginInvoke(() => HandleRemoteInputAck(previewId, connectionEpoch, ack));
            viewportInfoHandler = info =>
                _ = Dispatcher.BeginInvoke(() => HandleRemoteViewportInfo(previewId, connectionEpoch, info));

            channel.ControlStateReceived += controlStateHandler;
            channel.InputAckReceived += inputAckHandler;
            channel.ViewportInfoReceived += viewportInfoHandler;
        }
    }

    private void DetachControlChannel(IBrowserPreviewControlChannel? channel)
    {
        lock (controlChannelGate)
        {
            DetachControlChannelLocked(channel);
        }
    }

    private void DetachControlChannelLocked(IBrowserPreviewControlChannel? channel)
    {
        if (channel is null || !ReferenceEquals(channel, subscribedControlChannel)) return;
        if (controlStateHandler is not null) channel.ControlStateReceived -= controlStateHandler;
        if (inputAckHandler is not null) channel.InputAckReceived -= inputAckHandler;
        if (viewportInfoHandler is not null) channel.ViewportInfoReceived -= viewportInfoHandler;
        subscribedControlChannel = null;
        controlStateHandler = null;
        inputAckHandler = null;
        viewportInfoHandler = null;
    }

    private void ResetControlContextOnStreamStop()
    {
        ResetTabsState();
        CancelInFlightAckTimeout();
        ReleaseControlInputs(emitRemoteReleases: false);
        pendingHandbackAfterRelease = false;
        pendingHandbackReason = null;
        heldByOtherViewer = false;
        pausedForVerification = false;
        controlFeedbackNotice = null;
        controlFeedbackIsAccent = false;
        var nextEpoch = Volatile.Read(ref transportEpoch);
        controlSession.BindContext(currentPreview, nextEpoch);
        UpdateControlUi();
    }

    private void HandleRemoteViewportInfo(Guid previewId, long connectionEpoch, BrowserPreviewViewportInfo info)
    {
        if (closed || isInvalidated || currentPreview != previewId || Volatile.Read(ref transportEpoch) != connectionEpoch)
            return;
        if (tabsState is null && Volatile.Read(ref receivedTabEpoch) == 0 && info.ViewportWidth > 0 && info.ViewportHeight > 0)
        {
            logicalViewportWidth = info.ViewportWidth;
            logicalViewportHeight = info.ViewportHeight;
        }
        var encodingChanged = false;
        if (!string.IsNullOrWhiteSpace(info.FrameEncoding) &&
            !string.Equals(lastFrameEncoding, info.FrameEncoding, StringComparison.Ordinal))
        {
            lastFrameEncoding = info.FrameEncoding;
            encodingChanged = true;
        }
        if (encodingChanged)
        {
            UpdateSettingsUiAvailability();
        }
        UpdateStatusBar();
    }

    private void HandleRemoteControlUpdate(Guid previewId, long connectionEpoch, BrowserPreviewControlUpdate update)
    {
        if (closed || isInvalidated || currentPreview != previewId || Volatile.Read(ref transportEpoch) != connectionEpoch)
            return;
        if (update.PreviewId != previewId) return;

        pausedForVerification = update.PausedForVerification;
        var ownedBySelf = update.OwnedBySelf && !update.HeldByOtherViewer;
        heldByOtherViewer = update.HeldByOtherViewer ||
            (string.Equals(update.Controller, "user", StringComparison.OrdinalIgnoreCase) && !update.OwnedBySelf);

        var controllerIsUser = string.Equals(update.Controller, "user", StringComparison.OrdinalIgnoreCase);
        var appliedControllerIsUser = string.Equals(update.AppliedController, "user", StringComparison.OrdinalIgnoreCase);

        if (ownedBySelf &&
            !pausedForVerification &&
            controllerIsUser &&
            appliedControllerIsUser &&
            update.ControlGeneration > 0 &&
            update.AppliedGeneration == update.ControlGeneration)
        {
            var newlyControlling = controlSession.Phase != BrowserControlPhase.Controlling ||
                controlSession.ControlGeneration != update.AppliedGeneration;
            if (newlyControlling)
            {
                CancelInFlightAckTimeout();
            }
            pendingHandbackAfterRelease = false;
            pendingHandbackReason = null;
            controlSession.ActivateControl(previewId, connectionEpoch, update.AppliedGeneration);
            if (newlyControlling)
            {
                SetControlFeedbackNotice(Loc.T("Preview.0234"), isAccent: true);
                if (IsActive) ViewportSurface.Focus();
            }
        }
        else if (ownedBySelf &&
                 controllerIsUser &&
                 !pausedForVerification)
        {
            // Hub accepted acquire, waiting for Receiver control_state confirmation before enabling input.
            CancelInFlightAckTimeout();
            ReleaseControlInputs(emitRemoteReleases: false);
            pendingHandbackAfterRelease = false;
            pendingHandbackReason = null;
            controlSession.SetPhaseWithoutControl(BrowserControlPhase.RequestingTakeover, update.Reason);
            ClearControlFeedbackNotice();
        }
        else
        {
            var wasControlling = controlSession.Phase == BrowserControlPhase.Controlling;
            var wasRequesting = controlSession.Phase == BrowserControlPhase.RequestingTakeover;
            CancelInFlightAckTimeout();
            ReleaseControlInputs(emitRemoteReleases: false);
            pendingHandbackAfterRelease = false;
            pendingHandbackReason = null;

            if (pausedForVerification)
            {
                controlSession.SetPhaseWithoutControl(BrowserControlPhase.PausedForVerification, update.Reason);
                SetControlFeedbackNotice(Loc.T("Preview.0233"), isAccent: false);
            }
            else if (heldByOtherViewer)
            {
                controlSession.SetPhaseWithoutControl(BrowserControlPhase.Unavailable, update.Reason);
                SetControlFeedbackNotice(Loc.T("Preview.0237"), isAccent: false);
            }
            else
            {
                controlSession.SetPhaseWithoutControl(BrowserControlPhase.Observing, update.Reason);
                if ((wasControlling || wasRequesting || (!controlFeedbackIsAccent && !string.IsNullOrWhiteSpace(controlFeedbackNotice))) &&
                    !string.IsNullOrWhiteSpace(update.Reason))
                {
                    SetControlFeedbackNotice(Loc.F("Preview.0235", FormatControlReason(update.Reason)), isAccent: false);
                }
                else
                {
                    ClearControlFeedbackNotice();
                }
            }
        }

        UpdateControlUi();
        UpdateStatusBar();
    }

    private void HandleRemoteInputAck(Guid previewId, long connectionEpoch, BrowserPreviewControlAck ack)
    {
        if (closed || isInvalidated || currentPreview != previewId || Volatile.Read(ref transportEpoch) != connectionEpoch)
            return;

        if (!controlSession.TryCompleteByWireAck(
                ack.PreviewId,
                connectionEpoch,
                ack.ControlGeneration,
                ack.InputSequence,
                ack.Accepted,
                ack.Reason,
                out var nextToDispatch))
        {
            return;
        }

        CancelInFlightAckTimeout();

        if (!ack.Accepted && IsControlLossAckReason(ack.Reason))
        {
            ReleaseControlInputs(emitRemoteReleases: false);
            pendingHandbackAfterRelease = false;
            pendingHandbackReason = null;
            controlSession.SetPhaseWithoutControl(BrowserControlPhase.Observing, ack.Reason);
            SetControlFeedbackNotice(Loc.F("Preview.0236", FormatControlReason(ack.Reason!)), isAccent: false);
            UpdateControlUi();
            UpdateStatusBar();
            return;
        }

        if (!ack.Accepted && !string.IsNullOrWhiteSpace(ack.Reason))
        {
            SetControlFeedbackNotice(Loc.F("Preview.0236", FormatControlReason(ack.Reason)), isAccent: false);
        }

        if (nextToDispatch is not null && ActiveControlChannel is { } channel)
        {
            _ = SendQueuedControlInputAsync(channel, nextToDispatch);
            return;
        }

        if (pendingHandbackAfterRelease && !controlSession.HasPendingFlush)
        {
            var reason = pendingHandbackReason ?? "takeover_released";
            pendingHandbackAfterRelease = false;
            pendingHandbackReason = null;
            _ = SendHandbackSafeAsync(reason);
        }
        UpdateTabAvailability();
    }

    private async void OnToggleTakeover(object sender, RoutedEventArgs args)
    {
        if (closed || isInvalidated || currentPreview is not { } previewId) return;
        if (ActiveControlChannel is not { SupportsControl: true } channel) return;

        if (controlSession.Phase == BrowserControlPhase.Controlling)
        {
            await HandbackControlWithReleaseAsync("takeover_released");
            return;
        }

        if (controlSession.Phase == BrowserControlPhase.RequestingTakeover || isPaused || heldByOtherViewer)
        {
            return;
        }

        ClearControlFeedbackNotice();
        controlSession.BindContext(previewId, Volatile.Read(ref transportEpoch));
        controlSession.BeginTakeoverRequest();
        UpdateControlUi();

        try
        {
            await channel.RequestTakeoverAsync(previewId, lifetime.Token);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception) when (!closed)
        {
            if (controlSession.Phase == BrowserControlPhase.RequestingTakeover)
            {
                controlSession.SetPhaseWithoutControl(BrowserControlPhase.Observing, "disconnected");
                UpdateControlUi();
            }
        }
    }

    private async Task HandbackControlWithReleaseAsync(string reason)
    {
        if (closed || ActiveControlChannel is not { } channel || currentPreview is not { } previewId) return;
        var generation = controlSession.ControlGeneration;
        if (generation <= 0) return;

        ReleaseControlInputs(emitRemoteReleases: true);
        if (controlSession.HasPendingFlush)
        {
            pendingHandbackAfterRelease = true;
            pendingHandbackReason = reason;
            SetControlFeedbackNotice(Loc.T("Preview.0238"), isAccent: true);
            UpdateControlUi();
            return;
        }

        await SendHandbackSafeAsync(reason, previewId, generation, channel);
    }

    private Task SendHandbackSafeAsync(string reason)
    {
        if (ActiveControlChannel is not { } channel || currentPreview is not { } previewId || controlSession.ControlGeneration <= 0)
            return Task.CompletedTask;
        return SendHandbackSafeAsync(reason, previewId, controlSession.ControlGeneration, channel);
    }

    private async Task SendHandbackSafeAsync(string reason, Guid previewId, long generation, IBrowserPreviewControlChannel channel)
    {
        try
        {
            await channel.HandbackControlAsync(previewId, generation, reason, lifetime.Token);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception) when (!closed) { }
    }

    private bool ShouldWindowHandleKeyDown(KeyEventArgs args)
    {
        if (SettingsPopup.IsOpen && args.Key == Key.Escape)
            return true;

        if (imeTracker.IsComposing || args.Key is Key.ImeProcessed or Key.DeadCharProcessed)
            return false;

        if (controlSession.Phase != BrowserControlPhase.Controlling)
            return true;

        if (args.Key == Key.Escape && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            _ = HandbackControlWithReleaseAsync("takeover_released");
            args.Handled = true;
            return false;
        }

        // While the viewport holds focus in active takeover, Escape / F5 / Ctrl+R belong to the remote page.
        return !(ViewportSurface.IsKeyboardFocusWithin || ReferenceEquals(args.OriginalSource, ViewportSurface));
    }

    internal bool SimulatePointerDownForTest(Point pointOnTarget, BrowserMouseButton button)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated || BrowserFrame.Source is null)
            return false;
        if (!TryMapTargetPointToViewport(pointOnTarget, clampOutsideToBounds: false, out var mapped))
            return false;
        isDraggingPointer = true;
        EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseDown, X: mapped.X, Y: mapped.Y, Button: button));
        return true;
    }

    internal bool SimulatePointerMoveForTest(Point pointOnTarget)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated || BrowserFrame.Source is null)
            return false;
        if (!TryMapTargetPointToViewport(pointOnTarget, clampOutsideToBounds: isDraggingPointer, out var mapped))
            return false;
        EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseMove, X: mapped.X, Y: mapped.Y));
        return true;
    }

    internal bool SimulatePointerUpForTest(Point pointOnTarget, BrowserMouseButton button)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling) return false;
        if (!isDraggingPointer && !controlSession.DispatchedHeldButtons.Contains(button)) return false;
        if (!TryMapTargetPointToViewport(pointOnTarget, clampOutsideToBounds: true, out var mapped))
            mapped = new BrowserPreviewViewportPoint(0, 0, IsInsideContent: false);
        isDraggingPointer = false;
        EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseUp, X: mapped.X, Y: mapped.Y, Button: button));
        return true;
    }

    internal bool SimulateWheelForTest(Point pointOnTarget, int delta, ModifierKeys modifiers = ModifierKeys.None)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated || BrowserFrame.Source is null)
            return false;
        if (!TryMapTargetPointToViewport(pointOnTarget, clampOutsideToBounds: false, out var mapped))
            return false;
        var wheelDelta = -delta;
        var shiftHorizontal = (modifiers & ModifierKeys.Shift) != 0;
        EnqueueAndSendControlInput(new BrowserInputPayload(
            BrowserQueuedInputKind.Wheel,
            X: mapped.X,
            Y: mapped.Y,
            DeltaX: shiftHorizontal ? wheelDelta : 0d,
            DeltaY: shiftHorizontal ? 0d : wheelDelta));
        return true;
    }

    internal void SimulateKeyForTest(Key key, bool isDown, ModifierKeys modifiers = ModifierKeys.None, Key imeProcessedKey = Key.None)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated) return;
        if (isDown)
        {
            var decision = imeTracker.OnPreviewKeyDown(key, imeProcessedKey, modifiers);
            if (decision.Kind == BrowserKeyForwardKind.KeyDown && decision.RemoteKey is { } remoteKey)
            {
                EnqueueAndSendControlInput(new BrowserInputPayload(
                    BrowserQueuedInputKind.KeyDown,
                    Key: remoteKey,
                    Modifiers: CollectModifiers(modifiers)));
            }
        }
        else
        {
            var decision = imeTracker.OnPreviewKeyUp(key, imeProcessedKey);
            if (decision.Kind == BrowserKeyForwardKind.KeyUp &&
                decision.RemoteKey is { } remoteKey &&
                controlSession.DispatchedHeldKeys.Contains(remoteKey))
            {
                EnqueueAndSendControlInput(new BrowserInputPayload(
                    BrowserQueuedInputKind.KeyUp,
                    Key: remoteKey,
                    Modifiers: CollectModifiers(modifiers)));
            }
        }
    }

    internal void SimulateImeCompositionForTest(string? startedText, string? updatedText, string? committedText)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated) return;
        if (startedText is not null) imeTracker.OnCompositionStarted(startedText);
        if (updatedText is not null) imeTracker.OnCompositionUpdated(updatedText);
        if (committedText is not null)
        {
            var text = imeTracker.OnTextInput(committedText);
            if (!string.IsNullOrEmpty(text))
            {
                EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.TextInput, Text: text));
            }
        }
    }

    internal void SimulateWindowBlurForTest() => OnWindowDeactivated(this, EventArgs.Empty);

    // Exercise the actual WPF routed events without moving the user's physical cursor.
    internal void SimulateRoutedPointerClickForTest(UIElement source, Point pointOnTarget)
    {
        routedPointerPositionForTest = pointOnTarget;
        try
        {
            foreach (var (previewEvent, bubbleEvent) in new[]
            {
                (Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent),
                (Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent)
            })
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = previewEvent };
                source.RaiseEvent(args);
                if (!args.Handled)
                {
                    args.RoutedEvent = bubbleEvent;
                    source.RaiseEvent(args);
                }
            }
        }
        finally { routedPointerPositionForTest = null; }
    }

    private void OnViewportMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (!CanSendPointerInput(args.OriginalSource as DependencyObject)) return;
        if (ToBrowserButton(args.ChangedButton) is not { } button) return;

        ViewportSurface.Focus();
        if (!TryMapPointerToViewport(args, clampOutsideToBounds: false, out var mapped))
        {
            return;
        }

        isDraggingPointer = true;
        ViewportSurface.CaptureMouse();
        EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseDown, X: mapped.X, Y: mapped.Y, Button: button));
        args.Handled = true;
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs args)
    {
        if (!CanSendPointerInput(args.OriginalSource as DependencyObject)) return;
        if (!TryMapPointerToViewport(args, clampOutsideToBounds: isDraggingPointer, out var mapped))
        {
            return;
        }

        EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseMove, X: mapped.X, Y: mapped.Y));
    }

    private void OnViewportMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (ToBrowserButton(args.ChangedButton) is not { } button) return;
        if (controlSession.Phase != BrowserControlPhase.Controlling) return;
        if (!isDraggingPointer && !controlSession.DispatchedHeldButtons.Contains(button)) return;

        if (!TryMapPointerToViewport(args, clampOutsideToBounds: true, out var mapped))
        {
            mapped = new BrowserPreviewViewportPoint(0, 0, IsInsideContent: false);
        }

        var hadAnyOtherButton =
            (args.LeftButton == MouseButtonState.Pressed && button != BrowserMouseButton.Left) ||
            (args.MiddleButton == MouseButtonState.Pressed && button != BrowserMouseButton.Middle) ||
            (args.RightButton == MouseButtonState.Pressed && button != BrowserMouseButton.Right);
        if (!hadAnyOtherButton)
        {
            isDraggingPointer = false;
            if (ViewportSurface.IsMouseCaptured) ViewportSurface.ReleaseMouseCapture();
        }

        EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseUp, X: mapped.X, Y: mapped.Y, Button: button));
        args.Handled = true;
    }

    private void OnViewportMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (!CanSendPointerInput(args.OriginalSource as DependencyObject)) return;
        if (!TryMapPointerToViewport(args, clampOutsideToBounds: false, out var mapped))
        {
            return;
        }

        var delta = -args.Delta;
        var shiftHorizontal = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var deltaX = shiftHorizontal ? delta : 0d;
        var deltaY = shiftHorizontal ? 0d : delta;
        EnqueueAndSendControlInput(new BrowserInputPayload(
            BrowserQueuedInputKind.Wheel,
            X: mapped.X,
            Y: mapped.Y,
            DeltaX: deltaX,
            DeltaY: deltaY));
        args.Handled = true;
    }

    private void OnViewportPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated) return;

        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        var decision = imeTracker.OnPreviewKeyDown(key, args.ImeProcessedKey, Keyboard.Modifiers);
        if (decision.Kind == BrowserKeyForwardKind.KeyDown && decision.RemoteKey is { } remoteKey)
        {
            if (args.IsRepeat && remoteKey is "Shift" or "Control" or "Alt" or "Meta")
            {
                return;
            }

            EnqueueAndSendControlInput(new BrowserInputPayload(
                BrowserQueuedInputKind.KeyDown,
                Key: remoteKey,
                Modifiers: CollectModifiers(Keyboard.Modifiers)));

            if (ShouldMarkKeyHandledInWpf(key, Keyboard.Modifiers))
            {
                args.Handled = true;
            }
        }
    }

    private void OnViewportPreviewKeyUp(object sender, KeyEventArgs args)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated) return;

        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        var decision = imeTracker.OnPreviewKeyUp(key, args.ImeProcessedKey);
        if (decision.Kind == BrowserKeyForwardKind.KeyUp &&
            decision.RemoteKey is { } remoteKey &&
            controlSession.DispatchedHeldKeys.Contains(remoteKey))
        {
            EnqueueAndSendControlInput(new BrowserInputPayload(
                BrowserQueuedInputKind.KeyUp,
                Key: remoteKey,
                Modifiers: CollectModifiers(Keyboard.Modifiers)));
        }
    }

    private void OnViewportTextInputStart(object sender, TextCompositionEventArgs args)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling) return;
        imeTracker.OnCompositionStarted(args.TextComposition.CompositionText);
    }

    private void OnViewportTextInputUpdate(object sender, TextCompositionEventArgs args)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling) return;
        imeTracker.OnCompositionUpdated(args.TextComposition.CompositionText);
    }

    private void OnViewportTextInput(object sender, TextCompositionEventArgs args)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling || isPaused || isInvalidated) return;
        var committed = imeTracker.OnTextInput(args.Text);
        if (!string.IsNullOrEmpty(committed))
        {
            EnqueueAndSendControlInput(new BrowserInputPayload(BrowserQueuedInputKind.TextInput, Text: committed));
            args.Handled = true;
        }
    }

    private void OnViewportLostMouseCapture(object sender, MouseEventArgs args)
    {
        if (!isDraggingPointer) return;
        isDraggingPointer = false;
        if (controlSession.Phase == BrowserControlPhase.Controlling && controlSession.HasDispatchedHeldInputs)
        {
            ReleaseControlInputs(emitRemoteReleases: true);
        }
    }

    private void OnViewportLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (ViewportSurface.IsKeyboardFocusWithin) return;
        ReleaseControlInputs(emitRemoteReleases: controlSession.Phase == BrowserControlPhase.Controlling);
    }

    private void OnWindowDeactivated(object? sender, EventArgs args) =>
        ReleaseControlInputs(emitRemoteReleases: controlSession.Phase == BrowserControlPhase.Controlling);

    private void OnWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (!IsVisible)
        {
            ReleaseControlInputs(emitRemoteReleases: controlSession.Phase == BrowserControlPhase.Controlling);
        }
    }

    private void ReleaseControlInputs(bool emitRemoteReleases)
    {
        isDraggingPointer = false;
        imeTracker.Reset();
        if (ViewportSurface.IsMouseCaptured)
        {
            ViewportSurface.ReleaseMouseCapture();
        }

        // When no valid viewport dimensions exist (or pointer buttons were held across frame loss),
        // release_all frees both mouse and keyboard without requiring coordinates.
        var useSingleReleaseAll = emitRemoteReleases && (EffectiveViewportWidth <= 0 || EffectiveViewportHeight <= 0);
        var immediate = controlSession.ReleaseHeldInputs(emitRemoteReleases, useSingleReleaseAll);
        if (emitRemoteReleases && ActiveControlChannel is { } channel)
        {
            foreach (var release in immediate)
            {
                _ = SendQueuedControlInputAsync(channel, release);
            }
        }
    }

    internal void ClearViewportDimensionsForTest()
    {
        displayedWidth = 0;
        displayedHeight = 0;
        logicalViewportWidth = 0;
        logicalViewportHeight = 0;
    }

    private void EnqueueAndSendControlInput(BrowserInputPayload payload)
    {
        if (!CanUsePresentedTab || ActiveControlChannel is not { } channel) return;
        if (payload.Kind is BrowserQueuedInputKind.MouseMove or BrowserQueuedInputKind.MouseDown or BrowserQueuedInputKind.MouseUp or BrowserQueuedInputKind.Wheel)
            payload = payload with { ViewportWidth = EffectiveViewportWidth, ViewportHeight = EffectiveViewportHeight };
        var ready = controlSession.EnqueueInput(payload);
        if (ready is not null)
        {
            _ = SendQueuedControlInputAsync(channel, ready);
        }
    }

    private Task SendQueuedControlInputAsync(IBrowserPreviewControlChannel channel, PendingBrowserInput pending) =>
        SendOutboundInputCoreAsync(channel, pending, armAckTimeout: true);

    private async Task SendOutboundInputCoreAsync(IBrowserPreviewControlChannel channel, PendingBrowserInput pending, bool armAckTimeout)
    {
        if (closed || isInvalidated || Volatile.Read(ref transportEpoch) != pending.TransportEpoch
            || !MatchesPendingTab(pending))
            return;

        if (armAckTimeout)
        {
            ArmInFlightAckTimeout(channel, pending);
        }

        var isPointerEvent = pending.Payload.Kind is BrowserQueuedInputKind.MouseMove
            or BrowserQueuedInputKind.MouseDown
            or BrowserQueuedInputKind.MouseUp
            or BrowserQueuedInputKind.Wheel;
        var viewportWidth = isPointerEvent ? pending.Payload.ViewportWidth ?? EffectiveViewportWidth : (int?)null;
        var viewportHeight = isPointerEvent ? pending.Payload.ViewportHeight ?? EffectiveViewportHeight : (int?)null;
        var outbound = new BrowserPreviewOutboundInput(
            pending.PreviewId,
            pending.TransportEpoch,
            pending.ControlGeneration,
            pending.Sequence,
            pending.Payload,
            viewportWidth,
            viewportHeight,
            pending.TabId,
            pending.TabEpoch);

        try
        {
            await channel.SendInputAsync(outbound, lifetime.Token);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception) when (!closed && armAckTimeout)
        {
            _ = Dispatcher.BeginInvoke(() =>
                AbortControllingOnUncertainDelivery(channel, pending, "disconnected", emitBestEffortReleaseAll: false));
        }
        catch (Exception) when (!closed) { }
    }

    private void ArmInFlightAckTimeout(IBrowserPreviewControlChannel channel, PendingBrowserInput pending)
    {
        CancelInFlightAckTimeout();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        inFlightAckTimeoutCts = cts;
        var timeout = InputAckTimeoutOverride ?? DefaultInputAckTimeout;
        _ = WaitForInFlightAckTimeoutAsync(channel, pending, cts, cts.Token, timeout);
    }

    private void CancelInFlightAckTimeout()
    {
        var cts = inFlightAckTimeoutCts;
        inFlightAckTimeoutCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private async Task WaitForInFlightAckTimeoutAsync(
        IBrowserPreviewControlChannel channel,
        PendingBrowserInput pending,
        CancellationTokenSource cts,
        CancellationToken token,
        TimeSpan timeout)
    {
        try
        {
            await Task.Delay(timeout, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (closed || isInvalidated || token.IsCancellationRequested) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(inFlightAckTimeoutCts, cts)) return;
            AbortControllingOnUncertainDelivery(channel, pending, "timeout", emitBestEffortReleaseAll: true);
        });
    }

    private void AbortControllingOnUncertainDelivery(
        IBrowserPreviewControlChannel channel,
        PendingBrowserInput pending,
        string reason,
        bool emitBestEffortReleaseAll)
    {
        if (closed || isInvalidated || !ReferenceEquals(controlSession.InFlightInput, pending))
            return;

        var hadHeldBeforeAbort = controlSession.HasDispatchedHeldInputs ||
            pending.Payload.Kind is BrowserQueuedInputKind.MouseDown
                or BrowserQueuedInputKind.KeyDown
                or BrowserQueuedInputKind.MouseUp
                or BrowserQueuedInputKind.KeyUp;
        if (!controlSession.TryCompletePending(pending, accepted: false, reason, out _))
            return;

        CancelInFlightAckTimeout();

        if (emitBestEffortReleaseAll && hadHeldBeforeAbort &&
            controlSession.PrepareUncertainAbortReleaseAll() is { } releaseAll)
        {
            _ = SendOutboundInputCoreAsync(channel, releaseAll, armAckTimeout: false);
        }

        ReleaseControlInputs(emitRemoteReleases: false);
        pendingHandbackAfterRelease = false;
        pendingHandbackReason = null;
        controlSession.SetPhaseWithoutControl(BrowserControlPhase.Observing, reason);
        _ = SendHandbackSafeAsync(reason, pending.PreviewId, pending.ControlGeneration, channel);
        SetControlFeedbackNotice(Loc.F("Preview.0235", FormatControlReason(reason)), isAccent: false);
        UpdateControlUi();
        UpdateStatusBar();
    }

    private bool CanSendPointerInput(DependencyObject? originalSource) =>
        !closed &&
        !isInvalidated &&
        !isPaused &&
        CanUsePresentedTab &&
        controlSession.Phase == BrowserControlPhase.Controlling &&
        BrowserFrame.Source is not null &&
        !IsInsideScrollBar(originalSource);

    private bool TryMapPointerToViewport(MouseEventArgs args, bool clampOutsideToBounds, out BrowserPreviewViewportPoint mapped) =>
        TryMapTargetPointToViewport(
            routedPointerPositionForTest ?? args.GetPosition(isActualSize ? BrowserFrameActual : ViewportSurface),
            clampOutsideToBounds,
            out mapped);

    private bool TryMapTargetPointToViewport(Point pointOnTarget, bool clampOutsideToBounds, out BrowserPreviewViewportPoint mapped)
    {
        var vpW = EffectiveViewportWidth;
        var vpH = EffectiveViewportHeight;
        if (vpW <= 0 || vpH <= 0)
        {
            mapped = default;
            return false;
        }

        if (isActualSize)
        {
            var actualW = BrowserFrameActual.ActualWidth > 0 ? BrowserFrameActual.ActualWidth : (BrowserFrameActual.Source?.Width ?? displayedWidth);
            var actualH = BrowserFrameActual.ActualHeight > 0 ? BrowserFrameActual.ActualHeight : (BrowserFrameActual.Source?.Height ?? displayedHeight);
            return BrowserPreviewCoordinateMapper.TryMapActualSizePoint(
                pointOnTarget.X, pointOnTarget.Y, actualW, actualH, vpW, vpH, clampOutsideToBounds, out mapped);
        }

        if (BrowserFrame.ActualWidth > 0 && BrowserFrame.ActualHeight > 0)
        {
            var topLeft = BrowserFrame.TranslatePoint(new Point(0, 0), ViewportSurface);
            var rect = new BrowserPreviewContentRect(topLeft.X, topLeft.Y, BrowserFrame.ActualWidth, BrowserFrame.ActualHeight);
            return BrowserPreviewCoordinateMapper.TryMapContentRectPoint(
                pointOnTarget.X, pointOnTarget.Y, rect, vpW, vpH, clampOutsideToBounds, out mapped);
        }

        return BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointOnTarget.X,
            pointOnTarget.Y,
            ViewportSurface.ActualWidth,
            ViewportSurface.ActualHeight,
            displayedWidth,
            displayedHeight,
            vpW,
            vpH,
            clampOutsideToBounds,
            out mapped);
    }

    private void UpdateControlUi()
    {
        var canControl = SupportsControl && !isInvalidated && !isPaused;
        var controlling = controlSession.Phase == BrowserControlPhase.Controlling;
        var requesting = controlSession.Phase == BrowserControlPhase.RequestingTakeover;

        TakeoverToggleButton.IsEnabled = canControl && !requesting && (!heldByOtherViewer || controlling);
        if (controlling)
        {
            TakeoverToggleText.Text = Loc.T("Preview.0226");
            TakeoverToggleButton.ToolTip = Loc.T("Preview.0228");
            System.Windows.Automation.AutomationProperties.SetName(TakeoverToggleButton, Loc.T("Preview.0226"));
            TakeoverToggleButton.Background = TryFindResource("Brush.AccentSoft") as Brush ?? TakeoverToggleButton.Background;
            TakeoverToggleButton.BorderBrush = TryFindResource("Brush.Accent") as Brush ?? TakeoverToggleButton.BorderBrush;
            var accentFg = TryFindResource("Brush.AccentStrong") as Brush;
            if (accentFg is not null)
            {
                TakeoverToggleIcon.Foreground = accentFg;
                TakeoverToggleText.Foreground = accentFg;
            }
            ViewportContainer.BorderBrush = TryFindResource("Brush.Accent") as Brush ?? ViewportContainer.BorderBrush;
        }
        else
        {
            TakeoverToggleText.Text = requesting ? Loc.T("Preview.0223") : Loc.T("Preview.0225");
            TakeoverToggleButton.ToolTip = heldByOtherViewer
                ? Loc.T("Preview.0237")
                : canControl ? Loc.T("Preview.0227") : Loc.T("Preview.0232");
            System.Windows.Automation.AutomationProperties.SetName(TakeoverToggleButton, TakeoverToggleText.Text);
            TakeoverToggleButton.ClearValue(BackgroundProperty);
            TakeoverToggleButton.ClearValue(BorderBrushProperty);
            TakeoverToggleIcon.SetResourceReference(ForegroundProperty, "Brush.TextMuted");
            TakeoverToggleText.ClearValue(ForegroundProperty);
            ViewportContainer.SetResourceReference(BorderBrushProperty, "Brush.Border");
        }

        UpdateModeBadge();
        ApplyActiveNoticeState();
        UpdateTabAvailability();
    }

    private void UpdateModeBadge()
    {
        if (isInvalidated)
        {
            LiveModeBadgeText.Text = Loc.T("Settings.0042");
            SetBadgeSurface("Brush.Surface.Sunken", "Brush.Border", "Brush.TextMuted");
            SetLiveDot("Brush.Danger");
            return;
        }

        if (isPaused)
        {
            LiveModeBadgeText.Text = Loc.T("Member.0063");
            SetBadgeSurface("Brush.Surface.Sunken", "Brush.Border", "Brush.TextMuted");
            SetLiveDot("Brush.Warning");
            return;
        }

        switch (controlSession.Phase)
        {
            case BrowserControlPhase.Controlling:
                LiveModeBadgeText.Text = Loc.T("Preview.0222");
                SetBadgeSurface("Brush.AccentSoft", "Brush.Accent", "Brush.AccentStrong");
                SetLiveDot("Brush.AccentStrong");
                break;
            case BrowserControlPhase.RequestingTakeover:
                LiveModeBadgeText.Text = Loc.T("Preview.0223");
                SetBadgeSurface("Brush.InfoSoft", "Brush.Border", "Brush.Info");
                SetLiveDot("Brush.Accent");
                break;
            case BrowserControlPhase.PausedForVerification:
                LiveModeBadgeText.Text = Loc.T("Preview.0224");
                SetBadgeSurface("Brush.WarningSoft", "Brush.Warning", "Brush.Warning");
                SetLiveDot("Brush.Warning");
                break;
            default:
                LiveModeBadgeText.Text = Loc.T("Preview.0109");
                SetBadgeSurface("Brush.Surface.Sunken", "Brush.Border", "Brush.TextMuted");
                SetLiveDot(BrowserFrame.Source is not null || currentStreamState is { Connected: true }
                    ? "Brush.AccentStrong"
                    : "Brush.TextSubtle");
                break;
        }
    }

    private void SetBadgeSurface(string bgKey, string borderKey, string fgKey)
    {
        if (TryFindResource(bgKey) is Brush bg) LiveModeBadgeBorder.Background = bg;
        if (TryFindResource(borderKey) is Brush border) LiveModeBadgeBorder.BorderBrush = border;
        if (TryFindResource(fgKey) is Brush fg) LiveModeBadgeText.Foreground = fg;
    }

    private void SetControlFeedbackNotice(string text, bool isAccent)
    {
        controlFeedbackNotice = text;
        controlFeedbackIsAccent = isAccent;
        ApplyActiveNoticeState();
    }

    private void ShowNavigationNotice(string? reason)
    {
        if (controlSession.Phase != BrowserControlPhase.Controlling) return;
        if (reason == "navigation_blocked")
            SetControlFeedbackNotice(Loc.T("Preview.0330"), isAccent: false);
        else if (reason == "popup_blocked")
            SetControlFeedbackNotice(Loc.T(tabsState is null ? "Preview.0331" : "Preview.Tabs.PopupBlocked"), isAccent: false);
    }

    private void ClearControlFeedbackNotice()
    {
        controlFeedbackNotice = null;
        controlFeedbackIsAccent = false;
        ApplyActiveNoticeState();
    }

    private void ApplyActiveNoticeState()
    {
        if (isInvalidated || isPaused || isStreamFallbackToHttp || currentStreamState is { Capable: true, Connected: false })
            return;

        if (!string.IsNullOrWhiteSpace(controlFeedbackNotice))
        {
            ShowStyledNotice(controlFeedbackNotice, controlFeedbackIsAccent);
        }
        else if (NoticeBanner.Visibility == Visibility.Visible)
        {
            ClearNotice();
        }
    }

    private void ShowStyledNotice(string text, bool isAccent)
    {
        NoticeBannerText.Text = text;
        if (isAccent)
        {
            if (TryFindResource("Brush.AccentSoft") is Brush bg) NoticeBanner.Background = bg;
            if (TryFindResource("Brush.Accent") is Brush border) NoticeBanner.BorderBrush = border;
            if (TryFindResource("Brush.AccentStrong") is Brush fg) NoticeBannerText.Foreground = fg;
        }
        else
        {
            if (TryFindResource("Brush.WarningSoft") is Brush bg) NoticeBanner.Background = bg;
            if (TryFindResource("Brush.Warning") is Brush border) NoticeBanner.BorderBrush = border;
            if (TryFindResource("Brush.Warning") is Brush fg) NoticeBannerText.Foreground = fg;
        }
        NoticeBanner.Visibility = Visibility.Visible;
    }

    private static bool IsControlLossAckReason(string? reason) => reason is
        "sequence_gap"
        or "input_pending"
        or "throttled"
        or "not_in_control"
        or "stale_revision"
        or "publisher_disconnected"
        or "control_pending";

    private static string FormatControlReason(string reason) => reason switch
    {
        "takeover_released" => Loc.T("Preview.0254"),
        "focus_lost" => Loc.T("Preview.0255"),
        "disconnected" or "publisher_disconnected" => Loc.T("Preview.0256"),
        "not_in_control" => Loc.T("Preview.0257"),
        "stale_revision" => Loc.T("Preview.0258"),
        "throttled" => Loc.T("Preview.0259"),
        "control_pending" => Loc.T("Preview.0260"),
        "input_pending" => Loc.T("Preview.0261"),
        "sequence_gap" => Loc.T("Preview.0262"),
        "timeout" => Loc.T("Preview.0263"),
        "action_failed" => Loc.T("Preview.0332"),
        "navigation_blocked" => Loc.T("Preview.0330"),
        _ => reason
    };

    private static BrowserMouseButton? ToBrowserButton(MouseButton button) => button switch
    {
        MouseButton.Left => BrowserMouseButton.Left,
        MouseButton.Middle => BrowserMouseButton.Middle,
        MouseButton.Right => BrowserMouseButton.Right,
        _ => null
    };

    private static string[]? CollectModifiers(ModifierKeys modifiers)
    {
        if (modifiers == ModifierKeys.None) return null;
        var list = new List<string>(4);
        if ((modifiers & ModifierKeys.Shift) != 0) list.Add("Shift");
        if ((modifiers & ModifierKeys.Control) != 0) list.Add("Control");
        if ((modifiers & ModifierKeys.Alt) != 0) list.Add("Alt");
        if ((modifiers & ModifierKeys.Windows) != 0) list.Add("Meta");
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static bool ShouldMarkKeyHandledInWpf(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
            return true;

        return key is Key.Tab or Key.Enter or Key.Return or Key.Escape or Key.Space
            or Key.Back or Key.Delete or Key.Left or Key.Right or Key.Up or Key.Down
            or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Insert
            or (>= Key.F1 and <= Key.F12);
    }

    private static bool IsInsideScrollBar(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ScrollBar) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }
}
