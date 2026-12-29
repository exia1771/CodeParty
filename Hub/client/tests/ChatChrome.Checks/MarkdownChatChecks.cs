using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

internal static class MarkdownChatChecks
{
    private const string ShortBody = "短句一\n短句二";

    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = CheckAsync(output);
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task CheckAsync(string? output)
    {
        foreach (var width in new[] { 760d, 420d })
        {
            await CheckMainAsync(output, width);
            await CheckThreadAsync(output, width);
        }
        await CheckDeferredExtrasAsync();
        Console.WriteLine("PASS: real ChatView/inline-thread templates, literal outgoing text, friend Markdown palette, source-copy bindings, attachment cards and flat inline message rows at 760/420 widths");
    }

    private static async Task CheckMainAsync(string? output, double width)
    {
        var friend = Friend();
        var group = Group(friend);
        var mine = Message(null, "我方 Markdown", attachment: true);
        var other = Message(friend, "好友 Markdown", attachment: false);
        var shortMessage = new MessageItemViewModel(friend, ShortBody, DateTimeOffset.Now);
        group.Append(mine);
        group.Append(other);
        group.Append(shortMessage);
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, width, 1100);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await Until(() => !history.IsPreparing && history.ActiveList is not null);
            var list = history.ActiveList!;
            foreach (var message in new[] { mine, other })
            {
                var body = await BodyAsync(view, list, message);
                if (message.IsMine) CheckPlainText(body, message);
                else CheckMarkdown(body, message, hasTableAndFences: true);
                Program.CheckMessageRow(body);
                CheckSelectionMenu(body, message, group);
                CheckCopyMenu(list, message, group);
                if (message.HasAttachments) await CheckAttachmentAsync(view, list, group, message);
            }
            var shortBody = await BodyAsync(view, list, shortMessage);
            CheckShortBody(shortBody, view);
            var friendBody = await BodyAsync(view, list, other);
            CheckReadablePanels(friendBody);
            Save(window, output, Name("markdown-chat-light", width));
            var dark = Palette("Dark");
            Application.Current.Resources.MergedDictionaries.Add(dark);
            try
            {
                Drain();
                window.UpdateLayout();
                CheckReadablePanels(friendBody);
                CheckPlainText(await BodyAsync(view, list, mine), mine);
                await CheckAttachmentAsync(view, list, group, mine);
                Save(window, output, Name("markdown-chat-dark", width));
            }
            finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// The message template now creates the legacy extracted-code block and the attachment gallery
    /// only when the row actually has one. Exercise empty→present and virtualization recycling:
    /// a plain row must not keep a visible code RichTextBox, and a code/attachment row must still
    /// expose its real content, geometry and buttons after scrolling away and back.
    /// </summary>
    private static async Task CheckDeferredExtrasAsync()
    {
        var friend = Friend();
        var group = Group(friend);
        var attachment = new MessageAttachmentViewModel("file", "固定延迟附件.txt", "text/plain", 32, null, null, null, null);
        MessageItemViewModel Message(int index, bool code, bool file)
        {
            var item = new MessageItemViewModel(friend, $"延迟模板消息 #{index}", DateTimeOffset.Now.AddMinutes(index))
            {
                MessageId = Guid.NewGuid(),
                Attachments = file ? [attachment] : []
            };
            if (code)
            {
                item = new MessageItemViewModel(friend, $"延迟模板消息 #{index}", item.CreatedAt)
                {
                    MessageId = item.MessageId,
                    CodeBlock = "var fixedValue = 42;\nreturn fixedValue;",
                    CodeLanguage = "csharp"
                };
            }
            return item;
        }
        // Give the recycled rows timestamps at their actual positions in the chronological feed.
        var codeMessage = Message(12, code: true, file: false);
        var plainMessage = Message(13, code: false, file: false);
        var attachmentMessage = Message(14, code: false, file: true);
        var tailPlain = Message(29, code: false, file: false);
        for (var index = 0; index < 30; index++)
            group.Append(index switch
            {
                12 => codeMessage, 13 => plainMessage, 14 => attachmentMessage, 29 => tailPlain,
                _ => Message(index, code: false, file: false)
            });

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 900, 720);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await Until(() => !history.IsPreparing && history.ActiveList is not null);
            var list = history.ActiveList!;

