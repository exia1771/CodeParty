using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clone_side_question_keeps_the_clone_identity_and_its_own_session(bool direct)
    {
        var source = await RouteAsync(branchSessions: true);
        var developer = source.World.Developer;
        if (direct)
        {
            var conversation = (await Admin.OpenDirectConversationAsync(developer.Agent.AgentId,
                new OpenDirectConversationCommand { ConnectorId = developer.Connector.ConnectorId }, fixture.Options())).Data;
            var member = Assert.Single((await Queries.GetMembersAsync(conversation.ProjectId)).Members);
            source = new Route
            {
                World = source.World, ProjectId = conversation.ProjectId, MembershipId = member.MembershipId,
                Binding = member.Workspace!, InstanceId = source.InstanceId
            };
        }
        var project = source.ProjectId;
        var state = await Queries.GetConversationBranchesAsync(project);
        var other = await CreateBranchAsync(project);
        var home = direct ? state.ActiveBranchId : other;
        var unrelated = direct ? other : state.ActiveBranchId;
        var clone = (await Admin.CreateFriendCloneAsync(project, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId, BranchId = home, ExpectedBranchRevision = state.BranchRevision
        }, fixture.Options())).Data;
        var start = Message("Question for the clone", null) with
        {
            SideQuestion = new StartSideQuestionInput { SourceBranchId = home, RecipientAgentId = clone.AgentId }
        };
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Commands.SendMessageAsync(project, start with
        {
            SideQuestion = start.SideQuestion with { SourceBranchId = unrelated }
        }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Commands.SendMessageAsync(project, start, fixture.Options()));
        Assert.Equal(2, (await Queries.GetConversationBranchesAsync(project)).Branches.Count);

        var instance = Guid.NewGuid();
        using var claim = await developer.Client.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            new ReceiverLaunchClaim { AgentId = clone.AgentId, SourceReceiverInstanceId = source.InstanceId,
                CloneReceiverInstanceId = instance }, HarnessJson.Options);
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        using var envelope = JsonDocument.Parse(await claim.Content.ReadAsStringAsync());
        var credentials = envelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        using var client = fixture.CreateClient(credentials.AccessToken);
        var cloneMember = (await Queries.GetBranchMembersAsync(project, home)).Members.Single(item => item.AgentId == clone.AgentId);
        var target = new Route
        {
            World = source.World with { Developer = developer with
            {
                Agent = developer.Agent with { AgentId = clone.AgentId },
                Connector = developer.Connector with { ConnectorId = clone.ConnectorId, AgentId = clone.AgentId },
                Token = credentials.AccessToken, Client = client
            } },
            ProjectId = project, MembershipId = clone.MembershipId, Binding = cloneMember.Workspace!, InstanceId = instance
        };
        await ReportAsync(target, true);
        var anchor = await SendAsync(target, "Message in the home branch", home);
        if (!direct) start = start with { SideQuestion = start.SideQuestion with { SourceMessageId = anchor } };
        var started = (await Commands.SendMessageAsync(project, start, fixture.Options())).Data;
        var side = started.BranchId!.Value;
        Assert.Equal(clone.AgentId, started.Branch!.SideQuestionRecipientAgentId);
        Assert.Equal(side, (await Commands.SendMessageAsync(project, start, fixture.Options())).Data.BranchId);
        var visible = Assert.Single((await Queries.GetBranchMembersAsync(project, side)).Members, item => item.AgentId == clone.AgentId);
        Assert.Equal(home, visible.ScopeBranchId);
        Assert.Equal(clone.MembershipId, visible.MembershipId);
        Assert.DoesNotContain((await Queries.GetBranchMembersAsync(project, unrelated)).Members, item => item.AgentId == clone.AgentId);
        Assert.Contains((await Admin.GetBranchPermissionSettingsAsync(project, side)).Members, item => item.MembershipId == clone.MembershipId);
        Assert.Equal(side, (await Admin.GetRouteModelSettingsAsync(project, clone.MembershipId, side)).BranchId);
        var row = Assert.Single(await RowsAsync(target));
        // A historical extra session cannot grant a clone access to an unrelated branch.
        var stale = BranchSession.Create(project, clone.AgentId, clone.MembershipId, unrelated, clone.ConnectorId, fixture.Clock.UtcNow);
        stale.RequestSession(Guid.NewGuid(), null, 0, unrelated);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Add(stale);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        using (var denied = await ContextRawAsync(target, unrelated)) Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        using (var allowed = await ContextRawAsync(target, side)) Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True((await IntentsAsync(target)).Select(item => item.Workspace.BranchId).ToHashSet().SetEquals([home, side]));
        Assert.Equal(clone.ConnectorId, row.ConnectorId);
        Assert.Equal(side, row.BranchId);
        await ReportAsync(target, true, [Element(row, side), Element(stale, unrelated)]);
        var sessions = await Admin.GetBranchSessionsAsync(project);
        Assert.DoesNotContain(sessions.Items, item => item.MembershipId == clone.MembershipId && item.BranchId == unrelated);
        Assert.Contains(sessions.Items, item => item.BranchId == side &&
            item.MembershipId == clone.MembershipId && !item.IsBase && item.Session == "ready");
        var answer = await SideReplyAsync(target, started.MessageId);
        Assert.Equal(clone.AgentId, (await Queries.GetMessageAsync(project, answer)).AuthorAgentId);
        Assert.Equal(side, (await Queries.GetMessageAsync(project, answer)).BranchId);
        Assert.Null(await InboxBranchAsync(source, answer, require: false));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => SendSideAsync(project, side, "Redirect", [developer.Agent.AgentId]));
        if (!direct) await Admin.ClearConversationBranchHistoryAsync(project, home, fixture.Options());
        var followUp = await SendSideAsync(project, side, "Follow-up", []);
        var explicitFollowUp = await SendSideAsync(project, side, "Explicit follow-up", [clone.AgentId]);
        foreach (var id in new[] { started.MessageId, followUp, explicitFollowUp })
        {
            Assert.Equal(side, await InboxBranchAsync(target, id));
            Assert.Null(await InboxBranchAsync(source, id, require: false));
        }
        Assert.Equal(home, (await Queries.GetMessageAsync(project, await SideReplyAsync(target, anchor))).BranchId);
        Assert.Equal(side, (await Queries.GetMessageAsync(project, await SideReplyAsync(target, followUp))).BranchId);
        Assert.Equal(state.ActiveBranchId, (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId);
        var rows = await RowsAsync(target);
        Assert.Equal(row.SessionGeneration, rows.Single(item => item.BranchId == side).SessionGeneration);
        Assert.Null(rows.Single(item => item.BranchId == unrelated).ReportJson);
        await CheckCloneUsageAsync(target, started.MessageId, side, home, direct);
    }

    private async Task CheckCloneUsageAsync(Route route, Guid messageId, Guid side, Guid home, bool omitBranch)
    {
        var session = new string('a', 64);
        var turn = new string('b', 64);
        var entry = new ReceiverUsageEntry
        {
            SessionKey = session, TurnKey = turn,
            EntryId = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(session + ":" + turn))),
            ProjectId = route.ProjectId, MembershipId = route.MembershipId, BranchId = omitBranch ? null : side,
            SourceEventId = await EventIdAsync(route.ProjectId, messageId),
            Usage = TestRuntime(fixture.Clock.UtcNow, 10).SessionUsage!, ObservedAt = fixture.Clock.UtcNow
        };
        using var response = await route.World.Developer.Client.PostAsJsonAsync("/api/v1/receiver-usage/sync",
            new ReceiverUsageSync { ReceiverInstanceId = route.InstanceId, Entries = [entry] }, HarnessJson.Options);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(entry.EntryId, Assert.Single((await Admin.GetMemberTurnHistoryAsync(route.ProjectId, side, route.MembershipId, new())).Items).Turn.EntryId);
        Assert.Empty((await Admin.GetMemberTurnHistoryAsync(route.ProjectId, home, route.MembershipId, new())).Items);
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
