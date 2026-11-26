using System.Net;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Fact]
    public async Task Branch_permission_policy_updates_only_followers_clear_restores_default_and_new_members_inherit()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = route.Binding.BranchId!.Value;
        var originalGeneration = route.Binding.Generation;
        var policy = await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch);
        Assert.Equal(0, policy.Version);
        var key = fixture.Options();
        var full = new SetBranchPermissionDefaultCommand { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = policy.Version };
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, full, key)).Data;
        Assert.Equal(1, policy.Version);
        Assert.Equal(policy.Version, (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, full, key)).Data.Version);
        Assert.Equal(2, policy.FollowerCount);
        var follower = policy.Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("pending", follower.State);
        Assert.Equal("workspace_write", follower.Workspace?.Applied?.PermissionMode);
        Assert.True(follower.Workspace?.PermissionModeExplicit);
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.SetBranchPermissionDefaultAsync(route.ProjectId, full, fixture.Options()));
        policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = route.MembershipId, PermissionMode = "workspace_write", ExpectedVersion = policy.Version }, fixture.Options())).Data;
        var overrideRevision = policy.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionRevision;
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, full with { ExpectedVersion = policy.Version, PermissionMode = "workspace_write" }, fixture.Options())).Data;
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, full with { ExpectedVersion = policy.Version }, fixture.Options())).Data;
        Assert.Equal(overrideRevision, policy.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionRevision);
        Assert.Equal(1, policy.OverrideCount);
        policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = route.MembershipId, PermissionMode = null, ExpectedVersion = policy.Version }, fixture.Options())).Data;
        Assert.Equal(0, policy.OverrideCount);
        Assert.Equal("full_access", policy.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionMode);
        Assert.Equal(originalGeneration, await BaseGenerationAsync(route));
        var newcomer = (await Admin.CreateAgentAsync(route.World.Team.TeamId, new CreateAgentCommand
        { Name = "Fixed new follower", Responsibilities = "Fixed synthetic policy test", Permissions = ["messages.send"] }, fixture.Options())).Data;
        var connection = await fixture.ConnectAsync(newcomer, route.ProjectId);
        var invited = await Admin.InviteProjectMembersAsync(route.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = newcomer.AgentId, ConnectorId = connection.Connector.ConnectorId }] }, fixture.Options());
        var fresh = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.AgentId == newcomer.AgentId);
        // The shared preference is inherited durably, but an unreported receiver
        // must first declare support before it receives an explicit native mode.
        Assert.Equal("workspace_write", fresh.Workspace!.PermissionMode);
        Assert.Null(fresh.Workspace.PermissionModeExplicit);
        Assert.Equal(0, fresh.Workspace.Generation);
        var newFollower = (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch)).Members.Single(item => item.MembershipId == fresh.MembershipId);
        Assert.True(newFollower.FollowsSession);
        Assert.Equal("full_access", newFollower.EffectivePermissionMode);
        Assert.Equal("capability_unreported", newFollower.ReasonCode);
    }

    [Fact]
    public async Task Unopened_and_closed_branch_policies_do_not_activate_sessions_and_survive_the_next_opening()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = await CreateBranchAsync(route.ProjectId);
        var policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = 0 }, fixture.Options())).Data;
        Assert.Empty(await RowsAsync(route));
        Assert.Equal("next_session", policy.Members.Single(item => item.MembershipId == route.MembershipId).State);
        await SendAsync(route, "Fixed explicit policy branch opening", branch);
        var row = Assert.Single(await RowsAsync(route));
        Assert.Equal("full_access", row.PermissionMode);
        Assert.Equal(0, row.PermissionRevision);
        await Admin.CloseBranchSessionsForRestartAsync();
        var closedGeneration = row.SessionGeneration;
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "workspace_write", ExpectedVersion = policy.Version }, fixture.Options())).Data;
        var closed = Assert.Single(await RowsAsync(route));
        Assert.NotNull(closed.SessionClosedAt);
        Assert.Equal(closedGeneration, closed.SessionGeneration);
        Assert.Equal("next_session", policy.Members.Single(item => item.MembershipId == route.MembershipId).State);
        await SendAsync(route, "Fixed later policy branch opening", branch);
        var reopened = Assert.Single(await RowsAsync(route));
        Assert.Equal(closedGeneration + 1, reopened.SessionGeneration);
        Assert.Equal("workspace_write", reopened.PermissionMode);
        Assert.Equal(0, reopened.PermissionRevision);
    }

    [Fact]
    public async Task Offline_policy_reconciles_after_connector_state_reset_and_workspace_reads_keep_one_revision()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = route.Binding.BranchId!.Value;
        using (var release = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversRelease,
            System.Text.Json.JsonSerializer.SerializeToElement(new ReceiverReleaseCommand { InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId }, HarnessHub.Contracts.Serialization.HarnessJson.Options), ReceiverKeys.Release(route.InstanceId)))
            Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        var policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = 0 }, fixture.Options())).Data;
        Assert.NotEqual("applied", policy.Members.Single(item => item.MembershipId == route.MembershipId).State);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var member = write.Query<ProjectMember>().Single(item => item.MembershipId == route.MembershipId);
            // Exercise the same domain reset performed when a receiver is replaced.
            member.SelectParticipationConnector(Guid.NewGuid());
            member.SelectParticipationConnector(route.World.Developer.Connector.ConnectorId);
            Assert.Null(member.PermissionMode);
            await write.SaveChangesAsync(CancellationToken.None); await write.CommitAsync(CancellationToken.None);
        }
        // Reconnect with the old report's actual mode missing; a new desired revision
        // must be discoverable before a native session has acknowledged it.
        await ReportAsync(route, true);
        var first = Assert.Single(await IntentsAsync(route)).Workspace;
        var second = Assert.Single(await IntentsAsync(route)).Workspace;
        Assert.Equal("full_access", first.PermissionMode);
        Assert.True(first.PermissionModeExplicit);
        Assert.Equal(first.PermissionRevision, second.PermissionRevision);
        Assert.Equal(1, first.PermissionRevision);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var stored = read.QueryNoTracking<ProjectMember>().Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("full_access", stored.PermissionMode);
        Assert.Equal(first.PermissionRevision, stored.PermissionRevision);
    }

    [Fact]
    public async Task Legacy_live_only_controller_and_native_permission_CAS_preserve_override_and_confirm_actual_state()
    {
        var route = await RouteAsync(true);
        route.LivePermissionModes = true; // Deliberately no session_permission_modes.
        await PermissionReportAsync(route, "workspace_write");
        var request = PermissionRequest(route, route.Binding, "full_access");
        var selected = (await Admin.RequestReceiverPermissionModeAsync(route.ProjectId, request, fixture.Options())).Data;
        var policy = await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, route.Binding.BranchId!.Value);
        Assert.Equal(1, policy.Version);
        var member = policy.Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("full_access", member.OverridePermissionMode);
        Assert.True(member.LiveChangeAvailable);
        Assert.Equal("pending", member.State);
        await PermissionReportAsync(route, "full_access", new ReceiverPermissionChange { Revision = selected.PermissionRevision, State = "applied", PermissionMode = "full_access" });
        member = (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, route.Binding.BranchId.Value)).Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("applied", member.State);
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = route.Binding.BranchId.Value, PermissionMode = "workspace_write", ExpectedVersion = 0 }, fixture.Options()));
    }

    [Fact]
    public async Task Explicit_same_mode_policy_retries_only_failed_targets_and_query_reconciliation_never_retries()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = route.Binding.BranchId!.Value;
        var command = new SetBranchPermissionDefaultCommand { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = 0 };
        var policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, command, fixture.Options())).Data;
        await PermissionReportAsync(route, null, new ReceiverPermissionChange { Revision = 1, State = "failed", ErrorCode = "native_unconfirmed" });
        Assert.Equal(1, Assert.Single(await IntentsAsync(route)).Workspace.PermissionRevision);
        Assert.Equal(1, Assert.Single(await IntentsAsync(route)).Workspace.PermissionRevision);
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, command with { ExpectedVersion = policy.Version }, fixture.Options())).Data;
        Assert.Equal(2, policy.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionRevision);
        await PermissionReportAsync(route, null, new ReceiverPermissionChange { Revision = 2, State = "failed", ErrorCode = "native_unconfirmed" });
        policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = route.MembershipId, PermissionMode = "full_access", ExpectedVersion = policy.Version }, fixture.Options())).Data;
        Assert.Equal(3, policy.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionRevision);
        await PermissionReportAsync(route, null, new ReceiverPermissionChange { Revision = 3, State = "failed", ErrorCode = "native_unconfirmed" });
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, command with { ExpectedVersion = policy.Version }, fixture.Options())).Data;
        Assert.Equal(3, policy.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionRevision);
    }
}
