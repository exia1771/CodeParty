using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;

internal static class ConversationExtensionChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var f = new Fixture();
        f.Model.UpdateMembers([f.Member]); Wait(f.Model.OpenAsync());
        Assert(!f.Model.HasMemberChoices && f.Model.Entries.Count == 2 && f.Model.Entries.All(item => !item.IsSelected), "single harness/default empty selection changed");
        f.Model.Entries[0].IsSelected = true;
        var window = new ConversationExtensionsWindow(f.Model) { ShowActivated = false, ShowInTaskbar = false };
        window.Show(); Drain();
        Assert(new ButtonAutomationPeer((Button)window.FindName("ApplyExtensionsButton")).GetName() == "应用扩展并新开会话", "extension action lacks accessible name");
        Assert(f.Model.CanApply && !f.Model.Status.Contains("已生效"), "selection claimed applied before native receipt");
        Save(window, screenshots, "extensions-session-select.png");
        Wait(f.Model.ApplyAsync());
        Assert(f.Command is { ExpectedGeneration: 2 } && f.Command.ExpectedConnectorId == f.Connector && f.Command.ExtensionIds.SequenceEqual(["synthetic-mcp"]), "selection/CAS target changed");
        Assert(!f.Model.CanApply && f.Model.Status.Contains("等待"), "pending receipt falsely reported application or allowed duplicate request");
        f.Member = f.Member with { Workspace = f.Pending! with { State = "ready", Applied = new ReceiverWorkspaceReport { Generation = 3, RequestId = f.Pending!.RequestId,
            State = "ready", ActualPath = "C:\\synthetic", HostName = "synthetic", PathKind = "windows", Extensions = new ReceiverExtensionReport { State = "applied", CatalogVersion = "synthetic-catalog", ExtensionIds = ["synthetic-mcp"] } } } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Status.Contains("已生效：1"), "independent member refresh did not show the actual receipt");
        Save(window, screenshots, "extensions-session-applied.png");
        f.Member = f.Member with { Receiver = f.Member.Receiver! with { Activity = ReceiverActivities.Responding, Queue = new ReceiverQueueCounts { InFlight = 1, Queued = 0, WaitingUser = 0, Failed = 0, Unknown = 0 } } };
        f.Model.UpdateMembers([f.Member]); Assert(!f.Model.CanApply, "busy harness could replace native context");
        f.View = f.View with { Catalog = f.View.Catalog! with { ExclusiveSelection = false } };
        Wait(f.Model.RefreshAsync()); Assert(!f.Model.CanApply && f.Model.Status.Contains("不能保证"), "unsupported receiver can import");
        Save(window, screenshots, "extensions-session-unsupported.png");
        window.Close();
        CheckCatalog(screenshots);
        CheckLateRead();
        CheckUnrelatedCatalogChanges();
        CheckSelectedDefinitionChanges(screenshots);
        SharedMcpChecks.Run(screenshots);
        CheckPartialCatalogFailure();
        CheckArchivedAndRevokedFiltering();
        Console.WriteLine("PASS: extension session selection, read-only Receiver catalog, CAS identity, pending/actual receipt, busy and unsupported gates, late target isolation, archived/revoked filtering, UIA");
    }
    private static void CheckPartialCatalogFailure()
    {
        using var f = new Fixture();
        var catalog = new ExtensionCatalogViewModel(f.Gateway, () => Task.FromResult<Guid?>(f.Team));
        Wait(catalog.OpenAsync());
        Assert(catalog.Sources.Count == 2 && catalog.Sources[0].Entries.Count == 2 && !catalog.Sources[0].HasReadError,
            "initial catalog read did not populate the receiver");
        f.FailCatalog = true;
        Wait(catalog.RefreshAsync());
        Assert(catalog.Sources[0].Entries.Count == 2 && catalog.Sources[0].HasReadError
            && catalog.Sources[0].Status.Contains("读取失败") && catalog.Error?.Contains("部分接收端目录读取失败") == true,
            "a failed per-receiver read replaced its last catalog or claimed a clean refresh");
        Assert(!catalog.HasRefreshed || catalog.LastRefreshedText.Length == 0 || catalog.Error is not null,
            "a partial failure was presented as a successful refresh");
        catalog.Close();
    }

    private static void CheckArchivedAndRevokedFiltering()
    {
        using var f = new Fixture();
        f.IncludeArchivedAndRevoked = true;
        var catalog = new ExtensionCatalogViewModel(f.Gateway, () => Task.FromResult<Guid?>(f.Team));
        Wait(catalog.OpenAsync());
        Assert(catalog.Error is null && catalog.HasRefreshed,
            $"archived/revoked friends leaked an error into MCP/Skill catalog: {catalog.Error}");
        Assert(catalog.Sources.Count == 2
            && !f.RequestedExtensionConnectors.Contains(f.ArchivedConnector)
            && !f.RequestedExtensionConnectors.Contains(f.RevokedConnector),
            "catalog queried archived friend or revoked connector");

        // A concurrent revoke/archive race (TokenRevoked) drops the retired source without raising a false failure banner.
        f.RaceTokenRevokedOnOther = true;
        Wait(catalog.RefreshAsync());
        Assert(catalog.Error is null && catalog.HasRefreshed && catalog.Sources.Count == 1
            && catalog.Sources[0].ConnectorId == f.Connector,
            "concurrent TokenRevoked was not cleanly filtered from active sources");
        catalog.Close();
    }

    private static void CheckCatalog(string? screenshots)
    {
        using var f = new Fixture();
        var main = new MainWindowViewModel(new Info(), f.Queries, f.Commands, f.Admin, f.Events, new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-extension-avatars-" + Guid.NewGuid().ToString("N"))));
        // Exercise the actual read-only MCP & Skill settings templates without starting a Host or touching a database.
        main.AllSettings.Category = SettingsCategory.Extensions;
        var window = new AllSettingsWindow(main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show(); Until(() => main.AllSettings.Extensions.Sources.Count == 2 && !main.AllSettings.Extensions.IsLoading);
        Assert(main.AllSettings.Extensions.McpCount == 1 && main.AllSettings.Extensions.SkillCount == 1
            && main.AllSettings.Extensions.Sources[0].Entries.Count == 2
            && main.AllSettings.Extensions.Sources[1].Status.Contains("尚未提供"),
            "read-only Receiver catalog omitted real metadata or guessed old receiver capability");
        Assert(window.FindName("NewMcpButton") is null && window.FindName("AddSkillButton") is null
            && window.FindName("SharedMcpList") is null && window.FindName("SharedSkillList") is null
            && window.FindName("SkillDropHint") is null,
            "retired shared MCP/Skill create/edit/import elements still exist in AllSettingsWindow");
        void CheckCatalogCard(string kind)
        {
            var catalog = main.AllSettings.Extensions;
            var refresh = (Button)window.FindName("Refresh" + kind + "Button");
            void Reload()
            {
                var before = f.ConnectorReads;
                SettingsHeaderChecks.Invoke(refresh);
                Until(() => f.ConnectorReads > before && !catalog.IsRefreshing && refresh.IsEnabled);
            }
            SettingsHeaderChecks.Check(window, window, screenshots, kind.ToLowerInvariant(), kind + "Card",
                kind + "Header", "Receiver" + kind + "List", [refresh.Name], Reload);
            f.NoConnectors = true;
            Reload();
            var empty = (Border)window.FindName(kind + "Empty");
            Assert(empty.IsVisible && refresh.IsVisible && refresh.IsEnabled, "empty catalog must keep Refresh");
            f.NoConnectors = false;
            Reload();
            Assert(!empty.IsVisible && catalog.Sources.Count == 2, "catalog must return after refresh");
        }
        CheckCatalogCard("Mcp");
        Save(window, screenshots, "extensions-settings-catalog.png");
        main.AllSettings.Category = SettingsCategory.Skills;
        Drain();
        CheckCatalogCard("Skill");
        Save(window, screenshots, "extensions-settings-skills.png");
        window.Close();
    }
    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }
    private static void CheckLateRead()
    {
        using var f = new Fixture();
        f.QueryMembers = [f.Member, f.Member with { MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(), Name = "另一好友" }];
        f.Model.UpdateMembers(f.QueryMembers);
        f.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = f.Model.OpenAsync(); Until(() => f.BlockStarted);
        f.Model.SelectedMember = f.Model.Members[1];
        Until(() => f.Model.Entries.Count == 2 && !f.Model.IsLoading);
        f.Block.SetResult(f.View with { Catalog = f.View.Catalog! with { Entries = [] } }); Wait(first);
        Assert(f.Model.Entries.Count == 2 && f.Model.HasMemberChoices, "late previous-target read replaced selected member directory");
    }
    private static void CheckUnrelatedCatalogChanges()
    {
        using var f = new Fixture(); f.Model.UpdateMembers([f.Member]); Wait(f.Model.OpenAsync());
        f.Model.Entries[0].IsSelected = true;
        var catalog = f.View.Catalog!;
        f.View = f.View with { Catalog = catalog with { Version = "synthetic-added", Entries = catalog.Entries.Append(new ReceiverExtensionOption { ExtensionId = "synthetic-other", DefinitionVersion = new string('c', 64), Kind = "mcp", DisplayName = "新加入的共享 MCP" }).ToArray() } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Entries.Count == 3 && f.Model.Entries.Single(item => item.Id == "synthetic-mcp").IsSelected && !f.Model.Entries.Single(item => item.Id == "synthetic-other").IsSelected,
            "an unrelated catalog addition discarded the selection draft or silently imported the new MCP");
    }
    private static void CheckSelectedDefinitionChanges(string? screenshots)
    {
        foreach (var change in new[] { "shared-update", "deleted", "binding" })
        {
            using var f = new Fixture(); f.SetAppliedSelection(); f.Model.UpdateMembers([f.Member]); Wait(f.Model.OpenAsync());
            Assert(f.Model.Status.Contains("已生效：1"), "matching selected definition was not shown as applied");
            var catalog = f.View.Catalog!;
            f.View = f.View with { Catalog = catalog with { Version = "synthetic-" + change, Entries = catalog.Entries
                .Where(item => change != "deleted" || item.ExtensionId != "synthetic-mcp")
                .Select(item => item.ExtensionId == "synthetic-mcp" ? item with { ExtensionId = change == "shared-update" ? "synthetic-mcp-v2" : item.ExtensionId, DefinitionVersion = new string('c', 64) } : item).ToArray() } };
            Wait(f.Model.RefreshAsync());
            Assert(f.Model.Status.Contains("所选扩展已变更") && !f.Model.Status.Contains("已生效") && f.Model.CanApply,
                $"{change} kept a stale applied label or blocked the explicit new-session action");
            if (change == "shared-update") f.Model.Entries.Single(item => item.Id == "synthetic-mcp-v2").IsSelected = true;
            if (change == "binding")
            {
                f.Member = f.Member with { Receiver = f.Member.Receiver! with { Activity = ReceiverActivities.Blocked } };
                f.Model.UpdateMembers([f.Member]);
                var window = new ConversationExtensionsWindow(f.Model) { ShowActivated = false, ShowInTaskbar = false }; window.Show(); Drain();
                Assert(((Button)window.FindName("ApplyExtensionsButton")).IsEnabled, "changed native binding disabled the recovery action");
                Save(window, screenshots, "extensions-session-changed.png"); window.Close();
            }
            else
            {
                Wait(f.Model.ApplyAsync());
                Assert(f.Command is { } request && request.ExpectedCatalogVersion == "synthetic-" + change && (change != "deleted" || request.ExtensionIds.Count == 0),
                    "stale shared definition could not be replaced by the current set, including explicit empty selection");
            }
        }
        using (var f = new Fixture())
        {
            f.SetAppliedSelection(); f.Model.UpdateMembers([f.Member]); Wait(f.Model.OpenAsync());
            var catalog = f.View.Catalog!;
            f.View = f.View with { Catalog = catalog with { Version = "synthetic-unrelated", Entries = catalog.Entries.Select(item => item.ExtensionId == "synthetic-skill" ? item with { DefinitionVersion = new string('d', 64) } : item)
                .Append(new() { ExtensionId = "synthetic-unused", DefinitionVersion = new string('e', 64), Kind = "mcp", DisplayName = "未导入的扩展" }).ToArray() } };
            Wait(f.Model.RefreshAsync());
            Assert(f.Model.Status.Contains("已生效：1") && !f.Model.Status.Contains("已变更"), "an unrelated extension edit invalidated the selected-definition snapshot");
        }
        using (var f = new Fixture())
        {
            f.SetAppliedSelection(legacy: true); f.Model.UpdateMembers([f.Member]); Wait(f.Model.OpenAsync());
            f.View = f.View with { Catalog = f.View.Catalog! with { Version = "synthetic-legacy-changed" } };
            Wait(f.Model.RefreshAsync()); Assert(f.Model.Status.Contains("所选扩展已变更"), "legacy selection ignored its catalog-version compatibility fence");
        }
    }
    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        var animation = Stopwatch.StartNew(); while (animation.ElapsedMilliseconds < 300) { Drain(); Thread.Sleep(1); }
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(Path.Combine(folder, name)); png.Save(stream);
    }
    private static void Wait(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> condition) { var watch = Stopwatch.StartNew(); while (!condition()) { if (watch.Elapsed.TotalSeconds > 10) throw new TimeoutException("Extension check timed out."); Drain(); Thread.Sleep(1); } }
    private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame); }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private sealed class Fixture : IDisposable
    {
        public bool NoConnectors { get; set; }
        public int ConnectorReads { get; private set; }
        public readonly Guid Connector = Guid.NewGuid();
        public readonly Guid OtherConnector = Guid.NewGuid();
        public readonly Guid ArchivedConnector = Guid.NewGuid();
        public readonly Guid RevokedConnector = Guid.NewGuid();
        public readonly Guid AgentId = Guid.NewGuid();
        public readonly Guid OtherAgentId = Guid.NewGuid();
        public readonly Guid ArchivedAgentId = Guid.NewGuid();
        public readonly Guid Team = Guid.NewGuid();
        public IAdminService Admin { get; }
        public IQueryService Queries { get; }
        public ICommandService Commands { get; }
        public IEventStreamService Events { get; }
        public ConversationExtensionsViewModel Model { get; }
        public ReceiverExtensionsView View;
        public MemberView Member;
        public IReadOnlyList<MemberView>? QueryMembers;
        public RequestReceiverExtensionsCommand? Command;
        public ReceiverWorkspaceView? Pending;
        public TaskCompletionSource<ReceiverExtensionsView>? Block;
        public bool BlockStarted;
        public bool FailCatalog;
        public bool IncludeArchivedAndRevoked;
        public bool RaceTokenRevokedOnOther;
        public List<Guid> RequestedExtensionConnectors { get; } = [];
        public ServiceGateway Gateway { get; }
        public Fixture()
        {
            View = new ReceiverExtensionsView { ConnectorId = Connector, ReceiverInstanceId = Guid.NewGuid(), Online = true,
                Catalog = new ReceiverExtensionCatalog { Version = "synthetic-catalog", ExclusiveSelection = true, Entries = [new() { ExtensionId = "synthetic-mcp", DefinitionVersion = new string('a', 64), Kind = "mcp", DisplayName = "项目资料", Description = "固定合成扩展，用于界面检查" }, new() { ExtensionId = "synthetic-skill", DefinitionVersion = new string('b', 64), Kind = "skill", DisplayName = "代码检查", Description = "固定合成 Skill" }] } };
            Member = new MemberView { AgentId = AgentId, MembershipId = Guid.NewGuid(), ParticipationConnectorId = Connector, Name = "合成好友", Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                Workspace = new ReceiverWorkspaceView { Generation = 2, HistoryAfterEventSeq = 0, State = "ready" },
                Receiver = new ReceiverStatusView { Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), ReportedAt = DateTimeOffset.UtcNow,
                    Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported } }, Queue = new ReceiverQueueCounts { InFlight = 0, Queued = 0, WaitingUser = 0, Failed = 0, Unknown = 0 } } };
            Admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetTeamsAsync)) return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = Team, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow }] });
                if (method.Name == nameof(IAdminService.GetSharedMcpsAsync)) return Task.FromResult(new SharedMcpCatalogView { TeamId = Team, Entries = [] });
                if (method.Name == nameof(IAdminService.GetTeamAgentsAsync))
                {
                    var agents = new List<AgentAdminView>
                    {
                        AgentView(AgentId, "合成好友", archived: false),
                        AgentView(OtherAgentId, "旧版好友", archived: false)
                    };
                    if (IncludeArchivedAndRevoked) agents.Add(AgentView(ArchivedAgentId, "Quick Start Lead", archived: true));
                    return Task.FromResult(new AgentsResult { Agents = agents.ToArray() });
                }
                if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                {
                    ConnectorReads++;
                    if (NoConnectors) return Task.FromResult(new ConnectorsResult { Connectors = [] });
                    var list = new List<ConnectorView>
                    {
                        ConnectorView(Connector, AgentId, "合成好友", "合成接收端"),
                        ConnectorView(OtherConnector, OtherAgentId, "旧版好友", "旧版接收端")
                    };
                    if (IncludeArchivedAndRevoked)
                    {
                        list.Add(ConnectorView(ArchivedConnector, ArchivedAgentId, "Quick Start Lead", "合成接收端"));
                        list.Add(ConnectorView(RevokedConnector, AgentId, "合成好友", "已吊销接收端", revokedAt: DateTimeOffset.UtcNow.AddMinutes(-1)));
                    }
                    return Task.FromResult(new ConnectorsResult { Connectors = list.ToArray() });
                }
                if (method.Name == nameof(IAdminService.GetReceiverExtensionsAsync))
                {
                    var connectorId = (Guid)args![0]!;
                    RequestedExtensionConnectors.Add(connectorId);
                    if (connectorId == ArchivedConnector || connectorId == RevokedConnector || (RaceTokenRevokedOnOther && connectorId == OtherConnector))
                        throw new HarnessHubBusinessException(BusinessErrorCodes.TokenRevoked, "The connector or friend is no longer active.");
                    if (connectorId == OtherConnector) return Task.FromResult(new ReceiverExtensionsView { ConnectorId = OtherConnector, Online = false });
                    if (FailCatalog) throw new InvalidOperationException("合成接收端目录读取失败");
                    if (Block is not null && !BlockStarted) { BlockStarted = true; return Block.Task; }
                    return Task.FromResult(View with { ConnectorId = connectorId });
                }
                if (method.Name == nameof(IAdminService.GetReceiverSkillRequestsAsync))
                    return Task.FromResult(new ReceiverSkillRequestsView { ConnectorId = (Guid)args![0]!, Requests = [] });
                if (method.Name == nameof(IAdminService.RequestReceiverExtensionsAsync))
                {
                    Command = (RequestReceiverExtensionsCommand)args![1]!;
                    Pending = new ReceiverWorkspaceView { Generation = Command.ExpectedGeneration + 1, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 0, State = "pending", Extensions = new() { CatalogVersion = Command.ExpectedCatalogVersion, ExtensionIds = Command.ExtensionIds } };
                    return Task.FromResult(new CommandResult<ReceiverWorkspaceView> { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = Pending });
                }
                throw new NotSupportedException(method.Name);
            });
            Queries = SearchChecksProxy.Make<IQueryService>((method, _) => method.Name == nameof(IQueryService.GetMembersAsync)
                ? Task.FromResult(new MembersResult { Members = QueryMembers ?? [Member] }) : throw new NotSupportedException());
            Commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
            Events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());
            Gateway = new ServiceGateway(Queries, Commands, Admin, Events);
            Model = new(Gateway, Guid.NewGuid());
        }
        public void SetAppliedSelection(bool legacy = false)
        {
            var request = Guid.NewGuid();
            Member = Member with { Workspace = new ReceiverWorkspaceView { Generation = 2, RequestId = request, HistoryAfterEventSeq = 0, State = "ready",
                Extensions = new() { CatalogVersion = "synthetic-catalog", ExtensionIds = ["synthetic-mcp"], DefinitionVersions = legacy ? null : new Dictionary<string, string> { ["synthetic-mcp"] = new string('a', 64) } },
                Applied = new ReceiverWorkspaceReport { Generation = 2, RequestId = request, State = "ready", ActualPath = "C:\\synthetic", HostName = "synthetic", PathKind = "windows",
                    Extensions = new() { State = "applied", CatalogVersion = "synthetic-catalog", ExtensionIds = ["synthetic-mcp"] } } } };
        }
        private static ConnectorView ConnectorView(Guid id, Guid agentId, string name, string harness, DateTimeOffset? revokedAt = null) =>
            new() { ConnectorId = id, AgentId = agentId, AgentName = name, HarnessName = harness, EntryType = "receiver", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = revokedAt is null ? 1 : 0, RevokedAt = revokedAt };
        private AgentAdminView AgentView(Guid id, string name, bool archived) =>
            new() { AgentId = id, TeamId = Team, Name = name, Role = "developer", Responsibilities = "", Permissions = [], Archived = archived, Version = 1 };
        public void Dispose() => Model.Close();
    }
}
