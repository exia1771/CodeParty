using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Queries;

internal static class ReplyQuoteChecks
{
    public static void Run(string? screenshots = null)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = RunAsync(screenshots);
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task RunAsync(string? screenshots)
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

        Assert(mineQuoted.DisplayBody == mineQuoted.Body && mineQuoted.DisplayQuotes.Count == 0,
            "handwritten > text was reinterpreted as a sent quote");
        const string manual = "> Alice\uff1a\n> \u4eba\u5de5\u8f93\u5165";
        var typed = new MessageItemViewModel(null, manual, rootTime)
            { MessageId = Guid.NewGuid(), ComposerDraftBody = manual };
        Assert(typed.DisplayBody == manual && typed.DisplayQuotes.Count == 0, "a known literal draft was reparsed");
        const string historyBody = "> Alice\uff1a\n> \u4e00\u6bb5\n>\n> \u53e6\u4e00\u6bb5\n\n> Bob:\n> @Charlie\n\n\u6b63\u6587\n> \u4fdd\u7559\u624b\u5199\u884c";
        var legacy = new MessageItemViewModel(null, historyBody, rootTime) { MessageId = Guid.NewGuid() };
        Assert(legacy.Body == historyBody && legacy.DisplayQuotes.Count == 2 && legacy.DisplayQuotes.All(q => q.SourceMessageId is null)
            && legacy.DisplayQuotes[0].RawBody == "\u4e00\u6bb5\n\n\u53e6\u4e00\u6bb5" && legacy.DisplayBody == "\u6b63\u6587\n> \u4fdd\u7559\u624b\u5199\u884c"
            && GroupViewModel.ComposeQuotedBody(legacy.DisplayQuotes, legacy.DisplayBody) == historyBody,
            "legacy quotes did not round-trip or acquired a fabricated source");
        foreach (var literal in new[] { "> hello", "> one\n> two", "> Alice\uff1a\nnot quoted", "> Alice\uff1a\n> line\nnot quoted" })
        {
            var plain = new MessageItemViewModel(null, literal, rootTime) { MessageId = Guid.NewGuid() };
            Assert(plain.DisplayBody == literal && plain.DisplayQuotes.Count == 0, "ambiguous handwritten quote was collapsed");
        }

