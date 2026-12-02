using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Queries;

internal static class ReplyQuoteChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = RunAsync();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task RunAsync()
    {
        var alice = new MemberViewModel("Alice", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var bob = new MemberViewModel("Bob", "review", Colors.Olive, Colors.DarkOliveGreen, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var charlie = new MemberViewModel("Charlie", "ops", Colors.Coral, Colors.IndianRed, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var channel = new RecordingChannel();
        var group = new GroupViewModel("回复与引用群", "气泡上下文与引用隔离", [Colors.CadetBlue, Colors.SteelBlue], [alice, bob, charlie], channel);

        var rootTime = DateTimeOffset.UtcNow.AddDays(-30);
        var items = new List<MessageItemViewModel>();
        for (var i = 0; i < 30; i++)
        {
            // Keep identical text on non-adjacent items (i == 5 and i == 25) to verify RichText StartRender reuse
            // does not leave stale Selection from container recycling.
            var text = i is 5 or 25
                ? "重复文本条目用于验证虚拟化回收时不残留选中"
                : i == 2
                    ? "> @Alice\n\n@Alice 请查看这段\n@Bob 一起确认"
                    : $"跨天消息 #{i}\n第二行高度确保滚动与容器复用。";
            var msg = new MessageItemViewModel(i % 2 == 0 ? alice : bob, text, rootTime.AddDays(i))
            {
                MessageId = Guid.NewGuid(),
                ReplyCount = i is 2 or 20 ? 2 : null
            };
            items.Add(msg);
            group.AppendTimeline(msg, msg.CreatedAt);
        }

        // Include an own message with quoted text + external mention to cover literal IsPlainText mode.
        var mineQuoted = new MessageItemViewModel(null, "> @Alice\n> `code` @Alice\n\n@Charlie 跟进一下", rootTime.AddDays(30))
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(mineQuoted, mineQuoted.CreatedAt);

        // Include an attachment-only style message (HasBody == false) to verify 引用 is omitted when Body is empty.
        var emptyBody = new MessageItemViewModel(alice, "", rootTime.AddDays(31))
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(emptyBody, emptyBody.CreatedAt);

        var root = items[2];
        var edge1 = new HistoryEdgeViewModel(() => Task.CompletedTask) { HasMore = false, IsThreadEdge = true };
        var r1 = new MessageItemViewModel(alice, "第一行 @Bob\n第二行内容", root.CreatedAt.AddMinutes(1))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = root.MessageId,
            SupportsReply = false
        };
        var r2 = new MessageItemViewModel(null, "我方缩进回复 #2", root.CreatedAt.AddMinutes(2))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = root.MessageId,
            SupportsReply = false
        };
        var thread1 = new ThreadViewModel(root, group.Name, channel, group.ResolveMentions) { IsLoading = false };
        thread1.Reset(edge1, [r1, r2]);

        var root2 = items[20];
        var edge2 = new HistoryEdgeViewModel(() => Task.CompletedTask) { HasMore = false, IsThreadEdge = true };
        var r3 = new MessageItemViewModel(bob, "另一个线程缩进回复", root2.CreatedAt.AddMinutes(1))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = root2.MessageId,
            SupportsReply = false
        };
        var thread2 = new ThreadViewModel(root2, group.Name, channel, group.ResolveMentions) { IsLoading = false };
        thread2.Reset(edge2, [r3]);

        var threadsByRootId = new Dictionary<Guid, ThreadViewModel>
        {
            [root.MessageId!.Value] = thread1,
            [root2.MessageId!.Value] = thread2
        };
        group.ThreadOpener = msg =>
        {
            if (msg.MessageId is { } id && threadsByRootId.TryGetValue(id, out var found))
            {
                group.Thread = found;
            }
            return Task.CompletedTask;
        };
        group.Thread = thread1;

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 900, 440);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            var composer = (TextBox)view.FindName("Composer");
            await Until(() => !history.IsPreparing && history.ActiveList?.IsLoaded == true);
            var list = history.ActiveList!;

            // 1. Verify Markdown QuoteBlock and literal IsPlainText quote render @mentions accurately.
            await ScrollToAsync(list, root);
            var rootBody = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, root));
            await Until(() => CountMentionsInDocument(rootBody.Document, "@Alice") == 1 && CountMentionsInDocument(rootBody.Document, "@Bob") == 1);
            var quoteRuns = CollectRuns(rootBody.Document, inQuoteOnly: true).ToArray();
            Assert(quoteRuns.All(run => run.FontWeight != FontWeights.SemiBold), "quoted @Alice in Markdown QuoteBlock must not render as mention");

            await ScrollToAsync(list, mineQuoted);
            var mineBody = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, mineQuoted));
            await Until(() => CountMentionsInDocument(mineBody.Document, "@Charlie") == 1);
            Assert(CountMentionsInDocument(mineBody.Document, "@Alice") == 0, "quoted @Alice in literal IsMine message must not render as mention");

            // 2. Verify Selection leak fix under VirtualizationMode="Recycling" (including identical-text items 5 & 25).
            await ScrollToAsync(list, items[5]);
            var body5 = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, items[5]));
            await Until(() => body5.Document.Blocks.FirstBlock is Paragraph p && p.Inlines.Count > 0);
            body5.Selection.Select(body5.Document.ContentStart, body5.Document.ContentEnd);
            Assert(!body5.Selection.IsEmpty, "failed to create selection on item[5]");
            InvokePopupControlService(body5);
            var selectionMenu = body5.ContextMenu;
            Assert(selectionMenu is { IsOpen: true } && HasMenuHeader(selectionMenu, "回复") && HasMenuHeader(selectionMenu, "引用"),
                "selection context menu on item[5] missing 回复 or 引用");
            AssertMenuOrder(selectionMenu!, "复制选中文字", "回复", "引用", "复制全部");
            selectionMenu!.IsOpen = false;
            Drain();

            // Scroll far down to item[25] (identical text) and verify recycled container has empty selection & opens BubbleMenu.
            list.ScrollIntoView(items[25]);
            list.UpdateLayout();
            await Until(() => Descendants<SelectableMessage>(list).Any(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, items[25])));
            Drain();
            var body25 = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, items[25]));
            Assert(body25.Selection.IsEmpty, "recycled container retained non-empty Selection across virtualization");
            var bubble25 = FindAncestor<Border>(body25, b => b.Name == "Bubble")!;
            InvokePopupControlService(body25);
            CheckMenuReplyAndQuote(bubble25.ContextMenu, group, items[25], "recycled item[25] BubbleMenu");
            bubble25.ContextMenu!.IsOpen = false;
            Drain();

            // 3. Verify immediate scroll back without Drain() on indented replies (BubbleMenu + MessageMenu).
            await ScrollToAsync(list, r1);
            list.ScrollIntoView(items[^1]);
            list.UpdateLayout();
            list.ScrollIntoView(r1);
            list.UpdateLayout();
            var r1Row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(r1);
            var r1Body = Descendants<SelectableMessage>(r1Row).Single(b => b.Name == "BodyText");
            var r1Bubble = FindAncestor<Border>(r1Body, b => b.Name == "Bubble")!;
            InvokePopupControlService(r1Body);
            CheckMenuReplyAndQuote(r1Bubble.ContextMenu, group, r1, "immediate jump back r1 BubbleMenu");
            r1Bubble.ContextMenu!.IsOpen = false;
            Drain();

            InvokePopupControlService(r1Row);
            CheckMenuReplyAndQuote(r1Row.ContextMenu, group, r1, "immediate jump back r1Row MessageMenu");
            r1Row.ContextMenu!.IsOpen = false;
            Drain();

            // 4. Switch active thread to thread2, simulate PrependTimeline + RebindOpenThreadRoots (as LoadOlderCoreAsync does),
            // then right-click indented reply r2 in thread1 without collapsing/re-expanding thread1.
            group.ToggleThreadCommand.Execute(root2);
            Drain();
            Assert(ReferenceEquals(group.Thread, thread2), "switching to thread2 failed");
            var olderMsg = new MessageItemViewModel(alice, "历史分页新加载条目", rootTime.AddDays(-1)) { MessageId = Guid.NewGuid() };
            var rootReplacement = new MessageItemViewModel(alice, root.Body, root.CreatedAt) { MessageId = root.MessageId, ReplyCount = 2 };
            group.PrependTimeline([(olderMsg, olderMsg.CreatedAt)], 0);
            group.RebindOpenThreadRoots();
            threadsByRootId[root.MessageId!.Value] = thread1;
            Drain();

            group.CancelReplyCommand.Execute(null);
            await ScrollToAsync(list, r2);
            var r2Body = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, r2));
            var r2Bubble = FindAncestor<Border>(r2Body, b => b.Name == "Bubble")!;
            InvokePopupControlService(r2Body);
            CheckMenuReplyAndQuote(r2Bubble.ContextMenu, group, r2, "after thread switch + PrependTimeline r2");
            Assert(ReferenceEquals(group.Thread, thread1), "replying to r2 after thread switch did not reactivate thread1");
            r2Bubble.ContextMenu!.IsOpen = false;
            Drain();
            group.ReplyCommand.Execute(new MessageItemViewModel(null, r2.Body, r2.CreatedAt)
            {
                MessageId = r2.MessageId,
                ParentMessageId = root.MessageId,
                SupportsReply = false
            });
            Assert(group.ReplyTarget is not null, "ReplyCommand failed when invoked with matching MessageId after rebuild");
            group.CancelReplyCommand.Execute(null);

            // Verify HasBody == false hides 引用 in BubbleMenu and MessageMenu.
            await ScrollToAsync(list, emptyBody);
            var emptyRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(emptyBody);
            InvokePopupControlService(emptyRow);
            var emptyMenu = emptyRow.ContextMenu;
            Assert(emptyMenu is { IsOpen: true }, "emptyBody MessageMenu did not open");
            var emptyQuoteItem = emptyMenu!.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Header, "引用"));
            Assert(emptyQuoteItem is null || emptyQuoteItem.Visibility != Visibility.Visible, "引用 must be hidden when HasBody is false");
            emptyMenu.IsOpen = false;
            Drain();

            // 5. Verify 「引用」 flow from indented reply r1 (selected & unselected): pure quote, no reply/thread/implicit mention!
            group.CancelReplyCommand.Execute(null);
            group.Draft = string.Empty;
            await ScrollToAsync(list, r1);
            r1Row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(r1);
            r1Body = Descendants<SelectableMessage>(r1Row).Single(b => b.Name == "BodyText");
            r1Bubble = FindAncestor<Border>(r1Body, b => b.Name == "Bubble")!;
            InvokePopupControlService(r1Body);
            var quoteMenuItem = r1Bubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "引用"));
            AssertMenuOrder(r1Bubble.ContextMenu, "复制", "回复", "引用", "复制全部");
            InvokeMenuItem(quoteMenuItem);
            Drain();

            var expectedQuote = "> Alice：\n> 第一行 @Bob\n> 第二行内容\n\n";
            Assert(group.Draft == expectedQuote, $"unexpected quote draft: [{group.Draft}]");
            Assert(group.ReplyTarget is null, "引用 must not set ReplyTarget");
            Assert(composer.Text == expectedQuote, "Composer.Text did not match Draft");
            Assert(composer.CaretIndex == expectedQuote.Length, $"expected caret at {expectedQuote.Length}, got {composer.CaretIndex}");
            Assert(group.ResolveMentions(group.Draft).Count == 0, "quoted @Bob must not resolve as MentionId");
            Assert(!SelfMention.Matches(group.Draft, "Bob"), "SelfMention.Matches matched inside quote");
            Assert(!MentionText.Find(group.Draft, ["Alice", "Bob", "Charlie"], fallback: false).Any(), "MentionText.Find matched inside quote");

            // Check live MentionPicker ignores @ inside > lines, yet opens on @ outside > lines.
            composer.Focus();
            Drain();
            composer.Text = "> @Al";
            composer.CaretIndex = composer.Text.Length;
            Drain();
            Assert(!MentionPicker.GetIsOpen(composer), "MentionPicker opened on @ inside quoted > line");

            group.Draft = expectedQuote + "@Char";
            composer.CaretIndex = composer.Text.Length;
            await Until(() => MentionPicker.GetIsOpen(composer));
            composer.Text = expectedQuote + "@Charlie 请跟进";
            composer.CaretIndex = composer.Text.Length;
            Drain();

            // Appending a second quote keeps existing draft and adds blank separator.
            var existingDraft = composer.Text;
            group.QuoteCommand.Execute(r2);
            Drain();
            Assert(group.Draft == existingDraft.TrimEnd('\r', '\n') + "\n\n> 我：\n> 我方缩进回复 #2\n\n"
                || group.Draft.EndsWith("\n\n> 我方缩进回复 #2\n\n", StringComparison.Ordinal),
                $"unexpected appended quote draft: [{group.Draft}]");

            // Also verify SelectionMenu 引用 invocation directly on indented reply r1, then fold & re-expand thread1.
            group.CancelReplyCommand.Execute(null);
            group.Draft = string.Empty;
            await ScrollToAsync(list, r1);
            r1Body = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, r1));
            await Until(() => r1Body.Document.Blocks.FirstBlock is Paragraph);
            r1Body.Selection.Select(r1Body.Document.ContentStart, r1Body.Document.ContentEnd);
            Assert(!r1Body.Selection.IsEmpty, "failed to select text on indented reply r1");
            InvokePopupControlService(r1Body);
            var r1SelectionMenu = r1Body.ContextMenu;
            Assert(r1SelectionMenu is { IsOpen: true } && HasMenuHeader(r1SelectionMenu, "引用"), "SelectionMenu on r1 missing 引用");
            InvokeMenuItem(r1SelectionMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "引用")));
            Drain();
            Assert(group.Draft == expectedQuote && group.ReplyTarget is null, "SelectionMenu 引用 did not produce pure quote draft");

            group.ToggleThreadCommand.Execute(root);
            Drain();
            Assert(root.IsThreadFolded, "ToggleThreadCommand failed to fold root");
            group.ToggleThreadCommand.Execute(root);
            Drain();
            Assert(!root.IsThreadFolded, "ToggleThreadCommand failed to re-expand root");
            await ScrollToAsync(list, r1);
            r1Body = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, r1));
            r1Bubble = FindAncestor<Border>(r1Body, b => b.Name == "Bubble")!;
            Assert(r1Body.Selection.IsEmpty, "re-expanded container retained stale Selection");
            InvokePopupControlService(r1Body);
            CheckMenuReplyAndQuote(r1Bubble.ContextMenu, group, r1, "after fold/re-expand r1 BubbleMenu");
            r1Bubble.ContextMenu!.IsOpen = false;
            Drain();

            // End-to-end quote flow from BubbleMenu -> explicit @Charlie -> Send (verifying no ReplyTarget or ParentMessageId).
            group.CancelReplyCommand.Execute(null);
            group.Draft = string.Empty;
            channel.Sent.Clear();
            InvokePopupControlService(r1Body);
            InvokeMenuItem(r1Bubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "引用")));
            Drain();
            Assert(group.ReplyTarget is null && group.Draft == expectedQuote, "BubbleMenu 引用 did not reset cleanly to pure quote draft");
            group.Draft = expectedQuote + "@Charlie 请跟进";
            group.SendCommand.Execute(null);
            Drain();
            Assert(channel.Sent.Count == 1, $"expected 1 sent message, got {channel.Sent.Count}");
            var sentQuote = channel.Sent[0];
            Assert(sentQuote.ParentMessageId is null && sentQuote.ReplyToMessageId is null, "引用 message must not carry ParentMessageId or ReplyToMessageId");
            Assert(sentQuote.MentionIds.Count == 1 && sentQuote.MentionIds[0] == charlie.AgentId,
                $"expected only Charlie mention id, got [{string.Join(",", sentQuote.MentionIds)}]");

            // 6. Verify true 「回复」 sets ReplyTarget & ParentMessageId, and appending a 「引用」 of another message
            // preserves that selected ReplyTarget instead of silently replacing or clearing it.
            channel.Sent.Clear();
            group.Draft = string.Empty;
            group.ReplyCommand.Execute(root);
            Drain();
            Assert(ReferenceEquals(group.ReplyTarget, root), "true 回复 did not set ReplyTarget");
            await ScrollToAsync(list, r1);
            r1Body = Descendants<SelectableMessage>(list).Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, r1));
            r1Bubble = FindAncestor<Border>(r1Body, b => b.Name == "Bubble")!;
            InvokePopupControlService(r1Body);
            InvokeMenuItem(r1Bubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "引用")));
            Drain();
            Assert(ReferenceEquals(group.ReplyTarget, root), "引用 silently altered an existing selected ReplyTarget");
            group.Draft += "@Alice 正式回复";
            group.SendCommand.Execute(null);
            Drain();
            Assert(channel.Sent.Count == 1, $"expected 1 sent reply, got {channel.Sent.Count}");
            var sentReply = channel.Sent[0];
            Assert(sentReply.ParentMessageId == root.MessageId, "true 回复 did not preserve ParentMessageId");
            Assert(sentReply.MentionIds.Count == 1 && sentReply.MentionIds[0] == alice.AgentId, "true 回复 lost @Alice mention");
            Assert(!sentReply.MentionIds.Contains(bob.AgentId!.Value), "quoted @Bob inside reply must not become MentionId");
            // Suppress unused rootReplacement analyzer notice while documenting its instance check
            _ = rootReplacement;
            Console.WriteLine("PASS: bubble reply/quote context menus across recycling/thread switches, pure quote formatting, caret focus, and mention isolation");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckMenuReplyAndQuote(ContextMenu? menu, GroupViewModel group, MessageItemViewModel expected, string step)
    {
        if (menu is null || !menu.IsOpen) throw new InvalidOperationException($"[{step}] menu not open");
        group.CancelReplyCommand.Execute(null);
        var reply = menu.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Header, "回复"))
            ?? throw new InvalidOperationException($"[{step}] missing '回复'");
        if (reply.Visibility != Visibility.Visible || reply.Command is null || !ReferenceEquals(reply.CommandParameter, expected))
            throw new InvalidOperationException($"[{step}] broken Reply: Vis={reply.Visibility}, Cmd={reply.Command}, Param={(reply.CommandParameter as MessageItemViewModel)?.Body}");
        if (expected.HasBody)
        {
            var quote = menu.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Header, "引用"))
                ?? throw new InvalidOperationException($"[{step}] missing '引用'");
            if (quote.Visibility != Visibility.Visible || quote.Command is null || !ReferenceEquals(quote.CommandParameter, expected))
                throw new InvalidOperationException($"[{step}] broken Quote: Vis={quote.Visibility}, Cmd={quote.Command}");
        }

        InvokeMenuItem(reply);
        Drain();
        if (!ReferenceEquals(group.ReplyTarget, expected))
            throw new InvalidOperationException($"[{step}] ReplyTarget mismatch! got={group.ReplyTarget?.Body}");
    }

    private static void AssertMenuOrder(ContextMenu menu, params string[] expectedVisibleHeaders)
    {
        var visible = menu.Items.OfType<MenuItem>()
            .Where(item => item.Visibility == Visibility.Visible)
            .Select(item => item.Header?.ToString() ?? string.Empty)
            .ToList();
        var lastIndex = -1;
        foreach (var header in expectedVisibleHeaders)
        {
            var found = visible.FindIndex(lastIndex + 1, item => string.Equals(item, header, StringComparison.Ordinal));
            if (found < 0 && string.Equals(header, "复制", StringComparison.Ordinal))
            {
                // Non-selection menus do not have "复制选中文字"; only check from 回复 onward.
                continue;
            }
            Assert(found > lastIndex, $"expected menu order [{string.Join(", ", expectedVisibleHeaders)}], actual visible=[{string.Join(", ", visible)}]");
            lastIndex = found;
        }
    }

    private static bool HasMenuHeader(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, header) && item.Visibility == Visibility.Visible);

    private static void InvokeMenuItem(MenuItem item)
    {
        var peer = new MenuItemAutomationPeer(item);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static int CountMentionsInDocument(FlowDocument doc, string text) =>
        CollectRuns(doc, inQuoteOnly: false).Count(run => run.Text.Contains(text, StringComparison.Ordinal) && run.FontWeight == FontWeights.SemiBold);

    private static IEnumerable<Run> CollectRuns(FlowDocument doc, bool inQuoteOnly)
    {
        foreach (var block in doc.Blocks)
        {
            foreach (var run in CollectRunsFromBlock(block, insideQuote: false, inQuoteOnly))
                yield return run;
        }
    }

    private static IEnumerable<Run> CollectRunsFromBlock(Block block, bool insideQuote, bool inQuoteOnly)
    {
        switch (block)
        {
            case Section section:
                var nowInQuote = insideQuote || section.BorderThickness.Left > 0;
                foreach (var child in section.Blocks)
                    foreach (var run in CollectRunsFromBlock(child, nowInQuote, inQuoteOnly))
                        yield return run;
                break;
            case Paragraph paragraph when !inQuoteOnly || insideQuote:
                foreach (var run in CollectRunsFromInlines(paragraph.Inlines))
                    yield return run;
                break;
            case List list:
                foreach (var item in list.ListItems)
                    foreach (var child in item.Blocks)
                        foreach (var run in CollectRunsFromBlock(child, insideQuote, inQuoteOnly))
                            yield return run;
                break;
        }
    }

    private static IEnumerable<Run> CollectRunsFromInlines(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run run:
                    yield return run;
                    break;
                case Span span:
                    foreach (var nested in CollectRunsFromInlines(span.Inlines))
                        yield return nested;
                    break;
            }
        }
    }

    private static void InvokePopupControlService(IInputElement target)
    {
        var pcsType = typeof(FrameworkElement).Assembly.GetType("System.Windows.Controls.PopupControlService")!;
        var current = pcsType.GetProperty("Current", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(null)!;
        var raise = pcsType.GetMethod("RaiseContextMenuOpeningEvent", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(IInputElement), typeof(double), typeof(double), typeof(bool)], null)!;
        raise.Invoke(current, [target, 10d, 10d, true]);
    }

    private static async Task ScrollToAsync(ListBox list, ChatItemViewModel item)
    {
        await ChatScroll.ScrollToItemAsync(list, item, CancellationToken.None, () => true);
        await Until(() => list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement { IsLoaded: true });
        Drain();
    }

    private static T? FindAncestor<T>(DependencyObject node, Func<T, bool> predicate) where T : DependencyObject
    {
        for (var cur = VisualTreeHelper.GetParent(node); cur is not null; cur = VisualTreeHelper.GetParent(cur))
            if (cur is T hit && predicate(hit)) return hit;
        return null;
    }

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window { Content = content, Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false, Title = "ReplyQuoteChecks" };
        window.Show(); Drain(); window.UpdateLayout(); Drain(); return window;
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition timed out");
            await Task.Delay(15);
            Drain();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class RecordingChannel : IMessageChannel
    {
        public List<MessageItemViewModel> Sent { get; } = [];

        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent.Add(message);
            return Task.FromResult(new SendOutcome(SendState.Received));
        }
    }
}
