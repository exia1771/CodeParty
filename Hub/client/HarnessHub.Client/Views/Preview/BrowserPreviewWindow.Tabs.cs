using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Preview;

public partial class BrowserPreviewWindow
{
    // The reader publishes the received epoch before dispatching UI work, so an old
    // queued decode or input cannot overtake a tab-state change on the Dispatcher.
    private uint receivedTabEpoch;
    private uint presentedTabEpoch;
    private BrowserPreviewTabsState? tabsState;
    private BrowserPreviewTabActionCommand? pendingTabAction;
    private readonly List<(Button Select, Button? Close)> tabButtons = [];

    internal uint PresentedTabEpochForTest => presentedTabEpoch;
    internal Guid? ActiveTabIdForTest => tabsState?.ActiveTabId;

    private bool CanUsePresentedTab =>
        tabsState is { } tabs
            ? pendingTabAction is null && presentedTabEpoch == tabs.Epoch &&
              Volatile.Read(ref receivedTabEpoch) == tabs.Epoch
            : Volatile.Read(ref receivedTabEpoch) == 0;

    private bool MatchesPendingTab(PendingBrowserInput input) =>
        tabsState is { } tabs
            ? pendingTabAction is null && input.TabId == tabs.ActiveTabId && input.TabEpoch == tabs.Epoch &&
              Volatile.Read(ref receivedTabEpoch) == tabs.Epoch
            : input.TabId is null && input.TabEpoch is null && Volatile.Read(ref receivedTabEpoch) == 0;

    private bool ReceiveTabEpoch(long connectionEpoch, BrowserPreviewTabsState tabs)
    {
        if (tabs.Epoch == 0 || tabs.Tabs.Count is < 1 or > 8 || tabs.ActiveTabId == Guid.Empty
            || tabs.Tabs.All(tab => tab.TabId != tabs.ActiveTabId)) return false;
        lock (decodeGate)
        {
            if (connectionEpoch != Volatile.Read(ref transportEpoch) || tabs.Epoch < receivedTabEpoch) return false;
            if (tabs.Epoch != receivedTabEpoch)
            {
                Volatile.Write(ref receivedTabEpoch, tabs.Epoch);
                pendingRawFrame = null;
                pendingDecodedFrame = null;
            }
        }
        return true;
    }

    private void ResetTabsState()
    {
        tabsState = null;
        pendingTabAction = null;
        presentedTabEpoch = 0;
        controlSession.BindTab(null, null);
        tabButtons.Clear();
        BrowserTabsList.Children.Clear();
        BrowserTabsBar.Visibility = Visibility.Collapsed;
    }

    private void ApplyTabsState(BrowserPreviewTabsState tabs)
    {
        var changed = tabsState is null || tabsState.Epoch != tabs.Epoch || tabsState.ActiveTabId != tabs.ActiveTabId;
        if (changed)
        {
            var hadTakeover = controlSession.Phase is BrowserControlPhase.Controlling or BrowserControlPhase.RequestingTakeover;
            CancelInFlightAckTimeout();
            // Native releases are performed on the OLD page by the Receiver. Do not
            // emit a delayed focus/release event to the newly selected page.
            controlSession.BindTab(tabs.ActiveTabId, tabs.Epoch);
            if (hadTakeover) controlSession.SetPhaseWithoutControl(BrowserControlPhase.RequestingTakeover);
            ReleaseControlInputs(emitRemoteReleases: false);
            pendingHandbackAfterRelease = false;
            pendingHandbackReason = null;
            pendingTabAction = null;
            presentedTabEpoch = 0;
            BrowserFrame.Source = BrowserFrameActual.Source = null;
            displayedWidth = displayedHeight = 0;
            logicalViewportWidth = logicalViewportHeight = 0;
            displayedFrameSeq = 0;
            lastFrameEncoding = null;
            presentedTimestamps.Clear();
            SequenceText.Text = string.Empty;
            ApplyZoomSurfaceVisibility();
            ShowEmpty(Loc.T("Preview.Tabs.WaitingFrame"), string.Empty);
        }
        tabsState = tabs;
        EntryText.Text = tabs.Entry;
        EntryText.ToolTip = tabs.SiteOrigin;
        UpdateEntryTextVisibility();
        RenderTabs(tabs);
        UpdateControlUi();
        UpdateStatusBar();
    }

