using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Application.Serialization;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class BrowseConversationTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Browsing_inactive_branch_pages_and_threads_never_changes_execution_state()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var first = await Send(projectId, "synthetic earlier history");
        var second = await Send(projectId, "synthetic later history");
        var reply = await Send(projectId, "synthetic thread reply", second);
        var active = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedActiveBranchId = initial.ActiveBranchId, ExpectedBranchRevision = initial.BranchRevision }, fixture.Options())).Data;
        var currentMessage = await Send(projectId, "synthetic current history");
        var cursor = (await Queries.GetSnapshotAsync(projectId)).EventCursor;
        var workspace = (await Queries.GetMembersAsync(projectId)).Members.Single(row => row.AgentId == world.Developer.Agent.AgentId).Workspace!;
        var options = fixture.GetService<HarnessHubServerOptions>();
        var pageSize = options.PageSize;
        try
        {
            options.PageSize = 1;
            var page = await Queries.GetBranchMessagesAsync(projectId, initial.ActiveBranchId, null, null);
            Assert.Equal(second, Assert.Single(page.Items).MessageId);
            Assert.NotNull(page.NextCursor);
            await Error(BusinessErrorCodes.BranchConflict, () => Queries.GetBranchMessagesAsync(projectId,
                initial.ActiveBranchId, CursorCodec.Encode(fixture.Clock.UtcNow, second), null));
            var older = await Queries.GetBranchMessagesAsync(projectId, initial.ActiveBranchId, page.NextCursor, null);
            Assert.Equal(first, Assert.Single(older.Items).MessageId);
            Assert.Null(older.NextCursor);
            await Error(BusinessErrorCodes.BranchConflict, () => Queries.GetBranchMessagesAsync(projectId, active.ActiveBranchId, page.NextCursor, null));
            await Error(BusinessErrorCodes.BranchConflict, () => Queries.GetMessagesAsync(projectId, page.NextCursor, null));
            await Error(BusinessErrorCodes.BranchConflict, () => Queries.GetBranchMessagesAsync(projectId, initial.ActiveBranchId, null, currentMessage));
            await Error(BusinessErrorCodes.InvalidCursor, () => Queries.GetBranchMessagesAsync(projectId, initial.ActiveBranchId, "bad", null));
            options.PageSize = 10;
            var thread = await Queries.GetBranchMessagesAsync(projectId, initial.ActiveBranchId, null, second);
            Assert.Equal(new[] { second, reply }, thread.Items.Select(row => row.MessageId));
        }
        finally { options.PageSize = pageSize; }

        var unchanged = await Queries.GetConversationBranchesAsync(projectId);
        Assert.Equal(active.ActiveBranchId, unchanged.ActiveBranchId);
        Assert.Equal(active.BranchRevision, unchanged.BranchRevision);
        var after = (await Queries.GetMembersAsync(projectId)).Members.Single(row => row.AgentId == world.Developer.Agent.AgentId).Workspace!;
        Assert.Equal(workspace.Generation, after.Generation);
        Assert.Equal(workspace.RequestId, after.RequestId);
        Assert.Equal(workspace.BranchId, after.BranchId);
        Assert.Equal(cursor, (await Queries.GetSnapshotAsync(projectId)).EventCursor);
    }

    [Fact]
    public async Task Browsing_requires_desktop_and_existing_undeleted_branch_in_the_project()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var other = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var created = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { CreateOnly = true, ExpectedActiveBranchId = initial.ActiveBranchId, ExpectedBranchRevision = initial.BranchRevision }, fixture.Options())).Data;
        var target = created.Branches.Single(row => !row.IsActive);
        await Error(BusinessErrorCodes.NotFound, () => Queries.GetBranchMessagesAsync(other.Project.ProjectId, target.BranchId, null, null));
        await Error(BusinessErrorCodes.NotFound, () => Queries.GetBranchMessagesAsync(projectId, target.BranchId, null, Guid.NewGuid()));
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            await Error(BusinessErrorCodes.Forbidden, () => Queries.GetBranchMessagesAsync(projectId, target.BranchId, null, null));
        await Admin.DeleteConversationBranchAsync(projectId, target.BranchId, new DeleteConversationBranchCommand
        { ExpectedActiveBranchId = created.ActiveBranchId, ExpectedBranchRevision = created.BranchRevision, ExpectedVersion = target.Version }, fixture.Options());
        await Error(BusinessErrorCodes.NotFound, () => Queries.GetBranchMessagesAsync(projectId, target.BranchId, null, null));
    }

    [Fact]
    public async Task Group_preference_defaults_to_browsing_and_persists_with_version_checks_without_switching()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        Assert.False(world.Project.SwitchHarnessOnBranchView);
        var projectId = world.Project.ProjectId;
        var branches = await Queries.GetConversationBranchesAsync(projectId);
        var updated = (await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        { ExpectedVersion = world.Project.Version, SwitchHarnessOnBranchView = true }, fixture.Options())).Data;
        Assert.True(updated.SwitchHarnessOnBranchView);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            Assert.True(read.QueryNoTracking<Project>().Single(row => row.Id == projectId).SwitchHarnessOnBranchView);
        var noChange = (await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        { ExpectedVersion = updated.Version }, fixture.Options())).Data;
        Assert.Equal(updated.Version, noChange.Version);
        Assert.True(noChange.SwitchHarnessOnBranchView);
        await Error(BusinessErrorCodes.VersionConflict, () => Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        { ExpectedVersion = world.Project.Version, SwitchHarnessOnBranchView = false }, fixture.Options()));
        Assert.Equal(branches.BranchRevision, (await Queries.GetConversationBranchesAsync(projectId)).BranchRevision);
        Assert.Equal(branches.ActiveBranchId, (await Queries.GetConversationBranchesAsync(projectId)).ActiveBranchId);
        var direct = (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        await Error(BusinessErrorCodes.InvalidTransition, () => Admin.UpdateProjectAsync(direct.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = direct.Version, SwitchHarnessOnBranchView = true }, fixture.Options()));
    }

    private async Task<Guid> Send(Guid projectId, string body, Guid? parent = null) =>
        (await fixture.GetService<ICommandService>().SendMessageAsync(projectId,
            new SendMessageCommand { Body = body, ParentMessageId = parent, ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options())).Data.MessageId;

    private static async Task Error(string code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action)).Code);
}
