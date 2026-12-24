using System.Globalization;
using HarnessHub.Client.Views.Chat;
using System.IO;
using System.Numerics;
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
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// 全景 view-model math (session scopes, cache inside input, exact currencies, unknown / partial / stale / demo) plus the
/// merged right panel (folder card and work view) plus the activity bar's all-member progress view. Member profile,
/// invite and 重开原生会话（仅此好友·当前分支） remain reachable after retiring the separate member dock.
/// </summary>
public static class OverviewRingChecks
{
    public static void Run(string? screenshots)
    {
        Stage("scope math", CheckScopeMath);
        Stage("partial and overflow math", CheckPartialAndOverflow);
        Stage("context data", CheckContextData);
        Stage("missing information", CheckMissingInformation);
        Stage("all-member progress scroll", () => CheckUnknownAndOverflowDock(screenshots));
        Stage("member session menu", () => CheckMemberSessionMenu(screenshots));
        Stage("workspace request vs confirmed status", CheckWorkspaceRequestVsConfirmedStatus);
        Stage("direct panel", () => CheckDirectPanel(screenshots));
        Stage("conversation switch", CheckConversationSwitch);
        // Last: it swaps palettes for the dark / high-contrast shots.
        Stage("panel and palettes", () => CheckPanel(screenshots));
        Console.WriteLine("PASS: session overview scopes, cache subsets inside the input span, exact currencies, unknown/partial/stale/demo values, merged panel, all-member progress list, avatar session menu and narrow/dark/high-contrast layout");
    }

    private static void Stage(string name, Action action)
    {
        Console.WriteLine("OVERVIEW START: " + name);
        action();
        Console.WriteLine("OVERVIEW DONE: " + name);
    }

    /// <summary>Elements of the retired session usage card and 全景 / 群资源 tabs (2026-11-10 一期 R2).</summary>
    private static readonly string[] RemovedElements =
    [
        "OverviewTab", "ResourcesTab", "SessionUsageCard", "SessionUsageVisual", "UsageBar", "UsageBarButton", "UsageSummary",
        "OverviewTotal", "UsageCost", "ContextSessions", "BarDetailsPopup", "BarDetailsList", "UnknownUsageButton"
    ];

    private static void AssertMergedLayout(OverviewPanel panel)
    {
        var present = RemovedElements.Where(name => panel.FindName(name) is not null).ToArray();
        Assert(present.Length == 0, "retired usage card / tab elements are still in the panel: " + string.Join(", ", present));
        Assert(!Descendants<UsageBar>(panel).Any() && !Descendants<ContextBar>(panel).Any() && !Descendants<TreeView>(panel).Any()
            && !Descendants<RadioButton>(panel).Any(button => button.IsVisible), "usage bars, the file tree or the page tabs are still drawn");
        // 2026-11-10 第二轮：“全景”标题栏与右栏里的收起按钮都已删除，收起 / 展开只用聊天标题的面板按钮。
        Assert(panel.FindName("PanelTitle") is null && panel.FindName("CollapseButton") is null, "the removed 全景 header is back");
        var folder = (FrameworkElement)panel.FindName("FolderBindingCard");
        var work = (FrameworkElement)panel.FindName("WorkView");
        // 2026-11-24 Exia: two floating tiles — combined folder+files (collapses to folder row when 0 files) and full friend list.
        var friends = (FrameworkElement)panel.FindName("FriendsList");
        var hasFiles = (panel.DataContext as IChatHost)?.SelectedGroup?.Work.HasFiles == true;
        Assert(folder.IsVisible && panel.FindName("MemberDock") is null && friends is ActivityOverflowView { IsVisible: true },
            "overview must show folder content and the floating friend list (not the retired member dock)");
        if (hasFiles)
        {
            Assert(work.IsVisible && Bounds(folder, panel).Bottom <= Bounds(work, panel).Top + 1.5 && Bounds(work, panel).Top < Bounds(friends, panel).Top,
                "folder row is not above changed files, or the friend list is not below them");
        }
        else
        {
            Assert(!work.IsVisible && Bounds(folder, panel).Bottom < Bounds(friends, panel).Top,
                "zero-file combined tile must collapse the files section and stay above the friend list");
        }
    }

    private static void CheckScopeMath()
    {
        var a = Friend("固定甲", 100, 20, 60, 10, "USD", "0.1");
        var b = Friend("固定乙", 200, 100, 120, 20, "CNY", "2.5");
        var all = ProjectOverviewViewModel.FromSessions("全部好友", [a, b, a]);
        Assert(all.Input.Value == 300 && all.Output.Value == 120 && all.CacheRead.Value == 180 && all.CacheWrite.Value == 30,
            "current friend session totals did not deduplicate identities or used latest turn instead");
        Assert(all.TotalTokens == 420 && all.Total.Value == 420 && all.TotalTokensText == "420" && all.CostLines.SequenceEqual(["CNY 2.5", "USD 0.1"]),
            "cache was added twice or currencies/lifetime costs were combined");
        Assert(Math.Abs(all.InputShare - 300d / 420) < 0.000001 && Math.Abs(all.CacheReadShare - 0.6) < 0.000001 && Math.Abs(all.CacheWriteShare - 0.1) < 0.000001,
            "bar split did not use input + output, or cache used output / total as the denominator");
        Assert(all.HasProportion && all.BarNote is null && all.HasCost && all.CostState == "estimated", "complete data still claimed something was missing");
        Assert(all.OtherInputText == "90" && all.Input.FullText == "300", "remaining input tooltip used the input total or duplicated caches");
        var one = ProjectOverviewViewModel.FromSessions(a.Name, [a, b], a.AgentId);
        Assert(one.Input.Value == 100 && one.CostLines.Single() == "USD 0.1", "one friend scope retained all-friend amounts");
        Update(a, null);
        var reset = ProjectOverviewViewModel.FromSessions(a.Name, [a, b], a.AgentId);
        Assert(reset.InputTokensText == "--" && reset.TotalTokensText == "--" && reset.CostLines.Single() == "--" && double.IsNaN(reset.InputShare),
            "a cleared/new native generation reused the previous session's totals");
        Assert(!reset.HasProportion && !reset.HasCost && reset.CostState == "unknown" && reset.BarNote!.Contains("不画比例", StringComparison.Ordinal),
            "an unknown session drew a proportion or hid why the bar is empty");
        var zero = ProjectOverviewViewModel.FromSessions("零", [Friend("零", 0, 0, 0, 0, "USD", "0")]);
        Assert(zero.TotalTokensText == "0" && !zero.HasProportion && zero.BarNote == "本次会话还没有用量" && zero.CostLines.Single() == "USD 0",
            "an explicit zero session became unknown or drew a fake full bar");
    }

    private static ReceiverRuntimeContext Context(long? used = 40_000, long? window = 100_000, long? system = 1_000,
        long? tools = 3_000, long? messages = 6_000, ContextBasis basis = ContextBasis.ExactWindow) => new()
    {
        UsedTokens = Counter(used), WindowTokens = new() { Value = window, Quality = window is null ? MetricQuality.Unknown : MetricQuality.Reported },
        Basis = basis, Breakdown = new() { SystemTokens = Counter(system), ToolsTokens = Counter(tools), MessageTokens = Counter(messages) }
    };

