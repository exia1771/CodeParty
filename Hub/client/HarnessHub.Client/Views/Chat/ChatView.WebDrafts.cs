using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Preview;
using HarnessHub.Client.Views.Preview;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatView
{
    public LiveWebDraftsViewModel WebDrafts { get; } = new();

    private DispatcherTimer? webDraftPollTimer;
    private ServiceGateway? webDraftGateway;
    private GatewayBrowserPreviewSource? webDraftSource;
    private ConversationBranchesViewModel? webDraftBranches;
    private Window? webDraftOwner;

    private void InitializeWebDraftObservation()
    {
        webDraftPollTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(1500) };
        webDraftPollTimer.Tick += (_, _) =>
        {
            // Re-read the current capability/gateway generation before every tick, not merely on load.
            if (RefreshWebDraftScope()) _ = WebDrafts.RefreshAsync();
        };
        ReadingArea.SizeChanged += (_, _) => LimitWebDraftHeight();
        Loaded += (_, _) =>
        {
            var owner = Window.GetWindow(this);
            if (!ReferenceEquals(webDraftOwner, owner))
            {
                if (webDraftOwner is not null) webDraftOwner.StateChanged -= OnWebDraftOwnerStateChanged;
                webDraftOwner = owner;
                if (webDraftOwner is not null) webDraftOwner.StateChanged += OnWebDraftOwnerStateChanged;
            }
            LimitWebDraftHeight();
            RefreshWebDraftScope();
        };
        Unloaded += (_, _) =>
        {
            if (webDraftOwner is not null) webDraftOwner.StateChanged -= OnWebDraftOwnerStateChanged;
            webDraftOwner = null;
            ObserveWebDraftBranches(null);
            StopWebDraftObservation();
        };
        IsVisibleChanged += (_, _) => RefreshWebDraftScope();
    }

    private void OnWebDraftOwnerStateChanged(object? sender, EventArgs e) => RefreshWebDraftScope();

    private void ObserveWebDraftBranches(ConversationBranchesViewModel? branches)
    {
        if (ReferenceEquals(webDraftBranches, branches)) return;
        if (webDraftBranches is not null)
            PropertyChangedEventManager.RemoveHandler(webDraftBranches, OnWebDraftBranchPropertyChanged, string.Empty);
        webDraftBranches = branches;
        if (branches is not null)
            PropertyChangedEventManager.AddHandler(branches, OnWebDraftBranchPropertyChanged, string.Empty);
    }

    private void OnWebDraftBranchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(ConversationBranchesViewModel.ViewedBranchId)
            or nameof(ConversationBranchesViewModel.IsSupported) or nameof(ConversationBranchesViewModel.SupportsBrowserPreviews))
            RefreshWebDraftScope();
    }

    private bool RefreshWebDraftScope()
    {
        if (webDraftPollTimer is null) return false;
        var branches = IsLoaded ? ObservedGroup?.Branches : null;
        ObserveWebDraftBranches(branches);
        if (!IsLoaded || !IsVisible || webDraftOwner?.WindowState == WindowState.Minimized
            || ObservedGroup?.ProjectId is not { } projectId || branches is not { ViewedBranchId: { } branchId }
            || !branches.BrowserPreviewGateway.SupportsWebDrafts)
        {
            StopWebDraftObservation();
            return false;
        }

        var gateway = branches.BrowserPreviewGateway;
        if (!ReferenceEquals(webDraftGateway, gateway) || webDraftSource is null)
        {
            webDraftGateway = gateway;
            webDraftSource = new GatewayBrowserPreviewSource(gateway);
        }
        if (WebDrafts.SetScope(webDraftSource, projectId, branchId)) _ = WebDrafts.RefreshAsync();
        if (!webDraftPollTimer.IsEnabled) webDraftPollTimer.Start();
        return true;
    }

    private void StopWebDraftObservation()
    {
        webDraftPollTimer?.Stop();
        WebDrafts.ClearScope();
        webDraftGateway = null;
        webDraftSource = null;
    }

    private void LimitWebDraftHeight()
    {
        // Keep at least the majority of the reading viewport for conversation messages, even on small windows.
        // The card area collapses entirely with no drafts, and can also be folded by the reader.
        WebDraftCardsPanel.MaxHeight = Math.Clamp(ReadingArea.ActualHeight * 0.45, 0, 280);
    }
}
