using System.Windows;
using System.Windows.Controls;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// 2026-11-08 shared avatar hover card: one adapter for the chat author avatar and the 全景 dock avatar. These checks
/// cover cache 0 / 100 / 99.9 / unknown / zero-input, empty members, configured + middle-ellipsized models and the
/// stale footer, without starting a window.
/// </summary>
internal static class MemberRuntimeCardChecks
{
    public static void Run(string? screenshots)
    {
        CheckCacheRates();
        CheckEmptyAndUnknown();
        CheckModelAndStale();
        CheckThroughput();
        CheckHistoricalRuntime(screenshots);
        CheckConfiguredRouteBeforeFirstTurn();
        CheckRouteReaderDropsSupersededRead();
        CheckRouteReaderSkipsMembersWithRuntime();
        CheckCurrentStepBlock();
        CheckStatusLineDedupCapAndLeftAlignment();
        CheckHoverCardRefreshLayoutAndLocale();
        CheckUnifiedMemberStatusAndLiveSync();
        Console.WriteLine("PASS: shared member runtime card adapter keeps cache 0/100/99.9/unknown/zero-input distinct, hides missing stats on hover card, omits （配置）, left-aligns hover status line, syncs member status live and derives output throughput only from a complete sample");
    }

    private static void CheckStatusLineDedupCapAndLeftAlignment()
    {
        Assert(MemberRuntimeCardViewModel.FormatStatusLine("已连上 · 待命", "自动接收 · 待命") == "已连上 · 待命",
            "duplicate status tokens were not deduplicated and capped at 2");
        Assert(MemberRuntimeCardViewModel.FormatStatusLine("已连上 · 正在启动", "自动接收 · 连接中") == "已连上 · 正在启动",
            "more than 2 distinct status tokens were not capped at 2");
        Assert(MemberRuntimeCardViewModel.FormatStatusLine("已连上", "待命 · 自动接收") == "已连上 · 待命",
            "secondary status token did not fill the second slot cleanly");
        Assert(MemberRuntimeCardViewModel.FormatStatusLine("待命 · 待命", "待命") == "待命",
            "identical tokens across sources were not deduplicated to a single item");

        var member = new MemberViewModel("哈基米", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid()
        };
        member.UpdateConnection(1, DateTimeOffset.UtcNow, true);
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        var card = new MemberRuntimeCardViewModel(member, null);
        var parts = card.StatusLine.Split(" · ", StringSplitOptions.RemoveEmptyEntries);
        Assert(parts.Length is >= 1 and <= 2 && parts.Distinct(StringComparer.Ordinal).Count() == parts.Length,
            $"hover card StatusLine violated dedup/max-2 rule: '{card.StatusLine}'");

        member.UpdateConnection(1, DateTimeOffset.UtcNow, false);
        Assert(card.StatusLine == member.CompactStatusLine && card.StatusLine == HarnessHub.Client.Localization.Loc.T("Member.0222"),
            "idle live member did not use the canonical connected/standby line");
        var expired = new ReceiverStatusView
        {
            Status = ReceiverStatuses.Expired, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        member.UpdateReceiver(ReceiverStatusViewModel.From(expired, true, DateTimeOffset.UtcNow));
        Assert(card.StatusLine == HarnessHub.Client.Localization.Loc.T("Member.0212"), "expired receiver displayed a live status");
        member.UpdateReceiver(ReceiverStatusViewModel.From(expired with
        {
            Status = ReceiverStatuses.Live, Activity = ReceiverActivities.Blocked, Error = new ReceiverError { Code = ReceiverErrorCodes.AgentStartFailed, At = DateTimeOffset.UtcNow },
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        Assert(card.StatusLine == HarnessHub.Client.Localization.Loc.T("Branch.0008"), "blocked receiver lost its actual failure state");
        member.UpdateReceiver(ReceiverStatusViewModel.From(expired with
        {
            Status = ReceiverStatuses.Live, Activity = ReceiverActivities.Idle, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        var host = new ContentPresenter
        {
            Content = card,
            ContentTemplate = (DataTemplate)Application.Current.FindResource("MemberRuntimeCardTemplate")
        };
        var window = new Window
        {
            Content = host,
            Width = 360,
            Height = 420,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Hover card alignment check"
        };
        window.Show();
        try
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            window.UpdateLayout();

            var nameText = FindNamed<TextBlock>(host, "NameText") ?? throw new InvalidOperationException("Missing NameText in MemberRuntimeCardTemplate");
            var statusText = FindNamed<TextBlock>(host, "StatusLineText") ?? throw new InvalidOperationException("Missing StatusLineText in MemberRuntimeCardTemplate");
            Assert(statusText.HorizontalAlignment == HorizontalAlignment.Left,
                $"StatusLineText HorizontalAlignment expected Left, got {statusText.HorizontalAlignment}");
            var nameLeft = nameText.TranslatePoint(new Point(0, 0), host).X;
            var statusLeft = statusText.TranslatePoint(new Point(0, 0), host).X;
            Assert(Math.Abs(statusLeft - nameLeft) < 0.5,
                $"StatusLineText is misaligned relative to NameText (nameX={nameLeft:0.##}, statusX={statusLeft:0.##})");
        }
        finally
        {
            window.Close();
        }
        Console.WriteLine("PASS: hover card status line deduplicates tokens, caps at 2 items, and left-aligns with friend name");
    }

    private static void CheckHoverCardRefreshLayoutAndLocale()
    {
        var now = DateTimeOffset.UtcNow;
        var member = new MemberViewModel("Opus", "developer", Colors.SaddleBrown, Colors.Peru, Presence.Working, "工作中", [])
        {
            AgentId = Guid.NewGuid()
        };
        member.UpdateConnection(1, now, false);
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "act-hover-1",
                StartedAt = now.AddMinutes(-1),
                NativeProgressAt = now
            },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5),
            Runtime = new ReceiverRuntime
            {
                ObservedAt = now,
                Model = new RuntimeModel { Id = "claude-opus-4-6", Basis = ModelBasis.Configured },
                Reasoning = new RuntimeReasoning { EffortRaw = "high", Basis = ReasoningBasis.Configured },
                SessionUsage = Usage(2_500_000, 320_000, 2_287_500, 0),
                CostEstimates = new ReceiverCostEstimates
                {
                    Session = new ReceiverCostEstimate
                    {
                        Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "14.345678901234" }],
                        Quality = "estimated",
                        Completeness = "complete",
                        Source = "receiver.configured_prices"
                    }
                }
            }
        }, true, now));
        member.UpdateQuota(new AgentQuotaView
        {
            Sources =
            [
                new ReceiverQuotaSourceView
                {
                    ConnectorId = Guid.NewGuid(),
                    HarnessName = "Claude",
                    Live = true,
                    ReceivedAt = now,
                    Snapshot = new ReceiverQuotaSnapshot
                    {
                        ObservedAt = now.AddMinutes(-1),
                        Meters =
                        [
                            new ReceiverQuotaMeter { Id = "wk", Label = "Claude/GPT · 本周", Kind = "period", Unit = "percent", Remaining = "92.6", Quality = "reported" }
                        ],
                        Error = new ReceiverQuotaError { Code = "rate_limited", At = now }
                    }
                }
            ]
        }, now);

