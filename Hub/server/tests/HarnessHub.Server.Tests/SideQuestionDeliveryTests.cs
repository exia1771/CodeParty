using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Side_question_stays_with_one_friend_across_followups_and_ambient_settings(bool withAnchor)
    {
        var first = await RouteAsync(branchSessions: true);
        var project = first.ProjectId;
        var lead = first.World.Lead;
        await Admin.InviteProjectMembersAsync(project, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = lead.Agent.AgentId, ConnectorId = lead.Connector.ConnectorId }]
        }, fixture.Options());
        var member = (await Queries.GetMembersAsync(project)).Members.Single(row => row.AgentId == lead.Agent.AgentId);
        var second = new Route
        {
            World = first.World with { Developer = lead }, ProjectId = project,
            MembershipId = member.MembershipId, Binding = member.Workspace!
        };
        await ReportAsync(second, true);
        var target = withAnchor ? first : second;
        var other = withAnchor ? second : first;
        var recipient = target.World.Developer.Agent.AgentId;
        var excluded = other.World.Developer.Agent.AgentId;
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        Guid? source = withAnchor ? await SendAsync(first, "Synthetic main message", primary) : null;

        var startResult = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "First question",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = source,
                RecipientAgentId = recipient
            }
        }, fixture.Options())).Data;
        var sideId = startResult.BranchId!.Value;
        var question = startResult.MessageId;

        var current = await Queries.GetConversationBranchesAsync(project);
        Assert.Equal(primary, current.ActiveBranchId);
        var stored = current.Branches.Single(row => row.BranchId == sideId);
        Assert.True(stored.IsSideQuestion);
        Assert.False(stored.NotifyUnmentionedMembers);
        Assert.Equal(primary, stored.SideQuestionSourceBranchId);
        Assert.Equal(source, stored.SideQuestionSourceMessageId);
        Assert.Equal(recipient, stored.SideQuestionRecipientAgentId);
        Assert.Equal(recipient, JsonSerializer.SerializeToElement(stored, HarnessJson.Options)
            .GetProperty("side_question_recipient_agent_id").GetGuid());
        var session = Assert.Single(await RowsAsync(target));
        Assert.Equal(sideId, session.BranchId);
        await ReportAsync(target, true, [Element(session, sideId)]);
        var answer = await SideReplyAsync(target, question);
        Assert.Equal(sideId, (await Queries.GetMessageAsync(project, answer)).BranchId);

        Task<Guid> Ask(string body, params Guid[] targets) => SendSideAsync(project, sideId, body, targets);
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Ask("Redirect", excluded));
        var followupCommand = Message("Follow-up", sideId);
        var followup = (await Commands.SendMessageAsync(project, followupCommand, fixture.Options())).Data.MessageId;
        Assert.Equal(followup, (await Commands.SendMessageAsync(project, followupCommand, fixture.Options())).Data.MessageId);
        await Admin.UpdateConversationBranchSettingsAsync(project, sideId, new UpdateConversationBranchSettingsCommand
        { ExpectedVersion = stored.Version, NotifyUnmentionedMembers = true }, fixture.Options());
        var ambient = await Ask("Ambient enabled");

        foreach (var id in new[] { question, followup, ambient })
        {
            Assert.Equal(recipient, Assert.Single((await Queries.GetMessageAsync(project, id)).Mentions));
            Assert.Equal(sideId, await InboxBranchAsync(target, id));
            Assert.Null(await InboxBranchAsync(other, id, require: false));
        }
        Assert.Empty(await RowsAsync(other));
        var main = await Queries.GetBranchMessagesAsync(project, primary, null, null);
        Assert.DoesNotContain(main.Items, row => row.MessageId == question || row.MessageId == answer ||
            row.MessageId == followup || row.MessageId == ambient);
    }

    [Fact]
    public async Task Side_question_without_a_deliverable_session_rolls_back_and_allows_same_id_retry_when_ready()
    {
        var route = await RouteAsync(branchSessions: false);
        var project = route.ProjectId;
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var message = await SendAsync(route, "Main message", primary);
        var clientId = Guid.NewGuid().ToString("N");
        var options = new CommandOptions { IdempotencyKey = $"msg-{clientId}" };
        var command = new SendMessageCommand
        {
            ClientMessageId = clientId,
            Body = "First question before receiver supports branches",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = message,
                RecipientAgentId = route.World.Developer.Agent.AgentId
            }
        };

        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Commands.SendMessageAsync(project, command, options));
        // Full rollback: zero side-question branch created, zero extra messages.
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);
        Assert.Empty(await RowsAsync(route));

        // Once the receiver confirms branch_sessions support, retrying with the exact same ClientMessageId & IdempotencyKey succeeds.
        await ReportAsync(route, true);
        var retried = (await Commands.SendMessageAsync(project, command, options)).Data;
        Assert.NotNull(retried.BranchId);
        Assert.Equal(primary, retried.Branch!.SideQuestionSourceBranchId);
        Assert.Equal(message, retried.Branch.SideQuestionSourceMessageId);
        Assert.Equal(2, (await Queries.GetConversationBranchesAsync(project)).Branches.Count);
        Assert.Equal(retried.BranchId, await InboxBranchAsync(route, retried.MessageId));
    }

    [Fact]
    public async Task Direct_conversation_side_question_rolls_back_when_receiver_lacks_branch_sessions_and_delivers_when_ready()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var direct = (await Admin.OpenDirectConversationAsync(
            world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId },
            fixture.Options())).Data;
        var project = direct.ProjectId;
        var member = (await Queries.GetMembersAsync(project)).Members.Single(row => row.AgentId == world.Developer.Agent.AgentId);
        var route = new Route
        {
            World = world, ProjectId = project, MembershipId = member.MembershipId, Binding = member.Workspace!
        };
        await ReportAsync(route, false);
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;

        var wrongRecipient = new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Wrong direct target",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = null,
                RecipientAgentId = world.Lead.Agent.AgentId
            }
        };
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Commands.SendMessageAsync(project, wrongRecipient, fixture.Options()));

        var clientId = Guid.NewGuid().ToString("N");
        var command = new SendMessageCommand
        {
            ClientMessageId = clientId,
            Body = "Direct side question",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = null,
                RecipientAgentId = world.Developer.Agent.AgentId
            }
        };
        var options = new CommandOptions { IdempotencyKey = $"msg-{clientId}" };
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Commands.SendMessageAsync(project, command, options));
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);

        await ReportAsync(route, true);
        var sent = (await Commands.SendMessageAsync(project, command, options)).Data;
        Assert.NotNull(sent.BranchId);
        Assert.True(sent.Branch!.IsSideQuestion);
        Assert.Null(sent.Branch.SideQuestionRecipientAgentId);
        Assert.Equal(primary, sent.Branch.SideQuestionSourceBranchId);
        Assert.Null(sent.Branch.SideQuestionSourceMessageId);
        Assert.Equal(sent.BranchId, await InboxBranchAsync(route, sent.MessageId));
    }

    [Fact]
    public async Task Side_question_targeting_branch_scoped_clone_is_explicitly_rejected_without_redirecting()
    {
        var route = await RouteAsync(branchSessions: true);
        var project = route.ProjectId;
        var state = await Queries.GetConversationBranchesAsync(project);
        var primary = state.ActiveBranchId;
        var anchor = await SendAsync(route, "Main message before clone", primary);
        var clone = (await Admin.CreateFriendCloneAsync(project, new CreateFriendCloneCommand
        {
            SourceMembershipId = route.MembershipId,
            BranchId = primary,
            ExpectedBranchRevision = state.BranchRevision,
            Name = "Branch Clone Friend"
        }, fixture.Options())).Data;

        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Side question to branch-scoped clone",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = anchor,
                RecipientAgentId = clone.AgentId
            }
        }, fixture.Options()));

        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, error.Code);
        Assert.Equal("branch_scoped_member", error.Details!["reason"]);
        Assert.Equal(clone.AgentId, error.Details["agent_id"]);
        Assert.Equal(primary, error.Details["scope_branch_id"]);
        // Zero branch created and zero delivery silently redirected to the source friend.
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);
        Assert.Empty(await RowsAsync(route));
    }

    private async Task<Guid> SendSideAsync(Guid project, Guid branch, string body, Guid[] targets) =>
        (await Commands.SendMessageAsync(project, Message(body, branch) with { Mentions = targets }, fixture.Options())).Data.MessageId;

    private async Task<Guid> SideReplyAsync(Route route, Guid trigger)
    {
        var source = await EventIdAsync(route.ProjectId, trigger);
        var command = Message("Synthetic friend response", null) with { MembershipId = route.MembershipId };
        using var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options), $"act:e{source:N}:1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").GetProperty("message_id").GetGuid();
    }
}
