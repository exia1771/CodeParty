using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var folder = Path.Combine(Path.GetTempPath(), "HarnessHub-Selectable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Theme.xaml")
            });
            if (args.Contains("--progressive-only"))
            {
                Pump(ProgressiveMarkdownChecks.RunAsync(folder));
                return 0;
            }
            CheckBubbleRounding();
            Pump(CheckAsync(folder));
            Pump(MarkdownChecks.RunAsync(folder));
            Pump(ProgressiveMarkdownChecks.RunAsync(folder));
            Pump(HtmlMessageChecks.RunAsync(folder));
            Pump(UserHtmlSampleChecks.RunAsync());
            Pump(LinkGeometryChecks.RunAsync(folder));
            Pump(RichDisplayChecks.RunAsync(folder));
            CheckSizing();
            Pump(CheckReplyQuoteSelectionMenuAndRecycleAsync());
            Console.WriteLine("PASS: multiline selections, async and captured-link redraw, routed selection/file/message menus, stale paths, focus, copy availability, wheel routing and text-sized layout");
            return 0;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckBubbleRounding()
    {
        foreach (var scale in new[] { 1.25, 1.0, 1.5 })
        foreach (var text in new[] { "这份模拟数据已加载至预览区，Y700 正在检查页面的布局和横向滚动。", "@Codex 一起讨论下这个 Wifi 方案吧" })
        {
            var body = new SelectableMessage
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                FontFamily = (FontFamily)Application.Current.FindResource("Font.ChatBody"),
                FontSize = 14.5,
                LineHeight = 23
            };
            // The bubble grid measures the stack again at its pixel-rounded desired width.
            var bubble = new Border
            {
                UseLayoutRounding = true, HorizontalAlignment = HorizontalAlignment.Left,
                BorderThickness = new Thickness(1), Padding = new Thickness(16, 11, 16, 12),
                Child = new Grid { Children = { new StackPanel { Children = { body } } } }
            };
            VisualTreeHelper.SetRootDpi(bubble, new DpiScale(scale, scale));
            RichText.SetIsPlainText(body, text.StartsWith('@'));
            RichText.SetSelfName(body, "Codex");
            RichText.SetText(body, text);

            foreach (var width in new[] { 970, 200, 970 })
            {
                bubble.Measure(new Size(width, double.PositiveInfinity));
                bubble.Arrange(new Rect(bubble.DesiredSize));
                bubble.UpdateLayout();
                var end = body.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
                var lastLine = new TextRange(end.GetLineStartPosition(0), end).Text;
                Assert(width == 200 ? lastLine != text && body.ActualWidth <= width - 32 : lastLine == text,
                    $"Unexpected wrapping at {scale:P0}, available={width}, body={body.ActualWidth}, last line='{lastLine}'");
            }
        }
    }

    private static void CheckSizing()
    {
        var cold = new SelectableMessage();
        RichText.SetText(cold, "短句");
        cold.Measure(new Size(300, double.PositiveInfinity));
        Assert(cold.DesiredSize.Width < 100 && ((Paragraph)cold.Document.Blocks.FirstBlock).Inlines.FirstInline is Run,
            "first measure ran before the pending rich-text binding pass and measured an empty full-width document");
        foreach (var text in new[] { "短句", string.Concat(Enumerable.Repeat("这是一段需要自动换行的固定长句。", 12)), "var x = 1;\nConsole.WriteLine(x);" })
        {
            var selectable = new SelectableMessage { Text = text };
            var previous = new TextBlock { Text = text, FontSize = 14, LineHeight = 21, TextWrapping = TextWrapping.Wrap };
            selectable.Measure(new Size(300, double.PositiveInfinity));
            previous.Measure(new Size(300, double.PositiveInfinity));
            Assert(selectable.DesiredSize.Width <= Math.Min(300, previous.DesiredSize.Width + 20),
                "short text or code filled the whole available width instead of sizing to content");
            Assert(Math.Abs(selectable.DesiredSize.Height - previous.DesiredSize.Height) <= 21,
                "message wrapping diverged by more than one line from the original TextBlock");
        }
    }

    private static async Task CheckAsync(string folder)
    {
        File.WriteAllText(Path.Combine(folder, "README"), "fixed test fixture");
        var message = new SelectableMessage();
        var code = new SelectableMessage { Text = "code line 1\ncode line 2", LineHeight = 19 };
        var panel = new StackPanel();
        panel.ContextMenu = new ContextMenu();
        panel.ContextMenu.Items.Add(new MenuItem { Header = "消息操作" });
        panel.Children.Add(message);
        panel.Children.Add(code);
        var window = new Window { Width = 380, Height = 300, ShowInTaskbar = false, ShowActivated = false, Content = panel };
        try
        {
            RichText.SetFolder(message, folder);
            RichText.SetText(message, "first line\nsecond `inline` @README\nlast line");
            window.Show();
            window.UpdateLayout();
            FocusManager.SetFocusedElement(window, message);
            var hadKeyboardFocus = message.IsKeyboardFocused;
            var paragraph = (Paragraph)message.Document.Blocks.FirstBlock;
            await UntilAsync(() => paragraph.Inlines.FirstInline is Run);
            var firstRun = (Run)paragraph.Inlines.FirstInline;
            var lastRun = (Run)paragraph.Inlines.LastInline;
            message.Selection.Select(firstRun.ContentStart.GetPositionAtOffset(2)!, lastRun.ContentEnd.GetPositionAtOffset(-2)!);
            var selected = message.Selection.Text;
            Assert(selected.Contains("\n") && selected.Contains("inline"), "fixture did not select across lines and formatted spans");
            Assert(ApplicationCommands.Copy.CanExecute(null, message), "partial text cannot be copied with the standard command");
            await UntilAsync(() => paragraph.Inlines.OfType<Hyperlink>().Any());
            Assert(message.Selection.Text == selected, "async file discovery changed the selected text");
            Assert(message.IsKeyboardFocused == hadKeyboardFocus && FocusManager.GetFocusedElement(window) == message,
                "async formatting moved keyboard or logical focus");
            var link = paragraph.Inlines.OfType<Hyperlink>().Single();
            Assert(link.Focusable && link.ContextMenu?.Items.Count == 3, "resource links lost keyboard or file-menu actions");
            await CheckMenusAsync(message, link, panel);
            var capturedLink = typeof(SelectableMessage).GetField("_pressedLink", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var capturedStart = typeof(SelectableMessage).GetField("_linkSelectionStart", BindingFlags.Instance | BindingFlags.NonPublic)!;
            capturedLink.SetValue(message, link);
            capturedStart.SetValue(message, link.ContentStart);
            RichText.SetMentionBrushKey(message, "Brush.Bubble.MineMention");
            await UntilAsync(() => capturedLink.GetValue(message) is null && capturedStart.GetValue(message) is null);
            Assert(capturedLink.GetValue(message) is null && capturedStart.GetValue(message) is null,
                "async redraw retained a detached link gesture or text pointer");
            await UntilAsync(() => paragraph.Inlines.OfType<Hyperlink>().Any());
            Assert(message.IsReadOnly && message.IsDocumentEnabled && !message.AllowDrop, "message editor is not read-only with links enabled");
            Assert(message.ActualWidth < window.ActualWidth && message.ActualHeight > 40, "multiline message escaped its bounded layout");
            Assert(new TextRange(code.Document.ContentStart, code.Document.ContentEnd).Text.Contains("code line 2"), "code text is not selectable document content");

            // Rebinding while the first folder's discovery is outstanding must not reintroduce
            // its links; neither the immediate pass nor the late pass may drop the selection.
            var empty = Directory.CreateDirectory(Path.Combine(folder, "empty")).FullName;
            RichText.SetFolder(message, empty);
            Assert(message.Selection.Text == selected, "folder rebind cleared a multiline selection");
            await Task.Delay(200);
            Assert(!paragraph.Inlines.OfType<Hyperlink>().Any(), "stale folder result restored an obsolete path link");
            Assert(message.Selection.Text == selected, "late folder result changed selected text");
            RichText.SetFolder(message, folder);
            RichText.SetText(message, "missing-resource.cs");
            await Task.Delay(200);
            Assert(!paragraph.Inlines.OfType<Hyperlink>().Any(), "late path result overwrote a different message");

            var wheels = 0;
            panel.MouseWheel += (_, _) => wheels++;
            message.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            {
                RoutedEvent = UIElement.MouseWheelEvent
            });
            Assert(wheels == 1, "message wheel failed to reach its parent exactly once");
            await CheckRenderReuseAsync(panel, folder);
            CheckWidthCache();
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task CheckRenderReuseAsync(StackPanel panel, string folder)
    {
        var message = new SelectableMessage();
        panel.Children.Add(message);
        var redraws = 0;
        message.TextChanged += (_, _) => redraws++;
        RichText.SetText(message, "固定纯文本，没有资源路径");
        RichText.SetNames(message, Array.Empty<object>());
        RichText.SetFolder(message, folder);
        await UntilAsync(() => ((Paragraph)message.Document.Blocks.FirstBlock).Inlines.FirstInline is Run);
        var run = ((Paragraph)message.Document.Blocks.FirstBlock).Inlines.FirstInline;
        await Task.Delay(100);
        Assert(redraws == 1, "one binding pass or a no-op file probe rebuilt a plain message twice");
        RichText.SetNames(message, new List<object>());
        await Task.Delay(100);
        Assert(ReferenceEquals(run, ((Paragraph)message.Document.Blocks.FirstBlock).Inlines.FirstInline),
            "equivalent names caused an unnecessary document rebuild");

        message.Visibility = Visibility.Collapsed;
        RichText.SetText(message, "隐藏时的新文字");
        await Task.Delay(50);
        Assert(ReferenceEquals(run, ((Paragraph)message.Document.Blocks.FirstBlock).Inlines.FirstInline),
            "an invisible bubble still rebuilt its document");
        message.Visibility = Visibility.Visible;
        await UntilAsync(() => new TextRange(message.Document.ContentStart, message.Document.ContentEnd).Text.Contains("隐藏时的新文字"));

        panel.Children.Remove(message);
        await Task.Delay(50);
        var detached = ((Paragraph)message.Document.Blocks.FirstBlock).Inlines.FirstInline;
        RichText.SetText(message, "重新加入后的文字");
        await Task.Delay(50);
        Assert(ReferenceEquals(detached, ((Paragraph)message.Document.Blocks.FirstBlock).Inlines.FirstInline),
            "an unloaded bubble still queued document work");
        panel.Children.Add(message);
        await UntilAsync(() => new TextRange(message.Document.ContentStart, message.Document.ContentEnd).Text.Contains("重新加入后的文字"));
        panel.Children.Remove(message);
    }

    private static void CheckWidthCache()
    {
        var message = new SelectableMessage { Text = "短句与一段 code" };
        var cache = typeof(SelectableMessage).GetField("_widthCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
        message.Measure(new Size(300, double.PositiveInfinity));
        var first = cache.GetValue(message);
        for (var width = 160; width <= 400; width += 40)
        {
            message.InvalidateMeasure();
            message.Measure(new Size(width, double.PositiveInfinity));
            Assert(ReferenceEquals(first, cache.GetValue(message)), "a width-only layout recalculated all text metrics");
        }
        message.FontSize = 20;
        message.Measure(new Size(300, double.PositiveInfinity));
        Assert(!ReferenceEquals(first, cache.GetValue(message)), "font changes reused stale width metrics");
        var afterFont = cache.GetValue(message);
        message.Text = "改变文字";
        message.Measure(new Size(300, double.PositiveInfinity));
        Assert(!ReferenceEquals(afterFont, cache.GetValue(message)), "text changes reused stale width metrics");
    }

    private static async Task CheckMenusAsync(SelectableMessage message, Hyperlink link, StackPanel owner)
    {
        // Raise the real bubbling event from a path, so both the hyperlink's own menu and
        // the containing message menu participate in the route.
        var selected = message.Selection.Text;
        var selectedPathMenu = ContextEvent(link, keyboard: false);
        link.RaiseEvent(selectedPathMenu);
        await Task.Delay(30);
        Assert(selectedPathMenu.Handled && message.ContextMenu.IsOpen && !link.ContextMenu.IsOpen && !owner.ContextMenu.IsOpen,
            "right-click on selected path did not open the local-selection menu");
        var selectionHeaders = message.ContextMenu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToArray();
        Assert(selectionHeaders.SequenceEqual(["复制选中文字", "复制 Markdown 源文"]) && !selectionHeaders.Contains("全选"),
            "the selection menu is not the P9 order without 全选: " + string.Join(" / ", selectionHeaders));
        Assert(ApplicationCommands.SelectAll.CanExecute(null, message), "Ctrl+A select-all stopped working");
        Assert(message.Selection.Text == selected, "opening the selection menu changed selected text");
        message.ContextMenu.IsOpen = false;
        await Task.Delay(30);

        message.Selection.Select(link.ContentStart, link.ContentStart);
        var keyboardPathMenu = ContextEvent(link, keyboard: true);
        link.RaiseEvent(keyboardPathMenu);
        await Task.Delay(30);
        Assert(keyboardPathMenu.Handled && link.ContextMenu.IsOpen && !message.ContextMenu.IsOpen && !owner.ContextMenu.IsOpen,
            "keyboard path menu was replaced by the message menu when the mouse was elsewhere");
        link.ContextMenu.IsOpen = false;
        await Task.Delay(30);

        var mousePathMenu = ContextEvent(link, keyboard: false);
        link.RaiseEvent(mousePathMenu);
        await Task.Delay(30);
        Assert(mousePathMenu.Handled && link.ContextMenu.IsOpen && !owner.ContextMenu.IsOpen,
            "unselected path lost its file context menu");
        link.ContextMenu.IsOpen = false;
        await Task.Delay(30);

        // Preserve the existing message menu for unselected ordinary text, including keyboard.
        var plainMenu = ContextEvent(message, keyboard: true);
        message.RaiseEvent(plainMenu);
        await Task.Delay(30);
        Assert(plainMenu.Handled && owner.ContextMenu.IsOpen && !message.ContextMenu.IsOpen,
            "unselected ordinary text lost the existing message menu");
        owner.ContextMenu.IsOpen = false;
        await Task.Delay(30);
        var paragraph = (Paragraph)message.Document.Blocks.FirstBlock;
        message.Selection.Select(((Run)paragraph.Inlines.FirstInline).ContentStart.GetPositionAtOffset(2)!,
            ((Run)paragraph.Inlines.LastInline).ContentEnd.GetPositionAtOffset(-2)!);
    }

    private static ContextMenuEventArgs ContextEvent(object source, bool keyboard)
    {
        var constructor = typeof(ContextMenuEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(object), typeof(bool), typeof(double), typeof(double)], null)
            ?? throw new InvalidOperationException("WPF context event constructor was not found");
        return (ContextMenuEventArgs)constructor.Invoke([source, true, keyboard ? -1d : 10d, keyboard ? -1d : 10d]);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert(condition(), "async message formatting did not complete");
    }

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task CheckReplyQuoteSelectionMenuAndRecycleAsync()
    {
        var teal = System.Windows.Media.Colors.Teal;
        var alice = new HarnessHub.Client.ViewModels.Members.MemberViewModel("Alice", "dev", teal, teal,
            HarnessHub.Client.ViewModels.Members.Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var channel = new NoopChannel();
        var group = new HarnessHub.Client.ViewModels.GroupViewModel("SelectionMenu", "", [teal], [alice], channel);
        var withBody = new HarnessHub.Client.ViewModels.Chat.MessageItemViewModel(alice, "第一行内容\n第二行", DateTimeOffset.UtcNow)
        {
            MessageId = Guid.NewGuid()
        };
        var withoutBody = new HarnessHub.Client.ViewModels.Chat.MessageItemViewModel(alice, "", DateTimeOffset.UtcNow)
        {
            MessageId = Guid.NewGuid()
        };

        var selectable = new SelectableMessage();
        RichText.SetIsPlainText(selectable, true);
        RichText.SetNames(selectable, Array.Empty<object>());
        var host = new Border { Tag = group, Child = selectable };
        var window = new Window { Content = host, Width = 400, Height = 200, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            selectable.DataContext = withBody;
            RichText.SetText(selectable, "第一行内容");
            await UntilAsync(() => new TextRange(selectable.Document.ContentStart, selectable.Document.ContentEnd).Text.Contains("第一行内容"));
            selectable.Selection.Select(selectable.Document.ContentStart, selectable.Document.ContentEnd);
            Assert(!selectable.Selection.IsEmpty, "expected non-empty selection on withBody");

            selectable.RaiseEvent(ContextEvent(selectable, keyboard: true));
            var menu = selectable.ContextMenu;
            Assert(menu is { IsOpen: true }, "selection menu failed to open");
            var headers = menu!.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToArray();
            var expectedOrder = new[] { "复制选中文字", "回复", "引用", "复制全部" };
            Assert(headers.SequenceEqual(expectedOrder), $"unexpected SelectionMenu order: [{string.Join(", ", headers)}]");
            menu.IsOpen = false;

            // Replacing text with new message body (preserveSelection:false) must clear previous selection.
            RichText.SetText(selectable, "替换后的文本");
            await UntilAsync(() => new TextRange(selectable.Document.ContentStart, selectable.Document.ContentEnd).Text.Contains("替换后的文本"));
            Assert(selectable.Selection.IsEmpty, "RichText replacement retained stale selection");

            // Recycling container DataContext must clear selection and skip 引用 when HasBody is false.
            selectable.Selection.Select(selectable.Document.ContentStart, selectable.Document.ContentEnd);
            selectable.DataContext = withoutBody;
            Assert(selectable.Selection.IsEmpty, "recycling DataContext retained previous Selection");
            Assert(selectable.ContextMenu is null, "recycling DataContext retained previous _selectionMenu");

            RichText.SetText(selectable, "附件占位");
            await UntilAsync(() => new TextRange(selectable.Document.ContentStart, selectable.Document.ContentEnd).Text.Contains("附件占位"));
            selectable.Selection.Select(selectable.Document.ContentStart, selectable.Document.ContentEnd);
            selectable.RaiseEvent(ContextEvent(selectable, keyboard: true));
            var noBodyHeaders = selectable.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToArray();
            Assert(!noBodyHeaders.Contains("引用"), "HasBody=false message must not show 引用 in SelectionMenu");
            selectable.ContextMenu.IsOpen = false;
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class NoopChannel : HarnessHub.Client.ViewModels.IMessageChannel
    {
        public Task<HarnessHub.Client.ViewModels.SendOutcome> SendAsync(HarnessHub.Client.ViewModels.Chat.MessageItemViewModel message) =>
            Task.FromResult(new HarnessHub.Client.ViewModels.SendOutcome(HarnessHub.Client.ViewModels.Chat.SendState.Received));
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