    private static void CheckContextData()
    {
        var a = Friend("上下文甲", 100, 20, 60, 10, "USD", "0.1");
        var b = Friend("上下文乙", 100, 20, 60, 10, "USD", "0.1");
        void Set(ReceiverRuntimeContext? context, bool live = true) => Update(a, a.Receiver.Runtime! with { Context = context }, live);
        Set(Context());
        var all = ProjectOverviewViewModel.FromSessions("全部", [a, b, a]);
        Assert(all.ContextSessions.Count == 1 && all.ContextSessions[0].UsedShare == 0.4 && all.ContextSessions[0].SystemShare == 0.1,
            "contexts were summed, duplicated, or the composition used occupied tokens as its denominator");
        Assert(all.ContextSessions[0].ToolsShare == 0.3 && all.ContextSessions[0].MessageShare == 0.6,
            "heuristic parts were forced to match used/window");
        Assert(!all.UnknownHarnesses.Any(item => item.AgentId == b.AgentId) && !all.ContextSessions.Any(item => item.AgentId == b.AgentId), "context-only gaps created a token-missing entry");
        Assert(ProjectOverviewViewModel.FromSessions(a.Name, [b, a], a.AgentId).ContextSessions.Single().Name == a.Name, "context did not follow friend scope");
        Set(Context(basis: ContextBasis.Unknown));
        Assert(double.IsNaN(new SessionContextViewModel(a).UsedShare), "unknown basis drew an occupied ratio");
        Set(Context(window: null));
        Assert(double.IsNaN(new SessionContextViewModel(a).UsedShare), "unknown window drew a ratio");
        Set(Context(used: 120_000));
        var over = new SessionContextViewModel(a);
        Assert(over.UsedShare == 1 && over.PercentText == "120%" && over.WindowNote!.Contains("超过", StringComparison.Ordinal), "overflow lost the true percent or exceeded the track");
        Set(Context(tools: null));
        Assert(double.IsNaN(new SessionContextViewModel(a).SystemShare) && new SessionContextViewModel(a).ToolsText.Contains("未提供", StringComparison.Ordinal), "partial composition became a complete bar");
        Set(Context(used: 0, system: 0, tools: 0, messages: 0));
        Assert(new SessionContextViewModel(a).UsedShare == 0 && double.IsNaN(new SessionContextViewModel(a).SystemShare), "explicit zero became unknown occupancy or a fake full composition");
        Set(Context() with { WindowTokens = new() { Value = 100_000, Quality = MetricQuality.Configured } }, false);
        var stale = new SessionContextViewModel(a);
        Assert(stale.WindowText == "40k / 100k" && stale.IsStale,
            "configured or stale context lost its quality");
        var codex = Context(window: 100_000, basis: ContextBasis.EstimatedWindow) with
        {
            UsedTokens = new() { Value = 34_000, Quality = MetricQuality.Estimated, Source = "codex.thread_token_usage.last_total_tokens" }
        };
        Set(codex);
        var codexContext = new SessionContextViewModel(a);
        Assert(codexContext.UsedShare == 0.25 && codexContext.PercentText == "约 25%"
            && codexContext.WindowText == "约 34k / 100k" && codexContext.UsedDetail.Contains("12k token", StringComparison.Ordinal),
            "Codex context must label the estimate and calculate the ratio after subtracting its baseline");
        Set(codex with { UsedTokens = codex.UsedTokens with { Value = 8_000 } });
        codexContext = new SessionContextViewModel(a);
        Assert(codexContext.UsedShare == 0 && codexContext.RemainingValue == "约 88k",
            "Codex usage below its baseline must report zero share and the effective remaining window");
        Set(Context(system: long.MaxValue, tools: long.MaxValue, messages: long.MaxValue));
        Assert(Math.Abs(new SessionContextViewModel(a).SystemShare - 1d / 3) < 0.000001, "large composition sum overflowed");
        Update(a, null);
        var reset = ProjectOverviewViewModel.FromSessions(a.Name, [a], a.AgentId).ContextSessions.Single();
        Assert(double.IsNaN(reset.UsedShare) && double.IsNaN(reset.SystemShare) && reset.WindowText == "--", "new generation kept previous context");
    }

    private static void CheckPartialAndOverflow()
    {
        var a = Friend("缺输出", 100, null, 30, null, "USD", "0.1");
        var b = Friend("缺输入", null, 100, null, null, null, null);
        var partial = ProjectOverviewViewModel.FromSessions("全部好友", [a, b]);
        Assert(partial.Input.Partial && partial.Output.Partial && partial.InputShare == 0.5 && partial.CacheReadShare == 0.3 && partial.UnknownShare == 0,
            "harnesses with token information created an unknown area");
        Assert(partial.CostStateText == "部分估算" && partial.CostState == "partial" && partial.CacheWriteTokensText == "--",
            "missing money/cache became a full or free estimate");
        Assert(partial.Total.Partial && partial.TotalTokensText == "200",
            "partial input/output became a complete total");
        Assert(partial.OtherInputText == "--" && partial.Total.FullText == "200", "partial readouts leaked qualifiers or guessed the remaining input");
        var huge = Friend("精度甲", 1, 0, 0, 0, "USD", "999999999999999999.999999999999");
        var tiny = Friend("精度乙", 1, 0, 0, 0, "USD", "0.000000000001");
        var exact = ProjectOverviewViewModel.FromSessions("全部好友", [huge, tiny]);
        Assert(exact.CostLines.Single() == "USD 1000000000000000000", "money sum was narrowed or rounded");
        var many = Enumerable.Range(0, 1100).Select(index => Friend("安全整数" + index, 9_007_199_254_740_991L, 0, 0, 0, null, null)).ToArray();
        Assert(ProjectOverviewViewModel.FromSessions("全部好友", many).Input.Value == new BigInteger(9_007_199_254_740_991L) * 1100,
            "display counter sum overflowed Int64");
        var stale = Friend("过期", 10, 1, 0, 0, "USD", "0", live: false);
        var old = ProjectOverviewViewModel.FromSessions(stale.Name, [stale]);
        Assert(old.IsStale && old.DetailText.Contains("过期", StringComparison.Ordinal) && old.CostLines.Single() == "USD 0"
            && old.UpdatedText.StartsWith("上次更新于", StringComparison.Ordinal), "free or stale facts lost meaning");
        var metric = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" };
        var demo = new ProjectOverviewViewModel(new UsageSummaryView
        {
            InputTokens = metric, OutputTokens = metric, TotalTokens = metric, CostByCurrency = [], Scope = UsageScopes.Project
        }, "示例", []);
        Assert(demo.CostStateText.Contains("演示", StringComparison.Ordinal) && demo.DetailText.Contains("演示用量", StringComparison.Ordinal)
            && !demo.DetailText.Contains("本次原生会话累计", StringComparison.Ordinal), "empty demo looked like a real native session");
    }

    /// <summary>Missing-information math (90/10 reservation, input-scoped cache, hidden unknown contexts); the bar that drew it is retired.</summary>
    private static void CheckMissingInformation()
    {
        var a = Friend("资料完整", 100, 20, 60, 10, "USD", "0.1");
        Update(a, a.Receiver.Runtime! with { Context = Context() });
        var b = Friend("等待上报", null, null, null, null, null, null);
        var c = Friend("部分上报", null, 20, 500, 0, "USD", "0.2");
        var all = ProjectOverviewViewModel.FromSessions("全部好友", [a, b, c, c]);
        var zeroMember = Friend("明确零", 0, 0, 0, 0, "USD", "0");
        Update(zeroMember, zeroMember.Receiver.Runtime! with { Context = Context(used: 0, system: 0, tools: 0, messages: 0) });
        var zero = ProjectOverviewViewModel.FromSessions("全部好友", [zeroMember]);
        Assert(zero.UnknownHarnesses.Count == 0 && zero.UnknownShare == 0 && zero.IsZeroUsage && zero.ContextSessions.Single().HasCompositionData,
            "fully reported zero data was mistaken for missing information");
        var tokenOnly = Friend("有Token未配置费用", 30, null, null, null, null, null);
        var tokenOverview = ProjectOverviewViewModel.FromSessions("全部好友", [tokenOnly]);
        Assert(tokenOverview.UnknownHarnesses.Count == 0 && tokenOverview.UnknownShare == 0 && tokenOverview.InputShare == 1
            && tokenOverview.CostDisplayText == "--", "known tokens without fees/cache/context still created an unknown entry");
        var cacheOnly = Friend("仅缓存计数", null, null, 10, null, null, null);
        var cacheOverview = ProjectOverviewViewModel.FromSessions("全部好友", [cacheOnly]);
        Assert(cacheOverview.HasTokenInformation && cacheOverview.UnknownHarnesses.Count == 0 && !cacheOverview.HasProportion,
            "cache-only token information was treated as missing or fabricated a proportion");
        Assert(all.UnknownHarnesses.Count == 1 && all.UnknownHarnesses.Single().AgentId == b.AgentId && all.UnknownShare == 0.1 && all.ContextSessions.Single().AgentId == a.AgentId,
            "missing harnesses were duplicated or unknown contexts stayed in the main list");
        Assert(all.CacheRead.Value == 560 && all.BarCacheReadText == "60" && all.CacheReadShare == 0.6 && all.Total.Value == 140,
            "cache without its own input entered the known input span or totals changed with the visual reservation");
        Update(b, a.Receiver.Runtime! with { CostEstimates = null });
        Update(c, a.Receiver.Runtime!);
        var recovered = ProjectOverviewViewModel.FromSessions("全部好友", [a, b, c]);
        Assert(recovered.UnknownHarnesses.Count == 0 && recovered.UnknownShare == 0 && recovered.ContextSessions.Count == 3,
            "new reports did not remove the missing list and restore known context rows");
        Update(b, null);
        var single = ProjectOverviewViewModel.FromSessions(b.Name, [a, b, c], b.AgentId);
        Assert(single.TotalTokensText == "--" && single.ContextSessions.Count == 1 && double.IsNaN(single.ContextSessions[0].UsedShare),
            "single unknown friend kept a total or an occupied context ratio");
        Console.WriteLine("PASS: 90/10 reservation math, input-scoped cache, missing harness list, hidden unknown contexts and live recovery (view model)");
    }

