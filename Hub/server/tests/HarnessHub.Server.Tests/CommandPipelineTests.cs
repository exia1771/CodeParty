using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class CommandPipelineTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public CommandPipelineTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Two_concurrent_claims_create_at_most_one_run()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world, ownerAgentId: world.Lead.Agent.AgentId);
        var payload = JsonSerializer.SerializeToElement(
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 },
            HarnessJson.Options);

        var first = fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            payload);
        var second = fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            payload);

        var responses = await Task.WhenAll(first, second);
        var statuses = responses.Select(response => response.StatusCode).ToArray();

        Assert.Contains(HttpStatusCode.OK, statuses);
        Assert.Contains(HttpStatusCode.Conflict, statuses);

        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        var runs = detail.RootElement.GetProperty("data").GetProperty("runs");
        Assert.Equal(1, runs.GetArrayLength());
        Assert.Equal("running", detail.RootElement.GetProperty("data").GetProperty("task").GetProperty("state").GetString());

        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task Replaying_an_idempotency_key_returns_the_first_result_and_writes_one_event()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world, ownerAgentId: world.Lead.Agent.AgentId);
        var key = Guid.NewGuid().ToString("N");
        var payload = new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 };

        var first = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            payload,
            key);

        var second = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            payload,
            key);

        Assert.Equal(first.CommandId, second.CommandId);
        Assert.Equal(first.EventCursor, second.EventCursor);
        Assert.Equal(first.Data.RunId, second.Data.RunId);

        var sessions = fixture.GetService<IDataSessionFactory>();
        await using var session = await sessions.BeginReadAsync(CancellationToken.None);
        var eventCount = session.QueryNoTracking<EventRecord>()
            .Count(@event => @event.CausedByCommandId == first.CommandId);
        Assert.Equal(1, eventCount);
    }

    [Fact]
    public async Task Reusing_a_key_with_a_different_request_is_an_idempotency_conflict()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world, ownerAgentId: world.Lead.Agent.AgentId);
        var key = Guid.NewGuid().ToString("N");

        await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 },
            key);

        using var response = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            JsonSerializer.SerializeToElement(
                new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 99 },
                HarnessJson.Options),
            key);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("IDEMPOTENCY_CONFLICT", await ReadErrorCode(response));
    }

    [Fact]
    public async Task A_plain_message_does_not_change_task_state_or_version()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world, ownerAgentId: world.Lead.Agent.AgentId);

        using var before = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        var beforeTask = before.RootElement.GetProperty("data").GetProperty("task");

        var message = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "Please take a look at this task.",
                ClientMessageId = "msg-" + Guid.NewGuid().ToString("N"),
                TaskId = task.TaskId
            });

        using var after = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        var afterTask = after.RootElement.GetProperty("data").GetProperty("task");

        Assert.Equal("ready", afterTask.GetProperty("state").GetString());
        Assert.Equal(beforeTask.GetProperty("version").GetInt32(), afterTask.GetProperty("version").GetInt32());
        Assert.True(message.Data.MessageId != Guid.Empty);
    }

    [Fact]
    public async Task Concurrent_cancel_and_delegate_leave_no_running_business_descendant()
    {
        var world = await fixture.CreateWorldAsync();
        var parent = await CreateTaskAsync(world, ownerAgentId: world.Lead.Agent.AgentId);

        var cancel = fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksCancel,
            JsonSerializer.SerializeToElement(
                new CancelTaskCommand { TaskId = parent.TaskId, ExpectedVersion = 1, Reason = "stop" },
                HarnessJson.Options));

        var delegateChild = fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksDelegate,
            JsonSerializer.SerializeToElement(
                new DelegateTaskCommand
                {
                    TaskId = parent.TaskId,
                    ExpectedVersion = 1,
                    TargetAgentId = world.Developer.Agent.AgentId,
                    Title = "Child work",
                    Description = "Child description",
                    Acceptance = new[] { new AcceptanceCriterion { Text = "Child is done" } }
                },
                HarnessJson.Options));

        var responses = await Task.WhenAll(cancel, delegateChild);
        var cancelResponse = responses[0];
        var delegateResponse = responses[1];

        Assert.True(
            delegateResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
            await delegateResponse.Content.ReadAsStringAsync());
        delegateResponse.Dispose();

        if (cancelResponse.StatusCode == HttpStatusCode.Conflict)
        {
            // The delegate won the version race; cancel again with the current version.
            cancelResponse.Dispose();
            using var current = await fixture.GetJsonAsync(
                world.Lead.Client,
                $"/api/v1/projects/{world.Project.ProjectId}/tasks/{parent.TaskId}");
            var version = current.RootElement.GetProperty("data").GetProperty("task").GetProperty("version").GetInt32();
            cancelResponse = await fixture.InvokeLegacyRawAsync(
                world.Lead.Client,
                world.Project.ProjectId,
                CommandOperations.TasksCancel,
                JsonSerializer.SerializeToElement(
                    new CancelTaskCommand { TaskId = parent.TaskId, ExpectedVersion = version, Reason = "stop" },
                    HarnessJson.Options));
        }

        Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
        cancelResponse.Dispose();

        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{parent.TaskId}");

        var data = detail.RootElement.GetProperty("data");
        Assert.Equal("canceled", data.GetProperty("task").GetProperty("state").GetString());

        foreach (var child in data.GetProperty("children").EnumerateArray())
        {
            Assert.Equal("canceled", child.GetProperty("state").GetString());
        }
    }

    private Task<CreateTaskResult> CreateTaskAsync(World world, Guid ownerAgentId) =>
        fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            ownerAgentId);

    private static async Task<string> ReadErrorCode(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
