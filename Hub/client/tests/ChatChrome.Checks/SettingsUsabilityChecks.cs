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
using HarnessHub.Client.Controls;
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
        Console.WriteLine("PASS: settings usability (appearance hierarchy/hints zh+en/light+dark+hc/narrow560, nav and section icon alignment, ambient drift occlusion gate, redesigned server connection UI & 初始化 flow)");
    }

    private static void CheckIconRows(AllSettingsWindow window, int expectedSections)
    {
        void CheckPair(FrameworkElement icon, FrameworkElement label)
        {
            var left = icon.TranslatePoint(new Point(icon.ActualWidth, icon.ActualHeight / 2), window);
            var right = label.TranslatePoint(new Point(0, label.ActualHeight / 2), window);
            var delta = (left.Y - right.Y) * VisualTreeHelper.GetDpi(window).DpiScaleY;
            Assert(icon.IsVisible && label.IsVisible && icon.ActualHeight > 0 && label.ActualHeight > 0
                && left.X <= right.X && Math.Abs(delta) <= 1.01,
                $"icon must align with its adjacent title ({label.Name}, y offset {delta:F2}px at {window.ActualWidth:F0} DIP)");
        }

        var nav = (StackPanel)window.FindName("NavItems");
        foreach (var item in nav.Children.OfType<FrameworkElement>().Where(item => item.IsVisible))
        {
            var row = item switch
            {
                RadioButton category => (Panel)category.Content,
                SettingsNavGroup group => (Panel)group.Header,
                _ => null
            };
            if (row is not null)
                CheckPair((FrameworkElement)row.Children[0], (FrameworkElement)row.Children[1]);
        }

        var glyph = window.FindResource("SectionGlyph");
        var vector = window.FindResource("SectionIcon");
        var icons = Descendants<FrameworkElement>((ScrollViewer)window.FindName("ContentScroll"))
            .Where(e => e.IsVisible && (e.Style == glyph || e.Style == vector)).ToArray();
        Assert(icons.Length == expectedSections, $"expected {expectedSections} visible section icons, got {icons.Length}");
        foreach (var icon in icons)
        {
            var row = (Panel)VisualTreeHelper.GetParent(icon);
            var title = (FrameworkElement)row.Children[^1];
            // Compare the text itself, excluding any hints, sample text or additional fields.
            if (title is CheckBox toggle)
                title = (ContentPresenter)toggle.Template.FindName("SwitchLabel", toggle);
            CheckPair(icon, title);
        }
        if (window.FindName("ServerStateIcon") is TextBlock { IsVisible: true } status)
            CheckPair(status, (TextBlock)window.FindName("ServerStateText"));
    }

    private static void CheckPagePositions(AllSettingsWindow window, MainWindowViewModel model)
    {
        var scroll = (ScrollViewer)window.FindName("ContentScroll");
        var appearance = (FrameworkElement)window.FindName("AppearancePanel");
        var inputs = (FrameworkElement)window.FindName("InputPanel");
        var origin = appearance.TranslatePoint(default, window);
        var width = appearance.ActualWidth;
        var reduced = model.Settings.IsReducedMotion;
        model.Settings.IsReducedMotion = false;
        try
        {
            scroll.ScrollToBottom();
            Drain();
            Assert(scroll.VerticalOffset > 0, "appearance must overflow for the scroll regression check");
            foreach (var panel in new[] { inputs, appearance })
            {
                model.AllSettings.Category = panel == inputs ? SettingsCategory.Input : SettingsCategory.Appearance;
                window.UpdateLayout();
                Drain();
                Assert(panel.IsVisible && panel.Opacity == 1 && panel.TranslatePoint(default, window) == origin
                    && panel.ActualWidth == width && scroll.VerticalOffset == 0,
                    $"switching to {panel.Name} must neither move nor replay the sheet entrance");
            }
        }
        finally { model.Settings.IsReducedMotion = reduced; }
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
        var foldLines = (ComboBox)window.FindName("MessageFoldLines");
        Assert(model.AllSettings.IsInput && limits.IsVisible && branch.IsVisible && foldLines.IsVisible && limits.Columns == (narrow ? 1 : 2),
            "paste limits must reflow while all selectors stay accessible");
        Assert((int)foldLines.SelectedItem == 10, "message auto-collapse lines must default to 10");
        var first = chars.TranslatePoint(new Point(0, 0), limits);
        var second = lines.TranslatePoint(new Point(0, 0), limits);
        Assert(narrow ? second.Y >= first.Y + chars.ActualHeight && Math.Abs(second.X - first.X) <= 1
            : second.X >= first.X + chars.ActualWidth && Math.Abs(second.Y - first.Y) <= 1,
            "paste controls overlap or have different baselines");
        CheckIconRows(window, 4);
        SaveElement(window, screenshots, narrow ? "settings-input-narrow.png" : "settings-input.png");
        if (narrow)
        {
            model.Settings.MenuFont.Size = 18;
            Drain();
            CheckIconRows(window, 4);
            Save(window, screenshots, "settings-icons-input-560-large.png");
            model.Settings.MenuFont.Size = 13;
            Drain();
        }
        model.Settings.AttachLongPastes = true;
        Drain();
        foreach (var box in new[] { chars, lines, branch })
            CheckJoinedPicker(box, box == chars ? screenshots : null, narrow ? "input-drop-narrow.png" : "input-drop.png");
        CheckLabHints(window, model, screenshots, narrow);
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(appearance).GetPattern(PatternInterface.SelectionItem)!).Select();
        Drain();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    // Report only ownership. Do not log HWNDs, process names or external window titles.
    private static string ForegroundOwner()
    {
        var handle = GetForegroundWindow();
        if (handle == IntPtr.Zero || GetWindowThreadProcessId(handle, out var pid) == 0) return "none";
        if (pid != Environment.ProcessId) return "external";
        return System.Windows.Interop.HwndSource.FromHwnd(handle)?.RootVisual?.GetType().Name ?? "same process";
    }

    private static void ActivateWindow(Window target, string stage)
    {
        var accepted = target.IsActive || target.Activate();
        Drain();
        WaitUntil(() => target.IsActive, () =>
            $"{stage}: {target.GetType().Name} did not activate (accepted={accepted}, visible={target.IsVisible}, foreground={ForegroundOwner()})");
    }

    private static void FocusField(FrameworkElement field, string stage)
    {
        field.BringIntoView();
        Drain();
        field.Focus();
        Drain();
        WaitUntil(() => field.IsKeyboardFocusWithin, () =>
            $"{stage}: field did not receive focus (active={Window.GetWindow(field)?.IsActive}, visible={field.IsVisible})");
    }

    private static string PopupState(Popup popup) =>
        $"open={popup.IsOpen}, attached={PresentationSource.FromVisual(popup.Child) != null}, " +
        $"visible={popup.Child.IsVisible}, focus={Keyboard.FocusedElement?.GetType().Name}, foreground={ForegroundOwner()}";

    private static void WaitForPanel(Popup popup, string stage)
    {
        var panel = (FrameworkElement)popup.Child;
        WaitUntil(() => !popup.IsOpen || PresentationSource.FromVisual(panel) is not null,
            () => $"{stage}: native popup did not attach ({PopupState(popup)})");
        WaitUntil(() => !popup.IsOpen || panel.IsVisible && panel.IsArrangeValid && panel.ActualWidth > 0 && panel.ActualHeight > 0,
            () => $"{stage}: popup layout did not complete ({PopupState(popup)})");
        Assert(popup.IsOpen, $"{stage}: popup closed before the panel was ready ({PopupState(popup)})");
    }

    internal static void OpenPicker(FrameworkElement field, Popup popup, Action open, string stage)
    {
        var window = Window.GetWindow(field)!;
        if (!window.IsActive) ActivateWindow(window, stage);
        FocusField(field, stage);
        Assert(window.IsActive, $"{stage}: settings window deactivated before the open request");
        var opened = false;
        string? deactivated = null;
        void OnOpened(object? sender, EventArgs args) => opened = true;
        void OnDeactivated(object? sender, EventArgs args) =>
            deactivated = $"opened={opened}, foreground={ForegroundOwner()}";
        popup.Opened += OnOpened;
        window.Deactivated += OnDeactivated;
        try
        {
            open();
            Drain();
            WaitUntil(() => opened || popup.IsOpen, () =>
                $"{stage}: open request did not open the popup (active={window.IsActive}, {PopupState(popup)})");
            Assert(deactivated is null, $"{stage}: settings deactivated during open ({deactivated}, {PopupState(popup)})");
            Assert(popup.IsOpen, $"{stage}: popup opened then closed (active={window.IsActive}, {PopupState(popup)})");
            WaitForPanel(popup, stage);
        }
        finally
        {
            popup.Opened -= OnOpened;
            window.Deactivated -= OnDeactivated;
        }
    }

    private static void WaitForDismissal(Popup popup, string stage)
    {
        WaitUntil(() => !popup.IsOpen, () => $"{stage}: popup stayed open ({PopupState(popup)})");
        WaitUntil(() => PresentationSource.FromVisual(popup.Child) is null,
            () => $"{stage}: native popup stayed attached after closing ({PopupState(popup)})");
        Assert(!popup.IsOpen, $"{stage}: popup reopened unexpectedly");
    }

    private static void CheckDeactivation(Window settings, Window main, Popup popup, string stage)
    {
        Assert(settings.IsActive && !main.IsActive, $"{stage}: settings must be active before switching windows");
        Assert(popup.IsOpen, $"{stage}: popup closed before switching windows");
        ActivateWindow(main, stage);
        Assert(!settings.IsActive, $"{stage}: settings window did not deactivate");
        WaitForDismissal(popup, $"{stage}: after main window activation");
        ActivateWindow(settings, $"{stage}: returning to settings");
    }

    internal static void CheckJoinedPicker(ComboBox box, string? screenshots, string name)
    {
        var window = Window.GetWindow(box)!;
        var original = box.SelectedItem;
        box.BringIntoView();
        Drain();
        box.Focus();
        var dropdown = (IExpandCollapseProvider)new ComboBoxAutomationPeer(box).GetPattern(PatternInterface.ExpandCollapse)!;
        dropdown.Expand();
        Drain();
        CheckOpenPicker(box, screenshots, name);
        dropdown.Collapse();
        Drain();
        Assert(!box.IsDropDownOpen && Equals(original, box.SelectedItem) && window.IsVisible, "opening the list changed its value");
    }

    internal static void CheckOpenPicker(ComboBox box, string? screenshots, string name)
    {
        var popup = (Popup)box.Template.FindName("PART_Popup", box);
        Assert(box.IsVisible && box.IsDropDownOpen, $"missing open dropdown for {name}");
        WaitForPanel(popup, name);
        SettingsControlChecks.CheckPicker(box);
        var panel = (Border)popup.Child;
        var top = panel.PointToScreen(new Point());
        var origin = box.PointToScreen(new Point());
        var above = top.Y < origin.Y;
        var gap = above ? origin.Y - panel.PointToScreen(new Point(0, panel.ActualHeight)).Y
            : top.Y - box.PointToScreen(new Point(0, box.ActualHeight)).Y;
        Assert(Math.Abs(gap) <= 1 && Math.Abs(top.X - origin.X) <= 1 && Math.Abs(box.ActualWidth - panel.ActualWidth) <= 1
            && (above ? panel.CornerRadius.BottomLeft == 0 && panel.BorderThickness.Bottom == 0
                : panel.CornerRadius.TopLeft == 0 && panel.BorderThickness.Top == 0),
            $"disconnected dropdown for {name}: gap={gap}, width={panel.ActualWidth}/{box.ActualWidth}");
        SaveElement(Window.GetWindow(box)!, screenshots, name, popup);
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

    private static void CheckSizePicker(AllSettingsWindow window, Window main, MainWindowViewModel model, ItemsControl fonts, string? screenshots)
    {
        var picker = Descendants<FontSizePicker>(fonts).ElementAt(1);
        var trigger = (ToggleButton)picker.FindName("SizeToggle");
        var value = (TextBlock)trigger.Template.FindName("FontPixels", trigger);
        var popup = (Popup)picker.FindName("SizePopup");
        var presets = (UniformGrid)picker.FindName("Presets");
        var font = model.Settings.ChatFont;
        var original = font.Size;
        var arrow = (TextBlock)trigger.Template.FindName("Arrow", trigger);
        var family = Descendants<ComboBox>(fonts).First();
        var chevron = Descendants<TextBlock>(family).Single(t => t.Name == "DropChevron");
        var inset = family.ActualWidth - chevron.TranslatePoint(new Point(chevron.ActualWidth / 2, 0), family).X;
        void CheckArrow(double px)
        {
            var right = picker.ActualWidth - arrow.TranslatePoint(new Point(arrow.ActualWidth / 2, 0), picker).X;
            Assert(font.Size == px && Math.Abs(right - inset) <= 1 && Math.Abs(right - 14) <= 1,
                $"size arrow at {px} must match the family picker inset, got {right:F1} vs {inset:F1}");
        }
        void Choose(double px)
        {
            var button = presets.Children.OfType<Button>().Single(b => Equals(b.Content, px));
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            WaitForDismissal(popup, $"size {px} selected");
            Assert(font.Size == px && Equals(window.FindResource("Size.ChatBody"), px)
                && model.Settings.MenuFont.Size == 13 && model.Settings.TimelineFont.Size == 13,
                $"choosing {px} must close the list and update only the chat body");
        }
        var scroll = (ScrollViewer)window.FindName("ContentScroll");
        var outside = (TextBox)window.FindName("SettingsSearchBox");
        var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(trigger).GetPattern(PatternInterface.Toggle)!;
        var opening = 0;
        void Toggle()
        {
            var stage = $"size open #{++opening}";
            OpenPicker(trigger, popup, toggle.Toggle, stage);
            WaitUntil(() => !popup.IsOpen || presets.IsKeyboardFocusWithin,
                () => $"{stage}: focus did not enter presets ({PopupState(popup)})");
            Assert(popup.IsOpen, $"{stage}: popup closed while transferring focus");
        }
        var center = value.TranslatePoint(new Point(value.ActualWidth / 2, value.ActualHeight / 2), picker);
        Assert(!Descendants<TextBox>(picker).Any() && picker.InputHitTest(center) is DependencyObject hit
            && (trigger == hit || trigger.IsAncestorOf(hit)) && original == 14.5 && value.Text == "14.5",
            "the current fractional size must be a clickable non-editable part of the toggle");
        CheckArrow(original);
        Toggle();
        var buttons = presets.Children.OfType<Button>().ToArray();
        Assert(presets.Columns == 1 && buttons.Select(b => (double)b.Content).SequenceEqual(new[] { 12, 13, 14, 14.5, 16, 18, 24 })
            && buttons.All(b => b.IsVisible && b.TranslatePoint(new Point(), presets).X == 0),
            "size presets must be one column of seven choices through 24");
        var frame = (Border)picker.FindName("Frame");
        var panel = (Border)popup.Child;
        var top = panel.PointToScreen(new Point());
        var above = top.Y < frame.PointToScreen(new Point()).Y;
        Assert(Math.Abs(panel.ActualWidth - frame.ActualWidth) <= 1 && Math.Abs(top.X - frame.PointToScreen(new Point()).X) <= 1
            && (above ? frame.CornerRadius.TopRight == 0 && panel.CornerRadius.BottomRight == 0
                && Math.Abs(panel.PointToScreen(new Point(0, panel.ActualHeight)).Y - frame.PointToScreen(new Point()).Y) <= 1
                : frame.CornerRadius.BottomRight == 0 && panel.CornerRadius.TopRight == 0
                && Math.Abs(top.Y - frame.PointToScreen(new Point(0, frame.ActualHeight)).Y) <= 1),
            "size panel must match the field width and share a single edge");
        var choice = buttons.Single(b => Equals(b.Content, 16d));
        choice.Focus();
        Drain();
        Assert(popup.IsOpen, "moving focus among presets closed the list");
        Assert(choice.IsKeyboardFocused, "the requested preset did not take focus");
        SaveElement(window, screenshots, "settings-size-vertical.png", popup);
        var source = PresentationSource.FromVisual(choice)!;
        choice.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Drain();
        WaitForDismissal(popup, "size Esc");
        Assert(window.IsVisible && font.Size == original, "Esc must leave the original size unchanged");
        Toggle();
        FocusField(outside, "leaving size picker");
        WaitForDismissal(popup, "size field lost focus");
        Assert(font.Size == original, "leaving the size picker changed the value");
        Toggle();
        ScrollPage(scroll, popup, "size");
        Toggle();
        WheelOverField(trigger, popup, scroll);
        Toggle();
        CheckDeactivation(window, main, popup, "size");
        Toggle();
        Choose(16);
        Assert(value.Text == "16", "the field did not show 16 after selection");
        Toggle();
        Assert(((FrameworkElement)choice.Template.FindName("SelectedCheck", choice)).IsVisible,
            "the selected size must be checked on reopening");
        SaveElement(window, screenshots, "settings-size-selected.png", popup);
        Choose(14.5);
        Assert(value.Text == "14.5", "the field did not restore the fractional default");
        Toggle();
        var restored = buttons.Single(b => Equals(b.Content, 14.5));
        Assert(restored.IsKeyboardFocused && ((FrameworkElement)restored.Template.FindName("SelectedCheck", restored)).IsVisible,
            "14.5 must be checked and focused after restoring it from the list");
        SaveElement(window, screenshots, "settings-size-restored.png", popup);
        foreach (var px in new[] { 13, 24, original })
        {
            Choose(px);
            CheckArrow(px);
            if (px != original) Toggle();
        }
    }

    private static void ScrollPage(ScrollViewer scroll, Popup popup, string stage)
    {
        var before = scroll.VerticalOffset;
        scroll.ScrollToVerticalOffset(before + 24);
        Drain();
        WaitUntil(() => scroll.VerticalOffset > before, () => $"{stage}: outer page failed to scroll from {before}");
        WaitForDismissal(popup, $"{stage}: outer page scrolled");
    }

    private static void WheelOverField(UIElement field, Popup popup, ScrollViewer scroll)
    {
        var before = scroll.VerticalOffset;
        field.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
            { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        Drain();
        WaitUntil(() => scroll.VerticalOffset < before, () => $"wheel on field did not scroll page from {before}");
        WaitForDismissal(popup, "wheel over field");
    }

    private static void CheckFontFilter(AllSettingsWindow window, Window main, ItemsControl fonts, string? screenshots)
    {
        var outside = (TextBox)window.FindName("SettingsSearchBox");
        var scroll = (ScrollViewer)window.FindName("ContentScroll");
        foreach (var picker in Descendants<ComboBox>(fonts).Take(2))
        {
            var dropdown = (IExpandCollapseProvider)new ComboBoxAutomationPeer(picker).GetPattern(PatternInterface.ExpandCollapse)!;
            var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
            var original = picker.SelectedItem;
            var total = picker.Items.Count;
            var clock = new System.Diagnostics.Stopwatch();
            var closedHeight = 0d;
            var closedOrigin = new Point();
            void Open()
            {
                closedHeight = picker.ActualHeight;
                closedOrigin = picker.PointToScreen(new Point());
                clock.Restart();
                dropdown.Expand();
            }

            Assert(Descendants<TextBlock>(picker).Any(text => text.Name == "FontPickerIcon" && text.IsVisible),
                "font picker needs a visible leading font icon");
            OpenPicker(picker, popup, Open, $"{picker.Name} first open");
            // The inline search template is created on first expansion.
            var search = Descendants<TextBox>(picker).Single(box => box.Name == "FontSearchBox");
            var popupFrame = (Border)popup.Child;
            var results = (ScrollViewer)picker.Template.FindName("DropScroll", picker);
            bool Visible(string name) => Descendants<ComboBoxItem>(popupFrame).Any(r => r.IsVisible && Equals(r.Content, name));
            string State() => $"active={window.IsActive}, {PopupState(popup)}, rows={picker.Items.Count}/{total}, " +
                $"searchLength={search.Text.Length}, selected={picker.SelectedIndex}, scroll={results.VerticalOffset}/{results.ScrollableHeight}";

            void WaitForList(string stage)
            {
                WaitUntil(() => !popup.IsOpen || search.IsKeyboardFocused,
                    () => $"{picker.Name} {stage}: search did not receive focus ({State()})");
                Assert(popup.IsOpen, $"{picker.Name} {stage}: dismissed before search focus ({State()})");
                WaitUntil(() => !popup.IsOpen || picker.Items.Count == total && Visible(""),
                    () => $"{picker.Name} {stage}: unfiltered list did not render ({State()})");
                Assert(popup.IsOpen, $"{picker.Name} {stage}: dismissed before list rendering ({State()})");
                Assert(search.Text.Length == 0 && Equals(picker.SelectedItem, original),
                    $"{picker.Name} {stage}: search or selection was not restored ({State()})");
            }

            double Expand(string stage)
            {
                OpenPicker(picker, popup, Open, $"{picker.Name} {stage}");
                WaitForList(stage);
                return clock.Elapsed.TotalMilliseconds;
            }

            WaitForList("first open");
            var first = clock.Elapsed.TotalMilliseconds;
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
            var entries = Descendants<ComboBoxItem>(popup.Child).ToArray();
            var system = entries.Single(row => Equals(row.Content, string.Empty));
            var option = entries.First(row => row.Content is string { Length: > 0 });
            Assert(picker.Cursor == Cursors.Arrow && search.Cursor == Cursors.IBeam && option.Cursor == Cursors.Hand,
                "font dropdown cursor should distinguish the panel, search input and rows");
            Assert(search.IsVisible && system.IsVisible
                && ((FrameworkElement)system.Template.FindName("SelectedCheck", system)).IsVisible,
                "font dropdown lost the inline search, default option or selected check");

            Assert(search.IsKeyboardFocused, "font search failed to take keyboard focus");
            SaveElement(window, screenshots, $"settings-{picker.Name}.png", popup);
            var placeholder = Descendants<TextBlock>(picker).Single(t => t.Name == "Placeholder");
            var caretX = search.TranslatePoint(search.GetRectFromCharacterIndex(0).TopLeft, picker).X;
            Assert(Math.Abs(caretX - placeholder.TranslatePoint(new Point(), picker).X) <= 0.5,
                $"search caret did not line up with placeholder for {picker.Name}");
            var optionName = (string)option.Content;
            var names = Descendants<TextBlock>(popupFrame).Where(t => t.Name == "FamilyName" && t.Text.Length > 0);
            Assert(names.Any(t => t.Text == optionName) && names.Where(t => t.Text != Loc.T("Settings.FontSystemDefault"))
                .All(t => t.FontFamily.Source == t.Text ||
                    new Typeface(t.Text).TryGetGlyphTypeface(out var glyphs) && glyphs.Symbol && t.FontFamily == t.FindResource("Font.Ui")) && !Descendants<TextBlock>(popupFrame).Any(t => t.Text == "Aa 123"),
                "font names must render their own family without a separate sample column");
            Assert(entries.Length < picker.Items.Count || picker.Items.Count < 20, "dropdown realized every installed font");
            var last = (string)picker.Items[^1];
            search.Text = optionName.ToUpperInvariant();
            Drain();
            Assert(popup.IsOpen, $"{picker.Name}: dismissed during search ({State()})");
            Assert(Equals(picker.SelectedItem, original), $"{picker.Name}: search cleared selection ({State()})");
            WaitUntil(() => !popup.IsOpen || Visible(optionName) && !Visible(""),
                () => $"{picker.Name}: live filter rows did not update ({State()})");
            Assert(popup.IsOpen, $"{picker.Name}: dismissed during filter layout ({State()})");
            search.Text = last;
            Drain();
            WaitUntil(() => !popup.IsOpen || Visible(last) && !Visible(""),
                () => $"{picker.Name}: filter did not realize the last font ({State()})");
            Assert(popup.IsOpen, $"{picker.Name}: dismissed while finding the last font ({State()})");
            Assert(Equals(picker.SelectedItem, original), "filtering changed the original selection");
            search.Text = "no_font_matches_012345";
            Drain();
            WaitUntil(() => !popup.IsOpen || !Descendants<ComboBoxItem>(popupFrame).Any(row => row.IsVisible),
                () => $"{picker.Name}: unmatched query left visible rows ({State()})");
            Assert(popup.IsOpen, $"{picker.Name}: dismissed on empty results ({State()})");
            Assert(search.IsVisible && Equals(picker.SelectedItem, original),
                "font search with no matches should leave the search box and current selection intact");
            dropdown.Collapse();
            Drain();
            WaitForDismissal(popup, $"{picker.Name} no matches");
            var repeat = Expand("reopen after no matches");
            Console.WriteLine($"{picker.Name}: first={first:F1}ms repeat={repeat:F1}ms rows={entries.Length}/{total}, caret={search.GetRectFromCharacterIndex(0).X:F2}");
            FocusField(outside, $"{picker.Name} leaving search");
            WaitForDismissal(popup, $"{picker.Name} lost focus");
            Expand("reopen after focus loss");

            // ScrollToBottom posts a command. Distinguish dismissal, scrolling and virtualized row realization.
            WaitUntil(() => !popup.IsOpen || total <= entries.Length || results.ScrollableHeight > 0,
                () => $"{picker.Name}: virtualized list has no scroll extent ({State()})");
            Assert(popup.IsOpen, $"{picker.Name}: closed before scrolling ({State()})");
            var before = results.VerticalOffset;
            results.ScrollToBottom();
            Drain();
            WaitUntil(() => !popup.IsOpen || results.VerticalOffset >= results.ScrollableHeight,
                () => $"{picker.Name}: did not reach the bottom ({State()})");
            Assert(popup.IsOpen, $"{picker.Name}: popup closed during list scroll ({State()})");
            Assert(total <= entries.Length || results.VerticalOffset > before,
                $"{picker.Name}: list did not move ({State()})");
            bool LastRowInView()
            {
                if (picker.ItemContainerGenerator.ContainerFromIndex(total - 1) is not ComboBoxItem { IsVisible: true } row
                    || !Equals(row.Content, last)) return false;
                var y = row.TranslatePoint(new Point(), results).Y;
                return y < results.ActualHeight && y + row.ActualHeight > 0;
            }
            WaitUntil(() => !popup.IsOpen || LastRowInView(), () => $"{picker.Name}: last row outside viewport ({State()})");
            Assert(popup.IsOpen, $"{picker.Name}: popup closed before last row rendered ({State()})");
            Assert(LastRowInView(), $"{picker.Name}: last font not visible at bottom ({State()})");
            ScrollPage(scroll, popup, picker.Name);

            Expand("before wheel");
            WheelOverField(picker, popup, scroll);
            Expand("before keyboard selection");
            CheckFontKeyboardSelection(picker, popup, search, optionName);
            picker.SetCurrentValue(Selector.SelectedItemProperty, original);
            Drain();
            Expand("before rapid reopen");
            search.Text = "no_font_matches_012345";
            dropdown.Collapse();
            dropdown.Expand();
            Drain();
            WaitForPanel(popup, $"{picker.Name} rapid reopen");
            WaitForList("rapid reopen");
            CheckDeactivation(window, main, popup, picker.Name);
        }
    }

    private static void CheckFontKeyboardSelection(ComboBox picker, Popup popup, TextBox search, string expected)
    {
        var font = (FontPreference)picker.DataContext;
        var trace = new List<string>();
        static string Name(object? item) => item switch { "" => "<system>", string name => name, _ => "<none>" };
        string Applied() => picker.Name == "ChineseFamilyPicker" ? font.ChineseFamily : font.Family;
        string Selection() => $"selected={Name(picker.SelectedItem)}@{picker.SelectedIndex}, applied={Name(Applied())}";
        string State() => $"{PopupState(popup)}, searchFocus={search.IsKeyboardFocused}, {Selection()}";
        void Changed(object sender, SelectionChangedEventArgs args) =>
            trace.Add($"SelectionChanged(open={popup.IsOpen}, {Selection()})");
        void Closed(object? sender, EventArgs args) => trace.Add($"DropDownClosed({Selection()})");
        void SendKey(Key key)
        {
            var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(search)!, 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = search };
            InputManager.Current.ProcessInput(input);
            trace.Add($"{key} handled={input.Handled}");
            Drain();
        }

        // Capture the filtered value before closing resets the view and reindexes the selection.
        picker.SelectionChanged += Changed;
        picker.DropDownClosed += Closed;
        try
        {
            search.Text = expected;
            Drain();
            trace.Add($"before Down({State()})");
            Assert(popup.IsOpen && search.IsKeyboardFocused, "search lost focus or closed before Down");
            SendKey(Key.Down);
            var candidates = Descendants<ComboBoxItem>(popup.Child).Where(ComboBoxFilter.GetIsCandidate)
                .Select(row => $"{Name(row.Content)}@{picker.ItemContainerGenerator.IndexFromContainer(row)} visible={row.IsVisible}");
            trace.Add($"after Down(candidate=[{string.Join(", ", candidates)}], {State()})");
            Assert(popup.IsOpen && search.IsKeyboardFocused, "search lost focus or closed before Enter");
            SendKey(Key.Enter);
            WaitForDismissal(popup, $"{picker.Name} keyboard selection");
            Assert(Equals(picker.SelectedItem, expected) && Applied() == expected,
                "keyboard selection ignored the filtered result");
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException)
        {
            throw new InvalidOperationException($"SettingsUsabilityChecks: {picker.Name} expected={expected}: " +
                $"{error.Message} | {string.Join(" | ", trace)} | final({State()})", error);
        }
        finally
        {
            picker.SelectionChanged -= Changed;
            picker.DropDownClosed -= Closed;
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
                && selected.Background == current.FindResource("Brush.AccentSoft")
                && current.Foreground == current.FindResource("Brush.AccentStrong"),
                $"selected and hovered rows need distinct fills and a 4 DIP gap, measured {gap:F1}");
            Assert(next.InputHitTest(new Point(8, 1)) != null
                && current.InputHitTest(new Point(8, current.ActualHeight - 1)) != null,
                "recessing the visual must not introduce dead hit areas");
            SaveElement(window, screenshots, name);
        }
        finally { next.SetValue(hover, previous); }
    }

    private static void CheckSubtree(AllSettingsWindow window, SettingsNavGroup group, RadioButton first, RadioButton last, string? screenshots)
    {
        var guide = (Border)group.Template.FindName("Guide", group);
        var header = (ToggleButton)group.Template.FindName("HeaderSite", group);
        var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(header).GetPattern(PatternInterface.Toggle)!;
        var chevron = (HubIcon)header.Template.FindName("Chevron", header);
        var rail = (Border)window.FindName("NavRail");
        var filter = (TextBox)window.FindName("SettingsSearchBox");
        void CheckBounds(RadioButton top, RadioButton bottom)
        {
            var a = (Border)top.Template.FindName("Frame", top);
            var b = (Border)bottom.Template.FindName("Frame", bottom);
            Assert(guide.IsVisible && guide.ActualHeight > 0 && !guide.IsHitTestVisible
                && guide.TranslatePoint(default, a).Y >= 0
                && guide.TranslatePoint(new Point(0, guide.ActualHeight), b).Y <= b.ActualHeight,
                "the tree guide must end inside the first and last visible row highlights");
        }

        first.IsChecked = true;
        Drain();
        CheckBounds(first, last);
        SaveElement(rail, screenshots, "nav-mcp.png");
        last.IsChecked = true;
        Drain();
        CheckBounds(first, last);
        SaveElement(rail, screenshots, "nav-skill.png");
        toggle.Toggle();
        Drain();
        Assert(!guide.IsVisible && !last.IsVisible && chevron.Kind == "ChevronRight"
            && ((FrameworkElement)window.FindName("SkillCard")).IsVisible, "collapse must keep the selected page open");
        SaveElement(rail, screenshots, "nav-collapsed.png");
        filter.SetCurrentValue(TextBox.TextProperty, "Skill");
        Drain();
        Assert(!first.IsVisible && last.IsVisible && !header.IsHitTestVisible, "search must show just the matching child");
        CheckBounds(last, last);
        filter.Clear();
        Drain();
        Assert(!group.IsExpanded && !guide.IsVisible, "clearing the search did not restore collapsed state");
        toggle.Toggle();
        Drain();
        Assert(guide.IsVisible && last.IsChecked == true && chevron.Kind == "ChevronDown", "reopening lost the selected child");
        ((RadioButton)window.FindName("FirstCategory")).IsChecked = true;
        Drain();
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

            // Use the shell's normal font initialization and its real settings window.
            var main = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 1040, Height = 720 };
            main.Show();
            Drain();
            // The unconfigured connection already opens All Settings. A second copy would compete for focus.
            WaitUntil(() => model.IsAllSettingsOpen, () => "startup did not open server settings");
            var window = Application.Current.Windows.OfType<AllSettingsWindow>()
                .Single(w => ReferenceEquals(w.DataContext, model));
            Assert(window.ShowInTaskbar && window.Owner is null, "all settings needs an independent taskbar entry");
            window.Width = 920;
            window.Height = 660;
            model.AllSettings.IsAppearance = true;
            try
            {
                Drain();
                window.UpdateLayout();
                Drain();

                var minimize = (Button)window.Template.FindName("MinimizeButton", window);
                Assert(minimize.IsVisible && minimize.IsEnabled && minimize.ActualWidth > 0
                    && minimize.Command == SystemCommands.MinimizeWindowCommand, "missing minimize action");
                SaveElement(window, screenshots, "settings-window-light.png");
                ((IInvokeProvider)new ButtonAutomationPeer(minimize).GetPattern(PatternInterface.Invoke)!).Invoke();
                WaitUntil(() => window.WindowState == WindowState.Minimized, () => "caption did not minimize settings");
                Assert(main.WindowState != WindowState.Minimized, "settings minimize affected the main window");
                SystemCommands.RestoreWindow(window);
                WaitUntil(() => window.WindowState == WindowState.Normal, () => "system restore failed");
                window.ShowInTaskbar = false;
                Drain();
                Assert(minimize.IsVisible, "hosted settings lost its minimize action");
                ((IInvokeProvider)new ButtonAutomationPeer(minimize).GetPattern(PatternInterface.Invoke)!).Invoke();
                WaitUntil(() => window.WindowState == WindowState.Minimized, () => "hosted settings did not minimize");
                model.OpenAllSettingsCommand.Execute(null);
                WaitUntil(() => window.WindowState == WindowState.Normal, () => "settings entry did not restore the existing window");
                Assert(Application.Current.Windows.OfType<AllSettingsWindow>().Single(w => w.DataContext == model) == window,
                    "opening settings after minimize created a second instance");
                model.AllSettings.IsAppearance = true;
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
                Assert(areaLabels.Length == 3 && cnLabels.Length == 1 && enLabels.Length == 1,
                    $"expected 3 font area headers and one shared pair of Chinese/English column labels (got {areaLabels.Length}/{cnLabels.Length}/{enLabels.Length})");
                for (var i = 0; i < 3; i++)
                {
                    Assert(areaLabels[i].FontSize >= 15.5 && areaLabels[i].FontWeight.ToOpenTypeWeight() >= 600,
                        $"FontCard[{i}] primary title must be >=15.5 SemiBold (got {areaLabels[i].FontSize} {areaLabels[i].FontWeight})");
                    Assert(cnLabels[0].FontSize <= 13.0 && cnLabels[0].FontWeight == FontWeights.Normal
                        && enLabels[0].FontSize <= 13.0 && enLabels[0].FontWeight == FontWeights.Normal,
                        $"FontCard[{i}] sub-labels should stay <=13 Normal");
                    Assert(areaLabels[i].FontSize >= cnLabels[0].FontSize + 2.0,
                        $"FontCard[{i}] size delta between title and sub-item too small ({areaLabels[i].FontSize} vs {cnLabels[0].FontSize})");
                }

                CheckIconRows(window, 4);
                CheckPagePositions(window, model);
                Save(window, screenshots, "settings-icons-appearance-920.png");
                ActivateWindow(window, "before size picker");
                var content = (ScrollViewer)window.FindName("ContentScroll");
                content.ScrollToVerticalOffset(210);
                WaitUntil(() => content.VerticalOffset > 0, () => "font section did not scroll into view");
                Drain();
                CheckSizePicker(window, main, model, fontOptions, screenshots);
                CheckFontFilter(window, main, fontOptions, screenshots);
                var composerToggle = Descendants<CheckBox>(fontOptions).Single(
                    toggle => toggle.Name == "ChatFontComposerToggle" && toggle.IsVisible);
                var fontRow = (Grid)VisualTreeHelper.GetParent(composerToggle);
                var sizeField = fontRow.Children.OfType<FrameworkElement>().Single(field => field.Name == "SizeField");
                var switchGap = composerToggle.TranslatePoint(new Point(), fontRow).Y
                    - sizeField.TranslatePoint(new Point(0, sizeField.ActualHeight), fontRow).Y;
                Assert(switchGap >= 16, $"composer font switch needs space above the row (got {switchGap:F1} DIP)");
                CheckSwitchHitTargets(composerToggle);
                SettingsControlChecks.CheckSwitch(composerToggle);
                CheckSwitchHitTargets((CheckBox)window.FindName("ReducedMotionToggle"));
                CheckInputLayout(window, model, screenshots, narrow: false);
                CheckNavGap(window, screenshots, "settings-light-hover.png");
                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                SaveElement(window, screenshots, "settings-window-dark.png");
                CheckNavGap(window, screenshots, "settings-dark-hover.png");
                var upward = Descendants<ComboBox>(fontOptions).Skip(1).First();
                var results = (Popup)upward.Template.FindName("PART_Popup", upward);
                results.Placement = PlacementMode.Top;
                OpenPicker(upward, results, () => upward.IsDropDownOpen = true, "dark upward");
                CheckOpenPicker(upward, screenshots, "font-drop-above-dark.png");
                Assert(((Border)results.Child).BorderThickness.Bottom == 0, "upward list did not join at its bottom edge");
                upward.IsDropDownOpen = false;
                results.ClearValue(Popup.PlacementProperty);
                Drain();
                model.Settings.Theme = ThemeChoice.Light;
                Drain();

                // 2. Left navigation 1st-level vs 2nd-level hierarchy (size, weight, foreground, and MenuFont sync).
                var navFirst = (RadioButton)window.FindName("FirstCategory");
                var navServer = (RadioButton)window.FindName("ServerCategory");
                var extGroup = (SettingsNavGroup)window.FindName("ExtensionsSubItems");
                var extHeader = (DockPanel)extGroup.Header;
                var extHeaderLabel = extHeader.Children.OfType<TextBlock>().Last();
                var header = (ToggleButton)extGroup.Template.FindName("HeaderSite", extGroup);
                var chevron = (HubIcon)header.Template.FindName("Chevron", header);
                var rightGap = extGroup.ActualWidth - chevron.TranslatePoint(new Point(chevron.ActualWidth, 0), extGroup).X;
                Assert(!extGroup.Focusable && header.Focusable && header.IsTabStop && header.IsChecked == true
                    && chevron.Kind == "ChevronDown" && Math.Abs(rightGap - 7) <= 1
                    && Math.Abs(extGroup.ActualWidth - navFirst.ActualWidth) <= 1,
                    $"expanded header focusable={header.Focusable} tab={header.IsTabStop} checked={header.IsChecked} arrow={chevron.Kind} gap={rightGap:F1}");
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

                CheckSubtree(window, extGroup, navMcp, navSkill, screenshots);

                // Changing MenuFont updates BOTH 1st-level, NavGroupHeader, and 2nd-level proportionally.
                model.Settings.MenuFont.Size = 15;
                Drain();
                Assert(navFirst.FontSize == 15 && extHeaderLabel.FontSize == 15 && navMcp.FontSize == 14,
                    $"MenuFont size did not propagate cleanly (top={navFirst.FontSize}, group={extHeaderLabel.FontSize}, sub={navMcp.FontSize})");
                CheckIconRows(window, 4);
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
                Assert(Descendants<TextBlock>(fontOptions).Count(t => t.Name == "ChineseFontLabel" && t.IsVisible) == 3
                    && Descendants<TextBlock>(fontOptions).Count(t => t.Name == "EnglishFontLabel" && t.IsVisible) == 3,
                    "stacked rows need individual labels for both font selectors");
                var narrowPicker = Descendants<ComboBox>(fontOptions).First();
                scroll.ScrollToVerticalOffset(190);
                Drain();
                var narrowPopup = (Popup)narrowPicker.Template.FindName("PART_Popup", narrowPicker);
                OpenPicker(narrowPicker, narrowPopup, () => narrowPicker.IsDropDownOpen = true, "narrow");
                CheckOpenPicker(narrowPicker, screenshots, "font-drop-narrow.png");
                narrowPicker.IsDropDownOpen = false;
                scroll.ScrollToTop();
                Drain();
                AssertHintsAndTogglesFit(window, hints, toggles, "zh-narrow560");
                CheckIconRows(window, 4);
                Save(window, screenshots, "usability-appearance-zh-narrow560.png");
                model.Settings.MenuFont.Size = 18;
                Drain();
                CheckIconRows(window, 4);
                Save(window, screenshots, "settings-icons-appearance-560-large.png");
                model.Settings.MenuFont.Size = 13;
                Drain();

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
                CheckIconRows(window, 4);
                Save(window, screenshots, "usability-appearance-en-narrow560.png");

                window.Width = 920;
                window.UpdateLayout();
                Drain();
                Save(window, screenshots, "usability-appearance-en-light.png");
                model.AllSettings.Category = SettingsCategory.Update;
                Drain();
                CheckIconRows(window, 1);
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
                var manage = (Button)window.FindName("ManageDevices");
                Assert(!manage.IsEnabled, "Device management must not open before enrollment.");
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
                CheckIconRows(window, 2);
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
                CheckIconRows(window, 2);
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
                CheckIconRows(window, 2);
                Save(window, screenshots, "server-connected-en-narrow560.png");
                Assert(Equals(manage.Content, Loc.T("Devices.Title")), "Device management label did not switch language.");
                Invoke(manage);
                var linked = PopupSurface.Find<LinkedDevicesPopup>(window) ??
                    throw new InvalidOperationException("Device management did not open.");
                WaitUntil(() => linked.WifiSection.IsVisible && linked.Empty.IsVisible);
                Assert(!linked.AddDevice.IsEnabled && !linked.AddDevice.IsVisible && !linked.StopWifi.IsVisible &&
                    linked.Code.Source is null && linked.ActualWidth <= window.ActualWidth && connection.Wifi.Address is null,
                    "Opening the loopback dialog must not start Wi-Fi or issue an unreachable QR code.");
                if (linked.WifiSetup.IsVisible)
                {
                    Assert(linked.WifiAddresses.SelectedItem is string ip && WifiBridge.IsPrivateIPv4(ip) &&
                        linked.TrustNetwork.IsChecked == false && !linked.StartWifi.IsEnabled,
                        "Wi-Fi needs a private address and explicit trust before starting.");
                    linked.TrustNetwork.IsChecked = true;
                    Drain();
                    Assert(linked.StartWifi.IsEnabled && connection.Wifi.Address is null && !linked.AddDevice.IsEnabled,
                        "Confirming trust must only enable the start action.");
                    linked.TrustNetwork.IsChecked = false;
                    // Do not capture an actual interface address in the synthetic screenshot.
                    linked.WifiAddresses.ItemsSource = new[] { "192.168.1.2" };
                    linked.WifiAddresses.SelectedIndex = 0;
                    Drain();
                }
                else
                    Assert(linked.Notice.Text == Loc.T("Devices.Local") && !linked.StartWifi.IsVisible,
                        "Unavailable network must not offer a Wi-Fi listener.");
                Save(window, screenshots, "linked-devices-local-narrow.png");
                linked.Close();
                Drain();
                Assert(PopupSurface.Find<LinkedDevicesPopup>(window) is null, "Device management did not close.");
                DevicePairingChecks.Run(window, model.AllSettings.Server, Invoke, ready => WaitUntil(ready), name => Save(window, screenshots, name));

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
                CheckIconRows(window, model.AllSettings.ShowsDecisionServerProxy ? 2 : 1);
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

    private static void WaitUntil(Func<bool> predicate, Func<string>? failure = null, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("SettingsUsabilityChecks: " + (failure?.Invoke() ?? "timed out waiting for async UI state"));
            }

            Drain();
            Thread.Sleep(10);
        }
    }

    private static void Save(Window window, string? folder, string name) =>
        SaveElement((FrameworkElement)window.Content, folder, name);

    internal static void SaveElement(FrameworkElement content, string? folder, string name, Popup? popup = null)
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
        if (popup?.Child is FrameworkElement panel)
        {
            WaitForPanel(popup, name);
            // A popup belongs to another HWND. Composite only our two visuals at their actual screen offset.
            var origin = content.PointFromScreen(panel.PointToScreen(new Point()));
            var layer = new DrawingVisual();
            using (var drawing = layer.RenderOpen())
                drawing.DrawRectangle(new VisualBrush(panel), null, new Rect(origin, panel.RenderSize));
            bitmap.Render(layer);
        }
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