    private static void CheckPanel(string? screenshots)
    {
        var a = Friend("固定甲", 100, 20, 60, 10, "USD", "0.123456789012");
        var b = Friend("固定乙", 200, 100, 120, null, "CNY", "2.5");
        var group = new GroupViewModel("固定全景群", "", [Colors.CadetBlue, Colors.SteelBlue], [a, b], new Channel()) { ProjectId = Guid.NewGuid() };
        group.ApplyDetails(group.Name, FixedFolder("固定全景仓库"), null, 1);
        // 2026-11-05: no friend scope picker; the group always shows all friends, one friend is in the avatar hover card.
        group.SetOverviewScopes([OverviewScope.WholeGroup]);
        group.OverviewScopeChanged = () => group.Overview = ProjectOverviewViewModel.FromSessions(group.SelectedOverviewScope.Label, group.Members, null);
        group.OverviewScopeChanged();
        var fixture = new ShellFixture(group);
        var (window, backdrop, panel) = Show(fixture, 360, 740, "HarnessHub synthetic session overview");
        try
        {
            Assert(panel.FindName("OverviewScopePicker") is null && !Descendants<ComboBox>(panel).Any(box => box.IsVisible), "the friend scope picker is still shown");
            Assert(Descendants<FrameworkElement>(panel).All(element => element.GetType().Name != "SessionUsageRing"), "the retired ring is still drawn");
            AssertMergedLayout(panel);
            // Docked: no header button at all (the chat header's panel toggle collapses it); the floating dialog keeps 关闭.
            Assert(panel.FindName("CloseButton") is null, "docked panel contains a close button");
            Assert(((TextBox)panel.FindName("FolderNameText")).Text == FixedFolder("固定全景仓库"), "folder card did not show the full group folder path");
            // Member operations now live in the progress popup, outside the overview panel.
            var text = Descendants<TextBlock>(panel).Where(block => block.IsVisible).Select(block => block.Text).ToArray();
            Assert(!text.Any(line => line.Contains("群里的好友", StringComparison.Ordinal) || line.Contains("执行进行中", StringComparison.Ordinal)
                || line.Contains("环里只统计委托", StringComparison.Ordinal)), "retired heading/explanatory content is still visible");
            var dock = MemberProgress(panel);
            Assert(panel.FindName("MemberDock") is null, "the retired member dock returned to the overview");
            var members = (ItemsControl)dock.FindName("OverflowItems");
            Assert(members.Items.Count == 2, "the all-member progress view lost idle group members");
            var memberButton = AvatarButtons(panel).First(button => ReferenceEquals(button.CommandParameter, a));
            Assert(memberButton.IsVisible && memberButton.ToolTip is ToolTip
                && AutomationProperties.GetName(memberButton).Contains(a.Name, StringComparison.Ordinal),
                "progress avatar lost its hover card or accessible summary");
            var avatarFill = (Border)memberButton.Template.FindName("Fill", memberButton);
            Assert(avatarFill.CornerRadius.TopLeft <= 8 && avatarFill.CornerRadius.BottomRight <= 8,
                "member hover highlight is still circular instead of a rounded rectangle");
            ((IInvokeProvider)new ButtonAutomationPeer(memberButton).GetPattern(PatternInterface.Invoke)!).Invoke(); Drain();
            WaitFor(() => fixture.Opened == a);
            Assert(fixture.Opened == a, "existing friend-avatar action no longer opens the member");
            var secondAvatar = AvatarButtons(panel).Single(button => ReferenceEquals(button.CommandParameter, b));
            ((IInvokeProvider)new ButtonAutomationPeer(secondAvatar).GetPattern(PatternInterface.Invoke)!).Invoke(); Drain();
            var doubleClick = HarnessHub.Client.Behaviors.DoubleClick.GetCommand(secondAvatar);
            Assert(doubleClick?.CanExecute(b) == true
                && ReferenceEquals(HarnessHub.Client.Behaviors.DoubleClick.GetParameter(secondAvatar), b),
                "the progress avatar lost its member-scoped pop-out action");
            doubleClick!.Execute(b);
            Pause((int)GetDoubleClickTime() + 100);
            Assert(fixture.Popped == b && fixture.Opened == a,
                "double-click did not pop out the intended member or also ran its pending profile click");
            var invite = Descendants<Button>(dock).First(button => AutomationProperties.GetName(button) == "邀请好友");
            Assert(invite.IsVisible && IsInside(invite, dock, dock), "invite button left the member progress view");
            invite.Command!.Execute(null); Assert(fixture.Invites == 1, "existing invite action was lost");

            // Folder card has change-folder and independent hide actions, no session picker or group-wide restart.
            var card = (Border)panel.FindName("FolderBindingCard");
            Assert(panel.FindName("FolderNameText") is TextBox && panel.FindName("FolderPathText") is TextBlock, "the folder card lost its folder name or the path tooltip");
            Assert(!Descendants<ComboBox>(card).Any() && !Descendants<Expander>(card).Any()
                && !Descendants<Button>(card).Any(button => button.IsVisible && AutomationProperties.GetName(button) == "重开原生会话（仅此好友·当前分支）")
                // 2026-11-08 用户恢复群资源入口，群聊和私聊均显示；实际可用性仍由工作区门禁决定。
                && Descendants<Button>(card).Any(button => button.IsVisible && AutomationProperties.GetName(button) == "更换文件夹…")
                && Descendants<Button>(card).Any(button => button.IsVisible && AutomationProperties.GetName(button) == "隐藏工作区磁贴")
                && Descendants<Button>(card).Count(button => button.IsVisible) == 2,
                "folder card still shows the session picker, explanation, a group-wide restart, or the group folder change");
            Save(backdrop, screenshots, "overview-panel.png");

            // Hover card: one friend's own numbers (what the old picker showed), built when it opens.
            var hoverCard = OverviewPanel.BuildHoverCard(group, a, a.AgentId!.Value);
            Assert(hoverCard.Usage!.Input.FullText.Contains("100", StringComparison.Ordinal) && hoverCard.Usage!.CostLines.Single() == "USD 0.123456789012"
                && hoverCard.Usage!.OutputTokensText.Contains("20", StringComparison.Ordinal) && hoverCard.Member == a && !hoverCard.HasCurrentStep,
                "a's hover card showed another friend's totals or invented a step");
            var bCard = OverviewPanel.BuildHoverCard(group, b, b.AgentId!.Value);
            Assert(bCard.Usage!.Input.FullText.Contains("200", StringComparison.Ordinal) && bCard.Usage!.CostLines.Single() == "CNY 2.5", "b's hover card mixed friends");
            Assert(group.Overview!.Input.FullText.Contains("300", StringComparison.Ordinal), "the panel no longer totals all friends");
            // The app merges the implicit control styles (ToolTip card look) at runtime through AppearanceManager; do the same here.
            var implicitStyles = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Implicit.xaml") };
            Application.Current.Resources.MergedDictionaries.Add(implicitStyles);
            try
            {
                var tip = (ToolTip)memberButton.ToolTip;
                tip.Content = hoverCard;
                tip.ContentTemplate = (DataTemplate)panel.FindResource("MemberRuntimeCardTemplate");
                tip.PlacementTarget = memberButton;
                tip.IsOpen = true; Drain(); Pause(200);
                var tipTexts = Descendants<TextBlock>(tip).Select(block => block.Text).ToArray();
                Assert(tipTexts.Contains(a.Name) && tipTexts.Contains("$0.12"), "hover card did not render the friend's rounded session cost");
                // 2026-11-07 user: the card's right side was cut off — the tooltip's MaxWidth was narrower than card + padding + chrome.
                var hoverBody = Descendants<StackPanel>(tip).First(panelElement => panelElement.Width == 300);
                var cardHost = (FrameworkElement)VisualTreeHelper.GetParent(hoverBody);
                Assert(cardHost.ActualWidth >= hoverBody.ActualWidth - .5 && LayoutInformation.GetLayoutClip(hoverBody) is null,
                    $"hover card is clipped on the right (card {hoverBody.ActualWidth:0.#}, room {cardHost.ActualWidth:0.#}, tip {tip.ActualWidth:0.#})");
                Save(tip, screenshots, "overview-avatar-hover-card.png");
                tip.IsOpen = false; Drain();
            }
            finally { Application.Current.Resources.MergedDictionaries.Remove(implicitStyles); }
            a.UpdateProfile("甲的新名字", a.Role, "developer", "", [], 2);
            Assert(OverviewPanel.BuildHoverCard(group, a, a.AgentId!.Value).Usage!.ScopeText == "甲的新名字", "the hover card kept a renamed friend's old name");

            // Narrow floating dialog: 关闭 appears, nothing overflows.
            panel.IsFloating = true; window.Width = 320; Drain();
            var client = panel.ActualWidth;
            Assert(panel.FindName("CloseButton") is null, "floating panel duplicates the window close button");
            var narrowWork = (FrameworkElement)panel.FindName("WorkView");
            Assert(client <= 320 && Bounds(card, panel).Right <= client && (!narrowWork.IsVisible || Bounds(narrowWork, panel).Right <= client)
                && group.SelectedOverviewScope.IsWholeGroup,
                "narrow floating panel overflowed its view or lost the all-friends scope");
            AssertMergedLayout(panel);
            Save(backdrop, screenshots, "overview-panel-narrow.png");
            panel.IsFloating = false; window.Width = 360; Drain();
            WithPalette("Dark", () => { AssertMergedLayout(panel); Save(backdrop, screenshots, "overview-panel-dark.png"); });
            WithPalette("HighContrast", () => { AssertMergedLayout(panel); Save(backdrop, screenshots, "overview-panel-highcontrast.png"); }, fluent: false);
        }
        finally { window.Close(); }
    }

