using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Fact]
    public async Task Unified_permission_selection_clears_only_target_branch_overrides_and_keeps_actual_receipts_until_confirmed()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = route.Binding.BranchId!.Value;
        var policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = route.MembershipId, PermissionMode = "full_access", ExpectedVersion = 0 }, fixture.Options())).Data;
        await PermissionReportAsync(route, "full_access", new ReceiverPermissionChange { Revision = 1, State = "applied", PermissionMode = "full_access" });
        var otherMember = policy.Members.Single(item => item.MembershipId != route.MembershipId);
        policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = otherMember.MembershipId, PermissionMode = "full_access", ExpectedVersion = policy.Version }, fixture.Options())).Data;
        var otherBranch = await CreateBranchAsync(route.ProjectId);
        await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = otherBranch, MembershipId = route.MembershipId, PermissionMode = "full_access", ExpectedVersion = 0 }, fixture.Options());
        var request = new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "workspace_write", ExpectedVersion = policy.Version, ResetMemberOverrides = true };
        var key = fixture.Options();
        var selected = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, request, key)).Data;
        Assert.Equal(policy.Version + 1, selected.Version);
        Assert.Equal(0, selected.OverrideCount);
        Assert.Equal(selected.Members.Count, selected.FollowerCount);
        Assert.All(selected.Members, item => { Assert.True(item.FollowsSession); Assert.Equal("workspace_write", item.EffectivePermissionMode); });
        var member = selected.Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("pending", member.State);
        Assert.Equal("full_access", member.Workspace!.Applied!.PermissionMode);
        Assert.Equal("workspace_write", member.Workspace.PermissionMode);
        Assert.Equal(2, member.Workspace.PermissionRevision);
        Assert.Equal(route.Binding.Generation, member.Workspace.Generation);
        Assert.Equal(route.Binding.RequestId, member.Workspace.RequestId);
        Assert.Equal(route.Binding.HistoryAfterEventSeq, member.Workspace.HistoryAfterEventSeq);
        var replay = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, request, key)).Data;
        Assert.Equal(selected.Version, replay.Version);
        Assert.Equal(member.Workspace.PermissionRevision, replay.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionRevision);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => Admin.SetBranchPermissionDefaultAsync(route.ProjectId, request with { ResetMemberOverrides = false }, key));
        var unchanged = await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, otherBranch);
        Assert.Equal(1, unchanged.OverrideCount);
        Assert.Equal("full_access", unchanged.Members.Single(item => item.MembershipId == route.MembershipId).OverridePermissionMode);
        await PermissionReportAsync(route, "workspace_write", new ReceiverPermissionChange { Revision = 2, State = "applied", PermissionMode = "workspace_write" });
        member = (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch)).Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("applied", member.State);
    }

    [Fact]
    public async Task Unified_permission_selection_removes_unopened_override_and_natural_opening_inherits_common_mode()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = await CreateBranchAsync(route.ProjectId);
        var policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = route.MembershipId, PermissionMode = "workspace_write", ExpectedVersion = 0 }, fixture.Options())).Data;
        Assert.Empty(await RowsAsync(route));
        policy = (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "full_access", ExpectedVersion = policy.Version, ResetMemberOverrides = true }, fixture.Options())).Data;
        Assert.Empty(await RowsAsync(route));
        Assert.Equal(0, policy.OverrideCount);
        Assert.Equal("next_session", policy.Members.Single(item => item.MembershipId == route.MembershipId).State);
        await SendAsync(route, "Fixed natural unified permission opening", branch);
        var opened = Assert.Single(await RowsAsync(route));
        Assert.Equal("full_access", opened.PermissionMode);
        Assert.Equal(0, opened.PermissionRevision);
        Assert.Null(opened.WorkspaceReceiptJson);
    }

    [Fact]
    public async Task Unified_permission_selection_serializes_racing_CAS_writes_and_does_not_clear_on_rejected_requests()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = route.Binding.BranchId!.Value;
        var policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = route.MembershipId, PermissionMode = "full_access", ExpectedVersion = 0 }, fixture.Options())).Data;
        var command = new SetBranchPermissionDefaultCommand
        { BranchId = branch, PermissionMode = "workspace_write", ExpectedVersion = policy.Version, ResetMemberOverrides = true };
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.SetBranchPermissionDefaultAsync(route.ProjectId, command with { ExpectedVersion = 0 }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.SetBranchPermissionDefaultAsync(route.ProjectId, command with { PermissionMode = "invalid" }, fixture.Options()));
        Assert.Equal(1, (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch)).OverrideCount);
        async Task<BranchPermissionSettingsView?> Attempt(string mode)
        {
            try { return (await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, command with { PermissionMode = mode }, fixture.Options())).Data; }
            catch (HarnessHubBusinessException error) when (error.Code == BusinessErrorCodes.VersionConflict) { return null; }
        }
        var outcomes = await Task.WhenAll(Attempt("workspace_write"), Attempt("full_access"));
        var winner = Assert.Single(outcomes, item => item is not null)!;
        var stored = await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch);
        Assert.Equal(policy.Version + 1, stored.Version);
        Assert.Equal(winner.DefaultPermissionMode, stored.DefaultPermissionMode);
        Assert.Equal(0, stored.OverrideCount);
        Assert.Equal(winner.DefaultPermissionMode, stored.Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.PermissionMode);
        Assert.Equal(route.Binding.Generation, await BaseGenerationAsync(route));
    }

    [Fact]
    public async Task Unified_permission_selection_rolls_back_cleared_overrides_if_native_intent_update_fails()
    {
        var route = await RouteAsync(true);
        route.PermissionModes = route.LivePermissionModes = true;
        await PermissionReportAsync(route, "workspace_write");
        var branch = route.Binding.BranchId!.Value;
        var policy = (await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branch, MembershipId = route.MembershipId, PermissionMode = "full_access", ExpectedVersion = 0 }, fixture.Options())).Data;
        var database = new HarnessHubServerOptions { AppDataDirectory = fixture.DataDirectory }.ResolveDatabasePath();
        await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = "UPDATE project_members SET permission_revision=$revision WHERE membership_id=$membership";
            seed.Parameters.AddWithValue("$revision", long.MaxValue);
            seed.Parameters.AddWithValue("$membership", route.MembershipId.ToString());
            await seed.ExecuteNonQueryAsync();
        }
        var key = fixture.Options();
        await Assert.ThrowsAsync<OverflowException>(() => Admin.SetBranchPermissionDefaultAsync(route.ProjectId,
            new SetBranchPermissionDefaultCommand { BranchId = branch, PermissionMode = "workspace_write", ExpectedVersion = policy.Version, ResetMemberOverrides = true }, key));
        var restored = await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branch);
        Assert.Equal(policy.Version, restored.Version);
        Assert.Equal(1, restored.OverrideCount);
        Assert.Equal("full_access", restored.Members.Single(item => item.MembershipId == route.MembershipId).OverridePermissionMode);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Null(read.QueryNoTracking<ConversationBranch>().Single(item => item.BranchId == branch).DefaultPermissionMode);
        Assert.False(read.QueryNoTracking<CommandRecord>().Any(item => item.IdempotencyKey == key.IdempotencyKey));
    }

    [Fact]
    public void Unified_permission_reset_is_optional_and_false_preserves_existing_serialized_command_shape()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.BranchPermissionUnified);
        var legacy = new SetBranchPermissionDefaultCommand { BranchId = Guid.NewGuid(), PermissionMode = "workspace_write", ExpectedVersion = 0 };
        var json = JsonSerializer.Serialize(legacy, HarnessJson.Options);
        Assert.DoesNotContain("reset_member_overrides", json);
        Assert.False(JsonSerializer.Deserialize<SetBranchPermissionDefaultCommand>(json, HarnessJson.Options)!.ResetMemberOverrides);
        using var reset = JsonDocument.Parse(JsonSerializer.Serialize(legacy with { ResetMemberOverrides = true }, HarnessJson.Options));
        Assert.True(reset.RootElement.GetProperty("reset_member_overrides").GetBoolean());
    }
}
