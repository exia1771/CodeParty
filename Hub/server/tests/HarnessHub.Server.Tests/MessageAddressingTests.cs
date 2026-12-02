using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Transports.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class MessageAddressingTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Mcp_preserves_the_actionable_error_and_a_corrected_retry_delivers_once()
    {
        var world = await WorldAsync();
        var key = Guid.NewGuid().ToString("N");
        var command = await CommandAsync(world, "@Codex，Synthetic MCP request", key);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        Guid messageId;
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var result = await HarnessHubMcpTools.MessagesSend(Commands, world.Project.ProjectId, key,
                JsonSerializer.SerializeToElement(command, HarnessJson.Options));
            Assert.True(result.IsError == true);
            using var error = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
            var body = error.RootElement.GetProperty("error");
            Assert.Equal(BusinessErrorCodes.ValidationError, body.GetProperty("business_code").GetString());
            Assert.Equal("mentions", body.GetProperty("details").GetProperty("field").GetString());
            Assert.Equal(world.Lead.Agent.AgentId, Assert.Single(body.GetProperty("details").GetProperty("missing_mentions").EnumerateArray()).GetGuid());
            var corrected = command with { Mentions = [world.Lead.Agent.AgentId] };
            var sent = await HarnessHubMcpTools.MessagesSend(Commands, world.Project.ProjectId, key,
                JsonSerializer.SerializeToElement(corrected, HarnessJson.Options));
            Assert.False(sent.IsError == true);
            using var success = JsonDocument.Parse(sent.Content.OfType<TextContentBlock>().Single().Text);
            messageId = success.RootElement.GetProperty("data").GetProperty("message_id").GetGuid();
            var replay = await HarnessHubMcpTools.MessagesSend(Commands, world.Project.ProjectId, key,
                JsonSerializer.SerializeToElement(corrected, HarnessJson.Options));
            Assert.False(replay.IsError == true);
        }
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, messageId));
    }

    [Fact]
    public async Task Missing_target_rejects_without_writes_and_correcting_the_same_key_delivers_once()
    {
        var world = await WorldAsync();
        await Admin.UpdateUserCallNameAsync(world.Team.TeamId, new UpdateUserCallNameCommand { CallName = "Exia" }, fixture.Options());
        var before = await CountsAsync(world.Project.ProjectId);
        var key = Guid.NewGuid().ToString("N");
        var command = await CommandAsync(world, "@Exia @Codex，SYNTHETIC_BODY_NOT_FOR_ERRORS", key);
        using var rejected = await fixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, JsonSerializer.SerializeToElement(command, HarnessJson.Options), key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        var text = await rejected.Content.ReadAsStringAsync();
        using var error = JsonDocument.Parse(text);
        Assert.Equal(BusinessErrorCodes.ValidationError, error.RootElement.GetProperty("error").GetProperty("code").GetString());
        var details = error.RootElement.GetProperty("error").GetProperty("details");
        Assert.Equal("mentions", details.GetProperty("field").GetString());
        Assert.Equal(world.Lead.Agent.AgentId, Assert.Single(details.GetProperty("missing_mentions").EnumerateArray()).GetGuid());
        Assert.DoesNotContain("SYNTHETIC_BODY_NOT_FOR_ERRORS", text, StringComparison.Ordinal);
        Assert.Equal(before, await CountsAsync(world.Project.ProjectId));

        var corrected = command with { Mentions = [world.Lead.Agent.AgentId] };
        var first = await fixture.SendCommandAsync<SendMessageResult>(world.Developer.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, corrected, key);
        var replay = await fixture.SendCommandAsync<SendMessageResult>(world.Developer.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, corrected, key);
        var messageReplay = await fixture.SendCommandAsync<SendMessageResult>(world.Developer.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, corrected);
        Assert.Equal(first.Data.MessageId, replay.Data.MessageId);
        Assert.Equal(first.Data.MessageId, messageReplay.Data.MessageId);
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, first.Data.MessageId));
        Assert.Empty(await InboxAsync(world.Developer, world.Project.ProjectId, first.Data.MessageId));
        var after = await CountsAsync(world.Project.ProjectId);
        Assert.Equal(before.Messages + 1, after.Messages);
        Assert.Equal(before.Events + 1, after.Events);
    }

    [Fact]
    public async Task Real_reply_and_explicit_mentions_are_valid_targets_but_another_member_is_not()
    {
        var world = await WorldAsync();
        var root = await SendAsync(world.Lead, world.Project.ProjectId, await CommandAsync(world, "Synthetic root", sender: world.Lead));
        var command = await CommandAsync(world, "@Codex，Synthetic reply");
        var wrong = command with { Mentions = [world.Developer.Agent.AgentId] };
        var error = await ErrorAsync(world.Developer, world.Project.ProjectId, wrong);
        Assert.Equal("mentions", error.Details!["field"]);
        var reply = await SendAsync(world.Developer, world.Project.ProjectId, command with { ParentMessageId = root.Data.MessageId });
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, reply.Data.MessageId));
        var both = await SendAsync(world.Developer, world.Project.ProjectId, command with
        {
            ClientMessageId = Guid.NewGuid().ToString("N"), ParentMessageId = root.Data.MessageId,
            Mentions = [world.Lead.Agent.AgentId, world.Lead.Agent.AgentId]
        });
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, both.Data.MessageId));
    }

    [Theory]
    [InlineData("@CodexHelper Synthetic prefix")]
    [InlineData("@Codex-extra Synthetic identifier")]
    [InlineData("Synthetic mail user@Codex")]
    [InlineData("`@Codex` Synthetic inline code")]
    [InlineData("```text\n@Codex\n```")]
    [InlineData("    @Codex Synthetic indented code")]
    [InlineData("\t@Codex Synthetic tabbed code")]
    [InlineData("\n    @Codex Synthetic code after a blank line")]
    [InlineData("> @Codex Synthetic quotation")]
    [InlineData("\\@Codex Synthetic escaped text")]
    [InlineData("Synthetic discussion of @Codex")]
    [InlineData("@Unknown Synthetic unknown person")]
    [InlineData("@DSH Synthetic self greeting")]
    [InlineData("@用户 Synthetic user greeting")]
    public async Task Non_address_text_self_and_user_do_not_create_inferred_deliveries(string body)
    {
        var world = await WorldAsync();
        var sent = await SendAsync(world.Developer, world.Project.ProjectId, await CommandAsync(world, body));
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, sent.Data.MessageId));
    }

    [Theory]
    [InlineData("蓝色 鱼", "@用户 @蓝色 鱼，Synthetic greeting")]
    [InlineData("Codex Reviewer", "@Codex Reviewer: Synthetic greeting")]
    public async Task Full_names_with_spaces_use_the_longest_match(string name, string body)
    {
        var world = await WorldAsync(includeReviewer: true);
        await RenameAsync(world.Reviewer!.Agent.AgentId, "Codex");
        await RenameAsync(world.Lead.Agent.AgentId, name);
        var command = await CommandAsync(world, body);
        var error = await ErrorAsync(world.Developer, world.Project.ProjectId, command);
        Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        var targets = Assert.IsType<Guid[]>(error.Details!["missing_mentions"]);
        Assert.Equal([world.Lead.Agent.AgentId], targets);
        var sent = await SendAsync(world.Developer, world.Project.ProjectId, command with { Mentions = targets });
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, sent.Data.MessageId));
        Assert.Empty(await InboxAsync(world.Reviewer, world.Project.ProjectId, sent.Data.MessageId));
    }

    [Fact]
    public async Task Multiple_greetings_report_only_the_missing_target_and_the_actual_reply_target_is_used()
    {
        var world = await WorldAsync(includeReviewer: true);
        await RenameAsync(world.Reviewer!.Agent.AgentId, "Helper");
        var command = await CommandAsync(world, "@Codex @Helper，Synthetic multiple greeting");
        var partial = command with { Mentions = [world.Lead.Agent.AgentId] };
        var missing = await ErrorAsync(world.Developer, world.Project.ProjectId, partial);
        Assert.Equal([world.Reviewer.Agent.AgentId], Assert.IsType<Guid[]>(missing.Details!["missing_mentions"]));
        var both = await SendAsync(world.Developer, world.Project.ProjectId, command with
        { Mentions = [world.Lead.Agent.AgentId, world.Reviewer.Agent.AgentId] });
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, both.Data.MessageId));
        Assert.Single(await InboxAsync(world.Reviewer, world.Project.ProjectId, both.Data.MessageId));

        var root = await SendAsync(world.Lead, world.Project.ProjectId, await CommandAsync(world, "Synthetic root", sender: world.Lead));
        var nested = await SendAsync(world.Reviewer, world.Project.ProjectId,
            (await CommandAsync(world, "Synthetic nested reply", sender: world.Reviewer)) with { ParentMessageId = root.Data.MessageId });
        var toNested = (await CommandAsync(world, "@Helper Synthetic reply to actual author")) with { ParentMessageId = nested.Data.MessageId };
        var reply = await SendAsync(world.Developer, world.Project.ProjectId, toNested);
        Assert.Single(await InboxAsync(world.Reviewer, world.Project.ProjectId, reply.Data.MessageId));
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, reply.Data.MessageId));
        await ErrorAsync(world.Developer, world.Project.ProjectId, toNested with
        { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "@Codex Synthetic thread root is not the reply target" });
    }

    [Fact]
    public async Task Duplicate_display_names_require_a_choice_and_never_broadcast()
    {
        var world = await WorldAsync(includeReviewer: true);
        await RenameAsync(world.Reviewer!.Agent.AgentId, "Codex");
        var command = await CommandAsync(world, "@Codex Synthetic ambiguous greeting");
        var error = await ErrorAsync(world.Developer, world.Project.ProjectId, command);
        Assert.Equal(new[] { world.Lead.Agent.AgentId, world.Reviewer.Agent.AgentId }.Order(),
            Assert.IsType<Guid[]>(error.Details!["missing_mentions"]));
        var sent = await SendAsync(world.Developer, world.Project.ProjectId,
            command with { Mentions = [world.Lead.Agent.AgentId] });
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, sent.Data.MessageId));
        Assert.Empty(await InboxAsync(world.Reviewer, world.Project.ProjectId, sent.Data.MessageId));
    }

    [Fact]
    public async Task User_call_name_collision_is_not_inferred_as_a_friend_but_explicit_ids_still_work()
    {
        var world = await WorldAsync();
        await Admin.UpdateUserCallNameAsync(world.Team.TeamId, new UpdateUserCallNameCommand { CallName = "Codex" }, fixture.Options());
        var command = await CommandAsync(world, "@Codex Synthetic user greeting");
        var user = await SendAsync(world.Developer, world.Project.ProjectId, command);
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, user.Data.MessageId));
        var friend = await SendAsync(world.Developer, world.Project.ProjectId,
            command with { ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [world.Lead.Agent.AgentId] });
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, friend.Data.MessageId));
    }

    [Fact]
    public async Task Historical_client_message_replay_is_not_revalidated_or_redelivered_after_a_rename()
    {
        var world = await WorldAsync();
        var command = await CommandAsync(world, "@FutureName Synthetic pre-existing message");
        var first = await SendAsync(world.Developer, world.Project.ProjectId, command);
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, first.Data.MessageId));
        await RenameAsync(world.Lead.Agent.AgentId, "FutureName");
        var before = await CountsAsync(world.Project.ProjectId);
        var replay = await SendAsync(world.Developer, world.Project.ProjectId, command);
        Assert.Equal(first.Data.MessageId, replay.Data.MessageId);
        Assert.Equal(before, await CountsAsync(world.Project.ProjectId));
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, first.Data.MessageId));
        await ErrorAsync(world.Developer, world.Project.ProjectId, command with { ClientMessageId = Guid.NewGuid().ToString("N") });
    }

    [Fact]
    public async Task Desktop_and_direct_conversation_sends_keep_their_existing_routing()
    {
        var world = await WorldAsync();
        var desktop = await Commands.SendMessageAsync(world.Project.ProjectId,
            new SendMessageCommand { Body = "@Codex Synthetic desktop text", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, desktop.Data.MessageId));
        var direct = (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        var member = (await Queries.GetMembersAsync(direct.ProjectId)).Members.Single();
        var sent = await SendAsync(world.Developer, direct.ProjectId, new SendMessageCommand
        {
            Body = "@Codex Synthetic direct text", ClientMessageId = Guid.NewGuid().ToString("N"), MembershipId = member.MembershipId
        });
        Assert.Empty(await InboxAsync(world.Developer, direct.ProjectId, sent.Data.MessageId));
    }

    [Fact]
    public async Task Desktop_quote_with_quoted_mentions_never_wakes_quoted_members_unless_explicitly_mentioned_or_replied()
    {
        var world = await WorldAsync(includeReviewer: true);
        var reviewer = world.Reviewer!;
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = reviewer.Agent.AgentId, ConnectorId = reviewer.Connector.ConnectorId }]
        }, fixture.Options());
        await RenameAsync(reviewer.Agent.AgentId, "Reviewer");

        var root = await SendAsync(world.Lead, world.Project.ProjectId,
            await CommandAsync(world, "Synthetic root @DSH", sender: world.Lead));
        var quoteOnly = await Commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            Body = "> Codex：\n> @Codex @DSH 请确认\n\n已记录",
            ClientMessageId = Guid.NewGuid().ToString("N")
        }, fixture.Options());
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, quoteOnly.Data.MessageId));
        Assert.Empty(await InboxAsync(world.Developer, world.Project.ProjectId, quoteOnly.Data.MessageId));
        Assert.Empty(await InboxAsync(reviewer, world.Project.ProjectId, quoteOnly.Data.MessageId));

        var quoteWithExplicit = await Commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            Body = "> Codex：\n> @Codex @DSH 请确认\n\n@Reviewer 请核查",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Mentions = [reviewer.Agent.AgentId]
        }, fixture.Options());
        Assert.Empty(await InboxAsync(world.Lead, world.Project.ProjectId, quoteWithExplicit.Data.MessageId));
        Assert.Empty(await InboxAsync(world.Developer, world.Project.ProjectId, quoteWithExplicit.Data.MessageId));
        Assert.Single(await InboxAsync(reviewer, world.Project.ProjectId, quoteWithExplicit.Data.MessageId));

        var reply = await Commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            Body = "确认收到",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ParentMessageId = root.Data.MessageId
        }, fixture.Options());
        Assert.Single(await InboxAsync(world.Lead, world.Project.ProjectId, reply.Data.MessageId));
    }

    private async Task<World> WorldAsync(bool includeReviewer = false)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: includeReviewer);
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand { Members =
        [new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
            new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        await RenameAsync(world.Lead.Agent.AgentId, "Codex");
        await RenameAsync(world.Developer.Agent.AgentId, "DSH");
        return world;
    }

    private async Task RenameAsync(Guid id, string name)
    {
        int version;
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            version = session.QueryNoTracking<Agent>().Single(agent => agent.Id == id).Version;
        await Admin.UpdateAgentAsync(id, new UpdateAgentCommand { ExpectedVersion = version, Name = name }, fixture.Options());
    }

    private async Task<SendMessageCommand> CommandAsync(World world, string body, string? clientId = null, Member? sender = null) => new()
    {
        Body = body, ClientMessageId = clientId ?? Guid.NewGuid().ToString("N"),
        MembershipId = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members.Single(member => member.AgentId == (sender ?? world.Developer).Agent.AgentId).MembershipId
    };

    private async Task<CommandResult<SendMessageResult>> SendAsync(Member sender, Guid project, SendMessageCommand command)
    {
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(sender.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            return await Commands.SendMessageAsync(project, command, fixture.Options());
    }

    private async Task<HarnessHubBusinessException> ErrorAsync(Member sender, Guid project, SendMessageCommand command)
    {
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(sender.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            return await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(project, command, fixture.Options()));
    }

    private async Task<InboxItemView[]> InboxAsync(Member recipient, Guid project, Guid message)
    {
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(recipient.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            return (await Queries.GetInboxAsync(project, 0)).Items.Where(item => item.EventType == "message.created" && item.EntityId == message).ToArray();
    }

    private async Task<(int Messages, int Events)> CountsAsync(Guid project)
    {
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return (session.QueryNoTracking<Message>().Count(message => message.ProjectId == project),
            session.QueryNoTracking<EventRecord>().Count(item => item.ProjectId == project && item.Type == "message.created"));
    }
}
