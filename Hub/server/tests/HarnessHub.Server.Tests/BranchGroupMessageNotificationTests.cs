using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Fact]
    public async Task Ambient_delivery_uses_the_message_branch_and_legacy_setting_tracks_the_primary()
    {
        var route = await RouteAsync(branchSessions: true);
        var projectId = route.ProjectId;
        var original = (await Queries.GetConversationBranchesAsync(projectId)).Branches.Single();
        var otherId = await CreateBranchAsync(projectId);
        var other = (await Queries.GetConversationBranchesAsync(projectId)).Branches.Single(item => item.BranchId == otherId);
        Assert.False(original.NotifyUnmentionedMembers);
        Assert.False(other.NotifyUnmentionedMembers);
        var initialProject = (await Queries.GetSnapshotAsync(projectId)).Project;

        var command = new UpdateConversationBranchSettingsCommand { ExpectedVersion = other.Version, NotifyUnmentionedMembers = true };
        var options = fixture.Options();
        var enabled = await Admin.UpdateConversationBranchSettingsAsync(projectId, otherId, command, options);
        Assert.True(enabled.Data.NotifyUnmentionedMembers);
        Assert.Equal(other.Version + 1, enabled.Data.Version);
        var replay = await Admin.UpdateConversationBranchSettingsAsync(projectId, otherId, command, options);
        Assert.Equal(enabled.CommandId, replay.CommandId);
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Admin.UpdateConversationBranchSettingsAsync(projectId, otherId,
            command with { NotifyUnmentionedMembers = false }, fixture.Options()));
        var noChange = await Admin.UpdateConversationBranchSettingsAsync(projectId, otherId,
            command with { ExpectedVersion = enabled.Data.Version }, fixture.Options());
        Assert.Equal(enabled.Data.Version, noChange.Data.Version);

        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var change = Assert.Single(read.QueryNoTracking<EventRecord>().Where(item => item.CausedByCommandId == enabled.CommandId));
            Assert.Equal("conversation.branch_updated", change.Type);
            using var json = JsonDocument.Parse(change.PayloadJson);
            Assert.Equal(otherId, json.RootElement.GetProperty("branch_id").GetGuid());
            Assert.Equal(enabled.Data.Version, json.RootElement.GetProperty("version").GetInt32());
            Assert.True(json.RootElement.GetProperty("notify_unmentioned_members").GetBoolean());
            Assert.False(read.QueryNoTracking<EventRecord>().Any(item => item.CausedByCommandId == noChange.CommandId));
        }
        var afterInactiveEdit = (await Queries.GetSnapshotAsync(projectId)).Project;
        Assert.Equal(initialProject.Version, afterInactiveEdit.Version);
        Assert.False(afterInactiveEdit.NotifyUnmentionedMembers);

        async Task<Guid?> SendWithoutMentionAsync(Guid? branchId)
        {
            var sent = await Commands.SendMessageAsync(projectId, Message("Fixed unmentioned message", branchId), fixture.Options());
            return await InboxBranchAsync(route, sent.Data.MessageId, require: false);
        }
        Assert.Null(await SendWithoutMentionAsync(null));
        Assert.Equal(otherId, await SendWithoutMentionAsync(otherId));

        var legacy = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        { ExpectedVersion = initialProject.Version, NotifyUnmentionedMembers = true }, fixture.Options());
        var offId = await CreateBranchAsync(projectId);
        var branches = await Queries.GetConversationBranchesAsync(projectId);
        var originalEnabled = branches.Branches.Single(item => item.BranchId == original.BranchId);
        Assert.True(originalEnabled.NotifyUnmentionedMembers);
        Assert.Equal(original.Version + 1, originalEnabled.Version);
        Assert.True(branches.Branches.Single(item => item.BranchId == otherId).NotifyUnmentionedMembers);
        Assert.False(branches.Branches.Single(item => item.BranchId == offId).NotifyUnmentionedMembers);
        Assert.Equal(original.BranchId, await SendWithoutMentionAsync(null));
        Assert.Null(await SendWithoutMentionAsync(offId));

        await Admin.SwitchConversationBranchAsync(projectId, new SwitchConversationBranchCommand
        { BranchId = otherId, ExpectedActiveBranchId = branches.ActiveBranchId, ExpectedBranchRevision = branches.BranchRevision }, fixture.Options());
        var switched = (await Queries.GetSnapshotAsync(projectId)).Project;
        Assert.True(switched.NotifyUnmentionedMembers);
        Assert.Equal(legacy.Data.Version + 1, switched.Version);
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        { ExpectedVersion = legacy.Data.Version, NotifyUnmentionedMembers = false }, fixture.Options()));
        await Admin.UpdateConversationBranchSettingsAsync(projectId, otherId,
            command with { ExpectedVersion = enabled.Data.Version, NotifyUnmentionedMembers = false }, fixture.Options());
        var afterPrimaryEdit = (await Queries.GetSnapshotAsync(projectId)).Project;
        Assert.False(afterPrimaryEdit.NotifyUnmentionedMembers);
        Assert.Equal(switched.Version + 1, afterPrimaryEdit.Version);
        Assert.Null(await SendWithoutMentionAsync(null));
        Assert.Equal(original.BranchId, await SendWithoutMentionAsync(original.BranchId));
    }

    [Fact]
    public async Task Branch_message_setting_rejects_direct_deleted_foreign_and_non_admin_requests()
    {
        var route = await RouteAsync(branchSessions: true);
        var projectId = route.ProjectId;
        var otherId = await CreateBranchAsync(projectId);
        var branches = await Queries.GetConversationBranchesAsync(projectId);
        var other = branches.Branches.Single(item => item.BranchId == otherId);
        var command = new UpdateConversationBranchSettingsCommand { ExpectedVersion = other.Version, NotifyUnmentionedMembers = false };
        var direct = (await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = route.World.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        var directBranchId = (await Queries.GetConversationBranchesAsync(direct.ProjectId)).ActiveBranchId;
        await ErrorAsync(BusinessErrorCodes.InvalidTransition, () => Admin.UpdateConversationBranchSettingsAsync(direct.ProjectId,
            directBranchId, command, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.UpdateConversationBranchSettingsAsync(projectId,
            directBranchId, command, fixture.Options()));
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            await ErrorAsync(BusinessErrorCodes.Forbidden, () => Admin.UpdateConversationBranchSettingsAsync(projectId,
                otherId, command, fixture.Options()));

        await Admin.DeleteConversationBranchAsync(projectId, otherId, new DeleteConversationBranchCommand
        { ExpectedVersion = other.Version, ExpectedActiveBranchId = branches.ActiveBranchId, ExpectedBranchRevision = branches.BranchRevision }, fixture.Options());
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.UpdateConversationBranchSettingsAsync(projectId,
            otherId, command, fixture.Options()));
    }
}