    /// <summary>A fixed, fully qualified synthetic folder path (never read; only its name is shown).</summary>
    internal static string FixedFolder(string name) => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HarnessHub-synthetic", name);

    /// <summary>The progress popup includes every member, even idle friends without usage reports, in a scrollable list.</summary>
    private static void CheckUnknownAndOverflowDock(string? screenshots)
    {
        var friends = Enumerable.Range(0, 14).Select(index => Friend("合成" + (char)('甲' + index), null, null, null, null, null, null)).ToArray();
        friends[1].Update(Presence.Working, "", []);
        var group = new GroupViewModel("固定多人群", "", [Colors.CadetBlue, Colors.SteelBlue], friends, new Channel())
        {
            ProjectId = Guid.NewGuid(), Overview = ProjectOverviewViewModel.FromSessions("全部好友", friends)
        };
        group.SetOverviewScopes([OverviewScope.WholeGroup]);
        var fixture = new ShellFixture(group);
        var (window, backdrop, panel) = Show(fixture, 360, 700, "HarnessHub synthetic overview overflow");
        try
        {
            Assert(!group.Overview!.HasProportion && group.Overview.TotalTokensText == "--" && group.Overview.CostDisplayText == "--",
                "unknown usage drew a proportion or a fake total / cost");
            AssertMergedLayout(panel);

            var dock = MemberProgress(panel);
            var members = (ItemsControl)dock.FindName("OverflowItems");
            var scroll = (ScrollViewer)dock.FindName("OverflowScroll");
            Assert(members.Items.Count == friends.Length && scroll.ScrollableHeight > 0,
                "a tall friend list must remain reachable through the vertical scroll viewer");
            var avatars = AvatarButtons(panel).ToArray();
            Assert(avatars.Length == friends.Length && avatars.Select(button => ((ActivityRowViewModel)button.DataContext).Member).ToHashSet().SetEquals(friends),
                "the all-member progress list omitted or duplicated group members");
            scroll.ScrollToBottom();
            Drain();
            var last = avatars.Last();
            Assert(last.TranslatePoint(new Point(0, last.ActualHeight), scroll).Y <= scroll.ViewportHeight + 1,
                "scrolling does not reveal the last friend");
            ((IInvokeProvider)new ButtonAutomationPeer(last).GetPattern(PatternInterface.Invoke)!).Invoke(); Drain();
            WaitFor(() => fixture.Opened == ((ActivityRowViewModel)last.DataContext).Member);
            Assert(fixture.Opened == ((ActivityRowViewModel)last.DataContext).Member, "the scrolled friend action targets the wrong member");
            Save(dock, screenshots, "chat-members-progress.png");

        }
        finally { window.Close(); }
    }