        // Include an attachment-only message (HasBody == false) to verify 引用 is omitted when Body is empty.
        var emptyBody = new MessageItemViewModel(alice, "", rootTime.AddDays(31))
        {
            MessageId = Guid.NewGuid(),
            Attachments = [new MessageAttachmentViewModel("file", "report.txt", "text/plain", 128, null, null, null, null)]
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
            var composerReply = (FrameworkElement)view.FindName("ComposerReply");
            var composerQuotesScroller = (ScrollViewer)view.FindName("ComposerQuotesScroller");
            var composerQuotes = (ItemsControl)view.FindName("ComposerQuotes");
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
            // Recycled plain rows should not build the quote/reference subtree.
            // The original author preview can arrive after the body is visible.
            Assert(!Descendants<Button>(bubble25).Any(button => button.Name == "Quote"),
                "a plain message eagerly created a reply header");
            items[25].ReplyToText = "Synthetic preview";
            await Until(() => Descendants<Button>(bubble25).Any(button => button.Name == "Quote" && button.IsVisible));
            items[25].ReplyToText = null;
            Drain();
            Assert(!Descendants<Button>(bubble25).Any(button => button.Name == "Quote" && button.IsVisible),
                "a removed reply preview was still visible");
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
            Assert(ReferenceEquals(group.Thread, thread2), "replying in the main composer switched the open topic");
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

            // Verify HasBody == false hides 引用 in BubbleMenu / ActivityBubbleMenu / MessageMenu.
            var emptyDisplayItem = group.ChatStream.ResolveDisplayItem(emptyBody.MessageId!.Value) ?? emptyBody;
            await ScrollToAsync(list, emptyDisplayItem);
            var emptyRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(emptyDisplayItem);
            FrameworkElement emptyMenuOwner = emptyDisplayItem is FriendActivityBubbleViewModel
                ? Descendants<Border>(emptyRow).Single(b => b.Name == "BubbleSurface")
                : emptyRow;
            InvokePopupControlService(emptyMenuOwner);
            var emptyMenu = emptyMenuOwner.ContextMenu;
            Assert(emptyMenu is { IsOpen: true }, "emptyBody context menu did not open");
            var emptyQuoteItem = emptyMenu!.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Header, "引用"));
            Assert(emptyQuoteItem is null || emptyQuoteItem.Visibility != Visibility.Visible, "引用 must be hidden when HasBody is false");
            emptyMenu.IsOpen = false;
            Drain();

            // 5. Verify 「引用」 flow uses independent quote preview cards (never pasting Markdown into Draft),
            // preserves existing draft & caret, returns focus to Composer, supports multiple quotes + individual removal,
            // and never opens a thread or sets ReplyTarget.
            group.CancelReplyCommand.Execute(null);
            group.PendingQuotes.Clear();
            group.Draft = "先写好的草稿";
            composer.Focus();
            composer.CaretIndex = 3;
            Drain();
            await ScrollToAsync(list, r1);
            r1Row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(r1);
            r1Body = Descendants<SelectableMessage>(r1Row).Single(b => b.Name == "BodyText");
            r1Bubble = FindAncestor<Border>(r1Body, b => b.Name == "Bubble")!;
            InvokePopupControlService(r1Body);
            var quoteMenuItem = r1Bubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "引用"));
            AssertMenuOrder(r1Bubble.ContextMenu, "复制", "回复", "引用", "复制全部");
            InvokeMenuItem(quoteMenuItem);
            Drain();

            var expectedQuote = "> Alice：\n> 第一行 @Bob\n> 第二行内容";
            Assert(group.Draft == "先写好的草稿", $"引用 must keep Draft untouched, got: [{group.Draft}]");
            Assert(composer.Text == "先写好的草稿", $"Composer.Text was unexpectedly mutated: [{composer.Text}]");
            Assert(group.ReplyTarget is null, "引用 must not set ReplyTarget");
            Assert(group.PendingQuotes.Count == 1, $"expected 1 pending quote, got {group.PendingQuotes.Count}");
            Assert(group.PendingQuotes[0].AuthorName == "Alice", $"unexpected quote author: {group.PendingQuotes[0].AuthorName}");
            Assert(group.PendingQuotes[0].PreviewText == "第一行 @Bob 第二行内容", $"unexpected one-line preview: {group.PendingQuotes[0].PreviewText}");
            Assert(composerQuotesScroller.Visibility == Visibility.Visible, "ComposerQuotesScroller did not become visible");
            Assert(composerReply.Visibility == Visibility.Collapsed, "ComposerReply must stay collapsed for pure quote");
            Assert(composer.IsKeyboardFocused, "clicking 引用 must return focus to Composer");

            // Verify quote card renders its own Quote icon, label, distinct Info accent bar, and close button.
            composerQuotes.UpdateLayout();
            Drain();
            var quoteIcons = Descendants<HubIcon>(composerQuotes).Where(icon => string.Equals(icon.Kind, "Quote", StringComparison.Ordinal)).ToList();
            Assert(quoteIcons.Count == 1, $"expected 1 Quote HubIcon in ComposerQuotes, got {quoteIcons.Count}");
            var quoteAccentBrush = Descendants<Border>(composerQuotes).FirstOrDefault(b => Math.Abs(b.Width - 3.5) < 0.1)?.Background;
            var replyAccentBrush = Descendants<Border>(composerReply).FirstOrDefault(b => Math.Abs(b.Width - 3.5) < 0.1)?.Background;
            Assert(quoteAccentBrush is not null && replyAccentBrush is not null && !Equals(quoteAccentBrush, replyAccentBrush),
                "quote preview card accent brush must be distinct from reply preview bar");

            // Check live MentionPicker still ignores @ inside manually typed > lines, yet opens on @ outside > lines.
            composer.Focus();
            Drain();
            composer.Text = "> @Al";
            composer.CaretIndex = composer.Text.Length;
            Drain();
            Assert(!MentionPicker.GetIsOpen(composer), "MentionPicker opened on @ inside quoted > line");
            group.Draft = "@Char";
            composer.CaretIndex = composer.Text.Length;
            await Until(() => MentionPicker.GetIsOpen(composer));
            group.Draft = string.Empty;
            Drain();

            // Queue multiple quotes (including a long multi-line message) and individually remove the middle one via UI button.
            var longMsg = new MessageItemViewModel(bob,
                "第一段超长引用内容用于在窄窗口下验证单行截断效果并且确保发送时保留全部原文不丢字 @Alice\n第二行详细说明包含代码 `var x = 1;` 与完整上下文\n第三行结尾确认",
                rootTime.AddDays(32))
            {
                MessageId = Guid.NewGuid()
            };
            group.AppendTimeline(longMsg, longMsg.CreatedAt);
            group.QuoteCommand.Execute(r2);
            group.QuoteCommand.Execute(longMsg);
            Drain();
            Assert(group.PendingQuotes.Count == 3, $"expected 3 pending quotes, got {group.PendingQuotes.Count}");
            Assert(group.Draft.Length == 0, "multi-quote must keep Draft empty");
            var removeButtons = Descendants<Button>(composerQuotes).Where(b => b.Command is not null).ToList();
            Assert(removeButtons.Count == 3, $"expected 3 quote remove buttons, got {removeButtons.Count}");
            InvokeButton(removeButtons[1]);
            Drain();
            Assert(group.PendingQuotes.Count == 2 && group.PendingQuotes[0].SourceMessageId == r1.MessageId
                && group.PendingQuotes[1].SourceMessageId == longMsg.MessageId,
                "removing middle quote card did not keep the first and third quotes in order");
            Assert(composer.IsKeyboardFocused, "removing a quote card must return focus to Composer");

            // Quote-only send (empty Draft, non-empty PendingQuotes) must be enabled and format full un-truncated Markdown.
            channel.Sent.Clear();
            group.PendingQuotes.RemoveAt(1);
            Drain();
            Assert(group.Draft.Length == 0 && group.PendingQuotes.Count == 1, "setup for quote-only send failed");
            Assert(group.SendCommand.CanExecute(null), "SendCommand must be enabled for quote-only send");
            Assert(view.ComposerSendCommand.CanExecute(null), "ComposerSendCommand must be enabled for quote-only send");
            group.SendCommand.Execute(null);
            Drain();
            Assert(channel.Sent.Count == 1, $"expected 1 quote-only sent message, got {channel.Sent.Count}");
            Assert(channel.Sent[0].Body == expectedQuote, $"unexpected quote-only sent body: [{channel.Sent[0].Body}]");
            Assert(!channel.Sent[0].HasDisplayBody && channel.Sent[0].DisplayQuotes.Single().SourceMessageId == r1.MessageId,
                "quote-only sent bubble repeated its raw Markdown");
            Assert(channel.Sent[0].ParentMessageId is null && channel.Sent[0].ReplyToMessageId is null,
                "quote-only message must not carry ParentMessageId or ReplyToMessageId");
            Assert(channel.Sent[0].MentionIds.Count == 0, "quoted @Bob in quote-only send must not resolve as MentionId");
            Assert(group.PendingQuotes.Count == 0 && composerQuotesScroller.Visibility == Visibility.Collapsed,
                "PendingQuotes did not clear after quote-only send");
            Assert(!SelfMention.Matches(channel.Sent[0].Body, "Bob"), "SelfMention.Matches matched inside sent quote");
            Assert(!MentionText.Find(channel.Sent[0].Body, ["Alice", "Bob", "Charlie"], fallback: false).Any(),
                "MentionText.Find matched inside sent quote");

            // SelectionMenu quotes in the main timeline stay independent of reading a topic.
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
            Assert(group.Draft.Length == 0 && group.PendingQuotes.Count == 1 && group.ReplyTarget is null,
                "SelectionMenu 引用 did not queue an independent quote card");

            r1Body.Selection.Select(r1Body.Document.ContentStart, r1Body.Document.ContentStart);
            var beforeOpening = group.ChatItems.ToArray();
            await group.ThreadOpener(root);
            Drain();
            Assert(group.ChatItems.SequenceEqual(beforeOpening), "opening a topic changed the main timeline");
            r1Bubble = FindAncestor<Border>(r1Body, b => b.Name == "Bubble")!;
            InvokePopupControlService(r1Body);
            CheckMenuReplyAndQuote(r1Bubble.ContextMenu, group, r1, "after opening topic");
            r1Bubble.ContextMenu!.IsOpen = false;
            Drain();

            // End-to-end multi-quote + draft send from BubbleMenu -> explicit @Charlie -> Send (full body, no ReplyTarget).
            group.CancelReplyCommand.Execute(null);
            group.PendingQuotes.Clear();
            group.Draft = string.Empty;
            channel.Sent.Clear();
            InvokePopupControlService(r1Body);
            InvokeMenuItem(r1Bubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "引用")));
            Drain();
            group.QuoteCommand.Execute(longMsg);
            Drain();
            Assert(group.ReplyTarget is null && group.Draft.Length == 0 && group.PendingQuotes.Count == 2,
                "BubbleMenu 引用 + second quote did not queue 2 independent quotes cleanly");
            group.Draft = "@Charlie 请跟进";
            group.SendCommand.Execute(null);
            Drain();
            Assert(channel.Sent.Count == 1, $"expected 1 sent message, got {channel.Sent.Count}");
            var sentQuote = channel.Sent[0];
            var expectedCombined = GroupViewModel.FormatQuote(r1).TrimEnd('\n') + "\n\n"
                + GroupViewModel.FormatQuote(longMsg).TrimEnd('\n') + "\n\n@Charlie 请跟进";
            Assert(sentQuote.Body == expectedCombined, $"multi-quote sent body truncated or malformed: [{sentQuote.Body}]");
            Assert(sentQuote.DisplayQuotes.Count == 2 && sentQuote.DisplayBody == "@Charlie 请跟进",
                "multi-quote preview duplicated its source or lost the draft");
            Assert(sentQuote.ParentMessageId is null && sentQuote.ReplyToMessageId is null, "引用 message must not carry ParentMessageId or ReplyToMessageId");
            Assert(sentQuote.MentionIds.Count == 1 && sentQuote.MentionIds[0] == charlie.AgentId,
                $"expected only Charlie mention id, got [{string.Join(",", sentQuote.MentionIds)}]");

            // 6. Verify true 「回复」 + 「引用」 coexistence: separate bars, distinct accents, narrow & light/dark layout,
            // and sending preserves ParentMessageId + full Markdown quotes + isolated mentions.
            channel.Sent.Clear();
            group.PendingQuotes.Clear();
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
            group.QuoteCommand.Execute(longMsg);
            Drain();
            Assert(ReferenceEquals(group.ReplyTarget, root), "引用 silently altered an existing selected ReplyTarget");
            Assert(composerReply.Visibility == Visibility.Visible && composerQuotesScroller.Visibility == Visibility.Visible,
                "ComposerReply and ComposerQuotesScroller must coexist visibly");
            group.Draft = "@Alice 正式回复";
            Drain();

            // Verify geometry and capture real Light, Narrow Light, and Dark screenshots when requested.
            var appearance = new AppearanceManager(window);
            try
            {
                appearance.Apply(ThemeChoice.Light, false);
                window.Width = 900;
                window.Height = 560;
                VerifyReplyQuoteLayout(window, composerReply, composerQuotesScroller, "Light-900");
                if (screenshots is not null) Capture(window, Path.Combine(screenshots, "quote-composer-light-900.png"));

                window.Width = 480;
                window.Height = 560;
                VerifyReplyQuoteLayout(window, composerReply, composerQuotesScroller, "Light-480-Narrow");
                if (screenshots is not null) Capture(window, Path.Combine(screenshots, "quote-composer-light-480.png"));

                appearance.Apply(ThemeChoice.Dark, false);
                window.Width = 900;
                window.Height = 560;
                VerifyReplyQuoteLayout(window, composerReply, composerQuotesScroller, "Dark-900");
                if (screenshots is not null) Capture(window, Path.Combine(screenshots, "quote-composer-dark-900.png"));
            }
            finally
            {
                appearance.Apply(ThemeChoice.Light, false);
            }

            group.SendCommand.Execute(null);
            Drain();
            Assert(channel.Sent.Count == 1, $"expected 1 sent reply, got {channel.Sent.Count}");
            var sentReply = channel.Sent[0];
            Assert(sentReply.DisplayBody == "@Alice 正式回复" && sentReply.DisplayQuotes.Count == 2
                && sentReply.QuoteJumpTargetId == root.MessageId, "reply and quote presentation changed the direct target or draft");
            Assert(sentReply.ParentMessageId == root.MessageId, "true 回复 did not preserve ParentMessageId");
            Assert(sentReply.Body.StartsWith(expectedQuote + "\n\n", StringComparison.Ordinal)
                && sentReply.Body.EndsWith("\n\n@Alice 正式回复", StringComparison.Ordinal),
                $"coexisting reply+quote body malformed: [{sentReply.Body}]");
            Assert(sentReply.MentionIds.Count == 1 && sentReply.MentionIds[0] == alice.AgentId, "true 回复 lost @Alice mention");
            Assert(!sentReply.MentionIds.Contains(bob.AgentId!.Value), "quoted @Bob inside reply must not become MentionId");
            Assert(group.ReplyTarget is null && group.PendingQuotes.Count == 0, "reply+quote did not clear after send");

            // 7. Verify recovery & isolation: BranchConflict, detached failed send, canceled upload, reply retry,
            // and cross-conversation isolation never lose Draft or PendingQuotes and never dump raw Markdown into Draft.
            await VerifyRecoveryAndIsolationAsync(alice, bob, r1, longMsg);

            // Suppress unused rootReplacement analyzer notice while documenting its instance check
            _ = rootReplacement;
            Console.WriteLine("PASS: independent quote preview cards, multi-quote removal, quote-only send, reply coexistence, recovery/isolation, and mention isolation");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task VerifyRecoveryAndIsolationAsync(
        MemberViewModel alice,
        MemberViewModel bob,
        MessageItemViewModel q1Source,
        MessageItemViewModel q2Source)
    {
        var channel = new ProgrammableChannel();
        var group = new GroupViewModel("恢复校验群", "失败与取消恢复", [Colors.CadetBlue], [alice, bob], channel);
        var otherGroup = new GroupViewModel("隔离对照群", "跨会话不串引用", [Colors.SteelBlue], [alice], channel);

        // 7a. BranchConflict restores both original Draft (not raw Markdown) and both PendingQuotes in order.
        channel.NextOutcome = new SendOutcome(SendState.Failed, Error: "branch conflict", BranchConflict: true);
        group.QuoteCommand.Execute(q1Source);
        group.QuoteCommand.Execute(q2Source);
        group.Draft = "冲突后应保留正文";
        Assert(otherGroup.PendingQuotes.Count == 0, "PendingQuotes leaked into another GroupViewModel");
        group.SendCommand.Execute(null);
        await Until(() => group.PendingQuotes.Count == 2 && group.Draft == "冲突后应保留正文");
        Assert(!group.Draft.Contains("> Alice", StringComparison.Ordinal), "BranchConflict recovery leaked raw Markdown quote into Draft");
        Assert(group.PendingQuotes[0].SourceMessageId == q1Source.MessageId && group.PendingQuotes[1].SourceMessageId == q2Source.MessageId,
            "BranchConflict recovery altered PendingQuotes order");

        // 7b. Canceled upload (RestoreDraft) on a quote-only send restores PendingQuotes while keeping Draft empty.
        group.PendingQuotes.Clear();
        group.Draft = string.Empty;
        channel.NextOutcome = new SendOutcome(SendState.Failed, Error: "上传已取消", RestoreDraft: true);
        group.QuoteCommand.Execute(q1Source);
        group.SendCommand.Execute(null);
        await Until(() => group.PendingQuotes.Count == 1 && group.Composer.Notice == "上传已取消");
        Assert(group.Draft.Length == 0, $"quote-only RestoreDraft leaked text into Draft: [{group.Draft}]");

        // 7c. Detached failed send (e.g. branch switch) restores original Draft + PendingQuotes without raw Markdown.
        group.PendingQuotes.Clear();
        group.Draft = string.Empty;
        channel.NextOutcome = new SendOutcome(SendState.Failed, Error: "network failed");
        group.QuoteCommand.Execute(q2Source);
        group.Draft = "切分支前未发出正文";
        group.SendCommand.Execute(null);
        await Until(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.IsFailed));
        var failed = group.Items.OfType<MessageItemViewModel>().Last(m => m.IsFailed);
        group.RestoreDetachedSend(failed);
        Assert(group.Draft == "切分支前未发出正文", $"RestoreDetachedSend lost or corrupted Draft: [{group.Draft}]");
        Assert(group.PendingQuotes.Count == 1 && group.PendingQuotes[0].SourceMessageId == q2Source.MessageId,
            "RestoreDetachedSend failed to restore PendingQuotes");

        var beforeRetry = failed.Body;
        channel.NextOutcome = new SendOutcome(SendState.Received, Guid.NewGuid());
        failed.RetryCommand!.Execute(null);
        await Until(() => !failed.IsFailed && !failed.IsPending);
        Assert(ReferenceEquals(channel.Sent.Last(), failed) && failed.Body == beforeRetry
            && failed.DisplayBody == "切分支前未发出正文" && failed.DisplayQuotes.Single().SourceMessageId == q2Source.MessageId,
            "retry changed displayed quote, delivery body or identity");

        // Reply twice without opening a topic. Retry the first reply after the second is acknowledged.
        group.PendingQuotes.Clear();
        group.Draft = string.Empty;
        channel.Sent.Clear();
        var root = new MessageItemViewModel(alice, "Root", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
        var target = new MessageItemViewModel(bob, "Target", root.CreatedAt.AddSeconds(1))
        {
            MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ChatRoot = root
        };
        group.AppendTimeline(target, target.CreatedAt);
        var opens = 0;
        group.ThreadOpener = _ => { opens++; return Task.CompletedTask; };
        group.ReplyCommand.Execute(target);
        group.QuoteCommand.Execute(q1Source);
        group.Draft = "First reply";
        group.CancelReplyCommand.Execute(null);
        Assert(group.ReplyTarget is null && group.Draft == "First reply" && group.PendingQuotes.Count == 1,
            "canceling a reply changed the draft or quotes");
        group.ReplyCommand.Execute(target);
        channel.NextOutcome = new SendOutcome(SendState.Failed, Error: "network failed");
        group.SendCommand.Execute(null);
        var first = channel.Sent.Single();
        Assert(first.IsFailed && group.UnconfirmedTimelineMessages.Contains(first)
            && first.ChatRoot == root && first.ParentMessageId == root.MessageId && first.ReplyToMessageId == target.MessageId
            && first.ShowsChatRoot && first.ShowsReplyToText && first.DisplayQuotes.Count == 1,
            "failed reply lost its direct target, root or quote");
        channel.NextOutcome = new SendOutcome(SendState.Received, Guid.NewGuid());
        group.ReplyCommand.Execute(root);
        group.Draft = "Second reply";
        group.SendCommand.Execute(null);
        var second = channel.Sent[1];
        Assert(second.IsStored && second.ShowsChatRoot && !second.ShowsReplyToText,
            "direct reply to the root should show one topic link");
        channel.NextOutcome = new SendOutcome(SendState.Received, Guid.NewGuid());
        first.RetryCommand!.Execute(null);
        Assert(opens == 0 && channel.Sent.Count == 3 && channel.Sent[2] == first
            && first.IsStored && !group.UnconfirmedTimelineMessages.Contains(first)
            && first.ReplyToMessageId == target.MessageId && group.ChatItems.Count(item => item == first) == 1,
            "reply retry duplicated the local row, changed target or opened a topic");
    }

    private static void VerifyReplyQuoteLayout(Window window, FrameworkElement replyBar, ScrollViewer quotesScroller, string label)
    {
        window.UpdateLayout();
        Drain();
        Assert(replyBar.ActualHeight > 20 && quotesScroller.ActualHeight > 20,
            $"[{label}] reply or quote preview collapsed: reply={replyBar.ActualHeight:0.#}, quotes={quotesScroller.ActualHeight:0.#}");
        Assert(quotesScroller.ActualHeight <= quotesScroller.MaxHeight + 1,
            $"[{label}] quotes scroller exceeded MaxHeight: {quotesScroller.ActualHeight:0.#}");
        var replyRect = replyBar.TransformToVisual(window).TransformBounds(new Rect(0, 0, replyBar.ActualWidth, replyBar.ActualHeight));
        var quotesRect = quotesScroller.TransformToVisual(window).TransformBounds(new Rect(0, 0, quotesScroller.ActualWidth, quotesScroller.ActualHeight));
        Assert(replyRect.Bottom <= quotesRect.Top + 1,
            $"[{label}] ComposerReply overlapped ComposerQuotesScroller: replyBottom={replyRect.Bottom:0.#}, quotesTop={quotesRect.Top:0.#}");
        Assert(quotesRect.Right <= window.ActualWidth + 1,
            $"[{label}] ComposerQuotesScroller overflowed window width: right={quotesRect.Right:0.#}, win={window.ActualWidth:0.#}");
    }

    private static void InvokeButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        Drain();
        var root = (FrameworkElement)window.Content;
        var width = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        encoder.Save(stream);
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

    internal static void InvokePopupControlService(IInputElement target)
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

    private sealed class ProgrammableChannel : IMessageChannel
    {
        public List<MessageItemViewModel> Sent { get; } = [];
        public SendOutcome NextOutcome { get; set; } = new(SendState.Received);

        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent.Add(message);
            return Task.FromResult(NextOutcome);
        }
    }
}
