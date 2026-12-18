using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class ModelPickerWindowChecks
{
    public static void Run(string? screenshots)
    {
        CheckSessionListActiveHighlight(screenshots);
        CheckWindowHostAndChatIntegration();
        CheckWindowSizePersistenceAndScreenClamp();
        CheckOnDemandCatalogRefresh();
        CheckCloseAndEscDiscardDraftsInDirectAndGroupWindows(screenshots);
        CheckActualModelsNoDuplicateFailureAndUnstartedMismatch();
        CheckViewLayoutScrollingSplitterAndEffortRail(screenshots);
        CheckLongModelNamesAndMarquee(screenshots);
        CheckCompactLeftRailSelection(screenshots);
        CheckEffortTierSemantics(screenshots);
        Console.WriteLine("PASS: session list active green fill, model picker unified green highlight, multi-friend draft batching and per-route receipts, close/Esc draft discard, actual receiver models, no duplicate left failure detail, unstarted/mismatch states, window host, size/splitter persistence, effort rail, scrolling, and C04 long model wrapping/marquee");
    }

    public static void CheckOnDemandCatalogRefresh()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var project = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var first = MakeMember("Fresh");
        var second = MakeMember("Cached");
        var firstId = first.MembershipId!.Value;
        var secondId = second.MembershipId!.Value;
        var catalog = new ReceiverModelCatalog
        {
            Version = "cached",
            Models = [new ReceiverModelOption { Provider = "openai", ModelId = "codex", ReasoningEfforts = ["medium"] }]
        };
        var states = new ConcurrentDictionary<Guid, RouteModelSettingsView>();
        states[firstId] = MakeRouteState(project, firstId, branch, first.AgentId!.Value, Guid.NewGuid(), catalog,
            "openai", "codex", "medium", null, "applied", null) with { Catalog = null, Supported = false, Online = false };
        states[secondId] = MakeRouteState(project, secondId, branch, second.AgentId!.Value, Guid.NewGuid(), catalog,
            "openai", "codex", "medium", null, "applied", null);
        var requests = new ConcurrentDictionary<Guid, TaskCompletionSource<RouteModelSettingsView>>();
        requests[firstId] = NewRequest();
        requests[secondId] = NewRequest();
        var started = new ConcurrentQueue<Guid>();
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                var membership = (Guid)args![1]!;
                if (method.Name == nameof(IAdminService.GetRouteModelSettingsAsync))
                    return Task.FromResult(states[membership]);
                if (method.Name != nameof(IAdminService.RefreshRouteModelCatalogAsync))
                    throw new NotSupportedException(method.Name);
                var request = requests[membership];
                started.Enqueue(membership);
                return request.Task;
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverModelSettingsIntentRead = true
            });
        using var firstPicker = new RouteModelPickerViewModel(gateway, project);
        using var secondPicker = new RouteModelPickerViewModel(gateway, project);
        firstPicker.SetBranch(branch);
        firstPicker.SetRoute(firstId);
        secondPicker.SetBranch(branch);
        secondPicker.SetRoute(secondId);
        PumpTask(firstPicker.RefreshAsync());
        PumpTask(secondPicker.RefreshAsync());
        Assert(started.IsEmpty, "native catalog lookup started before opening the model picker");

        var group = new GroupViewModel("Catalog", "", [Colors.CadetBlue, Colors.SteelBlue], [first, second], new NullChannel())
        {
            ProjectId = project,
            MemberModelPickerProvider = member => member.MembershipId == firstId ? firstPicker : secondPicker
        };
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 900, Height = 640, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            Drain();
            var popup = chat.OpenModelPickerPopup(second) ?? throw new InvalidOperationException("catalog picker did not open");
            WaitForCondition(() => started.Count == 1, "selected cached catalog lookup");
            Assert(started.SequenceEqual([secondId]) && popup.HasCatalogModels && popup.IsRefreshingCatalog,
                "opening a specific friend must show its cached list while refreshing only that friend");
            chat.OpenModelPickerPopup(first);
            WaitForCondition(() => started.Count == 2, "catalog lookup for a live receiver without a published catalog");
            Assert(started.SequenceEqual([secondId, firstId]) && !popup.HasCatalogModels && popup.IsRefreshingCatalog,
                "a fresh receiver without a previously published catalog did not begin its lookup");
            chat.OpenModelPickerPopup(second);
            Assert(popup.HasCatalogModels && popup.IsRefreshingCatalog,
                "returning to an in-flight lookup did not restore its refresh state");
            chat.OpenModelPickerPopup(first);
            requests[secondId].SetException(new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "Synthetic offline",
                new Dictionary<string, object?> { ["catalog_refresh"] = "offline" }));
            WaitForCondition(() => !secondPicker.IsCatalogReadPending, "unselected catalog failure");
            Assert(started.Count == 2 && popup.IsRefreshingCatalog && popup.CatalogRefreshError is null,
                "a late failure affected another friend or a repeated selection restarted an in-flight lookup");
            states[firstId] = states[firstId] with { Catalog = catalog with { Version = "fresh" }, Online = true, Supported = true };
            requests[firstId].SetResult(states[firstId]);
            WaitForCondition(() => popup.HasCatalogModels && !popup.IsRefreshingCatalog, "fresh catalog arrival");

            requests[secondId] = NewRequest();
            chat.CloseModelPickerPopup(restoreFocus: false);
            var closed = chat.OpenModelPickerPopup(second) ?? throw new InvalidOperationException("second picker did not reopen");
            WaitForCondition(() => started.Count == 3, "catalog refresh after reopening");
            chat.CloseModelPickerPopup(restoreFocus: false);
            popup = chat.OpenModelPickerPopup(second) ?? throw new InvalidOperationException("catalog picker did not reopen during refresh");
            states[secondId] = states[secondId] with { Catalog = catalog with { Version = "refreshed" } };
            requests[secondId].SetResult(states[secondId]);
            WaitForCondition(() => secondPicker.Settings?.Catalog?.Version == "refreshed" && !popup.IsRefreshingCatalog,
                "reopened catalog arrival");
            Assert(started.Count == 3 && closed.Members.Count == 0 && popup.HasCatalogModels,
                "reopening ran a duplicate lookup or applied a late response to the closed picker");
        }
        finally
        {
            foreach (var (membership, request) in requests)
                request.TrySetResult(states[membership]);
            window.Close();
        }

        static MemberViewModel MakeMember(string name) => new(name, "developer", Colors.CadetBlue, Colors.SteelBlue,
            Presence.Idle, "", []) { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        static TaskCompletionSource<RouteModelSettingsView> NewRequest() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static void CheckSessionListActiveHighlight(string? screenshots)
    {
        var viewed = new BranchRowFixture("UI 增强 v6", isViewed: true, sessionTone: "run", tokens: "≈263M", time: "23:45");
        var second = new BranchRowFixture("UI 增强 v7", isViewed: false, sessionTone: "idle", tokens: "", time: "23:41");
        var third = new BranchRowFixture("UI 增强 v5", isViewed: false, sessionTone: "idle", tokens: "", time: "02:16");
        var hostModel = new RailDetailsFixture("HarnessHub", [viewed, second, third]);
        var details = new GroupRailDetails { DataContext = hostModel };
        var window = new Window
        {
            Content = details,
            Width = 300,
            Height = 420,
            ShowInTaskbar = false,
            ShowActivated = false,
            Title = "Synthetic session list active highlight"
        };
        window.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            var activeSurface = (Brush)Application.Current.FindResource("Brush.Surface.Card");
            var buttons = Descendants<Button>(details).Where(b => b.Name == "BranchMain").ToArray();
            Assert(buttons.Length == 3, $"Expected 3 branch rows, found {buttons.Length}");

            var fill0 = (Border)buttons[0].Template.FindName("Fill", buttons[0]);
            var fill1 = (Border)buttons[1].Template.FindName("Fill", buttons[1]);
            var fill2 = (Border)buttons[2].Template.FindName("Fill", buttons[2]);

            Assert(Equals(fill0.Background, activeSurface) && Math.Abs(fill0.Opacity - 1) < 0.01,
                "Active session row did not receive Brush.Surface.Card highlight");
            Assert(fill1.Opacity == 0 && fill2.Opacity == 0,
                "Inactive session rows must not show active background fill");
            Save(window, screenshots, "session-list-active-light.png");

            // Switch active session to second row -> main-session card highlight follows cleanly.
            viewed.IsViewed = false;
            second.IsViewed = true;
            Drain();
            window.UpdateLayout();
            Drain();

            Assert(fill0.Opacity == 0 && !Equals(fill0.Background, activeSurface),
                "Previous session row retained active card highlight after switching");
            Assert(Equals(fill1.Background, activeSurface) && Math.Abs(fill1.Opacity - 1) < 0.01,
                "Newly selected session row did not receive Brush.Surface.Card highlight");
            Assert(fill2.Opacity == 0, "Third session row should remain unhighlighted");
            Save(window, screenshots, "session-list-switched-light.png");

            // Verify Dark palette parity.
            var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") };
            Application.Current.Resources.MergedDictionaries.Add(dark);
            Drain();
            var darkActiveSurface = (Brush)Application.Current.FindResource("Brush.Surface.Card");
            Assert(Equals(fill1.Background, darkActiveSurface) && Math.Abs(fill1.Opacity - 1) < 0.01,
                "Active session row did not resolve Dark Brush.Surface.Card");
            Save(window, screenshots, "session-list-active-dark.png");
            Application.Current.Resources.MergedDictionaries.Remove(dark);
            Drain();
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckCloseAndEscDiscardDraftsInDirectAndGroupWindows(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        const string astra = "gpt-6.2-astra";
        const string sol = "gpt-6.2-sol";
        var project = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var membership1 = Guid.NewGuid();
        var membership2 = Guid.NewGuid();
        var membership3 = Guid.NewGuid();
        var agent1 = Guid.NewGuid();
        var agent2 = Guid.NewGuid();
        var agent3 = Guid.NewGuid();
        var connector1 = Guid.NewGuid();
        var connector2 = Guid.NewGuid();
        var connector3 = Guid.NewGuid();

        var catalog = new ReceiverModelCatalog
        {
            Version = "cat-discard",
            SpeedBilling = "chatgpt",
            Models =
            [
                new ReceiverModelOption
                {
                    Provider = "openai", ModelId = astra, ReasoningEfforts = ["low", "medium", "high"],
                    ServiceTiers = [ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast], DefaultServiceTier = ModelServiceTiers.Standard
                },
                new ReceiverModelOption
                {
                    Provider = "openai", ModelId = sol, ReasoningEfforts = ["low", "medium", "high"],
                    ServiceTiers = [ModelServiceTiers.Fast], DefaultServiceTier = ModelServiceTiers.Standard
                }
            ]
        };

        var states = new ConcurrentDictionary<Guid, RouteModelSettingsView>
        {
            [membership1] = MakeRouteState(project, membership1, branch, agent1, connector1, catalog, "openai", astra, "medium", null, "applied", ModelServiceTiers.Standard),
            [membership2] = MakeRouteState(project, membership2, branch, agent2, connector2, catalog, "openai", sol, "low", null, "applied", ModelServiceTiers.Standard),
            [membership3] = MakeRouteState(project, membership3, branch, agent3, connector3, catalog, "openai", sol, "medium", null, "applied", ModelServiceTiers.Standard)
        };
        var writes = new ConcurrentQueue<RequestRouteModelOverrideCommand>();
        var writeKeys = new ConcurrentQueue<(Guid Membership, string? Key)>();
        Guid? failMembership = null;
        TaskCompletionSource? finishApply = null;
        TaskCompletionSource<RouteModelSettingsView>? finishRefresh = null;
        Guid? refreshedMembership = null;
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetRouteModelSettingsAsync))
                {
                    var mId = (Guid)args![1]!;
                    return Task.FromResult(states[mId]);
                }
                if (method.Name == nameof(IAdminService.RefreshRouteModelCatalogAsync))
                {
                    refreshedMembership = (Guid)args![1]!;
                    return finishRefresh!.Task;
                }
                if (method.Name != nameof(IAdminService.RequestRouteModelOverrideAsync)) throw new NotSupportedException(method.Name);
                var command = (RequestRouteModelOverrideCommand)args![1]!;
                writes.Enqueue(command);
                writeKeys.Enqueue((command.MembershipId, ((CommandOptions)args[2]!).IdempotencyKey));
                if (failMembership == command.MembershipId)
                    return Task.FromException<CommandResult<RouteModelSettingsView>>(
                        new HarnessHubBusinessException(BusinessErrorCodes.StorageBusy, "Synthetic temporary storage busy"));
                var prev = states[command.MembershipId];
                var nextRev = prev.RouteRevision + 1;
                var prevApplied = prev.AppliedReceipt ?? (prev.Receipt?.State == "applied" ? prev.Receipt : null);
                var matchesApplied = prev.SessionActive != false && prevApplied is not null
                    && prevApplied.Provider == command.Provider && prevApplied.ModelId == command.ModelId
                    && prevApplied.ReasoningEffort == command.ReasoningEffort && prevApplied.ServiceTier == command.ServiceTier;
                var nextReceipt = prev.SessionActive == false ? null : new RouteModelReceipt
                {
                    ProjectId = project, MembershipId = command.MembershipId, RouteRevision = nextRev,
                    State = matchesApplied ? "applied" : "deferred", Provider = command.Provider, ModelId = command.ModelId,
                    ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                };
                var updated = prev with
                {
                    RouteRevision = nextRev,
                    Override = new RouteModelOverrideView
                    {
                        ProjectId = project, MembershipId = command.MembershipId, BranchId = branch, Revision = nextRev,
                        Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort,
                        ServiceTier = command.ServiceTier
                    },
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = RouteModelSources.Override, Provider = command.Provider, ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                    },
                    Receipt = nextReceipt,
                    AppliedReceipt = matchesApplied ? nextReceipt : prevApplied
                };
                states[command.MembershipId] = updated;
                var response = new CommandResult<RouteModelSettingsView>
                {
                    Data = updated, RequestId = "discard-check", CommandId = Guid.NewGuid()
                };
                return finishApply is { } gate
                    ? gate.Task.ContinueWith(_ => response, TaskScheduler.Default)
                    : Task.FromResult(response);
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        // --- A. Direct chat real ModelPickerWindow: Close (×) & Esc discard model + effort + speed drafts, while applied persists ---
        using var directPicker = new RouteModelPickerViewModel(gateway, project);
        directPicker.SetBranch(branch);
        directPicker.SetRoute(membership1);
        PumpTask(directPicker.RefreshAsync());
        var friend1 = new MemberViewModel("Codex", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agent1, MembershipId = membership1
        };
        friend1.UpdateConnection(1, DateTimeOffset.UtcNow, true);
        var directGroup = new GroupViewModel("Codex", "私聊", [Colors.CadetBlue, Colors.SteelBlue], [friend1], new NullChannel())
        {
            ProjectId = project, IsDirect = true, DirectAgentId = agent1
        };
        directGroup.SetModelPicker(directPicker);
        var directChat = new ChatView { DataContext = new ChatFixture(directGroup) };
        var directHost = new Window { Content = directChat, Width = 900, Height = 640, ShowInTaskbar = false, ShowActivated = false };
        directHost.Show();
        try
        {
            Drain();
            // 1. Open -> stage model + effort + speed -> click outside -> 0 writes, reopen restores saved astra/medium/null.
            var popup = directChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("direct model window failed to open");
            Drain();
            var view = directChat.ModelPickerView!;
            var saved = states[membership1];
            states[membership1] = saved with { Catalog = null };
            PumpTask(directPicker.RefreshAsync());
            Assert(!popup.HasCatalogModels, "Expected an empty model catalog before manual refresh");
            Assert(view.FindName("StateStatusText") is null && view.FindName("StateStatusViewport") is null
                && view.FindName("DisabledReasonText") is null,
                "Search-adjacent status bar was not removed from the model popup");
            var refreshButton = (Button)view.FindName("RefreshCatalogButton");
            Assert(refreshButton is not null
                && ModelPickerPopupHost.IsWithin((DependencyObject)view.FindName("SearchBoxFrame"), refreshButton),
                "Catalog refresh was not folded into the search box");
            var refreshIcon = (HubIcon)refreshButton!.Content;
            finishRefresh = new TaskCompletionSource<RouteModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert(refreshButton.Command.CanExecute(null) && refreshIcon.Kind == "Refresh", "Refresh must be an icon and work with an empty catalog");
            refreshButton.Command.Execute(null);
            WaitForCondition(() => refreshedMembership == membership1 && WorkMotion.GetSpin(refreshIcon), "receiver refresh animation");
            Assert(!popup.HasCatalogModels && !refreshButton.Command.CanExecute(null), "refresh completed before the receiver responded");
            states[membership1] = saved;
            finishRefresh.SetResult(saved);
            WaitForCondition(() => popup.HasCatalogModels && !WorkMotion.GetSpin(refreshIcon), "receiver catalog arrived");
            finishRefresh = new TaskCompletionSource<RouteModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
            refreshButton.Command.Execute(null);
            WaitForCondition(() => WorkMotion.GetSpin(refreshIcon), "retry animation");
            finishRefresh.SetException(new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "Synthetic offline",
                new Dictionary<string, object?> { ["catalog_refresh"] = "offline" }));
            WaitForCondition(() => !WorkMotion.GetSpin(refreshIcon) && popup.ActiveDisabledReason?.Contains("离线") == true,
                "offline refresh feedback");
            Drain();
            var refreshErrorText = (TextBlock)view.FindName("CatalogRefreshErrorText");
            Assert(refreshErrorText is not null && refreshErrorText.IsVisible
                && popup.CatalogRefreshError?.Contains("离线") == true
                && refreshErrorText.Text == popup.CatalogRefreshError
                && refreshButton!.ToolTip as string == popup.RefreshCatalogToolTip,
                "Catalog refresh failure was not reported beside the refresh/search operation");
            Assert(popup.HasCatalogModels, "refresh failure discarded the last reported catalog");
            states[membership1] = saved with { Catalog = catalog with { Version = "cat-auto-reported" } };
            PumpTask(directPicker.RefreshAsync());
            Drain();
            Assert(popup.HasCatalogModels && popup.ActiveDisabledReason is null
                && popup.CatalogRefreshError is null && !refreshErrorText!.IsVisible
                && refreshButton!.ToolTip as string == popup.RefreshCatalogToolTip
                && !popup.RefreshCatalogToolTip.Contains("离线", StringComparison.Ordinal),
                "an automatically reported catalog did not clear the old refresh error");
            Assert(popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == astra) is { IsHighlighted: true, IsApplied: true, IsSelected: false },
                "Opening picker did not highlight current applied model");

            directPicker.SetDraftModel("openai", sol, "high");
            directPicker.SetDraftServiceTier(ModelServiceTiers.Fast);
            Drain();
            Assert(writes.Count == 0 && popup.HasDraft && popup.CanApply
                && directPicker.DraftModelId == sol && directPicker.DraftEffort == "high" && directPicker.DraftServiceTier == ModelServiceTiers.Fast,
                "Draft model/effort/speed did not stage cleanly");
            Assert(popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol) is { IsHighlighted: true, IsSelected: true, IsApplied: false }
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == astra) is { IsHighlighted: false, IsApplied: true, IsSelected: false },
                "Pre-selecting next model did not move highlight cleanly while keeping applied badge");

            Assert(view.FindName("CloseButton") is null, "model picker still shows the top-right close button");
            ClickOutsidePopup(directHost);
            Drain();
            Assert(!directChat.IsModelPickerOpen && writes.Count == 0 && !directPicker.HasDraft,
                "Clicking outside did not close popup or discard unapplied draft without submitting");

            popup = directChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("direct model window failed to reopen");
            Drain();
            Assert(!popup.HasDraft && !popup.CanApply && directPicker.DraftModelId == astra
                && directPicker.DraftEffort == "medium" && directPicker.DraftServiceTier is null,
                "Reopening after Close did not restore saved model/effort/speed");

            // 2. Stage model + effort + speed -> press Esc -> 0 writes, reopen restores saved settings.
            directPicker.SetDraftModel("openai", sol, "low");
            directPicker.SetDraftServiceTier(ModelServiceTiers.Fast);
            Drain();
            PressEscape(directChat.ModelPickerView!, host: directHost);
            Drain();
            Assert(!directChat.IsModelPickerOpen && writes.Count == 0 && !directPicker.HasDraft,
                "Pressing Esc did not discard unapplied draft without submitting");

            popup = directChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("direct model window failed to reopen after Esc");
            Drain();
            Assert(!popup.HasDraft && directPicker.DraftModelId == astra && directPicker.DraftEffort == "medium" && directPicker.DraftServiceTier is null,
                "Reopening after Esc did not restore saved settings");

            // 3. Apply a change -> verify 1 write + deferred receipt -> stage another unapplied draft -> Close -> applied setting & deferred receipt stay!
            directPicker.SetDraftModel("openai", sol, "high");
            directPicker.SetDraftServiceTier(ModelServiceTiers.Fast);
            Drain();
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var apply = (Button)directChat.ModelPickerView!.FindName("ApplyButton");
            ((IInvokeProvider)new ButtonAutomationPeer(apply).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitForCondition(() => directChat.IsModelPickerOpen && directPicker.IsSubmitting && popup.IsApplyingAll,
                "Apply should keep the popup until its save response");
            Assert(!apply.IsEnabled && directChat.ModelPickerView!.FindName("CloseButton") is null,
                "saving should prevent duplicate submission while the close button stays removed");
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => writes.Count == 1 && !directPicker.IsSubmitting && !directChat.IsModelPickerOpen,
                "direct Apply should close only after a confirmed save");
            Drain();
            var notice = (TextBlock)directChat.FindName("ModelChangeNotice");
            Assert(!notice.IsVisible
                && directPicker.StateText == "已安排切换，好友完全空闲后生效" && directPicker.Settings!.Effective.ModelId == sol
                && directPicker.Settings.Effective.ReasoningEffort == "high" && directPicker.Settings.Effective.ServiceTier == ModelServiceTiers.Fast,
                "Applied direct setting did not move deferred indicator to avatar status dot and hide composer notice");

            popup = directChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("direct model window failed to reopen after Apply");
            Drain();
            directPicker.SetDraftModel("openai", astra, "low");
            directPicker.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            Drain();
            ClickOutsidePopup(directHost);
            Drain();
            Assert(writes.Count == 1 && !directPicker.HasDraft, "Closing outside after staging a second draft submitted unexpectedly or left draft dirty");

            popup = directChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("direct model window failed to reopen after Apply+Close");
            Drain();
            Assert(!popup.HasDraft && directPicker.DraftModelId == sol && directPicker.DraftEffort == "high"
                && directPicker.DraftServiceTier == ModelServiceTiers.Fast && popup.ActiveStateText == "已安排切换，好友完全空闲后生效",
                "Reopening after Apply+discard did not retain applied settings and deferred receipt");
            directChat.CloseModelPickerPopup(restoreFocus: false);
            states[membership1] = states[membership1] with { Receipt = states[membership1].Receipt! with { State = "applying" } };
            PumpTask(directPicker.RefreshAsync());
            Drain();
            Assert(directPicker.IsSwitchingModel && !notice.IsVisible,
                "the pending dot did not clear when the deferred change began");
            var appliedSol = states[membership1].Receipt! with { State = "applied" };
            states[membership1] = states[membership1] with { Receipt = appliedSol, AppliedReceipt = appliedSol };
            PumpTask(directPicker.RefreshAsync());
            Drain();
            Assert(directPicker.StateText == "已生效" && !notice.IsVisible && !directPicker.IsSwitchingModel,
                "switching indicator remained after the receiver applied the setting");

            states[membership1] = states[membership1] with { SessionActive = true, ReceiverBusy = true };
            PumpTask(directPicker.RefreshAsync());
            popup = directChat.OpenModelPickerPopup()!;
            directPicker.SetDraftModel("openai", astra, "low");
            var confirmations = 0;
            popup.Confirm = request =>
            {
                Assert(request.Message.Contains("上下文可能无法继续使用", StringComparison.Ordinal), "missing context warning");
                return Task.FromResult(++confirmations == 2);
            };
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => confirmations == 1 && popup.CanApply, "cancel busy confirmation after refreshing the route");
            Assert(confirmations == 1 && writes.Count == 1 && directPicker.HasDraft, "cancel submitted a busy switch");
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 2, "confirmed busy switch request");
            Assert(confirmations == 2 && writes.Count == 2 && directPicker.IsSubmitting &&
                !directPicker.IsSwitchingModel && directChat.IsModelPickerOpen, "confirmed busy switch kept the picker open");
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => !directPicker.IsSubmitting, "busy Apply submission");
            Drain();
            Assert(popup.ActiveStateText == "已安排切换，好友完全空闲后生效"
                && !notice.IsVisible && directPicker.IsPending,
                "busy switch state wrong after Apply");
            var pendingView = directChat.ModelPickerView!;
            var pendingError = (TextBlock)pendingView.FindName("OperationErrorText");
            Assert(pendingView.FindName("StateStatusText") is null && pendingView.FindName("StateStatusViewport") is null
                && pendingError is not null && !pendingError.IsVisible && !popup.HasOperationError,
                "pending busy switch should not show the removed status row or a failure prompt");

            // Switching to another model while busy supersedes the previous pending switch (latest wins).
            directPicker.SetDraftModel("openai", astra, "high");
            popup.Confirm = _ => Task.FromResult(true);
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 3 && !directPicker.IsSubmitting, "override busy pending switch");
            Drain();
            Assert(writes.Last().ReasoningEffort == "high" && !notice.IsVisible && directPicker.IsPending,
                "overriding a pending busy switch did not keep the latest choice or pending state");

            // Switching back to the currently applied model (sol, high, fast) cancels the pending request without busy confirm.
            var cancelConfirms = 0;
            popup.Confirm = _ => { cancelConfirms++; return Task.FromResult(false); };
            var solChoice = popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol);
            Assert(solChoice.IsApplied, "currently running model was not marked as applied while another switch is deferred");
            solChoice.SelectCommand.Execute(null);
            Drain();
            Assert(directPicker.IsCancellingPendingSwitch && directPicker.DraftEffort == "high"
                && directPicker.DraftServiceTier == ModelServiceTiers.Fast,
                "selecting the running model did not stage its applied effort/speed for cancellation");
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 4 && !directPicker.IsSubmitting && !directChat.IsModelPickerOpen, "cancel busy pending switch");
            Drain();
            Assert(cancelConfirms == 0 && !directPicker.IsPending && directPicker.StateText == "已生效" && !notice.IsVisible,
                "reverting to running model did not cancel pending switch and restore applied state");

            popup = directChat.OpenModelPickerPopup()!;
            PumpTask(directPicker.RefreshAsync());
            Assert(directPicker.Settings?.ReceiverBusy == true, "expected the model picker to cache the earlier busy hint");
            states[membership1] = states[membership1] with { SessionActive = false, ReceiverBusy = false, Receipt = null, AppliedReceipt = null };
            var staleConfirms = 0;
            popup.Confirm = _ => { staleConfirms++; return Task.FromResult(false); };
            directPicker.SetDraftModel("openai", astra, "low");
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 5 && !directPicker.IsSubmitting, "inactive Apply submission after refreshing the busy hint");
            Assert(writes.Count == 5 && directPicker.Settings?.Effective.ModelId == astra && directPicker.Settings.Receipt is null &&
                staleConfirms == 0 &&
                directPicker.StateText == "已保存，将在会话启动时使用" && !directPicker.IsSwitchingModel,
                "an old busy hint prevented saving the inactive branch choice");
        }
        finally
        {
            directHost.Close();
        }

        // --- B. Group chat: multiple independent drafts, one batch, and actual per-friend results ---
        writes.Clear();
        writeKeys.Clear();
        states[membership1] = MakeRouteState(project, membership1, branch, agent1, connector1, catalog, "openai", astra, "medium", null, "applied", ModelServiceTiers.Standard);
        states[membership2] = MakeRouteState(project, membership2, branch, agent2, connector2, catalog, "openai", sol, "low", null, "applied", ModelServiceTiers.Standard);
        using var groupPicker1 = new RouteModelPickerViewModel(gateway, project, routeMemberName: "Codex");
        using var groupPicker2 = new RouteModelPickerViewModel(gateway, project, routeMemberName: "哈基米");
        using var groupPicker3 = new RouteModelPickerViewModel(gateway, project, routeMemberName: "大肥鱼");
        groupPicker1.SetBranch(branch);
        groupPicker1.SetRoute(membership1);
        groupPicker2.SetBranch(branch);
        groupPicker2.SetRoute(membership2);
        groupPicker3.SetBranch(branch);
        groupPicker3.SetRoute(membership3);
        PumpTask(groupPicker1.RefreshAsync());
        PumpTask(groupPicker2.RefreshAsync());
        PumpTask(groupPicker3.RefreshAsync());

        var member1 = new MemberViewModel("Codex", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agent1, MembershipId = membership1
        };
        var member2 = new MemberViewModel("哈基米", "developer", Colors.MediumPurple, Colors.SlateBlue, Presence.Idle, "", [])
        {
            AgentId = agent2, MembershipId = membership2
        };
        var member3 = new MemberViewModel("大肥鱼", "developer", Colors.DodgerBlue, Colors.RoyalBlue, Presence.Idle, "", [])
        {
            AgentId = agent3, MembershipId = membership3
        };
        var group = new GroupViewModel("模型批量编辑群", "", [Colors.CadetBlue, Colors.SteelBlue], [member1, member2, member3], new NullChannel())
        {
            ProjectId = project,
            MemberModelPickerProvider = m => m.MembershipId == membership1 ? groupPicker1
                : m.MembershipId == membership2 ? groupPicker2 : m.MembershipId == membership3 ? groupPicker3 : null
        };
        group.NotifyRouteModelPickersChanged();

        var groupChat = new ChatView { DataContext = new ChatFixture(group) };
        var groupHost = new Window { Content = groupChat, Width = 960, Height = 640, ShowInTaskbar = false, ShowActivated = false };
        groupHost.Show();
        try
        {
            Drain();
            // Open via group chat bottom-left ModelButton -> stage drafts on BOTH friends -> close via × -> 0 writes, both discarded!
            var groupPopup = groupChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("group model window failed to open");
            Drain();
            groupPicker1.SetDraftModel("openai", sol, "high");
            groupPicker1.SetDraftServiceTier(ModelServiceTiers.Fast);
            groupPopup.SelectedMember = groupPopup.Members.Single(m => ReferenceEquals(m.Member, member2));
            Drain();
            groupPicker2.SetDraftModel("openai", astra, "high");
            groupPicker2.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            groupPopup.SelectedMember = groupPopup.Members.Single(m => ReferenceEquals(m.Member, member3));
            Drain();
            Assert(writes.Count == 0 && groupPicker1.HasDraft && groupPicker2.HasDraft && !groupPicker3.HasDraft
                && groupPopup.DraftCount == 2 && groupPopup.CanApply && groupPopup.ApplyButtonText == "应用全部（2）",
                "Group drafts were not aggregated while selecting an untouched friend");
            var memberList = (ListBox)groupChat.ModelPickerView!.FindName("MemberList");
            Assert(Descendants<TextBlock>(memberList).Count(text => text.Name == "FriendEditBadge" && text.IsVisible && text.Text == "未应用") == 2
                && groupPopup.Members[0].EditHint.Contains(sol, StringComparison.Ordinal)
                && groupPopup.Members[1].EditHint.Contains("Ultrafast", StringComparison.Ordinal)
                && !groupPopup.Members[2].HasEditBadge,
                "left rail did not show local draft badges and target details only on edited friends");
            Assert(((Button)groupChat.ModelPickerView.FindName("ApplyButton")).Content as string == "应用全部（2）",
                "Apply All caption did not reflect all staged friends");
            if (screenshots is not null) SaveElement(groupChat.ModelPickerView!, screenshots, "model-picker-batch-drafts.png");

            groupPopup.SelectedMember = groupPopup.Members[1];
            Drain();
            Assert(groupChat.ModelPickerView.FindName("ResetDraftButton") is null
                && groupPicker1.HasDraft && groupPicker2.HasDraft && groupPopup.DraftCount == 2 && writes.IsEmpty,
                "removed undo button remained or switching friends changed unapplied drafts");

            ClickOutsidePopup(groupHost);
            Drain();
            Assert(!groupChat.IsModelPickerOpen && writes.Count == 0 && !groupPicker1.HasDraft && !groupPicker2.HasDraft,
                "Closing group model picker outside did not discard unapplied drafts across all friends");

            // Open via a member entry, then stage both independently. One confirmation covers both busy routes.
            groupPopup = groupChat.OpenModelPickerPopup(member2) ?? throw new InvalidOperationException("group member entry failed to open");
            Drain();
            Assert(ReferenceEquals(groupPopup.SelectedMember?.Member, member2) && !groupPicker1.HasDraft && !groupPicker2.HasDraft,
                "Reopened group window retained stale drafts or failed to select target member");
            states[membership1] = states[membership1] with { ReceiverBusy = true, SessionActive = true };
            states[membership2] = states[membership2] with { ReceiverBusy = true, SessionActive = true };
            PumpTask(groupPicker1.RefreshAsync());
            PumpTask(groupPicker2.RefreshAsync());
            groupPopup.SelectedMember = groupPopup.Members.Single(m => ReferenceEquals(m.Member, member1));
            groupPicker1.SetDraftModel("openai", sol, "high");
            groupPicker1.SetDraftServiceTier(ModelServiceTiers.Fast);
            groupPopup.SelectedMember = groupPopup.Members.Single(m => ReferenceEquals(m.Member, member2));
            groupPicker2.SetDraftModel("openai", astra, "medium");
            groupPicker2.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            groupPopup.SelectedMember = groupPopup.Members.Single(m => ReferenceEquals(m.Member, member3));
            var row1 = groupPopup.Members[0];
            var row2 = groupPopup.Members[1];
            var row3 = groupPopup.Members[2];
            var batchConfirms = 0;
            groupPopup.Confirm = request =>
            {
                Assert(request.Message.Contains("Codex", StringComparison.Ordinal) && request.Message.Contains("哈基米", StringComparison.Ordinal)
                    && request.Message.Contains("上下文可能无法继续使用", StringComparison.Ordinal),
                    "one combined busy confirmation must name both changed friends and explain session context");
                return Task.FromResult(++batchConfirms == 2);
            };
            Drain();
            groupPopup.ApplyCommand.Execute(null);
            WaitForCondition(() => batchConfirms == 1 && !groupPopup.IsApplyingAll, "cancel the combined busy confirmation");
            Assert(writes.IsEmpty && groupPopup.DraftCount == 2 && groupPopup.CanApply,
                "cancelling a combined confirmation submitted a route or discarded another friend's draft");

            // Hold the first successful save response while a second friend fails. Both requests are independent.
            failMembership = membership2;
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            groupPopup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 2 && groupPicker1.IsSubmitting && row2.SaveFailure is not null,
                "both batch write attempts and the independent failure");
            Assert(batchConfirms == 2 && groupPopup.IsApplyingAll && groupChat.IsModelPickerOpen
                && row1.EditBadgeText == "保存中" && row2.EditBadgeText == "未应用" && !row3.HasEditBadge,
                "batch closed early or did not expose per-friend save progress");
            var request1 = writes.Single(command => command.MembershipId == membership1);
            var request2 = writes.Single(command => command.MembershipId == membership2);
            var failedKey = writeKeys.Single(entry => entry.Membership == membership2).Key;
            Assert(request1 is { ModelId: sol, ReasoningEffort: "high", ServiceTier: ModelServiceTiers.Fast, ExpectedRouteRevision: 0 }
                && request2 is { ModelId: astra, ReasoningEffort: "medium", ServiceTier: ModelServiceTiers.Ultrafast, ExpectedRouteRevision: 0 }
                && request1.ExpectedConnectorId == connector1 && request2.ExpectedConnectorId == connector2
                && request1.BranchId == branch && request2.BranchId == branch
                && request1.ExpectedCatalogVersion == catalog.Version && request2.ExpectedCatalogVersion == catalog.Version
                && !string.IsNullOrWhiteSpace(failedKey) && writeKeys.Select(entry => entry.Key).Distinct().Count() == 2,
                "batch writes did not preserve separate provider/model/effort/speed, route CAS versions and idempotency keys");
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => !groupPopup.IsApplyingAll && !groupPicker1.IsSubmitting, "finish the partially successful batch");
            Assert(groupChat.IsModelPickerOpen && row1.HasSavedResult && row1.EditBadgeText == "待空闲"
                && !groupPicker1.HasDraft && row2.SaveFailure is not null && groupPicker2.HasDraft
                && groupPicker2.DraftModelId == astra && groupPicker2.DraftServiceTier == ModelServiceTiers.Ultrafast
                && groupPopup.CanApply && groupPopup.DraftCount == 1 && groupPopup.ApplyButtonText == "应用全部（1）",
                "partial batch result lost the failed draft or labelled a deferred switch as applied");
            if (screenshots is not null) SaveElement(groupChat.ModelPickerView!, screenshots, "model-picker-batch-partial.png");

            // Retry only the failed row with its original idempotency key; a saved or untouched friend is never resubmitted.
            failMembership = null;
            groupPopup.Confirm = request =>
            {
                Assert(request.Message.Contains("哈基米", StringComparison.Ordinal) && !request.Message.Contains("Codex", StringComparison.Ordinal),
                    "retry confirmation included a friend whose settings were already saved");
                return Task.FromResult(true);
            };
            groupPopup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 3 && !groupPopup.IsApplyingAll, "retry only the failed friend's draft");
            Assert(writes.Count(command => command.MembershipId == membership1) == 1
                && writes.Count(command => command.MembershipId == membership2) == 2
                && writes.All(command => command.MembershipId != membership3)
                && writeKeys.Where(entry => entry.Membership == membership2).All(entry => entry.Key == failedKey)
                && row2.HasSavedResult && row2.SaveFailure is null && !groupPicker2.HasDraft && !groupPopup.CanApply,
                "retry changed the saved/untouched routes or lost the failed request's idempotency identity");

            // Receipts still update even while the selected friend is someone else. Saved != natively applied.
            var applied1 = states[membership1].Receipt! with { State = "applied" };
            states[membership1] = states[membership1] with { Receipt = applied1, AppliedReceipt = applied1 };
            states[membership2] = states[membership2] with { Receipt = states[membership2].Receipt! with { State = "failed", ErrorCode = "native_rejected" } };
            PumpTask(groupPicker1.RefreshAsync());
            PumpTask(groupPicker2.RefreshAsync());
            Drain();
            Assert(row1.EditBadgeText == "已生效" && row2.EditBadgeText == "应用失败"
                && row2.HasSavedResult && !row2.HasDraft && row2.EditHint.Contains("原生会话拒绝了选择", StringComparison.Ordinal)
                && !row3.HasEditBadge,
                "individual native receipts were not reflected correctly in the left rail");

            // Esc still discards newly staged local changes without undoing any persisted batch result.
            groupPopup.SelectedMember = row2;
            groupPicker2.SetDraftModel("openai", sol, "medium");
            Drain();
            PressEscape(groupChat.ModelPickerView!, host: groupHost);
            Drain();
            Assert(!groupChat.IsModelPickerOpen && writes.Count == 3 && !groupPicker1.HasDraft && !groupPicker2.HasDraft,
                "Group Esc close submitted member2 draft or failed to reset draft");

            groupPopup = groupChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("group model window failed to reopen after Esc");
            Drain();
            Assert(groupPicker1.DraftModelId == sol && groupPicker1.DraftEffort == "high" && groupPicker1.DraftServiceTier == ModelServiceTiers.Fast
                && groupPicker1.StateText == "已生效",
                "Applied group member1 setting/receipt was lost after closing and reopening");
            Assert(groupPicker2.DraftModelId == astra && groupPicker2.DraftEffort == "medium" && groupPicker2.DraftServiceTier == ModelServiceTiers.Ultrafast
                && !groupPicker2.HasDraft,
                "Unapplied group member2 draft survived Esc close");

            // Catalog CAS changes while confirming keep only that friend's draft. The other friend's save still proceeds.
            groupPicker1.SetDraftModel("openai", astra, "low");
            groupPicker2.SetDraftModel("openai", sol, "medium");
            var newCatalog = catalog with { Version = "cat-updated-while-confirming" };
            var changedConfirms = 0;
            groupPopup.Confirm = _ =>
            {
                changedConfirms++;
                states[membership1] = states[membership1] with { Catalog = newCatalog };
                return Task.FromResult(true);
            };
            groupPopup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 4 && !groupPopup.IsApplyingAll, "batch catalog changed during confirmation");
            Assert(changedConfirms == 1 && writes.Last().MembershipId == membership2 && groupPicker1.HasDraft
                && groupPopup.Members[0].SaveFailure?.Contains("已更新", StringComparison.Ordinal) == true
                && !groupPicker2.HasDraft && groupPopup.DraftCount == 1,
                "catalog race silently rebased another friend's submitted draft or blocked unrelated saves");

            groupPopup.Confirm = _ => Task.FromResult(true);
            groupPopup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 5 && !groupPopup.IsApplyingAll, "explicit retry against refreshed catalog");
            Assert(writes.Last().MembershipId == membership1 && writes.Last().ExpectedCatalogVersion == newCatalog.Version,
                "explicit retry did not capture the refreshed catalog CAS version");

            // A response captured for the old branch must never overwrite the selection or mark the new branch saved.
            groupPicker1.SetDraftModel("openai", sol, "low");
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            groupPopup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 6 && groupPicker1.IsSubmitting, "hold an old branch save response");
            var newBranch = Guid.NewGuid();
            states[membership1] = MakeRouteState(project, membership1, newBranch, agent1, connector1, newCatalog,
                "openai", sol, "medium", null, "applied", ModelServiceTiers.Standard);
            groupPicker1.SetBranch(newBranch);
            PumpTask(groupPicker1.RefreshAsync());
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => !groupPopup.IsApplyingAll, "discard stale batch response after branch switch");
            Assert(groupPicker1.Settings is { RouteRevision: 0 } newState && newState.BranchId == newBranch
                && groupPicker1.DraftModelId == sol && groupPicker1.DraftEffort == "medium" && !groupPicker1.HasDraft
                && !groupPopup.Members[0].HasEditBadge && writes.All(command => command.BranchId == branch && command.MembershipId != membership3),
                "late response mutated the new branch or marked an untouched route as edited");
            groupChat.CloseModelPickerPopup(restoreFocus: false);
            Drain();
        }
        finally
        {
            groupHost.Close();
        }
    }

    internal static void CheckActualModelsNoDuplicateFailureAndUnstartedMismatch()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        const string astra = "gpt-6.2-astra";
        const string sol = "gpt-6.2-sol";
        const string mini = "gpt-6.2-mini";
        var project = Guid.NewGuid();
        var branch1 = Guid.NewGuid();
        var branch2 = Guid.NewGuid();
        var membership1 = Guid.NewGuid();
        var membership2 = Guid.NewGuid();
        var membership3 = Guid.NewGuid();
        var agent1 = Guid.NewGuid();
        var agent2 = Guid.NewGuid();
        var agent3 = Guid.NewGuid();
        var connector1 = Guid.NewGuid();
        var connector2 = Guid.NewGuid();
        var connector3 = Guid.NewGuid();

        var catalog = new ReceiverModelCatalog
        {
            Version = "cat-item236",
            Models =
            [
                new ReceiverModelOption { Provider = "openai", ModelId = astra, ReasoningEfforts = ["low", "medium", "high"] },
                new ReceiverModelOption { Provider = "openai", ModelId = sol, ReasoningEfforts = ["low", "medium", "high"] },
                new ReceiverModelOption { Provider = "openai", ModelId = mini, ReasoningEfforts = ["low", "medium"] }
            ]
        };

        var states = new ConcurrentDictionary<(Guid Membership, Guid Branch), RouteModelSettingsView>
        {
            // Item 2: NativeDefault across Effective, Configured, and Unreported runtime models.
            [(membership1, branch1)] = MakeNativeDefaultState(project, membership1, branch1, agent1, connector1, catalog, sessionActive: true),
            [(membership2, branch1)] = MakeNativeDefaultState(project, membership2, branch1, agent2, connector2, catalog, sessionActive: true),
            [(membership3, branch1)] = MakeNativeDefaultState(project, membership3, branch1, agent3, connector3, catalog, sessionActive: true),
            [(membership1, branch2)] = MakeNativeDefaultState(project, membership1, branch2, agent1, connector1, catalog, sessionActive: false),
            [(membership2, branch2)] = MakeNativeDefaultState(project, membership2, branch2, agent2, connector2, catalog, sessionActive: false),
            [(membership3, branch2)] = MakeNativeDefaultState(project, membership3, branch2, agent3, connector3, catalog, sessionActive: false)
        };
        var branchSessions = new BranchSessionListView
        {
            ProjectId = project,
            UnsupportedMembershipIds = [],
            Items = [new BranchSessionView
            {
                BranchId = branch1, MembershipId = membership1, AgentId = agent1, AgentName = "Codex",
                ConnectorId = connector1, IsBase = true, State = "open", Foreground = true,
                Workspace = new ReceiverWorkspaceView { Generation = 2, HistoryAfterEventSeq = 0, State = "ready" },
                HistoricalRuntime = new ReceiverHistoricalRuntime
                {
                    Generation = 2, ObservedAt = DateTimeOffset.UtcNow,
                    Runtime = new ReceiverRuntime { ObservedAt = DateTimeOffset.UtcNow }
                }
            }]
        };
        var writes = new ConcurrentQueue<RequestRouteModelOverrideCommand>();
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetBranchSessionsAsync)) return Task.FromResult(branchSessions);
                if (method.Name == nameof(IAdminService.GetRouteModelSettingsAsync))
                {
                    var mId = (Guid)args![1]!;
                    var bId = (Guid?)args[2] ?? branch1;
                    return Task.FromResult(states[(mId, bId)]);
                }
                if (method.Name != nameof(IAdminService.RequestRouteModelOverrideAsync)) throw new NotSupportedException(method.Name);
                var command = (RequestRouteModelOverrideCommand)args![1]!;
                writes.Enqueue(command);
                var bKey = command.BranchId ?? branch1;
                var prev = states[(command.MembershipId, bKey)];
                var nextRev = prev.RouteRevision + 1;
                var updated = prev with
                {
                    RouteRevision = nextRev,
                    Override = new RouteModelOverrideView
                    {
                        ProjectId = project, MembershipId = command.MembershipId, BranchId = bKey, Revision = nextRev,
                        Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort,
                        ServiceTier = command.ServiceTier
                    },
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = RouteModelSources.Override, Provider = command.Provider, ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                    },
                    Receipt = prev.SessionActive == false ? null : new RouteModelReceipt
                    {
                        ProjectId = project, MembershipId = command.MembershipId, RouteRevision = nextRev,
                        State = "deferred", Provider = command.Provider, ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                    }
                };
                states[(command.MembershipId, bKey)] = updated;
                return Task.FromResult(new CommandResult<RouteModelSettingsView>
                {
                    Data = updated, RequestId = "item236", CommandId = Guid.NewGuid()
                });
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        static void ApplyRuntimeModel(MemberViewModel member, string? modelId, ModelBasis basis, string? provider = null, string? effort = null)
        {
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Runtime = modelId is null ? null : new ReceiverRuntime
                {
                    ObservedAt = DateTimeOffset.UtcNow,
                    Model = new RuntimeModel { Id = modelId, Provider = provider, Basis = basis },
                    Reasoning = effort is null ? null : new RuntimeReasoning { EffortRaw = effort, Basis = ReasoningBasis.Configured }
                }
            }, true, DateTimeOffset.UtcNow));
        }

        using var picker1 = new RouteModelPickerViewModel(gateway, project, routeMemberName: "Codex");
        using var picker2 = new RouteModelPickerViewModel(gateway, project, routeMemberName: "哈基米");
        using var picker3 = new RouteModelPickerViewModel(gateway, project, routeMemberName: "大肥鱼");
        picker1.SetBranch(branch1); picker1.SetRoute(membership1);
        picker2.SetBranch(branch1); picker2.SetRoute(membership2);
        picker3.SetBranch(branch1); picker3.SetRoute(membership3);
        PumpTask(picker1.RefreshAsync());
        PumpTask(picker2.RefreshAsync());
        PumpTask(picker3.RefreshAsync());

        var member1 = new MemberViewModel("Codex", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = agent1, MembershipId = membership1 };
        var member2 = new MemberViewModel("哈基米", "developer", Colors.MediumPurple, Colors.SlateBlue, Presence.Idle, "", []) { AgentId = agent2, MembershipId = membership2 };
        var member3 = new MemberViewModel("大肥鱼", "developer", Colors.DodgerBlue, Colors.RoyalBlue, Presence.Idle, "", []) { AgentId = agent3, MembershipId = membership3 };
        ApplyRuntimeModel(member1, sol, ModelBasis.Effective);
        ApplyRuntimeModel(member2, mini, ModelBasis.Configured, effort: "medium");
        ApplyRuntimeModel(member3, null, ModelBasis.Unknown);

        var group = new GroupViewModel("模型状态回归群", "", [Colors.CadetBlue, Colors.SteelBlue], [member1, member2, member3], new NullChannel())
        {
            ProjectId = project,
            MemberModelPickerProvider = m => m.MembershipId == membership1 ? picker1
                : m.MembershipId == membership2 ? picker2 : m.MembershipId == membership3 ? picker3 : null
        };
        group.NotifyRouteModelPickersChanged();

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var host = new Window { Content = chat, Width = 960, Height = 640, ShowInTaskbar = false, ShowActivated = false };
        host.Show();
        try
        {
            Drain();
            // Item 1: Rapid open/close/reopen (outside click, Esc, deduplication & retargeting).
            for (var round = 0; round < 3; round++)
            {
                var opened = chat.OpenModelPickerPopup(round % 2 == 0 ? member1 : member2)
                    ?? throw new InvalidOperationException($"model picker failed to open on round {round}");
                Drain();
                var view = chat.ModelPickerView ?? throw new InvalidOperationException("model picker view missing");
                var popupElement = chat.FindName("ModelPickerPopup") as Popup
                    ?? throw new InvalidOperationException("ModelPickerPopup element missing");
                Assert(chat.IsModelPickerOpen && popupElement.IsOpen && ReferenceEquals(popupElement.Child, view),
                    "in-chat model popup did not open with its picker view");
                var same = chat.OpenModelPickerPopup(member3);
                Drain();
                Assert(ReferenceEquals(chat.ModelPickerView, view) && ReferenceEquals(same, opened)
                    && ReferenceEquals(opened.SelectedMember?.Member, member3),
                    "re-opening ModelPickerPopup created a duplicate host or failed to retarget member");
                var retargeted = chat.OpenModelPickerPopup(member1);
                Drain();
                Assert(ReferenceEquals(retargeted, opened) && ReferenceEquals(opened.SelectedMember?.Member, member1),
                    "retargeting the open popup switched to a different instance or wrong member");
                if (round % 2 == 0)
                {
                    ClickOutsidePopup(host);
                }
                else
                {
                    PressEscape(view, host);
                }
                Drain();
                Assert(!chat.IsModelPickerOpen && chat.ModelPickerPopupModel is null && chat.ModelPickerView is null
                    && !popupElement.IsOpen,
                    $"ModelPickerPopup did not close cleanly on round {round}");
            }

            // Item 2 & default-model UI alignment:
            // - Known default model (Effective or Configured) highlights the matching row just like a normal selection
            //   with plain model label and NO default-only source badge/suffix text.
            // - Configured default never pretends to be Effective (no "已生效" badge / ok tone).
            // - Unknown/unreported default never guesses catalog[0] (all rows unhighlighted & unapplied).
            var popup = chat.OpenModelPickerPopup(member1)!;
            Drain();
            Assert(chat.ModelPickerView!.FindName("SourceLabelText") is null && chat.ModelPickerView.FindName("BranchScopeText") is null,
                "Model picker must not render the removed current-session/current-branch scope badges");
            Assert(chat.ModelPickerView.FindName("StateStatusText") is null
                && chat.ModelPickerView.FindName("StateStatusViewport") is null
                && chat.ModelPickerView.FindName("DisabledReasonText") is null,
                "Model picker still renders the removed search-adjacent status row");
            var row1 = popup.Members[0];
            var row2 = popup.Members[1];
            var row3 = popup.Members[2];
            Assert(row1.Subtitle == sol && !row1.Subtitle.Contains("接收端默认", StringComparison.Ordinal)
                && popup.ActiveStateText == "已生效" && popup.ActiveTone == "ok"
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol) is { IsHighlighted: true, IsApplied: true, IsSelected: false }
                && popup.ProviderGroups.SelectMany(g => g.Models).Where(m => m.ModelId != sol).All(m => !m.IsHighlighted && !m.IsApplied),
                $"Effective native model wrong: subtitle='{row1.Subtitle}', tone='{popup.ActiveTone}', state='{popup.ActiveStateText}'");

            // Staging a draft over a known default model moves highlight to the draft and restores it on ResetDraft.
            picker1.SetDraftModel("openai", astra, "high");
            Drain();
            Assert(popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == astra) is { IsHighlighted: true, IsSelected: true, IsApplied: false }
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol) is { IsHighlighted: false, IsApplied: true, IsSelected: false },
                "Draft over known Effective default model did not move highlight cleanly");
            picker1.ResetDraft();
            Drain();
            Assert(popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol) is { IsHighlighted: true, IsApplied: true, IsSelected: false },
                "Resetting draft did not restore highlight to known Effective default model");

            // Codex reports a provider even when the receiver's imported catalog omits it.
            states[(membership1, branch1)] = states[(membership1, branch1)] with
            {
                Catalog = catalog with { Version = "providerless", Models = catalog.Models.Select(m => m with { Provider = null }).ToArray() }
            };
            PumpTask(picker1.RefreshAsync());
            ApplyRuntimeModel(member1, sol, ModelBasis.Configured, "openai", "high");
            Drain();
            Assert(row1.Subtitle.Contains("openai", StringComparison.Ordinal)
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol) is { IsHighlighted: true, IsApplied: false, IsSelected: false }
                && popup.CanPickEffort && popup.EffortSteps.Single(step => step.IsCurrent).Value == "high"
                && !popup.CanApply && !picker1.HasDraft && writes.IsEmpty,
                "providerless Codex catalog did not resolve reported native model and effort without creating a draft");
            Assert(popup.ProviderGroups.Count == 1 && popup.ProviderGroups[0] is { HasHeader: false, Header: "" }
                && popup.ProviderGroups[0].Models.Select(m => m.ModelId).SequenceEqual([astra, sol, mini]),
                "Provider-less models should be listed directly without an 'Available models' placeholder heading");
            popup.EffortSteps.Single(step => step.Value == "medium").SelectCommand.Execute(null);
            Drain();
            Assert(picker1.HasDraft && picker1.DraftModelId == sol && picker1.DraftProvider is null
                && picker1.DraftEffort == "medium" && popup.CanApply && writes.IsEmpty,
                "changing inherited effort did not stage the matching providerless model");
            picker1.ResetDraft();
            states[(membership1, branch1)] = states[(membership1, branch1)] with
            {
                Catalog = catalog with
                {
                    Version = "mixed-provider",
                    Models = [catalog.Models[0], catalog.Models[1] with { Provider = null }, catalog.Models[2]]
                }
            };
            PumpTask(picker1.RefreshAsync());
            Drain();
            Assert(popup.ProviderGroups.Count == 2
                && popup.ProviderGroups[0] is { Header: "openai", HasHeader: true }
                && popup.ProviderGroups[1] is { Header: "", HasHeader: false }
                && popup.ProviderGroups[1].Models.Single().ModelId == sol,
                "Mixed catalogs must label actual providers and list unnamed models without a placeholder heading");
            states[(membership1, branch1)] = states[(membership1, branch1)] with { Catalog = catalog };
            PumpTask(picker1.RefreshAsync());
            ApplyRuntimeModel(member1, sol, ModelBasis.Effective);
            Drain();

            popup.SelectedMember = row2;
            Drain();
            Assert(row2.Subtitle == mini && !row2.Subtitle.Contains("配置", StringComparison.Ordinal) && !row2.Subtitle.Contains("接收端默认", StringComparison.Ordinal)
                && popup.ActiveStateText == "未确认生效" && popup.ActiveTone == "idle"
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == mini) is { IsHighlighted: true, IsApplied: false, IsSelected: false }
                && popup.ProviderGroups.SelectMany(g => g.Models).Where(m => m.ModelId != mini).All(m => !m.IsHighlighted && !m.IsApplied),
                $"Configured native model wrong: subtitle='{row2.Subtitle}', tone='{popup.ActiveTone}', state='{popup.ActiveStateText}'");
            Assert(popup.CanPickEffort && popup.EffortSteps.Count == 2
                && popup.EffortSteps.Single(step => step.IsCurrent).Value == "medium" && !popup.CanApply,
                "inherited configured model did not display its reported effort");
            ApplyRuntimeModel(member2, mini, ModelBasis.Configured, effort: "low");
            Drain();
            Assert(popup.EffortSteps.Single(step => step.IsCurrent).Value == "low" && !picker2.HasDraft,
                "live reasoning update did not refresh the native effort highlight");

            popup.SelectedMember = row3;
            Drain();
            Assert(row3.Subtitle == "未知（未上报）" && !row3.Subtitle.Contains("接收端默认", StringComparison.Ordinal)
                && popup.ActiveTone == "idle"
                && popup.ActiveStateText == "接收端实际模型未知（未上报）"
                && popup.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsHighlighted && !m.IsApplied),
                $"Unreported native model wrong: subtitle='{row3.Subtitle}', tone='{popup.ActiveTone}', state='{popup.ActiveStateText}'");

            // Mid-review regression: NativeDefault WITH state="applied" & ModelId=null receipt (inheritance proof only)
            // MUST NOT show "已生效" or green tone when runtime is unreported or Configured, MUST highlight Configured
            // without IsApplied, and MUST highlight + mark IsApplied only for reported Effective model.
            var nullModelApplied = new RouteModelReceipt
            {
                ProjectId = project, MembershipId = membership3, RouteRevision = 0, State = "applied",
                Provider = null, ModelId = null, ReasoningEffort = null
            };
            states[(membership3, branch1)] = states[(membership3, branch1)] with { Receipt = nullModelApplied, AppliedReceipt = nullModelApplied };
            PumpTask(picker3.RefreshAsync());
            Drain();
            Assert(popup.ActiveStateText == "接收端实际模型未知（未上报）" && popup.ActiveTone == "idle"
                && popup.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsHighlighted && !m.IsApplied),
                $"NativeDefault with null-model applied receipt falsely claimed 已生效 or guessed highlight when unreported: state='{popup.ActiveStateText}', tone='{popup.ActiveTone}'");

            ApplyRuntimeModel(member3, mini, ModelBasis.Configured);
            Drain();
            Assert(popup.ActiveStateText == "未确认生效" && popup.ActiveTone == "idle"
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == mini) is { IsHighlighted: true, IsApplied: false }
                && popup.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsApplied),
                $"NativeDefault with null-model applied receipt wrong for Configured model: state='{popup.ActiveStateText}', tone='{popup.ActiveTone}'");

            // ACP reports the provider-default reasoning option by name, with its
            // actual selectable value represented by an empty string in the catalog.
            states[(membership3, branch1)] = states[(membership3, branch1)] with
            {
                Catalog = catalog with
                {
                    Version = "acp-default",
                    Models = catalog.Models.Select(m => m.ModelId == mini ? m with { ReasoningEfforts = ["low", "medium", ""] } : m).ToArray()
                }
            };
            PumpTask(picker3.RefreshAsync());
            ApplyRuntimeModel(member3, mini, ModelBasis.Configured, "openai", "Provider default");
            Drain();
            Assert(popup.EffortSteps.Single(step => step.IsCurrent).Value == ""
                && popup.EffortSteps.Single(step => step.IsCurrent).DisplayName == "Default"
                && popup.EffortSteps.Select(step => step.TierKind).SequenceEqual(["strength", "strength", "neutral"])
                && popup.EffortSteps[2].TierStrength == 0
                && popup.EffortTitle == "默认" && popup.EffortTitleKind == "neutral"
                && !picker3.HasDraft && !popup.CanApply,
                "ACP provider-default effort did not resolve to the catalog's default stop");
            states[(membership3, branch1)] = states[(membership3, branch1)] with { Catalog = catalog };
            PumpTask(picker3.RefreshAsync());

            ApplyRuntimeModel(member3, sol, ModelBasis.Effective);
            Drain();
            Assert(popup.ActiveStateText == "已生效" && popup.ActiveTone == "ok"
                && chat.ModelPickerView.FindName("StateStatusText") is null
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol) is { IsHighlighted: true, IsApplied: true },
                $"NativeDefault with null-model applied receipt failed to mark reported Effective model: state='{popup.ActiveStateText}', tone='{popup.ActiveTone}'");
            ApplyRuntimeModel(member3, null, ModelBasis.Unknown);
            states[(membership3, branch1)] = states[(membership3, branch1)] with { Receipt = null, AppliedReceipt = null };
            PumpTask(picker3.RefreshAsync());
            Drain();

            // Item 3 & Item 7:
            // - Unapplied draft keeps its compact "未应用" badge AND specific preview target on the left;
            // - Bottom redundant summary row ("PendingSummaryText") is removed while Reset/Apply buttons stay;
            // - Saved "待空闲" and "应用失败" states show ONLY the compact badge on the left (no trailing
            //   "已安排切换，好友完全空闲后生效" or failure detail text); right pane retains the single status/error.
            states[(membership2, branch1)] = states[(membership2, branch1)] with { ReceiverBusy = true };
            PumpTask(picker2.RefreshAsync());
            popup.SelectedMember = row2;
            picker2.SetDraftModel("openai", astra, "high");
            popup.Confirm = _ => Task.FromResult(true);
            Drain();
            Assert(chat.ModelPickerView!.FindName("PendingSummaryText") is null,
                "Item 7: redundant bottom PendingSummaryText was not removed");
            var memberList = (ListBox)chat.ModelPickerView.FindName("MemberList");
            var draftLeftTexts = Descendants<TextBlock>(memberList).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
            Assert(row2.EditBadgeText == "未应用" && row2.EditDetail.Contains(astra, StringComparison.Ordinal)
                && draftLeftTexts.Contains("未应用")
                && draftLeftTexts.Any(text => text.Contains(astra, StringComparison.Ordinal) && text.Contains("high", StringComparison.Ordinal)),
                "Item 7: unapplied draft lost its specific target preview on the left: " + string.Join(" | ", draftLeftTexts));

            var applyCountBefore = writes.Count;
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == applyCountBefore + 1 && !popup.IsApplyingAll && row2.HasSavedResult, "apply member2 override");
            Drain();
            var deferredLeftTexts = Descendants<TextBlock>(memberList).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
            var operationErrorText = (TextBlock)chat.ModelPickerView.FindName("OperationErrorText");
            Assert(row2.EditBadgeText == "待空闲" && string.IsNullOrEmpty(row2.EditDetail)
                && deferredLeftTexts.Contains("待空闲")
                && deferredLeftTexts.All(text => !text.Contains("已安排切换", StringComparison.Ordinal) && !text.Contains("空闲后生效", StringComparison.Ordinal)),
                "Item 7: left rail still rendered redundant deferred detail text after 待空闲: " + string.Join(" | ", deferredLeftTexts));
            Assert(chat.ModelPickerView.FindName("StateStatusText") is null
                && operationErrorText is not null && !operationErrorText.IsVisible && !popup.HasOperationError
                && popup.ActiveStateText == "已安排切换，好友完全空闲后生效",
                "Deferred non-failure state should not restore the removed status row or show an operation error");

            states[(membership2, branch1)] = states[(membership2, branch1)] with
            {
                ReceiverBusy = false,
                Receipt = new RouteModelReceipt
                {
                    ProjectId = project, MembershipId = membership2, RouteRevision = states[(membership2, branch1)].RouteRevision,
                    State = "failed", ErrorCode = "native_rejected", Provider = "openai", ModelId = astra, ReasoningEffort = "high"
                }
            };
            PumpTask(picker2.RefreshAsync());
            popup.SelectedMember = row2;
            Drain();
            var leftTexts = Descendants<TextBlock>(memberList).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
            Assert(row2.EditBadgeText == "应用失败" && string.IsNullOrEmpty(row2.EditDetail)
                && leftTexts.Contains("应用失败")
                && leftTexts.All(text => !text.Contains("原生会话拒绝了选择", StringComparison.Ordinal) && !text.Contains("应用失败：", StringComparison.Ordinal)),
                "left rail still rendered duplicate failure detail or lost badge: " + string.Join(" | ", leftTexts));
            Drain();
            Assert(operationErrorText is not null && operationErrorText.IsVisible
                && popup.OperationErrorText == "应用失败：原生会话拒绝了选择"
                && operationErrorText.Text == popup.OperationErrorText,
                $"Apply operation failure was not reported beside the Apply action: '{operationErrorText?.Text}'");

            // Item 6: Unstarted session saves per-friend & per-branch choices without prematurely showing "已生效";
            // after startup, actual running mismatch is clearly distinguishable and only confirmed match marks "已生效".
            writes.Clear();
            states[(membership1, branch1)] = MakeNativeDefaultState(project, membership1, branch1, agent1, connector1, catalog, sessionActive: false);
            states[(membership2, branch1)] = MakeNativeDefaultState(project, membership2, branch1, agent2, connector2, catalog, sessionActive: false);
            PumpTask(picker1.RefreshAsync());
            PumpTask(picker2.RefreshAsync());
            Drain();

            // Unstarted branch1 with NativeDefault must neither pretend to be applied nor guess catalog[0].
            popup.SelectedMember = row1;
            Drain();
            Assert(popup.ActiveStateText == "会话尚未启动" && popup.ActiveTone == "idle"
                && popup.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsHighlighted && !m.IsApplied),
                $"unstarted NativeDefault guessed a highlight or claimed applied: state='{popup.ActiveStateText}', tone='{popup.ActiveTone}'");

            // The model RPC can report an inactive route while the branch retains evidence of this generation.
            using var branchEvidence = new ConversationBranchesViewModel(gateway, project, group);
            branchEvidence.ApplyProject(branch1, 1);
            WaitForCondition(() => branchEvidence.HasSessionSnapshot, "branch session evidence");
            picker1.SetBranchSessionStatus(branchEvidence.ModelSessionStatus(branch1, membership1));
            Drain();
            Assert(row1.AccessibleName.Contains(Loc.T("Chat.0353"), StringComparison.Ordinal)
                && popup.ActiveStateText == Loc.T("Chat.0353")
                && picker1.SessionInactive && popup.ActiveTone == "idle"
                && popup.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsApplied) && writes.IsEmpty,
                "an open session with missing runtime status appeared unstarted or changed model operation state");
            picker1.SetBranchSessionStatus(branchEvidence.ModelSessionStatus(branch2, membership1));
            Drain();
            Assert(popup.ActiveStateText == Loc.T("Chat.0452")
                && chat.ModelPickerView.FindName("StateStatusText") is null,
                "the previous session's evidence leaked into an empty route or restored the removed status row");

            // A receiver-default cache is separate from this branch's runtime report.
            // It previews the default even before the session exists, but never claims applied.
            var cached = new ReceiverNativeModelDefault { ModelId = astra, Provider = "openai", ReasoningEffort = "high" };
            states[(membership1, branch1)] = states[(membership1, branch1)] with { Catalog = catalog with { NativeDefault = cached } };
            PumpTask(picker1.RefreshAsync());
            Drain();
            Assert(row1.Subtitle.Contains(astra, StringComparison.Ordinal) && row1.Subtitle.Contains("默认", StringComparison.Ordinal)
                && popup.ActiveStateText == "会话尚未启动" && popup.ActiveTone == "idle"
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == astra) is { IsHighlighted: true, IsApplied: false, IsSelected: false }
                && popup.EffortSteps.Single(e => e.IsCurrent).Value == "high" && !popup.CanApply && writes.IsEmpty,
                "unstarted session did not preview the cached receiver default, or treated it as an applied override");
            states[(membership1, branch1)] = states[(membership1, branch1)] with
            { Catalog = catalog with { NativeDefault = cached with { ModelId = sol, ReasoningEffort = "low" } } };
            PumpTask(picker1.RefreshAsync());
            Drain();
            Assert(popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol).IsHighlighted
                && popup.EffortSteps.Single(e => e.IsCurrent).Value == "low" && !popup.CanApply,
                "new receiver default did not update the cache preview");
            states[(membership1, branch1)] = states[(membership1, branch1)] with { Supported = false, Online = false };
            PumpTask(picker1.RefreshAsync());
            Drain();
            Assert(row1.Subtitle.Contains(sol, StringComparison.Ordinal) && row1.Subtitle.Contains("离线", StringComparison.Ordinal)
                && !popup.CanApply && !popup.CanPickEffort, "offline receiver did not retain its known default preview");
            states[(membership1, branch1)] = states[(membership1, branch1)] with { Catalog = catalog, Supported = true, Online = true };
            PumpTask(picker1.RefreshAsync());

            // Save different non-default models per friend on unstarted branch1.
            popup.SelectedMember = row1;
            picker1.SetDraftModel("openai", sol, "high");
            popup.SelectedMember = row2;
            picker2.SetDraftModel("openai", astra, "low");
            Drain();
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 2 && !popup.IsApplyingAll,
                "save unstarted branch1 per-friend overrides");
            chat.CloseModelPickerPopup(restoreFocus: false);
            Drain();

            popup = chat.OpenModelPickerPopup(member1)!;
            Drain();
            row1 = popup.Members[0];
            row2 = popup.Members[1];
            Assert(popup.ActiveStateText == "已保存，将在会话启动时使用" && popup.ActiveTone == "idle"
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol) is { IsHighlighted: true, IsApplied: false }
                && popup.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsApplied),
                $"unstarted branch1 prematurely marked model as applied or failed to highlight saved choice: state='{popup.ActiveStateText}', tone='{popup.ActiveTone}'");
            Assert(picker1.Settings?.Effective.ModelId == sol && picker1.Settings.Effective.ReasoningEffort == "high"
                && picker2.Settings?.Effective.ModelId == astra && picker2.Settings.Effective.ReasoningEffort == "low",
                "per-friend unstarted overrides on branch1 were not preserved");

            // Switch to unstarted branch2, save DIFFERENT choices per friend, then switch back to branch1 to prove isolation.
            picker1.SetBranch(branch2); picker2.SetBranch(branch2);
            PumpTask(picker1.RefreshAsync()); PumpTask(picker2.RefreshAsync());
            Drain();
            picker1.SetDraftModel("openai", astra, "low");
            picker2.SetDraftModel("openai", sol, "high");
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => writes.Count == 4 && !popup.IsApplyingAll,
                "save unstarted branch2 per-friend overrides");
            chat.CloseModelPickerPopup(restoreFocus: false);
            Drain();
            Assert(picker1.Settings?.Effective.ModelId == astra && picker2.Settings?.Effective.ModelId == sol,
                "branch2 overrides did not save independently");

            picker1.SetBranch(branch1); picker2.SetBranch(branch1);
            PumpTask(picker1.RefreshAsync()); PumpTask(picker2.RefreshAsync());
            Drain();
            Assert(picker1.Settings?.Effective.ModelId == sol && picker1.Settings.Effective.ReasoningEffort == "high"
                && picker2.Settings?.Effective.ModelId == astra && picker2.Settings.Effective.ReasoningEffort == "low",
                "switching back to branch1 lost its saved per-friend overrides");

            // Start branch1: Friend 1 is configured for sol (and saved in-window!), but receiver actually runs astra (mismatch!).
            // Neither the right status NOR the left saved badge may turn green ("已生效") while actual Effective model disagrees.
            states[(membership1, branch1)] = states[(membership1, branch1)] with { SessionActive = true };
            PumpTask(picker1.RefreshAsync());
            popup = chat.OpenModelPickerPopup(member1)!;
            Drain();
            row1 = popup.Members[0];
            popup.SelectedMember = row1;
            picker1.SetDraftModel("openai", sol, "low");
            Drain();
            popup.ApplyCommand.Execute(null);
            WaitForCondition(() => !popup.IsApplyingAll && row1.HasSavedResult, "save override before mismatch receipt");
            states[(membership1, branch1)] = states[(membership1, branch1)] with
            {
                SessionActive = true,
                Receipt = new RouteModelReceipt
                {
                    ProjectId = project, MembershipId = membership1, RouteRevision = states[(membership1, branch1)].RouteRevision,
                    State = "applied", Provider = "openai", ModelId = sol, ReasoningEffort = "low"
                },
                AppliedReceipt = new RouteModelReceipt
                {
                    ProjectId = project, MembershipId = membership1, RouteRevision = states[(membership1, branch1)].RouteRevision,
                    State = "applied", Provider = "openai", ModelId = sol, ReasoningEffort = "low"
                }
            };
            ApplyRuntimeModel(member1, astra, ModelBasis.Effective);
            PumpTask(picker1.RefreshAsync());
            Drain();
            Assert(row1.Subtitle.Contains(astra, StringComparison.Ordinal) && row1.Subtitle.Contains(sol, StringComparison.Ordinal)
                && row1.EditBadgeText == "运行不一致" && row1.EditBadgeTone == "fail"
                && popup.ActiveTone == "fail"
                && popup.ActiveStateText.Contains(sol, StringComparison.Ordinal)
                && popup.ActiveStateText.Contains(astra, StringComparison.Ordinal)
                && !popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol).IsApplied
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == astra).IsApplied,
                $"runtime mismatch was not clearly surfaced: subtitle='{row1.Subtitle}', badge='{row1.EditBadgeText}/{row1.EditBadgeTone}', tone='{popup.ActiveTone}', state='{popup.ActiveStateText}'");

            // Once receiver actually switches to sol (Effective), both right state and left badge resolve cleanly to "已生效".
            ApplyRuntimeModel(member1, sol, ModelBasis.Effective);
            Drain();
            Assert(popup.ActiveStateText == "已生效" && popup.ActiveTone == "ok"
                && row1.EditBadgeText == "已生效" && row1.EditBadgeTone == "ok"
                && row1.Subtitle == $"openai · {sol}"
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == sol).IsApplied
                && !popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.ModelId == astra).IsApplied,
                $"confirmed runtime match did not resolve mismatch: subtitle='{row1.Subtitle}', badge='{row1.EditBadgeText}/{row1.EditBadgeTone}', tone='{popup.ActiveTone}', state='{popup.ActiveStateText}'");

            // Unstarted branch2 must NEVER leak branch1's live runtime model into Subtitle/ActiveStateText/IsApplied.
            picker1.SetBranch(branch2);
            PumpTask(picker1.RefreshAsync());
            Drain();
            Assert(popup.ActiveTone == "idle" && popup.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsApplied)
                && !popup.ActiveStateText.Contains(sol, StringComparison.Ordinal),
                $"unstarted branch2 leaked branch1 runtime: state='{popup.ActiveStateText}', tone='{popup.ActiveTone}'");

            chat.CloseModelPickerPopup(restoreFocus: false);
            Drain();

            // Item 10 regression: ModelButton, IconButton, and AccentButton never render a bottom-underline focus visual
            // on Esc / Tab / Shift+Tab; mouse-open + Esc keeps keyboard cue off, while Tab / Shift+Tab shows full outline.
            var modelButton = (Button)chat.FindName("ModelButton");
            var permButton = (Button)chat.FindName("SessionPermissionsButton");
            var sendButton = (Button)chat.FindName("SendButton");
            var observeFocusCue = typeof(FocusCue).GetMethod("Observe", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var hostSource = PresentationSource.FromVisual(host)!;

            // Simulate mouse click on ModelButton -> open picker -> press Esc -> FocusCue stays false (no focus underline).
            observeFocusCue.Invoke(FocusCue.Current, [new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent }]);
            Drain();
            var openedForEsc = chat.OpenModelPickerPopup(member1) ?? throw new InvalidOperationException("picker did not open for Esc focus check");
            Drain();
            var escView = chat.ModelPickerView!;
            observeFocusCue.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(escView) ?? hostSource, 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            PressEscape(escView, host);
            Drain();
            Assert(!chat.IsModelPickerOpen && !FocusCue.Current.IsKeyboardNavigation,
                "Item 10: mouse-opening model picker and pressing Esc turned on keyboard focus cue");

            // Simulate Tab / Shift+Tab keyboard navigation -> FocusVisualStyle on ModelButton, IconButton, AccentButton
            // must be full rounded outline borders (never Height=2 VerticalAlignment=Bottom underlines).
            observeFocusCue.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, hostSource, 0, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            Drain();
            Assert(FocusCue.Current.IsKeyboardNavigation, "Tab did not enable keyboard focus cue");
            foreach (var (label, btn) in new[] { ("ModelButton", modelButton), ("SessionPermissionsButton", permButton), ("SendButton", sendButton) })
            {
                var probe = new Control { Style = btn.FocusVisualStyle, Width = 40, Height = 36 };
                probe.ApplyTemplate();
                var border = (Border)VisualTreeHelper.GetChild(probe, 0);
                Assert(double.IsNaN(border.Height) && border.VerticalAlignment == VerticalAlignment.Stretch
                    && border.BorderThickness is { Left: > 0, Top: > 0, Right: > 0, Bottom: > 0 }
                    && Equals(border.Background, Brushes.Transparent),
                    $"Item 10: {label} still uses a bottom underline focus visual");
            }

            // Tab -> Shift+Tab traversal across buttons inside host keeps keyboard navigation clean.
            modelButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            modelButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            Drain();
        }
        finally
        {
            host.Close();
        }
        Console.WriteLine("PASS: model picker child reopen/focus, actual native model labels, no duplicate left failure detail, unstarted pending state, per-friend/per-branch retention, runtime mismatch distinction, and no bottom-underline focus cues");
    }

    private static RouteModelSettingsView MakeNativeDefaultState(
        Guid project, Guid membership, Guid branch, Guid agent, Guid connector, ReceiverModelCatalog catalog, bool sessionActive) => new()
    {
        ProjectId = project, MembershipId = membership, BranchId = branch, AgentId = agent, ConnectorId = connector,
        Supported = true, Online = true, SessionActive = sessionActive, RouteRevision = 0, Catalog = catalog,
        Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
    };

    private static RouteModelSettingsView MakeRouteState(
        Guid project, Guid membership, Guid branch, Guid agent, Guid connector, ReceiverModelCatalog catalog,
        string provider, string modelId, string effort, string? serviceTier, string receiptState, string? receiptTier) => new()
    {
        ProjectId = project, MembershipId = membership, BranchId = branch, AgentId = agent, ConnectorId = connector,
        Supported = true, Online = true, RouteRevision = 0, Catalog = catalog,
        Effective = new RouteModelEffectiveSelection
        {
            Source = RouteModelSources.Connector, Provider = provider, ModelId = modelId, ReasoningEffort = effort, ServiceTier = serviceTier
        },
        Receipt = new RouteModelReceipt
        {
            ProjectId = project, MembershipId = membership, RouteRevision = 0, State = receiptState,
            Provider = provider, ModelId = modelId, ReasoningEffort = effort, ServiceTier = receiptTier
        },
        AppliedReceipt = receiptState == "applied" ? new RouteModelReceipt
        {
            ProjectId = project, MembershipId = membership, RouteRevision = 0, State = "applied",
            Provider = provider, ModelId = modelId, ReasoningEffort = effort, ServiceTier = receiptTier
        } : null
    };

    private static void PumpTask(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static void WaitForCondition(Func<bool> predicate, string label)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(15);
        }
        Assert(predicate(), "Timed out waiting for " + label);
    }

    private static void CheckWindowHostAndChatIntegration()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        const string astra = "gpt-6.2-astra";
        const string sol = "gpt-6.2-sol";
        var project = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var connector = Guid.NewGuid();
        var catalog = new ReceiverModelCatalog
        {
            Version = "popup-host",
            SpeedBilling = "chatgpt",
            Models =
            [
                new ReceiverModelOption
                {
                    Provider = "openai", ModelId = astra, ReasoningEfforts = ["low", "medium", "high"],
                    ServiceTiers = [ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast], DefaultServiceTier = ModelServiceTiers.Standard
                },
                new ReceiverModelOption
                {
                    Provider = "openai", ModelId = sol, ReasoningEfforts = ["low", "medium", "high"],
                    ServiceTiers = [ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast], DefaultServiceTier = ModelServiceTiers.Standard
                }
            ]
        };
        var writes = new ConcurrentQueue<RequestRouteModelOverrideCommand>();
        TaskCompletionSource? finishApply = null;
        var state = MakeRouteState(project, membership, branch, agent, connector, catalog,
            "openai", astra, "medium", null, "applied", ModelServiceTiers.Standard);
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetRouteModelSettingsAsync)) return Task.FromResult(state);
                if (method.Name != nameof(IAdminService.RequestRouteModelOverrideAsync)) throw new NotSupportedException(method.Name);
                var command = (RequestRouteModelOverrideCommand)args![1]!;
                writes.Enqueue(command);
                var nextRev = state.RouteRevision + 1;
                var nextReceipt = new RouteModelReceipt
                {
                    ProjectId = project, MembershipId = membership, RouteRevision = nextRev, State = "deferred",
                    Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort,
                    ServiceTier = command.ServiceTier
                };
                state = state with
                {
                    RouteRevision = nextRev,
                    Override = new RouteModelOverrideView
                    {
                        ProjectId = project, MembershipId = membership, BranchId = branch, Revision = nextRev,
                        Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort,
                        ServiceTier = command.ServiceTier
                    },
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = RouteModelSources.Override, Provider = command.Provider, ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                    },
                    Receipt = nextReceipt
                };
                var response = new CommandResult<RouteModelSettingsView>
                {
                    Data = state, RequestId = "popup-host", CommandId = Guid.NewGuid()
                };
                return finishApply is { } gate
                    ? gate.Task.ContinueWith(_ => response, TaskScheduler.Default)
                    : Task.FromResult(response);
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        using var picker = new RouteModelPickerViewModel(gateway, project);
        picker.SetBranch(branch);
        picker.SetRoute(membership);
        PumpTask(picker.RefreshAsync());
        var friend = new MemberViewModel("Codex", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agent, MembershipId = membership
        };
        friend.UpdateConnection(1, DateTimeOffset.UtcNow, true);
        var group = new GroupViewModel("模型 Popup 宿主测试", "私聊", [Colors.CadetBlue, Colors.SteelBlue], [friend], new NullChannel())
        {
            ProjectId = project, IsDirect = true, DirectAgentId = agent
        };
        group.SetModelPicker(picker);
        var linkMessage = new MessageItemViewModel(friend,
            "打开 Popup 后点击正文 [示例链接](https://example.test/popup-link) 以及普通文字。", DateTimeOffset.UtcNow)
        {
            MessageId = Guid.NewGuid()
        };
        group.Append(linkMessage);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var hostWindow = new Window
        {
            Content = chat,
            Width = 900,
            Height = 640,
            ShowInTaskbar = false,
            Title = "Synthetic chat host for model picker popup"
        };
        hostWindow.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        var otherWindow = new Window
        {
            Width = 220, Height = 120, Left = 24, Top = 24, ShowInTaskbar = false, Title = "Synthetic focus target"
        };
        var previousConfirmPresent = ConfirmWindow.Present;
        hostWindow.Show();
        try
        {
            hostWindow.Activate();
            Drain();
            var modelButton = (Button)chat.FindName("ModelButton");
            Assert(modelButton.IsVisible, "model button was not visible for the popup entry test");

            // 1. Existing ModelButton entry opens an in-chat popup anchored above the composer.
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            var popup = chat.FindName("ModelPickerPopup") as Popup
                ?? throw new InvalidOperationException("ModelPickerPopup element missing");
            var view = chat.ModelPickerView ?? throw new InvalidOperationException("model picker popup view missing");
            var popupModel = chat.ModelPickerPopupModel ?? throw new InvalidOperationException("model picker popup model missing");
            Assert(chat.IsModelPickerOpen && popup.IsOpen && ReferenceEquals(popup.Child, view)
                && ReferenceEquals(popup.PlacementTarget, modelButton) && !view.FillsHost
                && popup.AllowsTransparency && !popup.StaysOpen,
                "ModelButton did not open the model picker as an anchored in-chat popup");
            Assert(view.FindName("MinimizeButton") is Button { IsVisible: false },
                "popup host still exposed the old minimize window button");
            Assert(view.FindName("ApplyButton") is Button { Content: "应用" }, "ApplyButton missing");
            Assert(view.FindName("PaneSplitter") is GridSplitter, "PaneSplitter missing");
            // 弹窗模式不再有顶部标题行：整行收起，双栏主体从卡片顶部直接开始。
            var popupHeader = (FrameworkElement)view.FindName("PickerHeader");
            var bodyTop = ((FrameworkElement)view.FindName("SplitBody")).TranslatePoint(new Point(0, 0), view.PopupCard).Y;
            Assert(!popupHeader.IsVisible && view.FindName("HeaderTitleText") is null && bodyTop <= 1.5,
                $"popup still shows the removed top title row (header visible={popupHeader.IsVisible}, body top={bodyTop:0.##})");

            view.UpdateLayout();
            Drain();
            var card = view.PopupCard;
            var cardOrigin = card.PointToScreen(new Point(0, 0));
            var hostOrigin = hostWindow.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(card);
            var cardLeft = (cardOrigin.X - hostOrigin.X) / dpi.DpiScaleX;
            var cardTop = (cardOrigin.Y - hostOrigin.Y) / dpi.DpiScaleY;
            Assert(card.ActualWidth <= hostWindow.ActualWidth && card.ActualHeight <= hostWindow.ActualHeight
                && cardLeft >= -1 && cardTop >= -1
                && cardLeft + card.ActualWidth <= hostWindow.ActualWidth + 1
                && cardTop + card.ActualHeight <= hostWindow.ActualHeight + 1,
                $"model popup escaped host bounds (card={cardLeft:0.#},{cardTop:0.#} {card.ActualWidth:0.#}x{card.ActualHeight:0.#}, " +
                $"host={hostWindow.ActualWidth:0.#}x{hostWindow.ActualHeight:0.#})");

            // 2. Existing search filters the model catalog.
            var searchBox = (TextBox)view.FindName("SearchBox");
            searchBox.Text = "sol";
            Drain();
            Assert(popupModel.ProviderGroups.SelectMany(g => g.Models).All(m => m.ModelId == sol)
                && popupModel.ProviderGroups.SelectMany(g => g.Models).Any(m => m.ModelId == sol),
                "model popup search did not filter the catalog");
            searchBox.Text = string.Empty;
            Drain();

            // 2b. Mouse presses inside the popup (search box, friend row, model choice, effort step) keep it open.
            Assert(view.FindName("CloseButton") is null, "model picker still shows the removed top-right close button");
            PressMouseInside(searchBox, "search box");
            var memberListControl = (ListBox)view.FindName("MemberList");
            var friendRow = Descendants<ListBoxItem>(memberListControl).FirstOrDefault()
                ?? throw new InvalidOperationException("friend row missing from model popup");
            PressMouseInside(friendRow, "friend row");
            var providerListControl = (DependencyObject)view.FindName("ProviderGroupsList");
            var modelChoice = Descendants<Button>(providerListControl).FirstOrDefault()
                ?? throw new InvalidOperationException("model choice missing from model popup");
            PressMouseInside(modelChoice, "model choice");
            var effortListControl = (DependencyObject)view.FindName("EffortStepsList");
            var effortChoice = Descendants<Button>(effortListControl).FirstOrDefault()
                ?? throw new InvalidOperationException("effort step missing from model popup");
            PressMouseInside(effortChoice, "effort step");

            void PressMouseInside(UIElement target, string label)
            {
                target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent
                });
                Drain();
                Assert(chat.IsModelPickerOpen && popup.IsOpen && chat.ModelPickerView is not null,
                    $"mouse press inside the popup ({label}) closed it");
            }

            // 3. Esc closes and disposes the popup, discarding unapplied drafts.
            picker.SetDraftModel("openai", sol, "high");
            Drain();
            PressEscape(view, hostWindow);
            Drain();
            Assert(!chat.IsModelPickerOpen && !popup.IsOpen && chat.ModelPickerView is null
                && chat.ModelPickerPopupModel is null && !picker.HasDraft,
                "Esc did not close and dispose the popup or discard its draft");

            // 4. Mouse press outside the popup closes it.
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(chat.IsModelPickerOpen, "popup did not reopen before outside click check");
            hostWindow.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent
            });
            Drain();
            Assert(!chat.IsModelPickerOpen && chat.ModelPickerPopupModel is null,
                "mouse click outside the popup did not close it");

            // 4b. Clicking body text or a markdown link (Run/Hyperlink original source) closes the popup
            //     without throwing or swallowing the normal body click.
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(chat.IsModelPickerOpen, "popup did not reopen before body link click check");
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var messageList = history.ActiveList!;
            messageList.ScrollIntoView(linkMessage);
            messageList.UpdateLayout();
            Drain();
            var messageRow = messageList.ItemContainerGenerator.ContainerFromItem(linkMessage) as DependencyObject
                ?? throw new InvalidOperationException("friend message row was not realized for popup link check");
            var body = Descendants<SelectableMessage>(messageRow).First(item => item.Name == "BodyText");
            Hyperlink? hyperlink = null;
            WaitForCondition(() => (hyperlink = FindFirstHyperlink(body.Document)) is not null, "message hyperlink render");
            var linkRun = FindFirstRun(hyperlink!.Inlines)
                ?? throw new InvalidOperationException("message hyperlink has no Run");
            Assert(!ModelPickerPopupHost.IsWithin(modelButton, hyperlink)
                && !ModelPickerPopupHost.IsWithin(modelButton, linkRun),
                "IsWithin reported a body link/Run as inside the model button");
            Assert(ModelPickerPopupHost.IsWithin(body, hyperlink) && ModelPickerPopupHost.IsWithin(body, linkRun),
                "IsWithin content-tree walk did not reach the message body host");
            var bodyClicks = 0;
            body.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => bodyClicks++), true);
            var linkClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            hyperlink.RaiseEvent(linkClick);
            Drain();
            Assert(!chat.IsModelPickerOpen && chat.ModelPickerView is null && chat.ModelPickerPopupModel is null,
                "clicking a body hyperlink did not close the model popup");
            Assert(bodyClicks == 1 && !linkClick.Handled,
                $"body link click did not continue normally after closing the popup (seen={bodyClicks}, handled={linkClick.Handled})");

            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(chat.IsModelPickerOpen, "popup did not reopen before plain Run click check");
            var plainRun = body.Document.Blocks.OfType<Paragraph>().First().Inlines.OfType<Run>()
                .FirstOrDefault(run => !string.IsNullOrEmpty(run.Text))
                ?? throw new InvalidOperationException("message body has no plain Run");
            var plainClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            plainRun.RaiseEvent(plainClick);
            Drain();
            Assert(!chat.IsModelPickerOpen && bodyClicks == 2 && !plainClick.Handled,
                $"clicking a plain body Run did not close the popup or continue normally (seen={bodyClicks}, handled={plainClick.Handled})");

            // 5. Host deactivation closes the popup.
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(chat.IsModelPickerOpen, "popup did not reopen before deactivation check");
            otherWindow.Show();
            Drain();
            otherWindow.Activate();
            WaitForCondition(() => !chat.IsModelPickerOpen, "host deactivation closes the model popup");
            Assert(chat.ModelPickerView is null && chat.ModelPickerPopupModel is null,
                "host deactivation left the model picker popup open");
            otherWindow.Hide();
            Drain();
            hostWindow.Activate();
            Drain();

            // 6. Click Apply then immediately switch to another window: popup closes, submitted request finishes.
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(chat.IsModelPickerOpen, "popup did not reopen before apply-while-switching check");
            picker.SetDraftModel("openai", sol, "high");
            picker.SetDraftServiceTier(ModelServiceTiers.Fast);
            Drain();
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyButton = (Button)chat.ModelPickerView!.FindName("ApplyButton");
            ((IInvokeProvider)new ButtonAutomationPeer(applyButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitForCondition(() => writes.Count == 1 && picker.IsSubmitting && chat.IsModelPickerOpen,
                "Apply submitted while popup stayed open");
            otherWindow.Show();
            Drain();
            otherWindow.Activate();
            WaitForCondition(() => !chat.IsModelPickerOpen, "switching windows after Apply closes the model popup");
            Assert(chat.ModelPickerView is null && chat.ModelPickerPopupModel is null && picker.IsSubmitting,
                "closing popup during submit lost the in-flight picker state or still reported it open");
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => !picker.IsSubmitting && writes.Count == 1,
                "submitted Apply finished after the popup closed");
            Drain();
            Assert(picker.Settings!.Effective.ModelId == sol && picker.Settings.Effective.ReasoningEffort == "high"
                && picker.Settings.Effective.ServiceTier == ModelServiceTiers.Fast && !picker.HasDraft,
                $"Apply result was not saved after popup closed on window switch (model={picker.Settings?.Effective.ModelId}, " +
                $"effort={picker.Settings?.Effective.ReasoningEffort}, tier={picker.Settings?.Effective.ServiceTier}, " +
                $"draft={picker.HasDraft}, draftModel={picker.DraftModelId}, draftEffort={picker.DraftEffort})");
            otherWindow.Hide();
            Drain();
            hostWindow.Activate();
            Drain();

            // Reopening after an in-flight close still presents a fresh usable popup.
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(chat.IsModelPickerOpen && chat.ModelPickerPopupModel is not null
                && ReferenceEquals(chat.ModelPickerPopupModel.SelectedMember?.Picker, picker)
                && !chat.ModelPickerPopupModel.HasDraft,
                "model popup did not reopen cleanly after deferred disposal");
            PressEscape(chat.ModelPickerView!, hostWindow);
            Drain();

            // 7. Busy confirmation dialog deactivation does not close the popup; confirmation still works.
            state = state with { SessionActive = true, ReceiverBusy = true };
            PumpTask(picker.RefreshAsync());
            Drain();
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            popupModel = chat.ModelPickerPopupModel!;
            picker.SetDraftModel("openai", astra, "low");
            Drain();
            var confirmCalls = 0;
            ConfirmWindow.Present = dialog =>
            {
                confirmCalls++;
                otherWindow.Show();
                otherWindow.Activate();
                Drain();
                Assert(chat.IsModelPickerOpen, "confirmation dialog host deactivation closed the model popup");
                return true;
            };
            popupModel.ApplyCommand.Execute(null);
            WaitForCondition(() => confirmCalls == 1 && writes.Count == 2 && !picker.IsSubmitting && !popupModel.IsApplyingAll,
                "busy confirmation apply with popup open");
            Drain();
            Assert(chat.IsModelPickerOpen && popupModel.ActiveStateText == "已安排切换，好友完全空闲后生效"
                && picker.Settings!.Effective.ModelId == astra,
                "confirmation dialog was not operable or its busy apply did not finish");
            otherWindow.Hide();
            Drain();
            hostWindow.Activate();
            Drain();
            PressEscape(chat.ModelPickerView!, hostWindow);
            Drain();
        }
        finally
        {
            ConfirmWindow.Present = previousConfirmPresent;
            otherWindow.Close();
            hostWindow.Close();
        }
    }

    private static void CheckWindowSizePersistenceAndScreenClamp()
    {
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"hh-model-popup-size-{Guid.NewGuid():N}");
        var previousStore = ShellLayoutStore.Shared;
        var friend = new MemberViewModel("哈基米", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid()
        };
        var group = new GroupViewModel("窗口大小记忆测试群", "私聊", [Colors.CadetBlue, Colors.SteelBlue], [friend], new NullChannel())
        {
            ProjectId = Guid.NewGuid(), IsDirect = true, DirectAgentId = friend.AgentId
        };
        var surface = new Grid();
        var anchor = new Button
        {
            Content = "模型", Width = 80, Height = 28, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(20, 0, 0, 12)
        };
        surface.Children.Add(anchor);
        var hostWindow = new Window
        {
            Content = surface,
            Width = 960,
            Height = 680,
            ShowInTaskbar = false,
            ShowActivated = false,
            Title = "Synthetic host for model popup bounds"
        };
        hostWindow.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        hostWindow.Show();
        try
        {
            Drain();
            var store = new ShellLayoutStore(tempDir);
            ShellLayoutStore.Shared = store;
            var popup = new Popup { AllowsTransparency = true, PopupAnimation = PopupAnimation.None, Placement = PlacementMode.Custom, StaysOpen = false };
            var view = new ModelPickerPopupView();
            popup.Child = view;
            var host = new ModelPickerPopupHost(popup, view, store);
            try
            {
                // 1. Open adapts the card to the host and persists the splitter width.
                host.Open(hostWindow, group, anchor);
                Drain();
                view.UpdateLayout();
                Drain();
                Assert(host.IsOpen && Math.Abs(view.LeftPaneWidth - 240) < 2,
                    $"Initial popup left pane width wrong ({view.LeftPaneWidth:0.#})");
                Assert(view.PopupCard.ActualWidth <= 641 && view.PopupCard.ActualWidth <= hostWindow.ActualWidth
                    && view.PopupCard.ActualHeight <= hostWindow.ActualHeight && view.RightPaneWidth >= 250,
                    $"Popup did not fit the host window ({view.PopupCard.ActualWidth:0.#}x{view.PopupCard.ActualHeight:0.#})");
                view.CommitLeftColumnWidth(340);
                Drain();
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Assert(new ShellLayoutStore(tempDir).ModelPickerLeftWidth is { } dragSaved && Math.Abs(dragSaved - 340) < 1,
                    $"Popup splitter width was not persisted ({new ShellLayoutStore(tempDir).ModelPickerLeftWidth})");
                host.Close(restoreFocus: false);
                Drain();

                // 2. Reopen restores the remembered splitter width.
                host.Open(hostWindow, group, anchor);
                Drain();
                view.UpdateLayout();
                Drain();
                Assert(Math.Abs(view.LeftPaneWidth - 340) < 2,
                    $"Reopened popup did not restore saved splitter width ({view.LeftPaneWidth:0.#})");
                host.Close(restoreFocus: false);
                Drain();

                // 3. A narrow host clamps the popup while keeping the saved preference.
                hostWindow.Width = 468;
                hostWindow.Height = 420;
                Drain();
                hostWindow.UpdateLayout();
                Drain();
                host.Open(hostWindow, group, anchor);
                Drain();
                view.UpdateLayout();
                Drain();
                var searchBox = (FrameworkElement)view.FindName("SearchBox");
                Assert(view.PopupCard.ActualWidth <= hostWindow.ActualWidth && view.PopupCard.ActualHeight <= hostWindow.ActualHeight
                    && view.RightPaneWidth >= 250 && view.LeftPaneWidth <= 210 && searchBox.ActualWidth >= 120,
                    $"Narrow host collapsed popup readability (card={view.PopupCard.ActualWidth:0.#}x{view.PopupCard.ActualHeight:0.#}, " +
                    $"left={view.LeftPaneWidth:0.#}, right={view.RightPaneWidth:0.#}, search={searchBox.ActualWidth:0.#}, " +
                    $"host={hostWindow.ActualWidth:0.#}x{hostWindow.ActualHeight:0.#}, cardWidth={view.PopupCard.Width:0.#})");
                Assert(Math.Abs(view.PreferredLeftPaneWidth - 340) < 1,
                    "Narrow host clobbered the preferred left pane width");
                host.Close(restoreFocus: false);
                Drain();

                // 4. A fresh store/process restores the saved preference on a normal host.
                hostWindow.Width = 960;
                hostWindow.Height = 680;
                Drain();
                hostWindow.UpdateLayout();
                Drain();
                var restartedStore = new ShellLayoutStore(tempDir);
                ShellLayoutStore.Shared = restartedStore;
                var popup2 = new Popup { AllowsTransparency = true, PopupAnimation = PopupAnimation.None, Placement = PlacementMode.Custom, StaysOpen = false };
                var view2 = new ModelPickerPopupView();
                popup2.Child = view2;
                var host2 = new ModelPickerPopupHost(popup2, view2, restartedStore);
                try
                {
                    host2.Open(hostWindow, group, anchor);
                    Drain();
                    view2.UpdateLayout();
                    Drain();
                    Assert(view2.PopupCard.ActualWidth <= 641 && Math.Abs(view2.LeftPaneWidth - 340) < 2,
                        $"Restarted popup did not restore preferred width ({view2.LeftPaneWidth:0.#})");
                }
                finally
                {
                    host2.Close(restoreFocus: false);
                    host2.Dispose();
                    Drain();
                }

                // 5. Dragging past the right limit clamps without wrapping back, persists on release, and reopens.
                host.Open(hostWindow, group, anchor);
                Drain();
                view.UpdateLayout();
                Drain();
                view.CommitLeftColumnWidth(285);
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                host.Close(restoreFocus: false);
                Drain();

                host.Open(hostWindow, group, anchor);
                Drain();
                view.UpdateLayout();
                Drain();
                Assert(Math.Abs(view.LeftPaneWidth - 285) < 2,
                    $"Dragged-width fixture did not start at 285 DIP ({view.LeftPaneWidth:0.#})");
                var dragSteps = new List<double>();
                DragSplitter(view, 5, 22, dragSteps.Add);
                var draggedWidth = view.LeftPaneWidth;
                Assert(dragSteps.Count == 22
                    && !dragSteps.Zip(dragSteps.Skip(1)).Any(pair => pair.Second < pair.First - 0.5),
                    "Dragging past the right limit wrapped the left pane width backwards while dragging: "
                    + string.Join(", ", dragSteps.Select(width => width.ToString("0.#"))));
                Assert(draggedWidth >= 370 && draggedWidth <= 380 && view.RightPaneWidth >= 259.5,
                    $"Dragging past the right limit did not stop at the allowed right edge (left={draggedWidth:0.#}, right={view.RightPaneWidth:0.#})");
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Assert(new ShellLayoutStore(tempDir).ModelPickerLeftWidth is { } dragSavedWidth
                    && Math.Abs(dragSavedWidth - draggedWidth) < 1,
                    $"Dragging past the right limit did not persist the released width ({new ShellLayoutStore(tempDir).ModelPickerLeftWidth}, released={draggedWidth:0.#})");
                host.Close(restoreFocus: false);
                Drain();

                host.Open(hostWindow, group, anchor);
                Drain();
                view.UpdateLayout();
                Drain();
                Assert(Math.Abs(view.LeftPaneWidth - draggedWidth) < 1.5 && view.RightPaneWidth >= 259.5,
                    $"Reopening after dragging past the right limit did not keep {draggedWidth:0.#} DIP (left={view.LeftPaneWidth:0.#}, right={view.RightPaneWidth:0.#})");
                host.Close(restoreFocus: false);
                Drain();
            }
            finally
            {
                host.Dispose();
            }
        }
        finally
        {
            ShellLayoutStore.Shared = previousStore;
            hostWindow.Close();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckViewLayoutScrollingSplitterAndEffortRail(string? screenshots)
    {
        var fixture = new SyntheticPickerViewModel();
        var view = new ModelPickerPopupView { FillsHost = true, DataContext = fixture };
        var window = new Window
        {
            Content = view,
            Title = "模型与思考级别",
            Width = 640,
            Height = 500,
            MinWidth = 460,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 120,
            Top = 100,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        window.Style = (Style)Application.Current.FindResource("MemberPanelWindow");
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            // 1. Header has no session title, footer has ApplyButton and no FollowFriendButton, and no duplicate right effort text.
            var header = (FrameworkElement)view.FindName("PickerHeader");
            Assert(header is Border { Background: not null }, "PickerHeader must have a hit-testable background for DragMove");
            Assert(view.FindName("HeaderTitleText") is null
                && !Descendants<TextBlock>(header).Any(tb => tb.IsVisible && tb.Text.Contains("模型与思考级别", StringComparison.Ordinal)),
                "the picker title row must be removed; the window drag strip keeps no title text");
            Assert(view.FindName("FollowFriendButton") is null, "FollowFriendButton must be removed");
            Assert(view.FindName("EffortValueText") is null, "Duplicate right-side EffortValueText must be removed");
            Assert(view.FindName("BranchScopeText") is null && view.FindName("SourceLabelText") is null,
                "Model picker scope badges (仅当前分支 / 仅此会话) must be removed");
            Assert(!Descendants<TextBlock>(header).Any(tb => tb.IsVisible && tb.Text is "仅当前分支" or "仅此会话"),
                "Model picker header still shows a branch/session scope label");
            Assert(view.FindName("StateStatusText") is null && view.FindName("StateStatusViewport") is null
                && view.FindName("DisabledReasonText") is null,
                "Status row under search must be removed");
            var searchFrame = (FrameworkElement)view.FindName("SearchBoxFrame");
            var refreshButton = (Button)view.FindName("RefreshCatalogButton");
            Assert(refreshButton is not null && ModelPickerPopupHost.IsWithin(searchFrame, refreshButton),
                "Catalog refresh button must be integrated into the search box");
            var effortHeaderRow = (FrameworkElement)view.FindName("EffortHeaderRow");
            var effortHeaderTexts = Descendants<TextBlock>(effortHeaderRow)
                .Select(tb => tb.Text)
                .ToArray();
            Assert(effortHeaderTexts.SequenceEqual(["中"]),
                "Effort header should show the current effort title (中) instead of generic 思考级别: " + string.Join(", ", effortHeaderTexts));
            var effortTitleText = (TextBlock)view.FindName("EffortHeaderTitleText");
            Assert(effortTitleText is not null
                && Equals(effortTitleText.Foreground, Application.Current.FindResource("Brush.Tier.2"))
                && Math.Abs(effortTitleText.Opacity - fixture.EffortTitleOpacity) < 0.01,
                "Current effort title did not use the medium tier colour");
            var speedButton = (Button)view.FindName("ModelSpeedButton");
            Assert(speedButton is not null && ModelPickerPopupHost.IsWithin((DependencyObject)view.FindName("EffortRailRow"), speedButton)
                && !ModelPickerPopupHost.IsWithin(effortHeaderRow, speedButton),
                "Lightning/speed control must sit beside the effort track, not in the title row");
            Assert(new[] { "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "none", "", null }
                    .Select(ModelPickerPopupViewModel.EffortTitleName)
                    .SequenceEqual(["极低", "低", "中", "高", "超高", "最高", "极限", "无", "默认", "无思考级别"]),
                "Current effort title did not map each supported tier to its concise localized name");
            var applyButton = (Button)view.FindName("ApplyButton");
            Assert(Equals(applyButton.Content, "应用全部") && !applyButton.IsEnabled, "Apply All should start disabled when draft matches applied");

            // 1b. Left rail friend row scale (~50% larger: avatar 42, name 18.5, model 16, chevron 18, row height >= 72).
            var memberList = (ListBox)view.FindName("MemberList");
            var firstFriendRow = Descendants<ListBoxItem>(memberList).First();
            var friendAvatar = Descendants<Avatar>(firstFriendRow).Single();
            var friendTexts = Descendants<TextBlock>(firstFriendRow).Where(tb => tb.Text == "Codex" || tb.Text == "gpt-6.2-sol").ToArray();
            var friendChevron = Descendants<HubIcon>(firstFriendRow).Single(icon => icon.Kind == "ChevronRight");
            Assert(Math.Abs(friendAvatar.Size - 42) < 0.5, $"Left rail avatar expected 42 DIP, got {friendAvatar.Size:0.#}");
            Assert(friendTexts.Single(tb => tb.Text == "Codex").FontSize >= 18 && friendTexts.Single(tb => tb.Text == "gpt-6.2-sol").FontSize >= 15.5,
                "Left rail friend name/model font sizes were not scaled up ~50%");
            Assert(Math.Abs(friendChevron.Width - 18) < 0.5 && Math.Abs(friendChevron.Height - 18) < 0.5,
                $"Left rail chevron expected 18x18, got {friendChevron.Width:0.#}x{friendChevron.Height:0.#}");
            Assert(firstFriendRow.ActualHeight >= 72, $"Left rail friend row height too compact ({firstFriendRow.ActualHeight:0.#})");

            // 2. Switching between 2-model friend, 30-model friend, and 3-model friend keeps window and left rail completely stable.
            var initialWidth = window.ActualWidth;
            var initialHeight = window.ActualHeight;
            var initialLeft = window.Left;
            var initialTop = window.Top;
            var catalogScroll = (ScrollViewer)view.FindName("CatalogScroll");
            double[] initialRowYs = CaptureMemberRowTops(memberList, window);
            Assert(initialRowYs.Length == 3, "Expected 3 friend rows in left pane");

            // Switch to friend with 30 models (大肥鱼).
            fixture.SelectedMember = fixture.Members[2];
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(Math.Abs(window.ActualWidth - initialWidth) < 0.5 && Math.Abs(window.ActualHeight - initialHeight) < 0.5
                && Math.Abs(window.Left - initialLeft) < 0.5 && Math.Abs(window.Top - initialTop) < 0.5,
                "Window geometry shifted when switching to a friend with 30 models");
            var afterLongListRowYs = CaptureMemberRowTops(memberList, window);
            for (var i = 0; i < initialRowYs.Length; i++)
            {
                Assert(Math.Abs(afterLongListRowYs[i] - initialRowYs[i]) < 0.5,
                    $"Left friend row {i} shifted Y from {initialRowYs[i]:0.#} to {afterLongListRowYs[i]:0.#}");
            }
            Assert(catalogScroll.ScrollableHeight > 120 && catalogScroll.ComputedVerticalScrollBarVisibility == Visibility.Visible,
                $"Long model list did not activate right-pane scrollbar (ScrollableHeight={catalogScroll.ScrollableHeight:0.#})");

            Save(window, screenshots, "model-picker-long-list.png");

            // Scroll down right pane, then switch to 哈基米 (3 models) -> right scroll resets, window & left pane stay fixed.
            catalogScroll.ScrollToVerticalOffset(180);
            Drain();
            Assert(catalogScroll.VerticalOffset > 100, "CatalogScroll did not scroll");

            fixture.SelectedMember = fixture.Members[1];
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(catalogScroll.VerticalOffset == 0, "CatalogScroll did not reset to top on friend switch");
            Assert(Math.Abs(window.ActualHeight - initialHeight) < 0.5, "Window height changed when switching back to short model list");
            var afterShortListRowYs = CaptureMemberRowTops(memberList, window);
            for (var i = 0; i < initialRowYs.Length; i++)
            {
                Assert(Math.Abs(afterShortListRowYs[i] - initialRowYs[i]) < 0.5,
                    $"Left friend row {i} shifted after switching back");
            }

            // 3. Effort rail: pure English low -> ultra, single-selection highlight ONLY, smooth thumb transition.
            fixture.SelectedMember = fixture.Members[0]; // Codex with 5 efforts: low, medium, high, max, ultra
            Drain();
            window.UpdateLayout();
            Drain();

            var effortStepsList = (ItemsControl)view.FindName("EffortStepsList");
            var stepButtons = Descendants<Button>(effortStepsList).ToArray();
            Assert(stepButtons.Length == 5, $"Expected 5 effort step buttons, found {stepButtons.Length}");
            var stepLabels = stepButtons.Select(btn => Descendants<TextBlock>(btn).Single().Text).ToArray();
            Assert(stepLabels.SequenceEqual(["low", "medium", "high", "max", "ultra"]),
                "Effort labels were not pure English low..ultra: " + string.Join(", ", stepLabels));

            // On open (before any draft edit): applied current model (gpt-6.2-sol) has the unified
            // Brush.AccentSoft pale green highlight + "已生效" badge, Apply is disabled, and NO blue fill or left AppliedBar exists.
            var providerList = (DependencyObject)view.FindName("ProviderGroupsList");
            var initialButtons = Descendants<Button>(providerList).ToArray();
            var initialAppliedButton = initialButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-sol" });
            var initialOtherButton = initialButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-astra" });
            VerifyInitialCurrentModelHighlight(initialAppliedButton, initialOtherButton);
            Assert(!applyButton.IsEnabled, "ApplyButton must remain disabled before any draft change");
            Save(window, screenshots, "model-picker-open-current-light.png");

            // Select "max" (index 3) and assert ONLY index 3 is highlighted; tier dots/labels deepen toward the right and the title follows.
            fixture.SelectDraftEffort("max");
            Drain();
            var effortHost = (FrameworkElement)view.FindName("EffortBarHost");
            var thumbElement = (FrameworkElement)view.FindName("EffortActiveThumb");
            var expectedMaxX = (3 + 0.5) * (effortHost.ActualWidth / 5.0) - thumbElement.Width / 2.0;
            WaitForCondition(() => view.IsEffortThumbVisible && Math.Abs(view.EffortThumbX - expectedMaxX) < 1.5,
                "effort thumb to align to index 3");
            var accentBrush = (Brush)Application.Current.FindResource("Brush.AccentStrong");
            var trackLayer = (Canvas)view.FindName("EffortTrackLayer");
            var trackSegments = trackLayer.Children.OfType<Border>().ToArray();
            var stepCenters = Enumerable.Range(0, stepButtons.Length)
                .Select(index => (index + 0.5) * (effortHost.ActualWidth / stepButtons.Length))
                .ToArray();
            Assert(trackSegments.Length == stepButtons.Length - 1,
                $"Effort track must be drawn as one segment per node pair (found {trackSegments.Length})");
            Assert(trackSegments.All(segment =>
                {
                    var left = Canvas.GetLeft(segment);
                    var right = left + segment.Width;
                    return stepCenters.All(center => right <= center - 3 || left >= center + 3);
                }),
                "A connecting segment still runs under a node; the line must never cover a node");
            Assert(trackSegments.Any(segment => Equals(segment.Background, accentBrush)),
                "Segments between two strength tiers should use the accent colour");
            Assert(effortTitleText!.Text == "最高"
                && Math.Abs(effortTitleText.Opacity - fixture.EffortTitleOpacity) < 0.01
                && fixture.EffortTitleOpacity > 0.85,
                $"Effort title did not follow the selected max tier (text='{effortTitleText.Text}', opacity={effortTitleText.Opacity:0.###})");
            for (var i = 0; i < stepButtons.Length; i++)
            {
                var dot = Descendants<Ellipse>(stepButtons[i]).Single();
                var label = Descendants<TextBlock>(stepButtons[i]).Single();
                Assert(ModelPickerPopupViewModel.TryEffortStrengthRank(stepLabels[i], out var rank),
                    $"Effort tier {stepLabels[i]} is not a known strength level");
                var tierBrush = (Brush)Application.Current.FindResource($"Brush.Tier.{rank}");
                Assert(Equals(dot.Fill, tierBrush) && Equals(label.Foreground, tierBrush),
                    $"Effort tier {i} did not use its progressive tier colour (dot={dot.Fill}, label={label.Foreground})");
                if (i == 3)
                {
                    Assert(label.FontWeight == FontWeights.SemiBold && Math.Abs(label.Opacity - 1) < 0.01 && dot.Opacity == 0,
                        "Active effort step did not receive single-selection highlight");
                }
                else
                {
                    Assert(label.FontWeight != FontWeights.SemiBold
                        && Math.Abs(dot.Opacity - 1) < 0.01 && Math.Abs(label.Opacity - 1) < 0.01,
                        $"Unselected tier {i} ({stepLabels[i]}) must stay opaque so the line behind it never reads as covering it");
                }
            }
            var tierColours = stepButtons
                .Select(button => ((SolidColorBrush)Descendants<Ellipse>(button).Single().Fill).Color)
                .Distinct()
                .Count();
            Assert(tierColours == stepButtons.Length, "Every effort level needs its own distinguishable colour");

            // Draft model change: pale green highlight moves cleanly to pre-selected draft (gpt-6.2-astra) with Check;
            // previously applied model (gpt-6.2-sol) returns to plain transparent background while keeping its "已生效" badge.
            fixture.SelectDraftModel("gpt-6.2-astra");
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(applyButton.IsEnabled, "ApplyButton did not enable after draft change");
            Assert(view.FindName("PendingSummaryText") is null, "PendingSummaryText should be removed from footer");
            var appliedBadges = Descendants<TextBlock>(providerList)
                .Where(tb => tb.Text == "已生效" && tb.IsVisible)
                .ToArray();
            Assert(appliedBadges.Length == 1, $"Expected 1 visible '已生效' badge on previously applied model, found {appliedBadges.Length}");

            var choiceButtons = Descendants<Button>(providerList).ToArray();
            var draftButton = choiceButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-astra" });
            var appliedButton = choiceButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-sol" });
            var hoverButton = choiceButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-mini" });

            VerifyDraftSwitchedHighlightStates(draftButton, appliedButton, hoverButton);
            SaveWithSimulatedHoverRow(window, hoverButton, screenshots, "model-picker-draft-switched-light.png");
            Save(window, screenshots, "model-picker-draft-light.png");

            // Keyboard Right on effort bar steps max -> ultra smoothly without recreating buttons.
            var firstButtonBefore = stepButtons[0];
            var source = PresentationSource.FromVisual(effortHost)!;
            effortHost.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Right) { RoutedEvent = UIElement.PreviewKeyDownEvent });
            Drain();
            var expectedUltraX = (4 + 0.5) * (effortHost.ActualWidth / 5.0) - thumbElement.Width / 2.0;
            WaitForCondition(() => view.IsEffortThumbVisible && Math.Abs(view.EffortThumbX - expectedUltraX) < 1.5,
                "effort thumb to align to index 4");
            Assert(fixture.SelectedEffortIndex == 4 && fixture.EffortText == "ultra", "Keyboard Right did not step to ultra");
            Assert(effortTitleText.Text == "极限" && Math.Abs(effortTitleText.Opacity - 1) < 0.01,
                $"Keyboard effort step did not update the current effort title ({effortTitleText.Text}, {effortTitleText.Opacity:0.###})");
            Assert(ReferenceEquals(Descendants<Button>(effortStepsList).First(), firstButtonBefore),
                "Effort buttons were destroyed/recreated during step switch (would cause stutter)");

            // Clicking Apply executes ApplyCommand.
            Assert(fixture.ApplyCount == 0, "Draft edits must not commit before clicking Apply");
            applyButton.Command!.Execute(null);
            Drain();
            Assert(fixture.ApplyCount == 1 && !applyButton.IsEnabled, "ApplyButton did not invoke ApplyCommand or reset dirty state");

            // 4. Dragging internal splitter & resizing window (970x500 wide -> 468x420 narrow -> 970x500 wide) updates column widths,
            // clamps temporarily on narrow width, restores preferred left width on widening, and keeps thumb centered.
            var beforeLeftWidth = view.LeftPaneWidth;
            window.Width = 970;
            window.Height = 500;
            Drain();
            window.UpdateLayout();
            Drain();
            view.CommitLeftColumnWidth(340);
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(Math.Abs(view.LeftPaneWidth - 340) < 1.5 && view.LeftPaneWidth > beforeLeftWidth + 80,
                $"Pane splitter resize did not widen left column ({beforeLeftWidth:0.#} -> {view.LeftPaneWidth:0.#})");
            var expectedUltraAfterSplit = (4 + 0.5) * (effortHost.ActualWidth / 5.0) - thumbElement.Width / 2.0;
            Assert(Math.Abs(view.EffortThumbX - expectedUltraAfterSplit) < 1.5,
                "Thumb did not re-center after pane splitter resize");
            Save(window, screenshots, "model-picker-970x500.png");

            // Shrinking window clamps left column temporarily so right pane remains readable, then widening restores 340!
            window.Width = 468;
            window.Height = 420;
            Drain();
            window.UpdateLayout();
            Drain();
            var searchBox = (FrameworkElement)view.FindName("SearchBox");
            Assert(view.RightPaneWidth >= 250 && view.LeftPaneWidth <= 210 && searchBox.ActualWidth >= 160 && applyButton.IsVisible,
                $"Narrow window collapsed right pane readability (left={view.LeftPaneWidth:0.#}, right={view.RightPaneWidth:0.#}, search={searchBox.ActualWidth:0.#})");
            Assert(Math.Abs(view.PreferredLeftPaneWidth - 340) < 1, "Shrinking window clobbered preferred left pane width");
            Assert(view.IsCompactLeftRail, "Narrow left rail did not switch to avatar-only mode");
            var compactRow = (ListBoxItem)memberList.ItemContainerGenerator.ContainerFromIndex(1);
            Assert(compactRow is not null, "Compact left rail did not keep the second friend row reachable");
            var compactName = Descendants<TextBlock>(compactRow!).Single(tb => tb.Text == "哈基米");
            var compactSubtitle = Descendants<TextBlock>(compactRow!).Single(tb => tb.Text == "gemini-4-neon");
            var compactChevron = Descendants<HubIcon>(compactRow!).Single(icon => icon.Kind == "ChevronRight");
            var compactAvatar = Descendants<Avatar>(compactRow!).Single();
            Assert(!compactName.IsVisible && !compactSubtitle.IsVisible && !compactChevron.IsVisible && compactAvatar.IsVisible,
                "Compact left rail must show only avatars and hide friend text/chevron");
            Save(window, screenshots, "model-picker-narrow-468.png");

            window.Width = 970;
            window.Height = 500;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(Math.Abs(view.LeftPaneWidth - 340) < 1.5,
                $"Widening back to 970x500 did not restore preferred left width 340 ({view.LeftPaneWidth:0.#})");
            var expandedRow = (ListBoxItem)memberList.ItemContainerGenerator.ContainerFromIndex(0);
            var expandedName = Descendants<TextBlock>(expandedRow).Single(tb => tb.Text == "Codex");
            Assert(!view.IsCompactLeftRail && expandedName.IsVisible,
                "Widening the left rail did not restore friend names and subtitles");
            var expectedUltraAfterWindowResize = (4 + 0.5) * (effortHost.ActualWidth / 5.0) - thumbElement.Width / 2.0;
            Assert(Math.Abs(view.EffortThumbX - expectedUltraAfterWindowResize) < 1.5,
                "Thumb did not re-center after window resize");
            Save(window, screenshots, "model-picker-resized.png");

            // 5. Long left friend list scrolls inside left pane without changing window height.
            var heightBeforeManyFriends = window.ActualHeight;
            fixture.AddExtraFriends(8);
            Drain();
            window.UpdateLayout();
            Drain();
            var leftScroll = Descendants<ScrollViewer>(memberList).First();
            Assert(leftScroll.ScrollableHeight > 120 && leftScroll.ComputedVerticalScrollBarVisibility == Visibility.Visible,
                $"Long left friend list did not enable vertical scroll (ScrollableHeight={leftScroll.ScrollableHeight:0.#})");
            leftScroll.ScrollToVerticalOffset(160);
            Drain();
            Assert(leftScroll.VerticalOffset > 100 && Math.Abs(window.ActualHeight - heightBeforeManyFriends) < 0.5,
                "Long left friend list did not scroll cleanly or altered window height");
            Save(window, screenshots, "model-picker-many-friends.png");
            fixture.TrimExtraFriends(3);
            Drain();

            // Dark and HighContrast parity screenshots (gpt-6.2-astra is now applied; pre-select gpt-6.2-sol as draft).
            window.Width = 640;
            window.Height = 500;
            view.RestoreLeftColumnWidth(null, 640);
            fixture.SelectDraftModel("gpt-6.2-sol");
            fixture.SelectDraftEffort("high");
            Drain();
            WaitForThumbSettle();
            foreach (var (palette, file, threeStateFile) in new[]
            {
                ("Dark", "model-picker-dark.png", "model-picker-three-states-dark.png"),
                ("HighContrast", "model-picker-hc.png", "model-picker-three-states-hc.png")
            })
            {
                var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dict);
                Drain();
                Save(window, screenshots, file);
                var themedButtons = Descendants<Button>((DependencyObject)view.FindName("ProviderGroupsList")).ToArray();
                var themedDraft = themedButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-sol" });
                var themedApplied = themedButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-astra" });
                var themedHover = themedButtons.Single(b => b.DataContext is SyntheticModelOption { ModelId: "gpt-6.2-mini" });
                if (palette == "Dark") VerifyDraftSwitchedHighlightStates(themedDraft, themedApplied, themedHover);
                SaveWithSimulatedHoverRow(window, themedHover, screenshots, threeStateFile);
                Application.Current.Resources.MergedDictionaries.Remove(dict);
                Drain();
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckCompactLeftRailSelection(string? screenshots)
    {
        var fixture = new SyntheticPickerViewModel();
        fixture.Members.Insert(1, new SyntheticMember(
            new MemberViewModel("Codex 克隆", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []),
            "gpt-6.2-sol",
            [("openai", ["gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.2-mini", "gpt-6.2-nano"])],
            ["low", "medium", "high", "max", "ultra"]));
        var view = new ModelPickerPopupView { FillsHost = true, DataContext = fixture };
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 500,
            MinWidth = 460,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 120,
            Top = 100,
            ShowInTaskbar = false,
            ShowActivated = false,
            Title = "模型选择器窄左栏",
            Style = (Style)Application.Current.FindResource("MemberPanelWindow")
        };
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();
            view.CommitLeftColumnWidth(200);
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(view.IsCompactLeftRail && Math.Abs(view.LeftPaneWidth - 200) < 1.5,
                $"Left rail did not enter compact mode at 200 DIP ({view.LeftPaneWidth:0.#})");
            var memberList = (ListBox)view.FindName("MemberList");
            var compactBaseRow = (ListBoxItem)memberList.ItemContainerGenerator.ContainerFromIndex(0);
            var compactRow = (ListBoxItem)memberList.ItemContainerGenerator.ContainerFromIndex(1);
            Assert(compactBaseRow is not null && compactRow is not null, "Compact left rail did not keep rows generated for selection");
            var compactName = Descendants<TextBlock>(compactRow!).Single(tb => tb.Text == "Codex 克隆");
            var compactChevron = Descendants<HubIcon>(compactRow!).Single(icon => icon.Kind == "ChevronRight");
            var compactBaseAvatar = Descendants<Avatar>(compactBaseRow!).Single();
            var compactAvatar = Descendants<Avatar>(compactRow!).Single();
            Assert(!compactName.IsVisible && !compactChevron.IsVisible && compactAvatar.IsVisible
                && Math.Abs(compactAvatar.ActualWidth - 42) < 0.5 && Math.Abs(compactAvatar.ActualHeight - 42) < 0.5
                && Equals(compactBaseAvatar.StartColor, compactAvatar.StartColor)
                && Equals(compactBaseAvatar.EndColor, compactAvatar.EndColor),
                "Compact left rail must show only avatars and hide friend text/chevron");
            Assert(Equals(compactBaseRow!.ToolTip, "Codex") && Equals(compactRow!.ToolTip, "Codex 克隆")
                && ToolTipService.GetShowsToolTipOnKeyboardFocus(compactBaseRow) is true
                && ToolTipService.GetShowsToolTipOnKeyboardFocus(compactRow) is true
                && System.Windows.Automation.AutomationProperties.GetName(compactRow) == fixture.Members[1].AccessibleName,
                "Compact same-avatar rows did not expose distinct hover/keyboard-focus name tooltips or lost the accessible name");
            Click(compactRow!);
            Assert(ReferenceEquals(fixture.SelectedMember, fixture.Members[1]),
                "Compact left rail could not select another friend from the avatar row");

            var leftColumn = (ColumnDefinition)view.FindName("LeftColumn");
            Assert(Math.Abs(leftColumn.MinWidth - 64) < 0.5,
                $"Narrow left rail minimum should fit the 42 DIP avatar with minimal padding, got {leftColumn.MinWidth:0.#}");
            var minDragWidths = new List<double>();
            DragSplitter(view, -10, 20, minDragWidths.Add);
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(Math.Abs(view.LeftPaneWidth - 64) < 1.5
                && !minDragWidths.Zip(minDragWidths.Skip(1)).Any(pair => pair.Second > pair.First + 0.5),
                $"Dragging the left rail to its minimum did not settle at 64 DIP ({string.Join(", ", minDragWidths.Select(w => w.ToString("0.#")))})");
            var minRow = (ListBoxItem)memberList.ItemContainerGenerator.ContainerFromIndex(1);
            var minAvatar = Descendants<Avatar>(minRow).Single();
            var avatarLeft = minAvatar.TranslatePoint(new Point(0, 0), minRow).X;
            var avatarRight = minRow.ActualWidth - avatarLeft - minAvatar.ActualWidth;
            Assert(view.IsCompactLeftRail && minAvatar.IsVisible
                && avatarLeft >= 0 && avatarLeft <= 12 && avatarRight >= 0 && avatarRight <= 12,
                $"Minimum avatar rail left excessive side whitespace (row={minRow.ActualWidth:0.#}, avatar={minAvatar.ActualWidth:0.#}, left={avatarLeft:0.#}, right={avatarRight:0.#})");
            Save(window, screenshots, "model-picker-compact-min.png");

            view.CommitLeftColumnWidth(240);
            Drain();
            window.UpdateLayout();
            Drain();
            var expandedRow = (ListBoxItem)memberList.ItemContainerGenerator.ContainerFromIndex(1);
            var expandedName = Descendants<TextBlock>(expandedRow).Single(tb => tb.Text == "Codex 克隆");
            var expandedChevron = Descendants<HubIcon>(expandedRow).Single(icon => icon.Kind == "ChevronRight");
            Assert(!view.IsCompactLeftRail && expandedName.IsVisible && expandedChevron.IsVisible
                && expandedRow.ToolTip is null
                && ToolTipService.GetShowsToolTipOnKeyboardFocus(expandedRow) is not true,
                "Widening the left rail did not restore friend names and chevrons");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckEffortTierSemantics(string? screenshots)
    {
        var fixture = new SyntheticPickerViewModel();
        var member = fixture.AddEffortTierFriend();
        fixture.SelectedMember = member;
        var view = new ModelPickerPopupView { FillsHost = true, DataContext = fixture };
        var window = new Window
        {
            Content = view,
            Title = "思考档位颜色语义",
            Width = 640,
            Height = 500,
            MinWidth = 460,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 120,
            Top = 100,
            ShowInTaskbar = false,
            ShowActivated = false,
            Style = (Style)Application.Current.FindResource("MemberPanelWindow")
        };
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            var steps = fixture.EffortSteps.ToArray();
            Assert(steps.Select(step => step.Value).SequenceEqual(["low", "medium", "high", "none", ""])
                && steps.Select(step => step.TierKind).SequenceEqual(["strength", "strength", "strength", "none", "neutral"])
                && Math.Abs(steps[0].TierStrength) < 0.001
                && Math.Abs(steps[1].TierStrength - 0.5) < 0.001
                && Math.Abs(steps[2].TierStrength - 1) < 0.001
                && steps[3].TierStrength == 0 && steps[4].TierStrength == 0,
                "Effort tiers must keep reported values/order while only actual strength levels use the gradient");

            fixture.SelectDraftEffort("high");
            Drain();
            window.UpdateLayout();
            Drain();
            var accent = (Brush)Application.Current.FindResource("Brush.AccentStrong");
            var muted = (Brush)Application.Current.FindResource("Brush.TextMuted");
            var title = (TextBlock)view.FindName("EffortHeaderTitleText");
            var stepsList = (ItemsControl)view.FindName("EffortStepsList");
            var buttons = Descendants<Button>(stepsList)
                .Where(button => button.DataContext is SyntheticEffortStep)
                .ToDictionary(button => ((SyntheticEffortStep)button.DataContext).Value);
            var lowDot = Descendants<Ellipse>(buttons["low"]).Single();
            var lowLabel = Descendants<TextBlock>(buttons["low"]).Single();
            var mediumDot = Descendants<Ellipse>(buttons["medium"]).Single();
            var mediumLabel = Descendants<TextBlock>(buttons["medium"]).Single();
            var highDot = Descendants<Ellipse>(buttons["high"]).Single();
            var highLabel = Descendants<TextBlock>(buttons["high"]).Single();
            var noneDot = Descendants<Ellipse>(buttons["none"]).Single();
            var noneLabel = Descendants<TextBlock>(buttons["none"]).Single();
            var defaultDot = Descendants<Ellipse>(buttons[""]).Single();
            var defaultLabel = Descendants<TextBlock>(buttons[""]).Single();
            var lowBrush = (Brush)Application.Current.FindResource("Brush.Tier.1");
            var mediumBrush = (Brush)Application.Current.FindResource("Brush.Tier.2");
            var highBrush = (Brush)Application.Current.FindResource("Brush.Tier.3");
            Assert(title.Text == "高" && Equals(title.Foreground, highBrush) && Math.Abs(title.Opacity - 1) < 0.01,
                $"Current high tier title wrong (text='{title.Text}', opacity={title.Opacity:0.###})");
            Assert(Equals(lowDot.Fill, lowBrush) && Equals(lowLabel.Foreground, lowBrush)
                && Equals(mediumDot.Fill, mediumBrush) && Equals(mediumLabel.Foreground, mediumBrush)
                && Equals(highLabel.Foreground, highBrush)
                && Math.Abs(lowDot.Opacity - 1) < 0.01 && Math.Abs(mediumDot.Opacity - 1) < 0.01
                && highLabel.FontWeight == FontWeights.SemiBold && Math.Abs(highLabel.Opacity - 1) < 0.01
                && highDot.Opacity == 0,
                "Strength tiers must use their own progressive colours, stay opaque, and keep the active highlight");
            Assert(Equals(defaultDot.Fill, muted) && Equals(defaultLabel.Foreground, muted)
                && Math.Abs(defaultDot.Opacity - 0.55) < 0.01 && Math.Abs(defaultLabel.Opacity - 1) < 0.01
                && defaultLabel.FontWeight != FontWeights.SemiBold,
                "Default tier should use neutral color instead of the strength gradient");
            Assert(Equals(noneDot.Fill, accent) && Equals(noneLabel.Foreground, accent)
                && Math.Abs(noneDot.Opacity - 0.16) < 0.01 && Math.Abs(noneLabel.Opacity - 0.52) < 0.01,
                "none tier should use the light accent color");
            var tierHost = (FrameworkElement)view.FindName("EffortBarHost");
            var tierTrackLayer = (Canvas)view.FindName("EffortTrackLayer");
            var tierSegments = tierTrackLayer.Children.OfType<Border>().ToArray();
            var tierCenters = Enumerable.Range(0, buttons.Count)
                .Select(index => (index + 0.5) * (tierHost.ActualWidth / buttons.Count))
                .ToArray();
            Assert(tierSegments.Length >= 1 && tierSegments.All(segment =>
                {
                    var left = Canvas.GetLeft(segment);
                    var right = left + segment.Width;
                    return tierCenters.All(center => right <= center - 3 || left >= center + 3);
                }),
                "Connecting segments must stop short of every node, including none/default");

            fixture.SelectDraftEffort("");
            Drain();
            window.UpdateLayout();
            Drain();
            var thumbCore = (Ellipse)view.FindName("EffortThumbCore");
            Assert(title.Text == "默认" && fixture.EffortTitleKind == "neutral"
                && Equals(title.Foreground, muted) && Math.Abs(title.Opacity - 1) < 0.01
                && Equals(defaultLabel.Foreground, muted) && defaultLabel.FontWeight == FontWeights.SemiBold
                && Math.Abs(defaultLabel.Opacity - 1) < 0.01
                && Equals(thumbCore.Fill, muted),
                "Selected default tier should stay neutral in title, step, and thumb");
            Thread.Sleep(200);
            Drain();
            window.UpdateLayout();
            Drain();
            Save(window, screenshots, "model-picker-tier-default.png");

            fixture.SelectDraftEffort("none");
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(title.Text == "无" && !title.Text.Contains("none", StringComparison.OrdinalIgnoreCase)
                && fixture.EffortTitleKind == "none" && Equals(title.Foreground, accent)
                && Math.Abs(title.Opacity - 0.52) < 0.01
                && Math.Abs(noneLabel.Opacity - 0.52) < 0.01 && Math.Abs(thumbCore.Opacity - 0.55) < 0.01,
                $"Selected none tier should be localized and light (title='{title.Text}', opacity={title.Opacity:0.###})");
            Thread.Sleep(200);
            Drain();
            window.UpdateLayout();
            Drain();
            Save(window, screenshots, "model-picker-tier-none.png");

            fixture.SelectDraftEffort("low");
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(title.Text == "低" && fixture.EffortTitleKind == "strength"
                && Math.Abs(title.Opacity - 1) < 0.01 && Math.Abs(thumbCore.Opacity - 1) < 0.01
                && Equals(thumbCore.Fill, lowBrush),
                $"Low tier did not return to the strength ramp (text='{title.Text}', opacity={title.Opacity:0.###})");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Acceptance for the reworked acceleration track (2026-12-18): the background really moves, the selected node
    /// stays stable in the foreground, every level keeps its own colour, and the connecting line never covers a node.
    /// Renders light / dark / narrow so the selected state and the high tiers stay readable.
    /// </summary>
    internal static void RunTrackVisualAcceptance(string? screenshots)
    {
        var fixture = new SyntheticPickerViewModel();
        var values = fixture.EffortSteps.Select(step => step.Value).ToArray();
        var startValue = values.Contains("high") ? "high" : values[Math.Min(1, values.Length - 1)];
        var topValue = values.Contains("ultra") ? "ultra" : values[^1];
        fixture.SelectDraftEffort(startValue);

        var view = new ModelPickerPopupView { FillsHost = true, DataContext = fixture };
        var window = new Window
        {
            Content = view,
            Title = "加速轨道验收",
            Width = 640,
            Height = 500,
            MinWidth = 460,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 120,
            Top = 100,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        window.Style = (Style)Application.Current.FindResource("MemberPanelWindow");
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            var host = (FrameworkElement)view.FindName("EffortBarHost");
            var trackLayer = (Canvas)view.FindName("EffortTrackLayer");
            var stepsList = (ItemsControl)view.FindName("EffortStepsList");
            var stepButtons = Descendants<Button>(stepsList)
                .Where(button => button.DataContext is SyntheticEffortStep)
                .ToArray();
            var thumb = (FrameworkElement)view.FindName("EffortActiveThumb");
            Assert(stepButtons.Length >= 2 && view.IsEffortThumbVisible, "effort track did not render its nodes and thumb");

            // 1) 静态：档位色互不相同、节点不透明、连线不覆盖节点。
            AssertTrack(stepButtons, trackLayer, host);
            var staticOpacity = stepButtons
                .Select(button => Descendants<Ellipse>(button).Single().Opacity)
                .Where(opacity => opacity > 0)
                .ToArray();
            Assert(staticOpacity.Length > 0 && staticOpacity.All(opacity => Math.Abs(opacity - 1) < 0.01),
                "unselected nodes must stay opaque so the line behind them never reads as covering them");
            Save(window, screenshots, "picker-track-static-light.png");

            // 2) 加速：背景真的在动，选中节点不动，未选中节点和连线退到背景。
            //    稳定性在加速态内部采样：开启加速会让速度按钮出现、轨道变窄，那次位移属于布局变化而不是抖动。
            fixture.HasServiceTiers = true;
            fixture.SpeedIcon = "LightningFast";
            Drain();
            window.UpdateLayout();
            Drain();
            WaitForCondition(() => view.IsSpeedFlowActive, "accelerated background flow to start");
            var thumbWhileAccelerated = view.EffortThumbX;
            var flowStart = view.SpeedFlowOffset;
            Thread.Sleep(180);
            Drain();
            var flowMoved = view.SpeedFlowOffset;
            Assert(flowMoved < flowStart - 0.05,
                $"accelerated background did not actually move (start={flowStart:0.##}, moved={flowMoved:0.##})");
            Assert(Math.Abs(view.EffortThumbX - thumbWhileAccelerated) < 0.01,
                $"selected node must stay stable in the foreground while the background moves (before={thumbWhileAccelerated:0.##}, after={view.EffortThumbX:0.##})");
            Assert(Math.Abs(trackLayer.Opacity - 0.45) < 0.01,
                $"connecting line must recede while accelerated (opacity={trackLayer.Opacity:0.##})");
            var unselected = stepButtons
                .Where(button => button.DataContext is SyntheticEffortStep { IsCurrent: false })
                .ToArray();
            var dimmed = unselected
                .Select(button => Descendants<Ellipse>(button).Single().Opacity)
                .ToArray();
            Assert(dimmed.Length > 0 && dimmed.All(opacity => Math.Abs(opacity - 0.45) < 0.01),
                "unselected nodes must recede into the background while accelerated");
            var labelOpacity = unselected
                .Select(button => Descendants<TextBlock>(button).Single().Opacity)
                .ToArray();
            Assert(labelOpacity.All(opacity => opacity >= 0.9),
                $"tier labels must stay readable while accelerated (min opacity={labelOpacity.Min():0.##})");
            var currentLabel = stepButtons
                .Where(button => button.DataContext is SyntheticEffortStep { IsCurrent: true })
                .Select(button => Descendants<TextBlock>(button).Single())
                .Single();
            Assert(Math.Abs(currentLabel.Opacity - 1) < 0.01 && currentLabel.FontWeight == FontWeights.SemiBold,
                "the selected node must stay in the foreground while accelerated");
            Console.WriteLine($"PASS: accelerated background moved {flowStart:0.##} -> {flowMoved:0.##} while the selected node stayed at {view.EffortThumbX:0.##}");
            Save(window, screenshots, "picker-track-fast-light.png");

            // 3) 切档可用：选中节点移动到最高档位，档位色跟随。
            fixture.SelectDraftEffort(topValue);
            Drain();
            window.UpdateLayout();
            Drain();
            var topIndex = Array.FindIndex(stepButtons, button => ((SyntheticEffortStep)button.DataContext).Value == topValue);
            var expectedTopX = (topIndex + 0.5) * (host.ActualWidth / stepButtons.Length) - thumb.Width / 2.0;
            WaitForCondition(() => view.IsEffortThumbVisible && Math.Abs(view.EffortThumbX - expectedTopX) < 1.5,
                $"effort thumb to align to {topValue}");
            AssertTrack(stepButtons, trackLayer, host);
            Save(window, screenshots, "picker-track-fast-top-light.png");

            // 4) 深色与窄宽度：选中态与高档位仍然清楚。
            var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") };
            Application.Current.Resources.MergedDictionaries.Add(dark);
            Drain();
            window.UpdateLayout();
            Drain();
            AssertTrack(stepButtons, trackLayer, host);
            Save(window, screenshots, "picker-track-fast-top-dark.png");

            window.Width = 460;
            Drain();
            window.UpdateLayout();
            Drain();
            AssertTrack(stepButtons, trackLayer, host);
            Save(window, screenshots, "picker-track-fast-top-narrow-dark.png");

            Application.Current.Resources.MergedDictionaries.Remove(dark);
            Drain();
            window.UpdateLayout();
            Drain();
            AssertTrack(stepButtons, trackLayer, host);
            Save(window, screenshots, "picker-track-fast-top-narrow-light.png");

            // 5) 弹窗模式：没有顶部标题行，搜索和选项从卡片顶部直接开始。
            var popupView = new ModelPickerPopupView { FillsHost = false, DataContext = fixture };
            var popupWindow = new Window
            {
                Content = popupView,
                Width = 700,
                Height = 560,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            popupWindow.Show();
            try
            {
                Drain();
                popupWindow.UpdateLayout();
                Drain();
                var popupHeader = (FrameworkElement)popupView.FindName("PickerHeader");
                var popupBodyTop = ((FrameworkElement)popupView.FindName("SplitBody"))
                    .TranslatePoint(new Point(0, 0), popupView.PopupCard).Y;
                Assert(!popupHeader.IsVisible && popupView.FindName("HeaderTitleText") is null && popupBodyTop <= 1.5,
                    $"popup still shows the removed top title row (visible={popupHeader.IsVisible}, body top={popupBodyTop:0.##})");
                Save(popupWindow, screenshots, "picker-popup-light.png");
            }
            finally
            {
                popupWindow.Close();
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertTrack(Button[] stepButtons, Canvas trackLayer, FrameworkElement host)
    {
        var strength = stepButtons
            .Select(button => (Step: (SyntheticEffortStep)button.DataContext, Button: button))
            .Where(pair => pair.Step.TierRank >= 0)
            .ToArray();
        var colours = strength
            .Select(pair => ((SolidColorBrush)Descendants<Ellipse>(pair.Button).Single().Fill).Color)
            .ToArray();
        Assert(colours.Distinct().Count() == colours.Length,
            "every strength level needs its own distinguishable colour: " + string.Join(", ", colours));
        foreach (var pair in strength)
        {
            var expected = (Brush)Application.Current.FindResource($"Brush.Tier.{pair.Step.TierRank}");
            var dot = Descendants<Ellipse>(pair.Button).Single();
            var label = Descendants<TextBlock>(pair.Button).Single();
            Assert(Equals(dot.Fill, expected) && Equals(label.Foreground, expected),
                $"tier {pair.Step.Value} did not use its own colour (dot={dot.Fill}, label={label.Foreground})");
        }

        var segments = trackLayer.Children.OfType<Border>().ToArray();
        var centers = Enumerable.Range(0, stepButtons.Length)
            .Select(index => (index + 0.5) * (host.ActualWidth / stepButtons.Length))
            .ToArray();
        Assert(segments.Length >= 1, "connecting line did not render");
        Assert(segments.All(segment =>
            {
                var left = Canvas.GetLeft(segment);
                var right = left + segment.Width;
                return centers.All(center => right <= center - 3 || left >= center + 3);
            }),
            "a connecting segment still runs under a node; the line must never cover a node");
    }

    private static void CheckLongModelNamesAndMarquee(string? screenshots)
    {
        const string longModelId = "claude-opus-4-6-ultra-extended-context-preview-enterprise-edition-20261210";
        const string longSubtitle = $"anthropic · {longModelId}";

        var fixture = new SyntheticPickerViewModel();
        var longMember = fixture.AddLongModelFriend("长模型好友", "anthropic", longModelId);
        fixture.SelectedMember = longMember;
        var view = new ModelPickerPopupView { FillsHost = true, DataContext = fixture };
        var window = new Window
        {
            Content = view,
            Title = "长模型名验证",
            Width = 640,
            Height = 500,
            MinWidth = 460,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 120,
            Top = 100,
            ShowInTaskbar = false,
            ShowActivated = false,
            Style = (Style)Application.Current.FindResource("MemberPanelWindow")
        };
        var previousUserReduced = Motion.IsReduced && !SystemParameters.ClientAreaAnimation ? false : Motion.IsReduced;
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            var memberList = (ListBox)view.FindName("MemberList");
            var longRow = Descendants<ListBoxItem>(memberList)
                .Single(item => ReferenceEquals(item.DataContext, longMember));
            var longMarquee = Descendants<MarqueeText>(longRow)
                .Single(m => m.Child is TextBlock tb && tb.Text == longSubtitle);
            Assert(longMarquee.IsOverflowing && longMarquee.OpacityMask is not null && !longMarquee.IsScrolling
                && Equals(longMarquee.ToolTip, longSubtitle),
                $"Left rail long subtitle did not configure overflowing idle MarqueeText (overflow={longMarquee.IsOverflowing}, scrolling={longMarquee.IsScrolling}, mask={longMarquee.OpacityMask is not null}, tip='{longMarquee.ToolTip}')");

            if (!Motion.IsReduced)
            {
                longMarquee.SetCurrentValue(MarqueeText.IsActiveProperty, true);
                Drain();
                Assert(longMarquee.IsScrolling, "Activating MarqueeText on long friend subtitle did not start scrolling when motion is enabled");

                Motion.SetUserReduced(true);
                Drain();
                Assert(!longMarquee.IsScrolling && longMarquee.OpacityMask is not null,
                    "Reduced motion did not stop MarqueeText scrolling while preserving full tooltip & edge fade");
                Motion.SetUserReduced(false);
                longMarquee.ClearValue(MarqueeText.IsActiveProperty);
                Drain();
            }

            var providerList = (DependencyObject)view.FindName("ProviderGroupsList");
            var longChoiceBtn = Descendants<Button>(providerList)
                .Single(b => b.DataContext is SyntheticModelOption o && o.ModelId == longModelId);
            var longChoiceText = Descendants<TextBlock>(longChoiceBtn)
                .Single(tb => tb.Text == longModelId);
            Assert(longChoiceText.TextWrapping == TextWrapping.Wrap && longChoiceText.TextTrimming == TextTrimming.None
                && Equals(longChoiceBtn.ToolTip, $"anthropic · {longModelId}"),
                $"Right pane ModelChoiceRowButton did not wrap long ModelId cleanly (wrap={longChoiceText.TextWrapping}, trim={longChoiceText.TextTrimming})");

            Save(window, screenshots, "model-picker-long-model-wide.png");

            // Narrow 460px layout: right pane ModelId wraps multi-line without horizontal clipping, left marquee stays bounded.
            window.Width = 460;
            window.Height = 420;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(longChoiceText.ActualHeight > 22 && longMarquee.IsOverflowing,
                $"Narrow 460px model picker failed wrapping or left marquee (textH={longChoiceText.ActualHeight:0.0}, overflow={longMarquee.IsOverflowing})");
            Save(window, screenshots, "model-picker-long-model-narrow.png");
        }
        finally
        {
            Motion.SetUserReduced(false);
            if (previousUserReduced && SystemParameters.ClientAreaAnimation)
                Motion.SetUserReduced(true);
            window.Close();
        }
    }

    private static void VerifyInitialCurrentModelHighlight(Button appliedCurrentButton, Button otherButton)
    {
        var currentRow = (Border)appliedCurrentButton.Template.FindName("Row", appliedCurrentButton);
        var otherRow = (Border)otherButton.Template.FindName("Row", otherButton);
        var accentSoft = (SolidColorBrush)Application.Current.FindResource("Brush.AccentSoft");

        Assert(appliedCurrentButton.Template.FindName("AppliedBar", appliedCurrentButton) is null,
            "Legacy blue AppliedBar must be removed");
        Assert(Equals(currentRow.Background, accentSoft),
            "Current applied model on open did not receive unified Brush.AccentSoft highlight");
        Assert(Equals(otherRow.Background, Brushes.Transparent),
            "Non-active model row should have transparent background on open");
        Assert(Descendants<TextBlock>(appliedCurrentButton).Any(tb => tb.Text == "已生效" && tb.IsVisible),
            "Applied model on open must still show '已生效' badge");
    }

    private static void VerifyDraftSwitchedHighlightStates(Button draftButton, Button appliedButton, Button normalButton)
    {
        var draftRow = (Border)draftButton.Template.FindName("Row", draftButton);
        var appliedRow = (Border)appliedButton.Template.FindName("Row", appliedButton);
        var normalRow = (Border)normalButton.Template.FindName("Row", normalButton);

        var accentSoft = (SolidColorBrush)Application.Current.FindResource("Brush.AccentSoft");
        var infoSoft = (SolidColorBrush)Application.Current.FindResource("Brush.InfoSoft");
        var hover = (SolidColorBrush)Application.Current.FindResource("Brush.Hover");

        Assert(draftButton.Template.FindName("AppliedBar", draftButton) is null
            && appliedButton.Template.FindName("AppliedBar", appliedButton) is null,
            "Legacy blue AppliedBar must be removed");
        Assert(Equals(draftRow.Background, accentSoft),
            "Pre-selected draft model row did not receive unified Brush.AccentSoft highlight");
        Assert(Equals(appliedRow.Background, Brushes.Transparent) && !Equals(appliedRow.Background, infoSoft) && !Equals(appliedRow.Background, accentSoft),
            "Previously applied model row must return to normal transparent background once another model is pre-selected");
        Assert(Descendants<TextBlock>(appliedButton).Any(tb => tb.Text == "已生效" && tb.IsVisible),
            "Previously applied model must retain its '已生效' badge to stay distinguishable from draft");
        Assert(Descendants<HubIcon>(draftButton).Any(icon => icon.Kind == "Check" && icon.IsVisible),
            "Pre-selected draft model must show Check icon");
        Assert(Equals(normalRow.Background, Brushes.Transparent) && accentSoft.Color != hover.Color,
            "Normal row or hover color conflicted with active pale green highlight");
    }

    private static void SaveWithSimulatedHoverRow(Window window, Button hoverButton, string? folder, string name)
    {
        if (folder is null) return;
        var row = (Border)hoverButton.Template.FindName("Row", hoverButton);
        var previous = row.ReadLocalValue(Border.BackgroundProperty);
        row.Background = (Brush)Application.Current.FindResource("Brush.Hover");
        try
        {
            Save(window, folder, name);
        }
        finally
        {
            if (previous == DependencyProperty.UnsetValue) row.ClearValue(Border.BackgroundProperty);
            else row.SetValue(Border.BackgroundProperty, previous);
            Drain();
        }
    }

    private static double[] CaptureMemberRowTops(ListBox memberList, Window window)
    {
        var rows = Descendants<ListBoxItem>(memberList).ToArray();
        return rows.Select(row => row.TranslatePoint(new Point(), window).Y).ToArray();
    }

    private static void WaitForThumbSettle()
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(260);
        while (DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(15);
        }
        Drain();
    }

    private static void PressEscape(FrameworkElement target, Window host)
    {
        var source = PresentationSource.FromVisual(target) ?? PresentationSource.FromVisual(host);
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent
        });
    }

    private static void ClickOutsidePopup(Window host)
    {
        host.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent
        });
    }

    private static void Click(UIElement target)
    {
        target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonDownEvent
        });
        target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent
        });
        Drain();
    }

    private static void DragSplitter(ModelPickerPopupView view, double deltaPerStep, int steps, Action<double>? onStep = null)
    {
        var splitter = (GridSplitter)view.FindName("PaneSplitter");
        splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        Drain();
        for (var i = 1; i <= steps; i++)
        {
            splitter.RaiseEvent(new DragDeltaEventArgs(deltaPerStep, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            view.UpdateLayout();
            Drain();
            onStep?.Invoke(view.LeftPaneWidth);
        }
        splitter.RaiseEvent(new DragCompletedEventArgs(deltaPerStep * steps, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
        Drain();
        view.UpdateLayout();
        Drain();
    }

    private static Hyperlink? FindFirstHyperlink(FlowDocument document)
    {
        foreach (var paragraph in document.Blocks.OfType<Paragraph>())
        {
            if (FindHyperlink(paragraph.Inlines) is { } link) return link;
        }
        return null;

        static Hyperlink? FindHyperlink(InlineCollection inlines)
        {
            foreach (var inline in inlines)
            {
                if (inline is Hyperlink hyperlink) return hyperlink;
                if (inline is Span span && FindHyperlink(span.Inlines) is { } nested) return nested;
            }
            return null;
        }
    }

    private static Run? FindFirstRun(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run) return run;
            if (inline is Span span && FindFirstRun(span.Inlines) is { } nested) return nested;
        }
        return null;
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    internal static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        window.UpdateLayout();
        Drain();
        var root = VisualTreeHelper.GetChildrenCount(window) > 0 && VisualTreeHelper.GetChild(window, 0) is FrameworkElement frame
            ? frame
            : (FrameworkElement)window.Content;
        var width = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(System.IO.Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void SaveElement(FrameworkElement element, string? folder, string name)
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
        using var stream = File.Create(System.IO.Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class NullChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    /// <summary>
    /// Synthetic view model matching the agreed ModelPickerPopupViewModel binding contract:
    /// ApplyCommand, CanApply, ApplyButtonToolTip, PendingSummary, SelectedEffortIndex,
    /// in-place ObservableObject EffortSteps (low..ultra), and draft IsSelected vs applied IsApplied.
    /// </summary>
    private sealed class SyntheticPickerViewModel : ObservableObject
    {
        private SyntheticMember selectedMember;
        private string searchQuery = string.Empty;
        private int selectedEffortIndex;
        private string appliedModel = "gpt-6.2-sol";
        private string appliedEffort = "medium";
        private string draftModel = "gpt-6.2-sol";
        private string draftEffort = "medium";

        public SyntheticPickerViewModel()
        {
            var codex = new SyntheticMember(
                new MemberViewModel("Codex", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []),
                "gpt-6.2-sol",
                [("openai", ["gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.2-mini", "gpt-6.2-nano"])],
                ["low", "medium", "high", "max", "ultra"]);
            var hakimi = new SyntheticMember(
                new MemberViewModel("哈基米", "developer", Colors.MediumPurple, Colors.SlateBlue, Presence.Idle, "", []),
                "gemini-4-neon",
                [("google", ["gemini-4-neon", "gemini-4-flash", "gemini-4-pro"])],
                ["low", "medium", "high"]);
            var dafeiyu = new SyntheticMember(
                new MemberViewModel("大肥鱼", "developer", Colors.DodgerBlue, Colors.RoyalBlue, Presence.Idle, "", []),
                "opencode-go · deepseek-v4",
                [
                    ("deepseek", Enumerable.Range(1, 10).Select(i => $"deepseek-v4-build-{i:00}").ToArray()),
                    ("opencode-go", Enumerable.Range(1, 10).Select(i => $"opencode-pro-model-{i:00}").ToArray()),
                    ("anthropic", Enumerable.Range(1, 10).Select(i => $"claude-sonnet-variant-{i:00}").ToArray())
                ],
                ["low", "medium", "high", "max", "ultra"]);

            Members.Add(codex);
            Members.Add(hakimi);
            Members.Add(dafeiyu);
            selectedMember = codex;

            ClearSearchCommand = new RelayCommand(() => SearchQuery = string.Empty, () => HasSearchQuery);
            ApplyCommand = new RelayCommand(ApplyDraft, () => CanApply);

            RebuildForMember();
        }

        public int ApplyCount { get; private set; }
        public ObservableCollection<SyntheticMember> Members { get; } = [];
        public ObservableCollection<SyntheticProviderGroup> ProviderGroups { get; } = [];
        public ObservableCollection<SyntheticEffortStep> EffortSteps { get; } = [];

        public ICommand ClearSearchCommand { get; }
        public ICommand RefreshCatalogCommand { get; } = new RelayCommand(() => { });
        public string RefreshCatalogToolTip => "刷新模型目录";
        public bool IsRefreshingCatalog => false;
        public ICommand ApplyCommand { get; }
        public ICommand? CycleSpeedCommand => null;

        public string HeaderTitle => "模型与思考级别";
        public string ActiveStateText => "已生效（接收端已确认）";
        public string ActiveTone => "ok";
        public string? ActiveDisabledReason => null;
        public bool HasDisabledReason => false;
        public string? CatalogRefreshError => null;
        public bool HasCatalogRefreshError => false;
        public string? OperationErrorText => null;
        public bool HasOperationError => false;
        public bool HasVisibleGroups => ProviderGroups.Count > 0;
        public string EmptyCatalogText => "没有匹配的模型";
        public string EffortText => draftEffort;
        public string EffortTitle => ModelPickerPopupViewModel.EffortTitleName(draftEffort);
        public string EffortTitleKind =>
            EffortSteps.FirstOrDefault(step => step.IsCurrent)?.TierKind
            ?? ModelPickerPopupViewModel.EffortTierKind(draftEffort);
        public double EffortTitleOpacity
        {
            get
            {
                var step = EffortSteps.FirstOrDefault(item => item.IsCurrent);
                return step is not null
                    ? ModelPickerPopupViewModel.EffortTitleOpacityFor(step.TierKind, step.TierStrength)
                    : ModelPickerPopupViewModel.EffortTitleOpacityFor(EffortTitleKind, 0);
            }
        }
        public bool HasEfforts => EffortSteps.Count > 0;
        public bool CanPickEffort => EffortSteps.Count > 0;
        private bool hasServiceTiers;
        public bool HasServiceTiers
        {
            get => hasServiceTiers;
            set
            {
                if (hasServiceTiers == value) return;
                hasServiceTiers = value;
                OnPropertyChanged();
            }
        }

        private string speedIcon = "Lightning";
        public string SpeedTitle => string.Empty;
        public string SpeedIcon
        {
            get => speedIcon;
            set
            {
                if (speedIcon == value) return;
                speedIcon = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsAccelerated));
            }
        }

        public bool IsAccelerated => SpeedIcon is "LightningFast" or "LightningUltrafast";
        public string SpeedToolTip => string.Empty;
        public string SpeedButtonName => "切换模型速度";
        public string EffortSummaryHint => string.Empty;
        public int SelectedEffortIndex => selectedEffortIndex;
        public bool CanApply => !string.Equals(draftModel, appliedModel, StringComparison.Ordinal)
            || !string.Equals(draftEffort, appliedEffort, StringComparison.Ordinal);
        public string ApplyButtonText => CanApply ? "应用全部（1）" : "应用全部";
        public bool CanClose => true;
        public string ApplyButtonToolTip => CanApply ? "提交当前预选的模型与思考级别" : "当前没有未应用的修改";
        public string PendingSummary => CanApply
            ? $"预选：{draftModel} · {draftEffort}，尚未提交"
            : $"当前已生效：{appliedModel} · {appliedEffort}";

        public SyntheticMember SelectedMember
        {
            get => selectedMember;
            set
            {
                if (ReferenceEquals(selectedMember, value)) return;
                selectedMember = value;
                OnPropertyChanged();
                RebuildForMember();
            }
        }

        public string SearchQuery
        {
            get => searchQuery;
            set
            {
                var next = value ?? string.Empty;
                if (searchQuery == next) return;
                searchQuery = next;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSearchQuery));
                RebuildProviders();
            }
        }

        public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

        public SyntheticMember AddLongModelFriend(string name, string provider, string modelId)
        {
            var member = new SyntheticMember(
                new MemberViewModel(name, "developer", Colors.Teal, Colors.DarkSlateGray, Presence.Idle, "", []),
                $"{provider} · {modelId}",
                [(provider, [modelId, $"{modelId}-mini"])],
                ["low", "medium", "high"]);
            Members.Add(member);
            return member;
        }

        public SyntheticMember AddEffortTierFriend()
        {
            var member = new SyntheticMember(
                new MemberViewModel("档位测试", "developer", Colors.Teal, Colors.DarkSlateGray, Presence.Idle, "", []),
                "gpt-6.2-sol",
                [("openai", ["gpt-6.2-sol"])],
                ["low", "medium", "high", "none", ""]);
            Members.Add(member);
            return member;
        }

        public void AddExtraFriends(int count)
        {
            for (var i = 1; i <= count; i++)
            {
                Members.Add(new SyntheticMember(
                    new MemberViewModel($"好友 {i:00}", "developer", Colors.Teal, Colors.DarkSlateGray, Presence.Idle, "", []),
                    $"model-extra-{i:00}",
                    [("openai", [$"model-extra-{i:00}"])],
                    ["low", "medium", "high"]));
            }
        }

        public void TrimExtraFriends(int keepCount)
        {
            while (Members.Count > keepCount) Members.RemoveAt(Members.Count - 1);
        }

        public void SelectDraftModel(string modelId)
        {
            draftModel = modelId;
            foreach (var group in ProviderGroups)
            {
                foreach (var option in group.Models)
                {
                    option.IsSelected = !string.Equals(option.ModelId, appliedModel, StringComparison.Ordinal)
                        && string.Equals(option.ModelId, draftModel, StringComparison.Ordinal);
                    option.IsHighlighted = string.Equals(option.ModelId, draftModel, StringComparison.Ordinal);
                }
            }
            RaiseDraftState();
        }

        public void SelectDraftEffort(string effort)
        {
            var nextIndex = -1;
            for (var i = 0; i < EffortSteps.Count; i++)
            {
                var match = string.Equals(EffortSteps[i].Value, effort, StringComparison.Ordinal);
                EffortSteps[i].IsCurrent = match;
                if (match) nextIndex = i;
            }
            if (nextIndex < 0) return;
            draftEffort = effort;
            selectedEffortIndex = nextIndex;
            OnPropertyChanged(nameof(SelectedEffortIndex));
            OnPropertyChanged(nameof(EffortText));
            OnPropertyChanged(nameof(EffortTitle));
            OnPropertyChanged(nameof(EffortTitleKind));
            OnPropertyChanged(nameof(EffortTitleOpacity));
            RaiseDraftState();
        }

        public void StepEffort(int delta)
        {
            if (EffortSteps.Count <= 1) return;
            var target = Math.Clamp(selectedEffortIndex + delta, 0, EffortSteps.Count - 1);
            if (target != selectedEffortIndex) SelectDraftEffort(EffortSteps[target].Value);
        }

        private void ApplyDraft()
        {
            if (!CanApply) return;
            ApplyCount++;
            appliedModel = draftModel;
            appliedEffort = draftEffort;
            foreach (var group in ProviderGroups)
            {
                foreach (var option in group.Models)
                {
                    var isApplied = string.Equals(option.ModelId, appliedModel, StringComparison.Ordinal);
                    option.IsApplied = isApplied;
                    option.IsSelected = false;
                    option.IsHighlighted = isApplied;
                }
            }
            RaiseDraftState();
        }

        private void RebuildForMember()
        {
            appliedModel = selectedMember.Catalog[0].Models.Contains("gpt-6.2-sol")
                ? "gpt-6.2-sol"
                : selectedMember.Catalog[0].Models.Last();
            draftModel = appliedModel;
            appliedEffort = selectedMember.Efforts.Contains("medium") ? "medium" : selectedMember.Efforts[0];
            draftEffort = appliedEffort;
            RebuildProviders();

            EffortSteps.Clear();
            selectedEffortIndex = -1;
            var reportedEfforts = selectedMember.Efforts.Select(value => (string?)value).ToArray();
            for (var i = 0; i < selectedMember.Efforts.Length; i++)
            {
                var value = selectedMember.Efforts[i];
                var current = string.Equals(value, draftEffort, StringComparison.Ordinal);
                if (current) selectedEffortIndex = i;
                EffortSteps.Add(new SyntheticEffortStep(
                    i,
                    selectedMember.Efforts.Length,
                    value,
                    current,
                    new RelayCommand(() => SelectDraftEffort(value)),
                    ModelPickerPopupViewModel.EffortTierKind(value),
                    ModelPickerPopupViewModel.EffortTierStrength(value, reportedEfforts)));
            }
            OnPropertyChanged(nameof(SelectedEffortIndex));
            OnPropertyChanged(nameof(EffortText));
            OnPropertyChanged(nameof(EffortTitle));
            OnPropertyChanged(nameof(EffortTitleKind));
            OnPropertyChanged(nameof(EffortTitleOpacity));
            OnPropertyChanged(nameof(HasEfforts));
            OnPropertyChanged(nameof(CanPickEffort));
            RaiseDraftState();
        }

        private void RebuildProviders()
        {
            ProviderGroups.Clear();
            var query = SearchQuery.Trim();
            foreach (var (provider, models) in selectedMember.Catalog)
            {
                var matched = string.IsNullOrEmpty(query)
                    ? models
                    : models.Where(m => m.Contains(query, StringComparison.OrdinalIgnoreCase) || provider.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matched.Length == 0) continue;
                var items = matched.Select(m => new SyntheticModelOption(
                    provider,
                    m,
                    !string.Equals(m, appliedModel, StringComparison.Ordinal) && string.Equals(m, draftModel, StringComparison.Ordinal),
                    string.Equals(m, appliedModel, StringComparison.Ordinal),
                    string.Equals(m, draftModel, StringComparison.Ordinal),
                    new RelayCommand(() => SelectDraftModel(m)))).ToArray();
                ProviderGroups.Add(new SyntheticProviderGroup(provider, items));
            }
            OnPropertyChanged(nameof(HasVisibleGroups));
        }

        private void RaiseDraftState()
        {
            OnPropertyChanged(nameof(CanApply));
            OnPropertyChanged(nameof(ApplyButtonText));
            OnPropertyChanged(nameof(ApplyButtonToolTip));
            OnPropertyChanged(nameof(PendingSummary));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private sealed class SyntheticMember(MemberViewModel member, string subtitle, (string Provider, string[] Models)[] catalog, string[] efforts)
    {
        public MemberViewModel Member { get; } = member;
        public string Name => Member.Name;
        public string Subtitle { get; } = subtitle;
        public bool HasConfirmedAcceleration => false;
        public string ConfirmedSpeedIcon => "Lightning";
        public bool HasEditBadge => false;
        public string EditBadgeText => string.Empty;
        public string EditBadgeTone => "idle";
        public string EditDetail => string.Empty;
        public string EditHint => string.Empty;
        public string AccessibleName => $"{Name}，{Subtitle}";
        public (string Provider, string[] Models)[] Catalog { get; } = catalog;
        public string[] Efforts { get; } = efforts;
    }

    private sealed class SyntheticProviderGroup(string header, IReadOnlyList<SyntheticModelOption> models)
    {
        public string Header { get; } = header;
        public bool HasHeader => !string.IsNullOrEmpty(Header);
        public IReadOnlyList<SyntheticModelOption> Models { get; } = models;
    }

    private sealed class SyntheticModelOption(string provider, string modelId, bool isSelected, bool isApplied, bool isHighlighted, ICommand selectCommand) : ObservableObject
    {
        private bool selected = isSelected;
        private bool applied = isApplied;
        private bool highlighted = isHighlighted;
        public string ModelId { get; } = modelId;
        public string Label { get; } = $"{provider} · {modelId}";
        public bool IsEnabled => true;
        public ICommand SelectCommand { get; } = selectCommand;
        public string AccessibleName => $"模型 {Label}";
        public bool IsSelected { get => selected; set => SetProperty(ref selected, value); }
        public bool IsApplied { get => applied; set => SetProperty(ref applied, value); }
        public bool IsHighlighted { get => highlighted; set => SetProperty(ref highlighted, value); }
    }

    private sealed class RailDetailsFixture
    {
        public RailDetailsFixture(string name, IReadOnlyList<BranchRowFixture> branches)
        {
            SelectedRailEntry = new RailEntryFixture(name, branches);
        }

        public RailEntryFixture SelectedRailEntry { get; }
        public ObservableCollection<object> TaskConversations { get; } = [];
        public ICommand OpenGroupSettingsCommand { get; } = new RelayCommand(() => { });
        public ICommand OpenContextDetailCommand { get; } = new RelayCommand(() => { });
    }

    private sealed class RailEntryFixture(string name, IReadOnlyList<BranchRowFixture> branches)
    {
        public string Name { get; } = name;
        public bool IsGroup => true;
        public bool IsFriend => false;
        public bool IsHidden => false;
        public bool HasDirectConversation => false;
        public object Group => this;
        public object? Friend => null;
        public RailConversationFixture Conversation { get; } = new(branches);
    }

    private sealed class RailConversationFixture(IReadOnlyList<BranchRowFixture> branches)
    {
        public ObservableCollection<BranchRowFixture> RailBranchesShown { get; } = new(branches);
        public bool HasRailBranches => RailBranchesShown.Count > 0;
        public bool ShowsRailMore => false;
        public string RailMoreHint => string.Empty;
        public string RailMoreText => string.Empty;
    }

    private sealed class BranchRowFixture(string title, bool isViewed, string sessionTone, string tokens, string time) : ObservableObject
    {
        private bool viewed = isViewed;
        public string Title { get; } = title;
        public bool IsViewed { get => viewed; set => SetProperty(ref viewed, value); }
        public string SessionTone { get; } = sessionTone;
        public string TokenText { get; } = tokens;
        public string TokenTip => TokenText;
        public string LastActiveShortText { get; } = time;
        public bool HasUnread => false;
        public int UnreadCount => 0;
        public string UnreadText => string.Empty;
        public bool IsEditing => false;
        public string EditTitle { get; set; } = title;
        public string? RenameError => null;
        public string AccessibleName => Title;
    }

    private sealed class SyntheticEffortStep(int index, int count, string value, bool isCurrent, ICommand selectCommand,
        string tierKind, double tierStrength) : ObservableObject
    {
        private bool current = isCurrent;
        public int Index { get; } = index;
        public int Count { get; } = count;
        public string Value { get; } = value;
        public string DisplayName { get; } = RouteModelPickerViewModel.EffortName(value);
        public string TierKind { get; } = tierKind;
        public double TierStrength { get; } = tierStrength;
        public int TierRank { get; } = ModelPickerPopupViewModel.TryEffortStrengthRank(value, out var rank) ? rank : -1;
        public double TierDotOpacity => ModelPickerPopupViewModel.TierDotOpacityFor(TierKind, TierStrength);
        public double TierLabelOpacity => ModelPickerPopupViewModel.TierLabelOpacityFor(TierKind, TierStrength);
        public bool IsEnabled => true;
        public ICommand SelectCommand { get; } = selectCommand;
        public string AccessibleName => $"思考级别：{DisplayName}";
        public bool IsCurrent
        {
            get => current;
            set
            {
                if (SetProperty(ref current, value)) OnPropertyChanged(nameof(IsSelected));
            }
        }
        public bool IsSelected => current;
    }
}
