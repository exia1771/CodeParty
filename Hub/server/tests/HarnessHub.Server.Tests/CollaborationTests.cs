using System.Text.Json;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class CollaborationTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public CollaborationTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Wait_and_answer_resume_the_task_when_an_active_run_exists()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world);

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 });

        var wait = await fixture.InvokeLegacyCommandAsync<TaskWaitResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksWait,
            new WaitTaskCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = claim.Data.Version,
                TargetAgentId = world.Developer.Agent.AgentId,
                Question = "Which branch should I target?"
            });

        Assert.Equal("waiting", await GetTaskStateAsync(world, task.TaskId));

        var answer = await fixture.InvokeLegacyCommandAsync<TaskWaitResult>(
            world.Developer.Client,
            world.Project.ProjectId,
            CommandOperations.TasksAnswer,
            new AnswerTaskCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = wait.Data.Version,
                WaitId = wait.Data.WaitId,
                Answer = "main"
            });

        Assert.Equal("running", await GetTaskStateAsync(world, task.TaskId));
        Assert.True(answer.Data.Version > wait.Data.Version);

        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        var waits = detail.RootElement.GetProperty("data").GetProperty("waits");
        Assert.Equal("answered", waits[0].GetProperty("status").GetString());
        Assert.Equal("main", waits[0].GetProperty("answer").GetString());
    }

    [Fact]
    public async Task Accepted_handoff_transfers_ownership_and_preserves_context()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world);

        var handoff = await fixture.InvokeLegacyCommandAsync<HandoffResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.HandoffsPropose,
            new ProposeHandoffCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = 1,
                TargetAgentId = world.Developer.Agent.AgentId,
                Context = "Please continue the migration work."
            });

        Assert.Equal("pending", handoff.Data.State);
        Assert.Equal(1, handoff.Data.Version);

        var resolved = await fixture.InvokeLegacyCommandAsync<HandoffResult>(
            world.Developer.Client,
            world.Project.ProjectId,
            CommandOperations.HandoffsResolve,
            new ResolveHandoffCommand
            {
                HandoffId = handoff.Data.HandoffId,
                ExpectedHandoffVersion = handoff.Data.Version,
                ExpectedTaskVersion = 1,
                Decision = "accept"
            });

        Assert.Equal("accepted", resolved.Data.State);

        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        var data = detail.RootElement.GetProperty("data");
        Assert.Equal(world.Developer.Agent.AgentId, data.GetProperty("task").GetProperty("owner_agent_id").GetGuid());
        Assert.Equal("ready", data.GetProperty("task").GetProperty("state").GetString());

        var handoffView = data.GetProperty("handoffs")[0];
        Assert.Equal("accepted", handoffView.GetProperty("state").GetString());
        Assert.Equal("Please continue the migration work.", handoffView.GetProperty("context").GetString());
    }

    private Task<CreateTaskResult> CreateTaskAsync(World world) =>
        fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            "Collaboration task");

    private async Task<string> GetTaskStateAsync(World world, Guid taskId)
    {
        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{taskId}");
        return detail.RootElement.GetProperty("data").GetProperty("task").GetProperty("state").GetString() ?? string.Empty;
    }
}
