using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Serialization;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>
/// A new root task may only come from a proposal the local user confirmed; tasks.create keeps
/// creating children (docs/contracts/free-collaboration.md §3, POR-01 … POR-04).
/// </summary>
public sealed class ProposalOnlyRootTasksTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public ProposalOnlyRootTasksTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private ICommandService Desktop => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Root_create_is_refused_for_the_desktop_and_http_without_writing_anything()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var before = await CountRowsAsync();

        var desktop = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.CreateTaskAsync(
            projectId,
            NewRootTask(world.Lead.Agent.AgentId),
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ProposalRequired, desktop.Code);
        Assert.DoesNotContain("Forbidden root", desktop.Message, StringComparison.Ordinal);

        using var response = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksCreate,
            JsonSerializer.SerializeToElement(NewRootTask(world.Lead.Agent.AgentId), HarnessJson.Options));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            BusinessErrorCodes.UnsupportedCapability,
            error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(
            "Forbidden root",
            error.RootElement.GetProperty("error").GetProperty("message").GetString(),
            StringComparison.Ordinal);

        var after = await CountRowsAsync();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Legacy_child_create_and_delegate_remain_readable_and_consistent()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var root = await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            projectId,
            world.Lead.Agent.AgentId,
            "Root parent");

        var child = await fixture.InvokeLegacyCommandAsync<CreateTaskResult>(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksCreate,
            new CreateTaskCommand
            {
                Title = "Child task",
                Description = "Still allowed under an existing task.",
                Acceptance = [new AcceptanceCriterion { Text = "Done" }],
                ParentTaskId = root.TaskId,
                ExpectedParentVersion = root.Version,
                OwnerAgentId = world.Developer.Agent.AgentId
            });

        Assert.Equal("ready", child.Data.State);
        Assert.Equal(root.TaskId, child.Data.RootTaskId);

        var delegated = await fixture.InvokeLegacyCommandAsync<CreateTaskResult>(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksDelegate,
            new DelegateTaskCommand
            {
                TaskId = root.TaskId,
                ExpectedVersion = root.Version + 1,
                TargetAgentId = world.Developer.Agent.AgentId,
                Title = "Delegated child",
                Description = "tasks.delegate is unchanged.",
                Acceptance = [new AcceptanceCriterion { Text = "Done" }]
            });

        Assert.Equal("ready", delegated.Data.State);
        Assert.Equal(root.TaskId, delegated.Data.RootTaskId);
    }

    [Fact]
    public async Task Confirming_a_proposal_still_creates_the_root_task_and_notifies_the_executor()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;

        var proposal = await fixture.InvokeLegacyCommandAsync<ProposalView>(
            world.Lead.Client,
            projectId,
            CommandOperations.ProposalsCreate,
            new CreateProposalCommand
            {
                Title = "Proposal-backed root",
                Description = "The only way to start a new root task.",
                Acceptance = ["Written"],
                SuggestedExecutorAgentId = world.Developer.Agent.AgentId
            });

        var confirmed = await Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand
            {
                ProposalId = proposal.Data.ProposalId,
                ExpectedVersion = proposal.Data.Version,
                Decision = ProposalDecisions.Confirm
            },
            fixture.Options());

        Assert.Equal(ProposalStates.Confirmed, confirmed.Data.State);
        var taskId = confirmed.Data.TaskId
            ?? throw new InvalidOperationException("The confirmed proposal did not create a task.");

        using var detail = await fixture.GetJsonAsync(
            world.Developer.Client,
            $"/api/v1/projects/{projectId}/tasks/{taskId}");
        var task = detail.RootElement.GetProperty("data").GetProperty("task");
        Assert.Equal(world.Developer.Agent.AgentId, task.GetProperty("owner_agent_id").GetGuid());
        Assert.Equal("ready", task.GetProperty("state").GetString());

        using var inbox = await fixture.GetJsonAsync(
            world.Developer.Client,
            $"/api/v1/projects/{projectId}/inbox");
        var created = inbox.RootElement.GetProperty("data").GetProperty("items")
            .EnumerateArray()
            .Last(item => item.GetProperty("event_type").GetString() == "task.created");
        var payload = created.GetProperty("payload");
        var payloadJson = payload.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(payload.GetString()!).RootElement
            : payload;
        Assert.Equal(taskId, payloadJson.GetProperty("task_id").GetGuid());
        Assert.Equal(proposal.Data.ProposalId, payloadJson.GetProperty("proposal_id").GetGuid());
    }

    [Fact]
    public async Task A_legacy_root_task_stays_readable_controllable_and_splittable()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var taskId = Guid.NewGuid();

        // A root row written before the gate existed, with no proposal behind it.
        var sessions = fixture.GetService<IDataSessionFactory>();
        await using (var session = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            session.Add(TaskItem.Create(
                taskId,
                projectId,
                null,
                taskId,
                "Legacy root",
                "Created before proposals became mandatory.",
                ["Done"],
                world.Lead.Agent.AgentId,
                TaskState.Ready,
                Array.Empty<TaskCheckDefinition>(),
                world.Lead.Connector.ConnectorId.ToString("D"),
                DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        using (var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{projectId}/tasks/{taskId}"))
        {
            Assert.Equal(
                "Legacy root",
                detail.RootElement.GetProperty("data").GetProperty("task").GetProperty("title").GetString());
        }

        var child = await fixture.InvokeLegacyCommandAsync<CreateTaskResult>(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksCreate,
            new CreateTaskCommand
            {
                Title = "Child of a legacy root",
                Description = "Old roots can still be broken down.",
                Acceptance = [new AcceptanceCriterion { Text = "Done" }],
                ParentTaskId = taskId,
                ExpectedParentVersion = 1,
                OwnerAgentId = world.Developer.Agent.AgentId
            });
        Assert.Equal(taskId, child.Data.RootTaskId);

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = taskId, ExpectedVersion = 2 });
        Assert.Equal("running", claim.Data.TaskState);
    }

    [Fact]
    public async Task A_stored_legacy_root_create_cannot_replay_through_the_retired_http_operation()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var key = Guid.NewGuid().ToString("N");
        var payload = NewRootTask(world.Lead.Agent.AgentId);
        var storedTaskId = Guid.NewGuid();
        var response = new CommandResult<CreateTaskResult>
        {
            RequestId = "req-legacy-create",
            CommandId = Guid.NewGuid(),
            EventCursor = 0,
            Data = new CreateTaskResult
            {
                TaskId = storedTaskId,
                RootTaskId = storedTaskId,
                State = "ready",
                Version = 1
            }
        };

        var sessions = fixture.GetService<IDataSessionFactory>();
        await using (var session = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            session.Add(CommandRecord.Create(
                Guid.NewGuid(),
                world.Lead.Connector.ConnectorId.ToString("D"),
                CommandOperations.TasksCreate,
                key,
                CanonicalJson.HashRequest(projectId, ContractInfo.Version, CommandOperations.TasksCreate, payload),
                JsonSerializer.Serialize(response, HarnessJson.Options),
                0,
                DateTimeOffset.UtcNow,
                projectId));
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        using var replay = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksCreate,
            JsonSerializer.SerializeToElement(payload, HarnessJson.Options),
            key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode);
        using var document = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        Assert.Equal(
            BusinessErrorCodes.UnsupportedCapability,
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    private async Task<(int Tasks, int Events, int Inbox, int Commands)> CountRowsAsync()
    {
        var sessions = fixture.GetService<IDataSessionFactory>();
        await using var session = await sessions.BeginReadAsync(CancellationToken.None);
        return (
            session.QueryNoTracking<TaskItem>().Count(),
            session.QueryNoTracking<EventRecord>().Count(),
            session.QueryNoTracking<InboxEntry>().Count(),
            session.QueryNoTracking<CommandRecord>().Count());
    }

    [Fact]
    public async Task Legacy_proposal_decision_hash_replays_with_null_workspace_but_changed_paths_still_conflict()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var proposal = await fixture.InvokeLegacyCommandAsync<ProposalView>(world.Lead.Client, projectId,
            CommandOperations.ProposalsCreate, new CreateProposalCommand
            {
                Title = "Fixed legacy proposal", Description = "Fixed compatibility fixture", Acceptance = ["Done"],
                SuggestedExecutorAgentId = world.Developer.Agent.AgentId
            });
        var command = new DecideProposalCommand
        {
            ProposalId = proposal.Data.ProposalId, ExpectedVersion = proposal.Data.Version, Decision = ProposalDecisions.Confirm
        };
        // This is the complete pre-workspace DTO shape. Optional null properties were
        // serialized too; adding a new null field must not invalidate its durable hash.
        var oldPayload = new
        {
            proposal_id = command.ProposalId, expected_version = command.ExpectedVersion,
            decision = command.Decision, note = (string?)null, approve_execution = false
        };
        var oldHash = CanonicalJson.HashRequest(projectId, ContractInfo.Version, CommandOperations.ProposalsDecide, oldPayload);
        Assert.Equal(oldHash, CanonicalJson.HashRequest(projectId, ContractInfo.Version, CommandOperations.ProposalsDecide, command));
        var explicitNull = JsonSerializer.Deserialize<DecideProposalCommand>(JsonSerializer.Serialize(new
        {
            oldPayload.proposal_id, oldPayload.expected_version, oldPayload.decision,
            oldPayload.note, oldPayload.approve_execution, workspace_path = (string?)null
        }, HarnessJson.Options), HarnessJson.Options)!;
        Assert.Equal(oldHash, CanonicalJson.HashRequest(projectId, ContractInfo.Version, CommandOperations.ProposalsDecide, explicitNull));

        var original = await Desktop.DecideProposalAsync(projectId, command, fixture.Options());
        var legacyKey = fixture.Options();
        var legacyResponse = original with { CommandId = Guid.NewGuid(), RequestId = "req-fixed-legacy-decision" };
        var sessions = fixture.GetService<IDataSessionFactory>();
        await using (var write = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            var principal = write.QueryNoTracking<CommandRecord>().Single(record => record.Id == original.CommandId).PrincipalId;
            write.Add(CommandRecord.Create(legacyResponse.CommandId, principal, CommandOperations.ProposalsDecide,
                legacyKey.IdempotencyKey, oldHash, JsonSerializer.Serialize(legacyResponse, HarnessJson.Options),
                original.EventCursor, DateTimeOffset.UtcNow, projectId));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var before = await CountRowsAsync();
        var replay = await Desktop.DecideProposalAsync(projectId, explicitNull, legacyKey);
        Assert.Equal(legacyResponse.CommandId, replay.CommandId);
        Assert.Equal(original.Data.TaskId, replay.Data.TaskId);
        Assert.Null(replay.Data.ConversationProjectId);

        var firstPath = command with { WorkspacePath = Path.Combine(fixture.DataDirectory, "fixed-first-path") };
        var secondPath = command with { WorkspacePath = Path.Combine(fixture.DataDirectory, "fixed-second-path") };
        Assert.NotEqual(oldHash, CanonicalJson.HashRequest(projectId, ContractInfo.Version, CommandOperations.ProposalsDecide, firstPath));
        Assert.NotEqual(
            CanonicalJson.HashRequest(projectId, ContractInfo.Version, CommandOperations.ProposalsDecide, firstPath),
            CanonicalJson.HashRequest(projectId, ContractInfo.Version, CommandOperations.ProposalsDecide, secondPath));
        foreach (var changed in new[] { firstPath, secondPath })
        {
            var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.DecideProposalAsync(projectId, changed, legacyKey));
            Assert.Equal(BusinessErrorCodes.IdempotencyConflict, conflict.Code);
        }
        Assert.Equal(before, await CountRowsAsync());
    }

    private static CreateTaskCommand NewRootTask(Guid ownerAgentId) =>
        new()
        {
            Title = "Forbidden root",
            Description = "Only a proposal may start a root task.",
            Acceptance = [new AcceptanceCriterion { Text = "Done" }],
            OwnerAgentId = ownerAgentId
        };
}
