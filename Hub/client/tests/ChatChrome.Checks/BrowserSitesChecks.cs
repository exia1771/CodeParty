using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;

internal static class BrowserSitesChecks
{
    public static void Run(string tempRoot, string? screenshots)
    {
        var originalLanguage = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            CheckLayoutViewportDowngradeAndAckLoss(tempRoot);
            CheckBrowserSitesUiGateAndCasWorkflow(tempRoot, screenshots);
            CheckDiscoveredReceiverDeviceChoices(screenshots);
            CheckWebsiteAccountsShortcut(screenshots);
            Console.WriteLine("PASS: BrowserSitesChecks (layout-viewport-v1 Viewport state/stats + click scaling, DowngradeReason=legacy_viewer + EffectiveMaxFrameBytes auto-restore, sequence_gap queue abort, SupportsBrowserInteractive menu/toolbar gates, flat all-friends BrowserSitesWindow + BrowserSiteEditorWindow linked account/grant/invalidation/CAS/partial-load/focus lifecycle, WebsiteAccounts shortcut)");
        }
        finally
        {
            BrowserPreviewWindow.CloseAll();
            AppLocalization.Current.Apply(originalLanguage);
        }
    }

    private static void CheckDiscoveredReceiverDeviceChoices(string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var members = new[]
        {
            new BrowserSiteMemberChoice(Guid.NewGuid(), "Codex", AgentId: Guid.NewGuid()),
            new BrowserSiteMemberChoice(Guid.NewGuid(), "Claude", AgentId: Guid.NewGuid())
        };
        var paired = members.Select((member, index) => new ConnectorView
        {
            ConnectorId = Guid.NewGuid(), AgentId = member.AgentId,
            EntryType = index == 0 ? "codex-app-server" : "claude-code",
            DisplayName = $"{member.DisplayName} · 同一台工作站", ReceiverInstallationId = Guid.NewGuid(),
            ReceiverDeviceFingerprint = "synthetic-shared-workstation", ReceiverPathKind = "windows", IsReceiverOnline = true,
            ProjectAllowlist = [], Capabilities = []
        }).ToArray();
        var pending = paired[1] with { ConnectorId = Guid.NewGuid(), ReceiverInstallationId = null, ReceiverPending = true, DisplayName = "待配对设备" };
        var other = paired[1] with { ConnectorId = Guid.NewGuid(), EntryType = "mcp", ReceiverInstallationId = null, ReceiverDeviceFingerprint = null };
        var entry = new KeyVaultEntryView
        {
            EntryId = entryId, Version = 1, SecretVersion = 1, DisplayName = "合成网站账号", Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount, SiteOrigin = "https://example.com", OwnerKind = KeyVaultOwnerKinds.User,
            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin], Status = KeyVaultEntryStatuses.Active, SecretHealth = KeyVaultSecretHealthStates.Ok,
            HasSecret = true, HasUsername = true, HasPassword = true, Consumable = true, ConsumptionStatus = KeyVaultConsumptionStatuses.NoRegisteredConsumer,
            SupportedConsumers = [], ActiveLeaseCount = 0, CreatedAt = now, UpdatedAt = now,
            Grants = members.Select(member => new KeyVaultGrantView
            {
                GrantId = Guid.NewGuid(), EntryId = entryId, Version = 1, AgentId = member.AgentId,
                ScopeKind = KeyVaultScopeKinds.Branch, ProjectId = projectId, BranchId = branchId,
                AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin], ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                SiteOrigin = "https://example.com", Status = KeyVaultGrantStatuses.Active, CreatedAt = now, UpdatedAt = now
            }).ToArray()
        };
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => method.Name == nameof(IQueryService.GetProjectsAsync)
                ? Task.FromResult(new ProjectsResult { Projects = [new ProjectView { ProjectId = projectId, TeamId = teamId, Name = "测试项目", Version = 1, DispatchPaused = false, CreatedAt = now }] })
                : throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [.. paired, pending, other] }),
                nameof(IAdminService.GetKeyVaultCatalogAsync) => Task.FromResult(new KeyVaultCatalogView { Consumers = [], Entries = [entry], ActiveSessions = [] }),
                nameof(IAdminService.GetBrowserSitesAsync) => Task.FromResult(new BrowserSiteAuthorizationSetView
                {
                    ProjectId = projectId, MembershipId = (Guid)args![1]!, BranchId = branchId, Revision = 1,
                    Sites = [new BrowserSiteAuthorization { Origin = "https://example.com" }]
                }),
                _ => throw new NotSupportedException(method.Name)
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverBrowserInteractive = true,
                KeyVault = true, KeyVaultWebsiteAccounts = true, KeyVaultDeviceBindings = true });
        var websiteSource = new GatewayKeyVaultWebsiteSource(gateway, () => Task.FromResult<Guid?>(teamId));
        var deviceTask = websiteSource.GetDevicesAsync(CancellationToken.None);
        WaitFor(() => deviceTask.IsCompleted, 4000, () => "load website device catalog");
        var devices = deviceTask.GetAwaiter().GetResult();
        Assert(devices.Count == 3 && paired.All(connector => devices.Any(device => device.ConnectorId == connector.ConnectorId && device.CanBind))
            && devices.Any(device => device.ConnectorId == pending.ConnectorId && !device.CanBind),
            "paired discovery connectors from different Harnesses on the same host must be eligible; pending and unrelated connectors must not be selectable");

        var browserSource = new GatewayBrowserSitesSource(gateway);
        var connectorIdsTask = browserSource.GetFriendReceiverConnectorIdsAsync(projectId, paired[1].AgentId, CancellationToken.None);
        WaitFor(() => connectorIdsTask.IsCompleted, 4000, () => "load paired grant candidates for selected friend");
        Assert(connectorIdsTask.GetAwaiter().GetResult().SequenceEqual([paired[1].ConnectorId]), "grant candidates must exclude pending or unrelated connectors");
        var model = new BrowserSitesViewModel(browserSource, projectId, branchId, "设备枚举测试", members);
        var window = BrowserSitesWindow.Open(null, model);
        try
        {
            WaitFor(() => !model.IsBusy && model.Rows.Count == 2, 4000, () => "load all discovered friends through gateway");
            foreach (var connector in paired)
            {
                var row = model.Rows.Single(item => item.AgentId == connector.AgentId);
                Assert(row.HasDeviceWarning && row.DeviceWarningText == Loc.T("Preview.0324"), "unbound grant must report missing binding, not missing pairing");
                row.EditCommand.Execute(null);
                WaitFor(() => model.SiteEditor is not null && window.OwnedWindows.OfType<BrowserSiteEditorWindow>().Any(), 4000, () => "open discovered friend site editor");
                var editor = model.SiteEditor!;
                Assert(editor.DeviceRows.Count(item => item.IsSelectable) == 1 && editor.DeviceRows.Single(item => item.IsSelectable).ConnectorId == connector.ConnectorId,
                    "site editor must show only the selected friend's paired device, irrespective of harness entry_type");
                Assert(editor.ShowsPendingDeviceBindingHint && editor.SelectedDevicesCount == 0, "existing grant must not be silently bound");
                var dialog = window.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
                dialog.UpdateLayout();
                Drain();
                Save(dialog, screenshots, $"browser-site-discovered-{connector.EntryType}.png");
                dialog.Close();
                Drain();
            }
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckLayoutViewportDowngradeAndAckLoss(string tempRoot)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var previewId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        var inputQueue = new ConcurrentQueue<JsonElement>();
        using var server = new LoopbackPreviewStreamServer();
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = server.BaseUrl,
            AccessToken = "test-desktop-token",
            ClientId = Guid.NewGuid()
        });

        var previewRow = new BrowserPreviewView
        {
            PreviewId = previewId,
            BranchId = branchId,
            MembershipId = memberId,
            AgentId = agentId,
            AgentName = "大肥鱼",
            Sequence = 1,
            Width = 640,
            Height = 360,
            Action = "open",
            Title = "Layout Viewport",
            Entry = "https://app.example.com",
            SiteOrigin = "https://app.example.com",
            UpdatedAt = DateTimeOffset.UtcNow,
            StreamCapable = true,
            ControlCapable = true
        };

        var source = new StreamLoopbackPreviewSource(remote, previewRow);
        var prefsDir = Path.Combine(tempRoot, $"browser-sites-prefs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(prefsDir);
        var prefsStore = new BrowserPreviewPreferencesStore(prefsDir);
        prefsStore.SaveAsync(new BrowserPreviewPreferencesStore.Preferences(15, 720, BrowserPreviewPreferencesStore.OriginalQuality))
            .GetAwaiter().GetResult();

        var window = BrowserPreviewWindow.OpenWithSource(
            source,
            projectId,
            branchId,
            "Layout & Downgrade",
            owner: null,
            autoPoll: false,
            preferencesStore: prefsStore);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Left = -16000;
        window.Top = -16000;
        try
        {
            var serverWs = server.WaitForClientConnection();

            // 1) Legacy HTTP/WS observer active while ViewerCount == 1: DowngradeReason = "legacy_viewer", EffectiveMaxFrameBytes = 786432.
            //    At the same time, Applied.Viewport reports nested layout dimensions (1280x720) vs transmitted 640x360 frame.
            SendJson(serverWs, new
            {
                type = "state",
                preview = previewRow,
                stream = new BrowserPreviewStreamState
                {
                    Capable = true,
                    Connected = true,
                    ViewerCount = 1,
                    ControlCapable = true,
                    SupportedQualities = BrowserPreviewStreamProtocol.InteractiveQualities,
                    DowngradeReason = "legacy_viewer",
                    EffectiveMaxFrameBytes = BrowserPreviewStreamProtocol.MaxPayloadBytes,
                    Requested = new BrowserPreviewStreamSettings { Revision = 2, Fps = 15, Height = 720, Quality = BrowserPreviewStreamQuality.Original },
                    AppliedRevision = 2,
                    Applied = new BrowserPreviewStreamActual
                    {
                        Fps = 15,
                        Width = 640,
                        Height = 360,
                        Quality = BrowserPreviewStreamQuality.Sharp,
                        Encoding = "image/jpeg",
                        Viewport = new BrowserPreviewViewport(1280, 720)
                    },
                    Control = new BrowserPreviewControlState
                    {
                        Controller = BrowserPreviewControllers.Agent,
                        AppliedController = BrowserPreviewControllers.Agent,
                        Revision = 1,
                        AppliedRevision = 1,
                        OwnedBySelf = false
                    }
                }
            });
            SendFrame(serverWs, 1, 640, 360, jpeg: true);

            WaitFor(() => window.HasFrameForTest &&
                          window.DisplayedWidthForTest == 640 &&
                          window.DisplayedHeightForTest == 360 &&
                          window.LogicalViewportWidthForTest == 1280 &&
                          window.LogicalViewportHeightForTest == 720 &&
                          window.SettingsStatusTextForTest.Contains("768 KiB", StringComparison.Ordinal),
                4000, () => $"viewport={window.LogicalViewportWidthForTest}x{window.LogicalViewportHeightForTest}, settings='{window.SettingsStatusTextForTest}'");

            Assert(window.SettingsStatusTextForTest.Contains("JPEG", StringComparison.Ordinal) &&
                   window.SettingsStatusTextForTest.Contains("兼容", StringComparison.Ordinal),
                $"expected DowngradeReason='legacy_viewer' notice even at ViewerCount=1, got '{window.SettingsStatusTextForTest}'");
            Assert(window.StatusTextForTest.Contains("1280 × 720", StringComparison.Ordinal),
                $"expected layout viewport 1280 × 720 in status bar, got '{window.StatusTextForTest}'");

            // 2) Legacy observer leaves while 2 modern interactive viewers stay connected (ViewerCount=2, DowngradeReason=null, Original restored).
            SendJson(serverWs, new
            {
                type = "state",
                preview = previewRow,
                stream = new BrowserPreviewStreamState
                {
                    Capable = true,
                    Connected = true,
                    ViewerCount = 2,
                    ControlCapable = true,
                    SupportedQualities = BrowserPreviewStreamProtocol.InteractiveQualities,
                    DowngradeReason = null,
                    EffectiveMaxFrameBytes = BrowserPreviewStreamProtocol.MaxLargePayloadBytes,
                    Requested = new BrowserPreviewStreamSettings { Revision = 2, Fps = 15, Height = 720, Quality = BrowserPreviewStreamQuality.Original },
                    AppliedRevision = 2,
                    Applied = new BrowserPreviewStreamActual
                    {
                        Fps = 15,
                        Width = 640,
                        Height = 360,
                        Quality = BrowserPreviewStreamQuality.Original,
                        Encoding = "image/png",
                        Viewport = new BrowserPreviewViewport(1280, 720)
                    },
                    Control = new BrowserPreviewControlState
                    {
                        Controller = BrowserPreviewControllers.Agent,
                        AppliedController = BrowserPreviewControllers.Agent,
                        Revision = 1,
                        AppliedRevision = 1,
                        OwnedBySelf = false
                    }
                }
            });

            WaitFor(() => window.SettingsStatusTextForTest.Contains("原画", StringComparison.Ordinal) &&
                          window.SettingsStatusTextForTest.Contains("PNG", StringComparison.Ordinal) &&
                          !window.SettingsStatusTextForTest.Contains("兼容", StringComparison.Ordinal) &&
                          !window.SettingsStatusTextForTest.Contains("768 KiB", StringComparison.Ordinal),
                4000, () => $"expected auto-restored Original notice, got '{window.SettingsStatusTextForTest}'");

            // 3) Stats updates nested Viewport to 1440x900 mid-stream -> coordinate mapping uses 1440x900 (not 640x360).
            SendJson(serverWs, new
            {
                type = "stats",
                stats = new BrowserPreviewStreamStats
                {
                    Encoding = "image/png",
                    Quality = BrowserPreviewStreamQuality.Original,
                    Viewport = new BrowserPreviewViewport(1440, 900)
                }
            });

            WaitFor(() => window.LogicalViewportWidthForTest == 1440 &&
                          window.LogicalViewportHeightForTest == 900 &&
                          window.StatusTextForTest.Contains("1440 × 900", StringComparison.Ordinal),
                4000, () => $"expected stats Viewport 1440 × 900, got {window.LogicalViewportWidthForTest}x{window.LogicalViewportHeightForTest} ({window.StatusTextForTest})");

            // 4) Takeover control and click center of rendered 640x360 image -> must emit ~ (720, 450) in 1440x900.
            var readerLoop = Task.Run(async () =>
            {
                while (!server.Token.IsCancellationRequested)
                {
                    var text = await ReadJsonTextAsync(serverWs, server.Token);
                    if (text is null) break;
                    using var doc = JsonDocument.Parse(text);
                    var root = doc.RootElement.Clone();
                    var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (type == "control" && root.TryGetProperty("action", out var act) && act.GetString() == BrowserPreviewControlActions.Acquire)
                    {
                        SendJson(serverWs, new
                        {
                            type = "control",
                            control = new BrowserPreviewControlState
                            {
                                Controller = BrowserPreviewControllers.User,
                                AppliedController = BrowserPreviewControllers.User,
                                Revision = 2,
                                AppliedRevision = 2,
                                OwnedBySelf = true
                            }
                        });
                    }
                    else if (type == "input")
                    {
                        inputQueue.Enqueue(root);
                    }
                }
            });

            var takeoverButton = (Button)window.FindName("TakeoverToggleButton");
            InvokeButton(takeoverButton);
            WaitFor(() => window.LiveModeBadgeTextForTest == "已接管", 4000, () => $"badge={window.LiveModeBadgeTextForTest}");

            window.UpdateLayout();
            Drain();
            var surface = (FrameworkElement)window.FindName("ViewportSurface");
            var frameImage = (FrameworkElement)window.FindName("BrowserFrame");
            var topLeft = frameImage.TranslatePoint(new Point(0, 0), surface);
            var centerOnSurface = new Point(topLeft.X + frameImage.ActualWidth / 2, topLeft.Y + frameImage.ActualHeight / 2);

            Assert(window.SimulatePointerDownForTest(centerOnSurface, BrowserMouseButton.Left), "failed to dispatch pointer down under 1440x900 layout viewport");
            WaitFor(() => inputQueue.TryPeek(out _), 3000, () => "first input command");
            Assert(inputQueue.TryDequeue(out var firstCmd), "missing mouse_down");
            var vw = firstCmd.GetProperty("viewport_width").GetInt32();
            var vh = firstCmd.GetProperty("viewport_height").GetInt32();
            var mx = firstCmd.GetProperty("x").GetDouble();
            var my = firstCmd.GetProperty("y").GetDouble();
            var seq1 = firstCmd.GetProperty("input_seq").GetInt64();
            Assert(vw == 1440 && vh == 900 && Math.Abs(mx - 720) <= 6 && Math.Abs(my - 450) <= 6,
                $"expected mapped center ~ (720,450) under 1440x900, got ({mx},{my}) viewport={vw}x{vh}");

            SendJson(serverWs, new
            {
                type = "input_ack",
                control_revision = 2,
                input_seq = seq1,
                accepted = true
            });
            Drain();

            // 5) Dispatch two inputs back-to-back so second sits in pending queue, reject first with sequence_gap -> second MUST NOT send.
            window.SimulateKeyForTest(Key.A, isDown: true);
            window.SimulateKeyForTest(Key.B, isDown: true);
            WaitFor(() => inputQueue.TryPeek(out _), 3000, () => "queued first key_down");
            Assert(inputQueue.TryDequeue(out var keyACmd), "missing Key.A command");
            var seq2 = keyACmd.GetProperty("input_seq").GetInt64();

            SendJson(serverWs, new
            {
                type = "input_ack",
                control_revision = 2,
                input_seq = seq2,
                accepted = false,
                reason = "sequence_gap"
            });

            WaitFor(() => window.NoticeBannerTextForTest.Contains(Loc.T("Preview.0262"), StringComparison.Ordinal) &&
                          window.TakeoverButtonTextForTest == Loc.T("Preview.0225"),
                4000, () => $"notice='{window.NoticeBannerTextForTest}', takeoverBtn='{window.TakeoverButtonTextForTest}'");

            Drain();
            Thread.Sleep(200);
            Drain();
            Assert(inputQueue.IsEmpty, $"queued Key.B must be dropped locally after sequence_gap rejection; extra count={inputQueue.Count}");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckBrowserSitesUiGateAndCasWorkflow(string tempRoot, string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var codexMemberId = Guid.NewGuid();
        var geminiMemberId = Guid.NewGuid();
        var codexAgentId = Guid.NewGuid();
        var geminiAgentId = Guid.NewGuid();

        // 1) Legacy Hub capability gates (SupportsBrowserInteractive == false).
        CheckMenuAndPermissionGates(projectId, branchId, codexMemberId);

        var legacyPreviewSource = new StaticBrowserPreviewSource(
            supportsBrowserSites: false,
            sitesSource: null,
            rows: []);
        var legacyPreview = BrowserPreviewWindow.OpenWithSource(
            legacyPreviewSource, projectId, branchId, "Legacy Preview Gate", owner: null, autoPoll: false);
        legacyPreview.Left = -16000;
        legacyPreview.Top = -16000;
        try
        {
            Drain();
            Assert(!legacyPreview.IsSitesButtonVisibleForTest,
                "SitesButton must stay Collapsed when SupportsBrowserSites == false");
            legacyPreview.OpenSitesWindowForTest();
            Drain();
            Assert(Application.Current.Windows.OfType<BrowserSitesWindow>().Count() == 0,
                "legacy Hub gate should prevent opening BrowserSitesWindow");
        }
        finally
        {
            legacyPreview.Close();
            Drain();
        }

        var unsupportedSitesSource = new FakeBrowserSitesSource { IsSupported = false };
        var unsupportedModel = new BrowserSitesViewModel(
            unsupportedSitesSource,
            projectId,
            branchId,
            "Legacy Hub Gate",
            [new BrowserSiteMemberChoice(codexMemberId, "Codex", "Codex CLI", codexAgentId)],
            codexMemberId,
            () => true);
        var unsupportedWindow = new BrowserSitesWindow(null, unsupportedModel)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -16000,
            Top = -16000
        };
        unsupportedWindow.Show();
        try
        {
            Drain();
            var banner = (UIElement)unsupportedWindow.FindName("UnsupportedBanner");
            var addBtn = (Button)unsupportedWindow.FindName("AddSiteButton");
            Assert(banner.Visibility == Visibility.Visible && !addBtn.IsEnabled && unsupportedSitesSource.GetCalls == 0,
                "unsupported Hub must show banner, disable Add, and never query backend");
        }
        finally
        {
            unsupportedWindow.Close();
            Drain();
        }

        // 2) Full interactive preview -> flat all-friends BrowserSitesWindow -> BrowserSiteEditorWindow popup + linked accounts/grants/invalidation/CAS/partial-load/focus.
        var prefStore = new BrowserSiteAccountPreferencesStore(Path.Combine(tempRoot, "browser-site-prefs"));
        var activeHttpsEntryId = Guid.NewGuid();
        var httpOnlyEntryId = Guid.NewGuid();
        var codexDeviceId = Guid.NewGuid();
        var sitesSource = new FakeBrowserSitesSource
        {
            IsSupported = true,
            SupportsWebsiteAccounts = true,
            SupportsDeviceBindings = true
        };
        sitesSource.Seed(codexMemberId, revision: 1,
        [
            new BrowserSiteAuthorization
            {
                Origin = "https://docs.example.com",
                ResourceOrigins = ["https://cdn.example.com"]
            }
        ]);
        sitesSource.Seed(geminiMemberId, revision: 1,
        [
            new BrowserSiteAuthorization
            {
                Origin = "https://mail.example.com",
                ResourceOrigins = []
            }
        ]);
        sitesSource.SeedWebsiteAccount(new BrowserSiteAccountChoice(
            activeHttpsEntryId, 1, "https://app.example.com", "工作门户", "w***@example.com", KeyVaultEntryStatuses.Active, []));
        sitesSource.SeedWebsiteAccount(new BrowserSiteAccountChoice(
            httpOnlyEntryId, 1, "http://127.0.0.1:4173", "本地测试", "local", KeyVaultEntryStatuses.Active, []));
        sitesSource.SeedFriendDevices(codexAgentId, [codexDeviceId]);

        var rows = new[]
        {
            new BrowserPreviewView
            {
                PreviewId = Guid.NewGuid(),
                BranchId = branchId,
                MembershipId = codexMemberId,
                AgentId = codexAgentId,
                AgentName = "Codex",
                Sequence = 1,
                Width = 1280,
                Height = 720,
                Action = "open",
                Title = "Docs",
                Entry = "https://docs.example.com",
                SiteOrigin = "https://docs.example.com",
                UpdatedAt = DateTimeOffset.UtcNow
            },
            new BrowserPreviewView
            {
                PreviewId = Guid.NewGuid(),
                BranchId = branchId,
                MembershipId = geminiMemberId,
                AgentId = geminiAgentId,
                AgentName = "哈基米",
                Sequence = 1,
                Width = 1280,
                Height = 720,
                Action = "open",
                Title = "Mail",
                Entry = "https://mail.example.com",
                SiteOrigin = "https://mail.example.com",
                UpdatedAt = DateTimeOffset.UtcNow
            }
        };

        var interactivePreviewSource = new StaticBrowserPreviewSource(
            supportsBrowserSites: true,
            sitesSource: sitesSource,
            rows: rows);
        var previewWindow = BrowserPreviewWindow.OpenWithSource(
            interactivePreviewSource, projectId, branchId, "Code Party", owner: null, autoPoll: false);
        previewWindow.ShowActivated = false;
        previewWindow.ShowInTaskbar = false;
        previewWindow.Left = -16000;
        previewWindow.Top = -16000;

        BrowserSitesWindow? sitesWindow = null;
        try
        {
            WaitFor(() => previewWindow.IsSitesButtonVisibleForTest && previewWindow.IsSitesButtonEnabledForTest,
                4000, () => "SitesButton enabled in interactive preview");
            previewWindow.OpenSitesWindowForTest();
            Assert(previewWindow.ShowActivated, "opening BrowserSites from silent preview must promote preview ShowActivated");
            sitesWindow = Application.Current.Windows.OfType<BrowserSitesWindow>().Single();
            sitesWindow.Left = -16000;
            sitesWindow.Top = -16000;

            var previewVm = sitesWindow.ViewModelForTest;
            WaitFor(() => !previewVm.IsBusy && previewVm.Rows.Count == 2,
                4000, () => $"flat list loaded all friends' sites (count={previewVm.Rows.Count})");
            Assert(previewVm.Rows.Any(r => r.MembershipId == codexMemberId && r.Origin == "https://docs.example.com")
                && previewVm.Rows.Any(r => r.MembershipId == geminiMemberId && r.Origin == "https://mail.example.com"),
                "flat list must aggregate sites across all friends");
            Assert(sitesWindow.FindName("MemberSelector") is null,
                "flat all-friends UI must not retain old single-member dropdown gate");
            sitesWindow.Close();
            Drain();
        }
        finally
        {
            if (sitesWindow is { IsVisible: true }) sitesWindow.Close();
        }

        // Open isolated BrowserSitesWindow backed by temp prefStore to exercise popup Add/Edit, validation, CAS conflict, partial load, invalidation, and focus/Esc lifecycle.
        var fullVm = new BrowserSitesViewModel(
            sitesSource,
            projectId,
            branchId,
            "Code Party",
            [
                new BrowserSiteMemberChoice(codexMemberId, "Codex", "Codex CLI", codexAgentId),
                new BrowserSiteMemberChoice(geminiMemberId, "哈基米", "Antigravity", geminiAgentId)
            ],
            codexMemberId,
            () => true,
            prefStore);
        var fullWindow = new BrowserSitesWindow(previewWindow, fullVm)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = -16000,
            Top = -16000
        };
        fullWindow.Show();
        try
        {
            var addBtn = (Button)fullWindow.FindName("AddSiteButton");
            var reloadBtn = (Button)fullWindow.FindName("ReloadButton");
            var feedbackText = (TextBlock)fullWindow.FindName("FeedbackText");
            WaitFor(() => !fullVm.IsBusy && fullVm.Rows.Count == 2 && addBtn.IsEnabled,
                4000, () => "full BrowserSitesWindow loaded");

            // Open Add popup -> validates path & HTTP/intranet rejections client-side without RPC, filters active HTTPS accounts only, binds grant + prefStore, handles CAS.
            InvokeButton(addBtn);
            WaitFor(() => fullVm.IsEditorOpen, 4000, () => "Add opened BrowserSiteEditorWindow");
            var editorWindow = fullWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
            editorWindow.Left = -16000;
            editorWindow.Top = -16000;
            var editorVm = fullVm.SiteEditor!;
            var editorSaveBtn = (Button)editorWindow.FindName("SaveButton");

            editorVm.Origin = "https://app.example.com/login?foo=1";
            InvokeButton(editorSaveBtn);
            Drain();
            Assert(sitesSource.SetCalls.Count == 0 && editorVm.HasError,
                "path/query origin must fail validation without RPC");

            editorVm.Origin = "http://127.0.0.1:4173";
            InvokeButton(editorSaveBtn);
            Drain();
            Assert(sitesSource.SetCalls.Count == 0 && editorVm.HasError && editorVm.AvailableAccounts.Count == 1,
                "browser site authorization must reject http:// and intranet origins and exclude HTTP accounts");

            editorVm.Origin = "https://app.example.com:443/";
            Drain();
            Assert(editorVm.AvailableAccounts.Any(option => option.EntryId == activeHttpsEntryId)
                && editorVm.AvailableAccounts.All(option => option.EntryId != httpOnlyEntryId),
                "matching active HTTPS account must appear in dropdown while HTTP accounts stay excluded");
            editorVm.SelectedAccount = editorVm.AvailableAccounts.First(option => option.EntryId == activeHttpsEntryId);

            // Simulate external CAS advancement to rev 2 before hitting Save -> conflict surfaces cleanly in editor.
            sitesSource.AdvanceRevision(codexMemberId, newRevision: 2,
            [
                new BrowserSiteAuthorization { Origin = "https://docs.example.com", ResourceOrigins = ["https://cdn.example.com"] },
                new BrowserSiteAuthorization { Origin = "https://status.example.com", ResourceOrigins = [] }
            ]);
            InvokeButton(editorSaveBtn);
            WaitFor(() => !editorVm.IsSaving && editorVm.HasError && editorVm.Error!.Contains("#2", StringComparison.Ordinal),
                4000, () => $"CAS #2 surfaced in editor: '{editorVm.Error}'");
            Assert(fullVm.IsEditorOpen && editorWindow.IsVisible, "CAS failure keeps editor dialog open for user");

            // Cancel closes editor, reload fetches rev 2 cleanly.
            InvokeButton((Button)editorWindow.FindName("CancelButton"));
            WaitFor(() => !fullVm.IsEditorOpen && !editorWindow.IsVisible, 4000, () => "Cancel closed editor");
            var rev2CallsBefore = sitesSource.GetCalls;
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > rev2CallsBefore && !fullVm.IsBusy && fullVm.Rows.Count == 3,
                4000, () => $"reload fetched status.example.com (rows={fullVm.Rows.Count})");

            // Re-open Add and save https://app.example.com + linked account + device-bound branch grant + ResourceOrigins = [].
            InvokeButton(addBtn);
            WaitFor(() => fullVm.IsEditorOpen, 4000, () => "Add reopened");
            editorWindow = fullWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
            editorWindow.Left = -16000;
            editorWindow.Top = -16000;
            editorVm = fullVm.SiteEditor!;
            editorVm.Origin = "https://app.example.com";
            editorVm.SelectedAccount = editorVm.AvailableAccounts.First(option => option.EntryId == activeHttpsEntryId);
            WaitFor(() => editorWindow.IsVisible && editorWindow.ActualWidth > 0 && editorWindow.ActualHeight > 0,
                4000, () => "BrowserSiteEditorWindow layout ready");
            Drain();
            Assert(editorVm.SelectedMember is not null
                    && !editorVm.HasError
                    && editorVm.SelectedAccount?.EntryId == activeHttpsEntryId
                    && editorVm.ShowDeviceBindingsSection
                    && editorVm.SelectedDevicesCount == 1,
                "BrowserSiteEditorWindow did not hold selected friend, origin, synthetic account, and paired device before screenshot");
            Save(editorWindow, screenshots, "browser-site-editor-linked-light.png");
            SwitchPalette("Dark");
            Drain();
            Save(editorWindow, screenshots, "browser-site-editor-linked-dark.png");
            SwitchPalette("Light");
            Drain();
            InvokeButton((Button)editorWindow.FindName("SaveButton"));
            WaitFor(() => !fullVm.IsSaving && !fullVm.IsEditorOpen && fullVm.Rows.Count == 4,
                4000, () => $"saved new site with linked account (rows={fullVm.Rows.Count})");

            var savedCmd = sitesSource.SetCalls[^1].Command;
            var addedSite = savedCmd.Sites.Single(site => site.Origin == "https://app.example.com");
            Assert(savedCmd.ExpectedRevision == 2 && addedSite.ResourceOrigins.Count == 0,
                $"new site must submit ResourceOrigins=[] at CAS rev 2; rev={savedCmd.ExpectedRevision}");
            Assert(sitesSource.SavedGrants.Count == 1
                && sitesSource.SavedGrants[0].Command.AgentId == codexAgentId
                && sitesSource.SavedGrants[0].Command.ScopeKind == KeyVaultScopeKinds.Branch
                && sitesSource.SavedGrants[0].Command.SiteOrigin == "https://app.example.com"
                && sitesSource.SavedGrants[0].Command.AllowedReceiverConnectorIds!.SequenceEqual([codexDeviceId]),
                "linking saved account did not grant branch browser_login with paired receiver connectors");
            WaitTask(prefStore.WaitForPendingSavesAsync(), "persist preferred site account");
            Assert(prefStore.GetPreferredEntryId(projectId, branchId, codexMemberId, "https://app.example.com") == activeHttpsEntryId,
                "preferred entry id was not stored in local preferences");
            Assert(fullVm.Rows.Single(r => r.MembershipId == codexMemberId && r.Origin == "https://app.example.com").BoundAccount?.EntryId == activeHttpsEntryId,
                "row did not project linked active account");

            fullWindow.UpdateLayout();
            Drain();
            Save(fullWindow, screenshots, "browser-sites-flat-light.png");
            SwitchPalette("Dark");
            Drain();
            Save(fullWindow, screenshots, "browser-sites-flat-dark.png");
            SwitchPalette("Light");
            Drain();

            // Verify invalidation projection across: (a) lost grant, (b) origin change.
            var callsBeforeGrantLoss = sitesSource.GetCalls;
            sitesSource.ClearGrants(activeHttpsEntryId);
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > callsBeforeGrantLoss
                    && !fullVm.IsBusy
                    && fullVm.Rows.Single(r => r.Origin == "https://app.example.com").InvalidationNotice == Loc.T("Preview.0308"),
                4000, () => "revoked grant invalidation notice");
            WaitTask(prefStore.WaitForPendingSavesAsync(), "clear invalidated pref after grant loss");
            Assert(prefStore.GetPreferredEntryId(projectId, branchId, codexMemberId, "https://app.example.com") is null
                && fullVm.Rows.Single(r => r.Origin == "https://app.example.com").BoundAccount is null,
                "lost grant must clear local preference and unlink row");

            // Re-seed preference & active grant, then mutate account SiteOrigin -> invalidation notice & unlink.
            WaitTask(prefStore.SetPreferredEntryIdAsync(projectId, branchId, codexMemberId, "https://app.example.com", activeHttpsEntryId), "reseed pref");
            sitesSource.SeedWebsiteAccount(new BrowserSiteAccountChoice(
                activeHttpsEntryId, 2, "https://other.example.com", "改源账号", "w***@example.com", KeyVaultEntryStatuses.Active,
                [
                    new KeyVaultGrantView
                    {
                        GrantId = Guid.NewGuid(),
                        EntryId = activeHttpsEntryId,
                        Version = 1,
                        AgentId = codexAgentId,
                        ScopeKind = KeyVaultScopeKinds.Branch,
                        ProjectId = projectId,
                        BranchId = branchId,
                        AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
                        ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                        SiteOrigin = "https://other.example.com",
                        Status = KeyVaultGrantStatuses.Active,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        DeviceBindings = [new KeyVaultGrantDeviceView { ConnectorId = codexDeviceId, InstallationId = Guid.NewGuid(), DisplayName = "Dev" }]
                    }
                ]));
            var callsBeforeOriginChange = sitesSource.GetCalls;
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > callsBeforeOriginChange
                    && !fullVm.IsBusy
                    && fullVm.Rows.Single(r => r.Origin == "https://app.example.com").InvalidationNotice == Loc.T("Preview.0307")
                    && prefStore.GetPreferredEntryId(projectId, branchId, codexMemberId, "https://app.example.com") is null,
                4000, () => "origin mismatch invalidation notice");
            WaitTask(prefStore.WaitForPendingSavesAsync(), "clear pref after origin change");
            Assert(prefStore.GetPreferredEntryId(projectId, branchId, codexMemberId, "https://app.example.com") is null
                && fullVm.Rows.Single(r => r.Origin == "https://app.example.com").BoundAccount is null,
                "origin-changed account must clear stale preference");

            // Partial member load failure: lock failed friend while keeping healthy friend editable.
            var callsBeforePartialLoad = sitesSource.GetCalls;
            sitesSource.FailLoadMembers.Add(geminiMemberId);
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > callsBeforePartialLoad
                    && !fullVm.IsBusy && fullVm.HasPartialLoadError && fullVm.Rows.All(r => r.MembershipId == codexMemberId),
                4000, () => "partial member load isolation");
            Assert(fullVm.PartialLoadError!.Contains("哈基米", StringComparison.Ordinal) && addBtn.IsEnabled,
                "partial load failure must report failed friend name and keep healthy friend editable");
            InvokeButton(addBtn);
            WaitFor(() => fullVm.IsEditorOpen, 4000, () => "editor open during partial load failure");
            Assert(fullVm.SiteEditor!.MemberChoices.All(member => member.MembershipId == codexMemberId),
                "failed friend must not be selectable for writes");
            InvokeButton((Button)fullWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single().FindName("CancelButton"));
            WaitFor(() => !fullVm.IsEditorOpen, 4000, () => "editor closed after partial load check");
            var callsBeforeRecoveredLoad = sitesSource.GetCalls;
            sitesSource.FailLoadMembers.Clear();
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > callsBeforeRecoveredLoad
                    && !fullVm.IsBusy && !fullVm.HasPartialLoadError && fullVm.Rows.Any(r => r.MembershipId == geminiMemberId),
                4000, () => "reloaded after clearing failure");

            // Test Edit popup moving/re-linking & Esc/Cancel focus cleanup: re-seed HTTPS account grant then Edit to unlink -> revokes branch grant.
            sitesSource.SeedWebsiteAccount(new BrowserSiteAccountChoice(
                activeHttpsEntryId, 3, "https://app.example.com", "工作门户", "w***@example.com", KeyVaultEntryStatuses.Active,
                [
                    new KeyVaultGrantView
                    {
                        GrantId = Guid.NewGuid(),
                        EntryId = activeHttpsEntryId,
                        Version = 1,
                        AgentId = codexAgentId,
                        ScopeKind = KeyVaultScopeKinds.Branch,
                        ProjectId = projectId,
                        BranchId = branchId,
                        AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
                        ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                        SiteOrigin = "https://app.example.com",
                        Status = KeyVaultGrantStatuses.Active,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        DeviceBindings = [new KeyVaultGrantDeviceView { ConnectorId = codexDeviceId, InstallationId = Guid.NewGuid(), DisplayName = "Dev" }]
                    }
                ]));
            var callsBeforeRelinkLoad = sitesSource.GetCalls;
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > callsBeforeRelinkLoad
                    && !fullVm.IsBusy && fullVm.Rows.Single(r => r.Origin == "https://app.example.com").BoundAccount?.EntryId == activeHttpsEntryId,
                4000, () => "reloaded bound account before edit-unlink");

            var editTarget = fullVm.Rows.Single(r => r.Origin == "https://app.example.com");
            editTarget.EditCommand.Execute(null);
            WaitFor(() => fullVm.IsEditorOpen, 4000, () => "edit opened BrowserSiteEditorWindow");
            var editDialog = fullWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
            editDialog.Left = -16000;
            editDialog.Top = -16000;
            fullVm.SiteEditor!.SelectedAccount = BrowserSiteAccountOption.None();
            InvokeButton((Button)editDialog.FindName("SaveButton"));
            WaitFor(() => !fullVm.IsSaving && !fullVm.IsEditorOpen && sitesSource.RevokedGrants.Count == 1,
                4000, () => "unlinking account in Edit revoked matching branch grant");
            Assert(fullVm.Rows.Single(r => r.Origin == "https://app.example.com").BoundAccount is null
                && prefStore.GetPreferredEntryId(projectId, branchId, codexMemberId, "https://app.example.com") is null,
                "edit-unlink must clear bound account and preference");

            // Check IsSaving blocks Esc/close on BrowserSiteEditorWindow cleanly, then Esc closes when idle.
            editTarget = fullVm.Rows.Single(r => r.Origin == "https://app.example.com");
            editTarget.EditCommand.Execute(null);
            WaitFor(() => fullVm.IsEditorOpen, 4000, () => "edit reopened for cancel/close check");
            editDialog = fullWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
            editDialog.Left = -16000;
            editDialog.Top = -16000;
            fullVm.SiteEditor!.RequestCancel();
            Drain();
            Assert(!fullVm.IsEditorOpen && !editDialog.IsVisible, "RequestCancel when idle must close BrowserSiteEditorWindow");

            // Linking an account that already holds an active narrower grant (single bound device out of 2 paired, custom purposes/expiry) must reuse it untouched.
            var extraDeviceId = Guid.NewGuid();
            var grantsCountBeforeReuse = sitesSource.SavedGrants.Count;
            sitesSource.SeedFriendDevices(codexAgentId, [codexDeviceId, extraDeviceId]);
            sitesSource.SeedWebsiteAccount(new BrowserSiteAccountChoice(
                activeHttpsEntryId, 4, "https://app.example.com", "工作门户", "w***@example.com", KeyVaultEntryStatuses.Active,
                [
                    new KeyVaultGrantView
                    {
                        GrantId = Guid.NewGuid(),
                        EntryId = activeHttpsEntryId,
                        Version = 2,
                        AgentId = codexAgentId,
                        ScopeKind = KeyVaultScopeKinds.Project,
                        ProjectId = projectId,
                        AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin, "manual"],
                        ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                        SiteOrigin = "https://app.example.com",
                        Status = KeyVaultGrantStatuses.Active,
                        ExpiresAt = DateTimeOffset.UtcNow.AddDays(3),
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        DeviceBindings = [new KeyVaultGrantDeviceView { ConnectorId = codexDeviceId, InstallationId = Guid.NewGuid(), DisplayName = "Locked Device" }]
                    }
                ]));
            var callsBeforeNarrowReload = sitesSource.GetCalls;
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > callsBeforeNarrowReload
                    && !fullVm.IsBusy && fullVm.Rows.Single(r => r.Origin == "https://app.example.com").BoundAccount?.EntryId == activeHttpsEntryId,
                4000, () => "reloaded existing narrow grant before link-reuse test");
            fullVm.Rows.Single(r => r.Origin == "https://app.example.com").EditCommand.Execute(null);
            WaitFor(() => fullVm.IsEditorOpen, 4000, () => "edit reopened for narrow-grant reuse check");
            var reuseDialog = fullWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
            reuseDialog.Left = -16000;
            reuseDialog.Top = -16000;
            Assert(fullVm.SiteEditor!.DeviceRows.Count == 2
                && fullVm.SiteEditor.DeviceRows.Single(row => row.ConnectorId == codexDeviceId).IsSelected
                && !fullVm.SiteEditor.DeviceRows.Single(row => row.ConnectorId == extraDeviceId).IsSelected
                && fullVm.SiteEditor.HasExistingMatchedGrant
                && fullVm.SiteEditor.IsBroadScopeGrant
                && !fullVm.SiteEditor.HasBroadScopeDeviceBindingChange
                && fullVm.SiteEditor.ExistingGrantScopeNotice == Loc.T("Preview.0326"),
                "BrowserSiteEditorWindow did not surface Project scope notice or preserve exact bound device selection on existing narrow grant");
            fullVm.SiteEditor!.SelectedAccount = fullVm.SiteEditor.AvailableAccounts.First(option => option.EntryId == activeHttpsEntryId);
            InvokeButton((Button)reuseDialog.FindName("SaveButton"));
            WaitFor(() => !fullVm.IsSaving && !fullVm.IsEditorOpen, 4000, () => "saved link while reusing narrow grant");
            Assert(sitesSource.SavedGrants.Count == grantsCountBeforeReuse,
                "saving site link must reuse existing active grant without overwriting device bindings, expiry, or extra purposes");

            // Pending unbound broad grant (Project + DeviceBindings = []) must surface scope notice, require confirmation when modifying devices, and preserve grant metadata.
            var pendingGrantId = Guid.NewGuid();
            var grantsCountBeforePendingBind = sitesSource.SavedGrants.Count;
            var setCallsBeforeBlockedSave = sitesSource.SetCalls.Count;
            sitesSource.SeedWebsiteAccount(new BrowserSiteAccountChoice(
                activeHttpsEntryId, 5, "https://app.example.com", "工作门户", "w***@example.com", KeyVaultEntryStatuses.Active,
                [
                    new KeyVaultGrantView
                    {
                        GrantId = pendingGrantId,
                        EntryId = activeHttpsEntryId,
                        Version = 3,
                        AgentId = codexAgentId,
                        ScopeKind = KeyVaultScopeKinds.Project,
                        ProjectId = projectId,
                        AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin, "manual"],
                        ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                        SiteOrigin = "https://app.example.com",
                        Status = KeyVaultGrantStatuses.Active,
                        ExpiresAt = DateTimeOffset.UtcNow.AddDays(5),
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        DeviceBindings = []
                    }
                ]));
            var callsBeforePendingBindReload = sitesSource.GetCalls;
            InvokeButton(reloadBtn);
            WaitFor(() => sitesSource.GetCalls > callsBeforePendingBindReload
                    && !fullVm.IsBusy && fullVm.Rows.Single(r => r.Origin == "https://app.example.com").HasDeviceWarning,
                4000, () => "unbound active grant surfaced device warning");
            fullVm.Rows.Single(r => r.Origin == "https://app.example.com").EditCommand.Execute(null);
            WaitFor(() => fullVm.IsEditorOpen, 4000, () => "edit opened to bind devices for pending grant");
            var bindDialog = fullWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
            bindDialog.Left = -16000;
            bindDialog.Top = -16000;
            Assert(fullVm.SiteEditor!.ShowDeviceBindingsSection
                && fullVm.SiteEditor.ShowsPendingDeviceBindingHint
                && fullVm.SiteEditor.SelectedDevicesCount == 0
                && fullVm.SiteEditor.DeviceRows.Count == 2
                && !fullVm.SiteEditor.HasBroadScopeDeviceBindingChange,
                "BrowserSiteEditorWindow did not prompt pending device binding with paired receivers");
            WaitFor(() => Descendants<CheckBox>(bindDialog).Any(cb =>
                    cb.IsEnabled && cb.DataContext is KeyVaultDeviceSelectionRow row && row.ConnectorId == codexDeviceId),
                4000, () => "device binding CheckBox rendered in BrowserSiteEditorWindow");
            var firstDeviceCheckBox = Descendants<CheckBox>(bindDialog).First(cb =>
                cb.IsEnabled && cb.DataContext is KeyVaultDeviceSelectionRow row && row.ConnectorId == codexDeviceId);
            ((IToggleProvider)new CheckBoxAutomationPeer(firstDeviceCheckBox).GetPattern(PatternInterface.Toggle)!).Toggle();
            Drain();
            var confirmScopeBox = (CheckBox)bindDialog.FindName("ConfirmBroadScopeCheckBox");
            Assert(fullVm.SiteEditor.SelectedDevicesCount == 1
                && !fullVm.SiteEditor.ShowsPendingDeviceBindingHint
                && fullVm.SiteEditor.HasBroadScopeDeviceBindingChange
                && confirmScopeBox.IsVisible,
                "toggling paired device on a broad grant did not reveal scope confirmation check");

            InvokeButton((Button)bindDialog.FindName("SaveButton"));
            Drain();
            Assert(fullVm.SiteEditor.HasError
                && fullVm.SiteEditor.Error == Loc.T("Preview.0329")
                && sitesSource.SetCalls.Count == setCallsBeforeBlockedSave
                && sitesSource.SavedGrants.Count == grantsCountBeforePendingBind
                && fullVm.IsEditorOpen,
                "modifying broad grant devices must require explicit scope confirmation before RPC");

            ((IToggleProvider)new CheckBoxAutomationPeer(confirmScopeBox).GetPattern(PatternInterface.Toggle)!).Toggle();
            Drain();
            Assert(fullVm.SiteEditor.ConfirmBroadScopeDeviceChange && !fullVm.SiteEditor.HasError,
                "toggling broad scope confirmation check did not clear validation error");
            InvokeButton((Button)bindDialog.FindName("SaveButton"));
            WaitFor(() => !fullVm.IsSaving && !fullVm.IsEditorOpen && sitesSource.SavedGrants.Count == grantsCountBeforePendingBind + 1,
                4000, () => "binding device from BrowserSiteEditorWindow updated existing grant");
            var boundGrantCmd = sitesSource.SavedGrants[^1].Command;
            Assert(boundGrantCmd.GrantId == pendingGrantId
                && boundGrantCmd.ScopeKind == KeyVaultScopeKinds.Project
                && boundGrantCmd.AllowedPurposes.SequenceEqual([KeyVaultWebsitePurposes.BrowserLogin, "manual"])
                && boundGrantCmd.AllowedReceiverConnectorIds?.SequenceEqual([codexDeviceId]) == true
                && !fullVm.Rows.Single(r => r.Origin == "https://app.example.com").HasDeviceWarning,
                "binding pending device from BrowserSiteEditorWindow failed to preserve grant scope/purposes or clear row warning");

            // Unbound-device warning text must stay accurate (never claim pairing later activates automatically or point to deleted grant UI).
            var noDeviceWarning = Loc.T("Preview.0310");
            Assert(!noDeviceWarning.Contains("自动生效", StringComparison.Ordinal)
                && !noDeviceWarning.Contains("网站账号", StringComparison.Ordinal)
                && noDeviceWarning.Contains("编辑", StringComparison.Ordinal),
                $"Preview.0310 must guide users to bind here without claiming auto-activation; got '{noDeviceWarning}'");

            // Remove single row for 哈基米 -> empty list confirmation on that friend.
            var geminiRow = fullVm.Rows.Single(r => r.MembershipId == geminiMemberId && r.Origin == "https://mail.example.com");
            geminiRow.RemoveCommand.Execute(null);
            WaitFor(() => !fullVm.IsSaving && !fullVm.Rows.Any(r => r.MembershipId == geminiMemberId),
                4000, () => "removed 哈基米 site");
            Assert(sitesSource.SetCalls[^1].Command.Sites.Count == 0 && feedbackText.Text.Contains("清空并撤销", StringComparison.Ordinal),
                $"expected empty sites revocation confirmation, got '{feedbackText.Text}'");
        }
        finally
        {
            fullWindow.Close();
            previewWindow.Close();
            Drain();
        }

        // 3) Empty preview window opened via production GatewayBrowserPreviewSource without fallback members still resolves project members cleanly.
        CheckEmptyPreviewWindowGatewaySitesWorkflow(projectId, branchId, codexMemberId, codexAgentId);
    }

    private static void CheckEmptyPreviewWindowGatewaySitesWorkflow(Guid projectId, Guid branchId, Guid memberId, Guid agentId)
    {
        var backing = new FakeBrowserSitesSource { IsSupported = true };
        var queries = SearchChecksProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetMembersAsync) => Task.FromResult(new MembersResult
            {
                Members =
                [
                    new MemberView
                    {
                        MembershipId = memberId,
                        AgentId = agentId,
                        Name = "Codex",
                        Role = "developer",
                        Responsibilities = "Verifier",
                        Permissions = [],
                        Archived = false,
                        Version = 1,
                        ActiveRunCount = 0
                    }
                ]
            }),
            _ => throw new NotSupportedException(method.Name)
        });
        var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.ListBrowserPreviewsAsync) => Task.FromResult<IReadOnlyList<BrowserPreviewView>>([]),
            nameof(IAdminService.GetBrowserSitesAsync) => backing.GetBrowserSitesAsync((Guid)args![0]!, (Guid)args[1]!, (Guid?)args[2], (CancellationToken)args[3]!),
            nameof(IAdminService.SetBrowserSitesAsync) => backing.SetBrowserSitesAsync((Guid)args![0]!, (SetBrowserSitesCommand)args[1]!, (CommandOptions)args[2]!, (CancellationToken)args[3]!),
            _ => throw new NotSupportedException(method.Name)
        });
        var events = SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(queries, commands, admin, events,
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverBrowserPreviews = true, ReceiverBrowserInteractive = true });

        var previewSource = new GatewayBrowserPreviewSource(gateway);
        var previewWindow = BrowserPreviewWindow.OpenWithSource(
            previewSource, projectId, branchId, "Empty Preview Sites", owner: null, autoPoll: false);
        previewWindow.ShowActivated = false;
        previewWindow.ShowInTaskbar = false;
        previewWindow.Left = -16000;
        previewWindow.Top = -16000;

        BrowserSitesWindow? sitesWindow = null;
        try
        {
            WaitFor(() => previewWindow.IsSitesButtonVisibleForTest && previewWindow.IsSitesButtonEnabledForTest,
                4000, () => "SitesButton enabled on empty preview window via GetMembersAsync fallback");
            previewWindow.OpenSitesWindowForTest();
            sitesWindow = Application.Current.Windows.OfType<BrowserSitesWindow>().Single();
            sitesWindow.Left = -16000;
            sitesWindow.Top = -16000;

            var vm = sitesWindow.ViewModelForTest;
            var addBtn = (Button)sitesWindow.FindName("AddSiteButton");
            WaitFor(() => !vm.IsBusy && vm.Rows.Count == 0 && addBtn.IsEnabled,
                4000, () => "empty sites loaded via GatewayBrowserSitesSource");

            InvokeButton(addBtn);
            WaitFor(() => vm.IsEditorOpen, 4000, () => "add opened editor");
            var dialog = sitesWindow.OwnedWindows.OfType<BrowserSiteEditorWindow>().Single();
            dialog.Left = -16000;
            dialog.Top = -16000;
            vm.SiteEditor!.Origin = "https://gateway-test.example.com";
            InvokeButton((Button)dialog.FindName("SaveButton"));
            WaitFor(() => !vm.IsSaving && !vm.IsEditorOpen && vm.Rows.Count == 1, 4000, () => "gateway saved rev 1");
            Assert(backing.SetCalls[^1].Command.Sites[0].ResourceOrigins.Count == 0, "gateway save sent empty resource origins");

            vm.Rows[0].RemoveCommand.Execute(null);
            WaitFor(() => !vm.IsSaving && vm.Rows.Count == 0 && backing.SetCalls.Count == 2, 4000, () => "gateway revoked rev 2");
            Assert(backing.SetCalls[^1].Command.Sites.Count == 0, "expected empty sites revocation through gateway source");
        }
        finally
        {
            sitesWindow?.Close();
            previewWindow.Close();
            Drain();
        }
    }

    private static void CheckMenuAndPermissionGates(Guid projectId, Guid branchId, Guid memberId)
    {
        var agentId = Guid.NewGuid();
        var branchesView = new ConversationBranchesView
        {
            ProjectId = projectId,
            ActiveBranchId = branchId,
            BranchRevision = 1,
            Branches =
            [
                new ConversationBranchView
                {
                    BranchId = branchId,
                    ProjectId = projectId,
                    Ordinal = 1,
                    Title = "主分支",
                    TitleIsCustom = false,
                    IsActive = true,
                    MessageCount = 0,
                    CreatedAt = DateTimeOffset.UtcNow,
                    LastActiveAt = DateTimeOffset.UtcNow,
                    Version = 1
                }
            ]
        };

        var queries = SearchChecksProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(branchesView),
            _ => throw new NotSupportedException(method.Name)
        });
        var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) => method.Name switch
        {
            nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView
            {
                ProjectId = projectId,
                UnsupportedMembershipIds = [],
                Items = []
            }),
            nameof(IAdminService.GetBranchPermissionSettingsAsync) => Task.FromResult(new BranchPermissionSettingsView
            {
                BranchId = branchId,
                DefaultPermissionMode = ReceiverPermissionModes.WorkspaceWrite,
                Version = 1,
                FollowerCount = 1,
                OverrideCount = 0,
                UnavailableCount = 0,
                Members = []
            }),
            _ => throw new NotSupportedException(method.Name)
        });
        var events = SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));

        foreach (var interactive in new[] { false, true })
        {
            var gateway = new ServiceGateway(queries, commands, admin, events,
                entries: new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverBrowserPreviews = true, ReceiverBrowserInteractive = interactive });
            var member = new MemberViewModel("Codex", "developer", Colors.SteelBlue, Colors.Teal, Presence.Idle, "", [])
            {
                AgentId = agentId,
                MembershipId = memberId
            };
            var group = new GroupViewModel("Gate Check", "Gate", [Colors.SteelBlue, Colors.Teal], [member], new FakeMessageChannel())
            {
                ProjectId = projectId
            };
            using var branches = new ConversationBranchesViewModel(gateway, projectId, group);
            group.SetBranches(branches);
            WaitTask(branches.RefreshAsync(), "branches refresh");

            Assert(branches.SupportsBrowserInteractive == interactive && branches.CanConfigureBrowserSites(member) == interactive,
                $"SupportsBrowserInteractive gate mismatch for {interactive}");

            var memberMenu = new ContextMenu();
            MemberMenu.Build(memberMenu, group, member, openDetail: null);
            var hasSitesItem = memberMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "授权浏览站点"));
            var hasEllipsisItem = memberMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "授权浏览站点…"));
            Assert(hasSitesItem == interactive && !hasEllipsisItem, $"MemberMenu sites item expected {interactive} without ellipsis, got {hasSitesItem}");

            var sessionMenu = PermissionMenu.BuildSessionMenu(branches.PermissionSettings, null,
                branches.CanConfigureBrowserSites() ? () => { } : null);
            var hasSessionSitesItem = sessionMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "授权浏览站点"));
            var hasSessionEllipsis = sessionMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "授权浏览站点…"));
            Assert(hasSessionSitesItem == interactive && !hasSessionEllipsis, $"PermissionMenu sites item expected {interactive} without ellipsis, got {hasSessionSitesItem}");
        }
    }

    private sealed class FakeMessageChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    private sealed class StreamLoopbackPreviewSource(RemoteServiceFactory remote, BrowserPreviewView preview) : IBrowserPreviewSource
    {
        public object ScopeIdentity => remote;
        public long Generation => 1;
        public bool SupportsStreaming => true;
        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserPreviewView>>([preview]);
        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPreviewFrameView?>(null);
        public async Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken) =>
            await remote.ConnectBrowserPreviewStreamAsync(projectId, branchId, previewId, cancellationToken);
    }

    private sealed class StaticBrowserPreviewSource(
        bool supportsBrowserSites,
        IBrowserSitesSource? sitesSource,
        IReadOnlyList<BrowserPreviewView> rows,
        Func<bool>? supportsWebsiteSettings = null,
        Action<string?>? onOpenWebsiteSettings = null,
        Action? onList = null,
        string? frameBase64 = null) : IBrowserPreviewSource
    {
        public object ScopeIdentity => this;
        public long Generation => 1;
        public bool SupportsBrowserSites => supportsBrowserSites;
        public bool SupportsWebsiteSettings => supportsWebsiteSettings?.Invoke() == true;
        public IBrowserSitesSource? CreateBrowserSitesSource() => sitesSource;
        public void OpenWebsiteSettings(string? siteOrigin) => onOpenWebsiteSettings?.Invoke(siteOrigin);
        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken)
        {
            onList?.Invoke();
            return Task.FromResult(rows);
        }
        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken)
        {
            if (frameBase64 is null || rows.FirstOrDefault(r => r.PreviewId == previewId) is not { } row)
                return Task.FromResult<BrowserPreviewFrameView?>(null);
            return Task.FromResult<BrowserPreviewFrameView?>(new BrowserPreviewFrameView(row, "image/png", frameBase64));
        }
    }

    private sealed class FakeBrowserSitesSource : IBrowserSitesSource
    {
        private readonly Dictionary<Guid, (long Revision, IReadOnlyList<BrowserSiteAuthorization> Sites)> store = [];
        private readonly Dictionary<Guid, BrowserSiteAccountChoice> accounts = [];
        private readonly Dictionary<Guid, IReadOnlyList<Guid>> friendDevices = [];
        public HashSet<Guid> FailLoadMembers { get; } = [];
        public object ScopeIdentity => this;
        public long Generation => 1;
        public bool IsSupported { get; init; } = true;
        public bool SupportsWebsiteAccounts { get; init; }
        public bool SupportsDeviceBindings { get; init; }
        public int GetCalls { get; private set; }
        public List<(SetBrowserSitesCommand Command, CommandOptions Options)> SetCalls { get; } = [];
        public List<(Guid EntryId, SaveKeyVaultGrantCommand Command)> SavedGrants { get; } = [];
        public List<(Guid EntryId, Guid GrantId)> RevokedGrants { get; } = [];

        public void Seed(Guid membershipId, long revision, IReadOnlyList<BrowserSiteAuthorization> sites) =>
            store[membershipId] = (revision, sites);

        public void AdvanceRevision(Guid membershipId, long newRevision, IReadOnlyList<BrowserSiteAuthorization> sites) =>
            store[membershipId] = (newRevision, sites);

        public void SeedWebsiteAccount(BrowserSiteAccountChoice account) =>
            accounts[account.EntryId] = account;

        public void SeedFriendDevices(Guid agentId, IReadOnlyList<Guid> deviceIds) =>
            friendDevices[agentId] = deviceIds;

        public void ClearGrants(Guid entryId)
        {
            if (accounts.TryGetValue(entryId, out var existing))
                accounts[entryId] = existing with { Grants = [] };
        }

        public Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(Guid projectId, Guid membershipId, Guid? branchId, CancellationToken cancellationToken)
        {
            GetCalls++;
            if (FailLoadMembers.Contains(membershipId))
                throw new InvalidOperationException("Simulated member load failure.");

            var entry = store.TryGetValue(membershipId, out var existing)
                ? existing
                : (0L, (IReadOnlyList<BrowserSiteAuthorization>)[]);
            return Task.FromResult(new BrowserSiteAuthorizationSetView
            {
                ProjectId = projectId,
                MembershipId = membershipId,
                BranchId = branchId ?? Guid.Empty,
                Revision = entry.Item1,
                Sites = entry.Item2
            });
        }

        public Task<CommandResult<BrowserSiteAuthorizationSetView>> SetBrowserSitesAsync(Guid projectId, SetBrowserSitesCommand command, CommandOptions options, CancellationToken cancellationToken)
        {
            SetCalls.Add((command, options));
            var existing = store.TryGetValue(command.MembershipId, out var found)
                ? found
                : (0L, (IReadOnlyList<BrowserSiteAuthorization>)[]);
            if (command.ExpectedRevision != existing.Item1)
            {
                throw new HarnessHubBusinessException(
                    BusinessErrorCodes.VersionConflict,
                    "已授权站点配置已更新，请刷新后重试。",
                    new Dictionary<string, object?> { ["latest_version"] = existing.Item1 });
            }

            var nextRev = existing.Item1 + 1;
            store[command.MembershipId] = (nextRev, command.Sites.ToArray());
            var view = new BrowserSiteAuthorizationSetView
            {
                ProjectId = projectId,
                MembershipId = command.MembershipId,
                BranchId = command.BranchId ?? Guid.Empty,
                Revision = nextRev,
                Sites = store[command.MembershipId].Sites
            };
            return Task.FromResult(new CommandResult<BrowserSiteAuthorizationSetView>
            {
                RequestId = Guid.NewGuid().ToString("N"),
                CommandId = Guid.NewGuid(),
                Data = view
            });
        }

        public Task<IReadOnlyList<BrowserSiteAccountChoice>> GetWebsiteAccountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserSiteAccountChoice>>(accounts.Values.ToArray());

        public Task<IReadOnlyList<Guid>> GetFriendReceiverConnectorIdsAsync(Guid projectId, Guid agentId, CancellationToken cancellationToken) =>
            Task.FromResult(friendDevices.TryGetValue(agentId, out var devices) ? devices : (IReadOnlyList<Guid>)[]);

        public Task SaveAccountGrantAsync(Guid entryId, SaveKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken)
        {
            SavedGrants.Add((entryId, command));
            if (accounts.TryGetValue(entryId, out var existing))
            {
                var nextGrants = existing.Grants.ToList();
                var deviceViews = (command.AllowedReceiverConnectorIds ?? [])
                    .Select(id => new KeyVaultGrantDeviceView { ConnectorId = id, InstallationId = Guid.NewGuid(), DisplayName = "Paired Device" })
                    .ToArray();
                nextGrants.Add(new KeyVaultGrantView
                {
                    GrantId = command.GrantId ?? Guid.NewGuid(),
                    EntryId = entryId,
                    Version = existing.EntryVersion + 1,
                    AgentId = command.AgentId,
                    ScopeKind = command.ScopeKind,
                    ProjectId = command.ProjectId,
                    BranchId = command.BranchId,
                    AllowedPurposes = command.AllowedPurposes,
                    ConsumerKey = command.ConsumerKey,
                    SiteOrigin = command.SiteOrigin,
                    Status = KeyVaultGrantStatuses.Active,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    DeviceBindings = deviceViews
                });
                accounts[entryId] = existing with { EntryVersion = existing.EntryVersion + 1, Grants = nextGrants };
            }
            return Task.CompletedTask;
        }

        public Task RevokeAccountGrantAsync(Guid entryId, Guid grantId, RevokeKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken)
        {
            RevokedGrants.Add((entryId, grantId));
            if (accounts.TryGetValue(entryId, out var existing))
            {
                accounts[entryId] = existing with
                {
                    Grants = existing.Grants.Where(grant => grant.GrantId != grantId).ToArray()
                };
            }
            return Task.CompletedTask;
        }
    }

    private sealed class LoopbackPreviewStreamServer : IDisposable
    {
        private readonly HttpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly TaskCompletionSource<WebSocket> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string BaseUrl { get; }
        public CancellationToken Token => cts.Token;

        public LoopbackPreviewStreamServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            BaseUrl = $"http://127.0.0.1:{port}";
            listener = new HttpListener();
            listener.Prefixes.Add(BaseUrl + "/");
            listener.Start();
            _ = AcceptLoopAsync();
        }

        public WebSocket WaitForClientConnection()
        {
            WaitFor(() => accepted.Task.IsCompleted, 4000, () => "WebSocket client accept");
            return accepted.Task.GetAwaiter().GetResult();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync();
                    if (context.Request.IsWebSocketRequest)
                    {
                        var wsContext = await context.AcceptWebSocketAsync(null);
                        accepted.TrySetResult(wsContext.WebSocket);
                    }
                    else
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (HttpListenerException) { }
        }

        public void Dispose()
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
            cts.Dispose();
        }
    }

    private static void SendJson(WebSocket socket, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, HarnessJson.Options));
        socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void SendFrame(WebSocket socket, uint frameSeq, int width, int height, bool jpeg)
    {
        var stride = width * 3;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = 0x44;
            pixels[i + 1] = 0x88;
            pixels[i + 2] = 0xCC;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        BitmapEncoder encoder = jpeg ? new JpegBitmapEncoder() : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        var encoded = ms.ToArray();

        var packet = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(
                Version: (byte)BrowserPreviewStreamProtocol.ProtocolVersion,
                Encoding: jpeg ? BrowserPreviewStreamProtocol.EncodingJpeg : BrowserPreviewStreamProtocol.EncodingPng,
                Flags: 0,
                Quality: 85,
                FrameSequence: frameSeq,
                TimestampMs: (uint)(Environment.TickCount64 & 0xFFFFFFFF),
                Width: (ushort)width,
                Height: (ushort)height),
            encoded);
        socket.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static async Task<string?> ReadJsonTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return result.MessageType == WebSocketMessageType.Text
                    ? Encoding.UTF8.GetString(ms.ToArray())
                    : null;
            }
        }
        return null;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void InvokeButton(Button button)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
        if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke)
        {
            invoke.Invoke();
        }
        else if (button.Command is { } command && command.CanExecute(button.CommandParameter))
        {
            command.Execute(button.CommandParameter);
        }
    }

    private static void SwitchPalette(string name)
    {
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
        });
    }

    private static void Save(FrameworkElement element, string? folder, string name)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        element.UpdateLayout();
        var width = (int)Math.Ceiling(element.ActualWidth);
        var height = (int)Math.Ceiling(element.ActualHeight);
        if (width <= 0 || height <= 0) return;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void WaitTask(Task task, string description, int timeoutMs = 4000)
    {
        WaitFor(() => task.IsCompleted, timeoutMs, () => description);
        task.GetAwaiter().GetResult();
    }

    private static void WaitFor(Func<bool> condition, int timeoutMs, Func<string> describe)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"Timed out waiting for {describe()}.");
            }
            Drain();
            Thread.Sleep(20);
        }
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

    private static void CheckWebsiteAccountsShortcut(string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        // 1) Legacy Hub capability gate hides WebsiteAccountsButton cleanly.
        var unsupportedWindow = BrowserPreviewWindow.OpenWithSource(
            new StaticBrowserPreviewSource(false, null, [], supportsWebsiteSettings: () => false),
            projectId,
            branchId,
            "Website Shortcut Unsupported",
            owner: null,
            autoPoll: false);
        unsupportedWindow.Left = -16000;
        unsupportedWindow.Top = -16000;
        try
        {
            Drain();
            Assert(!unsupportedWindow.IsWebsiteAccountsButtonVisibleForTest,
                "WebsiteAccountsButton must stay Collapsed when SupportsWebsiteSettings == false");
        }
        finally
        {
            unsupportedWindow.Close();
            Drain();
        }

        // 2) Supported empty state keeps WebsiteAccountsButton visible/enabled and forwards null SiteOrigin across Light/Dark + narrow 460px.
        var openedOrigins = new List<string?>();
        var emptySource = new StaticBrowserPreviewSource(
            false,
            null,
            [],
            supportsWebsiteSettings: () => true,
            onOpenWebsiteSettings: origin => openedOrigins.Add(origin));
        var emptyWindow = BrowserPreviewWindow.OpenWithSource(
            emptySource,
            projectId,
            branchId,
            "Website Shortcut Empty",
            owner: null,
            autoPoll: false);
        emptyWindow.Left = -16000;
        emptyWindow.Top = -16000;
        try
        {
            InvokeButton((Button)emptyWindow.FindName("RefreshButton")!);
            WaitFor(() => !string.IsNullOrEmpty(emptyWindow.EmptyTitleTextForTest), 4000, () => "empty state in BrowserPreviewWindow");
            Assert(emptyWindow.IsWebsiteAccountsButtonVisibleForTest && emptyWindow.IsWebsiteAccountsButtonEnabledForTest,
                "WebsiteAccountsButton must remain visible and enabled in empty preview state");
            Assert(!emptyWindow.IsSitesButtonVisibleForTest,
                "SitesButton must remain independent of WebsiteAccountsButton");

            var button = (Button)emptyWindow.FindName("WebsiteAccountsButton")!;
            InvokeButton(button);
            Drain();
            Assert(openedOrigins.Count == 1 && openedOrigins[0] is null,
                $"expected WebsiteAccountsButton in empty state to invoke settings with null origin; got count={openedOrigins.Count}");

            emptyWindow.Width = 460;
            Drain();
            emptyWindow.UpdateLayout();
            Assert(button.ActualWidth > 0 && button.ActualHeight > 0
                && button.TranslatePoint(new Point(button.ActualWidth, 0), emptyWindow).X <= emptyWindow.ActualWidth + 0.5,
                "WebsiteAccountsButton clipped beyond narrow 460px BrowserPreviewWindow in empty state");

            var darkPalette = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml")
            };
            Application.Current.Resources.MergedDictionaries.Add(darkPalette);
            try
            {
                Drain();
                emptyWindow.UpdateLayout();
                Assert(emptyWindow.IsWebsiteAccountsButtonVisibleForTest && button.ActualWidth > 0,
                    "WebsiteAccountsButton lost layout under Dark palette");
                Save(emptyWindow, screenshots, "browser-preview-website-shortcut-empty-dark.png");
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(darkPalette);
                Drain();
            }
        }
        finally
        {
            emptyWindow.Close();
            Drain();
        }

        // 3) Active preview passes SiteOrigin, keeps Takeover path intact, wraps in 460px, hides on capability loss, and disables on auth invalidation.
        var websiteSupported = true;
        var throwUnauthorized = false;
        openedOrigins.Clear();
        var activeRow = new BrowserPreviewView
        {
            PreviewId = Guid.NewGuid(),
            BranchId = branchId,
            MembershipId = memberId,
            AgentId = agentId,
            AgentName = "Codex",
            Sequence = 1,
            Width = 1280,
            Height = 720,
            Action = "open",
            Title = "Portal Login",
            Entry = "https://portal.example.com:8443/login",
            SiteOrigin = "https://portal.example.com:8443",
            UpdatedAt = DateTimeOffset.UtcNow,
            StreamCapable = true,
            ControlCapable = true
        };
        var tinyPngSource = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 32, 128, 224, 255 }, 4);
        var tinyPngEncoder = new PngBitmapEncoder();
        tinyPngEncoder.Frames.Add(BitmapFrame.Create(tinyPngSource));
        using var tinyPngStream = new MemoryStream();
        tinyPngEncoder.Save(tinyPngStream);
        var tinyPngBase64 = Convert.ToBase64String(tinyPngStream.ToArray());

        var activeSource = new StaticBrowserPreviewSource(
            true,
            new FakeBrowserSitesSource(),
            [activeRow],
            supportsWebsiteSettings: () => websiteSupported,
            onOpenWebsiteSettings: origin => openedOrigins.Add(origin),
            onList: () =>
            {
                if (throwUnauthorized)
                    throw new HarnessHubBusinessException(BusinessErrorCodes.DesktopUnauthorized, "synthetic");
            },
            frameBase64: tinyPngBase64);
        var activeWindow = BrowserPreviewWindow.OpenWithSource(
            activeSource,
            projectId,
            branchId,
            "Website Shortcut Active",
            owner: null,
            autoPoll: false);
        activeWindow.Left = -16000;
        activeWindow.Top = -16000;
        try
        {
            var refreshButton = (Button)activeWindow.FindName("RefreshButton")!;
            InvokeButton(refreshButton);
            WaitFor(() => activeWindow.CurrentPreviewIdForTest == activeRow.PreviewId, 4000, () => "active preview selection");
            var websiteButton = (Button)activeWindow.FindName("WebsiteAccountsButton")!;
            var takeoverButton = (Button)activeWindow.FindName("TakeoverToggleButton")!;

            Assert(activeWindow.IsWebsiteAccountsButtonVisibleForTest && activeWindow.IsWebsiteAccountsButtonEnabledForTest,
                "WebsiteAccountsButton must be enabled for an active preview");
            Assert(takeoverButton.Visibility == Visibility.Visible,
                "existing TakeoverToggleButton must remain visible alongside WebsiteAccountsButton");

            activeWindow.Width = 460;
            Drain();
            activeWindow.UpdateLayout();
            Assert(websiteButton.TranslatePoint(new Point(websiteButton.ActualWidth, 0), activeWindow).X <= activeWindow.ActualWidth + 0.5
                && takeoverButton.TranslatePoint(new Point(takeoverButton.ActualWidth, 0), activeWindow).X <= activeWindow.ActualWidth + 0.5,
                "BrowserPreviewWindow toolbar overflowed at 460px narrow width");
            Save(activeWindow, screenshots, "browser-preview-website-shortcut-narrow-light.png");

            InvokeButton(websiteButton);
            Drain();
            Assert(openedOrigins.Count == 1 && openedOrigins[0] == "https://portal.example.com:8443",
                $"expected active preview SiteOrigin 'https://portal.example.com:8443', got '{openedOrigins.FirstOrDefault()}'");

            websiteSupported = false;
            InvokeButton(refreshButton);
            WaitFor(() => !activeWindow.IsWebsiteAccountsButtonVisibleForTest, 4000, () => "WebsiteAccountsButton collapsed after capability drop");

            websiteSupported = true;
            InvokeButton(refreshButton);
            WaitFor(() => activeWindow.IsWebsiteAccountsButtonVisibleForTest && activeWindow.IsWebsiteAccountsButtonEnabledForTest,
                4000, () => "WebsiteAccountsButton restored when capability returns");

            throwUnauthorized = true;
            InvokeButton(refreshButton);
            WaitFor(() => !activeWindow.IsWebsiteAccountsButtonEnabledForTest, 4000, () => "WebsiteAccountsButton disabled on connection invalidation");
        }
        finally
        {
            activeWindow.Close();
            Drain();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("BrowserSitesChecks: " + message);
    }
}
