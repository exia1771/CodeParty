using System.Windows;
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
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;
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
        Console.WriteLine("PASS: long activity flyouts fold to the first screen with a total and an expand entry, the working status only acts through its stop/continue button, icon-only badges take icon width, and dynamic numbers keep their width across digit changes");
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
        var speed = (Border)view.FindName("LiveThroughputMetric");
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

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
