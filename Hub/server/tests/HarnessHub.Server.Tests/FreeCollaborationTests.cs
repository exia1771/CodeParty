using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Group policies, task proposals, execution approvals and self-review (docs/contracts/free-collaboration.md).</summary>
public sealed class FreeCollaborationTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public FreeCollaborationTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private ICommandService Desktop => fixture.GetService<ICommandService>();

    private IQueryService Queries => fixture.GetService<IQueryService>();

    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task New_groups_default_to_flexible_without_execution_approval_and_policies_validate()
    {
        var world = await fixture.CreateWorldAsync();
        Assert.Equal(ExecutionApprovalPolicies.NotRequired, world.Project.ExecutionApproval);
        Assert.Equal(ReviewPolicies.Flexible, world.Project.ReviewPolicy);

        var current = await CurrentProjectAsync(world.Project.ProjectId);
        var bad = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(
            world.Project.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = current.Version, ReviewPolicy = "lenient" },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, bad.Code);
        Assert.Equal("review_policy", bad.Details!["field"]);

        var updated = await SetPolicyAsync(world.Project.ProjectId, ExecutionApprovalPolicies.Required, ReviewPolicies.Independent);
        Assert.Equal(ExecutionApprovalPolicies.Required, updated.ExecutionApproval);
        Assert.Equal(ReviewPolicies.Independent, updated.ReviewPolicy);
        Assert.Equal(current.Version + 1, updated.Version);
    }

    [Fact]
    public async Task Proposal_is_revised_and_confirmed_only_on_the_version_the_user_saw()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var created = await SendAsync<ProposalView>(world.Lead, projectId, CommandOperations.ProposalsCreate, new CreateProposalCommand
        {
            Title = "Draft storage plan",
            Description = "Compare two engines",
            Acceptance = ["Plan written"],
            SuggestedExecutorAgentId = world.Developer.Agent.AgentId
        });
        Assert.Equal(ProposalStates.Pending, created.State);
        Assert.Equal(1, created.Revision);
        Assert.Equal(world.Developer.Agent.AgentId, created.SuggestedExecutorAgentId);

        var messages = await Queries.GetMessagesAsync(projectId, null, null);
        var card = Assert.Single(messages.Items, message => message.ProposalId == created.ProposalId);
        Assert.Equal("proposal", card.Kind);
        Assert.Equal(world.Lead.Agent.AgentId, card.AuthorAgentId);

        // Only the proposer may revise; any other member is refused.
        var stranger = await PostAsync(world.Developer, projectId, CommandOperations.ProposalsRevise, new ReviseProposalCommand
        {
            ProposalId = created.ProposalId,
            ExpectedVersion = created.Version,
            Title = "Hijacked"
        });
        Assert.Equal(HttpStatusCode.Forbidden, stranger.StatusCode);

        var revised = await SendAsync<ProposalView>(world.Lead, projectId, CommandOperations.ProposalsRevise, new ReviseProposalCommand
        {
            ProposalId = created.ProposalId,
            ExpectedVersion = created.Version,
            Title = "Write storage plan",
            Description = "Pick SQLite",
            Acceptance = ["Plan written", "Reasons listed"],
            SuggestedExecutorAgentId = world.Developer.Agent.AgentId
        });
        Assert.Equal(2, revised.Revision);
        Assert.Equal(created.Version + 1, revised.Version);

        // The user decided on the first version: the decision must not land on the revision.
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand { ProposalId = created.ProposalId, ExpectedVersion = created.Version, Decision = ProposalDecisions.Confirm },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var confirmed = await Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand { ProposalId = created.ProposalId, ExpectedVersion = revised.Version, Decision = ProposalDecisions.Confirm, Note = "Go" },
            fixture.Options());
        Assert.Equal(ProposalStates.Confirmed, confirmed.Data.State);
        Assert.NotNull(confirmed.Data.TaskId);
        Assert.Null(confirmed.Data.ExecutionApprovalId);
        Assert.Equal("Go", confirmed.Data.DecisionNote);

        var task = await Queries.GetTaskAsync(projectId, confirmed.Data.TaskId!.Value);
        Assert.Equal("Write storage plan", task.Task.Title);
        Assert.Equal("ready", task.Task.State);
        Assert.Equal(world.Developer.Agent.AgentId, task.Task.OwnerAgentId);
        Assert.Equal(["Plan written", "Reasons listed"], task.Acceptance.Select(item => item.Text));

        var decided = await InboxPayloadAsync(world.Lead, projectId, "proposal.decided");
        Assert.Equal(confirmed.Data.TaskId.Value, decided.GetProperty("task_id").GetGuid());

        var late = await PostAsync(world.Lead, projectId, CommandOperations.ProposalsWithdraw, new WithdrawProposalCommand
        {
            ProposalId = created.ProposalId,
            ExpectedVersion = confirmed.Data.Version
        });
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(late));
    }

    [Fact]
    public async Task Declined_and_withdrawn_proposals_create_no_task_and_remote_decisions_are_not_routed()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var first = await ProposeAsync(world, "Declined idea", world.Developer.Agent.AgentId);

        var remote = await PostAsync(world.Lead, projectId, CommandOperations.ProposalsDecide, new DecideProposalCommand
        {
            ProposalId = first.ProposalId,
            ExpectedVersion = first.Version,
            Decision = ProposalDecisions.Confirm
        });
        Assert.False(remote.IsSuccessStatusCode);
        Assert.Equal(ProposalStates.Pending, (await Queries.GetProposalAsync(projectId, first.ProposalId)).State);

        var declined = await Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand { ProposalId = first.ProposalId, ExpectedVersion = first.Version, Decision = ProposalDecisions.Decline },
            fixture.Options());
        Assert.Equal(ProposalStates.Declined, declined.Data.State);
        Assert.Null(declined.Data.TaskId);

        var second = await ProposeAsync(world, "Withdrawn idea", null);
        var withdrawn = await SendAsync<ProposalView>(world.Lead, projectId, CommandOperations.ProposalsWithdraw, new WithdrawProposalCommand
        {
            ProposalId = second.ProposalId,
            ExpectedVersion = second.Version,
            Reason = "Changed my mind"
        });
        Assert.Equal(ProposalStates.Withdrawn, withdrawn.State);

        var again = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand { ProposalId = second.ProposalId, ExpectedVersion = withdrawn.Version, Decision = ProposalDecisions.Confirm },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, again.Code);

        var tasks = await Queries.GetTasksAsync(projectId, null, null);
        Assert.Empty(tasks.Items);

        var pending = await Queries.GetProposalsAsync(projectId, ProposalStates.Pending, null);
        Assert.Empty(pending.Items);
        var all = await GetAsync<PageResult<ProposalView>>(world.Developer, $"/api/v1/projects/{projectId}/proposals");
        Assert.Equal(
            new[] { first.ProposalId, second.ProposalId }.Order(),
            all.Items.Select(item => item.ProposalId).Order());
    }

    [Fact]
    public async Task Proposal_checks_the_suggested_executor_and_approve_execution_needs_a_required_group()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;

        // A chat-and-review-only friend cannot be the executor.
        var badExecutor = await PostAsync(world.Lead, projectId, CommandOperations.ProposalsCreate, new CreateProposalCommand
        {
            Title = "Needs an executor",
            Acceptance = ["Done"],
            SuggestedExecutorAgentId = world.Reviewer!.Agent.AgentId
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badExecutor.StatusCode);
        Assert.Equal("suggested_executor_agent_id", await ErrorField(badExecutor));

        var proposal = await ProposeAsync(world, "Plain group", world.Developer.Agent.AgentId);
        var refused = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand
            {
                ProposalId = proposal.ProposalId,
                ExpectedVersion = proposal.Version,
                Decision = ProposalDecisions.Confirm,
                ApproveExecution = true
            },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, refused.Code);
        Assert.Equal("approve_execution", refused.Details!["field"]);
        Assert.Equal(ProposalStates.Pending, (await Queries.GetProposalAsync(projectId, proposal.ProposalId)).State);
    }

    [Fact]
    public async Task Required_group_gates_claims_on_an_approval_for_that_task_and_executor()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetPolicyAsync(projectId, ExecutionApprovalPolicies.Required, null);
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);

        var noApproval = await PostAsync(world.Developer, projectId, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = task.Version });
        Assert.Equal(HttpStatusCode.Conflict, noApproval.StatusCode);
        var details = await ErrorDetails(noApproval);
        Assert.Equal(BusinessErrorCodes.ExecutionApprovalRequired, details.Code);
        Assert.Equal("none", details.Details.GetProperty("approval_state").GetString());
        Assert.Equal(task.TaskId, details.Details.GetProperty("task_id").GetGuid());

        var requested = await SendAsync<ExecutionApprovalView>(world.Developer, projectId, CommandOperations.ExecutionsRequest, new RequestExecutionCommand
        {
            TaskId = task.TaskId,
            Note = "Ready to start"
        });
        Assert.Equal(ExecutionApprovalStates.Pending, requested.State);
        Assert.Equal(ExecutionApprovalSources.Request, requested.Source);
        Assert.Equal(world.Developer.Agent.AgentId, requested.ExecutorAgentId);

        var messages = await Queries.GetMessagesAsync(projectId, null, null);
        var card = Assert.Single(messages.Items, message => message.ExecutionApprovalId == requested.ApprovalId);
        Assert.Equal("execution_approval", card.Kind);
        Assert.Equal(requested.MessageId, card.MessageId);

        // Asking again returns the same request; no second card.
        var repeat = await SendAsync<ExecutionApprovalView>(world.Developer, projectId, CommandOperations.ExecutionsRequest, new RequestExecutionCommand { TaskId = task.TaskId });
        Assert.Equal(requested.ApprovalId, repeat.ApprovalId);
        messages = await Queries.GetMessagesAsync(projectId, null, null);
        Assert.Single(messages.Items, message => message.Kind == "execution_approval");

        var stillPending = await ErrorDetails(await PostAsync(world.Developer, projectId, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = task.Version }));
        Assert.Equal("pending", stillPending.Details.GetProperty("approval_state").GetString());
        Assert.Equal(requested.ApprovalId, stillPending.Details.GetProperty("approval_id").GetGuid());

        var remote = await PostAsync(world.Lead, projectId, CommandOperations.ExecutionsDecide, new DecideExecutionCommand
        {
            ApprovalId = requested.ApprovalId,
            ExpectedVersion = requested.Version,
            Decision = ExecutionApprovalDecisions.Approve
        });
        Assert.False(remote.IsSuccessStatusCode);

        var approved = await Desktop.DecideExecutionAsync(
            projectId,
            new DecideExecutionCommand { ApprovalId = requested.ApprovalId, ExpectedVersion = requested.Version, Decision = ExecutionApprovalDecisions.Approve },
            fixture.Options());
        Assert.Equal(ExecutionApprovalStates.Approved, approved.Data.State);
        var decidedEvent = await InboxPayloadAsync(world.Developer, projectId, "execution_approval.decided");
        Assert.Equal("approved", decidedEvent.GetProperty("state").GetString());

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(world.Developer.Client, projectId, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = task.Version });
        Assert.Equal("running", claim.Data.TaskState);

        var detail = await Queries.GetTaskAsync(projectId, task.TaskId);
        Assert.Equal(requested.ApprovalId, Assert.Single(detail.ExecutionApprovals).ApprovalId);

        // The approval is bound to its executor: another member needs its own for an open task.
        var open = await CreateTaskAsync(world, null);
        await SendAsync<ExecutionApprovalView>(world.Developer, projectId, CommandOperations.ExecutionsRequest, new RequestExecutionCommand { TaskId = open.TaskId });
        var developerApproval = Assert.Single((await Queries.GetTaskAsync(projectId, open.TaskId)).ExecutionApprovals);
        await Desktop.DecideExecutionAsync(
            projectId,
            new DecideExecutionCommand { ApprovalId = developerApproval.ApprovalId, ExpectedVersion = developerApproval.Version, Decision = ExecutionApprovalDecisions.Approve },
            fixture.Options());
        var other = await ErrorDetails(await PostAsync(world.Lead, projectId, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = open.TaskId, ExpectedVersion = open.Version }));
        Assert.Equal(BusinessErrorCodes.ExecutionApprovalRequired, other.Code);
        Assert.Equal("none", other.Details.GetProperty("approval_state").GetString());
    }

    [Fact]
    public async Task Rejected_requests_block_claims_and_not_required_groups_refuse_requests()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);

        var plain = await PostAsync(world.Developer, projectId, CommandOperations.ExecutionsRequest, new RequestExecutionCommand { TaskId = task.TaskId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, plain.StatusCode);
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(plain));

        await SetPolicyAsync(projectId, ExecutionApprovalPolicies.Required, null);
        var requested = await SendAsync<ExecutionApprovalView>(world.Developer, projectId, CommandOperations.ExecutionsRequest, new RequestExecutionCommand { TaskId = task.TaskId });
        var rejected = await Desktop.DecideExecutionAsync(
            projectId,
            new DecideExecutionCommand { ApprovalId = requested.ApprovalId, ExpectedVersion = requested.Version, Decision = ExecutionApprovalDecisions.Reject, Note = "Not today" },
            fixture.Options());
        Assert.Equal(ExecutionApprovalStates.Rejected, rejected.Data.State);

        var claim = await ErrorDetails(await PostAsync(world.Developer, projectId, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = task.Version }));
        Assert.Equal("rejected", claim.Details.GetProperty("approval_state").GetString());

        // A fresh request after a rejection is a new card, which the requester can withdraw.
        var retry = await SendAsync<ExecutionApprovalView>(world.Developer, projectId, CommandOperations.ExecutionsRequest, new RequestExecutionCommand { TaskId = task.TaskId });
        Assert.NotEqual(requested.ApprovalId, retry.ApprovalId);
        var stranger = await PostAsync(world.Lead, projectId, CommandOperations.ExecutionsWithdraw, new WithdrawExecutionRequestCommand { ApprovalId = retry.ApprovalId, ExpectedVersion = retry.Version });
        Assert.Equal(HttpStatusCode.Forbidden, stranger.StatusCode);
        var withdrawn = await SendAsync<ExecutionApprovalView>(world.Developer, projectId, CommandOperations.ExecutionsWithdraw, new WithdrawExecutionRequestCommand { ApprovalId = retry.ApprovalId, ExpectedVersion = retry.Version });
        Assert.Equal(ExecutionApprovalStates.Withdrawn, withdrawn.State);

        var list = await GetAsync<PageResult<ExecutionApprovalView>>(world.Lead, $"/api/v1/projects/{projectId}/execution-approvals?state=rejected");
        Assert.Equal(requested.ApprovalId, Assert.Single(list.Items).ApprovalId);
    }

    [Fact]
    public async Task Proposal_confirmation_can_approve_the_executor_in_the_same_decision()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetPolicyAsync(projectId, ExecutionApprovalPolicies.Required, null);
        var proposal = await ProposeAsync(world, "Approved together", world.Developer.Agent.AgentId);

        var confirmed = await Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand
            {
                ProposalId = proposal.ProposalId,
                ExpectedVersion = proposal.Version,
                Decision = ProposalDecisions.Confirm,
                ApproveExecution = true
            },
            fixture.Options());
        Assert.NotNull(confirmed.Data.ExecutionApprovalId);

        var approval = await GetAsync<ExecutionApprovalView>(world.Developer, $"/api/v1/projects/{projectId}/execution-approvals/{confirmed.Data.ExecutionApprovalId}");
        Assert.Equal(ExecutionApprovalSources.Proposal, approval.Source);
        Assert.Equal(ExecutionApprovalStates.Approved, approval.State);
        Assert.Null(approval.RequestedByAgentId);
        Assert.Null(approval.MessageId);

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(world.Developer.Client, projectId, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = confirmed.Data.TaskId!.Value, ExpectedVersion = 1 });
        Assert.Equal("running", claim.Data.TaskState);
    }

    [Fact]
    public async Task Proposal_needs_acceptance_a_present_proposer_and_an_executor_who_can_run()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetPolicyAsync(projectId, ExecutionApprovalPolicies.Required, null);

        var empty = await PostAsync(world.Lead, projectId, CommandOperations.ProposalsCreate, new CreateProposalCommand
        {
            Title = "No acceptance"
        });
        Assert.Equal("acceptance", await ErrorField(empty));

        // Still an owner candidate (tasks.create) but no longer able to run: no approval it could never use.
        var proposal = await ProposeAsync(world, "Coordinator runs it", world.Developer.Agent.AgentId);
        await Admin.UpdateAgentAsync(
            world.Developer.Agent.AgentId,
            new UpdateAgentCommand
            {
                ExpectedVersion = world.Developer.Agent.Version,
                Permissions = [PermissionNames.MessagesSend, PermissionNames.TasksCreate]
            },
            fixture.Options());
        var noRun = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand
            {
                ProposalId = proposal.ProposalId,
                ExpectedVersion = proposal.Version,
                Decision = ProposalDecisions.Confirm,
                ApproveExecution = true
            },
            fixture.Options()));
        Assert.Equal("approve_execution", noRun.Details!["field"]);

        // A proposer who has left can only be declined.
        var leaving = await SendAsync<ProposalView>(world.Developer, projectId, CommandOperations.ProposalsCreate, new CreateProposalCommand
        {
            Title = "Before leaving",
            Acceptance = ["Done"]
        });
        await Admin.RemoveProjectMemberAsync(projectId, world.Developer.Agent.AgentId, fixture.Options());
        var gone = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand { ProposalId = leaving.ProposalId, ExpectedVersion = leaving.Version, Decision = ProposalDecisions.Confirm },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, gone.Code);
        var declined = await Desktop.DecideProposalAsync(
            projectId,
            new DecideProposalCommand { ProposalId = leaving.ProposalId, ExpectedVersion = leaving.Version, Decision = ProposalDecisions.Decline },
            fixture.Options());
        Assert.Equal(ProposalStates.Declined, declined.Data.State);
    }

    [Fact]
    public async Task A_later_request_changes_voids_earlier_approvals_of_the_same_artifact()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetPolicyAsync(projectId, null, ReviewPolicies.Independent);
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);
        var artifact = await ProduceArtifactAsync(world.Developer, projectId, task.TaskId);

        async Task<ReviewResult> ReviewAsync(Member reviewer, int taskVersion, string verdict)
        {
            var requested = await SendAsync<ReviewResult>(world.Developer, projectId, CommandOperations.ReviewsRequest, new RequestReviewCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = taskVersion,
                ArtifactId = artifact.ArtifactId,
                ReviewerAgentId = reviewer.Agent.AgentId
            });
            return await SendAsync<ReviewResult>(reviewer, projectId, CommandOperations.ReviewsSubmit, new SubmitReviewCommand
            {
                ReviewId = requested.ReviewId,
                ExpectedReviewVersion = 1,
                ExpectedTaskVersion = requested.Version,
                Verdict = verdict,
                Findings = verdict == "approve" ? null : [new ReviewFinding { Summary = "Fix it" }]
            });
        }

        var approved = await ReviewAsync(world.Reviewer!, artifact.Version, "approve");
        var changes = await ReviewAsync(world.Lead, approved.Version, "request_changes");
        Assert.Equal("ready", changes.TaskState);

        // A fresh request on the same artifact, then completing at once: the older approval no longer counts.
        var again = await SendAsync<ReviewResult>(world.Developer, projectId, CommandOperations.ReviewsRequest, new RequestReviewCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = changes.Version,
            ArtifactId = artifact.ArtifactId,
            ReviewerAgentId = world.Reviewer!.Agent.AgentId
        });
        var refused = await PostAsync(world.Developer, projectId, CommandOperations.TasksComplete, new CompleteTaskCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = again.Version,
            AcceptanceConfirmed = true
        });
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(refused));
    }

    [Fact]
    public async Task Ending_a_task_closes_its_pending_execution_requests()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetPolicyAsync(projectId, ExecutionApprovalPolicies.Required, null);
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);
        var requested = await SendAsync<ExecutionApprovalView>(world.Developer, projectId, CommandOperations.ExecutionsRequest, new RequestExecutionCommand { TaskId = task.TaskId });

        await Desktop.CancelTaskAsync(
            projectId,
            new CancelTaskCommand { TaskId = task.TaskId, ExpectedVersion = task.Version, Reason = "No longer needed" },
            fixture.Options());

        var closed = await Queries.GetExecutionApprovalAsync(projectId, requested.ApprovalId);
        Assert.Equal(ExecutionApprovalStates.Closed, closed.State);
        var late = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.DecideExecutionAsync(
            projectId,
            new DecideExecutionCommand { ApprovalId = closed.ApprovalId, ExpectedVersion = closed.Version, Decision = ExecutionApprovalDecisions.Approve },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, late.Code);
    }

    [Fact]
    public async Task Flexible_group_completes_on_an_approved_self_review()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);
        var artifact = await ProduceArtifactAsync(world.Developer, projectId, task.TaskId);

        var review = await SendAsync<ReviewResult>(world.Developer, projectId, CommandOperations.ReviewsRequest, new RequestReviewCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = artifact.Version,
            ArtifactId = artifact.ArtifactId,
            ReviewerAgentId = world.Developer.Agent.AgentId
        });
        var detail = await Queries.GetTaskAsync(projectId, task.TaskId);
        Assert.True(Assert.Single(detail.Reviews).SelfReview);

        var approved = await SendAsync<ReviewResult>(world.Developer, projectId, CommandOperations.ReviewsSubmit, new SubmitReviewCommand
        {
            ReviewId = review.ReviewId,
            ExpectedReviewVersion = 1,
            ExpectedTaskVersion = review.Version,
            Verdict = "approve"
        });

        var completed = await SendAsync<TaskStateResult>(world.Developer, projectId, CommandOperations.TasksComplete, new CompleteTaskCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = approved.Version,
            AcceptanceConfirmed = true
        });
        Assert.Equal("completed", completed.State);
        var payload = await InboxPayloadAsync(world.Developer, projectId, "task.completed");
        Assert.Equal(CompletionBasis.SelfReview, payload.GetProperty("completion_basis").GetString());
    }

    [Fact]
    public async Task Independent_group_needs_a_non_author_approval_and_review_can_be_requested_again_in_review()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetPolicyAsync(projectId, null, ReviewPolicies.Independent);
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);
        var artifact = await ProduceArtifactAsync(world.Developer, projectId, task.TaskId);

        var self = await SendAsync<ReviewResult>(world.Developer, projectId, CommandOperations.ReviewsRequest, new RequestReviewCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = artifact.Version,
            ArtifactId = artifact.ArtifactId,
            ReviewerAgentId = world.Developer.Agent.AgentId
        });

        // Only one pending review at a time.
        var second = await PostAsync(world.Developer, projectId, CommandOperations.ReviewsRequest, new RequestReviewCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = self.Version,
            ArtifactId = artifact.ArtifactId,
            ReviewerAgentId = world.Reviewer!.Agent.AgentId
        });
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(second));

        var selfApproved = await SendAsync<ReviewResult>(world.Developer, projectId, CommandOperations.ReviewsSubmit, new SubmitReviewCommand
        {
            ReviewId = self.ReviewId,
            ExpectedReviewVersion = 1,
            ExpectedTaskVersion = self.Version,
            Verdict = "approve"
        });

        var selfOnly = await PostAsync(world.Developer, projectId, CommandOperations.TasksComplete, new CompleteTaskCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = selfApproved.Version,
            AcceptanceConfirmed = true
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, selfOnly.StatusCode);
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(selfOnly));

        // Still in review after the self-check: ask someone else without stepping back.
        var independent = await SendAsync<ReviewResult>(world.Developer, projectId, CommandOperations.ReviewsRequest, new RequestReviewCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = selfApproved.Version,
            ArtifactId = artifact.ArtifactId,
            ReviewerAgentId = world.Reviewer.Agent.AgentId
        });
        Assert.Equal("in_review", independent.TaskState);
        Assert.Equal(selfApproved.Version + 1, independent.Version);

        var approved = await SendAsync<ReviewResult>(world.Reviewer, projectId, CommandOperations.ReviewsSubmit, new SubmitReviewCommand
        {
            ReviewId = independent.ReviewId,
            ExpectedReviewVersion = 1,
            ExpectedTaskVersion = independent.Version,
            Verdict = "approve"
        });
        var completed = await SendAsync<TaskStateResult>(world.Developer, projectId, CommandOperations.TasksComplete, new CompleteTaskCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = approved.Version,
            AcceptanceConfirmed = true
        });
        Assert.Equal("completed", completed.State);
        var payload = await InboxPayloadAsync(world.Developer, projectId, "task.completed");
        Assert.Equal(CompletionBasis.Review, payload.GetProperty("completion_basis").GetString());

        var reviews = (await Queries.GetTaskAsync(projectId, task.TaskId)).Reviews;
        Assert.Equal([true, false], reviews.Select(item => item.SelfReview));
    }

    [Fact]
    public async Task Flexible_group_lets_the_local_user_accept_a_ready_result_but_not_a_member()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);
        var artifact = await ProduceArtifactAsync(world.Developer, projectId, task.TaskId);

        var member = await PostAsync(world.Developer, projectId, CommandOperations.TasksComplete, new CompleteTaskCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = artifact.Version,
            AcceptanceConfirmed = true
        });
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(member));

        var accepted = await Desktop.CompleteTaskAsync(
            projectId,
            new CompleteTaskCommand { TaskId = task.TaskId, ExpectedVersion = artifact.Version, AcceptanceConfirmed = true },
            fixture.Options());
        Assert.Equal("completed", accepted.Data.State);
        var payload = await InboxPayloadAsync(world.Developer, projectId, "task.completed");
        Assert.Equal(CompletionBasis.UserAcceptance, payload.GetProperty("completion_basis").GetString());
    }

    [Fact]
    public async Task Historical_independent_policy_allows_the_local_user_to_accept_without_an_override()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetPolicyAsync(projectId, null, ReviewPolicies.Independent);
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);
        var artifact = await ProduceArtifactAsync(world.Developer, projectId, task.TaskId);

        var accepted = await Desktop.CompleteTaskAsync(
            projectId,
            new CompleteTaskCommand { TaskId = task.TaskId, ExpectedVersion = artifact.Version, AcceptanceConfirmed = true },
            fixture.Options());
        Assert.Equal("completed", accepted.Data.State);
    }

    [Fact]
    public async Task Artifact_report_round_trips_and_is_validated()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var task = await CreateTaskAsync(world, world.Developer.Agent.AgentId);
        var (runId, version) = await RunToSuccessAsync(world.Developer, projectId, task.TaskId);

        var tooMany = await PostAsync(world.Developer, projectId, CommandOperations.ArtifactsSubmit, Artifact(task.TaskId, runId, version) with
        {
            OpenItems = Enumerable.Range(1, 21).Select(index => $"gap {index}").ToArray()
        });
        Assert.Equal("open_items", await ErrorField(tooMany));
        var emptyItem = await PostAsync(world.Developer, projectId, CommandOperations.ArtifactsSubmit, Artifact(task.TaskId, runId, version) with
        {
            OpenItems = [""]
        });
        Assert.Equal("open_items", await ErrorField(emptyItem));
        var longSummary = await PostAsync(world.Developer, projectId, CommandOperations.ArtifactsSubmit, Artifact(task.TaskId, runId, version) with
        {
            Summary = new string('x', 4001)
        });
        Assert.Equal("summary", await ErrorField(longSummary));

        await SendAsync<ArtifactResult>(world.Developer, projectId, CommandOperations.ArtifactsSubmit, Artifact(task.TaskId, runId, version) with
        {
            Summary = "Added the storage layer; ran the unit tests.",
            OpenItems = ["Migration for old rows", "Docs"]
        });
        var detail = await GetAsync<TaskDetailView>(world.Lead, $"/api/v1/projects/{projectId}/tasks/{task.TaskId}");
        var stored = Assert.Single(detail.Artifacts);
        Assert.Equal("Added the storage layer; ran the unit tests.", stored.Summary);
        Assert.Equal(["Migration for old rows", "Docs"], stored.OpenItems);
    }

    [Fact]
    public async Task Direct_conversations_have_no_proposals_or_policies()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await Admin.OpenDirectConversationAsync(
            world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId },
            fixture.Options());
        var projectId = direct.Data.ProjectId;
        var membershipId = Assert.Single((await Queries.GetMembersAsync(projectId)).Members).MembershipId;

        var proposal = await PostAsync(world.Developer, projectId, CommandOperations.ProposalsCreate, new CreateProposalCommand
        {
            Title = "Not here",
            MembershipId = membershipId
        });
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(proposal));

        var current = await CurrentProjectAsync(projectId);
        Assert.Equal(ReviewPolicies.Flexible, current.ReviewPolicy);
        var policy = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(
            projectId,
            new UpdateProjectCommand { ExpectedVersion = current.Version, ExecutionApproval = ExecutionApprovalPolicies.Required },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, policy.Code);
    }

    private async Task<ProjectView> CurrentProjectAsync(Guid projectId) =>
        (await Queries.GetProjectsAsync()).Projects.Single(project => project.ProjectId == projectId);

    private async Task<ProjectView> SetPolicyAsync(Guid projectId, string? executionApproval, string? reviewPolicy)
    {
        var current = await CurrentProjectAsync(projectId);
        var updated = await Admin.UpdateProjectAsync(
            projectId,
            new UpdateProjectCommand
            {
                ExpectedVersion = current.Version,
                ExecutionApproval = executionApproval,
                ReviewPolicy = reviewPolicy
            },
            fixture.Options());
        return updated.Data;
    }

    private Task<ProposalView> ProposeAsync(World world, string title, Guid? executor) =>
        SendAsync<ProposalView>(world.Lead, world.Project.ProjectId, CommandOperations.ProposalsCreate, new CreateProposalCommand
        {
            Title = title,
            Acceptance = ["Done"],
            SuggestedExecutorAgentId = executor
        });

    private Task<CreateTaskResult> CreateTaskAsync(World world, Guid? ownerAgentId) =>
        fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            ownerAgentId);

    private async Task<(Guid RunId, int Version)> RunToSuccessAsync(Member member, Guid projectId, Guid taskId)
    {
        var claim = await SendAsync<ClaimTaskResult>(member, projectId, CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = taskId, ExpectedVersion = 1 });
        var started = await SendAsync<RunStateResult>(member, projectId, CommandOperations.RunsStarted, new StartRunCommand
        {
            RunId = claim.RunId,
            TaskId = taskId,
            ExpectedVersion = claim.Version
        });
        var finished = await SendAsync<RunStateResult>(member, projectId, CommandOperations.RunsFinish, new FinishRunCommand
        {
            RunId = claim.RunId,
            TaskId = taskId,
            ExpectedVersion = started.Version,
            Outcome = "succeeded"
        });
        return (claim.RunId, finished.Version);
    }

    private async Task<(Guid ArtifactId, int Version)> ProduceArtifactAsync(Member member, Guid projectId, Guid taskId)
    {
        var (runId, version) = await RunToSuccessAsync(member, projectId, taskId);
        var artifact = await SendAsync<ArtifactResult>(member, projectId, CommandOperations.ArtifactsSubmit, Artifact(taskId, runId, version));
        return (artifact.ArtifactId, artifact.Version);
    }

    private static SubmitArtifactCommand Artifact(Guid taskId, Guid runId, int version) => new()
    {
        TaskId = taskId,
        RunId = runId,
        ExpectedVersion = version,
        BaseRevision = "base-1",
        RevisionDigest = "rev-1",
        Location = "workspace://project",
        Evidence = []
    };

    private async Task<T> SendAsync<T>(Member member, Guid projectId, string operation, object payload) =>
        (await (ServerTestFixture.IsLegacyDelegationOperation(operation)
            ? fixture.InvokeLegacyCommandAsync<T>(member.Client, projectId, operation, payload)
            : fixture.SendCommandAsync<T>(member.Client, projectId, operation, payload))).Data;

    private Task<HttpResponseMessage> PostAsync(Member member, Guid projectId, string operation, object payload) =>
        ServerTestFixture.IsLegacyDelegationOperation(operation)
            ? fixture.InvokeLegacyRawAsync(member.Client, projectId, operation, JsonSerializer.SerializeToElement(payload, HarnessJson.Options))
            : fixture.PostCommandRawAsync(member.Client, projectId, operation, JsonSerializer.SerializeToElement(payload, HarnessJson.Options));

    private static async Task<T> GetAsync<T>(Member member, string path)
    {
        using var response = await member.Client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("data").Deserialize<T>(HarnessJson.Options)!;
    }

    /// <summary>The payload of the newest inbox event of a type for this member.</summary>
    private static async Task<JsonElement> InboxPayloadAsync(Member member, Guid projectId, string eventType)
    {
        using var response = await member.Client.GetAsync($"/api/v1/projects/{projectId}/inbox");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var document = JsonDocument.Parse(text);
        var item = document.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Last(entry => entry.GetProperty("event_type").GetString() == eventType);
        var payload = item.GetProperty("payload");
        return payload.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(payload.GetString()!).RootElement.Clone()
            : payload.Clone();
    }

    private static async Task<string> ErrorCode(HttpResponseMessage response) => (await ErrorDetails(response)).Code;

    private static async Task<string?> ErrorField(HttpResponseMessage response)
    {
        var error = await ErrorDetails(response);
        return error.Details.ValueKind == JsonValueKind.Object && error.Details.TryGetProperty("field", out var field)
            ? field.GetString()
            : null;
    }

    private static async Task<(string Code, JsonElement Details)> ErrorDetails(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        var details = error.TryGetProperty("details", out var value) ? value.Clone() : default;
        return (error.GetProperty("code").GetString() ?? string.Empty, details);
    }
}
