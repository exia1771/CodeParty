using System.IO;
using System.Reflection;
using System.Windows.Media;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;

internal static partial class ConversationBranchChecks
{
    private static void CheckMemberPopOutUsesLatestDirectBranch()
    {
        using var hub = new BranchHub();
        var failRead = false;
        var emptyRead = false;
        var reads = 0;
        var opens = 0;
        var queries = ContextMenuServiceProxy.Make<IQueryService>((method, args) =>
        {
            if (method.Name == nameof(IQueryService.GetConversationBranchesAsync))
            {
                reads++;
                if (failRead) return Task.FromException<ConversationBranchesView>(new IOException("Synthetic branch read failure"));
                if (emptyRead) return Task.FromResult(new ConversationBranchesView
                {
                    ProjectId = hub.ProjectId, ActiveBranchId = hub.B1, BranchRevision = 1, Branches = []
                });
            }
            return method.Invoke(hub.Queries, args);
        });
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name == nameof(IAdminService.OpenDirectConversationAsync)) opens++;
            return method.Invoke(hub.Admin, args);
        });
        var model = new MainWindowViewModel(new MemberPopOutInfo(), queries, hub.Commands, admin, hub.Events,
            new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-member-popout-" + Guid.NewGuid().ToString("N"))));
        var friend = new MemberViewModel("Synthetic private friend", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid()
        };
        var direct = new GroupViewModel(friend.Name, "", [Colors.Teal], [friend], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        {
            ProjectId = hub.ProjectId, IsDirect = true, DirectAgentId = friend.AgentId
        };
        var mainGroup = new GroupViewModel("Synthetic current group", "", [Colors.Teal], [], new Channel());
        model.Groups.Add(mainGroup);
        model.Groups.Add(direct);
        typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, mainGroup);
        var selectedChanges = 0;
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(MainWindowViewModel.SelectedGroup)) selectedChanges++; };
        var popped = new List<GroupViewModel>();
        model.PopOutRequested += popped.Add;
        var branches = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, direct);
        direct.SetBranches(branches);
        branches.ApplyProject(hub.B1, 1);
        Pump(branches.RefreshAsync());
        WaitFor(() => branches.IsListLoaded, "private-chat branch list before selecting its old view");
        Pump(branches.RequestSwitchToAsync(hub.B2));
        string ViewState() => $"mainRef={ReferenceEquals(model.SelectedGroup, mainGroup)}, mainChanges={selectedChanges}, "
            + $"viewed={branches.ViewedBranchId}, preferred={direct.PreferredBranchId}, expectedOld={hub.B2}";
        Assert(branches.ViewedBranchId == hub.B2 && direct.PreferredBranchId == hub.B2,
            "private pop-out fixture did not first select its old branch: " + ViewState());
        var cachedLatest = branches.Branches.OrderByDescending(branch => branch.LastActiveAt)
            .ThenByDescending(branch => branch.Ordinal).First().BranchId;
        var latestAt = DateTimeOffset.UtcNow.AddMinutes(1);
        for (var index = 0; index < hub.Branches.Count; index++)
            if (hub.Branches[index].BranchId == hub.B3 || hub.Branches[index].BranchId == hub.B4)
                hub.Branches[index] = hub.Branches[index] with { LastActiveAt = latestAt };

        try
        {
            var beforeRead = reads;
            model.PopOutCommand.Execute(friend);
            WaitFor(() => popped.Count == 1, "latest private branch pop-out");
            Assert(reads == beforeRead + 1 && opens == 0 && popped[0].PinnedBranchId == hub.B4
                && popped[0].DirectAgentId == friend.AgentId && ReferenceEquals(popped[0].BranchViewSource, direct),
                "member pop-out did not reuse the direct chat and pin the newest branch with ordinal tie-breaking");
            Assert(ReferenceEquals(model.SelectedGroup, mainGroup) && selectedChanges == 0
                && branches.ViewedBranchId == hub.B2 && direct.PreferredBranchId == hub.B2,
                "opening the member's newest branch changed the main selection or existing direct-chat view: " + ViewState());

            beforeRead = reads;
            model.PopOutCommand.Execute(direct);
            Assert(popped.Count == 2 && ReferenceEquals(popped[1], direct) && reads == beforeRead,
                "a conversation menu parameter no longer opens that exact conversation as-is");

            failRead = true;
            model.PopOutCommand.Execute(friend);
            WaitFor(() => popped.Count == 3, "cached branch fallback");
            Assert(model.ServiceError is not null && popped[2].PinnedBranchId == cachedLatest
                && branches.ViewedBranchId == hub.B2 && ReferenceEquals(model.SelectedGroup, mainGroup),
                "a failed branch read escaped the command or lost its error/cached view-safe fallback: " + ViewState());

            failRead = false;
            emptyRead = true;
            model.PopOutCommand.Execute(friend);
            WaitFor(() => popped.Count == 4, "direct pop-out without available branches");
            Assert(ReferenceEquals(popped[3], direct) && model.ServiceError is null,
                "a direct chat without branches did not use the ordinary pop-out");
            Assert(selectedChanges == 0 && branches.ViewedBranchId == hub.B2 && hub.SwitchCalls.Count == 0 && hub.SessionRequests.Count == 0,
                "member viewing moved the main/direct view or changed a receiver's native session");
        }
        finally
        {
            model.Shutdown();
            direct.SetBranches(null);
        }
        CheckMemberPopOutCreatesWithoutSelecting();
        Console.WriteLine("PASS: member pop-out pins the latest private branch, keeps current views, preserves conversation parameters and handles failed/empty branch reads");
    }

    private static void CheckMemberPopOutCreatesWithoutSelecting()
    {
        using var hub = new BranchHub();
        var teamId = Guid.NewGuid();
        var friend = new MemberViewModel("Synthetic new private friend", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid()
        };
        var connectorId = Guid.NewGuid();
        var opens = 0;
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name == nameof(IAdminService.OpenDirectConversationAsync))
            {
                opens++;
                throw new InvalidOperationException("PopOutCommand must route friends without an existing direct chat to Create Group instead of OpenDirectConversationAsync.");
            }
            if (method.Name == nameof(IAdminService.GetTeamsAsync))
            {
                return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = teamId, Name = "Synthetic Team", CreatedAt = DateTimeOffset.UtcNow }] });
            }
            if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
            {
                return Task.FromResult(new ConnectorsResult
                {
                    Connectors =
                    [
                        new ConnectorView
                        {
                            ConnectorId = connectorId,
                            AgentId = friend.AgentId!.Value,
                            EntryType = "receiver",
                            DisplayName = "Synthetic Online Receiver",
                            IsReceiverOnline = true,
                            CanInvite = true,
                            ProjectAllowlist = [],
                            Capabilities = ["http"],
                            ActiveTokenCount = 1
                        }
                    ]
                });
            }
            return method.Invoke(hub.Admin, args);
        });
        var model = new MainWindowViewModel(new MemberPopOutInfo(), hub.Queries, hub.Commands, admin, hub.Events,
            new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-new-member-popout-" + Guid.NewGuid().ToString("N"))));
        var popped = new List<GroupViewModel>();
        model.PopOutRequested += popped.Add;
        var activated = 0;
        model.ActivateRequested += () => activated++;
        var selectedChanges = 0;
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(MainWindowViewModel.SelectedGroup)) selectedChanges++; };
        try
        {
            model.PopOutCommand.Execute(friend);
            WaitFor(() => model.IsCreateGroupOpen, "preselected create-group dialog for friend without direct chat");
            Assert(opens == 0 && popped.Count == 0 && activated == 1 && model.SelectedGroup is null && selectedChanges == 0
                && model.CreateGroup.Name == friend.Name
                && model.CreateGroup.Selections.Single().AgentId == friend.AgentId
                && model.CreateGroup.Selections.Single().ConnectorId == connectorId,
                "pop-out for a friend without an existing direct chat did not route to preselected Create Group without changing selection");
            Assert(hub.SwitchCalls.Count == 0 && hub.SessionRequests.Count == 0, "pop-out routing moved native branch sessions");
        }
        finally { model.Shutdown(); }
    }

    private sealed class MemberPopOutInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic member pop-out", "1.0");
    }
}
