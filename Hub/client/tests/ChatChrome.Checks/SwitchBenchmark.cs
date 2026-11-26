using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Controls;

internal static class SwitchBenchmark
{
    public static int Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var run = RunAsync();
        _ = run.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        run.GetAwaiter().GetResult();
        return 0;
    }

    private static async Task RunAsync()
    {
        var groups = new[] { Create("A", 70), Create("B", 130), Create("C", 220) };
        var fixture = new ChatFixture(groups[0]);
        var view = new ChatView { DataContext = fixture };
        var window = new Window
        {
            Content = view, Width = 900, Height = 740, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic chat switch performance — no user data"
        };
        window.Show();
        try
        {
            await Task.Delay(500);
            var list = Descendants<ListBox>(view).First();
            var viewer = Descendants<ScrollViewer>(list).First();
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            var documents = new Dictionary<GroupViewModel, object>();
            for (var index = 0; index < 9; index++)
            {
                var target = groups[(index + 1) % groups.Length];
                var watch = Stopwatch.StartNew();
                var sampleTimes = new List<double>();
                var bottoms = new List<double>();
                var lastEdges = new List<double>();
                var visibleAt = new List<double>();
                string? firstInventory = null;
                var visibleWrongFrames = 0;
                EventHandler render = (_, _) =>
                {
                    list = Descendants<ListBox>(view).First();
                    viewer = Descendants<ScrollViewer>(list).First();
                    sampleTimes.Add(watch.Elapsed.TotalMilliseconds);
                    bottoms.Add(viewer.ScrollableHeight - viewer.VerticalOffset);
                    var container = list.ItemContainerGenerator.ContainerFromItem(target.Items[^1]) as FrameworkElement;
                    lastEdges.Add(container is null ? double.NaN : container.TranslatePoint(default, viewer).Y + container.ActualHeight);
                    if (!history.IsPreparing)
                    {
                        visibleAt.Add(watch.Elapsed.TotalMilliseconds);
                        // Capture after recording the visible timestamp, once per transition. Never force
                        // layout or sample every frame: these counts explain the cache work being measured.
                        firstInventory ??= Inventory(list, viewer, "first");
                        if (container is null || viewer.ScrollableHeight - viewer.VerticalOffset > 1) visibleWrongFrames++;
                    }
                };
                CompositionTarget.Rendering += render;
                var setter = Stopwatch.StartNew();
                fixture.SelectedGroup = target;
                setter.Stop();
                await Task.Delay(650);
                CompositionTarget.Rendering -= render;
                var lastEdge = lastEdges.LastOrDefault(double.NaN);
                var stable = lastEdges.FindIndex(edge => !double.IsNaN(edge) && Math.Abs(edge - lastEdge) < 1);
                var jitter = lastEdges.Where(double.IsFinite).Select(edge => Math.Abs(edge - lastEdge)).DefaultIfEmpty(0).Max();
                var maxFrameGap = sampleTimes.Prepend(0).Zip(sampleTimes, (before, after) => after - before).DefaultIfEmpty(0).Max();
                var finalContainer = list.ItemContainerGenerator.ContainerFromItem(target.Items[^1]) as DependencyObject;
                var document = finalContainer is null ? null : Descendants<SelectableMessage>(finalContainer).FirstOrDefault()?.Document;
                var reused = !documents.TryGetValue(target, out var previous) || ReferenceEquals(document, previous);
                if (document is not null) documents[target] = document;
                if (index >= 3 && !reused) throw new InvalidOperationException("A warm switch rebuilt its native message document");
                if (Math.Abs(bottoms.LastOrDefault(-1)) > 1 || jitter > 1)
                    throw new InvalidOperationException("The final message moved across rendered frames");
                if (visibleWrongFrames > 0 || visibleAt.Count == 0)
                    throw new InvalidOperationException("A conversation painted an intermediate history position");
                if (visibleAt.First() > 150)
                    throw new InvalidOperationException($"Conversation first frame exceeded 150ms: {visibleAt.First():F1}ms");
                Console.WriteLine($"switch={index} count={target.Items.Count} setter_ms={setter.Elapsed.TotalMilliseconds:F1} visible_frame_ms={visibleAt.First():F1} max_frame_gap_ms={maxFrameGap:F1} hidden_preparation_frames={lastEdges.Count(double.IsNaN)} visible_wrong_frames={visibleWrongFrames} bottom_gap_px={bottoms.LastOrDefault(-1):F1} edge_movement_px={jitter:F1} document_reused={reused} frames={sampleTimes.Count} {firstInventory} {Inventory(list, viewer, "settled")}");
            }
            // The real reconnection path used to clear and repopulate the same collection after
            // showing cached messages. This records the second visible phase separately.
            var cached = fixture.SelectedGroup;
            var saved = cached.Items.ToArray();
            var resetWatch = Stopwatch.StartNew();
            cached.ResetTimeline();
            foreach (var item in saved) cached.Append(item);
            resetWatch.Stop();
            await Task.Delay(500);
            Console.WriteLine($"same_source_reset_setter_ms={resetWatch.Elapsed.TotalMilliseconds:F1} bottom_gap_px={viewer.ScrollableHeight - viewer.VerticalOffset:F1}");
            viewer.ScrollToTop();
            await Task.Delay(100);
            fixture.SelectedGroup = groups[1];
            await Task.Delay(100);
            await CheckPositionAsync(view, fixture, cached, "cached_history_reopen");
            var tall = Create("Tall", 10);
            tall.Append(new MessageItemViewModel(null,
                string.Join('\n', Enumerable.Repeat("固定合成末条内容，高于整个视口。", 160)), DateTimeOffset.Now));
            await CheckPositionAsync(view, fixture, tall, "tall_final_message");
        }
        finally { window.Close(); }
    }

    private static async Task CheckPositionAsync(ChatView view, ChatFixture fixture, GroupViewModel target, string label)
    {
        var visibleWrong = 0;
        EventHandler render = (_, _) =>
        {
            var list = Descendants<ListBox>(view).First();
            if (((ChatHistoryHost)view.FindName("MessageHistory")).IsPreparing) return;
            var viewer = Descendants<ScrollViewer>(list).First();
            if (list.ItemContainerGenerator.ContainerFromItem(target.Items[^1]) is not FrameworkElement ||
                viewer.ScrollableHeight - viewer.VerticalOffset > 1) visibleWrong++;
        };
        CompositionTarget.Rendering += render;
        fixture.SelectedGroup = target;
        await Task.Delay(350);
        CompositionTarget.Rendering -= render;
        var current = Descendants<ListBox>(view).First();
        var scroll = Descendants<ScrollViewer>(current).First();
        if (visibleWrong != 0 || ((ChatHistoryHost)view.FindName("MessageHistory")).IsPreparing || scroll.ScrollableHeight - scroll.VerticalOffset > 1)
            throw new InvalidOperationException(label + " exposed an intermediate offset or stayed hidden");
        Console.WriteLine($"PASS: {label}, visible_wrong_frames=0, bottom_gap_px={scroll.ScrollableHeight - scroll.VerticalOffset:F1}");
    }

    private static string Inventory(ListBox list, ScrollViewer viewer, string prefix)
    {
        var panel = Descendants<VirtualizingPanel>(list).FirstOrDefault();
        var realized = 0;
        var visible = 0;
        if (panel is not null)
        {
            foreach (var row in panel.Children.OfType<FrameworkElement>())
            {
                if (list.ItemContainerGenerator.ItemFromContainer(row) == DependencyProperty.UnsetValue) continue;
                realized++;
                var top = row.TranslatePoint(default, viewer).Y;
                if (row.IsVisible && top < viewer.ViewportHeight && top + row.ActualHeight > 0) visible++;
            }
        }
        var cache = VirtualizingPanel.GetCacheLength(list);
        return $"{prefix}_realized_rows={realized} {prefix}_visible_rows={visible} {prefix}_native_children={panel?.Children.Count ?? 0} "
            + $"{prefix}_cache={cache.CacheBeforeViewport:F1},{cache.CacheAfterViewport:F1}:{VirtualizingPanel.GetCacheLengthUnit(list)}";
    }

    private static GroupViewModel Create(string name, int count)
    {
        var author = new MemberViewModel("固定测试好友", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("固定测试会话" + name, "合成内容", [Colors.Teal, Colors.SteelBlue], [author], new Channel());
        for (var index = 0; index < count; index++)
        {
            var body = index % 7 == 0
                ? string.Concat(Enumerable.Repeat("固定合成的长回复，用于测量实际消息模板的切换、布局和响应。`inline code`\n", 45))
                : string.Concat(Enumerable.Repeat("固定合成回复 @固定测试好友，检查布局。", index % 5 + 1));
            group.Append(new MessageItemViewModel(index % 4 == 0 ? null : author, body, DateTimeOffset.Now)
            {
                CodeBlock = index % 7 == 0 ? string.Join('\n', Enumerable.Repeat("var sample = 123; // fixed synthetic code", 30)) : null,
                CodeLanguage = "csharp", MessageId = Guid.NewGuid()
            });
        }
        return group;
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
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
