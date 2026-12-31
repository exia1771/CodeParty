using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Errors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Queries;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static class FriendModelSettingsChecks
{
    public static void Run(string? screenshots)
    {
        CheckSelectors(screenshots);
        CheckNewConversationSpeed(screenshots);
        CheckFriendCatalogRefresh();
        CheckRestoreWithdrawnSpeed();
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            CheckEditorSave(screenshots);
            CheckEditorSave(null, conflict: true);
            CheckEditorSave(null, changedDraft: true);
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
        CheckApplyDisablesImmediately();
        CheckRealReceiptsAndStaleReads();
        CheckConnectorAndFriendFences();
        CheckRetryAndOffline();
        CheckDefaultConnectorAndNativeDefaultLoaded();
        Console.WriteLine("PASS: friend model selectors, explicit connector identity, receipt states, deferred application and late-result fences");
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }

    private static void CheckEditorSave(string? screenshots, bool conflict = false, bool changedDraft = false)
    {
        using var f = new Fixture();
        var shell = new MainWindowViewModel(new Info(),
            ModelSettingsServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ModelSettingsServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)), f.Admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            new AvatarStore(Path.GetTempPath()));
        var editor = new EditFriendDialog { DataContext = shell };
        var window = new Window { Content = editor, Width = 520, Height = 720, ShowActivated = false, ShowInTaskbar = false };
        void OpenEditor()
        {
            shell.SelectedFriend = new MemberViewModel("测试好友", "成员", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
                { AgentId = f.Agent, Version = 1 };
            shell.OpenEditFriendCommand.Execute(null);
            var vm = shell.FriendModelSettings;
            Until(() => !vm.IsLoading);
            Assert(shell.IsEditFriendOpen && vm.Models.Count > 0, $"editor did not load: open={shell.IsEditFriendOpen}, connectors={vm.Connectors.Count}, selected={vm.SelectedConnector is not null}, reads={f.Reads}, status={vm.Status}, error={vm.Error}");
            var settings = shell.FriendModelSettings;
            settings.SelectedModel = settings.Models[1];
            settings.SelectedEffort = settings.Efforts[1];
        }
        try
        {
            window.Show();
            OpenEditor();
            shell.EditFriend.Name = "应放弃";
            shell.CloseEditFriendCommand.Execute(null);
            Assert(!shell.IsEditFriendOpen && f.ProfileUpdates == 0 && f.Requests.Count == 0, "cancel submitted profile or model");
            OpenEditor();
            if (conflict)
            {
                shell.EditFriend.ExtraPrompt = "合成测试";
                f.Conflict = true;
                shell.EditFriend.SubmitCommand.Execute(null);
                Until(() => !shell.EditFriend.IsBusy);
                Assert(shell.IsEditFriendOpen && shell.EditFriend.Error is not null && f.Requests.Count == 0 &&
                    shell.EditFriend.Name == "外部改名" && shell.EditFriend.ExpectedVersion == 2 && shell.FriendModelSettings.HasDraft,
                    "a conflicting profile submitted the model or kept the old, untouched name");
                shell.EditFriend.SubmitCommand.Execute(null);
                Until(() => !shell.EditFriend.IsBusy);
                Assert(!shell.IsEditFriendOpen && f.LastEdit is { ExpectedVersion: 2, Name: "外部改名" } &&
                    f.Requests.Count == 1, "retry overwrote an external rename or lost the model");
                return;
            }
            shell.EditFriend.Name = "新名字";
            if (changedDraft)
            {
                f.ProfileGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                shell.EditFriend.SubmitCommand.Execute(null);
                Until(() => f.ProfileUpdates == 1);
                var settings = shell.FriendModelSettings;
                settings.SelectedEffort = settings.Efforts[0];
                f.ProfileGate.SetResult();
                Until(() => !shell.EditFriend.IsBusy);
                Assert(shell.EditFriend.Error is not null && shell.IsEditFriendOpen && f.Requests.Count == 0 && settings.HasDraft,
                    "profile save submitted a different model draft");
                return;
            }
            Drain();
            if (screenshots is not null)
            {
                window.UpdateLayout();
                var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                image.Render(window);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(screenshots, "friend-editor-draft.png"));
                png.Save(file);
            }
            f.FailSubmit = true;
            shell.EditFriend.SubmitCommand.Execute(null);
            Until(() => !shell.EditFriend.IsBusy);
            Assert(shell.IsEditFriendOpen && shell.EditFriend.Error is not null && f.ProfileUpdates == 1 &&
                shell.FriendModelSettings.HasDraft && f.Requests.Count == 1 && shell.EditFriend.ExpectedVersion == 2,
                "partial save did not retain the draft, version and error");
            Wait(shell.FriendModelSettings.RefreshAsync());
            shell.EditFriend.SubmitCommand.Execute(null);
            Until(() => !shell.EditFriend.IsBusy);
            Assert(!shell.IsEditFriendOpen && f.ProfileUpdates == 1 && f.Requests.Count == 2
                && f.Requests[0].Key == f.Requests[1].Key && f.Requests[1].Command is { ModelId: "synthetic-b", ReasoningEffort: "max" },
                "saving the editor did not retry just the unsaved model");
        }
        finally { window.Close(); shell.Shutdown(); }
    }

    private static void CheckSelectors(string? screenshots)
    {
        using var f = new Fixture(twoConnectors: true);
        Wait(f.Model.OpenAsync(f.Agent, f.Team));
        Assert(f.Model.SelectedConnector is null && f.Reads == 0 && !f.Model.CanApply,
            "multiple connectors were implicitly selected or queried");
        f.Model.SelectedConnector = f.Model.Connectors[0];
        Until(() => f.Model.Models.Count == 3 && !f.Model.IsLoading);
        Assert(f.Requests.Count == 0 && !f.Model.CanApply, "loading issued a model command or silently selected a model");
        var panel = new FriendModelSettingsPanel { DataContext = f.Model };
        var window = new Window { Content = panel, Width = 490, Height = 650, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic friend model settings check" };
        window.Show();
        try
        {
            Drain();
            var model = (ComboBox)panel.FindName("ModelPicker");
            var effort = (ModelEffortTrack)panel.FindName("EffortPicker");
            Assert(new ComboBoxAutomationPeer(model).GetName() == "好友模型" && model.Focusable,
                "model selector lost its accessible name or keyboard navigation");
            Assert(AutomationProperties.GetName(effort) == "好友思考级别", "effort selector lost its accessible name");
            model.SelectedIndex = 0;
            Drain();
            Assert(f.Model.SelectedModel?.ModelId == "synthetic-a" && f.Model.Efforts.Select(item => item.Value).SequenceEqual(["", "low"]),
                "native model selection did not update its allowed effort list");
            Assert(f.Model.SelectedEffort?.Value == "" && f.Model.SelectedEffort.DisplayName == "提供方默认", "empty effort lost its native default meaning");
            Assert(effort.IsVisible && effort.EffortStepsList.Children.Count == 2 && !effort.ModelSpeedButton.IsVisible,
                "a receiver without speed support lost its effort track or gained a speed action");
            model.SelectedIndex = 1;
            Drain();
            Assert(f.Model.Efforts.Select(item => item.Value).SequenceEqual(["high", "max"]) && f.Model.SelectedEffort?.Value == "high",
                "changing model retained an effort outside the new model's allowed list");
            model.SelectedIndex = 2;
            Drain();
            Assert(f.Model.SelectedEffort is null && f.Model.HasNoAdjustableEffort && !effort.IsVisible && f.Model.CanApply,
                "model with no adjustable effort did not produce null or kept the effort picker visible");
            model.SelectedIndex = 1;
            Drain();
            if (screenshots is not null)
            {
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth), (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(panel);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(screenshots, "friend-model-settings.png"));
                encoder.Save(stream);
            }
        }
        finally { window.Close(); }
        f.Model.Close();
        Assert(f.Requests.Count == 0 && !f.Model.HasDraft, "cancel sent the selection or left a draft pending");
    }

    private static void CheckNewConversationSpeed(string? screenshots)
    {
        using var f = new Fixture(responding: true);
        f.View = f.View with
        {
            NewConversationServiceTierRevision = 0,
            Catalog = new ReceiverModelCatalog
            {
                Version = "synthetic-speeds",
                Models = [
                    new() { ModelId = "gpt-6.3-astra", ReasoningEfforts = ["medium", "low", "high", "xhigh", "max", "ultra", "persistent"],
                        ServiceTiers = ["fast", "ultrafast"], DefaultServiceTier = "fast" },
                    new() { ModelId = "synthetic-small", ReasoningEfforts = [], ServiceTiers = ["fast"] },
                    new() { ModelId = "synthetic-legacy", ReasoningEfforts = ["high"] }],
                NativeDefault = new ReceiverNativeModelDefault { Provider = "openai", ModelId = "gpt-6.3-astra", ReasoningEffort = "HIGH" }
            }
        };
        Open(f);
        var vm = f.Model;
        var panel = new FriendModelSettingsPanel { DataContext = vm, VerticalAlignment = VerticalAlignment.Top };
        var window = new Window { Width = 560, Height = 270, Content = panel, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic new conversation speed" };
        window.Show();
        try
        {
            Drain();
            var track = (ModelEffortTrack)panel.FindName("EffortPicker");
            var model = (ComboBox)panel.FindName("ModelPicker");
            var speed = track.ModelSpeedButton;
            var inherit = (Button)panel.FindName("InheritSpeed");
            Assert(!vm.HasDraft && vm.CaptureDraft() is null && track.IsVisible && speed.IsVisible && !inherit.IsVisible
                && track.Tone is { Note: "E4", Tempo: "Andante", Bpm: 88 } && track.State?.Brand == "OpenAI"
                && track.State.SpeedIcon == "LightningFast" && track.EffortStepsList.Children.Count == 7
                && track.EffortStepsList.Children[0] is Button { Tag: "low" } && panel.ActualHeight <= 172,
                $"the native model, effort or new-conversation speed was not previewed in one compact card ({panel.RenderSize})");
            Assert(track.IsSpeedFlowActive == (!Motion.IsReduced && !SystemParameters.HighContrast),
                "the new conversation speed waveform ignored motion preferences");
            UiPhase1Checks.Save(panel, screenshots, "friend-model-wave.png");
            model.IsDropDownOpen = true;
            Drain();
            Assert(model.ItemContainerGenerator.ContainerFromIndex(1) is ComboBoxItem { IsVisible: true },
                "the native model menu did not open");
            Assert(panel.TryHandleEscape() && !model.IsDropDownOpen && !panel.TryHandleEscape(),
                "Escape did not dismiss only the model menu");
            Drain();

            void Invoke(Button button)
            {
                Assert(button.IsVisible && button.IsEnabled && button.Focusable, "model action is inaccessible");
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }
            Invoke((Button)track.EffortStepsList.Children[0]);
            Assert(vm.IsDeferred && vm.HasDraft && vm.SelectedEffort?.Value == "low", "an effort change lost its deferred indicator");
            Invoke((Button)track.EffortStepsList.Children[2]);
            Assert(!vm.HasDraft && !vm.CanApply && vm.SelectedEffort?.Value == "high",
                "returning to the normalized native selection still targeted existing conversations");
            Invoke(speed);
            Assert(track.State?.SpeedIcon == "LightningUltrafast" && vm.HasDraft && !vm.IsDeferred && f.Requests.Count == 0 &&
                vm.CaptureDraft()?.Command is { ModelId: null, ReasoningEffort: null, Provider: null,
                    NewConversationServiceTier: "ultrafast", ExpectedNewConversationServiceTierRevision: 0 },
                "a speed-only edit would change existing model settings or was sent before Save");
            Invoke(inherit);
            Assert(!vm.HasDraft && !inherit.IsVisible && track.State?.SpeedIcon == "LightningFast" && f.Requests.Count == 0,
                "restoring an unsaved speed should discard the draft without writing a native preference");
            Invoke(speed);
            Invoke(speed);
            Assert(track.State?.SpeedIcon == "Lightning" && !track.IsSpeedFlowActive, "standard speed retained the accelerated animation");
            var reduced = Motion.IsReduced;
            try
            {
                Motion.SetUserReduced(true);
                Invoke(track.EffortThumb);
                Assert(track.State?.SpeedIcon == "LightningFast" && !track.IsSpeedFlowActive
                    && track.SpeedBackground.Background is SolidColorBrush { HasAnimatedProperties: false },
                    "the speed pill ignored reduced motion");
            }
            finally { Motion.SetUserReduced(reduced); }
            Assert(!vm.HasDraft, "cycling back to the inherited speed left an edit");
            Invoke(speed);
            Wait(vm.SaveDraftAsync(vm.CaptureDraft()));
            Assert(!vm.HasDraft && f.View is { Desired: null, Revision: 0, NewConversationServiceTier: "ultrafast",
                NewConversationServiceTierRevision: 1 } && f.Requests.Count == 1,
                "speed-only Save changed the connector intent or did not persist the new default");

            Invoke((Button)track.EffortStepsList.Children[3]);
            Assert(vm.SelectedEffort?.Value == "xhigh" && track.Tone?.Note == "F4", "clicking an effort mark did not update the draft");
            var end = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(track)!, Environment.TickCount, Key.End)
                { RoutedEvent = UIElement.PreviewKeyDownEvent };
            track.RaiseEvent(end);
            Drain();
            Assert(end.Handled && vm.SelectedEffort?.Value == "persistent", "End did not select the last advertised effort");
            Invoke(speed);
            Assert(vm.CaptureDraft()?.Command is { ModelId: "gpt-6.3-astra", ReasoningEffort: "persistent",
                NewConversationServiceTier: "default", ExpectedNewConversationServiceTierRevision: 1 },
                "combined draft lost its effort or explicit Standard selection");
            Wait(vm.ApplyAsync());
            Assert(!vm.HasDraft && f.View.Revision == 1 && f.View.NewConversationServiceTierRevision == 2,
                "combined model and speed save remained dirty");
            Invoke(inherit);
            Wait(vm.RefreshAsync());
            Assert(vm.HasDraft && vm.CanApply && !inherit.IsVisible && track.State?.SpeedIcon == "LightningFast"
                && vm.CaptureDraft()?.Command is { ModelId: null, NewConversationServiceTier: null,
                    ExpectedNewConversationServiceTierRevision: 2 },
                "restoring the native speed did not replace explicit Standard with an unsaved clear");
            Invoke(speed);
            Invoke(speed);
            Assert(!vm.HasDraft && inherit.IsVisible && track.State?.SpeedIcon == "Lightning",
                "selecting the saved speed did not cancel the pending clear");

            window.Width = 360;
            Drain();
            Assert(model.ActualWidth > 90 && track.TrackScroll.ScrollableWidth == 0,
                "the seven short effort labels or model selection did not fit at narrow width");
            Invoke(speed);
            f.View = f.View with { NewConversationServiceTierRevision = 3, NewConversationServiceTier = "ultrafast" };
            Wait(vm.RefreshAsync());
            Assert(vm.HasDraft && !vm.CanApply && vm.CaptureDraft() is null && vm.Failure is not null,
                "a polling update silently rebased a pending speed edit");
            model.SelectedIndex = 1;
            Drain();
            Assert(vm.SelectedEffort is null && speed.IsVisible && track.Tone is null,
                "a model with speed but no adjustable effort lost its speed action");
            Invoke(speed);
            Assert(vm.CaptureDraft()?.Command is { ModelId: "synthetic-small", ReasoningEffort: null,
                NewConversationServiceTier: "fast" }, "a withdrawn speed leaked onto the next model");
            model.SelectedIndex = 2;
            Drain();
            Assert(track.IsVisible && !speed.IsVisible && vm.CaptureDraft()?.Command is { ExpectedNewConversationServiceTierRevision: null },
                "an unsupported model retained another model's speed draft");
            model.SelectedIndex = 0;
            vm.SetDefaultConnectorId(Guid.NewGuid());
            Drain();
            Assert(speed.IsVisible && !speed.IsEnabled && !inherit.IsVisible && track.State?.Speed?.Description == Loc.T("Settings.FriendSpeedDefaultOnly"),
                "a non-default receiver should explain why its speed cannot be saved");
            vm.SetDefaultConnectorId(vm.SelectedConnector!.ConnectorId, selectIfPresent: true);
            Drain();
            Assert(speed.IsVisible && speed.IsEnabled, "the speed action did not return when the receiver became the default");
            f.View = f.View with { Online = false };
            Wait(vm.RefreshAsync());
            Drain();
            Assert(!model.IsEnabled && !track.IsEnabled && !speed.IsEnabled && !inherit.IsEnabled,
                "offline speed or effort was editable");
            f.View = f.View with { Online = true, NewConversationServiceTierRevision = null };
            Wait(vm.RefreshAsync());
            Drain();
            Assert(track.IsVisible && speed.IsVisible && !speed.IsEnabled && !inherit.IsVisible &&
                track.State?.Speed?.Description == Loc.T("Settings.FriendSpeedUnavailable"),
                "a legacy Hub should show advertised speed without offering an unsupported edit");
            ((IModelEffortEditor)vm).CycleSpeed();
            Assert(vm.CaptureDraft()?.Command.ExpectedNewConversationServiceTierRevision is null, "read-only speed created a draft");
        }
        finally { window.Close(); }
    }

    private static void CheckFriendCatalogRefresh()
    {
        using var f = new Fixture(catalogRefresh: true);
        var vm = f.Model;
        Wait(vm.OpenAsync(f.Agent, f.Team));
        Until(() => f.CatalogRequests == 1);
        Assert(vm.HasModels && !vm.IsLoading, "the cached profile was hidden during the native catalog read");
        f.View = f.View with
        {
            CatalogFresh = true,
            NewConversationServiceTierRevision = 0,
            Catalog = new ReceiverModelCatalog
            {
                Version = "live",
                Models = [new() { ModelId = "gpt-6.2-sol", ReasoningEfforts = ["high"], ServiceTiers = ["ultrafast"] }],
                NativeDefault = new ReceiverNativeModelDefault { ModelId = "gpt-6.2-sol", ReasoningEffort = "high" }
            }
        };
        f.CatalogResult.SetResult(f.View);
        Until(() => vm.Row is { HasSpeed: true, SpeedAvailable: true });
        Wait(vm.RefreshAsync());
        Assert(f.CatalogRequests == 1, "receipt polling triggered a native refresh");
        vm.Close();
        Wait(vm.OpenAsync(f.Agent, f.Team));
        Until(() => vm.Row is { HasSpeed: true, SpeedAvailable: true } && vm.RefreshCommand.CanExecute(null));
        Assert(f.CatalogRequests == 1, "a warm shared catalog woke the receiver on reopening the friend");
        ((IModelEffortEditor)vm).CycleSpeed();
        Assert(vm.CaptureDraft()?.Command is { NewConversationServiceTier: "ultrafast", ExpectedNewConversationServiceTierRevision: 0 },
            "an ultrafast-only catalog did not unlock the speed selector");
        vm.RefreshCommand.Execute(null);
        Until(() => f.CatalogRequests == 2 && vm.RefreshCommand.CanExecute(null));
        Assert(vm.HasDraft, "manual catalog refresh erased the draft");
    }

    private static void CheckRestoreWithdrawnSpeed()
    {
        using var f = new Fixture();
        Open(f);
        var vm = f.Model;
        var desired = new ReceiverModelSelection { ModelId = "withdrawn", Revision = 5, ReasoningEffort = "high" };
        f.View = f.View with
        {
            Catalog = new ReceiverModelCatalog { Version = "empty", Models = [] },
            Desired = desired, Revision = desired.Revision, NewConversationServiceTier = "fast",
            NewConversationServiceTierRevision = 7
        };
        Wait(vm.RefreshAsync());
        Assert(vm.SelectedModel is null && vm.ShowInheritSpeed && vm.InheritSpeedCommand.CanExecute(null),
            "a withdrawn model trapped a saved speed override");
        vm.InheritSpeedCommand.Execute(null);
        var draft = vm.CaptureDraft() ?? throw new InvalidOperationException("missing native speed restore draft");
        var json = System.Text.Json.JsonSerializer.SerializeToElement(draft.Command);
        Assert(draft.Command is { ModelId: null, Provider: null, ReasoningEffort: null, ExpectedRevision: 5 }
            && json.GetProperty("expected_new_conversation_service_tier_revision").GetInt64() == 7
            && !json.TryGetProperty("new_conversation_service_tier", out _),
            "a speed clear must omit the tier and carry only the original revision guards");
        f.View = f.View with { NewConversationServiceTier = "default", NewConversationServiceTierRevision = 8 };
        Wait(vm.RefreshAsync());
        Assert(vm.HasDraft && !vm.CanApply && vm.ShowInheritSpeed && vm.Failure is not null,
            "an external speed change silently rebased an unsaved clear");
        Wait(vm.SaveDraftAsync(draft));
        Assert(f.Requests.Count == 0, "a stale clear overwrote a newer choice");
        vm.InheritSpeedCommand.Execute(null);
        Wait(vm.SaveDraftAsync(vm.CaptureDraft()));
        Assert(!vm.HasDraft && !vm.ShowInheritSpeed && f.Requests.Count == 1
            && f.View is { NewConversationServiceTier: null, NewConversationServiceTierRevision: 9, Revision: 5 }
            && f.View.Desired == desired, "restoring native speed changed the existing connector model intent");
    }

    private static void CheckApplyDisablesImmediately()
    {
        using var f = new Fixture();
        Open(f);
        Select(f, "synthetic-b", "high");
        var panel = new FriendModelSettingsPanel { DataContext = f.Model };
        var window = new Window { Content = panel, Width = 490, Height = 650, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic model submission check" };
        window.Show();
        try
        {
            Drain();
            var model = (ComboBox)panel.FindName("ModelPicker");
            Assert(panel.FindName("ApplyModelButton") is null && model.IsEnabled && f.Model.HasDraft,
                "model draft requires a separate apply action or cannot be edited");
            f.BlockSubmit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var submit = f.Model.SaveDraftAsync(f.Model.CaptureDraft());
            Assert(f.Model.IsSubmitting && !f.Model.CanApply, "submission did not synchronously close the duplicate-submit gate");
            Drain();
            Assert(!model.IsEnabled, "the editor stayed enabled during submission");
            Wait(f.Model.ApplyAsync());
            Until(() => f.Requests.Count == 1);
            f.View = f.View with { Revision = 1, Desired = new ReceiverModelSelection
                { Revision = 1, ModelId = "synthetic-b", ReasoningEffort = "high" }, Receipt = null };
            f.BlockSubmit.SetResult(Result(f.View));
            Wait(submit);
            Drain();
            Assert(!f.Model.IsSubmitting && !f.Model.HasDraft && !f.Model.CanApply, "request acceptance re-enabled a duplicate pending choice");
            Wait(f.Model.ApplyAsync());
            Assert(f.Requests.Count == 1, "the pending selection was submitted twice");
            f.View = f.View with { Receipt = Receipt(f.View, "deferred", 0, 1) };
            Wait(f.Model.RefreshAsync());
            Drain();
            Assert(!f.Model.CanApply && ((TextBlock)panel.FindName("DeferredHint")).IsVisible && f.Model.Hint is null,
                "deferred state did not show just the header indicator");
            f.View = f.View with { Receipt = Receipt(f.View, "applied", 1, 0) };
            Wait(f.Model.RefreshAsync());
            Assert(!f.Model.CanApply, "an already applied selection was offered for duplicate submission");
            Select(f, "synthetic-a", "low");
            Assert(f.Model.CanApply, "a different valid choice could not replace the current selection");
            Select(f, "synthetic-b", "high");
            f.View = f.View with { Receipt = Receipt(f.View, "failed", 0, 1) with { ErrorCode = "native_rejected" } };
            Wait(f.Model.RefreshAsync());
            Assert(f.Model.CanApply, "a failed selection could not be retried");
        }
        finally { f.BlockSubmit?.TrySetResult(Result(f.View)); window.Close(); }
    }

    private static void CheckRealReceiptsAndStaleReads()
    {
        using var f = new Fixture();
        Open(f);
        Select(f, "synthetic-b", "max");
        var blocked = new TaskCompletionSource<ReceiverModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.NextRead = blocked;
        var oldRead = f.Model.RefreshAsync();
        Until(() => f.PendingReadStarted);
        Wait(f.Model.ApplyAsync());
        Assert(f.Requests.Single().Command.ModelId == "synthetic-b" && f.Requests[0].Command.ReasoningEffort == "max", "wrong selection submitted");
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "request acceptance was treated as native application");
        blocked.SetResult(f.View with { Revision = 0, Desired = null });
        Wait(oldRead);
        Assert(f.Model.RequestedText.Contains("synthetic-b", StringComparison.Ordinal), "a pre-submit read replaced the accepted revision");
        f.View = f.View with { Receipt = Receipt(f.View, "deferred", applied: 1, pending: 2) };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Status.Contains("回复结束后", StringComparison.Ordinal) && f.Model.Status.Contains("等待 2", StringComparison.Ordinal), "deferred receipt hid partial progress");
        f.View = f.View with { Receipt = Receipt(f.View, "applied", applied: 3, pending: 0) with { Revision = 0 } };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "old receipt confirmed the current request");
        f.View = f.View with { Receipt = Receipt(f.View, "applied", applied: 3, pending: 0) with { ModelId = "synthetic-a" } };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "mismatched model receipt was accepted");
        f.View = f.View with { Receipt = Receipt(f.View, "applied", applied: 3, pending: 0) };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Status.Contains("已确认", StringComparison.Ordinal), "matching complete native receipt was not shown");
        f.View = f.View with { ReceiverInstanceId = Guid.NewGuid(), Receipt = null };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "new instance inherited the previous instance's success");
        f.View = f.View with { Receipt = Receipt(f.View, "failed", applied: 1, pending: 2) with { ErrorCode = "native_rejected" } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Status.Contains("应用失败", StringComparison.Ordinal) && f.Model.Status.Contains("已应用 1", StringComparison.Ordinal), "failure was hidden or presented as rollback");
        f.View = f.View with { Catalog = new ReceiverModelCatalog { Version = "withdrawn", Models = [] },
            Receipt = Receipt(f.View, "failed", applied: 1, pending: 2) with { ErrorCode = "catalog_changed" } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Models.Count == 0 && !f.Model.CanApply
            && f.Model.Status.Contains("应用失败", StringComparison.Ordinal)
            && f.Model.Status.Contains("允许目录已更新", StringComparison.Ordinal)
            && f.Model.Status.Contains("已应用 1", StringComparison.Ordinal)
            && f.Model.Status.Contains("等待 2", StringComparison.Ordinal),
            "withdrawing the catalog hid its matching failed receipt or partial application counts");
    }

    private static void CheckConnectorAndFriendFences()
    {
        using var f = new Fixture(twoConnectors: true);
        Wait(f.Model.OpenAsync(f.Agent, f.Team));
        f.Model.SelectedConnector = f.Model.Connectors[0];
        Until(() => f.Model.Models.Count > 0);
        Select(f, "synthetic-a", "low");
        f.BlockSubmit = new TaskCompletionSource<CommandResult<ReceiverModelSettingsView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submit = f.Model.ApplyAsync();
        Until(() => f.Requests.Count == 1);
        f.Model.SelectedConnector = f.Model.Connectors[1];
        Until(() => f.Model.Models.Count > 0 && !f.Model.IsLoading);
        var second = f.Model.SelectedConnector!.ConnectorId;
        f.BlockSubmit.SetResult(Result(f.View with { Desired = new ReceiverModelSelection { Revision = 99, ModelId = "SYNTHETIC_OLD_CONNECTOR", ReasoningEffort = "low" }, Revision = 99 }));
        Wait(submit);
        Assert(f.Model.SelectedConnector.ConnectorId == second && !f.Model.RequestedText.Contains("SYNTHETIC_OLD_CONNECTOR", StringComparison.Ordinal),
            "late submit from the old connector entered the newly selected connector");
        f.NextRead = new TaskCompletionSource<ReceiverModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.PendingReadStarted = false;
        var oldQuery = f.Model.RefreshAsync();
        Until(() => f.PendingReadStarted);
        var delayed = f.LastBlockedRead!;
        f.Model.Close();
        Wait(f.Model.OpenAsync(f.OtherAgent, f.Team));
        Until(() => f.Model.Models.Count > 0);
        delayed.SetResult(f.View with { Desired = new ReceiverModelSelection { Revision = 100, ModelId = "SYNTHETIC_OLD_FRIEND" }, Revision = 100 });
        Wait(oldQuery);
        Assert(f.Model.SelectedConnector?.Connector.AgentId == f.OtherAgent && !f.Model.RequestedText.Contains("SYNTHETIC_OLD_FRIEND", StringComparison.Ordinal),
            "old friend's query entered the newly opened friend");
    }

    private static void CheckRetryAndOffline()
    {
        using var f = new Fixture();
        Open(f);
        Select(f, "synthetic-no-effort", null);
        f.FailSubmit = true;
        Wait(f.Model.ApplyAsync());
        Assert(f.Model.Error is not null && !f.Model.CanApply, "failed transport falsely confirmed submission or left stale online state writable");
        Wait(f.Model.RefreshAsync());
        Wait(f.Model.ApplyAsync());
        Assert(f.Requests.Count == 2 && f.Requests[0].Key == f.Requests[1].Key && f.Requests[1].Command.ReasoningEffort is null,
            "retry duplicated a request key or no-effort model did not submit null");
        f.View = f.View with { Online = false };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.CanApply && f.Model.Status.Contains("离线", StringComparison.Ordinal), "offline receiver remained writable");
        f.View = f.View with { Online = true, Catalog = new ReceiverModelCatalog { Version = "changed", Models = [] } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Models.Count == 0 && f.Model.SelectedModel is null && !f.Model.CanApply && !string.IsNullOrEmpty(f.Model.Hint), "removed model stayed selectable after catalog refresh");
    }

    private static void CheckDefaultConnectorAndNativeDefaultLoaded()
    {
        var team = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var c1 = new ConnectorView { ConnectorId = Guid.NewGuid(), AgentId = agent, EntryType = "http", HarnessName = "Codex", DisplayName = "备选端", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 };
        var c2 = new ConnectorView { ConnectorId = Guid.NewGuid(), AgentId = agent, EntryType = "http", HarnessName = "Claude", DisplayName = "主力工作机", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 };
        var catalog1 = new ReceiverModelCatalog
        {
            Version = "c1-v1",
            NativeDefault = new ReceiverNativeModelDefault { ModelId = "claude-sonnet", ReasoningEffort = "default" },
            Models =
            [
                new() { Provider = "anthropic", ModelId = "claude-sonnet", ReasoningEfforts = ["", "low", "high"] },
                new() { Provider = "anthropic", ModelId = "claude-opus", ReasoningEfforts = ["high"] }
            ]
        };
        var catalog2NoNative = new ReceiverModelCatalog
        {
            Version = "c2-v1",
            NativeDefault = null,
            Models =
            [
                new() { Provider = "openai", ModelId = "gpt-5", ReasoningEfforts = ["low", "medium", "high"] },
                new() { Provider = "openai", ModelId = "gpt-5-mini", ReasoningEfforts = [] }
            ]
        };
        var catalog2WithNative = catalog2NoNative with
        {
            NativeDefault = new ReceiverNativeModelDefault { Provider = "openai", ModelId = "gpt-5", ReasoningEffort = "medium" }
        };
        var c2ReturnsNative = false;

        var admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                return Task.FromResult(new ConnectorsResult { Connectors = [c1, c2] });
            if (method.Name == nameof(IAdminService.GetReceiverModelSettingsAsync))
            {
                var id = (Guid)args![0]!;
                return Task.FromResult(id == c1.ConnectorId
                    ? new ReceiverModelSettingsView { ConnectorId = c1.ConnectorId, ReceiverInstanceId = Guid.NewGuid(), Online = true, Catalog = catalog1 }
                    : new ReceiverModelSettingsView { ConnectorId = c2.ConnectorId, ReceiverInstanceId = Guid.NewGuid(), Online = true, Catalog = c2ReturnsNative ? catalog2WithNative : catalog2NoNative });
            }
            throw new NotSupportedException(method.Name);
        });
        var gateway = new ServiceGateway(
            ModelSettingsServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ModelSettingsServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)));
        var model = new FriendModelSettingsViewModel(gateway);
        var originalChoice = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            Wait(model.OpenAsync(agent, team, c2.ConnectorId));
            Until(() => model.SelectedConnector?.ConnectorId == c2.ConnectorId && !model.IsLoading && model.Models.Count == 2);
            Assert(model.Connectors[0].ConnectorId == c2.ConnectorId && model.Connectors[0].IsDefault
                && model.Connectors[0].DisplayName.Contains("默认", StringComparison.Ordinal),
                "default connector was not prioritized/labeled in FriendModelSettings");
            Assert(model.SelectedModel is null, "missing NativeDefault should keep model unselected until reported");

            // Same Catalog.Version later arrives with NativeDefault -> populates model & effort immediately.
            c2ReturnsNative = true;
            Wait(model.RefreshAsync());
            Assert(model.SelectedModel?.ModelId == "gpt-5" && model.SelectedEffort?.Value == "medium"
                && model.RequestedText.Contains("openai · gpt-5", StringComparison.Ordinal)
                && model.RequestedText.Contains("medium", StringComparison.Ordinal),
                $"same-version NativeDefault update was not loaded (model={model.SelectedModel?.ModelId}, effort={model.SelectedEffort?.Value}, requested={model.RequestedText})");

            // Switching default connector immediately switches SelectedConnector and matches null-provider + "default" effort.
            model.SetDefaultConnectorId(c1.ConnectorId, selectIfPresent: true);
            Until(() => model.SelectedConnector?.ConnectorId == c1.ConnectorId && !model.IsLoading && model.Models.Count == 2);
            Assert(model.SelectedModel?.ModelId == "claude-sonnet" && model.SelectedModel.Provider == "anthropic"
                && model.SelectedEffort?.Value == "",
                $"switching default connector failed null-provider unique match or default effort normalization (model={model.SelectedModel?.ModelId}, effort='{model.SelectedEffort?.Value}')");

            var panel = new FriendModelSettingsPanel { DataContext = model };
            var window = new Window { Content = panel, Width = 360, Height = 560, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                Drain();
                var modelCombo = (ComboBox)panel.FindName("ModelPicker");
                var effortTrack = (ModelEffortTrack)panel.FindName("EffortPicker");
                Assert(modelCombo.SelectedItem is FriendModelChoice { ModelId: "claude-sonnet" }
                    && effortTrack.State is { SelectedIndex: >= 0 } row && row.Efforts[row.SelectedIndex].Value == "",
                    "FriendModelSettingsPanel did not bind the default receiver's loaded model and effort");

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                Assert(model.Connectors.First(c => c.ConnectorId == c1.ConnectorId).DisplayName.Contains("(Default)", StringComparison.Ordinal)
                    && model.RequestedText.StartsWith("Receiver default:", StringComparison.Ordinal),
                    $"English localization broken for default connector / native default text: '{model.RequestedText}'");
            }
            finally { window.Close(); }
        }
        finally
        {
            model.Close();
            AppLocalization.Current.Apply(originalChoice);
        }
    }

    private static void Open(Fixture f)
    {
        Wait(f.Model.OpenAsync(f.Agent, f.Team));
        Until(() => f.Model.Models.Count == 3 && !f.Model.IsLoading);
    }

    private static void Select(Fixture f, string model, string? effort)
    {
        f.Model.SelectedModel = f.Model.Models.Single(item => item.ModelId == model);
        f.Model.SelectedEffort = f.Model.Efforts.FirstOrDefault(item => item.Value == effort);
    }

    private static ReceiverModelReceipt Receipt(ReceiverModelSettingsView view, string state, int applied, int pending) => new()
    { Revision = view.Revision, ModelId = view.Desired!.ModelId, ReasoningEffort = view.Desired.ReasoningEffort, State = state, AppliedRoutes = applied, PendingRoutes = pending };
    private static CommandResult<ReceiverModelSettingsView> Result(ReceiverModelSettingsView view) => new()
    { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = view };
    private static void Wait(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Synthetic model settings check timed out.");
            Drain();
            Thread.Sleep(1);
        }
    }
    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Fixture : IDisposable
    {
        public Guid Team { get; } = Guid.NewGuid();
        public Guid Agent { get; } = Guid.NewGuid();
        public Guid OtherAgent { get; } = Guid.NewGuid();
        public FriendModelSettingsViewModel Model { get; }
        public ReceiverModelSettingsView View;
        public IAdminService Admin { get; }
        public int ProfileUpdates;
        public bool Conflict;
        public UpdateAgentCommand? LastEdit;
        public TaskCompletionSource? ProfileGate;
        public int Reads;
        public bool PendingReadStarted;
        public bool FailSubmit;
        public TaskCompletionSource<ReceiverModelSettingsView>? NextRead;
        public TaskCompletionSource<ReceiverModelSettingsView>? LastBlockedRead;
        public TaskCompletionSource<CommandResult<ReceiverModelSettingsView>>? BlockSubmit;
        public List<(RequestReceiverModelSettingsCommand Command, string Key)> Requests { get; } = [];

        public int CatalogRequests;
        public TaskCompletionSource<ReceiverModelSettingsView> CatalogResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Fixture(bool twoConnectors = false, bool responding = false, bool catalogRefresh = false)
        {
            var connectors = new List<ConnectorView> { Connector(Agent), Connector(OtherAgent) };
            if (twoConnectors) connectors.Insert(1, Connector(Agent));
            View = new ReceiverModelSettingsView { ConnectorId = connectors[0].ConnectorId, ReceiverInstanceId = Guid.NewGuid(), Online = true,
                Catalog = new ReceiverModelCatalog { Version = "synthetic-catalog", Models = [
                    new() { ModelId = "synthetic-a", ReasoningEfforts = ["", "low"] },
                    new() { ModelId = "synthetic-b", ReasoningEfforts = ["high", "max"] },
                    new() { ModelId = "synthetic-no-effort", ReasoningEfforts = [] }] } };
            var admin = Admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetTeamsAsync)) return Task.FromResult(new TeamsResult
                    { Teams = [new TeamView { TeamId = Team, Name = "测试", CreatedAt = DateTimeOffset.UtcNow }] });
                if (method.Name == nameof(IAdminService.GetTeamRolesAsync)) return Task.FromResult(new TeamRolesResult { Roles = [] });
                AgentAdminView Friend(string name, int version) => new()
                {
                    AgentId = Agent, TeamId = Team, Version = version, Archived = false, Permissions = [],
                    Name = name, Role = "", Responsibilities = ""
                };
                if (method.Name == nameof(IAdminService.GetTeamAgentsAsync)) return Task.FromResult(new AgentsResult
                    { Agents = [Friend("外部改名", 2)] });
                if (method.Name == nameof(IAdminService.UpdateAgentAsync))
                {
                    LastEdit = (UpdateAgentCommand)args![1]!;
                    ProfileUpdates++;
                    if (Conflict && ProfileUpdates == 1)
                        throw new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "Synthetic conflict");
                    return SaveProfileAsync(LastEdit);
                }
                async Task<CommandResult<AgentAdminView>> SaveProfileAsync(UpdateAgentCommand edit)
                {
                    if (ProfileGate is not null) await ProfileGate.Task;
                    return new CommandResult<AgentAdminView> { RequestId = "synthetic", CommandId = Guid.NewGuid(),
                        Data = Friend(edit.Name!, edit.ExpectedVersion + 1) };
                }
                if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync)) return Task.FromResult(new ConnectorsResult { Connectors = connectors });
                if (method.Name == nameof(IAdminService.RefreshReceiverModelCatalogAsync))
                {
                    Interlocked.Increment(ref CatalogRequests);
                    return CatalogResult.Task;
                }
                if (method.Name == nameof(IAdminService.GetReceiverModelSettingsAsync))
                {
                    Interlocked.Increment(ref Reads);
                    if (NextRead is { } read)
                    {
                        NextRead = null; LastBlockedRead = read; PendingReadStarted = true;
                        return read.Task;
                    }
                    return Task.FromResult(View with { ConnectorId = (Guid)args![0]! });
                }
                if (method.Name == nameof(IAdminService.RequestReceiverModelSettingsAsync))
                {
                    var command = (RequestReceiverModelSettingsCommand)args![1]!;
                    Requests.Add((command, ((CommandOptions)args[2]!).IdempotencyKey));
                    if (BlockSubmit is { } pending) return pending.Task;
                    if (FailSubmit) { FailSubmit = false; return Task.FromException<CommandResult<ReceiverModelSettingsView>>(new IOException("SYNTHETIC_FIXED_FAILURE")); }
                    if (command.ModelId is { } modelId)
                        View = View with { Revision = View.Revision + 1, Desired = new ReceiverModelSelection { Revision = View.Revision + 1,
                            Provider = command.Provider, ModelId = modelId, ReasoningEffort = command.ReasoningEffort }, Receipt = null };
                    if (command.ExpectedNewConversationServiceTierRevision is { } revision)
                        View = View with { NewConversationServiceTierRevision = revision + 1,
                            NewConversationServiceTier = command.NewConversationServiceTier };
                    return Task.FromResult(Result(View with { ConnectorId = (Guid)args[0]! }));
                }
                throw new NotSupportedException(method.Name);
            });
            Model = new FriendModelSettingsViewModel(new ServiceGateway(
                ModelSettingsServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
                ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
                ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
                entries: catalogRefresh ? new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverModelCatalogRefresh = true } : null))
                { IsResponding = (_, _) => responding };
        }
        private static ConnectorView Connector(Guid agent) => new() { ConnectorId = Guid.NewGuid(), AgentId = agent, EntryType = "http",
            HarnessName = "Synthetic", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 };
        public void Dispose() => Model.Close();
    }
}

public class ModelSettingsServiceProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    public static T Make<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = Create<T, ModelSettingsServiceProxy>();
        ((ModelSettingsServiceProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}
