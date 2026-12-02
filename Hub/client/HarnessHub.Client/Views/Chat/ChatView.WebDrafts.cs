using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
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
    private bool browserAutoPopupPolling;

    private void InitializeWebDraftObservation()
    {
        webDraftPollTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(1200) };
        webDraftPollTimer.Tick += (_, _) => _ = RefreshPreviewObservationsAsync();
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
            || ObservedGroup?.ProjectId is not { } projectId || branches is not { ViewedBranchId: { } branchId })
        {
            StopWebDraftObservation();
            return false;
        }

        var gateway = branches.BrowserPreviewGateway;
        var watchDrafts = gateway.SupportsWebDrafts;
        var watchBrowserAutoPopup = (DataContext as IChatHost)?.IsBrowserUseEnabled == true
            && branches.SupportsBrowserPreviews;

        if (!watchDrafts && !watchBrowserAutoPopup)
        {
            StopWebDraftObservation();
            return false;
        }

        if (!ReferenceEquals(webDraftGateway, gateway) || webDraftSource is null)
        {
            webDraftGateway = gateway;
            webDraftSource = new GatewayBrowserPreviewSource(
                gateway,
                openWebsiteSettings: siteOrigin => (DataContext as IChatHost)?.OpenWebsiteSettings(siteOrigin),
                canOpenWebsiteSettings: () => (DataContext as IChatHost)?.CanOpenWebsiteSettings == true);
        }

        if (watchDrafts)
        {
            if (WebDrafts.SetScope(webDraftSource, projectId, branchId)) _ = WebDrafts.RefreshAsync();
        }
        else
        {
            WebDrafts.ClearScope();
        }

        if (watchBrowserAutoPopup)
        {
            _ = PollBrowserAutoPopupAsync(webDraftSource, projectId, branchId, ObservedGroup.HeaderTitle);
        }

        if (!webDraftPollTimer.IsEnabled) webDraftPollTimer.Start();
        return true;
    }

    private async Task RefreshPreviewObservationsAsync()
    {
        if (!RefreshWebDraftScope()) return;
        if (ObservedGroup is not { ProjectId: { } projectId, Branches: { ViewedBranchId: { } branchId } branches } group
            || webDraftSource is not { } source)
            return;

        var gateway = branches.BrowserPreviewGateway;
        if (gateway.SupportsWebDrafts)
            _ = WebDrafts.RefreshAsync();

        if ((DataContext as IChatHost)?.IsBrowserUseEnabled == true && branches.SupportsBrowserPreviews)
            await PollBrowserAutoPopupAsync(source, projectId, branchId, group.HeaderTitle);
    }

    private async Task PollBrowserAutoPopupAsync(GatewayBrowserPreviewSource source, Guid projectId, Guid branchId, string conversation)
    {
        if (browserAutoPopupPolling) return;
        browserAutoPopupPolling = true;
        try
        {
            var rows = await source.ListAsync(projectId, branchId, CancellationToken.None);
            if (!IsLoaded || !IsVisible || webDraftOwner?.WindowState == WindowState.Minimized) return;
            if ((DataContext as IChatHost)?.IsBrowserUseEnabled != true) return;
            if (ObservedGroup is not { ProjectId: { } currentProject, Branches: { ViewedBranchId: { } currentBranch, SupportsBrowserPreviews: true } }
                || currentProject != projectId || currentBranch != branchId)
                return;
            BrowserPreviewAutoPopupCoordinator.Observe(source, projectId, branchId, conversation, rows, webDraftOwner ?? Window.GetWindow(this));
        }
        catch
        {
            // Transient poll errors never pop error dialogs or interrupt chat reading.
        }
        finally
        {
            browserAutoPopupPolling = false;
        }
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
