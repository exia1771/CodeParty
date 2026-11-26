using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class TaskLifecycleTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public TaskLifecycleTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Task_moves_from_ready_to_completed_only_after_an_approved_review()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world, world.Lead.Agent.AgentId);

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 });

        Assert.Equal("running", claim.Data.TaskState);
        Assert.NotEqual(Guid.Empty, claim.Data.RunId);

        var started = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsStarted,
            new StartRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = task.TaskId,
                ExpectedVersion = claim.Data.Version
            });

        Assert.Equal("running", started.Data.RunState);

        var finished = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsFinish,
            new FinishRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = task.TaskId,
                ExpectedVersion = started.Data.Version,
                Outcome = "succeeded",
                PublicSummary = "Implemented"
            });

        Assert.Equal("blocked", finished.Data.TaskState);
        Assert.Equal("succeeded", finished.Data.RunState);

        var artifact = await fixture.InvokeLegacyCommandAsync<ArtifactResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ArtifactsSubmit,
            new SubmitArtifactCommand
            {
                TaskId = task.TaskId,
                RunId = claim.Data.RunId,
                ExpectedVersion = finished.Data.Version,
                BaseRevision = "base-1",
                RevisionDigest = "rev-1",
                Location = "workspace://project",
                Evidence = Array.Empty<ArtifactEvidence>()
            });

        Assert.Equal("ready", artifact.Data.TaskState);

        var review = await fixture.InvokeLegacyCommandAsync<ReviewResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ReviewsRequest,
            new RequestReviewCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = artifact.Data.Version,
                ArtifactId = artifact.Data.ArtifactId,
                ReviewerAgentId = world.Reviewer!.Agent.AgentId
            });

        Assert.Equal("in_review", review.Data.TaskState);

        using var premature = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksComplete,
            JsonSerializer.SerializeToElement(
                new CompleteTaskCommand
                {
                    TaskId = task.TaskId,
                    ExpectedVersion = review.Data.Version,
                    ArtifactId = artifact.Data.ArtifactId,
                    AcceptanceConfirmed = true
                },
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, premature.StatusCode);
        Assert.Equal("INVALID_TRANSITION", await ReadErrorCode(premature));

        var approved = await fixture.InvokeLegacyCommandAsync<ReviewResult>(
            world.Reviewer.Client,
            world.Project.ProjectId,
            CommandOperations.ReviewsSubmit,
            new SubmitReviewCommand
            {
                ReviewId = review.Data.ReviewId,
                ExpectedReviewVersion = 1,
                ExpectedTaskVersion = review.Data.Version,
                Verdict = "approve",
                Findings = Array.Empty<ReviewFinding>()
            });

        Assert.Equal("in_review", approved.Data.TaskState);

        var completed = await fixture.InvokeLegacyCommandAsync<TaskStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksComplete,
            new CompleteTaskCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = approved.Data.Version,
                ArtifactId = artifact.Data.ArtifactId,
                AcceptanceConfirmed = true
            });

        Assert.Equal("completed", completed.Data.State);
    }

    [Fact]
    public async Task Stale_review_cannot_target_a_changed_current_artifact()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world, world.Lead.Agent.AgentId);
        var artifact = await ProduceArtifactAsync(world, task.TaskId, "rev-a");

        var review = await fixture.InvokeLegacyCommandAsync<ReviewResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ReviewsRequest,
            new RequestReviewCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = artifact.Version,
                ArtifactId = artifact.ArtifactId,
                ReviewerAgentId = world.Reviewer!.Agent.AgentId
            });

        // Simulate the race where the current artifact changes after a review was requested.
        var sessions = fixture.GetService<IDataSessionFactory>();
        int changedVersion;
        await using (var session = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            var entity = session.Query<TaskItem>().Single(item => item.Id == task.TaskId);
            entity.SetReadyAfterArtifact(Guid.NewGuid());
            changedVersion = entity.Version;
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        using var response = await fixture.InvokeLegacyRawAsync(
            world.Reviewer.Client,
            world.Project.ProjectId,
            CommandOperations.ReviewsSubmit,
            JsonSerializer.SerializeToElement(
                new SubmitReviewCommand
                {
                    ReviewId = review.Data.ReviewId,
                    ExpectedReviewVersion = 1,
                    ExpectedTaskVersion = changedVersion,
                    Verdict = "approve"
                },
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("REVIEW_STALE", await ReadErrorCode(response));
    }

    [Fact]
    public async Task Required_check_evidence_must_match_the_artifact_revision()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(
            world,
            world.Lead.Agent.AgentId,
            new[] { new RequiredCheck { CheckId = "build", EvidenceKind = "build" } });

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 });

        await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsStarted,
            new StartRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = task.TaskId,
                ExpectedVersion = claim.Data.Version
            });

        var finished = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsFinish,
            new FinishRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = task.TaskId,
                ExpectedVersion = claim.Data.Version,
                Outcome = "succeeded"
            });

        var artifact = await fixture.InvokeLegacyCommandAsync<ArtifactResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ArtifactsSubmit,
            new SubmitArtifactCommand
            {
                TaskId = task.TaskId,
                RunId = claim.Data.RunId,
                ExpectedVersion = finished.Data.Version,
                BaseRevision = "base-1",
                RevisionDigest = "rev-1",
                Location = "workspace://project",
                Evidence = new[]
                {
                    new ArtifactEvidence
                    {
                        CheckId = "build",
                        Kind = "build",
                        Status = "failed",
                        RevisionDigest = "rev-1"
                    }
                }
            });

        using var response = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ReviewsRequest,
            JsonSerializer.SerializeToElement(
                new RequestReviewCommand
                {
                    TaskId = task.TaskId,
                    ExpectedVersion = artifact.Data.Version,
                    ArtifactId = artifact.Data.ArtifactId,
                    ReviewerAgentId = world.Reviewer!.Agent.AgentId
                },
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("INVALID_TRANSITION", await ReadErrorCode(response));
    }

    private async Task<CreateTaskResult> CreateTaskAsync(
        World world,
        Guid ownerAgentId,
        IReadOnlyList<RequiredCheck>? checks = null)
    {
        var root = await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            ownerAgentId);

        // Proposals create a root task without required checks; a checked task is a child.
        if (checks is null || checks.Count == 0)
        {
            return root;
        }

        var child = await fixture.InvokeLegacyCommandAsync<CreateTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksCreate,
            new CreateTaskCommand
            {
                Title = "Task " + Guid.NewGuid().ToString("N")[..6],
                Description = "Description",
                Acceptance = new[] { new AcceptanceCriterion { Text = "Done" } },
                RequiredChecks = checks,
                ParentTaskId = root.TaskId,
                ExpectedParentVersion = root.Version,
                OwnerAgentId = ownerAgentId
            });

        return child.Data;
    }

    private async Task<(Guid ArtifactId, int Version)> ProduceArtifactAsync(World world, Guid taskId, string revision)
    {
        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = taskId, ExpectedVersion = 1 });

        var started = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsStarted,
            new StartRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = taskId,
                ExpectedVersion = claim.Data.Version
            });

        var finished = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsFinish,
            new FinishRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = taskId,
                ExpectedVersion = started.Data.Version,
                Outcome = "succeeded"
            });

        var artifact = await fixture.InvokeLegacyCommandAsync<ArtifactResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ArtifactsSubmit,
            new SubmitArtifactCommand
            {
                TaskId = taskId,
                RunId = claim.Data.RunId,
                ExpectedVersion = finished.Data.Version,
                BaseRevision = "base-1",
                RevisionDigest = revision,
                Location = "workspace://project",
                Evidence = Array.Empty<ArtifactEvidence>()
            });

        return (artifact.Data.ArtifactId, artifact.Data.Version);
    }

    private static async Task<string> ReadErrorCode(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
