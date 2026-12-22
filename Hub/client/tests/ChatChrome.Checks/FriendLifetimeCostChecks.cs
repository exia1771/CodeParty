using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class FriendLifetimeCostChecks
{
    public static void Run(string? screenshots)
    {
        CheckMappingAndLifetime();
        CheckViews(screenshots);
        Console.WriteLine("PASS: friend lifetime costs survive route/runtime changes, refresh in place, retain currency precision and show frozen/unknown states");
    }

    private static void CheckMappingAndLifetime()
    {
        var admin = Agent();
        var friend = ContractMapping.ToFriend(admin);
        Assert(friend.LifetimeCostText == "0（未知）" && friend.LifetimeCostNote.Contains("未知", StringComparison.Ordinal),
            "unreported lifetime appeared free");
        var at = DateTimeOffset.UtcNow;
        var total = Cost(at, ("USD", "999999999999999999.123456789012"), ("CNY", "0.000000000001"));
        ContractMapping.UpdateFriend(friend, admin with { LifetimeCost = total }, null, null);
        Assert(friend.LifetimeCostText == "估算 USD 999999999999999999.123456789012 · CNY 0.000000000001（部分）",
            "friend refresh lost lifetime precision or combined currencies");
        Assert(friend.ChatRuntime is null && friend.LifetimeCostUpdatedText.Contains(at.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal),
            "lifetime depends on chat runtime or lacks its own update time");

        var member = ContractMapping.ToMember(Member(admin.AgentId, total), []);
        var notifications = 0;
        member.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(MemberViewModel.LifetimeCost)) notifications++; };
        member.UpdateLifetimeCost(total with { Estimate = total.Estimate with { Amounts = total.Estimate.Amounts.ToArray() } });
        Assert(notifications == 0, "a fresh array with identical currency amounts refreshed the whole cost display");
        Assert(member.LifetimeCostText == friend.LifetimeCostText, "member initialization dropped the independent total");
        member.UpdateReceiver(ReceiverStatusViewModel.NotEnabled);
        member.UpdateProfile(member.Name, member.Role, member.RoleKey ?? "developer", "", [], 2, Guid.NewGuid(), Guid.NewGuid(), "pending", "new", at);
        Assert(member.LifetimeCostText == friend.LifetimeCostText && !member.HasChatRuntime,
            "route/connector/runtime change cleared friend lifetime");

        member.UpdateLifetimeCost(Cost(at.AddSeconds(-1), ("USD", "1")));
        member.UpdateLifetimeCost(null);
        Assert(member.LifetimeCostText == friend.LifetimeCostText, "late or limited snapshot erased newer lifetime");
        ContractMapping.UpdateFriend(friend, admin with { LifetimeCost = total with { IsFrozen = true } }, null, null);
        Assert(friend.LifetimeCostFrozenNote?.Contains("已冻结", StringComparison.Ordinal) == true,
            "deleted friend total did not indicate freezing");
        ContractMapping.UpdateFriend(friend, admin with { LifetimeCost = total with { IsFrozen = false } }, null, null);
        Assert(friend.LifetimeCostFrozenNote is null && friend.LifetimeCostText == member.LifetimeCostText,
            "restoring same friend did not preserve its total");
        var replacement = ContractMapping.ToFriend(Agent());
        Assert(replacement.AgentId != friend.AgentId && replacement.LifetimeCostText == "0（未知）", "same-name new friend inherited old total");
        var free = ContractMapping.ToFriend(admin with { LifetimeCost = Cost(at, ("USD", "0.000000")) });
        Assert(free.LifetimeCostText == "估算 USD 0（部分）", "known zero subtotal became unknown or complete lifetime");
    }

    private static void CheckViews(string? screenshots)
    {
        var admin = Agent() with { LifetimeCost = Cost(DateTimeOffset.UtcNow, ("USD", "0.123456789012"), ("CNY", "3.5")) };
        var friend = ContractMapping.ToFriend(admin);
        var profile = new FriendProfileView { DataContext = new ProfileFixture(friend) };
        var window = Show(profile);
        try
        {
            var value = (TextBlock)profile.FindName("FriendLifetimeCostValue");
            Assert(value.IsVisible && value.Text == friend.LifetimeCostText && friend.ChatRuntime is null,
                "friend profile total was hidden without a current runtime");
            Assert(new TextBlockAutomationPeer(value).GetName().Contains("缺失用量未计入", StringComparison.Ordinal),
                "profile accessible text presented the subtotal as a full bill");
            value.BringIntoView(); Drain(); Save(profile, screenshots, "friend-lifetime-cost.png");
            ContractMapping.UpdateFriend(friend, admin with { LifetimeCost = Cost(DateTimeOffset.UtcNow.AddSeconds(1), ("USD", "0.25")) with { IsFrozen = true } }, null, null);
            Drain();
            Assert(value.Text == "估算 USD 0.25（部分）" && new TextBlockAutomationPeer(value).GetName().Contains("已冻结", StringComparison.Ordinal),
                "visible profile did not refresh lifetime/frozen state in place");
        }
        finally { window.Close(); }

        var detail = new MemberDetailView { DataContext = new ReceiverCostChecks.DetailFixture(friend) };
        window = Show(detail);
        try
        {
            var value = (TextBlock)detail.FindName("MemberLifetimeCostValue");
            var star = (FrameworkElement)detail.FindName("MemberLifetimeCostPartialStar");
            Assert(value.IsVisible && value.Text == "$0.25" && star.IsVisible && !friend.HasChatRuntime,
                $"member detail lifetime expected compact '$0.25' + partial star, got '{value.Text}' (visible={value.IsVisible}, star={star.IsVisible})");
            Assert(new TextBlockAutomationPeer(value).GetName().Contains("已冻结", StringComparison.Ordinal),
                "member detail does not explain deletion freeze");
            Save(detail, screenshots, "member-lifetime-cost.png");
        }
        finally { window.Close(); }

        // Missing / unknown lifetime cost must hide the cell cleanly rather than showing "0（未知）".
        var unknownFriend = ContractMapping.ToFriend(Agent());
        var unknownDetail = new MemberDetailView { DataContext = new ReceiverCostChecks.DetailFixture(unknownFriend) };
        window = Show(unknownDetail);
        try
        {
            var value = (TextBlock)unknownDetail.FindName("MemberLifetimeCostValue");
            var summary = (FrameworkElement)unknownDetail.FindName("SummaryStatsCard");
            Assert(!value.IsVisible && !summary.IsVisible,
                "member detail showed lifetime cost or summary strip when all stats are missing");
        }
        finally { window.Close(); }
    }

    private static AgentAdminView Agent() => new()
    {
        AgentId = Guid.NewGuid(), TeamId = Guid.NewGuid(), Name = "固定累计费用好友", Role = "developer", Responsibilities = "",
        Permissions = [], Archived = false, Version = 1
    };

    private static MemberView Member(Guid id, AgentLifetimeCostView cost) => new()
    {
        AgentId = id, Name = "固定累计费用好友", Role = "developer", Responsibilities = "", Permissions = [], Archived = false,
        Version = 1, ActiveRunCount = 0, LifetimeCost = cost
    };

    private static AgentLifetimeCostView Cost(DateTimeOffset at, params (string Currency, string Amount)[] amounts) => new()
    {
        UpdatedAt = at,
        Estimate = new ReceiverCostEstimate
        {
            Amounts = amounts.Select(amount => new ReceiverCostAmount { Currency = amount.Currency, Amount = amount.Amount }).ToArray(),
            Quality = "estimated", Completeness = "partial", Source = "receiver.configured_prices"
        }
    };

    private static Window Show(FrameworkElement view)
    {
        var window = new Window { Content = view, Width = 650, Height = 800, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic lifetime cost check" };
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

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    public sealed class ProfileFixture(MemberViewModel friend)
    {
        public MemberViewModel SelectedFriend { get; } = friend;
        public bool IsDemo => false;
        public object? FriendThoughts => null;
        public ICommand OpenFriendsCommand { get; } = new RelayCommand(() => { });
        public ICommand OpenDirectChatCommand => OpenFriendsCommand;
        public ICommand OpenEditFriendCommand => OpenFriendsCommand;
        public ICommand OpenAccessCommand => OpenFriendsCommand;
        public ICommand OpenFriendDetailCommand => OpenFriendsCommand;
        public ICommand DeleteFriendCommand => OpenFriendsCommand;
    }
}
