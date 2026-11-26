using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>
/// 2026-11-08 group avatars: a custom reference lives on the group, an omitted field keeps it, an empty
/// string restores the friends montage, and only ordinary groups may carry one.
/// </summary>
public sealed class GroupAvatarTests : IClassFixture<ServerTestFixture>
{
    private static readonly string AvatarRef = "avatar:" + new string('a', 32) + ".png";

    private readonly ServerTestFixture fixture;

    public GroupAvatarTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Custom_avatar_is_set_kept_through_other_edits_and_cleared_only_when_asked()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;

        // Existing groups have no custom avatar; the desktop then draws the friends montage.
        Assert.Null((await Queries.GetSnapshotAsync(projectId)).Project.AvatarRef);

        var set = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = world.Project.Version,
            AvatarRef = AvatarRef
        }, fixture.Options());
        Assert.Equal(AvatarRef, set.Data.AvatarRef);
        Assert.Equal(world.Project.Version + 1, set.Data.Version);
        Assert.Equal(AvatarRef, (await Queries.GetSnapshotAsync(projectId)).Project.AvatarRef);

        // Editing only the name omits avatar_ref: the saved picture must survive.
        var renamed = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = set.Data.Version,
            Name = "重命名后的群"
        }, fixture.Options());
        Assert.Equal(AvatarRef, renamed.Data.AvatarRef);
        Assert.Equal("重命名后的群", renamed.Data.Name);

        // Editing only the folder also keeps it.
        var folder = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = renamed.Data.Version,
            Repository = "D:\\Groups\\avatars"
        }, fixture.Options());
        Assert.Equal(AvatarRef, folder.Data.AvatarRef);

        // An explicit empty string restores the default montage.
        var cleared = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = folder.Data.Version,
            AvatarRef = string.Empty
        }, fixture.Options());
        Assert.Null(cleared.Data.AvatarRef);
        Assert.Null((await Queries.GetSnapshotAsync(projectId)).Project.AvatarRef);

        // Setting it again persists for later reads (restart / reconnect read the same projection).
        var again = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = cleared.Data.Version,
            AvatarRef = AvatarRef
        }, fixture.Options());
        Assert.Equal(AvatarRef, again.Data.AvatarRef);
        Assert.Equal(AvatarRef, (await Queries.GetProjectsAsync()).Projects.Single(project => project.ProjectId == projectId).AvatarRef);
    }

    [Fact]
    public async Task Avatar_changes_are_rejected_for_direct_conversations_and_stale_versions()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var set = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = world.Project.Version,
            AvatarRef = AvatarRef
        }, fixture.Options());

        // A stale version must not overwrite the picture another save just wrote.
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = world.Project.Version,
            AvatarRef = string.Empty
        }, fixture.Options()));
        Assert.Equal(AvatarRef, (await Queries.GetSnapshotAsync(projectId)).Project.AvatarRef);
        Assert.Equal(set.Data.Version, (await Queries.GetSnapshotAsync(projectId)).Project.Version);

        var direct = await Admin.OpenDirectConversationAsync(world.Lead.Agent.AgentId, new OpenDirectConversationCommand
        {
            ConnectorId = world.Lead.Connector.ConnectorId
        }, fixture.Options());
        await ErrorAsync(BusinessErrorCodes.InvalidTransition, () => Admin.UpdateProjectAsync(direct.Data.ProjectId, new UpdateProjectCommand
        {
            ExpectedVersion = direct.Data.Version,
            AvatarRef = AvatarRef
        }, fixture.Options()));
        Assert.Null((await Queries.GetSnapshotAsync(direct.Data.ProjectId)).Project.AvatarRef);
    }

    [Fact]
    public async Task Avatar_reference_is_bounded_and_old_groups_stay_compatible()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        Assert.Null(world.Project.AvatarRef);

        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = world.Project.Version,
            AvatarRef = "avatar:" + new string('b', 600) + ".png"
        }, fixture.Options()));

        // Whitespace means "restore the default" rather than a stored blank reference.
        var blank = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = world.Project.Version,
            AvatarRef = "   "
        }, fixture.Options());
        Assert.Null(blank.Data.AvatarRef);
    }

    private static async Task ErrorAsync(string code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action)).Code);
}
