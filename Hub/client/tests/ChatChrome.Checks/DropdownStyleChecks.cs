using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Checks the actual dropdown entries under All Settings → Chat input (聊天输入), shared dropdown
/// styles and the independent browser-preview picker: only enabled option rows expose the hand
/// cursor and row hover fill; the popup panel, gaps and scrollbar stay neutral; selection,
/// search input and keyboard selection keep working.
/// Opt-in via --dropdown-style-only because pointer hover/click uses CheckMouse on an interactive desktop.
/// </summary>
internal static class DropdownStyleChecks
{
    private static readonly DependencyPropertyKey HighlightedKey = (DependencyPropertyKey)typeof(ComboBoxItem)
        .GetField("IsHighlightedPropertyKey", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(null)!;

    public static void Run(string? screenshots)
    {
        CheckChatInputSettingsDropdown(screenshots);
        CheckSharedComboBoxStates(screenshots);
        CheckSearchableComboBox(screenshots);
        CheckEditableComboBox();
        CheckPreviewPickerStyle(screenshots);
        Console.WriteLine("PASS: dropdown cursors/hover stay on enabled rows only; search, selection marks, keyboard navigation and click selection remain");
    }

    private static void CheckChatInputSettingsDropdown(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open(1200, 860, ThemeChoice.Light, railExpanded: false);
        fixture.Shell.Settings.AttachLongPastes = true;
        fixture.Shell.AllSettings.Category = SettingsCategory.Input;
        var window = new AllSettingsWindow(fixture.Shell, _ => { })
        {
            Width = 920,
            Height = 660,
            ShowInTaskbar = false,
            Topmost = true
        };
        window.Show();
        try
        {
            window.Activate();
            Drain();
            var box = (ComboBox)window.FindName("PasteCharacterLimit");
            WaitFor(() => box.IsVisible && box.IsEnabled && box.ActualWidth > 0, "settings input character dropdown");
            OpenCombo(box);
            var popup = (Popup)box.Template.FindName("PART_Popup", box);
            var panel = (FrameworkElement)popup.Child;
            try
            {
                Assert(box.Cursor == Cursors.Arrow, "open settings input dropdown still exposes a hand cursor on its field");
                Assert(panel.Cursor != Cursors.Hand, "settings input dropdown panel inherited the hand cursor");
                var rows = VisibleRows(panel);
                Assert(rows.Length >= 2, "settings input dropdown did not realize its options");

                CheckItemCursor(rows[0], Cursors.Hand, "settings input option");
                CheckPanelPoint(panel, new Point(1, panel.ActualHeight / 2), "settings input panel padding");
                CheckGap(panel, rows, "settings input option gap");

                var enabled = rows[0];
                CheckHoverFill(enabled, true, "settings input enabled row");

                SaveElement(panel, screenshots, "dropdown-settings-input.png");
                var original = box.SelectedItem;
                var target = rows.First(row => row.IsEnabled && !Equals(row.Content, original));
                var expected = target.Content;
                HoverAndClick(target, "settings input option");
                Assert(!box.IsDropDownOpen && Equals(box.SelectedItem, expected),
                    $"settings input dropdown selection did not commit and close (open={box.IsDropDownOpen}, selected={box.SelectedItem}, expected={expected})");
            }
            finally { box.IsDropDownOpen = false; Drain(); }
            Assert(box.Cursor == Cursors.Hand, "closed settings input dropdown lost its hand cursor on the field");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckSharedComboBoxStates(string? screenshots)
    {
        var options = Enumerable.Range(0, 16)
            .Select(index => new Option(index == 1 ? "不可选" : $"选项 {index}", index != 1))
            .ToArray();
        var itemStyle = new Style(typeof(ComboBoxItem), (Style)Application.Current.FindResource("Secondary.ComboBoxItem"));
        itemStyle.Setters.Add(new Setter(UIElement.IsEnabledProperty, new Binding(nameof(Option.Enabled))));
        var box = new ComboBox
        {
            Style = (Style)Application.Current.FindResource("Secondary.ComboBox"),
            ItemsSource = options,
            DisplayMemberPath = nameof(Option.Label),
            SelectedIndex = 0,
            MaxDropDownHeight = 126,
            ItemContainerStyle = itemStyle,
            Width = 230,
            Margin = new Thickness(20)
        };
        var window = ShowInWindow(box, 300, 220);
        try
        {
            OpenCombo(box);
            var popup = (Popup)box.Template.FindName("PART_Popup", box);
            var panel = (FrameworkElement)popup.Child;
            try
            {
                Assert(box.Cursor == Cursors.Arrow, "open shared dropdown field kept the hand cursor");
                var enabledRow = (ComboBoxItem)box.ItemContainerGenerator.ContainerFromIndex(2);
                var disabledRow = (ComboBoxItem)box.ItemContainerGenerator.ContainerFromIndex(1);
                WaitFor(() => enabledRow is { IsVisible: true } && disabledRow is { IsVisible: true }, "shared dropdown rows");
                CheckItemCursor(enabledRow, Cursors.Hand, "shared enabled option");
                CheckItemCursor(disabledRow, Cursors.Arrow, "shared disabled option");
                CheckHoverFill(enabledRow, true, "shared enabled row");
                CheckHoverFill(disabledRow, false, "shared disabled row");
                CheckPanelPoint(panel, new Point(panel.ActualWidth / 2, panel.ActualHeight - 1), "shared panel padding");
                CheckGap(panel, VisibleRows(panel), "shared option gap");

                var scrollBar = Descendants<ScrollBar>(panel).FirstOrDefault(bar => bar.IsVisible);
                Assert(scrollBar is not null, "shared dropdown should show a vertical scrollbar for overflow rows");
                var scrollHit = panel.InputHitTest(scrollBar!.TranslatePoint(new Point(scrollBar.ActualWidth / 2, scrollBar.ActualHeight / 2), panel)) as DependencyObject;
                Assert(scrollHit is not null && (scrollHit == scrollBar || scrollBar.IsAncestorOf(scrollHit)),
                    "shared dropdown scrollbar hit area is obscured by option rows");
                Assert(EffectiveCursor(scrollHit) != Cursors.Hand, "shared dropdown scrollbar inherited the hand cursor");

                SaveElement(panel, screenshots, "dropdown-shared-scroll.png");
                var selectedExpected = (Option)enabledRow.Content;
                HoverAndClick(enabledRow, "shared option");
                Assert(!box.IsDropDownOpen && Equals(box.SelectedItem, selectedExpected),
                    "shared dropdown row selection did not update and close the value");
            }
            finally { box.IsDropDownOpen = false; Drain(); }
            Assert(box.Cursor == Cursors.Hand, "closed shared dropdown field lost its hand cursor");
            box.IsEnabled = false;
            Drain();
            Assert(box.Cursor == Cursors.Arrow, "disabled shared dropdown field kept the hand cursor");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckSearchableComboBox(string? screenshots)
    {
        var choices = new[] { "默认", "中文简体", "中文繁体", "English" }
            .Concat(Enumerable.Range(0, 14).Select(index => $"候选 {index:00}"))
            .ToArray();
        var box = new ComboBox
        {
            Name = "SearchableChoice",
            Style = (Style)Application.Current.FindResource("Searchable.ComboBox"),
            ItemsSource = choices,
            SelectedItem = "中文简体",
            Width = 240,
            Margin = new Thickness(20)
        };
        ComboBoxFilter.SetSearchHint(box, "搜索");
        var window = ShowInWindow(box, 320, 220);
        try
        {
            OpenCombo(box);
            var popup = (Popup)box.Template.FindName("PART_Popup", box);
            var panel = (FrameworkElement)popup.Child;
            WaitFor(() => Descendants<TextBox>(box).Any(field => field.Name == "FontSearchBox" && field.IsKeyboardFocused),
                "searchable dropdown search focus");
            var search = Descendants<TextBox>(box).Single(field => field.Name == "FontSearchBox");
            var rows = VisibleRows(panel);
            Assert(search.IsVisible && search.Cursor == Cursors.IBeam, "searchable dropdown search field cursor is not I-beam");
            Assert(box.Cursor == Cursors.Arrow && panel.Cursor != Cursors.Hand, "searchable dropdown panel kept the hand cursor");
            var selectedRow = rows.Single(row => Equals(row.Content, "中文简体"));
            Assert(((FrameworkElement)selectedRow.Template.FindName("SelectedCheck", selectedRow)).IsVisible,
                "searchable dropdown lost the selected check mark");
            Assert(Equals(selectedRow.FindResource("Brush.AccentSoft"), ((Border)selectedRow.Template.FindName("Row", selectedRow)).Background),
                "searchable dropdown lost the selected row fill");
            CheckItemCursor(rows.First(row => row.IsEnabled && row != selectedRow), Cursors.Hand, "searchable enabled option");
            CheckPanelPoint(panel, new Point(panel.ActualWidth / 2, panel.ActualHeight - 1), "searchable panel padding");

            search.Text = "English";
            Drain();
            WaitFor(() => VisibleRows(panel).Any(row => Equals(row.Content, "English")), "searchable filter result");
            var filtered = VisibleRows(panel);
            Assert(filtered.Where(row => !row.IsSelected).All(row => Equals(row.Content, "English"))
                && ComboBoxFilter.GetHideSelection(box)
                && Equals(box.SelectedItem, "中文简体") && popup.IsOpen,
                "searchable filter changed the selection, closed the popup or kept unrelated rows "
                + $"(visible=[{string.Join(",", filtered.Select(row => row.Content))}], hide={ComboBoxFilter.GetHideSelection(box)}, "
                + $"selected={box.SelectedItem}, open={popup.IsOpen})");
            PressKey(search, Key.Down);
            var candidateRow = VisibleRows(panel).Single(row => Equals(row.Content, "English"));
            Assert(ComboBoxFilter.GetIsCandidate(candidateRow), "searchable keyboard navigation did not mark the candidate");
            PressKey(search, Key.Enter);
            WaitFor(() => !box.IsDropDownOpen, "searchable keyboard selection close");
            Assert(Equals(box.SelectedItem, "English"), "searchable keyboard navigation did not commit the filtered option");

            OpenCombo(box);
            rows = VisibleRows((FrameworkElement)((Popup)box.Template.FindName("PART_Popup", box)).Child);
            selectedRow = rows.Single(row => Equals(row.Content, "English"));
            Assert(((FrameworkElement)selectedRow.Template.FindName("SelectedCheck", selectedRow)).IsVisible,
                "searchable selected check did not follow keyboard selection");
            SaveElement((FrameworkElement)((Popup)box.Template.FindName("PART_Popup", box)).Child, screenshots, "dropdown-searchable.png");
            ComboBoxItem? other = null;
            WaitFor(() => (other = VisibleRows(panel).FirstOrDefault(row => row.IsEnabled && !row.IsSelected
                    && Equals(row.Content, "候选 00"))) is not null, "searchable row for pointer selection");
            HoverAndClick(other!, "searchable option");
            Assert(!box.IsDropDownOpen && Equals(box.SelectedItem, "候选 00"),
                "searchable row selection did not commit and close");
        }
        finally
        {
            box.IsDropDownOpen = false;
            window.Close();
            Drain();
        }
    }

    private static void CheckEditableComboBox()
    {
        var box = new ComboBox
        {
            Style = (Style)Application.Current.FindResource("Secondary.EditableComboBox"),
            DisplayMemberPath = "Label",
            ItemsSource = Enumerable.Range(0, 12).Select(index => new Option($"建议 {index:00}", true)).ToArray(),
            IsDropDownOpen = false,
            Width = 230,
            Margin = new Thickness(20),
            MaxDropDownHeight = 120
        };
        var window = ShowInWindow(box, 300, 220);
        try
        {
            OpenCombo(box);
            var popup = (Popup)box.Template.FindName("PART_Popup", box);
            var panel = (FrameworkElement)popup.Child;
            try
            {
                var editor = (TextBox)box.Template.FindName("PART_EditableTextBox", box);
                Assert(editor.Cursor == Cursors.IBeam, "editable dropdown text input lost its I-beam cursor");
                Assert(panel.Cursor != Cursors.Hand, "editable dropdown panel inherited the hand cursor");
                var row = VisibleRows(panel).First(item => item.IsEnabled);
                CheckItemCursor(row, Cursors.Hand, "editable suggestion row");
                CheckPanelPoint(panel, new Point(1, panel.ActualHeight / 2), "editable panel padding");
                var scrollBar = Descendants<ScrollBar>(panel).FirstOrDefault(bar => bar.IsVisible);
                if (scrollBar is not null)
                {
                    var hit = panel.InputHitTest(scrollBar.TranslatePoint(new Point(scrollBar.ActualWidth / 2, scrollBar.ActualHeight / 2), panel)) as DependencyObject;
                    Assert(hit is not null && EffectiveCursor(hit) != Cursors.Hand, "editable dropdown scrollbar inherited the hand cursor");
                }
            }
            finally { box.IsDropDownOpen = false; Drain(); }
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckPreviewPickerStyle(string? screenshots)
    {
        var branchId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var rows = Enumerable.Range(0, 14).Select(index => new BrowserPreviewView
        {
            Kind = "browser",
            PreviewId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            AgentId = Guid.NewGuid(),
            AgentName = "合成好友",
            BranchId = branchId,
            Sequence = index + 1,
            Title = $"页面 {index:00}",
            Entry = "index.html",
            Action = "open",
            Width = 640,
            Height = 400,
            UpdatedAt = DateTimeOffset.UtcNow
        }).ToArray();
        var source = new SyntheticPreviewSource(rows);
        var window = BrowserPreviewWindow.OpenWithSource(source, projectId, branchId, "合成会话", autoPoll: false);
        try
        {
            window.ShowInTaskbar = false;
            var picker = (ComboBox)window.FindName("PreviewPicker");
            WaitFor(() => picker.Items.Count == rows.Length && picker.IsEnabled, "browser preview picker items");
            picker.MaxDropDownHeight = 126;
            OpenCombo(picker);
            var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
            var panel = (FrameworkElement)popup.Child;
            try
            {
                Assert(picker.Cursor == Cursors.Arrow && panel.Cursor != Cursors.Hand,
                    "browser preview dropdown inherited a hand cursor on its field or panel");
                var enabledRow = VisibleRows(panel).First(row => row.IsEnabled);
                CheckItemCursor(enabledRow, Cursors.Hand, "browser preview option");
                CheckHoverFill(enabledRow, true, "browser preview row");
                CheckPanelPoint(panel, new Point(1, panel.ActualHeight / 2), "browser preview panel padding");
                CheckGap(panel, VisibleRows(panel), "browser preview option gap");
                var scrollBar = Descendants<ScrollBar>(panel).FirstOrDefault(bar => bar.IsVisible);
                Assert(scrollBar is not null, "browser preview dropdown should show its scrollbar");
                var hit = panel.InputHitTest(scrollBar!.TranslatePoint(new Point(scrollBar.ActualWidth / 2, scrollBar.ActualHeight / 2), panel)) as DependencyObject;
                Assert(hit is not null && EffectiveCursor(hit) != Cursors.Hand,
                    "browser preview scrollbar inherited the hand cursor");
                SaveElement(panel, screenshots, "dropdown-preview-picker.png");
            }
            finally { picker.IsDropDownOpen = false; Drain(); }
            Assert(picker.Cursor == Cursors.Hand, "closed browser preview dropdown lost its hand cursor on the field");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckItemCursor(ComboBoxItem item, Cursor expected, string stage)
    {
        var row = (Border)item.Template.FindName("Row", item);
        var point = row.TranslatePoint(new Point(row.ActualWidth / 2, row.ActualHeight / 2), item);
        var hit = item.InputHitTest(point) as DependencyObject;
        var cursor = EffectiveCursor(hit ?? item);
        Assert(cursor == expected, $"{stage}: expected {expected} cursor, got {cursor}");
        Assert(item.Cursor == expected, $"{stage}: item cursor state is {item.Cursor} instead of {expected}");
    }

    private static void CheckHoverFill(ComboBoxItem item, bool enabled, string stage)
    {
        var row = (Border)item.Template.FindName("Row", item);
        var hover = item.FindResource("Brush.Hover");
        var normal = item.FindResource("Brush.Surface.Card");
        Assert(Equals(row.Background, item.IsSelected ? item.FindResource("Brush.AccentSoft") : normal),
            $"{stage}: unexpected initial row fill");
        item.SetValue(HighlightedKey, true);
        Drain();
        try
        {
            var expected = enabled
                ? (item.IsSelected ? item.FindResource("Brush.AccentSoft") : hover)
                : (item.IsSelected ? item.FindResource("Brush.AccentSoft") : normal);
            Assert(Equals(row.Background, expected),
                $"{stage}: highlighted={(enabled)} row fill was {row.Background} instead of {expected}");
        }
        finally
        {
            item.SetValue(HighlightedKey, false);
            Drain();
        }
    }

    private static void CheckPanelPoint(FrameworkElement panel, Point point, string stage)
    {
        var hit = panel.InputHitTest(point) as DependencyObject;
        Assert(hit is not null, $"{stage}: no hit target");
        var insideRow = AncestorOrSelf<ComboBoxItem>(hit) is not null;
        Assert(!insideRow, $"{stage}: panel point hit an option row");
        Assert(EffectiveCursor(hit) != Cursors.Hand, $"{stage}: inherited the hand cursor");
    }

    private static void CheckGap(FrameworkElement panel, ComboBoxItem[] rows, string stage)
    {
        if (rows.Length < 2) return;
        var first = rows[0];
        var second = rows[1];
        var firstBottom = first.TranslatePoint(new Point(first.ActualWidth / 2, first.ActualHeight), panel).Y;
        var secondTop = second.TranslatePoint(new Point(second.ActualWidth / 2, 0), panel).Y;
        var point = new Point(first.TranslatePoint(new Point(first.ActualWidth / 2, 0), panel).X, (firstBottom + secondTop) / 2);
        var hit = panel.InputHitTest(point) as DependencyObject;
        Assert(hit is not null && AncestorOrSelf<ComboBoxItem>(hit) is null,
            $"{stage}: option gap falls into a row hit area");
        Assert(EffectiveCursor(hit) != Cursors.Hand, $"{stage}: inherited the hand cursor");
    }

    private static void HoverAndClick(ComboBoxItem item, string stage)
    {
        var row = (Border)item.Template.FindName("Row", item);
        using var mouse = new CheckMouse();
        mouse.Move(item);
        Drain();
        WaitFor(() => Equals(row.Background, item.FindResource("Brush.Hover")),
            $"{stage} hover fill");
        mouse.Click(item);
        Drain();
    }

    private static Cursor EffectiveCursor(DependencyObject? hit)
    {
        for (var node = hit; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { Cursor: { } cursor }) return cursor;
        }
        return Cursors.Arrow;
    }

    private static T? AncestorOrSelf<T>(DependencyObject? node) where T : DependencyObject
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match) return match;
        }
        return null;
    }

    private static ComboBoxItem[] VisibleRows(DependencyObject root) =>
        Descendants<ComboBoxItem>(root).Where(row => row.IsVisible).ToArray();

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static Window ShowInWindow(FrameworkElement content, double width, double height)
    {
        var window = new Window
        {
            Width = width,
            Height = height,
            ShowInTaskbar = false,
            Topmost = true,
            Content = content
        };
        window.Show();
        window.Activate();
        Drain();
        WaitFor(() => window.IsActive, "test window active");
        return window;
    }

    private static void OpenCombo(ComboBox box)
    {
        box.BringIntoView();
        Drain();
        box.Focus();
        box.IsDropDownOpen = true;
        Drain();
        var popup = (Popup)box.Template.FindName("PART_Popup", box);
        WaitFor(() => box.IsDropDownOpen && popup.IsOpen && popup.Child is FrameworkElement panel
            && PresentationSource.FromVisual(panel) is not null && panel.IsVisible
            && panel.ActualWidth > 0 && panel.ActualHeight > 0, $"{box.Name} popup open");
    }

    private static void PressKey(UIElement source, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
            Source = source
        };
        InputManager.Current.ProcessInput(args);
        Drain();
    }

    private static void SaveElement(FrameworkElement element, string? screenshots, string name)
    {
        if (screenshots is null) return;
        Directory.CreateDirectory(screenshots);
        element.UpdateLayout();
        Drain();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(screenshots, name));
        encoder.Save(stream);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitFor(Func<bool> condition, string stage) => WaitFor(condition, () => stage);

    private static void WaitFor(Func<bool> condition, Func<string> stage)
    {
        var deadline = Environment.TickCount64 + 6000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"DropdownStyleChecks: timed out waiting for {stage()}");
            Drain();
            Thread.Sleep(10);
        }
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("DropdownStyleChecks: " + message);
    }

    private sealed record Option(string Label, bool Enabled);

    private sealed class SyntheticPreviewSource(IReadOnlyList<BrowserPreviewView> rows) : IBrowserPreviewSource
    {
        public object ScopeIdentity { get; } = new();
        public long Generation => 0;
        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult(rows);
        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPreviewFrameView?>(null);
    }
}
