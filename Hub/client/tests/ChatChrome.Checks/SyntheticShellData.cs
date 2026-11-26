using System.Windows.Media;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// Test-only synthetic shell fixture. Names, models, tokens and costs are invented.
/// It is supplied through the normal conversation collection, never a product demo switch.
/// Covers the data-quality cases of docs/前端开发文档.md §8 and §13 scenarios 4–7.
/// </summary>
internal static class SyntheticShellData
{
    private const string DemoSource = "演示数据";

    public static void AttachTo(MainWindowViewModel shell)
    {
        var groups = CreateGroups();
        foreach (var group in groups)
        {
            group.OpenMember = member => shell.DetailMember = member;
            shell.Groups.Add(group);
        }
        typeof(MainWindowViewModel).GetField("teamFriends", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(shell, groups.SelectMany(group => group.Members).DistinctBy(member => member.AgentId).ToArray());
        shell.SelectedGroup = groups[0];
    }

    private sealed class SyntheticChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }

    public static IReadOnlyList<GroupViewModel> CreateGroups()
    {
        return [CreateStudioGroup(), CreateBookClubGroup()];
    }

    private static GroupViewModel CreateStudioGroup()
    {
        var now = DateTimeOffset.Now;

        var lan = new MemberViewModel("小岚", "实现", Hex("#5ED6C0"), Hex("#6FA8F5"), Presence.Working, "正在实现 PhaseTransition",
            [
                new RunViewModel("实现 PhaseTransition 过渡动画",
                    Snapshot(now.AddSeconds(-20),
                        model: Model("Model-A", ModelBasis.Effective),
                        reasoning: Reasoning("high", ReasoningBasis.Effective),
                        activity: new RuntimeActivity { State = ActivityState.Working, Summary = "调整过渡曲线与状态机" },
                        context: Context(24_310, 128_000, ContextBasis.ExactWindow, compactions: 1,
                            summary: "在改 PhaseTransition 的状态机和缓动曲线；已读过小林对 v1 的两条意见。"),
                        usage: Usage(48_213, 3_420, 31_000, 1_200, UsageCoverage.Subtree),
                        cost: Cost("0.14", "USD", MetricQuality.Estimated, UsageCoverage.Subtree, "按接入方提供的单价估算"),
                        children: ChildrenVisibility.Partial,
                        completeness: CostCompleteness.Partial),
                    [
                        new SubAgentViewModel("检索帮手",
                            Snapshot(now.AddSeconds(-35),
                                model: Model("Model-B", ModelBasis.Effective),
                                reasoning: Reasoning("low", ReasoningBasis.Effective),
                                activity: new RuntimeActivity { State = ActivityState.Working, Summary = "查找现有动画工具类" },
                                context: Context(8_900, 64_000, ContextBasis.ExactWindow),
                                usage: Usage(12_400, 860, null, null, UsageCoverage.Self),
                                cost: Cost("0.02", "USD", MetricQuality.Reported, UsageCoverage.Self, null),
                                children: ChildrenVisibility.Complete)),
                        new SubAgentViewModel("测试帮手",
                            Snapshot(now.AddMinutes(-3),
                                model: Model("Model-C", ModelBasis.Effective),
                                reasoning: Reasoning("medium", ReasoningBasis.Effective),
                                activity: new RuntimeActivity { State = ActivityState.Completed, Summary = "补了 3 个过渡用例" },
                                context: Context(15_200, null, ContextBasis.Unknown),
                                usage: Usage(20_100, 2_050, null, null, UsageCoverage.Self),
                                cost: Cost(null, null, MetricQuality.Unknown, UsageCoverage.Self, null),
                                children: ChildrenVisibility.Complete))
                    ]),
                new RunViewModel("整理过渡参数表",
                    Snapshot(now.AddMinutes(-1),
                        model: Model("Model-B", ModelBasis.Configured),
                        reasoning: Reasoning("medium", ReasoningBasis.Configured),
                        activity: new RuntimeActivity { State = ActivityState.Planning, Summary = "列出各阶段时长" },
                        context: Context(6_100, null, ContextBasis.Unknown),
                        usage: new RuntimeUsage
                        {
                            Coverage = UsageCoverage.Self,
                            InputTokens = Counter(9_800, MetricQuality.Reported),
                            OutputTokens = Counter(null, MetricQuality.Unknown),
                            CachedInputTokens = Counter(null, MetricQuality.Unsupported),
                            ReasoningOutputTokens = Counter(null, MetricQuality.Unsupported)
                        },
                        cost: Cost(null, null, MetricQuality.Unknown, UsageCoverage.Self, null),
                        children: ChildrenVisibility.Complete),
                    [])
            ])
        {
            AgentId = Guid.NewGuid(),
            HarnessName = "Harness-A",
            HarnessVersion = "1.4",
            Responsibilities = "前端动效与交互实现"
        };

        var lin = new MemberViewModel("小林", "检查", Hex("#FFB38A"), Hex("#F58FB0"), Presence.Waiting, "等小岚发 v2 再看",
            [
                new RunViewModel("检查 PhaseTransition",
                    Snapshot(now.AddMinutes(-2),
                        model: Model("Model-C", ModelBasis.Effective),
                        reasoning: Reasoning("xhigh", ReasoningBasis.Effective),
                        activity: new RuntimeActivity { State = ActivityState.Waiting, Summary = "等待 v2 成果" },
                        context: Context(61_000, 200_000, ContextBasis.EstimatedWindow),
                        usage: Usage(88_400, 5_100, 52_000, 3_900, UsageCoverage.Subtree),
                        cost: Cost("0", "CNY", MetricQuality.Reported, UsageCoverage.Subtree, "本地模型，接入方上报为零"),
                        children: ChildrenVisibility.Unknown),
                    [])
            ])
        {
            AgentId = Guid.NewGuid(),
            HarnessName = "Harness-B",
            Responsibilities = "代码检查"
        };

        var qing = new MemberViewModel("阿青", "文档", Hex("#B9A5F5"), Hex("#7FC4F7"), Presence.Idle, "空闲 · 10 分钟前还在聊天", [])
        {
            AgentId = Guid.NewGuid(),
            HarnessName = "Harness-A",
            HarnessVersion = "1.3",
            Responsibilities = "文档与说明"
        };

        var tuan = new MemberViewModel("团团", "测试", Hex("#F7D774"), Hex("#8BDDB4"), Presence.Unavailable,
            $"暂时联系不上 · 最后记录 {now.AddMinutes(-40):HH:mm}",
            [
                new RunViewModel("跑 UI 冒烟",
                    Snapshot(now.AddMinutes(-40),
                        model: Model("Model-D", ModelBasis.Effective),
                        reasoning: Reasoning(null, ReasoningBasis.Unsupported),
                        activity: new RuntimeActivity { State = ActivityState.Unknown, Summary = "冒烟进行到一半时断开" },
                        context: new RuntimeContext
                        {
                            UsedTokens = Counter(null, MetricQuality.Unknown),
                            WindowTokens = new WindowValue { Quality = MetricQuality.Unknown },
                            Basis = ContextBasis.Unknown
                        },
                        usage: Usage(120_000, 8_000, null, null, UsageCoverage.Self),
                        cost: Cost("0.0004", "USD", MetricQuality.Reported, UsageCoverage.Self, null),
                        children: ChildrenVisibility.Complete,
                        stale: true),
                    [])
            ])
        {
            AgentId = Guid.NewGuid(),
            HarnessName = "Harness-C",
            HarnessVersion = "0.9",
            Responsibilities = "测试与冒烟"
        };

        var group = new GroupViewModel(
            "小岚和朋友们",
            "PhaseTransition 动画",
            [Hex("#7BE0CF"), Hex("#8DB8F7"), Hex("#FFC4A3")],
            [lan, lin, qing, tuan],
            new SyntheticChannel())
        {
            // Project-scope aggregate as the service would return it; one output is unknown,
            // so totals are a known subtotal and stay marked partial.
            Overview = new ProjectOverviewViewModel(
                new UsageSummaryView
                {
                    Scope = UsageScopes.Project,
                    InputTokens = Metric(266_413, "reported", "complete"),
                    OutputTokens = Metric(16_520, "reported", "partial"),
                    TotalTokens = Metric(282_933, "reported", "partial"),
                    CostByCurrency =
                    [
                        new UsageCostSummary { Currency = "USD", Amount = "0.1404", Quality = "estimated", Completeness = "partial" },
                        new UsageCostSummary { Currency = "CNY", Amount = "0", Quality = "reported", Completeness = "complete" }
                    ],
                    AsOf = now.AddSeconds(-20)
                },
                "整个群",
                [lan, lin, qing, tuan])
        };

        group.Append(new DayDividerViewModel(DateTime.Today));
        group.Append(new MessageItemViewModel(qing, "早～今天谁来认领 PhaseTransition 的动画？", now.AddMinutes(-52)));
        group.Append(new MessageItemViewModel(lan, "我来！先把状态机理顺，再调曲线。", now.AddMinutes(-51)));
        group.Append(new MessageItemViewModel(lan, "顺便问下 @小林 晚点能帮我看一眼吗？", now.AddMinutes(-51)));
        group.Append(new MessageItemViewModel(lin, "可以，提交了叫我。", now.AddMinutes(-50)));
        group.Append(new MessageItemViewModel(tuan, "我这边冒烟跑到一半，网络有点不稳…", now.AddMinutes(-41)));
        group.Append(new SystemEventViewModel("\uE7BA", "团团 暂时联系不上，好友卡显示的是最后一次记录", now.AddMinutes(-40)));
        group.Append(new SystemEventViewModel("\uE716", "小岚 找来了 2 个帮手（内部执行，不是群里的好友）", now.AddMinutes(-30)));
        group.Append(new MessageItemViewModel(lan, "曲线先这样，大家看看手感：", now.AddMinutes(-22))
        {
            CodeLanguage = "C#",
            CodeBlock = """
                var transition = new PhaseTransition
                {
                    Duration = TimeSpan.FromMilliseconds(220),
                    Easing = new CubicEase { EasingMode = EasingMode.EaseOut },
                    Offset = new Vector(0, 10),
                };

                transition.SkipWhen(() => Motion.IsReduced);
                transition.KeepInputResponsive();
                await transition.PlayAsync(fromPhase, toPhase);
                """
        });
        group.Append(new MessageItemViewModel(null, "辛苦啦，曲线再柔一点会更好～", now.AddMinutes(-20)));
        group.Append(new MessageItemViewModel(lin, "@小岚 v1 的 `EaseOut` 有点硬，我在话题里留了两条意见。", now.AddMinutes(-12)));
        group.Append(new MessageItemViewModel(qing, "我先去补文档，有事 @ 我。", now.AddMinutes(-10)));
        return group;
    }

