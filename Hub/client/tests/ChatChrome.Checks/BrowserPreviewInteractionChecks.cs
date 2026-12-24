using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;

internal static class BrowserPreviewInteractionChecks
{
    public static void Run(string tempRoot, string? screenshots)
    {
        CheckCoordinateMappingAndLetterboxing();
        CheckLateSameSeqAckDoesNotDisturbNewGeneration();
        CheckInputQueueCoalescingAndOrderedRelease();
        CheckImeAndKeyboardTracking();
        CheckRealWindowTakeoverInputMappingImeBlurAndReconnectFence(tempRoot, screenshots);
        CheckRealWindowTabsAndEpochFence(tempRoot, screenshots);
        CheckRealRemoteStreamTransportEndToEnd(tempRoot, screenshots);
        BrowserSitesChecks.Run(tempRoot, screenshots);
        Console.WriteLine("PASS: BrowserPreviewInteractionChecks (coordinate mapping/letterboxing/congestion scale, cross-generation late-ack fence, queue coalescing & focus/disconnect release, Chinese IME, real BrowserPreviewWindow + RemoteBrowserPreviewStream takeover/original/mixed-viewer/IME/blur/reconnect)");
    }

    private static void CheckCoordinateMappingAndLetterboxing()
    {
        var okTopBar = BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointerX: 400, pointerY: 25,
            containerWidth: 800, containerHeight: 600,
            frameWidth: 1280, frameHeight: 720,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out _);
        Assert(!okTopBar, "click inside top letterbox bar must be ignored when not dragging");

