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

public sealed class ConversationBranchDeletionTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Deleting_inactive_history_hides_it_preserves_ordered_reference_placeholders_and_does_not_restart_receivers()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var oldMessage = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "synthetic deleted branch secret", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options())).Data;
        var active = (await Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options())).Data;
        var oldBranch = active.Branches.Single(row => row.BranchId == initial.ActiveBranchId);
        var reference = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "synthetic current reference", ClientMessageId = Guid.NewGuid().ToString("N"), ContextBranchIds = [oldBranch.BranchId] }, fixture.Options())).Data;
        var workspace = (await Queries.GetMembersAsync(projectId)).Members.Single(row => row.AgentId == world.Developer.Agent.AgentId).Workspace!;
        var cursor = (await Queries.GetSnapshotAsync(projectId)).EventCursor;
        var options = fixture.Options();
        var command = Delete(active, oldBranch);
        var result = await Admin.DeleteConversationBranchAsync(projectId, oldBranch.BranchId, command, options);
        var replay = await Admin.DeleteConversationBranchAsync(projectId, oldBranch.BranchId, command, options);
        Assert.Equal(result.CommandId, replay.CommandId);
        Assert.Equal(active.ActiveBranchId, result.Data.ActiveBranchId);
        Assert.Equal(active.BranchRevision + 1, result.Data.BranchRevision);
        Assert.Single(result.Data.Branches);
        var unchanged = (await Queries.GetMembersAsync(projectId)).Members.Single(row => row.AgentId == world.Developer.Agent.AgentId).Workspace!;
        Assert.Equal(workspace.Generation, unchanged.Generation);
        Assert.Equal(workspace.RequestId, unchanged.RequestId);
        Assert.Equal(workspace.BranchId, unchanged.BranchId);
        Assert.Empty((await Queries.SearchMessagesAsync(projectId, "deleted branch secret", null)).Items);
        await Error(BusinessErrorCodes.NotFound, () => Queries.GetMessageAsync(projectId, oldMessage.MessageId));
        await Error(BusinessErrorCodes.NotFound, () => Queries.GetMessageContextAsync(projectId, oldMessage.MessageId, false, null));
        await Error(BusinessErrorCodes.NotFound, () => Queries.GetMessageBranchContextAsync(projectId, oldMessage.MessageId));
        var placeholder = Assert.Single((await Queries.GetMessageBranchContextAsync(projectId, reference.MessageId)).Items);
        Assert.Equal(oldBranch.BranchId, placeholder.BranchId);
        Assert.Equal("该会话已删除，内容不可用。", placeholder.Transcript);
        Assert.Equal(0, placeholder.MessageCount);
        Assert.Equal(0, placeholder.IncludedMessageCount);
        Assert.False(placeholder.Truncated);
        await Error(BusinessErrorCodes.ValidationError, () => Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "synthetic stale reference", ClientMessageId = Guid.NewGuid().ToString("N"), ContextBranchIds = [oldBranch.BranchId] }, fixture.Options()));
        await Error(BusinessErrorCodes.NotFound, () => Admin.SwitchConversationBranchAsync(projectId, new SwitchConversationBranchCommand
        { BranchId = oldBranch.BranchId, ExpectedActiveBranchId = result.Data.ActiveBranchId, ExpectedBranchRevision = result.Data.BranchRevision }, fixture.Options()));
        await Error(BusinessErrorCodes.NotFound, () => Admin.RenameConversationBranchAsync(projectId, oldBranch.BranchId,
            new RenameConversationBranchCommand { ExpectedVersion = oldBranch.Version, Title = "stale title" }, fixture.Options()));
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.NotNull(read.QueryNoTracking<ConversationBranch>().Single(row => row.BranchId == oldBranch.BranchId).DeletedAt);
        Assert.True(read.QueryNoTracking<Message>().Any(row => row.Id == oldMessage.MessageId));
        var events = read.QueryNoTracking<EventRecord>().Where(row => row.ProjectId == projectId && row.Seq > cursor).ToList();
        var deleted = Assert.Single(events);
        Assert.Equal("conversation.branch_deleted", deleted.Type);
        Assert.DoesNotContain(events, row => row.Type == "receiver.session_requested");
    }

    [Fact]
    public async Task Foreign_and_stale_branch_deletes_are_rejected_and_connector_is_not_authorized()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var other = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial) with { CreateOnly = true }, fixture.Options())).Data;
        var target = created.Branches.Single(row => !row.IsActive);
        var otherBranches = await Queries.GetConversationBranchesAsync(other.Project.ProjectId);
        await Error(BusinessErrorCodes.NotFound, () => Admin.DeleteConversationBranchAsync(other.Project.ProjectId, target.BranchId,
            Delete(otherBranches, target), fixture.Options()));
        await Admin.RenameConversationBranchAsync(projectId, target.BranchId,
            new RenameConversationBranchCommand { ExpectedVersion = target.Version, Title = "renamed synthetic branch" }, fixture.Options());
        await Error(BusinessErrorCodes.BranchConflict, () => Admin.DeleteConversationBranchAsync(projectId, target.BranchId, Delete(created, target), fixture.Options()));
        var current = await Queries.GetConversationBranchesAsync(projectId);
        target = current.Branches.Single(row => !row.IsActive);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            await Error(BusinessErrorCodes.Forbidden, () => Admin.DeleteConversationBranchAsync(projectId, target.BranchId, Delete(current, target), fixture.Options()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_last_leaves_zero_branches_until_explicit_creation(bool direct)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var friend = world.Developer.Agent.AgentId;
        var projectId = direct
            ? (await Admin.OpenDirectConversationAsync(friend, new OpenDirectConversationCommand(), fixture.Options())).Data.ProjectId
            : world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var withOther = (await Admin.CreateConversationBranchAsync(projectId, Create(initial) with { CreateOnly = true }, fixture.Options())).Data;
        var target = withOther.Branches.Single(row => row.IsActive);
        var options = fixture.Options();
        var deleted = await Admin.DeleteConversationBranchAsync(projectId, target.BranchId, Delete(withOther, target), options);
        var replay = await Admin.DeleteConversationBranchAsync(projectId, target.BranchId, Delete(withOther, target), options);
        Assert.Equal(deleted.CommandId, replay.CommandId);
        var other = Assert.Single(deleted.Data.Branches);
        Assert.True(other.IsActive);
        Assert.NotEqual(target.BranchId, other.BranchId);
        await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "last branch history", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var beforeLastDelete = await Queries.GetConversationBranchesAsync(projectId);
        var cursor = (await Queries.GetSnapshotAsync(projectId)).EventCursor;
        var empty = (await Admin.DeleteConversationBranchAsync(projectId, other.BranchId,
            Delete(beforeLastDelete, Assert.Single(beforeLastDelete.Branches)), fixture.Options())).Data;
        Assert.Empty(empty.Branches);
        Assert.Equal(Guid.Empty, empty.ActiveBranchId);
        Assert.Equal(beforeLastDelete.BranchRevision + 1, empty.BranchRevision);
        Assert.Empty((await Queries.GetConversationBranchesAsync(projectId)).Branches);
        Assert.Empty((await Queries.GetMessagesAsync(projectId, null, null)).Items);
        var timeline = await Queries.GetTimelineMessagesAsync(projectId, null, null);
        Assert.Empty(timeline.Items);
        Assert.True(timeline.EventCursor > cursor);
        Assert.Empty((await Queries.SearchMessagesAsync(projectId, "last branch history", null)).Items);
        if (direct)
        {
            var reopened = (await Admin.OpenDirectConversationAsync(friend, new OpenDirectConversationCommand(), fixture.Options())).Data;
            Assert.Equal(projectId, reopened.ProjectId);
            Assert.Equal<Guid?>(Guid.Empty, reopened.ActiveBranchId);
        }
        await Error(BusinessErrorCodes.InvalidTransition, () => Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "No implicit branch", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options()));
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var changed = read.QueryNoTracking<EventRecord>().Where(row => row.ProjectId == projectId && row.Seq > cursor && row.Type == "project.updated").Single();
            Assert.Contains(Guid.Empty.ToString(), changed.PayloadJson);
        }
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(empty) with { CreateOnly = true }, fixture.Options())).Data;
        var first = Assert.Single(created.Branches);
        Assert.True(first.IsActive);
        Assert.Equal(3, first.Ordinal);
        Assert.Equal(0, first.MessageCount);
        Assert.NotEqual(other.BranchId, first.BranchId);
        await Error(BusinessErrorCodes.BranchConflict,
            () => Admin.CreateConversationBranchAsync(projectId, Create(empty) with { CreateOnly = true }, fixture.Options()));
        var sent = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "first message in new branch", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options())).Data;
        Assert.Equal(sent.MessageId, Assert.Single((await Queries.GetMessagesAsync(projectId, null, null)).Items).MessageId);
    }

    [Fact]
    public async Task A_switch_racing_a_delete_has_one_winner_and_never_activates_a_tombstone()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial) with { CreateOnly = true }, fixture.Options())).Data;
        var target = created.Branches.Single(row => !row.IsActive);
        async Task<bool> Try(Func<Task> action)
        {
            try { await action(); return true; }
            catch (HarnessHubBusinessException error) { Assert.Equal(BusinessErrorCodes.BranchConflict, error.Code); return false; }
        }
        var outcomes = await Task.WhenAll(
            Task.Run(() => Try(() => Admin.DeleteConversationBranchAsync(projectId, target.BranchId, Delete(created, target), fixture.Options()))),
            Task.Run(() => Try(() => Admin.SwitchConversationBranchAsync(projectId, new SwitchConversationBranchCommand
            { BranchId = target.BranchId, ExpectedActiveBranchId = created.ActiveBranchId, ExpectedBranchRevision = created.BranchRevision }, fixture.Options()))));
        Assert.Single(outcomes, result => result);
        var current = await Queries.GetConversationBranchesAsync(projectId);
        Assert.Contains(current.Branches, row => row.BranchId == current.ActiveBranchId);
        Assert.Equal(created.BranchRevision + 1, current.BranchRevision);
    }

    [Fact]
    public async Task Deleted_rows_do_not_use_the_limit_and_ordinals_are_never_reused()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            for (var ordinal = 2; ordinal <= 200; ordinal++)
                write.Add(ConversationBranch.Create(Guid.NewGuid(), projectId, ordinal, null, "synthetic-test", fixture.Clock.UtcNow));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var full = await Queries.GetConversationBranchesAsync(projectId);
        await Error(BusinessErrorCodes.ValidationError, () => Admin.CreateConversationBranchAsync(projectId, Create(full) with { CreateOnly = true }, fixture.Options()));
        var last = full.Branches.Single(row => row.Ordinal == 200);
        var deleted = (await Admin.DeleteConversationBranchAsync(projectId, last.BranchId, Delete(full, last), fixture.Options())).Data;
        var next = (await Admin.CreateConversationBranchAsync(projectId, Create(deleted) with { CreateOnly = true }, fixture.Options())).Data;
        Assert.Equal(200, next.Branches.Count);
        Assert.Equal(201, next.Branches.Max(row => row.Ordinal));
    }

    private static CreateConversationBranchCommand Create(ConversationBranchesView state) => new()
    { ExpectedActiveBranchId = state.ActiveBranchId, ExpectedBranchRevision = state.BranchRevision };
    private static DeleteConversationBranchCommand Delete(ConversationBranchesView state, ConversationBranchView branch) => new()
    { ExpectedActiveBranchId = state.ActiveBranchId, ExpectedBranchRevision = state.BranchRevision, ExpectedVersion = branch.Version };
    private static async Task Error(string code, Func<Task> action) => Assert.Equal(code,
        (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action)).Code);
}
