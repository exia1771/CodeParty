using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class QueryTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public QueryTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Projects_and_members_are_scoped_to_the_connector_allowlist()
    {
        var world = await fixture.CreateWorldAsync();

        using var projects = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/projects");
        var projectItems = projects.RootElement.GetProperty("data").GetProperty("projects");
        Assert.Single(projectItems.EnumerateArray());
        Assert.Equal(
            world.Project.ProjectId,
            projectItems[0].GetProperty("project_id").GetGuid());

        using var members = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/members");
        var memberItems = members.RootElement.GetProperty("data").GetProperty("members");
        Assert.Equal(3, memberItems.GetArrayLength());
        Assert.Contains(
            memberItems.EnumerateArray(),
            item => item.GetProperty("agent_id").GetGuid() == world.Reviewer!.Agent.AgentId);
    }

    [Fact]
    public async Task Replies_are_single_level_and_grouped_under_the_original_thread()
    {
        var world = await fixture.CreateWorldAsync();

        var root = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "Root",
                ClientMessageId = "root-" + Guid.NewGuid().ToString("N")
            });

        var reply = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "Reply",
                ClientMessageId = "reply-" + Guid.NewGuid().ToString("N"),
                ParentMessageId = root.Data.MessageId
            });

        var nested = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "Reply to reply",
                ClientMessageId = "nested-" + Guid.NewGuid().ToString("N"),
                ParentMessageId = reply.Data.MessageId
            });

        Assert.Equal(root.Data.MessageId, reply.Data.ThreadId);
        Assert.Equal(root.Data.MessageId, nested.Data.ThreadId);

        using var thread = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/messages?thread_id={root.Data.MessageId}");
        var threadItems = thread.RootElement.GetProperty("data").GetProperty("items");
        Assert.Equal(3, threadItems.GetArrayLength());

        using var topLevel = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/messages");
        var topLevelItems = topLevel.RootElement.GetProperty("data").GetProperty("items");
        Assert.Single(topLevelItems.EnumerateArray());
        var rootItem = topLevelItems[0];
        Assert.Equal(2, rootItem.GetProperty("reply_count").GetInt32());
        Assert.Equal(nested.Data.CreatedAt, rootItem.GetProperty("last_reply_at").GetDateTimeOffset());

        // The thread root keeps its count inside the thread; the replies report none of their own.
        var threadRoot = threadItems.EnumerateArray()
            .Single(item => item.GetProperty("message_id").GetGuid() == root.Data.MessageId);
        Assert.Equal(2, threadRoot.GetProperty("reply_count").GetInt32());
        Assert.All(
            threadItems.EnumerateArray().Where(item => item.GetProperty("parent_message_id").ValueKind != JsonValueKind.Null),
            item => Assert.Equal(0, item.GetProperty("reply_count").GetInt32()));

        using var snapshot = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/snapshot");
        var recent = snapshot.RootElement.GetProperty("data").GetProperty("recent_messages")[0];
        Assert.Equal(2, recent.GetProperty("reply_count").GetInt32());
    }

    [Fact]
    public async Task Mention_creates_an_inbox_entry_that_can_be_acknowledged()
    {
        var world = await fixture.CreateWorldAsync();

        await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "Reviewer please look",
                ClientMessageId = "mention-" + Guid.NewGuid().ToString("N"),
                Mentions = new[] { world.Reviewer!.Agent.AgentId }
            });

        using var inbox = await fixture.GetJsonAsync(
            world.Reviewer.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/inbox?after=0");
        var items = inbox.RootElement.GetProperty("data").GetProperty("items");
        Assert.True(items.GetArrayLength() >= 1);

        var target = items.EnumerateArray()
            .First(item => item.GetProperty("event_type").GetString() == "message.created");
        var eventSeq = target.GetProperty("event_seq").GetInt64();
        Assert.True(target.GetProperty("acknowledged_at").ValueKind == JsonValueKind.Null);

        var ack = await fixture.SendCommandAsync<InboxAckResult>(
            world.Reviewer.Client,
            world.Project.ProjectId,
            CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = eventSeq });

        Assert.True(ack.Data.AcknowledgedCount >= 1);

        using var afterAck = await fixture.GetJsonAsync(
            world.Reviewer.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/inbox?after=0");
        var acknowledged = afterAck.RootElement.GetProperty("data").GetProperty("items")
            .EnumerateArray()
            .First(item => item.GetProperty("event_seq").GetInt64() == eventSeq);
        Assert.True(acknowledged.GetProperty("acknowledged_at").ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task Message_pagination_uses_a_stable_cursor_without_duplicates()
    {
        var world = await fixture.CreateWorldAsync();
        var sent = new List<Guid>();

        for (var index = 0; index < 55; index++)
        {
            var message = await fixture.SendCommandAsync<SendMessageResult>(
                world.Lead.Client,
                world.Project.ProjectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    Body = $"Message {index}",
                    ClientMessageId = $"page-{index}-{Guid.NewGuid():N}"
                });

            sent.Add(message.Data.MessageId);
        }

        using var firstPage = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/messages");
        var firstItems = firstPage.RootElement.GetProperty("data").GetProperty("items");
        var nextCursor = firstPage.RootElement.GetProperty("data").GetProperty("next_cursor").GetString();

        Assert.Equal(50, firstItems.GetArrayLength());
        Assert.False(string.IsNullOrEmpty(nextCursor));

        using var secondPage = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/messages?before={Uri.EscapeDataString(nextCursor!)}");
        var secondItems = secondPage.RootElement.GetProperty("data").GetProperty("items");
        Assert.Equal(5, secondItems.GetArrayLength());
        Assert.True(secondPage.RootElement.GetProperty("data").GetProperty("next_cursor").ValueKind == JsonValueKind.Null);

        var returned = firstItems.EnumerateArray()
            .Concat(secondItems.EnumerateArray())
            .Select(item => item.GetProperty("message_id").GetGuid())
            .ToArray();

        Assert.Equal(55, returned.Length);
        Assert.Equal(55, returned.Distinct().Count());
        Assert.Equal(sent.OrderBy(id => id), returned.OrderBy(id => id));
    }

    [Fact]
    public async Task Members_and_team_agents_report_live_connectors_and_their_latest_sighting()
    {
        var world = await fixture.CreateWorldAsync();
        var admin = fixture.GetService<IAdminService>();
        var projectId = world.Project.ProjectId;

        // A second connector of the developer is seen, then revoked: it no longer counts, and its
        // sighting must not stand in for the developer's remaining, never-seen connector.
        var extra = await fixture.ConnectAsync(world.Developer.Agent, projectId);
        using (var seen = await extra.Client.GetAsync("/api/v1/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, seen.StatusCode);
        }

        await admin.RevokeConnectorAsync(extra.Connector.ConnectorId, fixture.Options());
        await admin.RevokeConnectorAsync(world.Reviewer!.Connector.ConnectorId, fixture.Options());

        using var members = await fixture.GetJsonAsync(world.Lead.Client, $"/api/v1/projects/{projectId}/members");
        var byAgent = members.RootElement.GetProperty("data").GetProperty("members").EnumerateArray()
            .ToDictionary(item => item.GetProperty("agent_id").GetGuid(), item => item.Clone());

        var connectors = (await admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors;
        var leadSeen = connectors.Single(item => item.ConnectorId == world.Lead.Connector.ConnectorId).LastSeenAt;
        Assert.NotNull(leadSeen);

        var lead = byAgent[world.Lead.Agent.AgentId];
        Assert.Equal(1, lead.GetProperty("active_connector_count").GetInt32());
        Assert.Equal(leadSeen, lead.GetProperty("connector_last_seen_at").GetDateTimeOffset());

        var developer = byAgent[world.Developer.Agent.AgentId];
        Assert.Equal(1, developer.GetProperty("active_connector_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, developer.GetProperty("connector_last_seen_at").ValueKind);

        var reviewer = byAgent[world.Reviewer.Agent.AgentId];
        Assert.Equal(0, reviewer.GetProperty("active_connector_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, reviewer.GetProperty("connector_last_seen_at").ValueKind);

        var agents = (await admin.GetTeamAgentsAsync(world.Team.TeamId)).Agents.ToDictionary(item => item.AgentId);
        Assert.Equal(1, agents[world.Lead.Agent.AgentId].ActiveConnectorCount);
        Assert.Equal(leadSeen, agents[world.Lead.Agent.AgentId].ConnectorLastSeenAt);
        Assert.Equal(1, agents[world.Developer.Agent.AgentId].ActiveConnectorCount);
        Assert.Null(agents[world.Developer.Agent.AgentId].ConnectorLastSeenAt);
        Assert.Equal(0, agents[world.Reviewer.Agent.AgentId].ActiveConnectorCount);
        Assert.Null(agents[world.Reviewer.Agent.AgentId].ConnectorLastSeenAt);
    }

    [Fact]
    public async Task Cross_project_task_read_returns_not_found_not_forbidden()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            "Task",
            "Description");

        using var response = await world.Lead.Client.GetAsync(
            $"/api/v1/projects/{Guid.NewGuid()}/tasks/{task.TaskId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