    /// <summary>Right-click: 查看详情 and 重开原生会话（仅此好友·当前分支） through the existing workspace-session request.</summary>
    private static void CheckMemberSessionMenu(string? screenshots)
    {
        var ready = Friend("可重开", 10, 5, 0, 0, "USD", "0.01");
        var busy = Friend("在忙", 10, 5, 0, 0, "USD", "0.01");
        var manual = Friend("手动", 10, 5, 0, 0, "USD", "0.01");
        var requests = new List<RequestReceiverSessionCommand>();
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.RequestReceiverSessionAsync)) throw new NotSupportedException(method.Name);
            var command = (RequestReceiverSessionCommand)args![1]!;
            lock (requests) requests.Add(command);
            return Task.FromResult(new CommandResult<ReceiverWorkspaceView>
            {
                RequestId = "synthetic", CommandId = Guid.NewGuid(),
                Data = new ReceiverWorkspaceView { Generation = 3, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 0, State = "pending" }
            });
        });
        var gateway = new ServiceGateway(ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var group = new GroupViewModel("固定会话群", "", [Colors.CadetBlue, Colors.SteelBlue], [ready, busy, manual], new Channel())
        {
            ProjectId = Guid.NewGuid(), Overview = ProjectOverviewViewModel.FromSessions("全部好友", [ready, busy, manual])
        };
        group.SetOverviewScopes([OverviewScope.WholeGroup]);
        var workspace = new ConversationWorkspaceViewModel(gateway, group.ProjectId!.Value);
        group.SetWorkspaceSessions(workspace);
        workspace.ApplyMembers([SessionMember(busy, ReceiverActivities.Responding), SessionMember(ready, ReceiverActivities.Idle)]);
        var fixture = new ShellFixture(group);
        var (window, backdrop, panel) = Show(fixture, 360, 700, "HarnessHub synthetic avatar session menu");
        try
        {
            Assert(workspace.SelectedMember?.MembershipId == busy.MembershipId, "fixture should start on another friend");
            var unavailable = MemberSessionAction.For(group, manual);
            Assert(!unavailable.CanRestart && unavailable.Reason!.Contains("自动参与", StringComparison.Ordinal), "manual friend offered a native-session reset");
            var waiting = OpenMenu(panel, busy);
            var waitingRestart = waiting.Items.OfType<MenuItem>().Single(item => Equals(item.Header, MemberSessionAction.Title));
            Assert(!waitingRestart.IsEnabled && ToolTipService.GetShowOnDisabled(waitingRestart)
                && AutomationProperties.GetHelpText(waitingRestart).Contains("正在处理", StringComparison.Ordinal),
                "busy friend's reset was enabled or lost its reason");
            Assert(waiting.Items.OfType<MenuItem>().Any(item => item.Header is TextBlock { Text: var status } && status.StartsWith("会话状态：", StringComparison.Ordinal)),
                "the honest session status is not reachable from the avatar menu");
            Pause(600);
            if (PresentationSource.FromVisual(waiting)?.RootVisual is FrameworkElement waitingRoot) Save(waitingRoot, screenshots, "overview-avatar-menu-busy.png");
            waiting.IsOpen = false; Drain();

            var menu = OpenMenu(panel, ready);
            Assert(!menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "查看详情")
                    || Equals(item.Header, "模型与思考级别") || Equals(item.Header, "授权浏览站点")),
                "avatar menu retained removed details/model/browser-sites items");
            var restart = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, MemberSessionAction.Title));
            Assert(restart.IsEnabled, "ready friend could not reset its native session from the avatar");
            Pause(600);
            if (PresentationSource.FromVisual(menu)?.RootVisual is FrameworkElement menuRoot) Save(menuRoot, screenshots, "overview-avatar-menu.png");
            restart.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            var readyAvatar = AvatarButtons(panel).First(item => item.DataContext is ActivityRowViewModel r && ReferenceEquals(r.Member, ready));
            ((IInvokeProvider)new ButtonAutomationPeer(readyAvatar).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(MemberProgress(panel).MemberDetailPopup.IsOpen && ReferenceEquals(MemberProgress(panel).MemberDetailPopup.Member, ready),
                "single-clicking the member avatar did not open the ready friend's detail popup");
            MemberProgress(panel).CloseMemberDetailPopup(restoreFocus: false);
            WaitFor(() => !workspace.IsBusy && requests.Count == 1);
            Assert(requests.Count == 1 && requests[0].MembershipId == ready.MembershipId && !requests[0].ChangeWorkspace,
                "reset did not target that friend's native session through the existing request");
            Assert(workspace.SelectedMember?.MembershipId == ready.MembershipId && workspace.Error is null,
                $"reset did not select the friend whose avatar was used (selected={workspace.SelectedMember?.MembershipId}, expected={ready.MembershipId}, error='{workspace.Error}')");
            var feedback = (TextBlock)MemberProgress(panel).FindName("SessionFeedback");
            Assert(feedback.IsVisible && new TextRange(feedback).Contains("等待接入端确认"), "reset gave no honest status feedback");
            Save(MemberProgress(panel), screenshots, "overview-session-feedback.png");
            var again = MemberSessionAction.For(group, ready);
            Assert(!again.CanRestart && !again.Restart() && requests.Count == 1, "a pending reset could be sent twice");

            var readyWorkspace = new ReceiverWorkspaceView
            {
                Generation = 3,
                RequestId = workspace.SelectedMember!.Workspace!.RequestId,
                HistoryAfterEventSeq = 0,
                State = "ready",
                Applied = new ReceiverWorkspaceReport
                {
                    Generation = 3,
                    RequestId = workspace.SelectedMember.Workspace.RequestId,
                    State = "ready"
                }
            };
            workspace.ApplyMembers([SessionMember(busy, ReceiverActivities.Responding), SessionMember(ready, ReceiverActivities.Idle) with { Workspace = readyWorkspace }]);
            Drain();
            Assert(!feedback.IsVisible, "session feedback stayed visible after the restarted session became ready");
            Assert(workspace.StatusText == "会话已就绪" && workspace.FeedbackText == "会话已就绪",
                $"real workspace status changed unexpectedly: status='{workspace.StatusText}', feedback='{workspace.FeedbackText}'");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Item 8 regression: CreateGroup shared/per-friend folder DTO pass-through + post-create workspace status
    /// never confuses "pending/requested" with "switched/ready", surfaces actual-vs-requested mismatches and failures,
    /// and clears only once all members confirm equivalent paths (including Windows &lt;-&gt; WSL /mnt/&lt;drive&gt;).
    /// </summary>
    private static void CheckWorkspaceRequestVsConfirmedStatus()
    {
        const string localFp = "item8-local-device-fp";
        const string targetWin = @"D:\Develop\Item8Target";
        const string targetWsl = "/mnt/d/Develop/Item8Target";
        const string defaultWsl = "/home/fixture/default-workspace";

        // 1. CreateGroupViewModel DTO pass-through for 2 friends (local Windows + WSL POSIX) with non-default shared folder + per-friend override.
        var winFriend = Friend("本地甲", 0, 0, 0, 0, null, null);
        var wslFriend = Friend("WSL乙", 0, 0, 0, 0, null, null);
        var winConnector = new HarnessHub.Contracts.Admin.ConnectorView
        {
            ConnectorId = Guid.NewGuid(), AgentId = winFriend.AgentId!.Value, EntryType = "receiver",
            HarnessName = "Codex", DisplayName = "Windows本机", ReceiverPathKind = "windows",
            ReceiverDefaultWorkspace = @"C:\DefaultWin", ReceiverDeviceFingerprint = localFp,
            IsReceiverOnline = true, CanInvite = true, ProjectAllowlist = [], Capabilities = ["http"], ActiveTokenCount = 1
        };
        var wslConnector = new HarnessHub.Contracts.Admin.ConnectorView
        {
            ConnectorId = Guid.NewGuid(), AgentId = wslFriend.AgentId!.Value, EntryType = "receiver",
            HarnessName = "Antigravity", DisplayName = "WSL工作站", ReceiverPathKind = "posix",
            ReceiverDefaultWorkspace = defaultWsl, ReceiverBrowseRoots = ["/mnt/d/Develop"],
            IsReceiverOnline = true, CanInvite = true, ProjectAllowlist = [], Capabilities = ["http"], ActiveTokenCount = 1
        };
        var form = new CreateGroupViewModel { Name = "目录透传验证群" };
        form.Offer([winFriend, wslFriend], [winConnector, wslConnector], localDeviceFingerprint: localFp);
        form.Folder = targetWin;
        var verified = new Dictionary<(Guid, Guid), string>
        {
            [(wslFriend.AgentId!.Value, wslConnector.ConnectorId)] = targetWsl
        };
        var selections = form.BuildSelections(null, verified);
        Assert(selections.Count == 2
            && selections.Single(s => s.AgentId == winFriend.AgentId).WorkspacePath == targetWin
            && selections.Single(s => s.AgentId == wslFriend.AgentId).WorkspacePath == targetWsl,
            "CreateGroup BuildSelections dropped shared/verified workspace paths for one of the two friends");

        // Per-friend explicit override AND remote-picker selected path must win over shared folder and survive later Folder edits.
        var winChoice = form.Choices.Single(c => c.Friend.AgentId == winFriend.AgentId);
        var wslChoice = form.Choices.Single(c => c.Friend.AgentId == wslFriend.AgentId);
        winChoice.WorkspacePath = @"D:\Develop\OnlyWinCustom";
        wslChoice.ApplyRemotePickedWorkspace(wslConnector.ConnectorId, "/srv/remote-picked-repo");
        form.Folder = @"D:\Develop\AnotherSharedFolder";
        var customSelections = form.BuildSelections(null, null);
        Assert(customSelections.Single(s => s.AgentId == winFriend.AgentId).WorkspacePath == @"D:\Develop\OnlyWinCustom"
            && customSelections.Single(s => s.AgentId == wslFriend.AgentId).WorkspacePath == "/srv/remote-picked-repo"
            && wslChoice.IsPickedFromRemoteDirectoryPicker
            && !wslChoice.RequiresRemoteDirectoryVerification,
            "changing shared folder overwrote an explicit custom or remote-picked member workspace path");

        // 2. Post-create OverviewPanel workspace status: pending != switched; mismatch & failure surfaced; ready clears.
        var gateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var group = new GroupViewModel("目录状态群", "", [Colors.CadetBlue, Colors.SteelBlue], [winFriend, wslFriend], new Channel())
        {
            ProjectId = Guid.NewGuid(),
            Overview = ProjectOverviewViewModel.FromSessions("全部好友", [winFriend, wslFriend])
        };
        group.ApplyDetails(group.Name, targetWin, null, 1);
        group.SetOverviewScopes([OverviewScope.WholeGroup]);
        var workspace = new ConversationWorkspaceViewModel(gateway, group.ProjectId!.Value);
        group.SetWorkspaceSessions(workspace);

        static MemberView MakeMember(MemberViewModel friend, ReceiverWorkspaceView ws) => new()
        {
            AgentId = friend.AgentId!.Value, MembershipId = friend.MembershipId!.Value, ParticipationConnectorId = Guid.NewGuid(),
            Name = friend.Name, Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
            Workspace = ws,
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
                ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }
        };

        var req1 = Guid.NewGuid();
        var req2 = Guid.NewGuid();
        workspace.ApplyMembers([
            MakeMember(winFriend, new ReceiverWorkspaceView { Generation = 1, RequestId = req1, HistoryAfterEventSeq = 0, State = "pending", RequestedPath = targetWin }),
            MakeMember(wslFriend, new ReceiverWorkspaceView { Generation = 1, RequestId = req2, HistoryAfterEventSeq = 0, State = "pending", RequestedPath = targetWsl })
        ]);

        var fixture = new ShellFixture(group);
        var (window, _, panel) = Show(fixture, 360, 700, "Item 8 workspace status");
        try
        {
            var statusBadge = (FrameworkElement)panel.FindName("FolderStatusBadge");
            var loadingIcon = (FrameworkElement)panel.FindName("FolderLoadingIcon");
            var warningIcon = (FrameworkElement)panel.FindName("FolderWarningIcon");
            var statusTipText = (TextBlock)panel.FindName("FolderStatusTipWorkspaceText");
            var folderTipText = (TextBlock)panel.FindName("FolderTipStatusText");
            var folderNameBox = (TextBox)panel.FindName("FolderNameText");
            void OpenTips()
            {
                if (statusBadge.ToolTip is ToolTip sTip) { sTip.PlacementTarget = statusBadge; sTip.IsOpen = true; Drain(); sTip.IsOpen = false; }
                if (folderNameBox.ToolTip is ToolTip fTip) { fTip.PlacementTarget = folderNameBox; fTip.IsOpen = true; Drain(); fTip.IsOpen = false; }
            }
            Assert(panel.FindName("FolderWorkspaceStatusText") is null
                && panel.FindName("FolderReadError") is null
                && folderNameBox.TextWrapping == TextWrapping.Wrap,
                "OverviewPanel retained removed second row or disabled full wrapping on FolderNameText");
            OpenTips();
            Assert(statusBadge.IsVisible && loadingIcon.IsVisible && !warningIcon.IsVisible
                && workspace.FolderWorkspaceStatusTone == "pending"
                && statusTipText.Text.Contains("已请求，等待接入端确认", StringComparison.Ordinal)
                && folderTipText.Text.Contains("已请求，等待接入端确认", StringComparison.Ordinal)
                && workspace.Members[0].StatusText.Contains("已请求工作区", StringComparison.Ordinal),
                $"pending workspace was misrepresented as switched: badgeVisible={statusBadge.IsVisible}, text='{statusTipText.Text}'");

            // Receiver 2 erroneously stayed in default directory instead of targetWsl -> mismatch must surface!
            workspace.ApplyMembers([
                MakeMember(winFriend, new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = req1, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = targetWin,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = req1, State = "ready", ActualPath = targetWin }
                }),
                MakeMember(wslFriend, new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = req2, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = targetWsl,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = req2, State = "ready", ActualPath = defaultWsl }
                })
            ]);
            workspace.SelectedMember = workspace.Members.Single(m => m.MembershipId == wslFriend.MembershipId);
            Drain();
            OpenTips();
            Assert(statusBadge.IsVisible && warningIcon.IsVisible && !loadingIcon.IsVisible
                && workspace.FolderWorkspaceStatusTone == "fail"
                && statusTipText.Text.Contains("实际目录与所选不一致", StringComparison.Ordinal)
                && folderTipText.Text.Contains("实际目录与所选不一致", StringComparison.Ordinal)
                && workspace.SelectedMember!.StatusText.Contains(defaultWsl, StringComparison.Ordinal)
                && group.FolderDisplayPath == defaultWsl,
                $"default-directory fallback was hidden by Repository or marked ready: text='{statusTipText.Text}', path='{group.FolderDisplayPath}'");

            // Explicit failure surfaces cleanly.
            workspace.ApplyMembers([
                MakeMember(winFriend, new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = req1, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = targetWin,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = req1, State = "ready", ActualPath = targetWin }
                }),
                MakeMember(wslFriend, new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = req2, HistoryAfterEventSeq = 0, State = "failed", RequestedPath = targetWsl,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = req2, State = "failed", ErrorCode = "directory_unavailable" }
                })
            ]);
            Drain();
            OpenTips();
            Assert(statusBadge.IsVisible && warningIcon.IsVisible && !loadingIcon.IsVisible
                && workspace.FolderWorkspaceStatusTone == "fail"
                && statusTipText.Text.Contains("工作区切换失败", StringComparison.Ordinal),
                $"failed workspace switch did not surface error: text='{statusTipText.Text}'");

            // Both confirm equivalent paths (Windows D:\Develop\Item8Target + WSL /mnt/d/Develop/Item8Target) -> confirmed & clean!
            workspace.ApplyMembers([
                MakeMember(winFriend, new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = req1, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = targetWin,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = req1, State = "ready", ActualPath = targetWin }
                }),
                MakeMember(wslFriend, new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = req2, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = targetWin,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = req2, State = "ready", ActualPath = targetWsl }
                })
            ]);
            Drain();
            OpenTips();
            Assert(!loadingIcon.IsVisible && !statusTipText.IsVisible && string.IsNullOrEmpty(statusTipText.Text)
                && !folderTipText.IsVisible && string.IsNullOrEmpty(folderTipText.Text)
                && workspace.FolderWorkspaceStatusText is null && workspace.FolderWorkspaceStatusTone == "idle"
                && workspace.Members.All(m => m.StatusText == "会话已就绪"),
                $"confirmed equivalent Windows/WSL workspaces did not clear pending/mismatch state: text='{statusTipText.Text}'");

            // Path comparison edge cases: Windows<->WSL drive equivalence is case-insensitive, while ordinary POSIX paths
            // preserve case sensitivity and literal backslashes (valid POSIX filename characters).
            Assert(ConversationWorkspaceViewModel.WorkspacePathsEquivalent(@"D:\Develop\CodeParty", "/mnt/d/develop/codeparty")
                && ConversationWorkspaceViewModel.WorkspacePathsEquivalent(@"D:\Develop\CodeParty\", "/mnt/d/Develop/CodeParty/")
                && !ConversationWorkspaceViewModel.WorkspacePathsEquivalent("/home/dev/App", "/home/dev/app")
                && !ConversationWorkspaceViewModel.WorkspacePathsEquivalent(@"/home/dev/a\b", "/home/dev/a/b")
                && ConversationWorkspaceViewModel.WorkspacePathsEquivalent(@"/home/dev/a\b", @"/home/dev/a\b/"),
                "workspace path equivalence mishandled POSIX case sensitivity, POSIX backslashes, or Windows<->WSL drive mapping");

            // When the viewed branch specifies a WorkspacePath but ResolveMemberWorkspace is null (unconfirmed member),
            // pending status must stay visible instead of collapsing to idle.
            var branchId = Guid.NewGuid();
            var branchGateway = new ServiceGateway(
                ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
                {
                    nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(new HarnessHub.Contracts.Branches.ConversationBranchesView
                    {
                        ProjectId = group.ProjectId!.Value,
                        ActiveBranchId = branchId,
                        BranchRevision = 1,
                        Branches =
                        [
                            new HarnessHub.Contracts.Branches.ConversationBranchView
                            {
                                BranchId = branchId, ProjectId = group.ProjectId!.Value, Ordinal = 1, Title = "新分支",
                                IsActive = true, MessageCount = 0, Version = 1,
                                WorkspacePath = targetWin, WorkspaceFolderLocked = false,
                                CreatedAt = DateTimeOffset.UtcNow, LastActiveAt = DateTimeOffset.UtcNow
                            }
                        ]
                    }),
                    _ => throw new NotSupportedException(method.Name)
                }),
                ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
                ContextMenuServiceProxy.Make<IAdminService>((method, _) => throw new NotSupportedException(method.Name)),
                ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
            using var branches = new HarnessHub.Client.ViewModels.Branches.ConversationBranchesViewModel(branchGateway, group.ProjectId!.Value, group);
            group.SetBranches(branches);
            branches.RefreshAsync().GetAwaiter().GetResult();
            workspace.ApplyMembers([
                MakeMember(winFriend, new ReceiverWorkspaceView { Generation = 1, RequestId = req1, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = targetWin, BranchId = Guid.NewGuid() }),
                MakeMember(wslFriend, new ReceiverWorkspaceView { Generation = 1, RequestId = req2, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = targetWsl, BranchId = Guid.NewGuid() })
            ]);
            Drain();
            OpenTips();
            Assert(statusBadge.IsVisible && loadingIcon.IsVisible && workspace.FolderWorkspaceStatusTone == "pending"
                && statusTipText.Text.Contains("等待接入端确认", StringComparison.Ordinal),
                $"unconfirmed viewed branch workspace with null ResolveMemberWorkspace hid pending status: text='{statusTipText.Text}', tone='{workspace.FolderWorkspaceStatusTone}'");

            // Narrow panel with a long workspace name keeps complete wrapped text without second status row.
            group.ApplyDetails(group.Name, @"D:\Develop\Extremely\Long\Workspace\ProjectName\SubmoduleDirectory", null, 1);
            window.Width = 230;
            Drain();
            Assert(folderNameBox.Text == @"D:\Develop\Extremely\Long\Workspace\ProjectName\SubmoduleDirectory"
                && folderNameBox.ActualHeight > 22
                && Bounds(folderNameBox, panel).Right <= Bounds((FrameworkElement)panel.FindName("FolderBindingCard"), panel).Right,
                $"narrow tile clipped or truncated wrapped workspace name (text='{folderNameBox.Text}', h={folderNameBox.ActualHeight})");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: create-group folder DTO pass-through and honest post-create workspace status (pending vs mismatch vs failed vs confirmed)");
    }

    /// <summary>A private chat keeps the folder/work panel and one-friend progress view without invite.</summary>
    private static void CheckDirectPanel(string? screenshots)
    {
        var friend = Friend("固定私聊好友", 1200, 200, 900, 80, "USD", "0.012345");
        var group = new GroupViewModel(friend.Name, "私聊", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel())
        {
            ProjectId = Guid.NewGuid(), IsDirect = true, DirectAgentId = friend.AgentId,
            Overview = ProjectOverviewViewModel.FromSessions(friend.Name, [friend], friend.AgentId)
        };
        group.ApplyDetails(group.Name, FixedFolder("固定私聊文件夹"), null, 1);
        var fixture = new ShellFixture(group);
        var (window, backdrop, panel) = Show(fixture, 360, 740, "HarnessHub synthetic private session overview");
        try
        {
            AssertMergedLayout(panel);
            Assert(((TextBox)panel.FindName("FolderNameText")).Text == FixedFolder("固定私聊文件夹") && !Descendants<ComboBox>(panel).Any(box => box.IsVisible),
                "private page lost its folder or exposed an unrelated group-member selector");
            Assert(group.Overview!.Input.FullText.Contains("1.2k", StringComparison.Ordinal) || group.Overview.Input.FullText.Contains("1200", StringComparison.Ordinal),
                "private overview used latest-turn or lifetime amounts instead of its native session");
            Assert(AvatarButtons(panel).Count(button => button.IsVisible) == 1 && !Descendants<Button>(MemberProgress(panel)).Any(button => button.IsVisible
                && AutomationProperties.GetName(button) == "邀请好友"), "private progress view shows other friends or the group invite");
            Save(backdrop, screenshots, "overview-direct.png");
            panel.IsFloating = true; window.Width = 320; Drain();
            AssertMergedLayout(panel);
            Assert(panel.ActualWidth <= 320, "private floating panel was not tested at the narrow overview width");
            Assert(panel.FindName("CloseButton") is null, "private floating panel duplicates the window close button");
            Save(backdrop, screenshots, "overview-direct-narrow.png");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: private chat uses the merged page and one-friend progress view, floating layout");
    }

    /// <summary>Switching conversations swaps the folder card and member list, and hides old session feedback.</summary>
    private static void CheckConversationSwitch()
    {
        var groupFriend = Friend("跨会话好友", 100, 20, 60, 10, "USD", "0.12");
        var other = Friend("群里另一位", 10, 2, 0, 0, "USD", "0.01");
        var directFriend = Friend(groupFriend.Name, 200, 50, 80, 15, "USD", "0.25", agentId: groupFriend.AgentId);
        var group = new GroupViewModel("固定群聊", "", [Colors.CadetBlue, Colors.SteelBlue], [groupFriend, other], new Channel())
        { ProjectId = Guid.NewGuid(), Overview = ProjectOverviewViewModel.FromSessions("全部好友", [groupFriend, other]) };
        group.ApplyDetails(group.Name, FixedFolder("固定群文件夹"), null, 1);
        var direct = new GroupViewModel(directFriend.Name, "私聊", [Colors.CadetBlue, Colors.SteelBlue], [directFriend], new Channel())
        {
            ProjectId = Guid.NewGuid(), IsDirect = true, DirectAgentId = directFriend.AgentId,
            Overview = ProjectOverviewViewModel.FromSessions(directFriend.Name, [directFriend], directFriend.AgentId)
        };
        direct.ApplyDetails(direct.Name, FixedFolder("固定私聊目录"), null, 1);
        var fixture = new ShellFixture(group);
        var (window, _, panel) = Show(fixture, 360, 740, "HarnessHub synthetic conversation switch");
        try
        {
            void CheckShown(string folder, int avatars, bool invite)
            {
                Assert(((TextBox)panel.FindName("FolderNameText")).Text == FixedFolder(folder) && AvatarButtons(panel).Count(button => button.IsVisible) == avatars
                    && Descendants<Button>(MemberProgress(panel)).Any(button => button.IsVisible && AutomationProperties.GetName(button) == "邀请好友") == invite,
                    "switching conversations kept the other conversation's folder or friends");
                AssertMergedLayout(panel);
            }

            CheckShown("固定群文件夹", 2, true);
            ((TextBlock)MemberProgress(panel).FindName("SessionFeedback")).Visibility = Visibility.Visible;
            fixture.SelectedGroup = direct; Drain();
            CheckShown("固定私聊目录", 1, false);
            Assert(!((TextBlock)MemberProgress(panel).FindName("SessionFeedback")).IsVisible, "session feedback followed into another conversation");
            fixture.SelectedGroup = group; Drain();
            CheckShown("固定群文件夹", 2, true);
        }
        finally { window.Close(); }
    }

    private static (Window Window, Border Backdrop, OverviewPanel Panel) Show(ShellFixture fixture, double width, double height, string title)
    {
        var panel = new OverviewPanel { DataContext = fixture };
        var backdrop = new Border { Child = panel };
        backdrop.SetResourceReference(Border.BackgroundProperty, "Brush.BackdropSolid");
        var window = new Window { Content = backdrop, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false, Title = title };
        void BindGroup() => fixture.SelectedGroup.OpenMember = member => fixture.OpenMemberCommand.Execute(member);
        System.ComponentModel.PropertyChangedEventHandler changed = (_, args) =>
        {
            if (args.PropertyName == nameof(ShellFixture.SelectedGroup)) BindGroup();
        };
        fixture.PropertyChanged += changed;
        BindGroup();
        window.Closed += (_, _) => fixture.PropertyChanged -= changed;
        window.Show();
        Drain();
        return (window, backdrop, panel);
    }

    private static ContextMenu OpenMenu(OverviewPanel panel, MemberViewModel member)
    {
        var button = AvatarButtons(panel).First(item => ReferenceEquals(item.CommandParameter, member));
        Assert(button.ContextMenu is not null, "avatar has no context menu (right-click / Shift+F10)");
        button.ContextMenu!.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
        Drain();
        return button.ContextMenu;
    }

    /// <summary>The right panel's docked friend list (2026-11-24; the all-member card without its close button).</summary>
    private static ActivityOverflowView MemberProgress(OverviewPanel panel) => (ActivityOverflowView)panel.FindName("FriendsList");

    private static IEnumerable<Button> AvatarButtons(OverviewPanel panel) =>
        Descendants<Button>((DependencyObject)MemberProgress(panel).FindName("OverflowItems"))
            .Where(button => button.Name == "OverflowWho" && button.CommandParameter is MemberViewModel);

    private static MemberView SessionMember(MemberViewModel member, string activity) => new()
    {
        AgentId = member.AgentId!.Value, MembershipId = member.MembershipId!.Value, ParticipationConnectorId = Guid.NewGuid(), Name = member.Name,
        Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
        Workspace = new ReceiverWorkspaceView { Generation = 2, HistoryAfterEventSeq = 0, State = "ready" },
        Receiver = new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = activity, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            ReportedAt = DateTimeOffset.UtcNow,
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported } },
            Queue = new ReceiverQueueCounts { InFlight = activity == ReceiverActivities.Idle ? 0 : 1, Queued = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
        }
    };

    private static MemberViewModel Friend(string name, long? input, long? output, long? read, long? write, string? currency, string? amount, bool live = true,
        Guid? agentId = null)
    {
        var member = new MemberViewModel(name, "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = agentId ?? Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        var usage = new ReceiverRuntimeUsage { Coverage = "self", InputTokens = Counter(input), OutputTokens = Counter(output), CachedInputTokens = Counter(read),
            CacheWriteInputTokens = Counter(write), ReasoningOutputTokens = Counter(null) };
        Update(member, new ReceiverRuntime { ObservedAt = DateTimeOffset.UtcNow.AddSeconds(-5), SessionUsage = usage,
            Usage = usage with { InputTokens = Counter(999), OutputTokens = Counter(999) },
            CostEstimates = currency is not null && amount is not null ? new() { Session = new() { Amounts = [new() { Currency = currency, Amount = amount }],
                Quality = "estimated", Completeness = "complete", Source = "receiver.configured_prices" } } : null }, live);
        member.UpdateLifetimeCost(new AgentLifetimeCostView { Estimate = new() { Amounts = [new() { Currency = "USD", Amount = "999" }], Quality = "estimated", Completeness = "partial", Source = "receiver.configured_prices" } });
        return member;
    }
    private static CounterValue Counter(long? value) => new() { Value = value, Quality = value is null ? MetricQuality.Unknown : MetricQuality.Reported, Source = value is null ? null : "fixed.test" };
    private static void Update(MemberViewModel member, ReceiverRuntime? runtime, bool live = true) => member.UpdateReceiver(runtime is null ? ReceiverStatusViewModel.NotEnabled : ReceiverStatusViewModel.From(new ReceiverStatusView
    { Status = live ? ReceiverStatuses.Live : ReceiverStatuses.Expired, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, Runtime = runtime,
      ReportedAt = runtime.ObservedAt, ExpiresAt = live ? DateTimeOffset.UtcNow.AddMinutes(1) : DateTimeOffset.UtcNow.AddMinutes(-1) }, true, DateTimeOffset.UtcNow));

    private static void WithPalette(string name, Action action, bool fluent = true)
    {
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml") };
        var theme = fluent ? new ResourceDictionary { Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml") } : null;
        if (theme is not null) Application.Current.Resources.MergedDictionaries.Add(theme);
        Application.Current.Resources.MergedDictionaries.Add(palette);
        try { Drain(); action(); }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(palette);
            if (theme is not null) Application.Current.Resources.MergedDictionaries.Remove(theme);
            Drain();
        }
    }

    private static string Text(FrameworkElement root, string name) => ((TextBlock)root.FindName(name)).Text;
    private static Rect Bounds(FrameworkElement element, Visual root) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
    private static bool IsInside(FrameworkElement element, FrameworkElement container, Visual root)
    {
        var outer = Bounds(container, root); outer.Inflate(0.5, 0.5);
        return outer.Contains(Bounds(element, root));
    }
    private static bool Overlaps(FrameworkElement first, FrameworkElement second, Visual root)
    {
        var a = Bounds(first, root); var b = Bounds(second, root);
        return a.IntersectsWith(b) && Rect.Intersect(a, b) is { Width: > 0.5, Height: > 0.5 };
    }
    /// <summary>Lets the menu's opening transition finish before a screenshot.</summary>
    private static void Pause(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until) { Drain(); Thread.Sleep(15); }
    }
    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
        Drain();
    }
    private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame); }
    private static void Save(FrameworkElement view, string? directory, string name)
    {
        if (directory is null) return;
        view.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(Path.Combine(directory, name)); encoder.Save(stream);
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    { for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) { var child = VisualTreeHelper.GetChild(parent, index); if (child is T value) yield return value; foreach (var nested in Descendants<T>(child)) yield return nested; } }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class TextRange(TextBlock block)
    {
        public bool Contains(string value) => string.Concat(block.Inlines.OfType<System.Windows.Documents.Run>().Select(run => run.Text)).Contains(value, StringComparison.Ordinal);
    }
    private sealed class Channel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
    public sealed class ShellFixture(GroupViewModel group) : ObservableObject, IChatHost
    {
        private GroupViewModel selectedGroup = group;
        public GroupViewModel SelectedGroup
        {
            get => selectedGroup;
            set { if (SetProperty(ref selectedGroup, value)) OnPropertyChanged(nameof(ShowsGroupTools)); }
        }
        public bool IsDemo => false;
        public bool ShowsGroupTools => !SelectedGroup.IsDirect;
        public MemberViewModel? Opened { get; private set; }
        public MemberViewModel? Popped { get; private set; }
        public int Invites { get; private set; }
        public ICommand OpenMemberCommand => openMember ??= new RelayCommand(value => Opened = value as MemberViewModel);
        public ICommand OpenInviteCommand => openInvite ??= new RelayCommand(() => Invites++);
        public ICommand PopOutCommand => popOut ??= new RelayCommand(value => Popped = value as MemberViewModel);
        public ICommand CloseOverviewCommand { get; } = new RelayCommand(() => { });
        private ICommand? openMember;
        private ICommand? openInvite;
        private ICommand? popOut;

    }
}
