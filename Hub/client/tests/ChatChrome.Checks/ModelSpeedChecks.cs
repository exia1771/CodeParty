using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static class ModelSpeedChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var task = CheckAsync(screenshots);
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        Console.WriteLine("PASS: direct speed cycling, capability and billing tooltips, draft/Apply, and confirmed friend speed icons");
    }

    private static async Task CheckAsync(string? screenshots)
    {
        const string astra = "gpt-6.2-astra";
        const string sol = "gpt-6.2-sol";
        var project = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var connector = Guid.NewGuid();
        var catalog = new ReceiverModelCatalog
        {
            Version = "synthetic-speed",
            SpeedBilling = "chatgpt",
            Models =
            [
                Model("openai", astra, [ModelServiceTiers.Ultrafast, ModelServiceTiers.Fast]),
                Model("openai", sol, [ModelServiceTiers.Fast]),
                Model("mirror", astra, null)
            ]
        };
        var state = new RouteModelSettingsView
        {
            ProjectId = project, MembershipId = membership, BranchId = branch, AgentId = agent, ConnectorId = connector,
            Supported = true, Online = true, RouteRevision = 0, Catalog = catalog,
            Effective = new RouteModelEffectiveSelection
            {
                Source = RouteModelSources.Connector, Provider = "openai", ModelId = astra, ReasoningEffort = "medium"
            },
            Receipt = MakeReceipt(0, "applied", "openai", astra, "medium", ModelServiceTiers.Standard)
        };

        RequestRouteModelOverrideCommand? submitted = null;
        var writes = 0;
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetRouteModelSettingsAsync)) return Task.FromResult(state);
                if (method.Name != nameof(IAdminService.RequestRouteModelOverrideAsync)) throw new NotSupportedException(method.Name);
                var command = (RequestRouteModelOverrideCommand)args![1]!;
                submitted = command;
                writes++;
                state = state with
                {
                    RouteRevision = 1,
                    Override = new RouteModelOverrideView
                    {
                        ProjectId = project, MembershipId = membership, BranchId = branch, Revision = 1,
                        Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort,
                        ServiceTier = command.ServiceTier
                    },
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = RouteModelSources.Override, Provider = command.Provider, ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                    },
                    Receipt = MakeReceipt(1, "deferred", command.Provider, command.ModelId, command.ReasoningEffort, command.ServiceTier)
                };
                return Task.FromResult(new CommandResult<RouteModelSettingsView>
                {
                    Data = state, RequestId = "synthetic-speed", CommandId = Guid.NewGuid()
                });
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        using var picker = new RouteModelPickerViewModel(gateway, project);
        picker.SetBranch(branch);
        picker.SetRoute(membership);
        await picker.RefreshAsync();
        var member = new MemberViewModel("Synthetic Codex", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agent, MembershipId = membership
        };
        var group = new GroupViewModel("Synthetic speed test", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new NoSends());
        group.SetModelPicker(picker);
        using var model = new ModelPickerPopupViewModel(group);
        var view = new ModelPickerPopupView { FillsHost = true, DataContext = model };
        var window = new Window { Content = view, Width = 640, Height = 520, ShowActivated = false, ShowInTaskbar = false };
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var overflow = new ActivityOverflowView { Host = host, FillsHost = true };
        var activityPanel = new DockPanel();
        overflow.Width = 360;
        DockPanel.SetDock(overflow, Dock.Right);
        activityPanel.Children.Add(overflow);
        activityPanel.Children.Add(chat);
        var activityWindow = new Window { Content = activityPanel, Width = 1150, Height = 520, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        activityWindow.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var row = (StackPanel)view.FindName("EffortHeaderRow");
            var button = (Button)view.FindName("ModelSpeedButton");
            var buttonIcon = (HubIcon)button.Content;
            var badge = FindSpeedIcon(view, "FriendSpeedIcon") ?? throw new InvalidOperationException("Friend speed icon missing");
            var activityBadge = FindSpeedIcon(chat, "RowModelSpeed") ?? throw new InvalidOperationException("Activity speed icon missing");
            var overflowBadge = FindSpeedIcon(overflow, "OverflowModelSpeed") ?? throw new InvalidOperationException("Overflow speed icon missing");
            Assert(row.Children[0] is TextBlock { Text: "思考级别" } && ReferenceEquals(row.Children[1], button)
                && button.IsVisible && button.Focusable && AutomationProperties.GetName(button).Contains("Standard"),
                "speed must be keyboard reachable immediately after the left effort heading");
            var tooltip = (ToolTip)button.ToolTip;
            tooltip.PlacementTarget = button;
            var tooltipContent = (StackPanel)tooltip.Content;
            var title = (TextBlock)tooltipContent.Children[0];
            var description = (TextBlock)tooltipContent.Children[1];
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(title.Text == "Standard" && description.Text.Contains("1x usage")
                && buttonIcon.Kind == "Lightning" && !badge.IsVisible && !activityBadge.IsVisible && !overflowBadge.IsVisible,
                "Standard should show the outline selector icon and no friend speed badges");

            Assert(picker.ServiceTierChoices.Select(choice => choice.Value).SequenceEqual(
                [ModelServiceTiers.Standard, ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast]), "cycle order must follow speed");
            await InvokeSpeedAsync();
            Assert(writes == 0 && model.CanApply && picker.DraftServiceTier == ModelServiceTiers.Fast
                && picker.ConfirmedServiceTier == ModelServiceTiers.Standard && !badge.IsVisible
                && !activityBadge.IsVisible && !overflowBadge.IsVisible && buttonIcon.Kind == "LightningFast"
                && title.Text == "Fast" && description.Text.Contains("1.5x speed, 2x usage"), "Fast cycle should update only preview and its tooltip");
            await InvokeSpeedAsync();
            Assert(title.Text == "Ultrafast" && description.Text.Contains("4.5x speed, 6x usage") && description.Text.Contains("2027-02-28")
                && buttonIcon.Kind == "LightningUltrafast" && !badge.IsVisible && writes == 0, "Ultrafast needs its own icon and usage tooltip");
            await InvokeSpeedAsync();
            Assert(title.Text == "Standard" && !model.HasDraft && !model.CanApply && writes == 0,
                "a full cycle back to inherited Standard should leave nothing to apply");
            await InvokeSpeedAsync();

            picker.SetDraftModel("openai", astra, "medium");
            picker.SetDraftEffort("high");
            Assert(picker.DraftServiceTier == ModelServiceTiers.Fast && model.PendingSummary.Contains("Fast") && writes == 0,
                "reselecting the model or changing effort must keep the speed draft");
            model.ApplyCommand.Execute(null);
            await UntilAsync(() => submitted is not null && !picker.IsSubmitting);
            Assert(writes == 1 && submitted is { Provider: "openai", ModelId: astra, ReasoningEffort: "high",
                    ServiceTier: ModelServiceTiers.Fast } && submitted.BranchId == branch
                && picker.ConfirmedServiceTier is null && !badge.IsVisible && !activityBadge.IsVisible
                && !overflowBadge.IsVisible && picker.StateText.Contains("空闲"),
                "Apply must submit one branch-scoped intent and wait for the busy receiver");

            state = state with { Receipt = state.Receipt! with { State = "applied", ServiceTier = ModelServiceTiers.Standard } };
            await picker.RefreshAsync();
            Assert(picker.ConfirmedServiceTier is null && !badge.IsVisible && !picker.StateText.Contains("已生效"),
                "an applied receipt for a different speed cannot confirm Fast");
            state = state with { Receipt = state.Receipt! with { ServiceTier = ModelServiceTiers.Fast } };
            await picker.RefreshAsync();
            Assert(picker.ConfirmedServiceTier == ModelServiceTiers.Fast && badge is { IsVisible: true, Kind: "LightningFast" }
                && model.SelectedMember!.AccessibleName.Contains("Fast"),
                "matching applied receipt must confirm Fast");
            Assert(activityBadge is { IsVisible: true, Kind: "LightningFast" } &&
                overflowBadge is { IsVisible: true, Kind: "LightningFast" } &&
                AutomationProperties.GetName(activityBadge) == "Fast",
                "confirmed Fast should appear next to the friend name in both activity views");
            ModelPickerWindowChecks.Save(window, screenshots, "model-speed-fast.png");

            state = state with
            {
                Effective = state.Effective with { ServiceTier = ModelServiceTiers.Ultrafast },
                Receipt = state.Receipt! with { ServiceTier = ModelServiceTiers.Ultrafast }
            };
            await picker.RefreshAsync();
            Assert(badge is { IsVisible: true, Kind: "LightningUltrafast" }, "a confirmed Ultrafast receipt needs the double bolt");
            Assert(activityBadge.Kind == "LightningUltrafast" && overflowBadge.Kind == "LightningUltrafast",
                "Ultrafast should update both activity badges");
            ModelPickerWindowChecks.Save(window, screenshots, "model-speed-ultrafast.png");

            picker.SetDraftModel("mirror", astra, "medium");
            Assert(picker.DraftServiceTier is null && !model.HasServiceTiers && writes == 1,
                "the same model id at another provider must not inherit capability or speed");
            picker.SetDraftModel("openai", sol, "medium");
            picker.SetDraftServiceTier(ModelServiceTiers.Ultrafast);
            Assert(picker.DraftServiceTier is null && picker.ServiceTierChoices.Count == 2, "Fast-only Sol must skip Ultrafast");
            await InvokeSpeedAsync();
            Assert(title.Text == "Fast" && description.Text == "Faster responses, 2x usage",
                "Fast-only Sol should show its published use multiplier");
            await InvokeSpeedAsync();
            Assert(title.Text == "Standard" && picker.DraftServiceTier is null && picker.DraftModelId == sol && writes == 1,
                "switching back to the default speed should preserve the draft model");
            await InvokeSpeedAsync();
            state = state with { Catalog = catalog with { SpeedBilling = "api" } };
            await picker.RefreshAsync();
            Assert(model.SpeedToolTip.Contains("API 费率") && !model.SpeedToolTip.Contains("2x usage"),
                "API authentication must show API pricing information");
            state = state with { Catalog = catalog with { SpeedBilling = null } };
            await picker.RefreshAsync();
            Assert(!model.SpeedToolTip.Contains("2x usage") && model.SpeedToolTip.Contains("未报告计费类型"),
                "unknown billing must not assume ChatGPT rates");

            state = state with
            {
                Catalog = catalog with { Models = [catalog.Models[0] with { DefaultServiceTier = ModelServiceTiers.Fast }, .. catalog.Models.Skip(1)] },
                Effective = state.Effective with { ServiceTier = null },
                Receipt = state.Receipt! with { ServiceTier = null }
            };
            await picker.RefreshAsync();
            Assert(activityBadge is { IsVisible: true, Kind: "LightningFast" } &&
                overflowBadge is { IsVisible: true, Kind: "LightningFast" }, "the receiver's inherited Fast mode should show the badge");

            state = state with { Online = false };
            await picker.RefreshAsync();
            Assert(!activityBadge.IsVisible && !overflowBadge.IsVisible, "an offline receiver must clear the activity badges");

            async Task InvokeSpeedAsync()
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert(button.ContextMenu is null, "speed button must switch directly without opening a menu");
            }
        }
        finally
        {
            activityWindow.Close();
            window.Close();
        }

        RouteModelReceipt MakeReceipt(long revision, string status, string? provider, string? modelId, string? effort, string? tier) => new()
        {
            ProjectId = project, MembershipId = membership, BranchId = branch, RouteRevision = revision, State = status,
            Provider = provider, ModelId = modelId, ReasoningEffort = effort, ServiceTier = tier
        };
    }

    private static HubIcon? FindSpeedIcon(DependencyObject root, string name)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is HubIcon icon && icon.Name == name) return icon;
            if (FindSpeedIcon(child, name) is { } nested) return nested;
        }
        return null;
    }

    private static ReceiverModelOption Model(string provider, string id, IReadOnlyList<string>? tiers) => new()
    {
        Provider = provider, ModelId = id, ReasoningEfforts = ["medium", "high"], ServiceTiers = tiers,
        DefaultServiceTier = tiers is not null ? ModelServiceTiers.Standard : null
    };

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException("Model speed check timed out");
            await Task.Delay(10);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class NoSends : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => throw new InvalidOperationException("The picker does not send a chat message");
    }
}
