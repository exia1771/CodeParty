using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Settings;

internal static class SettingsStabilityChecks
{
    public static void Run(MainWindow owner, MainWindowViewModel model, string? screenshots = null)
    {
        var originalTheme = model.Settings.Theme;
        var originalMotion = model.Settings.IsReducedMotion;
        var originalCloseToTray = model.Settings.CloseToTray;
        var originalShowFriendActivity = model.Settings.ShowFriendActivity;
        var timings = new List<double>();
        var resources = Application.Current.Resources.MergedDictionaries;
        var resourceCount = resources.Count;
        var cachedThemes = new Dictionary<ThemeChoice, ResourceDictionary>();
        var quickSettings = (FrameworkElement)owner.FindName("Settings");
        try
        {
            // Exercise ordinary motion too: the rest of the shell fixture uses reduced motion.
            model.Settings.IsReducedMotion = false;
            for (var cycle = 0; cycle < 6; cycle++)
            {
                // Both persisted values must survive construction of a new pair of radios.
                var expectedCloseToTray = cycle % 2 == 0;
                model.Settings.CloseToTray = expectedCloseToTray;
                model.IsSettingsOpen = true;
                Drain();
                Assert(model.Settings.CloseToTray == expectedCloseToTray,
                    "opening quick settings changed the saved close action");

                var closeRadios = Descendants<RadioButton>(quickSettings).Where(radio => radio.GroupName == "CloseAction").ToArray();
                Assert(closeRadios.Length == 2 && closeRadios.All(radio => radio.IsVisible),
                    "quick settings close-action choices are unavailable");
                foreach (var (caption, closeToTray) in new[] { ("直接退出", false), ("收进托盘", true) })
                {
                    var radio = closeRadios.Single(choice => Equals(choice.Content, caption));
                    ((ISelectionItemProvider)new RadioButtonAutomationPeer(radio)
                        .GetPattern(PatternInterface.SelectionItem)!).Select();
                    Drain();
                    Assert(model.Settings.CloseToTray == closeToTray && radio.IsChecked == true
                        && closeRadios.Count(choice => choice.IsChecked == true) == 1,
                        "close-action radios did not commit exactly the selected preference");
                    // A group-uncheck notification must not write the opposite persisted value.
                    model.Settings.IsTrayCloseSelected = false;
                    model.Settings.CloseExits = false;
                    Assert(model.Settings.CloseToTray == closeToTray,
                        "unchecked close-action radio changed the preference");
                }
                model.AllSettings.IsAppearance = true;
                model.OpenAllSettingsCommand.Execute(null);
                Drain();
                var settings = Current(owner);
                Assert(model.IsAllSettingsOpen && !model.IsSettingsOpen && settings.IsVisible,
                    "all settings did not open from the quick settings flyout");
                Assert(ReferenceEquals(settings.DataContext, model), "all settings lost the shared preferences");
                Assert(!Enum.GetNames<SettingsCategory>().Contains("Demo", StringComparer.Ordinal)
                    && typeof(SettingsViewModel).GetProperty("IsDemoMode") is null
                    && !Descendants<RadioButton>(settings).Any(radio => Equals(radio.Content, "演示"))
                    && !Descendants<CheckBox>(settings).Any(toggle => Equals(toggle.Content, "演示模式")),
                    "removed product demo mode returned to the settings surface");
                Assert(model.Settings.CloseToTray, "opening all settings changed the selected close action");
                Assert(!Descendants<RadioButton>(settings).Any(radio => radio.GroupName == "CloseAction")
                    && !Descendants<TextBlock>(settings).Any(text => text.Text == "窗口与后台" || text.Text == "点关闭按钮时"),
                    "all settings retained the moved close choices or an empty window category");

                if (cycle == 0)
                {
                    // 2026-11-24 Exia: quick settings replaces 透视玻璃 with 显示输入框上方的好友状态, synced with AllSettingsWindow; 透视玻璃 stays in AllSettingsWindow.
                    var quickChecks = Descendants<CheckBox>(quickSettings).ToArray();
                    var quickFriendActivity = quickChecks.SingleOrDefault(toggle => Equals(toggle.Content, "显示输入框上方的好友状态"));
                    Assert(quickFriendActivity is not null && !quickChecks.Any(toggle => Equals(toggle.Content, "透视玻璃")),
                        "quick settings did not replace 透视玻璃 with 显示输入框上方的好友状态");
                    var fullChecks = Descendants<CheckBox>(settings).ToArray();
                    var fullFriendActivity = fullChecks.SingleOrDefault(toggle => Equals(toggle.Content, "显示输入框上方的好友状态"));
                    var fullSeeThrough = fullChecks.SingleOrDefault(toggle => Equals(toggle.Content, "透视玻璃"));
                    Assert(fullFriendActivity is not null && fullSeeThrough is not null,
                        "all settings lost 显示输入框上方的好友状态 or 透视玻璃");
                    Assert(quickFriendActivity!.IsChecked == model.Settings.ShowFriendActivity
                        && fullFriendActivity!.IsChecked == model.Settings.ShowFriendActivity,
                        "quick and all settings ShowFriendActivity toggles started out of sync");

                    model.IsSettingsOpen = true;
                    Drain();
                    var beforeToggle = model.Settings.ShowFriendActivity;
                    ((IToggleProvider)new CheckBoxAutomationPeer(quickFriendActivity!)
                        .GetPattern(PatternInterface.Toggle)!).Toggle();
                    Drain();
                    Assert(model.Settings.ShowFriendActivity == !beforeToggle
                        && quickFriendActivity!.IsChecked == !beforeToggle
                        && fullFriendActivity!.IsChecked == !beforeToggle,
                        "toggling 显示输入框上方的好友状态 in quick settings did not sync with SettingsViewModel and all settings");
                    ((IToggleProvider)new CheckBoxAutomationPeer(fullFriendActivity!)
                        .GetPattern(PatternInterface.Toggle)!).Toggle();
                    Drain();
                    Assert(model.Settings.ShowFriendActivity == beforeToggle
                        && quickFriendActivity!.IsChecked == beforeToggle
                        && fullFriendActivity!.IsChecked == beforeToggle,
                        "toggling 显示输入框上方的好友状态 in all settings did not sync back to quick settings");
                    model.IsSettingsOpen = false;
                    Drain();
                }

                // Repeated requests before a dispatcher idle must activate the same instance.
                for (var click = 0; click < 20; click++) model.OpenAllSettingsCommand.Execute(null);
                Drain();
                Assert(ReferenceEquals(settings, Current(owner)), "rapid settings requests created another window");

                settings.WindowState = WindowState.Minimized;
                model.OpenAllSettingsCommand.Execute(null);
                Drain();
                Assert(settings.WindowState == WindowState.Normal, "repeated settings request did not restore a minimized window");

                var fullTheme = Descendants<ThemeSelector>(settings).Single();
                var quickTheme = Descendants<ThemeSelector>(quickSettings).Single();
                var radios = Descendants<RadioButton>(fullTheme).ToArray();
                var quickRadios = Descendants<RadioButton>(quickTheme).ToArray();
                Assert(radios.Length == 3, "settings theme choices are unavailable");
                Assert(quickRadios.Length == 3 && ReferenceEquals(fullTheme.DataContext, quickTheme.DataContext),
                    "quick and all settings do not share the same theme preferences");
                foreach (var (caption, expected) in new[]
                {
                    ("深色", ThemeChoice.Dark), ("浅色", ThemeChoice.Light), ("跟随系统", ThemeChoice.System)
                })
                {
                    // Change from the quick selector first, then the full selector: both remain checked independently.
                    model.IsSettingsOpen = true;
                    Drain();
                    var otherCaption = expected == ThemeChoice.Dark ? "浅色" : "深色";
                    var otherTheme = expected == ThemeChoice.Dark ? ThemeChoice.Light : ThemeChoice.Dark;
                    Select(quickRadios.Single(choice => Equals(choice.Content, otherCaption)));
                    Drain();
                    Assert(model.Settings.Theme == otherTheme, "quick theme choice did not update the preference");
                    AssertThemeChoices(radios, quickRadios, otherCaption);
                    Assert(Math.Abs(fullTheme.ActualWidth - quickTheme.ActualWidth) < 1
                        && Math.Abs(fullTheme.ActualHeight - quickTheme.ActualHeight) < 1,
                        "quick and all settings theme selectors use different dimensions");
                    model.IsSettingsOpen = false;
                    Drain();
                    var timer = Stopwatch.StartNew();
                    var radio = radios.Single(choice => Equals(choice.Content, caption));
                    Select(radio);
                    Drain();
                    timings.Add(timer.Elapsed.TotalMilliseconds);
                    Assert(resources.Count == resourceCount, "theme changes accumulated application resource dictionaries");
                    if (cachedThemes.TryGetValue(expected, out var cached))
                        Assert(ReferenceEquals(cached, resources.Last()), "repeated theme selection reloaded its dictionaries");
                    cachedThemes[expected] = resources.Last();
                    Assert(model.Settings.Theme == expected && radio.IsChecked == true,
                        "settings theme selection did not update its shared preference");
                    AssertThemeChoices(radios, quickRadios, caption);
                    var selectedFill = (Border)radio.Template.FindName("Selected", radio);
                    Assert(selectedFill.Opacity == 1, "selected theme has no visible background");
                    Assert(Contrast(((SolidColorBrush)selectedFill.Background).Color, ((SolidColorBrush)radio.Foreground).Color) >= 4.5,
                        "selected theme text does not contrast with its highlight");
                    if (cycle == 0 && expected is ThemeChoice.Dark or ThemeChoice.Light)
                    {
                        Save(fullTheme, screenshots, $"theme-selector-{expected}.png");
                        model.IsSettingsOpen = true; Drain();
                        Save((FrameworkElement)((ContentControl)quickSettings).Content, screenshots, $"quick-settings-{expected}.png");
                        Save((FrameworkElement)settings.Content, screenshots, $"all-settings-{expected}.png");
                        // 2026-11-07 user: “给设置加个新东西，怎么让好友称呼我”: the “我” page with its call-name box.
                        model.AllSettings.IsProfileCategory = true;
                        for (var settle = 0; settle < 10; settle++) { System.Threading.Thread.Sleep(50); Drain(); } // page reveal animation
                        Assert(((FrameworkElement)settings.FindName("CallNameBox")).IsVisible || !model.AllSettings.Profile.HasTeam,
                            "the 我 page does not show the call-name box");
                        Save((FrameworkElement)settings.Content, screenshots, $"all-settings-profile-{expected}.png");
                        model.AllSettings.IsAppearance = true; Drain();
                        model.IsSettingsOpen = false; Drain();
                    }
                    Assert(ReferenceEquals(settings, Current(owner)) && settings.IsVisible,
                        "theme change replaced or closed the settings window");
                    Assert(Equals(settings.FindResource("Brush.Text"), owner.FindResource("Brush.Text")),
                        "main and settings windows disagree on their active palette");
                }

                settings.Close();
                Drain();
                Assert(!model.IsAllSettingsOpen && !owner.OwnedWindows.OfType<AllSettingsWindow>().Any(),
                    "closing settings left a stale window or open flag");
            }
        }
        finally
        {
            foreach (var window in owner.OwnedWindows.OfType<AllSettingsWindow>().ToArray()) window.Close();
            model.Settings.Theme = originalTheme;
            model.Settings.IsReducedMotion = originalMotion;
            model.Settings.CloseToTray = originalCloseToTray;
            model.Settings.ShowFriendActivity = originalShowFriendActivity;
            model.IsSettingsOpen = false;
            Drain();
        }
        Console.WriteLine($"PASS: settings reopened 6 times with both saved close actions, 12 quick-setting close-action choices, no duplicate close settings, 120 rapid requests, minimize/restore and 36 synchronized UIA theme choices; theme dispatch ms median={timings.Order().ElementAt(timings.Count / 2):F1}, max={timings.Max():F1} (synthetic data, no frame-rate claim)");
    }

    private static void Select(RadioButton radio) =>
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(radio).GetPattern(PatternInterface.SelectionItem)!).Select();

    private static double Contrast(Color first, Color second)
    {
        static double Linear(byte value) { var channel = value / 255d; return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4); }
        static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        var a = Luminance(first); var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static void Save(FrameworkElement element, string? folder, string name)
    {
        if (folder is null) return;
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name)); encoder.Save(file);
    }

    private static void AssertThemeChoices(RadioButton[] full, RadioButton[] quick, string selected)
    {
        foreach (var group in new[] { full, quick })
            Assert(group.Count(radio => radio.IsChecked == true) == 1
                && Equals(group.Single(radio => radio.IsChecked == true).Content, selected),
                "theme selectors lost independent, synchronized single selection");
    }

    private static AllSettingsWindow Current(MainWindow owner)
    {
        var windows = owner.OwnedWindows.OfType<AllSettingsWindow>().ToArray();
        Assert(windows.Length == 1, "all settings must have exactly one owned instance");
        return windows[0];
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T item) yield return item;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
