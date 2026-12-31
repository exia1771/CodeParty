using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverUsageLedgerTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-usage/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Completed_turn_is_counted_once_and_survives_replay()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var entry = Entry(receiver, "turn-a", 100, 50, occurredAt: fixture.Clock.UtcNow);
        await Accept(receiver, entry);

        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(100, dashboard.InputTokens.Value);
        Assert.Equal(50, dashboard.OutputTokens.Value);
        Assert.Equal(150, dashboard.TotalTokens.Value);
        Assert.Equal("partial", dashboard.Completeness);
        Assert.Contains("cost", dashboard.MissingDimensions);
        Assert.Equal(1, dashboard.TurnCount);

        await Accept(receiver, entry);
        dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(150, dashboard.TotalTokens.Value);

        using var conflict = await Send(receiver, entry with
        {
            EntryId = EntryId(entry.SessionKey, entry.TurnKey),
            Usage = entry.Usage with { InputTokens = Counter(101) }
        });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        using var mismatchedEntry = await Send(receiver, entry with { EntryId = Sha("not-the-same-turn") });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatchedEntry.StatusCode);
    }

    [Fact]
    public async Task Legacy_usage_without_branch_is_replayed_using_its_scoped_inbox_delivery()
    {
        var receiver = await CreateAsync();
        await Admin.InviteProjectMembersAsync(receiver.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = receiver.AgentId, ConnectorId = receiver.ConnectorId }]
        }, fixture.Options());
        var project = (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == receiver.ProjectId);
        await Admin.UpdateProjectAsync(receiver.ProjectId, new()
        {
            ExpectedVersion = project.Version,
            NotifyUnmentionedMembers = true
        }, fixture.Options());
        var branches = await Queries.GetConversationBranchesAsync(receiver.ProjectId);
        var created = await Admin.CreateConversationBranchAsync(receiver.ProjectId, new()
        {
            ExpectedBranchRevision = branches.BranchRevision,
            ExpectedActiveBranchId = branches.ActiveBranchId,
            CreateOnly = true,
            Title = "Other usage branch"
        }, fixture.Options());
        var otherBranch = created.Data.Branches.Single(item => item.BranchId != branches.ActiveBranchId);
        await Renew(receiver);

        await Commands.SendMessageAsync(receiver.ProjectId, new()
        {
            Body = "Synthetic usage input",
            ClientMessageId = Guid.NewGuid().ToString("N")
        }, fixture.Options());
        using var inbox = await fixture.GetJsonAsync(receiver.Client, $"/api/v1/projects/{receiver.ProjectId}/inbox?after=0");
        var delivery = Assert.Single(inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(),
            item => item.GetProperty("event_type").GetString() == "message.created");
        Assert.Equal(branches.ActiveBranchId, delivery.GetProperty("branch_id").GetGuid());
        var legacy = Entry(receiver, "legacy-branch", 100, 50, fixture.Clock.UtcNow) with
        {
            SourceEventId = delivery.GetProperty("event_id").GetGuid()
        };

        using var wrongBranch = await Send(receiver, legacy with { BranchId = otherBranch.BranchId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongBranch.StatusCode);
        using var error = JsonDocument.Parse(await wrongBranch.Content.ReadAsStringAsync());
        var details = error.RootElement.GetProperty("error");
        Assert.Equal(BusinessErrorCodes.ValidationError, details.GetProperty("code").GetString());
        Assert.Equal("entries.branch_id", details.GetProperty("details").GetProperty("field").GetString());
        await Accept(receiver, legacy);
        await Accept(receiver, legacy with { BranchId = branches.ActiveBranchId });
        await Accept(receiver, legacy);
        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(1, dashboard.TurnCount);
        Assert.Equal(150, dashboard.TotalTokens.Value);
        Assert.Equal(1, (await Admin.GetBranchUsageAsync(receiver.ProjectId, branches.ActiveBranchId)).TurnCount);
        Assert.Equal(0, (await Admin.GetBranchUsageAsync(receiver.ProjectId, otherBranch.BranchId)).TurnCount);
    }

    [Fact]
    public async Task Branch_usage_distinguishes_zero_unknown_and_partial_without_adding_cache_reasoning_or_requests()
    {
        var receiver = await CreateAsync();
        var branch = (await Queries.GetConversationBranchesAsync(receiver.ProjectId)).ActiveBranchId;
        await Renew(receiver);
        Task<BranchUsageView> Read() => Admin.GetBranchUsageAsync(receiver.ProjectId, branch);
        var empty = await Read();
        Assert.Equal(0, empty.TurnCount);
        Assert.Equal(0, empty.HistoryClearedAfterSeq);
        Assert.Null(empty.InputTokens.Value);
        Assert.Null(empty.OutputTokens.Value);
        Assert.Equal("unknown", empty.CostCompleteness);
        Assert.Empty(empty.CostByCurrency);

        var zero = Entry(receiver, "free", 0, 0, null, model: "m") with { BranchId = branch, Cost = RequestCost("0") };
        await Accept(receiver, zero);
        var free = await Read();
        Assert.Equal(0, free.InputTokens.Value);
        Assert.Equal(0, free.OutputTokens.Value);
        Assert.Equal("complete", free.InputTokens.Completeness);
        Assert.Equal("complete", free.CostCompleteness);
        Assert.Equal("0", Assert.Single(free.CostByCurrency).Amount);

        var paid = Entry(receiver, "paid", 25, 8, fixture.Clock.UtcNow, model: "m");
        paid = paid with
        {
            BranchId = branch,
            Usage = paid.Usage with { CachedInputTokens = Counter(20), ReasoningOutputTokens = Counter(6) },
            Cost = RequestCost("0.000000000001")
        };
        var estimated = Entry(receiver, "estimated", 2, 4, fixture.Clock.UtcNow, model: "m");
        estimated = estimated with
        {
            BranchId = branch,
            Usage = estimated.Usage with { OutputTokens = Counter(4) with { Quality = MetricQuality.Estimated } },
            Cost = RequestCost("1") with
            {
                Amounts = [new() { Currency = "CNY", Amount = "2.5" }, new() { Currency = "USD", Amount = "1" }]
            }
        };
        await Accept(receiver, paid, estimated);
        await AcceptRequests(receiver, Request(paid, "extra", 190, 80, fixture.Clock.UtcNow) with { Cost = RequestCost("8") });
        var known = await Read();
        Assert.Equal(3, known.TurnCount);
        Assert.Equal(27, known.InputTokens.Value);
        Assert.Equal(12, known.OutputTokens.Value);
        Assert.Equal("estimated", known.OutputTokens.Quality);
        Assert.Equal("complete", known.CostCompleteness);
        Assert.Equal(new[] { ("CNY", "2.5"), ("USD", "1.000000000001") },
            known.CostByCurrency.Select(cost => (cost.Currency, cost.Amount)));

        var missing = Entry(receiver, "missing", 0, 1, null, model: "m");
        await Accept(receiver, missing with
        {
            BranchId = branch,
            Usage = missing.Usage with { InputTokens = new() { Quality = MetricQuality.Unknown } },
            Cost = RequestCost("0") with { Amounts = [], Quality = "unknown", Completeness = "unknown" }
        });
        var partial = await Read();
        Assert.Equal(4, partial.TurnCount);
        Assert.Equal(27, partial.InputTokens.Value);
        Assert.Equal("partial", partial.InputTokens.Completeness);
        Assert.Equal(13, partial.OutputTokens.Value);
        Assert.Equal("complete", partial.OutputTokens.Completeness);
        Assert.Equal("partial", partial.CostCompleteness);
        Assert.All(partial.CostByCurrency, cost => Assert.Equal("partial", cost.Completeness));
    }

    [Fact]
    public async Task Chat_snapshot_usage_requires_explicit_native_source_proof_and_keeps_ledger_totals()
    {
        var receiver = await CreateAsync();
        await Admin.InviteProjectMembersAsync(receiver.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = receiver.AgentId, ConnectorId = receiver.ConnectorId }] }, fixture.Options());
        var project = (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == receiver.ProjectId);
        await Admin.UpdateProjectAsync(receiver.ProjectId, new()
        { ExpectedVersion = project.Version, NotifyUnmentionedMembers = true }, fixture.Options());
        await Renew(receiver);
        var branch = (await Queries.GetConversationBranchesAsync(receiver.ProjectId)).ActiveBranchId;
        var sent = await Commands.SendMessageAsync(receiver.ProjectId, new()
        { Body = "Synthetic usage input", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        using var inbox = await fixture.GetJsonAsync(receiver.Client, $"/api/v1/projects/{receiver.ProjectId}/inbox?after=0");
        var delivery = Assert.Single(inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(),
            item => item.GetProperty("event_type").GetString() == "message.created");
        var eventId = delivery.GetProperty("event_id").GetGuid();
        var legacy = Entry(receiver, "legacy", 100, 50, fixture.Clock.UtcNow) with { SourceEventId = eventId, BranchId = branch };
        var exact = Entry(receiver, "exact", 20, 10, fixture.Clock.UtcNow) with
        { SourceEventId = eventId, BranchId = branch, ActivitySourceConfirmed = true, TurnDurationMs = 1234 };
        var unrelated = Entry(receiver, "unrelated", 3, 2, fixture.Clock.UtcNow) with
        { SourceEventId = Guid.NewGuid(), BranchId = branch, ActivitySourceConfirmed = true };
        await Accept(receiver, legacy, exact, unrelated);
        await Accept(receiver, exact);
        var page = await Admin.GetChatActivitySnapshotsAsync(receiver.ProjectId, branch, new()
        { IncludeHistory = false, Turns = [new(receiver.MembershipId, ReceiverKeys.ActionId(eventId)),
            new(receiver.MembershipId, ReceiverKeys.ActionId(unrelated.SourceEventId!.Value))] });
        var item = Assert.Single(page.Items);
        Assert.Equal(sent.Data.MessageId, item.Attribution.AnchorMessageId);
        Assert.Null(item.FirstStartedAt);
        Assert.Null(item.LastExecution);
        Assert.Null(item.LastOutcome);
        var usage = Assert.Single(item.Usage);
        Assert.Equal(exact.EntryId, usage.EntryId);
        Assert.Equal(1234, usage.TurnDurationMs);
        Assert.Equal(20, usage.Usage.InputTokens.Value);
        Assert.Equal(10, usage.Usage.OutputTokens.Value);
        Assert.Null(usage.OutputThroughput);
        Assert.Null(usage.Cost);
        Assert.False(item.UsageHasMore);
        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(3, dashboard.TurnCount);
        Assert.Equal(185, dashboard.TotalTokens.Value);
    }

    [Fact]
    public async Task Member_turn_history_pages_across_connectors_and_stable_ties_without_inferred_branches()
    {
        var first = await CreateAsync();
        var branch = (await Queries.GetConversationBranchesAsync(first.ProjectId)).ActiveBranchId;
        var connector = (await Admin.CreateConnectorAsync(first.AgentId,
            new() { EntryType = "http", ProjectAllowlist = [first.ProjectId] }, fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new(), fixture.Options())).Data.Token!;
        var other = first with { ConnectorId = connector.ConnectorId, Client = fixture.CreateClient(token),
            InstallationId = Guid.NewGuid(), InstanceId = Guid.NewGuid() };
        await Renew(first);
        await Renew(other);
        var now = fixture.Clock.UtcNow;
        var tied = Entry(first, "tied", 10, 1, now) with { BranchId = branch };
        var noTime = Entry(first, "unknown-time", 5, 2, null) with { BranchId = branch, ObservedAt = now.AddHours(1) };
        var old = Entry(first, "earlier", 3, 2, now.AddDays(-1)) with { BranchId = branch, ObservedAt = now.AddHours(3) };
        await Accept(first, tied, noTime, old, Entry(first, "no-branch", 0, 1, now.AddDays(1)));
        await Accept(other, tied);
        await Accept(first, tied);
        var covered = Entry(first, "covered", 1, 1, now.AddHours(-1));
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(default))
        {
            session.Add(ReceiverUsageEntryState.Create(first.ConnectorId, covered.EntryId, covered.SessionKey, covered.TurnKey,
                first.AgentId, first.TeamId, first.ProjectId, first.MembershipId, branch, "group", null, covered.OccurredAt,
                covered.ObservedAt, now, null, null, JsonSerializer.Serialize(covered.Usage, HarnessJson.Options), null,
                null, null, "membership", coveredByRun: true));
            await session.SaveChangesAsync(default);
            await session.CommitAsync(default);
        }

        Task<MemberTurnHistoryPage> Read(string? before = null, int limit = 1) =>
            Admin.GetMemberTurnHistoryAsync(first.ProjectId, branch, first.MembershipId, new() { Limit = limit, Before = before });
        var initial = await Read();
        Assert.Equal(5, initial.TotalCount);
        var totals = await Admin.GetBranchUsageAsync(first.ProjectId, branch);
        Assert.Equal(5, totals.TurnCount);
        Assert.Equal(29, totals.InputTokens.Value);
        Assert.Equal(7, totals.OutputTokens.Value);
        Assert.Equal("unknown", totals.CostCompleteness);
        Assert.Equal(noTime.EntryId, Assert.Single(initial.Items).Turn.EntryId);
        Assert.Null(initial.Items[0].Turn.OccurredAt);
        Assert.NotNull(initial.NextCursor);
        // A later report inserted above the anchor must not shift or duplicate the next page.
        await Accept(first, Entry(first, "inserted", 1, 1, now.AddDays(1)) with { BranchId = branch });
        var second = await Read(initial.NextCursor);
        Assert.Equal(6, second.TotalCount);
        Assert.NotNull(second.NextCursor);
        var third = await Read(second.NextCursor);
        Assert.NotNull(third.NextCursor);
        var sameTurn = new[] { Assert.Single(second.Items), Assert.Single(third.Items) };
        Assert.All(sameTurn, row => Assert.Equal(tied.EntryId, row.Turn.EntryId));
        Assert.Equal(new[] { first.ConnectorId, other.ConnectorId }.OrderDescending(), sameTurn.Select(row => row.ConnectorId));
        var last = await Read(third.NextCursor, 2);
        Assert.Equal(new[] { covered.EntryId, old.EntryId }, last.Items.Select(item => item.Turn.EntryId));
        Assert.Null(last.NextCursor);
        Assert.Equal(BusinessErrorCodes.InvalidCursor, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Read("bad"))).Code);
        foreach (var limit in new[] { 0, MemberTurnHistoryQuery.MaxPageSize + 1 })
            Assert.Equal(BusinessErrorCodes.ValidationError, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Read(limit: limit))).Code);

        var foreign = await CreateAsync();
        var foreignBranch = (await Queries.GetConversationBranchesAsync(foreign.ProjectId)).ActiveBranchId;
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetBranchUsageAsync(first.ProjectId, foreignBranch))).Code);
        Assert.Equal(BusinessErrorCodes.InvalidCursor, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMemberTurnHistoryAsync(foreign.ProjectId, foreignBranch, foreign.MembershipId, new() { Before = initial.NextCursor }))).Code);
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMemberTurnHistoryAsync(first.ProjectId, foreignBranch, first.MembershipId, new()))).Code);
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMemberTurnHistoryAsync(first.ProjectId, branch, foreign.MembershipId, new()))).Code);
        var project = (await Queries.GetProjectsAsync()).Projects.Single(row => row.ProjectId == first.ProjectId);
        await Admin.ArchiveProjectAsync(first.ProjectId, new() { ExpectedVersion = project.Version }, fixture.Options());
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetBranchUsageAsync(first.ProjectId, branch))).Code);
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Read())).Code);
    }

    [Fact]
    public async Task Member_turn_history_defaults_to_twenty_and_does_not_follow_a_reinvite()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var branch = (await Queries.GetConversationBranchesAsync(receiver.ProjectId)).ActiveBranchId;
        // A single completion time forces the entry-ID tie breaker across the page boundary.
        var completedAt = fixture.Clock.UtcNow;
        var reports = Enumerable.Range(0, 21).Select(i => Entry(receiver, $"turn-{i}", 2, 1, completedAt)
            with { BranchId = branch, ObservedAt = completedAt.AddMilliseconds(i) }).ToArray();
        await Accept(receiver, reports);
        var initial = await Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId, new());
        Assert.Equal(21, initial.TotalCount);
        Assert.Equal(20, initial.Items.Count);
        Assert.NotNull(initial.NextCursor);
        var last = await Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId,
            new() { Before = initial.NextCursor });
        Assert.Null(last.NextCursor);
        Assert.Single(last.Items);
        Assert.Equal(reports.Select(entry => entry.EntryId).OrderDescending(StringComparer.Ordinal),
            initial.Items.Concat(last.Items).Select(item => item.Turn.EntryId));

        await Admin.RemoveProjectMemberAsync(receiver.ProjectId, receiver.AgentId, fixture.Options());
        await Admin.InviteProjectMembersAsync(receiver.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = receiver.AgentId, ConnectorId = receiver.ConnectorId }] }, fixture.Options());
        var membership = Assert.Single((await Queries.GetMembersAsync(receiver.ProjectId)).Members).MembershipId;
        Assert.NotEqual(receiver.MembershipId, membership);
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId, new()))).Code);
        var current = await Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, membership, new());
        Assert.Empty(current.Items);
        Assert.Equal(0, current.TotalCount);
        Assert.Null(current.NextCursor);
        Assert.Equal(21, (await Admin.GetBranchUsageAsync(receiver.ProjectId, branch)).TurnCount);
    }

    [Fact]
    public async Task Member_turn_history_respects_clear_cutoff_even_for_late_unconfirmed_and_unrelated_reports()
    {
        var receiver = await CreateAsync();
        await Admin.InviteProjectMembersAsync(receiver.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = receiver.AgentId, ConnectorId = receiver.ConnectorId }] }, fixture.Options());
        var project = (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == receiver.ProjectId);
        await Admin.UpdateProjectAsync(receiver.ProjectId, new()
        { ExpectedVersion = project.Version, NotifyUnmentionedMembers = true }, fixture.Options());
        var branch = (await Queries.GetConversationBranchesAsync(receiver.ProjectId)).ActiveBranchId;
        await Renew(receiver);
        async Task<Guid> Deliver()
        {
            await Commands.SendMessageAsync(receiver.ProjectId, new()
            { Body = "Synthetic input", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
            using var inbox = await fixture.GetJsonAsync(receiver.Client, $"/api/v1/projects/{receiver.ProjectId}/inbox?after=0");
            return inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
                .Last(item => item.GetProperty("event_type").GetString() == "message.created").GetProperty("event_id").GetGuid();
        }
        ReceiverUsageEntry Report(string name, Guid? source, bool confirmed = true) =>
            Entry(receiver, name, 10, 1, fixture.Clock.UtcNow) with
            { BranchId = branch, SourceEventId = source, ActivitySourceConfirmed = confirmed };

        var first = await Deliver();
        await Accept(receiver, Report("before", first), Report("legacy-before", null, false));
        var previous = await Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId, new() { Limit = 1 });
        Assert.Equal(2, previous.TotalCount);
        Assert.NotNull(previous.NextCursor);
        var cleared = (await Admin.ClearConversationBranchHistoryAsync(receiver.ProjectId, branch, fixture.Options())).Data;
        Assert.Equal(0, (await Admin.GetBranchUsageAsync(receiver.ProjectId, branch)).TurnCount);
        var second = await Deliver();
        var visible = Report("confirmed", second);
        await Accept(receiver, Report("late", first), Report("legacy", second, false), Report("invented", Guid.NewGuid()),
            Report("unattributed", null, false), visible);
        var page = await Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId, new());
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(visible.EntryId, Assert.Single(page.Items).Turn.EntryId);
        var totals = await Admin.GetBranchUsageAsync(receiver.ProjectId, branch);
        Assert.Equal(cleared.HistoryClearedAfterSeq, totals.HistoryClearedAfterSeq);
        Assert.Equal(1, totals.TurnCount);
        Assert.Equal(10, totals.InputTokens.Value);
        Assert.Equal(BusinessErrorCodes.InvalidCursor, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId, new() { Before = previous.NextCursor }))).Code);
        Assert.Equal(7, (await Admin.GetUsageDashboardAsync(receiver.TeamId, new())).TurnCount);
    }

    [Fact]
    public async Task Member_turn_history_and_branch_usage_are_desktop_only_and_negotiate_metadata_with_legacy_clients()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var branch = (await Queries.GetConversationBranchesAsync(receiver.ProjectId)).ActiveBranchId;
        var reported = Entry(receiver, "rpc-page", 20, 15, fixture.Clock.UtcNow, "provider", "m") with
        {
            BranchId = branch, TurnDurationMs = 1500, Cost = RequestCost("0.01"),
            OutputThroughput = new ReceiverOutputThroughput
            {
                SampleId = "sample", TimingBasis = "turn_wall", Scope = "turn", TokenBasis = "visible_output",
                OutputTokens = Counter(15), ElapsedMs = Counter(1500)
            }
        };
        await Accept(receiver, reported);
        using var desktop = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, desktop);
        var entries = (await remote.ProbeAsync()).Meta.Entries;
        Assert.True(entries.MemberTurnHistory);
        Assert.True(entries.MemberTurnSnapshots);
        Assert.True(entries.BranchUsage);
        var admin = remote.Create<IAdminService>();
        var totals = await admin.GetBranchUsageAsync(receiver.ProjectId, branch);
        Assert.Equal(receiver.ProjectId, totals.ProjectId);
        Assert.Equal(branch, totals.BranchId);
        Assert.Equal(1, totals.TurnCount);
        Assert.Equal(20, totals.InputTokens.Value);
        Assert.Equal(15, totals.OutputTokens.Value);
        Assert.Equal("0.01", Assert.Single(totals.CostByCurrency).Amount);
        var page = await admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId, new());
        var row = Assert.Single(page.Items);
        Assert.Equal(receiver.ConnectorId, row.ConnectorId);
        Assert.Equal(reported.EntryId, row.Turn.EntryId);
        Assert.Equal(reported.Model, row.Turn.Model);
        Assert.Equal(reported.TurnDurationMs, row.Turn.TurnDurationMs);
        Assert.Equal(reported.OutputThroughput, row.Turn.OutputThroughput);
        Assert.Equal("0.01", Assert.Single(row.Turn.Cost!.Amounts).Amount);
        Assert.Equal(20, row.Turn.Usage.InputTokens.Value);
        Assert.Equal(15, row.Turn.Usage.OutputTokens.Value);
        Assert.Equal(1, page.TotalCount);
        Assert.Null(page.NextCursor);

        using var legacyMeta = await fixture.GetJsonAsync(receiver.Client, "/api/v1/meta");
        Assert.False(legacyMeta.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("member_turn_history", out _));
        foreach (var version in new[] { null, "0", DesktopProtocol.Version })
        {
            using var http = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
            if (version is not null) http.Headers.Add(DesktopProtocol.BranchUsageHeader, version);
            using var httpResponse = await receiver.Client.SendAsync(http);
            httpResponse.EnsureSuccessStatusCode();
            var httpEntries = (await httpResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("entries");
            Assert.Equal(version == DesktopProtocol.Version, httpEntries.TryGetProperty("branch_usage", out _));
            Assert.False(httpEntries.TryGetProperty("member_turn_history", out _));
            foreach (var useRpc in new[] { false, true })
            {
                using var request = useRpc ? Rpc("meta", nameof(IMetaQuery.GetMeta)) :
                    new HttpRequestMessage(HttpMethod.Get, DesktopProtocol.Path + "/connection");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
                request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
                if (version is not null)
                {
                    request.Headers.Add(DesktopProtocol.BranchUsageHeader, version);
                    request.Headers.Add(DesktopProtocol.MemberTurnHistoryHeader, version);
                    request.Headers.Add(DesktopProtocol.MemberTurnSnapshotsHeader, version);
                }
                using var response = await desktop.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var root = await response.Content.ReadFromJsonAsync<JsonElement>();
                var meta = useRpc ? root : root.GetProperty("meta");
                Assert.Equal(version == DesktopProtocol.Version, meta.GetProperty("entries").TryGetProperty("branch_usage", out _));
                Assert.Equal(version == DesktopProtocol.Version, meta.Deserialize<MetaView>(HarnessJson.Options)!.Entries.BranchUsage);
                Assert.Equal(version == DesktopProtocol.Version, meta.GetProperty("entries").TryGetProperty("member_turn_history", out _));
                Assert.Equal(version == DesktopProtocol.Version, meta.GetProperty("entries").TryGetProperty("member_turn_snapshots", out _));
                Assert.Equal(version == DesktopProtocol.Version, meta.Deserialize<MetaView>(HarnessJson.Options)!.Entries.MemberTurnHistory);
            }
        }

        using var summary = Rpc("admin", nameof(IAdminService.GetBranchUsageAsync), receiver.ProjectId, branch);
        summary.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        summary.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        summary.Headers.Add(DesktopProtocol.BranchUsageHeader, DesktopProtocol.Version);
        using var summaryResponse = await desktop.SendAsync(summary);
        summaryResponse.EnsureSuccessStatusCode();
        var body = await summaryResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new[] { "branch_id", "cost_by_currency", "cost_completeness", "history_cleared_after_seq",
            "input_tokens", "output_tokens", "project_id", "turn_count" }, body.EnumerateObject().Select(p => p.Name).Order());

        using var wire = Rpc("admin", nameof(IAdminService.GetMemberTurnHistoryAsync), receiver.ProjectId, branch,
            receiver.MembershipId, new MemberTurnHistoryQuery());
        wire.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        wire.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        wire.Headers.Add(DesktopProtocol.MemberTurnHistoryHeader, DesktopProtocol.Version);
        using var payload = await desktop.SendAsync(wire);
        payload.EnsureSuccessStatusCode();
        var item = (await payload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items")[0];
        Assert.Equal(new[] { "connector_id", "turn" }, item.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(new[] { "cost", "entry_id", "model", "observed_at", "occurred_at", "output_throughput", "turn_duration_ms", "usage" },
            item.GetProperty("turn").EnumerateObject().Select(p => p.Name).Order());

        using var read = Rpc("admin", nameof(IAdminService.GetMemberTurnHistoryAsync), receiver.ProjectId, branch,
            receiver.MembershipId, new MemberTurnHistoryQuery());
        read.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        read.Headers.Add(DesktopProtocol.MemberTurnHistoryHeader, DesktopProtocol.Version);
        using var forbidden = await receiver.Client.SendAsync(read);
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(
            receiver.Client.DefaultRequestHeaders.Authorization!.Parameter!, default);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.GetBranchUsageAsync(receiver.ProjectId, branch))).Code);
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.GetMemberTurnHistoryAsync(receiver.ProjectId, branch, receiver.MembershipId, new()))).Code);
        }

        static HttpRequestMessage Rpc(string service, string method, params object[] args) =>
            new(HttpMethod.Post, DesktopProtocol.Path + "/rpc/" + service)
            {
                Content = JsonContent.Create(new DesktopCall
                {
                    Method = DesktopProtocol.MethodKey(DesktopProtocol.Services[service].GetMethod(method)!),
                    Arguments = args.Select(arg => JsonSerializer.SerializeToElement(arg, HarnessJson.Options)).ToArray()
                }, options: HarnessJson.Options)
            };
    }

    [Fact]
    public async Task Missing_date_is_kept_for_all_history_and_excluded_from_a_range()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var known = Entry(receiver, "turn-known", 10, 5, occurredAt: fixture.Clock.UtcNow);
        var unknown = Entry(receiver, "turn-unknown", 7, 3, occurredAt: null);
        await Accept(receiver, known, unknown);

        var all = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(25, all.TotalTokens.Value);
        Assert.Equal(2, all.TurnCount);
        Assert.Contains(all.ByDay, day => day.DateUnknown && day.TotalTokens.Value == 10);

        var ranged = await Admin.GetUsageDashboardAsync(receiver.TeamId, new()
        {
            From = fixture.Clock.UtcNow.AddDays(-1),
            To = fixture.Clock.UtcNow.AddDays(1)
        });
        Assert.Equal(15, ranged.TotalTokens.Value);
        Assert.Contains(ranged.Notes, note => note.Contains("no native completion time", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("China Standard Time", 2026, 1, 1, 2025, 12, 31, 16, 0, 24)]
    [InlineData("America/New_York", 2026, 11, 1, 2026, 11, 1, 4, 0, 25)]
    public async Task Usage_groups_and_filters_by_the_client_calendar_day(
        string timeZoneId, int localYear, int localMonth, int localDay,
        int utcYear, int utcMonth, int utcDay, int utcHour, int utcMinute, int dayHours)
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var date = new DateOnly(localYear, localMonth, localDay);
        var start = new DateTimeOffset(utcYear, utcMonth, utcDay, utcHour, utcMinute, 0, TimeSpan.Zero);
        var end = start.AddHours(dayHours);
        var before = Entry(receiver, "before-day", 1, 1, occurredAt: start.AddTicks(-1));
        var first = Entry(receiver, "day-start", 2, 2, occurredAt: start);
        var last = Entry(receiver, "day-end-minus-one", 3, 3, occurredAt: end.AddTicks(-1));
        var after = Entry(receiver, "after-day", 4, 4, occurredAt: end);
        await Accept(receiver, before, first, last, after);
        await AcceptRequests(receiver, Request(before, "before-day", 1, 1, start.AddTicks(-1)),
            Request(first, "day-start", 2, 2, start), Request(last, "day-end-minus-one", 3, 3, end.AddTicks(-1)),
            Request(after, "after-day", 4, 4, end));

        var defaultDashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(2L, defaultDashboard.ByDay.Single(day => day.Date == DateOnly.FromDateTime(start.UtcDateTime)).TurnCount);

        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new() { TimeZoneId = timeZoneId });
        Assert.Equal(new[] { date.AddDays(-1), date, date.AddDays(1) }, dashboard.ByDay.Select(day => day.Date!.Value));
        Assert.Equal(2L, dashboard.ByDay[1].TurnCount);
        Assert.Equal(dashboard.ByDay[1].TotalTokens.Value, Assert.Single(dashboard.Friends).ByDay[1].TotalTokens.Value);

        var selected = await Admin.GetUsageDashboardAsync(receiver.TeamId, new() { TimeZoneId = timeZoneId, From = start, To = end });
        Assert.Equal(date, Assert.Single(selected.ByDay).Date);
        Assert.Equal(dashboard.ByDay[1].TotalTokens.Value, selected.TotalTokens.Value);
        Assert.Equal(2L, selected.TurnCount);

        var requests = await Admin.GetRequestUsageAsync(receiver.TeamId, new() { TimeZoneId = timeZoneId, From = start, To = end });
        Assert.Equal(date, Assert.Single(requests.ByDay).Date);
        Assert.Equal(2, requests.Totals.RequestCount);

        var sparse = new RequestUsageQuery
        {
            TimeZoneId = timeZoneId, SelectedDates = [date.AddDays(-1), date.AddDays(1), date.AddDays(1)]
        };
        var filtered = await Admin.GetUsageDashboardAsync(receiver.TeamId, sparse);
        Assert.Equal(10L, filtered.TotalTokens.Value);
        Assert.Equal(2L, filtered.TurnCount);
        Assert.Equal(10L, Assert.Single(Assert.Single(filtered.Friends).ByModel).TotalTokens.Value);
        Assert.Equal(new[] { date.AddDays(-1), date.AddDays(1) }, filtered.ByDay.Select(day => day.Date!.Value));
        var filteredRequests = await Admin.GetRequestUsageAsync(receiver.TeamId, sparse with { From = start });
        Assert.Equal(date.AddDays(1), Assert.Single(filteredRequests.ByDay).Date);
        Assert.Equal(1, filteredRequests.Totals.RequestCount);
    }

    [Fact]
    public async Task Model_provider_grouping_and_unknown_model_are_separate()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        await Accept(receiver,
            Entry(receiver, "turn-model", 10, 5, fixture.Clock.UtcNow, provider: "p", model: "m"),
            Entry(receiver, "turn-no-model", 3, 2, fixture.Clock.UtcNow, model: null));

        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Contains(dashboard.ByModel, row => row.Provider == "p" && row.ModelId == "m" && !row.ModelUnknown);
        Assert.Contains(dashboard.ByModel, row => row.ModelUnknown && row.TotalTokens.Value == 5);

        var unknown = await Admin.GetUsageDashboardAsync(receiver.TeamId,
            new() { ModelId = UsageDashboardQuery.UnknownModelId });
        Assert.Equal(5, unknown.TotalTokens.Value);
        Assert.True(Assert.Single(unknown.ByModel).ModelUnknown);

        var known = await Admin.GetUsageDashboardAsync(receiver.TeamId,
            new() { ModelProvider = " p ", ModelId = " m " });
        Assert.Equal(15, known.TotalTokens.Value);
        Assert.False(Assert.Single(known.ByModel).ModelUnknown);
    }

    [Fact]
    public async Task Performance_averages_use_paired_samples_and_zero_output_is_valid()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var sample = new ReceiverOutputThroughput
        {
            SampleId = "sample-1",
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.VisibleOutput,
            OutputTokens = Counter(100),
            ElapsedMs = new CounterValue { Value = 1000, Quality = MetricQuality.Reported, Source = "fixture" }
        };
        await Accept(receiver,
            Entry(receiver, "turn-perf", 10, 100, fixture.Clock.UtcNow) with
            {
                TurnDurationMs = 2000,
                OutputThroughput = sample
            },
            Entry(receiver, "turn-zero", 10, 0, fixture.Clock.UtcNow) with
            {
                TurnDurationMs = 1000,
                OutputThroughput = new ReceiverOutputThroughput
                {
                    SampleId = "sample-2",
                    TimingBasis = ReceiverTimingBases.TurnWall,
                    Scope = ReceiverThroughputScopes.Turn,
                    TokenBasis = ReceiverTokenBases.VisibleOutput,
                    OutputTokens = Counter(0),
                    ElapsedMs = new CounterValue { Value = 1000, Quality = MetricQuality.Reported, Source = "fixture" }
                }
            });

        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(1500, dashboard.Performance!.AverageTurnDurationMs);
        Assert.Equal(2, dashboard.Performance.TurnDurationSampleCount);
        var throughput = Assert.Single(dashboard.Performance.OutputThroughput);
        Assert.Equal(50, throughput.TokensPerSecond);
        Assert.Equal(2, throughput.SampleCount);
    }

    [Fact]
    public async Task Dashboard_rolls_up_clone_history_by_source_through_archive_and_filters()
    {
        var source = await CreateAsync();
        var branches = await Queries.GetConversationBranchesAsync(source.ProjectId);
        var created = await Admin.CreateConversationBranchAsync(source.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = branches.BranchRevision,
            ExpectedActiveBranchId = branches.ActiveBranchId,
            CreateOnly = true,
            Title = "Fixed clone usage branch"
        }, fixture.Options());
        var cloneBranch = created.Data.Branches.Single(branch => branch.BranchId != branches.ActiveBranchId);

        async Task<Receiver> CloneAsync(Receiver parent)
        {
            var clone = (await Admin.CreateFriendCloneAsync(parent.ProjectId, new CreateFriendCloneCommand
            {
                SourceMembershipId = parent.MembershipId,
                BranchId = cloneBranch.BranchId,
                ExpectedBranchRevision = created.Data.BranchRevision
            }, fixture.Options())).Data;
            var token = (await Admin.IssueAccessTokenAsync(clone.ConnectorId, new(), fixture.Options())).Data.Token!;
            return new(parent.TeamId, clone.AgentId, parent.ProjectId, clone.MembershipId, clone.ConnectorId,
                fixture.CreateClient(token), Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
        }

        var clone = await CloneAsync(source);
        var nested = await CloneAsync(clone);
        var now = fixture.Clock.UtcNow;
        await Renew(source);
        await Renew(clone);
        await Renew(nested);

        static ReceiverOutputThroughput Throughput(string id, long tokens, long elapsed) => new()
        {
            SampleId = id,
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.VisibleOutput,
            OutputTokens = Counter(tokens),
            ElapsedMs = Counter(elapsed)
        };
        static ReceiverCostEstimate Cost(string currency, string amount) => new()
        {
            Amounts = [new() { Currency = currency, Amount = amount }],
            Quality = "estimated",
            Completeness = "complete",
            Source = "receiver.configured_prices"
        };
        async Task SyncLifetimeAsync(Receiver receiver, string currency, string amount)
        {
            using var response = await receiver.Client.PostAsync("/api/v1/receiver-costs/sync",
                new StringContent(JsonSerializer.Serialize(new ReceiverCostSync
                {
                    ReceiverInstanceId = receiver.InstanceId,
                    Scopes = [new() { ScopeId = Sha("lifetime"), Revision = 1, Estimate = Cost(currency, amount) }]
                }, HarnessJson.Options), Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
        }
        await SyncLifetimeAsync(source, "USD", "2");
        await SyncLifetimeAsync(clone, "CNY", "8");
        await SyncLifetimeAsync(nested, "USD", "3");
        await Accept(source, Entry(source, "source", 10, 100, now.AddDays(-1), model: "source-model") with
        {
            TurnDurationMs = 1000,
            OutputThroughput = Throughput("source-sample", 100, 1000),
            Cost = Cost("USD", "2")
        });
        await Accept(clone, Entry(clone, "clone", 30, 60, now, model: "clone-model") with
        {
            BranchId = cloneBranch.BranchId,
            TurnDurationMs = 3000,
            OutputThroughput = Throughput("clone-sample", 60, 3000),
            Cost = Cost("CNY", "8")
        });
        await Accept(nested, Entry(nested, "nested", 5, 20, now, model: "clone-model") with
        {
            TurnDurationMs = 6000,
            OutputThroughput = Throughput("nested-sample", 20, 6000)
        });

        var cloneTurns = await Admin.GetMemberTurnHistoryAsync(source.ProjectId, cloneBranch.BranchId, clone.MembershipId, new());
        var branchUsage = await Admin.GetBranchUsageAsync(source.ProjectId, cloneBranch.BranchId);
        Assert.Equal(2, branchUsage.TurnCount);
        Assert.Equal(35, branchUsage.InputTokens.Value);
        Assert.Equal("partial", branchUsage.CostCompleteness);
        Assert.Equal("8", Assert.Single(branchUsage.CostByCurrency).Amount);
        Assert.Equal(clone.ConnectorId, Assert.Single(cloneTurns.Items).ConnectorId);
        Assert.Empty((await Admin.GetMemberTurnHistoryAsync(source.ProjectId, cloneBranch.BranchId, source.MembershipId, new())).Items);
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMemberTurnHistoryAsync(source.ProjectId, branches.ActiveBranchId, clone.MembershipId, new()))).Code);

        var beforeArchive = await Admin.GetUsageDashboardAsync(source.TeamId, new());
        Assert.Equal(source.AgentId, Assert.Single(beforeArchive.Friends).AgentId);
        Assert.Equal(225, beforeArchive.TotalTokens.Value);

        var latest = await Queries.GetConversationBranchesAsync(source.ProjectId);
        await Admin.DeleteConversationBranchAsync(source.ProjectId, cloneBranch.BranchId, new DeleteConversationBranchCommand
        {
            ExpectedActiveBranchId = latest.ActiveBranchId,
            ExpectedBranchRevision = latest.BranchRevision,
            ExpectedVersion = cloneBranch.Version
        }, fixture.Options());
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMemberTurnHistoryAsync(source.ProjectId, cloneBranch.BranchId, clone.MembershipId, new()))).Code);
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetBranchUsageAsync(source.ProjectId, cloneBranch.BranchId))).Code);
        var roster = (await Admin.GetTeamAgentsAsync(source.TeamId)).Agents;
        var sourceProfile = Assert.Single(roster);
        Assert.Equal(source.AgentId, sourceProfile.AgentId);

        var dashboard = await Admin.GetUsageDashboardAsync(source.TeamId, new() { AgentIds = [source.AgentId] });
        var friend = Assert.Single(dashboard.Friends);
        Assert.Equal(source.AgentId, friend.AgentId);
        Assert.False(friend.IsClone);
        Assert.Equal(225, friend.TotalTokens.Value);
        Assert.Equal(225, dashboard.TotalTokens.Value);
        Assert.Equal(3, friend.TurnCount);
        Assert.Contains(friend.CostByCurrency, cost => cost.Currency == "USD" && cost.Amount == "2");
        Assert.Contains(friend.CostByCurrency, cost => cost.Currency == "CNY" && cost.Amount == "8");
        Assert.Contains("cost", friend.MissingDimensions);
        Assert.Equal(18, Assert.Single(friend.Performance!.OutputThroughput).TokensPerSecond);
        Assert.Equal(3, friend.Performance.TurnDurationSampleCount);
        Assert.Equal(2, friend.ByDay.Count);

        var filtered = await Admin.GetUsageDashboardAsync(source.TeamId, new()
        {
            AgentIds = [source.AgentId, nested.AgentId],
            From = now.AddHours(-1),
            ModelId = "clone-model"
        });
        Assert.Equal(source.AgentId, Assert.Single(filtered.Friends).AgentId);
        Assert.Equal(115, filtered.TotalTokens.Value);
        Assert.Equal(115, Assert.Single(filtered.ByModel).TotalTokens.Value);
        Assert.Equal(115, Assert.Single(filtered.ByDay).TotalTokens.Value);
        Assert.Contains(filtered.LifetimeCostByCurrency, cost => cost.Currency == "USD" && cost.Amount == "5");
        Assert.Contains(filtered.LifetimeCostByCurrency, cost => cost.Currency == "CNY" && cost.Amount == "8");
        Assert.Equal(filtered.LifetimeCostByCurrency, Assert.Single(filtered.Friends).LifetimeCostByCurrency);
        var legacy = await Admin.GetUsageDashboardAsync(source.TeamId, new() { AgentIds = [nested.AgentId] });
        Assert.Equal(225, legacy.TotalTokens.Value);

        await Admin.UpdateAgentAsync(source.AgentId, new() { ExpectedVersion = sourceProfile.Version, Archived = true }, fixture.Options());
        Assert.Empty((await Admin.GetUsageDashboardAsync(source.TeamId, new())).Friends);
        var includingArchived = Assert.Single((await Admin.GetUsageDashboardAsync(source.TeamId, new() { IncludeArchived = true })).Friends);
        Assert.True(includingArchived.Archived);
        Assert.Equal(225, includingArchived.TotalTokens.Value);
    }


    [Fact]
    public async Task Request_rows_are_independent_paginated_and_revision_idempotent()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var at = fixture.Clock.UtcNow;
        var turn1 = Entry(receiver, "request-turn-1", 100, 50, at, "fixture", "m");
        var turn2 = Entry(receiver, "request-turn-2", 70, 30, at.AddMinutes(1), "fixture", "m");
        var legacy = Entry(receiver, "request-legacy", 10, 5, at, "fixture", "m");
        var first = Request(turn1, "first", 12, 3, at) with
        {
            DurationMs = Counter(400), TtftMs = Counter(200), HttpStatus = Counter(503), Status = "failed", Cost = RequestCost("0.1")
        };
        var second = Request(turn1, "second", 20, 7, at) with { Status = "succeeded", Cost = RequestCost("0.2") };
        var third = Request(turn2, "third", 2, 1, null);
        using (var premature = await SendRequests(receiver, first))
            Assert.Equal(HttpStatusCode.NotFound, premature.StatusCode);
        await Accept(receiver, turn1, turn2, legacy);
        await AcceptRequests(receiver, first, second, third);
        await AcceptRequests(receiver, first);
        var newer = first with { Revision = 2, Usage = first.Usage with { InputTokens = Counter(14) } };
        await AcceptRequests(receiver, newer);
        await AcceptRequests(receiver, first); // old revision cannot roll back
        using (var conflict = await SendRequests(receiver, newer with { Status = "unknown" }))
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (var invalid = await SendRequests(receiver, newer with { Revision = 3, HttpStatus = Counter(0) }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        var all = await Admin.GetRequestUsageAsync(receiver.TeamId, new() { Limit = 1 });
        Assert.Equal("partial", all.Coverage);
        Assert.Equal(3, all.Totals.RequestCount);
        Assert.Equal(47, all.Totals.TotalTokens.Value);
        var cost = Assert.Single(all.Totals.CostByCurrency);
        Assert.Equal("USD", cost.Currency);
        Assert.Equal("0.3", cost.Amount);
        Assert.Equal("partial", cost.Completeness);
        Assert.Equal(400, all.Totals.AverageDurationMs);
        Assert.Equal(1, all.Totals.DurationSampleCount);
        Assert.Equal(200, all.Totals.AverageTtftMs);
        Assert.Equal(1, all.Totals.TtftSampleCount);
        Assert.Equal(1, all.Totals.HttpStatusCounts["503"]);
        Assert.Equal(2, all.Totals.HttpStatusCounts["unknown"]);
        Assert.Single(all.Rows);
        var secondPage = await Admin.GetRequestUsageAsync(receiver.TeamId, new() { Limit = 2, Offset = 1 });
        Assert.Equal(3, secondPage.Totals.RequestCount);
        Assert.Equal(2, secondPage.Rows.Count);
        Assert.DoesNotContain(all.Rows[0].Entry.RequestId, secondPage.Rows.Select(row => row.Entry.RequestId));
        var filtered = await Admin.GetRequestUsageAsync(receiver.TeamId, new()
        {
            AgentIds = [receiver.AgentId], ModelId = "m", From = at, To = at.AddMinutes(1)
        });
        Assert.Equal(2, filtered.Totals.RequestCount);
        Assert.Equal(1, filtered.UnknownDatesExcluded);
        Assert.Equal(1, filtered.Totals.StatusCounts["failed"]);
        Assert.Equal(1, filtered.Totals.StatusCounts["succeeded"]);
        Assert.Equal(2, Assert.Single(filtered.Friends).Totals.RequestCount);
        Assert.Equal(2, Assert.Single(filtered.ByModel).Totals.RequestCount);
        Assert.Equal(2, Assert.Single(filtered.ByDay).Totals.RequestCount);
        var turns = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(265, turns.TotalTokens.Value);
        Assert.Empty(turns.CostByCurrency);
        Assert.Empty(turns.LifetimeCostByCurrency);
        Assert.Equal(3, turns.TurnCount);
        var other = await CreateAsync();
        await Renew(other);
        using (var foreign = await SendRequests(other, first))
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Empty((await Admin.GetRequestUsageAsync(other.TeamId, new())).Rows);
    }

    [Fact]
    public async Task Request_identity_cannot_move_to_another_turn_or_fake_http_status()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var at = fixture.Clock.UtcNow;
        var first = Entry(receiver, "first-turn", 30, 5, at);
        var secondTurnKey = Sha("second-turn");
        var second = first with { TurnKey = secondTurnKey, EntryId = EntryId(first.SessionKey, secondTurnKey) };
        await Accept(receiver, first, second);
        var request = Request(first, "native-request", 3, 4, at);
        await AcceptRequests(receiver, request);
        using var moved = await SendRequests(receiver, request with { EntryId = second.EntryId, Revision = 2 });
        Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        using var fakeStatus = await SendRequests(receiver, request with
        {
            Revision = 2,
            HttpStatus = Counter(200) with { Quality = MetricQuality.Estimated }
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, fakeStatus.StatusCode);
        using var fakeTtft = await SendRequests(receiver, request with
        {
            Revision = 2,
            TtftMs = Counter(10) with { Quality = MetricQuality.Estimated }
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, fakeTtft.StatusCode);
        using var fakeDuration = await SendRequests(receiver, request with
        {
            Revision = 2,
            DurationMs = Counter(100) with { Quality = MetricQuality.Estimated }
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, fakeDuration.StatusCode);
        var all = await Admin.GetRequestUsageAsync(receiver.TeamId, new());
        Assert.Null(Assert.Single(all.Rows).Entry.HttpStatus);
        Assert.Null(Assert.Single(all.Rows).Entry.DurationMs);
        Assert.Null(all.Totals.AverageDurationMs);
        Assert.Null(all.Totals.AverageTtftMs);
        Assert.Equal(1, all.Totals.RequestCount);
    }

    [Fact]
    public async Task Cache_hits_are_weighted_same_record_pairs_and_request_totals_ignore_pagination()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var at = fixture.Clock.UtcNow;
        var first = Entry(receiver, "cache-first", 100, 5, at, model: "paired");
        first = first with { Usage = first.Usage with { CachedInputTokens = Counter(50) } };
        var zero = Entry(receiver, "cache-zero", 300, 5, at, provider: "zero-provider", model: "paired");
        zero = zero with { Usage = zero.Usage with { CachedInputTokens = Counter(0) with { Quality = MetricQuality.Estimated } } };
        var missing = Entry(receiver, "cache-missing", 900, 5, at, model: "missing");
        missing = missing with { Usage = missing.Usage with { CachedInputTokens = new() { Quality = MetricQuality.Unknown } } };
        var noInput = Entry(receiver, "cache-no-input", 0, 5, at, model: "missing");
        var missingInput = Entry(receiver, "cache-missing-input", 100, 5, at, model: "missing");
        missingInput = missingInput with { Usage = missingInput.Usage with
        {
            InputTokens = new() { Quality = MetricQuality.Unknown }, CachedInputTokens = Counter(90)
        } };
        var incompatible = Entry(receiver, "cache-incompatible", 10, 5, at, model: "missing");
        incompatible = incompatible with { Usage = incompatible.Usage with { CachedInputTokens = Counter(11) } };
        await Accept(receiver, first, zero, missing, noInput, missingInput, incompatible);
        var all = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(6, all.TurnCount);
        Assert.Equal(1310, all.InputTokens.Value);
        CheckCache(all.CacheHits!, 6, 2, 1, "receiver_usage_ledger");
        CheckCache(Assert.Single(all.Friends).CacheHits!, 6, 2, 1, "receiver_usage_ledger");
        CheckCache(Assert.Single(all.ByDay).CacheHits!, 6, 2, 1, "receiver_usage_ledger");
        var paired = (await Admin.GetUsageDashboardAsync(receiver.TeamId, new() { ModelId = "paired" })).CacheHits!;
        var zeroOnly = Assert.Single(all.ByModel, model => model.Provider == "zero-provider").CacheHits!;
        Assert.Equal(0d, zeroOnly.HitRate);
        Assert.Equal("0", zeroOnly.CachedInputTokens);
        Assert.Equal("300", zeroOnly.InputTokens);
        Assert.Equal(1, zeroOnly.SampleCount);
        Assert.Equal("complete", paired.Completeness);
        Assert.Equal(0.125, paired.HitRate);
        var unknown = Assert.Single(all.ByModel, model => model.ModelId == "missing").CacheHits!;
        Assert.Equal(4, unknown.RecordCount);
        Assert.Equal(0, unknown.SampleCount);
        Assert.Null(unknown.HitRate);
        Assert.Null(unknown.CachedInputTokens);
        Assert.Null(unknown.InputTokens);
        Assert.Equal("unknown", unknown.Quality);

        var r1 = Request(first, "cache-request-first", 100, 5, at);
        var r2 = Request(zero, "cache-request-zero", 300, 5, at);
        var r3 = Request(missing, "cache-request-missing", 900, 5, at);
        var r4 = Request(noInput, "cache-request-empty-input", 0, 5, at);
        var r5 = Request(missingInput, "cache-request-missing-input", 100, 5, at) with { Usage = missingInput.Usage };
        var r6 = Request(incompatible, "cache-request-incompatible", 10, 5, at);
        await AcceptRequests(receiver, r1, r2, r3, r4, r5, r6);
        var requests = await Admin.GetRequestUsageAsync(receiver.TeamId, new() { Limit = 1 });
        Assert.Single(requests.Rows);
        CheckCache(requests.Totals.CacheHits!, 6, 2, 1, "receiver_request_usage");
        CheckCache((await Admin.GetRequestUsageAsync(receiver.TeamId, new() { Offset = 5, Limit = 1 })).Totals.CacheHits!,
            6, 2, 1, "receiver_request_usage");
        CheckCache(Assert.Single(requests.Friends).Totals.CacheHits!, 6, 2, 1, "receiver_request_usage");
        CheckCache(Assert.Single(requests.ByDay).Totals.CacheHits!, 6, 2, 1, "receiver_request_usage");
        var filtered = await Admin.GetRequestUsageAsync(receiver.TeamId, new() { ModelId = "paired", Limit = 1 });
        Assert.Equal("complete", filtered.Totals.CacheHits!.Completeness);
        Assert.Equal(0.125, filtered.Totals.CacheHits.HitRate);
        Assert.Equal(6, (await Admin.GetUsageDashboardAsync(receiver.TeamId, new())).TurnCount);
        var zeroRequest = (await Admin.GetRequestUsageAsync(receiver.TeamId, new() { ModelProvider = "zero-provider" })).Totals.CacheHits!;
        Assert.Equal(0d, zeroRequest.HitRate);
        Assert.Equal("0", zeroRequest.CachedInputTokens);

        // Actual populated nested RPCs: a pre-C16 desktop must not receive any new member,
        // including friend/model/day summaries and request groups.
        foreach (var (method, query) in new (string, UsageDashboardQuery)[]
        {
            (nameof(IAdminService.GetUsageDashboardAsync), new UsageDashboardQuery()),
            (nameof(IAdminService.GetRequestUsageAsync), new RequestUsageQuery { Limit = 1 })
        })
        {
            foreach (var enabled in new[] { false, true })
            {
                using var rpc = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin");
                rpc.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
                rpc.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
                rpc.Headers.Add(DesktopProtocol.RequestUsageHeader, DesktopProtocol.Version);
                if (enabled) rpc.Headers.Add(DesktopProtocol.CacheUsageHeader, DesktopProtocol.Version);
                rpc.Content = JsonContent.Create(new DesktopCall
                {
                    Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(method)!),
                    Arguments = [JsonSerializer.SerializeToElement(receiver.TeamId, HarnessJson.Options),
                        JsonSerializer.SerializeToElement(query, query.GetType(), HarnessJson.Options)]
                }, options: HarnessJson.Options);
                using var response = await fixture.Client.SendAsync(rpc);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = json.RootElement;
                var requestMode = method == nameof(IAdminService.GetRequestUsageAsync);
                var totals = requestMode ? root.GetProperty("totals") : root;
                Assert.Equal(enabled, totals.TryGetProperty("cache_hits", out _));
                foreach (var name in new[] { "friends", "by_model", "by_day" })
                {
                    Assert.NotEmpty(root.GetProperty(name).EnumerateArray());
                    foreach (var group in root.GetProperty(name).EnumerateArray())
                    {
                        var groupTotals = requestMode ? group.GetProperty("totals") : group;
                        Assert.Equal(enabled, groupTotals.TryGetProperty("cache_hits", out _));
                        if (!requestMode && name == "friends")
                        {
                            foreach (var nested in new[] { "by_model", "by_day" })
                                foreach (var sub in group.GetProperty(nested).EnumerateArray())
                                    Assert.Equal(enabled, sub.TryGetProperty("cache_hits", out _));
                        }
                    }
                }
            }
        }
    }

    private static void CheckCache(UsageCacheHitSummary summary, long records, long samples, long estimates, string source)
    {
        Assert.Equal(records, summary.RecordCount);
        Assert.Equal(samples, summary.SampleCount);
        Assert.Equal(estimates, summary.EstimatedSampleCount);
        Assert.Equal("400", summary.InputTokens);
        Assert.Equal("50", summary.CachedInputTokens);
        Assert.Equal(0.125, summary.HitRate);
        Assert.Equal("partial", summary.Completeness);
        Assert.Equal("estimated", summary.Quality);
        Assert.Equal(source, Assert.Single(summary.Sources));
        Assert.Equal(source, Assert.Single(summary.EstimatedSources));
    }

    private static ReceiverCostEstimate RequestCost(string amount) => new()
    {
        Amounts = [new() { Currency = "USD", Amount = amount }], Quality = "estimated", Completeness = "complete",
        Source = "receiver.configured_prices", ModelId = "m", PricingVersion = Sha("price")
    };

    private static ReceiverRequestUsageEntry Request(ReceiverUsageEntry parent, string seed, long input, long output, DateTimeOffset? at)
    {
        var key = Sha(seed);
        return new()
        {
            EntryId = parent.EntryId, RequestKey = key, RequestId = EntryId(parent.SessionKey, key), Revision = 1,
            Source = "fixture.request", Model = parent.Model, OccurredAt = at, ObservedAt = parent.ObservedAt,
            Usage = parent.Usage with { InputTokens = Counter(input), OutputTokens = Counter(output) }
        };
    }

    private Task<HttpResponseMessage> SendRequests(Receiver receiver, params ReceiverRequestUsageEntry[] entries) =>
        receiver.Client.PostAsync("/api/v1/receiver-request-usage/sync", new StringContent(JsonSerializer.Serialize(
            new ReceiverRequestUsageSync { ReceiverInstanceId = receiver.InstanceId, Entries = entries }, HarnessJson.Options),
            Encoding.UTF8, "application/json"));

    private async Task AcceptRequests(Receiver receiver, params ReceiverRequestUsageEntry[] entries)
    {
        using var response = await SendRequests(receiver, entries);
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, json);
        using var doc = JsonDocument.Parse(json);
        var accepted = doc.RootElement.GetProperty("data").GetProperty("accepted").EnumerateArray().ToArray();
        Assert.Equal(entries.Length, accepted.Length);
        foreach (var entry in entries)
            Assert.Contains(accepted, ack => ack.GetProperty("request_id").GetString() == entry.RequestId &&
                ack.GetProperty("revision").GetInt64() >= entry.Revision);
    }

    private async Task<Receiver> CreateAsync()
    {
        fixture.Clock.Offset = TimeSpan.Zero;
        var team = (await Admin.CreateTeamAsync(new() { Name = "Fixed usage ledger fixture" }, fixture.Options())).Data;
        await fixture.EnsureRoleAsync(team.TeamId, "developer");
        var agent = (await Admin.CreateAgentAsync(team.TeamId,
            new() { Name = "Fixed usage ledger friend", Role = "developer", Responsibilities = "Fixed" }, fixture.Options())).Data;
        var project = (await Admin.CreateProjectAsync(team.TeamId,
            new() { Name = "Fixed usage ledger group", MemberAgentIds = [agent.AgentId] }, fixture.Options())).Data;
        await Admin.SetAgentProjectAccessAsync(project.ProjectId, agent.AgentId, new() { Granted = true }, fixture.Options());
        var connector = (await Admin.CreateConnectorAsync(agent.AgentId,
            new() { EntryType = "http", ProjectAllowlist = [project.ProjectId] }, fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new(), fixture.Options())).Data.Token!;
        var members = await Queries.GetMembersAsync(project.ProjectId);
        return new(team.TeamId, agent.AgentId, project.ProjectId, members.Members.Single().MembershipId,
            connector.ConnectorId, fixture.CreateClient(token), Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
    }

    private async Task Renew(Receiver receiver)
    {
        using var response = await fixture.PostCommandRawAsync(receiver.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand
            {
                InstallationId = receiver.InstallationId,
                ReceiverInstanceId = receiver.InstanceId,
                InstanceStartedAt = receiver.StartedAt,
                Seq = 1,
                TtlSeconds = 120
            }, HarnessJson.Options), ReceiverKeys.Renew(receiver.InstanceId, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private ReceiverUsageEntry Entry(Receiver receiver, string seed, long input, long output,
        DateTimeOffset? occurredAt, string? provider = null, string? model = "fixed-model")
    {
        var sessionKey = Sha(seed + ":session");
        var turnKey = Sha(seed + ":turn");
        return new()
        {
            EntryId = EntryId(sessionKey, turnKey),
            SessionKey = sessionKey,
            TurnKey = turnKey,
            ProjectId = receiver.ProjectId,
            MembershipId = receiver.MembershipId,
            OccurredAt = occurredAt,
            Model = model is null ? null : new() { Provider = provider, ModelId = model },
            Usage = new()
            {
                Coverage = "self",
                InputTokens = Counter(input),
                OutputTokens = Counter(output),
                CachedInputTokens = Counter(0),
                ReasoningOutputTokens = Counter(0)
            },
            ObservedAt = fixture.Clock.UtcNow
        };
    }

    private static CounterValue Counter(long value) => new()
    { Value = value, Quality = MetricQuality.Reported, Source = "fixture" };

    private static string EntryId(string sessionKey, string turnKey) => Sha(sessionKey + ":" + turnKey);
    private static string Sha(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));

    private Task<HttpResponseMessage> Send(Receiver receiver, params ReceiverUsageEntry[] entries) =>
        receiver.Client.PostAsync(Endpoint, new StringContent(JsonSerializer.Serialize(new ReceiverUsageSync
        {
            ReceiverInstanceId = receiver.InstanceId,
            Entries = entries
        }, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private async Task Accept(Receiver receiver, params ReceiverUsageEntry[] entries)
    {
        using var response = await Send(receiver, entries);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
    }

    private sealed record Receiver(Guid TeamId, Guid AgentId, Guid ProjectId, Guid MembershipId, Guid ConnectorId,
        HttpClient Client, Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt);
}
