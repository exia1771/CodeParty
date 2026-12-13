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
    public async Task Side_question_stays_with_one_friend_across_followups_and_ambient_settings(bool friendSource)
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
        var target = friendSource ? first : second;
        var other = friendSource ? second : first;
        var recipient = target.World.Developer.Agent.AgentId;
        var excluded = other.World.Developer.Agent.AgentId;
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var trigger = await SendAsync(first, "Synthetic main message", primary);
        var source = friendSource ? await SideReplyAsync(first, trigger) : trigger;
        var side = await CreateSideQuestionAsync(project, primary, source);
        Assert.True(side.IsSideQuestion);
        Assert.False(side.NotifyUnmentionedMembers);
        Assert.Equal(friendSource ? recipient : (Guid?)null, side.SideQuestionRecipientAgentId);

        Task<Guid> Ask(string body, params Guid[] targets) => SendSideAsync(project, side.BranchId, body, targets);
        if (!friendSource)
        {
            await ErrorAsync(BusinessErrorCodes.ValidationError, () => Ask("Missing recipient"));
            await ErrorAsync(BusinessErrorCodes.ValidationError, () => Ask("Multiple recipients", recipient, excluded));
            await Admin.ClearConversationBranchHistoryAsync(project, primary, fixture.Options());
            var empty = (await Queries.GetConversationBranchesAsync(project)).Branches.Single(row => row.BranchId == side.BranchId);
            Assert.True(empty.IsSideQuestion);
            Assert.Null(empty.SideQuestionSourceMessageId);
            Assert.Null(empty.SideQuestionRecipientAgentId);
            Assert.Equal(0, empty.MessageCount);
        }

        var question = friendSource ? await Ask("First question") : await Ask("First question", recipient);
        var current = await Queries.GetConversationBranchesAsync(project);
        Assert.Equal(primary, current.ActiveBranchId);
        var stored = current.Branches.Single(row => row.BranchId == side.BranchId);
        Assert.Equal(recipient, stored.SideQuestionRecipientAgentId);
        Assert.Equal(recipient, JsonSerializer.SerializeToElement(stored, HarnessJson.Options)
            .GetProperty("side_question_recipient_agent_id").GetGuid());
        var session = Assert.Single(await RowsAsync(target));
        Assert.Equal(side.BranchId, session.BranchId);
        await ReportAsync(target, true, [Element(session, side.BranchId)]);
        var answer = await SideReplyAsync(target, question);
        Assert.Equal(side.BranchId, (await Queries.GetMessageAsync(project, answer)).BranchId);
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Ask("Redirect", excluded));
        var followupCommand = Message("Follow-up", side.BranchId);
        var followup = (await Commands.SendMessageAsync(project, followupCommand, fixture.Options())).Data.MessageId;
        Assert.Equal(followup, (await Commands.SendMessageAsync(project, followupCommand, fixture.Options())).Data.MessageId);
        await Admin.UpdateConversationBranchSettingsAsync(project, side.BranchId, new UpdateConversationBranchSettingsCommand
        { ExpectedVersion = stored.Version, NotifyUnmentionedMembers = true }, fixture.Options());
        var ambient = await Ask("Ambient enabled");

        foreach (var id in new[] { question, followup, ambient })
        {
            Assert.Equal(recipient, Assert.Single((await Queries.GetMessageAsync(project, id)).Mentions));
            Assert.Equal(side.BranchId, await InboxBranchAsync(target, id));
            Assert.Null(await InboxBranchAsync(other, id, require: false));
        }
        Assert.Empty(await RowsAsync(other));
        var main = await Queries.GetBranchMessagesAsync(project, primary, null, null);
        Assert.DoesNotContain(main.Items, row => row.MessageId == question || row.MessageId == answer ||
            row.MessageId == followup || row.MessageId == ambient);
    }

    [Fact]
    public async Task Side_question_without_a_deliverable_session_does_not_commit_a_recipient_or_message()
    {
        var route = await RouteAsync(branchSessions: false);
        var project = route.ProjectId;
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var message = await SendAsync(route, "Main message", primary);
        var side = await CreateSideQuestionAsync(project, primary, message);
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => SendSideAsync(project, side.BranchId, "Unsupported", [route.World.Developer.Agent.AgentId]));
        var retained = (await Queries.GetConversationBranchesAsync(project)).Branches.Single(row => row.BranchId == side.BranchId);
        Assert.Null(retained.SideQuestionRecipientAgentId);
        Assert.Equal(0, retained.MessageCount);
    }

    private async Task<Guid> SendSideAsync(Guid project, Guid branch, string body, Guid[] targets) =>
        (await Commands.SendMessageAsync(project, Message(body, branch) with { Mentions = targets }, fixture.Options())).Data.MessageId;

    private async Task<ConversationBranchView> CreateSideQuestionAsync(Guid project, Guid primary, Guid source)
    {
        var state = await Queries.GetConversationBranchesAsync(project);
        return (await Admin.CreateConversationBranchAsync(project, new CreateConversationBranchCommand
        {
            CreateOnly = true, ExpectedActiveBranchId = primary, ExpectedBranchRevision = state.BranchRevision,
            SideQuestionSourceBranchId = primary, SideQuestionSourceMessageId = source
        }, fixture.Options())).Data.Branches.Single(row => row.SideQuestionSourceMessageId == source);
    }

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