        var card = new MemberRuntimeCardViewModel(member, member.ChatRuntime, null, Plan(ReceiverWorkPlanStatuses.InProgress));
        Assert(card.HoverStatusLine == "工作中 · claude-opus-4-6 · high"
            && !card.HoverStatusLine.Contains("（配置）", StringComparison.Ordinal),
            $"unexpected hover status line: '{card.HoverStatusLine}'");
        Assert(card.CurrentStepFraction == "1/1" && !card.Context.HasWindowUsage,
            "a plan step was mistaken for context occupancy");
        Assert(card.SummaryMetrics.Count == 3
            && card.SummaryMetrics[0].Value == "91.5%"
            && card.SummaryMetrics[1].Value == "2.82M"
            && card.SummaryMetrics[2].Value == "$14.35",
            "hover summary strip values mismatch: " + string.Join(" | ", card.SummaryMetrics.Select(m => $"{m.Label}={m.Value}")));
        Assert(!card.HasHoverContext, "missing context should be hidden on hover card");
        Assert(card.HasHoverQuota && card.HoverQuotaMeters.Single().CompactValueText == "93%",
            "hover quota did not round percentage to integer");
        Assert(card.HasHoverFooterWarning && card.HoverFooterWarningText == Loc.T("Member.Card.QuotaRefreshFailed"),
            $"hover footer warning mismatch: '{card.HoverFooterWarningText}'");

        // Missing stats collapse cleanly on an idle member with no runtime or quota.
        var empty = new MemberViewModel("闲置好友", "developer", Colors.SlateGray, Colors.DimGray, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid()
        };
        var emptyCard = new MemberRuntimeCardViewModel(empty, null);
        Assert(!emptyCard.HasCurrentStep && !emptyCard.HasSummaryMetrics && !emptyCard.HasHoverContext && !emptyCard.HasHoverQuota,
            "idle member with missing stats did not hide empty hover card sections");

