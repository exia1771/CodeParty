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
using HarnessHub.Client.Behaviors;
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
                && !turnCount.IsVisible,
                $"detail summary strip expected session tokens '120' and hidden unsourced turn count, got '{sessionTokens.Text}' / turnCountVisible={turnCount.IsVisible}");
            var turnTexts = Descendants<TextBlock>((DependencyObject)detail.FindName("MemberTurnsList"))
                .Where(b => b.IsVisible).Select(b => b.Text).ToArray();
            Assert(turnTexts.Contains("$0.01") && turnTexts.Contains("*"),
                "fallback turn row did not render two-decimal partial USD cost: " + string.Join(" | ", turnTexts));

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
            Assert(updatedTurnTexts.Contains("$0.00") && !updatedTurnTexts.Contains("*"),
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
    /// 2026-12-22 Item 4 (post-review): click-avatar card converges to the current session's confirmed latest turn
    /// (plus active live turn at top), hides unsourced total turn count, never mixes branch-cached turns or cross-turn
    /// tools/subagents across native sessions, and updates rows in place so live refreshes preserve keyboard focus and
    /// expanded state.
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

        var throughput = new ReceiverOutputThroughput
        {
            SampleId = "t1",
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.MainLoopOutput,
            OutputTokens = Counter(1200),
            ElapsedMs = Counter(4000)
        };

        var currentRuntime = new ReceiverRuntime
        {
            ObservedAt = now.AddSeconds(-30),
            Usage = Usage(42_000, 1_800, 38_000, 200),
            SessionUsage = Usage(124_000, 9_850, 86_800, 2_100),
            Tools = new ReceiverTools
            {
                Calls = Counter(3),
                Failed = Counter(0),
                TotalMs = Counter(1200)
            },
            OutputThroughput = throughput,
            CostEstimates = new ReceiverCostEstimates
            {
                LatestTurn = Estimate("partial", ("USD", "0.34")),
                Session = Estimate("complete", ("USD", "1.67"))
            }
        };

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
                StartedAt = now.AddSeconds(-42),
                NativeProgressAt = now
            },
            Runtime = currentRuntime,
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

        // Seed cached branch snapshots from earlier actions/sessions: they must NOT leak into the card or fabricate a turn count.
        var attrOtherSession = new ActivityTurnAttribution(membershipId, agentId, "act-other-session", Guid.NewGuid(), null, null);
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(
            ProjectId: projectId,
            BranchId: branchId,
            Items:
            [
                new ChatActivitySnapshotView
                {
                    Attribution = attrOtherSession,
                    Usage =
                    [
                        new ChatActivityUsageView(
                            EntryId: "usage-other-1",
                            OccurredAt: now.AddMinutes(-20),
                            ObservedAt: now.AddMinutes(-20),
                            Model: null,
                            Usage: Usage(99_000, 4_000, 80_000, 0),
                            TurnDurationMs: 25_000,
                            OutputThroughput: null,
                            Cost: Estimate("complete", ("USD", "9.99")))
                    ]
                }
            ],
            HasMore: false,
            LatestSequence: 10));

        var detail = new MemberDetailView { DataContext = new DetailGroupFixture(member, group) };
        var window = new Window
        {
            Content = detail, Width = 432, Height = 640, ShowActivated = true, ShowInTaskbar = false,
            Title = "HarnessHub synthetic member detail turns"
        };
        window.Show();
        window.Activate();
        try
        {
            Drain();
            var card = detail.Card;
            Assert(card.HasLifetimeCost && card.LifetimeCostCompactText == "$4.82" && card.IsLifetimeCostPartial,
                "avatar card summary lost partial lifetime cost");
            Assert(card.HasSessionTokens && card.SessionTokensCompactText == "134k",
                $"avatar card summary lost session tokens (got '{card.SessionTokensCompactText}')");
            Assert(!card.HasTurnCount && !((FrameworkElement)detail.FindName("MemberTurnCountValue")).IsVisible,
                "avatar card must hide unsourced total turn count instead of using cached snapshot count");

            // Only 2 rows: live active turn pinned at top + current session's confirmed latest turn (never the other-session snapshot!).
            Assert(card.Turns.Count == 2 && card.Turns[0].IsRunning && !card.Turns[1].IsRunning,
                $"expected active + latest turn only, got {card.Turns.Count}");
            var latestTurn = card.Turns[1];
            Assert(latestTurn.InputText == "42k" && latestTurn.OutputText == "1.8k"
                && latestTurn.HasToolCount && latestTurn.ToolCountText == "3"
                && latestTurn.HasCost && latestTurn.CostText == "$0.34" && latestTurn.IsCostPartial
                && latestTurn.HasThroughput && latestTurn.ThroughputValue == "300",
                "latest turn row lost confirmed current-session usage, per-turn tool count, throughput or partial cost");
            Assert(!card.Turns.Any(t => t.CostText == "$9.99"),
                "branch-cached snapshot from another session leaked into the avatar card");

            // Keyboard focus + expand + live refresh MUST keep the same Button container, keyboard focus, and expanded state.
            var turnButton = Descendants<Button>((DependencyObject)detail.FindName("MemberTurnsList"))
                .Single(b => b.Name == "CompletedTurnButton" && b.IsVisible);
            Keyboard.Focus(turnButton);
            Drain();
            Assert(turnButton.IsKeyboardFocused, "failed to move keyboard focus onto CompletedTurnButton");
            ((IInvokeProvider)new ButtonAutomationPeer(turnButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(latestTurn.IsExpanded, "invoking focused CompletedTurnButton did not expand turn detail");

            // Push a live refresh updating runtime values (cost, tokens, elapsed) and verify focus + container + expansion survive!
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddSeconds(-55),
                ActiveTurn = new ReceiverActiveTurn
                {
                    ExecutionId = Guid.NewGuid(),
                    ActionId = "act-running",
                    StartedAt = now.AddSeconds(-55),
                    NativeProgressAt = now.AddSeconds(1)
                },
                Runtime = currentRuntime with
                {
                    ObservedAt = now.AddSeconds(-5),
                    CostEstimates = new ReceiverCostEstimates
                    {
                        LatestTurn = Estimate("complete", ("USD", "0.35")),
                        Session = Estimate("complete", ("USD", "1.68"))
                    }
                },
                ReportedAt = now.AddSeconds(1),
                ExpiresAt = now.AddMinutes(5)
            }, true, now.AddSeconds(1)));
            Drain();

            var buttonAfterRefresh = Descendants<Button>((DependencyObject)detail.FindName("MemberTurnsList"))
                .Single(b => b.Name == "CompletedTurnButton" && b.IsVisible);
            Assert(ReferenceEquals(turnButton, buttonAfterRefresh),
                "live refresh destroyed and recreated CompletedTurnButton instead of updating in place");
            Assert(buttonAfterRefresh.IsKeyboardFocused,
                "live refresh dropped keyboard focus from expanded CompletedTurnButton");
            Assert(ReferenceEquals(latestTurn, card.Turns[1]) && latestTurn.IsExpanded
                && latestTurn.CostText == "$0.35" && !latestTurn.IsCostPartial,
                "live refresh lost expanded state or failed to update latest turn metrics in place");

            Save(detail, screenshots, "member-detail-turns.png");
        }
        finally { window.Close(); }

        // Probe boundary: busy member with ONLY live tools (no completed turn usage/cost/throughput) and
        // single-sided session token counters (input-only or output-only) must NEVER fabricate a completed-looking
        // latest turn row or mislabel one side as a session token total.
        var probeMember = new MemberViewModel("Probe", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Working, "工作中", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid()
        };
        var inputOnlySession = new ReceiverRuntimeUsage
        {
            Coverage = "self",
            InputTokens = Counter(124_000),
            OutputTokens = new CounterValue { Quality = MetricQuality.Unknown },
            CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
            ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
        };
        var outputOnlySession = new ReceiverRuntimeUsage
        {
            Coverage = "self",
            InputTokens = new CounterValue { Quality = MetricQuality.Unknown },
            OutputTokens = Counter(9_850),
            CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
            ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
        };
        var liveToolsOnlyRuntime = new ReceiverRuntime
        {
            ObservedAt = now,
            SessionUsage = inputOnlySession,
            Tools = new ReceiverTools
            {
                Calls = Counter(3),
                Failed = Counter(0),
                TotalMs = Counter(800),
                Active = new ReceiverToolActive { Kind = ReceiverToolKinds.Shell, Since = now.AddSeconds(-4) }
            }
        };
        probeMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddSeconds(-15),
            ActiveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "act-probe",
                StartedAt = now.AddSeconds(-15),
                NativeProgressAt = now
            },
            Runtime = liveToolsOnlyRuntime,
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));

        var probeDetail = new MemberDetailView { DataContext = new DetailGroupFixture(probeMember, group) };
        var probeWindow = new Window
        {
            Content = probeDetail, Width = 432, Height = 520, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic member detail scope probe"
        };
        probeWindow.Show();
        try
        {
            Drain();
            var probeCard = probeDetail.Card;
            var completedCount = probeCard.Turns.Count(t => !t.IsRunning);
            Assert(probeCard.Turns.Count == 1 && probeCard.Turns[0].IsRunning && completedCount == 0,
                $"busy member with live tools only must not produce completed-looking turn rows (got {completedCount})");
            Assert(!Descendants<Button>((DependencyObject)probeDetail.FindName("MemberTurnsList"))
                .Any(b => b.Name == "CompletedTurnButton" && b.IsVisible),
                "busy member with live tools only rendered a visible CompletedTurnButton");
            Assert(!probeCard.HasSessionTokens && string.IsNullOrEmpty(probeCard.SessionTokensCompactText),
                $"input-only session counters must not be shown as session total (got '{probeCard.SessionTokensCompactText}')");

            // Also verify hover card hides session total for input-only and output-only counters, and live tools without Active still stay out of completed turns.
            var hoverInputOnly = new MemberRuntimeCardViewModel(probeMember, probeMember.ChatRuntime);
            Assert(hoverInputOnly.SummaryMetrics.All(m => m.Label != HarnessHub.Client.Localization.Loc.T("Ui.0144")),
                "hover card displayed input-only session usage as session token total");

            probeMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddSeconds(-18),
                ActiveTurn = new ReceiverActiveTurn
                {
                    ExecutionId = Guid.NewGuid(),
                    ActionId = "act-probe",
                    StartedAt = now.AddSeconds(-18),
                    NativeProgressAt = now.AddSeconds(2)
                },
                Runtime = liveToolsOnlyRuntime with
                {
                    ObservedAt = now.AddSeconds(2),
                    SessionUsage = outputOnlySession,
                    Tools = new ReceiverTools { Calls = Counter(4), Failed = Counter(0), TotalMs = Counter(900) }
                },
                ReportedAt = now.AddSeconds(2),
                ExpiresAt = now.AddMinutes(5)
            }, true, now.AddSeconds(2)));
            Drain();
            Assert(probeCard.Turns.Count == 1 && probeCard.Turns[0].IsRunning,
                "busy member with completed tool calls only (Active=null) must still not produce a completed-looking turn row");
            Assert(!probeCard.HasSessionTokens && string.IsNullOrEmpty(probeCard.SessionTokensCompactText),
                $"output-only session counters must not be shown as session total (got '{probeCard.SessionTokensCompactText}')");
            var hoverOutputOnly = new MemberRuntimeCardViewModel(probeMember, probeMember.ChatRuntime);
            Assert(hoverOutputOnly.SummaryMetrics.All(m => m.Label != HarnessHub.Client.Localization.Loc.T("Ui.0144")),
                "hover card displayed output-only session usage as session token total");

            // Busy member reporting live turn_elapsed / turn throughput ONLY (no Usage / Cost):
            // must NOT fabricate an extra completed "最近一轮" row, and MUST render live throughput on the running turn row.
            var liveThroughput = new ReceiverOutputThroughput
            {
                SampleId = "live-tp-probe",
                TimingBasis = ReceiverTimingBases.TurnElapsed,
                Scope = ReceiverThroughputScopes.Turn,
                TokenBasis = ReceiverTokenBases.MainLoopOutput,
                OutputTokens = Counter(850),
                ElapsedMs = Counter(20_000)
            };
            probeMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddSeconds(-20),
                ActiveTurn = new ReceiverActiveTurn
                {
                    ExecutionId = Guid.NewGuid(),
                    ActionId = "act-probe",
                    StartedAt = now.AddSeconds(-20),
                    NativeProgressAt = now.AddSeconds(4)
                },
                Runtime = new ReceiverRuntime
                {
                    ObservedAt = now.AddSeconds(4),
                    OutputThroughput = liveThroughput
                },
                ReportedAt = now.AddSeconds(4),
                ExpiresAt = now.AddMinutes(5)
            }, true, now.AddSeconds(4)));
            Drain();
            Assert(probeCard.Turns.Count == 1 && probeCard.Turns[0].IsRunning
                && probeCard.Turns[0].HasThroughput && probeCard.Turns[0].ThroughputCompactText == "42.5 tok/s",
                $"busy member with live turn_elapsed/turn throughput must keep 1 running row with throughput (count={probeCard.Turns.Count}, tp='{probeCard.Turns.FirstOrDefault()?.ThroughputCompactText}')");
            Assert(!Descendants<Button>((DependencyObject)probeDetail.FindName("MemberTurnsList"))
                .Any(b => b.Name == "CompletedTurnButton" && b.IsVisible),
                "busy member with live turn_elapsed/turn throughput rendered an extra CompletedTurnButton");
            var runningTpBlock = Descendants<TextBlock>((DependencyObject)probeDetail.FindName("MemberTurnsList"))
                .Single(t => t.Name == "RunningThroughputText" && t.IsVisible);
            Assert(runningTpBlock.Text == "42.5 tok/s",
                $"RunningThroughputText did not display live throughput on the active turn row (got '{runningTpBlock.Text}')");

            // Busy DSH-style member reporting live decode / call throughput ONLY (Turn = null, Usage = null):
            // must ALSO keep only 1 running row, render live decode/call throughput on RunningTurnRow, and never fabricate a completed row.
            var liveDecodeCall = new ReceiverOutputThroughput
            {
                SampleId = "live-decode-call-probe",
                TimingBasis = ReceiverTimingBases.Decode,
                Scope = ReceiverThroughputScopes.Call,
                TokenBasis = ReceiverTokenBases.MainLoopOutput,
                OutputTokens = Counter(60),
                ElapsedMs = Counter(500)
            };
            probeMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddSeconds(-21),
                ActiveTurn = new ReceiverActiveTurn
                {
                    ExecutionId = Guid.NewGuid(),
                    ActionId = "act-probe",
                    StartedAt = now.AddSeconds(-21),
                    NativeProgressAt = now.AddSeconds(5)
                },
                Runtime = new ReceiverRuntime
                {
                    ObservedAt = now.AddSeconds(5),
                    Turn = null,
                    Usage = null,
                    OutputThroughput = liveDecodeCall
                },
                ReportedAt = now.AddSeconds(5),
                ExpiresAt = now.AddMinutes(5)
            }, true, now.AddSeconds(5)));
            Drain();
            Assert(probeCard.Turns.Count == 1 && probeCard.Turns[0].IsRunning
                && probeCard.Turns[0].HasThroughput && probeCard.Turns[0].ThroughputCompactText == "120 tok/s",
                $"busy member with live decode/call throughput must keep 1 running row with throughput (count={probeCard.Turns.Count}, tp='{probeCard.Turns.FirstOrDefault()?.ThroughputCompactText}')");
            Assert(!Descendants<Button>((DependencyObject)probeDetail.FindName("MemberTurnsList"))
                .Any(b => b.Name == "CompletedTurnButton" && b.IsVisible),
                "busy member with live decode/call throughput rendered an extra CompletedTurnButton");
            var runningDecodeBlock = Descendants<TextBlock>((DependencyObject)probeDetail.FindName("MemberTurnsList"))
                .Single(t => t.Name == "RunningThroughputText" && t.IsVisible);
            Assert(runningDecodeBlock.Text == "120 tok/s",
                $"RunningThroughputText did not display live decode/call throughput on the active turn row (got '{runningDecodeBlock.Text}')");

            // Busy member with previous completed Usage + live decode/call throughput:
            // live decode/call stays on the running row and is NOT duplicated onto the completed row.
            probeMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddSeconds(-21.5),
                ActiveTurn = new ReceiverActiveTurn
                {
                    ExecutionId = Guid.NewGuid(),
                    ActionId = "act-probe",
                    StartedAt = now.AddSeconds(-21.5),
                    NativeProgressAt = now.AddSeconds(5.5)
                },
                Runtime = new ReceiverRuntime
                {
                    ObservedAt = now.AddSeconds(5.5),
                    Turn = null,
                    Usage = new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = Counter(12_000),
                        OutputTokens = Counter(1_600),
                        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
                        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                    },
                    OutputThroughput = liveDecodeCall
                },
                ReportedAt = now.AddSeconds(5.5),
                ExpiresAt = now.AddMinutes(5)
            }, true, now.AddSeconds(5.5)));
            Drain();
            Assert(probeCard.Turns.Count == 2 && probeCard.Turns[0].IsRunning
                && probeCard.Turns[0].ThroughputCompactText == "120 tok/s"
                && !probeCard.Turns[1].IsRunning && !probeCard.Turns[1].HasThroughput,
                "live decode/call throughput must stay on the running row without leaking onto the completed row");

            // Busy member with previous completed Usage + live turn_elapsed/turn throughput:
            // live throughput stays on the running row and is NOT duplicated onto the completed latest-turn row.
            probeMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddSeconds(-22),
                ActiveTurn = new ReceiverActiveTurn
                {
                    ExecutionId = Guid.NewGuid(),
                    ActionId = "act-probe",
                    StartedAt = now.AddSeconds(-22),
                    NativeProgressAt = now.AddSeconds(6)
                },
                Runtime = new ReceiverRuntime
                {
                    ObservedAt = now.AddSeconds(6),
                    Usage = new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = Counter(12_000),
                        OutputTokens = Counter(1_600),
                        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
                        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                    },
                    OutputThroughput = liveThroughput
                },
                ReportedAt = now.AddSeconds(6),
                ExpiresAt = now.AddMinutes(5)
            }, true, now.AddSeconds(6)));
            Drain();
            Assert(probeCard.Turns.Count == 2 && probeCard.Turns[0].IsRunning
                && probeCard.Turns[0].ThroughputCompactText == "42.5 tok/s"
                && !probeCard.Turns[1].IsRunning && !probeCard.Turns[1].HasThroughput,
                "live turn_elapsed/turn throughput must stay on the running row without leaking onto the completed row");

            // Once the turn finishes (idle), the throughput belongs to the completed latest-turn row normally.
            probeMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                Runtime = new ReceiverRuntime
                {
                    ObservedAt = now.AddSeconds(8),
                    Usage = new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = Counter(12_000),
                        OutputTokens = Counter(1_600),
                        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
                        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                    },
                    OutputThroughput = liveThroughput
                },
                ReportedAt = now.AddSeconds(8),
                ExpiresAt = now.AddMinutes(5)
            }, true, now.AddSeconds(8)));
            Drain();
            Assert(probeCard.Turns.Count == 1 && !probeCard.Turns[0].IsRunning
                && probeCard.Turns[0].HasThroughput && probeCard.Turns[0].ThroughputCompactText == "42.5 tok/s",
                "finished idle turn lost its throughput on the completed latest-turn row");
        }
        finally { probeWindow.Close(); }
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
        var author = new MemberViewModel("历史作者", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = member.AgentId };
        var group = new GroupViewModel("固定头像群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        var message = new MessageItemViewModel(author, "固定头像提示消息", DateTimeOffset.UtcNow);
        group.Items.Add(message);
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
            var header = Descendants<WrapPanel>(chat).Single(panel => panel.Name == "Header" && panel.DataContext == message);
            var headerTip = (ToolTip)header.ToolTip;
            headerTip.PlacementTarget = header;
            headerTip.IsOpen = true;
            try
            {
                Drain();
                Assert(ReferenceEquals(headerTip.Content, author), "missing member lost the historical author");
                group.Members = [member];
                Drain();
                Assert(ReferenceEquals(headerTip.Content, member) && ReferenceEquals(message.Author, author),
                    "open message header missed the late member or rewrote history");
                group.Members = [];
                Drain();
                Assert(ReferenceEquals(headerTip.Content, author), "departed member left live data on the message header");
            }
            finally { headerTip.IsOpen = false; }
            group.Members = [member];
            Drain();
            var tip = (ToolTip)avatar!.ToolTip;
            var previousCue = FocusCue.Current.IsKeyboardNavigation;
            try
            {
                FocusCue.Current.SetCurrentValue(FocusCue.IsKeyboardNavigationProperty, true);
                avatar.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, header, avatar)
                    { RoutedEvent = Keyboard.GotKeyboardFocusEvent });
                Drain();
                Assert(tip.IsOpen && ReferenceEquals(tip.Content, member), "keyboard avatar card missed the current member");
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

                tip.IsOpen = false;
                window.Width = 440;
                Update(member, Runtime(new ReceiverCostEstimates
                {
                    Session = Estimate("partial", ("USD", "14.345678901234"))
                }), live: true);
                Drain();
                tip.IsOpen = true;
                Drain();
                Assert(ReferenceEquals(tip.Content, member), "reopened avatar card lost the current member");
                var amount = Descendants<TextBlock>(tip).Single(block => block.IsVisible && block.Text == "$14.35");
                var untrimmed = new TextBlock { Text = amount.Text, FontFamily = amount.FontFamily, FontSize = amount.FontSize, FontWeight = amount.FontWeight };
                untrimmed.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var root = Descendants<FrameworkElement>(tip).Single(element => element.Name == "RuntimeCardRoot");
                var contentRight = root.TranslatePoint(new Point(root.ActualWidth, 0), tip).X;
                Assert(tip.ActualWidth >= 360 && contentRight <= tip.ActualWidth + 1
                    && amount.ActualWidth >= untrimmed.DesiredSize.Width - 1,
                    $"the rounded session cost was clipped in the narrow chat avatar hover card (width={tip.ActualWidth}, content right={contentRight}, limit={tip.MaxWidth})");
                Save(tip, screenshots, "chat-avatar-rounded-cost-narrow.png");
            }
            finally
            {
                tip.IsOpen = false;
                FocusCue.Current.SetCurrentValue(FocusCue.IsKeyboardNavigationProperty, previousCue);
            }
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