            await ChatScroll.ScrollToItemAsync(list, codeMessage, CancellationToken.None, () => true);
            await Until(() => Descendants<SelectableMessage>(view).Any(item =>
                ReferenceEquals(item.DataContext, codeMessage) && item.Text == codeMessage.CodeBlock && item.IsVisible));
            var code = Descendants<SelectableMessage>(view).Single(item =>
                ReferenceEquals(item.DataContext, codeMessage) && item.Text == codeMessage.CodeBlock);
            var text = new TextRange(code.Document.ContentStart, code.Document.ContentEnd).Text;
            Assert(code.IsVisible && code.ActualHeight > 20 && code.ActualWidth > 0
                && text.Contains("fixedValue", StringComparison.Ordinal),
                "deferred code block lost its real content or geometry when present");
            var codeRow = list.ItemContainerGenerator.ContainerFromItem(codeMessage) as DependencyObject;
            Assert(codeRow is not null && Descendants<Border>(codeRow).Any(border => border.IsVisible && border.Padding.Left == 12),
                "deferred code block did not create its visible bordered panel");

            object tailTarget = list.Items.Contains(tailPlain)
                ? tailPlain
                : list.Items.OfType<FriendActivityBubbleViewModel>().Single(b => ReferenceEquals(b.CurrentMessage, tailPlain));
            await ChatScroll.ScrollToItemAsync(list, tailTarget, CancellationToken.None, () => true);
            await Until(() => Descendants<SelectableMessage>(view).All(item => !item.IsVisible || item.Text != codeMessage.CodeBlock));
            await ChatScroll.ScrollToItemAsync(list, codeMessage, CancellationToken.None, () => true);
            await Until(() => Descendants<SelectableMessage>(view).Any(item =>
                ReferenceEquals(item.DataContext, codeMessage) && item.Text == codeMessage.CodeBlock && item.IsVisible));
            var recycled = Descendants<SelectableMessage>(view).Single(item =>
                ReferenceEquals(item.DataContext, codeMessage) && item.Text == codeMessage.CodeBlock);
            Assert(recycled.ActualHeight > 20 && new TextRange(recycled.Document.ContentStart, recycled.Document.ContentEnd).Text
                .Contains("fixedValue", StringComparison.Ordinal),
                "recycled row lost or changed the deferred code block");
            Assert(Descendants<SelectableMessage>(view).Where(item => ReferenceEquals(item.DataContext, plainMessage))
                .All(item => !item.IsVisible || item.Text != codeMessage.CodeBlock),
                "a plain row exposed the previous row's code block after recycling");

