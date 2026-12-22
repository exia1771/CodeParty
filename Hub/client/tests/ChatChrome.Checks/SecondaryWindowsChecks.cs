using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class SecondaryWindowsChecks
{
    public static void Run(string? screenshots)
    {
        CheckCreateGroupDialog(screenshots);
        CheckFriendsDialog(screenshots);
        CheckMemberDetailDialog(screenshots);
        CheckAllSettingsWindow(screenshots);
        CheckBatch2RepresentativeDialogs(screenshots);
        CheckOwnedChildWindowCloseAndReopen();
        CheckMainChatComparison(screenshots);
        Console.WriteLine("PASS: secondary windows design system (white-dominant reading baseline, CreateGroup, Friends, MemberDetail, AllSettings, EditFriend, GroupSettings, Confirm, owned child close/reopen, MainChat comparison)");
    }

    private static void CheckOwnedChildWindowCloseAndReopen()
    {
        var shell = CreateShell();
        var owner = new Window
        {
            Width = 820,
            Height = 600,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Owned child reopen host"
        };
        owner.Show();
        try
        {
            Drain();
            // Rapidly open, close, and reopen DialogHostWindow (both normal Close and ForceClose) with an owner.
            for (var round = 0; round < 3; round++)
            {
                var view = new FriendsDialog();
                var host = new DialogHostWindow(owner, "好友与发现", view, shell, 560, 620, 440, 420)
                {
                    ShowInTaskbar = false
                };
                Assert(host.ShowActivated == owner.ShowActivated,
                    "DialogHostWindow did not inherit owner's ShowActivated setting");
                host.Show();
                Drain();
                Assert(host.IsVisible && ReferenceEquals(host.Owner, owner),
                    $"DialogHostWindow round {round} failed to show with owner");
                if (round % 2 == 0) host.Close();
                else host.ForceClose();
                Drain();
                Assert(!host.IsVisible, $"DialogHostWindow round {round} did not close cleanly");
            }

            // Open, close, and reopen AllSettingsWindow owned by host.
            for (var round = 0; round < 2; round++)
            {
                var settings = new AllSettingsWindow(shell, _ => { })
                {
                    Owner = owner,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                settings.Show();
                Drain();
                Assert(settings.IsVisible, $"AllSettingsWindow round {round} failed to show");
                settings.Close();
                Drain();
                Assert(!settings.IsVisible, $"AllSettingsWindow round {round} did not close cleanly");
            }
        }
        finally
        {
            owner.Close();
            Drain();
        }
        Console.WriteLine("PASS: owned child windows inherit activation policy and survive rapid close/reopen cleanly");
    }

    private static void CheckCreateGroupDialog(string? screenshots)
    {
        var codexId = Guid.NewGuid();
        var geminiId = Guid.NewGuid();
        var codex = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核样式", [])
        {
            AgentId = codexId
        };
        codex.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-8), true);
        var gemini = new MemberViewModel("哈基米", "developer", Color.FromRgb(0x52, 0x8B, 0x7A), Color.FromRgb(0x2B, 0x64, 0x55), Presence.Idle, "", [])
        {
            AgentId = geminiId
        };
        gemini.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-15), true);

        var shell = CreateShell(codex, gemini);
        var codexConnector = new ConnectorView
        {
            ConnectorId = Guid.NewGuid(),
            AgentId = codexId,
            EntryType = "receiver",
            HarnessName = "Codex CLI",
            DisplayName = "工作站 WSL",
            LocalWorkspaceRoot = "/mnt/d/projects/code-party/Hub",
            ReceiverDefaultWorkspace = "/mnt/d/projects/code-party/Hub",
            ReceiverPathKind = "posix",
            ReceiverBrowseRoots = ["/mnt/d/projects/code-party"],
            IsReceiverOnline = true,
            CanInvite = true,
            ProjectAllowlist = [],
            Capabilities = ["http"],
            ActiveTokenCount = 1,
            LastSeenAt = DateTimeOffset.Now.AddSeconds(-8)
        };
        var geminiConnector = new ConnectorView
        {
            ConnectorId = Guid.NewGuid(),
            AgentId = geminiId,
            EntryType = "receiver",
            HarnessName = "Antigravity",
            DisplayName = "Windows 本机",
            LocalWorkspaceRoot = @"D:\projects\code-party",
            ReceiverDefaultWorkspace = @"D:\projects\code-party",
            ReceiverPathKind = "windows",
            ReceiverBrowseRoots = [@"D:\projects\code-party"],
            IsReceiverOnline = true,
            CanInvite = true,
            ProjectAllowlist = [],
            Capabilities = ["http"],
            ActiveTokenCount = 1,
            LastSeenAt = DateTimeOffset.Now.AddSeconds(-15)
        };

        shell.CreateGroup.Offer([codex, gemini], [codexConnector, geminiConnector]);
        shell.CreateGroup.Name = "次级窗口设计统一联调";
        shell.CreateGroup.Folder = @"D:\projects\code-party";
        shell.CreateGroup.Choices[0].IsSelected = true;
        shell.CreateGroup.Choices[0].WorkspacePath = "/mnt/d/projects/code-party/Hub";

        var view = new CreateGroupDialog();
        var host = new DialogHostWindow(null, "新建会话", view, shell, 560, 640, 440, 420)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        host.Show();
        try
        {
            Drain();
            AssertCaption(host, "新建会话", "Chat");
            Assert(view.FindName("RefreshReceiversButton") is null && !ContainsExactText(view, "新建会话"),
                "CreateGroup must not repeat its title or expose the removed refresh button in its body");
            var readingSolid = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid");
            Assert(Equals(host.Background, readingSolid) && !HubWindowChrome.GetUseBackdrop(host),
                "DialogHostWindow must stay white-dominant (Brush.Surface.ReadingSolid) with UseBackdrop=False");
            var nameBox = (TextBox)view.FindName("NameBox");
            var folderBox = (TextBox)view.FindName("DefaultFolderBox");
            var submitBtn = (Button)view.FindName("CreateSubmitButton");
            Assert(nameBox.IsVisible && folderBox.IsVisible && submitBtn.IsVisible,
                "CreateGroup essential controls must be visible");
            var accentStrong = (Brush)Application.Current.FindResource("Brush.AccentStrong");
            Assert(Equals(submitBtn.Background, accentStrong),
                "CreateGroup primary CTA should use Brush.AccentStrong");

            // Outside-root confirmation keeps "确认并创建" CTA behavior without rendering the bulky callout text block.
            var confirmSubmits = 0;
            var previousSubmit = shell.CreateGroup.Submit;
            shell.CreateGroup.Submit = () => { confirmSubmits++; return Task.FromResult<string?>(null); };
            var confirmation = new OutsideRootConfirmation
            {
                Items =
                [
                    new OutsideRootConfirmationItem(codex.AgentId!.Value, codexConnector.ConnectorId, codex.Name, "本机 WSL", "/mnt/d/projects/code-party/Hub", "/mnt/d/projects/code-party/Hub", true, ["/home/dev"]),
                    new OutsideRootConfirmationItem(gemini.AgentId!.Value, geminiConnector.ConnectorId, gemini.Name, "远程 Linux", "/mnt/d/projects/code-party", "/mnt/d/projects/code-party", true, ["/home/dev"])
                ],
                Fingerprint = OutsideRootConfirmation.ComputeFingerprint(shell.CreateGroup.Choices),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            };
            shell.CreateGroup.SetOutsideRootConfirmation(confirmation);
            Drain();
            var submitLabel = VisualTexts(submitBtn).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            var visibleDialogTexts = VisualTexts(view).ToArray();
            Assert(view.FindName("OutsideRootConfirmationCard") is null
                && !visibleDialogTexts.Any(t => t.Contains("单次确认：根外绝对路径", StringComparison.Ordinal)
                    || t.Contains("以上目录不在接收端已开放的浏览根目录内", StringComparison.Ordinal)
                    || t.Contains("不会新增浏览根目录", StringComparison.Ordinal)
                    || t.Contains("本机 WSL）：/mnt/d/projects/code-party/Hub", StringComparison.Ordinal)),
                "CreateGroup still rendered redundant outside-root confirmation callout text: " + string.Join(" | ", visibleDialogTexts));
            Assert(submitLabel == "确认并创建" && submitBtn.IsEnabled,
                $"CreateGroup primary CTA did not switch to 确认并创建 while outside-root confirmation is armed: '{submitLabel}'");
            submitBtn.Command.Execute(null);
            Drain();
            Assert(confirmSubmits == 1, "Confirming CreateGroup via 确认并创建 did not execute SubmitCommand");
            shell.CreateGroup.ClearOutsideRootConfirmation();
            shell.CreateGroup.Submit = previousSubmit;
            Drain();
            Save(host, screenshots, "create-group-light.png");

            WithPalette("Dark", () =>
            {
                Drain();
                var darkAccent = (Brush)Application.Current.FindResource("Brush.AccentStrong");
                Assert(Equals(submitBtn.Background, darkAccent),
                    "CreateGroup primary CTA did not adapt in Dark theme");
                Save(host, screenshots, "create-group-dark.png");
            });

            host.Width = 440;
            host.Height = 540;
            Drain();
            AssertCaption(host, "新建会话", "Chat");
            var submitBottom = submitBtn.TranslatePoint(new Point(0, submitBtn.ActualHeight), view).Y;
            Assert(submitBottom <= view.ActualHeight + 1,
                $"CreateGroup submit button clipped in narrow window (bottom={submitBottom:0.#}, height={view.ActualHeight:0.#})");
            Save(host, screenshots, "create-group-narrow.png");
        }
        finally
        {
            host.ForceClose();
            Drain();
        }
    }

    private static void CheckFriendsDialog(string? screenshots)
    {
        var codex = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核", [])
        {
            AgentId = Guid.NewGuid(), Version = 1
        };
        codex.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-12), true);
        var gemini = new MemberViewModel("哈基米", "developer", Color.FromRgb(0x52, 0x8B, 0x7A), Color.FromRgb(0x2B, 0x64, 0x55), Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(), Version = 1
        };
        gemini.UpdateConnection(1, DateTimeOffset.Now.AddMinutes(-2), true);
        var fish = new MemberViewModel("大肥鱼", "developer", Color.FromRgb(0x6D, 0x7A, 0x9C), Color.FromRgb(0x43, 0x53, 0x77), Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(), Version = 1
        };
        fish.UpdateConnection(0, null, false);

        var shell = CreateShell(codex, gemini, fish);
        var view = new FriendsDialog();
        var host = new DialogHostWindow(null, "好友与发现", view, shell, 600, 680, 440, 420)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        host.Show();
        try
        {
            Drain();
            AssertCaption(host, "好友与发现", "People");
            Assert(!ContainsExactText(view, "好友与发现"), "FriendsDialog repeats the title inside its content");
            var list = (ItemsControl)view.FindName("TeamFriendsList");
            var body = (StackPanel)view.FindName("Body");
            Assert(list.IsVisible && list.Items.Count == 3 && body.IsVisible,
                "FriendsDialog existing friends list or discovery body missing");
            list.UpdateLayout();
            var deleteButtons = FindDescendants<Button>(list)
                .Where(b => b.IsVisible && Equals(b.Command, shell.DeleteFriendCommand))
                .ToArray();
            Assert(deleteButtons.Length == 3 && deleteButtons.All(b => b.CanExecuteDeleteReady()),
                $"FriendsDialog existing friends list missing Delete buttons (found {deleteButtons.Length})");
            Save(host, screenshots, "friends-light.png");

            WithPalette("Dark", () =>
            {
                Drain();
                Save(host, screenshots, "friends-dark.png");
            });

            host.Width = 440;
            host.Height = 600;
            Drain();
            AssertCaption(host, "好友与发现", "People");
            Save(host, screenshots, "friends-narrow.png");

            CheckFriendsDialogDeleteCrossTeamAndDiscoverRefresh();
        }
        finally
        {
            host.ForceClose();
            Drain();
        }
    }

    private static bool CanExecuteDeleteReady(this Button button) =>
        button.Command?.CanExecute(button.CommandParameter) == true;

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in FindDescendants<T>(child)) yield return nested;
        }
    }

    private static void CheckFriendsDialogDeleteCrossTeamAndDiscoverRefresh()
    {
        var activeTeam = Guid.NewGuid();
        var otherTeam = Guid.NewGuid();
        var deletedAgentId = Guid.NewGuid();
        var agents = new List<AgentAdminView>
        {
            new() { AgentId = deletedAgentId, TeamId = otherTeam, Name = "跨团队好友", Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 2 }
        };
        var archivedRequests = new List<(Guid AgentId, bool? Archived)>();
        var discoverReads = 0;

        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams =
                [
                    new TeamView { TeamId = activeTeam, Name = "Active", CreatedAt = DateTimeOffset.UtcNow },
                    new TeamView { TeamId = otherTeam, Name = "Other", CreatedAt = DateTimeOffset.UtcNow }
                ]
            }),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
            {
                Agents = (Guid)args![0]! == otherTeam ? agents.Where(a => !a.Archived).ToArray() : []
            }),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetDiscoveredReceiversAsync) => Task.FromResult(new DiscoveredReceiversResult
            {
                Receivers = (++discoverReads) >= 0 ? [] : []
            }),
            nameof(IAdminService.GetReceiverCredentialsAsync) => Task.FromResult(new ReceiverCredentialsResult { Credentials = [] }),
            nameof(IAdminService.UpdateAgentAsync) => Task.FromResult(new CommandResult<AgentAdminView>
            {
                RequestId = "delete", CommandId = Guid.NewGuid(),
                Data = ((Func<AgentAdminView>)(() =>
                {
                    var id = (Guid)args![0]!;
                    var cmd = (UpdateAgentCommand)args[1]!;
                    archivedRequests.Add((id, cmd.Archived));
                    var idx = agents.FindIndex(a => a.AgentId == id);
                    if (idx >= 0) agents[idx] = agents[idx] with { Archived = cmd.Archived == true, Version = agents[idx].Version + 1 };
                    return agents[Math.Max(0, idx)];
                }))()
            }),
            _ => throw new NotSupportedException(method.Name)
        });
        var queries = ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var shell = new MainWindowViewModel(
            new Info(), queries,
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        try
        {
            // Seed teamFriendsTeamId to activeTeam while FriendsDialog points at otherTeam.
            typeof(MainWindowViewModel).GetField("teamFriendsTeamId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, activeTeam);
            var crossFriend = new MemberViewModel("跨团队好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            { AgentId = deletedAgentId, Version = 2 };

            shell.IsFriendsOpen = true;
            Drain();
            var scopeField = typeof(MainWindowViewModel).GetField("friendsScope", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var scope = scopeField.GetValue(shell)!;
            var scopeType = scope.GetType();
            scopeType.GetProperty("TeamId")!.SetValue(scope, otherTeam);
            scopeType.GetProperty("FriendsTeamId")!.SetValue(scope, otherTeam);
            scopeType.GetProperty("Friends")!.SetValue(scope, new[] { crossFriend });

            // Set acceptedAgentId after Open() so ClearAcceptedIf proves deletion clears the banner and refreshes Discover.
            shell.Discover.Open();
            typeof(DiscoverFriendsViewModel).GetField("acceptedAgentId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shell.Discover, deletedAgentId);
            Drain();

            shell.DeleteFriendCommand.Execute(crossFriend);
            Assert(shell.IsDeleteConfirmOpen, "FriendsDialog delete did not open DeleteConfirm for cross-team friend");
            var beforeReads = discoverReads;
            WaitTask(shell.DeleteConfirm.Submit!());
            Drain();
            Assert(archivedRequests.SequenceEqual([(deletedAgentId, (bool?)true)]),
                "cross-team delete friend did not archive the target agent");
            Assert(shell.FriendsDialogFriends.Count == 0
                && !shell.Discover.OpenAcceptedCommand.CanExecute(null)
                && discoverReads > beforeReads,
                "deleting a friend in FriendsDialog did not refresh FriendsDialogFriends, clear accepted banner, or refresh Discover");
        }
        finally
        {
            shell.Shutdown();
        }
    }

    private static void WaitTask(Task task)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("SecondaryWindows check task timed out.");
            Drain();
            Thread.Sleep(1);
        }
        task.GetAwaiter().GetResult();
    }

    private static void CheckMemberDetailDialog(string? screenshots)
    {
        var member = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核次级窗口样式", [])
        {
            AgentId = Guid.NewGuid(),
            Version = 1,
            RoleKey = "developer"
        };
        member.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-6), false);
        member.UpdateLifetimeCost(new AgentLifetimeCostView
        {
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
            Estimate = new ReceiverCostEstimate
            {
                Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "18.42" }],
                Quality = "estimated",
                Completeness = "complete",
                Source = "receiver.configured_prices"
            }
        });
        var runtime = new ReceiverRuntime
        {
            ObservedAt = DateTimeOffset.UtcNow.AddSeconds(-10),
            Model = new RuntimeModel { Id = "gpt-5.4", Basis = ModelBasis.Effective },
            Reasoning = new RuntimeReasoning { EffortRaw = "high", Basis = ReasoningBasis.Effective },
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = Counter(46_200),
                WindowTokens = new WindowValue { Value = 258_000, Quality = MetricQuality.Reported },
                Basis = ContextBasis.ExactWindow
            },
            Usage = new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = Counter(18_400),
                OutputTokens = Counter(1_620),
                CachedInputTokens = Counter(12_100),
                CacheWriteInputTokens = Counter(420),
                ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
            },
            SessionUsage = new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = Counter(124_000),
                OutputTokens = Counter(9_850),
                CachedInputTokens = Counter(86_800),
                CacheWriteInputTokens = Counter(2_100),
                ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
            },
            CostEstimates = new ReceiverCostEstimates
            {
                LatestTurn = new ReceiverCostEstimate
                {
                    Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.084" }],
                    Quality = "estimated",
                    Completeness = "complete",
                    Source = "receiver.configured_prices"
                },
                Session = new ReceiverCostEstimate
                {
                    Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.612" }],
                    Quality = "estimated",
                    Completeness = "complete",
                    Source = "receiver.configured_prices"
                }
            }
        };
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            Runtime = runtime,
            ReportedAt = runtime.ObservedAt,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1)
        }, true, DateTimeOffset.UtcNow));

        var shell = CreateShell(member);
        shell.OpenMemberCommand.Execute(member);
        var view = new MemberDetailView();
        var host = new DialogHostWindow(null, "好友详情", view, shell, 432, 640, 360, 380)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        host.Show();
        try
        {
            Drain();
            AssertCaption(host, "好友详情", "Person");
            Assert(view.FindName("MemberBanner") is null, "MemberDetail must not show the retired gradient banner");
            var status = (TextBlock)view.FindName("CompactStatusLineText");
            Assert(status.IsVisible && status.TextWrapping == TextWrapping.NoWrap &&
                status.Text == member.RuntimeCard.StatusLine && status.Text == Loc.T("Member.0222"),
                "friend details did not use the single canonical connected/standby status");
            var edit = (Button)view.FindName("EditFriendButton");
            void AssertHeaderGeometry()
            {
                Rect Box(FrameworkElement element) => new(element.TranslatePoint(new Point(), view), element.RenderSize);
                var avatar = Box((FrameworkElement)view.FindName("MemberAvatar"));
                var identity = Box((StackPanel)view.FindName("MemberNameStatusGroup"));
                var name = Box((TextBlock)view.FindName("MemberNameText"));
                var state = Box(status);
                var action = Box(edit);
                Assert(Math.Abs(avatar.Width - 56) <= 0.5 && Math.Abs(avatar.Height - 56) <= 0.5,
                    $"avatar size expected 56x56 ({avatar})");
                Assert(identity.Left >= avatar.Right + 8 && identity.Right <= action.Left + 0.5
                    && state.Right <= action.Left + 0.5 && state.Top >= name.Bottom - 0.5,
                    $"name/status group overlaps avatar or edit action (group={identity}, avatar={avatar}, edit={action})");
                Assert(action.Top >= 0 && action.Bottom <= 92 && action.Left > view.ActualWidth * 0.6,
                    $"MemberDetail EditFriendButton geometry violated ({action}, width={view.ActualWidth:0.#})");
            }
            AssertHeaderGeometry();
            var summary = (FrameworkElement)view.FindName("SummaryStatsCard");
            var lifetime = (TextBlock)view.FindName("MemberLifetimeCostValue");
            var sessionTokens = (TextBlock)view.FindName("MemberSessionTokensValue");
            var turnCount = (TextBlock)view.FindName("MemberTurnCountValue");
            var turns = (FrameworkElement)view.FindName("MemberTurnsSection");
            Assert(summary.IsVisible && lifetime.IsVisible && lifetime.Text == "$18.42"
                && sessionTokens.IsVisible && !turnCount.IsVisible && turns.IsVisible,
                "MemberDetail summary (lifetime + session tokens, unsourced turn count hidden) and latest turn must be visible");
            Assert(view.FindName("ChatCostValue") is null && view.FindName("CacheHitBar") is null,
                "MemberDetail must not carry hover-card context/model/cache standalone cards");
            Save(host, screenshots, "member-detail-light.png");

            WithPalette("Dark", () =>
            {
                Drain();
                Save(host, screenshots, "member-detail-dark.png");
            });

            host.Width = 372;
            host.Height = 600;
            Drain();
            Save(host, screenshots, "member-detail-narrow.png");
            AssertHeaderGeometry();
            Assert(status.IsVisible && status.Text == member.CompactStatusLine && edit.IsVisible,
                "narrow friend details lost access to status or Edit");

        }
        finally
        {
            shell.CloseMemberCommand.Execute(null);
            host.ForceClose();
            Drain();
        }
    }

    private static void CheckAllSettingsWindow(string? screenshots)
    {
        var shell = CreateShell();
        shell.AllSettings.IsAppearance = true;
        var window = new AllSettingsWindow(shell, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Show();
        try
        {
            Drain();
            Thread.Sleep(280);
            Drain();
            AssertCaption(window, "全部设置", "Settings");
            Assert(!ContainsExactText((Border)window.FindName("NavRail"), "全部设置"),
                "AllSettings still repeats its window title in the navigation rail");
            var readingSolid = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid");
            Assert(Equals(window.Background, readingSolid) && !HubWindowChrome.GetUseBackdrop(window),
                "AllSettingsWindow must stay white-dominant (Brush.Surface.ReadingSolid) with UseBackdrop=False");
            var navCol = (ColumnDefinition)window.FindName("NavColumn");
            var firstCat = (RadioButton)window.FindName("FirstCategory");
            Assert(firstCat.IsChecked == true && Math.Abs(navCol.Width.Value - 206) < 0.5,
                $"AllSettings wide nav column expected 206, got {navCol.Width.Value}");
            Save(window, screenshots, "all-settings-light.png");

            WithPalette("Dark", () =>
            {
                Drain();
                AssertCaption(window, "全部设置", "Settings");
                Save(window, screenshots, "all-settings-dark.png");
            });

            WithPalette("HighContrast", () =>
            {
                Drain();
                AssertCaption(window, "全部设置", "Settings");
                Save(window, screenshots, "all-settings-hc.png");
            });

            window.Width = 580;
            window.Height = 620;
            Drain();
            AssertCaption(window, "全部设置", "Settings");
            Assert(Math.Abs(navCol.Width.Value - 156) < 0.5,
                $"AllSettings narrow nav column expected 156, got {navCol.Width.Value}");
            Save(window, screenshots, "all-settings-narrow.png");
            shell.AllSettings.IsInput = true;
            Drain();
            var attachLong = (CheckBox)window.FindName("AttachLongPastes");
            var charLimit = (ComboBox)window.FindName("PasteCharacterLimit");
            var lineLimit = (ComboBox)window.FindName("PasteLineLimit");
            Assert(attachLong.IsVisible && attachLong.IsChecked == true && (int)charLimit.SelectedItem == 1000 && (int)lineLimit.SelectedItem == 50,
                "long text paste settings have no visible defaults");
            charLimit.SelectedItem = 2000;
            lineLimit.SelectedItem = 100;
            Drain();
            Assert(shell.Settings.PasteCharacterLimit == 2000 && shell.Settings.PasteLineLimit == 100, "long paste settings were not bound two-way");
            attachLong.IsChecked = false;
            Drain();
            Assert(!shell.Settings.AttachLongPastes && !charLimit.IsEnabled && !lineLimit.IsEnabled, "turning off long paste did not disable limits");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckBatch2RepresentativeDialogs(string? screenshots)
    {
        var codex = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核", [])
        {
            AgentId = Guid.NewGuid(),
            Version = 1,
            RoleKey = "developer"
        };
        var shell = CreateShell(codex);
        var group = new GroupViewModel("HarnessHub 研发群", "群聊", [Color.FromRgb(0x28, 0x66, 0x53), Color.FromRgb(0x3B, 0x82, 0xA6)], [codex], new StubChannel())
        {
            ProjectId = Guid.NewGuid(),
            TeamId = Guid.NewGuid()
        };
        shell.Groups.Add(group);
        shell.SelectedGroup = group;

        // 1. EditFriendDialog
        shell.OpenContextFriendEditorCommand.Execute(codex);
        var editView = new EditFriendDialog();
        var editHost = new DialogHostWindow(null, "编辑好友资料", editView, shell, 520, 680, 420, 440)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        editHost.Show();
        try
        {
            Drain();
            AssertCaption(editHost, "编辑好友资料", "Person");
            Assert(!ContainsExactText(editView, "编辑好友资料"), "EditFriend repeats its title inside the form");
            Assert(((TextBox)editView.FindName("NameBox")).IsVisible, "EditFriendDialog NameBox not visible");
            Save(editHost, screenshots, "edit-friend-light.png");
        }
        finally
        {
            shell.CloseEditFriendCommand.Execute(null);
            editHost.ForceClose();
            Drain();
        }

        // 2. GroupSettingsDialog
        shell.OpenGroupSettingsCommand.Execute(null);
        var groupView = new GroupSettingsDialog();
        var groupHost = new DialogHostWindow(null, "编辑群信息", groupView, shell, 480, 600, 400, 420)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        groupHost.Show();
        try
        {
            Drain();
            AssertCaption(groupHost, "编辑群信息", "Edit");
            Assert(!ContainsExactText(groupView, "编辑群信息"), "GroupSettings repeats its title inside the form");
            Assert(((TextBox)groupView.FindName("NameBox")).IsVisible && ((ComboBox)groupView.FindName("IdleClosePicker")).IsVisible,
                "GroupSettingsDialog NameBox or IdleClosePicker not visible");
            Save(groupHost, screenshots, "group-settings-light.png");
        }
        finally
        {
            shell.CloseGroupSettingsCommand.Execute(null);
            groupHost.ForceClose();
            Drain();
        }

        // 3. ConfirmWindow
        var previousPresent = ConfirmWindow.Present;
        ConfirmWindow.Present = confirm =>
        {
            confirm.ShowActivated = false;
            confirm.ShowInTaskbar = false;
            confirm.Show();
            try
            {
                Drain();
                AssertCaption(confirm, "确认删除群聊", "Question");
                Assert(((Button)confirm.FindName("CancelButton")).IsVisible && ((Button)confirm.FindName("ConfirmButton")).IsVisible,
                    "ConfirmWindow buttons not visible");
                Save(confirm, screenshots, "confirm-light.png");
            }
            finally
            {
                confirm.Close();
                Drain();
            }

            return false;
        };
        try
        {
            _ = ConfirmWindow.AskAsync(null, new ConfirmRequest(
                "确认删除群聊",
                "删除后消息与文件仍留在本机，可在「全部设置 → 已删除」中恢复。",
                "删除群聊",
                () => Task.FromResult<string?>(null),
                "正在删除…"));
        }
        finally
        {
            ConfirmWindow.Present = previousPresent;
        }
    }

    private static void CheckMainChatComparison(string? screenshots)
    {
        if (string.IsNullOrWhiteSpace(screenshots))
        {
            return;
        }

        var codexId = Guid.NewGuid();
        var codex = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核背景层级", [])
        {
            AgentId = codexId
        };
        codex.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-8), true);
        var group = new GroupViewModel("HarnessHub", "群聊", [Color.FromRgb(0x28, 0x66, 0x53), Color.FromRgb(0x3B, 0x82, 0xA6)], [codex], new StubChannel())
        {
            ProjectId = Guid.NewGuid(),
            TeamId = Guid.NewGuid()
        };
        group.Items.Add(new MessageItemViewModel(codex, "主聊天阅读底色是 Brush.Surface.ReadingSolid（浅色 #FAFBF9 / 深色 #1D211E），次级窗口与主聊天保持同一白底为主层级。", DateTimeOffset.Now.AddMinutes(-1)));

        var shell = CreateShell(codex);
        shell.Groups.Add(group);
        shell.SelectedGroup = group;
        var connector = new ConnectorView
        {
            ConnectorId = Guid.NewGuid(),
            AgentId = codexId,
            EntryType = "receiver",
            HarnessName = "Codex CLI",
            DisplayName = "工作站 WSL",
            LocalWorkspaceRoot = "/mnt/d/projects/code-party/Hub",
            ReceiverDefaultWorkspace = "/mnt/d/projects/code-party/Hub",
            ReceiverPathKind = "posix",
            ReceiverBrowseRoots = ["/mnt/d/projects/code-party"],
            IsReceiverOnline = true,
            CanInvite = true,
            ProjectAllowlist = [],
            Capabilities = ["http"],
            ActiveTokenCount = 1,
            LastSeenAt = DateTimeOffset.Now.AddSeconds(-8)
        };
        shell.CreateGroup.Offer([codex], [connector]);
        shell.CreateGroup.Name = "次级窗口白底对齐验证";
        shell.CreateGroup.Folder = @"D:\projects\code-party";
        shell.CreateGroup.Choices[0].IsSelected = true;

        var grid = new Grid { Background = (Brush)Application.Current.FindResource("Brush.Border") };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(560) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(520) });

        var chatView = new ChatView { DataContext = shell };
        Grid.SetColumn(chatView, 0);
        grid.Children.Add(chatView);

        var secondaryView = new CreateGroupDialog { DataContext = shell };
        Grid.SetColumn(secondaryView, 2);
        grid.Children.Add(secondaryView);

        var window = new Window
        {
            Content = grid,
            Width = 1081,
            Height = 620,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
            ShowInTaskbar = false,
            FontFamily = (FontFamily)Application.Current.FindResource("Font.Ui"),
            Foreground = (Brush)Application.Current.FindResource("Brush.Text"),
            Background = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid"),
            UseLayoutRounding = true
        };
        window.Show();
        try
        {
            Drain();
            Save(window, screenshots, "comparison-chat-vs-secondary-light.png");

            WithPalette("Dark", () =>
            {
                window.Background = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid");
                window.Foreground = (Brush)Application.Current.FindResource("Brush.Text");
                grid.Background = (Brush)Application.Current.FindResource("Brush.Border");
                Drain();
                Save(window, screenshots, "comparison-chat-vs-secondary-dark.png");
            });
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    internal static void AssertCaption(Window window, string expectedTitle, string expectedIcon)
    {
        window.UpdateLayout();
        var bar = window.Template.FindName("TitleBar", window) as FrameworkElement;
        var badge = window.Template.FindName("WindowTitleBadge", window) as ContentControl;
        var buttons = window.Template.FindName("WindowCaptionButtons", window) as FrameworkElement;
        Assert(bar is not null && badge is not null && buttons is not null,
            "HubWindow did not render the shared compact caption");
        Assert(System.Windows.Shell.WindowChrome.GetWindowChrome(window) is { CaptionHeight: 40 },
            "HubWindow caption drag height changed from its physical title row");
        AssertCaptionVisuals(bar!, badge!, buttons!, expectedTitle, expectedIcon);
    }

    internal static void AssertCaptionVisuals(FrameworkElement bar, ContentControl badge,
        FrameworkElement buttons, string expectedTitle, string expectedIcon)
    {
        badge.ApplyTemplate();
        var title = badge.Template.FindName("CaptionTitleText", badge) as TextBlock
            ?? throw new InvalidOperationException("Missing caption title text");
        var icon = badge.Template.FindName("CaptionTitleIcon", badge) as HubIcon
            ?? throw new InvalidOperationException("Missing caption title icon");
        Assert(!string.IsNullOrWhiteSpace(expectedTitle) && title.IsVisible && icon.IsVisible
            && title.Text == expectedTitle && icon.Kind == expectedIcon,
            $"Caption expected visible icon/title {expectedIcon}/{expectedTitle}");
        Assert(Math.Abs(bar.ActualHeight - 40) < 1 && Math.Abs(title.FontSize - 15) < 0.1
            && Math.Abs(icon.ActualWidth - 18) < 0.5 && Math.Abs(icon.ActualHeight - 18) < 0.5,
            "Caption must use the enlarged shared 40 DIP row, 15 DIP title and 18 DIP icon");
        Assert(Equals(title.Foreground, Application.Current.FindResource("Brush.Text"))
            && Equals(icon.Foreground, Application.Current.FindResource("Brush.AccentStrong")),
            "Caption title or icon did not follow the current palette");
        var center = badge.TranslatePoint(new Point(0, badge.ActualHeight / 2), bar).Y;
        var iconCenter = icon.TranslatePoint(new Point(0, icon.ActualHeight / 2), bar).Y;
        var textCenter = title.TranslatePoint(new Point(0, title.ActualHeight / 2), bar).Y;
        Assert(Math.Abs(iconCenter - center) < 1.5 && Math.Abs(textCenter - center) < 1.5,
            "Caption icon and title are not aligned");
        if (buttons is Panel panel && buttons.IsVisible)
        {
            var right = badge.TranslatePoint(new Point(badge.ActualWidth, 0), bar).X;
            var left = buttons.TranslatePoint(new Point(0, 0), bar).X;
            Assert(right <= left + 0.5, "Caption title overlaps window controls at this width");
            foreach (var button in panel.Children.OfType<Button>().Where(item => item.IsVisible))
            {
                var buttonCenter = button.TranslatePoint(new Point(0, button.ActualHeight / 2), bar).Y;
                Assert(Math.Abs(buttonCenter - center) < 1.5 && button.ActualHeight >= 32 && button.ActualWidth >= 44,
                    "Caption buttons must retain their hit size and vertical alignment");
            }
        }
    }

    private static bool ContainsExactText(DependencyObject root, string expected)
    {
        if (root is TextBlock text && text.IsVisible && text.Text == expected) return true;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (ContainsExactText(VisualTreeHelper.GetChild(root, index), expected)) return true;
        return false;
    }

    private static IEnumerable<string> VisualTexts(DependencyObject root)
    {
        if (root is TextBlock text && text.IsVisible && !string.IsNullOrEmpty(text.Text)) yield return text.Text;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var childText in VisualTexts(VisualTreeHelper.GetChild(root, index)))
                yield return childText;
    }

    private static CounterValue Counter(long value) =>
        new() { Value = value, Quality = MetricQuality.Reported, Source = "synthetic.test" };

    private static MainWindowViewModel CreateShell(params MemberViewModel[] friends)
    {
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
        {
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var shell = new MainWindowViewModel(
            new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        if (friends.Length > 0)
        {
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, friends);
        }

        return shell;
    }

    private static void WithPalette(string palette, Action action)
    {
        var dict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(dict);
        try
        {
            action();
        }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(dict);
            Drain();
        }
    }

    private static void Save(Window window, string? screenshots, string fileName)
    {
        if (string.IsNullOrWhiteSpace(screenshots))
        {
            return;
        }

        Directory.CreateDirectory(screenshots);
        window.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(screenshots, fileName));
        encoder.Save(stream);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }

    private sealed class StubChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
