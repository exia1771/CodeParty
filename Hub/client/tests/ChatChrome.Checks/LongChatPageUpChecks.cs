using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

/// <summary>
/// Regression check (`--long-chat-pageup-only`) for reverse PageUp jump-back in long chats with
/// 5k–20k character collapsed messages. Previously, MessageBodyFold left collapsed long rows
/// unclamped (MaxHeight=+Infinity) until Loaded, causing newly realized plain-text/Markdown rows
/// (e.g. #270, #240) to spike ~+1450 DIP, trigger a forward VSP offset shift, and then collapse
/// ~-1230 DIP without scroll compensation — permanently bouncing PageUp backward (e.g. 276->283/292).
/// Synthetic content only — never user data.
/// </summary>
internal static class LongChatPageUpChecks
{
    private const int MessageCount = 300;
    private const int LongEvery = 10;
    private const int StepsPerDirection = 50;
    private const int ParagraphMin = 5000;
    private const int ParagraphMax = 20000;

    internal static void Run(int repeat = 1)
    {
        repeat = Math.Max(1, repeat);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = RunAsync(repeat);
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task RunAsync(int repeat)
    {
        for (var round = 1; round <= repeat; round++)
        {
            await RunRoundAsync(round, repeat);
        }

        Console.WriteLine($"PASS: long-chat reverse PageUp stability and body-fold checks passed ({repeat} round(s)).");
    }

    private static async Task RunRoundAsync(int round, int totalRounds)
    {
        var group = CreateGroup();
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = view,
            Width = 1000,
            Height = 800,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = $"Synthetic long-chat PageUp check (round {round}/{totalRounds})"
        };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await UntilAsync(() => !history.IsPreparing && history.IsLoaded && history.ActiveList is { IsLoaded: true }, 30000, "MessageHistory ready");
            await Task.Delay(250);

            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var panel = Descendants<VirtualizingPanel>(list).FirstOrDefault()
                ?? throw new InvalidOperationException("virtualizing panel not found");

            // Jump to top (matching LongChatBenchmark start).
            ReaderKey(list, Key.Home);
            viewer.ScrollToTop();
            await WaitDistinctFramesAsync(3);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            await Task.Delay(150);
            if (viewer.VerticalOffset > 1.0)
                throw new InvalidOperationException($"did not reach history top before PageDown: offset={viewer.VerticalOffset:F1}");

            var trackingPageUp = false;
            var maxOuterExtentJump = 0.0;
            viewer.ScrollChanged += (_, args) =>
            {
                if (!trackingPageUp || !ReferenceEquals(args.OriginalSource, viewer)) return;
                maxOuterExtentJump = Math.Max(maxOuterExtentJump, Math.Abs(args.ExtentHeightChange));
            };

            var downMoved = 0;
            var upMoved = 0;
            var failures = new List<string>();
            var keyStepTrace = new List<string>();

            for (var step = 0; step < StepsPerDirection * 2; step++)
            {
                var isDown = step < StepsPerDirection;
                if (!isDown) trackingPageUp = true;

                var beforeOffset = viewer.VerticalOffset;
                var beforeScrollable = viewer.ScrollableHeight;
                var beforeTop = VisibleTopIndex(panel, list, viewer);

                ReaderKey(list, isDown ? Key.PageDown : Key.PageUp);
                if (isDown) viewer.PageDown();
                else viewer.PageUp();
                await FlushAsync(viewer, DispatcherPriority.Render);
                await Task.Delay(30);
                await FlushAsync(viewer, DispatcherPriority.Input);

                var afterOffset = viewer.VerticalOffset;
                var afterTop = VisibleTopIndex(panel, list, viewer);
                var delta = afterOffset - beforeOffset;

                if (beforeTop >= 0 && afterTop >= 0)
                {
                    if (isDown)
                    {
                        if (afterTop < beforeTop)
                            failures.Add($"step {step} (PageDown): moved backward {beforeTop}->{afterTop}");
                        if (beforeScrollable - beforeOffset > 1.0 && afterTop == beforeTop && Math.Abs(delta) < 0.1)
                            failures.Add($"step {step} (PageDown): stalled before bottom (top={beforeTop}, off={beforeOffset:F1}/{beforeScrollable:F1})");
                        if (afterTop > beforeTop || delta > 0.1) downMoved++;
                    }
                    else
                    {
                        if (afterTop > beforeTop)
                            failures.Add($"step {step} (PageUp immediate): moved forward {beforeTop}->{afterTop} (off {beforeOffset:F1}->{afterOffset:F1})");
                        if (beforeOffset > 1.0 && beforeTop > 0 && afterTop == beforeTop && Math.Abs(delta) < 0.1)
                            failures.Add($"step {step} (PageUp): stalled before top (top={beforeTop}, off={beforeOffset:F1})");
                        if (afterTop < beforeTop || delta < -0.1) upMoved++;

                        // Verify settled position on the initial reverse PageUp steps (50..55, covering #290/#280/#270/#260)
                        // and on every step crossing a long message multiple of 30 (#240, #210, ...).
                        var checkSettle = step <= 55 || (beforeTop / 30 != afterTop / 30);
                        if (checkSettle)
                        {
                            await WaitDistinctFramesAsync(3);
                            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                            await Task.Delay(60);
                            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                            var settledTop = VisibleTopIndex(panel, list, viewer);
                            var settledOffset = viewer.VerticalOffset;
                            if (settledTop < 0 || settledTop > beforeTop)
                                failures.Add($"step {step} (PageUp settled): reversed forward {beforeTop}->{afterTop}(30ms)->{settledTop}(settled), off {beforeOffset:F1}->{afterOffset:F1}->{settledOffset:F1}");
                            if (step <= 55)
                                keyStepTrace.Add($"s{step}:{beforeTop}->{afterTop}/{settledTop}");
                        }
                    }
                }
                else if (afterTop < 0)
                {
                    failures.Add($"step {step}: lost visible top index (beforeTop={beforeTop}, off={beforeOffset:F1}->{afterOffset:F1})");
                }
            }

            trackingPageUp = false;
            await WaitDistinctFramesAsync(3);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            var finalTop = VisibleTopIndex(panel, list, viewer);
            var finalOffset = viewer.VerticalOffset;

            if (finalTop != 0 || finalOffset > 1.0)
                failures.Add($"50 PageUp steps did not return to top: finalTop={finalTop}, finalOffset={finalOffset:F1}");
            if (downMoved < 10 || upMoved < 10)
                failures.Add($"too few effective page moves: down={downMoved}, up={upMoved}");
            if (maxOuterExtentJump >= 500.0)
                failures.Add($"unclamped body-fold extent spike observed during PageUp: maxOuterExtentJump={maxOuterExtentJump:F1} DIP (>= 500 DIP)");

            // Verify a collapsed long message at top (index 0, 5k chars plain text) still expands and collapses cleanly.
            var firstMessage = group.Items.OfType<MessageItemViewModel>().First();
            var container = (FrameworkElement?)list.ItemContainerGenerator.ContainerFromItem(firstMessage)
                ?? throw new InvalidOperationException("first long message container not realized at top");
            var body = Descendants<SelectableMessage>(container).Single(item => item.Name == "BodyText");
            var viewport = (StackPanel)body.Parent;
            var toggle = Descendants<ToggleButton>(container).Single(item => item.Name == "BodyToggle");
            await UntilAsync(() => !RichText.GetIsPreparing(body) && toggle.IsVisible, 5000, "first long message fold toggle visible");
            var collapsedMax = viewport.MaxHeight;
            if (!double.IsFinite(collapsedMax) || collapsedMax <= 0 || collapsedMax > 400)
                failures.Add($"collapsed long message had unexpected MaxHeight={collapsedMax:F1}");

            var toggleProvider = (IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!;
            toggleProvider.Toggle();
            await WaitDistinctFramesAsync(2);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            if (!firstMessage.IsBodyExpanded || !double.IsPositiveInfinity(viewport.MaxHeight) || viewport.ActualHeight <= 400)
                failures.Add($"expanding long message failed (expanded={firstMessage.IsBodyExpanded}, maxH={viewport.MaxHeight:F1}, actualH={viewport.ActualHeight:F1})");

            toggleProvider.Toggle();
            await WaitDistinctFramesAsync(2);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            if (firstMessage.IsBodyExpanded || !double.IsFinite(viewport.MaxHeight) || Math.Abs(viewport.MaxHeight - collapsedMax) > 2.0)
                failures.Add($"collapsing long message failed (expanded={firstMessage.IsBodyExpanded}, maxH={viewport.MaxHeight:F1}, expected={collapsedMax:F1})");

            Console.WriteLine($"LONGCHAT_PAGEUP round={round}/{totalRounds}: downMoved={downMoved} upMoved={upMoved} " +
                $"finalTop={finalTop} finalOffset={finalOffset:F1} maxOuterExtentJump={maxOuterExtentJump:F1}DIP " +
                $"steps50_55=[{string.Join(", ", keyStepTrace)}] failures={failures.Count}");

            if (failures.Count > 0)
                throw new InvalidOperationException("LongChatPageUpChecks failed:\n  - " + string.Join("\n  - ", failures));
        }
        finally
        {
            window.Close();
            await FlushAsync(window, DispatcherPriority.ApplicationIdle);
        }
    }