    private static GroupViewModel CreateBookClubGroup()
    {
        var now = DateTimeOffset.Now;
        var qing = new MemberViewModel("阿青", "书友", Hex("#B9A5F5"), Hex("#7FC4F7"), Presence.Idle, "在读《看不见的城市》", [])
        {
            AgentId = Guid.NewGuid(),
            HarnessName = "Harness-A",
            HarnessVersion = "1.3"
        };
        var mili = new MemberViewModel("米粒", "书友", Hex("#FF9E8A"), Hex("#FFC56E"), Presence.Idle, "空闲", [])
        {
            AgentId = Guid.NewGuid(),
            HarnessName = "Harness-D"
        };

        var group = new GroupViewModel(
            "周末读书会",
            "随便聊聊",
            [Hex("#C3B1F7"), Hex("#FFB7A6"), Hex("#9EDFF2")],
            [qing, mili],
            new SyntheticChannel())
        {
            Overview = new ProjectOverviewViewModel(
                new UsageSummaryView
                {
                    Scope = UsageScopes.Project,
                    InputTokens = Metric(0, "reported", "complete"),
                    OutputTokens = Metric(0, "reported", "complete"),
                    TotalTokens = Metric(0, "reported", "complete"),
                    CostByCurrency = [],
                    AsOf = now.AddMinutes(-5)
                },
                "整个群",
                [qing, mili])
        };
        group.UnreadCount = 2;

        group.Append(new DayDividerViewModel(DateTime.Today.AddDays(-1)));
        group.Append(new MessageItemViewModel(qing, "这周读到第五章了，城市一个比一个奇怪。", now.AddDays(-1).AddMinutes(-30)));
        group.Append(new MessageItemViewModel(mili, "哈哈我卡在“轻盈的城市”那几篇，太好看了舍不得往下读。", now.AddDays(-1).AddMinutes(-28)));
        group.Append(new DayDividerViewModel(DateTime.Today));
        group.Append(new MessageItemViewModel(qing, "周末有人一起线上读吗？", now.AddMinutes(-90)));
        group.Append(new MessageItemViewModel(mili, "我可以！晚上八点？", now.AddMinutes(-88)));
        return group;
    }

