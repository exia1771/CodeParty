using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class ReceiverCostChecks
{
    public static void Run(string? screenshots)
    {
        CheckQualityAndPrecision();
        CheckCacheScopes();
        CheckDetailAndTooltip(screenshots);
        CheckChatAvatarTipAndCacheBar(screenshots);
        Console.WriteLine("PASS: receiver cost scopes, unknown/free/partial values, currency precision, stale details, cache-hit bar and tooltip bindings");
    }

    private static void CheckQualityAndPrecision()
    {
        var missing = new ChatRuntimeViewModel(Runtime() with { Usage = null, SessionUsage = null }, true);
        Assert(missing.ChatCostText == "0（未知）" && missing.SessionCostText == "0（未知）",
            "missing estimates became known zero");
        Assert(missing.ChatCostNote.Contains("未提供", StringComparison.Ordinal)
            && missing.ChatCacheWriteInputText == "未提供", "legacy receiver lost missing-value meaning");

        var unknown = new ChatRuntimeViewModel(Runtime(new ReceiverCostEstimates
        {
            LatestTurn = new ReceiverCostEstimate { Amounts = [], Quality = "unknown", Completeness = "unknown", Source = "receiver.configured_prices" }
        }), true);
        Assert(unknown.ChatCostText == "0（未知）" && unknown.ChatCostNote.Contains("缺少", StringComparison.Ordinal),
            "unknown estimate was confused with unreported data");

        var free = new ChatRuntimeViewModel(Runtime(new ReceiverCostEstimates { LatestTurn = Estimate("complete", ("USD", "0.000000")) }), true);
        Assert(free.ChatCostText == "估算 USD 0" && !free.ChatCostText.Contains("未知", StringComparison.Ordinal),
            "explicit free pricing became unknown");
        Assert(free.Snapshot.Cost.Quality == MetricQuality.Unknown && free.Snapshot.Cost.Amount is null,
            "chat estimate leaked into the task runtime cost");

        var precise = new ChatRuntimeViewModel(Runtime(new ReceiverCostEstimates
        {
            LatestTurn = Estimate("partial", ("USD", "999999999999999999.123456789012"), ("CNY", "0.000000000001")),
            Session = Estimate("complete", ("USD", "12.340000"))
        }), false);
        Assert(precise.ChatCostText == "估算 USD 999999999999999999.123456789012 · CNY 0.000000000001（部分）",
            "currency amounts were converted, merged or rounded");
        Assert(precise.SessionCostText == "估算 USD 12.34" && !precise.SessionCostText.Contains("部分", StringComparison.Ordinal),
            "latest turn and session estimates were mixed");
        Assert(precise.ChatCostNote.Contains("未计入", StringComparison.Ordinal)
            && precise.SessionCostNote.Contains("不重算历史", StringComparison.Ordinal)
            && precise.CostUpdatedText.Contains("最后一次", StringComparison.Ordinal),
            "partial coverage, price history or staleness was hidden");
        Assert(precise.ChatAccessibleText.Contains(precise.ChatCostText, StringComparison.Ordinal)
            && precise.ChatAccessibleText.Contains("最后一次", StringComparison.Ordinal), "accessible chat summary lost estimate quality");

        // Valid session counters take priority over the latest turn; empty/unknown states never become 0%.
        var partialHit = new ChatRuntimeViewModel(Runtime() with { SessionUsage = Usage(100, 20, 40, 7) }, true);
        Assert(partialHit.HasCacheHitBar && Math.Abs(partialHit.CacheHitBarRatio - 0.4) < 0.0001
            && partialHit.ChatCacheHitText == "40.0%" && partialHit.CacheHitBarTip.Contains("不是最近一轮", StringComparison.Ordinal),
            "session cache-hit bar lost its ratio, scope wording or hit text");
        var zeroHit = new ChatRuntimeViewModel(Runtime() with { SessionUsage = Usage(100, 20, 0, 7) }, true);
        Assert(zeroHit.HasCacheHitBar && zeroHit.CacheHitBarRatio == 0 && zeroHit.ChatCacheHitText == "0.0%",
            "a real 0% cache hit was hidden or shown as unknown");
        var fullHit = new ChatRuntimeViewModel(Runtime() with { SessionUsage = Usage(100, 20, 100, 7) }, true);
        Assert(fullHit.HasCacheHitBar && Math.Abs(fullHit.CacheHitBarRatio - 1) < 0.0001 && fullHit.ChatCacheHitText == "100.0%",
            "a full cache hit was not drawn as 100%");
        var nearFull = new ChatRuntimeViewModel(Runtime() with { SessionUsage = Usage(1000, 20, 999, 7) }, true);
        Assert(nearFull.ChatCacheHitText == "99.9%" && nearFull.CacheHitBarRatio < 1,
            "a partial cache hit rounded up to 100%");
        var zeroInput = new ChatRuntimeViewModel(Runtime() with { SessionUsage = Usage(0, 20, 0, 7), Usage = null }, true);
        Assert(!zeroInput.HasCacheHitBar && zeroInput.ChatCacheHitText == "无法计算" && zeroInput.CacheHitBarRatio == 0,
            "zero input drew a 0% cache-hit bar");
        var unsupported = new ChatRuntimeViewModel(Runtime() with
        {
            SessionUsage = Usage(100, 20, 40, 7) with { Coverage = "unsupported" }, Usage = null
        }, true);
        Assert(!unsupported.HasCacheHitBar && unsupported.ChatCacheHitText == "不提供",
            "an unsupported cache-hit report drew a bar or a number");
        var estimated = new ChatRuntimeViewModel(Runtime() with
        {
            SessionUsage = Usage(100, 20, 40, 7) with
            {
                CachedInputTokens = new CounterValue { Value = 40, Quality = MetricQuality.Estimated, Source = "fixed.test" }
            }
        }, true);
        Assert(estimated.ChatCacheHitText.StartsWith("约 ", StringComparison.Ordinal) && estimated.HasCacheHitBar
            && estimated.CacheHitBarTip.Contains("估算", StringComparison.Ordinal), "estimated cache counters lost their marker");
        Assert(!missing.HasCacheHitBar && missing.ChatCacheHitText == "未提供", "missing session usage drew a cache-hit bar");
    }

    private static void CheckCacheScopes()
    {
        var unknown = new CounterValue { Quality = MetricQuality.Unknown };
        ReceiverRuntimeUsage?[] unavailableSessions =
        [
            null,
            Usage(1000, 20, 400, 7) with { InputTokens = unknown },
            Usage(1000, 20, 400, 7) with { CachedInputTokens = unknown },
            Usage(1000, 20, 400, 7) with { Coverage = "unsupported" },
            Usage(0, 20, 0, 0),
            Usage(100, 20, 101, 0)
        ];
        foreach (var session in unavailableSessions)
        {
            var runtime = new ChatRuntimeViewModel(Runtime() with { SessionUsage = session, Usage = Usage(100, 20, 70, 0) }, true);
            Assert(runtime.HasCacheHitBar && runtime.ChatCacheHitText == "70.0%" && runtime.CacheHitBarRatio == 0.7,
                "unavailable session counters did not fall back to the complete turn ratio");
            Assert(runtime.CacheHitLabel == "这一轮缓存命中" && runtime.CacheHitDetailLabel == "缓存命中（这一轮）"
                && runtime.ChatCacheHitNote.Contains("会话累计不可用", StringComparison.Ordinal)
                && runtime.CacheHitBarTip.Contains("缓存读取 70 / 输入 100", StringComparison.Ordinal)
                && runtime.ChatCacheHitAccessibleText.StartsWith("这一轮", StringComparison.Ordinal)
                && runtime.CacheHitBarAccessibleText.StartsWith("这一轮", StringComparison.Ordinal),
                "turn fallback lost its visible, tooltip or accessible scope, or mixed its denominator with the session");
        }
        foreach (var cached in new[] { 0L, 100L })
        {
            var runtime = new ChatRuntimeViewModel(Runtime() with { SessionUsage = null, Usage = Usage(100, 20, cached, 0) }, true);
            Assert(runtime.HasCacheHitBar && runtime.CacheHitBarRatio == cached / 100d,
                "a real zero/full turn cache hit was hidden");
        }
        var estimated = new ChatRuntimeViewModel(Runtime() with
        {
            SessionUsage = null,
            Usage = Usage(100, 20, 70, 0) with { CachedInputTokens = Counter(70) with { Quality = MetricQuality.Estimated } }
        }, true);
        Assert(estimated.ChatCacheHitText == "约 70.0%" && estimated.CacheHitBarTip.Contains("估算", StringComparison.Ordinal),
            "estimated turn cache hit lost its quality");
        var preferred = new ChatRuntimeViewModel(Runtime(), true);
        Assert(preferred.ChatCacheHitText == "40.0%" && preferred.CacheHitLabel == "本次会话缓存命中"
            && preferred.CacheHitDetailLabel == "缓存命中", "valid session cache scope was replaced by the turn");
        foreach (var usage in unavailableSessions)
        {
            var runtime = new ChatRuntimeViewModel(Runtime() with { SessionUsage = null, Usage = usage }, true);
            Assert(!runtime.HasCacheHitBar && !runtime.ChatCacheHitText.Contains('%'),
                "an unavailable turn invented a fallback percentage");
        }
    }

    private static void CheckDetailAndTooltip(string? screenshots)
    {
        var member = new MemberViewModel("固定费用示例好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid() };
        var source = Runtime(new ReceiverCostEstimates
        {
            LatestTurn = Estimate("partial", ("USD", "0.012345")) with { ModelId = "example-model", PricingVersion = new string('a', 64) },
            Session = Estimate("partial", ("CNY", "2.5"), ("USD", "0.15"))
        });
        Update(member, source, live: false);
        var detail = new MemberDetailView { DataContext = new DetailFixture(member) };
        var window = new Window
        {
            Content = detail, Width = 650, Height = 800, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic receiver cost check"
        };
        window.Show();
        try
        {
            Drain();
            var latest = (TextBlock)detail.FindName("ChatCostValue");
            var session = (TextBlock)detail.FindName("SessionCostValue");
            var updated = (TextBlock)detail.FindName("CostUpdatedValue");
            Assert(latest.Text == "估算 USD 0.012345（部分）" && session.Text == "估算 CNY 2.5 · USD 0.15（部分）",
                "detail cost bindings lost scope, currencies or partial state");
            Assert(new TextBlockAutomationPeer(latest).GetName() == "这一轮费用 " + latest.Text,
                "detail estimate lacks an accessible scope");
            Assert(updated.Text.Contains("最后一次估算", StringComparison.Ordinal), "expired estimate appeared live");
            Assert(member.ChatRuntime?.SessionCacheWriteInputText == "7" && member.ChatRuntime.ChatCacheWriteInputText == "2",
                "cache writes lost their turn/session scope");
            var cacheBar = (QuotaBar)detail.FindName("CacheHitBar");
            Assert(cacheBar.IsVisible && Math.Abs(cacheBar.Ratio - 0.4) < 0.001
                && AutomationProperties.GetName(cacheBar).Contains("缓存命中", StringComparison.Ordinal),
                "the session token card lost its cache-hit bar, ratio or accessible name");
            session.BringIntoView();
            Drain();
            Save(detail, screenshots, "receiver-cost-estimates.png");

            Update(member, source with { SessionUsage = null }, live: true);
            Drain();
            Assert(((TextBlock)detail.FindName("CacheHitScopeLabel")).Text == "缓存命中（这一轮）"
                && Math.Abs(cacheBar.Ratio - 0.15) < 0.001
                && AutomationProperties.GetName(cacheBar).StartsWith("这一轮", StringComparison.Ordinal),
                "the session token card mislabeled the latest-turn fallback");

            // Replace the complete receiver picture as a real member refresh does. A new unknown
            // snapshot must clear old known amounts, not keep the last amount as a current value.
            Update(member, source with { CostEstimates = new ReceiverCostEstimates { LatestTurn = Estimate("complete", ("USD", "0")) } }, live: true);
            Drain();
            Assert(latest.Text == "估算 USD 0" && session.Text == "0（未知）" && !updated.Text.Contains("最后一次", StringComparison.Ordinal),
                "receiver refresh retained a stale amount, stale scope or stale quality");

            var chat = new ChatView { DataContext = new ChatFixture(new GroupViewModel("固定群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel())) };
            var tip = (ToolTip)chat.Resources["RuntimeTip"];
            tip.DataContext = new MessageItemViewModel(member, "固定测试消息", DateTimeOffset.UtcNow);
            tip.PlacementTarget = detail;
            tip.IsOpen = true;
            try
            {
                Drain();
                var text = Descendants<TextBlock>(tip).Select(block => block.Text).ToArray();
                Assert(text.Contains("本次会话费用") && text.Contains("0（未知）"),
                    "chat tooltip does not expose the session estimate scope");
                Assert(text.Contains("会话 Token") && text.Any(line => line.Contains("输入", StringComparison.Ordinal) && line.Contains("输出", StringComparison.Ordinal)),
                    "chat tooltip omitted the current session token line");
            }
            finally { tip.IsOpen = false; }
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 2026-11-08: hovering a friend's avatar inside the conversation shows the same runtime card as the rail (the message
    /// header's RuntimeTip), and that card carries the session cache-hit bar.
    /// </summary>
    private static void CheckChatAvatarTipAndCacheBar(string? screenshots)
    {
        var member = new MemberViewModel("固定头像好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid() };
        Update(member, Runtime(new ReceiverCostEstimates { LatestTurn = Estimate("complete", ("USD", "0.01")) }), live: true);
        var group = new GroupViewModel("固定头像群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel());
        group.Items.Add(new MessageItemViewModel(member, "固定头像提示消息", DateTimeOffset.UtcNow));
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat, Width = 760, Height = 560, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic chat avatar tip"
        };
        window.Show();
        try
        {
            Drain();
            var avatar = Descendants<Button>(chat).FirstOrDefault(button => button.Name == "Avatar" && button.IsVisible);
            Assert(avatar?.ToolTip is ToolTip, "the chat avatar kept its plain name tooltip");
            var tip = (ToolTip)avatar!.ToolTip;
            tip.PlacementTarget = avatar;
            tip.IsOpen = true;
            try
            {
                Drain();
                var text = Descendants<TextBlock>(tip).Select(block => block.Text).ToArray();
                Assert(text.Contains("本次会话缓存命中") && text.Contains("40.0%"),
                    "the chat avatar hover card did not show the session cache-hit text: " + string.Join(" | ", text));
                var bar = Descendants<QuotaBar>(tip).SingleOrDefault(item => item.Name == "CacheHitBar");
                Assert(bar is { IsVisible: true } && Math.Abs(bar.Ratio - 0.4) < 0.001
                    && AutomationProperties.GetName(bar).Contains("缓存命中", StringComparison.Ordinal),
                    "the chat avatar hover card lost its cache-hit bar, ratio or accessible name");
                Save(tip, screenshots, "chat-avatar-runtime-tip.png");
                Update(member, Runtime() with { SessionUsage = null }, live: true);
                Drain();
                text = Descendants<TextBlock>(tip).Select(block => block.Text).ToArray();
                bar = Descendants<QuotaBar>(tip).SingleOrDefault(item => item.Name == "CacheHitBar");
                Assert(text.Contains("这一轮缓存命中") && text.Contains("15.0%")
                    && !text.Contains("本次会话缓存命中") && bar is { IsVisible: true }
                    && Math.Abs(bar.Ratio - 0.15) < 0.001
                    && AutomationProperties.GetName(bar).StartsWith("这一轮", StringComparison.Ordinal),
                    "the avatar hover card did not refresh the fallback scope, ratio and accessible text together");
            }
            finally { tip.IsOpen = false; }
        }
        finally { window.Close(); }
    }

    private static ReceiverRuntime Runtime(ReceiverCostEstimates? cost = null) => new()
    {
        ObservedAt = DateTimeOffset.UtcNow.AddMinutes(-2), CostEstimates = cost,
        Usage = Usage(20, 4, 3, 2), SessionUsage = Usage(100, 20, 40, 7)
    };

    private static ReceiverRuntimeUsage Usage(long input, long output, long read, long write) => new()
    {
        Coverage = "self", InputTokens = Counter(input), OutputTokens = Counter(output), CachedInputTokens = Counter(read),
        CacheWriteInputTokens = Counter(write), ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
    };

    private static CounterValue Counter(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.test" };

    private static ReceiverCostEstimate Estimate(string completeness, params (string Currency, string Amount)[] amounts) => new()
    {
        Amounts = amounts.Select(amount => new ReceiverCostAmount { Currency = amount.Currency, Amount = amount.Amount }).ToArray(),
        Quality = "estimated", Completeness = completeness, Source = "receiver.configured_prices"
    };

    private static void Update(MemberViewModel member, ReceiverRuntime runtime, bool live) => member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
    {
        Status = live ? ReceiverStatuses.Live : ReceiverStatuses.Expired, Session = ReceiverSessionStates.Ready,
        Activity = ReceiverActivities.Idle, Runtime = runtime, ReportedAt = runtime.ObservedAt,
        ExpiresAt = live ? DateTimeOffset.UtcNow.AddMinutes(1) : DateTimeOffset.UtcNow.AddMinutes(-1)
    }, true, DateTimeOffset.UtcNow));

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(FrameworkElement view, string? folder, string name)
    {
        if (folder is null) return;
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name)); encoder.Save(stream);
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

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    public sealed class DetailFixture(MemberViewModel member)
    {
        public MemberViewModel DetailMember { get; } = member;
        public ICommand CloseMemberCommand { get; } = new RelayCommand(() => { });
        public ICommand RemoveFromGroupCommand => CloseMemberCommand;
        public bool CanRemoveDetailMember => false;
        public string? DetailError => null;
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
