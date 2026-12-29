using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class BranchHistoryTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Clear_boundary_hides_old_messages_from_all_history_reads_but_keeps_future_messages()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(project);
        var branch = initial.ActiveBranchId;
        var old = (await Commands.SendMessageAsync(project, new SendMessageCommand
        { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "synthetic erased history" }, fixture.Options())).Data;
        var options = fixture.Options();
        var clear = await Admin.ClearConversationBranchHistoryAsync(project, branch, options);
        var replay = await Admin.ClearConversationBranchHistoryAsync(project, branch, options);
        Assert.Equal(clear.CommandId, replay.CommandId);
        Assert.True(clear.Data.HistoryClearedAfterSeq > 0);
        Assert.Equal(0, clear.Data.MessageCount);
        Assert.Empty((await Queries.GetMessagesAsync(project, null, null)).Items);
        Assert.Empty((await Queries.GetBranchMessagesAsync(project, branch, null, null)).Items);
        Assert.Empty((await Queries.GetTimelineMessagesAsync(project, branch, null)).Items);
        Assert.Empty((await Queries.SearchMessagesAsync(project, "erased", null)).Items);
        var missing = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Queries.GetMessageAsync(project, old.MessageId));
        Assert.Equal(BusinessErrorCodes.NotFound, missing.Code);
        var future = (await Commands.SendMessageAsync(project, new SendMessageCommand
        { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "synthetic retained history" }, fixture.Options())).Data;
        Assert.Equal(future.MessageId, Assert.Single((await Queries.GetMessagesAsync(project, null, null)).Items).MessageId);
        var state = await Queries.GetConversationBranchesAsync(project);
        var other = (await Admin.CreateConversationBranchAsync(project, new CreateConversationBranchCommand
        { ExpectedActiveBranchId = state.ActiveBranchId, ExpectedBranchRevision = state.BranchRevision, CreateOnly = true }, fixture.Options())).Data.Branches.Single(row => row.BranchId != branch);
        var reference = (await Commands.SendMessageAsync(project, new SendMessageCommand
        { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "synthetic reference", BranchId = other.BranchId, ContextBranchIds = [branch] }, fixture.Options())).Data;
        var transcript = Assert.Single((await Queries.GetMessageBranchContextAsync(project, reference.MessageId)).Items);
        Assert.Equal(1, transcript.MessageCount);
        Assert.Contains("retained history", transcript.Transcript);
        Assert.DoesNotContain("erased history", transcript.Transcript);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.True(read.QueryNoTracking<Message>().Any(row => row.Id == old.MessageId));
        Assert.Contains(read.QueryNoTracking<EventRecord>().Where(row => row.ProjectId == project && row.Type == "conversation.branch_updated"),
            row => row.PayloadJson.Contains("history_cleared_after_seq"));
    }

    [Fact]
    public async Task Reopen_requests_fresh_sessions_once_for_every_selected_member_without_clearing_history()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(project, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var branch = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        await Commands.SendMessageAsync(project, new SendMessageCommand
        { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "synthetic history stays" }, fixture.Options());
        var before = (await Queries.GetMembersAsync(project)).Members.Where(row => row.ParticipationConnectorId != null).ToArray();
        var options = fixture.Options();
        var result = await Admin.ReopenConversationBranchSessionsAsync(project, branch, options);
        var replay = await Admin.ReopenConversationBranchSessionsAsync(project, branch, options);
        Assert.Equal(result.CommandId, replay.CommandId);
        var after = (await Queries.GetMembersAsync(project)).Members.Where(row => row.ParticipationConnectorId != null).ToArray();
        Assert.NotEmpty(after);
        foreach (var member in after)
        {
            Assert.Equal(before.Single(row => row.MembershipId == member.MembershipId).Workspace!.Generation + 1, member.Workspace!.Generation);
            Assert.Equal(BranchSessionModes.Fresh, member.Workspace.SessionMode);
            Assert.Equal(branch, member.Workspace.BranchId);
        }
        Assert.Single((await Queries.GetMessagesAsync(project, null, null)).Items);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(
                () => Admin.ClearConversationBranchHistoryAsync(project, branch, fixture.Options()))).Code);
    }
}