            await CheckAttachmentAsync(view, list, group, attachmentMessage);
        }
        finally { window.Close(); }
    }

    /// <summary>The same Markdown checks on a thread unfolded inline under its root (2026-11-02: no side panel).</summary>
    private static async Task CheckThreadAsync(string? output, double width)
    {
        var friend = Friend();
        var group = Group(friend);
        const string rootSource = "## 固定话题原消息\n\n原文保留 **强调** 与 `inline_value`，<em>原文HTML斜体 &amp; 实体</em>。";
        var root = new MessageItemViewModel(friend, rootSource, DateTimeOffset.Now) { MessageId = Guid.NewGuid(), ReplyCount = 3 };
        group.Append(root);
        group.Thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        var mine = Message(null, "我方回复", attachment: true);
        var other = Message(friend, "好友回复", attachment: false);
        var shortMessage = new MessageItemViewModel(friend, ShortBody, DateTimeOffset.Now);
        group.Thread.Append(mine);
        group.Thread.Append(other);
        group.Thread.Append(shortMessage);
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, width, 1100);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await Until(() => !history.IsPreparing && history.ActiveList?.IsLoaded == true);
            var list = history.ActiveList!;
            var rootBody = await BodyAsync(view, list, root);
            CheckMarkdown(rootBody, root, hasTableAndFences: false);
            Assert(rootBody.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => Runs(paragraph.Inlines))
                .Any(run => run.Text.Contains("原文HTML斜体 & 实体", StringComparison.Ordinal) && run.FontStyle == FontStyles.Italic),
                "thread root lost mixed HTML emphasis/entity text");
            CheckSelectionMenu(rootBody, root, group);
            foreach (var message in new[] { mine, other })
            {
                var body = await BodyAsync(view, list, message);
                if (message.IsMine) CheckPlainText(body, message);
                else CheckMarkdown(body, message, hasTableAndFences: true);
                Program.CheckMessageRow(body);
                CheckSelectionMenu(body, message, group);
                CheckBubbleMenu(body, message, group);
                if (message.HasAttachments) await CheckAttachmentAsync(view, list, group, message);
            }
            var shortBody = await BodyAsync(view, list, shortMessage);
            CheckShortBody(shortBody, view);
            var friendBody = await BodyAsync(view, list, other);
            CheckReadablePanels(friendBody);
            Save(window, output, Name("markdown-chat-thread", width));
            var dark = Palette("Dark");
            Application.Current.Resources.MergedDictionaries.Add(dark);
            try
            {
                Drain();
                window.UpdateLayout();
                CheckReadablePanels(friendBody);
                CheckPlainText(await BodyAsync(view, list, mine), mine);
                Save(window, output, Name("markdown-chat-thread-dark", width));
            }
            finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }
        }
        finally { window.Close(); }
    }

    private static void CheckPlainText(SelectableMessage body, MessageItemViewModel message)
    {
        Assert(RichText.GetIsPlainText(body) && RichText.GetText(body) == message.Body,
            "outgoing message lost its literal rendering mode or authoritative text");
        Assert(body.Document.Blocks.Count == 1 && body.Document.Blocks.FirstBlock is Paragraph,
            "outgoing text was parsed into Markdown blocks");
        var paragraph = (Paragraph)body.Document.Blocks.FirstBlock;
        var text = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
        Assert(text.ReplaceLineEndings("\n") == message.Body.ReplaceLineEndings("\n"),
            "outgoing text lost literal Markdown/HTML syntax or line breaks");
        Assert(body.Foreground.Equals(body.FindResource("Brush.Bubble.MineText")), "outgoing text lost bubble contrast");
    }

    private static void CheckMarkdown(SelectableMessage body, MessageItemViewModel message, bool hasTableAndFences)
    {
        Assert(!RichText.GetIsPlainText(body), "friend message lost Markdown rendering mode");
        Assert(RichText.GetText(body) == message.Body, "real message template changed the authoritative Markdown source");
        Assert(body.Document.Blocks.Count >= 2, "real message template did not render a multi-block document");
        var text = new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text;
        Assert(text.Contains("inline_value", StringComparison.Ordinal) && !text.Contains("`inline_value`", StringComparison.Ordinal),
            "real message template displayed raw inline Markdown");
        Assert(body.ActualWidth > 0 && body.ActualWidth < ((FrameworkElement)body.Parent).ActualWidth + 1,
            "Markdown body escaped its row's bounded width");
        if (!hasTableAndFences) return;
        Assert(text.Contains("HTML混排 & 实体", StringComparison.Ordinal) && text.Contains("固定HTML换行", StringComparison.Ordinal),
            "real message template lost mixed HTML text or single-pass entity decoding");
        var colored = body.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => Runs(paragraph.Inlines))
            .Single(run => run.Text.Contains("内联绿色", StringComparison.Ordinal));
        Assert(colored.Foreground is SolidColorBrush { Color: var inlineColor } && inlineColor == Color.FromRgb(46, 204, 113),
            "real message template discarded inline HTML color");
        Assert(body.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => Runs(paragraph.Inlines))
            .Any(run => run.Text.Contains("HTML混排 & 实体", StringComparison.Ordinal) && run.FontWeight.ToOpenTypeWeight() >= 600),
            "real message template lost mixed HTML bold formatting");
        Assert(body.Document.Blocks.OfType<Paragraph>().Any(paragraph =>
            new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text.Contains("固定HTML换行", StringComparison.Ordinal) &&
            paragraph.Inlines.OfType<LineBreak>().Any()), "real message template lost the native HTML line break");
        Assert(body.Document.Blocks.OfType<Table>().Count() == 1, "real message template lost its Markdown table");
        Assert(text.Contains("var alpha = 1;", StringComparison.Ordinal) && text.Contains("second fixed fence", StringComparison.Ordinal) &&
            !text.Contains("```", StringComparison.Ordinal), "real message template lost or duplicated Markdown code fences");
        Assert(!message.HasCode, "synthetic Markdown message unexpectedly used the legacy extracted-code panel");
    }

    private static void CheckReadablePanels(SelectableMessage body)
    {
        var expected = (Brush)body.FindResource("Brush.Text");
        var table = body.Document.Blocks.OfType<Table>().Single();
        var cells = table.RowGroups.SelectMany(rows => rows.Rows).SelectMany(row => row.Cells).ToArray();
        Assert(cells.Length >= 4 && cells.All(cell => Equals(cell.Foreground, expected)),
            "outgoing Markdown table cells did not use readable normal text on sunken panels");
        foreach (var cell in cells)
            Assert(cell.Blocks.OfType<Paragraph>().SelectMany(paragraph => Runs(paragraph.Inlines)).All(run => Equals(run.Foreground, expected)),
                "outgoing table run inherited the outgoing bubble foreground");
        var code = body.Document.Blocks.OfType<Paragraph>().Where(paragraph =>
            new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text.Contains("var alpha = 1;", StringComparison.Ordinal) ||
            new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text.Contains("second fixed fence", StringComparison.Ordinal)).ToArray();
        Assert(code.Length == 2 && code.All(paragraph => Equals(paragraph.Foreground, expected)),
            "outgoing fenced code inherited the outgoing bubble foreground");
        var highlighted = Runs(code.Single(paragraph => new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text
            .Contains("var alpha = 1;", StringComparison.Ordinal)).Inlines).ToArray();
        Assert(Equals(highlighted.Single(run => run.Text == "var").Foreground, body.FindResource("Brush.Code.Keyword"))
            && Equals(highlighted.Single(run => run.Text == "1").Foreground, body.FindResource("Brush.Code.Number"))
            && highlighted.Where(run => run.Text is not "var" and not "1").All(run => Equals(run.Foreground, expected)),
            "outgoing C# code lost its syntax palette or made unhighlighted text unreadable");
        Assert(Runs(code.Single(paragraph => new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text
            .Contains("second fixed fence", StringComparison.Ordinal)).Inlines).All(run => Equals(run.Foreground, expected)),
            "outgoing plain code inherited the outgoing bubble foreground");
        var inlineCode = body.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => Runs(paragraph.Inlines))
            .Single(run => run.Text == "inline_value");
        Assert(Equals(inlineCode.Foreground, expected), "outgoing inline code became unreadable on its sunken background");
    }

    private static void CheckCopyMenu(ListBox list, MessageItemViewModel message, GroupViewModel group)
    {
        var owner = list.ItemContainerGenerator.ContainerFromItem(message) as ListBoxItem
            ?? throw new InvalidOperationException("real message row was not realized");
        var menu = owner.ContextMenu ?? throw new InvalidOperationException("real message row lost its context menu");
        menu.PlacementTarget = owner;
        menu.IsOpen = true;
        try
        {
            Drain();
            var copy = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "复制全部"));
            Assert(ReferenceEquals(copy.Command, group.CopyCommand) && ReferenceEquals(copy.CommandParameter, message),
                "Markdown source menu did not bind to this group's original-message copy command");
        }
        finally { menu.IsOpen = false; Drain(); }
    }

    private static void CheckSelectionMenu(SelectableMessage body, MessageItemViewModel message, GroupViewModel group)
    {
        body.Selection.Select(body.Document.ContentStart, body.Document.ContentEnd);
        var constructor = typeof(ContextMenuEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(object), typeof(bool), typeof(double), typeof(double)], null)
            ?? throw new InvalidOperationException("WPF context event constructor was not found");
        var opening = (ContextMenuEventArgs)constructor.Invoke([body, true, -1d, -1d]);
        try
        {
            body.RaiseEvent(opening);
            Drain();
            var menu = body.ContextMenu ?? throw new InvalidOperationException("selected Markdown body lost its menu");
            Assert(opening.Handled && menu.IsOpen && menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "复制 Markdown 源文")) == !message.IsMine,
                "source-copy action was not restricted to rendered Markdown");
            var copy = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "复制全部"));
            Assert(ReferenceEquals(copy.Command, group.CopyCommand) && ReferenceEquals(copy.CommandParameter, message),
                "selected Markdown body's copy-all action lost its original message binding");
        }
        finally
        {
            if (body.ContextMenu is { } menu) menu.IsOpen = false;
            body.Selection.Select(body.Document.ContentStart, body.Document.ContentStart);
            Drain();
        }
    }

    /// <summary>Inline replies have no list row of their own: right-click on the bubble (or on unselected text) opens 回复 / 复制全部.</summary>
    private static void CheckBubbleMenu(SelectableMessage body, MessageItemViewModel message, GroupViewModel group)
    {
        DependencyObject? current = body;
        while (current is not null && current is not Border { Name: "Bubble" }) current = VisualTreeHelper.GetParent(current);
        var bubble = current as Border ?? throw new InvalidOperationException("reply has no bubble");
        var menu = bubble.ContextMenu ?? throw new InvalidOperationException("reply bubble lost its context menu");
        menu.PlacementTarget = bubble;
        menu.IsOpen = true;
        try
        {
            Drain();
            var copy = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "复制全部"));
            Assert(ReferenceEquals(copy.Command, group.CopyCommand) && ReferenceEquals(copy.CommandParameter, message),
                "reply bubble's 复制全部 did not bind to this group's copy command");
            Assert(menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "回复") && ReferenceEquals(item.Command, group.ReplyCommand)),
                "reply bubble's menu lost 回复");
        }
        finally { menu.IsOpen = false; Drain(); }
    }

    private static async Task CheckAttachmentAsync(DependencyObject view, ListBox list, GroupViewModel group, MessageItemViewModel message)
    {
        var attachment = message.Attachments.Single();
        var outer = list.Items.Contains(message) ? message : group.Thread?.TimelineRoot
            ?? throw new InvalidOperationException("attachment owner has no timeline row");
        Button? FindCard(DependencyObject row) => Descendants<Button>(row).SingleOrDefault(button =>
            ReferenceEquals(button.DataContext, attachment) && ReferenceEquals(button.Command, attachment.OpenCommand));
        await ChatScroll.ScrollToElementAsync(list, outer, row => FindCard(row), CancellationToken.None, () => true, highlightItem: message);
        var gallery = Descendants<AttachmentGallery>(view).Single(item => item.Attachments?.Contains(attachment) == true);
        var files = (ItemsControl)gallery.FindName("FileRows");
        var area = (Border)gallery.FindName("FileArea");
        var card = FindCard(gallery) ?? throw new InvalidOperationException("file attachment row was not realized");
        // The current gallery (already on master) uses compact file rows rather than the old
        // named 30px Card. Verify its real identity, accessibility, geometry and actions together.
        Assert(gallery.IsVisible && area.IsVisible && files.Items.Contains(attachment) && card.IsVisible
            && card.ActualHeight >= 20 && card.ActualWidth > 0 && ReferenceEquals(card.Command, attachment.OpenCommand)
            && AutomationProperties.GetName(card) == attachment.AccessibleName && area.ActualHeight >= card.ActualHeight,
            "Markdown rendering displaced or replaced the compact file attachment row");
        var menuHeaders = card.ContextMenu?.Items.OfType<MenuItem>().Select(item => item.Header as string).ToArray() ?? [];
        Assert(menuHeaders.Length == 4
            && menuHeaders.Contains("打开")
            && menuHeaders.Contains("另存为…")
            && menuHeaders.Contains("在资源管理器中显示")
            && menuHeaders.Contains("复制路径"),
            "file attachment card lost its existing path actions");
    }

    private static void CheckShortBody(SelectableMessage body, FrameworkElement view)
    {
        Assert(body.ActualWidth < 150 && body.ActualWidth < view.ActualWidth / 2 && body.ActualHeight > 20,
            "short multiline Markdown message filled the available conversation width");
    }

    private static async Task<SelectableMessage> BodyAsync(DependencyObject view, ListBox list, MessageItemViewModel message)
    {
        if (list.Items.Contains(message))
            await ChatScroll.ScrollToItemAsync(list, message, CancellationToken.None, () => true);
        else if (list.Items.OfType<FriendActivityBubbleViewModel>().FirstOrDefault(b => ReferenceEquals(b.CurrentMessage, message)) is { } bubble)
            await ChatScroll.ScrollToItemAsync(list, bubble, CancellationToken.None, () => true);
        else if (view is FrameworkElement { DataContext: IChatHost { SelectedGroup.Thread: { } thread } } && thread.Replies.Contains(message))
            await ChatView.RevealInlineReplyAsync(list, thread, message, CancellationToken.None, () => true);
        else throw new InvalidOperationException("real Markdown message has no realized timeline owner");
        await Until(() => Descendants<SelectableMessage>(view).Any(body => body.Name == "BodyText" && ReferenceEquals(body.DataContext, message)));
        var body = Descendants<SelectableMessage>(view).Single(body => body.Name == "BodyText" && ReferenceEquals(body.DataContext, message));
        await Until(() => !RichText.GetIsPreparing(body) && new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text.Contains(
            message.Body == ShortBody ? "短句一" : "inline_value", StringComparison.Ordinal));
        Drain();
        list.UpdateLayout();
        return body;
    }

    private static MessageItemViewModel Message(MemberViewModel? friend, string heading, bool attachment)
    {
        var source = $"## {heading}\n\n| 项目 | 值 |\n| --- | --- |\n| 类型 | 固定 |\n\n行内 `inline_value`。\n\n```csharp\nvar alpha = 1;\n```\n\n```text\nsecond fixed fence\n```\n\n<p><strong>HTML混排 &amp; 实体</strong><br>固定HTML换行 <span style='color:#2ecc71;background-color:#16342d'>内联绿色</span></p>";
        return new MessageItemViewModel(friend, source, DateTimeOffset.Now)
        {
            MessageId = Guid.NewGuid(),
            Attachments = attachment ? [new MessageAttachmentViewModel("file", "固定附件.txt", "text/plain", 32, null, null, null, null)] : []
        };
    }

    private static MemberViewModel Friend() => new("合成 Markdown 好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid() };

    private static GroupViewModel Group(MemberViewModel friend) => new("Markdown 合成群", "固定测试数据", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());

    private static ResourceDictionary Palette(string name) => new()
        { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml") };

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window
        {
            Content = content, Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false,
            Title = "HarnessHub synthetic Markdown templates",
            FontFamily = (FontFamily)Application.Current.FindResource("Font.Ui")
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.Card");
        window.Show();
        Drain();
        window.UpdateLayout();
        return window;
    }

    private static string Name(string stem, double width) => width == 760 ? stem + ".png" : stem + "-narrow.png";

    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        window.UpdateLayout();
        Drain();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var backdrop = new DrawingVisual();
        using (var drawing = backdrop.RenderOpen())
            drawing.DrawRectangle(window.Background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        bitmap.Render(backdrop);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static IEnumerable<Run> Runs(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run) yield return run;
            else if (inline is Span span)
                foreach (var nested in Runs(span.Inlines)) yield return nested;
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert(ready(), "real Markdown template did not finish loading");
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
