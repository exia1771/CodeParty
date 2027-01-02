using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Client.Views.Decisions;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static class DecisionChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckMultipleFriends(screenshots);
        CheckOldHubDegradation();
        CheckLabPersistence();
        CheckBrowserUseLabGate(screenshots);
        CheckProvidersAndPresets(screenshots);
        CheckPresetNameFilter(screenshots);
        CheckPresetFreeTextAlignmentAndLegacyHub(screenshots);
        CheckServerProxy();
        CheckEmptyComboBox();
        CheckGroupRulesAndImport(screenshots);
        Console.WriteLine("PASS: settings search/collapsible navigation/persistent lab gate (Decision API + Browser Use), provider type picker, Decision old-Hub degradation, Provider CRUD/test/single-active, multiple friends per task, vertical presets & legacy suggestions, proxy, group rules/SSE & import preview");
    }

    private static void CheckOldHubDegradation()
    {
        using var f = new Fixture(supportsDecisionApi: false);
        Assert(!f.Main.SupportsDecisionApi, "old Hub must not report SupportsDecisionApi");

        f.Main.AllSettings.IsDecisionApiEnabled = true; // A saved preference must not advertise unsupported Hub capability.
        f.Main.AllSettings.Category = SettingsCategory.DecisionProviders;
        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Drain();
        var all = f.Main.AllSettings;
        Assert(all.IsDecisionApiEnabled && !all.ShowsDecisionNav && !all.ShowsDecisionServerProxy
            && all.Category == SettingsCategory.Lab && !((FrameworkElement)window.FindName("DecisionSubItems")).IsVisible,
            "saved lab setting must not expose unsupported Decision pages on an old Hub");
        all.Category = SettingsCategory.DecisionPresets;
        Drain();
        Assert(all.Category == SettingsCategory.Lab && all.DecisionProviders!.IsUnsupported
            && all.DecisionPresets!.IsUnsupported && all.ServerProxy!.IsUnsupported,
            "unsupported direct navigation did not stay in safe Lab fallback");
        Assert(f.CatalogReads == 0 && f.PresetReads == 0 && f.ProxyReads == 0, "old Hub must not receive Decision admin RPCs");
        window.Close();

        var group = CreateSyntheticGroup(f.Team, isDirect: false);
        f.Main.SelectedGroup = group;
        Assert(!f.Main.ShowsDecisionGroupTool, "old Hub hides group Decision tool");
        var overflow = new ActivityOverflowView { Host = f.Main, Group = group };
        overflow.Measure(new Size(380, 480));
        overflow.Arrange(new Rect(0, 0, 380, 480));
        Assert(overflow.FindName("DecisionRulesButton") is null && f.Main.CreateDecisionProjectRules(group) is null,
            "an old service must not expose group Decision rules");
    }

    private static void CheckLabPersistence()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-lab-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LabPreferencesStore(directory);
            Assert(!store.Current.DecisionApiEnabled, "fresh client preferences did not default Decision off");
            using (var first = new Fixture(supportsDecisionApi: true, dataDirectory: directory))
            {
                Assert(!first.Main.AllSettings.IsDecisionApiEnabled && !first.Main.AllSettings.ShowsDecisionNav,
                    "fresh Main view model did not hide Decision");
                first.Main.AllSettings.IsDecisionApiEnabled = true;
                Wait(first.Main.WaitForPreferenceSavesAsync());
                Assert(store.Load().DecisionApiEnabled, "DecisionApi enabled=true was not persisted");
                Assert(first.Main.AllSettings.ShowsDecisionNav && first.Main.AllSettings.ShowsDecisionServerProxy,
                    "enabled experiment failed to expose supported settings");
                Assert(first.CatalogReads == 0 && first.PresetReads == 0 && first.ProxyReads == 0,
                    "persisting lab visibility unnecessarily queried or changed server settings");
            }
            using (var unsupported = new Fixture(supportsDecisionApi: false, dataDirectory: directory))
            {
                Assert(unsupported.Main.AllSettings.IsDecisionApiEnabled && !unsupported.Main.AllSettings.ShowsDecisionNav
                    && !unsupported.Main.AllSettings.ShowsDecisionServerProxy,
                    "saved preference was lost or applied to an unsupported Hub");
            }
            using (var reopened = new Fixture(supportsDecisionApi: true, dataDirectory: directory))
            {
                Assert(reopened.Main.AllSettings.IsDecisionApiEnabled && reopened.Main.AllSettings.ShowsDecisionNav,
                    "new view model with same local data did not restore lab visibility");
                reopened.Main.AllSettings.IsDecisionApiEnabled = false;
                Wait(reopened.Main.WaitForPreferenceSavesAsync());
                Assert(!store.Load().DecisionApiEnabled, "DecisionApi enabled=false was not persisted");
            }
            using var closed = new Fixture(supportsDecisionApi: true, dataDirectory: directory);
            Assert(!closed.Main.AllSettings.IsDecisionApiEnabled && !closed.Main.AllSettings.ShowsDecisionNav
                && !closed.Main.AllSettings.ShowsDecisionServerProxy,
                "disabling the experiment was not persisted across re-creation");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    internal static void CheckPopOutHeader(string? screenshots)
    {
        using var fixture = new Fixture(supportsDecisionApi: true, supportsBrowserPreviews: true);
        var main = fixture.Main;
        var group = CreateSyntheticGroup(fixture.Team, false, fixture.ProjectId, fixture.BranchId, fixture.AgentA);
        using var branches = new ConversationBranchesViewModel(main.GatewayForTest, fixture.ProjectId, group, fixture.BranchId);
        group.SetBranches(branches);
        group.SetWorkspaceSessions(new ConversationWorkspaceViewModel(main.GatewayForTest, fixture.ProjectId));
        main.SelectedGroup = group;
        var model = new ChatWindowViewModel(main, group);
        var window = new ChatWindow(model) { Height = 680, ShowActivated = false, ShowInTaskbar = false };
        window.Width = window.MinWidth;
        var language = AppLocalization.Current.Choice;
        try
        {
            window.Show();
            Drain();
            var chat = (ChatView)window.FindName("Chat");
            var tools = (WrapPanel)chat.FindName("HeaderTools");
            var browser = (Button)chat.FindName("BrowserPreviewButton");
            Assert(chat.FindName("DecisionRulesButton") is null && chat.FindName("InviteButton") is null
                && chat.FindName("FolderInfoButton") is null && !browser.IsVisible, "group editor actions leaked to header");
            main.AllSettings.IsBrowserUseEnabled = true;
            main.AllSettings.IsDecisionApiEnabled = true;
            chat.SetListMode(true);
            Drain();
            Assert(browser.IsVisible && chat.FindName("BranchPopOutButton") is null,
                "pinned group should offer enabled labs and no removed header pop-out");
            FlatShellChecks.AssertHeaderHitTargets(window, chat);
            Save(window, screenshots, "popout-actions.png");
            var shortTitle = group.Name;
            const string longTitle = "第一阶段主线 · 会话与轨迹的窄窗口布局及标题栏对齐验证";
            group.ApplyDetails(longTitle, null, null, 1);
            Drain();
            var title = (TextBlock)chat.FindName("ConversationTitle");
            var full = new TextBlock { Text = longTitle, FontFamily = title.FontFamily, FontSize = title.FontSize, FontWeight = title.FontWeight };
            full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert(title.Text == longTitle && Equals(title.ToolTip, longTitle) && title.TextTrimming == TextTrimming.CharacterEllipsis
                && title.ActualWidth > 0 && title.ActualWidth < full.DesiredSize.Width,
                "the narrow pop-out must elide a long title and preserve its full tooltip");
            FlatShellChecks.AssertHeaderHitTargets(window, chat);
            Save(window, screenshots, "popout-long-title.png");
            group.ApplyDetails(shortTitle, null, null, 2);
            Drain();
            Invoke(browser);
            var preview = Application.Current.Windows.OfType<BrowserPreviewWindow>().Single();
            Assert(preview.IsVisible, "browser preview did not open in the pop-out");
            preview.Close();
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            var actions = tools.Children.OfType<ButtonBase>().Where(b => b.IsVisible).Select(b => b.Name);
            Assert(tools.ActualHeight == browser.ActualHeight && actions.SequenceEqual(
                ["MembersAndTasksButton", "ExtensionsButton", "BrowserPreviewButton"]),
                $"English minimum width should keep the pinned group actions on one row, got {tools.RenderSize}, {string.Join(", ", actions)}");
            FlatShellChecks.AssertHeaderHitTargets(window, chat);
            Save(window, screenshots, "popout-actions-en.png");
            var filter = (ToggleButton)chat.FindName("ListFilterButton");
            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            var popup = (Popup)chat.FindName("ListFilterPopup");
            var filterCard = (FrameworkElement)popup.Child;
            var cardLeft = filterCard.PointToScreen(default).X;
            var windowLeft = window.PointToScreen(default).X;
            Assert(popup.IsOpen && cardLeft >= windowLeft - 1,
                $"trace handle filter fell outside the pop-out: cardLeft={cardLeft:F1}, windowLeft={windowLeft:F1}");
            popup.IsOpen = false;
            FlatShellChecks.AssertTraceHandleBelowDivider(chat);
            window.Width = 700;
            Drain();
            FlatShellChecks.AssertTraceHandleBelowDivider(chat);
            window.Width = 906;
            Drain();
            FlatShellChecks.AssertTraceHandleBelowDivider(chat);
        }
        finally
        {
            AppLocalization.Current.Apply(language);
            window.Close();
            model.Detach();
            group.SetBranches(null);
            Drain();
        }
    }

    private static void CheckBrowserUseLabGate(string? screenshots)
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-browser-lab-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LabPreferencesStore(directory);
            Assert(!store.Current.BrowserUseEnabled, "fresh client preferences did not default Browser Use off");

            // 1. Default off, search hits Lab, UIA toggle persists across restarts, and gates ChatView main + pop-out + session switch + open observer windows.
            using (var f = new Fixture(supportsDecisionApi: true, supportsBrowserPreviews: true, dataDirectory: directory))
            {
                var all = f.Main.AllSettings;
                Assert(!all.IsBrowserUseEnabled && !f.Main.IsBrowserUseEnabled && !all.ShowsBrowserUseLabHubUnsupported,
                    "Browser Use did not default off on a capable Hub");

                var group1 = CreateSyntheticGroup(f.Team, isDirect: false, f.ProjectId, f.BranchId, f.AgentA);
                var branches1 = new ConversationBranchesViewModel(f.Main.GatewayForTest, f.ProjectId, group1, f.BranchId);
                group1.SetBranches(branches1);
                var group2 = CreateSyntheticGroup(f.Team, isDirect: false, Guid.NewGuid(), Guid.NewGuid(), f.AgentA);
                var branches2 = new ConversationBranchesViewModel(f.Main.GatewayForTest, group2.ProjectId!.Value, group2, group2.PinnedBranchId!.Value);
                group2.SetBranches(branches2);
                f.Main.SelectedGroup = group1;

                var mainChat = new ChatView { DataContext = f.Main };
                var mainHost = new Window { Content = mainChat, Width = 760, Height = 520, ShowActivated = false, ShowInTaskbar = false };
                mainHost.Show();
                Drain();
                var mainBtn = (Button)mainChat.FindName("BrowserPreviewButton");
                Assert(mainBtn.Visibility == Visibility.Collapsed, "BrowserPreviewButton must stay collapsed while Browser Use lab is off");

                var popOutVm = new ChatWindowViewModel(f.Main, group1);
                var popChat = new ChatView { DataContext = popOutVm };
                var popHost = new Window { Content = popChat, Width = 640, Height = 480, ShowActivated = false, ShowInTaskbar = false };
                popHost.Show();
                Drain();
                var popBtn = (Button)popChat.FindName("BrowserPreviewButton");
                Assert(popBtn.Visibility == Visibility.Collapsed, "pop-out BrowserPreviewButton must stay collapsed while Browser Use lab is off");

                // Switch conversation while off: button stays collapsed.
                f.Main.SelectedGroup = group2;
                Drain();
                Assert(mainBtn.Visibility == Visibility.Collapsed, "switching conversations exposed BrowserPreviewButton while lab is off");
                f.Main.SelectedGroup = group1;
                Drain();

                // Open AllSettings -> search "Browser Use" -> toggle via UIA -> persists and reveals buttons.
                all.Category = SettingsCategory.Appearance;
                var settingsWindow = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
                settingsWindow.Show();
                Drain();
                var search = (TextBox)settingsWindow.FindName("SettingsSearchBox");
                search.SetCurrentValue(TextBox.TextProperty, "Browser Use");
                Drain();
                var lab = (RadioButton)settingsWindow.FindName("LabCategory");
                Assert(lab.IsVisible, "searching 'Browser Use' did not match Labs");
                Invoke((Button)settingsWindow.FindName("ClearSearchButton"));
                Select(lab);
                var toggle = (CheckBox)settingsWindow.FindName("BrowserUseToggle");
                Assert(toggle.IsVisible && toggle.IsChecked == false, "BrowserUseToggle is not visible or initially off");
                ((IToggleProvider)new CheckBoxAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();
                Drain();
                Wait(f.Main.WaitForPreferenceSavesAsync());
                Assert(store.Load().BrowserUseEnabled, "BrowserUse enabled=true was not persisted");
                Assert(all.IsBrowserUseEnabled && f.Main.IsBrowserUseEnabled && popOutVm.IsBrowserUseEnabled,
                    "enabling Browser Use lab did not update main and pop-out hosts");
                Assert(mainBtn.Visibility == Visibility.Visible && popBtn.Visibility == Visibility.Visible,
                    "enabling Browser Use lab did not reveal BrowserPreviewButton");
                Save(settingsWindow, screenshots, "settings-lab-browser-use.png");
                settingsWindow.Width = 560;
                Drain();
                Assert(!((TextBlock)settingsWindow.FindName("LabHubUnsupportedNote")).IsVisible,
                    "a capable Hub should not show compatibility warnings");
                Save(settingsWindow, screenshots, "labs-enabled-560-zh.png");

                // Open a BrowserPreviewWindow bound to the same gateway, plus an independent static WebPreviewWindow.
                var previewWin = BrowserPreviewWindow.OpenWithSource(
                    new GatewayBrowserPreviewSource(f.Main.GatewayForTest),
                    f.ProjectId, f.BranchId, group1.HeaderTitle, mainHost, autoPoll: false);
                Drain();
                Assert(BrowserPreviewWindow.OpenCount == 1 && previewWin.IsVisible, "BrowserPreviewWindow failed to open when enabled");
                var other = BrowserPreviewWindow.OpenWithSource(new GatewayBrowserPreviewSource(f.Main.GatewayForTest),
                    f.ProjectId, Guid.NewGuid(), group1.HeaderTitle, mainHost, autoPoll: false);
                Invoke(popBtn);
                Assert(!previewWin.IsVisible && other.IsVisible && BrowserPreviewWindow.OpenCount == 1,
                    "pop-out toggle should only close the matching branch preview");
                Invoke(mainBtn);
                previewWin = Application.Current.Windows.OfType<BrowserPreviewWindow>().Single(w => w != other);
                Assert(previewWin.IsVisible, "main toggle did not reopen the preview");
                Invoke(mainBtn);
                Assert(!previewWin.IsVisible && other.IsVisible, "main toggle did not close just its own preview");
                other.Close();
                Invoke(popBtn);
                previewWin = Application.Current.Windows.OfType<BrowserPreviewWindow>().Single();
                Assert(previewWin.IsVisible, "pop-out toggle did not reopen the preview");

                var htmlPath = Path.Combine(directory, "static-artifact.html");
                var htmlBytes = System.Text.Encoding.UTF8.GetBytes("<!doctype html><html><body><h1>Static Artifact</h1></body></html>");
                File.WriteAllBytes(htmlPath, htmlBytes);
                var staticTarget = new SingleHtmlPreviewTarget("synthetic-static-artifact", "Static Artifact", "static-artifact.html", htmlPath, null, htmlBytes.LongLength);
                var staticWin = WebPreviewWindow.Open(staticTarget, options: null, opener: mainHost);
                Drain();
                Assert(staticWin is not null && staticWin.IsVisible, "static WebPreviewWindow did not open");

                // Turning Browser Use off immediately closes open BrowserPreviewWindow and hides both buttons without closing WebPreviewWindow.
                ((IToggleProvider)new CheckBoxAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();
                Drain();
                Wait(f.Main.WaitForPreferenceSavesAsync());
                Assert(!store.Load().BrowserUseEnabled, "BrowserUse enabled=false was not persisted");
                Assert(BrowserPreviewWindow.OpenCount == 0 && !previewWin.IsVisible,
                    "disabling Browser Use did not close already open BrowserPreviewWindow");
                Assert(mainBtn.Visibility == Visibility.Collapsed && popBtn.Visibility == Visibility.Collapsed,
                    "disabling Browser Use did not hide BrowserPreviewButton");
                Assert(staticWin!.IsVisible, "disabling Browser Use closed an unrelated static WebPreviewWindow");

                // Re-enable to verify persistence across restart.
                all.IsBrowserUseEnabled = true;
                Wait(f.Main.WaitForPreferenceSavesAsync());
                Assert(store.Load().BrowserUseEnabled, "BrowserUse enabled=true was not persisted");

                staticWin.Close();
                settingsWindow.Close();
                popHost.Close();
                popOutVm.Detach();
                mainHost.Close();
                branches1.Dispose();
                branches2.Dispose();
            }

            // 2. Old Hub without receiver_browser_previews keeps saved preference, shows Hub unsupported note, and hides chat button.
            using (var oldHub = new Fixture(supportsDecisionApi: true, supportsBrowserPreviews: false, dataDirectory: directory))
            {
                Assert(oldHub.Main.AllSettings.IsBrowserUseEnabled && !oldHub.Main.IsBrowserUseEnabled
                    && oldHub.Main.AllSettings.ShowsBrowserUseLabHubUnsupported,
                    "old Hub did not degrade Browser Use lab safely");
                oldHub.Main.AllSettings.Category = SettingsCategory.Lab;
                var settingsWindow = new AllSettingsWindow(oldHub.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
                settingsWindow.Show();
                Drain();
                var note = (TextBlock)settingsWindow.FindName("LabHubUnsupportedNote");
                Assert(note.IsVisible && note.Text == Loc.T("Settings.0550"),
                    "the shared lab header should identify the unavailable Browser Use feature");
                settingsWindow.Close();
            }

            // 3. Reopening on capable Hub restores persisted enabled state.
            using (var reopened = new Fixture(supportsDecisionApi: true, supportsBrowserPreviews: true, dataDirectory: directory))
            {
                Assert(reopened.Main.AllSettings.IsBrowserUseEnabled && reopened.Main.IsBrowserUseEnabled,
                    "persisted Browser Use preference did not restore after restart");
            }
        }
        finally
        {
            BrowserPreviewWindow.CloseAll();
            WebPreviewWindow.CloseAll();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void OpenPicker(DecisionFriendPicker picker)
    {
        picker.BringIntoView();
        var editor = PopupSurface.Find<DecisionRuleSetEditWindow>(Window.GetWindow(picker)!)!;
        Until(() => editor.Opacity >= 1 && picker.IsVisible);
        Drain();
        Assert(picker.OpenButton.ActualWidth >= picker.Frame.ActualWidth - 3
            && picker.OpenButton.InputHitTest(new Point(picker.Frame.ActualWidth - 15, 15)) is not null,
            $"picker toggle should span field ({picker.OpenButton.ActualWidth} of {picker.Frame.ActualWidth})");
        ((IToggleProvider)new ToggleButtonAutomationPeer(picker.OpenButton).GetPattern(PatternInterface.Toggle)!).Toggle();
        Until(() => picker.FriendPopup.IsOpen && picker.Panel.IsVisible && picker.Panel.ActualHeight > 0);
        Drain();
    }

    private static void SelectFriend(DecisionFriendPicker picker, Guid id)
    {
        var choice = picker.Friends.Items.Cast<DecisionAgentChoice>().Single(c => c.AgentId == id);
        var row = (ListBoxItem)picker.Friends.ItemContainerGenerator.ContainerFromItem(choice);
        var peer = new ListBoxItemAutomationPeer(choice, new ListBoxAutomationPeer(picker.Friends));
        ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)!).AddToSelection();
        Drain();
        Assert(row.IsSelected && picker.FriendPopup.IsOpen && picker.Friends.SelectionMode == SelectionMode.Multiple,
            "choosing a friend must keep the multiple selection list open");
    }

    private static void PressPickerKey(UIElement source, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        source.RaiseEvent(args);
        Drain();
        Assert(args.Handled, $"friend picker did not consume {key}");
    }

    private static void CheckMultipleFriends(string? screenshots)
    {
        using var f = new Fixture(supportsDecisionApi: true, multi: true);
        f.Main.AllSettings.IsDecisionApiEnabled = true;
        f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;
        var window = new AllSettingsWindow(f.Main, _ => { }) { Width = 960, Height = 780, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        var presets = f.Main.AllSettings.DecisionPresets!;
        Until(() => f.PresetReads > 0 && !presets.IsLoading);
        Invoke((Button)window.FindName("NewDecisionPreset"));
        var dialog = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(window);
        var editor = (DecisionRuleSetEditorViewModel)dialog.DataContext;
        editor.Name = "开发协作";
        var row = editor.Rows.Single();
        row.TaskText = "前端交互与样式审查";
        editor.AddRowCommand.Execute(null);
        editor.Rows[1].TaskText = "服务端接口联调";
        editor.Rows[1].SetSelected(editor.Choices.Single(c => c.AgentId == f.AgentC), true);
        Drain();
        SettingsUsabilityChecks.CheckHint(dialog, "CandidateHelp", "Decision.Multi.PresetHelp");
        var picker = Descendants<DecisionFriendPicker>(dialog).First();
        OpenPicker(picker);
        Assert(picker.Friends.Items.Count == 4 && picker.Friends.SelectedItems.Count == 0 && picker.Search.IsKeyboardFocused,
            "multi picker must start with focus in search and no automatic selection");
        SelectFriend(picker, f.AgentA);
        picker.Search.Text = "北";
        Drain();
        Assert(picker.Friends.Items.Count == 1 && row.SelectedAgents.Single().AgentId == f.AgentA,
            "filtering the list lost an earlier selection");
        PressPickerKey(picker.Search, Key.Enter);
        picker.Search.Clear();
        Drain();
        Assert(picker.Friends.SelectedItems.Count == 2 && row.SelectedAgents.Select(a => a.AgentId).SequenceEqual([f.AgentA, f.AgentB]),
            "search + Enter did not preserve exact ordered IDs");
        var listOrigin = picker.Panel.PointToScreen(new Point());
        var fieldOrigin = picker.Frame.PointToScreen(new Point());
        var gap = listOrigin.Y < fieldOrigin.Y
            ? fieldOrigin.Y - picker.Panel.PointToScreen(new Point(0, picker.Panel.ActualHeight)).Y
            : listOrigin.Y - picker.Frame.PointToScreen(new Point(0, picker.Frame.ActualHeight)).Y;
        Assert(Math.Abs(picker.Panel.ActualWidth - picker.Frame.ActualWidth) < 1
            && Math.Abs(fieldOrigin.X - listOrigin.X) <= 1 && Math.Abs(gap) <= 1, "friend list is detached from the field");
        SettingsUsabilityChecks.SaveElement(window, screenshots, "decision-multi-open.png", picker.FriendPopup);
        PressPickerKey(picker.Search, Key.Escape);
        Assert(!picker.FriendPopup.IsOpen && dialog.IsOpen && !editor.ConfirmDiscard, "Esc must only dismiss the list");
        var remove = Descendants<Button>(picker.Chips).First();
        Invoke(remove);
        Assert(row.SelectedAgents.Single().AgentId == f.AgentB, "removing the first chip did not promote the other friend");
        OpenPicker(picker);
        SelectFriend(picker, f.AgentD);
        PressPickerKey(picker.Search, Key.Escape);
        Save(window, screenshots, "decision-multi-selected.png");
        Invoke(SettingsEditorChecks.ActionButton(dialog, "SaveButton"));
        Until(() => !dialog.IsOpen && presets.Items.Count == 1);
        var saved = f.Presets.Single().Rules;
        Assert(saved.Count == 2 && saved[0].AgentId == f.AgentB && saved[0].AdditionalAgents?.Single().AgentId == f.AgentD
            && saved[1].AdditionalAgents is null, "a multi-target task was split, reordered or dropped on save");
        presets.Items.Single().EditCommand.Execute(null);
        Until(() => PopupSurface.Find<DecisionRuleSetEditWindow>(window) is not null);
        dialog = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(window);
        editor = (DecisionRuleSetEditorViewModel)dialog.DataContext;
        row = editor.Rows[0];
        Assert(row.Id == saved[0].Id && row.SelectedAgents.Select(a => a.AgentId).SequenceEqual([f.AgentB, f.AgentD]),
            "reopened preset lost its ID or secondary friend");
        var appearance = new AppearanceManager(window);
        appearance.Apply(ThemeChoice.Dark, false, false);
        window.Width = 560;
        window.Height = 770;
        Drain();
        picker = Descendants<DecisionFriendPicker>(dialog).First();
        OpenPicker(picker);
        Assert(picker.Friends.SelectedItems.Count == 2 && picker.Frame.ActualWidth > 300, "narrow multi picker collapsed or lost checkmarks");
        SettingsUsabilityChecks.SaveElement(window, screenshots, "decision-multi-narrow-dark.png", picker.FriendPopup);
        PressPickerKey(picker.Search, Key.Escape);
        appearance.Apply(ThemeChoice.Light, false, false);
        Invoke(SettingsEditorChecks.ActionButton(dialog, "CloseButton"));
        Assert(!dialog.IsOpen, "opening the list and filtering must not dirty the rule draft");
        Invoke((Button)window.FindName("NewDecisionPreset"));
        dialog = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(window);
        editor = (DecisionRuleSetEditorViewModel)dialog.DataContext;
        row = editor.Rows.Single();
        picker = Descendants<DecisionFriendPicker>(dialog).Single();
        OpenPicker(picker);
        picker.Search.Text = "外部顾问";
        Drain();
        Assert(picker.KeepHint.IsVisible && !row.IsUnboundFreeText, "filter text alone changed the rule");
        PressPickerKey(picker.Search, Key.Enter);
        Assert(row.IsUnboundFreeText && row.AgentInputText == "外部顾问" && !picker.FriendPopup.IsOpen,
            "explicitly keeping a free-text hint failed");
        OpenPicker(picker);
        picker.Search.Clear();
        Drain();
        PressPickerKey(picker.Search, Key.Down);
        Assert(picker.Friends.IsKeyboardFocusWithin, "Down must navigate into the list");
        PressPickerKey((UIElement)Keyboard.FocusedElement, Key.Enter);
        Assert(row.SelectedAgents.Count == 1 && !row.IsUnboundFreeText, "keyboard pick must replace the hint");
        foreach (var id in new[] { f.AgentB, f.AgentC, f.AgentD }) SelectFriend(picker, id);
        Assert(row.SelectedAgents.Count == 4 && picker.Chips.Items.Count == 3 && row.MoreText == "+1",
            "a compact field must keep all selected friends when the visible chips fill up");
        PressPickerKey(picker.Search, Key.Escape);
        editor.DiscardCommand.Execute(null);
        Drain();
        window.Close();
    }

    private static void CheckPresetFreeTextAlignmentAndLegacyHub(string? screenshots)
    {
        // Modern Hub: multiline task, compact friend suggestions and a remove action above each row.
        using (var f = new Fixture(supportsDecisionApi: true, supportsRuleTargets: true))
        {
            f.Main.AllSettings.IsDecisionApiEnabled = true;
            f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;
            var settingsWindow = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
            settingsWindow.Show();
            Until(() => f.PresetReads >= 1 && !f.Main.AllSettings.DecisionPresets!.IsLoading);

            f.Main.AllSettings.DecisionPresets!.NewCommand.Execute(null);
            var editWindow = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(settingsWindow);
            var editor = (DecisionRuleSetEditorViewModel)editWindow.DataContext;
            Drain();
            editWindow.UpdateLayout();

            void AssertRowLayout(string stage)
            {
                editWindow.UpdateLayout();
                var ruleRows = (ItemsControl)editWindow.FindName("RuleRows");
                var taskBoxes = Descendants<TextBox>(ruleRows).Where(b => b.Name == "TaskBox").ToArray();
                var friendBoxes = Descendants<ComboBox>(ruleRows).Where(c => c.Name == "FriendBox").ToArray();
                Assert(taskBoxes.Length == editor.Rows.Count && friendBoxes.Length == editor.Rows.Count && taskBoxes.Length > 0,
                    $"[{stage}] rule editor row controls missing");
                for (var i = 0; i < taskBoxes.Length; i++)
                {
                    var taskBox = taskBoxes[i];
                    var friendBox = friendBoxes[i];
                    Assert(taskBox.AcceptsReturn && taskBox.TextWrapping == TextWrapping.Wrap,
                        $"[{stage}] TaskBox must be a multiline wrapping TextArea");
                    Assert(friendBox.IsEditable && !friendBox.IsTextSearchEnabled,
                        $"[{stage}] FriendBox must be an editable suggestion ComboBox");
                    Assert(taskBox.ActualHeight >= 31 && taskBox.Padding.Top <= 2 && friendBox.ActualHeight <= 34,
                        $"[{stage}] row {i} friend field is not compact: {friendBox.ActualHeight:F1}");
                    var taskOrigin = taskBox.TransformToAncestor(editWindow).Transform(new Point(0, 0));
                    var friendOrigin = friendBox.TransformToAncestor(editWindow).Transform(new Point(0, 0));
                    Assert(friendOrigin.Y >= taskOrigin.Y + taskBox.ActualHeight && Math.Abs(taskOrigin.X - friendOrigin.X) <= 1.0
                        && Math.Abs(taskBox.ActualWidth - friendBox.ActualWidth) <= 1.0,
                        $"[{stage}] row {i} fields must be stacked at the same width");
                    Assert(friendBox.Template.FindName("DropToggle", friendBox) is null,
                        $"[{stage}] friend suggestion field must not render a dropdown button");
                    var remove = IconAction(ruleRows, editor.Rows[i].RemoveCommand, "Trash");
                    var removeEnd = remove.TranslatePoint(new Point(remove.ActualWidth, remove.ActualHeight), taskBox);
                    Assert(Math.Abs(removeEnd.X - taskBox.ActualWidth) <= 1 && removeEnd.Y <= 0
                        && Equals(remove.Foreground, editWindow.FindResource("Brush.Danger")),
                        $"[{stage}] rule {i} remove action lost its position or danger color");
                }
            }

            SettingsUsabilityChecks.CheckHint(editWindow, "PresetNameHelp", "Decision.0160");
            SettingsUsabilityChecks.CheckHint(editWindow, "CandidateHelp", "Decision.0174");
            Assert(!((TextBlock)editWindow.FindName("CandidateNoteText")).IsVisible,
                "modern friend guidance should only appear on request");
            var addRule = IconAction(editWindow, editor.AddRowCommand, "Add");
            AssertRowLayout("empty");
            var firstTask = Descendants<TextBox>((ItemsControl)editWindow.FindName("RuleRows")).Single(b => b.Name == "TaskBox");
            var grip = Descendants<Thumb>((ItemsControl)editWindow.FindName("RuleRows")).Single(b => b.Name == "TaskResizeGrip");
            Assert(Math.Abs(firstTask.ActualHeight - 32) <= 1 && grip.Cursor == Cursors.SizeNS,
                "task input should start at one compact line with a resize grip");
            void AssertCenteredCaret()
            {
                var caret = firstTask.GetRectFromCharacterIndex(0);
                Assert(!caret.IsEmpty && Math.Abs(caret.Top + caret.Height / 2 - firstTask.ActualHeight / 2) <= 2,
                    $"single-line task caret is not centered ({caret}, height {firstTask.ActualHeight})");
            }
            AssertCenteredCaret();
            grip.RaiseEvent(new DragDeltaEventArgs(0, 80) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            Assert(Math.Abs(firstTask.ActualHeight - 112) <= 1 && firstTask.VerticalContentAlignment == VerticalAlignment.Top,
                "dragging down must enlarge the task input and align content to the top");
            grip.RaiseEvent(new DragDeltaEventArgs(0, -1000) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            Assert(Math.Abs(firstTask.ActualHeight - 32) <= 1, "dragging up must clamp at one line");
            AssertCenteredCaret();
            Save(settingsWindow, screenshots, "decision-preset-vertical-empty.png");

            // Fill multiline task + free text + second free text + explicit dropdown pick.
            editor.Name = "自由文本与多行预设";
            editor.Rows[0].TaskText = "第一行：UI 视觉审查\n第二行：窄窗与深浅主题核对";
            editor.Rows[0].AgentInputText = "外部视觉顾问";
            grip.RaiseEvent(new DragDeltaEventArgs(0, 44) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            Save(settingsWindow, screenshots, "decision-preset-vertical-filled.png");
            Invoke(addRule);
            Assert(editor.Rows.Count == 2 && ((TextBlock)editWindow.FindName("RuleCount")).Text == editor.CountText,
                "the add action must append a rule and refresh the visible limit");
            editor.Rows[1].TaskText = "安全审计与依赖检查";
            editor.Rows[1].AgentInputText = "安全同学";
            editor.AddRowCommand.Execute(null);
            Drain();
            editor.Rows[2].TaskText = "接口契约联调";
            editor.Rows[2].SelectedAgent = editor.Choices.First(c => c.AgentId == f.AgentA);
            Drain();

            // Verify stacked fields at default width (Light), narrow MinWidth (Light), and Dark theme.
            AssertRowLayout("light-default");
            Save(settingsWindow, screenshots, "decision-preset-multiline-light.png");

            var savedWidth = settingsWindow.Width;
            var savedHeight = settingsWindow.Height;
            settingsWindow.Width = 560;
            settingsWindow.Height = 480;
            Drain();
            AssertRowLayout("light-narrow");
            SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(settingsWindow);
            var scroll = (ScrollViewer)editWindow.FindName("RulesScroll");
            Assert(scroll.ScrollableHeight > 0 && scroll.ViewportHeight > 0, "the rule list should scroll in a 560x480 owner");
            scroll.ScrollToBottom();
            Drain();
            Assert(scroll.VerticalOffset > 0 && SettingsEditorChecks.ActionButton(editWindow, "SaveButton").IsEnabled
                && addRule.TranslatePoint(new Point(0, addRule.ActualHeight), scroll).Y <= 1,
                "scrolling the rule list must retain the save and add actions");
            Save(settingsWindow, screenshots, "decision-preset-narrow.png");
            scroll.ScrollToTop();
            settingsWindow.Width = savedWidth;
            settingsWindow.Height = savedHeight;
            Drain();

            var appearance = new AppearanceManager(settingsWindow);
            appearance.Apply(ThemeChoice.Dark, false, false);
            Drain();
            AssertRowLayout("dark-default");
            Save(settingsWindow, screenshots, "decision-preset-multiline-dark.png");
            appearance.Apply(ThemeChoice.Light, false, false);
            Drain();

            // Verify Esc closes an open dropdown without closing the window.
            var firstFriendBox = Descendants<ComboBox>((ItemsControl)editWindow.FindName("RuleRows")).First(c => c.Name == "FriendBox");
            var editable = (TextBox)firstFriendBox.Template.FindName("PART_EditableTextBox", firstFriendBox);
            editable.Focus();
            editable.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent
            });
            Drain();
            Assert(firstFriendBox.IsDropDownOpen, "clicking the arrowless friend field must offer suggestions");
            SettingsUsabilityChecks.CheckOpenPicker(firstFriendBox, screenshots, "decision-suggestion-drop.png");
            // Focused real text rendering: both text and caret must fit a full line,
            // including while the suggestion popup is open.
            editable.SelectAll();
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, editable, "实际输入AB"));
            Drain();
            Assert(editable.Text == "实际输入AB" && editor.Rows[0].AgentInputText == "实际输入AB",
                $"typing into the focused friend editor did not reach the input: '{editable.Text}'");
            var textRect = editable.GetRectFromCharacterIndex(0);
            var caretRect = editable.GetRectFromCharacterIndex(editable.Text.Length);
            var host = (ScrollViewer)editable.Template.FindName("PART_ContentHost", editable);
            Assert(!textRect.IsEmpty && textRect.Height >= editable.FontSize && caretRect.Height >= editable.FontSize
                && host.ViewportHeight >= editable.FontSize && textRect.Bottom <= editable.ActualHeight,
                $"friend input text/caret clipped: text={textRect}, caret={caretRect}, viewport={host.ViewportHeight:F1}");
            Save(settingsWindow, screenshots, "decision-preset-focused-typing.png");
            var escapeArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editWindow)!, 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            };
            editable.RaiseEvent(escapeArgs);
            Drain();
            Assert(!firstFriendBox.IsDropDownOpen && editWindow.IsVisible,
                "Esc with open suggestion dropdown closed the window instead of collapsing the dropdown");
            firstFriendBox.SelectedItem = editor.Choices.First(c => c.AgentId == f.AgentA);
            Drain();
            Assert(editor.Rows[0].SelectedAgent?.AgentId == f.AgentA,
                "selecting an arrowless suggestion must retain the exact friend binding");
            editable.Text = "外部视觉顾问";
            Drain();
            Assert(editor.Rows[0].SelectedAgent is null && editor.Rows[0].AgentInputText == "外部视觉顾问",
                "editing after a suggestion must keep custom text and release the explicit binding");

            // Removing a rule remains available through the card context menu, not a visible button.
            editor.AddRowCommand.Execute(null);
            Drain();
            var lastCard = Descendants<Border>((ItemsControl)editWindow.FindName("RuleRows")).Last(b => b.Name == "RuleCard");
            var remove = (MenuItem)lastCard.ContextMenu.Items[0];
            lastCard.ContextMenu.PlacementTarget = lastCard;
            lastCard.ContextMenu.IsOpen = true;
            Drain();
            Assert(remove.Command?.CanExecute(null) == true, "card context menu must offer removal");
            remove.Command!.Execute(null);
            lastCard.ContextMenu.IsOpen = false;
            Drain();
            Assert(editor.Rows.Count == 3, "card context menu did not remove the intended row");

            // Save and reopen to verify two distinct unbound free-text rows round-trip without colliding on Guid.Empty.
            editor.SaveCommand.Execute(null);
            Until(() => f.Presets.Count == 1 && !editWindow.IsVisible);
            var savedPreset = f.Presets.Single();
            Assert(savedPreset.Rules.Count == 3
                && savedPreset.Rules[0].AgentId == Guid.Empty && savedPreset.Rules[0].TargetText == "外部视觉顾问" && savedPreset.Rules[0].AgentState == "unbound"
                && savedPreset.Rules[1].AgentId == Guid.Empty && savedPreset.Rules[1].TargetText == "安全同学" && savedPreset.Rules[1].AgentState == "unbound"
                && savedPreset.Rules[2].AgentId == f.AgentA && savedPreset.Rules[2].AgentState == "available",
                "preset save did not preserve distinct unbound free-text rows alongside explicit bound row");

            var presetItem = f.Main.AllSettings.DecisionPresets.Items.Single();
            presetItem.EditCommand.Execute(null);
            Until(() => PopupSurface.Find<DecisionRuleSetEditWindow>(settingsWindow) is not null);
            var reopenWin = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(settingsWindow);
            var reopenEditor = (DecisionRuleSetEditorViewModel)reopenWin.DataContext;
            Assert(reopenEditor.Rows.Count == 3
                && reopenEditor.Rows[0].SelectedAgent is null && reopenEditor.Rows[0].AgentInputText == "外部视觉顾问"
                && reopenEditor.Rows[1].SelectedAgent is null && reopenEditor.Rows[1].AgentInputText == "安全同学"
                && reopenEditor.Rows[2].SelectedAgent?.AgentId == f.AgentA,
                "reopening preset mixed up distinct unbound free-text rows");
            Assert(reopenEditor.Choices.All(c => c.AgentId != Guid.Empty), "unbound Guid.Empty must never enter dropdown Choices");
            reopenWin.Close();
            settingsWindow.Close();

            // Verify import preview preserves unbound free-text label and counts it as unavailable.
            var group = CreateSyntheticGroup(f.Team, isDirect: false, f.ProjectId, f.BranchId, f.AgentA);
            var projectRulesVm = new DecisionProjectRulesViewModel(f.Main.GatewayForTest, f.ProjectId, f.Team, group.Name, () => f.BranchId);
            Wait(projectRulesVm.RefreshAsync());
            DecisionImportViewModel? importVm = null;
            projectRulesVm.ImportRequested += vm => importVm = vm;
            projectRulesVm.ImportCommand.Execute(null);
            Assert(importVm is not null, "import VM did not open");
            Wait(importVm!.LoadAsync());
            Until(() => importVm.PreviewRules.Count == 3);
            Assert(importVm.PreviewRules[0].AgentName == "外部视觉顾问" && !importVm.PreviewRules[0].IsAvailable
                && importVm.PreviewRules[0].StateText.Contains("未绑定"),
                "import preview did not display unbound free-text target");
        }

        // 2. Old Hub (decision-api/1 only, without decision-rule-targets/1): blocks arbitrary free text cleanly, allows unique name match without sending target_text.
        using (var legacyHub = new Fixture(supportsDecisionApi: true, supportsRuleTargets: false))
        {
            var editor = new DecisionRuleSetEditorViewModel(
                "旧 Hub 预设", hasName: true, "旧 Hub", [],
                [new DecisionAgentOption(legacyHub.AgentA, "好友甲")],
                "note",
                (_, rules, _) =>
                {
                    Assert(rules.All(r => r.TargetText is null && r.AgentId != Guid.Empty),
                        "client sent target_text or Guid.Empty to an old Hub without decision-rule-targets/1");
                    return Task.CompletedTask;
                },
                allowFreeTextTarget: false);
            var legacyOwner = new Window { Width = 720, Height = 620, ShowInTaskbar = false };
            legacyOwner.Show();
            new DecisionRuleSetEditWindow(editor).Show(legacyOwner);
            var legacyWindow = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(legacyOwner);
            var legacyRows = (ItemsControl)legacyWindow.FindName("RuleRows");
            Assert(!Descendants<ComboBox>(legacyRows).Any(), "legacy Hub must not render a dropdown or suggestion popup");
            var legacyInput = Descendants<TextBox>(legacyRows).Single(b => b.Name == "LegacyFriendBox");
            var legacyNote = (TextBlock)legacyWindow.FindName("CandidateNoteText");
            Assert(legacyInput.IsVisible && legacyNote.IsVisible && legacyNote.Text.Contains("不支持自由文本"),
                "legacy Hub must display a text field and the explicit unsupported-service note");
            Save(legacyOwner, screenshots, "decision-preset-vertical-legacy.png");
            editor.Rows[0].TaskText = "未匹配任务";
            editor.Rows[0].AgentInputText = "不存在的人";
            editor.SaveCommand.Execute(null);
            Drain();
            Assert(editor.Error is not null && editor.Error.Contains("不支持自由文本"),
                "old Hub editor did not reject arbitrary free text before RPC");

            editor.Rows[0].AgentInputText = "好友甲";
            editor.SaveCommand.Execute(null);
            Drain();
            Assert(editor.Error is null && !legacyWindow.IsOpen, $"unique available name on old Hub should resolve locally without target_text: {editor.Error}");
            legacyOwner.Close();
        }
    }

    private static void CheckProvidersAndPresets(string? screenshots)
    {
        using var f = new Fixture(supportsDecisionApi: true, alternateProvider: true);
        f.Main.AllSettings.Category = SettingsCategory.Appearance;
        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Drain();
        CheckNavigation(f, window, screenshots);

        Select((RadioButton)window.FindName("DecisionProvidersCategory"));
        Until(() => f.CatalogReads >= 1 && !f.Main.AllSettings.DecisionProviders!.IsLoading);
        Assert(f.Main.AllSettings.IsDecisionProvidersCategory, "Provider child navigation did not select its page");
        AssertNoPageTitle(window, "Decision API · Provider", "Decision API·Provider");

        // The actual New button first displays only registered types. Select a second synthetic descriptor
        // to prove the selector is not hard-coded to Google, then exercise the real editor/save path.
        var vm = f.Main.AllSettings.DecisionProviders!;
        Invoke((Button)window.FindName("NewDecisionProvider"));
        var picker = (FrameworkElement)window.FindName("DecisionProviderTypePicker");
        Until(() => picker.IsVisible && vm.IsChoosingType);
        Assert(PopupSurface.Find<DecisionProviderEditWindow>(window) is null, "New bypassed the provider type picker");
        var typeList = (ItemsControl)window.FindName("DecisionProviderTypeList");
        Assert(typeList.Items.Count == 2 && vm.ProviderTypes.Count == 2, "provider type picker is not driven by the returned catalog");
        window.UpdateLayout();
        Save(window, screenshots, "settings-provider-type-picker.png");
        var choice = Descendants<Button>(typeList).Single(button => button.CommandParameter is DecisionProviderTypeView type && type.TypeKey == "synthetic_alternate");
        Invoke(choice);
        Until(() => PopupSurface.Find<DecisionProviderEditWindow>(window) is not null);
        var editorWindow = SettingsEditorChecks.Require<DecisionProviderEditWindow>(window);
        var editor = (DecisionProviderEditorViewModel)editorWindow.DataContext;
        Assert(editor.SelectedType?.TypeKey == "synthetic_alternate" && !vm.IsChoosingType, "chosen provider type was not applied to the editor");
        var name = (TextBox)editorWindow.FindName("ProviderNameBox");
        var typePicker = (ComboBox)editorWindow.FindName("ProviderTypePicker");
        var help = (SettingsHint)editorWindow.FindName("ProviderTypeHelp");
        var typeEnd = typePicker.TranslatePoint(new Point(typePicker.ActualWidth, 0), name);
        Assert(typePicker.IsVisible && typeEnd.X < 0 && Math.Abs(typeEnd.Y) <= 1
            && help.IsVisible && Equals(help.ToolTip, editor.TypeDescription), "provider type and name should share a row with type help");
        name.Text = "研发分工";
        var keyField = editor.Fields.Single(field => field.IsSecret);
        var secret = Descendants<PasswordBox>(editorWindow).Single(box => box.IsVisible);
        const string fakeSecret = "synthetic-google-key-do-not-display";
        secret.Password = fakeSecret;
        Drain();
        Assert(ReferenceEquals(secret.DataContext, keyField) && keyField.SecretStatus == Loc.T("Decision.0058")
            && Descendants<SettingsHint>(editorWindow).Any(hint => hint.IsVisible && Equals(hint.ToolTip, keyField.Description)),
            "the write-only provider field must update the draft and offer the supplied description");
        var test = IconAction(editorWindow, editor.TestCommand, "Play");
        Invoke(test);
        Until(() => !editor.IsTesting && editor.TestResult is not null);
        Assert(editor.TestSucceeded && f.TestCalls == 1 && f.Providers.Count == 0, "draft test runs once without saving");
        Assert(AutomationProperties.GetName(editorWindow) == editor.Title, "provider popup title");
        var notice = (TextBlock)editorWindow.FindName("ProviderDataNotice");
        var result = (TextBlock)editorWindow.FindName("ProviderTestResult");
        Assert(notice.IsVisible && notice.Text == editor.DataNotice && result.IsVisible && result.Text == editor.TestResult,
            "the provider data notice and draft result must stay visible");
        Save(window, screenshots, "decision-provider-edit.png");

        Invoke(SettingsEditorChecks.ActionButton(editorWindow, "SaveButton"));
        Until(() => f.Providers.Count == 1 && !editorWindow.IsVisible);
        Assert(f.Providers[0].TypeKey == "synthetic_alternate", "saving used a different provider type than the actual choice");
        Assert(f.Providers[0].HasSecrets["api_key"], "saved provider records secret presence only");
        Assert(!f.Providers[0].Values.ContainsKey("api_key"), "plain values never include secret");
        Assert(!vm.Items.Single().AccessibleName.Contains(fakeSecret, StringComparison.Ordinal),
            "provider list never exposes secret text");

        CheckStoredProviderSecret(window, vm.Items.Single(), screenshots);

        // Toggle active on and deactivate all.
        var item = vm.Items.Single();
        item.IsActive = true;
        Until(() => vm.HasActive && !vm.IsSwitching);
        Assert(item.IsActive && f.ActiveProviderId == item.ProviderId, "single-active toggle updates from server response");
        SecondaryWindowsChecks.AssertCaption(window, "全部设置", "SettingsGear");
        Save(window, screenshots, "decision-providers.png");
        SettingsHeaderChecks.Check(window, window, screenshots, "providers", "DecisionProvidersCard", "ProviderHeader",
            "DecisionProviderList", ["RefreshProviderButton", "NewDecisionProvider"], () =>
            {
                var reads = f.CatalogReads;
                Invoke((Button)window.FindName("RefreshProviderButton"));
                Until(() => f.CatalogReads > reads && vm.RefreshCommand.CanExecute(null));
            }, leadingControl: "DecisionActiveSummary");

        Invoke((Button)window.FindName("DeactivateProviderButton"));
        Until(() => !vm.HasActive && !vm.IsSwitching);
        Assert(f.ActiveProviderId is null, "DeactivateAll clears active provider");

        // Switch to Presets sub-page, create named preset in popup, expand read-only, then two-step delete.
        f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;
        Until(() => f.PresetReads >= 1 && !f.Main.AllSettings.DecisionPresets!.IsLoading);
        Assert(((Border)window.FindName("DecisionPresetsEmpty")).IsVisible, "empty preset card missing");
        Invoke((Button)window.FindName("NewDecisionPreset"));
        var presetWindow = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(window);
        var presetEditor = (DecisionRuleSetEditorViewModel)presetWindow.DataContext;
        presetEditor.Name = "默认开发分工";
        presetEditor.Rows[0].TaskText = "前端页面与样式调整";
        presetEditor.Rows[0].SelectedAgent = presetEditor.Choices.First(c => c.AgentId == f.AgentA);
        presetEditor.AddRowCommand.Execute(null);
        presetEditor.Rows[1].TaskText = "服务端契约与存储";
        presetEditor.Rows[1].SelectedAgent = presetEditor.Choices.First(c => c.AgentId == f.AgentB);
        Assert(AutomationProperties.GetName(presetWindow) == presetEditor.Title, "preset popup title");
        Save(window, screenshots, "decision-preset-edit.png");
        Invoke(SettingsEditorChecks.ActionButton(presetWindow, "SaveButton"));
        Until(() => f.Presets.Count == 1 && !presetWindow.IsVisible);

        var presets = f.Main.AllSettings.DecisionPresets!;
        SettingsHeaderChecks.Check(window, window, screenshots, "presets", "DecisionPresetsCard", "PresetHeader",
            "DecisionPresetList", ["RefreshPresetButton", "NewDecisionPreset"], () =>
            {
                var reads = f.PresetReads;
                Invoke((Button)window.FindName("RefreshPresetButton"));
                Until(() => f.PresetReads > reads && presets.RefreshCommand.CanExecute(null));
            }, leadingControl: "PresetSearchBox");
        var presetItem = presets.Items.Single();
        presetItem.IsExpanded = true;
        Until(() => presetItem.Rules.Count == 2);
        Save(window, screenshots, "decision-presets.png");

        presetItem.DeleteCommand.Execute(null);
        Assert(presetItem.IsConfirmingDelete && f.PresetDeletes == 0, "first delete click asks confirmation");
        presetItem.CancelDeleteCommand.Execute(null);
        Assert(!presetItem.IsConfirmingDelete && f.PresetDeletes == 0, "cancel keeps preset");
        presetItem.DeleteCommand.Execute(null);
        presetItem.DeleteCommand.Execute(null);
        Until(() => f.PresetDeletes == 1 && presets.Items.Count == 0);

        f.Main.AllSettings.IsDecisionApiEnabled = false;
        Drain();
        Assert(f.Main.AllSettings.Category == SettingsCategory.Lab
            && !((FrameworkElement)window.FindName("DecisionSubItems")).IsVisible,
            "disabling the experiment did not leave the hidden page safely");
        Assert(f.Providers.Count == 1, "hiding Decision settings deleted provider configuration");
        window.Close();
    }

    private static void CheckStoredProviderSecret(AllSettingsWindow window, DecisionProviderItem item, string? screenshots)
    {
        var width = window.Width;
        var height = window.Height;
        var appearance = new AppearanceManager(window);
        window.Width = 560;
        window.Height = 480;
        appearance.Apply(ThemeChoice.Dark, false, false);
        Drain();

        var list = (ItemsControl)window.FindName("DecisionProviderList");
        Invoke(Descendants<Button>(list).Single(button => button.Command == item.EditCommand));
        var popup = SettingsEditorChecks.Require<DecisionProviderEditWindow>(window);
        var editor = (DecisionProviderEditorViewModel)popup.DataContext;
        var field = editor.Fields.Single(field => field.IsSecret);
        var box = Descendants<PasswordBox>(popup).Single(box => box.IsVisible);
        Assert(box.Password.Length == 0 && field.HasStoredSecret && ((TextBlock)popup.FindName("ProviderTypeName")).IsVisible
            && !((ComboBox)popup.FindName("ProviderTypePicker")).IsVisible, "saved provider must keep its type and hide the secret");
        var clear = IconAction(popup, field.ClearSecretCommand, "Trash");
        Save(window, screenshots, "decision-provider-narrow-dark.png");

        box.Password = "synthetic-replacement";
        Invoke(clear);
        Assert(field.IsClearing && box.Password.Length == 0 && !clear.IsVisible,
            "clearing the secret must erase its replacement draft and expose only undo");
        Invoke(IconAction(popup, field.UndoClearCommand, "Reply"));
        Assert(!field.IsClearing && field.SecretStatus == Loc.T("Decision.0059") && clear.IsVisible,
            "undo must keep the original secret without redisplaying it");

        var scroll = (ScrollViewer)popup.FindName("ProviderScroll");
        scroll.ScrollToBottom();
        Drain();
        var timeout = (TextBox)popup.FindName("ProviderTimeoutBox");
        var timeoutEnd = timeout.TranslatePoint(new Point(timeout.ActualWidth, timeout.ActualHeight), scroll);
        Assert(timeoutEnd.X <= scroll.ViewportWidth + 1 && timeoutEnd.Y <= scroll.ViewportHeight + 1 && timeoutEnd.Y >= timeout.ActualHeight - 1
            && ((TextBlock)popup.FindName("ProviderDataNotice")).IsVisible, "narrow provider form must reach the timeout and preserve the privacy notice");
        Invoke(SettingsEditorChecks.ActionButton(popup, "CloseButton"));
        Assert(editor.ConfirmDiscard && popup.IsOpen, "secret edits must use the draft discard guard");
        Invoke(Descendants<Button>(popup).Single(button => button.Command == editor.DiscardCommand));
        Until(() => !popup.IsOpen);
        window.Width = width;
        window.Height = height;
        appearance.Apply(ThemeChoice.Light, false, false);
        Drain();
    }

    private static void CheckPresetNameFilter(string? screenshots)
    {
        using var f = new Fixture(supportsDecisionApi: true);
        f.SeedPresetForImport();
        var seed = f.Presets.Single();
        f.Presets.Add(seed with { PresetId = Guid.NewGuid(), Name = "Review · 客户端" });
        f.Presets.Add(seed with { PresetId = Guid.NewGuid(), Name = "Review · 服务端" });
        var previous = AppLocalization.Current.Choice;
        var all = f.Main.AllSettings;
        all.IsDecisionApiEnabled = true;
        all.Category = SettingsCategory.DecisionPresets;
        var vm = all.DecisionPresets!;
        var window = new AllSettingsWindow(f.Main, _ => { }) { Width = 560, ShowInTaskbar = false };
        window.Show();
        try
        {
            var box = (TextBox)window.FindName("PresetSearchBox");
            var list = (ItemsControl)window.FindName("DecisionPresetList");
            var noResults = (Border)window.FindName("PresetNoMatches");
            var empty = (Border)window.FindName("DecisionPresetsEmpty");
            var clear = (Button)window.FindName("ClearPresetFilterButton");
            var refresh = (Button)window.FindName("RefreshPresetButton");
            var add = (Button)window.FindName("NewDecisionPreset");
            void Type(string text)
            {
                box.SetCurrentValue(TextBox.TextProperty, text);
                Drain();
                Assert(vm.FilterText == text && !all.HasSearchText, "preset filter crossed into sidebar search");
            }

            Until(() => list.Items.Count == 3 && refresh.IsEnabled);
            var first = (DecisionPresetItem)list.Items[0];
            first.IsExpanded = true;
            Until(() => first.Rules.Count == 2);
            var reads = f.PresetReads;
            foreach (var language in new[] { LanguageChoice.ZhCn, LanguageChoice.EnUs })
            {
                AppLocalization.Current.Apply(language);
                Drain();
                var suffix = language == LanguageChoice.ZhCn ? "zh" : "en";
                Type("  rEvIeW  ");
                Assert(list.Items.Count == 2 && clear.IsVisible && !noResults.IsVisible,
                    "case-insensitive matching or trimming failed");
                Type(language == LanguageChoice.ZhCn ? "客户端" : "review");
                Assert(list.Items.Count == (language == LanguageChoice.ZhCn ? 1 : 2)
                    && ((DecisionPresetItem)list.Items[0]).Name == "Review · 客户端",
                    "Chinese or English preset name filter returned the wrong rows");
                Save(window, screenshots, $"preset-filter-560-{suffix}.png");
                Type("前端页面");
                Assert(noResults.IsVisible && !empty.IsVisible && list.Items.Count == 0 && vm.Items.Count == 3
                    && refresh.IsEnabled && add.IsEnabled && Descendants<TextBlock>(noResults).Any(t => t.Text == Loc.T("Settings.PresetNoMatches")),
                    "rule content must not match names, hide controls or empty the catalog");
                Save(window, screenshots, $"preset-no-match-560-{suffix}.png");
                Invoke(clear);
                Assert(box.Text.Length == 0 && list.Items.Count == 3 && ReferenceEquals(first, list.Items[0]) && first.IsExpanded,
                    "clear must restore the same expanded row");
            }
            Type("   ");
            Assert(list.Items.Count == 3 && f.PresetReads == reads,
                $"filtering must be local and treat whitespace as empty (rows {list.Items.Count}, reads {reads} -> {f.PresetReads})");
            Type("服务端");
            box.Focus();
            Drain();
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, 0, Key.Escape)
                { RoutedEvent = UIElement.PreviewKeyDownEvent };
            box.RaiseEvent(escape);
            Drain();
            Assert(escape.Handled && window.IsVisible && vm.FilterText.Length == 0 && list.Items.Count == 3,
                "Escape should clear the focused filter before closing settings");
            Assert(box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) && refresh.IsKeyboardFocused
                && refresh.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) && add.IsKeyboardFocused,
                "Tab should reach refresh and new in order");

            Type("review");
            f.Presets[2] = f.Presets[2] with { Name = "后端任务", Version = 2 };
            Invoke(refresh);
            Until(() => f.PresetReads > reads && vm.RefreshCommand.CanExecute(null));
            Assert(box.Text == "review" && list.Items.Count == 1 && vm.Items.Count == 3,
                "an external rename should refresh the filtered projection");
            var match = (DecisionPresetItem)list.Items[0];
            var edit = Descendants<Button>(list).Single(b => b.IsVisible && ReferenceEquals(b.Command, match.EditCommand));
            Invoke(edit);
            Until(() => PopupSurface.Find<DecisionRuleSetEditWindow>(window) is not null);
            var dialog = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(window);
            var editor = (DecisionRuleSetEditorViewModel)dialog.DataContext;
            editor.Name = "界面分工";
            editor.SaveCommand.Execute(null);
            Until(() => !dialog.IsVisible && noResults.IsVisible && vm.RefreshCommand.CanExecute(null));
            Invoke(clear);
            Assert(list.Items.Count == 3 && vm.Items.Single(i => i.PresetId == match.PresetId).Name == "界面分工",
                "editing a filtered result must retain its identity after the name no longer matches");
            Type("界面");
            all.Category = SettingsCategory.Appearance;
            Assert(vm.FilterText.Length == 0, "a previous page's query leaked into the next visit");
            Console.WriteLine("PASS: preset filter (zh/en 560 DIP, keyboard, names only, clear, refresh, rename, preserved catalog)");
        }
        finally
        {
            window.Close();
            AppLocalization.Current.Apply(previous);
            Drain();
        }
    }

    private static void CheckNavigation(Fixture f, AllSettingsWindow window, string? screenshots)
    {
        var all = f.Main.AllSettings;
        var search = (TextBox)window.FindName("SettingsSearchBox");
        var clear = (Button)window.FindName("ClearSearchButton");
        var noResults = (FrameworkElement)window.FindName("NavNoResults");
        var extensions = (SettingsNavGroup)window.FindName("ExtensionsSubItems");
        var decision = (SettingsNavGroup)window.FindName("DecisionSubItems");
        var mcp = (RadioButton)window.FindName("McpCategory");
        var skill = (RadioButton)window.FindName("SkillCategory");
        var provider = (RadioButton)window.FindName("DecisionProvidersCategory");
        var presets = (RadioButton)window.FindName("DecisionPresetsCategory");
        var lab = (RadioButton)window.FindName("LabCategory");
        var appearance = (RadioButton)window.FindName("FirstCategory");

        Assert(search.IsVisible && appearance.IsVisible && mcp.IsVisible && skill.IsVisible && extensions.IsVisible,
            "sidebar search or expanded Extensions children missing at startup");
        var expansion = (IExpandCollapseProvider)new ExpanderAutomationPeer(extensions).GetPattern(PatternInterface.ExpandCollapse)!;
        Assert(expansion.ExpandCollapseState == ExpandCollapseState.Expanded, "secondary groups must start expanded");
        Assert(!all.IsDecisionApiEnabled && !decision.IsVisible && lab.IsVisible,
            "Decision group is not hidden by default or Lab is missing");
        AssertNoPageTitle(window, "外观");

        void Search(string value)
        {
            search.SetCurrentValue(TextBox.TextProperty, value);
            Drain();
            Assert(all.SearchText == value, "real search box failed to update the filter");
        }

        expansion.Collapse();
        Drain();
        Assert(!mcp.IsVisible && !skill.IsVisible && extensions.IsVisible, "collapsing a group should hide only its children");
        Search("sKiLl");
        Assert(expansion.ExpandCollapseState == ExpandCollapseState.Expanded && skill.IsVisible && extensions.IsVisible && !mcp.IsVisible && !appearance.IsVisible
            && all.Category == SettingsCategory.Appearance, "child search failed or changed the current content page");
        Save(window, screenshots, "settings-search.png");
        Search("扩展");
        Assert(mcp.IsVisible && skill.IsVisible && extensions.IsVisible, "group-name search did not show both children");
        Search("provider");
        Assert(!decision.IsVisible && noResults.IsVisible, "disabled experiment leaked into search results");
        Search("无匹配设置_012345");
        Assert(noResults.IsVisible && !extensions.IsVisible && !lab.IsVisible, "empty search result did not filter sidebar");
        Invoke(clear);
        Assert(all.SearchText.Length == 0 && !noResults.IsVisible && appearance.IsVisible && !skill.IsVisible
            && expansion.ExpandCollapseState == ExpandCollapseState.Collapsed,
            "clearing search should restore the user's collapsed group");
        expansion.Expand();
        Drain();
        Assert(mcp.IsVisible && skill.IsVisible, "expanding the group should reveal its children");

        Select(lab);
        Assert(all.Category == SettingsCategory.Lab && ((FrameworkElement)window.FindName("LabPanel")).IsVisible,
            "Lab child did not open its content");
        var labToggle = (CheckBox)window.FindName("DecisionApiToggle");
        Assert(labToggle.IsVisible && labToggle.IsChecked == false, "Lab switch is not a visible, initially off control");
        ((IToggleProvider)new CheckBoxAutomationPeer(labToggle).GetPattern(PatternInterface.Toggle)!).Toggle();
        Drain();
        Assert(all.IsDecisionApiEnabled && decision.IsVisible && provider.IsVisible && presets.IsVisible,
            "Lab switch failed to reveal both Decision children");
        Save(window, screenshots, "settings-lab.png");

        Select(appearance);
        Assert(decision.IsVisible && provider.IsVisible && presets.IsVisible && mcp.IsVisible && skill.IsVisible,
            "secondary menus collapse again when navigating to another page");
        Search("Decision API");
        Assert(decision.IsVisible && provider.IsVisible && presets.IsVisible, "Decision group search did not show both subpages");
        Search("provider");
        Assert(provider.IsVisible && !presets.IsVisible, "Decision child search did not filter individual subpages");
        Invoke(clear);

        void CheckStableWidth(string variant)
        {
            var nav = (ScrollViewer)window.FindName("NavScroll");
            var panel = (FrameworkElement)window.FindName("ContentHost");
            var theme = (TextBlock)window.FindName("ThemeSectionTitle");
            double[] Measure() => [nav.ActualWidth, appearance.ActualWidth, panel.ActualWidth,
                panel.TranslatePoint(new Point(), window).X, theme.TranslatePoint(new Point(), window).X];
            var expanded = Measure();
            var title = ((DockPanel)decision.Header).Children.OfType<TextBlock>().Last();
            var header = (ToggleButton)decision.Template.FindName("HeaderSite", decision);
            var arrow = (FrameworkElement)header.Template.FindName("Chevron", header);
            Assert(title.ActualHeight <= 24 && title.TranslatePoint(new Point(title.ActualWidth, 0), arrow).X <= 0.5,
                $"Decision API label did not fit the {variant} navigation ({title.RenderSize}, header {header.RenderSize})");
            var overflow = nav.ScrollableHeight;
            Save(window, screenshots, $"settings-nav-{variant}-open.png");
            var api = (IExpandCollapseProvider)new ExpanderAutomationPeer(decision).GetPattern(PatternInterface.ExpandCollapse)!;
            foreach (var toggle in new Action[] { expansion.Collapse, api.Collapse, expansion.Expand, api.Expand })
            {
                toggle();
                Drain();
                Assert(Measure().SequenceEqual(expanded) && skill.IsVisible == extensions.IsExpanded
                    && provider.IsVisible == decision.IsExpanded, $"toggling a group shifted the {variant} layout or affected another group");
            }
            Search("外观");
            Assert(Measure().SequenceEqual(expanded) && !decision.IsVisible && !extensions.IsVisible,
                $"filtering the {variant} navigation shifted the content");
            if (variant == "scrollbar") Assert(overflow > 0 && nav.ScrollableHeight == 0, "navigation must cross scrollbar threshold");
            Invoke(clear);
            Assert(Measure().SequenceEqual(expanded) && provider.IsVisible && mcp.IsVisible,
                $"restoring {variant} groups shifted the content");
        }

        var width = window.Width;
        var height = window.Height;
        CheckStableWidth("normal");
        window.Height = 590;
        Drain();
        CheckStableWidth("scrollbar");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        Drain();
        window.UpdateLayout();
        Assert(search.IsVisible && extensions.IsVisible && decision.IsVisible && search.ActualWidth > 0,
            "minimum-size settings navigation or search disappeared");
        CheckStableWidth("narrow");
        Save(window, screenshots, "settings-nav-narrow.png");
        window.Width = width;
        window.Height = height;
        Drain();
    }

    private static void AssertNoPageTitle(AllSettingsWindow window, params string[] oldTitles)
    {
        var content = (FrameworkElement)window.FindName("ContentScroll");
        Assert(!Descendants<TextBlock>(content).Any(text => text.IsVisible && text.FontSize >= 18
               && oldTitles.Contains(text.Text, StringComparer.Ordinal)), "duplicate large page title still appears in content");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject obj) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
        {
            var child = VisualTreeHelper.GetChild(obj, i);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Select(RadioButton radio)
    {
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(radio).GetPattern(PatternInterface.SelectionItem)!).Select();
        Drain();
    }

    private static Button IconAction(FrameworkElement scope, ICommand command, string kind)
    {
        var button = Descendants<Button>(scope).Single(b => b.IsVisible && b.Command == command);
        Assert(button.Content is HubIcon icon && icon.Kind == kind && button.Focusable && button.IsTabStop
            && button.ToolTip is string tip && !string.IsNullOrWhiteSpace(tip) && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)),
            $"missing accessible {kind} action");
        return button;
    }

    private static void Invoke(Button button)
    {
        Until(() => button.IsVisible && button.IsEnabled);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void CheckServerProxy()
    {
        using var f = new Fixture(supportsDecisionApi: true);
        var vm = f.Main.AllSettings.ServerProxy!;
        Wait(vm.OpenAsync());
        Assert(vm.IsLoaded && vm.IsDirect, "server proxy loads initial direct mode");

        vm.IsHttp = true;
        vm.AddressDraft = "http://proxy.example.test";
        vm.SaveCommand.Execute(null);
        Drain();
        Assert(vm.Error is not null && f.ProxyWrites == 0, "missing port is rejected locally before RPC");

        vm.AddressDraft = "http://127.0.0.1:7890/";
        vm.SaveCommand.Execute(null);
        Until(() => f.ProxyWrites == 1 && vm.Notice is not null);
        Assert(f.ServerProxy.Mode == "http" && f.ServerProxy.Address == "http://127.0.0.1:7890", "normalized server proxy is saved");
    }

    private static void CheckEmptyComboBox()
    {
        var picker = new ComboBox { Width = 200, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        picker.SetResourceReference(FrameworkElement.StyleProperty, "Settings.ComboBox");
        PickerDropDown.SetIsJoined(picker, true);
        var window = new Window { Width = 360, Height = 250, Content = picker, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            picker.ApplyTemplate();
            picker.IsDropDownOpen = true;
            Drain();
            var message = (TextBlock)picker.Template.FindName("FilterNoMatches", picker);
            Assert(message.IsVisible && message.Text == Loc.T("Picker.NoOptions") && message.ActualHeight > 0,
                "an empty dropdown displayed a blank frame");
            picker.IsDropDownOpen = false;
            picker.Items.Add("测试选项");
            picker.IsDropDownOpen = true;
            Drain();
            Assert(!message.IsVisible && picker.ItemContainerGenerator.ContainerFromIndex(0) is ComboBoxItem { IsVisible: true },
                "adding an item did not restore the dropdown options");
        }
        finally { window.Close(); }
    }

    private static void CheckGroupRulesAndImport(string? screenshots)
    {
        using var f = new Fixture(supportsDecisionApi: true, multi: true);

        var direct = CreateSyntheticGroup(f.Team, isDirect: true);
        f.Main.SelectedGroup = direct;
        Assert(!f.Main.ShowsDecisionGroupTool, "direct chat hides Decision tool");

        var group = CreateSyntheticGroup(f.Team, isDirect: false, f.ProjectId, f.BranchId, f.AgentA);
        f.Main.SelectedGroup = group;
        Assert(!f.Main.ShowsDecisionGroupTool, "fresh client exposed a disabled experimental group tool");
        f.Main.AllSettings.IsDecisionApiEnabled = true;
        Drain();
        Assert(f.Main.ShowsDecisionGroupTool, "enabled Lab shows Decision tool on Decision-capable Hub");

        var overflow = new ActivityOverflowView { Host = f.Main, Group = group };
        overflow.Measure(new Size(380, 480));
        overflow.Arrange(new Rect(0, 0, 380, 480));
        Assert(overflow.FindName("DecisionRulesButton") is null, "member list still contains Decision rules");
        var popOutVm = new ChatWindowViewModel(f.Main, group);
        popOutVm.OpenGroupSettingsCommand.Execute(null);
        var settings = new GroupSettingsDialog();
        var rulesWindow = new Window { Width = 1050, Height = 790, Content = new Grid(),
            ShowActivated = false, ShowInTaskbar = false };
        rulesWindow.Show();
        settings.Open(rulesWindow, f.Main);
        Drain();
        var host = (ContentControl)settings.FindName("RulesHost");
        var rules = (DecisionProjectRulesPanel)host.Content;
        var popOutRules = (DecisionProjectRulesViewModel)rules.DataContext;
        Until(() => f.ProjectRulesReads >= 1 && !popOutRules.IsLoading);
        Assert(popOutRules.Rules.Count == 1 && Window.GetWindow(rules) == rulesWindow, "group rules did not load inline");
        Assert(popOutRules.SummaryText == Loc.F("Decision.0025", 1) && popOutRules.AvailabilityWarning is null,
            "available rules should have a compact count with no warning");
        var profileScroll = (ScrollViewer)settings.FindName("ProfileScroll");
        profileScroll.ScrollToEnd();
        Drain();
        var refresh = IconAction(settings, popOutRules.RefreshCommand, "Refresh");
        Assert(((FrameworkElement)settings.FindName("ProfileHeading")).IsAncestorOf(refresh),
            "Decision refresh should be in the group settings title bar");
        var readsBeforeRefresh = f.ProjectRulesReads;
        Invoke(refresh);
        Until(() => f.ProjectRulesReads > readsBeforeRefresh);
        var importAction = IconAction(rules, popOutRules.ImportCommand, "Download");
        var editAction = IconAction(rules, popOutRules.EditCommand, "Edit");
        Assert(Equals(importAction.Background, rules.FindResource("Brush.InfoSoft"))
            && Equals(editAction.Background, rules.FindResource("Brush.AccentSoft")),
            "Decision import and edit should be distinguished by theme colors");
        Button[] actions =
        [
            importAction,
            editAction,
            IconAction(settings, f.Main.DeleteGroupCommand, "Trash")
        ];
        foreach (var action in actions)
        {
            var edge = (Border)action.Template.FindName("Edge", action);
            var start = edge.TranslatePoint(new Point(), profileScroll);
            var end = edge.TranslatePoint(new Point(edge.ActualWidth, edge.ActualHeight), profileScroll);
            Assert(edge.BorderThickness == new Thickness(1) && start.X >= 0 && start.Y >= 0
                && end.X <= profileScroll.ViewportWidth + 1 && end.Y <= profileScroll.ViewportHeight + 1,
                $"the outline for {AutomationProperties.GetName(action)} is outside the settings viewport");
        }
        Save(rulesWindow, screenshots, "decision-project-rules.png");
        Invoke((Button)rules.FindName("EditRulesButton"));
        var editor = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(rulesWindow);
        Assert(editor.IsVisible && !settings.IsEnabled, "rule editor did not open over group settings");
        var editorVm = (DecisionRuleSetEditorViewModel)editor.DataContext;
        Invoke((Button)editor.FindName("AddRuleButton"));
        Drain();
        var added = editorVm.Rows[1];
        Invoke(IconAction(editor, added.RemoveCommand, "Trash"));
        Assert(editorVm.Rows.Count == 1 && f.ProjectRules.Rules.Count == 1,
            "delete icon should immediately remove the selected draft row");
        SettingsUsabilityChecks.CheckHint(editor, "CandidateHelp", "Decision.Multi.GroupHelp");
        var groupPicker = Descendants<DecisionFriendPicker>(editor).Single();
        OpenPicker(groupPicker);
        Assert(groupPicker.Friends.Items.Count == 2 && groupPicker.Friends.SelectedItems.Count == 1,
            "group choices must be scoped to the active branch");
        SelectFriend(groupPicker, f.AgentC);
        PressPickerKey(groupPicker.Search, Key.Escape);
        Save(rulesWindow, screenshots, "decision-group-rule-edit.png");
        Invoke(SettingsEditorChecks.ActionButton(editor, "SaveButton"));
        Until(() => !editor.IsOpen);
        Assert(popOutRules.Rules.Single().AgentName.Contains("云杉") && f.ProjectRules.Rules.Single().AdditionalAgents?.Single().AgentId == f.AgentC,
            "the group failed to save and project the additional friend");
        Assert(!editor.IsOpen && settings.IsEnabled, "closing the rule editor did not restore group settings");

        // SSE version bump triggers refresh.
        var readsBeforeSse = f.ProjectRulesReads;
        group.NotifyDecisionRulesChanged(popOutRules.Version + 1);
        Until(() => f.ProjectRulesReads > readsBeforeSse);

        var importButton = (Button)rules.FindName("ImportPresetButton");
        Invoke(importButton);
        var emptyImport = SettingsEditorChecks.Require<DecisionImportWindow>(rulesWindow);
        var emptyVm = (DecisionImportViewModel)emptyImport.DataContext;
        Until(() => emptyVm.HasNoPresets);
        Assert(((TextBlock)emptyImport.FindName("NoPresets")).IsVisible
            && !((ComboBox)emptyImport.FindName("ImportPresetPicker")).IsVisible
            && !SettingsEditorChecks.ActionButton(emptyImport, "SaveButton").IsEnabled,
            "an empty preset catalog still presents import inputs");
        Save(rulesWindow, screenshots, "decision-import-empty.png");
        Invoke(SettingsEditorChecks.ActionButton(emptyImport, "CloseButton"));
        Assert(!emptyImport.IsOpen && settings.IsEnabled, "empty import did not return to group settings");

        // Import previews unavailable group members and enforces replace confirmation.
        f.SeedPresetForImport();
        Invoke(importButton);
        var importWindow = SettingsEditorChecks.Require<DecisionImportWindow>(rulesWindow);
        var importVm = (DecisionImportViewModel)importWindow.DataContext;
        Until(() => !importVm.IsLoading && importVm.PreviewRules.Count == 2);
        Assert(importVm.PreviewRules.Any(r => r.View.AgentId == f.AgentB && !r.IsAvailable),
            "import preview marks team friend absent from current group as unavailable");
        Assert(importVm.PreviewRules.Any(r => r.View.AgentId == f.AgentA && !r.IsAvailable
            && r.View.AdditionalAgents?.Single().AgentState == "not_in_project" && r.StateText == Loc.T("Decision.Multi.Partial")),
            "preview must project each friend and report partial availability");
        Assert(importVm.IsMerge && importVm.CanImport, "default merge mode is ready to import");

        importVm.IsReplace = true;
        Assert(!importVm.CanImport, "replace mode stays disabled until explicitly confirmed");
        importVm.IsReplaceConfirmed = true;
        Assert(importVm.CanImport, "confirming replace enables import");
        Save(rulesWindow, screenshots, "decision-import.png");

        importVm.IsMerge = true;
        Invoke(SettingsEditorChecks.ActionButton(importWindow, "SaveButton"));
        Until(() => importVm.IsDone);
        Assert(importVm.Result?.Contains("已导入 1 条，跳过 1 条", StringComparison.Ordinal) == true, "import reports imported and skipped counts");

        Invoke(SettingsEditorChecks.ActionButton(importWindow, "CloseButton"));
        var warning = (SettingsHint)rules.FindName("AvailabilityWarning");
        Assert(popOutRules.SummaryText == Loc.F("Decision.0025", 2) && warning.IsVisible
            && Equals(warning.ToolTip, Loc.F("Decision.Group.AvailabilityWarning", 1)),
            "unavailable rules must leave the count compact and expose an icon tooltip");
        Invoke((Button)rules.FindName("EditRulesButton"));
        editor = SettingsEditorChecks.Require<DecisionRuleSetEditWindow>(rulesWindow);
        editorVm = (DecisionRuleSetEditorViewModel)editor.DataContext;
        var unavailable = editorVm.Rows.Single(row => row.TaskText == "服务端契约与存储");
        Invoke(IconAction(editor, unavailable.RemoveCommand, "Trash"));
        Assert(editorVm.Rows.Count == 1 && f.ProjectRules.Rules.Count == 2, "the delete icon should change the draft immediately");
        Invoke(SettingsEditorChecks.ActionButton(editor, "SaveButton"));
        Until(() => !editor.IsOpen);
        Assert(f.ProjectRules.Rules.Count == 1 && popOutRules.AvailabilityWarning is null, "saving did not remove the persisted rule");
        f.Main.AllSettings.IsDecisionApiEnabled = false;
        Drain();
        Assert(!f.Main.ShowsDecisionGroupTool && !popOutVm.ShowsDecisionGroupTool
            && host.Content is null && !refresh.IsVisible,
            "disabling Lab did not immediately hide main and pop-out group entry points");
        rulesWindow.Close();
        popOutVm.Detach();
    }

    private static GroupViewModel CreateSyntheticGroup(Guid teamId, bool isDirect, Guid? projectId = null, Guid? branchId = null, Guid? memberAgentId = null)
    {
        IReadOnlyList<MemberViewModel> members = memberAgentId is { } id
            ? [new MemberViewModel("好友甲", "成员", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "空闲", []) { AgentId = id }]
            : [];
        return new GroupViewModel(
            isDirect ? "私聊好友" : "Decision 测试群",
            "合成测试",
            [Colors.CadetBlue, Colors.SteelBlue],
            members,
            new NullChannel())
        {
            ProjectId = projectId ?? Guid.NewGuid(),
            TeamId = teamId,
            PinnedBranchId = branchId,
            IsDirect = isDirect
        };
    }

    private sealed class NullChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    private static void Save(Window window, string? folder, string file)
    {
        if (folder is null) return;
        var animation = Stopwatch.StartNew();
        while (animation.ElapsedMilliseconds < 250) { Drain(); Thread.Sleep(1); }
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Max(1, window.ActualWidth), (int)Math.Max(1, window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, file));
        encoder.Save(output);
    }

    private static void Wait(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> condition) { var time = Stopwatch.StartNew(); while (!condition()) { if (time.Elapsed.TotalSeconds > 10) throw new TimeoutException("Decision check timed out."); Drain(); Thread.Sleep(1); } }
    private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame); }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }

    private sealed class Fixture : IDisposable
    {
        public Guid Team { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid BranchId { get; } = Guid.NewGuid();
        public Guid AgentA { get; } = Guid.NewGuid();
        public Guid AgentB { get; } = Guid.NewGuid();
        public Guid AgentC { get; } = Guid.NewGuid();
        public Guid AgentD { get; } = Guid.NewGuid();
        private readonly bool multi;

        public int CatalogVersion;
        public Guid? ActiveProviderId;
        public List<DecisionProviderView> Providers { get; } = [];
        public List<DecisionPresetView> Presets { get; } = [];
        public DecisionServerProxyView ServerProxy { get; private set; } = new() { Version = 0, Mode = "direct" };
        public DecisionProjectRulesView ProjectRules { get; private set; }

        public int CatalogReads, PresetReads, ProxyReads, ProxyWrites, TestCalls, PresetDeletes, ProjectRulesReads;
        public MainWindowViewModel Main { get; }

        private readonly DecisionProviderTypeView googleType = new()
        {
            TypeKey = "google_decisions",
            DisplayName = "Google Decisions API",
            Experimental = true,
            Description = "Synthetic Google Decisions provider descriptor.",
            DocumentationUrl = "https://aistudio.google.com/docs/decisions-api",
            DataTermsUrl = "https://aistudio.google.com/docs/terms",
            Capabilities = new DecisionProviderCapabilities
            {
                InputKinds = ["text"],
                QuestionKinds = ["binary", "choice", "score"],
                MaxQuestions = 1000,
                MaxOptions = 255,
                MaxScoreLevels = 255,
                ProvidesConfidence = true,
                ProvidesProbabilities = true
            },
            Fields =
            [
                new DecisionProviderField { Key = "api_key", Label = "API Key", Kind = "secret", Required = true, Description = "Synthetic API key" },
                new DecisionProviderField
                {
                    Key = "model",
                    Label = "Model",
                    Kind = "select",
                    Required = true,
                    DefaultValue = JsonSerializer.SerializeToElement("gemini-decision-1"),
                    Options = [new DecisionProviderOption("gemini-decision-1", "Gemini Decision 1 (gemini-decision-1)")]
                }
            ]
        };

        private readonly bool alternateProvider;

        public Fixture(bool supportsDecisionApi, bool alternateProvider = false, string? dataDirectory = null,
            bool supportsRuleTargets = true, bool supportsBrowserPreviews = false, bool multi = false)
        {
            this.alternateProvider = alternateProvider;
            this.multi = multi;
            ProjectRules = new DecisionProjectRulesView
            {
                ProjectId = ProjectId,
                BranchId = BranchId,
                Version = 1,
                Rules =
                [
                    new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "前端页面与样式调整", AgentId = AgentA, AgentDisplayName = multi ? "小满" : "好友甲", AgentState = "available" }
                ],
                Candidates = multi ? [new(AgentA, "小满"), new(AgentC, "云杉", true)] : [new DecisionAgentOption(AgentA, "好友甲")]
            };

            var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetTeamsAsync))
                    return Task.FromResult(new TeamsResult { Teams = [new() { TeamId = Team, Name = "合成 Decision 团队", CreatedAt = DateTimeOffset.UtcNow }] });

                if (method.Name == nameof(IAdminService.GetDecisionProviderCatalogAsync))
                {
                    CatalogReads++;
                    return Task.FromResult(Catalog());
                }

                if (method.Name == nameof(IAdminService.TestDecisionProviderAsync))
                {
                    TestCalls++;
                    return Task.FromResult(new DecisionProviderTestResult { Ok = true, ElapsedMs = 42, Usage = new DecisionUsage { InputTokens = 12, OutputTokens = 0, TotalTokens = 12 } });
                }

                if (method.Name == nameof(IAdminService.SaveDecisionProviderAsync))
                {
                    var cmd = (SaveDecisionProviderCommand)args![0]!;
                    if (cmd.ExpectedVersion != CatalogVersion)
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "conflict"));
                    var id = cmd.ProviderId ?? Guid.NewGuid();
                    var existing = Providers.FirstOrDefault(p => p.ProviderId == id);
                    var hasKey = cmd.Draft.Secrets.TryGetValue("api_key", out var edit)
                        ? edit.Action == "replace" || (edit.Action == "keep" && existing?.HasSecrets.GetValueOrDefault("api_key") == true)
                        : existing?.HasSecrets.GetValueOrDefault("api_key") == true;
                    var view = new DecisionProviderView
                    {
                        ProviderId = id,
                        Name = cmd.Draft.Name,
                        TypeKey = cmd.Draft.TypeKey,
                        Enabled = ActiveProviderId == id,
                        Values = new Dictionary<string, JsonElement>(cmd.Draft.Values, StringComparer.Ordinal),
                        HasSecrets = new Dictionary<string, bool>(StringComparer.Ordinal) { ["api_key"] = hasKey },
                        ProxyMode = cmd.Draft.ProxyMode,
                        TimeoutMs = cmd.Draft.TimeoutMs
                    };
                    Providers.RemoveAll(p => p.ProviderId == id);
                    Providers.Add(view);
                    CatalogVersion++;
                    return Task.FromResult(CmdResult(Catalog()));
                }

                if (method.Name == nameof(IAdminService.SetActiveDecisionProviderAsync))
                {
                    var cmd = (SetActiveDecisionProviderCommand)args![0]!;
                    if (cmd.ExpectedVersion != CatalogVersion)
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "conflict"));
                    ActiveProviderId = cmd.ProviderId;
                    CatalogVersion++;
                    return Task.FromResult(CmdResult(Catalog()));
                }

                if (method.Name == nameof(IAdminService.GetDecisionPresetsAsync))
                {
                    PresetReads++;
                    return Task.FromResult(PresetCatalog());
                }

                if (method.Name == nameof(IAdminService.GetDecisionPresetAsync))
                {
                    var presetId = (Guid)args![1]!;
                    return Task.FromResult(Presets.Single(p => p.PresetId == presetId));
                }

                if (method.Name == nameof(IAdminService.SaveDecisionPresetAsync))
                {
                    var cmd = (SaveDecisionPresetCommand)args![1]!;
                    var id = cmd.PresetId ?? Guid.NewGuid();
                    var existing = Presets.FirstOrDefault(p => p.PresetId == id);
                    var nextVersion = (existing?.Version ?? 0) + 1;
                    var saved = new DecisionPresetView
                    {
                        TeamId = Team,
                        PresetId = id,
                        Name = cmd.Name,
                        Version = nextVersion,
                        Rules = cmd.Rules.Select(r =>
                        {
                            if (r.AgentId == Guid.Empty)
                            {
                                var text = r.TargetText?.Trim() ?? string.Empty;
                                var matches = TeamCandidates().Where(c => string.Equals(c.DisplayName, text, StringComparison.OrdinalIgnoreCase)).ToArray();
                                if (matches.Length == 1)
                                {
                                    return new DecisionRuleView
                                    {
                                        Id = r.Id == Guid.Empty ? Guid.NewGuid() : r.Id,
                                        TaskText = r.TaskText,
                                        AgentId = matches[0].AgentId,
                                        AgentDisplayName = matches[0].DisplayName,
                                        AgentState = "available"
                                    };
                                }
                                return new DecisionRuleView
                                {
                                    Id = r.Id == Guid.Empty ? Guid.NewGuid() : r.Id,
                                    TaskText = r.TaskText,
                                    AgentId = Guid.Empty,
                                    AgentDisplayName = text,
                                    TargetText = text,
                                    AgentState = "unbound"
                                };
                            }
                            return new DecisionRuleView
                            {
                                Id = r.Id == Guid.Empty ? Guid.NewGuid() : r.Id,
                                TaskText = r.TaskText,
                                AgentId = r.AgentId,
                                AgentDisplayName = TeamCandidates().Single(c => c.AgentId == r.AgentId).DisplayName,
                                AgentState = "available",
                                AdditionalAgents = r.AdditionalAgentIds?.Select(id =>
                                    new DecisionRuleAgentView(id, TeamCandidates().Single(c => c.AgentId == id).DisplayName, "available")).ToArray()
                            };
                        }).ToArray(),
                        Candidates = TeamCandidates()
                    };
                    Presets.RemoveAll(p => p.PresetId == id);
                    Presets.Add(saved);
                    return Task.FromResult(CmdResult(saved));
                }

                if (method.Name == nameof(IAdminService.DeleteDecisionPresetAsync))
                {
                    var presetId = (Guid)args![1]!;
                    Presets.RemoveAll(p => p.PresetId == presetId);
                    PresetDeletes++;
                    return Task.FromResult(CmdResult(PresetCatalog()));
                }

                if (method.Name == nameof(IAdminService.GetDecisionServerProxyAsync))
                {
                    ProxyReads++;
                    return Task.FromResult(ServerProxy);
                }

                if (method.Name == nameof(IAdminService.SetDecisionServerProxyAsync))
                {
                    var cmd = (SetDecisionServerProxyCommand)args![0]!;
                    ServerProxy = new DecisionServerProxyView { Version = ServerProxy.Version + 1, Mode = cmd.Mode, Address = cmd.Address };
                    ProxyWrites++;
                    return Task.FromResult(CmdResult(ServerProxy));
                }

                if (method.Name == nameof(IAdminService.GetDecisionProjectRulesAsync))
                {
                    ProjectRulesReads++;
                    return Task.FromResult(ProjectRules);
                }

                if (method.Name == nameof(IAdminService.SaveDecisionProjectRulesAsync))
                {
                    var command = (SaveDecisionProjectRulesCommand)args![1]!;
                    ProjectRules = ProjectRules with
                    {
                        Version = ProjectRules.Version + 1,
                        Rules = command.Rules.Select(rule => new DecisionRuleView
                        {
                            Id = rule.Id, TaskText = rule.TaskText, AgentId = rule.AgentId,
                            AgentDisplayName = ProjectRules.Candidates.Single(c => c.AgentId == rule.AgentId).DisplayName, AgentState = "available",
                            AdditionalAgents = rule.AdditionalAgentIds?.Select(id =>
                                new DecisionRuleAgentView(id, ProjectRules.Candidates.Single(c => c.AgentId == id).DisplayName, "available")).ToArray()
                        }).ToArray()
                    };
                    return Task.FromResult(CmdResult(ProjectRules));
                }

                if (method.Name == nameof(IAdminService.ImportDecisionPresetAsync))
                {
                    var cmd = (ImportDecisionPresetCommand)args![1]!;
                    var preset = Presets.Single(p => p.PresetId == cmd.PresetId);
                    var existingKeys = ProjectRules.Rules.Select(r => r.TaskText.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var added = 0;
                    var skipped = 0;
                    var merged = ProjectRules.Rules.ToList();
                    foreach (var rule in preset.Rules)
                    {
                        if (cmd.Mode == "merge" && existingKeys.Contains(rule.TaskText.Trim()))
                        {
                            skipped++;
                            continue;
                        }

                        merged.Add(rule with { Id = Guid.NewGuid(), AgentState = rule.AgentId == AgentA ? "available" : "not_in_project" });
                        added++;
                    }

                    ProjectRules = ProjectRules with { Version = ProjectRules.Version + 1, Rules = merged };
                    return Task.FromResult(CmdResult(new DecisionPresetImportResult
                    {
                        Rules = ProjectRules,
                        ImportedCount = added,
                        SkippedCount = skipped
                    }));
                }

                if (method.Name == nameof(IAdminService.ListBrowserPreviewsAsync))
                {
                    return Task.FromResult<IReadOnlyList<BrowserPreviewView>>([]);
                }

                throw new NotSupportedException(method.Name);
            });

            var queries = SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException());
            var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
            var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());
            IReadOnlyList<string>? caps = supportsDecisionApi
                ? multi ? [DecisionContract.Capability, DecisionContract.RuleTargetsCapability, DecisionContract.RuleMultiTargetsCapability]
                    : supportsRuleTargets ? [DecisionContract.Capability, DecisionContract.RuleTargetsCapability] : [DecisionContract.Capability]
                : null;
            var entries = new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverBrowserPreviews = supportsBrowserPreviews, ReceiverWebDrafts = true };
            Main = new MainWindowViewModel(
                new Info(),
                queries,
                commands,
                admin,
                events,
                new AvatarStore(dataDirectory ?? Path.Combine(Path.GetTempPath(), "HarnessHub-decision-ui-" + Guid.NewGuid().ToString("N"))),
                uiCapabilities: caps,
                entries: entries);
        }

        public void SeedPresetForImport()
        {
            Presets.Add(new DecisionPresetView
            {
                TeamId = Team,
                PresetId = Guid.NewGuid(),
                Name = "默认开发分工",
                Version = 1,
                Rules =
                [
                    new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "前端页面与样式调整", AgentId = AgentA, AgentDisplayName = multi ? "小满" : "好友甲", AgentState = "available",
                        AdditionalAgents = multi ? [new(AgentB, "北辰", "available")] : null },
                    new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "服务端契约与存储", AgentId = AgentB, AgentDisplayName = multi ? "北辰" : "好友乙", AgentState = "available" }
                ],
                Candidates = TeamCandidates()
            });
        }

        private DecisionAgentOption[] TeamCandidates() => multi
            ? [new(AgentA, "小满"), new(AgentB, "北辰"), new(AgentC, "云杉"), new(AgentD, "青柠")]
            : [
            new DecisionAgentOption(AgentA, "好友甲"),
            new DecisionAgentOption(AgentB, "好友乙")
        ];

        private DecisionProviderCatalogView Catalog() => new()
        {
            Version = CatalogVersion,
            ActiveProviderId = ActiveProviderId,
            Types = alternateProvider
                ? [googleType, googleType with { TypeKey = "synthetic_alternate", DisplayName = "合成第二类型（测试）", Experimental = false }]
                : [googleType],
            Providers = Providers.Select(p => p with { Enabled = p.ProviderId == ActiveProviderId }).ToArray()
        };

        private DecisionPresetCatalogView PresetCatalog() => new()
        {
            TeamId = Team,
            Presets = Presets.Select(p => new DecisionPresetSummary
            {
                PresetId = p.PresetId,
                Name = p.Name,
                Version = p.Version,
                RuleCount = p.Rules.Count,
                InvalidRuleCount = p.Rules.Count(r => !DecisionText.IsAvailable(r.AgentState))
            }).ToArray(),
            Candidates = TeamCandidates()
        };

        private static CommandResult<T> CmdResult<T>(T data) => new()
        {
            RequestId = "synthetic",
            CommandId = Guid.NewGuid(),
            Data = data
        };

        public void Dispose()
        {
            Main.AllSettings.DecisionProviders?.Close();
            Main.AllSettings.DecisionPresets?.Close();
            Main.AllSettings.ServerProxy?.Close();
        }
    }
}
