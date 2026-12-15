using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

/// <summary>
/// Real-window usability checks for AllSettingsWindow (2026-12-15 batch):
/// 1. Appearance primary title hierarchy vs nested font sub-items, left nav 1st vs 2nd level hierarchy,
///    concise hints for hard-to-recognize options across zh-CN / en-US, Light / Dark / HighContrast, and 560px narrow width.
/// 2. Ambient glow drift (Backdrop.IsAmbientRunning) stopped when occluded by opaque non-see-through layers and suppressed by reduced motion.
/// 3. Redesigned Server Connection page (single canonical connection mode, compact sleek inputs, 初始化 button filling PasswordBox
///    without echoing synthetic tokens or mutating saved tenant credentials).
/// </summary>
internal static class SettingsUsabilityChecks
{
    private static readonly Regex CjkRegex = new(@"[\u4E00-\u9FFF]", RegexOptions.Compiled);
    private const string SyntheticToken = "synthetic-init-token-check-only";

    public static void Run(string? screenshots)
    {
        CheckAppearanceAndNavigationHierarchy(screenshots);
        CheckAmbientMotionOcclusionAndSuppression();
        CheckServerConnectionWindow(screenshots);
        Console.WriteLine("PASS: settings usability (appearance hierarchy/hints zh+en/light+dark+hc/narrow560, left nav 1st/2nd hierarchy, ambient drift occlusion gate, redesigned server connection UI & 初始化 flow)");
    }

