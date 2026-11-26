using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class MembershipTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public MembershipTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Project_members_are_explicit_and_legacy_creation_still_includes_the_team()
    {
        var team = await CreateTeamAsync();
        var lead = await CreateAgentAsync(team, "lead");
        var reviewer = await CreateAgentAsync(team, "reviewer");
        var outsider = await CreateAgentAsync(team, "developer");

        var selected = await CreateProjectAsync(team, "Selected", [lead.AgentId, reviewer.AgentId]);
        var selectedMembers = await fixture.GetService<IQueryService>().GetMembersAsync(selected.ProjectId);
        Assert.Equal(2, selectedMembers.Members.Count);
        Assert.Contains(selectedMembers.Members, member => member.AgentId == lead.AgentId);
        Assert.Contains(selectedMembers.Members, member => member.AgentId == reviewer.AgentId);
        Assert.DoesNotContain(selectedMembers.Members, member => member.AgentId == outsider.AgentId);
        Assert.All(selectedMembers.Members, member =>
        {
            Assert.NotNull(member.JoinedAt);
            Assert.False(string.IsNullOrWhiteSpace(member.AddedByPrincipalId));
        });

        var snapshot = await fixture.GetService<IQueryService>().GetSnapshotAsync(selected.ProjectId);
        Assert.Equal(2, snapshot.Members.Count);

        var legacy = await CreateProjectAsync(team, "Legacy", null);
        var legacyMembers = await fixture.GetService<IQueryService>().GetMembersAsync(legacy.ProjectId);
        Assert.Equal(3, legacyMembers.Members.Count);

        var empty = await CreateProjectAsync(team, "Solo", Array.Empty<Guid>());
        var emptyMembers = await fixture.GetService<IQueryService>().GetMembersAsync(empty.ProjectId);
        Assert.Empty(emptyMembers.Members);
    }

    [Fact]
    public async Task Invite_and_remove_are_idempotent_and_emit_project_events()
    {
        var team = await CreateTeamAsync();
        var lead = await CreateAgentAsync(team, "lead");
        var reviewer = await CreateAgentAsync(team, "reviewer");
        var project = await CreateProjectAsync(team, "Invite", [lead.AgentId]);

        var first = await Admin.AddProjectMembersAsync(
            project.ProjectId,
            new AddProjectMembersCommand { AgentIds = [reviewer.AgentId] },
            fixture.Options());
        Assert.Equal(2, first.Data.Members.Count);

        var again = await Admin.AddProjectMembersAsync(
            project.ProjectId,
            new AddProjectMembersCommand { AgentIds = [reviewer.AgentId, reviewer.AgentId] },
            fixture.Options());
        Assert.Equal(2, again.Data.Members.Count);

        var removed = await Admin.RemoveProjectMemberAsync(
            project.ProjectId,
            reviewer.AgentId,
            fixture.Options());
        Assert.True(removed.Data.Ok);

        var removedAgain = await Admin.RemoveProjectMemberAsync(
            project.ProjectId,
            reviewer.AgentId,
            fixture.Options());
        Assert.True(removedAgain.Data.Ok);

        var members = await fixture.GetService<IQueryService>().GetMembersAsync(project.ProjectId);
        Assert.Single(members.Members);
        Assert.Equal(lead.AgentId, members.Members[0].AgentId);

        var types = await EventTypesAsync(project.ProjectId);
        Assert.Equal(2, types.Count(type => type == "project.member_added"));
        Assert.Equal(1, types.Count(type => type == "project.member_removed"));
    }

    [Fact]
    public async Task Connector_access_is_independent_from_membership_and_can_be_granted_or_revoked()
    {
        var team = await CreateTeamAsync();
        var lead = await CreateAgentAsync(team, "lead");
        var reviewer = await CreateAgentAsync(team, "reviewer");
        var project = await CreateProjectAsync(team, "Access", [lead.AgentId]);
        var other = await CreateProjectAsync(team, "Other", [reviewer.AgentId]);
        var reviewerMember = await fixture.ConnectAsync(reviewer, other.ProjectId);

        await Admin.AddProjectMembersAsync(
            project.ProjectId,
            new AddProjectMembersCommand { AgentIds = [reviewer.AgentId] },
            fixture.Options());

        using (var beforeGrant = await reviewerMember.Client.GetAsync(
                   $"/api/v1/projects/{project.ProjectId}/members"))
        {
            Assert.Equal(HttpStatusCode.NotFound, beforeGrant.StatusCode);
        }

        await Admin.SetAgentProjectAccessAsync(
            project.ProjectId,
            reviewer.AgentId,
            new SetAgentProjectAccessCommand { Granted = true },
            fixture.Options());
        await fixture.SendCommandAsync<HeartbeatResult>(
            reviewerMember.Client,
            other.ProjectId,
            CommandOperations.ConnectionsHeartbeat,
            new HeartbeatCommand { Activity = "membership test" });

        var connectors = await Admin.GetTeamConnectorsAsync(team.TeamId);
        var reviewerConnector = connectors.Connectors.Single(item => item.ConnectorId == reviewerMember.Connector.ConnectorId);
        Assert.Contains(project.ProjectId, reviewerConnector.ProjectAllowlist);
        Assert.Equal(1, reviewerConnector.ActiveTokenCount);
        Assert.NotNull(reviewerConnector.LastSeenAt);
        Assert.Equal(reviewer.AgentId, reviewerConnector.AgentId);

        using (var afterGrant = await reviewerMember.Client.GetAsync(
                   $"/api/v1/projects/{project.ProjectId}/members"))
        {
            Assert.Equal(HttpStatusCode.OK, afterGrant.StatusCode);
        }

        await Admin.RemoveProjectMemberAsync(project.ProjectId, reviewer.AgentId, fixture.Options());

        using (var afterRemoval = await reviewerMember.Client.GetAsync(
                   $"/api/v1/projects/{project.ProjectId}/members"))
        {
            Assert.Equal(HttpStatusCode.NotFound, afterRemoval.StatusCode);
        }

        // Revoking connector access remains possible after membership is gone.
        await Admin.SetAgentProjectAccessAsync(
            project.ProjectId,
            reviewer.AgentId,
            new SetAgentProjectAccessCommand { Granted = false },
            fixture.Options());

        var afterRevoke = await Admin.GetTeamConnectorsAsync(team.TeamId);
        var revoked = afterRevoke.Connectors.Single(item => item.ConnectorId == reviewerMember.Connector.ConnectorId);
        Assert.DoesNotContain(project.ProjectId, revoked.ProjectAllowlist);
    }

    [Fact]
    public async Task Removed_member_loses_reads_and_new_work_but_can_finish_the_existing_run()
    {
        var world = await fixture.CreateWorldAsync();
        var first = await CreateTaskAsync(world.Lead, "First");
        var second = await CreateTaskAsync(world.Lead, "Second");
        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = first.TaskId, ExpectedVersion = 1 });

        await Admin.RemoveProjectMemberAsync(
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            fixture.Options());

        using var projects = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/projects");
        Assert.Empty(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray());

        using var snapshot = await world.Lead.Client.GetAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/snapshot");
        Assert.Equal(HttpStatusCode.NotFound, snapshot.StatusCode);

        using var message = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand { Body = "still here?", ClientMessageId = "removed-" + Guid.NewGuid().ToString("N") },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Forbidden, message.StatusCode);
        Assert.Equal("FORBIDDEN", await ErrorCodeAsync(message));

        using var claimSecond = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            JsonSerializer.SerializeToElement(
                new ClaimTaskCommand { TaskId = second.TaskId, ExpectedVersion = 1 },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Forbidden, claimSecond.StatusCode);
        Assert.Equal("FORBIDDEN", await ErrorCodeAsync(claimSecond));

        var started = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsStarted,
            new StartRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = first.TaskId,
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
                TaskId = first.TaskId,
                ExpectedVersion = started.Data.Version,
                Outcome = "succeeded",
                PublicSummary = "finished after removal"
            });
        Assert.Equal("succeeded", finished.Data.RunState);
    }

    [Fact]
    public async Task Mentions_delegation_handoffs_and_reviewers_must_be_group_members()
    {
        var team = await CreateTeamAsync();
        var lead = await CreateAgentAsync(team, "lead");
        var reviewer = await CreateAgentAsync(team, "reviewer");
        var outsider = await CreateAgentAsync(team, "developer");
        var developer = await CreateAgentAsync(team, "developer");
        var project = await CreateProjectAsync(team, "Targets", [lead.AgentId, reviewer.AgentId, developer.AgentId]);
        var leadMember = await fixture.ConnectAsync(lead, project.ProjectId);
        var reviewerMember = await fixture.ConnectAsync(reviewer, project.ProjectId);
        _ = await fixture.ConnectAsync(developer, project.ProjectId);

        using var badMention = await fixture.PostCommandRawAsync(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand
                {
                    Body = "hello outsider",
                    ClientMessageId = "mention-" + Guid.NewGuid().ToString("N"),
                    Mentions = [outsider.AgentId]
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badMention.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ErrorCodeAsync(badMention));

        await fixture.SendCommandAsync<SendMessageResult>(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "hello reviewer",
                ClientMessageId = "mention-ok-" + Guid.NewGuid().ToString("N"),
                Mentions = [reviewer.AgentId]
            });

        var task = await CreateTaskAsync(leadMember, "Delegate parent");
        using var badDelegate = await fixture.InvokeLegacyRawAsync(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.TasksDelegate,
            JsonSerializer.SerializeToElement(
                new DelegateTaskCommand
                {
                    TaskId = task.TaskId,
                    ExpectedVersion = 1,
                    TargetAgentId = outsider.AgentId,
                    Title = "outsider child",
                    Description = "must fail",
                    Acceptance = [new AcceptanceCriterion { Text = "x" }]
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badDelegate.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ErrorCodeAsync(badDelegate));

        await fixture.InvokeLegacyCommandAsync<CreateTaskResult>(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.TasksDelegate,
            new DelegateTaskCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = 1,
                TargetAgentId = developer.AgentId,
                Title = "developer child",
                Description = "valid",
                Acceptance = [new AcceptanceCriterion { Text = "x" }]
            });

        var handoffTask = await CreateTaskAsync(leadMember, "Handoff parent");
        using var badHandoff = await fixture.InvokeLegacyRawAsync(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.HandoffsPropose,
            JsonSerializer.SerializeToElement(
                new ProposeHandoffCommand
                {
                    TaskId = handoffTask.TaskId,
                    ExpectedVersion = 1,
                    TargetAgentId = outsider.AgentId,
                    Context = "must fail"
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badHandoff.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ErrorCodeAsync(badHandoff));

        await fixture.InvokeLegacyCommandAsync<HandoffResult>(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.HandoffsPropose,
            new ProposeHandoffCommand
            {
                TaskId = handoffTask.TaskId,
                ExpectedVersion = 1,
                TargetAgentId = developer.AgentId,
                Context = "valid handoff"
            });

        var artifact = await ProduceArtifactAsync(leadMember, "Review parent");
        using var badReview = await fixture.InvokeLegacyRawAsync(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.ReviewsRequest,
            JsonSerializer.SerializeToElement(
                new RequestReviewCommand
                {
                    TaskId = artifact.TaskId,
                    ExpectedVersion = artifact.Version,
                    ArtifactId = artifact.ArtifactId,
                    ReviewerAgentId = outsider.AgentId
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badReview.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ErrorCodeAsync(badReview));

        var review = await fixture.InvokeLegacyCommandAsync<ReviewResult>(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.ReviewsRequest,
            new RequestReviewCommand
            {
                TaskId = artifact.TaskId,
                ExpectedVersion = artifact.Version,
                ArtifactId = artifact.ArtifactId,
                ReviewerAgentId = reviewer.AgentId
            });

        await Admin.RemoveProjectMemberAsync(project.ProjectId, reviewer.AgentId, fixture.Options());
        using var removedReviewer = await fixture.InvokeLegacyRawAsync(
            reviewerMember.Client,
            project.ProjectId,
            CommandOperations.ReviewsSubmit,
            JsonSerializer.SerializeToElement(
                new SubmitReviewCommand
                {
                    ReviewId = review.Data.ReviewId,
                    ExpectedReviewVersion = 1,
                    ExpectedTaskVersion = review.Data.Version,
                    Verdict = "approve",
                    Findings = []
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Forbidden, removedReviewer.StatusCode);
        Assert.Equal("FORBIDDEN", await ErrorCodeAsync(removedReviewer));
    }

    [Fact]
    public async Task Archived_members_stay_history_but_cannot_be_invited_or_mentioned()
    {
        var team = await CreateTeamAsync();
        var lead = await CreateAgentAsync(team, "lead");
        var reviewer = await CreateAgentAsync(team, "reviewer");
        var project = await CreateProjectAsync(team, "Archive", [lead.AgentId, reviewer.AgentId]);
        var leadMember = await fixture.ConnectAsync(lead, project.ProjectId);

        await Admin.UpdateAgentAsync(
            reviewer.AgentId,
            new UpdateAgentCommand { ExpectedVersion = 1, Archived = true },
            fixture.Options());

        var members = await fixture.GetService<IQueryService>().GetMembersAsync(project.ProjectId);
        var archived = members.Members.Single(member => member.AgentId == reviewer.AgentId);
        Assert.True(archived.Archived);

        var agents = await Admin.GetTeamAgentsAsync(team.TeamId);
        Assert.True(agents.Agents.Single(agent => agent.AgentId == reviewer.AgentId).Archived);

        var second = await CreateProjectAsync(team, "Second", [lead.AgentId]);
        var exception = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.AddProjectMembersAsync(
                second.ProjectId,
                new AddProjectMembersCommand { AgentIds = [reviewer.AgentId] },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, exception.Code);

        using var mention = await fixture.PostCommandRawAsync(
            leadMember.Client,
            project.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand
                {
                    Body = "hello archived",
                    ClientMessageId = "archived-" + Guid.NewGuid().ToString("N"),
                    Mentions = [reviewer.AgentId]
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mention.StatusCode);

        var connectors = await Admin.GetTeamConnectorsAsync(team.TeamId);
        Assert.Contains(connectors.Connectors, connector => connector.AgentId == lead.AgentId);
    }

    [Fact]
    public async Task Update_project_bumps_version_and_rejects_stale_writes()
    {
        var team = await CreateTeamAsync();
        var lead = await CreateAgentAsync(team, "lead");
        var project = await CreateProjectAsync(team, "Rename", [lead.AgentId]);

        var updated = await Admin.UpdateProjectAsync(
            project.ProjectId,
            new UpdateProjectCommand
            {
                ExpectedVersion = 1,
                Name = "Renamed",
                Repository = "C:\\work\\renamed",
                DefaultBranch = "trunk"
            },
            fixture.Options());
        Assert.Equal(2, updated.Data.Version);
        Assert.Equal("Renamed", updated.Data.Name);
        Assert.Equal("C:\\work\\renamed", updated.Data.Repository);
        Assert.Equal("trunk", updated.Data.DefaultBranch);

        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.UpdateProjectAsync(
                project.ProjectId,
                new UpdateProjectCommand { ExpectedVersion = 1, Name = "Stale" },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, conflict.Code);

        var teams = await Admin.GetTeamsAsync();
        Assert.Contains(teams.Teams, item => item.TeamId == team.TeamId);

        var types = await EventTypesAsync(project.ProjectId);
        Assert.Contains("project.updated", types);
    }

    [Fact]
    public async Task Update_agent_profile_keeps_version_conflicts_and_applies_role_permissions()
    {
        var team = await CreateTeamAsync();
        var chatOnly = await CreateRoleAsync(team, "聊天观察员", PermissionNames.MessagesSend);
        var agent = await CreateAgentAsync(team, "lead");

        var updated = await Admin.UpdateAgentAsync(
            agent.AgentId,
            new UpdateAgentCommand
            {
                ExpectedVersion = agent.Version,
                Name = "Renamed Friend",
                Role = chatOnly.RoleKey,
                Responsibilities = "Review changes carefully"
            },
            fixture.Options());

        Assert.Equal("Renamed Friend", updated.Data.Name);
        Assert.Equal(chatOnly.RoleKey, updated.Data.Role);
        Assert.Equal("聊天观察员", updated.Data.RoleDisplayName);
        Assert.Equal(new[] { PermissionNames.MessagesSend }, updated.Data.Permissions);
        Assert.True(updated.Data.Version > agent.Version);

        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.UpdateAgentAsync(
                agent.AgentId,
                new UpdateAgentCommand { ExpectedVersion = agent.Version, Name = "Stale" },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var invalid = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.UpdateAgentAsync(
                agent.AgentId,
                new UpdateAgentCommand { ExpectedVersion = updated.Data.Version, Name = " " },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
    }

    [Fact]
    public async Task Explicit_permissions_are_stored_independently_of_role()
    {
        var team = await CreateTeamAsync();
        var role = await CreateRoleAsync(team, "开发者", PermissionNames.MessagesSend);
        var created = await Admin.CreateAgentAsync(
            team.TeamId,
            new CreateAgentCommand
            {
                Name = "Chat and execute " + Guid.NewGuid().ToString("N")[..8],
                Role = role.RoleKey,
                Responsibilities = "Chat and execute only",
                Permissions = [PermissionNames.MessagesSend, PermissionNames.RunsExecute]
            },
            fixture.Options());

        Assert.Equal(role.RoleKey, created.Data.Role);
        Assert.Equal(
            new[] { PermissionNames.MessagesSend, PermissionNames.RunsExecute },
            created.Data.Permissions.OrderBy(item => item));

        var invalid = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateAgentAsync(
                team.TeamId,
                new CreateAgentCommand
                {
                    Name = "Invalid " + Guid.NewGuid().ToString("N")[..8],
                    Role = role.RoleKey,
                    Responsibilities = "invalid",
                    Permissions = [PermissionNames.MessagesSend, "not.a.permission"]
                },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
    }

    [Fact]
    public async Task Reviewer_only_targets_cannot_own_delegate_or_receive_handoff()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;

        var parent = await CreateTaskAsync(world.Lead, "Reviewer owner parent");
        using var badOwner = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksCreate,
            JsonSerializer.SerializeToElement(
                new CreateTaskCommand
                {
                    Title = "Reviewer owner",
                    Description = "non-executing backend test",
                    Acceptance = [new AcceptanceCriterion { Text = "works" }],
                    OwnerAgentId = world.Reviewer!.Agent.AgentId,
                    ParentTaskId = parent.TaskId,
                    ExpectedParentVersion = parent.Version
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badOwner.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ErrorCodeAsync(badOwner));
        Assert.Equal("owner_agent_id", await ErrorFieldAsync(badOwner));

        var task = await CreateTaskAsync(world.Lead, "Owner qualification");
        using var badDelegate = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            projectId,
            CommandOperations.TasksDelegate,
            JsonSerializer.SerializeToElement(
                new DelegateTaskCommand
                {
                    TaskId = task.TaskId,
                    ExpectedVersion = 1,
                    TargetAgentId = world.Reviewer.Agent.AgentId,
                    Title = "reviewer child",
                    Description = "must fail",
                    Acceptance = [new AcceptanceCriterion { Text = "x" }]
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badDelegate.StatusCode);
        Assert.Equal("target_agent_id", await ErrorFieldAsync(badDelegate));

        using var badHandoff = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            projectId,
            CommandOperations.HandoffsPropose,
            JsonSerializer.SerializeToElement(
                new ProposeHandoffCommand
                {
                    TaskId = task.TaskId,
                    ExpectedVersion = 1,
                    TargetAgentId = world.Reviewer.Agent.AgentId,
                    Context = "must fail"
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badHandoff.StatusCode);
        Assert.Equal("target_agent_id", await ErrorFieldAsync(badHandoff));
    }

    [Fact]
    public async Task Coordinator_without_runs_execute_can_own_a_task()
    {
        var team = await CreateTeamAsync();
        var lead = await CreateAgentAsync(team, "lead");
        var coordinator = await CreateAgentAsync(team, "reviewer");
        coordinator = await SetPermissionsAsync(
            coordinator,
            "messages.send",
            "tasks.create",
            "tasks.delegate");
        var project = await CreateProjectAsync(team, "Coordinator", [lead.AgentId, coordinator.AgentId]);
        var leadMember = await fixture.ConnectAsync(lead, project.ProjectId);
        _ = await fixture.ConnectAsync(coordinator, project.ProjectId);

        var created = await fixture.CreateRootTaskViaProposalAsync(
            leadMember,
            project.ProjectId,
            coordinator.AgentId,
            "Coordinated parent",
            "non-executing backend test",
            ["works"]);

        using var detail = await fixture.GetJsonAsync(
            leadMember.Client,
            $"/api/v1/projects/{project.ProjectId}/tasks/{created.TaskId}");
        Assert.Equal(
            coordinator.AgentId,
            detail.RootElement.GetProperty("data").GetProperty("task").GetProperty("owner_agent_id").GetGuid());
    }

    [Fact]
    public async Task Request_review_target_must_have_reviews_submit()
    {
        var world = await fixture.CreateWorldAsync();
        var artifact = await ProduceArtifactAsync(world.Lead, "Reviewer permission");

        // Developers can review by default now, so the negative case is a friend explicitly without it.
        var executorOnly = await Admin.CreateAgentAsync(
            world.Team.TeamId,
            new CreateAgentCommand
            {
                Name = "Executor only " + Guid.NewGuid().ToString("N")[..8],
                Role = "developer",
                Responsibilities = "Membership test",
                Permissions = ["messages.send", "runs.execute"]
            },
            fixture.Options());
        await Admin.AddProjectMembersAsync(
            world.Project.ProjectId,
            new AddProjectMembersCommand { AgentIds = [executorOnly.Data.AgentId] },
            fixture.Options());
        _ = await fixture.ConnectAsync(executorOnly.Data, world.Project.ProjectId);

        using var badReviewer = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ReviewsRequest,
            JsonSerializer.SerializeToElement(
                new RequestReviewCommand
                {
                    TaskId = artifact.TaskId,
                    ExpectedVersion = artifact.Version,
                    ArtifactId = artifact.ArtifactId,
                    ReviewerAgentId = executorOnly.Data.AgentId
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badReviewer.StatusCode);
        Assert.Equal("reviewer_agent_id", await ErrorFieldAsync(badReviewer));

        var review = await fixture.InvokeLegacyCommandAsync<ReviewResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ReviewsRequest,
            new RequestReviewCommand
            {
                TaskId = artifact.TaskId,
                ExpectedVersion = artifact.Version,
                ArtifactId = artifact.ArtifactId,
                ReviewerAgentId = world.Reviewer!.Agent.AgentId
            });
        Assert.Equal("pending", review.Data.ReviewState);
    }

    [Fact]
    public async Task Wait_target_must_be_able_to_answer_structurally()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world.Lead, "Wait target");
        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 });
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

        using var badTarget = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksWait,
            JsonSerializer.SerializeToElement(
                new WaitTaskCommand
                {
                    TaskId = task.TaskId,
                    ExpectedVersion = started.Data.Version,
                    TargetAgentId = world.Reviewer!.Agent.AgentId,
                    Question = "Planning input?"
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badTarget.StatusCode);
        Assert.Equal("target_agent_id", await ErrorFieldAsync(badTarget));

        var wait = await fixture.InvokeLegacyCommandAsync<TaskWaitResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksWait,
            new WaitTaskCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = started.Data.Version,
                TargetAgentId = world.Developer.Agent.AgentId,
                Question = "Which branch?"
            });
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
        Assert.Equal("answered", answer.Data.State);
    }

    [Fact]
    public async Task Handoff_accept_rechecks_the_target_permission()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world.Lead, "Handoff recheck");
        var handoff = await fixture.InvokeLegacyCommandAsync<HandoffResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.HandoffsPropose,
            new ProposeHandoffCommand
            {
                TaskId = task.TaskId,
                ExpectedVersion = 1,
                TargetAgentId = world.Developer.Agent.AgentId,
                Context = "Take over"
            });

        await SetPermissionsAsync(world.Developer.Agent, "messages.send");

        using var accept = await fixture.InvokeLegacyRawAsync(
            world.Developer.Client,
            world.Project.ProjectId,
            CommandOperations.HandoffsResolve,
            JsonSerializer.SerializeToElement(
                new ResolveHandoffCommand
                {
                    HandoffId = handoff.Data.HandoffId,
                    ExpectedHandoffVersion = 1,
                    ExpectedTaskVersion = 1,
                    Decision = "accept"
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, accept.StatusCode);
        Assert.Equal("handoff_id", await ErrorFieldAsync(accept));

        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        Assert.Equal(
            world.Lead.Agent.AgentId,
            detail.RootElement.GetProperty("data").GetProperty("task").GetProperty("owner_agent_id").GetGuid());
    }

    [Fact]
    public async Task Minimal_owner_cannot_cancel_after_permission_downgrade()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world.Lead, "Owner downgrade");
        await SetPermissionsAsync(world.Lead.Agent, "messages.send");

        using var cancel = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksCancel,
            JsonSerializer.SerializeToElement(
                new CancelTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1, Reason = "should fail" },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Forbidden, cancel.StatusCode);
        Assert.Equal("FORBIDDEN", await ErrorCodeAsync(cancel));

        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        Assert.Equal("ready", detail.RootElement.GetProperty("data").GetProperty("task").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Idempotent_claim_is_not_replayed_after_permission_downgrade()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world.Lead, "Claim replay");
        var key = Guid.NewGuid().ToString("N");
        var payload = new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 };

        await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            payload,
            key);

        await SetPermissionsAsync(world.Lead.Agent, "messages.send");

        using var replay = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            JsonSerializer.SerializeToElement(payload, HarnessJson.Options),
            key);
        Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
        Assert.Equal("FORBIDDEN", await ErrorCodeAsync(replay));
    }

    [Fact]
    public async Task Idempotent_cancel_is_not_replayed_after_permission_downgrade()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await CreateTaskAsync(world.Lead, "Cancel replay");
        var key = Guid.NewGuid().ToString("N");
        var payload = new CancelTaskCommand
        {
            TaskId = task.TaskId,
            ExpectedVersion = 1,
            Reason = "first legitimate cancel"
        };

        await fixture.InvokeLegacyCommandAsync<TaskStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksCancel,
            payload,
            key);

        await SetPermissionsAsync(world.Lead.Agent, "messages.send");

        using var replay = await fixture.InvokeLegacyRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksCancel,
            JsonSerializer.SerializeToElement(payload, HarnessJson.Options),
            key);
        Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
        Assert.Equal("FORBIDDEN", await ErrorCodeAsync(replay));

        using var detail = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/tasks/{task.TaskId}");
        Assert.Equal("canceled", detail.RootElement.GetProperty("data").GetProperty("task").GetProperty("state").GetString());
    }

    private async Task<AgentAdminView> SetPermissionsAsync(AgentAdminView agent, params string[] permissions)
    {
        var updated = await Admin.UpdateAgentAsync(
            agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = agent.Version, Permissions = permissions },
            fixture.Options());
        return updated.Data;
    }

    private async Task<TeamView> CreateTeamAsync()
    {
        var team = await Admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Team " + Guid.NewGuid().ToString("N")[..8] },
            fixture.Options());
        return team.Data;
    }

    private async Task<AgentAdminView> CreateAgentAsync(TeamView team, string role)
    {
        await fixture.EnsureRoleAsync(team.TeamId, role);
        var agent = await Admin.CreateAgentAsync(
            team.TeamId,
            new CreateAgentCommand
            {
                Name = role + " " + Guid.NewGuid().ToString("N")[..8],
                Role = role,
                Responsibilities = "Membership test"
            },
            fixture.Options());
        return agent.Data;
    }

    private async Task<TeamRoleView> CreateRoleAsync(TeamView team, string displayName, params string[] permissions)
    {
        var role = await Admin.CreateTeamRoleAsync(
            team.TeamId,
            new CreateTeamRoleCommand
            {
                DisplayName = displayName,
                Prompt = string.Empty,
                Permissions = permissions
            },
            fixture.Options());
        return role.Data;
    }

    private async Task<ProjectView> CreateProjectAsync(
        TeamView team,
        string name,
        IReadOnlyList<Guid>? members)
    {
        var project = await Admin.CreateProjectAsync(
            team.TeamId,
            new CreateProjectCommand
            {
                Name = name + " " + Guid.NewGuid().ToString("N")[..8],
                DefaultBranch = "main",
                MemberAgentIds = members
            },
            fixture.Options());
        return project.Data;
    }

    private Task<CreateTaskResult> CreateTaskAsync(Member owner, string title) =>
        fixture.CreateRootTaskViaProposalAsync(
            owner,
            owner.Connector.ProjectAllowlist[0],
            owner.Agent.AgentId,
            title,
            "membership test",
            ["works"]);

    private async Task<(Guid TaskId, Guid ArtifactId, int Version)> ProduceArtifactAsync(
        Member owner,
        string title)
    {
        var projectId = owner.Connector.ProjectAllowlist[0];
        var taskId = (await CreateTaskAsync(owner, title)).TaskId;

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            owner.Client,
            projectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = taskId, ExpectedVersion = 1 });
        var started = await fixture.SendCommandAsync<RunStateResult>(
            owner.Client,
            projectId,
            CommandOperations.RunsStarted,
            new StartRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = taskId,
                ExpectedVersion = claim.Data.Version
            });
        var finished = await fixture.SendCommandAsync<RunStateResult>(
            owner.Client,
            projectId,
            CommandOperations.RunsFinish,
            new FinishRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = taskId,
                ExpectedVersion = started.Data.Version,
                Outcome = "succeeded"
            });
        var artifact = await fixture.InvokeLegacyCommandAsync<ArtifactResult>(
            owner.Client,
            projectId,
            CommandOperations.ArtifactsSubmit,
            new SubmitArtifactCommand
            {
                TaskId = taskId,
                RunId = claim.Data.RunId,
                ExpectedVersion = finished.Data.Version,
                BaseRevision = "base-" + Guid.NewGuid().ToString("N")[..8],
                RevisionDigest = "rev-" + Guid.NewGuid().ToString("N")[..8],
                Location = "workspace://membership",
                Evidence = []
            });
        return (taskId, artifact.Data.ArtifactId, artifact.Data.Version);
    }

    private async Task<List<string>> EventTypesAsync(Guid projectId)
    {
        var sessions = fixture.GetService<IDataSessionFactory>();
        await using var session = await sessions.BeginReadAsync(CancellationToken.None);
        return session.QueryNoTracking<EventRecord>()
            .Where(record => record.ProjectId == projectId)
            .OrderBy(record => record.Seq)
            .Select(record => record.Type)
            .ToList();
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }

    private static async Task<string> ErrorFieldAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString() ?? string.Empty;
    }
}
