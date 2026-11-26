using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Background tasks (docs/contracts/receiver-background-tasks.md). Only fixed fake text is used.</summary>
public sealed class BackgroundTaskTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Marker = "FAKE-BG";
    private static readonly DateTimeOffset At = new(2026, 11, 5, 8, 0, 0, TimeSpan.Zero);

    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Accepted_sync_stores_tasks_as_desktop_history_outside_the_work_snapshot()
    {
        var entries = fixture.GetService<IMetaQuery>().GetMeta().Entries;
        Assert.True(entries.ReceiverWork);
        Assert.True(entries.ReceiverBackgroundTasks);
        Assert.True(entries.ReceiverBackgroundTaskHistory);
        var route = await RouteAsync();
        var finished = Bg("bg-done", ReceiverWorkItemStatuses.Completed, At.AddMinutes(5)) with
        { Kind = ReceiverBackgroundTaskKinds.Command, ExitCode = 0, Result = Marker + "-RESULT fixed", EndedAt = At.AddMinutes(6), DurationMs = 60000 };
        var running = Bg("bg-run", ReceiverWorkItemStatuses.Running, At);
        var result = await SyncAsync(route, Command(route, "session-a", 1, [finished, running]));
        Assert.True(result.Accepted);

        var list = await Admin.GetBackgroundTasksAsync(route.ProjectId, null);
        var active = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        Assert.Equal(route.ProjectId, list.ProjectId);
        Assert.Equal(active, list.BranchId);
        Assert.Equal(["bg-run", "bg-done"], list.Items.Select(item => item.Task.Id));
        Assert.All(list.Items, item =>
        {
            Assert.True(item.Live);
            Assert.Equal(active, item.BranchId);
            Assert.Equal("session-a", item.SessionKey);
            Assert.Equal(route.World.Developer.Agent.AgentId, item.AgentId);
            Assert.Equal(route.World.Developer.Agent.Name, item.AgentName);
            Assert.Equal(route.MembershipId, item.MembershipId);
        });
        var done = list.Items[1].Task;
        Assert.Equal(ReceiverBackgroundTaskKinds.Command, done.Kind);
        Assert.Equal(0, done.ExitCode);
        Assert.Equal(60000, done.DurationMs);
        Assert.Equal(Marker + "-RESULT fixed", done.Result);
        Assert.Equal(running, list.Items[0].Task);

        // The work snapshot keeps files / plan / steps only.
        var work = Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        Assert.Null(work.Snapshot.BackgroundTasks);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var row = read.QueryNoTracking<ReceiverWorkState>().Single(item => item.ProjectId == route.ProjectId);
            Assert.DoesNotContain("background_tasks", row.SnapshotJson, StringComparison.Ordinal);
            Assert.DoesNotContain(Marker, row.SnapshotJson, StringComparison.Ordinal);
            Assert.Equal(2, read.QueryNoTracking<ReceiverBackgroundTaskRecord>().Count(item => item.ProjectId == route.ProjectId));
        }

        // Desktop only, and the sync answer never echoes the tasks.
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            foreach (var call in new Func<Task>[]
            {
                () => Admin.GetBackgroundTasksAsync(route.ProjectId, null),
                () => Admin.GetBackgroundTaskHistoryAsync(route.ProjectId, active, route.MembershipId, "session-a", running.Id),
                () => Admin.GetBranchReceiverWorkAsync(route.ProjectId, active),
                () => Admin.SearchBackgroundTasksAsync(route.ProjectId, "fixed")
            })
                Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(call)).Code);
        }
        using var raw = await SyncRawAsync(route, Command(route, "session-a", 2, [running]));
        Assert.DoesNotContain(Marker, await raw.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Helper_operation_history_retains_exact_ids_across_snapshots_and_is_read_over_desktop()
    {
        var route = await RouteAsync();
        var task = Bg("bg-ops", ReceiverWorkItemStatuses.Running, At);
        var branch = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        Task<BackgroundTaskHistoryView> ReadAsync() =>
            Admin.GetBackgroundTaskHistoryAsync(route.ProjectId, branch, route.MembershipId, "session-a", task.Id);

        await NotFoundAsync(ReadAsync);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, [task]))).Accepted);
        Assert.Null((await ReadAsync()).Operations);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 2, [task with { Operations = [] }]))).Accepted);
        Assert.Empty((await ReadAsync()).Operations!);

        var read = Operation("native-1", "read", 1);
        var command = Operation("native-2", "bash", 2);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 3, [task with { Operations = [command, read] }]))).Accepted);
        Assert.False((await SyncAsync(route, Command(route, "session-a", 3, [task with { Operations = [Operation("ignored", "write", 3)] }]))).Accepted);
        var write = Operation("native-3", "write", 3);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 4, [task with { Operations = [write, read with { Tool = "ignored" }] }]))).Accepted);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 5, [task]))).Accepted);

        using var client = fixture.App.GetTestClient();
        using var oldProbe = new HttpRequestMessage(HttpMethod.Get, DesktopProtocol.Path + "/connection");
        oldProbe.Headers.TryAddWithoutValidation("Authorization", $"Bearer {ServerTestFixture.DesktopToken}");
        oldProbe.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        using var oldResponse = await client.SendAsync(oldProbe);
        oldResponse.EnsureSuccessStatusCode();
        Assert.DoesNotContain("receiver_background_task_history", await oldResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await using var remote = new RemoteServiceFactory(
            new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, client);
        Assert.True((await remote.ProbeAsync()).Meta.Entries.ReceiverBackgroundTaskHistory);
        var result = await remote.Create<IAdminService>()
            .GetBackgroundTaskHistoryAsync(route.ProjectId, branch, route.MembershipId, "session-a", task.Id);
        Assert.Equal([read, command, write], result.Operations);
        Assert.Null(Assert.Single((await Admin.GetBackgroundTasksAsync(route.ProjectId, branch)).Items).Task.Operations);
        await NotFoundAsync(() => Admin.GetBackgroundTaskHistoryAsync(route.ProjectId, branch, Guid.NewGuid(), "session-a", task.Id));
        await NotFoundAsync(() => Admin.GetBackgroundTaskHistoryAsync(route.ProjectId, branch, route.MembershipId, "another-session", task.Id));
    }

    [Fact]
    public async Task Detailed_helper_history_updates_the_same_operation_and_legacy_desktop_keeps_the_original_shape()
    {
        var route = await RouteAsync();
        var branch = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        var task = Bg("bg-detailed", ReceiverWorkItemStatuses.Running, At);
        var started = Operation("op-1", "commandExecution", 1) with
        {
            Summary = "Shell command",
            Status = ReceiverWorkItemStatuses.Running
        };
        var completed = started with
        {
            At = started.At.AddSeconds(2),
            Summary = "Shell command · Read ×2",
            Status = ReceiverWorkItemStatuses.Failed,
            DurationMs = 2000,
            ExitCode = 7,
            Files = [new ReceiverBackgroundTaskOperationFile { Path = "src/input.txt", Kind = "read" }]
        };
        var sent = Operation("op-2", "harnesshub.messages_send", 4) with
        {
            Status = ReceiverWorkItemStatuses.Completed,
            MessageId = Guid.Parse("12345678-1234-1234-1234-123456789abc")
        };
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, [task with { Operations = [started] }]))).Accepted);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 2, [task with { Operations = [completed, sent] }]))).Accepted);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 3, [task with { Operations = [started, sent with { MessageId = null }] }]))).Accepted);
        using var invalid = await SyncRawAsync(route, Command(route, "session-a", 4,
            [task with { Operations = [completed with { DurationMs = -1 }] }]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        using var client = fixture.App.GetTestClient();
        await using var modern = new RemoteServiceFactory(
            new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, client);
        Assert.True((await modern.ProbeAsync()).Meta.Entries.ReceiverBackgroundTaskDetails);
        Assert.True((await modern.ProbeAsync()).Meta.Entries.ReceiverBackgroundTaskTargets);
        var current = await modern.Create<IAdminService>()
            .GetBackgroundTaskHistoryAsync(route.ProjectId, branch, route.MembershipId, "session-a", task.Id);
        Assert.Collection(current.Operations!, operation =>
        {
            Assert.Equal(completed with { At = started.At, Files = null }, operation with { Files = null });
            Assert.Equal(Assert.Single(completed.Files!), Assert.Single(operation.Files!));
        }, operation => Assert.Equal(sent, operation));

        using var legacyCall = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin");
        legacyCall.Headers.TryAddWithoutValidation("Authorization", $"Bearer {ServerTestFixture.DesktopToken}");
        legacyCall.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        legacyCall.Headers.Add(DesktopProtocol.BackgroundTaskHistoryHeader, DesktopProtocol.BackgroundTaskHistoryVersion);
        legacyCall.Content = new StringContent(JsonSerializer.Serialize(new
        {
            method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.GetBackgroundTaskHistoryAsync))!),
            arguments = new object[] { route.ProjectId, branch, route.MembershipId, "session-a", task.Id }
        }), Encoding.UTF8, "application/json");
        using var legacyReply = await client.SendAsync(legacyCall);
        legacyReply.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await legacyReply.Content.ReadAsStringAsync());
        var legacyOperation = json.RootElement.GetProperty("operations")[0];
        Assert.Equal(new[] { "id", "tool", "at" }, legacyOperation.EnumerateObject().Select(field => field.Name));
        Assert.False(json.RootElement.GetProperty("operations")[1].TryGetProperty("message_id", out _));

        using var detailsCall = new HttpRequestMessage(HttpMethod.Post, legacyCall.RequestUri);
        foreach (var header in legacyCall.Headers)
            detailsCall.Headers.TryAddWithoutValidation(header.Key, header.Value);
        detailsCall.Headers.Add(DesktopProtocol.BackgroundTaskDetailsHeader, DesktopProtocol.Version);
        detailsCall.Content = new StringContent(await legacyCall.Content.ReadAsStringAsync(), Encoding.UTF8, "application/json");
        using var detailsReply = await client.SendAsync(detailsCall);
        detailsReply.EnsureSuccessStatusCode();
        using var detailsOnly = JsonDocument.Parse(await detailsReply.Content.ReadAsStringAsync());
        var detailsOperations = detailsOnly.RootElement.GetProperty("operations");
        Assert.True(detailsOperations[0].TryGetProperty("summary", out _));
        Assert.False(detailsOperations[0].TryGetProperty("files", out _));
        Assert.False(detailsOperations[1].TryGetProperty("message_id", out _));
    }

    [Fact]
    public async Task Helper_operation_history_keeps_the_latest_bounded_window()
    {
        var route = await RouteAsync();
        var branch = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        var task = Bg("bg-retention", ReceiverWorkItemStatuses.Running, At);
        var limit = ReceiverBackgroundTaskLimits.RetainedOperationsPerTask;
        var initial = Enumerable.Range(0, limit).Select(index => Operation($"native-{index:D3}", "read", index)).ToArray();
        var newest = Operation("newest", "write", limit);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, [task with { Operations = initial }]))).Accepted);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 2, [task with { Operations = [newest] }]))).Accepted);
        var history = await Admin.GetBackgroundTaskHistoryAsync(route.ProjectId, branch, route.MembershipId, "session-a", task.Id);
        Assert.Equal(initial.Skip(1).Append(newest), history.Operations);
    }

    [Fact]
    public async Task Only_accepted_revisions_upsert_and_tasks_absent_from_later_snapshots_stay()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 2, [Bg("bg-a", ReceiverWorkItemStatuses.Running, At)]))).Accepted);
        var firstReceived = Assert.Single((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items).ReceivedAt;

        // An equal revision is ignored: no update and no new task.
        var ignored = await SyncAsync(route, Command(route, "session-a", 2,
            [Bg("bg-a", ReceiverWorkItemStatuses.Completed, At), Bg("bg-b", ReceiverWorkItemStatuses.Running, At)]));
        Assert.False(ignored.Accepted);
        var only = Assert.Single((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items);
        Assert.Equal(ReceiverWorkItemStatuses.Running, only.Task.Status);

        fixture.Clock.Offset = TimeSpan.FromSeconds(5);
        try
        {
            await ReportAsync(route);
            Assert.True((await SyncAsync(route, Command(route, "session-a", 3,
                [Bg("bg-a", ReceiverWorkItemStatuses.Completed, At, updatedAt: At.AddMinutes(1)) with { Result = Marker + "-DONE" }]))).Accepted);
            var updated = Assert.Single((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items);
            Assert.Equal(ReceiverWorkItemStatuses.Completed, updated.Task.Status);
            Assert.Equal(Marker + "-DONE", updated.Task.Result);
            Assert.True(updated.ReceivedAt > firstReceived);

            // Empty list and null list both leave the history alone; a new task is added beside it.
            Assert.True((await SyncAsync(route, Command(route, "session-a", 4, []))).Accepted);
            Assert.True((await SyncAsync(route, Command(route, "session-a", 5, null))).Accepted);
            Assert.Single((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items);
            Assert.True((await SyncAsync(route, Command(route, "session-a", 6, [Bg("bg-c", ReceiverWorkItemStatuses.Running, At.AddMinutes(2))]))).Accepted);
            var both = (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items;
            Assert.Equal(["bg-c", "bg-a"], both.Select(item => item.Task.Id));
            Assert.Equal(ReceiverWorkItemStatuses.Completed, both[1].Task.Status);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Each_route_and_branch_keeps_the_newest_200_records_by_updated_at()
    {
        var route = await RouteAsync();
        for (var batch = 0; batch < 5; batch++)
        {
            var tasks = Enumerable.Range(0, ReceiverBackgroundTaskLimits.MaxTasks).Select(index =>
            {
                var number = batch * ReceiverBackgroundTaskLimits.MaxTasks + index;
                return Bg($"bg-{number:D3}", ReceiverWorkItemStatuses.Completed, At, updatedAt: At.AddSeconds(number));
            }).ToArray();
            // Different native sessions of the same route share one retention budget.
            Assert.True((await SyncAsync(route, Command(route, $"session-{batch}", 1, tasks))).Accepted);
        }
        List<string> ids;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            ids = read.QueryNoTracking<ReceiverBackgroundTaskRecord>().Where(item => item.ProjectId == route.ProjectId)
                .Select(item => item.TaskId).ToList();
        Assert.Equal(ReceiverBackgroundTaskLimits.RetainedPerRoute, ids.Count);
        Assert.Equal(Enumerable.Range(50, 200).Select(number => $"bg-{number:D3}"), ids.Order(StringComparer.Ordinal));
        Assert.Equal(200, (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items.Count);
    }

    [Fact]
    public async Task Live_requires_the_current_instance_generation_lease_report_and_session_key()
    {
        var route = await RouteAsync();
        var newer = Bg("bg-newer", ReceiverWorkItemStatuses.Completed, At.AddMinutes(10));
        var older = Bg("bg-older", ReceiverWorkItemStatuses.Running, At);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, [newer, older]))).Accepted);
        var live = (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal(["bg-older", "bg-newer"], live.Select(item => item.Task.Id)); // Live running first.
        Assert.All(live, item => Assert.True(item.Live));

        // A new native session: earlier records become last-known, newest started first.
        Assert.True((await SyncAsync(route, Command(route, "session-b", 1, null))).Accepted);
        var replaced = (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal(["bg-newer", "bg-older"], replaced.Select(item => item.Task.Id));
        Assert.All(replaced, item => Assert.False(item.Live));
        Assert.Equal(ReceiverWorkItemStatuses.Running, replaced[1].Task.Status); // Stored as reported; the desktop marks it unconfirmed.

        Assert.True((await SyncAsync(route, Command(route, "session-a", 2, null))).Accepted);
        Assert.All((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items, item => Assert.True(item.Live));

        // Expired lease.
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try { Assert.All((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items, item => Assert.False(item.Live)); }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }

        // Another receiver instance takes the route.
        route.InstanceId = Guid.NewGuid();
        route.StartedAt = route.StartedAt.AddSeconds(1);
        await ReportAsync(route);
        Assert.All((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items, item => Assert.False(item.Live));
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, [older]))).Accepted);
        var mixed = (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items;
        Assert.True(mixed.Single(item => item.Task.Id == "bg-older").Live);
        Assert.False(mixed.Single(item => item.Task.Id == "bg-newer").Live);

        // Archiving stops the report: nothing is live until the receiver reports again; history is kept.
        var project = (await Queries.GetSnapshotAsync(route.ProjectId)).Project;
        await Admin.ArchiveProjectAsync(route.ProjectId, new ArchiveProjectCommand { ExpectedVersion = project.Version }, fixture.Options());
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetBackgroundTasksAsync(route.ProjectId, null))).Code);
        Assert.Equal(2, await CountAsync(route.ProjectId));
        await Admin.RestoreProjectAsync(route.ProjectId, fixture.Options());
        Assert.All((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items, item => Assert.False(item.Live));
        await ReportAsync(route);
        Assert.True((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items.Single(item => item.Task.Id == "bg-older").Live);

        // The Hub's session reset (new generation) clears the work panel but keeps the history as last-known records.
        await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ExpectedGeneration = route.Binding.Generation }, fixture.Options());
        Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        var afterReset = (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal(2, afterReset.Count);
        Assert.All(afterReset, item => Assert.False(item.Live));

        // Member removal deletes the friend's records.
        await Admin.RemoveProjectMemberAsync(route.ProjectId, route.World.Developer.Agent.AgentId, fixture.Options());
        Assert.Equal(0, await CountAsync(route.ProjectId));
        Assert.Empty((await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items);
    }

    [Fact]
    public async Task Branch_reads_follow_the_requested_branch_and_deleted_or_foreign_branches_are_not_found()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, [Bg("bg-active", ReceiverWorkItemStatuses.Running, At)]))).Accepted);
        var initial = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var view = (await Admin.CreateConversationBranchAsync(route.ProjectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = initial.BranchRevision, ExpectedActiveBranchId = initial.ActiveBranchId, CreateOnly = true }, fixture.Options())).Data;
        var other = view.Branches.Single(branch => !branch.IsActive);
        await AddStoredAsync(route, other.BranchId, "session-old", Bg("bg-other", ReceiverWorkItemStatuses.Running, At.AddHours(1)) with
        { Title = Marker + " NeedleWord other branch" });

        // The sync attributes tasks to the route's session branch (the active one here).
        var activeList = await Admin.GetBackgroundTasksAsync(route.ProjectId, null);
        Assert.Equal(["bg-active"], activeList.Items.Select(item => item.Task.Id));
        Assert.Equal(activeList.Items, (await Admin.GetBackgroundTasksAsync(route.ProjectId, initial.ActiveBranchId)).Items);
        var otherList = await Admin.GetBackgroundTasksAsync(route.ProjectId, other.BranchId);
        Assert.Equal(other.BranchId, otherList.BranchId);
        var stored = Assert.Single(otherList.Items);
        Assert.Equal("bg-other", stored.Task.Id);
        Assert.False(stored.Live);

        // Browsing a branch reads that branch's stored work snapshot with unchanged current rules.
        Assert.Equal((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items.Select(item => (item.SessionKey, item.Current, item.BranchId)),
            (await Admin.GetBranchReceiverWorkAsync(route.ProjectId, initial.ActiveBranchId)).Items.Select(item => (item.SessionKey, item.Current, item.BranchId)));
        var branchWork = Assert.Single((await Admin.GetBranchReceiverWorkAsync(route.ProjectId, other.BranchId)).Items);
        Assert.Equal("session-old", branchWork.SessionKey);
        Assert.Equal(other.BranchId, branchWork.BranchId);
        Assert.False(branchWork.Current);
        Assert.Equal("bg-other", Assert.Single((await Admin.SearchBackgroundTasksAsync(route.ProjectId, "needleword")).Items).TaskId);

        var foreign = await fixture.CreateWorldAsync(includeReviewer: false);
        var foreignBranch = (await Queries.GetConversationBranchesAsync(foreign.Project.ProjectId)).ActiveBranchId;
        foreach (var branchId in new[] { Guid.NewGuid(), foreignBranch })
        {
            await NotFoundAsync(() => Admin.GetBackgroundTasksAsync(route.ProjectId, branchId));
            await NotFoundAsync(() => Admin.GetBranchReceiverWorkAsync(route.ProjectId, branchId));
        }

        await Admin.DeleteConversationBranchAsync(route.ProjectId, other.BranchId, new DeleteConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId, ExpectedVersion = other.Version }, fixture.Options());
        await NotFoundAsync(() => Admin.GetBackgroundTasksAsync(route.ProjectId, other.BranchId));
        await NotFoundAsync(() => Admin.GetBranchReceiverWorkAsync(route.ProjectId, other.BranchId));
        Assert.Empty((await Admin.SearchBackgroundTasksAsync(route.ProjectId, "needleword")).Items);
        Assert.Equal(["bg-active"], (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items.Select(item => item.Task.Id));
    }

    [Fact]
    public async Task Search_uses_the_first_matching_field_message_search_excerpts_and_newest_started_first()
    {
        var route = await RouteAsync();
        var longResult = new string('r', 439) + "\U0001F600" + new string('y', 59) + "NEEDLEword" + new string('z', 600);
        var tasks = new[]
        {
            Bg("t-title", ReceiverWorkItemStatuses.Running, At.AddMinutes(6)) with { Title = "Fixed NeedleWord title", Detail = "needleword detail too" },
            Bg("t-detail", ReceiverWorkItemStatuses.Completed, At.AddMinutes(5)) with { Detail = "Fixed detail with needleWORD" },
            Bg("t-result", ReceiverWorkItemStatuses.Completed, At.AddMinutes(4)) with { Result = longResult, ResultTruncated = true },
            Bg("t-activity", ReceiverWorkItemStatuses.Failed, At.AddMinutes(3)) with { LatestActivity = "needleword activity" },
            Bg("t-label", ReceiverWorkItemStatuses.Cancelled, At.AddMinutes(2)) with { AgentLabel = "fixed/needleword/helper" },
            Bg("t-none", ReceiverWorkItemStatuses.Completed, At.AddMinutes(7)) with { Model = "needleword-model" }
        };
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, tasks))).Accepted);

        var result = await Admin.SearchBackgroundTasksAsync(route.ProjectId, "NeedleWord");
        Assert.False(result.Truncated);
        Assert.Equal(["t-title", "t-detail", "t-result", "t-activity", "t-label"], result.Items.Select(item => item.TaskId));
        Assert.Equal([BackgroundTaskSearchFields.Title, BackgroundTaskSearchFields.Detail, BackgroundTaskSearchFields.Result,
            BackgroundTaskSearchFields.LatestActivity, BackgroundTaskSearchFields.AgentLabel], result.Items.Select(item => item.Field));
        var first = result.Items[0];
        Assert.Equal("Fixed NeedleWord title", first.Excerpt);
        Assert.Equal(6, first.MatchStart);
        Assert.Equal(10, first.MatchLength);
        Assert.Equal("Fixed NeedleWord title", first.Title);
        Assert.Equal(ReceiverWorkItemStatuses.Running, first.Status);
        Assert.Equal(ReceiverBackgroundTaskKinds.Subagent, first.Kind);
        Assert.True(first.Live);
        Assert.Equal(route.World.Developer.Agent.Name, first.AgentName);
        Assert.Equal("session-a", first.SessionKey);
        Assert.Equal(At.AddMinutes(6), first.StartedAt);

        // The 60-unit lead would start inside the emoji; the excerpt keeps the pair whole and stays within 320 units.
        var hit = result.Items[2];
        Assert.True(hit.Excerpt.Length <= 320);
        Assert.Equal(61, hit.MatchStart);
        Assert.StartsWith("\U0001F600", hit.Excerpt, StringComparison.Ordinal);
        Assert.Equal("NEEDLEword", hit.Excerpt.Substring(hit.MatchStart, hit.MatchLength));
        Assert.Equal(longResult.Substring(439, 320), hit.Excerpt);

        // Non-ASCII letters are not case folded (same as message search).
        Assert.Empty((await Admin.SearchBackgroundTasksAsync(route.ProjectId, "ÄÖ")).Items);

        foreach (var query in new[] { "", "   ", new string('q', 201), "bad\0query", "lone\uD800" })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SearchBackgroundTasksAsync(route.ProjectId, query));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            Assert.Equal("query", error.Details!["field"]);
            if (query.Trim().Length > 0) Assert.DoesNotContain(query, error.Message, StringComparison.Ordinal);
        }
        await NotFoundAsync(() => Admin.SearchBackgroundTasksAsync(Guid.NewGuid(), "needleword"));
    }

    [Fact]
    public async Task Search_returns_at_most_100_hits_and_reports_truncation()
    {
        var route = await RouteAsync();
        var revision = 0L;
        async Task AddAsync(int from, int count)
        {
            var tasks = Enumerable.Range(from, count).Select(number =>
                Bg($"many-{number:D3}", ReceiverWorkItemStatuses.Completed, At.AddSeconds(number)) with { Title = $"Fixed ManyHits {number}" }).ToArray();
            Assert.True((await SyncAsync(route, Command(route, "session-a", ++revision, tasks))).Accepted);
        }
        await AddAsync(0, 50);
        await AddAsync(50, 50);
        var exact = await Admin.SearchBackgroundTasksAsync(route.ProjectId, "manyhits");
        Assert.Equal(100, exact.Items.Count);
        Assert.False(exact.Truncated);

        await AddAsync(100, 1);
        var limited = await Admin.SearchBackgroundTasksAsync(route.ProjectId, "manyhits");
        Assert.True(limited.Truncated);
        Assert.Equal(Enumerable.Range(1, 100).Reverse().Select(number => $"many-{number:D3}"), limited.Items.Select(item => item.TaskId));
    }

    public static TheoryData<string, string> InvalidSamples => new()
    {
        { "too_many", "snapshot.background_tasks" },
        { "null_task", "snapshot.background_tasks[1]" },
        { "id_empty", "snapshot.background_tasks[0].id" },
        { "id_long", "snapshot.background_tasks[0].id" },
        { "id_control", "snapshot.background_tasks[0].id" },
        { "id_duplicate", "snapshot.background_tasks[1].id" },
        { "kind_unknown", "snapshot.background_tasks[0].kind" },
        { "status_unknown", "snapshot.background_tasks[0].status" },
        { "title_long", "snapshot.background_tasks[0].title" },
        { "detail_long", "snapshot.background_tasks[0].detail" },
        { "agent_label_long", "snapshot.background_tasks[0].agent_label" },
        { "model_long", "snapshot.background_tasks[0].model" },
        { "latest_activity_long", "snapshot.background_tasks[0].latest_activity" },
        { "result_long", "snapshot.background_tasks[1].result" },
        { "result_control", "snapshot.background_tasks[1].result" },
        { "title_unpaired", "snapshot.background_tasks[0].title" },
        { "detail_unpaired", "snapshot.background_tasks[0].detail" },
        { "ended_before_started", "snapshot.background_tasks[0].ended_at" },
        { "negative_duration", "snapshot.background_tasks[0].duration_ms" },
        { "negative_activity", "snapshot.background_tasks[0].activity_count" },
        { "exit_code_on_subagent", "snapshot.background_tasks[0].exit_code" },
        { "operations_on_command", "snapshot.background_tasks[0].operations" },
        { "duplicate_operations", "snapshot.background_tasks[0].operations[1].id" },
        { "operation_tool_invalid", "snapshot.background_tasks[0].operations[0].tool" }
    };

    [Theory]
    [MemberData(nameof(InvalidSamples))]
    public async Task Invalid_background_tasks_are_422_with_the_field_and_without_echoing_content(string sample, string field)
    {
        var route = await RouteAsync();
        var command = Invalid(Command(route, "session-a", 1, [Bg("bg-0", ReceiverWorkItemStatuses.Running, At), Bg("bg-1", ReceiverWorkItemStatuses.Completed, At)]), sample);
        if (sample.Contains("unpaired", StringComparison.Ordinal) || sample == "null_task")
        {
            // JSON text cannot carry a lone surrogate (or a null entry) through the contract parser; check the service rule directly.
            var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
            using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            {
                var failure = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                    fixture.GetService<IReceiverWorkService>().SyncAsync(route.ProjectId, command));
                Assert.Equal(BusinessErrorCodes.ValidationError, failure.Code);
                Assert.Equal(field, failure.Details!["field"]);
                Assert.DoesNotContain(Marker, failure.Message, StringComparison.Ordinal);
            }
        }
        else
        {
            using var response = await SyncRawAsync(route, command);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Marker, body, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(body);
            var error = json.RootElement.GetProperty("error");
            Assert.Equal(BusinessErrorCodes.ValidationError, error.GetProperty("code").GetString());
            Assert.Equal(field, error.GetProperty("details").GetProperty("field").GetString());
        }
        Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        Assert.Equal(0, await CountAsync(route.ProjectId));
    }

    [Fact]
    public async Task Limit_edges_and_allowed_text_are_accepted()
    {
        var route = await RouteAsync();
        string Fill(int length) => (Marker + " line\r\n\ttab \U0001F600 ").PadRight(length, 'x');
        var tasks = Enumerable.Range(0, ReceiverBackgroundTaskLimits.MaxTasks).Select(index => Bg(
            index == 0 ? new string('i', ReceiverBackgroundTaskLimits.MaxIdLength) : $"edge-{index}", ReceiverWorkItemStatuses.Unknown, At) with
        {
            Kind = ReceiverBackgroundTaskKinds.Command, ExitCode = -1, DurationMs = 0, ActivityCount = 0, EndedAt = At,
            Title = Fill(ReceiverBackgroundTaskLimits.MaxTitleLength), Detail = Fill(ReceiverBackgroundTaskLimits.MaxDetailLength),
            AgentLabel = Fill(ReceiverBackgroundTaskLimits.MaxAgentLabelLength), Model = Fill(ReceiverBackgroundTaskLimits.MaxModelLength),
            LatestActivity = Fill(ReceiverBackgroundTaskLimits.MaxLatestActivityLength), Result = Fill(ReceiverBackgroundTaskLimits.MaxResultLength),
            ResultTruncated = true
        }).ToArray();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, tasks))).Accepted);
        var items = (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal(ReceiverBackgroundTaskLimits.MaxTasks, items.Count);
        Assert.Equal(tasks[0], items.Single(item => item.Task.Id == tasks[0].Id).Task);
        Assert.Equal(Bg("other", ReceiverWorkItemStatuses.Running, At) with { Kind = ReceiverBackgroundTaskKinds.Other },
            (await RoundTripAsync(route, Bg("other", ReceiverWorkItemStatuses.Running, At) with { Kind = ReceiverBackgroundTaskKinds.Other })));
    }

    [Fact]
    public async Task Background_tasks_are_not_visible_over_harness_http_reads_or_mcp()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1, [Bg("bg-hidden", ReceiverWorkItemStatuses.Running, At)]))).Accepted);
        foreach (var path in new[]
        {
            $"/api/v1/projects/{route.ProjectId}/members", $"/api/v1/projects/{route.ProjectId}/snapshot",
            $"/api/v1/projects/{route.ProjectId}/messages",
            $"/api/v1/projects/{route.ProjectId}/participation/context?membership_id={route.MembershipId}"
        })
        {
            using var response = await route.World.Developer.Client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Marker, body, StringComparison.Ordinal);
            Assert.DoesNotContain("bg-hidden", body, StringComparison.Ordinal);
            Assert.DoesNotContain("background_task", body, StringComparison.Ordinal);
        }
        foreach (var path in new[] { "background-tasks", "background-tasks/search?query=fixed", "receiver-work/background-tasks" })
        {
            using var read = await route.World.Developer.Client.GetAsync($"/api/v1/projects/{route.ProjectId}/{path}");
            Assert.False(read.IsSuccessStatusCode);
        }

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            route.World.Developer.Client, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var mcp = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var tools = await mcp.ListToolsAsync();
        Assert.DoesNotContain(tools, tool => tool.Name.Contains("background", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<ReceiverBackgroundTask> RoundTripAsync(Route route, ReceiverBackgroundTask task)
    {
        Assert.True((await SyncAsync(route, Command(route, "session-a", 2, [task]))).Accepted);
        return (await Admin.GetBackgroundTasksAsync(route.ProjectId, null)).Items.Single(item => item.Task.Id == task.Id).Task;
    }

    private static async Task NotFoundAsync(Func<Task> action) =>
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action)).Code);

    private async Task AddStoredAsync(Route route, Guid branchId, string sessionKey, ReceiverBackgroundTask task)
    {
        await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var row = ReceiverBackgroundTaskRecord.Create(route.ProjectId, route.World.Developer.Agent.AgentId, route.MembershipId, branchId, sessionKey, task.Id);
        row.Replace(route.World.Developer.Connector.ConnectorId, Guid.NewGuid(), 7, task.Kind, task.Status, task.StartedAt, task.UpdatedAt,
            JsonSerializer.Serialize(task, HarnessJson.Options), At);
        write.Add(row);
        var work = ReceiverWorkState.Create(route.ProjectId, route.World.Developer.Agent.AgentId, route.MembershipId, branchId);
        work.Replace(route.World.Developer.Connector.ConnectorId, Guid.NewGuid(), 7, sessionKey, 1,
            """{"updated_at":"2026-11-05T08:00:00.000Z","files":[],"plan":[],"steps":[]}""", At);
        write.Add(work);
        await write.SaveChangesAsync(CancellationToken.None);
        await write.CommitAsync(CancellationToken.None);
    }

    private async Task<int> CountAsync(Guid projectId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<ReceiverBackgroundTaskRecord>().Count(row => row.ProjectId == projectId);
    }

    private static ReceiverWorkSyncCommand Invalid(ReceiverWorkSyncCommand command, string sample)
    {
        var tasks = command.Snapshot.BackgroundTasks!;
        var first = tasks[0];
        var second = tasks[1];
        ReceiverWorkSyncCommand With(params ReceiverBackgroundTask[] values) => command with { Snapshot = command.Snapshot with { BackgroundTasks = values } };
        ReceiverWorkSyncCommand First(ReceiverBackgroundTask value) => With(value, second);
        return sample switch
        {
            "too_many" => With(Enumerable.Range(0, ReceiverBackgroundTaskLimits.MaxTasks + 1).Select(index => first with { Id = $"bg-{index}" }).ToArray()),
            "null_task" => With(first, null!),
            "id_empty" => First(first with { Id = "" }),
            "id_long" => First(first with { Id = new string('i', ReceiverBackgroundTaskLimits.MaxIdLength + 1) }),
            "id_control" => First(first with { Id = "bg\n0" }),
            "id_duplicate" => With(first, second with { Id = first.Id }),
            "kind_unknown" => First(first with { Kind = "delegation" }),
            "status_unknown" => First(first with { Status = "paused" }),
            "title_long" => First(first with { Title = Marker + new string('t', ReceiverBackgroundTaskLimits.MaxTitleLength) }),
            "detail_long" => First(first with { Detail = Marker + new string('d', ReceiverBackgroundTaskLimits.MaxDetailLength) }),
            "agent_label_long" => First(first with { AgentLabel = Marker + new string('a', ReceiverBackgroundTaskLimits.MaxAgentLabelLength) }),
            "model_long" => First(first with { Model = Marker + new string('m', ReceiverBackgroundTaskLimits.MaxModelLength) }),
            "latest_activity_long" => First(first with { LatestActivity = Marker + new string('l', ReceiverBackgroundTaskLimits.MaxLatestActivityLength) }),
            "result_long" => With(first, second with { Result = Marker + new string('r', ReceiverBackgroundTaskLimits.MaxResultLength) }),
            "result_control" => With(first, second with { Result = Marker + "\u0007" }),
            "title_unpaired" => First(first with { Title = Marker + "\uD800" }),
            "detail_unpaired" => First(first with { Detail = Marker + "\uDC00" }),
            "ended_before_started" => First(first with { EndedAt = first.StartedAt.AddSeconds(-1) }),
            "negative_duration" => First(first with { DurationMs = -1 }),
            "negative_activity" => First(first with { ActivityCount = -1 }),
            "exit_code_on_subagent" => First(first with { ExitCode = 1 }),
            "operations_on_command" => First(first with { Kind = ReceiverBackgroundTaskKinds.Command, Operations = [] }),
            "duplicate_operations" => First(first with { Operations = [Operation("same-id", "read", 0), Operation("same-id", "write", 1)] }),
            "operation_tool_invalid" => First(first with { Operations = [Operation("native-0", Marker + " invalid_tool", 0)] }),
            _ => throw new ArgumentOutOfRangeException(nameof(sample))
        };
    }

    private static ReceiverBackgroundTask Bg(string id, string status, DateTimeOffset startedAt, DateTimeOffset? updatedAt = null) => new()
    {
        Id = id, Kind = ReceiverBackgroundTaskKinds.Subagent, Title = Marker + "-TITLE fixed " + id, Detail = Marker + "-DETAIL fixed",
        Model = "fixed-model", Status = status, StartedAt = startedAt, UpdatedAt = updatedAt ?? startedAt, ActivityCount = 1,
        LatestActivity = Marker + "-ACTIVITY fixed"
    };

    private static ReceiverBackgroundTaskOperation Operation(string id, string tool, int seconds) =>
        new() { Id = id, Tool = tool, At = At.AddSeconds(seconds) };

    private static ReceiverWorkSyncCommand Command(Route route, string sessionKey, long revision, IReadOnlyList<ReceiverBackgroundTask>? tasks) => new()
    {
        MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = route.Binding.Generation,
        SessionKey = sessionKey, Revision = revision,
        Snapshot = new ReceiverWorkSnapshot { UpdatedAt = At, Files = [], Plan = [], Steps = [], BackgroundTasks = tasks }
    };

    private sealed class Route
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; init; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
    }

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).Workspace!;
        var route = new Route { World = world, ProjectId = world.Project.ProjectId, MembershipId = member.MembershipId, Binding = binding };
        await ReportAsync(route);
        return route;
    }

    private async Task ReportAsync(Route route)
    {
        var seq = ++route.Seq;
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
            Session = "ready", Activity = "idle", ActivitySince = route.StartedAt, WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport { Generation = route.Binding.Generation, RequestId = route.Binding.RequestId, State = "ready",
                ActualPath = fixture.DataDirectory, HostName = Environment.MachineName, PathKind = "windows" }
        };
        using var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task<HttpResponseMessage> SyncRawAsync(Route route, ReceiverWorkSyncCommand command) =>
        route.World.Developer.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-work/sync",
            new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private static async Task<ReceiverWorkSyncResult> SyncAsync(Route route, ReceiverWorkSyncCommand command)
    {
        using var response = await SyncRawAsync(route, command);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").Deserialize<ReceiverWorkSyncResult>(HarnessJson.Options)!;
    }
}