    private void RenderTabs(BrowserPreviewTabsState tabs)
    {
        tabButtons.Clear();
        BrowserTabsList.Children.Clear();
        BrowserTabsBar.Visibility = Visibility.Visible;
        foreach (var tab in tabs.Tabs)
        {
            var active = tab.TabId == tabs.ActiveTabId;
            var title = string.IsNullOrWhiteSpace(tab.Title) ? Loc.T("Preview.Tabs.Untitled") : tab.Title;
            var canClose = tabs.Tabs.Count > 1;
            var row = new Grid { Margin = new Thickness(0, 0, 5, 0) };
            var text = new TextBlock
            {
                Text = title, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal
            };
            var select = new Button
            {
                Style = (Style)FindResource("ToolbarButton"),
                // One button supplies the entire tab surface and selected chrome.
                // The sibling close hot zone overlays only its reserved trailing space.
                Content = text, ToolTip = title, Padding = new Thickness(9, 0, canClose ? 32 : 9, 0)
            };
            AutomationProperties.SetName(select, active ? Loc.F("Preview.Tabs.Current", title) : Loc.F("Preview.Tabs.Select", title));
            if (active)
            {
                select.SetResourceReference(Control.BackgroundProperty, "Brush.AccentSoft");
                select.SetResourceReference(Control.BorderBrushProperty, "Brush.Accent");
                select.SetResourceReference(Control.ForegroundProperty, "Brush.AccentStrong");
            }
            select.Click += async (_, _) => await SendTabActionAsync("select", tab.TabId);
            row.Children.Add(select);
            Button? close = null;
            if (canClose)
            {
                close = new Button
                {
                    Style = (Style)FindResource("BrowserTabCloseButton"), Content = "×",
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 3, 0),
                    ToolTip = Loc.F("Preview.Tabs.Close", title)
                };
                if (active) close.SetResourceReference(Control.ForegroundProperty, "Brush.AccentStrong");
                AutomationProperties.SetName(close, Loc.F("Preview.Tabs.Close", title));
                close.Click += async (_, _) => await SendTabActionAsync("close", tab.TabId);
                row.Children.Add(close);
            }
            tabButtons.Add((select, close));
            BrowserTabsList.Children.Add(row);
        }
    }

    private bool CanMutateTabs => !closed && !isInvalidated && !isPaused && isStreamMode
        && activeStreamConnection is not null && controlSession.Phase == BrowserControlPhase.Controlling
        && tabsState is { } tabs && tabs.Epoch == Volatile.Read(ref receivedTabEpoch)
        && pendingTabAction is null && !controlSession.HasPendingFlush;

    private void UpdateTabAvailability()
    {
        var canMutate = CanMutateTabs;
        foreach (var (select, close) in tabButtons)
        {
            select.IsEnabled = canMutate;
            if (close is not null) close.IsEnabled = canMutate;
        }
        BrowserTabsBar.ToolTip = canMutate ? null : Loc.T("Preview.Tabs.Takeover");
    }

    private async Task SendTabActionAsync(string action, Guid tabId)
    {
        if (!CanMutateTabs || tabsState is not { } tabs || activeStreamConnection is not { } connection
            || tabs.Tabs.All(tab => tab.TabId != tabId) || (action == "select" && tabId == tabs.ActiveTabId)
            || (action == "close" && tabs.Tabs.Count <= 1)) return;
        var command = new BrowserPreviewTabActionCommand(action, tabId, tabs.Epoch,
            checked((int)controlSession.ControlGeneration));
        pendingTabAction = command;
        UpdateTabAvailability();
        try
        {
            await connection.SendTabActionAsync(command, lifetime.Token);
            await Task.Delay(TimeSpan.FromSeconds(5), lifetime.Token);
            if (ReferenceEquals(pendingTabAction, command))
                await AbortUncertainTabActionAsync(Loc.T("Preview.Tabs.Timeout"));
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception) when (!closed)
        {
            if (ReferenceEquals(pendingTabAction, command)) await AbortUncertainTabActionAsync(Loc.T("Preview.Tabs.Rejected"));
        }
    }

    private async Task AbortUncertainTabActionAsync(string notice)
    {
        // A lost acknowledgement is not a successful switch. Hand back the control
        // lease rather than retrying an uncertain operation or leaving a pending Hub action.
        var channel = ActiveControlChannel;
        var preview = currentPreview;
        var generation = controlSession.ControlGeneration;
        pendingTabAction = null;
        controlSession.SetPhaseWithoutControl(BrowserControlPhase.Observing, "timeout");
        ReleaseControlInputs(emitRemoteReleases: false);
        SetControlFeedbackNotice(notice, isAccent: false);
        UpdateControlUi();
        if (channel is not null && preview is { } id && generation > 0)
            await SendHandbackSafeAsync("timeout", id, generation, channel);
    }

    private void ApplyTabActionAck(long connectionEpoch, BrowserPreviewTabActionAck ack)
    {
        if (closed || isInvalidated || connectionEpoch != Volatile.Read(ref transportEpoch)
            || pendingTabAction?.Epoch != ack.Epoch) return;
        // Success alone never changes the current tab: wait for authoritative state.
        if (!ack.Accepted)
            RejectTabAction(ack.Reason == "stale_epoch" ? Loc.T("Preview.Tabs.Stale") : Loc.T("Preview.Tabs.Rejected"));
    }

    private void RejectTabAction(string notice)
    {
        pendingTabAction = null;
        SetControlFeedbackNotice(notice, isAccent: false);
        UpdateTabAvailability();
    }
}
