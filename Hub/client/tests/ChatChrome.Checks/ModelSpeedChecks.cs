using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Localization;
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
        Console.WriteLine("PASS: direct speed cycling, first-session inherited speed, capability and billing tooltips, draft/save, and confirmed friend speed icons");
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
                    RouteRevision = command.ExpectedRouteRevision + 1,
                    Override = new RouteModelOverrideView
                    {
                        ProjectId = project, MembershipId = membership, BranchId = branch, Revision = command.ExpectedRouteRevision + 1,
                        Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort,
                        ServiceTier = command.ServiceTier
                    },
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = RouteModelSources.Override, Provider = command.Provider, ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier
                    },
                    Receipt = state.SessionActive == false || state.ReceiverBusy == true ? null
                        : MakeReceipt(1, "deferred", command.Provider, command.ModelId, command.ReasoningEffort, command.ServiceTier)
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
        var message = new MessageItemViewModel(member, "Synthetic speed update", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(message, message.CreatedAt);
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
            var row = (Grid)view.FindName("EffortHeaderRow");
            var button = (Button)view.FindName("ModelSpeedButton");
            var titleText = (TextBlock)view.FindName("EffortHeaderTitleText");
            var effortHost = (FrameworkElement)view.FindName("EffortBarHost");
            var sweep = (Border)view.FindName("SpeedSweep");
            var buttonIcon = (HubIcon)view.FindName("SpeedBolt");
            var speedLabel = (TextBlock)view.FindName("SpeedLabel");
            var allowMotion = !Motion.IsReduced && !SystemParameters.HighContrast;
            var badge = FindSpeedIcon(view, "FriendSpeedIcon") ?? throw new InvalidOperationException("Friend speed icon missing");
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var overflowBadge = FindSpeedIcon(overflow, "OverflowModelSpeed") ?? throw new InvalidOperationException("Overflow speed icon missing");
            var speedPoint = button.TranslatePoint(new Point(0, 0), view);
            var trackPoint = effortHost.TranslatePoint(new Point(0, 0), view);
            Assert(row.Children.Count == 2 && row.Children.Contains(button)
                && titleText.Text == Loc.T("Chat.0728") && speedLabel.Text == Loc.T("Chat.ModelPicker.Fast")
                && button.IsVisible && button.Focusable && AutomationProperties.GetName(button).Contains("Standard")
                && speedPoint.Y + button.ActualHeight <= trackPoint.Y && speedPoint.X > trackPoint.X
                && !view.IsSpeedFlowActive && sweep.Background is null,
                "the labeled speed switch should be above the segments, across from the effort title");
            var tooltip = (ToolTip)button.ToolTip;
            tooltip.PlacementTarget = button;
            var tooltipContent = (StackPanel)tooltip.Content;
            var title = (TextBlock)tooltipContent.Children[0];
            var description = (TextBlock)tooltipContent.Children[1];
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(title.Text == "Standard" && description.Text.Contains("1x usage")
                && buttonIcon.Kind == "Lightning" && !badge.IsVisible && !overflowBadge.IsVisible,
                "Standard should show the outline selector icon and no friend speed badges");

            Assert(picker.ServiceTierChoices.Select(choice => choice.Value).SequenceEqual(
                [ModelServiceTiers.Standard, ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast]), "cycle order must follow speed");
            await InvokeSpeedAsync();
            Assert(writes == 0 && model.CanApply && picker.DraftServiceTier == ModelServiceTiers.Fast
                && picker.ConfirmedServiceTier == ModelServiceTiers.Standard && badge.IsVisible
                && !overflowBadge.IsVisible && buttonIcon.Kind == "LightningFast"
                && title.Text == "Fast" && description.Text.Contains("1.5x speed, 2x usage"), "Fast cycle should update only preview and its tooltip");
            await CheckSpeedMotion(TimeSpan.FromMilliseconds(1800));
            await InvokeSpeedAsync();
            Assert(title.Text == "Ultrafast" && description.Text.Contains("4.5x speed, 6x usage") && description.Text.Contains("2027-02-28")
                && buttonIcon.Kind == "LightningUltrafast" && speedLabel.Text == Loc.T("Chat.ModelPicker.Ultrafast") && badge.IsVisible && writes == 0,
                "Ultrafast needs its own label, icon and usage tooltip");
            await CheckSpeedMotion(TimeSpan.FromMilliseconds(720));

            async Task CheckSpeedMotion(TimeSpan period)
            {
                if (!allowMotion)
                {
                    Assert(!view.IsSpeedFlowActive && sweep.Background is null, "motion is disabled but speed animation still runs");
                    return;
                }
                var offset = view.SpeedFlowOffset;
                var selected = model.SelectedEffortIndex;
                await UntilAsync(() => Math.Abs(view.SpeedFlowOffset - offset) > 0.05);
                Assert(view.IsSpeedFlowActive && view.SpeedFlowPeriod == period && sweep.Background is LinearGradientBrush
                    && selected == model.SelectedEffortIndex, "speed animation period or selection changed unexpectedly");
            }

            var closeWindow = new Window { Width = 640, Height = 520, ShowActivated = false, ShowInTaskbar = false };
            var closeView = new ModelPickerPopupView { FillsHost = true, DataContext = model };
            closeWindow.Content = closeView;
            closeWindow.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(closeView.IsSpeedFlowActive == allowMotion && (!allowMotion || closeView.SpeedFlowPeriod == TimeSpan.FromMilliseconds(720)),
                "a reopened picker did not respect motion settings");
            closeView.DataContext = null;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(!closeView.IsSpeedFlowActive && closeView.SpeedFlowPeriod == TimeSpan.Zero
                && Math.Abs(closeView.SpeedFlowOffset) < 0.01,
                "Closing the picker popup did not stop and clear the speed animation");
            closeWindow.Close();
            await InvokeSpeedAsync();
            Assert(title.Text == "Standard" && !model.HasDraft && !model.CanApply && writes == 0,
                "a full cycle back to inherited Standard should leave nothing to apply");
            Assert(!view.IsSpeedFlowActive && view.SpeedFlowPeriod == TimeSpan.Zero
                && sweep.Background is null
                && Math.Abs(view.SpeedFlowOffset) < 0.01,
                "Returning to Standard did not stop and clear the speed animation");
            await InvokeSpeedAsync();

            picker.SetDraftModel("openai", astra, "medium");
            picker.SetDraftEffort("high");
            Assert(picker.DraftServiceTier == ModelServiceTiers.Fast && model.SelectedMember!.IsAccelerated && model.SelectedMember.SpeedIcon == "LightningFast" && writes == 0,
                "reselecting the model or changing effort must keep the speed draft");
            await model.SaveAsync();
            Assert(writes == 1 && submitted is { Provider: "openai", ModelId: astra, ReasoningEffort: "high",
                    ServiceTier: ModelServiceTiers.Fast } && submitted.BranchId == branch
                && picker.ConfirmedServiceTier is null && badge.IsVisible && !model.SelectedMember!.HasConfirmedAcceleration
                && !overflowBadge.IsVisible && picker.StateText.Contains("空闲"),
                "Save must submit one branch-scoped intent and wait for the busy receiver");

            // A clone can be working on its initial settings before Hub has a matching receipt.
            var rowModel = group.Activity.AllRows.Single(item => item.Member?.MembershipId == membership);
            var receipt = state.Receipt!;
            Assert(rowModel.HasPendingModelSwitch && !rowModel.IsSwitchingModel, "deferred switch lost its activity badge");
            foreach (var busy in new[] { true, false })
            {
                state = state with { SessionActive = true, ReceiverBusy = busy, Receipt = null };
                await picker.RefreshAsync();
                Assert(picker.IsPending && picker.StateText == "未确认" && !picker.IsWaitingForIdle && !picker.IsSwitchingModel
                    && !rowModel.HasPendingModelSwitch && !rowModel.IsSwitchingModel && !overflowBadge.IsVisible,
                    $"a missing receipt invented a queued or active model switch (busy={busy})");
            }
            state = state with { Receipt = receipt with { State = "applying" } };
            await picker.RefreshAsync();
            Assert(rowModel.IsSwitchingModel && !rowModel.HasPendingModelSwitch, "applying switch did not animate");
            state = state with { Receipt = receipt with { State = "applied", ServiceTier = ModelServiceTiers.Standard } };
            await picker.RefreshAsync();
            Assert(picker.ConfirmedServiceTier is null && !model.SelectedMember!.HasConfirmedAcceleration && !overflowBadge.IsVisible && !picker.StateText.Contains("已生效"),
                "an applied receipt for a different speed cannot confirm Fast");
            state = state with { Receipt = state.Receipt! with { ServiceTier = ModelServiceTiers.Fast } };
            await picker.RefreshAsync();
            Assert(!rowModel.IsSwitchingModel && !rowModel.HasPendingModelSwitch
                && picker.ConfirmedServiceTier == ModelServiceTiers.Fast && badge is { IsVisible: true, Kind: "LightningFast" }
                && model.SelectedMember!.AccessibleName.Contains("Fast"),
                $"matching applied receipt must confirm Fast (confirmed={picker.ConfirmedServiceTier ?? "null"}, badge={badge?.Kind}/{badge?.IsVisible}, state='{picker.StateText}', accessible='{model.SelectedMember?.AccessibleName}')");
            Assert(overflowBadge is { IsVisible: true, Kind: "LightningFast" } &&
                AutomationProperties.GetName(overflowBadge) == "Fast",
                "confirmed Fast should appear in the message metrics and activity overflow");
            ModelPickerWindowChecks.Save(window, screenshots, "model-speed-fast.png");

            state = state with
            {
                Effective = state.Effective with { ServiceTier = ModelServiceTiers.Ultrafast },
                Receipt = state.Receipt! with { ServiceTier = ModelServiceTiers.Ultrafast }
            };
            await picker.RefreshAsync();
            Assert(badge is { IsVisible: true, Kind: "LightningUltrafast" }, "a confirmed Ultrafast receipt needs the double bolt");
            Assert(overflowBadge.Kind == "LightningUltrafast",
                "Ultrafast should update the activity badge");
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
            Assert(overflowBadge is { IsVisible: true, Kind: "LightningFast" },
                "the receiver's inherited Fast mode should show the badge");

            state = state with { Online = false };
            await picker.RefreshAsync();
            Assert(!overflowBadge.IsVisible, "an offline receiver must clear the activity badge");

            // A new branch inherits the cached receiver default, not the previous branch's
            // explicit model or receipt. Its speed control must work before any session exists.
            branch = Guid.NewGuid();
            state = new RouteModelSettingsView
            {
                ProjectId = project, MembershipId = membership, BranchId = branch, AgentId = agent, ConnectorId = connector,
                Supported = true, Online = true, RouteRevision = 0, SessionActive = false, Catalog = catalog,
                Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
            };
            picker.SetBranch(branch);
            await picker.RefreshAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(!button.IsVisible && !model.CycleSpeedCommand.CanExecute(null) && !model.HasDraft,
                "a missing native default must not guess speed capability from the catalog");

            var cached = new ReceiverNativeModelDefault { Provider = "openai", ModelId = sol, ReasoningEffort = "high" };
            state = state with { Catalog = catalog with { NativeDefault = cached with { Provider = null, ModelId = astra } } };
            await picker.RefreshAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(!button.IsVisible, "an ambiguous provider-less native model must not borrow another provider's speeds");
            state = state with { Catalog = catalog with { NativeDefault = cached with { Provider = "mirror", ModelId = astra } } };
            await picker.RefreshAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(!button.IsVisible, "an inherited model without speed capability must not show the speed selector");

            state = state with { Catalog = catalog with { NativeDefault = cached } };
            await picker.RefreshAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(button.IsVisible && buttonIcon.Kind == "Lightning" && !model.HasDraft,
                "the inherited model with an exact provider must expose its advertised speeds");

            // Codex can report its native provider while the configured catalog uses
            // a unique unqualified model id. Use that catalog identity for the override.
            var firstTurnCatalog = catalog with
            {
                NativeDefault = cached,
                Models = [catalog.Models[0], catalog.Models[1] with { Provider = null }, catalog.Models[2]]
            };
            state = state with { Catalog = firstTurnCatalog };
            await picker.RefreshAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(button is { IsVisible: true, IsEnabled: true, Focusable: true }
                && buttonIcon.Kind == "Lightning" && title.Text == "Standard" && titleText.Text == Loc.T("Chat.0728")
                && model.ActiveStateText == "会话尚未启动" && model.EffortSteps.Single(step => step.IsCurrent).Value == "high"
                && !model.HasDraft && !model.CanApply && picker.ConfirmedServiceTier is null
                && !badge!.IsVisible && !overflowBadge.IsVisible,
                "the first-session preview must expose speed without creating or confirming an override");
            ModelPickerWindowChecks.Save(window, screenshots, "model-speed-first-session.png");

            await InvokeSpeedAsync();
            Assert(buttonIcon.Kind == "LightningFast" && title.Text == "Fast" && model.CanApply
                && picker.DraftModelId == sol && picker.DraftProvider is null && picker.DraftEffort == "high"
                && picker.DraftServiceTier == ModelServiceTiers.Fast && writes == 1 && badge!.IsVisible,
                "cycling the first-session speed must stage the same model and effort without submitting");
            await InvokeSpeedAsync();
            Assert(buttonIcon.Kind == "Lightning" && !model.HasDraft && !model.CanApply && writes == 1,
                "cycling back to the native default speed must discard a speed-only draft");

            state = state with
            {
                Catalog = firstTurnCatalog with
                {
                    Models = [firstTurnCatalog.Models[0],
                        firstTurnCatalog.Models[1] with { DefaultServiceTier = ModelServiceTiers.Fast }, firstTurnCatalog.Models[2]]
                }
            };
            await picker.RefreshAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(buttonIcon.Kind == "LightningFast" && title.Text == "Fast" && !model.HasDraft && !badge!.IsVisible,
                "the native default speed must be previewed, not mistaken for confirmed acceleration");
            await InvokeSpeedAsync();
            Assert(buttonIcon.Kind == "Lightning" && picker.DraftServiceTier == ModelServiceTiers.Standard && model.CanApply,
                "turning off a native Fast default should stage an explicit Standard override");
            await InvokeSpeedAsync();
            Assert(!model.HasDraft && buttonIcon.Kind == "LightningFast",
                "returning to an inherited Fast speed should restore inheritance");

            state = state with { Catalog = firstTurnCatalog };
            await picker.RefreshAsync();
            await InvokeSpeedAsync();
            picker.SetDraftEffort("medium");
            await InvokeSpeedAsync();
            Assert(model.CanApply && picker.DraftEffort == "medium" && picker.DraftServiceTier is null,
                "returning to the inherited speed must not discard a deliberate effort change");
            picker.ResetDraft();

            await InvokeSpeedAsync();
            await model.SaveAsync();
            Assert(submitted is { Provider: null, ModelId: sol, ReasoningEffort: "high", ServiceTier: ModelServiceTiers.Fast }
                && submitted.BranchId == branch && !model.HasDraft && picker.ConfirmedServiceTier is null
                && !model.SelectedMember!.HasConfirmedAcceleration && !overflowBadge.IsVisible
                && model.ActiveStateText.Contains("会话启动时使用"),
                "Saving before the first input must save the branch speed intent without claiming it is applied");

            state = state with { SessionActive = true, ReceiverBusy = true,
                Receipt = MakeReceipt(1, "applied", null, sol, "high", ModelServiceTiers.Fast) };
            await picker.RefreshAsync();
            await InvokeSpeedAsync();
            Assert(picker.CaptureDraft() is { SpeedOnly: true }, "a tier change on a busy branch must be speed-only");
            await model.SaveAsync();
            Assert(submitted?.ServiceTier == ModelServiceTiers.Standard && state.RouteRevision == 2
                && !picker.IsWaitingForIdle && !picker.IsSwitchingModel && picker.IsPending
                && !rowModel.HasPendingModelSwitch && picker.ConfirmedServiceTier is null,
                "speed-only saves must wait for confirmation without queueing a model switch");
            state = state with { Receipt = MakeReceipt(2, "applied", null, sol, "high", ModelServiceTiers.Standard) };
            await picker.RefreshAsync();
            Assert(picker.ConfirmedServiceTier == ModelServiceTiers.Standard && !picker.IsPending,
                "a busy branch can confirm the next turn's speed");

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
