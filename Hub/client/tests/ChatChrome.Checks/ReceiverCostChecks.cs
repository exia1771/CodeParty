using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class ReceiverCostChecks
{
    public static void Run(string? screenshots)
    {
        CheckQualityAndPrecision();
        CheckCacheScopes();
        CheckDetailAndTooltip(screenshots);
        CheckDetailCardTurnHistoryAndAttribution(screenshots);
        CheckChatAvatarTipAndCacheBar(screenshots);
        Console.WriteLine("PASS: receiver cost scopes, unknown/free/partial values, currency precision, avatar card turn history/attribution and redesigned hover card bindings");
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
            Content = detail, Width = 432, Height = 640, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic receiver cost check"
        };
        window.Show();
        try
        {
            Drain();
            // 2026-12-22 Item 4: click-avatar card separates from hover card (no standalone ChatCostValue / CacheHitBar cards).
            Assert(detail.FindName("ChatCostValue") is null && detail.FindName("CacheHitBar") is null,
                "MemberDetailView should no longer duplicate hover-card standalone cost/cache cards");
            Assert(member.ChatRuntime?.SessionCacheWriteInputText == "7" && member.ChatRuntime.ChatCacheWriteInputText == "2",
                "cache writes lost their turn/session scope");

            var sessionTokens = (TextBlock)detail.FindName("MemberSessionTokensValue");
            var turnCount = (TextBlock)detail.FindName("MemberTurnCountValue");
            Assert(sessionTokens.IsVisible && sessionTokens.Text == "120"
                && turnCount.IsVisible && turnCount.Text == "1",
                $"detail summary strip expected session tokens '120' and 1 turn, got '{sessionTokens.Text}' / '{turnCount.Text}'");
            var turnTexts = Descendants<TextBlock>((DependencyObject)detail.FindName("MemberTurnsList"))
                .Where(b => b.IsVisible).Select(b => b.Text).ToArray();
            Assert(turnTexts.Contains("$0.012345") && turnTexts.Contains("*"),
                "fallback turn row did not render exact partial USD cost: " + string.Join(" | ", turnTexts));

            // Click the completed turn row to expand inline detail without inner scrollbar.
            var turnButton = Descendants<Button>((DependencyObject)detail.FindName("MemberTurnsList"))
                .Single(b => b.Name == "CompletedTurnButton" && b.IsVisible);
            ((IInvokeProvider)new ButtonAutomationPeer(turnButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            var expandedTexts = Descendants<TextBlock>((DependencyObject)detail.FindName("MemberTurnsList"))
                .Where(b => b.IsVisible).Select(b => b.Text).ToArray();
            Assert(expandedTexts.Any(t => t.Contains("3", StringComparison.Ordinal)) && expandedTexts.Contains("20") && expandedTexts.Contains("4"),
                "expanding completed turn did not reveal input/cached/output details: " + string.Join(" | ", expandedTexts));
            Save(detail, screenshots, "receiver-cost-estimates.png");

            // Missing session usage must hide the session token cell cleanly instead of showing 0 / 未提供.
            Update(member, source with { SessionUsage = null }, live: true);
            Drain();
            Assert(!sessionTokens.IsVisible, "detail summary strip did not hide missing session tokens");

            // Replace the complete receiver picture: a new snapshot with complete $0 clears partial marker and unknown session cost.
            Update(member, source with { CostEstimates = new ReceiverCostEstimates { LatestTurn = Estimate("complete", ("USD", "0")) } }, live: true);
            Drain();
            var updatedTurnTexts = Descendants<TextBlock>((DependencyObject)detail.FindName("MemberTurnsList"))
                .Where(b => b.IsVisible).Select(b => b.Text).ToArray();
            Assert(updatedTurnTexts.Contains("$0") && !updatedTurnTexts.Contains("*"),
                "receiver refresh retained a stale amount or stale partial marker: " + string.Join(" | ", updatedTurnTexts));

            var chat = new ChatView { DataContext = new ChatFixture(new GroupViewModel("固定群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel())) };
            var tip = (ToolTip)chat.Resources["RuntimeTip"];
            tip.DataContext = new MessageItemViewModel(member, "固定测试消息", DateTimeOffset.UtcNow);
            tip.PlacementTarget = detail;
            tip.IsOpen = true;
            try
            {
                Drain();
                var text = Descendants<TextBlock>(tip).Where(b => b.IsVisible).Select(block => block.Text).ToArray();
                Assert(!text.Contains("0（未知）") && !text.Contains("会话费用"),
                    "hover card showed missing session cost instead of hiding it: " + string.Join(" | ", text));
                Assert(text.Contains("会话 Token") && text.Contains("120"),
                    "hover card omitted compact session token tile: " + string.Join(" | ", text));
            }
            finally { tip.IsOpen = false; }
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 2026-12-22 Item 4: click-avatar card reads confirmed completed turns from IFriendTurnAnchorResolver.GetSnapshots,
    /// pins an active turn at top, attributes tools/subagents only for 1-to-1 single-turn actions (never guessing for
    /// multi-turn actions), preserves expanded state across live refreshes, and hides missing sections cleanly.
    /// </summary>
    private static void CheckDetailCardTurnHistoryAndAttribution(string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.Empty;
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var member = new MemberViewModel("Opus", "developer", Color.FromRgb(0xB0, 0x7A, 0x3B), Color.FromRgb(0x8C, 0x5C, 0x24), Presence.Working, "工作中", [])
        {
            AgentId = agentId,
            MembershipId = membershipId
        };
        member.UpdateConnection(1, now, false);
        member.UpdateLifetimeCost(new AgentLifetimeCostView
        {
            UpdatedAt = now,
            Estimate = Estimate("partial", ("USD", "4.82"))
        });
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddSeconds(-42),
            ActiveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "act-running",
                StartedAt = now.AddSeconds(-42)
            },
            Runtime = Runtime(new ReceiverCostEstimates { Session = Estimate("complete", ("USD", "1.67")) }),
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));
        member.UpdateQuota(new AgentQuotaView
        {
            Sources =
            [
                new ReceiverQuotaSourceView
                {
                    ConnectorId = Guid.NewGuid(),
                    HarnessName = "Claude Code",
                    Live = true,
                    ReceivedAt = now,
                    Snapshot = new ReceiverQuotaSnapshot
                    {
                        ObservedAt = now.AddMinutes(-1),
                        Meters =
                        [
                            new ReceiverQuotaMeter { Id = "five_hour", Label = "5 小时", Kind = "window", Unit = "percent", Remaining = "72", ResetsAt = now.AddHours(3), WindowSeconds = 18000, Quality = "reported" },
                            new ReceiverQuotaMeter { Id = "weekly", Label = "本周", Kind = "period", Unit = "percent", Remaining = "93", ResetsAt = now.AddDays(4), Quality = "reported" }
                        ]
                    }
                }
            ]
        }, now);

        var group = new GroupViewModel("头像卡测试群", "测试群", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel())
        {
            ProjectId = projectId
        };

        var attrSingle = new ActivityTurnAttribution(membershipId, agentId, "act-single", Guid.NewGuid(), null, null);
        var attrMulti = new ActivityTurnAttribution(membershipId, agentId, "act-multi", Guid.NewGuid(), null, null);
        var throughput = new ReceiverOutputThroughput
        {
            SampleId = "t1",
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.MainLoopOutput,
            OutputTokens = Counter(1200),
            ElapsedMs = Counter(4000)
        };

        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(
            ProjectId: projectId,
            BranchId: branchId,
            Items:
            [
                new ChatActivitySnapshotView
                {
                    Attribution = attrSingle,
                    Usage =
                    [
                        new ChatActivityUsageView(
                            EntryId: "usage-single-1",
                            OccurredAt: now.AddMinutes(-10),
                            ObservedAt: now.AddMinutes(-10),
                            Model: null,
                            Usage: Usage(42_000, 1_800, 38_000, 200),
                            TurnDurationMs: 12_000,
                            OutputThroughput: throughput,
                            Cost: Estimate("complete", ("USD", "0.34")))
                    ]
                },
                new ChatActivitySnapshotView
                {
                    Attribution = attrMulti,
                    Usage =
                    [
                        new ChatActivityUsageView(
                            EntryId: "usage-multi-1",
                            OccurredAt: now.AddMinutes(-5),
                            ObservedAt: now.AddMinutes(-5),
                            Model: null,
                            Usage: Usage(15_000, 900, 10_000, 0),
                            TurnDurationMs: 6_000,
                            OutputThroughput: null,
                            Cost: Estimate("partial", ("USD", "0.11"))),
                        new ChatActivityUsageView(
                            EntryId: "usage-multi-2",
                            OccurredAt: now.AddMinutes(-3),
                            ObservedAt: now.AddMinutes(-3),
                            Model: null,
                            Usage: Usage(18_000, 1_100, 12_000, 0),
                            TurnDurationMs: 7_000,
                            OutputThroughput: null,
                            Cost: Estimate("complete", ("USD", "0.14")))
                    ]
                }
            ],
            HasMore: false,
            LatestSequence: 10));

        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException()),
            SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException()),
            SearchChecksProxy.Make<IAdminService>((_, _) => throw new NotSupportedException()),
            SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException()));
        var timeline = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        timeline.ApplyPage(new TimelineActivityPage(
            ProjectId: projectId,
            BranchId: branchId,
            Items:
            [
                new TimelineActivityView
                {
                    Sequence = 1, ActivityId = "tool-s1", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                    SessionKey = "sess-1", Kind = "tool", Subtype = "command", Summary = "dotnet build", Status = "completed",
                    StartedAt = now.AddMinutes(-10), EndedAt = now.AddMinutes(-10).AddSeconds(2), ObservedAt = now.AddMinutes(-10), TimeSource = "receiver"
                },
                new TimelineActivityView
                {
                    Sequence = 2, ActivityId = "tool-s2", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                    SessionKey = "sess-1", Kind = "tool", Subtype = "read", Summary = "MemberDetailView.xaml", Status = "completed",
                    StartedAt = now.AddMinutes(-10), EndedAt = now.AddMinutes(-10).AddSeconds(1), ObservedAt = now.AddMinutes(-10), TimeSource = "receiver"
                },
                new TimelineActivityView
                {
                    Sequence = 3, ActivityId = "tool-m1", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                    SessionKey = "sess-1", Kind = "tool", Subtype = "command", Summary = "shared multi-turn cmd", Status = "completed",
                    StartedAt = now.AddMinutes(-5), EndedAt = now.AddMinutes(-5).AddSeconds(1), ObservedAt = now.AddMinutes(-5), TimeSource = "receiver"
                }
            ],
            HasMore: false,
            LatestSequence: 3));
        group.SetTimelineActivities(timeline);

        var subagentTask = new BackgroundTaskView
        {
            AgentId = agentId,
            AgentName = member.Name,
            MembershipId = membershipId,
            BranchId = branchId,
            SessionKey = "sess-1",
            ReceivedAt = now.AddMinutes(-10),
            Live = false,
            Task = new ReceiverBackgroundTask
            {
                Id = "sub-1",
                Kind = ReceiverBackgroundTaskKinds.Subagent,
                Title = "research",
                Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(-10),
                EndedAt = now.AddMinutes(-9),
                UpdatedAt = now.AddMinutes(-9)
            }
        };
        group.Background.Apply([subagentTask], [BackgroundTaskRow.Create(subagentTask, null, now)]);

        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            ProjectId: projectId,
            BranchId: branchId,
            Turns: [attrSingle, attrMulti],
            Messages: [],
            Activities:
            [
                new ActivityItemAttribution("tool-s1", attrSingle),
                new ActivityItemAttribution("tool-s2", attrSingle),
                new ActivityItemAttribution("tool-m1", attrMulti)
            ],
            BackgroundTasks:
            [
                new ActivityBackgroundAttribution(new ActivityBackgroundRef(membershipId, "sess-1", "sub-1"), attrSingle)
            ]));

        var detail = new MemberDetailView { DataContext = new DetailGroupFixture(member, group) };
        var window = new Window
        {
            Content = detail, Width = 432, Height = 720, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic member detail turns"
        };
        window.Show();
        try
        {
            Drain();
            var card = detail.Card;
            Assert(card.HasLifetimeCost && card.LifetimeCostCompactText == "$4.82" && card.IsLifetimeCostPartial,
                "avatar card summary lost partial lifetime cost");
            Assert(card.HasTurnCount && card.Turns.Count == 4,
                $"expected 1 active + 3 completed snapshot turns, got {card.Turns.Count}");
            Assert(card.Turns[0].IsRunning && card.Turns[0].NumberText == "#4",
                "active running turn must be pinned at top with newest turn number");

            var singleTurn = card.Turns.Single(t => t.Key == "usage-single-1");
            Assert(singleTurn.NumberText == "#1" && singleTurn.HasToolCount && singleTurn.ToolCountText == "2"
                && singleTurn.HasSubagentCount && singleTurn.SubagentCountText == "1"
                && singleTurn.HasCost && singleTurn.CostText == "$0.34" && !singleTurn.IsCostPartial
                && singleTurn.HasThroughput && singleTurn.ThroughputValue == "300"
                && singleTurn.Tags.Any(tag => tag.IsSubagent && tag.Label == "research"),
                "1-to-1 single-turn snapshot did not reliably attribute its tools, subagent, throughput or cost");

            var multiTurn1 = card.Turns.Single(t => t.Key == "usage-multi-1");
            var multiTurn2 = card.Turns.Single(t => t.Key == "usage-multi-2");
            Assert(!multiTurn1.HasToolCount && !multiTurn1.HasSubagentCount && !multiTurn2.HasToolCount && !multiTurn2.HasSubagentCount
                && multiTurn1.IsCostPartial && !multiTurn2.IsCostPartial,
                "multi-turn action must NOT guess or duplicate action-level tools/subagents onto individual turns");

            // Expand single turn and verify expanded state survives live refresh.
            card.ToggleTurn(singleTurn);
            Drain();
            Assert(singleTurn.IsExpanded, "toggling completed turn did not expand it");
            card.Refresh(member, group);
            Drain();
            Assert(card.Turns.Single(t => t.Key == "usage-single-1").IsExpanded,
                "live refresh lost expanded turn state");

            Save(detail, screenshots, "member-detail-turns.png");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 2026-12-22 Item 7: hovering a friend's avatar inside the conversation renders the redesigned compact hover card
    /// (3-cell summary hiding missing stats, honest session vs turn cache label, no click/overflow filler hints).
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
                var text = Descendants<TextBlock>(tip).Where(b => b.IsVisible).Select(block => block.Text).ToArray();
                Assert(text.Contains("缓存命中") && text.Contains("40.0%")
                    && text.Contains("会话 Token") && text.Contains("120")
                    && !text.Contains("会话费用")
                    && !text.Any(t => t.Contains("点头像查看", StringComparison.Ordinal)),
                    "the chat avatar hover card did not show compact cache/tokens tiles without missing-cost or click hints: " + string.Join(" | ", text));
                Save(tip, screenshots, "chat-avatar-runtime-tip.png");
                Update(member, Runtime() with { SessionUsage = null }, live: true);
                Drain();
                text = Descendants<TextBlock>(tip).Where(b => b.IsVisible).Select(block => block.Text).ToArray();
                Assert(text.Contains("缓存命中（这一轮）") && text.Contains("15.0%")
                    && !text.Contains("会话 Token"),
                    "the avatar hover card did not refresh to turn-fallback cache scope and hide missing session tokens: " + string.Join(" | ", text));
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

    public sealed class DetailGroupFixture(MemberViewModel member, GroupViewModel group)
    {
        public MemberViewModel DetailMember { get; } = member;
        public GroupViewModel DetailGroup { get; } = group;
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
