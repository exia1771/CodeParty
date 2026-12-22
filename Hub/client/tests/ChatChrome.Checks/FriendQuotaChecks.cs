using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Friend remaining-quota slots (docs/contracts/receiver-quotas.md §2.4 / §5): one unified meter for balances, rolling
/// windows, periods and credits; unknown never reads as 0; stale / reset-passed / offline / failed refresh are spelled out;
/// late or limited refreshes never roll back; and the hover / detail / profile / friend-list slots render the data.
/// </summary>
internal static class FriendQuotaChecks
{
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 8, 0, 0, TimeSpan.Zero);

    public static void Run(string? screenshots)
    {
        CheckMeterText();
        CheckSourcesAndPrimary();
        CheckMemberUpdates();
        CheckViews(screenshots);
        Console.WriteLine("PASS: friend quotas unify balance/window/period/credit meters, keep unknown/stale/offline honest, ignore late refreshes and render in hover, detail, profile and friend list");
    }

    private static void CheckMeterText()
    {
        var five = Meter(Snapshot(Percent("five_hour", "5 小时", "37", Now.AddHours(2).AddMinutes(14), window: 18000)), 0);
        Assert(five is { ValueText: "剩 37%", Level: QuotaLevel.Normal, LevelText: "", IsStale: false } && Math.Abs(five.Ratio - 0.37) < 1e-9
               && five.ResetText == "2 小时 14 分后重置", $"percent window text/ratio wrong: {five.ValueText} {five.ResetText}");
        Assert(Meter(Snapshot(Percent("a", "本周", "20")), 0) is { Level: QuotaLevel.Low, LevelText: "紧张" }, "20% was not low");
        Assert(Meter(Snapshot(Percent("a", "本周", "8")), 0) is { Level: QuotaLevel.Critical, LevelText: "告急" }, "8% was not critical");
        var noReset = Meter(Snapshot(Percent("a", "5 小时", "50", window: 18000)), 0);
        Assert(noReset.ResetText == "5 小时滚动窗口", "window without reset did not explain the window: " + noReset.ResetText);

        var balance = Meter(Snapshot(new ReceiverQuotaMeter
        {
            Id = "balance", Label = "余额", Kind = "balance", Unit = "currency", Currency = "CNY", Remaining = "12.50", Level = "low", Quality = "reported"
        }), 0);
        Assert(balance is { ValueText: "CNY 12.5", Level: QuotaLevel.Low, HasResetText: false } && double.IsNaN(balance.Ratio),
            "limitless balance invented a ratio or ignored the receiver level");
        var plainBalance = Meter(Snapshot(new ReceiverQuotaMeter
        {
            Id = "balance", Label = "余额", Kind = "balance", Unit = "currency", Currency = "USD", Remaining = "3", Quality = "reported"
        }), 0);
        Assert(plainBalance is { Level: QuotaLevel.Unknown, LevelText: "" }, "balance without limit or level was judged");
        var overdrawn = Meter(Snapshot(new ReceiverQuotaMeter
        {
            Id = "balance", Label = "余额", Kind = "balance", Unit = "currency", Currency = "CNY", Remaining = "-3.20", Quality = "reported"
        }), 0);
        Assert(overdrawn is { ValueText: "CNY -3.2", Level: QuotaLevel.Exhausted, LevelText: "已用尽" }, "overdrawn balance not exhausted");

        var credits = Meter(Snapshot(new ReceiverQuotaMeter
        {
            Id = "credits", Label = "积分", Kind = "credits", Unit = "credits", UnitLabel = "点", Remaining = "1200", Limit = "2000",
            ResetsAt = Now.AddDays(3), Quality = "estimated"
        }), 0);
        Assert(credits is { ValueText: "1,200 / 2,000 点", Level: QuotaLevel.Normal, QualityText: "估算" } && Math.Abs(credits.Ratio - 0.6) < 1e-9
               && credits.ResetText.EndsWith(" 重置", StringComparison.Ordinal) && credits.ResetText.Contains('周'),
            $"credits text/quality/reset wrong: {credits.ValueText} {credits.ResetText}");
        var tokens = Meter(Snapshot(new ReceiverQuotaMeter
        {
            Id = "tokens", Label = "本月 Token", Kind = "period", Unit = "tokens", Remaining = "1234567", Limit = "5000000", Quality = "estimated"
        }), 0);
        Assert(tokens.ValueText == "剩 1.23M / 5M Token", "token text: " + tokens.ValueText);
        var requests = Meter(Snapshot(new ReceiverQuotaMeter
        {
            Id = "requests", Label = "今日请求", Kind = "period", Unit = "requests", Remaining = "0", Limit = "50", Quality = "reported"
        }), 0);
        Assert(requests is { ValueText: "剩 0 / 50 次", Level: QuotaLevel.Exhausted } && requests.Ratio == 0, "observed zero not exhausted");

        var unknown = Meter(Snapshot(new ReceiverQuotaMeter { Id = "x", Label = "本周", Kind = "period", Unit = "percent", Quality = "reported" }), 0);
        Assert(unknown is { ValueText: "未知", Level: QuotaLevel.Unknown } && double.IsNaN(unknown.Ratio), "unknown remaining read as 0 or was judged");

        var stale = Meter(Snapshot(Percent("a", "本周", "60")) with { ObservedAt = Now.AddHours(-1) }, 0);
        Assert(stale is { IsStale: true, StateText: "过期" }, "hour-old snapshot not stale with the default 900 s");
        var longLived = Meter(Snapshot(Percent("a", "本周", "60")) with { ObservedAt = Now.AddHours(-1), StaleAfterSeconds = 7200 }, 0);
        Assert(!longLived.IsStale, "stale_after_seconds ignored");
        var reset = Meter(Snapshot(Percent("a", "5 小时", "3", Now.AddMinutes(-1))), 0);
        Assert(reset is { IsStale: true, IsResetPassed: true, StateText: "已到重置时间", ResetText: "已到重置时间，等待刷新" },
            "reset-passed meter still read as current");
        var offline = Meter(Snapshot(Percent("a", "本周", "60")), 0, live: false);
        Assert(offline is { IsOffline: true, StateText: "离线前" }, "offline source not marked");
    }

    private static void CheckSourcesAndPrimary()
    {
        var connectorA = Guid.NewGuid();
        var connectorB = Guid.NewGuid();
        var view = new AgentQuotaView
        {
            Sources =
            [
                Source(connectorA, "Claude Code", Snapshot(
                    Percent("five_hour", "5 小时", "70", Now.AddHours(3)),
                    Percent("weekly", "本周", "40", Now.AddDays(3)),
                    Percent("weekly_opus", "本周 · Opus", "30", Now.AddDays(3)),
                    Percent("old", "旧窗口", "1", Now.AddMinutes(-5))) with { Plan = "Max 套餐" }, Now.AddMinutes(-1)),
                Source(connectorB, "Codex", Snapshot(Percent("five_hour", "5 小时", "8", Now.AddHours(1))), Now.AddMinutes(-2))
            ]
        };
        var quota = FriendQuotaViewModel.From(view, connectorB, Now);
        Assert(quota.Sources[0].ConnectorId == connectorB && quota.Sources[1].Title == "Claude Code · Max 套餐",
            "current connector was not shown first or the title lost harness/plan");
        Assert(quota.PreviewMeters.Count == 1 && quota.HiddenCount == 4 && quota.MoreText == "另有 4 项，点头像查看",
            "hover preview did not follow the first source or miscounted the rest");
        Assert(quota.Primary?.Label == "5 小时" && quota.Primary.Ratio < 0.1 && quota is { IsTight: true, TightText: "5 小时 剩 8%", TightLevel: QuotaLevel.Critical },
            "tightest fresh meter not chosen across sources");
        var claudeOnly = FriendQuotaViewModel.From(view with { Sources = [view.Sources[0]] }, null, Now);
        Assert(claudeOnly.Primary?.Id == "weekly_opus" && claudeOnly.PreviewMeters.Select(meter => meter.Id).SequenceEqual(["five_hour", "weekly", "weekly_opus"])
               && claudeOnly.IsTight is false,
            "reset-passed meter drove the reminder, receiver order was not kept, or 30% read as tight");

        var failed = FriendQuotaViewModel.From(new AgentQuotaView
        {
            Sources = [Source(connectorA, null, Snapshot() with { Error = new ReceiverQuotaError { Code = "unsupported", At = Now } }, Now, live: false)]
        }, null, Now);
        Assert(failed is { HasSources: true, HasPreview: false, IsTight: false } && failed.PreviewEmptyText == "这个账号拿不到额度信息"
               && failed.PreviewNote == "接收端离线，显示离线前的数据 · 最近一次刷新失败：不支持" && failed.Sources[0].Title == "接收端",
            "unsupported/offline source was hidden or presented as normal: " + failed.PreviewNote);
        var none = FriendQuotaViewModel.From(new AgentQuotaView { Sources = [] }, null, Now);
        Assert(none is { HasSources: false, Primary: null } && none.AccessibleText == "没有上报剩余额度", "empty projection invented data");
    }

    private static void CheckMemberUpdates()
    {
        var connector = Guid.NewGuid();
        var newer = new AgentQuotaView { Sources = [Source(connector, "Codex", Snapshot(Percent("five_hour", "5 小时", "20")), Now)] };
        var friend = ContractMapping.ToFriend(Agent() with { Quota = newer });
        Assert(friend.HasQuota && friend.Quota!.Sources[0].Meters[0].ValueText == "剩 20%", "friend mapping dropped the quota");
        friend.UpdateQuota(null, Now.AddMinutes(1));
        Assert(friend.HasQuota, "a null (older Hub / limited) refresh erased the quota");
        friend.UpdateQuota(new AgentQuotaView { Sources = [Source(connector, "Codex", Snapshot(Percent("five_hour", "5 小时", "90")), Now.AddMinutes(-5))] }, Now.AddMinutes(1));
        Assert(friend.Quota!.Sources[0].Meters[0].ValueText == "剩 20%", "a late refresh rolled the quota back");
        friend.UpdateQuota(new AgentQuotaView { Sources = [] }, Now.AddMinutes(1));
        Assert(!friend.HasQuota && friend.QuotaAccessibleText.Contains("不算作 0", StringComparison.Ordinal), "a revoked source stayed visible");

        var admin = Agent();
        var member = ContractMapping.ToMember(Member(admin.AgentId, newer), []);
        Assert(member.HasQuota, "member mapping dropped the quota");
        var updates = 0;
        member.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(MemberViewModel.Quota)) updates++; };
        member.UpdateQuota(newer, DateTimeOffset.UtcNow);
        member.UpdateQuota(new AgentQuotaView { Sources = [Source(connector, "Codex", Snapshot(Percent("five_hour", "5 小时", "20")), Now)] }, DateTimeOffset.UtcNow);
        Assert(updates == 0, "an identical refresh rebuilt the quota within 30 s");
        member.UpdateQuota(newer, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert(updates == 1, "an unchanged quota was not rebuilt so countdowns and staleness could advance");
        member.UpdateQuota(new AgentQuotaView { Sources = [Source(connector, "Codex", Snapshot(Percent("five_hour", "5 小时", "19")), Now)] }, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert(updates == 2 && member.Quota!.Sources[0].Meters[0].ValueText == "剩 19%", "a changed meter was suppressed");
    }

    private static void CheckViews(string? screenshots)
    {
        var now = DateTimeOffset.UtcNow;
        var connector = Guid.NewGuid();
        var quota = new AgentQuotaView
        {
            Sources =
            [
                Source(connector, "Claude Code", new ReceiverQuotaSnapshot
                {
                    ObservedAt = now.AddMinutes(-1), Plan = "Max 套餐",
                    Meters =
                    [
                        Percent("five_hour", "5 小时", "12", now.AddHours(2).AddMinutes(14), window: 18000),
                        Percent("weekly", "本周", "82", now.AddDays(3)),
                        new ReceiverQuotaMeter { Id = "balance", Label = "余额", Kind = "balance", Unit = "currency", Currency = "CNY", Remaining = "48.6", Quality = "reported" },
                        new ReceiverQuotaMeter { Id = "credits", Label = "积分", Kind = "credits", Unit = "credits", Remaining = "1200", Limit = "2000", Quality = "estimated", ResetsAt = now.AddDays(20) }
                    ]
                }, now)
            ]
        };
        var friend = ContractMapping.ToFriend(Agent() with { Quota = quota });

        var profile = new FriendProfileView { DataContext = new FriendLifetimeCostChecks.ProfileFixture(friend) };
        var window = Show(profile);
        try
        {
            var sources = (ItemsControl)profile.FindName("FriendQuotaSources");
            var absent = (TextBlock)profile.FindName("FriendQuotaAbsent");
            Drain();
            var texts = Descendants<TextBlock>(sources).Select(block => block.Text).ToArray();
            Assert(sources.IsVisible && !absent.IsVisible && texts.Contains("Claude Code · Max 套餐") && texts.Contains("剩 12%") && texts.Contains("紧张")
                   && texts.Contains("CNY 48.6") && texts.Contains("1,200 / 2,000 积分") && texts.Contains("估算"),
                "profile quota card did not render all meters: " + string.Join(" | ", texts));
            // 2026-11-07 user: a meter with only the current amount (no total) shows no bar.
            var bars = Descendants<QuotaBar>(sources).ToArray();
            Assert(bars.Length == 4 && double.IsNaN(bars[2].Ratio) && !bars[2].IsVisible && bars.Where((_, index) => index != 2).All(bar => bar.IsVisible),
                "meters with a total need a bar; the limitless balance must stay unknown and draw none");
            sources.BringIntoView(); Drain(); Save(profile, screenshots, "friend-quota-profile.png");
        }
        finally { window.Close(); }

        var silent = ContractMapping.ToFriend(Agent());
        var detail = new MemberDetailView { DataContext = new ReceiverCostChecks.DetailFixture(silent) };
        window = Show(detail);
        try
        {
            var section = (FrameworkElement)detail.FindName("MemberQuotaSection");
            var sources = (ItemsControl)detail.FindName("MemberQuotaSources");
            Assert(!section.IsVisible && !sources.IsVisible,
                "member detail should hide the quota section cleanly when no quota is reported");
            silent.UpdateQuota(quota); Drain();
            Assert(section.IsVisible && sources.IsVisible, "detail did not refresh the quota in place");
            var detailTexts = Descendants<TextBlock>(sources).Where(b => b.IsVisible).Select(b => b.Text).ToArray();
            Assert(detailTexts.Contains("5 小时") && detailTexts.Contains("12%") && detailTexts.Contains("82%"),
                "detail quota section did not show integer-rounded percentages: " + string.Join(" | ", detailTexts));
            sources.BringIntoView(); Drain();
            Save(detail, screenshots, "friend-quota-detail.png");
        }
        finally { window.Close(); }

        var group = new GroupViewModel("固定群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        var implicitStyles = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Implicit.xaml") };
        Application.Current.Resources.MergedDictionaries.Add(implicitStyles);
        var anchor = new Border { Width = 40, Height = 40 };
        window = Show(anchor);
        try
        {
            var chat = new ChatView { DataContext = new ChatFixture(group) };
            var tip = (ToolTip)chat.Resources["RuntimeTip"];
            tip.DataContext = new MessageItemViewModel(friend, "固定测试消息", DateTimeOffset.UtcNow);
            tip.PlacementTarget = anchor;
            tip.IsOpen = true;
            try
            {
                Drain();
                var texts = Descendants<TextBlock>(tip).Where(block => block.IsVisible).Select(block => block.Text).ToArray();
                Assert(texts.Contains("额度") && texts.Contains("12%") && texts.Contains("82%")
                       && texts.Contains("CNY 48.6") && texts.Contains("1,200 / 2,000")
                       && !texts.Any(t => t.Contains("另有", StringComparison.Ordinal) || t.Contains("点头像查看", StringComparison.Ordinal)),
                    "chat avatar tooltip did not render integer-% quota rows cleanly without overflow/click hints: " + string.Join(" | ", texts));
                Save(tip, screenshots, "friend-quota-chat-tip.png");
            }
            finally { tip.IsOpen = false; }

            // Quota refresh failure renders a single warning row at the bottom of the hover card.
            var failedFriend = ContractMapping.ToFriend(Agent() with
            {
                Quota = new AgentQuotaView
                {
                    Sources =
                    [
                        Source(connector, "Claude Code", new ReceiverQuotaSnapshot
                        {
                            ObservedAt = now.AddMinutes(-2),
                            Meters = [Percent("weekly", "本周", "92.6", now.AddDays(2))],
                            Error = new ReceiverQuotaError { Code = "rate_limited", At = now.AddMinutes(-1) }
                        }, now)
                    ]
                }
            });
            var panel = new OverviewPanel();
            var hover = new ToolTip { Content = OverviewPanel.BuildHoverCard(group, failedFriend, failedFriend.AgentId!.Value), ContentTemplate = (DataTemplate)panel.FindResource("MemberRuntimeCardTemplate"), PlacementTarget = anchor };
            hover.IsOpen = true;
            try
            {
                Drain();
                var texts = Descendants<TextBlock>(hover).Where(block => block.IsVisible).Select(block => block.Text).ToArray();
                Assert(texts.Contains("额度") && texts.Contains("本周") && texts.Contains("93%") && texts.Contains("额度刷新失败"),
                    "overview avatar hover card lost rounded integer-% quota or bottom refresh-failure warning: " + string.Join(" | ", texts));
                Save(hover, screenshots, "friend-quota-overview-hover.png");
            }
            finally { hover.IsOpen = false; }

            var unreported = ContractMapping.ToFriend(Agent());
            var silentTip = (ToolTip)chat.Resources["RuntimeTip"];
            silentTip.DataContext = new MessageItemViewModel(unreported, "固定测试消息", DateTimeOffset.UtcNow);
            silentTip.PlacementTarget = anchor;
            silentTip.IsOpen = true;
            try
            {
                Drain();
                Assert(!Descendants<TextBlock>(silentTip).Any(block => block.IsVisible && block.Text == "额度"), "tooltip showed a quota section without data");
            }
            finally { silentTip.IsOpen = false; }
        }
        finally
        {
            window.Close();
            Application.Current.Resources.MergedDictionaries.Remove(implicitStyles);
        }

        // Friend list: a badge only when the tightest fresh meter is low or worse.
        var calm = ContractMapping.ToFriend(Agent() with
        {
            Name = "额度充足的好友",
            Quota = new AgentQuotaView { Sources = [Source(connector, "Codex", Snapshot(Percent("weekly", "本周", "82")) with { ObservedAt = now }, now)] }
        });
        Assert(friend.Quota is { IsTight: true, TightText: "5 小时 剩 12%" } && calm.Quota is { IsTight: false }, "friend list reminder state wrong");
        var rail = new ItemsControl
        {
            ItemsSource = new[] { friend, calm },
            ItemTemplate = (DataTemplate)System.Windows.Markup.XamlReader.Parse(
                """
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                  <Border Style="{StaticResource Quota.TightBadge}" Visibility="{Binding Quota.IsTight, Converter={StaticResource Quota.VisibleWhen}, FallbackValue=Collapsed}"
                          AutomationProperties.Name="{Binding Quota.Primary.AccessibleText}">
                    <TextBlock Text="{Binding Quota.TightText}" />
                  </Border>
                </DataTemplate>
                """)
        };
        window = Show(rail);
        try
        {
            var badges = Descendants<Border>(rail).Where(border => border.Style == (Style)Application.Current.FindResource("Quota.TightBadge")).ToArray();
            Assert(badges.Length == 2 && badges[0].IsVisible && !badges[1].IsVisible
                   && AutomationProperties.GetName(badges[0]).Contains("紧张", StringComparison.Ordinal),
                "tight badge visibility or accessible text wrong");
        }
        finally { window.Close(); }
    }

    private static QuotaMeterViewModel Meter(ReceiverQuotaSnapshot snapshot, int index, bool live = true) =>
        FriendQuotaViewModel.From(new AgentQuotaView { Sources = [Source(Guid.NewGuid(), "固定接收端", snapshot, Now, live)] }, null, Now).Sources[0].Meters[index];

    private static ReceiverQuotaSnapshot Snapshot(params ReceiverQuotaMeter[] meters) => new() { ObservedAt = Now, Meters = meters };

    private static ReceiverQuotaMeter Percent(string id, string label, string remaining, DateTimeOffset? resetsAt = null, long? window = null) => new()
    {
        Id = id, Label = label, Kind = window is null ? "period" : "window", Unit = "percent", Remaining = remaining, ResetsAt = resetsAt,
        WindowSeconds = window, Quality = "reported"
    };

    private static ReceiverQuotaSourceView Source(Guid connector, string? harness, ReceiverQuotaSnapshot snapshot, DateTimeOffset receivedAt, bool live = true) => new()
    {
        ConnectorId = connector, HarnessName = harness, Live = live, ReceivedAt = receivedAt, Snapshot = snapshot
    };

    private static AgentAdminView Agent() => new()
    {
        AgentId = Guid.NewGuid(), TeamId = Guid.NewGuid(), Name = "固定额度好友", Role = "developer", Responsibilities = "",
        Permissions = [], Archived = false, Version = 1
    };

    private static MemberView Member(Guid id, AgentQuotaView quota) => new()
    {
        AgentId = id, Name = "固定额度好友", Role = "developer", Responsibilities = "", Permissions = [], Archived = false,
        Version = 1, ActiveRunCount = 0, Quota = quota
    };

    private static Window Show(FrameworkElement view)
    {
        var window = new Window { Content = view, Width = 650, Height = 900, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic quota check" };
        window.Show(); Drain(); return window;
    }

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
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
