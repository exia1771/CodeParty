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
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// 2026-12-13 用户反馈第 1–4 项的实窗检查：
/// [01] 命令计数打开的活动弹层遇到长列表只展开首屏，保留总数和查看其余活动的入口；
/// [02] 「工作中」这类状态只是显示，只有里面的停止 / 继续按钮响应鼠标和键盘；
/// [03] 没有数字的徽标只占图标本身（闪电）；
/// [04] 有动态数字的徽标跨位数（9→10、99→100）不再抖动，窄窗仍能折行。
/// </summary>
internal static class ActivityFlyoutBadgeChecks
{
    public static void Run(string? screenshots)
    {
        CheckFlyoutFolding(screenshots);
        CheckTurnPillHitAreas(screenshots);
        CheckMetricBadges(screenshots);
        CheckMetricSlotWidths(screenshots);
        CheckStatusBarPopupAndCacheHit(screenshots);
        CheckStatusPopupMouseClose(screenshots);
        CheckSnapshotBubbleMetrics(screenshots);
        CheckSnapshotPagingRefresh(screenshots);
        Console.WriteLine("PASS: long activity flyouts fold to the first screen with a total and an expand entry, the working status only acts through its stop/continue button, icon-only badges take icon width, dynamic numbers keep their width across digit changes, and the status popup opens and closes by mouse");
    }

    // ---------- 第 1 项：活动弹层首屏折叠 ----------

    private static void CheckFlyoutFolding(string? screenshots)
    {
        var member = WorkPanelChecks.Friend("合成长活动", Colors.CadetBlue, Colors.SteelBlue);
        var group = new GroupViewModel("合成长活动群", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel())
        {
            ProjectId = Guid.NewGuid(), IsDirect = true, DirectAgentId = member.AgentId
        };
        group.Work.SetScope(member.AgentId);
        var now = DateTimeOffset.UtcNow;
        var plan = new[]
        {
            new ReceiverWorkPlanEntry { Id = "0", Text = "合成：核对长活动列表的首屏展开量", Status = "in_progress", StartedAt = now.AddMinutes(-8) }
        };
        var items = Enumerable.Range(0, 55).Select(index => new ReceiverWorkItem
        {
            Id = $"long-{index:00}", Kind = ReceiverWorkItemKinds.Command, Status = index == 54 ? "running" : "completed",
            Title = $"合成命令 #{index:00}", StartedAt = now.AddMinutes(-8).AddSeconds(index * 5),
            EndedAt = index == 54 ? null : now.AddMinutes(-8).AddSeconds(index * 5 + 4)
        }).ToArray();
        group.Work.Apply(WorkPanelChecks.List(WorkPanelChecks.View(member, "s-fold", 1, true, [], plan,
            [new ReceiverWorkStep { PlanEntryId = "0", Items = items }])), WorkPanelChecks.Owners(member));

        using var model = new ActivityFlyoutViewModel(group, member, ActivityFlyoutMode.Activity);
        var view = new ActivityFlyoutView { DataContext = model };
        var window = new Window
        {
            Content = view, Width = 520, Height = 760, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic activity flyout folding"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            var list = (ItemsControl)view.FindName("ActivityItems");
            var scroll = (ScrollViewer)list.Template!.FindName("PART_ActivityScroll", list)!;
            var expand = (Button)view.FindName("ShowAllActivityButton");
            var limit = ActivityFlyoutViewModel.InitialItemLimit;

            Assert(model.TotalItemCount == 55 && model.DisplayItems.Count == limit && model.HiddenItemCount == 55 - limit
                && model.HasHiddenItems && model.ShowsItemCount,
                $"a 55-activity timeline did not fold to the first screen (total={model.TotalItemCount}, shown={model.DisplayItems.Count})");
            Assert(list.Items.Count == limit, $"the folded list still carries every activity ({list.Items.Count})");
            Assert(expand.IsVisible && model.TotalItemsText.Contains("55", StringComparison.Ordinal)
                && model.ShowAllItemsText.Contains((55 - limit).ToString(), StringComparison.Ordinal),
                "the folded list lost its total or the entry to the remaining activities");
            Assert(model.DisplayItems[0].Id == $"long-{55 - limit:00}" && model.DisplayItems[^1].Id == "long-54",
                "folding kept the wrong end of the timeline");
            Save(view, screenshots, "activity-flyout-folded.png");

            // 滚动：折叠后仍可滚动，且滚到顶是本屏最早的一条。
            scroll.ScrollToTop();
            Drain();
            Assert(scroll.VerticalOffset <= 0.5, "the folded list did not scroll back to its first row");
            scroll.ScrollToEnd();
            Drain();
            Assert(scroll.VerticalOffset >= scroll.ScrollableHeight - 1, "the folded list did not scroll to its newest row");

            // 记住展开前读者看到的第一行，展开后它必须留在原处。
            var anchor = FirstVisibleRow(list, scroll);
            Assert(anchor is not null, "the folded list realized no row to anchor on");
            var hiddenBefore = model.HiddenItemCount;
            Invoke(expand);
            Drain();

            Assert(model.DisplayItems.Count == 55 && list.Items.Count == 55 && !model.HasHiddenItems && !expand.IsVisible && model.ShowsItemCount,
                $"expanding did not list every activity (shown={model.DisplayItems.Count}, button={expand.IsVisible})");
            var after = RowTop(list, scroll, anchor!.Value.Id);
            Assert(after is { } top && Math.Abs(top - anchor.Value.Top) <= 1.5,
                $"expanding moved the row the reader was looking at ({anchor.Value.Top:0.#} -> {after:0.#})");
            Save(view, screenshots, "activity-flyout-expanded.png");

            scroll.ScrollToTop();
            Drain();
            Assert(((StableSlot)list.Items[0]).Item is WorkItemViewModel { Id: "long-00" } first && first.Id == "long-00",
                "the expanded list does not start at the oldest activity");
            Console.WriteLine($"INFO: 55-activity flyout folded to {limit} rows (hidden {hiddenBefore} -> {model.HiddenItemCount} after expanding), anchor kept at {anchor.Value.Top:0.#}px");
        }
        finally { window.Close(); }
    }