    private static RuntimeSnapshot Snapshot(
        DateTimeOffset observedAt,
        RuntimeModel model,
        RuntimeReasoning reasoning,
        RuntimeActivity activity,
        RuntimeContext context,
        RuntimeUsage usage,
        RuntimeCost cost,
        ChildrenVisibility children,
        CostCompleteness completeness = CostCompleteness.NotStated,
        bool stale = false)
    {
        return new RuntimeSnapshot
        {
            Model = model,
            ConfiguredModelName = model.Basis == ModelBasis.Configured ? model.DisplayName : null,
            Reasoning = reasoning,
            Activity = activity,
            Context = context,
            Usage = usage,
            Cost = cost,
            CostCompleteness = completeness,
            ChildrenVisibility = children,
            ObservedAt = observedAt,
            IsStale = stale,
            Source = DemoSource
        };
    }

    private static RuntimeModel Model(string name, ModelBasis basis) =>
        new() { Id = name.ToLowerInvariant(), DisplayName = name, Basis = basis, Source = DemoSource };

    private static RuntimeReasoning Reasoning(string? effort, ReasoningBasis basis) =>
        new() { EffortRaw = effort, Basis = basis, Source = DemoSource };

    private static RuntimeContext Context(long used, long? window, ContextBasis basis, long? compactions = null, string? summary = null) =>
        new()
        {
            UsedTokens = Counter(used, MetricQuality.Reported),
            WindowTokens = new WindowValue
            {
                Value = window,
                Quality = window is null ? MetricQuality.Unknown
                    : basis == ContextBasis.EstimatedWindow ? MetricQuality.Estimated : MetricQuality.Reported
            },
            Basis = basis,
            CompactionCount = compactions,
            PublicSummary = summary
        };

    private static RuntimeUsage Usage(long input, long output, long? cached, long? reasoning, UsageCoverage coverage) =>
        new()
        {
            Coverage = coverage,
            InputTokens = Counter(input, MetricQuality.Reported),
            OutputTokens = Counter(output, MetricQuality.Reported),
            CachedInputTokens = cached is null ? Counter(null, MetricQuality.Unsupported) : Counter(cached, MetricQuality.Reported),
            ReasoningOutputTokens = reasoning is null ? Counter(null, MetricQuality.Unsupported) : Counter(reasoning, MetricQuality.Reported)
        };

    private static RuntimeCost Cost(string? amount, string? currency, MetricQuality quality, UsageCoverage coverage, string? basis) =>
        new() { Amount = amount, Currency = currency, Quality = quality, Coverage = coverage, Basis = basis, Source = DemoSource };

    private static UsageMetricSummary Metric(long? value, string quality, string completeness) =>
        new() { Value = value, Quality = quality, Completeness = completeness };

    private static CounterValue Counter(long? value, MetricQuality quality) =>
        new() { Value = value, Quality = quality, Source = DemoSource };

    private static Color Hex(string value) => (Color)ColorConverter.ConvertFromString(value);
}
