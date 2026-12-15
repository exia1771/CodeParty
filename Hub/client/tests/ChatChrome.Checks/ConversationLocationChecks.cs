using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;

internal static class ConversationLocationChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var task = CheckAsync(output);
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        Console.WriteLine("PASS: actual main/inline-thread location marker, approval replies after rebinding and grouping, timer reset/expiry, window isolation, recycling/group/unload cleanup, clip, borderless theme tint and unchanged selection/layout");
    }

    private static async Task CheckAsync(string? output)
    {
        var group = Group();
        var host = new UiPhase1Checks.NavigatorHost(group);
        var chat = new ChatView { DataContext = host };
        var content = new Grid();
        content.Children.Add(chat);
        var window = new Window { Content = content, Width = 1080, Height = 740,
            ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic conversation location check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        Window? otherWindow = null;
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            await Until(() => !history.IsPreparing && history.ActiveList?.IsLoaded == true);
            var list = history.ActiveList!;
            var target = group.Items.OfType<MessageItemViewModel>().ElementAt(3);
            var viewer = Find<ScrollViewer>(list).First();
            var lastReply = list.Items.IndexOf(group.Thread!.Replies.Last());
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset <= 1 && list.ItemContainerGenerator.ContainerFromItem(target) is null
                && lastReply >= 0 && lastReply < list.Items.IndexOf(target),
                "cold navigation needs an unrealized tall message after an expanded thread");
            host.Navigate = (id, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assert(id == target.MessageId, "jump requested the wrong message");
                return Task.FromResult(new MessageNavigationTarget(group, target, null));
            };
            await chat.JumpToMessageAsync(group, target.MessageId!.Value);
            var firstRow = list.ItemContainerGenerator.ContainerFromItem(target) as FrameworkElement;
            Assert(host.NavigationCalls == 1 && Marker(list) is not null && firstRow is not null
                && firstRow.IsVisible && firstRow.ActualHeight > 0
                && Math.Abs(firstRow.TranslatePoint(default, viewer).Y - 24) <= 1,
                $"cold jump: host calls={host.NavigationCalls} marker={Marker(list) is not null} height={firstRow?.ActualHeight} viewport={viewer.ViewportHeight} top={firstRow?.TranslatePoint(default, viewer).Y}");

            // The completed jump must release the container. Repeat without a
            // marker, this time with the long message expanded beyond the viewport.
            target.IsBodyExpanded = true;
            await Layout();
            ChatScroll.ScrollToEnd(list);
            await Until(() => viewer.ScrollableHeight - viewer.VerticalOffset <= 1
                && list.ItemContainerGenerator.ContainerFromItem(target) is null);
            await ChatScroll.ScrollToElementAsync(list, target, null, CancellationToken.None, () => true, markLocation: false);
            await Layout();
            Assert(list.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement tall
                && tall.ActualHeight > viewer.ViewportHeight && Math.Abs(tall.TranslatePoint(default, viewer).Y - 24) <= 1,
                "expanded long message was not aligned to the requested inset");
            Assert(Marker(list) is null, "a reveal requested without a location mark still tinted the message");
            await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None, () => true);
            await Layout();
            var marker = Marker(list);
            Assert(marker is not null && !marker.IsHitTestVisible && !marker.Focusable, "actual main history did not expose a noninteractive location adorner");
            var container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(target);
            var originalSize = container.RenderSize;
            var body = Find<SelectableMessage>(container).First();
            // Focus from a click/double-click requests the whole tall RichTextBox. Its middle must stay put.
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + 260);
            await Layout();
            var middleOffset = viewer.VerticalOffset;
            ((TextBox)chat.FindName("Composer")).Focus();
            body.Focus();
            body.BringIntoView();
            await Layout();
            Assert(Math.Abs(viewer.VerticalOffset - middleOffset) < 1, "focusing the middle of a tall message scrolled it to the top");
            await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None, () => true);
            body.Selection.Select(body.Document.ContentStart, body.Document.ContentStart.GetPositionAtOffset(8)!);
            var selection = body.Selection.Text;
            var originalDocument = body.Document;
            ConversationLocationHighlight.Show(list, container, target);
            await Layout();
            Assert(container.RenderSize == originalSize && ReferenceEquals(body.Document, originalDocument) && body.Selection.Text == selection,
                "location marker changed message layout/document/selection");
            AssertClip(list, Marker(list)!);
            AssertSoftFill(list, Marker(list)!);
            Save(window, output, "conversation-search-location-main.png");

            // A second window sharing the message objects must remain unmarked.
            var other = new ChatView { DataContext = new ChatFixture(group) };
            otherWindow = new Window { Content = other, Width = 650, Height = 620, ShowActivated = false, ShowInTaskbar = false };
            otherWindow.Show();
            var otherHistory = (ChatHistoryHost)other.FindName("MessageHistory");
            await Until(() => !otherHistory.IsPreparing && otherHistory.ActiveList?.IsLoaded == true);
            Assert(Marker(otherHistory.ActiveList!) is null, "shared message highlighted in another window");

            await Task.Delay(1700);
            await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None, () => true);
            await Task.Delay(1600);
            Assert(Marker(list) is not null, "same-target jump did not restart the three-second marker");
            await Until(() => Marker(list) is null);
            await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None, () => true);
            var firstMarker = Marker(list);
            var next = group.Items.OfType<MessageItemViewModel>().ElementAt(5);
            await ChatScroll.ScrollToItemAsync(list, next, CancellationToken.None, () => true);
            Assert(Marker(list) is { } changed && !ReferenceEquals(changed, firstMarker) && Markers(list).Count() == 1,
                "new target left the old marker behind");

            var card = group.Items.OfType<InteractionCardViewModel>().Single();
            await ChatScroll.ScrollToItemAsync(list, card, CancellationToken.None, () => true);
            Assert(Marker(list) is not null && list.ItemContainerGenerator.ContainerFromItem(card) is FrameworkElement,
                "actual interaction card did not receive its location marker");
            await Layout();
            AssertSoftFill(list, Marker(list)!);
            Save(window, output, "conversation-search-location-card.png");

            // Dynamic palette resources update the marker without replacing the shared message.
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var resources = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(resources);
                try
                {
                    await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None, () => true);
                    await Layout();
                    marker = Marker(list)!;
                    var accent = (DependencyProperty)marker.GetType().GetField("AccentProperty", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
                    Assert(Equals(marker.GetValue(accent), list.FindResource("Brush.Accent")), "location marker ignored the active palette");
                    AssertSoftFill(list, marker);
                    Save(window, output, $"conversation-search-location-{palette.ToLowerInvariant()}.png");
                }
                finally { Application.Current.Resources.MergedDictionaries.Remove(resources); }
            }

            // Recycling changes the native row's DataContext; the previous message must lose its marker immediately.
            await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None, () => true);
            container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(target);
            container.DataContext = next;
            Assert(Marker(list) is null, "recycled container retained another message's marker");
            container.DataContext = target;
            await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None, () => true);
            host.SelectedGroup = Group();
            await Until(() => !history.IsPreparing && history.ActiveList is { IsLoaded: true } current
                && !ReferenceEquals(current, list) && ReferenceEquals(current.ItemsSource, host.SelectedGroup.ChatItems));
            Assert(Marker(list) is null && Marker(history.ActiveList!) is null, "switching groups retained a marker");
            host.SelectedGroup = group;
            await Until(() => !history.IsPreparing && ReferenceEquals(history.ActiveList?.ItemsSource, group.ChatItems));
            list = history.ActiveList!;
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                try { await ChatScroll.ScrollToItemAsync(list, target, cancellation.Token, () => true); }
                catch (OperationCanceledException) { }
                Assert(Marker(list) is null, "cancelled navigation displayed a location marker");
            }
            try { await ChatScroll.ScrollToItemAsync(list, new object(), CancellationToken.None, () => true); }
            catch (OperationCanceledException) { }
            Assert(Marker(list) is null, "failed navigation displayed a location marker");

            // Threads unfold inline (2026-11-02): a reply is located inside its root's row of the same timeline.
            var reply = group.Thread!.Replies.OfType<MessageItemViewModel>().ElementAt(6);
            Assert(await ChatView.RevealInlineReplyAsync(list, group.Thread, reply, CancellationToken.None, () => true, markLocation: false),
                "an unmarked inline reply could not be revealed");
            await Layout();
            Assert(Marker(list) is null, "expanding/revealing a reply without a location request still tinted it");
            Assert(await ChatView.RevealInlineReplyAsync(list, group.Thread, reply, CancellationToken.None, () => true), "inline thread reply could not be revealed");
            await Layout();
            var replyMarker = Marker(list);
            var replyElement = list.ItemContainerGenerator.ContainerFromItem(reply) as FrameworkElement
                ?? throw new InvalidOperationException("inline thread reply container was not realized");
            Assert(replyMarker is not null && replyElement.ActualHeight > 20, "actual inline thread reply was not marked");
            var replyTop = replyElement.TranslatePoint(default, viewer).Y;
            Assert(replyTop >= 55 && replyTop + Math.Min(32, replyElement.ActualHeight) <= viewer.ViewportHeight + 1,
                "reply highlight appeared outside the usable viewport below the sticky header");
            var earlierReply = group.Thread.Replies.OfType<MessageItemViewModel>().First();
            if (list.ItemContainerGenerator.ContainerFromItem(earlierReply) is FrameworkElement earlierContainer
                && Find<SelectableMessage>(earlierContainer).FirstOrDefault() is { } earlierBody)
            {
                await Until(() => !RichText.GetIsPreparing(earlierBody));
                if (earlierBody.TranslatePoint(default, viewer).Y + earlierBody.ActualHeight <= 0)
                {
                    replyTop = replyElement.TranslatePoint(default, viewer).Y;
                    using (ChatScroll.HoldContentUpdate(earlierBody))
                        earlierBody.Document.Blocks.Add(new Paragraph(new Run(string.Join('\n', Enumerable.Repeat("SYNTHETIC_PRECEDING_REPLY_CHUNK", 30)))));
                    for (var attempt = 0; attempt < 6; attempt++)
                    {
                        await NativeFrame(list);
                        if (attempt > 0 && Math.Abs(replyElement.TranslatePoint(default, viewer).Y - replyTop) < 1) break;
                    }
                    Assert(Math.Abs(replyElement.TranslatePoint(default, viewer).Y - replyTop) < 1,
                        "a preceding reply's progressive chunk moved the later reply being read");
                }
            }

            var replyBody = Find<SelectableMessage>(replyElement).First();
            var preparing = typeof(RichText).GetMethod("SetPreparing", BindingFlags.Static | BindingFlags.NonPublic)!;
            preparing.Invoke(null, [replyBody, true]);
            var waitingForChunk = ChatView.RevealInlineReplyAsync(list, group.Thread, reply, CancellationToken.None, () => true);
            await Task.Delay(50);
            Assert(!waitingForChunk.IsCompleted && Marker(list) is null, "navigation highlighted a target before its first semantic chunk was ready");
            using (ChatScroll.HoldContentUpdate(replyBody))
                replyBody.Document.Blocks.Add(new Paragraph(new Run(string.Join('\n', Enumerable.Repeat("SYNTHETIC_LONG_REPLY_FIRST_CHUNK", 140)))));
            preparing.Invoke(null, [replyBody, false]);
            Assert(await waitingForChunk, "navigation did not finish after the long target's first semantic chunk became ready");
            await Layout();
            replyMarker = Marker(list);
            AssertClip(list, replyMarker!);
            AssertSoftFill(list, replyMarker!);
            Save(window, output, "conversation-search-location-thread.png");
            await Until(() => Marker(list) is null);
            Assert(await ChatView.RevealInlineReplyAsync(list, group.Thread, reply, CancellationToken.None, () => true), "inline thread reply could not be revealed again");
            group.Thread = null;
            await Layout();
            Assert(Marker(list) is null, "folding the thread retained its reply marker");

            // A non-message card's thread is hosted below that outer row, not below a detached plain root.
            var cardRoot = new MessageItemViewModel(null, "SYNTHETIC_CARD_ROOT", DateTimeOffset.UtcNow) { MessageId = card.MessageId };
            var cardThread = new ThreadViewModel(cardRoot, group.Name, new Channel(), _ => []) { IsLoading = false, TimelineRoot = card };
            for (var index = 0; index < 9; index++)
                cardThread.Append(new MessageItemViewModel(null, "SYNTHETIC_CARD_REPLY_" + index, DateTimeOffset.UtcNow)
                    { MessageId = Guid.NewGuid(), ParentMessageId = card.MessageId });
            group.Thread = cardThread;
            var cardReply = cardThread.Replies.OfType<MessageItemViewModel>().ElementAt(6);
            bool HasOrderedCardReplies(ChatItemViewModel owner)
            {
                var messages = group.ChatItems.OfType<MessageItemViewModel>().ToArray();
                return group.ChatItems.IndexOf(owner) >= 0
                    && group.ChatItems.IndexOf(owner) < group.ChatItems.IndexOf(cardReply)
                    && messages.Where(m => m.ParentMessageId == card.MessageId).SequenceEqual(cardThread.Replies)
                    && group.ChatItems.Skip(group.ChatItems.IndexOf(owner) + 1).Take(cardThread.Replies.Count)
                        .SequenceEqual(cardThread.Replies)
                    && !group.ChatItems.OfType<FlatThreadBarViewModel>().Any(bar => bar.Root.MessageId == card.MessageId);
            }
            Assert(HasOrderedCardReplies(card),
                "a card must project its replies once in order, without an extra thread bar");
            Assert(await ChatView.RevealInlineReplyAsync(list, cardThread, cardReply, CancellationToken.None, () => true), "card-owned reply could not be revealed through its outer row");
            await Layout();
            var cardReplyElement = list.ItemContainerGenerator.ContainerFromItem(cardReply) as FrameworkElement
                ?? throw new InvalidOperationException("card-owned reply container was not realized");
            var cardReplyTop = cardReplyElement.TranslatePoint(default, viewer).Y;
            Assert(Marker(list) is not null && cardReplyTop >= 55 && cardReplyTop + Math.Min(32, cardReplyElement.ActualHeight) <= viewer.ViewportHeight + 1,
                "card-owned reply was not inside the usable viewport");
            AssertSoftFill(list, Marker(list)!);
            Save(window, output, "conversation-search-location-card-reply.png");
            var reboundCardRoot = new MessageItemViewModel(null, "SYNTHETIC_CARD_ROOT_REBOUND", DateTimeOffset.UtcNow) { MessageId = card.MessageId };
            typeof(ThreadViewModel).GetMethod("RebindRoot", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cardThread, [reboundCardRoot]);
            Assert(group.ChatStream.DisplayParent(cardReply.MessageId!.Value) == reboundCardRoot,
                "card reply navigation retained the original plain root after rebinding");
            Assert(await ChatView.RevealInlineReplyAsync(list, cardThread, cardReply, CancellationToken.None, () => true),
                "a second navigation to the same card's reply lost its re-bound plain root");
            group.Items.Add(ApprovalRunChecks.Card(1));
            group.Items.Add(ApprovalRunChecks.Card(2));
            var run = group.ChatItems.OfType<ApprovalRunViewModel>().Single();
            Assert(cardThread.TimelineRoot == run && HasOrderedCardReplies(run),
                "regrouping approvals lost or duplicated the original card thread");
            reboundCardRoot.IsThreadFolded = true;
            await Layout();
            Assert(!list.Items.Contains(cardReply) && Marker(list) is null, "folded approval replies retained a visible row or marker");
            await chat.NavigateFromListAsync(new ChatNavigationTarget(MessageId: cardReply.MessageId));
            await Layout();
            Assert(group.ChatStream.ResolveDisplayItem(cardReply.MessageId.Value) == cardReply && Marker(list) is not null,
                "navigation did not reopen and highlight the grouped card's exact reply");

            // Exercise real progressive RichText, including first-row realization after Home. Newly
            // scheduled chunks must not capture the old end viewport while ScrollViewer defers Home.
            var progressive = new GroupViewModel("合成渐进渲染滚动", "固定测试", [Colors.Teal], [], new Channel());
            for (var index = 0; index < 40; index++)
                progressive.Append(new MessageItemViewModel(null, index == 0
                    ? string.Concat(Enumerable.Repeat("SYNTHETIC_LONG_HOME_CONTENT ", 850)) : "SYNTHETIC_HOME_ROW_" + index,
                    DateTimeOffset.UtcNow.AddSeconds(index)) { MessageId = Guid.NewGuid() });
            host.SelectedGroup = progressive;
            await Until(() => !history.IsPreparing && history.ActiveList?.IsLoaded == true);
            list = history.ActiveList!;
            viewer = Find<ScrollViewer>(list).First();
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list), Environment.TickCount, Key.Home)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            viewer.ScrollToTop();
            await Task.Delay(200);
            await Layout();
            Assert(viewer.VerticalOffset <= 1, "real progressive first-row content pulled the reader away from Home");
            viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            viewer.ScrollToVerticalOffset(180);
            await Layout();
            var readerOffset = viewer.VerticalOffset;
            await Task.Delay(200);
            await Layout();
            Assert(Math.Abs(viewer.VerticalOffset - readerOffset) <= 1 && viewer.ScrollableHeight - viewer.VerticalOffset > 100,
                "late progressive content moved a wheel-selected history position or resumed end following");
            var firstProgressiveRow = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(progressive.Items[0]);
            var progressiveBody = Find<SelectableMessage>(firstProgressiveRow).First();
            var appendContent = typeof(SelectableMessage).GetMethod("AppendDocumentContent", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using (ChatScroll.HoldContentUpdate(progressiveBody))
                appendContent.Invoke(progressiveBody, [(Action)(() => progressiveBody.Document.Blocks.Add(new Paragraph(new Run("SYNTHETIC_LATE_APPEND"))))]);
            // A caret request can arrive after EndChange and scope disposal on the next queued
            // renderer turn. It must not scroll this reader back to the start of the long body.
            await progressiveBody.Dispatcher.InvokeAsync(() => progressiveBody.BringIntoView(new Rect(0, 0, 12, 12)), DispatcherPriority.Background);
            await Layout();
            Assert(Math.Abs(viewer.VerticalOffset - readerOffset) <= 1,
                "a queued bounded caret request from a renderer append moved the reader's wheel-selected position");

            var ownUpdate = ChatScroll.HoldContentUpdate(progressiveBody);
            ownUpdate.Dispose();
            progressiveBody.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(progressiveBody), Environment.TickCount, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            progressiveBody.BringIntoView(new Rect(0, 0, 12, 12));
            await Layout();
            Assert(viewer.VerticalOffset < readerOffset - 1, "real keyboard input did not restore ordinary bounded body navigation after a renderer update");
            var beforePage = viewer.VerticalOffset;
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list), Environment.TickCount, Key.PageDown)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            viewer.PageDown();
            using (ChatScroll.HoldContentUpdate(progressiveBody))
                appendContent.Invoke(progressiveBody, [(Action)(() => progressiveBody.Document.Blocks.Add(new Paragraph(new Run("SYNTHETIC_APPEND_DURING_PAGE_DOWN"))))]);
            await Task.Delay(80);
            await Layout();
            Assert(viewer.VerticalOffset > beforePage + 1, "a renderer append swallowed the reader's deferred PageDown command");
        }
        finally { otherWindow?.Close(); window.Close(); }
    }

    private static void AssertSoftFill(ListBox list, Adorner marker)
    {
        var drawing = VisualTreeHelper.GetDrawing(marker);
        Assert(drawing is not null, "location marker has no rendered fill");
        var geometry = GeometryDrawings(drawing!).ToArray();
        Assert(geometry.Length == 1 && geometry.All(entry => entry.Drawing.Pen is null),
            "location highlight must draw a soft fill without any dark/accent outline");
        var fill = geometry[0];
        var expected = SystemParameters.HighContrast ? SystemColors.HighlightBrush : (Brush)list.FindResource("Brush.Accent");
        Assert(fill.Drawing.Brush is SolidColorBrush actual && expected is SolidColorBrush theme && actual.Color == theme.Color,
            "location tint did not follow its theme/system highlight color");
        Assert(fill.Opacity > 0.08 && fill.Opacity <= 0.15,
            "location tint is too opaque to preserve message/selection readability");
    }
    private static IEnumerable<(GeometryDrawing Drawing, double Opacity)> GeometryDrawings(Drawing drawing, double opacity = 1)
    {
        if (drawing is GeometryDrawing geometry) yield return (geometry, opacity);
        if (drawing is not DrawingGroup group) yield break;
        foreach (var child in group.Children)
            foreach (var entry in GeometryDrawings(child, opacity * group.Opacity)) yield return entry;
    }
    private static void AssertClip(ListBox list, Adorner marker)
    {
        var viewport = Find<ScrollContentPresenter>(list).First();
        var expected = new Rect(viewport.TranslatePoint(default, list), viewport.RenderSize);
        var drawing = VisualTreeHelper.GetDrawing(marker);
        Assert(drawing is not null && Clips(drawing).Any(clip => clip.Bounds == expected), "tall message marker is not explicitly clipped to its own scroll viewport");
    }
    private static IEnumerable<Geometry> Clips(Drawing drawing)
    {
        if (drawing is not DrawingGroup group) yield break;
        if (group.ClipGeometry is { } clip) yield return clip;
        foreach (var child in group.Children) foreach (var geometry in Clips(child)) yield return geometry;
    }
    private static IEnumerable<Adorner> Markers(ListBox list) =>
        (AdornerLayer.GetAdornerLayer(list)?.GetAdorners(list) ?? []).Where(adorner => adorner.GetType().Name == "LocationAdorner");
    private static Adorner? Marker(ListBox list) => Markers(list).SingleOrDefault();
    private static GroupViewModel Group()
    {
        var group = new GroupViewModel("定位高亮合成群", "固定合成消息", [Colors.Teal, Colors.CadetBlue], [], new Channel());
        for (var index = 0; index < 32; index++)
            group.Append(new MessageItemViewModel(null, index == 3 ? string.Join("\n", Enumerable.Repeat("很长的固定合成消息，定位应保留文本选择且高亮不越过消息列表。", 65)) : $"固定合成历史消息 {index}", DateTimeOffset.Now.AddMinutes(index)) { MessageId = Guid.NewGuid() });
        group.Items.Add(ApprovalRunChecks.Card(0));
        var root = group.Items.OfType<MessageItemViewModel>().First();
        group.Thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        for (var index = 0; index < 18; index++)
            group.Thread.Append(new MessageItemViewModel(null, $"固定合成话题回复 {index}", DateTimeOffset.Now.AddMinutes(index))
                { MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, SupportsReply = false });
        return group;
    }
    private static async Task Layout() { await Task.Delay(40); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static async Task NativeFrame(FrameworkElement element)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            CompositionTarget.Rendering -= handler;
            element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ready.TrySetResult());
        };
        CompositionTarget.Rendering += handler;
        try { element.InvalidateVisual(); await ready.Task.WaitAsync(TimeSpan.FromSeconds(6)); }
        finally { CompositionTarget.Rendering -= handler; }
    }
    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(16);
        Assert(condition(), "timed out waiting for native location marker state");
        await Layout();
    }
    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T found) yield return found;
            foreach (var nested in Find<T>(child)) yield return nested;
        }
    }
    private static void Save(Window window, string? output, string name)
    {
        if (output is null) return;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name)); encoder.Save(stream);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