    private static GroupViewModel CreateGroup()
    {
        var author = new MemberViewModel("固定测试好友", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("固定测试长聊天PageUp", "合成内容", [Colors.Teal, Colors.SteelBlue], [author], new Channel());
        var longLine = string.Concat(Enumerable.Repeat("固定合成长段落，用于测量 300 条历史下的滚动、布局与富文本解析。", 700));
        for (var index = 0; index < MessageCount; index++)
        {
            var body = index % LongEvery == 0
                ? longLine[..(ParagraphMin + index / LongEvery % 11 * 1500)]
                : $"固定合成第 {index + 1} 条消息，包含 @固定测试好友 与 `inline` 文本。";
            group.Append(new MessageItemViewModel(index % 3 == 0 ? null : author, body, DateTimeOffset.Now.AddMinutes(index)));
        }

        return group;
    }

    private static int VisibleTopIndex(VirtualizingPanel panel, ListBox list, ScrollViewer viewer)
    {
        var best = -1;
        foreach (UIElement child in panel.Children)
        {
            if (child is not FrameworkElement container || container.ActualHeight <= 0) continue;
            var index = list.ItemContainerGenerator.IndexFromContainer(container);
            if (index < 0) continue;
            try
            {
                var top = container.TranslatePoint(new Point(0, 0), viewer).Y;
                if (top + container.ActualHeight <= 1 || top >= viewer.ViewportHeight) continue;
                if (best < 0 || index < best) best = index;
            }
            catch (InvalidOperationException)
            {
            }
        }

        return best;
    }

    private static void ReaderKey(ListBox list, Key key)
    {
        var source = PresentationSource.FromVisual(list) ?? throw new InvalidOperationException("window disconnected");
        list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
    }

    private static Task WaitDistinctFramesAsync(int count)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = 0;
        var last = TimeSpan.MinValue;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            var rt = (args as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
            if (rt == last) return;
            last = rt;
            if (++seen >= count)
            {
                CompositionTarget.Rendering -= handler;
                tcs.TrySetResult();
            }
        };
        CompositionTarget.Rendering += handler;
        return tcs.Task;
    }

    private static async Task UntilAsync(Func<bool> condition, int timeoutMs, string description)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for: {description}");
            await Task.Delay(15);
        }
    }

    private static Task FlushAsync(DispatcherObject target, DispatcherPriority priority) =>
        target.Dispatcher.InvokeAsync(() => { }, priority).Task;

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