        var okBottomBar = BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointerX: 400, pointerY: 575,
            containerWidth: 800, containerHeight: 600,
            frameWidth: 1280, frameHeight: 720,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out _);
        Assert(!okBottomBar, "click inside bottom letterbox bar must be ignored when not dragging");

        var okCenter = BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointerX: 400, pointerY: 300,
            containerWidth: 800, containerHeight: 600,
            frameWidth: 1280, frameHeight: 720,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out var centerPt);
        Assert(okCenter && centerPt.IsInsideContent && Math.Abs(centerPt.X - 640) < 0.01 && Math.Abs(centerPt.Y - 360) < 0.01,
            $"center mapping mismatch: {centerPt}");

        var okDragClamp = BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointerX: 400, pointerY: 10,
            containerWidth: 800, containerHeight: 600,
            frameWidth: 1280, frameHeight: 720,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: true,
            out var dragTopPt);
        Assert(okDragClamp && !dragTopPt.IsInsideContent && Math.Abs(dragTopPt.X - 640) < 0.01 && Math.Abs(dragTopPt.Y) < 0.01,
            $"drag clamp mismatch: {dragTopPt}");

        var okLeftBar = BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointerX: 80, pointerY: 360,
            containerWidth: 1600, containerHeight: 720,
            frameWidth: 1280, frameHeight: 720,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out _);
        Assert(!okLeftBar, "click inside left letterbox bar must be ignored");

        var okQuarter = BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointerX: 160 + 320, pointerY: 180,
            containerWidth: 1600, containerHeight: 720,
            frameWidth: 1280, frameHeight: 720,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out var quarterPt);
        Assert(okQuarter && Math.Abs(quarterPt.X - 320) < 0.01 && Math.Abs(quarterPt.Y - 180) < 0.01,
            $"horizontal letterbox mapping mismatch: {quarterPt}");

        var okCongestionFit = BrowserPreviewCoordinateMapper.TryMapFitPoint(
            pointerX: 400, pointerY: 225,
            containerWidth: 800, containerHeight: 450,
            frameWidth: 640, frameHeight: 360,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out var congFitPt);
        Assert(okCongestionFit && Math.Abs(congFitPt.X - 640) < 0.01 && Math.Abs(congFitPt.Y - 360) < 0.01,
            $"congestion fit scale mismatch: {congFitPt}");

        var okScrolled = BrowserPreviewCoordinateMapper.TryMapScrolledPoint(
            viewportPointerX: 220, viewportPointerY: 130,
            horizontalOffset: 100, verticalOffset: 50,
            renderedImageWidth: 640, renderedImageHeight: 360,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out var scrolledPt);
        Assert(okScrolled && Math.Abs(scrolledPt.X - 640) < 0.01 && Math.Abs(scrolledPt.Y - 360) < 0.01,
            $"1:1 scrolled congestion mapping mismatch: {scrolledPt}");

        var okOutsideActual = BrowserPreviewCoordinateMapper.TryMapActualSizePoint(
            pointerXOnImage: 1350, pointerYOnImage: 200,
            renderedImageWidth: 1280, renderedImageHeight: 720,
            viewportWidth: 1280, viewportHeight: 720,
            clampOutsideToBounds: false,
            out _);
        Assert(!okOutsideActual, "click in 1:1 whitespace outside image must be ignored");
    }

    private static void CheckLateSameSeqAckDoesNotDisturbNewGeneration()
    {
        var session = new BrowserPreviewControlSession();
        var preview1 = Guid.NewGuid();
        var preview2 = Guid.NewGuid();

        session.BindContext(preview1, transportEpoch: 1);
        session.ActivateControl(preview1, transportEpoch: 1, controlGeneration: 1);
        var oldShiftPending = session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.KeyDown, Key: "Shift"));
        Assert(oldShiftPending is { Sequence: 1, ControlGeneration: 1 } && session.DispatchedHeldKeys.Contains("Shift"),
            "gen 1 Shift should be dispatched at seq=1");

        session.BindContext(preview2, transportEpoch: 2);
        session.ActivateControl(preview2, transportEpoch: 2, controlGeneration: 2);
        Assert(!session.HasDispatchedHeldInputs && session.InFlightInput is null,
            "switching preview must clear old Shift held state and in-flight command");

        var newKeyPending = session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.KeyDown, Key: "a"));
        Assert(newKeyPending is { Sequence: 1, ControlGeneration: 2 },
            "gen 2 first input must start at seq=1");

        var ignoredByRef = session.TryCompletePending(oldShiftPending!, accepted: true, reason: null, out var nextAfterRef);
        var ignoredByWire = session.TryCompleteByWireAck(preview1, transportEpoch: 1, controlGeneration: 1, sequence: 1, accepted: true, reason: null, out var nextAfterWire);
        Assert(!ignoredByRef && nextAfterRef is null && !ignoredByWire && nextAfterWire is null,
            "late gen 1 seq=1 ack must be completely ignored");
        Assert(ReferenceEquals(session.InFlightInput, newKeyPending) && !newKeyPending!.Completed,
            "gen 2 seq=1 must still remain in-flight waiting for its own ack");
        Assert(session.DispatchedHeldKeys.Count == 1 && session.DispatchedHeldKeys.Contains("a") && !session.DispatchedHeldKeys.Contains("Shift"),
            "gen 1 Shift must never leak into gen 2 held keys");

        session.BindContext(preview2, transportEpoch: 3);
        session.ActivateControl(preview2, transportEpoch: 3, controlGeneration: 3);
        var reconnectPending = session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseDown, X: 100, Y: 100, Button: BrowserMouseButton.Left));
        Assert(reconnectPending is { Sequence: 1, TransportEpoch: 3, ControlGeneration: 3 }, "reconnect gen 3 should start at seq=1");

        var ignoredReconnect = session.TryCompleteByWireAck(preview2, transportEpoch: 2, controlGeneration: 2, sequence: 1, accepted: true, reason: null, out _);
        Assert(!ignoredReconnect && ReferenceEquals(session.InFlightInput, reconnectPending) && !reconnectPending!.Completed,
            "stale pre-reconnect ack with same previewId and seq=1 must not complete post-reconnect input");

        var completedGen3 = session.TryCompletePending(reconnectPending!, accepted: true, reason: null, out _);
        Assert(completedGen3 && reconnectPending!.Completed && reconnectPending.Accepted && session.InFlightInput is null,
            "matching gen 3 ack must complete pending input");
    }

    private static void CheckInputQueueCoalescingAndOrderedRelease()
    {
        var session = new BrowserPreviewControlSession();
        var preview = Guid.NewGuid();
        session.BindContext(preview, transportEpoch: 1);
        session.ActivateControl(preview, transportEpoch: 1, controlGeneration: 10);

        var p1 = session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.KeyDown, Key: "Shift"));
        Assert(p1 is { Sequence: 1 }, "first input should dispatch immediately");

        Assert(session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseDown, X: 10, Y: 20, Button: BrowserMouseButton.Left)) is null,
            "second input must queue while seq=1 is in flight");
        Assert(session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseMove, X: 20, Y: 30)) is null, "move 1 queues");
        Assert(session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseMove, X: 40, Y: 50)) is null, "move 2 coalesces");
        Assert(session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseMove, X: 60, Y: 70)) is null, "move 3 coalesces");
        Assert(session.QueuedCount == 2, $"expected MouseDown + 1 coalesced MouseMove, got {session.QueuedCount}");

        Assert(session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.Wheel, X: 60, Y: 70, DeltaY: 1500, ViewportWidth: 1280, ViewportHeight: 720)) is null, "wheel 1 queues");
        Assert(session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.Wheel, X: 90, Y: 105, DeltaY: 1200, ViewportWidth: 1920, ViewportHeight: 1080)) is null, "wheel 2 coalesces & clamps");
        Assert(session.QueuedCount == 3, $"expected 3 queued entries, got {session.QueuedCount}");

        Assert(session.TryCompletePending(p1!, accepted: true, reason: null, out var p2) && p2 is { Sequence: 2, Payload.Kind: BrowserQueuedInputKind.MouseDown },
            "completing seq=1 must dispatch MouseDown at seq=2");
        Assert(session.TryCompletePending(p2!, accepted: true, reason: null, out var p3) && p3 is { Sequence: 3, Payload: { Kind: BrowserQueuedInputKind.MouseMove, X: 60, Y: 70 } },
            "completing seq=2 must dispatch coalesced MouseMove(60,70) at seq=3");
        Assert(session.TryCompletePending(p3!, accepted: true, reason: null, out var p4) && p4 is { Sequence: 4, Payload: { Kind: BrowserQueuedInputKind.Wheel, DeltaY: 2000, X: 90, Y: 105, ViewportWidth: 1920, ViewportHeight: 1080 } },
            "completing seq=3 must dispatch clamped Wheel(2000) at seq=4");
        Assert(session.TryCompletePending(p4!, accepted: true, reason: null, out var p5) && p5 is null,
            "queue should now be empty");

        var moveInFlight = session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseMove, X: 99, Y: 99));
        Assert(moveInFlight is { Sequence: 5 }, "move should dispatch at seq=5");
        Assert(session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.MouseMove, X: 120, Y: 120)) is null,
            "subsequent move queues behind seq=5");

        var immediateReleases = session.ReleaseHeldInputs(emitRemoteReleases: true);
        Assert(immediateReleases.Count == 0 && !session.HasDispatchedHeldInputs && session.HasPendingFlush,
            "local held state must clear immediately while MouseUp/KeyUp queue behind in-flight seq=5");

        var dupRelease = session.ReleaseHeldInputs(emitRemoteReleases: true);
        Assert(dupRelease.Count == 0, "repeated focus-loss must not duplicate releases");

        Assert(session.TryCompletePending(moveInFlight!, accepted: true, reason: null, out var relMouse) &&
               relMouse is { Sequence: 6, Payload: { Kind: BrowserQueuedInputKind.MouseUp, Button: BrowserMouseButton.Left } },
            "first release after in-flight completion must be MouseUp(Left)");
        Assert(session.TryCompletePending(relMouse!, accepted: true, reason: null, out var relKey) &&
               relKey is { Sequence: 7, Payload: { Kind: BrowserQueuedInputKind.KeyUp, Key: "Shift" } },
            "second release must be KeyUp(Shift)");
        Assert(session.TryCompletePending(relKey!, accepted: true, reason: null, out var done) && done is null && !session.HasPendingFlush,
            "all releases drained cleanly");

        var pPress = session.EnqueueInput(new BrowserInputPayload(BrowserQueuedInputKind.KeyDown, Key: "Control"));
        Assert(pPress is not null && session.DispatchedHeldKeys.Contains("Control"), "Control should be marked held");
        var disconnectReleases = session.ReleaseHeldInputs(emitRemoteReleases: false);
        Assert(disconnectReleases.Count == 0 && !session.HasDispatchedHeldInputs,
            "disconnect release must clear held inputs locally with zero wire emissions");
    }

    private static void CheckImeAndKeyboardTracking()
    {
        var ime = new BrowserPreviewImeTracker();

        var kdA = ime.OnPreviewKeyDown(Key.A, Key.None, ModifierKeys.None);
        Assert(kdA is { Kind: BrowserKeyForwardKind.KeyDown, RemoteKey: "a" }, $"expected KeyDown('a'), got {kdA}");
        Assert(ime.OnTextInput("a") is null, "plain ASCII TextInput immediately after KeyDown('a') must be suppressed");
        var kuA = ime.OnPreviewKeyUp(Key.A, Key.None);
        Assert(kuA is { Kind: BrowserKeyForwardKind.KeyUp, RemoteKey: "a" }, $"expected KeyUp('a'), got {kuA}");

        Assert(ime.OnPreviewKeyDown(Key.LeftShift, Key.None, ModifierKeys.Shift) is { Kind: BrowserKeyForwardKind.KeyDown, RemoteKey: "Shift" }, "Shift down");
        Assert(ime.OnPreviewKeyDown(Key.D1, Key.None, ModifierKeys.Shift) is { Kind: BrowserKeyForwardKind.KeyDown, RemoteKey: "1" }, "1 down");
        Assert(ime.OnTextInput("!") is null, "Shift+1 duplicate TextInput('!') must be suppressed");
        Assert(ime.OnPreviewKeyUp(Key.D1, Key.None) is { Kind: BrowserKeyForwardKind.KeyUp, RemoteKey: "1" }, "1 up");
        Assert(ime.OnPreviewKeyUp(Key.LeftShift, Key.None) is { Kind: BrowserKeyForwardKind.KeyUp, RemoteKey: "Shift" }, "Shift up");

        Assert(ime.OnPreviewKeyDown(Key.ImeProcessed, Key.N, ModifierKeys.None).Kind == BrowserKeyForwardKind.Suppress, "ImeProcessed N suppressed");
        ime.OnCompositionStarted("n");
        Assert(ime.IsComposing, "IsComposing must be true during composition");
        ime.OnCompositionUpdated("ni");
        Assert(ime.OnPreviewKeyDown(Key.ImeProcessed, Key.Enter, ModifierKeys.None).Kind == BrowserKeyForwardKind.Suppress, "ImeProcessed Enter suppressed");
        Assert(ime.OnPreviewKeyUp(Key.ImeProcessed, Key.Enter).Kind == BrowserKeyForwardKind.Suppress, "ImeProcessed KeyUp suppressed");
        var committed = ime.OnTextInput("你");
        Assert(committed == "你" && !ime.IsComposing, $"expected committed '你' and IsComposing=false, got '{committed}'");

        Assert(ime.OnPreviewKeyDown(Key.ImeProcessed, Key.W, ModifierKeys.None).Kind == BrowserKeyForwardKind.Suppress, "ImeProcessed W suppressed");
        ime.OnCompositionStarted("w");
        Assert(ime.OnPreviewKeyDown(Key.ImeProcessed, Key.Escape, ModifierKeys.None).Kind == BrowserKeyForwardKind.Suppress, "ImeProcessed Escape suppressed");
        ime.OnCompositionUpdated(string.Empty);
        Assert(!ime.IsComposing && ime.OnTextInput(string.Empty) is null, "cancelled IME must reset IsComposing and emit nothing");

        Assert(ime.OnPreviewKeyDown(Key.LeftCtrl, Key.None, ModifierKeys.Control) is { Kind: BrowserKeyForwardKind.KeyDown, RemoteKey: "Control" }, "Ctrl down");
        Assert(ime.OnPreviewKeyDown(Key.C, Key.None, ModifierKeys.Control) is { Kind: BrowserKeyForwardKind.KeyDown, RemoteKey: "c" }, "C down");
        Assert(ime.OnTextInput("\x03") is null, "control char from Ctrl+C must be ignored");
        Assert(ime.OnPreviewKeyUp(Key.C, Key.None) is { Kind: BrowserKeyForwardKind.KeyUp, RemoteKey: "c" }, "C up");
        Assert(ime.OnPreviewKeyUp(Key.LeftCtrl, Key.None) is { Kind: BrowserKeyForwardKind.KeyUp, RemoteKey: "Control" }, "Ctrl up");

        Assert(ime.OnTextInput("，") == "，", "direct CJK punctuation must emit");
        Assert(ime.OnTextInput("😀") == "😀", "direct emoji input must emit");
    }

    private static void CheckRealWindowTakeoverInputMappingImeBlurAndReconnectFence(string tempRoot, string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var previewId = Guid.NewGuid();
        var view = new BrowserPreviewView
        {
            PreviewId = previewId,
            MembershipId = Guid.NewGuid(),
            AgentId = Guid.NewGuid(),
            AgentName = "大肥鱼",
            BranchId = branchId,
            Sequence = 1,
            Title = "合成登录与画布页",
            Entry = "synthetic-login.html",
            Width = 1280,
            Height = 720,
            Action = "open",
            UpdatedAt = DateTimeOffset.UtcNow,
            StreamCapable = true,
            StreamConnected = true
        };

        var frameCongested640 = CreateSyntheticPagePng(640, 360, Color.FromRgb(42, 128, 96));
        var frameOriginal1280 = CreateSyntheticPagePng(1280, 720, Color.FromRgb(40, 108, 160));

        // 1. Legacy/unnegotiated peer: saved "original" preference must downgrade to "auto" and disable Original radio.
        var prefsStore = new BrowserPreviewPreferencesStore(Path.Combine(tempRoot, "control-prefs"));
        WaitTask(prefsStore.SaveAsync(new BrowserPreviewPreferencesStore.Preferences(15, 720, BrowserPreviewPreferencesStore.OriginalQuality)));

        var legacyControlSource = new SyntheticControlPreviewSource
        {
            SupportsControl = false,
            SupportsOriginalQuality = false,
            Session = view
        };

        var legacyWin = BrowserPreviewWindow.OpenWithSource(legacyControlSource, projectId, branchId, "能力协商测试群", owner: null, autoPoll: false, preferencesStore: prefsStore);
        try
        {
            legacyWin.ShowActivated = false;
            legacyWin.ShowInTaskbar = false;
            WaitFor(() => legacyControlSource.ActiveChannel is not null && legacyWin.IsStreamModeForTest, 4000, () => "legacy stream connect");
            var legacyConn = legacyControlSource.ActiveChannel!;
            legacyConn.Push(new BrowserPreviewStreamMessage(
                "state",
                Preview: view,
                Stream: new BrowserPreviewStreamState
                {
                    Capable = true,
                    Connected = true,
                    ViewerCount = 1,
                    Requested = new BrowserPreviewStreamSettings { Revision = 1, Fps = 15, Height = 720, Quality = "auto" },
                    Applied = new BrowserPreviewStreamActual { Fps = 15, Width = 1280, Height = 720, Quality = "auto" },
                    AppliedRevision = 1
                }));
            Drain();
            Assert(!legacyWin.IsOriginalQualityEnabledForTest && !legacyWin.IsOriginalQualityCheckedForTest,
                "unnegotiated peer must disable Original radio and fall back from stored original preference");
            Assert(!legacyWin.IsTakeoverEnabledForTest, "unnegotiated peer must disable Takeover button");
            Assert(legacyConn.SentSettings.All(s => s.Quality != BrowserPreviewPreferencesStore.OriginalQuality),
                "unnegotiated peer must never receive quality='original'");
        }
        finally
        {
            legacyWin.Close();
            Drain();
        }

        // 2. Full capability-negotiated peer: Original quality, Takeover/Handback, Fit letterbox + congestion mapping, 1:1, IME, blur release & late-ack fence.
        var controlSource = new SyntheticControlPreviewSource
        {
            SupportsControl = true,
            SupportsOriginalQuality = true,
            Session = view
        };
        var window = BrowserPreviewWindow.OpenWithSource(controlSource, projectId, branchId, "控制联调合成群", owner: null, autoPoll: false, preferencesStore: prefsStore);
        try
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.Left = -16000;
            window.Top = -16000;
            window.Width = 720;
            window.Height = 760; // Tall container produces vertical letterboxing around 16:9 image.
            WaitFor(() => controlSource.ActiveChannel is not null && window.IsStreamModeForTest, 4000, () => "control stream connect");
            var conn1 = controlSource.ActiveChannel!;

            conn1.Push(new BrowserPreviewStreamMessage(
                "state",
                Preview: view,
                Stream: new BrowserPreviewStreamState
                {
                    Capable = true,
                    Connected = true,
                    ViewerCount = 1,
                    Requested = new BrowserPreviewStreamSettings { Revision = 1, Fps = 15, Height = 720, Quality = "auto" },
                    Applied = new BrowserPreviewStreamActual { Fps = 15, Width = 1280, Height = 720, Quality = "auto" },
                    AppliedRevision = 1
                }));
            conn1.EmitViewportInfo(new BrowserPreviewViewportInfo(1280, 720, "image/png"));
            conn1.Push(new BrowserPreviewStreamMessage(
                "frame",
                FrameHeader: new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, 1, 10, 640, 360),
                FramePayload: frameCongested640));

            WaitFor(() => window.HasFrameForTest && window.DisplayedWidthForTest == 640 && window.IsOriginalQualityEnabledForTest,
                4000, () => $"hasFrame={window.HasFrameForTest}, w={window.DisplayedWidthForTest}, orig={window.IsOriginalQualityEnabledForTest}");
            Drain();
            window.UpdateLayout();
            Drain();

            // Stored "original" preference should automatically restore for negotiated peer.
            WaitFor(() => conn1.SentSettings.Any(s => s.Quality == BrowserPreviewPreferencesStore.OriginalQuality),
                4000, () => "initial negotiated original settings send");
            Assert(window.IsOriginalQualityCheckedForTest, "Original quality radio should sync when negotiated");
            Assert(window.LogicalViewportWidthForTest == 1280 && window.LogicalViewportHeightForTest == 720,
                "logical viewport dimensions must remain 1280x720 despite 640x360 congested frame");
            Assert(window.StatusTextForTest.Contains("1280 × 720", StringComparison.Ordinal),
                $"footer status should show viewport 1280x720 when congested frame is 640x360: {window.StatusTextForTest}");

            // Click Takeover button -> RequestTakeoverAsync -> ControlStateReceived("user", "agent") stays pending -> ControlStateReceived("user", "user") unlocks input.
            var takeoverBtn = (Button)window.FindName("TakeoverToggleButton");
            Assert(takeoverBtn.IsEnabled, "Takeover button must be enabled");
            ((IInvokeProvider)new ButtonAutomationPeer(takeoverBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => conn1.TakeoverRequests.Contains(previewId) && window.ControlPhaseForTest == BrowserControlPhase.RequestingTakeover,
                4000, () => $"phase={window.ControlPhaseForTest}");

            // Hub granted controller="user" while Receiver applied_controller is still "agent" -> MUST block input until Receiver confirms!
            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "agent", 1, 0, OwnedBySelf: true));
            Drain();
            Assert(window.ControlPhaseForTest == BrowserControlPhase.RequestingTakeover,
                $"input must remain blocked until Receiver confirms applied_controller='user' (got {window.ControlPhaseForTest})");
            var surface = (Grid)window.FindName("ViewportSurface");
            var frameImage = (Image)window.FindName("BrowserFrame");
            var topLeftBeforeBanner = frameImage.TranslatePoint(new Point(0, 0), surface);
            var centerBeforeBanner = new Point(topLeftBeforeBanner.X + frameImage.ActualWidth / 2, topLeftBeforeBanner.Y + frameImage.ActualHeight / 2);
            Assert(!window.SimulatePointerDownForTest(centerBeforeBanner, BrowserMouseButton.Left) && conn1.SentInputs.Count == 0,
                "mouse input must be rejected before Receiver confirmation");

            // Second viewer case: owned_by_self=false enters Unavailable and disables takeover.
            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 1, 1, OwnedBySelf: false));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Unavailable && !window.IsTakeoverEnabledForTest,
                4000, () => $"otherViewer phase={window.ControlPhaseForTest}");
            Assert(window.NoticeBannerTextForTest.Contains("另一位观察者", StringComparison.Ordinal),
                $"expected other viewer notice, got '{window.NoticeBannerTextForTest}'");

            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 1, 1, OwnedBySelf: true));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && window.ControlGenerationForTest == 1,
                4000, () => $"phase={window.ControlPhaseForTest}, gen={window.ControlGenerationForTest}");
            Assert(window.LiveModeBadgeTextForTest == "已接管" && window.TakeoverButtonTextForTest == "交还控制",
                $"unexpected takeover badge/button text: badge='{window.LiveModeBadgeTextForTest}', btn='{window.TakeoverButtonTextForTest}'");
            window.UpdateLayout();
            Drain();
            Save(window, screenshots, "browser-preview-controlling-light.png");

            // Test Fit mode letterboxing + congestion downscale mapping using current ViewportSurface geometry (after notice banner layout).
            var topLeft = frameImage.TranslatePoint(new Point(0, 0), surface);
            var centerOnSurface = new Point(topLeft.X + frameImage.ActualWidth / 2, topLeft.Y + frameImage.ActualHeight / 2);
            Assert(topLeft.Y > 10, $"expected top letterbox margin in tall window, got topLeft={topLeft}");

            // Click inside top letterbox bar -> ignored.
            Assert(!window.SimulatePointerDownForTest(new Point(surface.ActualWidth / 2, 2), BrowserMouseButton.Left),
                "click inside Fit top letterbox bar must be ignored");

            // Click center of displayed image -> must map to center of 1280x720 viewport (640, 360), NOT (320, 180)!
            Assert(window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left), "center click should send MouseDown");
            WaitFor(() => conn1.SentInputs.Count == 1, 4000, () => "mouse down sent");
            var firstInput = conn1.SentInputs[0];
            Assert(firstInput.InputSequence == 1 && firstInput.ControlGeneration == 1 &&
                   firstInput.Payload.Kind == BrowserQueuedInputKind.MouseDown &&
                   Math.Abs(firstInput.Payload.X - 640) < 2.0 && Math.Abs(firstInput.Payload.Y - 360) < 2.0,
                $"expected center click at viewport (640,360), got ({firstInput.Payload.X}, {firstInput.Payload.Y})");

            // Ack seq=1 and verify wheel + drag-move + mouse-up + Chinese IME.
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 1, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=1 ack completed");

            // Drag outside top letterbox clamps Y -> 0; then release MouseUp.
            Assert(window.SimulatePointerMoveForTest(new Point(topLeft.X + frameImage.ActualWidth / 2, 1)), "drag into letterbox should clamp");
            WaitFor(() => conn1.SentInputs.Count == 2, 4000, () => "mouse move sent");
            Assert(Math.Abs(conn1.SentInputs[1].Payload.Y) < 0.01, $"drag outside top letterbox must clamp Y=0, got {conn1.SentInputs[1].Payload.Y}");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 2, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=2 ack completed");

            Assert(window.SimulatePointerUpForTest(new Point(topLeft.X + frameImage.ActualWidth / 2, 1), BrowserMouseButton.Left), "mouse up sent");
            WaitFor(() => conn1.SentInputs.Count == 3, 4000, () => "mouse up sent");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 3, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=3 ack completed");

            // Switch to 1:1 mode and verify coordinate mapping on BrowserFrameActual while congested 640x360 image is shown.
            ((RadioButton)window.FindName("ActualZoomRadio")).IsChecked = true;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(window.SimulateWheelForTest(new Point(320, 180), delta: -120), "1:1 wheel should forward");
            WaitFor(() => conn1.SentInputs.Count == 4, 4000, () => "wheel sent");
            var wheelInput = conn1.SentInputs[3];
            Assert(wheelInput.Payload.Kind == BrowserQueuedInputKind.Wheel &&
                   Math.Abs(wheelInput.Payload.X - 640) < 1.0 && Math.Abs(wheelInput.Payload.Y - 360) < 1.0 &&
                   wheelInput.Payload.DeltaY == 120,
                $"1:1 congested wheel mapping mismatch: {wheelInput.Payload}");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 4, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=4 ack completed");
            ((RadioButton)window.FindName("FitZoomRadio")).IsChecked = true;
            Drain();

            // Chinese IME composition on BrowserPreviewWindow.
            window.SimulateKeyForTest(Key.ImeProcessed, isDown: true, imeProcessedKey: Key.N);
            window.SimulateImeCompositionForTest("n", "ni", null);
            Assert(window.IsImeComposingForTest, "window IME composing flag should be true");
            window.SimulateImeCompositionForTest(null, null, "你好");
            WaitFor(() => conn1.SentInputs.Count == 5, 4000, () => "IME text input sent");
            Assert(conn1.SentInputs[4] is { Payload: { Kind: BrowserQueuedInputKind.TextInput, Text: "你好" }, ViewportWidth: null, ViewportHeight: null },
                $"unexpected IME payload or non-null viewport: {conn1.SentInputs[4]}");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 5, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=5 ack completed");

            // Hold Shift + Left, then blur window -> must release MouseUp(Left) and KeyUp(Shift) in LIFO order.
            window.SimulateKeyForTest(Key.LeftShift, isDown: true, modifiers: ModifierKeys.Shift);
            WaitFor(() => conn1.SentInputs.Count == 6, 4000, () => "Shift down sent");
            Assert(conn1.SentInputs[5] is { ViewportWidth: null, ViewportHeight: null }, "KeyDown must omit viewport dimensions");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 6, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=6 ack completed");

            Assert(window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left), "Left down while Shift held");
            WaitFor(() => conn1.SentInputs.Count == 7, 4000, () => "Left down sent");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 7, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=7 ack completed");
            Assert(window.HasDispatchedHeldInputsForTest, "Shift and Left must be tracked as held");

            window.SimulateWindowBlurForTest();
            WaitFor(() => conn1.SentInputs.Count == 8 && !window.HasDispatchedHeldInputsForTest, 4000, () => "blur release MouseUp");
            Assert(conn1.SentInputs[7].Payload is { Kind: BrowserQueuedInputKind.MouseUp, Button: BrowserMouseButton.Left },
                $"first blur release must be MouseUp(Left), got {conn1.SentInputs[7].Payload}");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 8, Accepted: true));
            WaitFor(() => conn1.SentInputs.Count == 9, 4000, () => "blur release KeyUp Shift");
            Assert(conn1.SentInputs[8] is { Payload: { Kind: BrowserQueuedInputKind.KeyUp, Key: "Shift" }, ViewportWidth: null, ViewportHeight: null },
                $"second blur release must be KeyUp(Shift) without viewport coords, got {conn1.SentInputs[8]}");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 9, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=9 ack completed");

            // Blur release while window has zero valid viewport/frame dimensions -> emits release_all without coordinates!
            window.SimulateKeyForTest(Key.LeftShift, isDown: true, modifiers: ModifierKeys.Shift);
            WaitFor(() => conn1.SentInputs.Count == 10, 4000, () => "Shift down before zero-dim blur");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 10, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=10 ack completed");
            Assert(window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left), "Left down before zero-dim blur");
            WaitFor(() => conn1.SentInputs.Count == 11, 4000, () => "Left down before zero-dim blur");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 11, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=11 ack completed");
            window.ClearViewportDimensionsForTest();
            window.SimulateWindowBlurForTest();
            WaitFor(() => conn1.SentInputs.Count == 12 && !window.HasDispatchedHeldInputsForTest, 4000, () => "zero-dim blur release_all");
            Assert(conn1.SentInputs[11] is { Payload: { Kind: BrowserQueuedInputKind.ReleaseAll, X: 0, Y: 0 }, ViewportWidth: null, ViewportHeight: null },
                $"zero-dimension blur must emit release_all without coordinates, got {conn1.SentInputs[11]}");
            conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 1, 12, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "seq=12 ack completed");

            // Verification pause state keeps notice visible across incoming frames.
            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "agent", "agent", 2, 2, PausedForVerification: true, Reason: "manual_verification"));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.PausedForVerification &&
                          window.NoticeBannerTextForTest.Contains("人工验证", StringComparison.Ordinal),
                4000, () => $"phase={window.ControlPhaseForTest}, notice={window.NoticeBannerTextForTest}");
            conn1.Push(new BrowserPreviewStreamMessage(
                "frame",
                FrameHeader: new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, 2, 20, 1280, 720),
                FramePayload: frameOriginal1280));
            WaitFor(() => window.DisplayedWidthForTest == 1280 && window.DisplayedFrameSeqForTest == 2, 4000, () => "original 1280 frame");
            Assert(window.NoticeBannerTextForTest.Contains("人工验证", StringComparison.Ordinal),
                "incoming video frame must not wipe out verification pause notice");
            SwitchPalette("Dark");
            Drain();
            Save(window, screenshots, "browser-preview-verification-dark.png");
            SwitchPalette("Light");
            Drain();

            // Verify unowned state preserves Takeover button, mismatched controller="agent"/applied="user" stays blocked,
            // and generation transition 3/1 -> 3/3 MUST keep input blocked on 3/1 and fire once only on 3/3.
            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "agent", "agent", 2, 2, OwnedBySelf: false));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Observing && window.IsTakeoverEnabledForTest,
                4000, () => $"unowned takeover ready phase={window.ControlPhaseForTest}, enabled={window.IsTakeoverEnabledForTest}");

            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "agent", "user", 3, 3, OwnedBySelf: true));
            Drain();
            Assert(window.ControlPhaseForTest == BrowserControlPhase.Observing && window.IsTakeoverEnabledForTest,
                $"controller=agent must never unlock even when applied_controller=user (phase={window.ControlPhaseForTest})");

            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 3, 1, OwnedBySelf: true));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.RequestingTakeover,
                4000, () => $"expected RequestingTakeover on 3/1, got {window.ControlPhaseForTest}");
            window.UpdateLayout();
            Drain();
            var gen3Center = frameImage.TranslatePoint(new Point(frameImage.ActualWidth / 2, frameImage.ActualHeight / 2), surface);
            Assert(!window.SimulatePointerDownForTest(gen3Center, BrowserMouseButton.Left),
                "3/1 stale applied generation must block pointer input");
            window.SimulateKeyForTest(Key.A, isDown: true);
            Drain();
            Assert(conn1.SentInputs.Count == 12 && window.InFlightInputForTest is null,
                $"3/1 transition must send zero inputs, sent={conn1.SentInputs.Count}");

            // Cross-reconnect late same-seq ack regression on real BrowserPreviewWindow:
            // Takeover gen=3 (3/3) unlocks once, sends Shift at seq=1 without ack, then WS drops & reconnects (conn2, gen=4) sending 'a' at seq=1.
            // Late ack from conn1 (gen=3, seq=1) must NOT clear conn2's in-flight 'a' at seq=1!
            conn1.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 3, 3, OwnedBySelf: true));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && window.ControlGenerationForTest == 3,
                4000, () => "gen=3 active");
            Assert(conn1.SentInputs.Count == 12, "entering 3/3 must not replay blocked 3/1 inputs");
            window.SimulateKeyForTest(Key.LeftShift, isDown: true, modifiers: ModifierKeys.Shift);
            WaitFor(() => conn1.SentInputs.Count == 13 && window.InFlightInputForTest is { ControlGeneration: 3, Sequence: 1 },
                4000, () => "gen=3 Shift seq=1 in flight");

            var prevDelays = BrowserPreviewWindow.StreamReconnectDelaysOverride;
            BrowserPreviewWindow.StreamReconnectDelaysOverride = [TimeSpan.FromMilliseconds(80)];
            try
            {
                _ = conn1.DisposeAsync();
                WaitFor(() => controlSource.ActiveChannel is not null && !ReferenceEquals(controlSource.ActiveChannel, conn1) && window.IsStreamModeForTest,
                    4000, () => "reconnect conn2");
                var conn2 = controlSource.ActiveChannel!;
                conn2.Push(new BrowserPreviewStreamMessage(
                    "state",
                    Preview: view,
                    Stream: new BrowserPreviewStreamState
                    {
                        Capable = true,
                        Connected = true,
                        ViewerCount = 1,
                        Requested = new BrowserPreviewStreamSettings { Revision = 1, Fps = 15, Height = 720, Quality = "original" },
                        Applied = new BrowserPreviewStreamActual { Fps = 15, Width = 1280, Height = 720, Quality = "original" },
                        AppliedRevision = 1
                    }));
                conn2.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 4, 4));
                WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && window.ControlGenerationForTest == 4,
                    4000, () => $"gen4 phase={window.ControlPhaseForTest}, gen={window.ControlGenerationForTest}");
                Assert(!window.HasDispatchedHeldInputsForTest, "reconnected gen=4 must start with zero held inputs from gen=3 Shift");

                window.SimulateKeyForTest(Key.A, isDown: true);
                WaitFor(() => conn2.SentInputs.Count == 1 && window.InFlightInputForTest is { ControlGeneration: 4, Sequence: 1 },
                    4000, () => "gen=4 KeyA seq=1 in flight");

                // Inject stale seq=1 ack from gen=3 via both conn1 (unsubscribed) and conn2 (wrong gen=3)!
                conn1.EmitInputAck(new BrowserPreviewControlAck(previewId, 3, 1, Accepted: true));
                conn2.EmitInputAck(new BrowserPreviewControlAck(previewId, 3, 1, Accepted: true));
                Drain();
                Assert(window.InFlightInputForTest is { ControlGeneration: 4, Sequence: 1, Completed: false },
                    "stale gen=3 seq=1 ack must NEVER complete gen=4 seq=1 input");

                // Now proper gen=4 seq=1 ack arrives -> completes cleanly!
                conn2.EmitInputAck(new BrowserPreviewControlAck(previewId, 4, 1, Accepted: true));
                WaitFor(() => window.InFlightInputForTest is null, 4000, () => "gen=4 seq=1 ack completed");

                // Handback via Takeover button releases held 'a' then sends HandbackControlAsync.
                ((IInvokeProvider)new ButtonAutomationPeer(takeoverBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
                WaitFor(() => conn2.SentInputs.Count == 2 && conn2.SentInputs[1].Payload is { Kind: BrowserQueuedInputKind.KeyUp, Key: "a" },
                    4000, () => "handback releases held 'a'");
                conn2.EmitInputAck(new BrowserPreviewControlAck(previewId, 4, 2, Accepted: true));
                WaitFor(() => conn2.HandbackCalls.Count == 1, 4000, () => "handback sent after release ack");

                // Uncertain delivery (SendInputAsync failure) releases held state, drops to Observing, and requests handback.
                conn2.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 5, 5, OwnedBySelf: true));
                WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && window.ControlGenerationForTest == 5,
                    4000, () => "gen=5 active");
                window.SimulateKeyForTest(Key.LeftShift, isDown: true, modifiers: ModifierKeys.Shift);
                WaitFor(() => conn2.SentInputs.Count == 3 && window.HasDispatchedHeldInputsForTest, 4000, () => "gen=5 Shift held");
                conn2.EmitInputAck(new BrowserPreviewControlAck(previewId, 5, 1, Accepted: true));
                WaitFor(() => window.InFlightInputForTest is null, 4000, () => "gen=5 seq=1 acked");
                conn2.FailNextSendInput = true;
                window.SimulateKeyForTest(Key.B, isDown: true);
                WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Observing &&
                              !window.HasDispatchedHeldInputsForTest &&
                              conn2.HandbackCalls.Count == 2,
                    4000, () => $"uncertain abort phase={window.ControlPhaseForTest}, handback={conn2.HandbackCalls.Count}");
                Assert(conn2.HandbackCalls[1].Reason == "disconnected",
                    $"expected disconnected handback reason, got {conn2.HandbackCalls[1].Reason}");

                // Route an actual mouse event through the WPF image/ScrollViewer hierarchy rather than the payload test helper.
                conn2.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 6, 6, OwnedBySelf: true));
                conn2.EmitViewportInfo(new BrowserPreviewViewportInfo(1920, 1080, "image/jpeg"));
                WaitFor(() => window.ControlGenerationForTest == 6 && window.LogicalViewportWidthForTest == 1920,
                    4000, () => "routed click takeover 1080p");
                void AckRoutedInputs()
                {
                    // CaptureMouse can also emit a move; acknowledge every serialized event before asserting the click pair.
                    for (var i = 0; i < 16; i++)
                    {
                        Drain();
                        if (window.InFlightInputForTest is not { } pending) return;
                        conn2.EmitInputAck(new BrowserPreviewControlAck(previewId, 6, pending.Sequence, Accepted: true));
                    }
                    Assert(window.InFlightInputForTest is null, "routed input queue did not drain");
                }

                void CheckRoutedClick(UIElement source, Point point, int width, int height, string mode)
                {
                    AckRoutedInputs();
                    var before = conn2.SentInputs.Count;
                    window.SimulateRoutedPointerClickForTest(source, point);
                    AckRoutedInputs();
                    var clicks = conn2.SentInputs.Skip(before).Where(input => input.Payload.Kind is BrowserQueuedInputKind.MouseDown or BrowserQueuedInputKind.MouseUp).ToArray();
                    Assert(clicks.Length == 2 && clicks[0].Payload.Kind == BrowserQueuedInputKind.MouseDown && clicks[1].Payload.Kind == BrowserQueuedInputKind.MouseUp,
                        $"{mode} {height}p WPF event route must send exactly one down/up pair, got {clicks.Length}");
                    Assert(clicks.All(input => Math.Abs(input.Payload.X - width / 2) < 2 && Math.Abs(input.Payload.Y - height / 2) < 2 && input.ViewportWidth == width && input.ViewportHeight == height),
                        $"{mode} {height}p routed click must match the logical viewport center");
                }
                ((RadioButton)window.FindName("ActualZoomRadio")).IsChecked = true;
                window.UpdateLayout();
                Drain();
                var actualImage = (Image)window.FindName("BrowserFrameActual");
                CheckRoutedClick(actualImage, new Point(actualImage.ActualWidth / 2, actualImage.ActualHeight / 2), 1920, 1080, "1:1");
                Save(window, screenshots, "browser-preview-routed-actual-1080.png");

                var scroll = (ScrollViewer)window.FindName("ActualSizeScroll");
                var scrollbar = (System.Windows.Controls.Primitives.ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar", scroll);
                var beforeScrollbar = conn2.SentInputs.Count;
                window.SimulateRoutedPointerClickForTest(scrollbar, new Point(actualImage.ActualWidth / 2, actualImage.ActualHeight / 2));
                AckRoutedInputs();
                Assert(!conn2.SentInputs.Skip(beforeScrollbar).Any(input => input.Payload.Kind is BrowserQueuedInputKind.MouseDown or BrowserQueuedInputKind.MouseUp),
                    "local 1:1 scrollbar must not become remote page input");

                ((RadioButton)window.FindName("FitZoomRadio")).IsChecked = true;
                window.UpdateLayout();
                Drain();
                var fitTopLeft = frameImage.TranslatePoint(new Point(0, 0), surface);
                var fitCenter = fitTopLeft + new Vector(frameImage.ActualWidth / 2, frameImage.ActualHeight / 2);
                foreach (var (width, height) in new[] { (1920, 1080), (1280, 720) })
                {
                    conn2.EmitViewportInfo(new BrowserPreviewViewportInfo(width, height, "image/jpeg"));
                    WaitFor(() => window.LogicalViewportWidthForTest == width, 4000, () => "fit viewport size applied");
                    CheckRoutedClick(frameImage, fitCenter, width, height, "fit");
                }

                var beforeEscape = conn2.SentInputs.Count;
                PopupEscapeChecks.Press(surface);
                Assert(!window.IsVisible && !conn2.SentInputs.Skip(beforeEscape).Any(input => input.Payload.Key == "Escape"),
                    "Escape in the controlled viewport did not close the preview locally");
            }
            finally
            {
                BrowserPreviewWindow.StreamReconnectDelaysOverride = prevDelays;
            }
        }
        finally
        {
            if (window.IsVisible) window.Close();
            Drain();
        }
    }

    private static void CheckRealRemoteStreamTransportEndToEnd(string tempRoot, string? screenshots)
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var previewId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var updatedAt = DateTimeOffset.UtcNow;

        var view = new BrowserPreviewView
        {
            PreviewId = previewId,
            MembershipId = membershipId,
            AgentId = agentId,
            AgentName = "大肥鱼",
            BranchId = branchId,
            Sequence = 1,
            Title = "外站登录联调页",
            Entry = "https://login.example.test/signin",
            SiteOrigin = "https://login.example.test",
            Width = 1280,
            Height = 720,
            Action = "navigate",
            UpdatedAt = updatedAt,
            StreamCapable = true,
            StreamConnected = true,
            ControlCapable = true
        };

        var pngBytes = CreateSyntheticPagePng(1280, 720, Color.FromRgb(42, 128, 96));
        var pngPacket = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(
                BrowserPreviewStreamProtocol.ProtocolVersion,
                BrowserPreviewStreamProtocol.EncodingPng,
                BrowserPreviewStreamProtocol.FlagActionKeyframe,
                0,
                1,
                10,
                1280,
                720),
            pngBytes);

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        using var serverCts = new CancellationTokenSource();
        using var sendGate = new SemaphoreSlim(1, 1);
        var inboundMessages = new ConcurrentQueue<string>();
        string? observedInteractiveHeader = null;
        string? observedTabsHeader = null;
        WebSocket? serverSocket = null;
        var socketConnected = new ManualResetEventSlim(false);

        async Task SendServerTextAsync(string json)
        {
            WaitFor(() => socketConnected.IsSet && serverSocket is not null, 4000, () => "ws accept");
            await sendGate.WaitAsync(serverCts.Token);
            try
            {
                await serverSocket!.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, serverCts.Token);
            }
            finally
            {
                sendGate.Release();
            }
        }

        async Task SendServerBinaryAsync(byte[] packet)
        {
            WaitFor(() => socketConnected.IsSet && serverSocket is not null, 4000, () => "ws accept");
            await sendGate.WaitAsync(serverCts.Token);
            try
            {
                await serverSocket!.SendAsync(packet, WebSocketMessageType.Binary, true, serverCts.Token);
            }
            finally
            {
                sendGate.Release();
            }
        }

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverCts.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync().WaitAsync(serverCts.Token);
                    if (!context.Request.IsWebSocketRequest)
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                        continue;
                    }

                    observedInteractiveHeader = context.Request.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader];
                    observedTabsHeader = context.Request.Headers[DesktopProtocol.BrowserPreviewTabsHeader];
                    var wsContext = await context.AcceptWebSocketAsync(DesktopProtocol.BrowserPreviewStreamSubprotocol);
                    serverSocket = wsContext.WebSocket;
                    socketConnected.Set();

                    var recvBuffer = new byte[16 * 1024];
                    using var ms = new MemoryStream();
                    while (wsContext.WebSocket.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                    {
                        var result = await wsContext.WebSocket.ReceiveAsync(recvBuffer, serverCts.Token);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(recvBuffer, 0, result.Count);
                        if (!result.EndOfMessage) continue;
                        inboundMessages.Enqueue(Encoding.UTF8.GetString(ms.ToArray()));
                        ms.SetLength(0);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (HttpListenerException) { }
            catch (WebSocketException) { }
        });

        using var remoteFactory = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = $"http://127.0.0.1:{port}",
            AccessToken = "synthetic-desktop-token",
            ClientId = Guid.NewGuid()
        });

        var prefsStore = new BrowserPreviewPreferencesStore(Path.Combine(tempRoot, "remote-e2e-prefs"));
        WaitTask(prefsStore.SaveAsync(new BrowserPreviewPreferencesStore.Preferences(15, 720, BrowserPreviewPreferencesStore.OriginalQuality)));

        var remoteSource = new LoopbackRemotePreviewSource(remoteFactory, view);
        var window = BrowserPreviewWindow.OpenWithSource(remoteSource, projectId, branchId, "真实流联调群", owner: null, autoPoll: false, preferencesStore: prefsStore);
        try
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.Left = -16000;
            window.Top = -16000;
            window.Width = 720;
            window.Height = 760;

            WaitFor(() => socketConnected.IsSet, 4000, () => "real ClientWebSocket handshake");
            Assert(string.Equals(observedInteractiveHeader, DesktopProtocol.Version, StringComparison.Ordinal),
                $"expected {DesktopProtocol.BrowserPreviewInteractiveHeader}={DesktopProtocol.Version}, got '{observedInteractiveHeader}'");
            Assert(string.Equals(observedTabsHeader, DesktopProtocol.Version, StringComparison.Ordinal),
                "Modern RemoteBrowserPreviewStream must opt in to tab metadata explicitly");

            string StateJson(
                int viewerCount,
                string reqQuality,
                string appQuality,
                string appEncoding,
                int appRev,
                string controller,
                string appliedController,
                int ctrlRev,
                int ctrlAppRev,
                bool ownedBySelf,
                string? statsEncoding = null,
                string? statsQuality = null) => JsonSerializer.Serialize(new
            {
                type = "state",
                preview = new
                {
                    preview_id = previewId,
                    kind = "browser",
                    membership_id = membershipId,
                    agent_id = agentId,
                    agent_name = view.AgentName,
                    branch_id = branchId,
                    sequence = view.Sequence,
                    title = view.Title,
                    entry = view.Entry,
                    site_origin = view.SiteOrigin,
                    width = 1280,
                    height = 720,
                    action = view.Action,
                    updated_at = updatedAt,
                    stream_capable = true,
                    stream_connected = true,
                    control_capable = true
                },
                stream = new
                {
                    capable = true,
                    connected = true,
                    viewer_count = viewerCount,
                    requested = new { revision = 1, fps = 15, height = 720, quality = reqQuality },
                    applied = new { fps = 15, width = 1280, height = 720, quality = appQuality, encoding = appEncoding },
                    applied_revision = appRev,
                    stats = statsEncoding is null ? null : new
                    {
                        actual_fps = 15.0,
                        width = 1280,
                        height = 720,
                        quality = statsQuality ?? appQuality,
                        encoding = statsEncoding,
                        jpeg_quality = statsEncoding == "image/png" ? 0 : 85,
                        dropped = 0,
                        buffered_bytes = 0
                    },
                    control_capable = true,
                    max_frame_bytes = BrowserPreviewStreamProtocol.MaxLargePayloadBytes,
                    supported_qualities = BrowserPreviewStreamProtocol.InteractiveQualities,
                    control = new
                    {
                        controller,
                        applied_controller = appliedController,
                        revision = ctrlRev,
                        applied_revision = ctrlAppRev,
                        owned_by_self = ownedBySelf
                    }
                }
            });

            WaitTask(SendServerTextAsync(StateJson(1, "auto", "original", "image/png", 1, "agent", "agent", 0, 0, false)));
            WaitTask(SendServerBinaryAsync(pngPacket));

            WaitFor(() => window.HasFrameForTest && window.IsOriginalQualityEnabledForTest && window.IsTakeoverEnabledForTest &&
                          string.Equals(window.FrameEncodingForTest, "image/png", StringComparison.Ordinal),
                4000, () => $"remote state/frame: has={window.HasFrameForTest}, orig={window.IsOriginalQualityEnabledForTest}, ctrl={window.IsTakeoverEnabledForTest}, enc={window.FrameEncodingForTest}");
            var entryTextBlock = (TextBlock)window.FindName("EntryText");
            Assert((entryTextBlock.ToolTip as string)?.Contains("https://login.example.test", StringComparison.Ordinal) == true,
                $"EntryText tooltip should preserve sanitized site_origin: '{entryTextBlock.ToolTip}'");

            var parsedInbound = new List<JsonDocument>();
            bool TryPullInbound(string expectedType, out JsonDocument? match)
            {
                while (inboundMessages.TryDequeue(out var raw))
                {
                    parsedInbound.Add(JsonDocument.Parse(raw));
                }
                match = parsedInbound.LastOrDefault(doc =>
                    doc.RootElement.TryGetProperty("type", out var t) &&
                    string.Equals(t.GetString(), expectedType, StringComparison.Ordinal));
                return match is not null;
            }

            // Original quality setting is sent over real RemoteBrowserPreviewStream automatically.
            WaitFor(() => TryPullInbound("settings", out var s) &&
                          s!.RootElement.TryGetProperty("quality", out var q) &&
                          q.GetString() == BrowserPreviewStreamQuality.Original,
                4000, () => "real RemoteBrowserPreviewStream settings(original)");

            // Click Takeover -> real WS sends {"type":"control","action":"acquire"}.
            var takeoverBtn = (Button)window.FindName("TakeoverToggleButton");
            ((IInvokeProvider)new ButtonAutomationPeer(takeoverBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => TryPullInbound("control", out var c) &&
                          c!.RootElement.TryGetProperty("action", out var a) &&
                          a.GetString() == BrowserPreviewControlActions.Acquire,
                4000, () => "real RemoteBrowserPreviewStream control acquire");

            // Hub granted controller="user", Receiver not confirmed yet -> blocked!
            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "user", "agent", 1, 0, true)));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.RequestingTakeover, 4000, () => "pending takeover phase");

            var surface = (Grid)window.FindName("ViewportSurface");
            var frameImage = (Image)window.FindName("BrowserFrame");
            window.UpdateLayout();
            Drain();
            var topLeft = frameImage.TranslatePoint(new Point(0, 0), surface);
            var centerOnSurface = new Point(topLeft.X + frameImage.ActualWidth / 2, topLeft.Y + frameImage.ActualHeight / 2);
            Assert(!window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left),
                "real window must block pointer input before Receiver confirms applied_controller='user'");

            // Receiver confirmed takeover.
            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "user", "user", 1, 1, true)));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && window.ControlGenerationForTest == 1,
                4000, () => $"confirmed controlling phase={window.ControlPhaseForTest}, gen={window.ControlGenerationForTest}");

            // Asynchronous route and popup blocks use distinct notices without losing control.
            WaitTask(SendServerTextAsync("""{"type":"navigation_notice","reason":"popup_blocked"}"""));
            WaitFor(() => window.NoticeBannerTextForTest == Loc.T("Preview.0331"), 4000, () => "popup feedback");
            Assert(window.ControlPhaseForTest == BrowserControlPhase.Controlling, "popup closure must not drop control");
            Save(window, screenshots, "browser-preview-popup-blocked.png");
            WaitTask(SendServerTextAsync("""{"type":"navigation_notice","reason":"navigation_blocked"}"""));
            WaitFor(() => window.NoticeBannerTextForTest == Loc.T("Preview.0330"), 4000, () => "navigation feedback");
            Assert(window.ControlPhaseForTest == BrowserControlPhase.Controlling, "navigation block must not drop control");
            Save(window, screenshots, "browser-preview-navigation-blocked.png");

            window.UpdateLayout();
            Drain();
            topLeft = frameImage.TranslatePoint(new Point(0, 0), surface);
            centerOnSurface = new Point(topLeft.X + frameImage.ActualWidth / 2, topLeft.Y + frameImage.ActualHeight / 2);

            // Real mouse_down over RemoteBrowserPreviewStream -> carries viewport_width/viewport_height -> ack.
            Assert(window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left), "real pointer down");
            WaitFor(() => TryPullInbound("input", out var m) &&
                          m!.RootElement.GetProperty("event").GetString() == BrowserPreviewInputEvents.MouseDown &&
                          m.RootElement.GetProperty("input_seq").GetInt64() == 1 &&
                          m.RootElement.GetProperty("viewport_width").GetInt32() == 1280 &&
                          m.RootElement.GetProperty("viewport_height").GetInt32() == 720,
                4000, () => "real RemoteBrowserPreviewStream mouse_down JSON");
            WaitTask(SendServerTextAsync(JsonSerializer.Serialize(new { type = "input_ack", control_revision = 1, input_seq = 1, accepted = true })));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "real wire input_ack seq=1");

            // Real Chinese IME text_input over RemoteBrowserPreviewStream -> omits viewport_width/viewport_height & x/y.
            window.SimulateKeyForTest(Key.ImeProcessed, isDown: true, imeProcessedKey: Key.N);
            window.SimulateImeCompositionForTest("n", "ni", null);
            window.SimulateImeCompositionForTest(null, null, "你好");
            JsonDocument? textInputDoc = null;
            WaitFor(() => TryPullInbound("input", out textInputDoc) &&
                          textInputDoc!.RootElement.GetProperty("event").GetString() == BrowserPreviewInputEvents.TextInput &&
                          textInputDoc.RootElement.GetProperty("input_seq").GetInt64() == 2 &&
                          textInputDoc.RootElement.GetProperty("text").GetString() == "你好",
                4000, () => "real RemoteBrowserPreviewStream text_input JSON");
            static bool IsAbsentOrNull(JsonElement obj, string prop) =>
                !obj.TryGetProperty(prop, out var value) || value.ValueKind == JsonValueKind.Null;
            Assert(IsAbsentOrNull(textInputDoc!.RootElement, "viewport_width") &&
                   IsAbsentOrNull(textInputDoc.RootElement, "viewport_height") &&
                   IsAbsentOrNull(textInputDoc.RootElement, "x") &&
                   IsAbsentOrNull(textInputDoc.RootElement, "y"),
                "real wire text_input must keep pointer coordinates and viewport dimensions null/omitted");
            Assert(!textInputDoc.RootElement.TryGetProperty("tab_id", out _) && !textInputDoc.RootElement.TryGetProperty("epoch", out _),
                "Legacy single-page stream must keep the old input JSON shape");
            WaitTask(SendServerTextAsync(JsonSerializer.Serialize(new { type = "input_ack", control_revision = 1, input_seq = 2, accepted = true })));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "real wire input_ack seq=2");

            // Mixed-viewer Option A downgrade: ViewerCount=2, Applied=sharp + stats encoding=image/jpeg while user keeps Original.
            WaitTask(SendServerTextAsync(StateJson(2, "original", "sharp", "image/jpeg", 2, "user", "user", 1, 1, true, "image/jpeg", "sharp")));
            WaitFor(() => window.SettingsStatusTextForTest.Contains("JPEG", StringComparison.Ordinal) &&
                          window.SettingsStatusTextForTest.Contains("兼容", StringComparison.Ordinal),
                4000, () => $"expected mixed-viewer JPEG downgrade notice, got '{window.SettingsStatusTextForTest}'");
            Assert(window.IsOriginalQualityCheckedForTest, "mixed-viewer fallback must keep Original radio checked");

            // control_rejected (already_controlled) moves window to Unavailable.
            WaitTask(SendServerTextAsync(JsonSerializer.Serialize(new
            {
                type = "control_rejected",
                reason = "already_controlled",
                control = new
                {
                    controller = "user",
                    applied_controller = "user",
                    revision = 1,
                    applied_revision = 1,
                    owned_by_self = false
                }
            })));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Unavailable &&
                          window.NoticeBannerTextForTest.Contains("另一位观察者", StringComparison.Ordinal),
                4000, () => $"expected control_rejected notice, got phase={window.ControlPhaseForTest}, notice='{window.NoticeBannerTextForTest}'");

            // Re-grant self and verify Handback sends {"type":"control","action":"release"} over RemoteBrowserPreviewStream.
            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "user", "user", 2, 2, true)));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && window.ControlGenerationForTest == 2,
                4000, () => "re-confirmed gen=2");
            parsedInbound.Clear();
            ((IInvokeProvider)new ButtonAutomationPeer(takeoverBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => TryPullInbound("control", out var r) &&
                          r!.RootElement.TryGetProperty("action", out var act) &&
                          act.GetString() == BrowserPreviewControlActions.Release,
                4000, () => "real RemoteBrowserPreviewStream control release");

            // Unowned state keeps Takeover enabled; 3/1 blocks inputs and 3/3 fires once only.
            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "agent", "agent", 2, 2, false)));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Observing && window.IsTakeoverEnabledForTest,
                4000, () => "unowned takeover enabled after release");

            parsedInbound.Clear();
            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "user", "user", 3, 1, true)));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.RequestingTakeover,
                4000, () => $"3/1 phase={window.ControlPhaseForTest}");
            window.UpdateLayout();
            Drain();
            topLeft = frameImage.TranslatePoint(new Point(0, 0), surface);
            centerOnSurface = new Point(topLeft.X + frameImage.ActualWidth / 2, topLeft.Y + frameImage.ActualHeight / 2);
            Assert(!window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left),
                "real RemoteBrowserPreviewStream 3/1 must reject pointer input");
            window.SimulateKeyForTest(Key.A, isDown: true);
            Drain();
            Assert(!TryPullInbound("input", out _), "3/1 must send zero wire inputs");

            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "user", "user", 3, 3, true)));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && window.ControlGenerationForTest == 3,
                4000, () => $"3/3 phase={window.ControlPhaseForTest}, gen={window.ControlGenerationForTest}");
            Drain();
            Assert(!TryPullInbound("input", out _), "entering 3/3 must not leak prior blocked inputs");

            Assert(window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left), "3/3 click should send once");
            WaitFor(() => TryPullInbound("input", out var g3) &&
                          g3!.RootElement.GetProperty("control_revision").GetInt32() == 3 &&
                          g3.RootElement.GetProperty("input_seq").GetInt64() == 1,
                4000, () => "3/3 mouse_down sent once");
            var gen3Inputs = parsedInbound.Count(doc =>
                doc.RootElement.TryGetProperty("type", out var t) &&
                string.Equals(t.GetString(), "input", StringComparison.Ordinal));
            Assert(gen3Inputs == 1, $"3/3 click must send exactly once, sent {gen3Inputs}");
            WaitTask(SendServerTextAsync(JsonSerializer.Serialize(new { type = "input_ack", control_revision = 3, input_seq = 1, accepted = true })));
            WaitFor(() => window.InFlightInputForTest is null, 4000, () => "gen=3 seq=1 ack");

            // In-flight input_ack timeout -> emits release_all + control release + drops to Observing.
            var prevAckTimeout = BrowserPreviewWindow.InputAckTimeoutOverride;
            BrowserPreviewWindow.InputAckTimeoutOverride = TimeSpan.FromMilliseconds(120);
            try
            {
                parsedInbound.Clear();
                window.SimulateKeyForTest(Key.LeftShift, isDown: true, modifiers: ModifierKeys.Shift);
                WaitFor(() => TryPullInbound("input", out var rAll) &&
                              rAll!.RootElement.GetProperty("event").GetString() == BrowserPreviewInputEvents.ReleaseAll &&
                              rAll.RootElement.GetProperty("control_revision").GetInt32() == 3,
                    4000, () => "timeout release_all");
                WaitFor(() => TryPullInbound("control", out var rel) &&
                              rel!.RootElement.TryGetProperty("action", out var act) &&
                              act.GetString() == BrowserPreviewControlActions.Release,
                    4000, () => "timeout control release");
                WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Observing &&
                              !window.HasDispatchedHeldInputsForTest &&
                              window.InFlightInputForTest is null,
                    4000, () => $"timeout reset phase={window.ControlPhaseForTest}");
                Assert(window.NoticeBannerTextForTest.Contains(HarnessHub.Client.Localization.Loc.T("Preview.0263"), StringComparison.Ordinal),
                    $"expected timeout handback notice, got '{window.NoticeBannerTextForTest}'");
            }
            finally
            {
                BrowserPreviewWindow.InputAckTimeoutOverride = prevAckTimeout;
            }

            // The real Remote WS transport must preserve the tab identity and epoch on
            // both the inbound metadata/frame and outbound control/input messages.
            var firstTab = Guid.NewGuid();
            var otherTab = Guid.NewGuid();
            string TabsJson(uint epoch, Guid active) => JsonSerializer.Serialize(new
            {
                type = "tabs_state", epoch, active_tab_id = active,
                tabs = new[] { new { tab_id = firstTab, title = "Sign in" }, new { tab_id = otherTab, title = "Approved details" } },
                site_origin = "https://login.example.test", entry = "https://login.example.test/signin"
            });
            byte[] EpochPacket(uint epoch, uint seq) => BrowserPreviewStreamProtocol.BuildPacket(
                new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, seq, seq * 10, 1280, 720, epoch), pngBytes);
            parsedInbound.Clear();
            while (inboundMessages.TryDequeue(out _)) { }
            WaitTask(SendServerTextAsync(TabsJson(1, firstTab)));
            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "user", "user", 4, 4, true)));
            WaitTask(SendServerBinaryAsync(EpochPacket(1, 2)));
            WaitFor(() => window.ActiveTabIdForTest == firstTab && window.PresentedTabEpochForTest == 1 && window.ControlGenerationForTest == 4);
            window.UpdateLayout();
            Drain();
            topLeft = frameImage.TranslatePoint(new Point(0, 0), surface);
            centerOnSurface = new Point(topLeft.X + frameImage.ActualWidth / 2, topLeft.Y + frameImage.ActualHeight / 2);
            Assert(window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left), "Real wire tab input should apply to the presented tab");
            WaitFor(() => TryPullInbound("input", out var input) &&
                input!.RootElement.GetProperty("tab_id").GetGuid() == firstTab &&
                input.RootElement.GetProperty("epoch").GetUInt32() == 1 &&
                input.RootElement.GetProperty("control_revision").GetInt32() == 4);
            WaitTask(SendServerTextAsync(JsonSerializer.Serialize(new { type = "input_ack", control_revision = 4, input_seq = 1, accepted = true })));
            WaitFor(() => window.InFlightInputForTest is null);
            var tabsList = (StackPanel)window.FindName("BrowserTabsList");
            var otherButton = (Button)((Grid)tabsList.Children[1]).Children[0];
            ((IInvokeProvider)new ButtonAutomationPeer(otherButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => TryPullInbound("tab_action", out var action) &&
                action!.RootElement.GetProperty("tab_id").GetGuid() == otherTab &&
                action.RootElement.GetProperty("epoch").GetUInt32() == 1 &&
                action.RootElement.GetProperty("action").GetString() == "select");
            WaitTask(SendServerTextAsync(TabsJson(2, otherTab)));
            WaitTask(SendServerBinaryAsync(EpochPacket(1, 3)));
            WaitFor(() => window.ActiveTabIdForTest == otherTab && !window.HasFrameForTest);
            WaitTask(SendServerTextAsync(StateJson(1, "original", "original", "image/png", 2, "user", "user", 5, 5, true)));
            WaitTask(SendServerBinaryAsync(EpochPacket(2, 4)));
            WaitFor(() => window.PresentedTabEpochForTest == 2 && window.ControlGenerationForTest == 5);
        }
        finally
        {
            window.Close();
            Drain();
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            try { serverTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    private sealed class LoopbackRemotePreviewSource(
        RemoteServiceFactory factory,
        BrowserPreviewView session) : IBrowserPreviewSource
    {
        public object ScopeIdentity => this;
        public long Generation => 1;
        public bool SupportsStreaming => true;

        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserPreviewView>>([session]);

        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPreviewFrameView?>(null);

        public async Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken) =>
            await factory.ConnectBrowserPreviewStreamAsync(projectId, branchId, previewId, cancellationToken);
    }

    private static void CheckRealWindowTabsAndEpochFence(string tempRoot, string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var previewId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var preview = new BrowserPreviewView
        {
            PreviewId = previewId, MembershipId = Guid.NewGuid(), AgentId = Guid.NewGuid(),
            AgentName = "合成好友", BranchId = branchId, Sequence = 1, Title = "合成站点",
            Entry = "https://example.invalid/home", SiteOrigin = "https://example.invalid",
            Width = 1280, Height = 720, Action = "open", UpdatedAt = DateTimeOffset.UtcNow,
            StreamCapable = true, StreamConnected = true, ControlCapable = true
        };
        var source = new SyntheticControlPreviewSource { Session = preview, SupportsControl = true };
        var window = BrowserPreviewWindow.OpenWithSource(source, projectId, branchId, "多 Tab 合成检查",
            owner: null, autoPoll: false, preferencesStore: new BrowserPreviewPreferencesStore(Path.Combine(tempRoot, "tabs-preferences")));
        try
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.Left = -16000;
            window.Top = -16000;
            window.Width = 1040;
            window.Height = 740;
            WaitFor(() => source.ActiveChannel is not null && window.IsStreamModeForTest);
            var conn = source.ActiveChannel!;
            var tabsBar = (Border)window.FindName("BrowserTabsBar");
            var tabsList = (StackPanel)window.FindName("BrowserTabsList");
            Assert(tabsBar.Visibility == Visibility.Collapsed, "Old/no-tabs stream must not show a fabricated tab");
            conn.Push(new BrowserPreviewStreamMessage("state", Preview: preview,
                Stream: new BrowserPreviewStreamState
                {
                    Capable = true, Connected = true, ControlCapable = true, ViewerCount = 1,
                    Requested = new BrowserPreviewStreamSettings { Revision = 1, Fps = 15, Height = 720, Quality = "auto" }
                }));
            var firstImage = CreateSyntheticPagePng(1280, 720, Colors.Teal);
            var secondImage = CreateSyntheticPagePng(1280, 720, Colors.SteelBlue);
            BrowserPreviewTabsState State(uint epoch, Guid active, bool closedSecond = false) => new(
                epoch, active, closedSecond
                    ? [new BrowserPreviewTab(first, "工作台 – 首页")]
                    : [new BrowserPreviewTab(first, "工作台 – 首页"), new BrowserPreviewTab(second, "订单明细 – 合成新页与待复核记录")],
                "https://example.invalid",
                active == first ? "https://example.invalid/home" : "https://example.invalid/details");
            void PushFrame(uint epoch, uint seq, byte[] image) => conn.Push(new BrowserPreviewStreamMessage("frame",
                FrameHeader: new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, seq, seq * 10, 1280, 720, epoch),
                FramePayload: image));
            void PushTabs(uint epoch, Guid active, bool closedSecond = false) =>
                conn.Push(new BrowserPreviewStreamMessage("tabs_state", TabsState: State(epoch, active, closedSecond)));
            Grid TabContainer(int row) => (Grid)tabsList.Children[row];
            Button TabButton(int row, int button) => (Button)TabContainer(row).Children[button];
            static Button? ButtonAt(Grid row, Point point)
            {
                for (var hit = row.InputHitTest(point) as DependencyObject; hit is not null && hit != row;
                     hit = VisualTreeHelper.GetParent(hit))
                    if (hit is Button button) return button;
                return null;
            }
            void AssertUnifiedTab(int index, bool active)
            {
                var row = TabContainer(index);
                var select = TabButton(index, 0);
                var close = TabButton(index, 1);
                var title = (TextBlock)select.Content;
                var closeOrigin = close.TranslatePoint(new Point(), row);
                var titleOrigin = title.TranslatePoint(new Point(), row);
                Assert(Math.Abs(select.ActualWidth - row.ActualWidth) < 1 &&
                    Math.Abs(select.ActualHeight - row.ActualHeight) < 1,
                    "Tab selection surface must fill the complete shared tab container");
                Assert(close.BorderThickness == new Thickness(0) && close.Background is SolidColorBrush { Color.A: 0 } &&
                    Math.Abs(close.ActualWidth - 24) < 1 && closeOrigin.X + close.ActualWidth <= row.ActualWidth &&
                    titleOrigin.X + title.ActualWidth < closeOrigin.X && title.ActualWidth <= 161 &&
                    title.TextTrimming == TextTrimming.CharacterEllipsis,
                    "Embedded close zone must stay fixed inside the tab, with no separate border and no title overlap");
                var expectedBrush = (SolidColorBrush)window.FindResource(active ? "Brush.AccentSoft" : "Brush.Surface.ReadingSolid");
                Assert(select.Background is SolidColorBrush background && background.Color == expectedBrush.Color,
                    "The selected chrome must cover the whole tab surface, not only the title");
                Assert(ReferenceEquals(ButtonAt(row, new Point(4, row.ActualHeight / 2)), select) &&
                    ReferenceEquals(ButtonAt(row, new Point(closeOrigin.X + close.ActualWidth / 2,
                        closeOrigin.Y + close.ActualHeight / 2)), close) &&
                    ReferenceEquals(ButtonAt(row, new Point(row.ActualWidth - 1.5, row.ActualHeight / 2)), select),
                    "Only the embedded close hot zone may intercept the tab's selection hit target");
            }

            PushTabs(1, first);
            PushFrame(1, 1, firstImage);
            WaitFor(() => tabsBar.IsVisible && window.ActiveTabIdForTest == first && window.PresentedTabEpochForTest == 1);
            Assert(tabsList.Children.Count == 2 && !TabButton(1, 0).IsEnabled, "Tab strip must be read-only without takeover");
            conn.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 1, 1, OwnedBySelf: true));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling && TabButton(1, 0).IsEnabled);
            window.UpdateLayout();
            AssertUnifiedTab(0, active: true);
            AssertUnifiedTab(1, active: false);
            ((IInvokeProvider)new ButtonAutomationPeer(TabButton(1, 0)).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => conn.SentTabActions.Count == 1);
            Assert(conn.SentTabActions[0] is { Action: "select", Epoch: 1, ControlRevision: 1 } firstAction
                && firstAction.TabId == second && window.ActiveTabIdForTest == first,
                "Tab selection must bind exact target+epoch and wait for authoritative state");
            conn.Push(new BrowserPreviewStreamMessage("tab_action_ack", TabActionAck: new BrowserPreviewTabActionAck(true, 1)));
            Drain();
            Assert(window.ActiveTabIdForTest == first, "Accepted acknowledgement alone must not switch the rendered tab");

            PushTabs(2, second);
            PushFrame(1, 2, firstImage); // delayed old packet
            WaitFor(() => window.ActiveTabIdForTest == second && window.PresentedTabEpochForTest == 0);
            Drain();
            Assert(!window.HasFrameForTest, "Old page frame must not display under new tab identity");
            conn.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 2, 2, OwnedBySelf: true));
            PushFrame(2, 3, secondImage);
            WaitFor(() => window.PresentedTabEpochForTest == 2 && window.ControlPhaseForTest == BrowserControlPhase.Controlling);
            window.UpdateLayout();
            Drain();
            AssertUnifiedTab(0, active: false);
            AssertUnifiedTab(1, active: true);
            Save(window, screenshots, "browser-preview-tabs-active.png");
            window.Width = 460;
            SwitchPalette("Dark");
            window.UpdateLayout();
            Drain();
            Assert(tabsBar.IsVisible && tabsList.Children.Count == 2 && window.ActiveTabIdForTest == second,
                "Narrow dark browser preview must retain real tab selection");
            AssertUnifiedTab(0, active: false);
            AssertUnifiedTab(1, active: true);
            Save(window, screenshots, "browser-preview-tabs-narrow-dark.png");
            SwitchPalette("Light");
            window.Width = 1040;
            window.UpdateLayout();
            Drain();
            var surface = (FrameworkElement)window.FindName("ViewportSurface");
            var image = (Image)window.FindName("BrowserFrame");
            var origin = image.TranslatePoint(new Point(0, 0), surface);
            var center = origin + new Vector(image.ActualWidth / 2, image.ActualHeight / 2);
            Assert(window.SimulatePointerDownForTest(center, BrowserMouseButton.Left), "Current Tab must accept input");
            WaitFor(() => conn.SentInputs.Count == 1);
            var input = conn.SentInputs[0];
            Assert(input.TabId == second && input.TabEpoch == 2 && input.ControlGeneration == 2
                && Math.Abs(input.Payload.X - 640) < 2 && Math.Abs(input.Payload.Y - 360) < 2,
                "Pointer input must carry current rendered tab and viewport coordinates");
            conn.EmitInputAck(new BrowserPreviewControlAck(previewId, 2, input.InputSequence, Accepted: true));
            WaitFor(() => window.InFlightInputForTest is null);

            // Native active tab replacement invalidates held input; late acknowledgements cannot
            // resume old queued work or be re-labelled with the replacement tab's identity.
            PushTabs(3, first);
            PushFrame(2, 4, secondImage);
            WaitFor(() => window.ActiveTabIdForTest == first && !window.HasFrameForTest);
            conn.EmitInputAck(new BrowserPreviewControlAck(previewId, 2, input.InputSequence, Accepted: true));
            conn.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 3, 3, OwnedBySelf: true));
            PushFrame(3, 5, firstImage);
            WaitFor(() => window.PresentedTabEpochForTest == 3 && window.ControlPhaseForTest == BrowserControlPhase.Controlling);
            Assert(!window.HasDispatchedHeldInputsForTest && conn.SentInputs.Count == 1,
                "Tab epoch change must discard old held/queued client inputs");

            ((IInvokeProvider)new ButtonAutomationPeer(TabButton(1, 0)).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => conn.SentTabActions.Count == 2);
            WaitFor(() => conn.HandbackCalls.Any(call => call.PreviewId == previewId && call.Generation == 3 && call.Reason == "timeout")
                && window.ControlPhaseForTest == BrowserControlPhase.Observing, 7000, () => "unconfirmed tab action handback");
            Assert(window.ActiveTabIdForTest == first && window.PresentedTabEpochForTest == 3,
                "Unconfirmed action must not change the active page or retry the command");
            conn.EmitControlState(new BrowserPreviewControlUpdate(previewId, "user", "user", 4, 4, OwnedBySelf: true));
            WaitFor(() => window.ControlPhaseForTest == BrowserControlPhase.Controlling);

            // Closing a non-active tab leaves the selected tab and image fenced by a new epoch.
            ((IInvokeProvider)new ButtonAutomationPeer(TabButton(1, 1)).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => conn.SentTabActions.Count == 3);
            Assert(conn.SentTabActions[2] is { Action: "close", Epoch: 3, ControlRevision: 4 } closeAction
                && closeAction.TabId == second, "Close must target the selected stable tab id");
            PushTabs(4, first, closedSecond: true);
            PushFrame(4, 6, firstImage);
            WaitFor(() => tabsList.Children.Count == 1 && window.PresentedTabEpochForTest == 4);
            Assert(TabContainer(0).Children.Count == 1, "Do not offer last-tab close in the tab bar");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private sealed class SyntheticControlPreviewSource : IBrowserPreviewSource
    {
        public required BrowserPreviewView Session { get; init; }
        public bool SupportsStreaming => true;
        public bool SupportsControl { get; init; }
        public bool SupportsOriginalQuality { get; init; }
        public object ScopeIdentity => this;
        public long Generation => 1;
        public SyntheticControlStreamConnection? ActiveChannel { get; private set; }

        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserPreviewView>>([Session]);

        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPreviewFrameView?>(null);

        public Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken)
        {
            ActiveChannel = new SyntheticControlStreamConnection(SupportsControl, SupportsOriginalQuality);
            return Task.FromResult<IBrowserPreviewStreamConnection?>(ActiveChannel);
        }
    }

    private sealed class SyntheticControlStreamConnection(
        bool supportsControl,
        bool supportsOriginalQuality)
        : IBrowserPreviewStreamConnection, IBrowserPreviewControlChannel
    {
        private readonly Channel<BrowserPreviewStreamMessage> channel = Channel.CreateUnbounded<BrowserPreviewStreamMessage>();

        public List<BrowserPreviewStreamSettingsRequest> SentSettings { get; } = [];
        public List<Guid> TakeoverRequests { get; } = [];
        public List<(Guid PreviewId, long Generation, string Reason)> HandbackCalls { get; } = [];
        public List<BrowserPreviewOutboundInput> SentInputs { get; } = [];
        public List<BrowserPreviewTabActionCommand> SentTabActions { get; } = [];
        public bool FailNextSendInput { get; set; }

        public bool SupportsControl => supportsControl;
        public bool SupportsOriginalQuality => supportsOriginalQuality;

        public event Action<BrowserPreviewControlUpdate>? ControlStateReceived;
        public event Action<BrowserPreviewControlAck>? InputAckReceived;
        public event Action<BrowserPreviewViewportInfo>? ViewportInfoReceived;

        public void Push(BrowserPreviewStreamMessage message) => channel.Writer.TryWrite(message);
        public void EmitControlState(BrowserPreviewControlUpdate update) => ControlStateReceived?.Invoke(update);
        public void EmitInputAck(BrowserPreviewControlAck ack) => InputAckReceived?.Invoke(ack);
        public void EmitViewportInfo(BrowserPreviewViewportInfo info) => ViewportInfoReceived?.Invoke(info);

        public IAsyncEnumerable<BrowserPreviewStreamMessage> ReadAsync(CancellationToken cancellationToken = default) =>
            channel.Reader.ReadAllAsync(cancellationToken);

        public Task SendSettingsAsync(BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default)
        {
            SentSettings.Add(settings);
            return Task.CompletedTask;
        }

        public Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RequestTakeoverAsync(Guid previewId, CancellationToken cancellationToken)
        {
            TakeoverRequests.Add(previewId);
            return Task.CompletedTask;
        }

        public Task HandbackControlAsync(Guid previewId, long controlGeneration, string reason, CancellationToken cancellationToken)
        {
            HandbackCalls.Add((previewId, controlGeneration, reason));
            return Task.CompletedTask;
        }

        public Task SendInputAsync(BrowserPreviewOutboundInput input, CancellationToken cancellationToken)
        {
            if (FailNextSendInput)
            {
                FailNextSendInput = false;
                return Task.FromException(new InvalidOperationException("synthetic send failure"));
            }
            SentInputs.Add(input);
            return Task.CompletedTask;
        }

        public Task SendTabActionAsync(BrowserPreviewTabActionCommand command, CancellationToken cancellationToken = default)
        {
            SentTabActions.Add(command);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static byte[] CreateSyntheticPagePng(int width, int height, Color accent)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = y * stride + x * 4;
                Color c;
                if (y < 52) c = accent;
                else if (x >= 40 && x < width - 40 && y >= 80 && y < 220) c = Color.FromRgb(242, 246, 244);
                else c = Color.FromRgb(255, 255, 255);
                pixels[idx] = c.B;
                pixels[idx + 1] = c.G;
                pixels[idx + 2] = c.R;
                pixels[idx + 3] = 255;
            }
        }

        using var ms = new MemoryStream();
        new PngBitmapEncoder { Frames = { BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride)) } }.Save(ms);
        return ms.ToArray();
    }

    private static void SwitchPalette(string name)
    {
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
        });
    }

    private static void WaitFor(Func<bool> condition, int timeoutMs = 4000, Func<string>? describe = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                var detail = describe is null ? string.Empty : $" ({describe()})";
                throw new TimeoutException($"Timed out waiting for synthetic interaction condition{detail}.");
            }
            Drain();
            Thread.Sleep(20);
        }
    }

    private static void WaitTask(Task task, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted)
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("Timed out waiting for async preview task.");
            Drain();
            Thread.Sleep(20);
        }
        task.GetAwaiter().GetResult();
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(FrameworkElement element, string? folder, string name)
    {
        if (folder is null) return;
        element.UpdateLayout();
        Drain();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
