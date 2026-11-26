using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class TaskConversationTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Scoped_roots_are_discovered_only_by_opt_in_and_never_share_group_messages_or_native_bindings()
    {
        var route = await RouteAsync();
        await SendAsync(route.World.Project.ProjectId, "fixed unrelated group text");
        var first = await CreateAsync(route, "First delegation");
        var second = await CreateAsync(route, "Second delegation");
        Assert.NotEqual(first.ProjectId, second.ProjectId);
        Assert.Equal("task", first.ConversationKind);
        Assert.Equal(route.World.Project.ProjectId, first.GroupProjectId);
        Assert.DoesNotContain((await Queries.GetProjectsAsync()).Projects, project => project.ConversationKind == "task");
        using (var projects = await fixture.GetJsonAsync(route.World.Developer.Client, "/api/v1/projects"))
            Assert.DoesNotContain(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray(), project => project.GetProperty("conversation_kind").GetString() == "task");
        using (var projects = await fixture.GetJsonAsync(route.World.Developer.Client, "/api/v1/projects?include_task_conversations=true"))
            Assert.Contains(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray(), project => project.GetProperty("project_id").GetGuid() == first.ProjectId);
        var membership = Assert.Single((await Queries.GetMembersAsync(first.ProjectId)).Members);
        Assert.Equal(route.World.Developer.Agent.AgentId, membership.AgentId);
        Assert.Equal(1, membership.Workspace!.Generation);
        Assert.NotEqual((await Queries.GetMembersAsync(second.ProjectId)).Members.Single().Workspace!.RequestId, membership.Workspace.RequestId);
        using (var context = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{first.ProjectId}/participation/context?membership_id={membership.MembershipId}"))
        {
            var data = context.RootElement.GetProperty("data");
            Assert.Empty(data.GetProperty("messages").EnumerateArray());
            Assert.Equal("fixed task description", data.GetProperty("project").GetProperty("task_description").GetString());
            Assert.Equal(first.ProjectId, data.GetProperty("project").GetProperty("project_id").GetGuid());
        }
        var roots = (await Queries.GetTasksAsync(route.World.Project.ProjectId, null, null)).Items;
        Assert.Equal(2, roots.Count);
        Assert.All(roots, task => Assert.NotNull(task.ConversationProjectId));
        Assert.Equal(0, (await Queries.GetSnapshotAsync(route.World.Project.ProjectId)).Project.ActiveTaskConversationCount);
        using var groupInbox = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{route.World.Project.ProjectId}/inbox?after=0");
        Assert.DoesNotContain(groupInbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(), item =>
            item.GetProperty("event_type").GetString() is "task.created" or "proposal.decided");
    }

    [Fact]
    public async Task Local_directory_failure_is_durable_and_requires_explicit_same_path_restore_with_new_generation()
    {
        var route = await RouteAsync();
        var scope = await CreateAsync(route);
        var before = await Queries.GetSnapshotAsync(scope.ProjectId);
        await ReadyAsync(route, scope);
        await SendAsync(scope.ProjectId, "fixed pre-lock task message");
        Directory.Delete(route.Workspace);
        var failure = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(scope.ProjectId, "fixed rejected message"));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, failure.Code);
        var locked = await Queries.GetSnapshotAsync(scope.ProjectId);
        Assert.True(locked.Project.TaskDirectoryUnavailable);
        Assert.Equal(2, (await Queries.GetMessagesAsync(scope.ProjectId, null, null)).Items.Count);
        var root = (await Queries.GetTaskAsync(scope.ProjectId, scope.RootTaskId!.Value)).Task;
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RestoreTaskConversationAsync(route.World.Project.ProjectId,
            new TaskConversationCommand { TaskId = root.TaskId, ExpectedVersion = root.Version }, fixture.Options()));
        Directory.CreateDirectory(route.Workspace);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(scope.ProjectId, "fixed still rejected"));
        var restored = await Admin.RestoreTaskConversationAsync(route.World.Project.ProjectId,
            new TaskConversationCommand { TaskId = root.TaskId, ExpectedVersion = root.Version }, fixture.Options());
        Assert.False(restored.Data.TaskDirectoryUnavailable);
        var member = Assert.Single((await Queries.GetMembersAsync(scope.ProjectId)).Members);
        Assert.Equal(2, member.Workspace!.Generation);
        Assert.True(member.Workspace.HistoryAfterEventSeq > 0);
        Assert.NotEqual(before.Members.Single().Workspace!.RequestId, member.Workspace.RequestId);
        Assert.Equal("pending", member.Workspace.State);
        var rebinding = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(scope.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = member.MembershipId, ChangeWorkspace = true, RequestedPath = fixture.DataDirectory }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, rebinding.Code);
    }

    [Fact]
    public async Task Receiver_reported_directory_failure_latches_even_after_a_ready_receipt()
    {
        var route = await RouteAsync();
        var scope = await CreateAsync(route);
        var member = Assert.Single((await Queries.GetMembersAsync(scope.ProjectId)).Members);
        var binding = member.Workspace!;
        using (var failed = await ReportAsync(route, scope.ProjectId, member.MembershipId, new ReceiverWorkspaceReport
        { Generation = binding.Generation, RequestId = binding.RequestId, State = "failed", ErrorCode = "directory_unavailable" }))
            Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        await ReadyAsync(route, scope);
        Assert.True((await Queries.GetSnapshotAsync(scope.ProjectId)).Project.TaskDirectoryUnavailable);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(scope.ProjectId, "fixed rejected task text"));
    }

    [Fact]
    public async Task Legacy_delete_needs_no_receiver_capability_and_keeps_history_but_blocks_new_work()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var root = await fixture.CreateRootTaskViaProposalAsync(world.Lead, world.Project.ProjectId, world.Developer.Agent.AgentId);
        await SendAsync(world.Project.ProjectId, "fixed retained legacy text", root.TaskId);
        await Admin.ArchiveTaskConversationAsync(world.Project.ProjectId,
            new TaskConversationCommand { TaskId = root.TaskId, ExpectedVersion = root.Version }, fixture.Options());
        var archived = (await Queries.GetTaskAsync(world.Project.ProjectId, root.TaskId)).Task;
        Assert.NotNull(archived.ArchivedAt);
        Assert.Equal("canceled", archived.State);
        Assert.Contains((await Queries.GetTaskMessagesAsync(world.Project.ProjectId, root.TaskId, null)).Items,
            message => message.Body == "fixed retained legacy text");
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(world.Project.ProjectId, "fixed rejected legacy text", root.TaskId));
        Assert.Equal(0, (await Queries.GetSnapshotAsync(world.Project.ProjectId)).Project.ActiveTaskConversationCount);
    }

    [Fact]
    public async Task Migrating_legacy_root_preserves_task_identity_and_only_imports_its_public_tree_history()
    {
        var route = await RouteAsync();
        var projectId = route.World.Project.ProjectId;
        var root = await fixture.CreateRootTaskViaProposalAsync(route.World.Lead, projectId, route.World.Developer.Agent.AgentId);
        var child = await Commands.CreateTaskAsync(projectId, new CreateTaskCommand
        { ParentTaskId = root.TaskId, ExpectedParentVersion = root.Version, Title = "fixed child", Description = "fixed child description", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options());
        var first = await SendAsync(projectId, "fixed root history", root.TaskId);
        await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "fixed child thread reply", TaskId = child.Data.TaskId, ParentMessageId = first.Data.MessageId, ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        await SendAsync(projectId, "fixed unrelated group history");
        var version = (await Queries.GetTaskAsync(projectId, root.TaskId)).Task.Version;
        var opened = await Admin.OpenTaskConversationAsync(projectId, new OpenTaskConversationCommand
        { TaskId = root.TaskId, ExpectedVersion = version, WorkspacePath = route.Workspace, IncludeHistory = true }, fixture.Options());
        Assert.Equal(root.TaskId, opened.Data.RootTaskId);
        Assert.Contains("fixed root history", opened.Data.TaskHistory);
        Assert.Contains("fixed child thread reply", opened.Data.TaskHistory);
        Assert.DoesNotContain("fixed unrelated group history", opened.Data.TaskHistory);
        var detail = await Queries.GetTaskAsync(projectId, root.TaskId);
        Assert.Equal(opened.Data.ProjectId, detail.Task.ProjectId);
        Assert.Equal(child.Data.TaskId, Assert.Single(detail.Children).TaskId);
        Assert.Equal(2, (await Queries.GetTaskMessagesAsync(projectId, root.TaskId, null)).Items.Count);
        Assert.Empty((await Queries.GetMessagesAsync(opened.Data.ProjectId, null, null)).Items);
    }

    [Fact]
    public async Task Cross_scope_action_sources_cannot_publish_and_archived_scope_stays_readable()
    {
        var route = await RouteAsync();
        var first = await CreateAsync(route);
        var second = await CreateAsync(route);
        await ReadyAsync(route, first);
        await ReadyAsync(route, second);
        var source = await SendAsync(first.ProjectId, "fixed first scope input");
        using var inbox = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{first.ProjectId}/inbox?after=0");
        var eventId = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("entity_id").GetGuid() == source.Data.MessageId).GetProperty("event_id").GetGuid();
        var member = Assert.Single((await Queries.GetMembersAsync(second.ProjectId)).Members);
        var output = ReceiverKeys.Output(ReceiverKeys.ActionId(eventId), 1);
        using var reply = await fixture.PostCommandRawAsync(route.World.Developer.Client, second.ProjectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "fixed cross scope rejected", ClientMessageId = output, MembershipId = member.MembershipId }, HarnessJson.Options), output);
        Assert.Equal(HttpStatusCode.Conflict, reply.StatusCode);
        var root = (await Queries.GetTaskAsync(first.ProjectId, first.RootTaskId!.Value)).Task;
        await Admin.ArchiveTaskConversationAsync(route.World.Project.ProjectId,
            new TaskConversationCommand { TaskId = root.TaskId, ExpectedVersion = root.Version }, fixture.Options());
        Assert.NotNull((await Queries.GetSnapshotAsync(first.ProjectId)).Project.TaskArchivedAt);
        Assert.Equal(2, (await Queries.GetMessagesAsync(first.ProjectId, null, null)).Items.Count);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(first.ProjectId, "fixed archive rejected"));
    }

    [Fact]
    public async Task Expired_capability_report_cannot_authorize_a_new_task_scope()
    {
        var route = await RouteAsync();
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => CreateAsync(route));
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, error.Code);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Locked_scope_allows_truthful_unknown_and_resource_release_before_explicit_recovery()
    {
        var route = await RouteAsync();
        var scope = await CreateAsync(route);
        await ReadyAsync(route, scope);
        var claim = await ClaimAsync(route, scope);
        Directory.Delete(route.Workspace);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(scope.ProjectId, "fixed lock trigger"));
        var unknown = await Commands.MarkRunUnknownAsync(scope.ProjectId, new MarkRunUnknownCommand
        { TaskId = scope.RootTaskId!.Value, RunId = claim.Data.RunId, ExpectedVersion = claim.Data.Version, Reason = "fixed unverified stop" }, fixture.Options());
        var released = await Commands.ReleaseResourcesAsync(scope.ProjectId, new ReleaseResourcesCommand
        { TaskId = scope.RootTaskId.Value, RunId = claim.Data.RunId, ExpectedVersion = unknown.Data.Version, Evidence = "fixed user stop verification" }, fixture.Options());
        Directory.CreateDirectory(route.Workspace);
        var restored = await Admin.RestoreTaskConversationAsync(route.World.Project.ProjectId, new TaskConversationCommand
        { TaskId = scope.RootTaskId.Value, ExpectedVersion = released.Data.Version }, fixture.Options());
        Assert.False(restored.Data.TaskDirectoryUnavailable);
        Assert.Equal("interrupted", Assert.Single((await Queries.GetTaskAsync(scope.ProjectId, scope.RootTaskId.Value)).Runs).ExecutionState);
    }

    [Fact]
    public async Task Archive_requests_real_execution_cancellation_without_faking_a_stopped_run()
    {
        var route = await RouteAsync();
        var scope = await CreateAsync(route);
        await ReadyAsync(route, scope);
        var claim = await ClaimAsync(route, scope);
        await Admin.ArchiveTaskConversationAsync(route.World.Project.ProjectId, new TaskConversationCommand
        { TaskId = scope.RootTaskId!.Value, ExpectedVersion = claim.Data.Version }, fixture.Options());
        var detail = await Queries.GetTaskAsync(scope.ProjectId, scope.RootTaskId.Value);
        Assert.Equal("cancel_requested", Assert.Single(detail.Runs).ExecutionState);
        Assert.Equal("canceled", detail.Task.State);
        var finish = await fixture.SendCommandAsync<RunStateResult>(route.World.Developer.Client, scope.ProjectId, CommandOperations.RunsFinish,
            new FinishRunCommand { TaskId = scope.RootTaskId.Value, RunId = claim.Data.RunId, ExpectedVersion = detail.Task.Version, Outcome = "interrupted" });
        Assert.Equal("interrupted", finish.Data.RunState);
        Assert.NotNull((await Queries.GetSnapshotAsync(scope.ProjectId)).Project.TaskArchivedAt);
    }

    [Fact]
    public async Task Parent_dispatch_pause_and_member_removal_apply_to_existing_scopes()
    {
        var route = await RouteAsync();
        var scope = await CreateAsync(route);
        await ReadyAsync(route, scope);
        var group = (await Queries.GetSnapshotAsync(route.World.Project.ProjectId)).Project;
        await Admin.SetDispatchPausedAsync(group.ProjectId, new SetDispatchPausedCommand
        { ExpectedVersion = group.Version, Paused = true }, fixture.Options());
        var paused = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => ClaimAsync(route, scope));
        Assert.Equal(BusinessErrorCodes.TaskNotClaimable, paused.Code);
        await Admin.RemoveProjectMemberAsync(group.ProjectId, route.World.Developer.Agent.AgentId, fixture.Options());
        using (var projects = await fixture.GetJsonAsync(route.World.Developer.Client, "/api/v1/projects?include_task_conversations=true"))
            Assert.DoesNotContain(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray(), project => project.GetProperty("project_id").GetGuid() == scope.ProjectId);
        using var messages = await route.World.Developer.Client.GetAsync($"/api/v1/projects/{scope.ProjectId}/messages");
        Assert.Equal(HttpStatusCode.NotFound, messages.StatusCode);
    }

    [Fact]
    public async Task Remote_windows_directory_is_validated_by_receiver_not_Hub_filesystem()
    {
        var route = await RouteAsync();
        var member = (await Queries.GetMembersAsync(route.World.Project.ProjectId)).Members.Single(item => item.AgentId == route.World.Developer.Agent.AgentId);
        using (var remote = await ReportAsync(route, route.World.Project.ProjectId, member.MembershipId, new ReceiverWorkspaceReport
        { Generation = 0, State = "ready", ActualPath = "C:\\fixed-remote-workspace", HostName = "fixed-remote-machine", PathKind = "windows" }))
            Assert.Equal(HttpStatusCode.OK, remote.StatusCode);
        var root = await fixture.CreateRootTaskViaProposalAsync(route.World.Lead, route.World.Project.ProjectId, route.World.Developer.Agent.AgentId);
        var scope = await Admin.OpenTaskConversationAsync(route.World.Project.ProjectId, new OpenTaskConversationCommand
        { TaskId = root.TaskId, ExpectedVersion = root.Version, WorkspacePath = "C:\\fixed-remote-task-" + Guid.NewGuid().ToString("N") }, fixture.Options());
        await SendAsync(scope.Data.ProjectId, "fixed remote queued message");
        Assert.False((await Queries.GetSnapshotAsync(scope.Data.ProjectId)).Project.TaskDirectoryUnavailable);
    }

    [Fact]
    public async Task Task_history_paging_is_bounded_and_moved_group_actions_are_fenced()
    {
        var route = await RouteAsync();
        var projectId = route.World.Project.ProjectId;
        var root = await fixture.CreateRootTaskViaProposalAsync(route.World.Lead, projectId, route.World.Developer.Agent.AgentId);
        using var inbox = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{projectId}/inbox?after=0");
        var source = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("event_type").GetString() == "task.created").GetProperty("event_id").GetGuid();
        for (var i = 0; i < 103; i++) await SendAsync(projectId, "fixed task history " + i, root.TaskId);
        var first = await Queries.GetTaskMessagesAsync(projectId, root.TaskId, null);
        Assert.Equal(50, first.Items.Count);
        var second = await Queries.GetTaskMessagesAsync(projectId, root.TaskId, first.NextCursor);
        Assert.Equal(50, second.Items.Count);
        var third = await Queries.GetTaskMessagesAsync(projectId, root.TaskId, second.NextCursor);
        Assert.Equal(3, third.Items.Count);
        Assert.Null(third.NextCursor);
        Assert.Equal(103, first.Items.Concat(second.Items).Concat(third.Items).Select(message => message.MessageId).Distinct().Count());
        await Admin.OpenTaskConversationAsync(projectId, new OpenTaskConversationCommand
        { TaskId = root.TaskId, ExpectedVersion = root.Version, WorkspacePath = route.Workspace }, fixture.Options());
        var output = ReceiverKeys.Output(ReceiverKeys.ActionId(source), 1);
        using var stale = await fixture.PostCommandRawAsync(route.World.Developer.Client, projectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand
            { Body = "fixed stale group output", ClientMessageId = output, MembershipId = (await Queries.GetMembersAsync(projectId)).Members.Single(item => item.AgentId == route.World.Developer.Agent.AgentId).MembershipId }, HarnessJson.Options), output);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    private async Task<CommandResult<ClaimTaskResult>> ClaimAsync(Route route, ProjectView scope)
    {
        using var inbox = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{scope.ProjectId}/inbox?after=0");
        var source = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("event_type").GetString() == "task.created").GetProperty("event_id").GetGuid();
        var root = (await Queries.GetTaskAsync(scope.ProjectId, scope.RootTaskId!.Value)).Task;
        return await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(route.World.Developer.Client, scope.ProjectId, CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = root.TaskId, ExpectedVersion = root.Version }, ReceiverKeys.Output(ReceiverKeys.ActionId(source), 1));
    }

    [Fact]
    public async Task Only_actual_participants_join_and_child_delegation_wakes_new_participant_in_the_same_scope()
    {
        var route = await RouteAsync();
        var second = await AddSecondReceiverAsync(route);
        var scope = await CreateAsync(route);
        Assert.Single((await Queries.GetMembersAsync(scope.ProjectId)).Members);
        using (var projects = await fixture.GetJsonAsync(second.World.Developer.Client, "/api/v1/projects?include_task_conversations=true"))
            Assert.DoesNotContain(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray(), project => project.GetProperty("project_id").GetGuid() == scope.ProjectId);
        var delegated = await Commands.DelegateTaskAsync(scope.ProjectId, new DelegateTaskCommand
        {
            TaskId = scope.RootTaskId!.Value, ExpectedVersion = 1, TargetAgentId = second.World.Developer.Agent.AgentId,
            Title = "Fixed child work", Description = "fixed child work description", Acceptance = [new AcceptanceCriterion { Text = "Done" }]
        }, fixture.Options());
        Assert.Equal(scope.RootTaskId, delegated.Data.RootTaskId);
        Assert.Equal(2, (await Queries.GetMembersAsync(scope.ProjectId)).Members.Count);
        Assert.Single((await Queries.GetTasksAsync(route.World.Project.ProjectId, null, null)).Items);
        var directed = (await Queries.GetMessagesAsync(scope.ProjectId, null, null)).Items.Single(message => message.TaskId == delegated.Data.TaskId);
        Assert.Contains("Fixed child work", directed.Body);
        Assert.Contains("fixed child work description", directed.Body);
        Assert.Equal(second.World.Developer.Agent.AgentId, Assert.Single(directed.Mentions));
        var childReply = await Commands.SendMessageAsync(scope.ProjectId, new SendMessageCommand
        { Body = "fixed followup to child request", ParentMessageId = directed.MessageId, ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        Assert.Equal(delegated.Data.TaskId, (await Queries.GetMessageAsync(scope.ProjectId, childReply.Data.MessageId)).TaskId);
        using var inbox = await fixture.GetJsonAsync(second.World.Developer.Client, $"/api/v1/projects/{scope.ProjectId}/inbox?after=0");
        Assert.Contains(inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(), item =>
            item.GetProperty("event_type").GetString() == "message.created" && item.GetProperty("entity_id").GetGuid() == directed.MessageId);
        Assert.Contains(inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(), item =>
            item.GetProperty("event_type").GetString() == "message.created" && item.GetProperty("entity_id").GetGuid() == childReply.Data.MessageId);
    }

    [Fact]
    public async Task Failed_late_delegation_rolls_back_membership_allowlist_and_request_messages()
    {
        var route = await RouteAsync();
        var scope = await CreateAsync(route);
        var unsupported = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.DelegateTaskAsync(scope.ProjectId,
            new DelegateTaskCommand { TaskId = scope.RootTaskId!.Value, ExpectedVersion = 1, TargetAgentId = route.World.Lead.Agent.AgentId,
                Title = "fixed rejected target", Description = "fixed description", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, unsupported.Code);
        var second = await AddSecondReceiverAsync(route);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.DelegateTaskAsync(scope.ProjectId,
            new DelegateTaskCommand { TaskId = scope.RootTaskId!.Value, ExpectedVersion = 1, TargetAgentId = second.World.Developer.Agent.AgentId,
                Title = "", Description = "fixed invalid request", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options()));
        Assert.Single((await Queries.GetMembersAsync(scope.ProjectId)).Members);
        Assert.Single((await Queries.GetMessagesAsync(scope.ProjectId, null, null)).Items);
        using var projects = await fixture.GetJsonAsync(second.World.Developer.Client, "/api/v1/projects?include_task_conversations=true");
        Assert.DoesNotContain(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray(), project => project.GetProperty("project_id").GetGuid() == scope.ProjectId);
    }

    [Fact]
    public async Task Archiving_an_already_completed_root_preserves_completed_state_without_false_cancellation_event()
    {
        var route = await RouteAsync();
        var scope = await CreateAsync(route);
        var sessions = fixture.GetService<IDataSessionFactory>();
        await using (var write = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            var task = write.Query<TaskItem>().Single(item => item.Id == scope.RootTaskId);
            task.Complete();
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var completed = (await Queries.GetTaskAsync(scope.ProjectId, scope.RootTaskId!.Value)).Task;
        await Admin.ArchiveTaskConversationAsync(route.World.Project.ProjectId,
            new TaskConversationCommand { TaskId = completed.TaskId, ExpectedVersion = completed.Version }, fixture.Options());
        Assert.Equal("completed", (await Queries.GetTaskAsync(scope.ProjectId, completed.TaskId)).Task.State);
        await using var read = await sessions.BeginReadAsync(CancellationToken.None);
        Assert.False(read.QueryNoTracking<EventRecord>().Any(item => item.ProjectId == scope.ProjectId && item.Type == "task.canceled"));
    }

    private async Task<Route> AddSecondReceiverAsync(Route first)
    {
        var second = new Route { World = first.World with { Developer = first.World.Lead }, Workspace = first.Workspace };
        var members = await Admin.InviteProjectMembersAsync(first.World.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = second.World.Developer.Agent.AgentId, ConnectorId = second.World.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == second.World.Developer.Agent.AgentId);
        using var report = await ReportAsync(second, first.World.Project.ProjectId, member.MembershipId, new ReceiverWorkspaceReport
        { Generation = 0, State = "ready", ActualPath = first.Workspace, HostName = Environment.MachineName, PathKind = "windows" });
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        return second;
    }

    private sealed class Route
    {
        public required World World { get; init; }
        public required string Workspace { get; init; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
    }

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var workspace = Path.Combine(fixture.DataDirectory, "task-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var route = new Route { World = world, Workspace = workspace };
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        using var report = await ReportAsync(route, world.Project.ProjectId, member.MembershipId, new ReceiverWorkspaceReport
        { Generation = 0, State = "ready", ActualPath = workspace, HostName = Environment.MachineName, PathKind = "windows" });
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        return route;
    }

    private async Task<ProjectView> CreateAsync(Route route, string title = "Fixed isolated delegation")
    {
        var proposal = await fixture.InvokeLegacyCommandAsync<ProposalView>(route.World.Lead.Client, route.World.Project.ProjectId,
            CommandOperations.ProposalsCreate, new CreateProposalCommand
            { Title = title, Description = "fixed task description", Acceptance = ["Done"], SuggestedExecutorAgentId = route.World.Developer.Agent.AgentId,
                MembershipId = (await Queries.GetMembersAsync(route.World.Project.ProjectId)).Members.Single(member => member.AgentId == route.World.Lead.Agent.AgentId).MembershipId });
        var confirmed = await Commands.DecideProposalAsync(route.World.Project.ProjectId, new DecideProposalCommand
        { ProposalId = proposal.Data.ProposalId, ExpectedVersion = proposal.Data.Version, Decision = "confirm", WorkspacePath = route.Workspace }, fixture.Options());
        Assert.NotNull(confirmed.Data.ConversationProjectId);
        return (await Queries.GetSnapshotAsync(confirmed.Data.ConversationProjectId.Value)).Project;
    }

    private async Task ReadyAsync(Route route, ProjectView scope)
    {
        var member = Assert.Single((await Queries.GetMembersAsync(scope.ProjectId)).Members);
        using var report = await ReportAsync(route, scope.ProjectId, member.MembershipId, new ReceiverWorkspaceReport
        { Generation = member.Workspace!.Generation, RequestId = member.Workspace.RequestId, State = "ready", ActualPath = route.Workspace, HostName = Environment.MachineName, PathKind = "windows" });
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
    }

    private Task<HttpResponseMessage> ReportAsync(Route route, Guid projectId, Guid membershipId, ReceiverWorkspaceReport workspace)
    {
        var seq = ++route.Seq;
        return fixture.PostCommandRawAsync(route.World.Developer.Client, projectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(new ReceiverReportCommand
            {
                MembershipId = membershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
                InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
                Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
                Capabilities = new Dictionary<string, ReceiverCapability>
                { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" }, [ReceiverCapabilityKeys.TaskConversations] = new() { State = "supported" } },
                Session = "ready", Activity = "idle", ActivitySince = route.StartedAt,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }, Workspace = workspace
            }, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
    }

    private Task<CommandResult<SendMessageResult>> SendAsync(Guid projectId, string body, Guid? taskId = null) =>
        Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = body, TaskId = taskId, ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
}
