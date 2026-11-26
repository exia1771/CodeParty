using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class DirectConversationTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public DirectConversationTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    private ICommandService Commands => fixture.GetService<ICommandService>();

    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Opening_a_direct_conversation_reuses_one_session_and_grants_only_the_selected_connector()
    {
        var world = await fixture.CreateWorldAsync();
        var secondConnector = await CreateConnectorAsync(world.Lead.Agent.AgentId);
        using var secondClient = fixture.CreateClient(await IssueTokenAsync(secondConnector));
        var direct = await OpenDirectAsync(world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId);

        Assert.Equal(ConversationKinds.Direct, direct.ConversationKind);
        Assert.Equal(world.Lead.Agent.AgentId, direct.DirectAgentId);
        Assert.Equal(world.Lead.Agent.Name, direct.Name);
        Assert.Null(direct.Repository);
        Assert.Null(direct.DefaultBranch);

        // Opening again without a connector reuses the same record and does not grant another end.
        var reopened = await OpenDirectAsync(world.Lead.Agent.AgentId);
        Assert.Equal(direct.ProjectId, reopened.ProjectId);

        var connectors = (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors;
        Assert.Contains(direct.ProjectId, connectors.Single(item => item.ConnectorId == world.Lead.Connector.ConnectorId).ProjectAllowlist);
        Assert.DoesNotContain(direct.ProjectId, connectors.Single(item => item.ConnectorId == secondConnector.ConnectorId).ProjectAllowlist);

        using var selectedProjects = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/projects");
        Assert.Contains(
            selectedProjects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray(),
            item => item.GetProperty("project_id").GetGuid() == direct.ProjectId
                 && item.GetProperty("conversation_kind").GetString() == ConversationKinds.Direct
                 && item.GetProperty("direct_agent_id").GetGuid() == world.Lead.Agent.AgentId);

        // Another connector of the same friend, another group member and an unrelated project
        // remain outside this conversation.
        using var hidden = await secondClient.GetAsync($"/api/v1/projects/{direct.ProjectId}/snapshot");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var otherMember = await world.Developer.Client.GetAsync($"/api/v1/projects/{direct.ProjectId}/snapshot");
        Assert.Equal(HttpStatusCode.NotFound, otherMember.StatusCode);
        using var otherMessages = await world.Developer.Client.GetAsync($"/api/v1/projects/{direct.ProjectId}/messages");
        Assert.Equal(HttpStatusCode.NotFound, otherMessages.StatusCode);

        // The explicit connector is the selected routing end for the fixed friend.
        var members = await Queries.GetMembersAsync(direct.ProjectId);
        var member = Assert.Single(members.Members);
        Assert.Equal(world.Lead.Agent.AgentId, member.AgentId);
        Assert.Equal(world.Lead.Connector.ConnectorId, member.ParticipationConnectorId);
        Assert.NotEqual(Guid.Empty, member.MembershipId);
    }

    [Fact]
    public async Task Concurrent_and_repeated_opens_do_not_create_a_second_direct_conversation()
    {
        var world = await fixture.CreateWorldAsync();
        var first = Admin.OpenDirectConversationAsync(
            world.Lead.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Lead.Connector.ConnectorId },
            fixture.Options());
        var second = Admin.OpenDirectConversationAsync(
            world.Lead.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Lead.Connector.ConnectorId },
            fixture.Options());

        var projects = await Task.WhenAll(first, second);
        Assert.Equal(projects[0].Data.ProjectId, projects[1].Data.ProjectId);
        var all = (await Queries.GetProjectsAsync()).Projects
            .Where(project => project.DirectAgentId == world.Lead.Agent.AgentId)
            .ToArray();
        Assert.Single(all);
    }

    [Fact]
    public async Task A_revoked_participation_end_can_be_replaced_explicitly()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await OpenDirectAsync(world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId);
        var replacement = await CreateConnectorAsync(world.Lead.Agent.AgentId);

        await Admin.RevokeConnectorAsync(world.Lead.Connector.ConnectorId, fixture.Options());

        var switched = await OpenDirectAsync(world.Lead.Agent.AgentId, replacement.ConnectorId);
        Assert.Equal(direct.ProjectId, switched.ProjectId);
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        Assert.Equal(replacement.ConnectorId, member.ParticipationConnectorId);
        var connectors = (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors;
        Assert.Contains(direct.ProjectId, connectors.Single(item => item.ConnectorId == replacement.ConnectorId).ProjectAllowlist);
    }

    [Fact]
    public async Task Opening_without_a_connector_keeps_history_but_grants_no_new_end()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await OpenDirectAsync(world.Lead.Agent.AgentId);

        using var beforeGrant = await world.Lead.Client.GetAsync($"/api/v1/projects/{direct.ProjectId}/snapshot");
        Assert.Equal(HttpStatusCode.NotFound, beforeGrant.StatusCode);

        var granted = await OpenDirectAsync(world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId);
        Assert.Equal(direct.ProjectId, granted.ProjectId);
        using var afterGrant = await world.Lead.Client.GetAsync($"/api/v1/projects/{direct.ProjectId}/snapshot");
        Assert.Equal(HttpStatusCode.OK, afterGrant.StatusCode);
    }

    [Fact]
    public async Task Direct_messages_post_a_directed_inbox_entry_and_never_create_tasks()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await OpenDirectAsync(world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId);
        var membershipId = await MembershipIdAsync(direct.ProjectId, world.Lead.Agent.AgentId);

        var sent = await SendAsUserAsync(direct.ProjectId, "私聊里的一句话");
        var directEvent = await InboxEventAsync(world.Lead.Client, direct.ProjectId, sent.Data.MessageId);
        Assert.NotNull(directEvent);
        Assert.Equal("message.created", directEvent.Value.GetProperty("event_type").GetString());

        var reply = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            direct.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "好友的回复",
                ClientMessageId = "direct-reply-" + Guid.NewGuid().ToString("N"),
                MembershipId = membershipId
            });
        Assert.NotEqual(Guid.Empty, reply.Data.MessageId);

        var tasks = await Queries.GetTasksAsync(direct.ProjectId, null, null);
        Assert.Empty(tasks.Items);

        using var createTask = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            direct.ProjectId,
            CommandOperations.TasksCreate,
            JsonSerializer.SerializeToElement(
                new CreateTaskCommand
                {
                    Title = "not here",
                    Description = "direct conversations have no tasks",
                    Acceptance = [new AcceptanceCriterion { Text = "none" }]
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, createTask.StatusCode);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, await ErrorCodeAsync(createTask));

        using var taskMessage = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            direct.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand
                {
                    Body = "task link",
                    ClientMessageId = "direct-task-link-" + Guid.NewGuid().ToString("N"),
                    TaskId = Guid.NewGuid(),
                    MembershipId = membershipId
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, taskMessage.StatusCode);
        Assert.Equal(BusinessErrorCodes.ValidationError, await ErrorCodeAsync(taskMessage));
    }

    [Fact]
    public async Task Group_messages_are_not_broadcast_but_mentions_and_replies_are_directed()
    {
        var world = await fixture.CreateWorldAsync();
        var groupId = world.Project.ProjectId;

        var plain = await SendAsUserAsync(groupId, "普通群聊");
        Assert.Null(await InboxEventAsync(world.Lead.Client, groupId, plain.Data.MessageId));

        var mentioned = await SendAsUserAsync(groupId, "请看一下", mentions: [world.Lead.Agent.AgentId]);
        Assert.NotNull(await InboxEventAsync(world.Lead.Client, groupId, mentioned.Data.MessageId));

        var root = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            groupId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "好友的根消息",
                ClientMessageId = "group-root-" + Guid.NewGuid().ToString("N")
            });

        var replyToFriend = await SendAsUserAsync(groupId, "回复好友", replyTo: root.Data.MessageId);
        var replyEvent = await InboxEventAsync(world.Lead.Client, groupId, replyToFriend.Data.MessageId);
        Assert.NotNull(replyEvent);
        using var replyPayload = JsonDocument.Parse(replyEvent.Value.GetProperty("payload").GetString()!);
        Assert.Equal(root.Data.MessageId, replyPayload.RootElement.GetProperty("reply_to_message_id").GetGuid());

        using var messages = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{groupId}/messages?thread_id={root.Data.MessageId}");
        var storedReply = messages.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("message_id").GetGuid() == replyToFriend.Data.MessageId);
        Assert.Equal(root.Data.MessageId, storedReply.GetProperty("reply_to_message_id").GetGuid());

        // Replying to a reply must route to the actual author, not only the thread root author.
        var nested = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            groupId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "回复的回复",
                ClientMessageId = "group-nested-" + Guid.NewGuid().ToString("N"),
                ParentMessageId = replyToFriend.Data.MessageId
            });
        var replyToNested = await SendAsUserAsync(groupId, "继续", replyTo: nested.Data.MessageId);
        Assert.NotNull(await InboxEventAsync(world.Lead.Client, groupId, replyToNested.Data.MessageId));

        // The user replying to their own root continues with the latest other voice.
        var userRoot = await SendAsUserAsync(groupId, "我发起的话题");
        await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            groupId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "好友接话",
                ClientMessageId = "group-follow-" + Guid.NewGuid().ToString("N"),
                ParentMessageId = userRoot.Data.MessageId
            });
        var selfReply = await SendAsUserAsync(groupId, "我续接自己的话题", replyTo: userRoot.Data.MessageId);
        Assert.NotNull(await InboxEventAsync(world.Lead.Client, groupId, selfReply.Data.MessageId));

        // Mention + reply to the same friend produces one inbox fact for the event.
        var both = await SendAsUserAsync(
            groupId,
            "回复并提及",
            replyTo: root.Data.MessageId,
            mentions: [world.Lead.Agent.AgentId]);
        var bothEvents = await InboxEventsAsync(world.Lead.Client, groupId, both.Data.MessageId);
        Assert.Single(bothEvents);
    }

    [Fact]
    public async Task Retrying_the_same_client_message_id_does_not_duplicate_the_message_or_inbox()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await OpenDirectAsync(world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId);
        var clientMessageId = "direct-retry-" + Guid.NewGuid().ToString("N");
        var command = new SendMessageCommand
        {
            Body = "重试也不重复",
            ClientMessageId = clientMessageId
        };

        var first = await Commands.SendMessageAsync(direct.ProjectId, command, fixture.Options());
        var second = await Commands.SendMessageAsync(direct.ProjectId, command, fixture.Options());

        Assert.Equal(first.Data.MessageId, second.Data.MessageId);
        var events = await InboxEventsAsync(world.Lead.Client, direct.ProjectId, first.Data.MessageId);
        Assert.Single(events);
    }

    [Fact]
    public async Task Group_only_administration_is_rejected_on_a_direct_conversation()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await OpenDirectAsync(world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId);

        await AssertInvalidTransitionAsync(() => Admin.AddProjectMembersAsync(
            direct.ProjectId,
            new AddProjectMembersCommand { AgentIds = [world.Developer.Agent.AgentId] },
            fixture.Options()));

        await AssertInvalidTransitionAsync(() => Admin.InviteProjectMembersAsync(
            direct.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection
                {
                    AgentId = world.Developer.Agent.AgentId,
                    ConnectorId = world.Developer.Connector.ConnectorId
                }]
            },
            fixture.Options()));

        await AssertInvalidTransitionAsync(() => Admin.RemoveProjectMemberAsync(
            direct.ProjectId,
            world.Lead.Agent.AgentId,
            fixture.Options()));

        await AssertInvalidTransitionAsync(() => Admin.UpdateProjectAsync(
            direct.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = direct.Version, Name = "改成群" },
            fixture.Options()));

        await AssertInvalidTransitionAsync(() => Admin.SetDispatchPausedAsync(
            direct.ProjectId,
            new SetDispatchPausedCommand { ExpectedVersion = direct.Version, Paused = true },
            fixture.Options()));

        await AssertInvalidTransitionAsync(() => Admin.SetAgentProjectAccessAsync(
            direct.ProjectId,
            world.Lead.Agent.AgentId,
            new SetAgentProjectAccessCommand { Granted = true },
            fixture.Options()));

        // Still fixed: one friend, same kind and name.
        var members = await Queries.GetMembersAsync(direct.ProjectId);
        Assert.Single(members.Members);
        Assert.Equal(world.Lead.Agent.AgentId, members.Members[0].AgentId);
        var projects = await Queries.GetProjectsAsync();
        var current = projects.Projects.Single(project => project.ProjectId == direct.ProjectId);
        Assert.Equal(ConversationKinds.Direct, current.ConversationKind);
        Assert.Equal(world.Lead.Agent.Name, current.Name);
    }

    [Fact]
    public async Task Direct_open_validates_the_agent_and_connector_and_conflicts_on_a_different_end()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await OpenDirectAsync(world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId);
        var otherConnector = await CreateConnectorAsync(world.Lead.Agent.AgentId);

        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.OpenDirectConversationAsync(
                world.Lead.Agent.AgentId,
                new OpenDirectConversationCommand { ConnectorId = otherConnector.ConnectorId },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationConflict, conflict.Code);

        var notOwned = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.OpenDirectConversationAsync(
                world.Lead.Agent.AgentId,
                new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, notOwned.Code);
        Assert.Equal("connector_id", (string?)notOwned.Details!["field"]);

        var archived = (await Admin.UpdateAgentAsync(
            world.Developer.Agent.AgentId,
            new UpdateAgentCommand
            {
                ExpectedVersion = world.Developer.Agent.Version,
                Archived = true
            },
            fixture.Options())).Data;
        Assert.True(archived.Archived);
        var archivedOpen = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.OpenDirectConversationAsync(
                world.Developer.Agent.AgentId,
                new OpenDirectConversationCommand(),
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, archivedOpen.Code);
        Assert.Equal("agent_id", (string?)archivedOpen.Details!["field"]);
    }

    [Fact]
    public async Task Participation_context_does_not_leak_reviews_from_another_project()
    {
        var world = await fixture.CreateWorldAsync();
        await CreatePendingReviewAsync(world);

        // A second project with the same reviewer and a selected participation connector.
        var second = (await Admin.CreateProjectAsync(
            world.Team.TeamId,
            new CreateProjectCommand
            {
                Name = "Second group " + Guid.NewGuid().ToString("N")[..6],
                DefaultBranch = "main",
                MemberAgentIds = [world.Lead.Agent.AgentId, world.Reviewer!.Agent.AgentId]
            },
            fixture.Options())).Data;
        var reviewerConnector = await CreateConnectorAsync(world.Reviewer.Agent.AgentId);
        var invitation = await Admin.InviteProjectMembersAsync(
            second.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection
                {
                    AgentId = world.Reviewer.Agent.AgentId,
                    ConnectorId = reviewerConnector.ConnectorId
                }]
            },
            fixture.Options());
        var membershipId = invitation.Data.Members
            .Single(member => member.AgentId == world.Reviewer.Agent.AgentId)
            .MembershipId;
        var reviewerToken = await IssueTokenAsync(reviewerConnector);
        using var reviewerClient = fixture.CreateClient(reviewerToken);

        using var context = await fixture.GetJsonAsync(
            reviewerClient,
            $"/api/v1/projects/{second.ProjectId}/participation/context?membership_id={membershipId}");
        var data = context.RootElement.GetProperty("data");
        Assert.Empty(data.GetProperty("reviews").EnumerateArray());
        Assert.Empty(data.GetProperty("tasks").EnumerateArray());
    }

    private async Task<ProjectView> OpenDirectAsync(Guid agentId, Guid? connectorId = null)
    {
        var result = await Admin.OpenDirectConversationAsync(
            agentId,
            new OpenDirectConversationCommand { ConnectorId = connectorId },
            fixture.Options());
        return result.Data;
    }

    private async Task<Guid> MembershipIdAsync(Guid projectId, Guid agentId)
    {
        var members = await Queries.GetMembersAsync(projectId);
        return members.Members.Single(member => member.AgentId == agentId).MembershipId;
    }

    private async Task<CommandResult<SendMessageResult>> SendAsUserAsync(
        Guid projectId,
        string body,
        Guid? replyTo = null,
        IReadOnlyList<Guid>? mentions = null)
    {
        return await Commands.SendMessageAsync(
            projectId,
            new SendMessageCommand
            {
                Body = body,
                ClientMessageId = "user-" + Guid.NewGuid().ToString("N"),
                ParentMessageId = replyTo,
                Mentions = mentions
            },
            fixture.Options());
    }

    private async Task<JsonElement?> InboxEventAsync(HttpClient client, Guid projectId, Guid messageId)
    {
        using var inbox = await fixture.GetJsonAsync(client, $"/api/v1/projects/{projectId}/inbox?after=0");
        foreach (var item in inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("event_type").GetString() == "message.created" &&
                item.GetProperty("entity_id").GetGuid() == messageId)
            {
                return item.Clone();
            }
        }

        return null;
    }

    private async Task<List<JsonElement>> InboxEventsAsync(HttpClient client, Guid projectId, Guid messageId)
    {
        using var inbox = await fixture.GetJsonAsync(client, $"/api/v1/projects/{projectId}/inbox?after=0");
        return inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("event_type").GetString() == "message.created" &&
                           item.GetProperty("entity_id").GetGuid() == messageId)
            .Select(item => item.Clone())
            .ToList();
    }

    private async Task<ConnectorView> CreateConnectorAsync(Guid agentId)
    {
        var result = await Admin.CreateConnectorAsync(
            agentId,
            new CreateConnectorCommand
            {
                EntryType = "test",
                Capabilities = ["http"],
                ProjectAllowlist = [],
                HarnessName = "direct-test",
                HarnessVersion = "1.0"
            },
            fixture.Options());
        return result.Data;
    }

    private async Task<string> IssueTokenAsync(ConnectorView connector)
    {
        var token = await Admin.IssueAccessTokenAsync(
            connector.ConnectorId,
            new IssueAccessTokenCommand(),
            fixture.Options());
        return token.Data.Token ?? throw new InvalidOperationException("Token was not returned.");
    }

    private async Task CreatePendingReviewAsync(World world)
    {
        var task = await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            "Review context task " + Guid.NewGuid().ToString("N")[..6],
            "for context scoping",
            ["done"]);

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 });

        var start = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsStarted,
            new StartRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = task.TaskId,
                ExpectedVersion = claim.Data.Version
            });

        var finish = await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsFinish,
            new FinishRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = task.TaskId,
                ExpectedVersion = start.Data.Version,
                Outcome = "succeeded",
                PublicSummary = "context scoping"
            });

        var artifact = await fixture.InvokeLegacyCommandAsync<ArtifactResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.ArtifactsSubmit,
            new SubmitArtifactCommand
            {
                TaskId = task.TaskId,
                RunId = claim.Data.RunId,
                ExpectedVersion = finish.Data.Version,
                BaseRevision = "base-" + Guid.NewGuid().ToString("N")[..6],
                RevisionDigest = "rev-" + Guid.NewGuid().ToString("N")[..6],
                Location = "workspace://context",
                Evidence = []
            });

        _ = await fixture.InvokeLegacyCommandAsync<ReviewResult>(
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
    }

    private static async Task AssertInvalidTransitionAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
        Assert.Equal(BusinessErrorCodes.InvalidTransition, error.Code);
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
