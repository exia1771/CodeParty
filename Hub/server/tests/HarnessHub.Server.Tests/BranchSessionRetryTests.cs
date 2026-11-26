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

public sealed class BranchSessionRetryTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Failed_branch_retries_while_base_is_busy_and_fences_idempotent_or_stale_retries()
    {
        var route = await RouteAsync();
        var before = await RowAsync(route);
        await ReportAsync(route, Element(before, failed: true), baseBusy: true);
        var command = Retry(route, before);
        var options = fixture.Options();
        var retried = await Admin.RequestReceiverSessionAsync(route.ProjectId, command, options);
        Assert.Equal(before.SessionGeneration + 1, retried.Data.Generation);
        Assert.Equal(route.BranchId, retried.Data.BranchId);
        Assert.Equal(route.Binding.RequestedPath, retried.Data.RequestedPath);
        Assert.Equal(BranchSessionModes.Fresh, retried.Data.SessionMode);
        Assert.NotEqual(before.SessionRequestId, retried.Data.RequestId);
        Assert.Equal(route.Binding.Generation, (await BaseAsync(route)).SessionGeneration);
        Assert.Equal(retried.Data.Generation, (await Admin.RequestReceiverSessionAsync(route.ProjectId, command, options)).Data.Generation);
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverSessionAsync(route.ProjectId, command, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            command with { ExpectedGeneration = retried.Data.Generation, ExpectedRequestId = retried.Data.RequestId }, fixture.Options()));
        Assert.Single(await RowsAsync(route));
    }

    [Fact]
    public async Task Explicit_branch_validates_identity_capability_scope_and_shared_directory_without_mutation()
    {
        var route = await RouteAsync();
        var row = await RowAsync(route);
        await ReportAsync(route, Element(row, failed: true));
        var retry = Retry(route, row);
        foreach (var bad in new[]
        {
            retry with { BranchId = Guid.Empty }, retry with { ExpectedGeneration = null },
            retry with { ExpectedRequestId = Guid.Empty }, retry with { ChangeWorkspace = true, RequestedPath = fixture.DataDirectory }
        }) await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestReceiverSessionAsync(route.ProjectId, bad, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            retry with { ExpectedRequestId = Guid.NewGuid() }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            retry with { ExpectedConnectorId = route.World.Developer.Connector.ConnectorId, ExpectedReceiverInstanceId = Guid.NewGuid() }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            retry with { BranchId = Guid.NewGuid() }, fixture.Options()));
        var otherWorld = await fixture.CreateWorldAsync(includeReviewer: false);
        var foreign = (await Queries.GetConversationBranchesAsync(otherWorld.Project.ProjectId)).ActiveBranchId;
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            retry with { BranchId = foreign }, fixture.Options()));
        Assert.Equal(row.SessionGeneration, (await RowAsync(route)).SessionGeneration);
        // Base commands retain their old optional-CAS behavior; explicit base ids require the base's own identity.
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            retry with { BranchId = route.Binding.BranchId, ExpectedGeneration = route.Binding.Generation + 1 }, fixture.Options()));
        var baseRetry = await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        Assert.Equal(route.Binding.Generation + 1, baseRetry.Data.Generation);
        Assert.Equal(row.SessionGeneration, (await RowAsync(route)).SessionGeneration);
    }

    [Fact]
    public async Task Retry_requires_the_selected_branch_to_be_idle_and_pending_interactions_block_only_their_branch()
    {
        var route = await RouteAsync();
        var row = await RowAsync(route);
        var busy = Element(row) with { Activity = ReceiverActivities.Responding, Queue = Counts(inFlight: 1) };
        await ReportAsync(route, busy);
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.RequestReceiverSessionAsync(route.ProjectId, Retry(route, row), fixture.Options()));
        await ReportAsync(route, Element(row));
        using (var created = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.InteractionsCreate,
            JsonSerializer.SerializeToElement(new CreateInteractionCommand
            {
                Kind = InteractionKinds.Text, Title = "Fixed retry-blocking branch question", NativeRef = "fixed-retry-question",
                ExpiresInSeconds = 7200, MembershipId = route.MembershipId
            }, HarnessJson.Options), $"act:e{route.SourceEventId:N}:1"))
            Assert.True(created.StatusCode == HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        // Even a receiver that accidentally reports idle cannot discard an outstanding question.
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.RequestReceiverSessionAsync(route.ProjectId, Retry(route, row), fixture.Options()));
        var baseRetry = await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        Assert.Equal(route.Binding.BranchId, baseRetry.Data.BranchId);
    }

    [Fact]
    public async Task Closed_branch_can_resume_its_own_generation_while_history_keeps_the_shared_folder_locked()
    {
        var route = await RouteAsync();
        var row = await RowAsync(route);
        await ReportAsync(route, Element(row));
        var changedPath = Path.Combine(fixture.DataDirectory, "fixed-new-directory");
        await ErrorAsync(BusinessErrorCodes.FolderLocked, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true, RequestedPath = changedPath }, fixture.Options()));
        Assert.Equal(route.Binding.Generation, (await BaseAsync(route)).SessionGeneration);
        // Same directory is safe; it changes only the base's native generation.
        var samePath = await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ChangeWorkspace = true, RequestedPath = route.Binding.RequestedPath }, fixture.Options());
        route.Binding = samePath.Data;
        await ReportAsync(route, Element(row));
        await Admin.CloseBranchSessionsForRestartAsync();
        Assert.False((await RowAsync(route)).IsOpen);
        var resumed = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            Retry(route, row) with { ResumeBranchSession = true }, fixture.Options())).Data;
        Assert.Equal(BranchSessionModes.Resume, resumed.SessionMode);
        Assert.Equal(row.SessionGeneration + 1, resumed.Generation);
        Assert.Equal(row.BranchId, resumed.BranchId);
        Assert.Equal(route.Binding.Generation, (await BaseAsync(route)).SessionGeneration);
    }

    [Fact]
    public async Task Branch_retry_rejects_deleted_targets_and_a_receiver_that_lost_the_capability()
    {
        var route = await RouteAsync();
        var row = await RowAsync(route);
        await ReportAsync(route, Element(row));
        await ReportAsync(route, null, supportsBranches: false);
        await ErrorAsync(BusinessErrorCodes.UnsupportedCapability, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            Retry(route, row), fixture.Options()));
        await ReportAsync(route, null);
        var branches = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var target = branches.Branches.Single(item => item.BranchId == route.BranchId);
        await Admin.DeleteConversationBranchAsync(route.ProjectId, route.BranchId, new DeleteConversationBranchCommand
        {
            ExpectedVersion = target.Version, ExpectedActiveBranchId = branches.ActiveBranchId, ExpectedBranchRevision = branches.BranchRevision
        }, fixture.Options());
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            Retry(route, row), fixture.Options()));
        Assert.Equal(row.SessionGeneration, (await RowAsync(route)).SessionGeneration);
    }

    [Fact]
    public async Task Live_background_work_blocks_only_the_branch_that_owns_it()
    {
        var route = await RouteAsync();
        var row = await RowAsync(route);
        await ReportAsync(route, Element(row));
        await BackgroundAsync(route, row.BranchId, row.SessionGeneration, revision: 1, running: true);
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            Retry(route, row), fixture.Options()));
        await BackgroundAsync(route, row.BranchId, row.SessionGeneration, revision: 2, running: false);
        await BackgroundAsync(route, null, route.Binding.Generation, revision: 1, running: true);
        var retried = await Admin.RequestReceiverSessionAsync(route.ProjectId, Retry(route, row), fixture.Options());
        Assert.Equal(row.SessionGeneration + 1, retried.Data.Generation);
    }

    [Fact]
    public async Task Deleted_base_cannot_be_reopened_by_omitting_branch_but_live_extra_still_retries()
    {
        var route = await RouteAsync();
        var row = await RowAsync(route);
        await ReportAsync(route, Element(row));
        var before = await BaseAsync(route);
        var branches = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var switched = (await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        {
            BranchId = route.BranchId, ExpectedActiveBranchId = branches.ActiveBranchId, ExpectedBranchRevision = branches.BranchRevision
        }, fixture.Options())).Data;
        var oldBase = switched.Branches.Single(item => item.BranchId == route.Binding.BranchId);
        await Admin.DeleteConversationBranchAsync(route.ProjectId, oldBase.BranchId, new DeleteConversationBranchCommand
        {
            ExpectedVersion = oldBase.Version, ExpectedActiveBranchId = switched.ActiveBranchId, ExpectedBranchRevision = switched.BranchRevision
        }, fixture.Options());
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options()));
        var after = await BaseAsync(route);
        Assert.Equal(before.SessionGeneration, after.SessionGeneration);
        Assert.NotNull(after.SessionClosedAt);
        var retried = await Admin.RequestReceiverSessionAsync(route.ProjectId, Retry(route, row), fixture.Options());
        Assert.Equal(row.SessionGeneration + 1, retried.Data.Generation);
        Assert.Equal(route.BranchId, retried.Data.BranchId);
    }

    private async Task BackgroundAsync(Route route, Guid? branchId, long generation, long revision, bool running)
    {
        var now = fixture.Clock.UtcNow;
        var command = new ReceiverWorkSyncCommand
        {
            MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = generation,
            BranchId = branchId, SessionKey = branchId is null ? "fixed-base-session" : "fixed-branch-session", Revision = revision,
            Snapshot = new ReceiverWorkSnapshot
            {
                UpdatedAt = now, Files = [], Plan = [], Steps = [],
                BackgroundTasks = [new ReceiverBackgroundTask
                {
                    Id = "fixed-background-command", Kind = ReceiverBackgroundTaskKinds.Command,
                    Status = running ? ReceiverWorkItemStatuses.Running : ReceiverWorkItemStatuses.Completed,
                    StartedAt = route.StartedAt, UpdatedAt = now, EndedAt = running ? null : now
                }]
            }
        };
        using var response = await route.World.Developer.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-work/sync",
            new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), System.Text.Encoding.UTF8, "application/json"));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private RequestReceiverSessionCommand Retry(Route route, BranchSession row) => new()
    {
        MembershipId = route.MembershipId, BranchId = row.BranchId,
        ExpectedGeneration = row.SessionGeneration, ExpectedRequestId = row.SessionRequestId
    };

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var members = await Admin.InviteProjectMembersAsync(project, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = (await Queries.GetMembersAsync(project)).Members.Single(item => item.MembershipId == member.MembershipId).Workspace!;
        var branches = await Queries.GetConversationBranchesAsync(project);
        var created = await Admin.CreateConversationBranchAsync(project, new CreateConversationBranchCommand
        { CreateOnly = true, ExpectedActiveBranchId = branches.ActiveBranchId, ExpectedBranchRevision = branches.BranchRevision }, fixture.Options());
        var branch = created.Data.Branches.Single(item => branches.Branches.All(old => old.BranchId != item.BranchId)).BranchId;
        var route = new Route { World = world, ProjectId = project, MembershipId = member.MembershipId, Binding = binding, BranchId = branch };
        await ReportAsync(route, null);
        var sent = await fixture.GetService<ICommandService>().SendMessageAsync(project, new SendMessageCommand
        { Body = "Fixed branch retry trigger", BranchId = branch, ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [world.Developer.Agent.AgentId] }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        route.SourceEventId = read.QueryNoTracking<EventRecord>().Single(item => item.ProjectId == project && item.Type == "message.created" && item.EntityId == sent.Data.MessageId).EventId;
        return route;
    }

    private ReceiverBranchSessionReport Element(BranchSession row, bool failed = false) => new()
    {
        BranchId = row.BranchId, Generation = row.SessionGeneration, RequestId = row.SessionRequestId,
        Session = failed ? ReceiverSessionStates.Failed : ReceiverSessionStates.Ready,
        Activity = failed ? ReceiverActivities.Queued : ReceiverActivities.Idle, ActivitySince = fixture.Clock.UtcNow,
        Queue = Counts(queued: failed ? 1 : 0), WaitingInteractionIds = [],
        Workspace = new ReceiverWorkspaceReport
        {
            Generation = row.SessionGeneration, RequestId = row.SessionRequestId, BranchId = row.BranchId,
            State = failed ? "failed" : "ready", ErrorCode = failed ? "native_start_failed" : null,
            ActualPath = failed ? null : fixture.DataDirectory, HostName = failed ? null : Environment.MachineName,
            PathKind = failed ? null : "windows", NativeHistory = failed ? null : BranchNativeHistories.New
        }
    };

    private async Task ReportAsync(Route route, ReceiverBranchSessionReport? branch, bool baseBusy = false, bool supportsBranches = true)
    {
        var seq = ++route.Seq;
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-retry-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
                [ReceiverCapabilityKeys.BranchSessions] = new() { State = supportsBranches ? "supported" : "unsupported",
                    Reason = supportsBranches ? null : ReceiverCapabilityReasons.NotImplemented }
            },
            Session = "ready", Activity = baseBusy ? "responding" : "idle", ActivitySince = route.StartedAt,
            WaitingInteractionIds = [], Queue = Counts(inFlight: baseBusy ? 1 : 0),
            Workspace = new ReceiverWorkspaceReport { Generation = route.Binding.Generation, RequestId = route.Binding.RequestId,
                State = "ready", ActualPath = fixture.DataDirectory, HostName = Environment.MachineName, PathKind = "windows" },
            BranchSessions = supportsBranches ? branch is null ? [] : [branch] : null
        };
        using var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static ReceiverQueueCounts Counts(int queued = 0, int inFlight = 0) => new()
    { Queued = queued, InFlight = inFlight, WaitingUser = 0, Failed = 0, Unknown = 0 };

    private async Task<List<BranchSession>> RowsAsync(Route route)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<BranchSession>().Where(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId).ToList();
    }

    private async Task<BranchSession> RowAsync(Route route) => Assert.Single(await RowsAsync(route));

    private async Task<ProjectMember> BaseAsync(Route route)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<ProjectMember>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId);
    }

    private static async Task ErrorAsync(string code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action)).Code);

    private sealed class Route
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; set; }
        public required Guid BranchId { get; init; }
        public Guid SourceEventId { get; set; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
    }
}
