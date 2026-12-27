using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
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

    private static void CheckInputLayout(AllSettingsWindow window, MainWindowViewModel model, string? screenshots, bool narrow)
    {
        var input = (RadioButton)window.FindName("InputCategory");
        var appearance = (RadioButton)window.FindName("FirstCategory");
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(input).GetPattern(PatternInterface.SelectionItem)!).Select();
        Drain();
        var limits = (UniformGrid)window.FindName("PasteLimits");
        var chars = (ComboBox)window.FindName("PasteCharacterLimit");
        var lines = (ComboBox)window.FindName("PasteLineLimit");
        var branch = (ComboBox)window.FindName("BranchQuickListLimit");
        Assert(model.AllSettings.IsInput && limits.IsVisible && branch.IsVisible && limits.Columns == (narrow ? 1 : 2),
            "paste limits must reflow while all three selectors stay accessible");
        var first = chars.TranslatePoint(new Point(0, 0), limits);
        var second = lines.TranslatePoint(new Point(0, 0), limits);
        Assert(narrow ? second.Y >= first.Y + chars.ActualHeight && Math.Abs(second.X - first.X) <= 1
            : second.X >= first.X + chars.ActualWidth && Math.Abs(second.Y - first.Y) <= 1,
            "paste controls overlap or have different baselines");
        SaveElement(window, screenshots, narrow ? "settings-input-narrow.png" : "settings-input.png");
        CheckLabHints(window, model, screenshots, narrow);
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(appearance).GetPattern(PatternInterface.SelectionItem)!).Select();
        Drain();
    }

    internal static SettingsHint CheckHint(FrameworkElement host, string name, string key)
    {
        var hint = (SettingsHint)host.FindName(name);
        var text = Loc.T(key);
        var peer = UIElementAutomationPeer.CreatePeerForElement(hint);
        Assert(hint.IsVisible && hint.Focusable && KeyboardNavigation.GetIsTabStop(hint)
            && hint.IsHitTestVisible && ToolTipService.GetIsEnabled(hint)
            && ToolTipService.GetShowsToolTipOnKeyboardFocus(hint) == true
            && Equals(hint.ToolTip, text) && !string.IsNullOrWhiteSpace(text)
            && !string.IsNullOrWhiteSpace(peer?.GetName()) && peer?.GetHelpText() == text,
            $"{name} must expose the localized hint to mouse, keyboard and automation");
        Assert(hint.TranslatePoint(new Point(hint.ActualWidth, 0), host).X <= host.ActualWidth + 1,
            $"{name} should remain inside the window");
        return hint;
    }

    private static void CheckLabHints(AllSettingsWindow window, MainWindowViewModel model, string? screenshots, bool narrow)
    {
        model.AllSettings.Category = SettingsCategory.Lab;
        Drain();
        Assert(((CheckBox)window.FindName("BrowserUseToggle")).IsVisible, "laboratory controls unavailable");
        var previous = AppLocalization.Current.Choice;
        try
        {
            foreach (var choice in new[] { LanguageChoice.ZhCn, LanguageChoice.EnUs })
            {
                AppLocalization.Current.Apply(choice);
                Drain();
                var panel = (FrameworkElement)window.FindName("LabPanel");
                var shared = (FrameworkElement)window.FindName("LabHeader");
                var search = (TextBox)window.FindName("SettingsSearchBox");
                var labText = Descendants<TextBlock>(panel).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                Assert(!Descendants<SettingsHint>(panel).Any() && window.FindName("SearchHelp") is null
                    && AutomationProperties.GetHelpText(search) == Loc.T("Settings.0311"),
                    "search and lab rows should not repeat inline info icons");
                Assert(labText.Count(t => t == Loc.T("Settings.LabHint")) == 1
                    && Descendants<TextBlock>(shared).Any(t => t.Text == Loc.T("Settings.LabHint"))
                    && labText.Contains(Loc.T("Settings.0354")) && labText.Contains(Loc.T("Settings.0549")),
                    "lab switches must share a single summary and retain their distinct purposes");
                if (model.AllSettings.ShowsDecisionLabHubUnsupported && model.AllSettings.ShowsBrowserUseLabHubUnsupported)
                    Assert(labText.Count(t => t == Loc.T("Settings.LabUnsupported")) == 1,
                        "unsupported capabilities should share one notice");
                foreach (var key in new[] { "Settings.0354", "Settings.0549", "Settings.Appearance.SeeThroughHint", "Settings.0311",
                             "Settings.0477", "Settings.0478", "Settings.0388", "Settings.0403", "KeyVault.GrantEditor.Purposes" })
                    Assert(!Loc.T(key).Contains('（') && !Loc.T(key).Contains('('), $"trailing parenthesis returned to {key}");
                var locale = choice == LanguageChoice.EnUs ? "en" : "zh";
                SaveElement(window, screenshots, $"settings-lab-{(narrow ? "560" : "920")}-{locale}.png");
            }
        }
        finally
        {
            AppLocalization.Current.Apply(previous);
            Drain();
        }
    }

    private static void CheckSizePicker(AllSettingsWindow window, MainWindowViewModel model, ItemsControl fonts, string? screenshots)
    {
        var picker = Descendants<FontSizePicker>(fonts).ElementAt(1);
        var trigger = (ToggleButton)picker.FindName("SizeToggle");
        var input = (TextBox)picker.FindName("FontPixels");
        var popup = (Popup)picker.FindName("SizePopup");
        var slider = (Slider)picker.FindName("SizeSlider");
        var presets = (UniformGrid)picker.FindName("Presets");
        var font = model.Settings.ChatFont;
        var original = font.Size;
        void Press(Key key)
        {
            var source = PresentationSource.FromVisual(slider) ?? throw new InvalidOperationException("size popup has no HWND");
            slider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
        }
        void Toggle()
        {
            ((IToggleProvider)new ToggleButtonAutomationPeer(trigger).GetPattern(PatternInterface.Toggle)!).Toggle();
            Drain();
        }
        Toggle();
        Assert(popup.IsOpen && slider.IsVisible && slider.Minimum == 8 && slider.Maximum == 72
            && slider.Value == original && original == 14.5, "font slider lost the fractional default or configured range");
        var ticks = slider.Ticks.ToArray();
        Assert(ticks.Take(10).SequenceEqual(new double[] { 8, 10, 11, 12, 13, 14, 15, 16, 17, 18 })
            && ticks[^1] == 72 && ticks.Skip(9).Zip(ticks.Skip(10), (a, b) => b - a).All(step => step > 1)
            && presets.Children.OfType<Button>().Select(button => (double)(int)button.Content).SequenceEqual(ticks),
            "font slider and presets should share the endpoints, common sizes, and larger steps");
        var range = (IRangeValueProvider)new SliderAutomationPeer(slider).GetPattern(PatternInterface.RangeValue)!;
        var track = (Track)slider.Template.FindName("PART_Track", slider);
        var thumb = track.Thumb;
        var sample = Descendants<TextBlock>(fonts).Where(t => t.Name == "Sample").ElementAt(1);
        thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        range.SetValue(15);
        range.SetValue(16.5);
        Drain();
        Assert(sample.FontSize == 16.5 && font.Size == original,
            "drag preview must not reflow the entire app or persist intermediate values");
        thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
        Drain();
        Assert(font.Size == 16.5 && input.Text == "16.5" && Equals(window.FindResource("Size.ChatBody"), 16.5)
            && model.Settings.MenuFont.Size == 13 && model.Settings.TimelineFont.Size == 13,
            "slider must update only the selected area and its text box");
        var preset = presets.Children.OfType<Button>().Single(b => Equals(b.Content, 16));
        preset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain();
        Assert(font.Size == 16 && slider.Value == 16, "font presets are disconnected from the actual size");
        SaveElement((FrameworkElement)popup.Child, screenshots, "settings-slider.png");
        Press(Key.Escape);
        Assert(!popup.IsOpen && window.IsVisible && font.Size == original, "Esc must cancel the open slider only");
        Toggle();
        range.SetValue(15.5);
        Press(Key.Enter);
        Assert(!popup.IsOpen && font.Size == 15.5 && input.Text == "15.5", "Enter must retain the slider value");
        input.SelectAll();
        input.SelectedText = "14.5";
        Drain();
        Assert(font.Size == original && slider.Value == original, "typing must keep fractional sizes and re-sync the slider");
    }

    private static void CheckFontFilter(ItemsControl fonts)
    {
        foreach (var picker in Descendants<ComboBox>(fonts).Take(2))
        {
            var dropdown = (IExpandCollapseProvider)new ComboBoxAutomationPeer(picker).GetPattern(PatternInterface.ExpandCollapse)!;
            var closedHeight = picker.ActualHeight;
            var closedOrigin = picker.PointToScreen(new Point());
            Assert(Descendants<TextBlock>(picker).Any(text => text.Name == "FontPickerIcon" && text.IsVisible),
                "font picker needs a visible leading font icon");
            dropdown.Expand();
            Drain();
            var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
            var search = Descendants<TextBox>(picker).Single(box => box.Name == "FontSearchBox");
            var popupFrame = (Border)popup.Child;
            var popupTop = popupFrame.PointToScreen(new Point());
            var pickerBottom = picker.PointToScreen(new Point(0, picker.ActualHeight));
            var popupBottom = popupFrame.PointToScreen(new Point(0, popupFrame.ActualHeight));
            var popupIsAbove = popupTop.Y < closedOrigin.Y;
            Assert(ReferenceEquals(PresentationSource.FromVisual(search), PresentationSource.FromVisual(picker))
                && !Descendants<TextBox>(popupFrame).Any()
                && Math.Abs(picker.ActualHeight - closedHeight) <= 1
                && (picker.PointToScreen(new Point()) - closedOrigin).Length <= 1
                && Math.Abs(popupFrame.ActualWidth - picker.ActualWidth) <= 1
                && Math.Abs(popupTop.X - closedOrigin.X) <= 1,
                "font search must keep the original field bounds and the results popup must align to its width");
            Assert(popupIsAbove
                    ? Math.Abs(popupBottom.Y - closedOrigin.Y) <= 1 && popupFrame.BorderThickness.Bottom == 0
                    : Math.Abs(popupTop.Y - pickerBottom.Y) <= 1 && popupFrame.BorderThickness.Top == 0,
                "font selector and result popup should share a single edge without a gap");
            var original = picker.SelectedItem;
            var entries = Descendants<ComboBoxItem>(popup.Child).ToArray();
            var system = entries.Single(row => Equals(row.Content, string.Empty));
            var option = entries.First(row => row.Content is string { Length: > 0 });
            Assert(picker.Cursor == Cursors.Arrow && search.Cursor == Cursors.IBeam && option.Cursor == Cursors.Hand,
                "font dropdown cursor should distinguish the panel, search input and rows");
            Assert(search.IsVisible && system.IsVisible
                && ((FrameworkElement)system.Template.FindName("SelectedCheck", system)).IsVisible,
                "font dropdown lost the inline search, default option or selected check");

            search.Text = ((string)option.Content).ToUpperInvariant();
            Drain();
            Assert(option.IsVisible && !system.IsVisible && Equals(picker.SelectedItem, original),
                "live font search should filter rows without clearing selection");
            search.Text = "no_font_matches_012345";
            Drain();
            Assert(search.IsVisible && !entries.Any(row => row.IsVisible) && Equals(picker.SelectedItem, original),
                "font search with no matches should leave the search box and current selection intact");
            dropdown.Collapse();
            Drain();
            dropdown.Expand();
            Drain();
            Assert(search.Text.Length == 0 && system.IsVisible && Equals(picker.SelectedItem, original),
                "reopening the font dropdown must restore its unfiltered list");
            dropdown.Collapse();
            Drain();
        }
    }

    private static void CheckSwitchHitTargets(CheckBox toggle)
    {
        var label = (ContentPresenter)toggle.Template.FindName("SwitchLabel", toggle);
        var pill = (Grid)toggle.Template.FindName("SwitchPill", toggle);
        var labelPoint = label.TranslatePoint(new Point(3, label.ActualHeight / 2), toggle);
        var pillPoint = pill.TranslatePoint(new Point(pill.ActualWidth / 2, pill.ActualHeight / 2), toggle);
        var rowGap = new Point((labelPoint.X + pillPoint.X) / 2, pillPoint.Y);

        Assert(toggle.InputHitTest(labelPoint) is null && toggle.InputHitTest(rowGap) is null,
            $"{toggle.Name} should leave the caption and surrounding row inert");
        Assert(toggle.InputHitTest(pillPoint) is DependencyObject hit && (hit == pill || pill.IsAncestorOf(hit)),
            $"{toggle.Name} should receive mouse input on its visible switch");
        Assert(pill.Cursor == Cursors.Hand && toggle.Cursor != Cursors.Hand,
            $"{toggle.Name} should only show the hand cursor over its visible switch");
    }

    private static void CheckNavGap(AllSettingsWindow window, string? screenshots, string name)
    {
        var current = (RadioButton)window.FindName("FirstCategory");
        var next = (RadioButton)window.FindName("InputCategory");
        var hover = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var previous = next.IsMouseOver;
        try
        {
            next.SetValue(hover, true);
            Drain();
            var selected = (Border)current.Template.FindName("Frame", current);
            var over = (Border)next.Template.FindName("Frame", next);
            var gap = over.TranslatePoint(new Point(0, 0), window).Y
                - selected.TranslatePoint(new Point(0, selected.ActualHeight), window).Y;
            Assert(current.IsChecked == true && next.IsChecked == false && selected.Margin.Bottom == 2 && over.Margin.Top == 2
                && Math.Abs(gap - 4) <= 1 / VisualTreeHelper.GetDpi(window).DpiScaleY
                && over.Background == next.FindResource("Brush.Hover")
                && ((Border)current.Template.FindName("Marker", current)).IsVisible,
                $"selected and hovered rows need distinct fills and a 4 DIP gap, measured {gap:F1}");
            Assert(next.InputHitTest(new Point(8, 1)) != null
                && current.InputHitTest(new Point(8, current.ActualHeight - 1)) != null,
                "recessing the visual must not introduce dead hit areas");
            SaveElement(window, screenshots, name);
        }
        finally { next.SetValue(hover, previous); }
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
                Assert(themeTitle.TranslatePoint(new Point(), window).Y < langTitle.TranslatePoint(new Point(), window).Y
                    && langTitle.TranslatePoint(new Point(), window).Y < fontOptions.TranslatePoint(new Point(), window).Y,
                    "appearance sections must read theme, language, fonts from top to bottom");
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

                CheckSizePicker(window, model, fontOptions, screenshots);
                CheckFontFilter(fontOptions);
                var composerToggle = Descendants<CheckBox>(fontOptions).Single(
                    toggle => toggle.Name == "ChatFontComposerToggle" && toggle.IsVisible);
                var fontRow = (Grid)VisualTreeHelper.GetParent(composerToggle);
                var sizeField = fontRow.Children.OfType<FrameworkElement>().Single(field => field.Name == "SizeField");
                var switchGap = composerToggle.TranslatePoint(new Point(), fontRow).Y
                    - sizeField.TranslatePoint(new Point(0, sizeField.ActualHeight), fontRow).Y;
                Assert(switchGap >= 16, $"composer font switch needs space above the row (got {switchGap:F1} DIP)");
                CheckSwitchHitTargets(composerToggle);
                CheckSwitchHitTargets((CheckBox)window.FindName("ReducedMotionToggle"));
                CheckInputLayout(window, model, screenshots, narrow: false);
                CheckNavGap(window, screenshots, "settings-light-hover.png");
                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                CheckNavGap(window, screenshots, "settings-dark-hover.png");
                model.Settings.Theme = ThemeChoice.Light;
                Drain();

                // 2. Left navigation 1st-level vs 2nd-level hierarchy (size, weight, foreground, and MenuFont sync).
                var navFirst = (RadioButton)window.FindName("FirstCategory");
                var navServer = (RadioButton)window.FindName("ServerCategory");
                var extGroup = (SettingsNavGroup)window.FindName("ExtensionsSubItems");
                var extHeader = (StackPanel)extGroup.Header;
                var extHeaderLabel = extHeader.Children.OfType<TextBlock>().Last();
                var headerSite = (ToggleButton)extGroup.Template.FindName("HeaderSite", extGroup);
                var chevron = (TextBlock)headerSite.Template.FindName("Chevron", headerSite);
                Assert(!extGroup.Focusable && extGroup.FocusVisualStyle is null && headerSite.FocusVisualStyle is null,
                    "navigation group expansion must not produce a focus border around the header or its children");
                var rightGap = extGroup.ActualWidth - chevron.TranslatePoint(new Point(chevron.ActualWidth, 0), extGroup).X;
                Assert(rightGap is >= 8 and <= 12 && Math.Abs(extGroup.ActualWidth - navFirst.ActualWidth) <= 1,
                    $"group arrow should align with the navigation row's right inset (got {rightGap:F1} DIP)");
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
                var toggleNames = new[] { "GlassMaterialToggle", "SeeThroughGlassToggle", "ReducedMotionToggle", "AmbientMotionToggle" };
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
                scroll.ScrollToTop();
                Drain();
                CheckInputLayout(window, model, screenshots, narrow: true);
                CheckNavGap(window, screenshots, "settings-narrow-hover.png");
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

            var tenantId = Guid.NewGuid();
            var tenantToken = $"hht.{tenantId:N}.{Guid.NewGuid():N}";
            using var server = new ServerConnectionChecks.FakeDesktopServer(tenantToken, Guid.NewGuid());
            var connection = new ServerConnection(new ServerConnectionStore(tempDir), Dispatcher.CurrentDispatcher,
                (initial, clientId, _, _, _) =>
                {
                    Assert(initial.ServerUrl == server.Url && initial.AccessToken == SyntheticToken, "unexpected enrollment draft");
                    return Task.FromResult(new TenantEnrollment(tenantId, tenantToken, clientId, "GN-001"));
                });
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

                // Identity first, with one service card for status, configuration and actions.
                var identity = (Border)window.FindName("ServerIdentityCard");
                var service = (Border)window.FindName("ServerConfigCard");
                var copyTenant = (Button)window.FindName("CopyTenantId");
                var copyDevice = (Button)window.FindName("CopyClientId");
                var reconnect = (Button)window.FindName("ReconnectServerButton");
                var placeholder = (TextBlock)window.FindName("ServerTokenHint");
                var version = (TextBlock)window.FindName("ServerVersionText");
                Assert(identity.TranslatePoint(new Point(0, identity.ActualHeight), window).Y <= service.TranslatePoint(new Point(), window).Y
                    && service.IsAncestorOf(reconnect) && service.IsAncestorOf(version) && window.FindName("ServerRouteText") is null,
                    "connection status should be part of the service card below identity");
                Assert(!copyTenant.IsVisible && copyDevice.IsVisible && !reconnect.IsEnabled && !version.IsVisible,
                    "empty device should have only its device ID available to copy");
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

                Assert(placeholder.IsVisible && placeholder.Text == Loc.T("Settings.Server.NewToken")
                    && tokenBox.ToolTip is string && urlBox.ToolTip is string, "missing first-use placeholder or connection tooltips");
                Save(window, screenshots, "server-empty.png");

                // Portable file picker via real button fills PasswordBox without echoing synthetic tokens.
                urlBox.Text = server.Url;
                model.AllSettings.Server!.TokenFilePicker = () => tokenFile;
                Invoke(initButton);
                WaitUntil(() => !model.AllSettings.Server.IsBusy);
                Drain();
                Assert(!placeholder.IsVisible && tokenBox.Password == SyntheticToken && model.AllSettings.Server.TokenDraft == SyntheticToken,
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
                urlBox.Text = "http://127.0.0.1:6543/changed";
                Drain();
                Assert(tokenBox.Password.Length == 0 && model.AllSettings.Server!.TokenDraft.Length == 0,
                    "changing ServerUrlBox away from initialized address did not clear ServerTokenBox");
                Assert(initNotice.IsVisible && !CjkRegex.IsMatch(initNotice.Text),
                    $"cleared-on-address-change notice missing or not localized: '{initNotice.Text}'");

                AppLocalization.Current.Apply(LanguageChoice.ZhCn);
                urlBox.Text = server.Url;
                Invoke(initButton);
                WaitUntil(() => !model.AllSettings.Server.IsBusy);
                Invoke(saveButton);
                WaitUntil(() => connection.IsConnected && !model.AllSettings.Server.IsBusy);
                Drain();
                Assert(stateText.Text == Loc.T("Settings.Server.Connected") && version.Text == connection.ServerVersionText
                    && version.IsVisible && reconnect.IsEnabled && copyTenant.IsVisible && placeholder.IsVisible
                    && placeholder.Text == Loc.T("Settings.Server.SavedToken") && tokenBox.Password.Length == 0,
                    "connected service details, identity or saved-token placeholder did not update after enrollment");
                Save(window, screenshots, "server-connected.png");
                appearance.Apply(ThemeChoice.Dark, false, false);
                Drain();
                Save(window, screenshots, "server-connected-dark.png");
                appearance.Apply(ThemeChoice.Light, false, false);
                var highContrast = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.HighContrast.xaml")
                };
                window.Resources.MergedDictionaries.Add(highContrast);
                Drain();
                Save(window, screenshots, "server-connected-highcontrast.png");
                window.Resources.MergedDictionaries.Remove(highContrast);

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                window.Width = 560;
                Drain();
                Assert(AutomationProperties.GetName(copyDevice) == "Copy device ID" && AutomationProperties.GetName(copyTenant) == "Copy tenant ID"
                    && placeholder.Text == "Leave blank to keep" && tokenBox.ActualWidth >= 120 && tokenBox.ActualHeight <= 42,
                    "identity controls and placeholder should remain usable at minimum width in English");
                Save(window, screenshots, "server-connected-en-narrow560.png");

                string? copied = null;
                window.CopyIdentityText = id => { copied = id; return true; };
                Invoke(copyTenant);
                Assert(copied == tenantId.ToString("D"), "copy tenant must exclude its name and credentials");
                Invoke(copyDevice);
                Assert(copied == connection.ClientId.ToString("D"), "copy device did not use the device ID");
                window.CopyIdentityText = _ => false;
                Invoke(copyDevice);
                Assert(((TextBlock)window.FindName("IdentityNotice")).Text == HarnessHub.Client.Presentation.ClipboardText.BusyMessage,
                    "clipboard failure should remain visible");

                var probes = server.ProbeCount;
                Invoke(reconnect);
                WaitUntil(() => connection.IsConnected && server.ProbeCount > probes);
                urlBox.Text = "https://new.example.test";
                Drain();
                Assert(placeholder.IsVisible && placeholder.Text == Loc.T("Settings.Server.ChangedAddressToken"),
                    "an edited address must not suggest saved credentials are reused");
                Invoke(editProxy);
                Assert(model.AllSettings.IsProxyCategory, "clicking the connection mode should open proxy settings");
                model.AllSettings.Server.IsHttpProxy = true;
                Drain();
                var help = CheckHint(window, "ClientProxyHelp", "Settings.0389");
                window.Activate();
                help.Focus();
                Drain();
                Assert(help.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous))
                    && Keyboard.FocusedElement is UIElement previousStop
                    && previousStop.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next))
                    && help.IsKeyboardFocused, "Tab should reach the proxy hint");
                Assert(Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text == Loc.T("Settings.0388")),
                    "proxy address format and port requirement must stay visible");
                SaveElement(window, screenshots, "settings-proxy.png");
                model.AllSettings.Server.ProxyAddressDraft = "http://127.0.0.1:7890";
                model.AllSettings.IsServerCategory = true;
                Drain();
                Assert(urlBox.Text == "https://new.example.test" && proxySummary.Text == model.AllSettings.Server.ProxySummaryText
                    && ((TextBlock)window.FindName("ClientProxyUnsaved")).IsVisible,
                    "proxy navigation should retain both drafts and the unsaved warning");
                urlBox.Text = server.Url;
                Drain();
                Assert(((TextBlock)window.FindName("ServerProxyBypassNote")).IsVisible && placeholder.Text == Loc.T("Settings.Server.SavedToken"),
                    "a local server should expose proxy bypass and restored credential behavior");

                static void Invoke(Button button)
                {
                    Assert(button.IsVisible && button.IsEnabled && button.Focusable && button.IsTabStop,
                        $"connection action unavailable to keyboard users: {button.Name}");
                    ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                    Drain();
                }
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
        CheckHint(window, "TransparencyHelp", "Settings.Appearance.SeeThroughRequirements");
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

    private static void Save(Window window, string? folder, string name) =>
        SaveElement((FrameworkElement)window.Content, folder, name);

    private static void SaveElement(FrameworkElement content, string? folder, string name)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        content.UpdateLayout();
        Drain();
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
