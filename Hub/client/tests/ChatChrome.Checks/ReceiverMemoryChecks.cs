using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Settings;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class ReceiverMemoryChecks
{
    private static readonly Regex CjkRegex = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);

    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

        CheckUnsupportedHub();
        CheckEmptyWithUnavailableRoutesVsAllReady();
        CheckCatalogKeysAndTranslations();
        CheckSameReceiverDedupeVsMultiConnectorSameRoot();
        CheckDirectoryOnlyUiAndScreenshots(screenshots);
        CheckContractCompatReadOnlyViewModal();

        Console.WriteLine("PASS: C12 Receiver Memory directory-only UI (can_view=false states & no bogus local toggle), trusted locations, multi-connector same-root isolation, contract-compat View modal, Light/Dark/Narrow screenshots");
    }

    private static void CheckUnsupportedHub()
    {
        var listCalls = 0;
        var memory = ContextMenuServiceProxy.Make<IReceiverMemoryService>((method, _) =>
        {
            if (method.Name == nameof(IReceiverMemoryService.ListAsync)) listCalls++;
            throw new NotSupportedException(method.Name);
        });
        var f = new MemoryFixture(memory, supportsMemoryManagement: false);

        var settings = new AllSettingsWindow(f.Main, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = 980,
            Height = 680
        };
        settings.Show();
        try
        {
            f.Main.AllSettings.IsMemoryCategory = true;
            WaitFor(() => f.Main.AllSettings.Memory!.IsHubUnsupported, "Memory unsupported state on legacy Hub");
            Drain();
            Assert(listCalls == 0, "Unsupported Hub must never call IReceiverMemoryService.ListAsync");
            var host = (ReceiverMemoryView)settings.FindName("MemoryPanel");
            var banner = (Border)host.FindName("HubUnsupportedBanner");
            Assert(banner.IsVisible, "Unsupported banner should be visible when Hub lacks receiver_memory_management");
        }
        finally
        {
            settings.Close();
            Drain();
        }
    }

    private static void CheckEmptyWithUnavailableRoutesVsAllReady()
    {
        var memory = ContextMenuServiceProxy.Make<IReceiverMemoryService>((method, args) => method.Name switch
        {
            nameof(IReceiverMemoryService.ListAsync) => Task.FromResult(new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = ((ReceiverMemoryQuery)args![1]!).Scope,
                RootId = new string('a', 64),
                Partial = false,
                Entries = []
            }),
            _ => throw new NotSupportedException(method.Name)
        });

        var withUnavailable = new MemoryFixture(memory, supportsMemoryManagement: true, includeOfflineFriend: true);
        Pump(withUnavailable.Main.AllSettings.Memory!.OpenAsync());
        Assert(withUnavailable.Main.AllSettings.Memory!.IsEmpty
            && withUnavailable.Main.AllSettings.Memory.HasUnavailableRoutes
            && withUnavailable.Main.AllSettings.Memory.EmptyText == Loc.T("Memory.EmptyPartialOrUnavailable"),
            $"Empty directory with unready/offline routes must warn instead of saying 'no memories'; got '{withUnavailable.Main.AllSettings.Memory.EmptyText}'");
        withUnavailable.Main.AllSettings.Memory.Close();

        var allReady = new MemoryFixture(memory, supportsMemoryManagement: true, includeOfflineFriend: false, includeUnsupportedFriend: false);
        Pump(allReady.Main.AllSettings.Memory!.OpenAsync());
        Assert(allReady.Main.AllSettings.Memory!.IsEmpty
            && !allReady.Main.AllSettings.Memory.HasUnavailableRoutes
            && allReady.Main.AllSettings.Memory.EmptyText == Loc.T("Memory.EmptyClean"),
            $"Empty directory with all routes ready expected Memory.EmptyClean, got '{allReady.Main.AllSettings.Memory.EmptyText}'");
        allReady.Main.AllSettings.Memory.Close();

        // Clone-only live route must NOT mark active source friend without own route as covered;
        // source friend remains unavailable and directory warns that unlisted != non-existent.
        var cloneOnlyRoute = new MemoryFixture(
            memory,
            supportsMemoryManagement: true,
            includeOfflineFriend: false,
            includeUnsupportedFriend: false,
            includePrimarySolRoute: false);
        var cloneOnlyVm = cloneOnlyRoute.Main.AllSettings.Memory!;
        Pump(cloneOnlyVm.OpenAsync());
        Assert(cloneOnlyVm.IsEmpty
            && cloneOnlyVm.HasUnavailableRoutes
            && cloneOnlyVm.EmptyText == Loc.T("Memory.EmptyPartialOrUnavailable")
            && cloneOnlyVm.Routes.Any(r => r.IsReady && r.DisplayName.Contains("Sol (branch)", StringComparison.Ordinal))
            && cloneOnlyVm.Routes.Any(r => !r.IsReady && r.Tone == "unavailable" && r.DisplayName == "Sol" && r.StatusText == Loc.T("Memory.RouteState.NoRoute")),
            $"Clone-only route must leave route-less active source friend unavailable ('unlisted != absent'); got hasUnavailable={cloneOnlyVm.HasUnavailableRoutes}, empty='{cloneOnlyVm.EmptyText}'");
        cloneOnlyVm.Close();
    }

    private static void CheckCatalogKeysAndTranslations()
    {
        var zhKeys = new[]
        {
            "Memory.NavTitle",
            "Memory.PageSummary",
            "Memory.HubUnsupported",
            "Member.MemoryManagement",
            "Memory.ScopeAll",
            "Memory.ScopeConversation",
            "Memory.ScopeFriend",
            "Memory.ScopeGlobal",
            "Memory.PartialNotice",
            "Memory.UnavailableNotice",
            "Memory.EmptyClean",
            "Memory.EmptyPartialOrUnavailable",
            "Memory.ViewAuthHint",
            "Memory.ViewUnavailableReason",
            "Memory.Viewer.Title",
            "Memory.Viewer.Error.Forbidden",
            "Usage.Requests.Tab",
            "Usage.Requests.EmptyTitle",
            "Usage.Requests.EmptyHint",
            "Usage.Requests.PartialNotice"
        };

        foreach (var key in zhKeys)
        {
            Assert(AppLocalization.ZhCatalog.TryGetValue(key, out var zh) && !string.IsNullOrWhiteSpace(zh),
                $"Missing zh-CN localization key '{key}'");
            Assert(AppLocalization.EnCatalog.TryGetValue(key, out var en) && !string.IsNullOrWhiteSpace(en),
                $"Missing en-US localization key '{key}'");
            Assert(!CjkRegex.IsMatch(en!),
                $"en-US key '{key}' contains unexpected CJK text: '{en}'");
        }

        // Honest directory-only wording must never imply a live local Receiver enable toggle exists in this release.
        Assert(!AppLocalization.ZhCatalog["Memory.Viewer.Error.Forbidden"].Contains("开启", StringComparison.Ordinal)
            && !AppLocalization.ZhCatalog["Memory.Viewer.Error.Forbidden"].Contains("明确授权后重试", StringComparison.Ordinal)
            && !AppLocalization.EnCatalog["Memory.Viewer.Error.Forbidden"].Contains("Enable local", StringComparison.OrdinalIgnoreCase),
            "Forbidden wording still implies a local toggle switch that does not exist");

        Assert(AppLocalization.ZhCatalog.Count == AppLocalization.EnCatalog.Count,
            $"zh/en catalog count mismatch: zh={AppLocalization.ZhCatalog.Count}, en={AppLocalization.EnCatalog.Count}");
        foreach (var (key, zhVal) in AppLocalization.ZhCatalog)
        {
            Assert(AppLocalization.EnCatalog.TryGetValue(key, out var enVal) && !string.IsNullOrWhiteSpace(enVal),
                $"Catalog key '{key}' missing or empty in en-US");
            if (key.StartsWith("Memory.", StringComparison.Ordinal) || key.StartsWith("Usage.Requests.", StringComparison.Ordinal))
            {
                Assert(!CjkRegex.IsMatch(enVal!),
                    $"New en-US key '{key}' contains unexpected CJK text: '{enVal}'");
            }
        }
    }

    private static void CheckSameReceiverDedupeVsMultiConnectorSameRoot()
    {
        var memory = ContextMenuServiceProxy.Make<IReceiverMemoryService>((m, _) => throw new NotSupportedException(m.Name));
        var f = new MemoryFixture(memory, supportsMemoryManagement: true);
        var vm = f.Main.AllSettings.Memory!;
        var sharedRoot = new string('a', 64);
        var conn1 = Guid.NewGuid();
        var conn2 = Guid.NewGuid();
        var inst1 = Guid.NewGuid();
        var inst1b = Guid.NewGuid();
        var inst2 = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var cloneAgentId = Guid.NewGuid();

        var tConn1P1 = new ReceiverMemoryRouteTarget(Guid.NewGuid(), "P1", Guid.NewGuid(), agentId, "Sol", false, null, conn1, inst1, 1, null);
        var tConn1P2 = new ReceiverMemoryRouteTarget(Guid.NewGuid(), "P2", Guid.NewGuid(), agentId, "Sol", false, null, conn1, inst1, 1, null);
        var tConn2 = new ReceiverMemoryRouteTarget(Guid.NewGuid(), "P3", Guid.NewGuid(), agentId, "Sol", false, null, conn2, inst2, 1, null);
        var tConn1NewInst = new ReceiverMemoryRouteTarget(Guid.NewGuid(), "P4", Guid.NewGuid(), agentId, "Sol", false, null, conn1, inst1b, 1, null);
        var tCloneSameConn = new ReceiverMemoryRouteTarget(Guid.NewGuid(), "P1", Guid.NewGuid(), cloneAgentId, "Sol (branch)", true, null, conn1, inst1, 1, null);

        // 1. Same (ConnectorId, ReceiverInstanceId, root_id, key) deduplicates cleanly across routes and keeps newer revision
        var sameReceiverRows = vm.BuildDirectoryItems(
        [
            (tConn1P1, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_same", Revision = 3, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5), CanView = true }]
            }),
            (tConn1P2, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_same", Revision = 7, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CanView = true }]
            })
        ]);
        Assert(sameReceiverRows.Count == 1 && sameReceiverRows[0].Revision == 7 && sameReceiverRows[0].MergedAcrossRoutes,
            $"Same receiver & instance sharing verified root must deduplicate to latest rev; count={sameReceiverRows.Count}");

        // 2. Different ConnectorIds with identical root_id + key must keep 2 rows and distinguish locations by connector id
        var twoConnectorRows = vm.BuildDirectoryItems(
        [
            (tConn1P1, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "global",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_shared", Revision = 4, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2), CanView = true }]
            }),
            (tConn2, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "global",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_shared", Revision = 9, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CanView = true }]
            })
        ]);
        Assert(twoConnectorRows.Count == 2
            && twoConnectorRows.Any(r => r.LocationLabel.Contains(conn1.ToString("N")[..8], StringComparison.Ordinal))
            && twoConnectorRows.Any(r => r.LocationLabel.Contains(conn2.ToString("N")[..8], StringComparison.Ordinal)),
            $"Two different connectors with identical root_id+key must retain 2 rows with connector disambiguators");

        // 3. Same ConnectorId but distinct ReceiverInstanceId with identical root_id + key must keep 2 rows and distinguish instance
        var twoInstanceRows = vm.BuildDirectoryItems(
        [
            (tConn1P1, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_inst", Revision = 2, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-3), CanView = true }]
            }),
            (tConn1NewInst, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_inst", Revision = 5, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CanView = true }]
            })
        ]);
        Assert(twoInstanceRows.Count == 2
            && twoInstanceRows.Any(r => r.LocationLabel.Contains($"{conn1.ToString("N")[..8]}/{inst1.ToString("N")[..4]}", StringComparison.Ordinal))
            && twoInstanceRows.Any(r => r.LocationLabel.Contains($"{conn1.ToString("N")[..8]}/{inst1b.ToString("N")[..4]}", StringComparison.Ordinal)),
            "Distinct ReceiverInstanceIds on the same ConnectorId must retain both rows with instance suffix");

        // 4. Branch clone retains independent friend scope even if sharing connector/instance & root_id
        var cloneSeparateRows = vm.BuildDirectoryItems(
        [
            (tConn1P1, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_clone", Revision = 2, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-3), CanView = false }]
            }),
            (tCloneSameConn, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "k_clone", Revision = 9, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CanView = false }]
            })
        ]);
        Assert(cloneSeparateRows.Count == 2,
            $"Branch clone must preserve an independent friend scope from its source friend; got {cloneSeparateRows.Count}");

        // 5. Same friend, two valid roots on distinct connectors show opaque root disambiguator
        var otherRoot = new string('b', 64);
        var multiRootRows = vm.BuildDirectoryItems(
        [
            (tConn1P1, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = sharedRoot,
                Entries = [new ReceiverMemoryEntry { Key = "multi_root_note", Revision = 3, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2), CanView = false }]
            }),
            (tConn2, new ReceiverMemoryResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Scope = "friend",
                RootId = otherRoot,
                Entries = [new ReceiverMemoryEntry { Key = "multi_root_note", Revision = 4, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CanView = false }]
            })
        ]);
        Assert(multiRootRows.Count == 2 && multiRootRows.All(r => r.LocationLabel.Contains("根 ", StringComparison.Ordinal)),
            "Multi-root entries on the same friend must retain both rows with opaque root suffix");
    }

    private static void CheckDirectoryOnlyUiAndScreenshots(string? screenshots)
        => RunWorkflowScenario(screenshots, allowCanView: false, verifyViewModal: false);

    private static void CheckContractCompatReadOnlyViewModal()
        => RunWorkflowScenario(screenshots: null, allowCanView: true, verifyViewModal: true);

    private static void RunWorkflowScenario(string? screenshots, bool allowCanView, bool verifyViewModal)
    {
        var rootA = new string('1', 64);
        var rootB = new string('2', 64);
        var badPathRoot = @"D:\secret\user\private-memory";
        var f = (MemoryFixture?)null;
        ReceiverMemoryQuery? lastReadQuery = null;
        var readCalls = 0;
        var viewerOutcome = "ok";

        var memory = ContextMenuServiceProxy.Make<IReceiverMemoryService>((method, args) =>
        {
            var query = (ReceiverMemoryQuery)args![1]!;
            if (method.Name == nameof(IReceiverMemoryService.ListAsync))
            {
                var isClone = query.MembershipId == f!.SolCloneMembershipId;
                var isSecondConn = query.MembershipId == f.SolSecondMembershipId || query.ConnectorId == f.SolSecondConnectorId;
                return Task.FromResult(query.Scope switch
                {
                    "conversation" when isSecondConn => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = "conversation",
                        RootId = rootA,
                        Partial = false,
                        Entries = []
                    },
                    "conversation" when !isClone => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = "conversation",
                        RootId = rootA,
                        Partial = false,
                        Entries =
                        [
                            new ReceiverMemoryEntry
                            {
                                Key = "ui_review_notes",
                                Revision = 4,
                                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-8),
                                CanView = allowCanView
                            }
                        ]
                    },
                    "conversation" => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = "conversation",
                        RootId = rootB,
                        Partial = true,
                        Entries =
                        [
                            new ReceiverMemoryEntry
                            {
                                Key = "clone_branch_decisions",
                                Revision = 2,
                                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
                                CanView = allowCanView
                            }
                        ]
                    },
                    "friend" when isSecondConn => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = "friend",
                        RootId = rootA,
                        Partial = false,
                        Entries =
                        [
                            new ReceiverMemoryEntry { Key = "pref_commit_style", Revision = 7, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2), CanView = allowCanView }
                        ]
                    },
                    "friend" => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = "friend",
                        RootId = isClone ? rootB : rootA,
                        Partial = false,
                        Entries = isClone
                            ? [
                                new ReceiverMemoryEntry { Key = "pref_commit_style", Revision = 9, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5), CanView = allowCanView },
                                new ReceiverMemoryEntry { Key = "multi_root_note", Revision = 1, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-12), CanView = allowCanView }
                              ]
                            : [
                                new ReceiverMemoryEntry { Key = "pref_commit_style", Revision = 5, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-15), CanView = allowCanView },
                                new ReceiverMemoryEntry { Key = "multi_root_note", Revision = 3, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-10), CanView = false }
                              ]
                    },
                    "global" when isSecondConn => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = "global",
                        RootId = rootA,
                        Partial = false,
                        Entries =
                        [
                            new ReceiverMemoryEntry { Key = "shared_protocol_v2", Revision = 8, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2), CanView = allowCanView }
                        ]
                    },
                    "global" => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = "global",
                        RootId = isClone ? badPathRoot : rootA,
                        Partial = false,
                        Entries = isClone
                            ? [new ReceiverMemoryEntry { Key = "shared_protocol_v2", Revision = 1, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-20), CanView = false }]
                            : [new ReceiverMemoryEntry { Key = "shared_protocol_v2", Revision = 6, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CanView = allowCanView }]
                    },
                    _ => throw new NotSupportedException(query.Scope)
                });
            }

            if (method.Name == nameof(IReceiverMemoryService.ReadAsync))
            {
                readCalls++;
                lastReadQuery = query;
                return Task.FromResult(viewerOutcome switch
                {
                    "forbidden" => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "failed",
                        ErrorCode = "forbidden",
                        Scope = query.Scope
                    },
                    "mismatch" => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = query.Scope,
                        RootId = query.RootId,
                        Key = "wrong_key",
                        Revision = query.ExpectedRevision ?? 1,
                        Content = "SHOULD_NOT_DISPLAY"
                    },
                    _ => new ReceiverMemoryResult
                    {
                        RequestId = Guid.NewGuid(),
                        State = "ready",
                        Scope = query.Scope,
                        RootId = query.RootId,
                        Key = query.Key,
                        Revision = query.ExpectedRevision,
                        Content = $"[Read-Only Note]\nKey: {query.Key}\nScope: {query.Scope}\nLine 2: Strictly non-cached plaintext display."
                    }
                });
            }

            throw new NotSupportedException(method.Name);
        });

        f = new MemoryFixture(memory, supportsMemoryManagement: true, includeSecondSolConnector: true);
        var settings = new AllSettingsWindow(f.Main, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = 1040,
            Height = 720
        };

        var originalChoice = AppLocalization.Current.Choice;
        settings.Show();
        try
        {
            Drain();
            // Verify left navigation search includes Memory
            f.Main.AllSettings.SearchText = "Memory";
            Drain();
            var navMemoryButton = (RadioButton)settings.FindName("MemoryCategory");
            Assert(navMemoryButton.IsVisible, "MemoryCategory should stay visible when filtering Settings by 'Memory'");
            f.Main.AllSettings.SearchText = string.Empty;
            f.Main.AllSettings.IsMemoryCategory = true;
            Drain();

            WaitFor(() => !f.Main.AllSettings.Memory!.IsRefreshing && f.Main.AllSettings.Memory.HasItems,
                "Receiver Memory directory to populate");
            Drain();

            // 1. Full-width right area check (must not be clamped to 640px ContentScroll)
            var contentScroll = (FrameworkElement)settings.FindName("ContentScroll");
            var memoryHost = (ReceiverMemoryView)settings.FindName("MemoryPanel");
            Assert(contentScroll.Visibility == Visibility.Collapsed && memoryHost.ActualWidth > 720,
                $"Memory settings must stretch full width without ContentScroll clamp; scrollVis={contentScroll.Visibility}, width={memoryHost.ActualWidth}");

            var vm = f.Main.AllSettings.Memory!;
            // 2. Partial directory & unavailable route flags must both surface clearly
            Assert(vm.HasPartialDirectory && vm.HasUnavailableRoutes,
                "Partial list from clone and offline/unsupported routes must surface warnings");

            // 3. No raw filesystem paths or bad root_id leaks anywhere in LocationLabel
            foreach (var row in vm.FilteredItems)
            {
                Assert(!row.LocationLabel.Contains("D:", StringComparison.OrdinalIgnoreCase)
                    && !row.LocationLabel.Contains("secret", StringComparison.OrdinalIgnoreCase)
                    && !row.LocationLabel.Contains(@"\", StringComparison.Ordinal),
                    $"LocationLabel leaked unsafe path: '{row.LocationLabel}'");
            }

            // 4. Two distinct connectors with identical root_id (rootA) + key MUST retain separate rows in both global and friend scopes,
            //    and global with untrusted root (badPathRoot) must also remain separate!
            var globalRows = vm.FilteredItems.Where(i => i.Scope == "global").ToList();
            Assert(globalRows.Count == 3
                && globalRows.Count(r => r.RootId == rootA && r.Key == "shared_protocol_v2") == 2
                && globalRows.Any(r => r.LocationLabel.Contains($"接收端 {f.SolConnectorId.ToString("N")[..8]}", StringComparison.Ordinal))
                && globalRows.Any(r => r.LocationLabel.Contains($"接收端 {f.SolSecondConnectorId.ToString("N")[..8]}", StringComparison.Ordinal)),
                $"Expected 3 distinct global rows (2 connectors with same rootA + 1 untrusted root) with receiver suffix; got {globalRows.Count}");

            var sameRootFriendRows = vm.FilteredItems
                .Where(i => i.Scope == "friend" && i.Key == "pref_commit_style" && i.RootId == rootA)
                .ToList();
            Assert(sameRootFriendRows.Count == 2
                && sameRootFriendRows.Any(r => r.LocationLabel.Contains($"接收端 {f.SolConnectorId.ToString("N")[..8]}", StringComparison.Ordinal))
                && sameRootFriendRows.Any(r => r.LocationLabel.Contains($"接收端 {f.SolSecondConnectorId.ToString("N")[..8]}", StringComparison.Ordinal)),
                $"Two different connectors returning same friend root_id + key must remain 2 distinct rows; got {sameRootFriendRows.Count}");

            // 5. Clone keeps independent friend scope (same Key across SolAgentId & SolCloneAgentId remains separate!)
            var cloneFriendRows = vm.FilteredItems.Where(i => i.Scope == "friend" && i.Key == "multi_root_note").ToList();
            Assert(cloneFriendRows.Count == 2,
                $"Source friend and clone must remain separate in friend scope; got {cloneFriendRows.Count}");

            // 6. Test scope pills & search filter
            vm.IsScopeFriend = true;
            Drain();
            Assert(vm.FilteredItems.All(i => i.Scope == "friend"), "Friend scope pill did not filter list to friend scope only");
            vm.IsScopeAll = true;
            vm.SearchText = "ui_review";
            Drain();
            Assert(vm.FilteredItems.Count == 1 && vm.FilteredItems[0].Key == "ui_review_notes",
                "Memory search box did not filter directory rows");
            vm.SearchText = string.Empty;
            Drain();

            // 7. Verify row hairline dividers sit cleanly on top seam (never strike through row text) & capture Light/Dark/Narrow screenshots
            SetPalette("Light");
            Drain();
            var directoryList = (ItemsControl)memoryHost.FindName("DirectoryList");
            Assert(directoryList is not null && directoryList.Items.Count >= 2, "DirectoryList missing realized items for divider geometry check");
            for (var rowIdx = 0; rowIdx < directoryList!.Items.Count; rowIdx++)
            {
                if (directoryList.ItemContainerGenerator.ContainerFromIndex(rowIdx) is not FrameworkElement container)
                    continue;
                var divider = Walk(container).OfType<Border>().FirstOrDefault(b => b.Name == "MemoryRowDivider");
                Assert(divider is not null, $"Row {rowIdx} missing MemoryRowDivider border");
                if (rowIdx == 0)
                {
                    Assert(!divider!.IsVisible, "First directory row hairline divider must stay collapsed");
                    continue;
                }
                Assert(divider!.IsVisible && divider.ActualHeight <= 1.5,
                    $"Row {rowIdx} hairline divider expected 1px visible line, got visible={divider.IsVisible}, h={divider.ActualHeight}");
                var dividerRect = divider.TransformToAncestor(container).TransformBounds(new Rect(0, 0, divider.ActualWidth, divider.ActualHeight));
                var rowTexts = Walk(container).OfType<TextBlock>().Where(t => t.IsVisible && t.ActualHeight > 0).ToList();
                Assert(rowTexts.Count > 0 && rowTexts.All(t =>
                {
                    var textRect = t.TransformToAncestor(container).TransformBounds(new Rect(0, 0, t.ActualWidth, t.ActualHeight));
                    return dividerRect.Bottom <= textRect.Top + 0.5;
                }), $"Row {rowIdx} hairline divider crossed or overlapped row text (divider bottom={dividerRect.Bottom})");
            }
            var refreshBtn = (Button)memoryHost.FindName("RefreshMemoryButton");
            Assert(refreshBtn.IsEnabled, "RefreshMemoryButton must return to IsEnabled=true after initial refresh finishes");
            Save(settings, screenshots, "memory-settings-light.png");

            SetPalette("Dark");
            Drain();
            Save(settings, screenshots, "memory-settings-dark.png");
            SetPalette("Light");

            settings.Width = 580;
            settings.Height = 640;
            Drain();
            Save(settings, screenshots, "memory-settings-narrow.png");

            settings.Width = 1040;
            settings.Height = 720;
            Drain();

            // 8. Directory-only honesty checks vs contract-compatible View modal checks
            if (!verifyViewModal)
            {
                Assert(vm.FilteredItems.All(i => !i.CanView
                        && i.ShowsAuthHint
                        && i.AuthHintText == Loc.T("Memory.ViewAuthHint")
                        && !i.ViewCommand.CanExecute(null)
                        && i.ViewToolTip == Loc.T("Memory.ViewUnavailableReason")),
                    "Directory-only can_view=false entries must show unavailable badge/tooltip and keep View disabled");
                var rowViewButtons = Walk(memoryHost)
                    .OfType<Button>()
                    .Where(b => Equals(b.Content, Loc.T("Memory.ViewButton")))
                    .ToList();
                Assert(rowViewButtons.Count == vm.FilteredItems.Count
                    && rowViewButtons.All(b => !b.IsEnabled && Equals(b.ToolTip, Loc.T("Memory.ViewUnavailableReason"))),
                    "Visual View buttons for can_view=false entries must render disabled with explicit reason tooltip");
                Assert(readCalls == 0, "Directory-only pass must never invoke ReadAsync");

                // Also verify direct programmatic ViewerViewModel.LoadAsync refuses !CanView without making a ReadAsync RPC!
                var directViewer = new ReceiverMemoryViewerViewModel(
                    new ServiceGateway(
                        ContextMenuServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
                        ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
                        ContextMenuServiceProxy.Make<IAdminService>((m, _) => throw new NotSupportedException(m.Name)),
                        ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
                        entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverMemoryManagement = true },
                        memory: memory),
                    vm.FilteredItems.First());
                Pump(directViewer.LoadAsync());
                Assert(readCalls == 0
                    && !directViewer.HasContent
                    && string.IsNullOrEmpty(directViewer.Content)
                    && directViewer.Error == Loc.T("Memory.ViewUnavailableReason"),
                    "ReceiverMemoryViewerViewModel.LoadAsync must guard !CanView and make 0 ReadAsync RPCs");
            }
            else
            {
                // Contract-compatible View modal check (retained for protocol compatibility; never presented as live toggle)
                var viewableItem = vm.FilteredItems.First(i => i.Key == "ui_review_notes" && i.CanView);
                viewableItem.ViewCommand.Execute(null);
                WaitFor(() =>
                {
                    var owned = settings.OwnedWindows.OfType<ReceiverMemoryContentWindow>().LastOrDefault();
                    return owned is { IsVisible: true }
                        && owned.DataContext is ReceiverMemoryViewerViewModel vwm
                        && !vwm.IsLoading
                        && vwm.HasContent;
                }, "ReceiverMemoryContentWindow to load plaintext");
                Drain();

                var viewerWindow = settings.OwnedWindows.OfType<ReceiverMemoryContentWindow>().Last();
                var viewerVm = (ReceiverMemoryViewerViewModel)viewerWindow.DataContext;
                Assert(lastReadQuery is not null
                    && lastReadQuery.Key == "ui_review_notes"
                    && lastReadQuery.ExpectedRevision == viewableItem.Revision
                    && lastReadQuery.RootId == viewableItem.RootId,
                    "ReadAsync did not transmit exact key, revision, and root_id");
                var readerBox = (TextBox)viewerWindow.FindName("ViewerContentBox");
                Assert(readerBox.IsReadOnly && viewerVm.Content.Contains("Strictly non-cached plaintext display", StringComparison.Ordinal),
                    "Memory plaintext viewer must be strictly read-only and show content");
                Assert(CountButtonsWithText(viewerWindow, "编辑", "保存", "删除", "Edit", "Save", "Delete") == 0,
                    "Read-only Memory viewer must not expose any Edit/Save/Delete actions");

                viewerWindow.Close();
                Drain();
                Assert(string.IsNullOrEmpty(viewerVm.Content),
                    "Closing Memory viewer did not release plaintext Content immediately");

                // Forbidden response surfaces directory-only refusal without suggesting local toggle
                viewerOutcome = "forbidden";
                viewableItem.ViewCommand.Execute(null);
                WaitFor(() =>
                {
                    var owned = settings.OwnedWindows.OfType<ReceiverMemoryContentWindow>().LastOrDefault();
                    return owned is { IsVisible: true }
                        && owned.DataContext is ReceiverMemoryViewerViewModel vwm
                        && !vwm.IsLoading
                        && vwm.HasError;
                }, "ReceiverMemoryContentWindow forbidden error");
                Drain();
                viewerWindow = settings.OwnedWindows.OfType<ReceiverMemoryContentWindow>().Last();
                viewerVm = (ReceiverMemoryViewerViewModel)viewerWindow.DataContext;
                Assert(viewerVm.Error == Loc.T("Memory.Viewer.Error.Forbidden")
                    && string.IsNullOrEmpty(viewerVm.Content)
                    && vm.FilteredItems.Count > 0,
                    "Forbidden ReadAsync must show honest refusal without clearing directory");
                viewerWindow.Close();
                Drain();

                // Metadata mismatch protection discards body cleanly
                viewerOutcome = "mismatch";
                viewableItem.ViewCommand.Execute(null);
                WaitFor(() =>
                {
                    var owned = settings.OwnedWindows.OfType<ReceiverMemoryContentWindow>().LastOrDefault();
                    return owned is { IsVisible: true }
                        && owned.DataContext is ReceiverMemoryViewerViewModel vwm
                        && !vwm.IsLoading
                        && vwm.HasError;
                }, "ReceiverMemoryContentWindow mismatch protection");
                Drain();
                viewerWindow = settings.OwnedWindows.OfType<ReceiverMemoryContentWindow>().Last();
                viewerVm = (ReceiverMemoryViewerViewModel)viewerWindow.DataContext;
                Assert(viewerVm.Error == Loc.T("Memory.Viewer.Error.Mismatch")
                    && string.IsNullOrEmpty(viewerVm.Content)
                    && !viewerVm.HasContent,
                    "Metadata mismatch must discard plaintext and show Mismatch error");
                viewerWindow.Close();
                Drain();
            }

            // 9. Check EnUs localization updates cleanly
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            var firstItem = vm.FilteredItems.First();
            Assert(!CjkRegex.IsMatch(firstItem.ScopeLabel) && !CjkRegex.IsMatch(firstItem.LocationLabel) && !CjkRegex.IsMatch(firstItem.ViewToolTip),
                $"EnUs Memory item contains CJK text: scope='{firstItem.ScopeLabel}', loc='{firstItem.LocationLabel}', tip='{firstItem.ViewToolTip}'");
        }
        finally
        {
            AppLocalization.Current.Apply(originalChoice);
            SetPalette("Light");
            settings.Close();
            Drain();
        }
    }

    private sealed class MemoryFixture
    {
        public readonly Guid TeamId = Guid.NewGuid();
        public readonly Guid ProjectId = Guid.NewGuid();
        public readonly Guid SecondProjectId = Guid.NewGuid();
        public readonly Guid BranchId = Guid.NewGuid();
        public readonly Guid SolAgentId = Guid.NewGuid();
        public readonly Guid OpusAgentId = Guid.NewGuid();
        public readonly Guid DaFeiYuAgentId = Guid.NewGuid();
        public readonly Guid SolMembershipId = Guid.NewGuid();
        public readonly Guid SolSecondMembershipId = Guid.NewGuid();
        public readonly Guid SolCloneMembershipId = Guid.NewGuid();
        public readonly Guid SolCloneAgentId = Guid.NewGuid();
        public readonly Guid OpusMembershipId = Guid.NewGuid();
        public readonly Guid SolConnectorId = Guid.NewGuid();
        public readonly Guid SolSecondConnectorId = Guid.NewGuid();
        public readonly Guid SolCloneConnectorId = Guid.NewGuid();
        public readonly Guid OpusConnectorId = Guid.NewGuid();
        public readonly Guid SolInstanceId = Guid.NewGuid();
        public readonly Guid SolSecondInstanceId = Guid.NewGuid();
        public readonly Guid SolCloneInstanceId = Guid.NewGuid();
        public readonly Guid OpusInstanceId = Guid.NewGuid();
        public MainWindowViewModel Main { get; }

        public MemoryFixture(
            IReceiverMemoryService memoryService,
            bool supportsMemoryManagement,
            bool includeOfflineFriend = true,
            bool includeUnsupportedFriend = true,
            bool includeSecondSolConnector = false,
            bool includePrimarySolRoute = true)
        {
            var projectList = new List<ProjectView>
            {
                new()
                {
                    ProjectId = ProjectId,
                    TeamId = TeamId,
                    Name = "Code Party",
                    ConversationKind = ConversationKinds.Group,
                    DispatchPaused = false,
                    Version = 1,
                    CreatedAt = DateTimeOffset.UtcNow.AddDays(-10),
                    ActiveBranchId = BranchId
                }
            };
            if (includeSecondSolConnector)
            {
                projectList.Add(new ProjectView
                {
                    ProjectId = SecondProjectId,
                    TeamId = TeamId,
                    Name = "Sol Direct (Workstation 2)",
                    ConversationKind = ConversationKinds.Direct,
                    DirectAgentId = SolAgentId,
                    DispatchPaused = false,
                    Version = 1,
                    CreatedAt = DateTimeOffset.UtcNow.AddDays(-5)
                });
            }

            var queries = ContextMenuServiceProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = projectList }),
                nameof(IQueryService.GetSnapshotAsync) => Task.FromResult((Guid)args![0]! == SecondProjectId
                    ? new ProjectSnapshotView
                    {
                        Project = projectList.Last(),
                        Members = [MakeReadyMember(SolAgentId, SolSecondMembershipId, SolSecondConnectorId, SolSecondInstanceId, "Sol")],
                        RecentMessages = [],
                        Tasks = [],
                        ActiveRuns = [],
                        Usage = new UsageSummaryView
                        {
                            InputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                            OutputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                            TotalTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                            CostByCurrency = [],
                            Scope = "project"
                        },
                        EventCursor = 0,
                        GeneratedAt = DateTimeOffset.UtcNow
                    }
                    : new ProjectSnapshotView
                    {
                        Project = projectList[0],
                        Members = BuildPrimaryMembers(includeUnsupportedFriend, includePrimarySolRoute),
                        RecentMessages = [],
                        Tasks = [],
                        ActiveRuns = [],
                        Usage = new UsageSummaryView
                        {
                            InputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                            OutputTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                            TotalTokens = new UsageMetricSummary { Value = 0, Quality = "reported", Completeness = "complete" },
                            CostByCurrency = [],
                            Scope = "project"
                        },
                        EventCursor = 0,
                        GeneratedAt = DateTimeOffset.UtcNow
                    }),
                nameof(IQueryService.GetBranchMembersAsync) => Task.FromResult(new MembersResult
                {
                    Members =
                    [
                        MakeReadyMember(SolCloneAgentId, SolCloneMembershipId, SolCloneConnectorId, SolCloneInstanceId, "Sol (branch)", branchId: BranchId, sourceAgentId: SolAgentId)
                    ]
                }),
                _ => throw new NotSupportedException(method.Name)
            });

            var commands = ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name));
            var events = ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name));

            var agents = new List<AgentAdminView>
            {
                MakeAgent(SolAgentId, "Sol"),
            };
            if (includeUnsupportedFriend) agents.Add(MakeAgent(OpusAgentId, "Opus"));
            if (includeOfflineFriend) agents.Add(MakeAgent(DaFeiYuAgentId, "大肥鱼"));

            var connectors = new List<ConnectorView>
            {
                MakeConnector(SolConnectorId, SolAgentId),
                MakeConnector(SolCloneConnectorId, SolAgentId)
            };
            if (includeSecondSolConnector) connectors.Add(MakeConnector(SolSecondConnectorId, SolAgentId));
            if (includeUnsupportedFriend) connectors.Add(MakeConnector(OpusConnectorId, OpusAgentId));

            var admin = ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams = [new TeamView { TeamId = TeamId, Name = "Code Party Team", CreatedAt = DateTimeOffset.UtcNow.AddDays(-30) }]
                }),
                nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult { Agents = agents }),
                nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = connectors }),
                nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
                _ => throw new NotSupportedException(method.Name)
            });

            var entries = new MetaEntriesView
            {
                Http = true,
                Mcp = true,
                A2a = true,
                EventStream = true,
                ConversationBranches = true,
                ReceiverMemoryManagement = supportsMemoryManagement
            };
            var gateway = new ServiceGateway(queries, commands, admin, events, resources: null, entries: entries, uiCapabilities: null, memory: memoryService);

            Main = new MainWindowViewModel(
                new Info(),
                queries,
                commands,
                admin,
                events,
                new AvatarStore(Path.GetTempPath()));

            var vm = new ReceiverMemoryViewModel(gateway, () => Task.FromResult<Guid?>(TeamId));
            typeof(AllSettingsViewModel).GetField("<Memory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Main.AllSettings, vm);
        }

        private IReadOnlyList<MemberView> BuildPrimaryMembers(bool includeUnsupportedFriend, bool includePrimarySolRoute)
        {
            var list = new List<MemberView>();
            if (includePrimarySolRoute)
                list.Add(MakeReadyMember(SolAgentId, SolMembershipId, SolConnectorId, SolInstanceId, "Sol"));
            if (includeUnsupportedFriend)
            {
                var reqId = Guid.NewGuid();
                list.Add(new MemberView
                {
                    AgentId = OpusAgentId,
                    MembershipId = OpusMembershipId,
                    ParticipationConnectorId = OpusConnectorId,
                    Name = "Opus",
                    Role = "developer",
                    Responsibilities = "",
                    Permissions = [],
                    Archived = false,
                    Version = 1,
                    ActiveRunCount = 0,
                    Receiver = new ReceiverStatusView
                    {
                        Status = ReceiverStatuses.Live,
                        Session = "idle",
                        Activity = "idle",
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                        ReceiverInstanceId = OpusInstanceId,
                        Capabilities = new Dictionary<string, ReceiverCapability>(StringComparer.Ordinal)
                    },
                    Workspace = new ReceiverWorkspaceView
                    {
                        Generation = 1,
                        RequestId = reqId,
                        HistoryAfterEventSeq = 0,
                        State = "ready",
                        Applied = new ReceiverWorkspaceReport
                        {
                            Generation = 1,
                            RequestId = reqId,
                            State = "ready",
                            ActualPath = @"D:\secret\repo\opus"
                        }
                    }
                });
            }
            return list;
        }

        private static MemberView MakeReadyMember(
            Guid agentId,
            Guid membershipId,
            Guid connectorId,
            Guid instanceId,
            string name,
            Guid? branchId = null,
            Guid? sourceAgentId = null)
        {
            var reqId = Guid.NewGuid();
            return new MemberView
            {
                AgentId = agentId,
                MembershipId = membershipId,
                ParticipationConnectorId = connectorId,
                ScopeBranchId = branchId,
                SourceAgentId = sourceAgentId,
                Name = name,
                Role = "developer",
                Responsibilities = "",
                Permissions = [],
                Archived = false,
                Version = 1,
                ActiveRunCount = 0,
                Receiver = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = "idle",
                    Activity = "idle",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    ReceiverInstanceId = instanceId,
                    Capabilities = new Dictionary<string, ReceiverCapability>(StringComparer.Ordinal)
                    {
                        [ReceiverCapabilityKeys.MemoryManagement] = new ReceiverCapability { State = ReceiverCapabilityStates.Supported }
                    }
                },
                Workspace = new ReceiverWorkspaceView
                {
                    Generation = 1,
                    RequestId = reqId,
                    HistoryAfterEventSeq = 0,
                    State = "ready",
                    Applied = new ReceiverWorkspaceReport
                    {
                        Generation = 1,
                        RequestId = reqId,
                        State = "ready",
                        ActualPath = @"D:\secret\repo\work"
                    }
                }
            };
        }

        private AgentAdminView MakeAgent(Guid id, string name) => new()
        {
            AgentId = id,
            TeamId = TeamId,
            Name = name,
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = false,
            Version = 1
        };

        private static ConnectorView MakeConnector(Guid connectorId, Guid agentId) => new()
        {
            ConnectorId = connectorId,
            AgentId = agentId,
            EntryType = "receiver",
            ProjectAllowlist = [],
            Capabilities = []
        };
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }

    private static int CountButtonsWithText(DependencyObject root, params string[] forbiddenTexts)
    {
        var count = 0;
        foreach (var child in Walk(root))
        {
            if (child is Button btn && btn.Content is string text
                && forbiddenTexts.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase)))
                count++;
        }
        return count;
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            foreach (var desc in Walk(VisualTreeHelper.GetChild(root, i)))
                yield return desc;
        }
    }

    private static void SetPalette(string palette)
    {
        var uri = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml");
        var dicts = Application.Current.Resources.MergedDictionaries;
        var existing = dicts.FirstOrDefault(d => d.Source is not null
            && d.Source.OriginalString.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase));
        var next = new ResourceDictionary { Source = uri };
        if (existing is not null)
            dicts[dicts.IndexOf(existing)] = next;
        else
            dicts.Add(next);
        Drain();
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (string.IsNullOrWhiteSpace(folder) || window.ActualWidth < 1 || window.ActualHeight < 1) return;
        Directory.CreateDirectory(folder);
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitFor(Func<bool> condition, string what, int milliseconds = 6000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("timed out waiting for " + what);
            Drain();
            Thread.Sleep(10);
        }
        Drain();
    }

    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("task did not complete");
            Drain();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
