using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class GroupMessageNotificationTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Setting_defaults_off_is_versioned_idempotent_and_does_not_replay_history()
    {
        var world = await RoutedWorldAsync();
        var projectId = world.Project.ProjectId;
        Assert.False((await CurrentAsync(projectId)).NotifyUnmentionedMembers);
        var before = await SendUserAsync(projectId);
        Assert.Empty(await InboxAsync(world.Lead, projectId, before.Data.MessageId));

        var current = await CurrentAsync(projectId);
        var command = new UpdateProjectCommand { ExpectedVersion = current.Version, NotifyUnmentionedMembers = true };
        var options = fixture.Options();
        var enabled = await Admin.UpdateProjectAsync(projectId, command, options);
        Assert.True(enabled.Data.NotifyUnmentionedMembers);
        Assert.Equal(current.Version + 1, enabled.Data.Version);
        var replay = await Admin.UpdateProjectAsync(projectId, command, options);
        Assert.Equal(enabled.CommandId, replay.CommandId);
        Assert.Equal(enabled.Data.Version, replay.Data.Version);
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(projectId,
            new UpdateProjectCommand { ExpectedVersion = current.Version, NotifyUnmentionedMembers = false }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var unchanged = await Admin.UpdateProjectAsync(projectId,
            new UpdateProjectCommand { ExpectedVersion = enabled.Data.Version, NotifyUnmentionedMembers = true }, fixture.Options());
        Assert.Equal(enabled.Data.Version, unchanged.Data.Version);
        var renamed = await Admin.UpdateProjectAsync(projectId,
            new UpdateProjectCommand { ExpectedVersion = unchanged.Data.Version, Name = "Preserve group opt-in" }, fixture.Options());
        Assert.True(renamed.Data.NotifyUnmentionedMembers);
        Assert.Empty(await InboxAsync(world.Lead, projectId, before.Data.MessageId));
        var after = await SendUserAsync(projectId);
        Assert.Single(await InboxAsync(world.Lead, projectId, after.Data.MessageId));

        using var projects = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/projects");
        Assert.True(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray()
            .Single(item => item.GetProperty("project_id").GetGuid() == projectId)
            .GetProperty("notify_unmentioned_members").GetBoolean());
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var evt = session.QueryNoTracking<EventRecord>().Where(item => item.ProjectId == projectId && item.Type == "project.updated")
            .OrderByDescending(item => item.Seq).First();
        using var payload = JsonDocument.Parse(evt.PayloadJson);
        Assert.True(payload.RootElement.GetProperty("notify_unmentioned_members").GetBoolean());
    }

    [Fact]
    public async Task New_user_messages_notify_each_selected_member_once_even_when_offline()
    {
        var world = await RoutedWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetAsync(projectId, true);
        // No receiver lease or heartbeat is ever created: durable delivery is independent of online state.
        var command = new SendMessageCommand { Body = "Synthetic ambient input", ClientMessageId = Guid.NewGuid().ToString("N") };
        var options = fixture.Options();
        var first = await Commands.SendMessageAsync(projectId, command, options);
        var sameCommand = await Commands.SendMessageAsync(projectId, command, options);
        var sameMessage = await Commands.SendMessageAsync(projectId, command, fixture.Options());
        Assert.Equal(first.Data.MessageId, sameCommand.Data.MessageId);
        Assert.Equal(first.Data.MessageId, sameMessage.Data.MessageId);
        var members = (await Queries.GetMembersAsync(projectId)).Members;
        foreach (var recipient in new[] { world.Lead, world.Developer })
        {
            var entry = Assert.Single(await InboxAsync(recipient, projectId, first.Data.MessageId));
            using var payload = JsonDocument.Parse(entry.GetProperty("payload").GetString()!);
            var snapshot = Assert.Single(payload.RootElement.GetProperty("ambient_recipients").EnumerateArray(),
                item => item.GetProperty("agent_id").GetGuid() == recipient.Agent.AgentId);
            Assert.Equal(members.Single(member => member.AgentId == recipient.Agent.AgentId).MembershipId,
                snapshot.GetProperty("membership_id").GetGuid());
            Assert.Equal(recipient.Connector.ConnectorId, snapshot.GetProperty("connector_id").GetGuid());
        }
        await SetAsync(projectId, false);
        Assert.Single(await InboxAsync(world.Lead, projectId, first.Data.MessageId));
        var closed = await SendUserAsync(projectId);
        Assert.Empty(await InboxAsync(world.Lead, projectId, closed.Data.MessageId));
        Assert.Empty((await Queries.GetTasksAsync(projectId, null, null)).Items);
    }

    [Fact]
    public async Task Mention_and_reply_union_preserves_directed_reason_and_harness_messages_never_broadcast()
    {
        var world = await RoutedWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetAsync(projectId, true);
        var root = await SendHarnessAsync(world.Lead, projectId);
        Assert.Empty(await InboxAsync(world.Developer, projectId, root.Data.MessageId));
        var user = await SendUserAsync(projectId, root.Data.MessageId, [world.Lead.Agent.AgentId]);
        var directed = Assert.Single(await InboxAsync(world.Lead, projectId, user.Data.MessageId));
        Assert.Single(await InboxAsync(world.Developer, projectId, user.Data.MessageId));
        using var payload = JsonDocument.Parse(directed.GetProperty("payload").GetString()!);
        var ambient = Assert.Single(payload.RootElement.GetProperty("ambient_recipients").EnumerateArray());
        Assert.Equal(world.Developer.Agent.AgentId, ambient.GetProperty("agent_id").GetGuid());

        var response = await SendHarnessAsync(world.Lead, projectId, user.Data.MessageId, [world.Developer.Agent.AgentId]);
        var notified = Assert.Single(await InboxAsync(world.Developer, projectId, response.Data.MessageId));
        using var responsePayload = JsonDocument.Parse(notified.GetProperty("payload").GetString()!);
        Assert.Empty(responsePayload.RootElement.GetProperty("ambient_recipients").EnumerateArray());
        Assert.True(responsePayload.RootElement.GetProperty("steer_active_turn").GetBoolean());
        Assert.Empty(await InboxAsync(world.Lead, projectId, response.Data.MessageId));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("removed")]
    [InlineData("archived")]
    [InlineData("revoked")]
    [InlineData("access_removed")]
    public async Task Only_current_authorized_selected_routes_receive_ambient_entries(string excluded)
    {
        var world = await RoutedWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetAsync(projectId, true);
        if (excluded == "manual")
        {
            await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
            var old = write.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == world.Developer.Agent.AgentId);
            write.Remove(old);
            await write.SaveChangesAsync(CancellationToken.None);
            write.Add(ProjectMember.Create(projectId, old.AgentId, DateTimeOffset.UtcNow, "test-manual"));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        else if (excluded == "removed") await Admin.RemoveProjectMemberAsync(projectId, world.Developer.Agent.AgentId, fixture.Options());
        else if (excluded == "archived") await Admin.UpdateAgentAsync(world.Developer.Agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = world.Developer.Agent.Version, Archived = true }, fixture.Options());
        else if (excluded == "revoked") await Admin.RevokeConnectorAsync(world.Developer.Connector.ConnectorId, fixture.Options());
        else await Admin.SetAgentProjectAccessAsync(projectId, world.Developer.Agent.AgentId,
            new SetAgentProjectAccessCommand { Granted = false }, fixture.Options());

        var sent = await SendUserAsync(projectId);
        Assert.Single(await InboxAsync(world.Lead, projectId, sent.Data.MessageId));
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var recipients = (from entry in session.QueryNoTracking<InboxEntry>()
                          join evt in session.QueryNoTracking<EventRecord>() on entry.EventSeq equals evt.Seq
                          where evt.EntityId == sent.Data.MessageId
                          select entry.RecipientAgentId).ToArray();
        Assert.Equal([world.Lead.Agent.AgentId], recipients);
    }

    [Fact]
    public async Task Reinvite_and_other_connectors_cannot_read_old_ambient_deliveries()
    {
        var world = await RoutedWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetAsync(projectId, true);
        var first = await SendUserAsync(projectId);
        using var other = (await fixture.ConnectAsync(world.Lead.Agent, projectId)).Client;
        using var hidden = await fixture.GetJsonAsync(other, $"/api/v1/projects/{projectId}/inbox?after=0");
        Assert.DoesNotContain(hidden.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(),
            item => item.GetProperty("entity_id").GetGuid() == first.Data.MessageId);

        await Admin.RemoveProjectMemberAsync(projectId, world.Lead.Agent.AgentId, fixture.Options());
        await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId }]
        }, fixture.Options());
        Assert.Empty(await InboxAsync(world.Lead, projectId, first.Data.MessageId));
        var second = await SendUserAsync(projectId);
        Assert.Single(await InboxAsync(world.Lead, projectId, second.Data.MessageId));
    }

    [Fact]
    public async Task Selecting_another_connector_does_not_transfer_old_ambient_entries()
    {
        var world = await RoutedWorldAsync();
        var projectId = world.Project.ProjectId;
        await SetAsync(projectId, true);
        var old = await SendUserAsync(projectId);
        var replacement = await fixture.ConnectAsync(world.Lead.Agent, projectId);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == world.Lead.Agent.AgentId)
                .SelectParticipationConnector(replacement.Connector.ConnectorId);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.Empty(await InboxAsync(world.Lead, projectId, old.Data.MessageId));
        Assert.Empty(await InboxAsync(replacement, projectId, old.Data.MessageId));
        var current = await SendUserAsync(projectId);
        Assert.Empty(await InboxAsync(world.Lead, projectId, current.Data.MessageId));
        Assert.Single(await InboxAsync(replacement, projectId, current.Data.MessageId));
    }

    [Fact]
    public async Task Other_connector_cannot_ack_ambient_entries_but_legacy_directed_ack_remains_compatible()
    {
        var world = await RoutedWorldAsync();
        var projectId = world.Project.ProjectId;
        var other = await fixture.ConnectAsync(world.Lead.Agent, projectId);
        await SetAsync(projectId, true);
        var ambient = await SendUserAsync(projectId);
        var ambientEntry = Assert.Single(await InboxAsync(world.Lead, projectId, ambient.Data.MessageId));
        var ambientSeq = ambientEntry.GetProperty("event_seq").GetInt64();
        await fixture.SendCommandAsync<InboxAckResult>(other.Client, projectId, CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = ambientSeq });
        Assert.Equal(JsonValueKind.Null,
            Assert.Single(await InboxAsync(world.Lead, projectId, ambient.Data.MessageId)).GetProperty("acknowledged_at").ValueKind);

        var selectedAck = await fixture.SendCommandAsync<InboxAckResult>(world.Lead.Client, projectId, CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = ambientSeq });
        Assert.Equal(1, selectedAck.Data.AcknowledgedCount);
        Assert.Equal(JsonValueKind.String,
            Assert.Single(await InboxAsync(world.Lead, projectId, ambient.Data.MessageId)).GetProperty("acknowledged_at").ValueKind);

        // Directed facts have no new route fields and continue to be shared by the friend's authorized connectors.
        var directed = await SendUserAsync(projectId, mentions: [world.Lead.Agent.AgentId]);
        var directedEntry = Assert.Single(await InboxAsync(other, projectId, directed.Data.MessageId));
        var directedAck = await fixture.SendCommandAsync<InboxAckResult>(other.Client, projectId, CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = directedEntry.GetProperty("event_seq").GetInt64() });
        Assert.Equal(1, directedAck.Data.AcknowledgedCount);
        Assert.Equal(JsonValueKind.String,
            Assert.Single(await InboxAsync(world.Lead, projectId, directed.Data.MessageId)).GetProperty("acknowledged_at").ValueKind);
    }

    [Fact]
    public async Task Direct_conversations_reject_even_false_and_remote_callers_cannot_change_setting()
    {
        var world = await RoutedWorldAsync();
        var direct = (await Admin.OpenDirectConversationAsync(world.Lead.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Lead.Connector.ConnectorId }, fixture.Options())).Data;
        foreach (var value in new[] { false, true })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(direct.ProjectId,
                new UpdateProjectCommand { ExpectedVersion = direct.Version, NotifyUnmentionedMembers = value }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.InvalidTransition, error.Code);
        }
        var sent = await SendUserAsync(direct.ProjectId);
        Assert.Single(await InboxAsync(world.Lead, direct.ProjectId, sent.Data.MessageId));
        using var remote = await fixture.PostCommandRawAsync(world.Lead.Client, world.Project.ProjectId, "admin.projects.update",
            JsonSerializer.SerializeToElement(new UpdateProjectCommand { ExpectedVersion = 1, NotifyUnmentionedMembers = true }, HarnessJson.Options));
        Assert.False(remote.IsSuccessStatusCode);
        Assert.False((await CurrentAsync(world.Project.ProjectId)).NotifyUnmentionedMembers);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateProjectAsync(world.Project.ProjectId,
                new UpdateProjectCommand { ExpectedVersion = 1, NotifyUnmentionedMembers = true }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.Forbidden, error.Code);
        }
    }

    private async Task<World> RoutedWorldAsync()
    {
        var world = await fixture.CreateWorldAsync();
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options());
        return world;
    }

    private async Task<ProjectView> CurrentAsync(Guid projectId) =>
        (await Queries.GetProjectsAsync()).Projects.Single(project => project.ProjectId == projectId);

    private async Task<ProjectView> SetAsync(Guid projectId, bool enabled) =>
        (await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        { ExpectedVersion = (await CurrentAsync(projectId)).Version, NotifyUnmentionedMembers = enabled }, fixture.Options())).Data;

    private Task<CommandResult<SendMessageResult>> SendUserAsync(Guid projectId, Guid? replyTo = null, IReadOnlyList<Guid>? mentions = null) =>
        Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "Synthetic user message", ClientMessageId = Guid.NewGuid().ToString("N"), ParentMessageId = replyTo, Mentions = mentions }, fixture.Options());

    private async Task<CommandResult<SendMessageResult>> SendHarnessAsync(Member member, Guid projectId, Guid? replyTo = null, IReadOnlyList<Guid>? mentions = null) =>
        await fixture.SendCommandAsync<SendMessageResult>(member.Client, projectId, CommandOperations.MessagesSend, new SendMessageCommand
        {
            Body = "Synthetic Harness message", ClientMessageId = Guid.NewGuid().ToString("N"), ParentMessageId = replyTo, Mentions = mentions,
            MembershipId = (await Queries.GetMembersAsync(projectId)).Members.Single(item => item.AgentId == member.Agent.AgentId).MembershipId
        });

    private async Task<JsonElement[]> InboxAsync(Member member, Guid projectId, Guid messageId)
    {
        using var inbox = await fixture.GetJsonAsync(member.Client, $"/api/v1/projects/{projectId}/inbox?after=0");
        return inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("event_type").GetString() == "message.created" && item.GetProperty("entity_id").GetGuid() == messageId)
            .Select(item => item.Clone()).ToArray();
    }
}
