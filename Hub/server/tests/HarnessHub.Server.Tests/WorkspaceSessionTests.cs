using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Durable workspace intents and real SQLite/HTTP receipt and action fences.</summary>
public sealed class WorkspaceSessionTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Worktree_metadata_roundtrips_in_member_workspace_and_rejects_invalid_receipts()
    {
        var route = await RouteAsync();
        var worktree = new ReceiverWorktreeView { Path = "D:\\fixed-worktree", Branch = "synthetic-feature", Head = new string('a', 40) };
        var ready = Ready() with { Worktree = worktree };
        using (var first = await ReportAsync(route, ready with { Worktree = null })) Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("ready", (await WorkspaceAsync(route)).State);
        Assert.Null((await WorkspaceAsync(route)).Applied!.Worktree);
        using (var response = await ReportAsync(route, ready)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(worktree, (await WorkspaceAsync(route)).Applied!.Worktree);
        using (var response = await ReportAsync(route, ready with { Worktree = worktree with { Head = new string('a', 41) } }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using (var response = await ReportAsync(route, ready with { Worktree = worktree with { Path = "relative/path" } }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using (var response = await ReportAsync(route, new ReceiverWorkspaceReport
        { Generation = 0, State = "failed", ErrorCode = "native_start_failed", Worktree = worktree }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        // Receivers normalize mounted drive paths so Windows and WSL harnesses can share a grouping key.
        using (var response = await ReportAsync(route, ready with { ActualPath = "/mnt/d/fixed-worktree", PathKind = "wsl", WslDistro = "synthetic-distro" }))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Clearing_branch_history_removes_it_from_participation_context()
    {
        var route = await RouteAsync();
        await UserMessageAsync(route);
        var branch = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        await Admin.ClearConversationBranchHistoryAsync(route.ProjectId, branch, fixture.Options());
        using var context = await ContextAsync(route);
        Assert.Empty(context.RootElement.GetProperty("data").GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task Initial_repository_URL_remains_metadata_and_uses_receiver_default_workspace()
    {
        const string repository = "https://example.invalid/project.git";
        var route = await RouteAsync(repository);
        Assert.Null((await WorkspaceAsync(route)).RequestedPath);
        using (var context = await ContextAsync(route))
        {
            var data = context.RootElement.GetProperty("data");
            Assert.Equal(repository, data.GetProperty("project").GetProperty("repository").GetString());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("workspace").GetProperty("requested_path").ValueKind);
        }
        using var applied = await ReportAsync(route, Ready());
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        var restart = await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        Assert.Null(restart.Data.RequestedPath);
    }

    [Fact]
    public async Task Initial_binding_is_receiver_reported_and_private_to_its_connector()
    {
        var route = await RouteAsync();
        Assert.Equal("pending", (await WorkspaceAsync(route)).State);
        using var response = await ReportAsync(route, Ready());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var binding = await WorkspaceAsync(route);
        Assert.Equal(0, binding.Generation);
        Assert.Equal("D:\\fixed-test-workspace", binding.Applied!.ActualPath);

        using var members = await fixture.GetJsonAsync(route.World.Lead.Client, $"/api/v1/projects/{route.ProjectId}/members");
        var other = members.RootElement.GetProperty("data").GetProperty("members").EnumerateArray()
            .Single(item => item.GetProperty("agent_id").GetGuid() == route.World.Developer.Agent.AgentId);
        Assert.Equal(JsonValueKind.Null, other.GetProperty("workspace").ValueKind);
        Assert.Equal(JsonValueKind.Null, other.GetProperty("receiver").GetProperty("workspace").ValueKind);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverWorkspaces);
    }

    [Fact]
    public async Task Restart_is_idempotent_keeps_history_and_fences_old_reports_and_old_actions()
    {
        var route = await RouteAsync();
        var initial = Ready();
        using var firstReport = await ReportAsync(route, initial);
        Assert.Equal(HttpStatusCode.OK, firstReport.StatusCode);
        var old = await UserMessageAsync(route);
        var key = fixture.Options();
        var request = new RequestReceiverSessionCommand { MembershipId = route.MembershipId };
        var requested = await Admin.RequestReceiverSessionAsync(route.ProjectId, request, key);
        var replay = await Admin.RequestReceiverSessionAsync(route.ProjectId, request, key);
        Assert.Equal(requested.Data.RequestId, replay.Data.RequestId);
        Assert.Equal(1, replay.Data.Generation);
        Assert.Equal("pending", (await WorkspaceAsync(route)).State);
        Assert.Contains((await Queries.GetMessagesAsync(route.ProjectId, null, null)).Items, message => message.MessageId == old.MessageId);

        using (var context = await ContextAsync(route))
            Assert.Empty(context.RootElement.GetProperty("data").GetProperty("messages").EnumerateArray());
        using (var stale = await ReportAsync(route, initial))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var early = await OutputAsync(route, old.EventId))
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);

        var ready = Ready(requested.Data);
        using (var applied = await ReportAsync(route, ready)) Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Equal("ready", (await WorkspaceAsync(route)).State);
        using (var late = await OutputAsync(route, old.EventId)) Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        var current = await UserMessageAsync(route);
        using (var reply = await OutputAsync(route, current.EventId)) Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        using (var noAction = await fixture.PostCommandRawAsync(route.Client, route.ProjectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "fixed test reply", ClientMessageId = Guid.NewGuid().ToString("N"), MembershipId = route.MembershipId }, HarnessJson.Options)))
            Assert.Equal(HttpStatusCode.Conflict, noAction.StatusCode);
    }

    [Fact]
    public async Task Directory_change_requests_all_selected_routes_but_rename_and_same_directory_do_not_restart()
    {
        var route = await RouteAsync();
        using var report = await ReportAsync(route, Ready());
        var project = (await Queries.GetSnapshotAsync(route.ProjectId)).Project;
        var renamed = await Admin.UpdateProjectAsync(route.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = project.Version, Name = "Fixed renamed group" }, fixture.Options());
        Assert.Equal(0, (await WorkspaceAsync(route)).Generation);
        var changed = await Admin.UpdateProjectAsync(route.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = renamed.Data.Version, Repository = "D:\\fixed-new-root" }, fixture.Options());
        var binding = await WorkspaceAsync(route);
        Assert.Equal(1, binding.Generation);
        Assert.Equal("D:\\fixed-new-root", binding.RequestedPath);
        using var applied = await ReportAsync(route, Ready(binding) with { ActualPath = "D:\\fixed-new-root" });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        await Admin.UpdateProjectAsync(route.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = changed.Data.Version, Repository = "D:\\fixed-new-root" }, fixture.Options());
        Assert.Equal(1, (await WorkspaceAsync(route)).Generation);
        var reset = await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true, RequestedPath = null }, fixture.Options());
        Assert.Null(reset.Data.RequestedPath);
        Assert.Equal(2, reset.Data.Generation);
    }

    [Fact]
    public async Task Busy_receiver_blocks_restart_and_directory_change_atomically()
    {
        var route = await RouteAsync();
        using var report = await ReportAsync(route, Ready(), ReceiverActivities.Responding);
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, error.Code);
        var project = (await Queries.GetSnapshotAsync(route.ProjectId)).Project;
        error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(route.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = project.Version, Repository = "D:\\must-not-change" }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, error.Code);
        Assert.Null((await Queries.GetSnapshotAsync(route.ProjectId)).Project.Repository);
        Assert.Equal(0, (await WorkspaceAsync(route)).Generation);
    }

    [Fact]
    public async Task Unsupported_receiver_is_explicit_and_pending_request_does_not_duplicate_generation()
    {
        var route = await RouteAsync();
        using var report = await ReportAsync(route, null, supported: false);
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, error.Code);

        var missing = await RouteAsync();
        var pending = await Admin.RequestReceiverSessionAsync(missing.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = missing.MembershipId }, fixture.Options());
        Assert.Equal("pending", pending.Data.State);
        // A disconnected, never-reported receiver can still have only one outstanding intent.
        error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(missing.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = missing.MembershipId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, error.Code);
    }

    [Fact]
    public async Task Failed_receipt_has_only_known_error_metadata_and_can_be_retried()
    {
        var route = await RouteAsync();
        using var report = await ReportAsync(route, Ready());
        var pending = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true, RequestedPath = "D:\\missing-fixed-root" }, fixture.Options())).Data;
        var failed = new ReceiverWorkspaceReport { Generation = pending.Generation, RequestId = pending.RequestId, State = "failed", ErrorCode = "directory_unavailable" };
        using (var invalid = await ReportAsync(route, failed with { ActualPath = "untrusted arbitrary free text" }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using (var accepted = await ReportAsync(route, failed)) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("failed", (await WorkspaceAsync(route)).State);
        var retry = await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        Assert.Equal(2, retry.Data.Generation);
        Assert.Equal("D:\\missing-fixed-root", retry.Data.RequestedPath);
    }

    [Fact]
    public async Task Failed_workspace_can_be_replaced_despite_queued_messages_but_not_in_flight_or_waiting_work()
    {
        foreach (var (inFlight, waiting, allowed) in new[] { (0, 0, true), (1, 0, false), (0, 1, false) })
        {
            var route = await RouteAsync();
            using var report = await ReportAsync(route, Ready());
            var pending = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
                new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
            var failed = new ReceiverWorkspaceReport { Generation = pending.Generation, RequestId = pending.RequestId, State = "failed", ErrorCode = "directory_unavailable" };
            using var receipt = await ReportAsync(route, failed, ReceiverActivities.Queued, queued: 1, inFlight: inFlight, waiting: waiting);
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
            if (allowed)
            {
                var fresh = await Admin.RequestReceiverSessionAsync(route.ProjectId,
                    new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
                Assert.Equal(pending.Generation + 1, fresh.Data.Generation);
            }
            else
            {
                var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
                    new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options()));
                Assert.Equal(BusinessErrorCodes.ResourceBusy, error.Code);
                Assert.Equal(pending.Generation, (await WorkspaceAsync(route)).Generation);
            }
        }
    }

    [Fact]
    public async Task Active_execution_prevents_native_context_replacement_even_when_receiver_reports_idle()
    {
        var route = await RouteAsync();
        using var report = await ReportAsync(route, Ready());
        var task = await fixture.CreateRootTaskViaProposalAsync(route.World.Lead, route.ProjectId, route.World.Developer.Agent.AgentId);
        await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(route.Client, route.ProjectId, CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = task.Version });
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ActiveRunExists, error.Code);
        Assert.Equal(0, (await WorkspaceAsync(route)).Generation);
    }

    [Fact]
    public async Task New_session_request_clears_old_runtime_before_the_matching_receipt()
    {
        var route = await RouteAsync();
        using var report = await ReportAsync(route, Ready(), runtime: new ReceiverRuntime { ObservedAt = DateTimeOffset.UtcNow });
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.NotNull((await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId).Receiver!.Runtime);
        var pending = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
        Assert.Null((await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId).Receiver!.Runtime);
        using var applied = await ReportAsync(route, Ready(pending));
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Null((await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId).Receiver!.Runtime);
    }

    [Fact]
    public async Task Private_state_directory_cannot_be_requested_as_workspace()
    {
        var route = await RouteAsync();
        foreach (var path in new[] { "D:\\fixed-root\\.harness", "/fixed-root/.harness/receiver/state", "D:\\fixed-root\\.HARNESS.\\nested" })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
                new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true, RequestedPath = path }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        }
    }

    [Fact]
    public async Task Private_conversation_supports_workspace_request_and_keeps_its_fixed_member()
    {
        var route = await RouteAsync();
        var direct = await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = route.World.Developer.Connector.ConnectorId }, fixture.Options());
        var members = await Queries.GetMembersAsync(direct.Data.ProjectId);
        var member = Assert.Single(members.Members);
        var privateRoute = route with { ProjectId = direct.Data.ProjectId, MembershipId = member.MembershipId };
        using var report = await ReportAsync(privateRoute, Ready());
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var changed = await Admin.RequestReceiverSessionAsync(privateRoute.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = privateRoute.MembershipId, ChangeWorkspace = true, RequestedPath = "D:\\fixed-private-root" }, fixture.Options());
        Assert.Equal("D:\\fixed-private-root", changed.Data.RequestedPath);
        Assert.Single((await Queries.GetMembersAsync(privateRoute.ProjectId)).Members);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_conversation_folder_can_change_after_a_reported_receiver_goes_offline(bool direct)
    {
        var route = await RouteAsync();
        if (direct)
        {
            var project = (await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
                new OpenDirectConversationCommand { ConnectorId = route.World.Developer.Connector.ConnectorId }, fixture.Options())).Data;
            route = route with { ProjectId = project.ProjectId,
                MembershipId = Assert.Single((await Queries.GetMembersAsync(project.ProjectId)).Members).MembershipId };
        }
        using (var report = await ReportAsync(route, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        await fixture.SendCommandAsync<ReceiverReleaseResult>(route.Client, route.ProjectId, CommandOperations.ReceiversRelease,
            new ReceiverReleaseCommand { InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId },
            ReceiverKeys.Release(route.InstanceId));
        var before = (await Queries.GetSnapshotAsync(route.ProjectId)).Project;
        Assert.Equal(0, before.MessageCount);
        if (direct)
        {
            var changed = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
                new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true,
                    RequestedPath = "D:\\offline-private-folder" }, fixture.Options())).Data;
            Assert.Equal("D:\\offline-private-folder", changed.RequestedPath);
            Assert.Equal(1, changed.Generation);
        }
        else
        {
            var changed = (await Admin.UpdateProjectAsync(route.ProjectId,
                new UpdateProjectCommand { ExpectedVersion = before.Version, Repository = "D:\\offline-group-folder" }, fixture.Options())).Data;
            Assert.Equal("D:\\offline-group-folder", changed.Repository);
            Assert.Equal(0, changed.MessageCount);
            Assert.Equal("D:\\offline-group-folder", (await WorkspaceAsync(route)).RequestedPath);
        }
        Assert.Equal("pending", (await WorkspaceAsync(route)).State);
        var again = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true,
                RequestedPath = "D:\\must-wait-for-first-request" }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, again.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Public_history_in_another_branch_locks_folder_without_changing_version_or_workspace(bool card)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        if (card)
            await fixture.SendCommandAsync<InteractionView>(world.Developer.Client, projectId, CommandOperations.InteractionsCreate,
                new CreateInteractionCommand { Kind = InteractionKinds.Text, Title = "Fixed question", NativeRef = "folder-lock-card", ExpiresInSeconds = 600 });
        else
            await fixture.GetService<ICommandService>().SendMessageAsync(projectId,
                new SendMessageCommand { Body = "Fixed folder lock message", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var branches = await Queries.GetConversationBranchesAsync(projectId);
        await Admin.CreateConversationBranchAsync(projectId,
            new CreateConversationBranchCommand { ExpectedActiveBranchId = branches.ActiveBranchId,
                ExpectedBranchRevision = branches.BranchRevision }, fixture.Options());
        var before = await Queries.GetSnapshotAsync(projectId);
        Assert.Empty(before.RecentMessages);
        Assert.Equal(1, before.Project.MessageCount);
        Assert.Equal(1, (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == projectId).MessageCount);
        using (var list = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/projects"))
            Assert.Equal(1, list.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray()
                .Single(item => item.GetProperty("project_id").GetGuid() == projectId).GetProperty("message_count").GetInt32());
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(projectId,
            new UpdateProjectCommand { ExpectedVersion = before.Project.Version, Name = "Must not rename", Repository = "D:\\locked-folder" }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.FolderLocked, error.Code);
        Assert.Equal("已有聊天记录，文件夹已锁定", error.Message);
        Assert.Equal(409, BusinessErrorStatus.GetHttpStatus(error.Code));
        var after = await Queries.GetSnapshotAsync(projectId);
        Assert.Equal(before.Project.Version, after.Project.Version);
        Assert.Equal(before.Project.Name, after.Project.Name);
        Assert.Equal(before.Project.Repository, after.Project.Repository);
        var renamed = (await Admin.UpdateProjectAsync(projectId,
            new UpdateProjectCommand { ExpectedVersion = after.Project.Version, Name = "Allowed rename" }, fixture.Options())).Data;
        Assert.Equal(1, renamed.MessageCount);
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var changed = session.QueryNoTracking<EventRecord>().Where(item => item.ProjectId == projectId && item.Type == "project.updated")
            .OrderByDescending(item => item.Seq).First();
        using var payload = JsonDocument.Parse(changed.PayloadJson);
        Assert.Equal(1, payload.RootElement.GetProperty("message_count").GetInt32());
    }

    [Fact]
    public async Task Direct_conversation_history_prevents_workspace_rebinding_but_allows_same_path_restart()
    {
        var route = await RouteAsync();
        var project = (await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = route.World.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        route = route with { ProjectId = project.ProjectId,
            MembershipId = Assert.Single((await Queries.GetMembersAsync(project.ProjectId)).Members).MembershipId };
        using (var report = await ReportAsync(route, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        await fixture.GetService<ICommandService>().SendMessageAsync(route.ProjectId,
            new SendMessageCommand { Body = "Fixed direct history", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var before = (await Queries.GetSnapshotAsync(route.ProjectId)).Project;
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true,
                RequestedPath = "D:\\locked-private-folder" }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.FolderLocked, error.Code);
        Assert.Equal(before.Version, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.Version);
        Assert.Equal(0, (await WorkspaceAsync(route)).Generation);
        var updateError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(route.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = before.Version, Repository = "D:\\locked-direct-project" }, fixture.Options()));
        // Group-project updates remain unavailable in a direct conversation.
        Assert.Equal(BusinessErrorCodes.InvalidTransition, updateError.Code);
        Assert.Equal(before.Version, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.Version);
        var same = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true, RequestedPath = null }, fixture.Options())).Data;
        Assert.Equal(1, same.Generation);
    }

    [Fact]
    public async Task Project_message_count_distinguishes_an_older_server_from_an_explicit_empty_conversation()
    {
        var project = (await fixture.CreateWorldAsync(includeReviewer: false)).Project;
        Assert.Equal(0, project.MessageCount);
        var json = JsonSerializer.SerializeToNode(project, HarnessJson.Options)!;
        json.AsObject().Remove("message_count");
        Assert.Null(json.Deserialize<ProjectView>(HarnessJson.Options)!.MessageCount);
    }

    private sealed record Route(World World, Guid ProjectId, Guid MembershipId, HttpClient Client)
    {
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
    }

    private async Task<Route> RouteAsync(string? repository = null)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        if (repository is not null)
            await Admin.UpdateProjectAsync(world.Project.ProjectId,
                new UpdateProjectCommand { ExpectedVersion = world.Project.Version, Repository = repository }, fixture.Options());
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId,
            new InviteProjectMembersCommand { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        return new Route(world, world.Project.ProjectId, member.MembershipId, world.Developer.Client);
    }

    private async Task<ReceiverWorkspaceView> WorkspaceAsync(Route route) =>
        (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId).Workspace!;

    private static ReceiverWorkspaceReport Ready(ReceiverWorkspaceView? binding = null) => new()
    {
        Generation = binding?.Generation ?? 0, RequestId = binding?.RequestId, State = "ready",
        ActualPath = "D:\\fixed-test-workspace", HostName = "fixed-test-machine", PathKind = "windows"
    };

    private Task<HttpResponseMessage> ReportAsync(Route route, ReceiverWorkspaceReport? workspace, string activity = ReceiverActivities.Idle, bool supported = true, ReceiverRuntime? runtime = null, int queued = 0, int? inFlight = null, int waiting = 0)
    {
        var seq = ++route.Seq;
        var command = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = supported ? "supported" : "unsupported", Reason = supported ? null : "not_implemented" } },
            Session = "ready", Activity = activity, ActivitySince = route.StartedAt,
            Queue = new ReceiverQueueCounts { Queued = queued, InFlight = inFlight ?? (activity == ReceiverActivities.Responding ? 1 : 0), WaitingUser = waiting, Failed = 0, Unknown = 0 },
            Workspace = workspace, Runtime = runtime
        };
        return fixture.PostCommandRawAsync(route.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
    }

    private Task<JsonDocument> ContextAsync(Route route) => fixture.GetJsonAsync(route.Client,
        $"/api/v1/projects/{route.ProjectId}/participation/context?membership_id={route.MembershipId}");

    private async Task<(Guid MessageId, Guid EventId)> UserMessageAsync(Route route)
    {
        var sent = await fixture.GetService<ICommandService>().SendMessageAsync(route.ProjectId,
            new SendMessageCommand { Body = "Fixed test user message", ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [route.World.Developer.Agent.AgentId] }, fixture.Options());
        using var inbox = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.ProjectId}/inbox?after=0");
        var source = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("entity_id").GetGuid() == sent.Data.MessageId);
        return (sent.Data.MessageId, source.GetProperty("event_id").GetGuid());
    }

    private Task<HttpResponseMessage> OutputAsync(Route route, Guid sourceEventId) => fixture.PostCommandRawAsync(route.Client,
        route.ProjectId, CommandOperations.MessagesSend, JsonSerializer.SerializeToElement(new SendMessageCommand
        {
            Body = "Fixed test model reply", MembershipId = route.MembershipId, ClientMessageId = ReceiverKeys.Output(ReceiverKeys.ActionId(sourceEventId), 1)
        }, HarnessJson.Options), ReceiverKeys.Output(ReceiverKeys.ActionId(sourceEventId), 1));
}
