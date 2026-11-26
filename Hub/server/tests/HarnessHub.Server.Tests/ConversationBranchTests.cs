using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Serialization;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>docs/contracts/conversation-branches.md §2–§5, §8, §9 and §13 (server matrix) on real SQLite and HTTP.</summary>
public sealed class ConversationBranchTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task New_group_and_direct_conversations_start_with_one_active_initial_branch()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var branches = await Queries.GetConversationBranchesAsync(world.Project.ProjectId);
        var initial = Assert.Single(branches.Branches);
        Assert.Equal(1, initial.Ordinal);
        Assert.True(initial.IsActive);
        Assert.Equal("会话 1", initial.Title);
        Assert.False(initial.TitleIsCustom);
        Assert.Equal(0, initial.MessageCount);
        Assert.Equal(1, branches.BranchRevision);
        Assert.Equal(initial.BranchId, branches.ActiveBranchId);
        Assert.Equal(initial.BranchId, world.Project.ActiveBranchId);
        Assert.Equal(1, world.Project.BranchRevision);

        var direct = (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        Assert.NotNull(direct.ActiveBranchId);
        Assert.Equal(1, Assert.Single((await Queries.GetConversationBranchesAsync(direct.ProjectId)).Branches).Ordinal);

        // HTTP list for a member connector; the same public data, no per-member state.
        using var http = await fixture.GetJsonAsync(world.Lead.Client, $"/api/v1/projects/{world.Project.ProjectId}/branches");
        var data = http.RootElement.GetProperty("data");
        Assert.Equal(initial.BranchId, data.GetProperty("active_branch_id").GetGuid());
        Assert.Equal(1, data.GetProperty("branches").GetArrayLength());

        var meta = fixture.GetService<IMetaQuery>().GetMeta();
        Assert.True(meta.Entries.ConversationBranches);
        Assert.True(meta.Entries.ReceiverRouteModelOverrides);
        Assert.Equal(3, meta.Limits.ContextBranchesPerMessage);
        Assert.Equal(32000, meta.Limits.BranchContextChars);
    }

    [Fact]
    public async Task Messages_go_to_the_active_branch_and_reads_are_scoped_to_it()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var first = await SendAsync(projectId, "  Fixed   first\tline  \nsecond line");
        await SendAsync(projectId, "Fixed later message");
        var reply = await SendAsync(projectId, "Fixed reply", parent: first.MessageId);
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        Assert.Equal("Fixed first line", initial.Branches[0].Title);
        Assert.Equal(3, initial.Branches[0].MessageCount);
        var b1 = initial.ActiveBranchId;
        Assert.Equal(b1, (await Queries.GetMessageAsync(projectId, reply.MessageId)).BranchId);

        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial, "Fixed second"), fixture.Options())).Data;
        var b2 = created.ActiveBranchId;
        Assert.NotEqual(b1, b2);
        Assert.Equal(2, created.BranchRevision);
        Assert.Equal(b2, created.Branches[0].BranchId);
        Assert.Equal(2, created.Branches[0].Ordinal);
        Assert.True(created.Branches[0].TitleIsCustom);
        Assert.Equal("Fixed second", created.Branches[0].Title);
        Assert.Empty((await Queries.GetMessagesAsync(projectId, null, null)).Items);
        Assert.Empty((await Queries.GetSnapshotAsync(projectId)).RecentMessages);
        Assert.Equal(b2, (await Queries.GetSnapshotAsync(projectId)).Project.ActiveBranchId);

        // Explicit lookups still read any branch and say where the message lives.
        Assert.Equal(b1, (await Queries.GetMessageAsync(projectId, first.MessageId)).BranchId);
        var context = await Queries.GetMessageContextAsync(projectId, first.MessageId, false, null);
        Assert.All(context.Items, item => Assert.Equal(b1, item.BranchId));
        Assert.Contains(context.Items, item => item.MessageId == first.MessageId);

        var current = await SendAsync(projectId, "Fixed message in branch two", expected: b2);
        var page = await Queries.GetMessagesAsync(projectId, null, null);
        Assert.Equal(current.MessageId, Assert.Single(page.Items).MessageId);
        Assert.Equal(b2, page.Items[0].BranchId);
        var recent = Assert.Single((await Queries.GetSnapshotAsync(projectId)).RecentMessages);
        Assert.Equal(current.MessageId, recent.MessageId);

        // Search covers every branch and tells which one each hit is in.
        var hits = (await Queries.SearchMessagesAsync(projectId, "Fixed", null)).Items;
        Assert.Contains(hits, hit => hit.MessageId == first.MessageId && hit.BranchId == b1);
        Assert.Contains(hits, hit => hit.MessageId == current.MessageId && hit.BranchId == b2);
        var branchTwoContext = await Queries.GetMessageContextAsync(projectId, current.MessageId, false, null);
        Assert.Equal(current.MessageId, Assert.Single(branchTwoContext.Items).MessageId);

        // Switching back resumes the old timeline; counts and titles are per branch.
        var back = (await Admin.SwitchConversationBranchAsync(projectId, Switch(created, b1), fixture.Options())).Data;
        Assert.Equal(3, back.BranchRevision);
        Assert.Equal(b1, back.Branches[0].BranchId);
        Assert.Equal(3, back.Branches[0].MessageCount);
        Assert.Equal(1, back.Branches.Single(item => item.BranchId == b2).MessageCount);
        Assert.Equal(2, (await Queries.GetMessagesAsync(projectId, null, null)).Items.Count);
    }

    [Fact]
    public async Task Stale_branch_targets_are_rejected_with_branch_conflict()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var root = await SendAsync(projectId, "Fixed root in branch one");
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var b1 = initial.ActiveBranchId;
        var proposal = await fixture.InvokeLegacyCommandAsync<ProposalView>(world.Lead.Client, projectId, CommandOperations.ProposalsCreate,
            new CreateProposalCommand { Title = "Fixed proposal", Description = "Fixed description", Acceptance = ["Done"] });
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options())).Data;
        var b2 = created.ActiveBranchId;

        var error = await ErrorAsync(BusinessErrorCodes.BranchConflict, () => SendAsync(projectId, "Fixed racing message", expected: b1));
        Assert.Equal(b2, Guid.Parse(error.Details!["active_branch_id"]!.ToString()!));
        Assert.Equal(2L, Convert.ToInt64(error.Details["branch_revision"]));
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => SendAsync(projectId, "Fixed cross-branch reply", parent: root.MessageId));
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Queries.GetMessagesAsync(projectId, null, root.MessageId));
        var bound = CursorCodec.Encode(DateTimeOffset.UtcNow, Guid.NewGuid(), b1);
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Queries.GetMessagesAsync(projectId, bound, null));
        // Old two-part cursors are read against the active branch.
        Assert.Empty((await Queries.GetMessagesAsync(projectId, CursorCodec.Encode(DateTimeOffset.UtcNow, Guid.NewGuid()), null)).Items);
        Assert.Empty((await Queries.GetMessagesAsync(projectId, CursorCodec.Encode(DateTimeOffset.UtcNow, Guid.NewGuid(), b2), null)).Items);

        // branch-sessions.md §4.1: each branch session is independent, so a card is answered in its own branch
        // without switching the primary branch (formerly BRANCH_CONFLICT until switching back).
        var decide = new DecideProposalCommand { ProposalId = proposal.Data.ProposalId, ExpectedVersion = proposal.Data.Version, Decision = ProposalDecisions.Decline };
        Assert.Equal("declined", (await Commands.DecideProposalAsync(projectId, decide, fixture.Options())).Data.State);
        Assert.Equal(b2, (await Queries.GetConversationBranchesAsync(projectId)).ActiveBranchId);
    }

    [Fact]
    public async Task Create_and_switch_are_compare_and_set_idempotent_and_bounded()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var key = fixture.Options();
        var first = await Admin.CreateConversationBranchAsync(projectId, Create(initial), key);
        var replay = await Admin.CreateConversationBranchAsync(projectId, Create(initial), key);
        Assert.Equal(first.CommandId, replay.CommandId);
        Assert.Equal(first.Data.ActiveBranchId, replay.Data.ActiveBranchId);
        Assert.Equal(2, (await Queries.GetConversationBranchesAsync(projectId)).Branches.Count);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => Admin.CreateConversationBranchAsync(projectId, Create(initial, "Other"), key));
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Admin.SwitchConversationBranchAsync(projectId,
            Switch(first.Data, initial.ActiveBranchId) with { ExpectedActiveBranchId = initial.ActiveBranchId }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.InvalidTransition, () => Admin.SwitchConversationBranchAsync(projectId,
            Switch(first.Data, first.Data.ActiveBranchId), fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.SwitchConversationBranchAsync(projectId,
            Switch(first.Data, Guid.NewGuid()), fixture.Options()));
        var other = await fixture.CreateWorldAsync(includeReviewer: false);
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.SwitchConversationBranchAsync(projectId,
            Switch(first.Data, other.Project.ActiveBranchId!.Value), fixture.Options()));
        foreach (var title in new[] { " ", new string('t', 61), "bad\ntitle" })
            await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.CreateConversationBranchAsync(projectId, Create(first.Data, title), fixture.Options()));

        var view = first.Data;
        for (var count = view.Branches.Count; count < ConversationBranchLimits.BranchesPerConversation; count++)
            view = (await Admin.CreateConversationBranchAsync(projectId, Create(view), fixture.Options())).Data;
        Assert.Equal(200, view.Branches.Count);
        Assert.Equal(200, view.Branches.Max(item => item.Ordinal));
        var full = await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.CreateConversationBranchAsync(projectId, Create(view), fixture.Options()));
        Assert.Equal("branches", full.Details!["field"]);
        Assert.Equal(view.BranchRevision, (await Queries.GetConversationBranchesAsync(projectId)).BranchRevision);
    }

    [Fact]
    public void Create_only_is_opt_in_and_legacy_command_serialization_stays_unchanged()
    {
        var branchId = Guid.NewGuid();
        var legacy = new CreateConversationBranchCommand { ExpectedActiveBranchId = branchId, ExpectedBranchRevision = 1 };
        var serialized = JsonSerializer.SerializeToElement(legacy, HarnessJson.Options);
        Assert.False(serialized.TryGetProperty("create_only", out _));
        var createdOnly = JsonSerializer.SerializeToElement(legacy with { CreateOnly = true }, HarnessJson.Options);
        Assert.True(createdOnly.GetProperty("create_only").GetBoolean());
        Assert.False(JsonSerializer.Deserialize<CreateConversationBranchCommand>(serialized, HarnessJson.Options)!.CreateOnly);
    }

    [Fact]
    public async Task Create_only_prepares_an_inactive_branch_without_touching_busy_routes_until_explicit_switch()
    {
        var (world, developer, lead, offline) = await RoutesAsync();
        var projectId = world.Project.ProjectId;
        await SendAsync(projectId, "Fixed current branch history");
        using (var report = await ReportAsync(developer, Ready(), ReceiverActivities.Responding,
            runtime: new ReceiverRuntime { ObservedAt = DateTimeOffset.UtcNow }))
            Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var report = await ReportAsync(lead, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var sync = await WorkAsync(developer, 0, "fixed-session", 1)) Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var cursor = (await Queries.GetSnapshotAsync(projectId)).EventCursor;
        var before = await BranchExecutionStateAsync(projectId);
        var command = Create(initial, "Fixed prepared branch") with { CreateOnly = true };
        var options = fixture.Options();

        var result = await Admin.CreateConversationBranchAsync(projectId, command, options);
        var created = result.Data;
        var prepared = Assert.Single(created.Branches, branch => branch.BranchId != initial.ActiveBranchId);
        Assert.False(prepared.IsActive);
        Assert.Equal("Fixed prepared branch", prepared.Title);
        Assert.Equal(0, prepared.MessageCount);
        Assert.Equal(initial.ActiveBranchId, created.ActiveBranchId);
        Assert.Equal(initial.BranchRevision, created.BranchRevision);
        Assert.Equal(before, await BranchExecutionStateAsync(projectId));
        Assert.Single((await Queries.GetMessagesAsync(projectId, null, null)).Items);
        Assert.True(Assert.Single((await Admin.GetReceiverWorkAsync(projectId)).Items).Current);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var change = Assert.Single(read.QueryNoTracking<EventRecord>().Where(item => item.ProjectId == projectId && item.Seq > cursor));
            Assert.Equal("conversation.branch_updated", change.Type);
            Assert.Equal(prepared.BranchId, change.EntityId);
            Assert.Empty(read.QueryNoTracking<InboxEntry>().Where(item => item.EventSeq == change.Seq));
        }

        var replay = await Admin.CreateConversationBranchAsync(projectId, command, options);
        Assert.Equal(result.CommandId, replay.CommandId);
        Assert.Equal(2, (await Queries.GetConversationBranchesAsync(projectId)).Branches.Count);
        Assert.Equal(before, await BranchExecutionStateAsync(projectId));
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => Admin.CreateConversationBranchAsync(projectId,
            command with { CreateOnly = false }, options));

        // Creation is harmless while a receiver works; switching is still all-or-nothing and waits for it.
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.SwitchConversationBranchAsync(projectId,
            Switch(created, prepared.BranchId), fixture.Options()));
        Assert.Equal(before, await BranchExecutionStateAsync(projectId));
        using (var report = await ReportAsync(developer, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var switched = (await Admin.SwitchConversationBranchAsync(projectId, Switch(created, prepared.BranchId), fixture.Options())).Data;
        Assert.Equal(prepared.BranchId, switched.ActiveBranchId);
        Assert.Equal(initial.BranchRevision + 1, switched.BranchRevision);
        Assert.Empty((await Queries.GetMessagesAsync(projectId, null, null)).Items);
        foreach (var route in new[] { developer, lead, offline })
        {
            var workspace = await WorkspaceAsync(route);
            Assert.Equal(1, workspace.Generation);
            Assert.Equal(prepared.BranchId, workspace.BranchId);
            Assert.Equal(BranchSessionModes.Resume, workspace.SessionMode);
            Assert.Equal("pending", workspace.State);
        }
    }

    [Fact]
    public async Task Create_only_keeps_title_revision_and_limit_validation_without_requiring_receiver_support()
    {
        var (world, developer, _, _) = await RoutesAsync();
        var projectId = world.Project.ProjectId;
        using (var report = await ReportAsync(developer, Ready(), branches: false, workspaceSessions: false))
            Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        foreach (var title in new[] { " ", new string('t', 61), "bad\ntitle" })
            await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.CreateConversationBranchAsync(projectId,
                Create(initial, title) with { CreateOnly = true }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Admin.CreateConversationBranchAsync(projectId,
            Create(initial) with { CreateOnly = true, ExpectedBranchRevision = initial.BranchRevision + 1 }, fixture.Options()));
        var view = (await Admin.CreateConversationBranchAsync(projectId, Create(initial) with { CreateOnly = true }, fixture.Options())).Data;
        var prepared = view.Branches.Single(branch => !branch.IsActive);
        await ErrorAsync(BusinessErrorCodes.UnsupportedCapability, () => Admin.SwitchConversationBranchAsync(projectId,
            Switch(view, prepared.BranchId), fixture.Options()));
        for (var count = view.Branches.Count; count < ConversationBranchLimits.BranchesPerConversation; count++)
            view = (await Admin.CreateConversationBranchAsync(projectId, Create(view) with { CreateOnly = true }, fixture.Options())).Data;
        Assert.Equal(initial.ActiveBranchId, view.ActiveBranchId);
        Assert.Equal(initial.BranchRevision, view.BranchRevision);
        Assert.Equal(200, view.Branches.Max(branch => branch.Ordinal));
        var full = await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.CreateConversationBranchAsync(projectId,
            Create(view) with { CreateOnly = true }, fixture.Options()));
        Assert.Equal("branches", full.Details!["field"]);
    }

    [Fact]
    public async Task Rename_changes_only_title_and_version()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        await SendAsync(projectId, "Fixed automatic title");
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var branch = initial.Branches[0];
        var renamed = (await Admin.RenameConversationBranchAsync(projectId, branch.BranchId,
            new RenameConversationBranchCommand { ExpectedVersion = branch.Version, Title = "  Fixed custom  " }, fixture.Options())).Data;
        Assert.Equal("Fixed custom", renamed.Title);
        Assert.True(renamed.TitleIsCustom);
        Assert.Equal(branch.Version + 1, renamed.Version);
        var conflict = await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Admin.RenameConversationBranchAsync(projectId, branch.BranchId,
            new RenameConversationBranchCommand { ExpectedVersion = branch.Version, Title = "Late" }, fixture.Options()));
        Assert.DoesNotContain("Late", conflict.Message);
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RenameConversationBranchAsync(projectId, branch.BranchId,
            new RenameConversationBranchCommand { ExpectedVersion = renamed.Version, Title = "" }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.RenameConversationBranchAsync(projectId, Guid.NewGuid(),
            new RenameConversationBranchCommand { ExpectedVersion = 1, Title = "x" }, fixture.Options()));
        var reset = (await Admin.RenameConversationBranchAsync(projectId, branch.BranchId,
            new RenameConversationBranchCommand { ExpectedVersion = renamed.Version, Title = null }, fixture.Options())).Data;
        Assert.Equal("Fixed automatic title", reset.Title);
        Assert.False(reset.TitleIsCustom);
        Assert.Equal(initial.BranchRevision, (await Queries.GetConversationBranchesAsync(projectId)).BranchRevision);
    }

    [Fact]
    public async Task Auto_title_uses_the_first_text_line_and_never_splits_a_surrogate_pair()
    {
        Assert.Null(ConversationBranch.DeriveAutoTitle(" \n\t\n"));
        Assert.Equal("a b", ConversationBranch.DeriveAutoTitle("\n  a \t  b \nc"));
        var emoji = new string('x', 39) + "\U0001F600tail";
        Assert.Equal(new string('x', 39), ConversationBranch.DeriveAutoTitle(emoji));
        Assert.Equal(40, ConversationBranch.DeriveAutoTitle(new string('y', 50))!.Length);

        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var proposal = await fixture.InvokeLegacyCommandAsync<ProposalView>(world.Lead.Client, projectId, CommandOperations.ProposalsCreate,
            new CreateProposalCommand { Title = "Fixed card", Description = "Fixed", Acceptance = ["Done"] });
        Assert.Equal("会话 1", (await Queries.GetConversationBranchesAsync(projectId)).Branches[0].Title);
        Assert.Equal(1, (await Queries.GetConversationBranchesAsync(projectId)).Branches[0].MessageCount);
        await SendAsync(projectId, "Fixed first text");
        await SendAsync(projectId, "Fixed second text");
        Assert.Equal("Fixed first text", (await Queries.GetConversationBranchesAsync(projectId)).Branches[0].Title);
        Assert.NotEqual(Guid.Empty, proposal.Data.ProposalId);
    }

    [Fact]
    public async Task Switch_requests_a_branch_bound_generation_for_every_route_and_keeps_work_panels()
    {
        var (world, developer, lead, offline) = await RoutesAsync();
        var projectId = world.Project.ProjectId;
        using (var report = await ReportAsync(developer, Ready(), runtime: new ReceiverRuntime { ObservedAt = DateTimeOffset.UtcNow }))
            Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var report = await ReportAsync(lead, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var sync = await WorkAsync(developer, 0, "fixed-session", 1)) Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        Assert.Single((await Admin.GetReceiverWorkAsync(projectId)).Items);
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var b1 = initial.ActiveBranchId;
        var cutoff = (await Queries.GetSnapshotAsync(projectId)).EventCursor;

        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options())).Data;
        var b2 = created.ActiveBranchId;
        foreach (var route in new[] { developer, lead, offline })
        {
            var workspace = await WorkspaceAsync(route);
            Assert.Equal(1, workspace.Generation);
            Assert.Equal(b2, workspace.BranchId);
            Assert.Equal(BranchSessionModes.Fresh, workspace.SessionMode);
            Assert.Equal("pending", workspace.State);
            Assert.True(workspace.HistoryAfterEventSeq >= cutoff);
        }
        Assert.Null((await Queries.GetMembersAsync(projectId)).Members.Single(item => item.MembershipId == developer.MembershipId).Receiver!.Runtime);
        // The old branch's work panel stays stored; the desktop reads the active branch only.
        Assert.Empty((await Admin.GetReceiverWorkAsync(projectId)).Items);

        // The online routes answer; the offline one never does and does not block.
        using (var ready = await ReportAsync(developer, Ready(await WorkspaceAsync(developer), b2, BranchNativeHistories.New)))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using (var ready = await ReportAsync(lead, Ready(await WorkspaceAsync(lead), b2, BranchNativeHistories.New)))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var back = (await Admin.SwitchConversationBranchAsync(projectId, Switch(created, b1), fixture.Options())).Data;
        Assert.Equal(b1, back.ActiveBranchId);
        var offlineWorkspace = await WorkspaceAsync(offline);
        Assert.Equal(2, offlineWorkspace.Generation);
        Assert.Equal(b1, offlineWorkspace.BranchId);
        Assert.Equal(BranchSessionModes.Resume, offlineWorkspace.SessionMode);
        var work = Assert.Single((await Admin.GetReceiverWorkAsync(projectId)).Items);
        Assert.Equal(b1, work.BranchId);
        Assert.False(work.Current);

        // A resumed receiver reports honestly; the new snapshot of the current generation replaces the old row.
        using (var resumed = await ReportAsync(developer, Ready(await WorkspaceAsync(developer), b1, BranchNativeHistories.Resumed)))
            Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        using (var sync = await WorkAsync(developer, 2, "fixed-session", 1)) Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        work = Assert.Single((await Admin.GetReceiverWorkAsync(projectId)).Items);
        Assert.True(work.Current);
    }

    [Fact]
    public async Task Busy_unanswered_unsupported_and_running_routes_reject_the_whole_change()
    {
        var (world, developer, lead, _) = await RoutesAsync();
        var projectId = world.Project.ProjectId;
        using (var report = await ReportAsync(developer, Ready(), ReceiverActivities.Responding)) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var report = await ReportAsync(lead, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var busy = await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options()));
        Assert.Equal(developer.MembershipId, Guid.Parse(busy.Details!["membership_id"]!.ToString()!));
        Assert.Single((await Queries.GetConversationBranchesAsync(projectId)).Branches);
        Assert.Equal(0, (await WorkspaceAsync(lead)).Generation);
        Assert.Equal(0, (await WorkspaceAsync(developer)).Generation);

        foreach (var (activity, waiting, queued) in new[] { (ReceiverActivities.Queued, 0, 1) })
        {
            using (var report = await ReportAsync(developer, Ready(), activity, queued: queued, waiting: waiting))
                Assert.Equal(HttpStatusCode.OK, report.StatusCode);
            await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options()));
        }

        using (var report = await ReportAsync(developer, Ready(), branches: false, workspaceSessions: false))
            Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var unsupported = await ErrorAsync(BusinessErrorCodes.UnsupportedCapability, () => Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options()));
        Assert.Equal(developer.MembershipId, Guid.Parse(unsupported.Details!["membership_id"]!.ToString()!));

        using (var report = await ReportAsync(developer, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options())).Data;
        // Online routes that have not answered the request yet block the next change.
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.SwitchConversationBranchAsync(projectId, Switch(created, initial.ActiveBranchId), fixture.Options()));
        using (var failed = await ReportAsync(developer, new ReceiverWorkspaceReport { Generation = 1, RequestId = (await WorkspaceAsync(developer)).RequestId,
            State = "failed", ErrorCode = "busy", BranchId = created.ActiveBranchId })) Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        using (var ready = await ReportAsync(lead, Ready(await WorkspaceAsync(lead), created.ActiveBranchId, BranchNativeHistories.New)))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("failed", (await WorkspaceAsync(developer)).State);
        // A failed receipt is an answer; the switch goes ahead and the developer's new request replaces it.
        var back = (await Admin.SwitchConversationBranchAsync(projectId, Switch(created, initial.ActiveBranchId), fixture.Options())).Data;
        Assert.Equal(2, (await WorkspaceAsync(developer)).Generation);

        // An active run blocks even when the receiver claims to be idle.
        using (var ready = await ReportAsync(developer, Ready(await WorkspaceAsync(developer), back.ActiveBranchId, BranchNativeHistories.Resumed)))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using (var ready = await ReportAsync(lead, Ready(await WorkspaceAsync(lead), back.ActiveBranchId, BranchNativeHistories.NotResumed, BranchResumeErrorCodes.NoNativeSession)))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var taskId = Guid.NewGuid();
            session.Add(TaskItem.Create(taskId, projectId, null, taskId, "Fixed task", "Fixed", ["Done"], developer.AgentId, TaskState.Running,
                Array.Empty<TaskCheckDefinition>(), "test-admin", DateTimeOffset.UtcNow));
            session.Add(Run.Create(Guid.NewGuid(), taskId, developer.AgentId, world.Developer.Connector.ConnectorId, 1, null, null, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }
        await ErrorAsync(BusinessErrorCodes.ActiveRunExists, () => Admin.CreateConversationBranchAsync(projectId, Create(back), fixture.Options()));
    }

    [Fact]
    public async Task Receipts_must_echo_the_branch_and_report_native_history_honestly()
    {
        var (world, developer, lead, _) = await RoutesAsync();
        var projectId = world.Project.ProjectId;
        // An old receiver reports without branch fields and is accepted.
        using (var report = await ReportAsync(developer, Ready(), branches: false)) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var report = await ReportAsync(lead, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var b1 = initial.ActiveBranchId;
        using (var gen0 = await ReportAsync(lead, Ready(null, b1, BranchNativeHistories.Resumed))) Assert.Equal(HttpStatusCode.OK, gen0.StatusCode);
        using (var gen0 = await ReportAsync(lead, Ready(null, b1, BranchNativeHistories.NotResumed))) Assert.Equal(HttpStatusCode.UnprocessableEntity, gen0.StatusCode);
        // Generation 0 may also later admit a lost session (receiver restart), but never claim it back.
        using (var gen0 = await ReportAsync(lead, Ready(null, b1, BranchNativeHistories.NotResumed, BranchResumeErrorCodes.NoNativeSession)))
            Assert.Equal(HttpStatusCode.OK, gen0.StatusCode);
        using (var gen0 = await ReportAsync(lead, Ready(null, b1, BranchNativeHistories.Resumed))) Assert.Equal(HttpStatusCode.UnprocessableEntity, gen0.StatusCode);
        using (var gen0 = await ReportAsync(lead, Ready(null, b1, BranchNativeHistories.NotResumed, BranchResumeErrorCodes.NotFound)))
            Assert.Equal(HttpStatusCode.OK, gen0.StatusCode);
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options())).Data;
        var b2 = created.ActiveBranchId;
        var binding = await WorkspaceAsync(developer);
        using (var mismatch = await ReportAsync(developer, Ready(binding, b1, BranchNativeHistories.New))) Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        foreach (var invalid in new[]
        {
            Ready(binding, b2, BranchNativeHistories.Resumed),
            Ready(binding, b2, BranchNativeHistories.NotResumed, BranchResumeErrorCodes.NotFound),
            Ready(binding, b2, null),
            Ready(binding, b2, "restored"),
            Ready(binding, b2, BranchNativeHistories.New) with { ResumeErrorCode = BranchResumeErrorCodes.NotFound },
            Ready(binding, b2, BranchNativeHistories.New) with { TranscriptSeeded = true },
            Ready(binding, null, BranchNativeHistories.New),
            new ReceiverWorkspaceReport { Generation = binding.Generation, RequestId = binding.RequestId, State = "failed", ErrorCode = "busy",
                BranchId = b2, NativeHistory = BranchNativeHistories.New }
        })
        {
            using var response = await ReportAsync(developer, invalid);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }
        using (var fresh = await ReportAsync(developer, Ready(binding, b2, BranchNativeHistories.New))) Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.Equal(BranchNativeHistories.New, (await WorkspaceAsync(developer)).Applied!.NativeHistory);
        // A restart may admit the session could not be continued; it cannot claim the reverse.
        using (var corrected = await ReportAsync(developer, Ready(binding, b2, BranchNativeHistories.NotResumed, BranchResumeErrorCodes.NativeRejected) with { TranscriptSeeded = true }))
            Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        using (var reverse = await ReportAsync(developer, Ready(binding, b2, BranchNativeHistories.New))) Assert.Equal(HttpStatusCode.UnprocessableEntity, reverse.StatusCode);
        using (var leadReady = await ReportAsync(lead, Ready(await WorkspaceAsync(lead), b2, BranchNativeHistories.New))) Assert.Equal(HttpStatusCode.OK, leadReady.StatusCode);

        await Admin.SwitchConversationBranchAsync(projectId, Switch(created, b1), fixture.Options());
        binding = await WorkspaceAsync(developer);
        Assert.Equal(BranchSessionModes.Resume, binding.SessionMode);
        using (var wrong = await ReportAsync(developer, Ready(binding, b1, BranchNativeHistories.New))) Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        using (var noCode = await ReportAsync(developer, Ready(binding, b1, BranchNativeHistories.NotResumed))) Assert.Equal(HttpStatusCode.UnprocessableEntity, noCode.StatusCode);
        using (var badCode = await ReportAsync(developer, Ready(binding, b1, BranchNativeHistories.NotResumed, "PRIVATE_NATIVE_TEXT")))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badCode.StatusCode);
            Assert.DoesNotContain("PRIVATE_NATIVE_TEXT", await badCode.Content.ReadAsStringAsync());
        }
        using (var failed = await ReportAsync(developer, new ReceiverWorkspaceReport { Generation = binding.Generation, RequestId = binding.RequestId,
            State = "failed", ErrorCode = "directory_unavailable", BranchId = b1 })) Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        using (var leadReady = await ReportAsync(lead, Ready(await WorkspaceAsync(lead), b1, BranchNativeHistories.Resumed))) Assert.Equal(HttpStatusCode.OK, leadReady.StatusCode);

        // Retry of the failed member only: resume this branch's native session, other members untouched.
        var leadGeneration = (await WorkspaceAsync(lead)).Generation;
        // The branch UI must not send only one part of the approval-reset identity fence.
        var partialIdentity = await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestReceiverSessionAsync(projectId,
            new RequestReceiverSessionCommand { MembershipId = developer.MembershipId,
                ExpectedConnectorId = world.Developer.Connector.ConnectorId, ResumeBranchSession = true }, fixture.Options()));
        Assert.Equal("expected_receiver_instance_id", partialIdentity.Details!["field"]);
        Assert.Equal(binding.Generation, (await WorkspaceAsync(developer)).Generation);
        var retry = (await Admin.RequestReceiverSessionAsync(projectId,
            new RequestReceiverSessionCommand { MembershipId = developer.MembershipId,
                ExpectedGeneration = binding.Generation, ResumeBranchSession = true }, fixture.Options())).Data;
        Assert.Equal(BranchSessionModes.Resume, retry.SessionMode);
        Assert.Equal(b1, retry.BranchId);
        Assert.Equal(binding.Generation + 1, retry.Generation);
        Assert.Equal(leadGeneration, (await WorkspaceAsync(lead)).Generation);
        using (var resumed = await ReportAsync(developer, Ready(retry, b1, BranchNativeHistories.Resumed))) Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverSessionAsync(projectId,
            new RequestReceiverSessionCommand { MembershipId = developer.MembershipId,
                ExpectedGeneration = binding.Generation }, fixture.Options()));
        var plain = (await Admin.RequestReceiverSessionAsync(projectId,
            new RequestReceiverSessionCommand { MembershipId = developer.MembershipId,
                ExpectedGeneration = retry.Generation }, fixture.Options())).Data;
        Assert.Equal(BranchSessionModes.Fresh, plain.SessionMode);
        Assert.Equal(b1, plain.BranchId);
    }

    [Fact]
    public async Task Late_output_of_the_previous_generation_cannot_enter_any_branch()
    {
        var (world, developer, lead, _) = await RoutesAsync();
        var projectId = world.Project.ProjectId;
        using (var report = await ReportAsync(developer, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var report = await ReportAsync(lead, Ready())) Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var sent = await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "Fixed question", ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [developer.AgentId] }, fixture.Options());
        using var inbox = await fixture.GetJsonAsync(developer.Client, $"/api/v1/projects/{projectId}/inbox?after=0");
        var source = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("entity_id").GetGuid() == sent.Data.MessageId).GetProperty("event_id").GetGuid();
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options())).Data;
        using (var ready = await ReportAsync(developer, Ready(await WorkspaceAsync(developer), created.ActiveBranchId, BranchNativeHistories.New)))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var key = ReceiverKeys.Output(ReceiverKeys.ActionId(source), 1);
        using var late = await fixture.PostCommandRawAsync(developer.Client, projectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "Fixed late reply", MembershipId = developer.MembershipId, ClientMessageId = key }, HarnessJson.Options), key);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Contains(BusinessErrorCodes.ParticipationStale, await late.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Participation_context_carries_the_active_branch_and_task_history_stays_in_the_first_branch()
    {
        var (world, developer, _, _) = await RoutesAsync();
        var projectId = world.Project.ProjectId;
        await SendAsync(projectId, "Fixed branch one context");
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            session.Query<Project>().Single(item => item.Id == projectId).SetTaskHistory("Fixed delegation history");
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        string version;
        using (var context = await ContextAsync(developer))
        {
            var data = context.RootElement.GetProperty("data");
            Assert.Equal(initial.ActiveBranchId, data.GetProperty("branch").GetProperty("branch_id").GetGuid());
            Assert.Equal(1, data.GetProperty("branch").GetProperty("ordinal").GetInt32());
            Assert.Single(data.GetProperty("messages").EnumerateArray());
            Assert.Equal("Fixed delegation history", data.GetProperty("project").GetProperty("task_history").GetString());
            version = data.GetProperty("context_version").GetString()!;
        }
        var created = (await Admin.CreateConversationBranchAsync(projectId, Create(initial), fixture.Options())).Data;
        using (var context = await ContextAsync(developer))
        {
            var data = context.RootElement.GetProperty("data");
            Assert.Equal(created.ActiveBranchId, data.GetProperty("branch").GetProperty("branch_id").GetGuid());
            Assert.Equal(2, data.GetProperty("branch").GetProperty("branch_revision").GetInt64());
            Assert.NotEqual(version, data.GetProperty("context_version").GetString());
            Assert.Empty(data.GetProperty("messages").EnumerateArray());
            Assert.False(data.GetProperty("project").TryGetProperty("task_history", out var history) && history.ValueKind == JsonValueKind.String);
        }
        // The desktop still sees the delegation history.
        Assert.Equal("Fixed delegation history", (await Queries.GetSnapshotAsync(projectId)).Project.TaskHistory);
    }

    private async Task<(Guid MessageId, Guid ThreadId)> SendAsync(Guid projectId, string body, Guid? parent = null, Guid? expected = null)
    {
        var result = await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = body, ClientMessageId = Guid.NewGuid().ToString("N"), ParentMessageId = parent, ExpectedBranchId = expected
        }, fixture.Options());
        return (result.Data.MessageId, result.Data.ThreadId);
    }

    private async Task<string> BranchExecutionStateAsync(Guid projectId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return JsonSerializer.Serialize(new
        {
            Project = read.QueryNoTracking<Project>().Single(item => item.Id == projectId),
            Members = read.QueryNoTracking<ProjectMember>().Where(item => item.ProjectId == projectId).ToList().OrderBy(item => item.AgentId),
            Reports = read.QueryNoTracking<ReceiverReport>().Where(item => item.ProjectId == projectId).ToList().OrderBy(item => item.MembershipId),
            Work = read.QueryNoTracking<ReceiverWorkState>().Where(item => item.ProjectId == projectId).ToList().OrderBy(item => item.Id)
        }, HarnessJson.Options);
    }

    private static CreateConversationBranchCommand Create(ConversationBranchesView view, string? title = null) =>
        new() { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId, Title = title };

    private static SwitchConversationBranchCommand Switch(ConversationBranchesView view, Guid branchId) =>
        new() { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId, BranchId = branchId };

    private static async Task<HarnessHubBusinessException> ErrorAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
        Assert.Equal(code, error.Code);
        return error;
    }

    internal sealed record Route(Guid ProjectId, Guid MembershipId, Guid AgentId, HttpClient Client)
    {
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
    }

    /// <summary>Developer and lead with selected receivers; the reviewer's route never reports (offline).</summary>
    private async Task<(World World, Route Developer, Route Lead, Route Offline)> RoutesAsync()
    {
        var world = await fixture.CreateWorldAsync();
        var members = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Reviewer!.Agent.AgentId, ConnectorId = world.Reviewer.Connector.ConnectorId }
            ]
        }, fixture.Options())).Data.Members;
        Route RouteOf(Member member) => new(world.Project.ProjectId,
            members.Single(item => item.AgentId == member.Agent.AgentId).MembershipId, member.Agent.AgentId, member.Client);
        return (world, RouteOf(world.Developer), RouteOf(world.Lead), RouteOf(world.Reviewer));
    }

    private async Task<ReceiverWorkspaceView> WorkspaceAsync(Route route) =>
        (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId).Workspace!;

    internal static ReceiverWorkspaceReport Ready(ReceiverWorkspaceView? binding = null, Guid? branchId = null, string? history = null, string? code = null) => new()
    {
        Generation = binding?.Generation ?? 0, RequestId = binding?.RequestId, State = "ready",
        ActualPath = "D:\\fixed-test-workspace", HostName = "fixed-test-machine", PathKind = "windows",
        BranchId = branchId, NativeHistory = history, ResumeErrorCode = code
    };

    private Task<HttpResponseMessage> ReportAsync(Route route, ReceiverWorkspaceReport? workspace, string activity = ReceiverActivities.Idle,
        bool branches = true, bool workspaceSessions = true, ReceiverRuntime? runtime = null, int queued = 0, int? inFlight = null, int waiting = 0)
    {
        var seq = ++route.Seq;
        var capabilities = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = workspaceSessions
                ? new() { State = "supported" } : new() { State = "unsupported", Reason = "not_implemented" }
        };
        if (branches) capabilities[ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" };
        var command = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = capabilities,
            Session = "ready", Activity = activity, ActivitySince = route.StartedAt,
            Queue = new ReceiverQueueCounts { Queued = queued, InFlight = inFlight ?? (activity == ReceiverActivities.Responding ? 1 : 0), WaitingUser = waiting, Failed = 0, Unknown = 0 },
            Workspace = workspace, Runtime = runtime
        };
        return fixture.PostCommandRawAsync(route.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
    }

    private Task<HttpResponseMessage> WorkAsync(Route route, long generation, string sessionKey, long revision)
    {
        var at = DateTimeOffset.UtcNow;
        var command = new ReceiverWorkSyncCommand
        {
            MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = generation, SessionKey = sessionKey, Revision = revision,
            Snapshot = new ReceiverWorkSnapshot
            {
                UpdatedAt = at,
                Files = [new ReceiverWorkFile { Path = "src/Fixed.cs", Change = ReceiverWorkFileChanges.Modified, AddedLines = 1, UpdatedAt = at }],
                Plan = [],
                Steps = []
            }
        };
        return route.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-work/sync",
            new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), Encoding.UTF8, "application/json"));
    }

    private Task<JsonDocument> ContextAsync(Route route) => fixture.GetJsonAsync(route.Client,
        $"/api/v1/projects/{route.ProjectId}/participation/context?membership_id={route.MembershipId}");
}
