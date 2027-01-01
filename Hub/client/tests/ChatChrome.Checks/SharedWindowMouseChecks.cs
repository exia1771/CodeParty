using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;

internal static partial class ChatWindowEditChecks
{
    public static void RunQuickSettings(string? output, bool realMouse)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var data = TempDir();
        var (main, vm, _, _) = CreateMainWithTwoGroups(data, activate: true);
        try
        {
            main.WindowState = WindowState.Normal;
            main.Topmost = realMouse;
            main.Left = SystemParameters.WorkArea.Left + 12;
            main.Top = SystemParameters.WorkArea.Top + 12;
            // Use a local synthetic conversation so this layout check needs no project connection.
            var group = CreateGroup(Guid.NewGuid(), null, "合成会话");
            vm.Groups.Insert(0, group);
            vm.SelectedGroup = group;
            vm.Settings.IsReducedMotion = true;
            var settings = (SettingsView)main.FindName("Settings");
            var gear = (ToggleButton)((GroupRail)main.FindName("Rail")).FindName("SettingsAction");
            var scrim = (Border)main.FindName("SettingsScrim");
            using var mouse = realMouse ? new CheckMouse() : null;
            void Open()
            {
                if (mouse is not null) mouse.Click(gear);
                else ((IToggleProvider)new ToggleButtonAutomationPeer(gear).GetPattern(PatternInterface.Toggle)!).Toggle();
                WaitUntil(() => settings.IsVisible && vm.IsSettingsOpen);
                Drain();
            }

            foreach (var width in new[] { 960, 560 })
            {
                main.Width = width;
                main.Height = width == 560 ? 560 : 690;
                Drain();
                foreach (var dark in new[] { false, true })
                {
                    Open();
                    var theme = Child<ThemeSelector>(settings);
                    var option = (RadioButton)theme.FindName(dark ? "DarkOption" : "LightOption");
                    if (mouse is not null) mouse.Click(option);
                    else ((ISelectionItemProvider)new RadioButtonAutomationPeer(option).GetPattern(PatternInterface.SelectionItem)!).Select();
                    WaitUntil(() => dark ? vm.Settings.IsDarkTheme : vm.Settings.IsLightTheme);
                    CheckMouse.Pump(150);
                    var card = (GlassCard)settings.FindName("QuickSettingsCard");
                    var fill = (Border)card.Template.FindName("Fill", card);
                    var shadow = (Border)card.Template.FindName("Shadow", card);
                    var origin = card.TranslatePoint(default, main);
                    var gearOrigin = gear.TranslatePoint(default, main);
                    var offset = card.TranslatePoint(new Point(0, card.ActualHeight), main)
                        - new Point(gearOrigin.X + gear.ActualWidth / 2, gearOrigin.Y + gear.BorderThickness.Top - 4);
                    var bottom = main.ActualHeight - origin.Y - card.ActualHeight;
                    Assert(Math.Abs(offset.X) <= 0.5 && Math.Abs(offset.Y) <= 0.5
                        && settings.RenderTransformOrigin == new Point(0, 1),
                        $"quick settings lower left must align above the gear centre at {width}, offset={offset}");
                    Assert(fill.CornerRadius.TopLeft >= 10 && fill.BorderThickness == new Thickness(1) && fill.BorderBrush != null,
                        $"quick settings frame missing at {width}");
                    Assert(shadow.IsVisible && shadow.Effect is DropShadowEffect effect && effect.Opacity > 0
                        && origin.X >= effect.BlurRadius - 1 && origin.Y >= effect.BlurRadius - 1 && bottom >= effect.BlurRadius + effect.ShadowDepth - 1
                        && origin.X + card.ActualWidth + effect.BlurRadius <= main.ActualWidth + 1,
                        $"missing or clipped shadow at {width}, bottom={bottom}");
                    var all = (Button)settings.FindName("AllSettingsAction");
                    var point = all.TranslatePoint(new Point(all.ActualWidth / 2, all.ActualHeight / 2), main);
                    Assert(main.InputHitTest(point) is DependencyObject hit && (hit == all || all.IsAncestorOf(hit)),
                        "all settings is not reachable");
                    var palette = dark ? "dark" : "light";
                    Console.WriteLine($"quick settings {palette} {width}: offset={offset.X:F1},{offset.Y:F1}, left={origin.X:F1}, bottom={bottom:F1}");
                    FlatShellChecks.Save(main, output, $"quick-settings-{palette}-{width}.png");
                    if (dark)
                        PressEscape(option);
                    else if (mouse is not null)
                        mouse.Click(scrim, main.PointToScreen(new Point(width - 55, main.ActualHeight / 2)));
                    else
                        scrim.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                    WaitUntil(() => !vm.IsSettingsOpen && !settings.IsVisible && gear.IsChecked == false);
                }
            }
            Open();
            var close = (Button)settings.FindName("CloseButton");
            if (mouse is not null) mouse.Click(close);
            else InvokeButton(close);
            WaitUntil(() => !vm.IsSettingsOpen && !settings.IsVisible);
            Open();
            var quickRestore = (CheckBox)settings.FindName("RestorePopOutsToggle");
            Assert(quickRestore.IsVisible && quickRestore.IsChecked == true, "restore pop-outs must default to on");
            var trayAction = Descendants<RadioButton>(settings).First(item => item.GroupName == "CloseAction");
            Assert(quickRestore.TranslatePoint(default, settings).Y < trayAction.TranslatePoint(default, settings).Y,
                "restore switch must precede the tray options");
            ((IToggleProvider)new CheckBoxAutomationPeer(quickRestore).GetPattern(PatternInterface.Toggle)!).Toggle();
            WaitUntil(() => !vm.Settings.RestorePopOuts);
            vm.AllSettings.IsAppearance = true;
            InvokeButton((Button)settings.FindName("AllSettingsAction"));
            var full = CurrentSettings();
            vm.AllSettings.SearchText = "恢复独立会话窗口";
            Drain();
            var fullRestore = (CheckBox)full.FindName("RestorePopOutsToggle");
            Assert(vm.AllSettings.Nav["Appearance"] && fullRestore.IsVisible && fullRestore.IsChecked == false,
                "the appearance search or the shared restore switch lost the quick setting");
            var restoreRow = (Border)((FrameworkElement)fullRestore.Parent).Parent;
            var switches = (StackPanel)restoreRow.Parent;
            Assert(switches.IsAncestorOf((CheckBox)full.FindName("AmbientMotionToggle")),
                "restore switch must be grouped with the appearance switches");
            restoreRow.BringIntoView();
            Drain();
            FlatShellChecks.Save(full, output, "restore-pop-outs.png");
            ((IToggleProvider)new CheckBoxAutomationPeer(fullRestore).GetPattern(PatternInterface.Toggle)!).Toggle();
            WaitUntil(() => vm.Settings.RestorePopOuts && quickRestore.IsChecked == true);
            full.Close();
            Console.WriteLine("PASS: quick settings gear, frame, theme controls, outside click, Escape, close and shared restore switch");
        }
        finally { main.Close(); Drain(); CleanupDir(data); }
    }

    public static void RunSharedMouse(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var data = TempDir();
        using var mouse = new CheckMouse();
        var (main, vm, group, _) = CreateMainWithTwoGroups(data, activate: true, browser: true);
        var failures = new List<string>();
        var stage = "setup";
        var activations = new List<string>();
        string Active() => Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)?.GetType().Name ?? "none";
        void Check(bool ok, string condition)
        {
            if (!ok) failures.Add($"{stage}: {condition}");
        }
        void Click(FrameworkElement target, string action)
        {
            stage = action;
            var clicks = 0;
            void Count(object sender, RoutedEventArgs args) => clicks++;
            target.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(Count), true);
            try { mouse.Click(target); }
            finally { target.RemoveHandler(ButtonBase.ClickEvent, new RoutedEventHandler(Count)); }
            Console.WriteLine($"{stage}: active={Active()} clicks={clicks}");
            Assert(clicks == 1, $"{stage}: expected one click, got {clicks}");
        }
        void Position(Window w, double left, double top, double width, double height)
        {
            w.WindowState = WindowState.Normal;
            w.Left = SystemParameters.WorkArea.Left + left;
            w.Top = SystemParameters.WorkArea.Top + top;
            w.Width = width;
            w.Height = height;
            CheckMouse.Pump(100);
        }
        void Start(ChatWindow chat)
        {
            stage = "focus chat composer";
            mouse.Click((TextBox)chat.Chat.FindName("Composer"));
            WaitUntilActive(chat, stage);
        }
        void Inspect(Window child, Window caller)
        {
            Console.WriteLine($"caller={OwnedWindowFocus.GetReturnTarget(child)?.GetType().Name} expected={caller.GetType().Name}");
            Check(IsIndependent(child, caller), "unexpected owner or wrong return target");
            Check(child.IsActive, "child inactive");
        }
        void Close(Window child, Window caller)
        {
            var button = child.FindName("CloseButton") as Button ?? (Button)child.Template.FindName("CloseButton", child);
            Click(button, "close " + child.GetType().Name);
            Check(!child.IsVisible, "still visible");
            Check(caller.IsActive, "did not return to caller");
        }
        try
        {
            var work = SystemParameters.WorkArea;
            Console.WriteLine($"client={typeof(MainWindow).Assembly.GetName().Version}, desktop={work.Width}x{work.Height}");
            main.Activate();
            WaitUntilActive(main, "position main");
            Position(main, 8, 10, 1050, 820);
            vm.Settings.IsReducedMotion = true;
            vm.AllSettings.IsBrowserUseEnabled = true;
            vm.SelectedGroup = group;
            group.Branches!.ApplyProject(Guid.NewGuid(), 1);
            vm.PopOutCommand.Execute(group);
            WaitUntil(() => main.FindOpenChatWindow(group) is { IsLoaded: true });
            var chat = main.FindOpenChatWindow(group)!;
            Position(chat, work.Width - 920, 12, 900, 780);
            var rail = (GroupRail)main.FindName("Rail");
            var gear = (ToggleButton)rail.FindName("SettingsAction");
            var usageButton = (Button)rail.FindName("UsageDashboardAction");
            var quick = (SettingsView)main.FindName("Settings");
            var allButton = (Button)quick.FindName("AllSettingsAction");
            var closeQuick = (Button)quick.FindName("CloseButton");
            var browser = (Button)chat.Chat.FindName("BrowserPreviewButton");
            main.Activated += (_, _) =>
            {
                Console.WriteLine($"MAIN activated: {stage}");
                activations.Add(stage);
            };
            void OpenSettings()
            {
                Click(gear, "gear");
                Click(allButton, "all settings");
            }
            Start(chat);
            Click(gear, "gear before Escape");
            PressEscape(chat.Chat);
            WaitUntil(() => !vm.IsSettingsOpen);
            Check(chat.IsActive, "Escape dismissed the chat instead of the flyout");
            Click(gear, "gear before close button");
            Assert(quick.IsVisible && chat.IsActive, "the gear took focus before the close button check");
            Click(closeQuick, "close quick settings");
            WaitUntil(() => !vm.IsSettingsOpen && !quick.IsVisible && gear.IsChecked == false);
            Assert(chat.IsActive && chat.IsKeyboardFocusWithin && activations.Count == 0,
                $"closing quick settings must keep focus in the chat, main activated at {string.Join(", ", activations)}");
            OpenSettings();
            var settings = CurrentSettings();
            Inspect(settings, chat);
            Position(settings, 540, 250, 810, 600);
            Start(chat);
            Check(settings.IsVisible && !settings.IsActive, "settings focus away");
            OpenSettings();
            Check(CurrentSettings() == settings, "settings was not reused");
            Inspect(settings, chat);
            Close(settings, chat);

            Start(chat);
            Click(usageButton, "usage");
            var usage = CurrentUsage();
            Inspect(usage, chat);
            Position(usage, 540, 230, 960, 640);
            Start(chat);
            Check(usage.IsVisible && !usage.IsActive, "usage focus away");
            Click(usageButton, "usage again");
            Check(CurrentUsage() == usage, "usage was not reused");
            Inspect(usage, chat);
            Close(usage, chat);

            Start(chat);
            Assert(browser.IsEnabled && group.Branches.ViewedBranchId is not null, "preview unavailable");
            Click(browser, "preview");
            var preview = Application.Current.Windows.OfType<BrowserPreviewWindow>().Single();
            Inspect(preview, chat);
            Position(preview, 470, 125, 1020, 720);
            Start(chat);
            Check(preview.IsVisible && !preview.IsActive, "preview focus away");
            Click(browser, "close preview");
            Check(!preview.IsVisible && chat.IsActive, "preview toggle did not close");
            Click(browser, "reopen preview");
            preview = Application.Current.Windows.OfType<BrowserPreviewWindow>().Single();
            Inspect(preview, chat);
            FlatShellChecks.Save(preview, output, "shared-mouse-preview.png");
            var accounts = (Button)preview.FindName("WebsiteAccountsButton");
            Click(accounts, "website accounts");
            settings = CurrentSettings();
            Inspect(settings, preview);
            FlatShellChecks.Save(settings, output, "shared-mouse-website-accounts.png");
            Position(settings, 20, 350, 860, 550);
            mouse.Click((FrameworkElement)preview.FindName("EmptyState"));
            WaitUntilActive(preview, "before website accounts again");
            Check(settings.IsVisible && !settings.IsActive, "website accounts focus away");
            Click(accounts, "website accounts again");
            Inspect(settings, preview);
            Close(settings, preview);
            Close(preview, chat);
            Check(activations.Count == 0, $"main activated at {string.Join(", ", activations)}");

            stage = "main preview setup";
            // The chat overlaps the main window on the right. Clicking the tool on the left
            // must keep that overlap visible, even if the main window never receives Activated.
            Position(chat, 740, 12, 560, 620);
            void Reactivate(Window tool, string element)
            {
                Position(tool, 20, 36, 680, 600);
                chat.Activate();
                Start(chat);
                activations.Clear();
                stage = "reactivate " + tool.GetType().Name;
                mouse.Click((FrameworkElement)tool.FindName(element));
                WaitUntilActive(tool, stage);
                Inspect(tool, main);
                Check(activations.Count == 0, "main activated on a direct click");
                mouse.Move(chat.PointToScreen(new Point(40, 180)), chat);
            }

            main.Activate();
            WaitUntilActive(main, stage);
            Click((Button)main.ChatView.FindName("BrowserPreviewButton"), "main preview");
            preview = Application.Current.Windows.OfType<BrowserPreviewWindow>().Single();
            Inspect(preview, main);
            Reactivate(preview, "EmptyState");
            Start(chat);
            activations.Clear();
            Click(browser, "close main preview from pop-out");
            Check(!preview.IsVisible && chat.IsActive, "cross-window preview toggle did not close");
            Click(browser, "reopen preview from pop-out");
            preview = Application.Current.Windows.OfType<BrowserPreviewWindow>().Single();
            Inspect(preview, chat);
            Click((Button)preview.FindName("WebsiteAccountsButton"), "accounts from reopened preview");
            settings = CurrentSettings();
            Inspect(settings, preview);
            Close(settings, preview);
            Close(preview, chat);
            Check(activations.Count == 0, $"main activated during toggle: {string.Join(", ", activations)}");
            stage = "return to existing settings from main";
            OpenSettings();
            settings = CurrentSettings();
            Inspect(settings, chat);
            Position(settings, 1080, 75, 650, 600);
            mouse.Click((TextBox)main.ChatView.FindName("Composer"));
            WaitUntilActive(main, stage);
            mouse.Click((FrameworkElement)settings.FindName("LabCategory"));
            WaitUntilActive(settings, stage);
            Close(settings, main);
            mouse.Move(main.PointToScreen(new Point(810, 180)), main);
            stage = "main settings setup";
            mouse.Click((TextBox)main.ChatView.FindName("Composer"));
            WaitUntilActive(main, stage);
            OpenSettings();
            settings = CurrentSettings();
            Inspect(settings, main);
            Reactivate(settings, "SettingsSearchBox");
            Close(settings, chat);
            main.Activate();
            WaitUntilActive(main, "main usage setup");
            Click(usageButton, "main usage");
            usage = CurrentUsage();
            Inspect(usage, main);
            Reactivate(usage, "LedgerRangeText");
            Close(usage, chat);
            Assert(failures.Count == 0, string.Join(" | ", failures));
            Console.WriteLine("PASS: shared window real mouse paths");
        }
        finally
        {
            stage = "cleanup";
            BrowserPreviewWindow.CloseAll();
            foreach (var child in main.OpenChatWindows.ToArray()) child.Close();
            main.Close();
            Drain();
            CleanupDir(data);
        }
    }
}