    private static (string Id, double Top)? FirstVisibleRow(ItemsControl list, ScrollViewer scroll)
    {
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement row) continue;
            var top = row.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
            if (top < -0.5) continue;
            return (((StableSlot)list.Items[index]).Item is WorkItemViewModel item ? item.Id : string.Empty, top);
        }

        return null;
    }

    private static double? RowTop(ItemsControl list, ScrollViewer scroll, string id)
    {
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (((StableSlot)list.Items[index]).Item is not WorkItemViewModel item || item.Id != id) continue;
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement row) return null;
            return row.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
        }

        return null;
    }

    // ---------- 第 2 项：状态药丸只有按钮可点 ----------

    private static void CheckTurnPillHitAreas(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open(906, 1130, ThemeChoice.Light, railExpanded: false);
        var chat = fixture.ChatView;
        var live = fixture.Group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.Member == fixture.Alice && !bubble.IsHistoricalSnapshot);
        var view = Descendants<FriendActivityBubbleView>(chat).Single(candidate => ReferenceEquals(candidate.DataContext, live));
        var pill = (Border)view.FindName("TurnStatusPill");
        var button = (Button)view.FindName("TurnActionButton");
        var ring = (Border)view.FindName("TurnActionRing");
        var status = ((StackPanel)view.FindName("LiveStatusPill")).Children.OfType<TextBlock>().Single();

        Assert(pill.GetType() == typeof(Border) && !pill.Focusable && button.Focusable && Descendants<Button>(pill).Single() == button,
            "the status pill is still a button or holds more than the stop/continue control");
        Assert(status.IsVisible && status.ActualWidth > 0 && live.TurnAction == "stop",
            "the live status text or its stop state is missing");

        var textPoint = status.TranslatePoint(new Point(status.ActualWidth / 2, status.ActualHeight / 2), view);
        var blankPoint = pill.TranslatePoint(new Point(3, pill.ActualHeight / 2), view);
        var ringPoint = ring.TranslatePoint(new Point(ring.ActualWidth / 2, ring.ActualHeight / 2), view);

        var textHit = Hit(view, textPoint);
        var blankHit = Hit(view, blankPoint);
        var ringHit = Hit(view, ringPoint);
        Assert(textHit is not null && !Reaches(textHit, button), "the status text still reaches the stop/continue control");
        Assert(blankHit is not null && !Reaches(blankHit, button), "the pill's blank area still reaches the stop/continue control");
        Assert(ringHit is not null && Reaches(ringHit, button), "the ring does not hit the stop/continue control");

        // 真实鼠标事件：文字和外侧留白点了不触发（合成事件无法满足 Button 的 IsMouseOver，所以按钮本身用自动化调用触发）。
        Click(textHit!);
        Assert(live.TurnAction == "stop", "clicking the status text triggered the turn control");
        Click(blankHit!);
        Assert(live.TurnAction == "stop", "clicking the pill's blank area triggered the turn control");
        Assert(Descendants<UIElement>(pill).Count(element => element.Focusable) == 1,
            "the status pill offers more than one keyboard target");
        button.Focus();
        Drain();
        Assert(ReferenceEquals(Keyboard.FocusedElement, button), "the stop/continue control cannot take keyboard focus");
        Invoke(button);
        Drain();
        Assert(live.TurnAction == "stopping", $"the stop button did not act (action={live.TurnAction})");
        Save(fixture.Window, screenshots, "turn-pill-only-button.png");
        Console.WriteLine("INFO: turn pill hit areas — text and blank area do nothing, the ring stops the turn");
    }

    private static bool Reaches(DependencyObject hit, Button button)
    {
        for (var node = hit; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, button)) return true;
        }

        return false;
    }

    private static DependencyObject? Hit(UIElement root, Point point) =>
        VisualTreeHelper.HitTest(root, point)?.VisualHit;

    /// <summary>A real left click through the routed mouse events of the element the pointer is over.</summary>
    private static void Click(DependencyObject target)
    {
        var element = (UIElement)target;
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonDownEvent
        });
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent
        });
        Drain();
    }

    // ---------- 第 3 / 4 项：徽标宽度 ----------

    private static void CheckMetricBadges(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open(906, 1130, ThemeChoice.Light, railExpanded: false);
        var chat = fixture.ChatView;
        var live = fixture.Group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.Member == fixture.Alice && !bubble.IsHistoricalSnapshot);
        var view = Descendants<FriendActivityBubbleView>(chat).Single(candidate => ReferenceEquals(candidate.DataContext, live));
        var speed = (Control)view.FindName("LiveThroughputMetric");
        var icon = Descendants<HubIcon>(speed).Single();
        var value = Descendants<TextBlock>(speed).Single();

        Assert(live.LiveThroughputText is { Length: > 0 } && value.MinWidth > 0 && icon.Margin.Right > 0,
            "a badge with a number lost its width reserve or its icon gap");

        // 没有速率数字时徽标只剩图标本身：给这两个元素一个不报数字的数据上下文，触发的是生产样式里同一个 DataTrigger
        // （不改夹具的接收端状态，也不重建气泡）。
        var probe = new Probe();
        icon.DataContext = probe;
        value.DataContext = probe;
        Drain();

        Assert(speed.IsVisible && string.IsNullOrEmpty(value.Text) && value.MinWidth == 0 && icon.Margin.Right == 0,
            $"an icon-only badge kept extra width (iconMargin={icon.Margin.Right}, reserve={value.MinWidth})");
        var expected = speed.Padding.Left + icon.ActualWidth + speed.Padding.Right;
        Assert(Math.Abs(speed.ActualWidth - expected) <= 0.6,
            $"the icon-only badge is {speed.ActualWidth:0.#} wide instead of {expected:0.#}");
        Save(fixture.Window, screenshots, "badge-icon-only.png");
        Console.WriteLine($"INFO: icon-only speed badge width={speed.ActualWidth:0.#} (icon {icon.ActualWidth:0.#} + padding {speed.Padding.Left:0.#}+{speed.Padding.Right:0.#})");
    }

    /// <summary>The same bindings the speed badge uses, without a throughput number.</summary>
    private sealed class Probe
    {
        public string? LiveThroughputText => null;
        public string ModelSpeedIcon => "LightningFast";
        public string? ModelSpeedName => "合成速率档位";
    }

    private static void CheckMetricSlotWidths(string? screenshots)
    {
        var resources = new FriendActivityBubbleView().Resources;
        var metric = (Style)resources["Metric"];
        var iconStyle = (Style)resources["MetricIcon"];
        var wide = (Style)resources["MetricValue"];
        var compact = (Style)resources["MetricValueCompact"];

        var panel = new WrapPanel { Margin = new Thickness(12) };
        (Border Border, TextBlock Value) Chip(string kind, string? text, Style valueStyle)
        {
            var border = new Border { Style = metric };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new HubIcon { Kind = kind, Style = iconStyle });
            var value = new TextBlock { Text = text, Style = valueStyle };
            row.Children.Add(value);
            border.Child = row;
            panel.Children.Add(border);
            return (border, value);
        }

        var counts = new[] { "9", "10", "99", "100" }.Select(text => Chip("Terminal", text, wide)).ToArray();
        var elapsed = new[] { "9s", "10s", "1m 41s" }.Select(text => Chip("Clock", text, compact)).ToArray();
        var bare = Chip("LightningFast", null, compact);

        var window = new Window
        {
            Content = panel, Width = 420, Height = 220, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic metric slots"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            var widths = counts.Select(chip => chip.Border.ActualWidth).ToArray();
            Assert(widths.All(width => Math.Abs(width - widths[0]) <= 0.6),
                $"a count badge changed width across digits: {string.Join(", ", widths.Select(width => width.ToString("0.#")))}");
            var seconds = elapsed.Select(chip => chip.Border.ActualWidth).ToArray();
            Assert(Math.Abs(seconds[0] - seconds[1]) <= 0.6,
                $"an elapsed badge changed width from 9 to 10: {seconds[0]:0.#} -> {seconds[1]:0.#}");
            Assert(bare.Border.ActualWidth < widths[0] && bare.Value.MinWidth == 0,
                "a badge without a number reserved width");
            Save(window, screenshots, "metric-slots-420.png");

            // 窄窗：徽标折行而不是被裁掉。
            var narrow = new Window
            {
                Content = panel, Width = 300, Height = 220, ShowActivated = false, ShowInTaskbar = false,
                Title = "HarnessHub synthetic metric slots (narrow)"
            };
            narrow.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
            try
            {
                narrow.Show();
                Drain();
                var rows = panel.Children.OfType<FrameworkElement>()
                    .Select(child => child.TranslatePoint(new Point(0, 0), panel).Y)
                    .DistinctBy(y => Math.Round(y, 0)).Count();
                Assert(rows > 1, "the metric row did not wrap in a narrow window");
                foreach (var child in panel.Children.OfType<FrameworkElement>())
                {
                    var origin = child.TranslatePoint(new Point(0, 0), panel);
                    Assert(origin.X >= -0.5 && origin.X + child.ActualWidth <= panel.ActualWidth + 0.5,
                        "a metric badge was clipped in the narrow window");
                }

                Save(narrow, screenshots, "metric-slots-300.png");
            }
            finally { narrow.Close(); }

            Console.WriteLine($"INFO: count badge width stays {widths[0]:0.#} across 9/10/99/100; elapsed 9s={seconds[0]:0.#} 10s={seconds[1]:0.#}; icon-only={bare.Border.ActualWidth:0.#}");
        }
        finally { window.Close(); }
    }

    // ---------- 2026-12-13 第二轮：缓存命中率徽标、点击浮窗、悬浮只留一行用途说明 ----------

    private static void CheckStatusBarPopupAndCacheHit(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open(906, 1130, ThemeChoice.Light, railExpanded: false);
        var chat = fixture.ChatView;
        var live = fixture.Group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.Member == fixture.Alice && !bubble.IsHistoricalSnapshot);
        var view = Descendants<FriendActivityBubbleView>(chat).Single(candidate => ReferenceEquals(candidate.DataContext, live));
        var context = (Control)view.FindName("LiveContextMetric");
        var cache = (Control)view.FindName("LiveCacheHitMetric");

        Assert(context.IsVisible && !cache.IsVisible, "the cache-hit badge showed without any cache data");
        Assert(context.ToolTip is string tip && tip.Length <= 12,
            $"the context badge still hovers a long text instead of one purpose line ({context.ToolTip})");

        // 点击浮窗：图标 + 三列对齐的明细，不再靠悬浮提示。
        Click(context);
        var card = OpenPopupCard();
        Assert(card is not null, "clicking a status badge did not open its popup");
        var grid = (Grid)card!.Child;
        Assert(grid.ColumnDefinitions.Count == 3 && grid.RowDefinitions.Count >= 2,
            "the status popup is not laid out in aligned icon / name / value columns");
        Save(fixture.Window, screenshots, "status-badge-popup.png");

        // 有缓存数据时，命中率徽标出现在上下文徽标右边。
        fixture.Alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActivitySince = DateTimeOffset.UtcNow.AddMinutes(-5), ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Runtime = new ReceiverRuntime
            {
                ObservedAt = DateTimeOffset.UtcNow,
                Model = new RuntimeModel { Id = "gpt-5.4", Basis = ModelBasis.Effective },
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = new CounterValue { Value = 64_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                    WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                    Basis = ContextBasis.ExactWindow
                },
                Usage = new ReceiverRuntimeUsage
                {
                    Coverage = "self",
                    InputTokens = new CounterValue { Value = 20_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                    CachedInputTokens = new CounterValue { Value = 12_400, Quality = MetricQuality.Reported, Source = "synthetic" },
                    OutputTokens = new CounterValue { Value = 1_200, Quality = MetricQuality.Reported, Source = "synthetic" },
                    ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                }
            }
        }, true, DateTimeOffset.UtcNow));
        fixture.Group.RefreshChatStream();
        Drain();

        var after = Descendants<FriendActivityBubbleView>(chat).Single(candidate => candidate.DataContext is FriendActivityBubbleViewModel vm
            && ReferenceEquals(vm.Member, fixture.Alice) && !vm.IsHistoricalSnapshot);
        var contextAfter = (Control)after.FindName("LiveContextMetric");
        var cacheAfter = (Control)after.FindName("LiveCacheHitMetric");
        Assert(cacheAfter.IsVisible, "the cache-hit badge did not appear with cache data");
        Assert(cacheAfter.TranslatePoint(default, after).X >= contextAfter.TranslatePoint(default, after).X,
            "the cache-hit badge is not to the right of the context badge");
        Save(fixture.Window, screenshots, "status-badge-cache-hit.png");
        Console.WriteLine($"INFO: status badge popup opened with {grid.RowDefinitions.Count - 1} aligned rows; cache-hit badge sits right of the context badge");
    }

    /// <summary>The open popup's card, found through its own window (a popup is not part of the bubble's visual tree).</summary>
    private static Border? OpenPopupCard()
    {
        var roots = new List<DependencyObject>();
        foreach (var candidate in System.Windows.Interop.HwndSource.CurrentSources)
        {
            if (candidate is System.Windows.Interop.HwndSource { RootVisual: DependencyObject root }) roots.Add(root);
        }

        foreach (var root in roots)
        {
            foreach (var border in Descendants<Border>(root))
            {
                if (border.Child is Grid { ColumnDefinitions.Count: 3 }) return border;
            }
        }

        Console.WriteLine("INFO: popup sources=" + string.Join(", ", roots.Select(root => root.GetType().Name)));
        return null;
    }

    // ---------- helpers ----------

    private static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(FrameworkElement view, string? directory, string name)
    {
        if (directory is null) return;
        view.UpdateLayout();
        var width = view.ActualWidth + view.Margin.Left + view.Margin.Right;
        var height = view.ActualHeight + view.Margin.Top + view.Margin.Bottom;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(System.IO.Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // ---------- 2026-12-13 第三轮：徽标展示、鼠标点击打开、鼠标点击关闭 ----------

    private static void CheckStatusPopupMouseClose(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open(906, 1130, ThemeChoice.Light, railExpanded: false);
        var chat = fixture.ChatView;
        var live = fixture.Group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.Member == fixture.Alice && !bubble.IsHistoricalSnapshot);
        var view = Descendants<FriendActivityBubbleView>(chat).Single(candidate => ReferenceEquals(candidate.DataContext, live));
        var context = (Control)view.FindName("LiveContextMetric");
        var speed = (Control)view.FindName("LiveThroughputMetric");

        // 展示 + 点击打开：浮窗是点击外部即收起的那一种。
        Click(context);
        var popup = MetricPopup(view);
        var card = popup?.Child as Border;
        Assert(popup is { IsOpen: true } && !popup.StaysOpen && card is not null,
            "a mouse click did not open the status popup as a light-dismiss popup");
        var contextText = CardText(card!);
        Save(fixture.Window, screenshots, "status-popup-mouse-open.png");

        // 关闭一：浮窗还开着时再点同一个徽标。
        Click(context);
        Assert(Closed(popup) && MetricPopup(view) is not { IsOpen: true },
            "clicking the badge that owns the open popup did not close it");

        // 关闭二：StaysOpen=False 先收起，再把这次点击交给徽标——不能立刻重开。
        Click(context);
        var reopened = MetricPopup(view);
        Assert(reopened is { IsOpen: true }, "the badge did not reopen after it was closed");
        Dismiss(reopened);
        Click(context);
        Assert(Closed(reopened) && MetricPopup(view) is not { IsOpen: true },
            "the press that dismissed the popup reopened it instead of leaving it closed");

        // 换一个徽标：旧浮窗收起，只剩新浮窗，内容换成新徽标的。
        Wait(350);
        Click(context);
        var third = MetricPopup(view);
        Assert(third is { IsOpen: true }, "the badge did not reopen after the toggle window passed");
        Click(speed);
        var switched = MetricPopup(view);
        var switchedCard = switched?.Child as Border;
        Assert(Closed(third) && switched is { IsOpen: true } && switchedCard is not null && CardText(switchedCard) != contextText,
            "clicking another badge did not replace the popup");

        // 关闭三：点在浮窗外面、没有任何徽标接手这次点击时，浮窗保持收起。
        Dismiss(switched);
        Assert(Closed(switched) && MetricPopup(view) is not { IsOpen: true }, "an outside press left the status popup open");

        // 缓存命中率：未上报的用量不画徽标；上报后出现在上下文徽标右边，点击打开带命中率的浮窗。
        fixture.Alice.UpdateReceiver(ReceiverStatusViewModel.From(CacheStatus(reported: false), true, DateTimeOffset.UtcNow));
        fixture.Group.RefreshChatStream();
        Drain();
        var unreported = LiveBubbleView(chat, fixture);
        Assert(!((FrameworkElement)unreported.FindName("LiveCacheHitMetric")).IsVisible,
            "an unreported cache sample still drew the cache-hit badge");

        fixture.Alice.UpdateReceiver(ReceiverStatusViewModel.From(CacheStatus(reported: true), true, DateTimeOffset.UtcNow));
        fixture.Group.RefreshChatStream();
        Drain();
        var reported = LiveBubbleView(chat, fixture);
        var cache = (Control)reported.FindName("LiveCacheHitMetric");
        var contextAfter = (Control)reported.FindName("LiveContextMetric");
        Assert(cache.IsVisible && cache.TranslatePoint(default, reported).X >= contextAfter.TranslatePoint(default, reported).X,
            "a reported cache sample did not put the cache-hit badge right of the context badge");
        Click(cache);
        var cachePopup = MetricPopup(reported);
        var cacheCard = cachePopup?.Child as Border;
        var cacheText = ((FriendActivityBubbleViewModel)reported.DataContext).LiveCacheHitText;
        Assert(cachePopup is { IsOpen: true } && cacheCard is not null && !string.IsNullOrEmpty(cacheText) && CardText(cacheCard).Contains(cacheText),
            "clicking the cache-hit badge did not open a popup carrying its hit rate");
        Save(fixture.Window, screenshots, "status-popup-cache-hit-mouse.png");
        Console.WriteLine($"INFO: status popup opens and closes by mouse (toggle, dismiss-then-click, badge switch); cache-hit popup shows {cacheText}");

        ReceiverStatusView CacheStatus(bool reported) => new()
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActivitySince = DateTimeOffset.UtcNow.AddMinutes(-5), ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Runtime = new ReceiverRuntime
            {
                ObservedAt = DateTimeOffset.UtcNow,
                Model = new RuntimeModel { Id = "gpt-5.4", Basis = ModelBasis.Effective },
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = new CounterValue { Value = 64_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                    WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                    Basis = ContextBasis.ExactWindow
                },
                Usage = new ReceiverRuntimeUsage
                {
                    Coverage = "self",
                    InputTokens = new CounterValue { Value = 20_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                    CachedInputTokens = reported
                        ? new CounterValue { Value = 12_400, Quality = MetricQuality.Reported, Source = "synthetic" }
                        : new CounterValue { Quality = MetricQuality.Unknown },
                    OutputTokens = new CounterValue { Value = 1_200, Quality = MetricQuality.Reported, Source = "synthetic" },
                    ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                }
            }
        };
    }

    public static void CheckCompactionMetric(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open();
        var panel = fixture.ChatView.MemberPanel!;
        if (!panel.IsVisible) Invoke((Button)fixture.ChatView.FindName("MembersAndTasksButton"));
        Drain();
        var member = fixture.Alice;
        var live = fixture.Group.Activity.AllRows.Single(row => row.Member == member).LiveActivity!;
        FriendActivityBubbleView LiveView() => Descendants<FriendActivityBubbleView>(panel).Single(v => v.DataContext == live);
        var metric = (StackPanel)LiveView().FindName("CompactionMetric");
        var tools = (Button)LiveView().FindName("ToolsCountButton");
        var subagents = (Button)LiveView().FindName("SubagentsCountButton");
        Assert(subagents.IsVisible && Descendants<HubIcon>(subagents).Single() is { IsVisible: true, Kind: "Bot" }
            && Descendants<TextBlock>(subagents).Single().Text == "1"
            && Equals(subagents.ToolTip, Loc.F("Chat.Activity.SubagentsTip", 1))
            && AutomationProperties.GetName(subagents) == Loc.F("Chat.Activity.SubagentsCount", 1),
            "subagent badge should show just the bot and count, retaining the descriptive tooltip and accessible name");
        var receiver = member.Receiver;
        var runtime = receiver.Runtime!;
        var context = runtime.Context!;
        var now = DateTimeOffset.UtcNow;
        void Report(long? count, string? action = null)
        {
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding, ReportedAt = now, ExpiresAt = now.AddMinutes(5),
                ActiveTurn = action is null ? receiver.ActiveTurn : receiver.ActiveTurn! with { ActionId = action },
                Runtime = runtime with { Context = context with { CompactionCount = count } }
            }, true, now));
            Drain();
        }

        static void CheckValue(StackPanel badge, long value)
        {
            var text = Descendants<TextBlock>(badge).Single();
            var label = Loc.F("Member.0189", Loc.F("Member.0482", value));
            Assert(badge.IsVisible && text.Text == value.ToString() && Descendants<HubIcon>(badge).Single().IsVisible
                && Equals(badge.ToolTip, label) && AutomationProperties.GetName(text) == label,
                $"missing or stale context compaction indicator for {value}");
        }

        Assert(metric.Visibility == Visibility.Collapsed, "missing compaction count became zero");
        Report(0);
        CheckValue(metric, 0);
        Assert(metric.Cursor == Cursors.Arrow && !metric.Focusable, "compaction count should look and behave like read-only text");
        foreach (FrameworkElement part in metric.Children)
        {
            var center = part.TranslatePoint(new Point(part.ActualWidth / 2, part.ActualHeight / 2), metric);
            var hit = metric.InputHitTest(center);
            Assert(hit is not null, "compaction icon and count should remain hit-testable for the tooltip");
            foreach (var mouseEvent in new[] { Mouse.PreviewMouseDownEvent, Mouse.PreviewMouseUpEvent })
            {
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = mouseEvent
                };
                hit!.RaiseEvent(click);
                Assert(click.Handled, "clicking the compaction icon or count should leave the event handled");
            }
        }
        Report(12);
        CheckValue(metric, 12);
        var tiles = Descendants<OverviewTileLayout>(fixture.Window).Single(t => t.IsAncestorOf(panel));
        var start = tiles.BeginInteraction(OverviewTileRole.Friends);
        foreach (var width in new[] { 320, 680 })
        {
            tiles.PreviewResize(OverviewTileRole.Friends, start, TileResizeEdge.Left, start.Width - width, 0);
            Drain();
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(panel).TransformBounds(new Rect(element.RenderSize));
            var bounds = Bounds(metric);
            Assert(Math.Abs(panel.ActualWidth - width) <= 1 && bounds.Left >= 0 && bounds.Right <= panel.ActualWidth
                && tools.IsVisible && bounds.Left >= Bounds(tools).Right
                && Math.Abs(bounds.Top + bounds.Height / 2 - Bounds(tools).Top - tools.ActualHeight / 2) <= 1,
                $"compaction count clipped or separated from tools at {width}");
            Save(panel, screenshots, $"activity-compaction-{width}.png");
        }
        tiles.CancelInteraction(OverviewTileRole.Friends);
        fixture.SetTheme(ThemeChoice.Dark);
        metric = (StackPanel)LiveView().FindName("CompactionMetric");
        CheckValue(metric, 12);
        Save(panel, screenshots, "activity-compaction-dark.png");
        // Within the same session, an unknown (null) compaction report retains the last known session count.
        Report(null);
        CheckValue(metric, 12);

        var snapshot = new ChatActivitySnapshotView
        {
            Attribution = new ActivityTurnAttribution(member.MembershipId!.Value, member.AgentId!.Value, "old", Guid.NewGuid(), null, null),
            Context = context with { CompactionCount = 3 }
        };
        var history = SnapshotBubble(fixture, snapshot);
        try
        {
            var historical = (StackPanel)history.View.FindName("CompactionMetric");
            Report(7);
            CheckValue(historical, 3);
            CheckValue(metric, 7);
            history.Bubble.UpdateState([], [], [], null, null, [], true, new Dictionary<Guid, MessageItemViewModel>(),
                snapshot with { Context = context with { CompactionCount = 0 } });
            Drain();
            CheckValue(historical, 0);
            history.Bubble.UpdateState([], [], [], null, null, [], true, new Dictionary<Guid, MessageItemViewModel>(),
                snapshot with { Context = context with { CompactionCount = null } });
            Drain();
            Assert(historical.Visibility == Visibility.Collapsed, "a historical context without a count displayed zero");
            history.Bubble.UpdateState([], [], [], null, null, [], true, new Dictionary<Guid, MessageItemViewModel>(),
                snapshot with { Context = null });
            Drain();
            Assert(historical.Visibility == Visibility.Collapsed, "history borrowed current compaction count");
            // Same-session next turn and idle reports keep the member status bar's session compaction count,
            // while a standalone non-status-bar bubble without an active action still refuses to borrow live runtime.
            Report(9, "next");
            CheckValue(metric, 9);
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle, ReportedAt = now, ExpiresAt = now.AddMinutes(5),
                Runtime = runtime with { Context = context with { CompactionCount = 10 } }
            }, true, now));
            Drain();
            CheckValue(metric, 10);
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle, ReportedAt = now, ExpiresAt = now.AddMinutes(5),
                Runtime = runtime with { Context = context with { CompactionCount = null } }
            }, true, now));
            Drain();
            CheckValue(metric, 10);
            var unattributed = new FriendActivityBubbleViewModel(fixture.Group, member, "unattributed");
            Assert(unattributed.CompactionCount is null,
                "without an active receiver action, a standalone bubble borrowed the latest runtime");
            // Session close resets the retained member status bar compaction count back to unknown (Collapsed).
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.None,
                Activity = ReceiverActivities.Idle, ReportedAt = now, ExpiresAt = now.AddMinutes(5),
                Runtime = null
            }, true, now));
            Drain();
            Assert(live.CompactionCount is null && metric.Visibility == Visibility.Collapsed,
                "session reset retained prior compaction count");
        }
        finally { history.Window.Close(); }
        Console.WriteLine("PASS: compact subagent badge, session-scoped live/idle/unknown/zero and historical context compactions, session reset and narrow member layout");
    }

    // ---------- 2026-12-13 第四轮：快照气泡的数值展示（有历史数据 / 缺失数据） ----------

    private static void CheckSnapshotBubbleMetrics(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open(906, 1130, ThemeChoice.Light, railExpanded: false);
        var now = DateTimeOffset.UtcNow;
        var attribution = new ActivityTurnAttribution(Guid.NewGuid(), fixture.Alice.AgentId ?? Guid.NewGuid(), "snapshot-metrics", Guid.NewGuid(), null, null);

        // 有历史数据：上下文、缓存命中率、速度都只来自这一轮自己的记录。
        var withData = SnapshotBubble(fixture, new ChatActivitySnapshotView
        {
            Attribution = attribution,
            ObservedAt = now,
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = new CounterValue { Value = 64_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                Basis = ContextBasis.ExactWindow
            },
            Usage =
            [
                UsageSample("u-1", now, 20_000, 12_400, MetricQuality.Reported, null),
                UsageSample("u-2", now.AddSeconds(5), 10_000, 2_500, MetricQuality.Reported,
                    new ReceiverOutputThroughput
                    {
                        SampleId = "s-2", TimingBasis = ReceiverTimingBases.TurnWall, Scope = ReceiverThroughputScopes.Turn,
                        TokenBasis = ReceiverTokenBases.OutputWithReasoning,
                        OutputTokens = new CounterValue { Value = 1_200, Quality = MetricQuality.Reported, Source = "synthetic" },
                        ElapsedMs = new CounterValue { Value = 30_000, Quality = MetricQuality.Reported, Source = "synthetic" }
                    })
            ]
        });

        try
        {
            var view = withData.View;
            var bubble = withData.Bubble;
            var context = (Border)view.FindName("SnapshotContextMetric");
            var cache = (Border)view.FindName("SnapshotCacheHitMetric");
            var speed = (Border)view.FindName("RecordedSpeedMetric");

            Assert(bubble.IsHistoricalSnapshot && !bubble.HasLiveContext && !bubble.HasLiveCacheHit,
                "the snapshot bubble borrowed live runtime metrics");
            Assert(context.IsVisible && cache.IsVisible && speed.IsVisible,
                $"a snapshot with data did not show its context / cache-hit / speed badges (context={context.IsVisible}, cache={cache.IsVisible}, speed={speed.IsVisible})");
            Assert(!((FrameworkElement)view.FindName("LiveContextMetric")).IsVisible && !((FrameworkElement)view.FindName("LiveCacheHitMetric")).IsVisible,
                "the snapshot bubble showed the live badges");
            Assert(Descendants<TextBlock>(context).Single().Text == "64k / 100k",
                $"the snapshot context badge read '{Descendants<TextBlock>(context).Single().Text}'");
            Assert(bubble.SnapshotCacheHitText == "49.7%",
                $"the snapshot cache-hit rate read '{bubble.SnapshotCacheHitText}' instead of this round's 14900/30000");
            Assert(Descendants<TextBlock>(speed).Single().Text == "40.0 tok/s",
                $"the snapshot speed badge read '{Descendants<TextBlock>(speed).Single().Text}' instead of the round's last sample");

            // 点击浮窗与活动气泡同一套：图标 · 名称 · 值三列。
            Click(cache);
            var popup = MetricPopup(view);
            var card = popup?.Child as Border;
            Assert(popup is { IsOpen: true } && card is not null && CardText(card).Contains("49.7%"),
                "clicking the snapshot cache-hit badge did not open a popup carrying its rate");
            Save(withData.Window, screenshots, "snapshot-bubble-metrics.png");
            Dismiss(popup);
            Console.WriteLine("INFO: snapshot bubble shows this round's context, cache-hit rate (14900/30000) and speed; missing data stays unknown");
        }
        finally { withData.Window.Close(); }

        // 缺失数据：没有上下文、没有有效配对的缓存样本、没有吞吐样本——什么都不画，也不补成 0%。
        var missing = SnapshotBubble(fixture, new ChatActivitySnapshotView
        {
            Attribution = attribution,
            ObservedAt = now,
            Context = null,
            Usage = [UsageSample("u-missing", now, 9_500, null, MetricQuality.Unknown, null)]
        });

        try
        {
            var view = missing.View;
            var bubble = missing.Bubble;
            Assert(!((Border)view.FindName("SnapshotContextMetric")).IsVisible
                && !((Border)view.FindName("SnapshotCacheHitMetric")).IsVisible
                && !((Border)view.FindName("RecordedSpeedMetric")).IsVisible,
                "a snapshot without context / paired cache samples / throughput still drew badges");
            Assert(!bubble.HasSnapshotContext && !bubble.HasSnapshotCacheHit && bubble.SnapshotCacheHitText is null,
                "missing snapshot data was turned into a value instead of staying unknown");
            Save(missing.Window, screenshots, "snapshot-bubble-missing.png");
            Console.WriteLine("INFO: a snapshot without context, paired cache samples or throughput draws no value badges");
        }
        finally { missing.Window.Close(); }

        // 样本被截断（UsageHasMore）：浮窗必须写明命中率只基于已展示样本；未截断时不写这句话。
        var truncated = SnapshotBubble(fixture, new ChatActivitySnapshotView
        {
            Attribution = attribution,
            ObservedAt = now,
            Usage = [UsageSample("u-truncated", now, 20_000, 12_400, MetricQuality.Reported, null)],
            UsageHasMore = true
        });

        try
        {
            var note = HarnessHub.Client.Localization.Loc.F("Chat.Activity.CacheHitShownSamplesOnly", "1");
            Assert(truncated.Bubble.SnapshotCacheHitDetail is { } detail && detail.Contains(note),
                "a truncated snapshot did not say its hit rate only covers the shown samples");
            Assert(withData.Bubble.SnapshotCacheHitDetail is { } full && !full.Contains(note),
                "an untruncated snapshot claimed its samples were truncated");
            Click((Border)truncated.View.FindName("SnapshotCacheHitMetric"));
            var popup = MetricPopup(truncated.View);
            var card = popup?.Child as Border;
            Assert(popup is { IsOpen: true } && card is not null && CardText(card).Contains(note),
                "the truncated snapshot's popup did not carry the shown-samples note");
            Dismiss(popup);
            Console.WriteLine("INFO: a truncated snapshot's popup says its hit rate only covers the samples shown");
        }
        finally { truncated.Window.Close(); }
    }

    private static (Window Window, FriendActivityBubbleView View, FriendActivityBubbleViewModel Bubble) SnapshotBubble(
        Phase1MainWindowFixture fixture, ChatActivitySnapshotView snapshot)
    {
        var bubble = new FriendActivityBubbleViewModel(fixture.Group, fixture.Alice, "snapshot-metrics");
        bubble.UpdateState(
            Array.Empty<MessageItemViewModel>(),
            Array.Empty<InteractionCardViewModel>(),
            Array.Empty<InteractionCardViewModel>(),
            null, null,
            Array.Empty<HarnessHub.Client.ViewModels.Background.BackgroundTaskItemViewModel>(),
            historical: true,
            new Dictionary<Guid, MessageItemViewModel>(),
            snapshot);
        var view = new FriendActivityBubbleView { DataContext = bubble };
        var window = new Window
        {
            Content = view, Width = 906, Height = 420, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic snapshot bubble metrics"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        Drain();
        return (window, view, bubble);
    }

    private static ChatActivityUsageView UsageSample(string entryId, DateTimeOffset at, long input, long? cached,
        MetricQuality cachedQuality, ReceiverOutputThroughput? throughput) =>
        new(entryId, at, at,
            new ReceiverUsageModel { Provider = "openai", ModelId = "gpt-5.4" },
            new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = new CounterValue { Value = input, Quality = MetricQuality.Reported, Source = "synthetic" },
                OutputTokens = new CounterValue { Value = 620, Quality = MetricQuality.Reported, Source = "synthetic" },
                CachedInputTokens = cached is { } value
                    ? new CounterValue { Value = value, Quality = cachedQuality, Source = "synthetic" }
                    : new CounterValue { Quality = cachedQuality },
                ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
            },
            12_000, throughput, null);

    // ---------- 2026-12-13 第五轮：翻页刷新把新数值更新到原来的历史气泡 ----------

    private static void CheckSnapshotPagingRefresh(string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var attribution = new ActivityTurnAttribution(membershipId, Guid.NewGuid(), "act-refresh", Guid.NewGuid(), null, null);

        ChatActivitySnapshotView WithoutContext(DateTimeOffset at) => new()
        {
            Attribution = attribution,
            Sequence = 1,
            ObservedAt = at,
            Usage = [UsageSample("u-1", at, 20_000, 12_400, MetricQuality.Reported, null)]
        };

        ChatActivitySnapshotView WithContext(DateTimeOffset at) => WithoutContext(at) with
        {
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = new CounterValue { Value = 80_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                WindowTokens = new WindowValue { Value = 200_000, Quality = MetricQuality.Reported },
                Basis = ContextBasis.ExactWindow
            }
        };

        ChatActivitySnapshotView WithNewUsage(DateTimeOffset at) => WithContext(at) with
        {
            Usage = [UsageSample("u-1", at, 20_000, 5_000, MetricQuality.Reported, null)]
        };

        // 解析器：只多了上下文、或只改了样本数值的刷新页，必须被当成变化并覆盖旧快照。
        var resolver = new DefaultFriendTurnAnchorResolver();
        resolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, branchId, [WithoutContext(now)], HasMore: false, LatestSequence: 1));
        var contextChanged = resolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, branchId, [WithContext(now)], HasMore: false, LatestSequence: 1));
        Assert(contextChanged && resolver.TryGetSnapshot(branchId, membershipId, "act-refresh", out var withContext) && withContext.Context is not null,
            "a refresh that only added context was dropped as unchanged");
        var usageChanged = resolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, branchId, [WithNewUsage(now)], HasMore: false, LatestSequence: 1));
        Assert(usageChanged && resolver.TryGetSnapshot(branchId, membershipId, "act-refresh", out var withUsage)
            && withUsage.Usage[0].Usage.CachedInputTokens.Value == 5_000,
            "a refresh that only changed a usage sample was dropped as unchanged");

        // 同一个历史气泡实例：刷新后上下文与命中率就地更新，不新建徽标。
        using var fixture = Phase1MainWindowFixture.Open(906, 1130, ThemeChoice.Light, railExpanded: false);
        var bubble = new FriendActivityBubbleViewModel(fixture.Group, fixture.Alice, "snapshot-refresh");
        var view = new FriendActivityBubbleView { DataContext = bubble };
        var window = new Window
        {
            Content = view, Width = 906, Height = 420, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic snapshot refresh"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        Drain();

        void Apply(ChatActivitySnapshotView snapshot)
        {
            bubble.UpdateState(
                Array.Empty<MessageItemViewModel>(),
                Array.Empty<InteractionCardViewModel>(),
                Array.Empty<InteractionCardViewModel>(),
                null, null,
                Array.Empty<HarnessHub.Client.ViewModels.Background.BackgroundTaskItemViewModel>(),
                historical: true,
                new Dictionary<Guid, MessageItemViewModel>(),
                snapshot);
            Drain();
        }

        try
        {
            Apply(WithoutContext(now));
            var context = (Border)view.FindName("SnapshotContextMetric");
            Assert(!context.IsVisible, "a snapshot without context drew a context badge");

            Apply(WithContext(now));
            Assert(ReferenceEquals(view.DataContext, bubble) && context.IsVisible
                && Descendants<TextBlock>(context).Single().Text == "80k / 200k",
                "a refreshed snapshot did not update the context on the original historical bubble");
            Assert(Descendants<Border>(view).Count(border => border.Name == "SnapshotContextMetric") == 1,
                "the refresh duplicated the snapshot context badge");

            Apply(WithNewUsage(now));
            Assert(bubble.SnapshotCacheHitText == "25.0%",
                $"a refreshed usage sample did not update the cache-hit rate ({bubble.SnapshotCacheHitText})");
            Save(window, screenshots, "snapshot-bubble-refreshed.png");
            Console.WriteLine("INFO: a refreshed snapshot updates context and cache-hit rate on the original historical bubble");
        }
        finally { window.Close(); }
    }

    private static FriendActivityBubbleView LiveBubbleView(ChatView chat, Phase1MainWindowFixture fixture) =>
        Descendants<FriendActivityBubbleView>(chat).Single(candidate => candidate.DataContext is FriendActivityBubbleViewModel bubble
            && ReferenceEquals(bubble.Member, fixture.Alice) && !bubble.IsHistoricalSnapshot);

    /// <summary>The status popup the bubble owns right now (a popup is not part of the bubble's visual tree).</summary>
    private static Popup? MetricPopup(FriendActivityBubbleView view) =>
        view.MetricPopup;

    /// <summary>What a light-dismiss popup does on a press outside it.</summary>
    private static void Dismiss(Popup? popup)
    {
        if (popup is null) return;
        popup.IsOpen = false;
        Drain();
    }

    /// <summary>A popup counts as closed once it no longer reports itself open.</summary>
    private static bool Closed(Popup? popup) => popup is null || !popup.IsOpen;

    private static string CardText(Border card) =>
        string.Join(" | ", Descendants<TextBlock>(card).Select(text => text.Text));

    private static void Wait(int milliseconds)
    {
        System.Threading.Thread.Sleep(milliseconds);
        Drain();
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
