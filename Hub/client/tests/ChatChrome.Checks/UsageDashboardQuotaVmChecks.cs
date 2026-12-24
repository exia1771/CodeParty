using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class UsageDashboardQuotaVmChecks
{
    public static void Run()
    {
        var now = new DateTimeOffset(2026, 12, 24, 11, 16, 0, TimeSpan.Zero); // 19:16 +08:00
        CheckMergingKpisFiltersAndSorting(now);
        CheckLegacyQuotaNullPreservesSnapshots(now);
        CheckTabLoadingIsolationAndLateResponses(now);
        CheckReviewEdgeCases(now);
    }

    private static void CheckMergingKpisFiltersAndSorting(DateTimeOffset now)
    {
        var hub = new QuotaTestHub(now);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamAId)
        {
            QuotaClock = () => now
        };

        Pump(vm.LoadInitialAsync());
        // Overview loaded; configure non-default overview filters to verify isolation later.
        vm.TimePreset = UsageDashboardTimePreset.Last7Days;
        vm.IncludeArchived = true;
        vm.SelectedDisplayCurrency = "USD";
        Drain();

        // Switch to Quotas tab -> loads Team A quotas without touching Overview filters.
        vm.IsQuotasTab = true;
        WaitFor(() => !vm.IsQuotasLoading && vm.QuotaCards.Count == 5,
            () => $"quota tab initial load (loading={vm.IsQuotasLoading}, cards={vm.QuotaCards.Count}, err={vm.QuotaError}, unsupported={vm.IsQuotaUnsupported})");
        Drain();

        Assert(vm.IsQuotasTab && !vm.HasActiveFilterSummary && !vm.ShowTurnErrorBanner && !vm.ShowTurnEmptyBanner,
            "Quotas tab must isolate active filter summary and turn banners from Overview");

        // Directory: 8 active non-revoked non-archived connectors (7 reported + 1 unreported of FriendA's 2nd connector).
        // Revoked connector & Archived friend's connector must be excluded from both total and unreported.
        Assert(vm.QuotaReportedKpi.PrimaryText == "7" && vm.QuotaReportedKpi.UnitText == "/ 8",
            $"Expected reported KPI 7 / 8, got {vm.QuotaReportedKpi.PrimaryText} {vm.QuotaReportedKpi.UnitText}");
        Assert(vm.UnreportedQuotaConnectors.Count == 1
            && vm.UnreportedQuotaConnectors[0].ConnectorId == hub.ConnFriendAUnreported
            && vm.UnreportedQuotaConnectors[0].Friend.AgentId == hub.FriendAId
            && vm.UnreportedQuotaConnectors[0].DisplayTag == "API Key",
            "Unreported diff must identify FriendA's second connector while excluding revoked and archived connectors");
        Assert(vm.ShowUnreportedSection, "Unreported section should be visible by default on All filter");

        // Attention KPI counts meters: MiniMax 5h (exhausted) + Claude 5h (crit) + Claude Opus (low) = 3.
        // Offline+stale Antigravity (even with 5% meter) and refresh-error Antigravity (even with 5% meter) MUST be excluded!
        Assert(vm.QuotaAttentionKpi.PrimaryText == "3" && vm.QuotaAttentionKpi.IsDanger,
            $"Expected Attention KPI = 3 (danger), got {vm.QuotaAttentionKpi.PrimaryText}");

        // 24h Reset KPI counts active meters resetting within 24h: MiniMax 5h (48m) + Claude 5h (1h32m) + Codex 5h (2h14m) = 3.
        // Refresh-error Antigravity 5h (2h54m) and offline Antigravity MUST be excluded.
        Assert(vm.QuotaReset24hKpi.PrimaryText == "3",
            $"Expected 24h Reset KPI = 3, got {vm.QuotaReset24hKpi.PrimaryText}");

        // Issues KPI counts deduplicated connectors: ConnOfflineStale (offline + stale + reset-passed -> 1) + ConnError (refresh error -> 1) = 2.
        Assert(vm.QuotaIssuesKpi.PrimaryText == "2" && vm.QuotaIssuesKpi.IsWarning,
            $"Expected Issues KPI = 2 (deduplicated per connector), got {vm.QuotaIssuesKpi.PrimaryText}");

        // Verify default Urgency order: MiniMax (exhausted 0%) -> Claude (crit 8%) -> Error Antigravity (500) -> Codex/DeepSeek (100) -> Offline Antigravity (10) -> Unlimited MiniMax (-50).
        Assert(vm.QuotaCards[0].Sources[0].ConnectorId == hub.ConnMiniMaxActive, "Exhausted friend's card must sort first");
        Assert(vm.QuotaCards[1].Sources[0].ConnectorId == hub.ConnClaudeActive, "Critical friend's card must sort second");
        Assert(vm.QuotaCards[2].Sources[0].ConnectorId == hub.ConnAgyError, "Refresh-error friend's card must sort above healthy cards");
        var miniMax = vm.QuotaCards[0].Sources.Single(source => source.ConnectorId == hub.ConnMiniMaxUnlimited);
        Assert(!miniMax.HasMeters && miniMax.EmptyText == Loc.T("Usage.Quota.EmptyMeters"),
            "An empty source must remain visible under its friend");

        // Verify no-limit balances/credits have HasRatio == false and neutral level, while unknown remaining shows Unknown.
        var owner = vm.QuotaCards.Single(card => card.Friend.AgentId == hub.FriendCId);
        Assert(owner.Friend.Name == "龙娘" && owner.Sources.Count == 2, "Both reported receivers must share one original friend card");
        var deepSeek = owner.Sources.Single(source => source.ConnectorId == hub.ConnDeepSeek);
        Assert(deepSeek.Meters.Count == 2 && deepSeek.Meters.All(m => !m.HasRatio && !m.IsUrgentRow),
            "DeepSeek balances without limit must not render ratio bar or auto-flag urgency");
        var codex = owner.Sources.Single(source => source.ConnectorId == hub.ConnCodex);
        var credits = codex.Meters.Single(m => m.Id == "credits");
        Assert(!credits.HasRatio,
            "Codex credits without limit must have HasRatio == false");
        var fiveHour = codex.Meters.Single(m => m.Id == "five_hour");
        Assert(fiveHour.ValueText == Loc.F("Member.0372", "87")
            && credits.ValueText == "420 " + Loc.T("Member.0375")
            && deepSeek.Meters[0].ValueText == "CNY 13",
            "Quota percentages, credits and balances must display whole numbers");
        Assert(fiveHour.Ratio is > 0.866 and < 0.867, "Display rounding must preserve the quota bar ratio");
        var agyErr = vm.QuotaCards.SelectMany(card => card.Sources).Single(source => source.ConnectorId == hub.ConnAgyError);
        Assert(agyErr.StatusBadges.Any(b => b.Text.Contains(Loc.T("Member.0380"), StringComparison.Ordinal)),
            "Refresh-failed card header must include localized error reason badge");
        Assert(agyErr.Meters.Single(m => m.Id == "claude_gpt_5h").IsUnknown,
            "Null remaining meter must be marked IsUnknown");

        // KPI quick filter affects list ONLY, never KPI totals; clicking again resets to All.
        vm.SelectQuotaQuickFilterCommand.Execute(UsageQuotaQuickFilter.Attention);
        Assert(vm.QuotaCards.Count == 2 && !vm.ShowUnreportedSection, "Attention quick filter should show only 2 urgent cards and hide unreported");
        Assert(vm.QuotaReportedKpi.PrimaryText == "7" && vm.QuotaIssuesKpi.PrimaryText == "2",
            "KPI quick filter must not change KPI summary totals");
        vm.SelectQuotaQuickFilterCommand.Execute(UsageQuotaQuickFilter.Attention);
        Assert(vm.SelectedQuotaQuickFilter == UsageQuotaQuickFilter.All && vm.QuotaCards.Count == 5,
            "Re-clicking active KPI quick filter must clear back to All");

        // Harness & search filters affect BOTH KPI totals and list.
        vm.SelectedQuotaHarness = vm.QuotaHarnessOptions.First(o => o.HarnessName == "Antigravity");
        Assert(vm.QuotaCards.Count == 2 && vm.QuotaReportedKpi.PrimaryText == "2" && vm.QuotaReportedKpi.UnitText == "/ 2",
            "Harness filter must update both KPI totals and card list");
        Assert(vm.HasActiveFilterSummary && vm.ActiveFilterSummaryText.Contains("Antigravity", StringComparison.Ordinal),
            "Shared ActiveFilterSummaryText must reflect active Quota harness filter");

        // Collapse preservation across sort/filter + ToggleAll.
        vm.ResetQuotaFilters();
        vm.ToggleQuotaCardCommand.Execute(hub.FriendAId);
        Assert(vm.QuotaCards.Single(c => c.Friend.AgentId == hub.FriendAId).IsCollapsed, "Single card collapse toggle failed");
        vm.SelectedQuotaSortOption = vm.QuotaSortOptions.First(o => o.Value == UsageQuotaSortOption.Name);
        Assert(vm.QuotaCards.Single(c => c.Friend.AgentId == hub.FriendAId).IsCollapsed, "Collapse state must survive re-sorting");
        vm.ToggleAllQuotaCardsCommand.Execute(null);
        Assert(vm.AreAllQuotaCardsCollapsed && vm.QuotaCards.All(c => c.IsCollapsed), "ToggleAll should collapse all");
        vm.ToggleAllQuotaCardsCommand.Execute(null);
        Assert(!vm.AreAllQuotaCardsCollapsed && vm.QuotaCards.All(c => !c.IsCollapsed), "Second ToggleAll should expand all");

        // Search + ResetFiltersAsync on Quotas must NOT reset Overview's filters.
        vm.QuotaSearchText = "CNY";
        Assert(vm.QuotaCards.Count == 1 && vm.QuotaCards[0].Sources.Single().ConnectorId == hub.ConnDeepSeek, "Search by currency failed");
        vm.QuotaSearchText = "龙娘";
        Assert(vm.QuotaCards.Count == 1 && vm.QuotaCards[0].Sources.Count == 2, "Search by friend name must include both reported receivers");
        Pump(vm.ResetFiltersAsync());
        Assert(vm.QuotaSearchText == string.Empty && vm.QuotaCards.Count == 5, "ResetFiltersAsync on Quotas must reset Quota filters");

        vm.ActiveTab = UsageDashboardViewTab.Overview;
        Assert(vm.TimePreset == UsageDashboardTimePreset.Last7Days
            && vm.IncludeArchived
            && vm.SelectedDisplayCurrency == "USD",
            "Switching back to Overview must preserve original Overview filters");
    }

    private static void CheckLegacyQuotaNullPreservesSnapshots(DateTimeOffset now)
    {
        var hub = new QuotaTestHub(now);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamAId)
        {
            QuotaClock = () => now
        };
        Pump(vm.LoadInitialAsync());
        vm.IsQuotasTab = true;
        WaitFor(() => !vm.IsQuotasLoading && vm.QuotaCards.Count == 5, () => "initial quota load before legacy fallback");

        // Simulate restricted/legacy response returning Quota == null on all agents for same team & generation.
        hub.ForceNullQuota = true;
        Pump(vm.RefreshQuotasAsync());

        Assert(vm.IsQuotaUnsupported, "All-null AgentAdminView.Quota must set IsQuotaUnsupported");
        Assert(vm.QuotaCards.Count == 5 && vm.QuotaCards.Sum(card => card.Sources.Count) == 7,
            "RQ-C1 §4: null Quota must preserve already-displayed snapshots and their owners");
        Assert(vm.UnreportedQuotaConnectors.Count == 1, "Null Quota must not reclassify active connectors as newly unreported");

        // Fresh VM against meta advertising ReceiverQuotas = false.
        var legacyVm = new UsageDashboardViewModel(hub.LegacyMetaGateway, () => hub.TeamAId)
        {
            QuotaClock = () => now
        };
        Pump(legacyVm.LoadInitialAsync());
        legacyVm.IsQuotasTab = true;
        WaitFor(() => !legacyVm.IsQuotasLoading && legacyVm.IsQuotaUnsupported, () => "legacy meta unsupported detection");
        Assert(legacyVm.QuotaCards.Count == 0 && legacyVm.UnreportedQuotaConnectors.Count == 0 && !legacyVm.HasQuotaError,
            "Legacy meta must show unsupported state cleanly with zero cards and zero unreported");
    }

    private static void CheckTabLoadingIsolationAndLateResponses(DateTimeOffset now)
    {
        var hub = new QuotaTestHub(now);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamAId)
        {
            QuotaClock = () => now
        };
        Pump(vm.LoadInitialAsync());
        vm.IsQuotasTab = true;
        WaitFor(() => !vm.IsQuotasLoading && vm.QuotaCards.Count == 5, () => "prime quotas tab");

        // 1. In-flight Overview request must NOT lock RefreshCommand when user switches to Quotas.
        vm.ActiveTab = UsageDashboardViewTab.Overview;
        var slowOverviewTcs = new TaskCompletionSource<UsageDashboardView>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.UsageQueryOverride = _ => slowOverviewTcs.Task;
        var overviewTask = vm.RefreshAsync();
        Drain();
        Assert(vm.IsLoading && vm.IsAnyLoading && !vm.RefreshCommand.CanExecute(null),
            "Overview refresh should mark Overview loading");

        vm.IsQuotasTab = true;
        Assert(vm.IsLoading && !vm.IsQuotasLoading && !vm.IsAnyLoading && vm.RefreshCommand.CanExecute(null),
            "Switching to Quotas while Overview is loading must NOT lock Quotas RefreshCommand");

        hub.UsageQueryOverride = null;
        slowOverviewTcs.SetResult(hub.MakeEmptyUsageView(hub.TeamAId));
        Pump(overviewTask);

        // 2. In-flight Quotas request must NOT lock Overview RefreshCommand when switching back.
        var slowQuotaTcs = new TaskCompletionSource<AgentsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.AgentsQueryOverride = _ => slowQuotaTcs.Task;
        var quotaTask = vm.RefreshAsync();
        Drain();
        Assert(vm.IsQuotasLoading && vm.IsAnyLoading && !vm.RefreshCommand.CanExecute(null),
            "Quotas refresh should mark Quotas loading");

        vm.ActiveTab = UsageDashboardViewTab.Overview;
        Assert(vm.IsQuotasLoading && !vm.IsLoading && !vm.IsAnyLoading && vm.RefreshCommand.CanExecute(null),
            "Switching to Overview while Quotas is loading must NOT lock Overview RefreshCommand");

        hub.AgentsQueryOverride = null;
        slowQuotaTcs.SetResult(hub.BuildAgentsResult(hub.TeamAId));
        Pump(quotaTask);

        // 3. Late response from Team A after switching to Team B must NOT overwrite Team B's cards.
        vm.IsQuotasTab = true;
        var lateTeamATcs = new TaskCompletionSource<AgentsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.AgentsQueryOverride = tid => tid == hub.TeamAId
            ? lateTeamATcs.Task
            : Task.FromResult(hub.BuildAgentsResult(tid));
        var staleTeamATask = vm.RefreshQuotasAsync();
        Drain();

        vm.SelectedTeam = vm.Teams.First(t => t.TeamId == hub.TeamBId);
        WaitFor(() => !vm.IsQuotasLoading && vm.QuotaCards.Count == 1 && vm.QuotaCards[0].Sources.Single().ConnectorId == hub.ConnTeamB,
            () => "Team B quota load");

        // Now resolve stale Team A response late.
        lateTeamATcs.SetResult(hub.BuildAgentsResult(hub.TeamAId));
        Pump(staleTeamATask);
        Drain();

        Assert(vm.SelectedTeam?.TeamId == hub.TeamBId
            && vm.QuotaCards.Count == 1
            && vm.QuotaCards[0].Sources.Single().ConnectorId == hub.ConnTeamB,
            "Late quota response from Team A must not overwrite Team B");
    }

    private static void CheckReviewEdgeCases(DateTimeOffset now)
    {
        var teamId = Guid.Parse("eeeeeeee-1111-1111-1111-111111111111");
        var friendId = Guid.Parse("eeee0001-1111-1111-1111-111111111111");
        var connKeep = Guid.Parse("eeee1001-0000-0000-0000-000000000001");
        var connRevoke = Guid.Parse("eeee1002-0000-0000-0000-000000000002");

        // Case 1: All agents return Quota == null while directory revokes connRevoke (and then revokes connKeep too).
        var forceNullQuota = false;
        var revokeFirst = false;
        var revokeSecond = false;

        var queries = SearchChecksProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name));
        var commands = SearchChecksProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name));
        var events = SearchChecksProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name));

        ReceiverQuotaSourceView MakeSimpleSource(Guid cid, string harness, bool live, IReadOnlyList<ReceiverQuotaMeter> meters) => new()
        {
            ConnectorId = cid,
            HarnessName = harness,
            Live = live,
            ReceivedAt = now.AddMinutes(-1),
            Snapshot = new ReceiverQuotaSnapshot
            {
                ObservedAt = now.AddMinutes(-1),
                StaleAfterSeconds = 900,
                Meters = meters
            }
        };

        var revokeAdmin = SearchChecksProxy.Make<IAdminService>((method, _) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams = [new TeamView { TeamId = teamId, Name = "Edge Team", CreatedAt = now.AddDays(-1) }]
            }),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
            {
                Agents =
                [
                    new AgentAdminView
                    {
                        AgentId = friendId,
                        TeamId = teamId,
                        Name = "Edge Friend",
                        Role = "dev",
                        Responsibilities = string.Empty,
                        Permissions = [],
                        Archived = false,
                        Version = 1,
                        Quota = forceNullQuota ? null : new AgentQuotaView
                        {
                            Sources =
                            [
                                MakeSimpleSource(connRevoke, "Codex", true,
                                [
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "five_hour", Label = "5 小时", Kind = ReceiverQuotaKinds.Window,
                                        Unit = ReceiverQuotaUnits.Percent, Remaining = "50", Quality = ReceiverQuotaQualities.Reported
                                    }
                                ]),
                                MakeSimpleSource(connKeep, "Claude Code", true,
                                [
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "five_hour", Label = "5 小时", Kind = ReceiverQuotaKinds.Window,
                                        Unit = ReceiverQuotaUnits.Percent, Remaining = "60", Quality = ReceiverQuotaQualities.Reported
                                    }
                                ])
                            ]
                        }
                    }
                ]
            }),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult
            {
                Connectors =
                [
                    new ConnectorView
                    {
                        ConnectorId = connRevoke, AgentId = friendId, EntryType = "receiver",
                        ProjectAllowlist = [], Capabilities = [], HarnessName = "Codex",
                        RevokedAt = revokeFirst ? now : null
                    },
                    new ConnectorView
                    {
                        ConnectorId = connKeep, AgentId = friendId, EntryType = "receiver",
                        ProjectAllowlist = [], Capabilities = [], HarnessName = "Claude Code",
                        RevokedAt = revokeSecond ? now : null
                    }
                ]
            }),
            _ => throw new NotSupportedException(method.Name)
        });

        var vm1 = new UsageDashboardViewModel(new ServiceGateway(queries, commands, revokeAdmin, events), () => teamId)
        {
            QuotaClock = () => now,
            IsQuotasTab = true
        };
        Pump(vm1.LoadInitialAsync());
        Assert(vm1.QuotaCards.Count == 1 && vm1.QuotaCards[0].Sources.Count == 2, "Edge Case 1 requires one friend with two sources");

        forceNullQuota = true;
        revokeFirst = true;
        Pump(vm1.RefreshQuotasAsync());
        Assert(vm1.IsQuotaUnsupported && vm1.QuotaCards.Count == 1 && vm1.QuotaCards[0].Sources.Single().ConnectorId == connKeep,
            "All-null Quota with fresh directory must drop revoked connector while keeping still-active snapshot");

        revokeSecond = true;
        Pump(vm1.RefreshQuotasAsync());
        Assert(vm1.IsQuotaUnsupported && vm1.QuotaCards.Count == 0,
            "All-null Quota with all connectors revoked in directory must leave 0 cards");

        // Case 2: Fresh snapshot ObservedAt (-1m), two meters with stale per-meter ObservedAt (-20m / -25m > 15m).
        var connPerMeterStale = Guid.Parse("eeee2001-0000-0000-0000-000000000001");
        var staleAdmin = SearchChecksProxy.Make<IAdminService>((method, _) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams = [new TeamView { TeamId = teamId, Name = "Stale Team", CreatedAt = now.AddDays(-1) }]
            }),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
            {
                Agents =
                [
                    new AgentAdminView
                    {
                        AgentId = friendId, TeamId = teamId, Name = "Stale Friend",
                        Role = "dev", Responsibilities = string.Empty, Permissions = [], Archived = false, Version = 1,
                        Quota = new AgentQuotaView
                        {
                            Sources =
                            [
                                MakeSimpleSource(connPerMeterStale, "Codex", true,
                                [
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "five_hour", Label = "5 小时", Kind = ReceiverQuotaKinds.Window,
                                        Unit = ReceiverQuotaUnits.Percent, Remaining = "5",
                                        ObservedAt = now.AddMinutes(-20), Quality = ReceiverQuotaQualities.Reported
                                    },
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "weekly", Label = "本周", Kind = ReceiverQuotaKinds.Period,
                                        Unit = ReceiverQuotaUnits.Percent, Remaining = "8",
                                        ObservedAt = now.AddMinutes(-25), Quality = ReceiverQuotaQualities.Reported
                                    }
                                ])
                            ]
                        }
                    }
                ]
            }),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult
            {
                Connectors =
                [
                    new ConnectorView
                    {
                        ConnectorId = connPerMeterStale, AgentId = friendId, EntryType = "receiver",
                        ProjectAllowlist = [], Capabilities = [], HarnessName = "Codex"
                    }
                ]
            }),
            _ => throw new NotSupportedException(method.Name)
        });

        var vm2 = new UsageDashboardViewModel(new ServiceGateway(queries, commands, staleAdmin, events), () => teamId)
        {
            QuotaClock = () => now,
            IsQuotasTab = true
        };
        Pump(vm2.LoadInitialAsync());
        Assert(vm2.QuotaCards.Count == 1 && vm2.QuotaCards[0].Sources.Single().Meters.All(m => m.IsInactive),
            "Per-meter stale ObservedAt must mark rows inactive");
        Assert(vm2.QuotaAttentionKpi.PrimaryText == "0",
            "Per-meter stale rows must not count in Attention KPI");
        Assert(vm2.QuotaIssuesKpi.PrimaryText == "1",
            $"Per-meter stale receiver must count once in Issues KPI, got {vm2.QuotaIssuesKpi.PrimaryText}");

        // Case 3: Single offline receiver with empty Meters -> share bar must sum to 1 (Issues=1, Empty=0), never 2.
        var connOfflineEmpty = Guid.Parse("eeee3001-0000-0000-0000-000000000001");
        var offlineEmptyAdmin = SearchChecksProxy.Make<IAdminService>((method, _) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams = [new TeamView { TeamId = teamId, Name = "Empty Offline Team", CreatedAt = now.AddDays(-1) }]
            }),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
            {
                Agents =
                [
                    new AgentAdminView
                    {
                        AgentId = friendId, TeamId = teamId, Name = "Offline Friend",
                        Role = "dev", Responsibilities = string.Empty, Permissions = [], Archived = false, Version = 1,
                        Quota = new AgentQuotaView
                        {
                            Sources = [MakeSimpleSource(connOfflineEmpty, "MiniMax Code", false, [])]
                        }
                    }
                ]
            }),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult
            {
                Connectors =
                [
                    new ConnectorView
                    {
                        ConnectorId = connOfflineEmpty, AgentId = friendId, EntryType = "receiver",
                        ProjectAllowlist = [], Capabilities = [], HarnessName = "MiniMax Code"
                    }
                ]
            }),
            _ => throw new NotSupportedException(method.Name)
        });

        var vm3 = new UsageDashboardViewModel(new ServiceGateway(queries, commands, offlineEmptyAdmin, events), () => teamId)
        {
            QuotaClock = () => now,
            IsQuotasTab = true
        };
        Pump(vm3.LoadInitialAsync());
        var rep = vm3.QuotaReportedKpi;
        var shareSum = rep.OkBarWidth.Value + rep.IssueBarWidth.Value + rep.EmptyBarWidth.Value + rep.RemainingBarWidth.Value;
        Assert(rep.PrimaryText == "1" && rep.UnitText == "/ 1"
            && rep.OkBarWidth.Value == 0 && rep.IssueBarWidth.Value == 1
            && rep.EmptyBarWidth.Value == 0 && rep.RemainingBarWidth.Value == 0
            && Math.Abs(shareSum - 1d) < 0.0001,
            $"Offline empty-meters receiver must occupy exactly 1 share-bar segment (Issues=1, Empty=0), got sum={shareSum}");
    }

    private sealed class QuotaTestHub
    {
        private readonly DateTimeOffset now;

        public Guid TeamAId { get; } = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
        public Guid TeamBId { get; } = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");

        public Guid FriendAId { get; } = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Guid FriendBId { get; } = Guid.Parse("22222222-2222-2222-2222-222222222222");
        public Guid FriendCId { get; } = Guid.Parse("33333333-3333-3333-3333-333333333333");
        public Guid FriendDId { get; } = Guid.Parse("44444444-4444-4444-4444-444444444444");
        public Guid FriendEId { get; } = Guid.Parse("55555555-5555-5555-5555-555555555555");
        public Guid ArchivedFriendId { get; } = Guid.Parse("66666666-6666-6666-6666-666666666666");
        public Guid TeamBFriendId { get; } = Guid.Parse("77777777-7777-7777-7777-777777777777");

        public Guid ConnClaudeActive { get; } = Guid.Parse("c0000001-0000-0000-0000-000000000001");
        public Guid ConnFriendAUnreported { get; } = Guid.Parse("c0000002-0000-0000-0000-000000000002");
        public Guid ConnRevoked { get; } = Guid.Parse("c0000003-0000-0000-0000-000000000003");
        public Guid ConnMiniMaxActive { get; } = Guid.Parse("c0000004-0000-0000-0000-000000000004");
        public Guid ConnMiniMaxUnlimited { get; } = Guid.Parse("c0000005-0000-0000-0000-000000000005");
        public Guid ConnCodex { get; } = Guid.Parse("c0000006-0000-0000-0000-000000000006");
        public Guid ConnDeepSeek { get; } = Guid.Parse("c0000007-0000-0000-0000-000000000007");
        public Guid ConnAgyOfflineStale { get; } = Guid.Parse("c0000008-0000-0000-0000-000000000008");
        public Guid ConnAgyError { get; } = Guid.Parse("c0000009-0000-0000-0000-000000000009");
        public Guid ConnArchivedFriend { get; } = Guid.Parse("c000000a-0000-0000-0000-00000000000a");
        public Guid ConnTeamB { get; } = Guid.Parse("c000000b-0000-0000-0000-00000000000b");

        public bool ForceNullQuota { get; set; }
        public Func<UsageDashboardQuery, Task<UsageDashboardView>>? UsageQueryOverride { get; set; }
        public Func<Guid, Task<AgentsResult>>? AgentsQueryOverride { get; set; }

        public ServiceGateway Gateway { get; }
        public ServiceGateway LegacyMetaGateway { get; }

        public QuotaTestHub(DateTimeOffset now)
        {
            this.now = now;
            var queries = SearchChecksProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name));
            var commands = SearchChecksProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name));
            var events = SearchChecksProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name));

            var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams =
                    [
                        new TeamView { TeamId = TeamAId, Name = "Team A", CreatedAt = now.AddDays(-30) },
                        new TeamView { TeamId = TeamBId, Name = "Team B", CreatedAt = now.AddDays(-10) }
                    ]
                }),
                nameof(IAdminService.GetTeamAgentsAsync) => AgentsQueryOverride is not null
                    ? AgentsQueryOverride((Guid)args![0]!)
                    : Task.FromResult(BuildAgentsResult((Guid)args![0]!)),
                nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(BuildConnectorsResult((Guid)args![0]!)),
                nameof(IAdminService.GetUsageDashboardAsync) => UsageQueryOverride is not null
                    ? UsageQueryOverride((UsageDashboardQuery)args![1]!)
                    : Task.FromResult(MakeEmptyUsageView((Guid)args![0]!)),
                _ => throw new NotSupportedException(method.Name)
            });

            Gateway = new ServiceGateway(queries, commands, admin, events);
            LegacyMetaGateway = new ServiceGateway(
                queries,
                commands,
                admin,
                events,
                entries: new MetaEntriesView
                {
                    Http = true,
                    Mcp = true,
                    A2a = true,
                    EventStream = true,
                    ReceiverQuotas = false
                });
        }

        public AgentsResult BuildAgentsResult(Guid teamId)
        {
            if (teamId == TeamBId)
            {
                var teamBSource = new ReceiverQuotaSourceView
                {
                    ConnectorId = ConnTeamB,
                    HarnessName = "Codex",
                    Live = true,
                    ReceivedAt = now.AddMinutes(-2),
                    Snapshot = new ReceiverQuotaSnapshot
                    {
                        ObservedAt = now.AddMinutes(-2),
                        Plan = "Pro",
                        Meters =
                        [
                            new ReceiverQuotaMeter
                            {
                                Id = "five_hour", Label = "5 小时", Kind = ReceiverQuotaKinds.Window,
                                Unit = ReceiverQuotaUnits.Percent, Remaining = "75",
                                ResetsAt = now.AddHours(3), Quality = ReceiverQuotaQualities.Reported
                            }
                        ]
                    }
                };
                return new AgentsResult
                {
                    Agents =
                    [
                        MakeAgent(TeamBFriendId, TeamBId, "TeamB Friend", false, ForceNullQuota ? null : new AgentQuotaView { Sources = [teamBSource] })
                    ]
                };
            }

            AgentQuotaView? Wrap(params ReceiverQuotaSourceView[] sources) =>
                ForceNullQuota ? null : new AgentQuotaView { Sources = sources };

            return new AgentsResult
            {
                Agents =
                [
                    // FriendA has TWO active connectors (ConnClaudeActive reported, ConnFriendAUnreported NOT in Sources).
                    MakeAgent(FriendAId, TeamAId, "大肥鱼", false, Wrap(new ReceiverQuotaSourceView
                    {
                        ConnectorId = ConnClaudeActive,
                        HarnessName = "Claude Code",
                        Live = true,
                        ReceivedAt = now.AddMinutes(-1),
                        Snapshot = new ReceiverQuotaSnapshot
                        {
                            ObservedAt = now.AddMinutes(-1),
                            Plan = "Max 套餐",
                            Meters =
                            [
                                new ReceiverQuotaMeter
                                {
                                    Id = "five_hour", Label = "5 小时", Kind = ReceiverQuotaKinds.Window,
                                    Unit = ReceiverQuotaUnits.Percent, Remaining = "8",
                                    ResetsAt = now.AddMinutes(92), Quality = ReceiverQuotaQualities.Reported
                                },
                                new ReceiverQuotaMeter
                                {
                                    Id = "weekly_opus", Label = "本周 · Opus", Kind = ReceiverQuotaKinds.Period,
                                    Unit = ReceiverQuotaUnits.Percent, Remaining = "21",
                                    ResetsAt = now.AddDays(3), Quality = ReceiverQuotaQualities.Reported
                                },
                                new ReceiverQuotaMeter
                                {
                                    Id = "weekly", Label = "本周", Kind = ReceiverQuotaKinds.Period,
                                    Unit = ReceiverQuotaUnits.Percent, Remaining = "64",
                                    ResetsAt = now.AddDays(3), Quality = ReceiverQuotaQualities.Reported
                                }
                            ]
                        }
                    })),
                    MakeAgent(FriendBId, TeamAId, "小海螺", false, Wrap(
                        new ReceiverQuotaSourceView
                        {
                            ConnectorId = ConnMiniMaxActive,
                            HarnessName = "MiniMax Code",
                            Live = true,
                            ReceivedAt = now.AddMinutes(-4),
                            Snapshot = new ReceiverQuotaSnapshot
                            {
                                ObservedAt = now.AddMinutes(-4),
                                Meters =
                                [
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "five_hour", Label = "5 小时", Kind = ReceiverQuotaKinds.Window,
                                        Unit = ReceiverQuotaUnits.Percent, Remaining = "0",
                                        ResetsAt = now.AddMinutes(48), Quality = ReceiverQuotaQualities.Reported
                                    },
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "weekly", Label = "本周", Kind = ReceiverQuotaKinds.Period,
                                        Unit = ReceiverQuotaUnits.Percent, Remaining = "58",
                                        ResetsAt = now.AddDays(3), Quality = ReceiverQuotaQualities.Reported
                                    }
                                ]
                            }
                        },
                        new ReceiverQuotaSourceView
                        {
                            ConnectorId = ConnMiniMaxUnlimited,
                            HarnessName = "MiniMax Code",
                            Live = true,
                            ReceivedAt = now.AddMinutes(-12),
                            Snapshot = new ReceiverQuotaSnapshot
                            {
                                ObservedAt = now.AddMinutes(-12),
                                Meters = []
                            }
                        })),
                    MakeAgent(FriendCId, TeamAId, "龙娘", false, Wrap(
                        new ReceiverQuotaSourceView
                        {
                            ConnectorId = ConnCodex,
                            HarnessName = "Codex",
                            Live = true,
                            ReceivedAt = now.AddMinutes(-3),
                            Snapshot = new ReceiverQuotaSnapshot
                            {
                                ObservedAt = now.AddMinutes(-3),
                                Plan = "Plus",
                                Meters =
                                [
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "five_hour", Label = "5 小时", Kind = ReceiverQuotaKinds.Window,
                                        Unit = ReceiverQuotaUnits.Percent, Remaining = "86.689639091492",
                                        ResetsAt = now.AddMinutes(134), Quality = ReceiverQuotaQualities.Reported
                                    },
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "credits", Label = "积分", Kind = ReceiverQuotaKinds.Credits,
                                        Unit = ReceiverQuotaUnits.Credits, UnitLabel = "积分", Remaining = "420",
                                        Quality = ReceiverQuotaQualities.Reported
                                    }
                                ]
                            }
                        },
                        new ReceiverQuotaSourceView
                        {
                            ConnectorId = ConnDeepSeek,
                            HarnessName = "DeepSeek Harness",
                            Live = true,
                            ReceivedAt = now.AddMinutes(-7),
                            Snapshot = new ReceiverQuotaSnapshot
                            {
                                ObservedAt = now.AddMinutes(-7),
                                Meters =
                                [
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "balance_cny", Label = "余额 · CNY", Kind = ReceiverQuotaKinds.Balance,
                                        Unit = ReceiverQuotaUnits.Currency, Currency = "CNY", Remaining = "12.5",
                                        Quality = ReceiverQuotaQualities.Reported
                                    },
                                    new ReceiverQuotaMeter
                                    {
                                        Id = "balance_usd", Label = "余额 · USD", Kind = ReceiverQuotaKinds.Balance,
                                        Unit = ReceiverQuotaUnits.Currency, Currency = "USD", Remaining = "4.8",
                                        Quality = ReceiverQuotaQualities.Reported
                                    }
                                ]
                            }
                        })),
                    // Offline + stale + reset-passed + low value -> must be excluded from Attention/24hReset and counted ONCE in Issues.
                    MakeAgent(FriendDId, TeamAId, "备用", false, Wrap(new ReceiverQuotaSourceView
                    {
                        ConnectorId = ConnAgyOfflineStale,
                        HarnessName = "Antigravity",
                        Live = false,
                        ReceivedAt = now.AddDays(-1),
                        Snapshot = new ReceiverQuotaSnapshot
                        {
                            ObservedAt = now.AddDays(-1),
                            Meters =
                            [
                                new ReceiverQuotaMeter
                                {
                                    Id = "gemini_5h", Label = "Gemini · 5 小时", Kind = ReceiverQuotaKinds.Window,
                                    Unit = ReceiverQuotaUnits.Percent, Remaining = "5",
                                    ResetsAt = now.AddHours(-2), Quality = ReceiverQuotaQualities.Reported
                                }
                            ]
                        }
                    })),
                    // Refresh error + low value + 24h reset + unknown remaining -> excluded from Attention/24hReset, counted once in Issues.
                    MakeAgent(FriendEId, TeamAId, "小岚", false, Wrap(new ReceiverQuotaSourceView
                    {
                        ConnectorId = ConnAgyError,
                        HarnessName = "Antigravity",
                        Live = true,
                        ReceivedAt = now.AddMinutes(-5),
                        Snapshot = new ReceiverQuotaSnapshot
                        {
                            ObservedAt = now.AddMinutes(-5),
                            Error = new ReceiverQuotaError { Code = ReceiverQuotaErrorCodes.Unauthorized, At = now.AddMinutes(-2) },
                            Meters =
                            [
                                new ReceiverQuotaMeter
                                {
                                    Id = "gemini_weekly", Label = "Gemini · 本周", Kind = ReceiverQuotaKinds.Period,
                                    Unit = ReceiverQuotaUnits.Percent, Remaining = "5",
                                    ResetsAt = now.AddHours(2), Quality = ReceiverQuotaQualities.Reported
                                },
                                new ReceiverQuotaMeter
                                {
                                    Id = "claude_gpt_5h", Label = "Claude/GPT · 5 小时", Kind = ReceiverQuotaKinds.Window,
                                    Unit = ReceiverQuotaUnits.Percent, Remaining = null,
                                    ResetsAt = now.AddMinutes(174), Quality = ReceiverQuotaQualities.Reported
                                }
                            ]
                        }
                    })),
                    // Archived friend: Quota empty, connector still in directory -> excluded from total & unreported.
                    MakeAgent(ArchivedFriendId, TeamAId, "老周", true, Wrap())
                ]
            };
        }

        private ConnectorsResult BuildConnectorsResult(Guid teamId)
        {
            if (teamId == TeamBId)
            {
                return new ConnectorsResult
                {
                    Connectors = [MakeConnector(ConnTeamB, TeamBFriendId, "Codex", null, null)]
                };
            }

            return new ConnectorsResult
            {
                Connectors =
                [
                    MakeConnector(ConnClaudeActive, FriendAId, "Claude Code", null, null),
                    MakeConnector(ConnFriendAUnreported, FriendAId, "Claude Code", "API Key", null),
                    MakeConnector(ConnRevoked, FriendAId, "Claude Code", "Old", now.AddDays(-2)),
                    MakeConnector(ConnMiniMaxActive, FriendBId, "MiniMax Code", null, null),
                    MakeConnector(ConnMiniMaxUnlimited, FriendBId, "MiniMax Code", "不限量", null),
                    MakeConnector(ConnCodex, FriendCId, "Codex", null, null),
                    MakeConnector(ConnDeepSeek, FriendCId, "DeepSeek Harness", null, null),
                    MakeConnector(ConnAgyOfflineStale, FriendDId, "Antigravity", "备用机", null),
                    MakeConnector(ConnAgyError, FriendEId, "Antigravity", null, null),
                    MakeConnector(ConnArchivedFriend, ArchivedFriendId, "Codex", "归档端", null)
                ]
            };
        }

        public UsageDashboardView MakeEmptyUsageView(Guid teamId) => new()
        {
            TeamId = teamId,
            GeneratedAt = now,
            TokenBasis = "reported",
            DateBasis = "utc",
            CostBasis = "estimated",
            Completeness = "complete",
            TotalTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
            InputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
            OutputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
            CostByCurrency = [],
            LifetimeCostByCurrency = [],
            Friends = [],
            ByModel = [],
            ByDay = []
        };

        private static AgentAdminView MakeAgent(Guid id, Guid teamId, string name, bool archived, AgentQuotaView? quota) => new()
        {
            AgentId = id,
            TeamId = teamId,
            Name = name,
            Role = "developer",
            Responsibilities = string.Empty,
            Permissions = [],
            Archived = archived,
            Version = 1,
            Quota = quota
        };

        private static ConnectorView MakeConnector(Guid id, Guid agentId, string harness, string? displayName, DateTimeOffset? revokedAt) => new()
        {
            ConnectorId = id,
            AgentId = agentId,
            EntryType = "receiver",
            ProjectAllowlist = [],
            Capabilities = [],
            HarnessName = harness,
            DisplayName = displayName,
            RevokedAt = revokedAt
        };
    }

    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
        if (!task.IsCompleted) throw new TimeoutException("Timed out awaiting quota check task.");
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void WaitFor(Func<bool> predicate, Func<string> description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
        if (!predicate()) throw new InvalidOperationException($"Timed out waiting for: {description()}");
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new DispatcherOperationCallback(_ =>
        {
            frame.Continue = false;
            return null;
        }), null);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"UsageDashboardQuotaVmChecks failed: {message}");
    }
}
