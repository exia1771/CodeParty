using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Settings;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class ReceiverMemoryChecks
{
    private static readonly Regex CjkRegex = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);

    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckUnsupportedHub();
        CheckRefreshWithoutSelection(screenshots);
        CheckOriginalReceivers(screenshots);
        CheckDefaultOffAndRestore(screenshots);
        CheckReceiverFailureDoesNotFakeSave();
        CheckTargetSwitchFencesLateLoadAndSave();
        CheckCatalogAndTranslations();
        Console.WriteLine("PASS: Receiver Memory switches (default/off/restore, unsupported and failed saves, real WPF light/dark screenshots)");
    }

    private static void CheckUnsupportedHub()
    {
        var service = new FakeMemoryService();
        var f = new MemoryFixture(service, supportsMemorySettings: false);
        var settings = ShowSettings(f);
        try
        {
            f.Main.AllSettings.IsMemoryCategory = true;
            WaitFor(() => f.Main.AllSettings.Memory!.IsHubUnsupported, "Hub unsupported state");
            Assert(service.GetCalls == 0, "Hub without memory_settings must never request switches");
            var host = (ReceiverMemoryView)settings.FindName("MemoryPanel");
            var banner = (Border)host.FindName("HubUnsupportedBanner");
            Assert(banner.IsVisible, "Hub unsupported banner should be visible");
        }
        finally { settings.Close(); Drain(); }
    }

    private static void CheckRefreshWithoutSelection(string? screenshots)
    {
        var language = AppLocalization.Current.Choice;
        var service = new FakeMemoryService();
        var fixture = new MemoryFixture(service, supportsMemorySettings: true) { HasProject = false };
        var vm = fixture.Main.AllSettings.Memory!;
        var window = ShowSettings(fixture);
        try
        {
            window.Width = 560;
            window.Height = 700;
            fixture.Main.AllSettings.IsMemoryCategory = true;
            var view = (ReceiverMemoryView)window.FindName("MemoryPanel");
            var header = (Border)view.FindName("MemoryHeader");
            var refresh = (Button)view.FindName("RefreshMemoryButton");
            var status = (TextBlock)view.FindName("MemoryStatus");
            var warning = (Border)view.FindName("ErrorBanner");
            var empty = (Border)view.FindName("EmptyStateCard");
            var toggle = (CheckBox)view.FindName("MemoryEnabledToggle");
            WaitFor(() => vm.IsEmpty && vm.CanRefresh && refresh.IsEnabled, "empty Memory ready to refresh");
            Pause(350);
            Assert(!vm.HasSelection && service.GetCalls == 0 && empty.IsVisible && !toggle.IsVisible,
                "an empty target list must not present switches for a nonexistent receiver");
            Assert(header.IsAncestorOf(refresh) && header.IsAncestorOf(status)
                && refresh.IsVisible && status.IsVisible && status.Text == Loc.T("Memory.Settings.NoReceiver"),
                "refresh and receiver status must remain inside the visible header");
            Save(window, screenshots, "memory-560-empty-zh.png");

            void Refresh() => ((IInvokeProvider)new ButtonAutomationPeer(refresh)
                .GetPattern(PatternInterface.Invoke)!).Invoke();

            fixture.DiscoveryFails = true;
            Refresh();
            WaitFor(() => vm.HasError && !vm.IsRefreshing && refresh.IsEnabled, "retry after failed discovery");
            Assert(!vm.HasSelection && warning.IsVisible && !empty.IsVisible && status.Text == Loc.T("Memory.Settings.Unavailable"),
                "failed discovery must retain error and refresh, not report an empty receiver list");
            Save(window, screenshots, "memory-560-discovery-error.png");
            vm.DismissErrorCommand.Execute(null);
            Drain();
            Assert(!warning.IsVisible && !empty.IsVisible && refresh.IsEnabled && status.Text == Loc.T("Memory.Settings.Unavailable"),
                "dismissing a discovery error must leave the header unsynced and refreshable");

            fixture.DiscoveryFails = false;
            fixture.HasProject = true;
            var pending = Wait<ReceiverMemorySettingsView>();
            service.GetWaits[fixture.InstanceId] = pending;
            Refresh();
            WaitFor(() => service.GetCalls == 1 && vm.IsLoading, "refresh discovers a receiver");
            Assert(!vm.CanRefresh && !toggle.IsEnabled, "loading must block overlapping refresh and edits");
            pending.SetResult(new ReceiverMemorySettingsView
            {
                ConnectorId = fixture.ConnectorId, ReceiverInstanceId = fixture.InstanceId,
                State = "failed", ErrorCode = "unavailable"
            });
            WaitFor(() => vm.HasError && !vm.IsRefreshing && refresh.IsEnabled, "retry after failed read");
            Assert(warning.IsVisible && status.Text == Loc.T("Memory.Settings.Unavailable") && !toggle.IsEnabled,
                "read failure needs visible unsynced state and disabled switches");
            Save(window, screenshots, "memory-560-offline-zh.png");
            vm.DismissErrorCommand.Execute(null);
            Drain();
            Assert(!warning.IsVisible && status.Text == Loc.T("Memory.Settings.Unavailable"),
                "dismissing a failure cannot imply loading or synchronization");
            Refresh();
            WaitFor(() => service.GetCalls == 2 && vm.CanEdit && !vm.HasError && refresh.IsEnabled, "retry restores editing");
            Assert(toggle.IsEnabled && !warning.IsVisible && !empty.IsVisible && service.UpdateCalls == 0,
                "refresh must restore the confirmed state without saving");
            Save(window, screenshots, "memory-560-zh.png");

            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            Assert(!CjkRegex.IsMatch(status.Text) && status.Text == Loc.F("Memory.Settings.Synced", 0),
                "Memory status did not follow the display language");
            Save(window, screenshots, "memory-560-en.png");
            fixture.HasProject = false;
            Refresh();
            WaitFor(() => vm.IsEmpty && !vm.HasSelection && refresh.IsEnabled, "empty again after disconnect");
            Assert(empty.IsVisible && refresh.IsVisible && !toggle.IsVisible && status.Text == Loc.T("Memory.Settings.NoReceiver"),
                "refresh disappeared when the last receiver went away");
            Save(window, screenshots, "memory-560-empty-en.png");
        }
        finally
        {
            window.Close();
            AppLocalization.Current.Apply(language);
            Drain();
        }
    }

    private static void CheckOriginalReceivers(string? screenshots)
    {
        var service = new FakeMemoryService();
        var f = new MemoryFixture(service, supportsMemorySettings: true, twoTargets: true);
        var first = f.Snapshot.Members[0];
        var second = f.Snapshot.Members[1];
        // A clone encountered first must not occupy its original's Receiver instance.
        var shared = first with
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), Name = "分支副本",
            ScopeBranchId = Guid.NewGuid()
        };
        var separate = first with
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), Name = "独立副本",
            SourceAgentId = first.AgentId, ParticipationConnectorId = Guid.NewGuid(),
            Receiver = first.Receiver! with { ReceiverInstanceId = Guid.NewGuid() }
        };
        f.Snapshot = f.Snapshot with
        {
            Members = [shared, separate, first, first with { MembershipId = Guid.NewGuid() }, second]
        };
        service.SetState(f.SecondInstanceId, State(1, false, true, true, true));
        var vm = f.Main.AllSettings.Memory!;
        var window = ShowSettings(f);
        try
        {
            f.Main.AllSettings.IsMemoryCategory = true;
            var view = (ReceiverMemoryView)window.FindName("MemoryPanel");
            var selector = (ComboBox)view.FindName("ReceiverSelector");
            var refresh = (Button)view.FindName("RefreshMemoryButton");
            void Refresh() => ((IInvokeProvider)new ButtonAutomationPeer(refresh)
                .GetPattern(PatternInterface.Invoke)!).Invoke();

            WaitFor(() => vm.CanEdit && selector.IsEnabled, "original receivers loaded");
            Assert(selector.Items.Cast<ReceiverMemoryTarget>().Select(target => target.DisplayName)
                    .SequenceEqual([first.Name, second.Name]) && vm.SelectedTarget?.ReceiverInstanceId == f.InstanceId,
                "the picker must skip clones before deduplicating Receiver instances");
            Pause(350);
            SettingsUsabilityChecks.CheckJoinedPicker(selector, screenshots, "memory-receiver-originals.png");

            selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            WaitFor(() => vm.SelectedTarget?.ReceiverInstanceId == f.SecondInstanceId && vm.CanEdit && !vm.IsEnabled,
                "second original receiver selected");
            f.Snapshot = f.Snapshot with { Members = [separate, shared, first, second with { Name = first.Name }] };
            Refresh();
            WaitFor(() => service.GetCalls == 3 && vm.CanEdit, "original receivers refreshed");
            Assert(selector.Items.Count == 2 && selector.Items.Cast<ReceiverMemoryTarget>().All(t => t.DisplayName == first.Name)
                && selector.SelectedItem is ReceiverMemoryTarget selected && selected.ReceiverInstanceId == f.SecondInstanceId
                && !vm.IsEnabled, "refresh must preserve the selected instance when two originals have the same name");
            SettingsUsabilityChecks.CheckJoinedPicker(selector, screenshots, "memory-receiver-refreshed.png");
            selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            WaitFor(() => vm.SelectedTarget?.ReceiverInstanceId == f.InstanceId && vm.CanEdit && vm.IsEnabled,
                "same-name original receiver selected");

            f.Snapshot = f.Snapshot with { Members = [shared, separate] };
            Refresh();
            WaitFor(() => vm.IsEmpty && !vm.HasSelection, "only clones remain");
            Assert(!selector.IsVisible && selector.Items.Count == 0 && service.GetCalls == 4 && service.UpdateCalls == 0,
                "a clone-only project must not offer a target or read or write its settings");
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckDefaultOffAndRestore(string? screenshots)
    {
        var service = new FakeMemoryService();
        var f = new MemoryFixture(service, supportsMemorySettings: true);
        var vm = f.Main.AllSettings.Memory!;
        var settings = ShowSettings(f);
        try
        {
            f.Main.AllSettings.IsMemoryCategory = true;
            WaitFor(() => vm.HasSelection && !vm.IsLoading && !vm.IsRefreshing, "memory switches loaded");
            Assert(vm.IsEnabled && vm.IsConversationEnabled && vm.IsFriendEnabled && vm.IsGlobalEnabled,
                "defaults must keep all previous memory behavior enabled");
            Assert(vm.StatusText.Contains("已同步", StringComparison.Ordinal), $"unexpected status: {vm.StatusText}");
            Assert(service.GetCalls == 1, "opening the page should read the switches once");
            Drain();
            var host = (ReceiverMemoryView)settings.FindName("MemoryPanel");
            var selector = (ComboBox)host.FindName("ReceiverSelector");
            var toggle = (CheckBox)host.FindName("MemoryEnabledToggle");
            var conversation = (CheckBox)host.FindName("ConversationScopeToggle");
            Assert(selector.IsEnabled && toggle.IsEnabled && conversation.IsEnabled,
                "after the initial load the real WPF selector and toggles must be enabled, not left on a stale CanEdit notification");
            Assert(toggle.IsChecked == true, "the real WPF master toggle must show the confirmed on state");
            // The settings panel has a short reveal animation; capture its settled,
            // fully enabled state instead of the first frame.
            Pause(350);
            Save(settings, screenshots, "memory-switches-default-light.png");
            SettingsUsabilityChecks.CheckJoinedPicker(selector, screenshots, "memory-receiver-drop.png");

            settings.Width = 640;
            settings.Height = 700;
            Drain();
            Pause(120);
            Save(settings, screenshots, "memory-switches-default-narrow.png");
            settings.Width = 1180;
            settings.Height = 760;
            Drain();

            Toggle(toggle);
            WaitFor(() => !vm.IsSaving && !vm.IsEnabled, "master switch off saved through UIA");
            Assert(service.UpdateCalls == 1 && service.LastUpdate is { Enabled: false },
                "turning the master switch off must send an explicit update");
            Assert(toggle.IsChecked == false, "the real WPF toggle must reflect the saved off state");
            Assert(!conversation.IsEnabled, "scope switches are subordinate to the master switch in the real window");
            Assert(!vm.CanEditScopes, "scope switches are subordinate to the master switch");
            Assert(!service.Current.Enabled, "the saved off state should be confirmed by the Receiver");
            Assert(!vm.HasError, $"off state reported an error: {vm.Error}");
            Drain();
            Save(settings, screenshots, "memory-switches-off-light.png");

            WithPalette("Dark", () => Save(settings, screenshots, "memory-switches-off-dark.png"), fluent: true);

            Toggle(toggle);
            WaitFor(() => !vm.IsSaving && vm.IsEnabled, "master switch restored through UIA");
            Assert(toggle.IsChecked == true && conversation.IsEnabled,
                "the real WPF controls must be editable again after restore");
            Assert(vm.IsConversationEnabled && vm.IsFriendEnabled && vm.IsGlobalEnabled,
                "re-enabling the master switch must restore the saved scope choices");
            Assert(service.LastUpdate is { Enabled: true }, "restore must send enabled=true without deleting notes");
        }
        finally { settings.Close(); Drain(); }
    }

    private static void CheckReceiverFailureDoesNotFakeSave()
    {
        var service = new FakeMemoryService { UpdateFailure = "unavailable" };
        var f = new MemoryFixture(service, supportsMemorySettings: true);
        var vm = f.Main.AllSettings.Memory!;
        var settings = ShowSettings(f);
        try
        {
            f.Main.AllSettings.IsMemoryCategory = true;
            WaitFor(() => vm.HasSelection && !vm.IsLoading && !vm.IsRefreshing, "memory switches loaded");
            vm.IsEnabled = false;
            WaitFor(() => !vm.IsSaving && vm.IsEnabled, "failed save reverted");
            Assert(service.UpdateCalls == 1, "one failed update should be attempted");
            Assert(vm.HasError, "a failed save must be shown as an error");
            Assert(!vm.IsReceiverUnsupported, "offline is not the same as unsupported");
            vm.DismissErrorCommand.Execute(null);
            Assert(!vm.ShowsError && vm.StatusText == Loc.T("Memory.Settings.Unavailable"),
                "dismissing a failed save cannot make the previous revision appear synchronized");
            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsRefreshing && vm.CanEdit && !vm.HasError, "successful read clears the failed save");
            Assert(vm.StatusText == Loc.F("Memory.Settings.Synced", service.Current.Revision),
                "only a fresh receipt should restore the synced status");
        }
        finally { settings.Close(); Drain(); }

        var unsupported = new FakeMemoryService { GetFailure = "unsupported" };
        var uf = new MemoryFixture(unsupported, supportsMemorySettings: true);
        var uvm = uf.Main.AllSettings.Memory!;
        var usettings = ShowSettings(uf);
        try
        {
            uf.Main.AllSettings.IsMemoryCategory = true;
            WaitFor(() => uvm.IsReceiverUnsupported, "receiver unsupported state");
            Assert(!uvm.CanEdit, "unsupported Receiver cannot be edited");
            var host = (ReceiverMemoryView)usettings.FindName("MemoryPanel");
            var banner = (Border)host.FindName("ReceiverUnsupportedBanner");
            Assert(banner.IsVisible, "receiver unsupported banner should be visible");
        }
        finally { usettings.Close(); Drain(); }
    }

    private static void CheckTargetSwitchFencesLateLoadAndSave()
    {
        var service = new FakeMemoryService();
        var f = new MemoryFixture(service, supportsMemorySettings: true, twoTargets: true);
        var vm = f.Main.AllSettings.Memory!;
        var settings = ShowSettings(f);
        try
        {
            f.Main.AllSettings.IsMemoryCategory = true;
            WaitFor(() => vm.Targets.Count == 2 && vm.HasSelection && !vm.IsLoading && !vm.IsRefreshing,
                "two receivers loaded");
            var targetA = vm.Targets.Single(target => target.ReceiverInstanceId == f.InstanceId);
            var targetB = vm.Targets.Single(target => target.ReceiverInstanceId == f.SecondInstanceId);
            Assert(ReferenceEquals(vm.SelectedTarget, targetA), "the first receiver should be selected initially");

            var saveA = Wait<ReceiverMemorySettingsView>();
            service.UpdateWaits[f.InstanceId] = saveA;
            vm.IsEnabled = false;
            WaitFor(() => vm.IsSaving, "receiver A save started");
            Assert(!vm.CanChangeTarget && !vm.CanRefresh,
                "changing target or refreshing must be disabled while a save is pending");

            var loadB = Wait<ReceiverMemorySettingsView>();
            service.GetWaits[f.SecondInstanceId] = loadB;
            vm.SelectedTarget = targetB;
            Assert(ReferenceEquals(vm.SelectedTarget, targetB) && vm.IsLoading,
                "selecting receiver B must start its own load");
            service.SetState(f.InstanceId, State(1, false, true, true, true));
            saveA.SetResult(service.Ready(f.ConnectorId, f.InstanceId));
            Drain();
            Assert(ReferenceEquals(vm.SelectedTarget, targetB), "late A save must not change the selected receiver");
            Assert(vm.IsLoading, "late A save must not clear B's loading state");
            Assert(!vm.IsSaving, "the fenced A save must not keep B's saving state latched");
            loadB.SetResult(service.Ready(f.SecondConnectorId, f.SecondInstanceId));
            WaitFor(() => !vm.IsLoading && vm.CanEdit, "receiver B loaded");
            Assert(vm.IsEnabled && service.StateFor(f.SecondInstanceId).Enabled,
                "B's confirmed switches must stay in the page after A's late receipt");
            Assert(!vm.HasError, "A's late receipt must not surface an error on B");

            // A late Load failure from A must not clear/override B or mark it unsupported.
            var loadA = Wait<ReceiverMemorySettingsView>();
            service.GetWaits[f.InstanceId] = loadA;
            vm.SelectedTarget = targetA;
            WaitFor(() => vm.IsLoading, "receiver A reload started");
            vm.SelectedTarget = targetB;
            WaitFor(() => !vm.IsLoading && ReferenceEquals(vm.SelectedTarget, targetB) && vm.CanEdit,
                "receiver B reloaded after A selection");
            loadA.SetResult(new ReceiverMemorySettingsView
            {
                ConnectorId = f.ConnectorId,
                ReceiverInstanceId = f.InstanceId,
                State = "failed",
                ErrorCode = "unsupported"
            });
            Drain();
            Assert(!vm.IsReceiverUnsupported, "late A failure must not mark B unsupported");
            Assert(vm.IsEnabled && !vm.HasError, "B's switches must survive A's late failure");
        }
        finally
        {
            settings.Close();
            Drain();
        }
    }

    private static void Toggle(CheckBox toggle)
    {
        var peer = new CheckBoxAutomationPeer(toggle);
        var provider = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle)
            ?? throw new InvalidOperationException("The WPF memory switch does not expose the UIA Toggle pattern.");
        provider.Toggle();
        Drain();
    }

    private static TaskCompletionSource<T> Wait<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ReceiverMemorySettingsState State(long revision, bool enabled,
        bool conversation, bool friend, bool global) => new()
    {
        Revision = revision,
        Enabled = enabled,
        Scopes = new ReceiverMemoryScopeSettings { Conversation = conversation, Friend = friend, Global = global }
    };

    private static void CheckCatalogAndTranslations()
    {
        foreach (var key in new[]
                 {
                     "Memory.NavTitle", "Memory.HubUnsupported", "Memory.Settings.Description",
                     "Memory.Settings.Master", "Memory.Settings.MasterHint",
                     "Memory.Settings.ScopeConversation", "Memory.Settings.ScopeFriend", "Memory.Settings.ScopeGlobal",
                     "Memory.Settings.Refresh", "Memory.Settings.Unavailable", "Memory.Settings.Empty",
                     "Member.MemorySettings"
                 })
        {
            Assert(AppLocalization.ZhCatalog.TryGetValue(key, out var zh) && !string.IsNullOrWhiteSpace(zh),
                $"Missing zh-CN localization key '{key}'");
            Assert(AppLocalization.EnCatalog.TryGetValue(key, out var en) && !string.IsNullOrWhiteSpace(en),
                $"Missing en-US localization key '{key}'");
            Assert(!CjkRegex.IsMatch(en!), $"en-US key '{key}' contains CJK text");
        }
        Assert(!AppLocalization.ZhCatalog.ContainsKey("Memory.Viewer.Title"), "retired note viewer strings must not remain");
        Assert(AppLocalization.ZhCatalog.Count == AppLocalization.EnCatalog.Count,
            "zh/en localization catalogs must stay in sync");
    }

    private static AllSettingsWindow ShowSettings(MemoryFixture fixture)
    {
        var settings = new AllSettingsWindow(fixture.Main, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = 1180,
            Height = 760
        };
        settings.Show();
        Drain();
        return settings;
    }

    private static void Save(FrameworkElement? view, string? directory, string name)
    {
        if (directory is null || view is null) return;
        view.UpdateLayout();
        Drain();
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static void WithPalette(string name, Action action, bool fluent)
    {
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml") };
        var theme = fluent ? new ResourceDictionary { Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml") } : null;
        if (theme is not null) Application.Current.Resources.MergedDictionaries.Add(theme);
        Application.Current.Resources.MergedDictionaries.Add(palette);
        try { Pause(150); action(); }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(palette);
            if (theme is not null) Application.Current.Resources.MergedDictionaries.Remove(theme);
            Drain();
        }
    }

    private static void Pause(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until) { Drain(); Thread.Sleep(15); }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitFor(Func<bool> condition, string what, int milliseconds = 6000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("timed out waiting for " + what);
            Drain();
            Thread.Sleep(10);
        }
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Code Party", "1.0");
    }

    private sealed class FakeMemoryService : IReceiverMemoryService
    {
        private readonly Dictionary<Guid, ReceiverMemorySettingsState> states = [];
        public int GetCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public string? GetFailure { get; init; }
        public string? UpdateFailure { get; init; }
        public ReceiverMemorySettingsUpdate? LastUpdate { get; private set; }
        public Guid PrimaryInstanceId { get; set; }
        public Dictionary<Guid, TaskCompletionSource<ReceiverMemorySettingsView>> GetWaits { get; } = [];
        public Dictionary<Guid, TaskCompletionSource<ReceiverMemorySettingsView>> UpdateWaits { get; } = [];
        public ReceiverMemorySettingsState Current => StateFor(PrimaryInstanceId);

        public ReceiverMemorySettingsState StateFor(Guid receiverInstanceId)
        {
            if (!states.TryGetValue(receiverInstanceId, out var state))
                states[receiverInstanceId] = state = new ReceiverMemorySettingsState
                {
                    Revision = 0,
                    Enabled = true,
                    Scopes = new ReceiverMemoryScopeSettings { Conversation = true, Friend = true, Global = true }
                };
            return state;
        }

        public void SetState(Guid receiverInstanceId, ReceiverMemorySettingsState state) => states[receiverInstanceId] = state;

        public Task<ReceiverMemorySettingsView> GetSettingsAsync(Guid connectorId, Guid receiverInstanceId,
            CancellationToken cancellationToken = default)
        {
            GetCalls++;
            if (GetFailure is { } error)
                return Task.FromResult(Failed(connectorId, receiverInstanceId, error));
            if (GetWaits.Remove(receiverInstanceId, out var wait)) return wait.Task;
            return Task.FromResult(Ready(connectorId, receiverInstanceId));
        }

        public Task<ReceiverMemorySettingsView> UpdateSettingsAsync(Guid connectorId, Guid receiverInstanceId,
            ReceiverMemorySettingsUpdate update, CancellationToken cancellationToken = default)
        {
            UpdateCalls++;
            LastUpdate = update;
            if (UpdateFailure is { } error)
                return Task.FromResult(Failed(connectorId, receiverInstanceId, error));
            if (UpdateWaits.Remove(receiverInstanceId, out var wait)) return wait.Task;
            states[receiverInstanceId] = new ReceiverMemorySettingsState
            {
                Revision = StateFor(receiverInstanceId).Revision + 1,
                Enabled = update.Enabled,
                Scopes = new ReceiverMemoryScopeSettings
                {
                    Conversation = update.Scopes.Conversation,
                    Friend = update.Scopes.Friend,
                    Global = update.Scopes.Global
                }
            };
            return Task.FromResult(Ready(connectorId, receiverInstanceId));
        }

        public Task<ReceiverMemorySettingsSyncResult> SyncSettingsAsync(ReceiverMemorySettingsSync command,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ReceiverMemorySettingsView Ready(Guid connectorId, Guid receiverInstanceId) => new()
        {
            ConnectorId = connectorId,
            ReceiverInstanceId = receiverInstanceId,
            State = "ready",
            Settings = StateFor(receiverInstanceId)
        };

        private static ReceiverMemorySettingsView Failed(Guid connectorId, Guid receiverInstanceId, string code) => new()
        {
            ConnectorId = connectorId,
            ReceiverInstanceId = receiverInstanceId,
            State = "failed",
            ErrorCode = code
        };
    }

    private sealed class MemoryFixture
    {
        public readonly Guid TeamId = Guid.NewGuid();
        public readonly Guid ProjectId = Guid.NewGuid();
        public readonly Guid AgentId = Guid.NewGuid();
        public readonly Guid MembershipId = Guid.NewGuid();
        public readonly Guid ConnectorId = Guid.NewGuid();
        public readonly Guid InstanceId = Guid.NewGuid();
        public readonly Guid SecondAgentId = Guid.NewGuid();
        public readonly Guid SecondMembershipId = Guid.NewGuid();
        public readonly Guid SecondConnectorId = Guid.NewGuid();
        public readonly Guid SecondInstanceId = Guid.NewGuid();
        public MainWindowViewModel Main { get; }
        public ProjectSnapshotView Snapshot { get; set; }
        public bool HasProject { get; set; } = true;
        public bool DiscoveryFails { get; set; }

        public MemoryFixture(IReceiverMemoryService memoryService, bool supportsMemorySettings, bool twoTargets = false)
        {
            if (memoryService is FakeMemoryService fake) fake.PrimaryInstanceId = InstanceId;
            var project = new ProjectView
            {
                ProjectId = ProjectId,
                TeamId = TeamId,
                Name = "Code Party",
                ConversationKind = ConversationKinds.Group,
                DispatchPaused = false,
                Version = 1,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-10)
            };
            var member = new MemberView
            {
                AgentId = AgentId,
                MembershipId = MembershipId,
                ParticipationConnectorId = ConnectorId,
                Name = "大肥鱼二号",
                Role = "developer",
                Responsibilities = "",
                Permissions = [],
                Archived = false,
                Version = 1,
                ActiveRunCount = 0,
                Receiver = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = "idle",
                    Activity = "idle",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    ReceiverInstanceId = InstanceId,
                    Capabilities = new Dictionary<string, ReceiverCapability>(StringComparer.Ordinal)
                    {
                        [ReceiverCapabilityKeys.MemorySettings] = new() { State = ReceiverCapabilityStates.Supported }
                    }
                }
            };
            var secondMember = new MemberView
            {
                AgentId = SecondAgentId,
                MembershipId = SecondMembershipId,
                ParticipationConnectorId = SecondConnectorId,
                Name = "小肥鱼",
                Role = "developer",
                Responsibilities = "",
                Permissions = [],
                Archived = false,
                Version = 1,
                ActiveRunCount = 0,
                Receiver = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = "idle",
                    Activity = "idle",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    ReceiverInstanceId = SecondInstanceId,
                    Capabilities = new Dictionary<string, ReceiverCapability>(StringComparer.Ordinal)
                    {
                        [ReceiverCapabilityKeys.MemorySettings] = new() { State = ReceiverCapabilityStates.Supported }
                    }
                }
            };
            Snapshot = new ProjectSnapshotView
            {
                Project = project,
                Members = twoTargets ? [member, secondMember] : [member],
                RecentMessages = [],
                Tasks = [],
                ActiveRuns = [],
                Usage = new UsageSummaryView
                {
                    InputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                    OutputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                    TotalTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                    CostByCurrency = [],
                    Scope = "project"
                },
                EventCursor = 0,
                GeneratedAt = DateTimeOffset.UtcNow
            };
            var queries = ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) when DiscoveryFails =>
                    Task.FromException<ProjectsResult>(new InvalidOperationException("Synthetic discovery failure")),
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = HasProject ? [project] : [] }),
                nameof(IQueryService.GetSnapshotAsync) => Task.FromResult(Snapshot),
                _ => throw new NotSupportedException(method.Name)
            });
            var commands = ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
            var events = ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
            var admin = ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams = [new TeamView { TeamId = TeamId, Name = "Code Party Team", CreatedAt = DateTimeOffset.UtcNow.AddDays(-30) }]
                }),
                nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult { Agents = [] }),
                nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
                _ => throw new NotSupportedException(method.Name)
            });
            var entries = new MetaEntriesView
            {
                Http = true,
                Mcp = true,
                A2a = true,
                EventStream = true,
                ReceiverMemorySettings = supportsMemorySettings
            };
            var gateway = new ServiceGateway(queries, commands, admin, events, resources: null,
                entries: entries, uiCapabilities: null, memory: memoryService);
            Main = new MainWindowViewModel(new Info(), queries, commands, admin, events, new AvatarStore(Path.GetTempPath()));
            var vm = new ReceiverMemoryViewModel(gateway);
            typeof(AllSettingsViewModel).GetField("<Memory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Main.AllSettings, vm);
        }
    }
}
