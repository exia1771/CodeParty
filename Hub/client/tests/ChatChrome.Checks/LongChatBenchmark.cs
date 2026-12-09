using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

/// <summary>
/// Repeatable long-chat measurement (`--long-chat-perf`): 300 messages, every tenth one a
/// 5k–20k character single paragraph, then 50 PageDown + 50 PageUp steps. Displacement is read
/// after a natural frame (VSP rebases offsets when estimated heights change), so direction is
/// asserted on the visible row index, not raw offset. The full-run longest frame gap is the
/// conservative PASS metric (≤100 ms); an active-window value is printed too.
/// Synthetic content only — never user data.
/// </summary>
internal static class LongChatBenchmark
{
    private const int MessageCount = 300;
    private const int LongEvery = 10;
    private const int StepsPerDirection = 50;
    private const double FrameLimitMs = 100;
    private const int ParagraphMin = 5000;
    private const int ParagraphMax = 20000;

    public static int Run(bool profile = false)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var run = RunAsync(profile);
        _ = run.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        return run.GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(bool profile)
    {
        var (group, minChars, maxChars, longCount) = CreateGroup();
        if (minChars != ParagraphMin || maxChars != ParagraphMax || longCount != MessageCount / LongEvery)
        {
            throw new InvalidOperationException(
                $"long paragraph coverage is wrong: min={minChars}, max={maxChars}, count={longCount}");
        }

        var fixture = new ChatFixture(group);
        var view = new ChatView { DataContext = fixture };
        var window = new Window
        {
            Content = view, Width = 1000, Height = 800, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic long chat — no user data"
        };
        var prepare = Stopwatch.StartNew();
        EnableDiagnostics(profile);
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await UntilAsync(() => !history.IsPreparing && history.IsLoaded, 30000);
            prepare.Stop();
            await Task.Delay(300);

            var list = Descendants<ListBox>(view).First();
            var viewer = Descendants<ScrollViewer>(list).First();
            var panel = Descendants<VirtualizingPanel>(list).FirstOrDefault()
                ?? throw new InvalidOperationException("virtualizing panel not found");
            _ = VisibleTopIndex(panel, list, viewer); // JIT warm-up, not part of the samples
            ReaderKey(list, Key.Home);
            var followsAfterHome = ChatScroll.FollowsEnd(list);
            viewer.ScrollToTop();
            await Task.Delay(200);
            if (viewer.VerticalOffset > 1)
            {
                if (profile) Diagnostics();
                throw new InvalidOperationException($"reader gesture did not reach history top: offset={viewer.VerticalOffset:F1}, extent={viewer.ScrollableHeight:F1}, follows_after_key={followsAfterHome}, follows_now={ChatScroll.FollowsEnd(list)}");
            }

            var gaps = new List<double>();
            var activeGaps = new List<double>();
            var topSamples = new List<double>();
            var samples = new List<(double Gap, int Step, double Delta)>();
            var steps = new List<double>();
            var step = -1;
            var moved = 0;
            var downMoved = 0;
            var upMoved = 0;
            var maxOffset = 0d;
            var maxTop = 0;
            var previousOffset = viewer.VerticalOffset;
            var last = Stopwatch.GetTimestamp();
            var windowOpen = false;
            var stillFrames = 0;
            EventHandler render = (_, _) =>
            {
                var now = Stopwatch.GetTimestamp();
                var gap = (now - last) * 1000.0 / Stopwatch.Frequency;
                var delta = viewer.VerticalOffset - previousOffset;
                previousOffset = viewer.VerticalOffset;
                last = now;
                gaps.Add(gap);
                samples.Add((gap, step, delta));
                if (!windowOpen) return;
                // Keep the active window until the page gesture has settled: three frames
                // without movement. Idle delay after that is excluded from the extra metric only.
                activeGaps.Add(gap);
                if (Math.Abs(delta) < .01) stillFrames++;
                else stillFrames = 0;
                if (stillFrames >= 3) windowOpen = false;
            };
            CompositionTarget.Rendering += render;
            var diagnostics = new List<string>();
            var scroll = Stopwatch.StartNew();
            for (var index = 0; index < StepsPerDirection * 2; index++)
            {
                step = index;
                var before = viewer.VerticalOffset;
                var beforeTop = VisibleTopIndexTimed(panel, list, viewer, topSamples);
                var extentBefore = viewer.ScrollableHeight;
                windowOpen = true;
                stillFrames = 0;
                var work = Stopwatch.StartNew();
                // ChatScroll.OnKeyDown only declares the reading gesture (no page command); the
                // explicit PageDown/PageUp below is the one real page scroll.
                ReaderKey(list, index < StepsPerDirection ? Key.PageDown : Key.PageUp);
                if (index < StepsPerDirection) viewer.PageDown();
                else viewer.PageUp();
                await FlushAsync(viewer, DispatcherPriority.Render);
                steps.Add(work.Elapsed.TotalMilliseconds);

                // Read displacement after the natural frame/legacy 30 ms wait: VSP may rebase
                // offsets when estimated heights settle, and reading before layout reports zero.
                // The page gesture's scroll/layout turn can still be queued below Normal priority;
                // yield at Input so the sample observes the gesture outcome, not an in-flight layout.
                await Task.Delay(30);
                await FlushAsync(viewer, DispatcherPriority.Input);
                var after = viewer.VerticalOffset;
                var afterTop = VisibleTopIndexTimed(panel, list, viewer, topSamples);
                var extentAfter = viewer.ScrollableHeight;
                var delta = after - before;
                maxOffset = Math.Max(maxOffset, after);
                if (afterTop >= 0) maxTop = Math.Max(maxTop, afterTop);

                if (beforeTop >= 0 && afterTop >= 0)
                {
                    if (index < StepsPerDirection)
                    {
                        if (afterTop < beforeTop)
                            throw new InvalidOperationException($"PageDown moved the visible history backward at step {index}: {beforeTop}->{afterTop}");
                        if (beforeTop < list.Items.Count - 1 && afterTop == beforeTop && Math.Abs(delta) < .1)
                            throw new InvalidOperationException($"PageDown did not move before the last row at step {index}: top={beforeTop}, offset={before:F1}/{extentBefore:F1}");
                        if (afterTop > beforeTop || delta > .1) downMoved++;
                    }
                    else
                    {
                        if (afterTop > beforeTop)
                            throw new InvalidOperationException($"PageUp moved the visible history forward at step {index}: {beforeTop}->{afterTop}");
                        if (beforeTop > 0 && afterTop == beforeTop && Math.Abs(delta) < .1)
                            throw new InvalidOperationException($"PageUp did not move before the first row at step {index}: top={beforeTop}, offset={before:F1}");
                        if (afterTop < beforeTop || delta < -.1) upMoved++;
                    }
                }

                // A raw offset reversal with a nondecreasing visible row index is a VSP rebase,
                // not content moving backward; print the evidence instead of failing on it.
                if ((index < StepsPerDirection && delta < -1 && afterTop >= beforeTop)
                    || (index >= StepsPerDirection && delta > 1 && afterTop <= beforeTop))
                {
                    diagnostics.Add($"offset_rebase step={index} offset={before:F1}->{after:F1} " +
                        $"extent={extentBefore:F1}->{extentAfter:F1} top={beforeTop}->{afterTop}");
                }

                if (afterTop != beforeTop || Math.Abs(delta) > .1) moved++;
            }

            scroll.Stop();
            CompositionTarget.Rendering -= render;
            foreach (var diagnostic in diagnostics) Console.WriteLine(diagnostic);
            if (gaps.Count == 0) throw new InvalidOperationException("no rendered frames were sampled during the page loop");
            var longest = gaps.DefaultIfEmpty(0).Max();
            var activeLongest = activeGaps.DefaultIfEmpty(0).Max();
            var p95 = Percentile(gaps, 0.95);
            var worst = samples.MaxBy(sample => sample.Gap);
            var finalTop = VisibleTopIndexTimed(panel, list, viewer, topSamples);

            var topSampleMax = topSamples.DefaultIfEmpty(0).Max();
            if (topSampleMax > 8)
                throw new InvalidOperationException($"top-index sampling itself is too slow: max={topSampleMax:F2}ms, count={topSamples.Count}");
            if (finalTop != 0) throw new InvalidOperationException($"50 PageUp steps did not return to the first row: top={finalTop}, offset={viewer.VerticalOffset:F1}");
            if (downMoved < 10 || upMoved < 10)
                throw new InvalidOperationException($"too few effective page moves: down={downMoved}, up={upMoved}");
            if (maxTop < Math.Min(50, list.Items.Count - 1))
                throw new InvalidOperationException($"did not traverse enough rows: max_top={maxTop}, count={list.Items.Count}");

            if (profile) Diagnostics();
            Console.WriteLine($"longchat={MessageCount} steps={StepsPerDirection * 2} " +
                $"paragraph_chars={minChars}-{maxChars} long_count={longCount} prepare_ms={prepare.Elapsed.TotalMilliseconds:F1} " +
                $"scroll_ms={scroll.Elapsed.TotalMilliseconds:F1} frames={gaps.Count} " +
                $"frame_p50={Percentile(gaps, 0.50):F2} frame_p95={p95:F2} longest_frame_gap_ms={longest:F2} " +
                $"active_longest_frame_gap_ms={activeLongest:F2} active_frames={activeGaps.Count} " +
                $"step_p95_ms={Percentile(steps, .95):F2} step_max_ms={steps.Max():F2} moved_steps={moved} " +
                $"down_moved={downMoved} up_moved={upMoved} max_offset={maxOffset:F1} max_top={maxTop} final_offset={viewer.VerticalOffset:F1} final_top={finalTop} " +
                $"worst_gap_step={worst.Step} worst_gap_offset_delta={worst.Delta:F1} " +
                $"top_sample_count={topSamples.Count} top_sample_max_ms={topSampleMax:F2} top_sample_total_ms={topSamples.Sum():F2} " +
                $"cache={VirtualizingPanel.GetCacheLength(list).CacheBeforeViewport:F0},{VirtualizingPanel.GetCacheLength(list).CacheAfterViewport:F0}:{VirtualizingPanel.GetCacheLengthUnit(list)} " +
                $"frame_limit_ms={FrameLimitMs:F0} " + (longest <= FrameLimitMs ? "PASS" : "FAIL"));
            window.Close();
            // Functional cases run after the timed scene so they cannot warm the perf caches.
            await CheckFunctionalAsync();
            return longest <= FrameLimitMs ? 0 : 1;
        }
        finally
        {
            window.Close();
            EnableDiagnostics(false);
        }
    }

    private static (GroupViewModel Group, int MinChars, int MaxChars, int LongCount) CreateGroup()
    {
        var group = NewGroup("固定测试长聊天");
        var author = Author();
        var longLine = string.Concat(Enumerable.Repeat("固定合成长段落，用于测量 300 条历史下的滚动、布局与富文本解析。", 700));
        var min = int.MaxValue;
        var max = 0;
        var longCount = 0;
        for (var index = 0; index < MessageCount; index++)
        {
            // Every tenth message is one single paragraph at a discrete 5k–20k length.
            var body = index % LongEvery == 0
                ? longLine[..(ParagraphMin + index / LongEvery % 11 * 1500)]
                : $"固定合成第 {index + 1} 条消息，包含 @固定测试好友 与 `inline` 文本。";
            if (index % LongEvery == 0)
            {
                longCount++;
                min = Math.Min(min, body.Length);
                max = Math.Max(max, body.Length);
            }

            group.Append(new MessageItemViewModel(index % 3 == 0 ? null : author, body, DateTimeOffset.Now.AddMinutes(index)));
        }

        return (group, min, max, longCount);
    }

    /// <summary>Functional coverage that must not silently change the single-paragraph perf scene.</summary>
    private static async Task CheckFunctionalAsync()
    {
        var prefix = string.Concat(Enumerable.Repeat("固定合成多块正文段落，用于 4k 以上的渐进渲染。", 300));
        const string tail = "【多块末尾】";
        var multiBlock = prefix + "\n\n## 固定标题\n\n- 列表一\n- 列表二\n\n```csharp\nvar sample = 1;\n```\n\n"
            + "| 列A | 列B |\n| --- | --- |\n| 1 | 2 |\n\n[固定链接](https://example.com/fixed)\n\n" + tail;
        var multiGroup = NewGroup("固定测试多块长文");
        // Non-null author keeps RichText.IsPlainText=false: this case covers rich multi-block markdown,
        // not the own-message plain-text path (Author is null => IsMine => IsPlainText).
        var multiMessage = new MessageItemViewModel(Author(), multiBlock, DateTimeOffset.Now);
        multiGroup.Append(multiMessage);
        var multiView = await ShowAsync(multiGroup);
        try
        {
            var selectable = Descendants<SelectableMessage>(multiView).FirstOrDefault();
            if (selectable is null) throw new InvalidOperationException("multi-block long message has no selectable body");
            // RichText.GetText is the input attached property, not evidence that rendering finished.
            await UntilAsync(() => selectable.Document.Blocks.Count >= 6 && RenderedText(selectable).Contains(tail, StringComparison.Ordinal), 15000);
            var rendered = RenderedText(selectable);
            if (!rendered.Contains("var sample = 1;", StringComparison.Ordinal)
                || !rendered.Contains("列A", StringComparison.Ordinal)
                || !rendered.Contains("固定链接", StringComparison.Ordinal))
                throw new InvalidOperationException("multi-block long message lost semantic blocks or the tail");
            Console.WriteLine($"PASS: longchat multi-block progressive, blocks={selectable.Document.Blocks.Count}, rendered_chars={rendered.Length}");
        }
        finally
        {
            Close(multiView);
        }

        var consecutiveGroup = NewGroup("固定测试连续长消息");
        var consecutive = new List<MessageItemViewModel>();
        for (var index = 0; index < 3; index++)
        {
            var marker = $"【连续末尾-{index + 1}】";
            var text = string.Concat(Enumerable.Repeat($"固定合成连续长消息 {index + 1}。", 500 * (index + 1))) + "\n\n" + marker;
            var message = new MessageItemViewModel(index == 0 ? null : Author(), text, DateTimeOffset.Now.AddMinutes(index));
            consecutive.Add(message);
            consecutiveGroup.Append(message);
        }

        var consecutiveView = await ShowAsync(consecutiveGroup);
        try
        {
            var list = Descendants<ListBox>(consecutiveView).First();
            foreach (var order in new[] { new[] { 0, 1, 2 }, new[] { 2, 1, 0 } })
            {
                foreach (var index in order)
                {
                    var message = consecutive[index];
                    var container = await EnsureContainerAsync(list, message);
                    var selectable = Descendants<SelectableMessage>(container).FirstOrDefault()
                        ?? throw new InvalidOperationException($"consecutive long message {index + 1} has no selectable body");
                    var marker = $"【连续末尾-{index + 1}】";
                    await UntilAsync(() => RenderedText(selectable).Contains(marker, StringComparison.Ordinal), 15000);
                }
            }

            Console.WriteLine("PASS: longchat three consecutive long messages (forward and reverse)");
        }
        finally
        {
            Close(consecutiveView);
        }
    }

    private static async Task<FrameworkElement> EnsureContainerAsync(ListBox list, MessageItemViewModel message)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (list.ItemContainerGenerator.ContainerFromItem(message) is FrameworkElement found) return found;
            list.ScrollIntoView(message);
            await Task.Delay(150);
        }

        return list.ItemContainerGenerator.ContainerFromItem(message) as FrameworkElement
            ?? throw new InvalidOperationException("long message was not realized");
    }

    private static string RenderedText(SelectableMessage message)
    {
        if (message.Document.Blocks.Count == 0) return string.Empty;
        return new TextRange(message.Document.ContentStart, message.Document.ContentEnd).Text;
    }

    /// <summary>
    /// The first row that intersects the viewport, or -1 when nothing is realized. Enumerates the
    /// virtualizing panel's realized children only (not every item index) and never forces layout.
    /// </summary>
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
                // A container disconnected between generation and translation is not visible.
            }
        }

        return best;
    }

    private static int VisibleTopIndexTimed(VirtualizingPanel panel, ListBox list, ScrollViewer viewer, List<double> samples)
    {
        var watch = Stopwatch.StartNew();
        var index = VisibleTopIndex(panel, list, viewer);
        samples.Add(watch.Elapsed.TotalMilliseconds);
        return index;
    }

    private static GroupViewModel NewGroup(string name)
    {
        var author = Author();
        return new GroupViewModel(name, "合成内容", [Colors.Teal, Colors.SteelBlue], [author], new Channel());
    }

    private static MemberViewModel Author() =>
        new("固定测试好友", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", []);

    private static async Task<ChatView> ShowAsync(GroupViewModel group)
    {
        var fixture = new ChatFixture(group);
        var view = new ChatView { DataContext = fixture };
        var window = new Window
        {
            Content = view, Width = 1000, Height = 800, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic long chat functional — no user data"
        };
        window.Show();
        view.Tag = window;
        var history = (ChatHistoryHost)view.FindName("MessageHistory");
        await UntilAsync(() => !history.IsPreparing && history.IsLoaded, 30000);
        await Task.Delay(200);
        return view;
    }

    private static void Close(ChatView view)
    {
        if (view.Tag is Window window) window.Close();
    }

    private static async Task UntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("long chat did not prepare");
            await Task.Delay(25);
        }
    }

    private static async Task FlushAsync(DispatcherObject target, DispatcherPriority priority) =>
        await target.Dispatcher.InvokeAsync(() => { }, priority);

    private static void ReaderKey(ListBox list, Key key)
    {
        var source = PresentationSource.FromVisual(list) ?? throw new InvalidOperationException("scroll benchmark is not connected to a window");
        list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
    }

    private static void Diagnostics()
    {
        var data = typeof(RichText).GetMethod("GetRenderDiagnostics", BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null);
        if (data is null) return;
        object? Read(object? value, string name) => value?.GetType().GetProperty(name)?.GetValue(value);
        string Timing(string name) => $"{Convert.ToDouble(Read(Read(data, name), "MaxMs")):F2}";
        Console.WriteLine($"renderer_parse_max_ms={Timing("Parse")} tokens_max_ms={Timing("Tokens")} first_chunk_max_ms={Timing("InitialChunk")} append_max_ms={Timing("AppendChunk")} measure_max_ms={Timing("LongMeasure")} arrange_max_ms={Timing("LongArrange")} pending={Read(data, "PendingControls")} first_pending={Read(data, "WaitingFirstChunk")} completed={Read(data, "CompletedControls")} failed={Read(data, "FailedControls")}");
        Console.WriteLine($"renderer_measure_count={Read(Read(data, "LongMeasure"), "Count")} measure_total_ms={Read(Read(data, "LongMeasure"), "TotalMs")} arrange_count={Read(Read(data, "LongArrange"), "Count")} arrange_total_ms={Read(Read(data, "LongArrange"), "TotalMs")} append_count={Read(Read(data, "AppendChunk"), "Count")} append_total_ms={Read(Read(data, "AppendChunk"), "TotalMs")}");
    }

    private static void EnableDiagnostics(bool enabled)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        typeof(RichText).GetProperty("RenderDiagnosticsEnabled", flags)?.SetValue(null, enabled);
        if (enabled) typeof(RichText).GetMethod("ResetRenderDiagnostics", flags)?.Invoke(null, null);
    }

    private static double Percentile(List<double> values, double percentile)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        if (sorted.Length == 0) return 0;
        var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var matchChild in Descendants<T>(child)) yield return matchChild;
        }
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
