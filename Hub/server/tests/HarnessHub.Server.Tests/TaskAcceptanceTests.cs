using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Serialization;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class TaskAcceptanceTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private static readonly string[] ExecutorPermissions = ["messages.send", "runs.execute", "tasks.create", "tasks.delegate"];
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Desktop => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Exact_four_permission_owner_finishes_a_real_run_submits_an_artifact_and_user_approval_completes_without_review()
    {
        var work = await SetupAsync();
        var permissions = (await Admin.GetTeamAgentsAsync(work.World.Team.TeamId)).Agents.Single(agent => agent.AgentId == work.World.Developer.Agent.AgentId).Permissions;
        Assert.Equal(ExecutorPermissions.Order(), permissions.Order());
        using (var selfComplete = await RawAsync(work, CommandOperations.TasksComplete, new CompleteTaskCommand
        { TaskId = work.TaskId, ExpectedVersion = work.Artifact.Version, ArtifactId = work.Artifact.ArtifactId, AcceptanceConfirmed = true }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, selfComplete.StatusCode);
        var command = Card(work);
        var key = work.Key();
        var card = (await fixture.InvokeLegacyCommandAsync<InteractionView>(work.World.Developer.Client, work.ProjectId, CommandOperations.InteractionsCreate, command, key)).Data;
        Assert.Equal("markdown", card.BodyFormat);
        Assert.Equal("## Fixed result\n\n- Verified", card.Body);
        Assert.Equal(work.TaskId, card.Acceptance!.TaskId);
        Assert.Equal(work.Artifact.ArtifactId, card.Acceptance.ArtifactId);
        Assert.Equal(work.Artifact.Version, card.Acceptance.TaskVersion);
        Assert.Equal("fixed-revision", card.Acceptance.RevisionDigest);
        Assert.Equal(["Fixed acceptance"], card.Acceptance.Acceptance);
        Assert.Null(card.Operation);
        Assert.Null(card.ReceiverContext);
        Assert.Empty(card.ApprovalOptions);
        Assert.Equal(card.InteractionId, (await fixture.InvokeLegacyCommandAsync<InteractionView>(work.World.Developer.Client, work.ProjectId,
            CommandOperations.InteractionsCreate, command, key)).Data.InteractionId);
        Assert.Equal(card.InteractionId, (await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, command)).InteractionId);
        await ReportAsync(work, card.InteractionId);
        Assert.NotNull((await Queries.GetMembersAsync(work.ProjectId)).Members.Single().Receiver!.ActiveTurn);
        var answerKey = fixture.Options();
        var response = new RespondInteractionCommand { InteractionId = card.InteractionId, ExpectedVersion = card.Version, Decision = "approve" };
        var approved = await Desktop.RespondInteractionAsync(work.ProjectId, response, answerKey);
        Assert.Equal(InteractionStates.Answered, approved.Data.State);
        Assert.Equal("approve", approved.Data.Response!.Decision);
        Assert.Equal(approved.CommandId, (await Desktop.RespondInteractionAsync(work.ProjectId, response, answerKey)).CommandId);
        Assert.Equal(approved.Data.Version, (await Desktop.RespondInteractionAsync(work.ProjectId, response, fixture.Options())).Data.Version);
        var detail = await Queries.GetTaskAsync(work.ProjectId, work.TaskId);
        Assert.Equal("completed", detail.Task.State);
        Assert.Empty(detail.Reviews);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var completed = Assert.Single(read.QueryNoTracking<EventRecord>().Where(row => row.ProjectId == work.ProjectId && row.EntityId == work.TaskId && row.Type == "task.completed"));
        using var payload = JsonDocument.Parse(completed.PayloadJson);
        Assert.Equal(CompletionBasis.UserAcceptance, payload.RootElement.GetProperty("completion_basis").GetString());
        Assert.Single(read.QueryNoTracking<Interaction>().Where(row => row.ProjectId == work.ProjectId && row.Kind == InteractionKinds.TaskAcceptance));
    }

    [Fact]
    public async Task User_acceptance_stays_available_after_the_requesting_native_receiver_goes_offline()
    {
        var work = await SetupAsync();
        var card = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            Assert.Equal(InteractionStates.Pending, (await Queries.GetInteractionAsync(work.ProjectId, card.InteractionId)).State);
            await ApproveAsync(work, card);
            Assert.Equal("completed", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Reject_does_not_complete_and_a_new_request_can_be_raised_for_the_same_result()
    {
        var work = await SetupAsync();
        var first = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        await Desktop.RespondInteractionAsync(work.ProjectId, new RespondInteractionCommand
        { InteractionId = first.InteractionId, ExpectedVersion = first.Version, Decision = "reject" }, fixture.Options());
        Assert.Equal("ready", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
        var previousArtifact = work.Artifact.ArtifactId;
        work.Artifact = await ProduceAsync(work);
        Assert.NotEqual(previousArtifact, work.Artifact.ArtifactId);
        var next = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        Assert.NotEqual(first.InteractionId, next.InteractionId);
        await ApproveAsync(work, next);
        Assert.Equal("completed", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
    }

    [Fact]
    public async Task Disabling_the_source_group_setting_closes_scope_cards_and_reenabling_never_revives_them()
    {
        var work = await SetupAsync();
        var card = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        await SetEnabledAsync(work.World.Project.ProjectId, false);
        Assert.False((await Queries.GetSnapshotAsync(work.ProjectId)).Project.AllowHarnessAcceptanceRequests);
        Assert.Equal(InteractionStates.Closed, (await Queries.GetInteractionAsync(work.ProjectId, card.InteractionId)).State);
        using (var disabled = await RawAsync(work, CommandOperations.InteractionsCreate, Card(work)))
            Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
        await SetEnabledAsync(work.World.Project.ProjectId, true);
        Assert.Equal(InteractionStates.Closed, (await Queries.GetInteractionAsync(work.ProjectId, card.InteractionId)).State);
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => ApproveAsync(work, card));
        Assert.Equal(BusinessErrorCodes.InteractionClosed, error.Code);
        var next = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        Assert.NotEqual(card.InteractionId, next.InteractionId);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("canceled")]
    [InlineData("directory")]
    [InlineData("archived")]
    [InlineData("generation")]
    [InlineData("permission")]
    [InlineData("connector")]
    [InlineData("artifact")]
    [InlineData("version")]
    public async Task Stale_acceptance_is_projected_closed_and_cannot_complete_a_changed_result(string change)
    {
        var work = await SetupAsync();
        var card = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        if (change == "expired") fixture.Clock.Offset = TimeSpan.FromMinutes(11);
        else if (change == "canceled") await Desktop.CancelTaskAsync(work.ProjectId,
            new CancelTaskCommand { TaskId = work.TaskId, ExpectedVersion = work.Artifact.Version, Reason = "Fixed cancellation" }, fixture.Options());
        else if (change == "directory") await Admin.MarkTaskDirectoryUnavailableAsync(work.ProjectId,
            new TaskDirectoryUnavailableCommand { ExpectedVersion = (await Queries.GetSnapshotAsync(work.ProjectId)).Project.Version }, fixture.Options());
        else if (change == "archived") await Admin.ArchiveTaskConversationAsync(work.World.Project.ProjectId,
            new TaskConversationCommand { TaskId = work.TaskId, ExpectedVersion = work.Artifact.Version }, fixture.Options());
        else if (change == "generation")
        {
            await ReportAsync(work, active: false);
            await Admin.RequestReceiverSessionAsync(work.ProjectId,
                new RequestReceiverSessionCommand { MembershipId = work.Member.MembershipId }, fixture.Options());
        }
        else if (change == "permission")
        {
            var agent = (await Admin.GetTeamAgentsAsync(work.World.Team.TeamId)).Agents.Single(row => row.AgentId == work.World.Developer.Agent.AgentId);
            await Admin.UpdateAgentAsync(agent.AgentId, new UpdateAgentCommand { ExpectedVersion = agent.Version, Permissions = ["messages.send"] }, fixture.Options());
        }
        else if (change == "connector") await Admin.RevokeConnectorAsync(work.World.Developer.Connector.ConnectorId, fixture.Options());
        else if (change == "artifact") work.Artifact = await ProduceAsync(work);
        else await Desktop.CreateTaskAsync(work.ProjectId, new CreateTaskCommand
        { ParentTaskId = work.TaskId, ExpectedParentVersion = work.Artifact.Version, OwnerAgentId = work.World.Developer.Agent.AgentId,
            Title = "Fixed new child", Description = "Fixed child", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options());
        try
        {
            var stale = await Queries.GetInteractionAsync(work.ProjectId, card.InteractionId);
            Assert.Equal(InteractionStates.Closed, stale.State);
            Assert.NotNull(stale.CloseReason);
            Assert.Equal(work.TaskId, stale.Acceptance!.TaskId);
            if (change == "artifact")
            {
                using var http = await fixture.GetJsonAsync(work.World.Developer.Client, $"/api/v1/projects/{work.ProjectId}/interactions/{card.InteractionId}");
                Assert.Equal(InteractionStates.Closed, http.RootElement.GetProperty("data").GetProperty("state").GetString());
                Assert.Equal(card.Acceptance!.ArtifactId, http.RootElement.GetProperty("data").GetProperty("acceptance").GetProperty("artifact_id").GetGuid());
            }
            await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => ApproveAsync(work, card));
            Assert.NotEqual("completed", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Other_members_cannot_request_acceptance_and_no_connector_can_answer_the_card()
    {
        var work = await SetupAsync(scope: false);
        using (var other = await fixture.InvokeLegacyRawAsync(work.World.Lead.Client, work.ProjectId, CommandOperations.InteractionsCreate,
            JsonSerializer.SerializeToElement(Card(work), HarnessJson.Options)))
            Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        var card = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        using var approve = await RawAsync(work, CommandOperations.InteractionsRespond,
            new RespondInteractionCommand { InteractionId = card.InteractionId, ExpectedVersion = card.Version, Decision = "approve" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, approve.StatusCode); // Desktop-only operation is absent from HTTP.
        var connector = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(work.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(connector))
        {
            var forbidden = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => ApproveAsync(work, card));
            Assert.Equal(BusinessErrorCodes.Forbidden, forbidden.Code);
        }
        Assert.Equal("ready", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
    }

    [Fact]
    public async Task Ordinary_confirmation_does_not_complete_and_acceptance_cannot_be_used_as_a_tool_grant()
    {
        var work = await SetupAsync();
        var ordinary = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work) with
        { Kind = InteractionKinds.Confirm, Acceptance = null });
        await Desktop.RespondInteractionAsync(work.ProjectId, new RespondInteractionCommand
        { InteractionId = ordinary.InteractionId, ExpectedVersion = ordinary.Version, Decision = "confirm" }, fixture.Options());
        Assert.Equal("ready", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
        var tool = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work) with
        { Kind = InteractionKinds.ToolApproval, Acceptance = null,
            Action = new InteractionAction { Tool = "command", Summary = "Fixed old tool approval", Fingerprint = "fixed-tool" } });
        await ApproveAsync(work, tool);
        Assert.Equal("ready", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
        var card = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        using var misuse = await RawAsync(work, CommandOperations.InteractionsApprovalUse, new UseInteractionApprovalCommand
        { InteractionId = card.InteractionId,
            ReceiverContext = new InteractionReceiverContext { ReceiverInstanceId = work.InstanceId, SessionGeneration = work.Member.Workspace!.Generation,
                SessionRequestId = work.Member.Workspace.RequestId, NativeSessionRef = "fixed-native" },
            OperationContext = new InteractionOperationContext { OperationId = work.ExecutionId, SourceEventId = Guid.ParseExact(work.ActionId[1..], "N") },
            Action = new InteractionAction { Tool = "command", Summary = "fixed", Fingerprint = "fixed-fingerprint" } });
        Assert.False(misuse.IsSuccessStatusCode);
        Assert.Equal(InteractionStates.Pending, (await Queries.GetInteractionAsync(work.ProjectId, card.InteractionId)).State);
    }

    [Fact]
    public async Task Acceptance_never_skips_required_evidence_or_unfinished_children_and_failure_does_not_answer_the_card()
    {
        var work = await SetupAsync();
        var child = await Desktop.CreateTaskAsync(work.ProjectId, new CreateTaskCommand
        { ParentTaskId = work.TaskId, ExpectedParentVersion = work.Artifact.Version, OwnerAgentId = work.World.Developer.Agent.AgentId,
            Title = "Fixed checked child", Description = "Fixed child", Acceptance = [new AcceptanceCriterion { Text = "Done" }],
            RequiredChecks = [new RequiredCheck { CheckId = "fixed-test", EvidenceKind = "test" }] }, fixture.Options());
        work.Artifact = work.Artifact with { Version = (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.Version };
        var parentCard = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => ApproveAsync(work, parentCard));
        Assert.Equal(InteractionStates.Pending, (await Queries.GetInteractionAsync(work.ProjectId, parentCard.InteractionId)).State);
        work.TaskId = child.Data.TaskId;
        work.Artifact = await ProduceAsync(work);
        var childCard = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => ApproveAsync(work, childCard));
        Assert.Equal(InteractionStates.Pending, (await Queries.GetInteractionAsync(work.ProjectId, childCard.InteractionId)).State);
        Assert.Equal("ready", (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.State);
    }

    [Fact]
    public async Task Markdown_is_explicit_bounded_data_and_old_cards_default_to_plain()
    {
        var work = await SetupAsync();
        foreach (var invalid in new[]
        {
            Card(work) with { BodyFormat = "html" },
            Card(work) with { Body = new string('x', 4001) },
            Card(work) with { Acceptance = null },
            Card(work) with { TaskId = null },
            Card(work) with { RunId = Guid.NewGuid() },
            Card(work) with { ApprovalOptions = [] },
            Card(work) with { Action = new InteractionAction { Tool = "command", Summary = "Fixed forbidden tool", Fingerprint = "fixed-tool" } },
            Card(work) with { ReceiverContext = new InteractionReceiverContext { ReceiverInstanceId = work.InstanceId,
                SessionGeneration = work.Member.Workspace!.Generation, SessionRequestId = work.Member.Workspace.RequestId, NativeSessionRef = "fixed-native" } },
            Card(work) with { OperationContext = new InteractionOperationContext { OperationId = work.ExecutionId, SourceEventId = Guid.ParseExact(work.ActionId[1..], "N") } },
            Card(work) with { Kind = InteractionKinds.Confirm },
            Card(work) with { Acceptance = Card(work).Acceptance! with { ExpectedTaskVersion = 0 } }
        })
        {
            using var response = await RawAsync(work, CommandOperations.InteractionsCreate, invalid);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }
        var plain = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work) with
        { Kind = InteractionKinds.Text, Acceptance = null, BodyFormat = null });
        Assert.Equal("plain", plain.BodyFormat);
        Assert.Null(plain.Acceptance);
    }

    [Fact]
    public async Task Explicit_replacement_updates_the_card_and_a_forbidden_replacement_keeps_both_original_requests()
    {
        var work = await SetupAsync(scope: false);
        var first = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work));
        var replacement = await SendAsync<InteractionView>(work, CommandOperations.InteractionsCreate, Card(work) with
        { SupersedesInteractionId = first.InteractionId, Title = "Fixed revised title", Body = "## Fixed revised result" });
        Assert.NotEqual(first.InteractionId, replacement.InteractionId);
        Assert.Equal("## Fixed revised result", replacement.Body);
        Assert.Equal(InteractionCloseReasons.Superseded, (await Queries.GetInteractionAsync(work.ProjectId, first.InteractionId)).CloseReason);
        var foreign = (await fixture.InvokeLegacyCommandAsync<InteractionView>(work.World.Lead.Client, work.ProjectId, CommandOperations.InteractionsCreate,
            new CreateInteractionCommand { Kind = InteractionKinds.Text, Title = "Fixed other request", NativeRef = "fixed-other", ExpiresInSeconds = 600 })).Data;
        using (var forbidden = await RawAsync(work, CommandOperations.InteractionsCreate, Card(work) with { SupersedesInteractionId = foreign.InteractionId }))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(InteractionStates.Pending, (await Queries.GetInteractionAsync(work.ProjectId, foreign.InteractionId)).State);
        Assert.Equal(InteractionStates.Pending, (await Queries.GetInteractionAsync(work.ProjectId, replacement.InteractionId)).State);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Equal(2, read.QueryNoTracking<Interaction>().Count(row => row.ProjectId == work.ProjectId && row.Kind == InteractionKinds.TaskAcceptance));
    }

    [Fact]
    public async Task Legacy_interaction_null_shape_replays_and_real_new_body_or_acceptance_changes_still_conflict()
    {
        var work = await SetupAsync();
        var command = Card(work) with { Kind = InteractionKinds.Text, Acceptance = null, BodyFormat = null };
        var oldShape = new
        {
            operation_context = (object?)null, receiver_context = (object?)null, approval_options = (object?)null,
            kind = command.Kind, title = command.Title, body = command.Body, options = (object?)null,
            min_selections = (int?)null, max_selections = (int?)null, allow_text = (bool?)null,
            action = (object?)null, native_ref = command.NativeRef, task_id = command.TaskId, run_id = (Guid?)null,
            expires_in_seconds = command.ExpiresInSeconds, supersedes_interaction_id = (Guid?)null, membership_id = command.MembershipId
        };
        var oldHash = CanonicalJson.HashRequest(work.ProjectId, ContractInfo.Version, CommandOperations.InteractionsCreate, oldShape);
        var explicitNull = JsonSerializer.Deserialize<CreateInteractionCommand>(JsonSerializer.Serialize(command, HarnessJson.Options).TrimEnd('}') +
            ",\"body_format\":null,\"acceptance\":null}", HarnessJson.Options)!;
        Assert.Equal(oldHash, CanonicalJson.HashRequest(work.ProjectId, ContractInfo.Version, CommandOperations.InteractionsCreate, explicitNull));
        var original = await fixture.InvokeLegacyCommandAsync<InteractionView>(work.World.Developer.Client, work.ProjectId, CommandOperations.InteractionsCreate, command, work.Key());
        var legacyKey = work.Key();
        var legacy = await SeedLegacyAsync(original, CommandOperations.InteractionsCreate, legacyKey, oldHash, work.ProjectId);
        var replay = await fixture.InvokeLegacyCommandAsync<InteractionView>(work.World.Developer.Client, work.ProjectId, CommandOperations.InteractionsCreate, explicitNull, legacyKey);
        Assert.Equal(legacy, replay.CommandId);
        Assert.Equal(original.Data.InteractionId, replay.Data.InteractionId);
        foreach (var changed in new[] { command with { BodyFormat = "markdown" }, Card(work) })
        {
            Assert.NotEqual(oldHash, CanonicalJson.HashRequest(work.ProjectId, ContractInfo.Version, CommandOperations.InteractionsCreate, changed));
            using var conflict = await fixture.InvokeLegacyRawAsync(work.World.Developer.Client, work.ProjectId, CommandOperations.InteractionsCreate,
                JsonSerializer.SerializeToElement(changed, HarnessJson.Options), legacyKey);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }
    }

    [Fact]
    public async Task Legacy_project_update_null_shape_replays_but_an_explicit_acceptance_setting_change_conflicts()
    {
        var work = await SetupAsync();
        var groupId = work.World.Project.ProjectId;
        var command = new UpdateProjectCommand { ExpectedVersion = (await Queries.GetSnapshotAsync(groupId)).Project.Version };
        var oldShape = new { expected_version = command.ExpectedVersion, notify_unmentioned_members = (bool?)null,
            name = (string?)null, repository = (string?)null, default_branch = (string?)null, execution_approval = (string?)null, review_policy = (string?)null };
        var oldHash = CanonicalJson.HashRequest(groupId, ContractInfo.Version, "admin.projects.update", oldShape);
        var explicitNull = JsonSerializer.Deserialize<UpdateProjectCommand>(JsonSerializer.Serialize(command, HarnessJson.Options).TrimEnd('}') +
            ",\"allow_harness_acceptance_requests\":null}", HarnessJson.Options)!;
        Assert.Equal(oldHash, CanonicalJson.HashRequest(groupId, ContractInfo.Version, "admin.projects.update", explicitNull));
        var original = await Admin.UpdateProjectAsync(groupId, command, fixture.Options());
        var options = fixture.Options();
        var legacy = await SeedLegacyAsync(original, "admin.projects.update", options.IdempotencyKey, oldHash, groupId);
        Assert.Equal(legacy, (await Admin.UpdateProjectAsync(groupId, explicitNull, options)).CommandId);
        var changed = command with { AllowHarnessAcceptanceRequests = false };
        Assert.NotEqual(oldHash, CanonicalJson.HashRequest(groupId, ContractInfo.Version, "admin.projects.update", changed));
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(groupId, changed, options));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, error.Code);
        Assert.True((await Queries.GetSnapshotAsync(groupId)).Project.AllowHarnessAcceptanceRequests);
    }

    private async Task<Guid> SeedLegacyAsync<T>(CommandResult<T> original, string operation, string key, string hash, Guid projectId)
    {
        var legacy = original with { CommandId = Guid.NewGuid(), RequestId = "req-fixed-legacy-card" };
        await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var principal = write.QueryNoTracking<CommandRecord>().Single(row => row.Id == original.CommandId).PrincipalId;
        write.Add(CommandRecord.Create(legacy.CommandId, principal, operation, key, hash, JsonSerializer.Serialize(legacy, HarnessJson.Options),
            original.EventCursor, DateTimeOffset.UtcNow, projectId));
        await write.SaveChangesAsync(CancellationToken.None);
        await write.CommitAsync(CancellationToken.None);
        return legacy.CommandId;
    }

    private sealed class Work
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid TaskId { get; set; }
        public required MemberView Member { get; init; }
        public required string Workspace { get; init; }
        public required string ActionId { get; init; }
        public Guid InstanceId { get; init; } = Guid.NewGuid();
        public Guid InstallationId { get; init; } = Guid.NewGuid();
        public Guid ExecutionId { get; } = Guid.NewGuid();
        public DateTimeOffset Started { get; init; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
        public int Output { get; set; }
        public ArtifactResult Artifact { get; set; } = null!;
        public string Key() => ReceiverKeys.Output(ActionId, ++Output);
    }

    private async Task<Work> SetupAsync(bool scope = true)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await Admin.UpdateAgentAsync(world.Developer.Agent.AgentId, new UpdateAgentCommand
        { ExpectedVersion = world.Developer.Agent.Version, Permissions = ExecutorPermissions }, fixture.Options());
        await Admin.UpdateProjectAsync(world.Project.ProjectId, new UpdateProjectCommand
        { ExpectedVersion = world.Project.Version, ReviewPolicy = ReviewPolicies.Independent }, fixture.Options());
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var groupMember = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members.Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var group = new Work { World = world, ProjectId = world.Project.ProjectId, TaskId = Guid.Empty, Member = groupMember,
            Workspace = fixture.DataDirectory, ActionId = "e" + Guid.NewGuid().ToString("N") };
        await ReportAsync(group, active: false);
        var proposal = (await fixture.InvokeLegacyCommandAsync<ProposalView>(world.Lead.Client, world.Project.ProjectId, CommandOperations.ProposalsCreate,
            new CreateProposalCommand { Title = "Fixed acceptance task", Description = "Fixed work", Acceptance = ["Fixed acceptance"], SuggestedExecutorAgentId = world.Developer.Agent.AgentId })).Data;
        var path = Path.Combine(fixture.DataDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var confirmed = (await Desktop.DecideProposalAsync(world.Project.ProjectId, new DecideProposalCommand
        { ProposalId = proposal.ProposalId, ExpectedVersion = proposal.Version, Decision = "confirm", WorkspacePath = scope ? path : null }, fixture.Options())).Data;
        var projectId = confirmed.ConversationProjectId ?? world.Project.ProjectId;
        var member = (await Queries.GetMembersAsync(projectId)).Members.Single(row => row.AgentId == world.Developer.Agent.AgentId);
        var input = await Desktop.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "Fixed native work input", Mentions = [world.Developer.Agent.AgentId], TaskId = confirmed.TaskId, ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        string actionId;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var source = read.QueryNoTracking<EventRecord>().Single(row => row.EntityId == input.Data.MessageId && row.Type == "message.created");
            actionId = ReceiverKeys.ActionId(source.EventId);
        }
        var work = new Work { World = world, ProjectId = projectId, TaskId = confirmed.TaskId!.Value, Member = member,
            Workspace = scope ? path : fixture.DataDirectory, ActionId = actionId,
            InstanceId = group.InstanceId, InstallationId = group.InstallationId, Started = group.Started, Seq = group.Seq };
        await ReportAsync(work);
        work.Artifact = await ProduceAsync(work);
        return work;
    }

    private async Task<ArtifactResult> ProduceAsync(Work work)
    {
        var version = (await Queries.GetTaskAsync(work.ProjectId, work.TaskId)).Task.Version;
        var claim = await SendAsync<ClaimTaskResult>(work, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = work.TaskId, ExpectedVersion = version });
        var started = await SendAsync<RunStateResult>(work, CommandOperations.RunsStarted,
            new StartRunCommand { TaskId = work.TaskId, RunId = claim.RunId, ExpectedVersion = claim.Version });
        var finished = await SendAsync<RunStateResult>(work, CommandOperations.RunsFinish,
            new FinishRunCommand { TaskId = work.TaskId, RunId = claim.RunId, ExpectedVersion = started.Version, Outcome = "succeeded" });
        return await SendAsync<ArtifactResult>(work, CommandOperations.ArtifactsSubmit, new SubmitArtifactCommand
        { TaskId = work.TaskId, RunId = claim.RunId, ExpectedVersion = finished.Version, BaseRevision = "fixed-base",
            RevisionDigest = "fixed-revision", Location = "workspace://fixed", Evidence = [], Summary = "Fixed result" });
    }

    private CreateInteractionCommand Card(Work work) => new()
    {
        Kind = InteractionKinds.TaskAcceptance, Title = "Accept fixed result", Body = "## Fixed result\n\n- Verified", BodyFormat = "markdown",
        NativeRef = "fixed-acceptance", ExpiresInSeconds = 600, MembershipId = work.Member.MembershipId, TaskId = work.TaskId,
        Acceptance = new TaskAcceptanceRequest { ExpectedTaskVersion = work.Artifact.Version, ArtifactId = work.Artifact.ArtifactId }
    };
    private Task<CommandResult<InteractionView>> ApproveAsync(Work work, InteractionView card) => Desktop.RespondInteractionAsync(work.ProjectId,
        new RespondInteractionCommand { InteractionId = card.InteractionId, ExpectedVersion = card.Version, Decision = "approve" }, fixture.Options());
    private async Task<T> SendAsync<T>(Work work, string operation, object payload) =>
        (await (ServerTestFixture.IsLegacyDelegationOperation(operation) || operation == CommandOperations.InteractionsCreate
            ? fixture.InvokeLegacyCommandAsync<T>(work.World.Developer.Client, work.ProjectId, operation, payload, work.Key())
            : fixture.SendCommandAsync<T>(work.World.Developer.Client, work.ProjectId, operation, payload, work.Key()))).Data;
    private Task<HttpResponseMessage> RawAsync(Work work, string operation, object payload) =>
        ServerTestFixture.IsLegacyDelegationOperation(operation) || operation == CommandOperations.InteractionsCreate
            ? fixture.InvokeLegacyRawAsync(work.World.Developer.Client, work.ProjectId, operation, JsonSerializer.SerializeToElement(payload, HarnessJson.Options), work.Key())
            : fixture.PostCommandRawAsync(work.World.Developer.Client, work.ProjectId, operation, JsonSerializer.SerializeToElement(payload, HarnessJson.Options), work.Key());
    private async Task SetEnabledAsync(Guid groupId, bool enabled) => await Admin.UpdateProjectAsync(groupId,
        new UpdateProjectCommand { ExpectedVersion = (await Queries.GetSnapshotAsync(groupId)).Project.Version, AllowHarnessAcceptanceRequests = enabled }, fixture.Options());
    private async Task ReportAsync(Work work, Guid? waitingId = null, bool active = true)
    {
        var seq = ++work.Seq;
        await fixture.SendCommandAsync<ReceiverLeaseResult>(work.World.Developer.Client, work.ProjectId, CommandOperations.ReceiversReport, new ReceiverReportCommand
        {
            MembershipId = work.Member.MembershipId, InstallationId = work.InstallationId, ReceiverInstanceId = work.InstanceId,
            InstanceStartedAt = work.Started, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" }, [ReceiverCapabilityKeys.TaskConversations] = new() { State = "supported" } },
            Session = "ready", Activity = waitingId is null ? active ? "responding" : "idle" : "waiting_user", ActivitySince = work.Started,
            WaitingInteractionIds = waitingId is { } interactionId ? [interactionId] : [],
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = active ? 1 : 0, WaitingUser = waitingId is null ? 0 : 1, Failed = 0, Unknown = 0 },
            ActiveTurn = active ? new ReceiverActiveTurn { ExecutionId = work.ExecutionId, ActionId = work.ActionId, StartedAt = work.Started } : null,
            Workspace = new ReceiverWorkspaceReport { Generation = work.Member.Workspace!.Generation, RequestId = work.Member.Workspace.RequestId,
                State = "ready", ActualPath = work.Workspace, HostName = Environment.MachineName, PathKind = "windows" }
        }, ReceiverKeys.Report(work.InstanceId, seq));
    }
}
