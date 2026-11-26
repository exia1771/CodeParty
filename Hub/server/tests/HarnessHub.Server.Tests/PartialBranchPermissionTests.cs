using HarnessHub.Application.Events;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Receivers;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Common_permission_updates_supported_members_without_changing_unsupported_or_unreported_routes(bool reportUnsupported)
    {
        var supported = await RouteAsync(true);
        supported.PermissionModes = supported.LivePermissionModes = true;
        await PermissionReportAsync(supported, "workspace_write");
        var lead = supported.World.Lead;
        await Admin.InviteProjectMembersAsync(supported.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = lead.Agent.AgentId, ConnectorId = lead.Connector.ConnectorId }] }, fixture.Options());
        var member = (await Queries.GetMembersAsync(supported.ProjectId)).Members.Single(item => item.AgentId == lead.Agent.AgentId);
        var unsupported = new Route
        {
            World = supported.World with { Developer = lead }, ProjectId = supported.ProjectId,
            MembershipId = member.MembershipId, Binding = member.Workspace!
        };
        if (reportUnsupported) await ReportAsync(unsupported, true);
        var branch = supported.Binding.BranchId!.Value;
        var selected = (await Admin.SetBranchPermissionDefaultAsync(supported.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = 0, ResetMemberOverrides = true }, fixture.Options())).Data;
        var changed = selected.Members.Single(item => item.MembershipId == supported.MembershipId).Workspace!;
        var skipped = selected.Members.Single(item => item.MembershipId == unsupported.MembershipId);
        Assert.Equal("full_access", changed.PermissionMode);
        Assert.Equal(1, changed.PermissionRevision);
        Assert.Equal(supported.Binding.Generation, changed.Generation);
        Assert.Equal(supported.Binding.RequestId, changed.RequestId);
        Assert.Equal(supported.Binding.HistoryAfterEventSeq, changed.HistoryAfterEventSeq);
        Assert.Equal("workspace_write", changed.Applied!.PermissionMode);
        Assert.Equal("full_access", skipped.EffectivePermissionMode);
        Assert.Equal("unavailable", skipped.State);
        Assert.Equal(reportUnsupported ? "session_permissions_unsupported" : "capability_unreported", skipped.ReasonCode);
        AssertImplicitUnchanged(unsupported.Binding, skipped.Workspace!);
        if (reportUnsupported) AssertImplicitUnchanged(unsupported.Binding, Assert.Single(await IntentsAsync(unsupported)).Workspace);
        Assert.Equal(1, Assert.Single(await IntentsAsync(supported)).Workspace.PermissionRevision);
        Assert.Equal(1, Assert.Single(await IntentsAsync(supported)).Workspace.PermissionRevision);
        if (!reportUnsupported)
        {
            unsupported.PermissionModes = unsupported.LivePermissionModes = true;
            await PermissionReportAsync(unsupported, "workspace_write");
            var newlySupported = (await Admin.GetBranchPermissionSettingsAsync(supported.ProjectId, branch)).Members.Single(item => item.MembershipId == unsupported.MembershipId);
            Assert.Equal("full_access", newlySupported.Workspace!.PermissionMode);
            Assert.Equal(1, newlySupported.Workspace.PermissionRevision);
            Assert.Equal("pending", newlySupported.State);
        }
    }

    [Fact]
    public async Task Unsupported_common_mode_does_not_break_natural_opening_and_later_capability_report_applies_it_once()
    {
        var route = await RouteAsync(true);
        var branch = await CreateBranchAsync(route.ProjectId);
        var policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = 0, ResetMemberOverrides = true }, fixture.Options())).Data;
        Assert.Equal("unavailable", policy.Members.Single(item => item.MembershipId == route.MembershipId).State);
        Assert.Empty(await RowsAsync(route));
        await SendAsync(route, "Fixed mixed capability natural opening", branch);
        var opened = Assert.Single(await RowsAsync(route));
        Assert.Null(opened.PermissionMode);
        Assert.Equal(0, opened.PermissionRevision);
        await ReportAsync(route, true, [Element(opened, branch)]);
        var initial = (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == branch).Workspace;
        Assert.Null(initial.PermissionModeExplicit);
        Assert.Equal(0, initial.PermissionRevision);
        route.PermissionModes = route.LivePermissionModes = true;
        using var controls = fixture.GetService<IEventNotifier>().Subscribe(EventNotifier.ReceiverWorkspaceChannel);
        await ReportAsync(route, true, [Element(opened, branch)]);
        Assert.True(controls.Reader.TryRead(out _), "A newly applicable permission must wake the existing workspace stream.");
        Assert.Equal(1, Assert.Single(await RowsAsync(route)).PermissionRevision);
        var pending = (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == branch).Workspace;
        var repeated = (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == branch).Workspace;
        Assert.Equal("full_access", pending.PermissionMode);
        Assert.True(pending.PermissionModeExplicit);
        Assert.Equal(1, pending.PermissionRevision);
        Assert.Equal(pending.PermissionRevision, repeated.PermissionRevision);
        Assert.Equal(initial.Generation, pending.Generation);
        Assert.Equal(initial.RequestId, pending.RequestId);
        Assert.Equal(initial.HistoryAfterEventSeq, pending.HistoryAfterEventSeq);
        Assert.Equal("pending", (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch)).Members.Single(item => item.MembershipId == route.MembershipId).State);
        await ReportAsync(route, true, [Element(opened, branch)]);
        Assert.False(controls.Reader.TryRead(out _), "An unchanged capability report must not create another control request.");
        opened = Assert.Single(await RowsAsync(route));
        var confirmation = Element(opened, branch);
        await ReportAsync(route, true, [confirmation with
        {
            Workspace = confirmation.Workspace! with
            {
                PermissionMode = "full_access",
                PermissionChange = new ReceiverPermissionChange { Revision = pending.PermissionRevision, State = "applied", PermissionMode = "full_access" }
            }
        }]);
        Assert.Equal("applied", (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch)).Members.Single(item => item.MembershipId == route.MembershipId).State);
    }

    [Fact]
    public async Task Session_only_receiver_keeps_its_current_policy_until_an_independent_new_session_request()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = route.Binding.BranchId!.Value;
        var selected = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = 0, ResetMemberOverrides = true }, fixture.Options())).Data;
        var member = selected.Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("next_session", member.State);
        Assert.Equal("live_permissions_unsupported", member.ReasonCode);
        Assert.Equal("workspace_write", member.Workspace!.PermissionMode);
        Assert.Equal(0, member.Workspace.PermissionRevision);
        Assert.Equal(route.Binding.Generation, member.Workspace.Generation);
        Assert.Equal(0, Assert.Single(await IntentsAsync(route)).Workspace.PermissionRevision);
        route.Binding = (await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand
        { MembershipId = route.MembershipId, BranchId = branch, ExpectedGeneration = route.Binding.Generation }, fixture.Options())).Data;
        Assert.Equal("full_access", route.Binding.PermissionMode);
        Assert.Equal(0, route.Binding.PermissionRevision);
        await PermissionReportAsync(route, "full_access");
        Assert.Equal("applied", (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch)).Members.Single(item => item.MembershipId == route.MembershipId).State);
    }

    [Fact]
    public async Task Live_only_receiver_accepts_common_mode_in_ready_session_but_does_not_inherit_it_when_reopened()
    {
        var route = await RouteAsync(true);
        route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed live-only first opening", branch);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, branch)]);
        var policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = 0, ResetMemberOverrides = true }, fixture.Options())).Data;
        var changed = policy.Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.True(changed.LiveChangeAvailable);
        Assert.Equal("full_access", changed.Workspace!.PermissionMode);
        Assert.Equal(1, changed.Workspace.PermissionRevision);
        await Admin.CloseBranchSessionsForRestartAsync();
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "workspace_write", ExpectedVersion = policy.Version, ResetMemberOverrides = true }, fixture.Options())).Data;
        var closed = policy.Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("unavailable", closed.State);
        Assert.Equal("session_permissions_unsupported", closed.ReasonCode);
        Assert.Equal(1, closed.Workspace!.PermissionRevision);
        await SendAsync(route, "Fixed live-only later opening", branch);
        var reopened = Assert.Single(await RowsAsync(route));
        Assert.Equal(row.SessionGeneration + 1, reopened.SessionGeneration);
        Assert.Null(reopened.PermissionMode);
        Assert.Equal(0, reopened.PermissionRevision);
        var intent = (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == branch).Workspace;
        Assert.Null(intent.PermissionModeExplicit);
        Assert.Equal(0, intent.PermissionRevision);
    }

    private static void AssertImplicitUnchanged(ReceiverWorkspaceView before, ReceiverWorkspaceView after)
    {
        Assert.Equal("workspace_write", after.PermissionMode);
        Assert.Null(after.PermissionModeExplicit);
        Assert.Equal(before.PermissionRevision, after.PermissionRevision);
        Assert.Equal(before.Generation, after.Generation);
        Assert.Equal(before.RequestId, after.RequestId);
        Assert.Equal(before.HistoryAfterEventSeq, after.HistoryAfterEventSeq);
    }
}