        // Verify English localization on hover card labels.
        var prevChoice = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            var enCard = new MemberRuntimeCardViewModel(member, member.ChatRuntime, null, Plan(ReceiverWorkPlanStatuses.InProgress));
            Assert(enCard.SummaryMetrics.Count == 3
                && enCard.SummaryMetrics[0].Label == Loc.T("Member.0169")
                && enCard.SummaryMetrics[2].Label == Loc.T("Member.Card.SessionCost")
                && enCard.HoverFooterWarningText == "Quota refresh failed",
                $"en-US hover card localization mismatch: labels=[{string.Join(", ", enCard.SummaryMetrics.Select(m => m.Label))}], footer='{enCard.HoverFooterWarningText}'");
        }
        finally
        {
            AppLocalization.Current.Apply(prevChoice);
        }
        Console.WriteLine("PASS: redesigned hover card omits （配置）, hides missing sections, rounds quota %, shows refresh failure footer and supports zh-CN/en-US");
    }

    private static void CheckUnifiedMemberStatusAndLiveSync()
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        // 1. New branch member with live lease and UnknownActivity -> 在线 (NOT 运行状态未知).
        var rawBranch = new MemberView
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid(),
            Name = "分支成员",
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = false,
            Version = 1,
            ActiveRunCount = 0,
            ActiveConnectorCount = 1,
            ConnectorLastSeenAt = now,
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.None,
                Activity = ReceiverActivities.Idle,
                ReportedAt = now,
                ExpiresAt = now.AddMinutes(5)
            }
        };
        var branchMember = ContractMapping.ToMember(
            BranchReceiverProjection.Member(rawBranch, new BranchSessionListView { ProjectId = projectId, Items = [], UnsupportedMembershipIds = [] }, branchId, now),
            []);
        Assert(branchMember.MemberStatusText == Loc.T("Member.0246")
            && branchMember.RuntimeCard.HoverStatusLine == Loc.T("Member.0246"),
            $"new-branch live member hover status mismatch: '{branchMember.RuntimeCard.HoverStatusLine}'");

        // 2. Auto-participating member before first ReceiverReport with Ready connector -> 在线 (NOT 已连上).
        var noReportMember = new MemberViewModel("未上报成员", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid(),
            Receiver = ReceiverStatusViewModel.NoInformation
        };
        noReportMember.UpdateConnection(1, now, false);
        Assert(noReportMember.MemberStatusText == Loc.T("Member.0246")
            && noReportMember.RuntimeCard.HoverStatusLine == Loc.T("Member.0246"),
            $"no-report ready member hover status mismatch: '{noReportMember.RuntimeCard.HoverStatusLine}'");

        // 3. Existing MemberRuntimeCardViewModel instance raises PropertyChanged live when member status changes.
        var observedCard = noReportMember.RuntimeCard;
        var hoverLineChanges = 0;
        observedCard.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MemberRuntimeCardViewModel.HoverStatusLine))
                hoverLineChanges++;
        };
        noReportMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Stopped,
            Session = ReceiverSessionStates.None,
            Activity = ReceiverActivities.Idle,
            StoppedAt = now.AddMinutes(-2),
            ReportedAt = now.AddMinutes(-2),
            ExpiresAt = now.AddMinutes(-1)
        }, true, now));
        noReportMember.UpdateConnection(1, now.AddMinutes(-20), false);
        Assert(hoverLineChanges > 0
            && observedCard.HoverStatusLine == Loc.T("Chat.0083")
            && noReportMember.RuntimeCard.HoverStatusLine == Loc.T("Chat.0083"),
            $"stopped member hover status mismatch or did not notify live: changes={hoverLineChanges}, card='{observedCard.HoverStatusLine}'");

        // 4. Clone start failure invalidates RuntimeCard and shows clone failure badge text.
        var cloneMember = new MemberViewModel("分身成员", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid(),
            Receiver = ReceiverStatusViewModel.NoInformation
        };
        cloneMember.UpdateConnection(1, now, false);
        var beforeCloneCard = cloneMember.RuntimeCard;
        Assert(beforeCloneCard.HoverStatusLine == Loc.T("Member.0246"),
            $"clone member initial status mismatch: '{beforeCloneCard.HoverStatusLine}'");
        cloneMember.UpdateCloneState(branchId, Guid.NewGuid(), "failed", "start failed");
        Assert(!ReferenceEquals(cloneMember.RuntimeCard, beforeCloneCard)
            && cloneMember.RuntimeCard.HoverStatusLine == Loc.T("Member.0305"),
            $"clone start failure did not refresh hover card: '{cloneMember.RuntimeCard.HoverStatusLine}'");

        // 5. Upstream retry keeps the "retrying" wording aligned with the member row (Member.0077).
        noReportMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "retry-1", StartedAt = now },
            Error = new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = now },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));
        Assert(noReportMember.Receiver.IsRetrying
            && noReportMember.MemberStatusText == Loc.T("Member.0077")
            && noReportMember.RuntimeCard.HoverStatusLine == Loc.T("Member.0077"),
            $"upstream retry hover status mismatch: '{noReportMember.RuntimeCard.HoverStatusLine}'");

        Console.WriteLine("PASS: hover card shares canonical MemberStatusText (在线/已停止/分身失败/上游重试) and notifies live on state changes");
    }

    private static T? FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && typed.Name == name) return typed;
            var found = FindNamed<T>(child, name);
            if (found is not null) return found;
        }
        return null;
    }

    private static void CheckHistoricalRuntime(string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var connectorId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var workspace = new ReceiverWorkspaceView
        {
            BranchId = branchId, Generation = 3, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 0, State = "ready"
        };
        var history = new ReceiverHistoricalRuntime
        {
            Generation = workspace.Generation,
            ObservedAt = now.AddMinutes(-5),
            Runtime = Runtime(model: new RuntimeModel { Id = "last-model", Basis = ModelBasis.Effective }) with { Reasoning = null }
        };
        var member = new MemberView
        {
            AgentId = agentId, MembershipId = membershipId, ParticipationConnectorId = connectorId,
            Name = "历史好友", Role = "", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
            Workspace = workspace,
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Expired, Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding, ExpiresAt = now.AddMinutes(-1)
            }
        };
        var session = new BranchSessionView
        {
            AgentId = agentId, AgentName = member.Name, MembershipId = membershipId, BranchId = branchId,
            IsBase = true, State = "closed", Workspace = workspace, Foreground = false,
            ConnectorId = connectorId, HistoricalRuntime = history
        };
        var sessions = new BranchSessionListView { ProjectId = projectId, Items = [session], UnsupportedMembershipIds = [] };
        var displayed = BranchReceiverProjection.Member(member, sessions, branchId, now);
        var model = ContractMapping.ToMember(displayed, []);
        var card = model.RuntimeCard;
        Assert(displayed.Receiver?.Status == ReceiverStatuses.Expired && displayed.Receiver.Runtime is null &&
            !model.Receiver.IsLive && !model.Receiver.IsResponding && model.ChatRuntime is null,
            "history changed the live receiver state or was attached to the live runtime");
        Assert(card.ModelText == "last-model" && card.IsStale &&
            card.HistoricalRuntimeText == $"上次会话 · {MetricText.UpdatedAt(history.ObservedAt, stale: false)}",
            "the card did not show the last reported model and its historical timestamp");
        Assert(card.ReasoningValue == "未提供" && card.SessionTokensValue == "未提供" &&
            card.SessionCostValue == "未提供" && card.SessionCostIsMissing && !card.HasCacheHitBar && card.ContextIsMissing,
            "historical missing measurements appeared as defaults or zeroes");
        var live = new MemberRuntimeCardViewModel(model,
            new ChatRuntimeViewModel(Runtime(model: new RuntimeModel { Id = "live-model", Basis = ModelBasis.Effective }), true));
        Assert(live.HistoricalRuntimeText is null && live.ModelText == "live-model", "history replaced available live runtime");
        Assert(BranchReceiverProjection.Member(member, sessions, Guid.NewGuid(), now).HistoricalRuntime is null,
            "history from an unrelated branch entered the visible member");
        Assert(BranchReceiverProjection.Member(member with { ParticipationConnectorId = Guid.NewGuid() }, sessions, branchId, now)
                .HistoricalRuntime is null,
            "history from a replaced receiver entered the visible member");
        Assert(BranchReceiverProjection.Member(member with { Workspace = workspace with { Generation = 4 } }, sessions, branchId, now)
                .HistoricalRuntime is null,
            "history from a replaced workspace generation entered the visible member");
        var presenter = new ContentPresenter
        {
            ContentTemplate = (DataTemplate)Application.Current.FindResource("MemberRuntimeCardTemplate")
        };
        presenter.SetBinding(ContentPresenter.ContentProperty,
            new System.Windows.Data.Binding(nameof(MemberViewModel.RuntimeCard)) { Source = model });
        var surface = new Border { Child = presenter, VerticalAlignment = VerticalAlignment.Top };
        surface.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Card");
        var window = new Window { Content = surface, Width = 380, Height = 400, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            void CheckRatio(double? expected)
            {
                Phase1MainWindowFixture.Drain();
                var ring = FindNamed<ContextRing>(presenter, "AvatarContextRing")!;
                var bar = FindNamed<ContextBar>(presenter, "ContextUsageBar")!;
                Assert(ring.IsVisible == expected.HasValue && (expected is not { } ratio ||
                    bar.IsVisible && Math.Abs(ring.Value - ratio) < 1e-6 &&
                    Math.Abs(ring.Value - bar.FirstShare - bar.SecondShare - bar.ThirdShare) < 1e-6),
                    "hover avatar ring diverged from the selected branch snapshot or context bar");
            }
            void CheckCompaction(long? expected)
            {
                Phase1MainWindowFixture.Drain();
                var label = FindNamed<TextBlock>(presenter, "ContextCompactionCount")!;
                var text = expected is { } count ? Loc.F("Member.Card.ContextCompacted", count) : null;
                Assert(label.IsVisible == expected.HasValue && (text is null ||
                    label.Text == text && model.RuntimeCard.AccessibleText.Contains(text, StringComparison.Ordinal)),
                    "the avatar card did not show only the known positive compaction count");
                var bar = FindNamed<ContextBar>(presenter, "ContextUsageBar")!;
                if (label.IsVisible && bar.IsVisible)
                {
                    var right = label.TranslatePoint(new Point(label.ActualWidth, 0), bar);
                    Assert(Math.Abs(right.X - bar.ActualWidth) < 1 && right.Y >= bar.ActualHeight,
                        "the compaction count did not line up below the end of the context bar");
                }
            }
            model.UpdateCurrentPlan(Plan(ReceiverWorkPlanStatuses.InProgress));
            CheckRatio(null);
            CheckCompaction(null);
            var runtime = Runtime(context: true);
            var measured = history with { Runtime = runtime };
            model.UpdateHistoricalRuntime(measured);
            CheckRatio(0.41);
            model.UpdateHistoricalRuntime(measured with { Runtime = runtime with
            {
                Context = runtime.Context! with { UsedTokens = Counter(330_000),
                    WindowTokens = new WindowValue { Value = 475_000, Quality = MetricQuality.Reported },
                    CompactionCount = 3 }
            } });
            CheckRatio(330d / 475);
            CheckCompaction(3);
            if (screenshots is not null)
            {
                Phase1MainWindowFixture.PumpTask(Task.Delay(500));
                Phase1MainWindowFixture.SaveElement(surface, screenshots, "hover-context-ring.png");
            }
            model.UpdateCurrentPlan(null);
            CheckRatio(330d / 475);
            void Report(ReceiverRuntime? sample) => model.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Activity = ReceiverActivities.Responding, Session = ReceiverSessionStates.Ready,
                Runtime = sample, ReportedAt = now, ExpiresAt = now.AddMinutes(5)
            }, true, now));
            Report(runtime);
            CheckRatio(0.41);
            CheckCompaction(3);
            Assert(model.RuntimeCard.ContextCompactionToolTip == Loc.T("Member.Card.ContextCompactionLastKnown"),
                "last known compactions were not labeled as a saved count");
            Report(runtime with { Context = runtime.Context! with { CompactionCount = 0 } });
            CheckCompaction(null);
            Report(runtime with { Context = runtime.Context! with { CompactionCount = 4 } });
            CheckCompaction(4);
            model.UpdateHistoricalRuntime(BranchReceiverProjection.Member(member, sessions, Guid.NewGuid(), now).HistoricalRuntime);
            Report(null);
            CheckRatio(null);
            CheckCompaction(null);
        }
        finally { window.Close(); }
        Assert(model.RuntimeCard.HistoricalRuntimeText is null && !ReferenceEquals(model.RuntimeCard, card),
            "the cached hover card kept a retired historical projection");
        Console.WriteLine("PASS: historical branch runtime is scoped, labeled and separate from current receiver availability");
    }

    /// <summary>
    /// A new session has no receiver report before its first message: the card falls back to what this
    /// conversation's route is configured to use, marked as not confirmed, and a reported runtime still wins.
    /// </summary>
    private static void CheckConfiguredRouteBeforeFirstTurn()
    {
        Assert(AppLocalization.ZhCatalog.ContainsKey("Member.0662") && AppLocalization.EnCatalog.ContainsKey("Member.0662")
            && AppLocalization.ZhCatalog.ContainsKey("Member.0663") && AppLocalization.EnCatalog.ContainsKey("Member.0663"),
            "the configured-fallback tooltips are missing from a localization catalog");

        var member = Member();
        member.UpdateRouteModelSettings(RouteSettings("openai", "gpt-5-codex", "high", RouteModelSources.Override));

        var card = member.RuntimeCard;
        Assert(card.HasModel && !card.ModelIsMissing && card.ModelText == "openai · gpt-5-codex" + Loc.T("Member.0279"),
            "a card without any receiver report did not show the configured model");
        Assert(card.ReasoningBadgeText == Loc.F("Member.0285", Loc.F("Usage.0029", "high")) && !card.ReasoningIsMissing,
            "a card without any receiver report did not show the configured reasoning effort");
        Assert(card.ModelToolTip == Loc.F("Member.0663", "openai · gpt-5-codex")
            && card.ReasoningToolTip == Loc.F("Member.0662", "high"),
            "the configured fallback lost its not-confirmed tooltips");
        Assert(card.AccessibleText.Contains(Loc.F("Chat.0409", "openai · gpt-5-codex"), StringComparison.Ordinal)
            && card.AccessibleText.Contains(Loc.F("Member.0289", Loc.F("Usage.0029", "high")), StringComparison.Ordinal),
            "the merged accessible sentence lost the configured model or effort");
        Assert(card.FreshnessText == Loc.T("Member.0282") && !card.ShowStaleNotice,
            "a configured-only card claimed a reported or stale runtime");

        // The cached card follows a changed configuration instead of keeping the previous route.
        member.UpdateRouteModelSettings(RouteSettings(null, "claude-opus-4", null, RouteModelSources.Override));
        var updated = member.RuntimeCard;
        Assert(!ReferenceEquals(updated, card) && updated.ModelText == "claude-opus-4" + Loc.T("Member.0279")
            && updated.ReasoningBadgeText == Loc.F("Member.0285", Loc.T("Usage.0051")) && updated.ReasoningIsMissing,
            "the cached hover card kept the previous route configuration");

        // A route that inherits the receiver's native default shows that default (the picker's own source rule).
        var inherited = Member();
        inherited.UpdateRouteModelSettings(new RouteModelSettingsView
        {
            ProjectId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            AgentId = Guid.NewGuid(),
            Supported = true,
            Online = true,
            RouteRevision = 0,
            Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault },
            Catalog = new ReceiverModelCatalog
            {
                Version = "card-native-default",
                Models = [],
                NativeDefault = new ReceiverNativeModelDefault { Provider = "openai", ModelId = "gpt-5-codex", ReasoningEffort = "high" }
            }
        });
        var inheritedCard = inherited.RuntimeCard;
        Assert(inheritedCard.ModelText == "openai · gpt-5-codex" + Loc.T("Member.0279")
            && inheritedCard.ReasoningBadgeText == Loc.F("Member.0285", Loc.F("Usage.0029", "high"))
            && !inheritedCard.ReasoningIsMissing,
            "a route inheriting the native default did not show the cached default model and effort");

        // Nothing configured: the empty state stays and nothing is invented.
        var none = Member();
        none.UpdateRouteModelSettings(RouteSettings(null, null, null, RouteModelSources.NativeDefault));
        var noneCard = none.RuntimeCard;
        Assert(!noneCard.HasModel && noneCard.ModelIsMissing && noneCard.ModelText == "—"
            && noneCard.ReasoningBadgeText == Loc.F("Member.0285", Loc.T("Usage.0051")) && noneCard.ReasoningIsMissing
            && noneCard.ModelToolTip == Loc.T("Usage.0051") && noneCard.ReasoningToolTip == Loc.T("Member.0286"),
            "a route without a configured model or effort invented one");

        // A reported runtime always wins; the configuration never leaks into a confirmed or a stale card.
        var confirmed = Member();
        confirmed.UpdateRouteModelSettings(RouteSettings("openai", "gpt-5-codex", "high", RouteModelSources.Override));
        var live = new MemberRuntimeCardViewModel(confirmed,
            new ChatRuntimeViewModel(Runtime(model: new RuntimeModel { Id = "live-model", Basis = ModelBasis.Effective }), true));
        Assert(live.ModelText == "live-model" && live.ModelToolTip == "live-model" && !live.ModelIsMissing
            && live.ReasoningBadgeText == Loc.F("Member.0285", "high") && !live.ReasoningIsMissing,
            "a reported runtime did not win over the route configuration");
        var stale = new MemberRuntimeCardViewModel(confirmed,
            new ChatRuntimeViewModel(Runtime(model: new RuntimeModel { Id = "stale-model", Basis = ModelBasis.Effective }), false));
        Assert(stale.ModelText == "stale-model" && stale.ShowStaleNotice && stale.QualityText == Loc.T("Chat.0073"),
            "a stale runtime was replaced by the route configuration or lost its stale notice");

        Console.WriteLine("PASS: the hover card shows the route's configured model and reasoning effort before the first reported runtime, marks them unconfirmed, and keeps a reported runtime authoritative");
    }

    /// <summary>
    /// A read that finishes after the shown branch moved must not overwrite the configuration of the session that is
    /// shown now (2026-12-18 review): the reader re-checks branch, connector and request serial when it applies.
    /// </summary>
    private static void CheckRouteReaderDropsSupersededRead()
    {
        var projectId = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var connector = Guid.NewGuid();
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var pending = new TaskCompletionSource<RouteModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, _) =>
            {
                if (method.Name != nameof(IAdminService.GetRouteModelSettingsAsync)) throw new NotSupportedException(method.Name);
                calls++;
                return calls == 1
                    ? pending.Task
                    : Task.FromResult(RouteSettings("openai", "branch-b-model", "high", RouteModelSources.Override));
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        var member = new MemberViewModel("读取器好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = membership,
            ParticipationConnectorId = connector
        };
        using var lifetime = new CancellationTokenSource();
        var reader = new MemberRouteModelReader(gateway, projectId, Dispatcher.CurrentDispatcher, lifetime.Token);

        reader.Refresh([member], branchA);
        reader.Refresh([member], branchB);
        PumpUntil(() => member.RouteModelSettings?.Effective.ModelId == "branch-b-model");

        var settled = false;
        _ = pending.Task.ContinueWith(_ => settled = true, TaskScheduler.Default);
        pending.SetResult(RouteSettings("openai", "branch-a-model", "low", RouteModelSources.Override));
        PumpUntil(() => settled);
        PumpUntil(() => false, 150);

        Assert(member.RouteModelSettings?.Effective.ModelId == "branch-b-model",
            $"a superseded read overwrote the current branch configuration ({member.RouteModelSettings?.Effective.ModelId})");
        Console.WriteLine("PASS: a route read that finishes after the branch moved is dropped instead of overwriting the current session");
    }

    /// <summary>
    /// Only members that still need the configuration fallback are read: a card with a receiver runtime never causes
    /// a model configuration request, so an ordinary runtime report cannot drag a group-wide read along.
    /// </summary>
    private static void CheckRouteReaderSkipsMembersWithRuntime()
    {
        var projectId = Guid.NewGuid();
        var connector = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, _) =>
            {
                if (method.Name != nameof(IAdminService.GetRouteModelSettingsAsync)) throw new NotSupportedException(method.Name);
                calls++;
                return Task.FromResult(RouteSettings("openai", "configured-model", "high", RouteModelSources.Override));
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        var withRuntime = new MemberViewModel("已有运行时", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = connector
        };
        withRuntime.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5),
            Runtime = Runtime()
        }, true, now));
        var withoutRuntime = new MemberViewModel("尚无运行时", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = connector
        };

        using var lifetime = new CancellationTokenSource();
        var reader = new MemberRouteModelReader(gateway, projectId, Dispatcher.CurrentDispatcher, lifetime.Token);

        // 首次一份快照仍可读：只有需要回退的成员发请求。
        reader.Refresh([withRuntime, withoutRuntime], branch);
        PumpUntil(() => withoutRuntime.RouteModelSettings is not null);
        Assert(calls == 1 && withRuntime.RouteModelSettings is null,
            $"the first snapshot read {calls} route configurations; only the member without a runtime may be read");

        // 普通刷新不重复读；强制刷新也只为需要回退的成员读。
        reader.Refresh([withRuntime, withoutRuntime], branch);
        PumpUntil(() => false, 150);
        Assert(calls == 1, $"an ordinary refresh re-read {calls - 1} route configurations");

        reader.Refresh([withRuntime, withoutRuntime], branch, force: true);
        PumpUntil(() => false, 200);
        Assert(calls == 2 && withRuntime.RouteModelSettings is null,
            $"a forced refresh read {calls} route configurations; a member with a runtime must never be read");
        Console.WriteLine("PASS: route configuration reads only cover members that still need the fallback");
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static RouteModelSettingsView RouteSettings(string? provider, string? modelId, string? effort, string source) => new()
    {
        ProjectId = Guid.NewGuid(),
        MembershipId = Guid.NewGuid(),
        AgentId = Guid.NewGuid(),
        Supported = true,
        Online = true,
        RouteRevision = 1,
        Effective = new RouteModelEffectiveSelection
        {
            Source = source,
            Provider = provider,
            ModelId = modelId,
            ReasoningEffort = effort
        }
    };

    private static void CheckCurrentStepBlock()
    {
        var inProgress = new MemberRuntimeCardViewModel(Member(), null, null, Plan(ReceiverWorkPlanStatuses.InProgress));
        Assert(inProgress.HasCurrentStep
            && inProgress.CurrentStepTitle == "实现悬浮卡当前 Step"
            && inProgress.CurrentStepMeta == "Step 1 of 1 · 进行中"
            && inProgress.AccessibleText.Contains("当前 Step 1 of 1 · 进行中，实现悬浮卡当前 Step", StringComparison.Ordinal),
            "the hover card did not put the actual in-progress step in the old task slot");

        var done = new MemberRuntimeCardViewModel(Member(), null, null, Plan(ReceiverWorkPlanStatuses.Completed));
        Assert(!done.HasCurrentStep, "an all-completed plan still claimed a current step");
        var noPlan = new MemberRuntimeCardViewModel(Member(), null);
        Assert(!noPlan.HasCurrentStep, "a card without a plan invented a current step");
        Console.WriteLine("PASS: hover card shows the confirmed in-progress Step only, and collapses when there is none");
    }

    private static WorkPlanViewModel Plan(string status)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new WorkOwner(Guid.NewGuid(), "固定悬浮卡好友", "固", Colors.CadetBlue, Colors.SteelBlue, null, IsCurrent: true);
        return new WorkPlanViewModel(owner, "fixed-session", new ReceiverWorkSnapshot
        {
            UpdatedAt = now,
            Files = [],
            Plan = [new ReceiverWorkPlanEntry { Id = "0", Text = "实现悬浮卡当前 Step", Status = status, StartedAt = now }],
            Steps = [],
            PlanUpdatedAt = now
        }, showOwner: false, now);
    }

    private static void CheckCacheRates()
    {
        var zero = Card(Usage(100, 20, 0, 7));
        Assert(zero.HasCacheHitBar && zero.CacheHitBarRatio == 0 && zero.CacheHitText == "0.0%",
            "a real 0% cache hit was hidden or read as unknown");
        var full = Card(Usage(100, 20, 100, 7));
        Assert(full.HasCacheHitBar && Math.Abs(full.CacheHitBarRatio - 1) < 0.0001 && full.CacheHitText == "100.0%",
            "a full cache hit did not draw 100%");
        var nearFull = Card(Usage(1000, 20, 999, 7));
        Assert(nearFull.HasCacheHitBar && nearFull.CacheHitText.Contains("99.9", StringComparison.Ordinal) && nearFull.CacheHitBarRatio < 1,
            "a partial cache hit rounded up to 100%");
        var zeroInput = Card(Usage(0, 20, 0, 7));
        Assert(!zeroInput.HasCacheHitBar && zeroInput.CacheHitText == "无法计算",
            "zero input drew a 0% cache-hit bar");
        var missing = Card(null);
        Assert(!missing.HasCacheHitBar && missing.CacheHitText == "未提供",
            "missing session usage drew a cache-hit bar or read as 0%");
        var unsupported = Card(Usage(100, 20, 40, 7) with { Coverage = "unsupported" });
        Assert(!unsupported.HasCacheHitBar && unsupported.CacheHitText == "不提供",
            "an unsupported cache report drew a bar or a number");
        var fallback = new MemberRuntimeCardViewModel(Member(), new ChatRuntimeViewModel(Runtime() with
        {
            SessionUsage = null, Usage = Usage(100, 20, 70, 0)
        }, true));
        Assert(fallback.HasCacheHitBar && fallback.CacheHitText == "70.0%" && fallback.CacheHitLabel == "这一轮缓存命中"
            && fallback.CacheHitAccessibleText.StartsWith("这一轮", StringComparison.Ordinal)
            && fallback.CacheHitBarAccessibleText.StartsWith("这一轮", StringComparison.Ordinal),
            "the shared runtime card lost the latest-turn fallback scope");
    }

    private static void CheckEmptyAndUnknown()
    {
        var member = new MemberViewModel("空状态好友", "", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var card = new MemberRuntimeCardViewModel(member, null);
        Assert(card.ModelText == "—" && card.CacheHitText == "—" && card.ContextValue == "—"
            && card.SessionTokensValue == "—" && card.SessionCostValue == "—",
            "an empty member invented a model, cache, context, token or cost value");
        Assert(card.FreshnessText == "尚未上报" && card.AccessibleText.Contains("模型未提供", StringComparison.Ordinal)
            && !card.AccessibleText.Contains("0%", StringComparison.Ordinal),
            "an empty member lost its missing-state wording or claimed 0%");
        Assert(card.IsDemo && card.QualityText == "演示", "a demo member was not marked as demo data");
        Assert(card.ReasoningBadgeText == "思考级别 · 未提供" && card.ReasoningIsMissing
            && card.AccessibleText.Contains("思考级别 未提供", StringComparison.Ordinal),
            "an empty member invented an effort or lost its missing wording");

        // 2026-11-08: a reporting receiver without an explicit effort runs on the Harness's native default → "默认" (no invented level).
        Assert(Effort(null).ReasoningBadgeText == "思考级别 · 默认" && Effort(null).ReasoningIsMissing,
            "a runtime without reasoning invented an effort instead of 默认");
        Assert(Effort(new RuntimeReasoning { Basis = ReasoningBasis.Unknown }) is { ReasoningBadgeText: "思考级别 · 默认", ReasoningIsMissing: true },
            "an unknown effort without a value read as a level instead of 默认");
        Assert(Effort(new RuntimeReasoning { Basis = ReasoningBasis.Unsupported }) is { ReasoningBadgeText: "思考级别 · 不提供", ReasoningIsMissing: true },
            "an unsupported effort was not marked 不提供");
        Assert(Effort(new RuntimeReasoning { EffortRaw = "medium", Basis = ReasoningBasis.Configured }) is { ReasoningBadgeText: "思考级别 · medium", ReasoningIsMissing: false } configuredEffort
            && !configuredEffort.HoverStatusLine.Contains("（配置）", StringComparison.Ordinal),
            "configured effort should omit （配置） on hover card");
        Assert(Effort(new RuntimeReasoning { EffortRaw = "low", Basis = ReasoningBasis.Unknown }).ReasoningBadgeText == "思考级别 · low（未确认）",
            "an unconfirmed effort read as confirmed");

        var known = Card(Usage(100, 20, 40, 7), context: true);
        Assert(known.ContextValue.Contains("41k", StringComparison.Ordinal) && known.ContextValue.Contains("41%", StringComparison.Ordinal)
            && known.SessionTokensValue.Contains("输入", StringComparison.Ordinal) && known.SessionTokensValue.Contains("输出", StringComparison.Ordinal),
            "reported context / session tokens were not shown on the shared card");
        Assert(known.AccessibleText.Contains("缓存命中 40.0%", StringComparison.Ordinal),
            "the merged accessible sentence lost the cache-hit value");
    }

    private static void CheckModelAndStale()
    {
        var member = Member();
        var longModel = new MemberRuntimeCardViewModel(member,
            new ChatRuntimeViewModel(Runtime(model: new RuntimeModel { Id = "claude-sonnet-4-5-20250929", Basis = ModelBasis.Effective }), true));
        Assert(longModel.ModelText == "claude-sonnet-4-5-20250929"
            && longModel.ModelToolTip.Contains("claude-sonnet-4-5-20250929", StringComparison.Ordinal),
            "a long model name was shortened on the card or lost the full accessible name");
        Assert(!longModel.ModelIsMissing, "a reported model read as missing");
        Assert(longModel.ReasoningBadgeText == "思考级别 · high" && !longModel.ReasoningIsMissing
            && longModel.AccessibleText.Contains("思考级别 high", StringComparison.Ordinal),
            "a reported effort was not labelled 思考级别 on the card or in its accessible sentence");

        var configured = new MemberRuntimeCardViewModel(member,
            new ChatRuntimeViewModel(Runtime(model: new RuntimeModel { Id = "claude-opus-4-20261101", Basis = ModelBasis.Configured }), true));
        Assert(configured.ModelText == "claude-opus-4-20261101"
            && !configured.HoverStatusLine.Contains("（配置）", StringComparison.Ordinal)
            && configured.HoverStatusLine.Contains("claude-opus-4-20261101", StringComparison.Ordinal)
            && configured.ModelToolTip.StartsWith("配置为 ", StringComparison.Ordinal),
            "configured model should omit （配置） on hover card while keeping basis in tooltip");

        var stale = new MemberRuntimeCardViewModel(member,
            new ChatRuntimeViewModel(Runtime(observedAt: DateTimeOffset.UtcNow.AddMinutes(-5)), false));
        Assert(stale.ShowStaleNotice && stale.QualityText == "上次" && stale.NumbersOpacity < 1
            && stale.FreshnessText.StartsWith("数据可能已过期", StringComparison.Ordinal)
            && stale.FreshnessText.Contains("上次更新于", StringComparison.Ordinal),
            "a stale report still looked live or lost its footer explanation");
    }

    private static void CheckThroughput()
    {
        var sample = new ReceiverOutputThroughput
        {
            SampleId = "turn-1",
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.MainLoopOutput,
            OutputTokens = Counter(1200),
            ElapsedMs = Counter(4000)
        };

        var wall = new ChatRuntimeViewModel(Runtime(throughput: sample), true);
        Assert(wall.ThroughputValueText == "300 tok/s", "1200 tokens / 4000 ms did not read 300 tok/s");
        Assert(wall.ThroughputBasisText == "整轮平均" && wall.ThroughputDetail.Contains("最近完成的一轮", StringComparison.Ordinal)
            && wall.ThroughputDetail.Contains("不是纯生成速度", StringComparison.Ordinal),
            "a turn_wall sample lost its scope or claimed pure generation");

        var checkpoint = new ChatRuntimeViewModel(Runtime(throughput: sample with
        {
            TimingBasis = ReceiverTimingBases.TurnElapsed
        }) with { Turn = null }, true);
        Assert(checkpoint.ThroughputValueText == "300 tok/s"
            && checkpoint.ThroughputBasisText == "本轮采样平均"
            && checkpoint.ThroughputScopeText == "本轮截至最近用量快照"
            && checkpoint.ThroughputDetail.Contains("命令完成后刷新", StringComparison.Ordinal)
            && checkpoint.ThroughputDetail.Contains("用量更新可能滞后", StringComparison.Ordinal)
            && checkpoint.ThroughputDetail.Contains("不是纯生成速度", StringComparison.Ordinal)
            && !checkpoint.ThroughputDetail.Contains("最近完成的一轮", StringComparison.Ordinal),
            "an active-turn checkpoint was hidden or claimed a completed turn or command speed");

        var api = new ChatRuntimeViewModel(Runtime(throughput: sample with
        {
            TimingBasis = ReceiverTimingBases.ApiElapsed,
            TokenBasis = ReceiverTokenBases.MainLoopOutput
        }), true);
        Assert(api.ThroughputBasisText == "API 平均" && api.ThroughputDetail.Contains("不是纯解码速度", StringComparison.Ordinal),
            "an api_elapsed sample was labelled as pure decode or lost its note");

        var decode = new ChatRuntimeViewModel(Runtime(throughput: sample with { TimingBasis = ReceiverTimingBases.Decode }), true);
        Assert(decode.ThroughputBasisText == "纯解码", "a decode sample lost its basis label");

        var call = new ChatRuntimeViewModel(Runtime(throughput: sample with
        {
            TimingBasis = ReceiverTimingBases.Decode,
            Scope = ReceiverThroughputScopes.Call
        }) with { Turn = null }, true);
        Assert(call.ThroughputBasisText == "纯解码"
            && call.ThroughputScopeText == "最近一次模型调用"
            && call.ThroughputDetail.Contains("最近一次模型调用", StringComparison.Ordinal)
            && !call.ThroughputDetail.Contains("最近完成的一轮", StringComparison.Ordinal),
            "a per-model-call decode sample was labelled as a turn or hidden while the turn is active");

        var zero = new ChatRuntimeViewModel(Runtime(throughput: sample with { OutputTokens = Counter(0) }), true);
        Assert(zero.ThroughputValueText == "0 tok/s", "a real zero output count was hidden instead of reading 0 tok/s");

        var zeroElapsed = new ChatRuntimeViewModel(Runtime(throughput: sample with { ElapsedMs = Counter(0) }), true);
        Assert(zeroElapsed.ThroughputValueText == "无法计算", "a zero denominator produced a number");

        var estimated = new ChatRuntimeViewModel(Runtime(throughput: sample with
        {
            ElapsedMs = new CounterValue { Value = 4000, Quality = MetricQuality.Estimated, Source = "receiver.turn_wall" }
        }), true);
        Assert(estimated.ThroughputValueText == "约 300 tok/s", "an estimated sample did not keep the approximate marker");

        var unsupported = new ChatRuntimeViewModel(Runtime(throughput: sample with
        {
            OutputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
            ElapsedMs = new CounterValue { Quality = MetricQuality.Unsupported }
        }), true);
        Assert(unsupported.ThroughputValueText == "不提供" && !unsupported.ThroughputValueText.Contains('0'),
            "an unsupported sample read as 0");

        var missing = new ChatRuntimeViewModel(Runtime(), true);
        Assert(missing.ThroughputValueText == "未提供" && missing.ThroughputLine == "输出吞吐 未提供",
            "a missing sample read as 0 or a number");
    }

    private static MemberRuntimeCardViewModel Card(ReceiverRuntimeUsage? sessionUsage, bool context = false, bool isLive = true) =>
        new(Member(), new ChatRuntimeViewModel(Runtime(sessionUsage: sessionUsage, context: context), isLive));

    private static MemberRuntimeCardViewModel Effort(RuntimeReasoning? reasoning) =>
        new(Member(), new ChatRuntimeViewModel(Runtime() with { Reasoning = reasoning }, true));

    private static MemberViewModel Member() =>
        new("固定悬浮卡好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };

    private static ReceiverRuntime Runtime(
        ReceiverRuntimeUsage? sessionUsage = null,
        bool context = false,
        RuntimeModel? model = null,
        DateTimeOffset? observedAt = null,
        ReceiverOutputThroughput? throughput = null) => new()
    {
        ObservedAt = observedAt ?? DateTimeOffset.UtcNow.AddMinutes(-2),
        Model = model,
        Reasoning = new RuntimeReasoning { EffortRaw = "high", Basis = ReasoningBasis.Effective },
        SessionUsage = sessionUsage,
        Usage = sessionUsage,
        OutputThroughput = throughput,
        Context = context
            ? new ReceiverRuntimeContext
            {
                UsedTokens = Counter(41_000), WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                Basis = ContextBasis.ExactWindow
            }
            : null
    };

    private static ReceiverRuntimeUsage Usage(long input, long output, long read, long write) => new()
    {
        Coverage = "self",
        InputTokens = Counter(input),
        OutputTokens = Counter(output),
        CachedInputTokens = Counter(read),
        CacheWriteInputTokens = Counter(write),
        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
    };

    private static CounterValue Counter(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.test" };

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
