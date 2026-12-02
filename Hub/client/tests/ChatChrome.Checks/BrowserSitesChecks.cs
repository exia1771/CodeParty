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
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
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
            CheckBrowserSitesUiGateAndCasWorkflow(screenshots);
            CheckWebsiteAccountsShortcut(screenshots);
            Console.WriteLine("PASS: BrowserSitesChecks (layout-viewport-v1 Viewport state/stats + click scaling, DowngradeReason=legacy_viewer + EffectiveMaxFrameBytes auto-restore, sequence_gap queue abort, SupportsBrowserInteractive menu/toolbar gates, BrowserSitesWindow validation/CAS conflict/retry/revoke, WebsiteAccounts shortcut)");
        }
        finally
        {
            BrowserPreviewWindow.CloseAll();
            AppLocalization.Current.Apply(originalLanguage);
        }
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

    private static void CheckBrowserSitesUiGateAndCasWorkflow(string? screenshots)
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
            [new BrowserSiteMemberChoice(codexMemberId, "Codex", "Codex CLI")],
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
            var saveBtn = (Button)unsupportedWindow.FindName("SaveButton");
            Assert(banner.Visibility == Visibility.Visible && !addBtn.IsEnabled && !saveBtn.IsEnabled && unsupportedSitesSource.GetCalls == 0,
                "unsupported Hub must show banner, disable Add/Save, and never query backend");
        }
        finally
        {
            unsupportedWindow.Close();
            Drain();
        }

        // 2) Full interactive preview -> SitesButton -> BrowserSitesWindow lifecycle (validation, loopback allowed, CAS conflict, reload + retry, switch member + revoke).
        var sitesSource = new FakeBrowserSitesSource { IsSupported = true };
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
            sitesWindow = Application.Current.Windows.OfType<BrowserSitesWindow>().Single();
            sitesWindow.Left = -16000;
            sitesWindow.Top = -16000;

            var vm = sitesWindow.ViewModelForTest;
            var saveBtn = (Button)sitesWindow.FindName("SaveButton");
            var addBtn = (Button)sitesWindow.FindName("AddSiteButton");
            var reloadBtn = (Button)sitesWindow.FindName("ReloadButton");
            var errorText = (TextBlock)sitesWindow.FindName("ErrorText");
            var feedbackText = (TextBlock)sitesWindow.FindName("FeedbackText");
            var memberSelector = (ComboBox)sitesWindow.FindName("MemberSelector");
            WaitFor(() => vm.HasLoadedView && !vm.IsBusy && vm.Rows.Count == 1 && addBtn.IsEnabled,
                4000, () => $"sites loaded (count={vm.Rows.Count}, addEnabled={addBtn.IsEnabled})");
            Assert(ReferenceEquals(sitesWindow.Owner, previewWindow) && vm.SelectedMember?.MembershipId == codexMemberId,
                "SitesWindow should own to preview window and pre-select active preview friend");
            Assert(!saveBtn.IsEnabled && vm.RevisionLabel == "版本 #1", $"expected unmodified save disabled at rev 1; rev={vm.RevisionLabel}");

            // Add site and validate bad origin stays client-side cleanly.
            InvokeButton(addBtn);
            WaitFor(() => vm.Rows.Count == 2 && saveBtn.IsEnabled, 4000, () => "adding row enables Save");
            vm.Rows[1].Origin = "https://app.example.com/login?foo=1";
            WaitFor(() => saveBtn.IsEnabled, 4000, () => "save enabled for validation check");
            InvokeButton(saveBtn);
            Drain();
            Assert(sitesSource.SetCalls.Count == 0 && errorText.Visibility == Visibility.Visible && errorText.Text.Contains("格式无效", StringComparison.Ordinal),
                $"expected client origin format error without RPC call; calls={sitesSource.SetCalls.Count}, err='{errorText.Text}'");

            // Fix to loopback HTTP (allowed by client!) + duplicate resource + self resource, then simulate external CAS advancement to rev 2.
            vm.Rows[1].Origin = "http://127.0.0.1:4173/";
            vm.Rows[1].ResourceOriginsText = "http://127.0.0.1:4173, https://auth.example.com/\nhttps://auth.example.com";
            sitesSource.AdvanceRevision(codexMemberId, newRevision: 2,
            [
                new BrowserSiteAuthorization { Origin = "https://docs.example.com", ResourceOrigins = ["https://cdn.example.com"] },
                new BrowserSiteAuthorization { Origin = "https://status.example.com", ResourceOrigins = [] }
            ]);

            WaitFor(() => saveBtn.IsEnabled, 4000, () => "save enabled before CAS conflict");
            InvokeButton(saveBtn);
            WaitFor(() => !vm.IsBusy && !string.IsNullOrEmpty(errorText.Text) && reloadBtn.IsEnabled && !saveBtn.IsEnabled, 4000, () => "VersionConflict error");
            Assert(errorText.Text.Contains("#2", StringComparison.Ordinal),
                $"expected CAS conflict #2 message requiring reload; err='{errorText.Text}', saveEnabled={saveBtn.IsEnabled}");

            sitesWindow.UpdateLayout();
            Drain();
            Save(sitesWindow, screenshots, "browser-sites-conflict-light.png");
            SwitchPalette("Dark");
            Drain();
            Save(sitesWindow, screenshots, "browser-sites-conflict-dark.png");
            SwitchPalette("Light");
            Drain();

            // Refresh picks up rev #2 (including status.example.com), re-add loopback site, and save with ExpectedRevision == 2.
            InvokeButton(reloadBtn);
            WaitFor(() => vm.HasLoadedView && !vm.IsBusy && vm.RevisionLabel == "版本 #2" && vm.Rows.Count == 2 && addBtn.IsEnabled && !saveBtn.IsEnabled,
                4000, () => $"reload rev #2 (rev={vm.RevisionLabel}, rows={vm.Rows.Count}, addEnabled={addBtn.IsEnabled})");
            Assert(string.IsNullOrEmpty(vm.Error), "reload must clear error");

            InvokeButton(addBtn);
            WaitFor(() => vm.Rows.Count == 3 && saveBtn.IsEnabled, 4000, () => "add row after reload");
            vm.Rows[2].Origin = "http://127.0.0.1:4173/";
            vm.Rows[2].ResourceOriginsText = "http://127.0.0.1:4173, https://auth.example.com/\nhttps://auth.example.com";
            WaitFor(() => saveBtn.IsEnabled, 4000, () => "save enabled after edit");
            InvokeButton(saveBtn);
            WaitFor(() => !vm.IsBusy && vm.RevisionLabel == "版本 #3" && !saveBtn.IsEnabled, 4000, () => $"save rev #3 ({vm.RevisionLabel})");

            var savedCmd = sitesSource.SetCalls[^1].Command;
            Assert(savedCmd.ExpectedRevision == 2 && savedCmd.Sites.Count == 3 &&
                   savedCmd.Sites[2].Origin == "http://127.0.0.1:4173" &&
                   savedCmd.Sites[2].ResourceOrigins.SequenceEqual(["https://auth.example.com"]),
                $"unexpected saved CAS payload: rev={savedCmd.ExpectedRevision}, origin={savedCmd.Sites.LastOrDefault()?.Origin}");
            Assert(feedbackText.Visibility == Visibility.Visible && feedbackText.Text.Contains("已保存", StringComparison.Ordinal),
                $"expected save feedback & clean state, feedback='{feedbackText.Text}'");
            sitesWindow.UpdateLayout();
            Drain();
            Save(sitesWindow, screenshots, "browser-sites-saved-light.png");

            // Switch member to 哈基米, remove all sites, save empty array -> clear confirmation.
            memberSelector.SelectedIndex = 1;
            WaitFor(() => !vm.IsBusy && vm.SelectedMember?.MembershipId == geminiMemberId && vm.Rows.Count == 1 && vm.Rows[0].Origin == "https://mail.example.com",
                4000, () => "switched friend sites");
            vm.RemoveRow(vm.Rows[0]);
            WaitFor(() => vm.Rows.Count == 0 && saveBtn.IsEnabled, 4000, () => "deleting all rows enables Save");
            InvokeButton(saveBtn);
            WaitFor(() => !vm.IsBusy && vm.RevisionLabel == "版本 #2", 4000, () => "revoked all sites");
            Assert(sitesSource.SetCalls[^1].Command.Sites.Count == 0 && feedbackText.Text.Contains("清空并撤销", StringComparison.Ordinal),
                $"expected empty sites revocation confirmation, got '{feedbackText.Text}'");
        }
        finally
        {
            sitesWindow?.Close();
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
            var saveBtn = (Button)sitesWindow.FindName("SaveButton");
            WaitFor(() => vm.HasLoadedView && !vm.IsBusy && vm.Rows.Count == 0 && addBtn.IsEnabled,
                4000, () => "empty sites loaded via GatewayBrowserSitesSource");

            InvokeButton(addBtn);
            WaitFor(() => vm.Rows.Count == 1 && saveBtn.IsEnabled, 4000, () => "added row");
            vm.Rows[0].Origin = "https://gateway-test.example.com";
            WaitFor(() => saveBtn.IsEnabled, 4000, () => "save enabled");
            InvokeButton(saveBtn);
            WaitFor(() => !vm.IsBusy && vm.RevisionLabel == "版本 #1" && !saveBtn.IsEnabled, 4000, () => "gateway saved rev 1");

            vm.RemoveRow(vm.Rows[0]);
            WaitFor(() => vm.Rows.Count == 0 && saveBtn.IsEnabled, 4000, () => "removed row");
            InvokeButton(saveBtn);
            WaitFor(() => !vm.IsBusy && vm.RevisionLabel == "版本 #2" && backing.SetCalls.Count == 2, 4000, () => "gateway revoked rev 2");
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
            var hasSitesItem = memberMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "授权浏览站点…"));
            Assert(hasSitesItem == interactive, $"MemberMenu sites item expected {interactive}, got {hasSitesItem}");

            var sessionMenu = PermissionMenu.BuildSessionMenu(branches.PermissionSettings, null,
                branches.CanConfigureBrowserSites() ? () => { } : null);
            var hasSessionSitesItem = sessionMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "授权浏览站点…"));
            Assert(hasSessionSitesItem == interactive, $"PermissionMenu sites item expected {interactive}, got {hasSessionSitesItem}");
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
        public object ScopeIdentity => this;
        public long Generation => 1;
        public bool IsSupported { get; init; } = true;
        public int GetCalls { get; private set; }
        public List<(SetBrowserSitesCommand Command, CommandOptions Options)> SetCalls { get; } = [];

        public void Seed(Guid membershipId, long revision, IReadOnlyList<BrowserSiteAuthorization> sites) =>
            store[membershipId] = (revision, sites);

        public void AdvanceRevision(Guid membershipId, long newRevision, IReadOnlyList<BrowserSiteAuthorization> sites) =>
            store[membershipId] = (newRevision, sites);

        public Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(Guid projectId, Guid membershipId, Guid? branchId, CancellationToken cancellationToken)
        {
            GetCalls++;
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