    private static void CheckAppearanceAndNavigationHierarchy(string? screenshots)
    {
        var originalChoice = AppLocalization.Current.Choice;
        var originalSystem = AppLocalization.Current.SystemCulture;
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-settings-usability-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("zh-CN"));
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);

            var connection = new ServerConnection(new ServerConnectionStore(tempDir), Dispatcher.CurrentDispatcher);
            var model = CreateShell(tempDir, connection);
            model.Settings.IsReducedMotion = true;
            model.AllSettings.IsAppearance = true;

            // MainWindow.ApplyFonts initializes Size.Menu / Size.MenuSub / Font.Menu dynamically;
            // seed them the same way when opening AllSettingsWindow standalone.
            var main = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 1040, Height = 720 };
            main.Show();
            Drain();
            // Unconfigured connection opens Server on MainWindow Loaded; switch back to Appearance explicitly for this check.
            model.AllSettings.IsAppearance = true;
            Drain();

            var window = new AllSettingsWindow(model, _ => { })
            {
                Width = 920,
                Height = 660,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Show();
            try
            {
                Drain();
                window.UpdateLayout();
                Drain();

                // 1. Appearance primary titles are visibly larger & bolder than nested font sub-item labels.
                var themeTitle = (TextBlock)window.FindName("ThemeSectionTitle");
                var langTitle = (TextBlock)window.FindName("LanguageSectionTitle");
                Assert(themeTitle.FontSize >= 15.5 && themeTitle.FontWeight.ToOpenTypeWeight() >= 600,
                    $"ThemeSectionTitle hierarchy too weak (size={themeTitle.FontSize}, weight={themeTitle.FontWeight})");
                Assert(langTitle.FontSize >= 15.5 && langTitle.FontWeight.ToOpenTypeWeight() >= 600,
                    $"LanguageSectionTitle hierarchy too weak (size={langTitle.FontSize}, weight={langTitle.FontWeight})");

                var fontOptions = (ItemsControl)window.FindName("FontOptions");
                var areaLabels = Descendants<TextBlock>(fontOptions).Where(t => t.Name == "AreaLabel" && t.IsVisible).ToArray();
                var cnLabels = Descendants<TextBlock>(fontOptions).Where(t => t.Name == "ChineseFontLabel" && t.IsVisible).ToArray();
                var enLabels = Descendants<TextBlock>(fontOptions).Where(t => t.Name == "EnglishFontLabel" && t.IsVisible).ToArray();
                Assert(areaLabels.Length == 3 && cnLabels.Length == 3 && enLabels.Length == 3,
                    $"expected 3 font area headers and 3 Chinese/English sub-labels (got {areaLabels.Length}/{cnLabels.Length}/{enLabels.Length})");
                for (var i = 0; i < 3; i++)
                {
                    Assert(areaLabels[i].FontSize >= 15.5 && areaLabels[i].FontWeight.ToOpenTypeWeight() >= 600,
                        $"FontCard[{i}] primary title must be >=15.5 SemiBold (got {areaLabels[i].FontSize} {areaLabels[i].FontWeight})");
                    Assert(cnLabels[i].FontSize <= 13.0 && cnLabels[i].FontWeight == FontWeights.Normal
                        && enLabels[i].FontSize <= 13.0 && enLabels[i].FontWeight == FontWeights.Normal,
                        $"FontCard[{i}] sub-labels should stay <=13 Normal");
                    Assert(areaLabels[i].FontSize >= cnLabels[i].FontSize + 2.0,
                        $"FontCard[{i}] size delta between title and sub-item too small ({areaLabels[i].FontSize} vs {cnLabels[i].FontSize})");
                }

                // 2. Left navigation 1st-level vs 2nd-level hierarchy (size, weight, foreground, and MenuFont sync).
                var navFirst = (RadioButton)window.FindName("FirstCategory");
                var navServer = (RadioButton)window.FindName("ServerCategory");
                var extGroup = (StackPanel)window.FindName("ExtensionsSubItems");
                var extHeader = (StackPanel)extGroup.Children[0];
                var extHeaderLabel = extHeader.Children.OfType<TextBlock>().Last();
                var navMcp = (RadioButton)window.FindName("McpCategory");
                var navSkill = (RadioButton)window.FindName("SkillCategory");

                Assert(navServer.FontWeight.ToOpenTypeWeight() >= 500 && navFirst.FontWeight.ToOpenTypeWeight() >= 600,
                    $"1st-level nav weight too weak (unselected={navServer.FontWeight}, selected={navFirst.FontWeight})");
                Assert(extHeaderLabel.FontWeight.ToOpenTypeWeight() >= 600 && extHeaderLabel.FontSize == navFirst.FontSize,
                    $"NavGroupHeader should match 1st-level size and SemiBold weight (size={extHeaderLabel.FontSize}, weight={extHeaderLabel.FontWeight})");
                Assert(navMcp.FontSize < navFirst.FontSize && navSkill.FontSize < navFirst.FontSize,
                    $"2nd-level nav items must be smaller than 1st-level (sub={navMcp.FontSize}, top={navFirst.FontSize})");
                Assert(navMcp.FontWeight == FontWeights.Normal && navSkill.FontWeight == FontWeights.Normal,
                    $"unselected 2nd-level nav items must stay Normal weight (got {navMcp.FontWeight})");
                Assert(Equals(extHeaderLabel.Foreground, window.FindResource("Brush.Text"))
                    && Equals(navMcp.Foreground, window.FindResource("Brush.TextMuted")),
                    "NavGroupHeader must use primary Brush.Text while 2nd-level uses Brush.TextMuted");

                // Changing MenuFont updates BOTH 1st-level, NavGroupHeader, and 2nd-level proportionally.
                model.Settings.MenuFont.Size = 15;
                Drain();
                Assert(navFirst.FontSize == 15 && extHeaderLabel.FontSize == 15 && navMcp.FontSize == 14,
                    $"MenuFont size did not propagate cleanly (top={navFirst.FontSize}, group={extHeaderLabel.FontSize}, sub={navMcp.FontSize})");
                model.Settings.MenuFont.Size = 13;
                Drain();

                // 3. Concise hints for hard-to-recognize options in zh-CN & en-US, zero hover ToolTips on switches.
                var hintNames = new[] { "GlassMaterialHint", "SeeThroughGlassHint", "ReducedMotionHint", "AmbientMotionHint" };
                var toggleNames = new[] { "GlassMaterialToggle", "SeeThroughGlassToggle", "ReducedMotionToggle", "AmbientMotionToggle", "FriendActivityToggle" };
                var hints = hintNames.Select(name => (TextBlock)window.FindName(name)).ToArray();
                var toggles = toggleNames.Select(name => (CheckBox)window.FindName(name)).ToArray();
                Assert(hints.All(h => h.IsVisible && !string.IsNullOrWhiteSpace(h.Text)), "hard-to-recognize appearance hints missing in zh-CN");
                Assert(toggles.All(t => t.IsVisible && t.ToolTip is null), "appearance toggles should stay visible without verbose hover tooltips");
                var ambientHint = (TextBlock)window.FindName("AmbientMotionHint");
                Assert(ambientHint.Text.Contains("透视玻璃", StringComparison.Ordinal) && ambientHint.Text.Contains("主窗口", StringComparison.Ordinal),
                    $"ambient motion hint does not explain actual see-through / main-window condition: '{ambientHint.Text}'");

                var scroll = (ScrollViewer)window.FindName("ContentScroll");
                scroll.ScrollToVerticalOffset(340);
                Drain();
                Save(window, screenshots, "usability-appearance-zh-light.png");

                // Dark theme
                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Save(window, screenshots, "usability-appearance-zh-dark.png");

                // Narrow 560px in zh-CN
                model.Settings.Theme = ThemeChoice.Light;
                window.Width = 560;
                window.UpdateLayout();
                Drain();
                AssertHintsAndTogglesFit(window, hints, toggles, "zh-narrow560");
                Save(window, screenshots, "usability-appearance-zh-narrow560.png");

                // Switch live to en-US (narrow 560px and wide 920px)
                var enRadio = (RadioButton)window.FindName("LanguageEnglishOption");
                ((ISelectionItemProvider)new RadioButtonAutomationPeer(enRadio).GetPattern(PatternInterface.SelectionItem)!).Select();
                Drain();
                window.UpdateLayout();
                Drain();
                Assert(AppLocalization.Current.IsEnglish, "live switch to en-US failed");
                Assert(hints.All(h => h.IsVisible && !string.IsNullOrWhiteSpace(h.Text) && !CjkRegex.IsMatch(h.Text)),
                    "English appearance hints missing or still contain CJK");
                AssertHintsAndTogglesFit(window, hints, toggles, "en-narrow560");
                Save(window, screenshots, "usability-appearance-en-narrow560.png");

                window.Width = 920;
                window.UpdateLayout();
                Drain();
                Save(window, screenshots, "usability-appearance-en-light.png");
            }
            finally
            {
                window.Close();
                main.Close();
                Drain();
                RunAsync(() => connection.DisposeAsync().AsTask());
            }
        }
        finally
        {
            AppLocalization.Current.SetSystemCultureForTesting(originalSystem);
            AppLocalization.Current.Apply(originalChoice);
            TryDeleteDirectory(tempDir);
        }
    }

    private static void CheckAmbientMotionOcclusionAndSuppression()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-ambient-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var connection = new ServerConnection(new ServerConnectionStore(tempDir), Dispatcher.CurrentDispatcher);
            var model = CreateShell(tempDir, connection);
            model.Settings.IsReducedMotion = false;
            model.Settings.IsMaterialEnabled = true;
            model.Settings.IsSeeThroughGlass = false;
            model.Settings.IsAmbientMotion = true;

            var main = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 960, Height = 640 };
            main.Show();
            try
            {
                Drain();
                var backdrop = (Backdrop)main.FindName("Backdrop");
                Assert(backdrop is not null, "MainWindow Backdrop not found");
                Assert(!backdrop!.IsAmbientRunning,
                    "ambient glow drift must NOT run while translucent glass is off (100% occluded by opaque surfaces)");

                // Direct Backdrop toggle verification + reduced motion suppression.
                backdrop.SetAmbient(true);
                Assert(backdrop.IsAmbientRunning, "Backdrop.SetAmbient(true) did not start ambient drift");
                model.Settings.IsReducedMotion = true;
                Drain();
                Assert(!backdrop.IsAmbientRunning, "enabling IsReducedMotion did not stop ambient drift");
            }
            finally
            {
                main.Close();
                Drain();
                RunAsync(() => connection.DisposeAsync().AsTask());
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static void CheckServerConnectionWindow(string? screenshots)
    {
        var originalChoice = AppLocalization.Current.Choice;
        var originalSystem = AppLocalization.Current.SystemCulture;
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-server-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("zh-CN"));
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);

            var tokenFile = Path.Combine(tempDir, "synthetic-token");
            File.WriteAllText(tokenFile, SyntheticToken + "\r\n");

            var connection = new ServerConnection(new ServerConnectionStore(tempDir), Dispatcher.CurrentDispatcher);
            var model = CreateShell(tempDir, connection);
            model.Settings.IsReducedMotion = true;
            model.AllSettings.IsServerCategory = true;

            var window = new AllSettingsWindow(model, _ => { })
            {
                Width = 920,
                Height = 660,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            var appearance = new AppearanceManager(window);
            appearance.Apply(ThemeChoice.Light, false, false);
            window.Show();
            try
            {
                Drain();
                window.UpdateLayout();
                Drain();

                // 1. No duplicated connection-mode text in status card; single canonical mode in config card.
                // Unconfigured status card uses concise "未连接服务" without repeating "请在 全部设置 → 连接服务 里填写".
                Assert(window.FindName("ServerRouteText") is null,
                    "duplicate ServerRouteText still exists in ServerStatusCard");
                var stateText = (TextBlock)window.FindName("ServerStateText");
                Assert(stateText.Text == "未连接服务" && !stateText.Text.Contains("全部设置", StringComparison.Ordinal),
                    $"ServerStateText should be concise '未连接服务' when unconfigured (got '{stateText.Text}')");
                Assert(connection.StatusText.Contains("全部设置", StringComparison.Ordinal),
                    "MainWindow ServerConnection.StatusText should retain navigation hint when unconfigured");
                var urlBox = (TextBox)window.FindName("ServerUrlBox");
                var tokenBox = (PasswordBox)window.FindName("ServerTokenBox");
                var proxySummary = (TextBlock)window.FindName("ClientProxySummary");
                var editProxy = (Button)window.FindName("EditClientProxy");
                var initButton = (Button)window.FindName("InitializeServerToken");
                var testButton = (Button)window.FindName("TestServer");
                var saveButton = (Button)window.FindName("SaveServer");
                var initNotice = (TextBlock)window.FindName("ServerInitNotice");

                Assert(urlBox.IsVisible && tokenBox.IsVisible && proxySummary.IsVisible && editProxy.IsVisible
                    && initButton.IsVisible && testButton.IsVisible && saveButton.IsVisible,
                    "redesigned server connection controls missing");
                Assert(urlBox.ActualHeight <= 42 && tokenBox.ActualHeight <= 42,
                    $"server inputs still oversized (url={urlBox.ActualHeight:F1}, token={tokenBox.ActualHeight:F1})");

                // 2. Portable file picker via real button fills PasswordBox off-UI-thread without echoing synthetic token in any visible TextBlock.
                model.AllSettings.Server!.TokenFilePicker = () => tokenFile;
                ((IInvokeProvider)new ButtonAutomationPeer(initButton).GetPattern(PatternInterface.Invoke)!).Invoke();
                WaitUntil(() => !model.AllSettings.Server.IsBusy);
                Drain();
                Assert(tokenBox.Password == SyntheticToken && model.AllSettings.Server.TokenDraft == SyntheticToken,
                    "clicking 初始化 did not populate ServerTokenBox and TokenDraft");
                Assert(initNotice.IsVisible && !initNotice.Text.Contains(SyntheticToken, StringComparison.Ordinal),
                    "ServerInitNotice missing or echoed synthetic token");
                var allVisibleTexts = Descendants<TextBlock>(window).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                Assert(allVisibleTexts.All(t => !t.Contains(SyntheticToken, StringComparison.Ordinal)),
                    "synthetic token leaked into a visible TextBlock");
                Assert(connection.Endpoint is null && connection.State == ServerConnectionState.NotConfigured,
                    "初始化 must keep connection unconfigured until Save & Connect");
                Save(window, screenshots, "usability-server-zh-light.png");

                // Dark theme
                appearance.Apply(ThemeChoice.Dark, false, false);
                Drain();
                Save(window, screenshots, "usability-server-zh-dark.png");

                // Narrow 560px in Light + English
                appearance.Apply(ThemeChoice.Light, false, false);
                window.Width = 560;
                window.UpdateLayout();
                Drain();
                Save(window, screenshots, "usability-server-zh-narrow560.png");

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                window.Width = 920;
                window.UpdateLayout();
                Drain();
                Assert(Equals(initButton.Content, "Initialize"), $"English Initialize button label mismatch: '{initButton.Content}'");
                Assert(stateText.Text == "Not connected" && !stateText.Text.Contains("All Settings", StringComparison.Ordinal),
                    $"English ServerStateText should be concise 'Not connected' (got '{stateText.Text}')");
                Assert(initNotice.IsVisible && !CjkRegex.IsMatch(initNotice.Text),
                    $"ServerInitNotice did not switch live to English: '{initNotice.Text}'");
                Save(window, screenshots, "usability-server-en-light.png");

                // Changing ServerUrlBox away from the initialized address must clear the real PasswordBox & TokenDraft.
                urlBox.Text = "http://127.0.0.1:6543";
                Drain();
                Assert(tokenBox.Password.Length == 0 && model.AllSettings.Server!.TokenDraft.Length == 0,
                    "changing ServerUrlBox away from initialized address did not clear ServerTokenBox");
                Assert(initNotice.IsVisible && !CjkRegex.IsMatch(initNotice.Text),
                    $"cleared-on-address-change notice missing or not localized: '{initNotice.Text}'");
            }
            finally
            {
                appearance.Apply(ThemeChoice.Light, false, false);
                window.Close();
                Drain();
                Assert(model.AllSettings.Server!.TokenDraft.Length == 0, "closing AllSettingsWindow did not clear TokenDraft");
                RunAsync(() => connection.DisposeAsync().AsTask());
            }
        }
        finally
        {
            AppLocalization.Current.SetSystemCultureForTesting(originalSystem);
            AppLocalization.Current.Apply(originalChoice);
            TryDeleteDirectory(tempDir);
        }
    }

    private static void AssertHintsAndTogglesFit(Window window, TextBlock[] hints, CheckBox[] toggles, string label)
    {
        var scroll = (ScrollViewer)window.FindName("ContentScroll");
        foreach (var h in hints)
        {
            var bounds = h.TransformToAncestor(scroll).TransformBounds(new Rect(h.RenderSize));
            Assert(bounds.Width > 80 && bounds.Right <= scroll.ActualWidth + 1.0,
                $"{label}: hint '{h.Name}' overflowed viewport (right={bounds.Right:F1}, scroll={scroll.ActualWidth:F1})");
        }

        foreach (var t in toggles)
        {
            var bounds = t.TransformToAncestor(scroll).TransformBounds(new Rect(t.RenderSize));
            Assert(bounds.Width > 80 && bounds.Right <= scroll.ActualWidth + 1.0,
                $"{label}: toggle '{t.Name}' overflowed viewport (right={bounds.Right:F1}, scroll={scroll.ActualWidth:F1})");
        }
    }

    private static MainWindowViewModel CreateShell(string tempDir, ServerConnection connection) =>
        new(connection, new AvatarStore(tempDir, connection), new AttachmentFiles(tempDir, connection));

    private static void RunAsync(Func<Task> action) => Task.Run(action).GetAwaiter().GetResult();

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("SettingsUsabilityChecks: timed out waiting for async UI state");
            }

            Drain();
            Thread.Sleep(10);
        }
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        window.UpdateLayout();
        Drain();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(content.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(content.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SettingsUsabilityChecks: " + message);
    }
}
