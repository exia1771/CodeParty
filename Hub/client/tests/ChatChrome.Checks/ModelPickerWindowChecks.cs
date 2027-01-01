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

internal static partial class ModelPickerWindowChecks
{
    public static void Run(string? screenshots)
    {
        CheckSessionListActiveHighlight(screenshots);
        CheckWindowHostAndChatIntegration();
        CheckPopupBounds();
        CheckOnDemandCatalogRefresh();
        CheckAutoSaveOnDismissInDirectAndGroupWindows(screenshots);
        CheckActualModelsNoDuplicateFailureAndUnstartedMismatch();
        RunTrackVisualAcceptance(screenshots);
        Console.WriteLine("PASS: in-row model settings, scoped drafts and receipts, save on dismissal, model mismatches and popup integration");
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
                Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverModelSettingsIntentRead = true,
                ReceiverModelCatalogRefresh = true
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
            chat.CloseModelPickerPopup(restoreFocus: false);
            states[secondId] = states[secondId] with { CatalogFresh = true, Catalog = catalog with { Version = "friend" } };
            popup = chat.OpenModelPickerPopup(second) ?? throw new InvalidOperationException("warm picker did not open");
            WaitForCondition(() => !popup.IsRefreshingCatalog && secondPicker.Settings?.Catalog?.Version == "friend",
                "picker did not pick up a catalog warmed by the friend page");
            Assert(started.Count == 3, "a warm shared catalog triggered another native read");
            requests[secondId] = NewRequest();
            popup.RefreshCatalogCommand.Execute(null);
            WaitForCondition(() => started.Count == 4, "manual refresh did not bypass the shared cache");
            requests[secondId].SetResult(states[secondId]);
            WaitForCondition(() => !popup.IsRefreshingCatalog, "manual refresh did not complete");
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

    internal static void CheckAutoSaveOnDismissInDirectAndGroupWindows(string? screenshots)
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
            Version = "cat-autosave",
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
                    State = prev.ReceiverBusy == true && !matchesApplied ? "deferred" : "applied", Provider = command.Provider, ModelId = command.ModelId,
                    ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                };
                var updated = prev with
                {
                    RouteRevision = nextRev,
                    Override = new RouteModelOverrideView
                    {
                        ProjectId = project, MembershipId = command.MembershipId, BranchId = command.BranchId, Revision = nextRev,
                        Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort,
                        ServiceTier = command.ServiceTier
                    },
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = RouteModelSources.Override, Provider = command.Provider, ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                    },
                    Receipt = nextReceipt,
                    AppliedReceipt = nextReceipt?.State == "applied" ? nextReceipt : prevApplied
                };
                states[command.MembershipId] = updated;
                var response = new CommandResult<RouteModelSettingsView>
                {
                    Data = updated, RequestId = "autosave-check", CommandId = Guid.NewGuid()
                };
                return finishApply is { } gate
                    ? gate.Task.ContinueWith(_ => response, TaskScheduler.Default)
                    : Task.FromResult(response);
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        var previousConfirm = ConfirmWindow.Present;
        var confirmations = 0;

        // Direct chat keeps the same route picker across popup sessions.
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
        ConfirmWindow.Present = _ => { confirmations++; return false; };
        directHost.Show();
        try
        {
            Drain();
            // Keep the catalog refresh and offline recovery checks independent of the save action.
            var popup = directChat.OpenModelPickerPopup() ?? throw new InvalidOperationException("direct model window failed to open");
            Drain();
            var view = directChat.ModelPickerView!;
            var saved = states[membership1];
            // A direct conversation reuses its picker. A new connector can advertise an
            // identical model, effort list and selection while an old gesture is pending.
            var initialTrack = Track(view);
            InvokePickerAction(initialTrack.EffortThumb);
            Assert(view.ChoiceCard.IsVisible, "could not open the original effort menu");
            states[membership1] = saved with { ConnectorId = Guid.NewGuid() };
            PumpTask(directPicker.RefreshAsync());
            Drain();
            Assert(!view.ChoiceCard.IsVisible && !directPicker.HasDraft, "an old effort menu survived a receiver change");
            initialTrack.Rail.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent });
            Assert(initialTrack.Rail.IsMouseCaptured, "drag did not start before receiver change");
            states[membership1] = saved;
            PumpTask(directPicker.RefreshAsync());
            Drain();
            Assert(!initialTrack.Rail.IsMouseCaptured && !directPicker.HasDraft && writes.IsEmpty,
                "an in-progress gesture was carried to another receiver with the same effort scale");
            states[membership1] = saved with { Catalog = null };
            PumpTask(directPicker.RefreshAsync());
            Assert(!popup.HasCatalogModels, "Expected an empty model catalog before manual refresh");
            Assert(view.FindName("StateStatusText") is null && view.FindName("StateStatusViewport") is null
                && view.FindName("DisabledReasonText") is null,
                "Search-adjacent status bar was not removed from the model popup");
            InvokePickerAction(Descendants<Button>(view).Single(b => b.Name == "PickModel"));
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
            var options = (ItemsControl)view.FindName("ProviderGroupsList");
            var track = Track(view);
            var efforts = track.EffortStepsList;
            Assert(view.FindName("ApplyButton") is null && view.FindName("ResetDraftButton") is null
                && track.ModelSpeedButton.IsVisible
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.IsHighlighted).ModelId == astra,
                "direct picker did not open on the saved selection with immediate editing controls");

            // Use real controls to change all three values before a single close.
            static void Invoke(Button button)
            {
                Assert(button.IsVisible && button.IsEnabled, "model picker choice was not operable");
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }
            Invoke(Descendants<Button>(options).Single(b => b.DataContext is ModelOptionItem { ModelId: sol }));
            Invoke(Descendants<Button>(efforts).Single(b => b.Tag is "high"));
            Invoke(track.ModelSpeedButton);
            Assert(writes.IsEmpty && directPicker.HasDraft && directPicker.DraftModelId == sol
                && directPicker.DraftEffort == "high" && directPicker.DraftServiceTier == ModelServiceTiers.Fast
                && popup.ProviderGroups.SelectMany(g => g.Models).Single(m => m.IsHighlighted).ModelId == sol,
                "model, effort and speed edits should remain local while the popup stays open");

            // A second close notification must not start a second save while the first one is in flight.
            Invoke(Descendants<Button>(view.MemberList).Single(b => b.Name == "PickModel"));
            Assert(view.CatalogCard.IsVisible, "catalog missing before outside press");
            var outside = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent };
            directHost.RaiseEvent(outside);
            directHost.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseUpEvent });
            Drain();
            Assert(outside.Handled && !view.CatalogCard.IsVisible && directChat.ModelPickerPopupModel == popup
                && directPicker.HasDraft && writes.IsEmpty, "the first outside click submitted the draft or closed the picker");
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ClickOutsidePopup(directHost);
            WaitForCondition(() => !directChat.IsModelPickerOpen && writes.Count == 1 && directPicker.IsSubmitting,
                "outside click closes immediately and starts the direct save");
            directChat.CloseModelPickerPopup(restoreFocus: false);
            Assert(directChat.ModelPickerView is null && directChat.ModelPickerPopupModel is null
                && writes.Single() is { Provider: "openai", ModelId: sol, ReasoningEffort: "high",
                    ServiceTier: ModelServiceTiers.Fast, ExpectedRouteRevision: 0 } first
                && first.MembershipId == membership1 && first.BranchId == branch && first.ExpectedConnectorId == connector1
                && first.ExpectedCatalogVersion == states[membership1].Catalog!.Version,
                "outside close duplicated or mistargeted the direct save");
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => !directPicker.IsSubmitting && !directPicker.HasDraft
                && directPicker.Settings?.RouteRevision == 1, "direct save response");
            var notice = (TextBlock)directChat.FindName("ModelChangeNotice");
            Assert(!notice.IsVisible && directPicker.Settings is
                { Effective.ModelId: sol, Effective.ReasoningEffort: "high", Effective.ServiceTier: ModelServiceTiers.Fast,
                    Receipt.State: "applied" }, "idle direct save lost the receiver receipt or displayed a failure");

            popup = directChat.OpenModelPickerPopup()!;
            Drain();
            Assert(!directPicker.HasDraft && directPicker.DraftModelId == sol && directPicker.DraftEffort == "high"
                && directPicker.DraftServiceTier == ModelServiceTiers.Fast, "reopen did not show the persisted direct edit");
            PressEscape(directChat.ModelPickerView!, directHost);
            Drain();
            Assert(!directChat.IsModelPickerOpen && writes.Count == 1, "closing unchanged direct settings wrote them again");

            // Escape discards even a busy receiver's edits. An ordinary dismissal still schedules the change.
            states[membership1] = states[membership1] with { SessionActive = true, ReceiverBusy = true };
            PumpTask(directPicker.RefreshAsync());
            directChat.OpenModelPickerPopup();
            Drain();
            directPicker.SetDraftModel("openai", astra, "low");
            directPicker.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            PressEscape(directChat.ModelPickerView!, directHost);
            Drain();
            Assert(!directChat.IsModelPickerOpen && writes.Count == 1 && !directPicker.HasDraft
                && !directPicker.IsWaitingForIdle && !directPicker.IsSubmitting, "Esc scheduled a busy switch");
            directChat.OpenModelPickerPopup();
            Drain();
            Assert(directPicker.DraftModelId == sol && directPicker.DraftEffort == "high"
                && directPicker.DraftServiceTier == ModelServiceTiers.Fast, "Esc failed to restore the saved choices");
            directPicker.SetDraftModel("openai", astra, "low");
            directPicker.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            ClickOutsidePopup(directHost);
            WaitForCondition(() => !directChat.IsModelPickerOpen && writes.Count == 2
                && !directPicker.IsSubmitting && directPicker.IsWaitingForIdle, "busy switch scheduled on outside click");
            Assert(confirmations == 0 && !notice.IsVisible && !directPicker.HasDraft && !directPicker.IsSwitchingModel
                && writes.Last() is { ModelId: astra, ReasoningEffort: "low", ServiceTier: ModelServiceTiers.Ultrafast, ExpectedRouteRevision: 1 }
                && directPicker.Settings is { Receipt.State: "deferred", AppliedReceipt.ModelId: sol, Effective.ModelId: astra }
                && directGroup.PendingModelSwitchTip(membership1) is { Length: > 0 },
                "outside click prompted, lost the waiting switch, or claimed the new model was already running");

            directChat.OpenModelPickerPopup();
            Drain();
            directPicker.SetDraftEffort("high");
            directChat.CloseModelPickerPopup(restoreFocus: false);
            WaitForCondition(() => writes.Count == 3 && !directPicker.IsSubmitting && !directPicker.HasDraft,
                "second close replaces the pending effort");
            Assert(writes.Last() is { ModelId: astra, ReasoningEffort: "high", ExpectedRouteRevision: 2 }
                && directPicker.IsWaitingForIdle && confirmations == 0, "latest busy selection was not retained");
            var deferred = states[membership1].Receipt!;
            states[membership1] = states[membership1] with { ReceiverBusy = false, Receipt = deferred with { State = "applying" } };
            PumpTask(directPicker.RefreshAsync());
            Assert(directPicker.IsSwitchingModel && !directPicker.IsWaitingForIdle && !notice.IsVisible,
                "the receiver started applying but the picker still indicated a queued switch");
            var applied = deferred with { State = "applied" };
            states[membership1] = states[membership1] with { Receipt = applied, AppliedReceipt = applied };
            PumpTask(directPicker.RefreshAsync());
            Assert(!directPicker.IsSwitchingModel && !directPicker.IsWaitingForIdle && !notice.IsVisible
                && directPicker.Settings?.AppliedReceipt is { ModelId: astra, ReasoningEffort: "high" },
                "the end-of-turn receiver receipt did not settle the latest selection");

            states[membership1] = states[membership1] with { SessionActive = false, Receipt = null, AppliedReceipt = null };
            PumpTask(directPicker.RefreshAsync());
            directChat.OpenModelPickerPopup();
            Drain();
            directPicker.SetDraftModel("openai", sol, "low");
            ClickOutsidePopup(directHost);
            WaitForCondition(() => writes.Count == 4 && !directPicker.IsSubmitting && !directPicker.HasDraft, "inactive session save");
            Assert(directPicker.Settings is { Effective.ModelId: sol, Receipt: null, SessionActive: false }
                && !directPicker.IsSwitchingModel && !directPicker.IsWaitingForIdle && confirmations == 0,
                "unstarted route was treated as an active switch");

            // The server's catalog can change between the edit and the last read on dismissal.
            directChat.OpenModelPickerPopup();
            Drain();
            directPicker.SetDraftModel("openai", astra, "medium");
            states[membership1] = states[membership1] with { Catalog = catalog with { Version = "replaced" } };
            directChat.CloseModelPickerPopup(restoreFocus: false);
            WaitForCondition(() => !directPicker.IsSubmitting && !directPicker.HasDraft && notice.IsVisible,
                "stale model catalog surfaced in the composer");
            Assert(writes.Count == 4 && directPicker.DraftModelId == sol && notice.Text.Contains("已更新", StringComparison.Ordinal),
                "an old selection was applied against a newer catalog");
        }
        finally
        {
            finishApply?.TrySetResult();
            directHost.Close();
            ConfirmWindow.Present = previousConfirm;
        }

        // --- B. Group chat: multiple independent drafts, one batch, and actual per-friend results ---
        writes.Clear();
        writeKeys.Clear();
        states[membership1] = MakeRouteState(project, membership1, branch, agent1, connector1, catalog, "openai", astra, "medium", null, "applied", ModelServiceTiers.Standard);
        states[membership2] = MakeRouteState(project, membership2, branch, agent2, connector2, catalog, "openai", sol, "low", null, "applied", ModelServiceTiers.Standard);
        states[membership1] = states[membership1] with { SessionActive = true, ReceiverBusy = true };
        states[membership2] = states[membership2] with { SessionActive = true, ReceiverBusy = true };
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
        var focusTarget = new Window { Width = 200, Height = 100, ShowInTaskbar = false, Title = "Synthetic focus target" };
        ConfirmWindow.Present = _ => { confirmations++; return false; };
        groupHost.Show();
        try
        {
            groupHost.Activate();
            Drain();
            var groupPopup = groupChat.OpenModelPickerPopup(member1) ?? throw new InvalidOperationException("group model window failed to open");
            Drain();
            groupPicker1.SetDraftModel("openai", sol, "high");
            groupPicker1.SetDraftServiceTier(ModelServiceTiers.Fast);
            groupPopup.SelectedMember = groupPopup.Members.Single(m => ReferenceEquals(m.Member, member2));
            Drain();
            groupPicker2.SetDraftModel("openai", astra, "medium");
            groupPicker2.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            groupPopup.SelectedMember = groupPopup.Members.Single(m => ReferenceEquals(m.Member, member3));
            Drain();
            var groupView = groupChat.ModelPickerView!;
            var memberList = (ListBox)groupView.FindName("MemberList");
            Assert(writes.IsEmpty && groupPicker1.HasDraft && groupPicker2.HasDraft && !groupPicker3.HasDraft
                && groupView.FindName("ApplyButton") is null && groupView.FindName("ResetDraftButton") is null
                && !Descendants<TextBlock>(memberList).Any(text => text.Name == "FriendEditBadge" && text.IsVisible),
                "switching friends committed an edit, lost an edit, or exposed the removed draft controls");
            if (screenshots is not null) SaveElement(groupView, screenshots, "model-picker-batch-drafts.png");

            // Actual host deactivation must submit both edited friends, even when an untouched row has focus.
            // Keep one response in flight and fail the other independently.
            failMembership = membership2;
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            focusTarget.Show();
            focusTarget.Activate();
            WaitForCondition(() => !groupChat.IsModelPickerOpen && writes.Count == 2 && groupPicker1.IsSubmitting,
                "host deactivation starts both group saves without waiting for the first response");
            Assert(confirmations == 0 && groupChat.ModelPickerView is null && groupChat.ModelPickerPopupModel is null,
                "saving the busy group prompted or retained the closed popup");
            var request1 = writes.Single(command => command.MembershipId == membership1);
            var request2 = writes.Single(command => command.MembershipId == membership2);
            Assert(request1 is { Provider: "openai", ModelId: sol, ReasoningEffort: "high", ServiceTier: ModelServiceTiers.Fast, ExpectedRouteRevision: 0 }
                && request2 is { Provider: "openai", ModelId: astra, ReasoningEffort: "medium", ServiceTier: ModelServiceTiers.Ultrafast, ExpectedRouteRevision: 0 }
                && request1.ExpectedConnectorId == connector1 && request2.ExpectedConnectorId == connector2
                && request1.BranchId == branch && request2.BranchId == branch
                && request1.ExpectedCatalogVersion == catalog.Version && request2.ExpectedCatalogVersion == catalog.Version
                && writeKeys.Count == 2 && writeKeys.All(entry => !string.IsNullOrWhiteSpace(entry.Key))
                && writeKeys.Select(entry => entry.Key).Distinct().Count() == 2,
                "multi-friend save mixed route targets, versions, idempotency keys or model settings");
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => !groupPicker1.IsSubmitting && !groupPicker2.IsSubmitting && !groupPicker1.HasDraft
                && !groupPicker2.HasDraft && group.ModelChangeNotice?.Contains(member2.Name, StringComparison.Ordinal) == true,
                "failed row rolls back and the composer explains which friend failed");
            Drain();
            var notice = (TextBlock)groupChat.FindName("ModelChangeNotice");
            Assert(notice.IsVisible && notice.Text == group.ModelChangeNotice && !notice.Text.Contains(member1.Name, StringComparison.Ordinal)
                && groupPicker1.Settings is { RouteRevision: 1, Effective.ModelId: sol, AppliedReceipt.ModelId: astra }
                && groupPicker1.IsWaitingForIdle && !groupPicker1.IsSwitchingModel
                && groupPicker2.Settings is { RouteRevision: 0, Effective.ModelId: sol }
                && groupPicker2.DraftModelId == sol && groupPicker2.DraftEffort == "low" && groupPicker2.DraftServiceTier is null
                && groupPicker3.Settings?.RouteRevision == 0 && !groupPicker3.HasDraft,
                "a failed save leaked its draft, hid its error, or changed another friend's result");
            if (screenshots is not null) Save(groupHost, screenshots, "model-picker-batch-partial.png");

            focusTarget.Hide();
            groupHost.Activate();
            Drain();
            failMembership = null;
            groupPopup = groupChat.OpenModelPickerPopup(member2)!;
            Drain();
            Assert(ReferenceEquals(groupPopup.SelectedMember?.Member, member2)
                && groupPicker1.DraftModelId == sol && groupPicker1.DraftEffort == "high"
                && groupPicker1.DraftServiceTier == ModelServiceTiers.Fast
                && groupPicker2.DraftModelId == sol && groupPicker2.DraftEffort == "low" && !groupPicker2.HasDraft,
                "reopen did not reflect the successful and rolled-back routes separately");
            PressEscape(groupChat.ModelPickerView!, groupHost);
            Drain();
            Assert(!groupChat.IsModelPickerOpen && writes.Count == 2, "reopening retried the failed friend without a new edit");

            // Filter to one friend before cancelling. All rows must roll back, preserving an earlier queued switch.
            groupChat.OpenModelPickerPopup(member2);
            Drain();
            groupPicker1.SetDraftEffort("low");
            groupPicker2.SetDraftModel("openai", astra, "high");
            groupPicker2.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            var cancelled = groupChat.ModelPickerView!;
            cancelled.FriendSearch.Text = member2.Name;
            Drain();
            Assert(groupPicker1.HasDraft && groupPicker2.HasDraft && cancelled.MemberList.Items.Count == 1,
                "multi-row cancellation fixture did not hide one edited friend");
            InvokePickerAction(Descendants<Button>(cancelled.MemberList).Single(b => b.Name == "PickModel"));
            PressEscape(cancelled.SearchBox, groupHost);
            Drain();
            Assert(groupChat.IsModelPickerOpen && !cancelled.CatalogCard.IsVisible
                && groupPicker1.HasDraft && groupPicker2.HasDraft, "Esc in a child menu discarded the whole session");
            PressEscape(cancelled, groupHost);
            Drain();
            Assert(!groupChat.IsModelPickerOpen && !groupPicker1.HasDraft && !groupPicker2.HasDraft
                && groupPicker1.DraftEffort == "high" && groupPicker1.IsWaitingForIdle
                && groupPicker2.DraftModelId == sol && groupPicker2.DraftEffort == "low" && writes.Count == 2,
                "group cancellation sent an edit, retained a hidden draft or reverted an earlier pending switch");

            // A deliberate edit of the failed friend alone must not resubmit the other friend's pending switch.
            groupChat.OpenModelPickerPopup(member2);
            Drain();
            groupPicker2.SetDraftModel("openai", astra, "high");
            ClickOutsidePopup(groupHost);
            WaitForCondition(() => writes.Count == 3 && !groupPicker2.IsSubmitting && !groupPicker2.HasDraft
                && groupPicker2.Settings?.RouteRevision == 1, "only the edited group member saved on outside click");
            Assert(!groupChat.IsModelPickerOpen && writes.Last().MembershipId == membership2
                && writes.Last().ReasoningEffort == "high" && groupPicker1.IsWaitingForIdle
                && groupPicker2.IsWaitingForIdle && group.ModelChangeNotice is null && confirmations == 0,
                "group dismissal changed an untouched route or retained an obsolete failure");

            // Receiver receipts can arrive when no popup is alive.
            var applied1 = states[membership1].Receipt! with { State = "applied" };
            states[membership1] = states[membership1] with { ReceiverBusy = false, Receipt = applied1, AppliedReceipt = applied1 };
            states[membership2] = states[membership2] with { ReceiverBusy = false,
                Receipt = states[membership2].Receipt! with { State = "failed", ErrorCode = "native_rejected" } };
            PumpTask(groupPicker1.RefreshAsync());
            PumpTask(groupPicker2.RefreshAsync());
            Drain();
            Assert(!groupPicker1.IsWaitingForIdle && groupPicker1.ModelChangeProblem is null
                && group.ModelChangeNotice?.Contains(member2.Name, StringComparison.Ordinal) == true
                && group.ModelChangeNotice.Contains("原生会话拒绝了选择", StringComparison.Ordinal),
                "late native failure did not reach the composer independently of the applied friend");
            var applied2 = states[membership2].Receipt! with { State = "applied", ErrorCode = null };
            states[membership2] = states[membership2] with { Receipt = applied2, AppliedReceipt = applied2 };
            PumpTask(groupPicker2.RefreshAsync());

            // Hold the old branch response, then replace the route and create a fresh, unsaved selection.
            groupPopup = groupChat.OpenModelPickerPopup(member1)!;
            Drain();
            groupPicker1.SetDraftModel("openai", astra, "low");
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ClickOutsidePopup(groupHost);
            WaitForCondition(() => writes.Count == 4 && groupPicker1.IsSubmitting && !groupChat.IsModelPickerOpen,
                "old branch submission in flight after popup dismissal");
            Assert(writes.Last().MembershipId == membership1 && writes.Last().ExpectedRouteRevision == 1,
                "old branch did not use its own route revision");
            var newBranch = Guid.NewGuid();
            var newConnector = Guid.NewGuid();
            states[membership1] = MakeRouteState(project, membership1, newBranch, agent1, newConnector, catalog,
                "openai", sol, "medium", null, "applied", ModelServiceTiers.Standard);
            groupPicker1.SetBranch(newBranch);
            PumpTask(groupPicker1.RefreshAsync());
            groupPicker1.SetDraftModel("openai", sol, "low");
            Assert(groupPicker1.HasDraft, "replacement branch did not accept its own edit");
            finishApply.SetResult();
            finishApply = null;
            WaitForCondition(() => !groupPopup.IsApplyingAll, "old branch response finished");
            Drain();
            Assert(groupPicker1.Settings is { RouteRevision: 0, Effective.ModelId: sol, Effective.ReasoningEffort: "medium" } fresh
                && fresh.BranchId == newBranch && fresh.ConnectorId == newConnector
                && groupPicker1.HasDraft && groupPicker1.DraftModelId == sol && groupPicker1.DraftEffort == "low"
                && group.ModelChangeNotice is null && writes.Count == 4 && confirmations == 0
                && writes.All(command => command.BranchId == branch && command.MembershipId != membership3),
                "late response mutated the new branch, cleared its draft, or resubmitted an untouched route");
            groupPicker1.ResetDraft();
        }
        finally
        {
            finishApply?.TrySetResult();
            ConfirmWindow.Present = previousConfirm;
            focusTarget.Close();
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
                Assert(Motion.IsReduced || chat.ModelPickerView!.PopupCard.Opacity < 1,
                    $"model picker did not start its entrance on round {round}");
                Drain();
                var view = chat.ModelPickerView ?? throw new InvalidOperationException("model picker view missing");
                var popupElement = chat.FindName("ModelPickerPopup") as Popup
                    ?? throw new InvalidOperationException("ModelPickerPopup element missing");
                Assert(chat.IsModelPickerOpen && popupElement.IsOpen && ReferenceEquals(popupElement.Child, view),
                    "in-chat model popup did not open with its picker view");
                if (round == 0) PopupMotionChecks.WaitForRest(view.PopupCard, view.PopupCard);
                var same = chat.OpenModelPickerPopup(member3);
                if (round == 0) Assert(view.PopupCard.Opacity == 1, "retarget replayed the model picker entrance");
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
            Assert(row1.Subtitle == $"{sol} · high"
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
            Assert(row2.Subtitle == $"{mini} · medium" && !row2.Subtitle.Contains("配置", StringComparison.Ordinal) && !row2.Subtitle.Contains("接收端默认", StringComparison.Ordinal)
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
                && popup.EffortTitle == "默认"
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
            // Keep the target in the subtitle and defer operational details to the tooltip.
            states[(membership2, branch1)] = states[(membership2, branch1)] with { ReceiverBusy = true };
            PumpTask(picker2.RefreshAsync());
            popup.SelectedMember = row2;
            picker2.SetDraftModel("openai", astra, "high");
            Drain();
            Assert(chat.ModelPickerView!.FindName("PendingSummaryText") is null,
                "Item 7: redundant bottom PendingSummaryText was not removed");
            var memberList = (ListBox)chat.ModelPickerView.FindName("MemberList");
            var draftLeftTexts = Descendants<TextBlock>(memberList).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
            Assert(row2.EditBadgeText == "未应用" && row2.EditDetail.Contains(astra, StringComparison.Ordinal)
                && !draftLeftTexts.Contains("未应用") && row2.MemberToolTip.Contains("本轮结束后", StringComparison.Ordinal)
                && draftLeftTexts.Contains("GPT-6.2 Astra") && row2.Row.ModelName == astra
                && row2.Row.Efforts.Single(e => e.IsCurrent).Value == "high",
                "unapplied draft lost its row model or effort");

            var applyCountBefore = writes.Count;
            _ = popup.SaveAsync();
            WaitForCondition(() => writes.Count == applyCountBefore + 1 && !popup.IsApplyingAll && row2.HasSavedResult, "apply member2 override");
            Drain();
            var deferredLeftTexts = Descendants<TextBlock>(memberList).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
            var operationErrorText = (TextBlock)chat.ModelPickerView.FindName("OperationErrorText");
            Assert(row2.EditBadgeText == "待空闲" && string.IsNullOrEmpty(row2.EditDetail)
                && !deferredLeftTexts.Contains("待空闲")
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
                && !leftTexts.Contains("应用失败")
                && leftTexts.All(text => !text.Contains("原生会话拒绝了选择", StringComparison.Ordinal) && !text.Contains("应用失败：", StringComparison.Ordinal)),
                "left rail still rendered duplicate failure detail or lost badge: " + string.Join(" | ", leftTexts));
            Drain();
            Assert(operationErrorText is not null && operationErrorText.IsVisible
                && popup.OperationErrorText == "应用失败：原生会话拒绝了选择"
                && operationErrorText.Text == popup.OperationErrorText,
                $"Model failure was not reported in the picker: '{operationErrorText?.Text}'");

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
            Assert(row1.Subtitle == $"{astra} · high"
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
            _ = popup.SaveAsync();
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
            _ = popup.SaveAsync();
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
            _ = popup.SaveAsync();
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
            Assert(row1.MemberToolTip.Contains(astra, StringComparison.Ordinal) && row1.Subtitle.Contains(sol, StringComparison.Ordinal)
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
                && row1.Subtitle == $"{sol} · low"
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
                && popup.AllowsTransparency && popup.StaysOpen,
                "ModelButton did not open the model picker as an anchored in-chat popup");
            Assert(view.FindName("MinimizeButton") is Button { IsVisible: false },
                "popup host still exposed the old minimize window button");
            Assert(view.FindName("ApplyButton") is null, "obsolete ApplyButton is visible");
            Assert(view.FindName("PaneSplitter") is null && view.PickerHeader.IsVisible &&
                Descendants<ModelPickerIcon>(view.PickerHeader).Count() == 1 && Descendants<ModelPickerIcon>(modelButton).Count() == 1,
                "model trigger and picker heading must share the same layers icon");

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
            InvokePickerAction(Descendants<Button>(view).First(b => b.Name == "PickModel"));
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
            Assert(searchBox.IsVisible, "model search was not visible for the active row");
            var providerListControl = (DependencyObject)view.FindName("ProviderGroupsList");
            var modelChoice = Descendants<Button>(providerListControl).FirstOrDefault()
                ?? throw new InvalidOperationException("model choice missing from model popup");
            PressMouseInside(modelChoice, "model choice");
            PressEscape(searchBox, hostWindow);
            Drain();
            Assert(!view.CatalogCard.IsVisible && chat.IsModelPickerOpen, "first Esc should close just the catalog");
            var pick = Descendants<Button>(view.MemberList).First(b => b.Name == "PickModel");
            InvokePickerAction(pick);
            PressMouseInside(view.Paper, "outside the model list");
            Assert(!view.CatalogCard.IsVisible && pick.IsKeyboardFocusWithin,
                "a press on the card did not return focus to the row before hiding the menu");
            InvokePickerAction(Track(view).EffortThumb);
            Assert(view.ChoiceCard.IsVisible, "effort list did not open");
            ClickOutsidePopup(hostWindow);
            Drain();
            Assert(!view.ChoiceCard.IsVisible && chat.IsModelPickerOpen && Track(view).EffortThumb.IsKeyboardFocusWithin,
                "an outside press dismissed the entire picker instead of the effort list");
            InvokePickerAction(pick);
            hostWindow.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                { RoutedEvent = Mouse.PreviewMouseDownEvent });
            var rightUp = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                { RoutedEvent = Mouse.PreviewMouseUpEvent };
            hostWindow.RaiseEvent(rightUp);
            Drain();
            Assert(rightUp.Handled && !view.CatalogCard.IsVisible && chat.IsModelPickerOpen,
                "the outside right click could open a second context menu");
            PressMouseInside(friendRow, "friend row");
            var effortListControl = Track(view).EffortStepsList;
            var effortChoice = Descendants<Button>(effortListControl).FirstOrDefault()
                ?? throw new InvalidOperationException("effort step missing from model popup");
            PressMouseInside(effortChoice, "effort step");

            var rail = Track(view).Rail;
            var previousEffort = picker.DraftEffort;
            var previousCapture = Mouse.Captured?.GetType().Name;
            PressMouseInside(rail, "drag start");
            Assert(rail.IsMouseCaptured && picker.DraftEffort == previousEffort, "press must capture the track without saving a draft");
            PressEscape(rail, hostWindow);
            Drain();
            Assert(!rail.IsMouseCaptured && picker.DraftEffort == previousEffort && chat.IsModelPickerOpen,
                $"Esc during drag: previousCapture={previousCapture}, captured={Mouse.Captured?.GetType().Name}, rail={rail.IsMouseCaptured}, unchanged={picker.DraftEffort == previousEffort}, popup={chat.IsModelPickerOpen}");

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

            // 3. Escape without edits closes the popup without a write.
            Drain();
            PressEscape(view, hostWindow);
            Drain();
            Assert(!chat.IsModelPickerOpen && !popup.IsOpen && chat.ModelPickerView is null
                && chat.ModelPickerPopupModel is null && !picker.HasDraft && writes.Count == 0,
                "Esc submitted an unchanged selection or failed to close");

            // Moving keyboard focus between picker controls stays in the popup. Leaving it saves and closes.
            chat.OpenModelPickerPopup();
            Drain();
            Keyboard.Focus(view.FriendSearch);
            Drain();
            Assert(view.FriendSearch.IsKeyboardFocusWithin && chat.IsModelPickerOpen, "friend search did not receive keyboard focus");
            Keyboard.Focus(modelButton);
            WaitForCondition(() => !chat.IsModelPickerOpen, "keyboard focus leaving the popup closes it");
            Assert(writes.Count == 0, "unmodified popup wrote a selection on blur");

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

            // 6. A save in progress must outlive the popup.
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(chat.IsModelPickerOpen, "popup did not reopen before apply-while-switching check");
            picker.SetDraftModel("openai", sol, "high");
            picker.SetDraftServiceTier(ModelServiceTiers.Fast);
            Drain();
            finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert(chat.ModelPickerView!.FindName("ApplyButton") is null, "unexpected manual submit button");
            otherWindow.Show();
            Drain();
            otherWindow.Activate();
            WaitForCondition(() => !chat.IsModelPickerOpen && writes.Count == 1 && picker.IsSubmitting,
                "host deactivation should close and submit once");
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

            // 7. Busy routes save immediately but wait for the current turn to end.
            state = state with { SessionActive = true, ReceiverBusy = true };
            PumpTask(picker.RefreshAsync());
            Drain();
            modelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            popupModel = chat.ModelPickerPopupModel!;
            picker.SetDraftModel("openai", astra, "low");
            Drain();
            var confirmCalls = 0;
            ConfirmWindow.Present = _ => { confirmCalls++; return false; };
            Keyboard.Focus(chat.ModelPickerView!.FriendSearch);
            Drain();
            Keyboard.Focus(modelButton);
            WaitForCondition(() => !chat.IsModelPickerOpen && writes.Count == 2 && !picker.IsSubmitting,
                "busy selection did not save when keyboard focus left the popup");
            Assert(confirmCalls == 0 && picker.IsWaitingForIdle && picker.Settings!.Effective.ModelId == astra,
                "busy selection prompted or failed to wait for idle");
        }
        finally
        {
            ConfirmWindow.Present = previousConfirmPresent;
            otherWindow.Close();
            hostWindow.Close();
        }
    }

    private static void CheckPopupBounds()
    {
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
        hostWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        hostWindow.Show();
        var previous = ShellLayoutStore.Shared;
        var temp = Directory.CreateTempSubdirectory("picker-layout-");
        var store = ShellLayoutStore.Shared = new ShellLayoutStore(temp.FullName);
        try
        {
            var popup = new Popup { AllowsTransparency = true, PopupAnimation = PopupAnimation.None };
            var view = new ModelPickerPopupView();
            popup.Child = view;
            using var host = new ModelPickerPopupHost(popup, view);
            Drain();
            host.Open(hostWindow, group, anchor);
            Drain();
            var card = view.PopupCard;
            var edges = view.ResizeEdges;
            Assert(card.ActualWidth > 720 && card.MinWidth == 720 && card.MinHeight == 380
                && edges.Children.OfType<Thumb>().Count(t => t.IsVisible && !t.Focusable) == 8,
                "missing resize edges or enlarged picker minimum");
            var dpi = VisualTreeHelper.GetDpi(card);
            Rect Bounds() => new(card.PointToScreen(new Point()), card.PointToScreen(new Point(card.ActualWidth, card.ActualHeight)));
            // Start resizing immediately. The card may still be zooming, so compare the final
            // opposite corner to its layout position in the unscaled popup host.
            var original = new Rect(view.PointToScreen(new Point(card.Margin.Left, card.Margin.Top)),
                view.PointToScreen(new Point(view.ActualWidth - card.Margin.Right, view.ActualHeight - card.Margin.Bottom)));
            var pointer = original.TopRight;
            edges.BeginResize("TopRight", pointer);
            edges.ResizeTo(pointer + new Vector(-48 * dpi.DpiScaleX, -60 * dpi.DpiScaleY));
            Drain();
            PopupMotionChecks.WaitForRest(card, card);
            var grown = Bounds();
            Assert(host.IsOpen && store.ModelPickerSize is null && Math.Abs(grown.Left - original.Left) <= 1
                && Math.Abs(grown.Bottom - original.Bottom) <= 1 && Math.Abs(card.ActualWidth - 792) <= 1
                && Math.Abs(card.ActualHeight - 440) <= 1, $"drag jumped, escaped or saved before release: {original} to {grown}");
            edges.ResizeTo(pointer + new Vector(-10000, 10000));
            Drain();
            Assert(Math.Abs(card.ActualWidth - 720) <= 1 && Math.Abs(card.ActualHeight - 380) <= 1,
                "drag below minimum allowed the picker to collapse");
            edges.ResizeTo(pointer + new Vector(-48 * dpi.DpiScaleX, -60 * dpi.DpiScaleY));
            edges.CompleteResize();
            Drain();
            var resized = Bounds();
            var handle = view.MoveHandle;
            Assert(handle.IsVisible && handle.Cursor == Cursors.SizeWE && !handle.Focusable
                && handle.TranslatePoint(new Point(handle.ActualWidth, 0), view).X <= view.FriendSearch.TranslatePoint(new Point(), view).X,
                "the title drag area covered the friend search");
            handle.RaiseEvent(new DragStartedEventArgs(0, 0));
            handle.RaiseEvent(new DragDeltaEventArgs(72, 114));
            Drain();
            var moved = Bounds();
            Assert(host.IsOpen && Math.Abs(moved.Left - resized.Left - 72 * dpi.DpiScaleX) <= 1
                && Math.Abs(moved.Top - resized.Top) <= 1 && store.Current.ModelPickerHorizontalOffset == 0,
                $"horizontal drag after resize moved the wrong axis or saved early: {resized} to {moved}");
            handle.RaiseEvent(new DragCompletedEventArgs(72, 114, false));
            handle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            Assert(handle.IsDragging, "the header did not capture the drag");
            handle.RaiseEvent(new DragDeltaEventArgs(-10000, 0));
            Drain();
            Assert(Math.Abs(hostWindow.PointFromScreen(Bounds().TopLeft).X - 16) <= 1,
                "drag exceeded the left side of the host");
            PressEscape(view.FriendSearch, hostWindow);
            Drain();
            Assert(host.IsOpen && !handle.IsDragging && Math.Abs(Bounds().Left - moved.Left) <= 1,
                "Esc during a title drag dismissed the picker or changed the anchor");
            PressEscape(view, hostWindow);
            Drain();
            PumpTask(store.WaitForPendingSavesAsync());
            store = ShellLayoutStore.Shared = new ShellLayoutStore(temp.FullName);
            Assert(!host.IsOpen && store.ModelPickerSize is { } saved && Math.Abs(saved.Width - 792) <= 1
                && Math.Abs(saved.Height - 440) <= 1, "user size was lost after Escape or layout reload");

            foreach (var width in new[] { 960, 468, 382, 960 })
            {
                hostWindow.Width = width;
                hostWindow.Height = width == 960 ? 680 : 360;
                Drain();
                host.Open(hostWindow, group, anchor);
                Drain();
                PopupMotionChecks.WaitForRest(card, card);
                Assert(host.IsOpen && card.ActualWidth <= hostWindow.ActualWidth && card.ActualHeight <= hostWindow.ActualHeight
                    && view.IsNarrow == (width < 620) && popup.PlacementRectangle.IsEmpty,
                    "card did not adapt to a resized host");
                var shift = (Bounds().Left - anchor.PointToScreen(new Point()).X) / dpi.DpiScaleX;
                Assert(Math.Abs(store.Current.ModelPickerHorizontalOffset - 72) <= 1
                    && Math.Abs(shift - (width == 960 ? 72 : -4)) <= 2,
                    $"offset after reload or temporary width {width} was {shift}");
                if (width == 960)
                    Assert(Math.Abs(card.ActualWidth - 792) <= 1 && Math.Abs(card.ActualHeight - 440) <= 1,
                        "temporary host limits overwrote the preferred size");
                host.Close(false);
            }
        }
        finally
        {
            hostWindow.Close();
            ShellLayoutStore.Shared = previous;
            PumpTask(store.WaitForPendingSavesAsync());
            temp.Delete(recursive: true);
        }
    }

    internal static ModelEffortTrack Track(ModelPickerPopupView view, int index = 0) =>
        Descendants<ModelEffortTrack>(view.MemberList).ElementAt(index);


    private static void InvokePickerAction(Button button)
    {
        Assert(button.IsEnabled && button.IsVisible && button.Focusable && button.IsTabStop, "picker action should be keyboard accessible");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private sealed class PickerWindow : Window
    {
        public void SetActivated(bool active)
        {
            if (active) OnActivated(EventArgs.Empty);
            else OnDeactivated(EventArgs.Empty);
        }
    }

    private static PickerWindow ShowPicker(ModelPickerPopupView view)
    {
        var window = new PickerWindow
        {
            Content = view, ShowInTaskbar = false, ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStyle = WindowStyle.None,
            Background = (Brush)Application.Current.FindResource("Brush.BackdropSolid")
        };
        window.Show();
        Drain();
        window.UpdateLayout();
        Drain();
        return window;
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


}
