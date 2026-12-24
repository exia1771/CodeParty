using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>receivers.work (docs/contracts/receiver-work.md). Only fixed fake text is used.</summary>
public sealed class ReceiverWorkTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string FakeThought = "FAKE-WORK-THOUGHT fixed text";
    private const string FakeCommand = "FAKE-WORK-COMMAND fixed";
    private const string FakePath = "src/FakeWorkFile.cs";
    private static readonly DateTimeOffset At = new(2026, 11, 3, 8, 0, 0, TimeSpan.Zero);

    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task File_worktrees_round_trip_independently_and_metadata_refresh_keeps_line_totals()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverWorkFileWorktrees);
        var route = await RouteAsync();
        var windows = new ReceiverWorktreeView { Path = @"D:\fake\Hub\.worktrees\one", Branch = "feature/one", Head = new string('a', 40) };
        var posix = new ReceiverWorktreeView { Path = "/fake/Receiver/.worktrees/two", Branch = null, Head = new string('b', 64) };
        var file = Command(route, "file-trees", 1).Snapshot.Files[0];
        var files = new[]
        {
            file with { Path = "Hub/.worktrees/one/src/a.cs", Worktree = windows },
            file with { Path = "Receiver/.worktrees/two/src/b.mjs", Worktree = posix },
            file with { Path = "unobserved.txt" },
            file with { Path = "unborn/file.txt", Worktree = new ReceiverWorktreeView { Path = "/fake/unborn", Branch = "main" } }
        };
        Assert.True((await SyncAsync(route, Command(route, "file-trees", 1, files))).Accepted);
        var stored = Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items).Snapshot.Files;
        Assert.Equal(windows, stored[0].Worktree);
        Assert.Equal(posix, stored[1].Worktree);
        Assert.Null(stored[2].Worktree);
        Assert.Null(stored[3].Worktree!.Head);
        Assert.Equal(files.Select(value => value.Path), stored.Select(value => value.Path));

        // Same directory after checkout: grouping identity stays the path, metadata changes only.
        files[0] = files[0] with { Worktree = windows with { Branch = "feature/next", Head = new string('c', 40) } };
        Assert.True((await SyncAsync(route, Command(route, "file-trees", 2, files))).Accepted);
        var refreshed = Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items).Snapshot.Files[0];
        Assert.Equal(windows.Path, refreshed.Worktree!.Path);
        Assert.Equal("feature/next", refreshed.Worktree.Branch);
        Assert.Equal(3, refreshed.AddedLines);
        Assert.Null(refreshed.RemovedLines);
        Assert.Equal(At, refreshed.UpdatedAt);
    }

    [Theory]
    [InlineData("relative/root", "main", null, ".path")]
    [InlineData("https://example.test/repo", "main", null, ".path")]
    [InlineData("/fake/.harness/private", "main", null, ".path")]
    [InlineData("/fake/repo\n", "main", null, ".path")]
    [InlineData("/fake/repo", "bad\nbranch", null, "")]
    [InlineData("/fake/repo", "main", "not-a-git-head", "")]
    public async Task Invalid_file_worktree_is_rejected_without_echoing_metadata(string path, string? branch, string? head, string suffix)
    {
        var route = await RouteAsync();
        var command = Command(route, "bad-tree", 1);
        var file = command.Snapshot.Files[0] with { Worktree = new ReceiverWorktreeView { Path = path, Branch = branch, Head = head } };
        using var response = await SyncRawAsync(route, Command(route, "bad-tree", 1, [file]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal("snapshot.files[0].worktree" + suffix, json.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
        Assert.DoesNotContain(path, body, StringComparison.Ordinal);
        Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
    }

    [Fact]
    public void Legacy_files_omit_unknown_worktree_on_the_wire()
    {
        var file = new ReceiverWorkFile { Path = "unknown.txt", Change = ReceiverWorkFileChanges.Modified, UpdatedAt = At };
        var json = JsonSerializer.Serialize(file, HarnessJson.Options);
        Assert.DoesNotContain("worktree", json, StringComparison.Ordinal);
        Assert.Null(JsonSerializer.Deserialize<ReceiverWorkFile>(json, HarnessJson.Options)!.Worktree);
    }

    [Fact]
    public async Task Sync_stores_the_snapshot_and_only_the_desktop_reads_it_as_current()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverWork);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverWorkUnplannedActivity);
        var route = await RouteAsync();
        var result = await SyncAsync(route, Command(route, "session-a", 1));
        Assert.True(result.Accepted);
        Assert.Equal(1, result.Revision);

        var list = await Admin.GetReceiverWorkAsync(route.ProjectId);
        Assert.Equal(route.ProjectId, list.ProjectId);
        var item = Assert.Single(list.Items);
        Assert.Equal(route.World.Developer.Agent.AgentId, item.AgentId);
        Assert.Equal(route.World.Developer.Agent.Name, item.AgentName);
        Assert.Equal(route.MembershipId, item.MembershipId);
        Assert.Equal("session-a", item.SessionKey);
        Assert.Equal(1, item.Revision);
        Assert.True(item.Current);
        var file = Assert.Single(item.Snapshot.Files);
        Assert.Equal(FakePath, file.Path);
        Assert.Equal(3, file.AddedLines);
        Assert.Null(file.RemovedLines);
        Assert.Equal(2, item.Snapshot.Plan.Count);
        var step = Assert.Single(item.Snapshot.Steps);
        Assert.Equal(FakeThought, step.Items[0].Text);
        Assert.Equal(FakeCommand, step.Items[1].Command);
        Assert.Equal(0, step.Items[1].ExitCode);

        // A connector principal cannot read it, and the sync result never echoes the snapshot.
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetReceiverWorkAsync(route.ProjectId));
            Assert.Equal(BusinessErrorCodes.Forbidden, denied.Code);
        }
        using var raw = await SyncRawAsync(route, Command(route, "session-a", 2));
        var body = await raw.Content.ReadAsStringAsync();
        Assert.DoesNotContain("FAKE-WORK", body, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains("FAKE-WORK", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Revision_is_monotonic_per_session_and_a_new_session_key_replaces_the_snapshot()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 2))).Accepted);
        var same = await SyncAsync(route, Command(route, "session-a", 2, files: []));
        Assert.False(same.Accepted);
        Assert.Equal(2, same.Revision);
        var older = await SyncAsync(route, Command(route, "session-a", 1, files: []));
        Assert.False(older.Accepted);
        Assert.Equal(2, older.Revision);
        Assert.Single(Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items).Snapshot.Files);

        Assert.True((await SyncAsync(route, Command(route, "session-a", 5, files: []))).Accepted);
        Assert.Empty(Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items).Snapshot.Files);

        var replaced = await SyncAsync(route, Command(route, "session-b", 1));
        Assert.True(replaced.Accepted);
        Assert.Equal(1, replaced.Revision);
        var item = Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        Assert.Equal("session-b", item.SessionKey);
        Assert.Equal(1, item.Revision);
        Assert.Single(item.Snapshot.Files);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Single(read.QueryNoTracking<ReceiverWorkState>().Where(row => row.ProjectId == route.ProjectId));
    }

    [Fact]
    public async Task Identity_lease_and_generation_are_fenced_and_a_restarted_receiver_starts_a_new_sequence()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 7))).Accepted);

        foreach (var stale in new[]
        {
            Command(route, "session-a", 8) with { Generation = route.Binding.Generation + 1 },
            Command(route, "session-a", 8) with { ReceiverInstanceId = Guid.NewGuid() }
        })
        {
            using var response = await SyncRawAsync(route, stale);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
        using (var unknown = await SyncRawAsync(route, Command(route, "session-a", 8) with { MembershipId = Guid.NewGuid() }))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        // Another member's connector cannot write this route.
        using (var other = await SyncRawAsync(route, Command(route, "session-a", 8), route.World.Lead.Client))
            Assert.False(other.IsSuccessStatusCode);
        // Another connector of the same friend is not the selected receiver.
        var second = await fixture.ConnectAsync(route.World.Developer.Agent, route.ProjectId);
        using (var notSelected = await SyncRawAsync(route, Command(route, "session-a", 8), second.Client))
            Assert.False(notSelected.IsSuccessStatusCode);
        // The desktop principal is not a receiver.
        var admin = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            fixture.GetService<IReceiverWorkService>().SyncAsync(route.ProjectId, Command(route, "session-a", 8)));
        Assert.Equal(BusinessErrorCodes.Forbidden, admin.Code);
        Assert.Equal(7, Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items).Revision);

        // An expired lease: the stored snapshot is last-known, and the instance can no longer write.
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            Assert.False(Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items).Current);
            using var expired = await SyncRawAsync(route, Command(route, "session-a", 8));
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }

        // A new instance takes the route: the old row is no longer current, the old instance is fenced,
        // and the restarted receiver's counter may begin again at 1 even for a resumed session.
        var oldInstance = route.InstanceId;
        route.InstanceId = Guid.NewGuid();
        route.StartedAt = route.StartedAt.AddSeconds(1);
        await ReportAsync(route);
        Assert.False(Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items).Current);
        using (var fenced = await SyncRawAsync(route, Command(route, "session-a", 9) with { ReceiverInstanceId = oldInstance }))
            Assert.Equal(HttpStatusCode.Conflict, fenced.StatusCode);
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1))).Accepted);
        var item = Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        Assert.True(item.Current);
        Assert.Equal(1, item.Revision);
    }

    public static TheoryData<string, string> InvalidSamples => new()
    {
        { "session_key_empty", "session_key" },
        { "session_key_long", "session_key" },
        { "session_key_control", "session_key" },
        { "revision_zero", "revision" },
        { "too_many_files", "snapshot.files" },
        { "path_empty", "snapshot.files[0].path" },
        { "path_long", "snapshot.files[0].path" },
        { "path_control", "snapshot.files[0].path" },
        { "path_unpaired", "snapshot.files[0].path" },
        { "change_unknown", "snapshot.files[0].change" },
        { "renamed_without_previous", "snapshot.files[0].previous_path" },
        { "negative_lines", "snapshot.files[0].added_lines" },
        { "too_many_plan", "snapshot.plan" },
        { "plan_id_duplicate", "snapshot.plan[1].id" },
        { "plan_id_long", "snapshot.plan[0].id" },
        { "plan_text_empty", "snapshot.plan[0].text" },
        { "plan_text_long", "snapshot.plan[0].text" },
        { "plan_status_unknown", "snapshot.plan[0].status" },
        { "too_many_steps", "snapshot.steps" },
        { "step_unknown_plan", "snapshot.steps[0].plan_entry_id" },
        { "step_duplicate", "snapshot.steps[1].plan_entry_id" },
        { "too_many_items", "snapshot.steps[0].items" },
        { "too_many_unplanned_items", "snapshot.unplanned_activity.items" },
        { "unplanned_item_id_control", "snapshot.unplanned_activity.items[0].id" },
        { "item_id_empty", "snapshot.steps[0].items[0].id" },
        { "item_id_long", "snapshot.steps[0].items[0].id" },
        { "kind_unknown", "snapshot.steps[0].items[0].kind" },
        { "status_unknown", "snapshot.steps[0].items[0].status" },
        { "title_long", "snapshot.steps[0].items[0].title" },
        { "command_on_thought", "snapshot.steps[0].items[0].command" },
        { "command_long", "snapshot.steps[0].items[1].command" },
        { "text_on_command", "snapshot.steps[0].items[1].text" },
        { "text_long", "snapshot.steps[0].items[0].text" },
        { "text_control", "snapshot.steps[0].items[0].text" },
        { "text_unpaired", "snapshot.steps[0].items[0].text" },
        { "too_many_paths", "snapshot.steps[0].items[1].paths" },
        { "item_path_control", "snapshot.steps[0].items[1].paths[0]" },
        { "ended_before_started", "snapshot.steps[0].items[1].ended_at" },
        { "negative_duration", "snapshot.steps[0].items[1].duration_ms" }
    };

    [Theory]
    [MemberData(nameof(InvalidSamples))]
    public async Task Invalid_snapshots_are_422_with_the_field_and_without_echoing_content(string sample, string field)
    {
        var route = await RouteAsync();
        var command = Invalid(Command(route, "session-a", 1), sample);
        if (sample.Contains("unpaired", StringComparison.Ordinal))
        {
            // JSON text cannot carry a lone surrogate through the contract parser; check the service rule directly.
            var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
            using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            {
                var failure = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                    fixture.GetService<IReceiverWorkService>().SyncAsync(route.ProjectId, command));
                Assert.Equal(BusinessErrorCodes.ValidationError, failure.Code);
                Assert.Equal(field, failure.Details!["field"]);
                Assert.DoesNotContain("FAKE-WORK", failure.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("FakeWorkFile", failure.Message, StringComparison.Ordinal);
            }
            Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
            return;
        }
        using var response = await SyncRawAsync(route, command);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("FAKE-WORK", body, StringComparison.Ordinal);
        Assert.DoesNotContain("FakeWorkFile", body, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(body);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(BusinessErrorCodes.ValidationError, error.GetProperty("code").GetString());
        Assert.Equal(field, error.GetProperty("details").GetProperty("field").GetString());
        Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
    }

    [Fact]
    public async Task Allowed_text_and_limit_edges_are_accepted()
    {
        var route = await RouteAsync();
        var command = Command(route, new string('k', ReceiverWorkLimits.MaxSessionKeyLength), 1);
        var step = command.Snapshot.Steps[0];
        command = command with
        {
            Snapshot = command.Snapshot with
            {
                Files = Enumerable.Range(0, ReceiverWorkLimits.MaxFiles).Select(index => new ReceiverWorkFile
                { Path = $"fake/{index}.txt", Change = ReceiverWorkFileChanges.Renamed, PreviousPath = $"old/{index}.txt", UpdatedAt = At }).ToArray(),
                Steps = [step with { Items = [step.Items[0] with { Text = "line one\r\nline two\tFAKE-WORK \U0001F600" }, step.Items[1]] }]
            }
        };
        Assert.True((await SyncAsync(route, command)).Accepted);
    }

    [Fact]
    public async Task Oversized_bodies_are_413_with_and_without_content_length()
    {
        var route = await RouteAsync();
        foreach (var known in new[] { true, false })
        {
            using var content = new OversizedContent(known);
            using var result = await route.World.Developer.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-work/sync", content);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, result.StatusCode);
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            Assert.Equal(BusinessErrorCodes.PayloadTooLarge, json.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(ReceiverWorkLimits.MaxBodyBytes, json.RootElement.GetProperty("error").GetProperty("details").GetProperty("limit_bytes").GetInt32());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Switched_off_thoughts_drop_the_text_and_clearing_thoughts_strips_stored_text(bool unplanned)
    {
        var route = await RouteAsync();
        var command = Command(route, "session-a", 1);
        if (unplanned)
        {
            var activity = new ReceiverWorkActivity { Items = Assert.Single(command.Snapshot.Steps).Items };
            command = command with { Snapshot = command.Snapshot with { Plan = [], Steps = [], UnplannedActivity = activity } };
        }
        IReadOnlyList<ReceiverWorkItem> ItemsOf(ReceiverWorkView view) => unplanned
            ? Assert.IsType<ReceiverWorkActivity>(view.Snapshot.UnplannedActivity).Items
            : Assert.Single(view.Snapshot.Steps).Items;

        Assert.True((await SyncAsync(route, command)).Accepted);
        Assert.Equal(FakeThought, ItemsOf(Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items))[0].Text);

        await Admin.ClearAgentThoughtsAsync(route.World.Developer.Agent.AgentId, fixture.Options());
        var cleared = Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        var clearedItems = ItemsOf(cleared);
        Assert.Null(clearedItems[0].Text);
        Assert.Equal(ReceiverWorkItemKinds.Thought, clearedItems[0].Kind);
        Assert.Equal(FakeCommand, clearedItems[1].Command);
        Assert.Equal(1, cleared.Revision);
        await AssertNoStoredThoughtAsync(route);

        var agent = (await Admin.GetTeamAgentsAsync(route.World.Team.TeamId)).Agents.Single(item => item.AgentId == route.World.Developer.Agent.AgentId);
        await Admin.UpdateAgentAsync(agent.AgentId, new UpdateAgentCommand { ExpectedVersion = agent.Version, ShowThoughts = false }, fixture.Options());
        Assert.True((await SyncAsync(route, command with { Revision = 2 })).Accepted);
        var off = Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        Assert.Equal(2, off.Revision);
        Assert.Null(ItemsOf(off)[0].Text);
        Assert.Equal(At, ItemsOf(off)[0].StartedAt);
        await AssertNoStoredThoughtAsync(route);
    }

    [Fact]
    public async Task Hub_session_restart_and_member_removal_delete_while_archive_keeps()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1))).Accepted);

        var project = (await Queries.GetSnapshotAsync(route.ProjectId)).Project;
        await Admin.ArchiveProjectAsync(route.ProjectId, new ArchiveProjectCommand { ExpectedVersion = project.Version }, fixture.Options());
        Assert.Equal(1, await CountAsync(route.ProjectId));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetReceiverWorkAsync(route.ProjectId));
        await Admin.RestoreProjectAsync(route.ProjectId, fixture.Options());
        Assert.Single((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        await ReportAsync(route); // Archiving stopped the route's report; the receiver reconnects.

        await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ExpectedGeneration = route.Binding.Generation }, fixture.Options());
        Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        Assert.Equal(0, await CountAsync(route.ProjectId));
        // The replaced native session cannot bring its panel back.
        using (var late = await SyncRawAsync(route, Command(route, "session-a", 2)))
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);

        var other = await RouteAsync();
        Assert.True((await SyncAsync(other, Command(other, "session-a", 1))).Accepted);
        await Admin.RemoveProjectMemberAsync(other.ProjectId, other.World.Developer.Agent.AgentId, fixture.Options());
        Assert.Equal(0, await CountAsync(other.ProjectId));
        Assert.Empty((await Admin.GetReceiverWorkAsync(other.ProjectId)).Items);
    }

    [Fact]
    public async Task Work_data_is_not_visible_over_harness_http_reads_or_mcp()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Command(route, "session-a", 1))).Accepted);
        foreach (var path in new[]
        {
            $"/api/v1/projects/{route.ProjectId}/members", $"/api/v1/projects/{route.ProjectId}/snapshot",
            $"/api/v1/projects/{route.ProjectId}/messages",
            $"/api/v1/projects/{route.ProjectId}/participation/context?membership_id={route.MembershipId}"
        })
        {
            using var response = await route.World.Developer.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("FAKE-WORK", body, StringComparison.Ordinal);
            Assert.DoesNotContain("FakeWorkFile", body, StringComparison.Ordinal);
            Assert.DoesNotContain("session-a", body, StringComparison.Ordinal);
        }
        using (var read = await route.World.Developer.Client.GetAsync($"/api/v1/projects/{route.ProjectId}/receiver-work"))
            Assert.False(read.IsSuccessStatusCode);
        using (var get = await route.World.Developer.Client.GetAsync($"/api/v1/projects/{route.ProjectId}/receiver-work/sync"))
            Assert.False(get.IsSuccessStatusCode);

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            route.World.Developer.Client, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var mcp = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var tools = await mcp.ListToolsAsync();
        Assert.DoesNotContain(tools, tool => tool.Name.Contains("work", StringComparison.OrdinalIgnoreCase) &&
            !tool.Name.Contains("workspace", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(tools, tool => tool.Name.Contains("timeline_activit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Chat_snapshots_keep_proved_observations_and_plan_versions_after_live_state_changes()
    {
        var route = await RouteAsync();
        var project = route.ProjectId;
        var branch = (await Queries.GetSnapshotAsync(project)).Project.ActiveBranchId!.Value;
        var commands = fixture.GetService<ICommandService>();
        async Task<(Guid MessageId, Guid EventId)> Input(Guid? reply = null)
        {
            var sent = await commands.SendMessageAsync(project, new SendMessageCommand
            { Body = "Fixed synthetic input", ParentMessageId = reply, Mentions = [route.World.Developer.Agent.AgentId],
                ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            var evt = read.QueryNoTracking<EventRecord>().Single(row => row.ProjectId == project &&
                row.Type == "message.created" && row.EntityId == sent.Data.MessageId);
            return (sent.Data.MessageId, evt.EventId);
        }
        var a = await Input();
        var b = await Input(a.MessageId);
        var deliveredOnly = await Input();
        var actionA = ReceiverKeys.ActionId(a.EventId);
        var actionB = ReceiverKeys.ActionId(b.EventId);
        var first = new ReceiverActiveTurn { ActionId = actionA, ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow };
        ReceiverRuntime Runtime(long used, DateTimeOffset at) => new()
        {
            ObservedAt = at,
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = new() { Value = used, Quality = MetricQuality.Reported, Source = "fixed.test" },
                WindowTokens = new() { Value = 1000, Quality = MetricQuality.Reported, Source = "fixed.test" },
                Basis = ContextBasis.ExactWindow,
                PublicSummary = "Synthetic context summary"
            }
        };
        await ReportAsync(route, first, runtime: Runtime(100, first.StartedAt));
        await ReportAsync(route, first, runtime: Runtime(250, first.StartedAt.AddSeconds(2)));
        await ReportAsync(route, first, runtime: Runtime(150, first.StartedAt.AddSeconds(1)));
        var command = Command(route, "snapshot-history", 1) with
        {
            TimelinePlanTurnKey = new string('a', 64), TimelinePlanSourceEventId = a.EventId
        };
        Assert.True((await SyncAsync(route, command)).Accepted);
        var second = new ReceiverActiveTurn { ActionId = actionB, ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow };
        var outcome = new ReceiverOutcome { EventId = a.EventId, ActionId = actionA, Outcome = ReceiverOutcomes.NoPublicReply, At = fixture.Clock.UtcNow };
        await ReportAsync(route, second, outcome, runtime: Runtime(700, second.StartedAt.AddMilliseconds(-1)));
        var planB = command.Snapshot.Plan.Select(entry => entry with { Text = "Fixed replacement checklist", Status = "completed" }).ToArray();
        Assert.True((await SyncAsync(route, command with { Revision = 2,
            TimelinePlanTurnKey = new string('b', 64), TimelinePlanSourceEventId = b.EventId,
            Snapshot = command.Snapshot with { Plan = planB, PlanUpdatedAt = At.AddSeconds(1) } })).Accepted);
        await ReportAsync(route, second, outcome);
        await ReportAsync(route, outcome: new ReceiverOutcome { EventId = deliveredOnly.EventId,
            Outcome = ReceiverOutcomes.Unknown, At = fixture.Clock.UtcNow });
        var one = await Admin.GetChatActivitySnapshotsAsync(project, branch, new() { Limit = 1, IncludeContext = true });
        Assert.True(one.HasMore);
        Assert.Equal("partial", one.Coverage);
        var itemB = Assert.Single(one.Items);
        Assert.Equal(b.MessageId, itemB.Attribution.AnchorMessageId);
        Assert.Equal(second, itemB.LastExecution);
        Assert.Null(itemB.LastOutcome);
        Assert.Null(itemB.Context);
        Assert.Equal("Fixed replacement checklist", itemB.Plan!.Entries![0].Text);
        var two = await Admin.GetChatActivitySnapshotsAsync(project, branch,
            new() { BeforeSequence = one.NextSequence, Limit = 1, IncludeContext = true });
        Assert.False(two.HasMore);
        var itemA = Assert.Single(two.Items);
        Assert.Equal(a.MessageId, itemA.Attribution.AnchorMessageId);
        Assert.Equal(first, itemA.LastExecution);
        Assert.Equal(outcome, itemA.LastOutcome);
        Assert.Equal(250, itemA.Context?.UsedTokens.Value);
        Assert.Equal(1000, itemA.Context?.WindowTokens.Value);
        Assert.Null(itemA.Context?.PublicSummary);
        Assert.Equal("Fixed first step", itemA.Plan!.Entries![0].Text);
        Assert.Empty(itemA.Usage);
        Assert.True(one.LatestSequence > two.NextSequence);
        var targeted = new ChatActivitySnapshotQuery { IncludeHistory = false, IncludeContext = true,
            Turns = [new(route.MembershipId, actionA), new(route.MembershipId, actionA),
                new(route.MembershipId, ReceiverKeys.ActionId(deliveredOnly.EventId)), new(Guid.NewGuid(), actionA)] };
        var detail = await Admin.GetChatActivitySnapshotsAsync(project, branch, targeted);
        Assert.Null(detail.NextSequence);
        Assert.Equal(a.EventId, Assert.Single(detail.Items).Attribution.SourceEventId);
        var legacy = await Admin.GetChatActivitySnapshotsAsync(project, branch, targeted with { IncludeContext = false });
        Assert.Null(Assert.Single(legacy.Items).Context);
        Assert.DoesNotContain("\"context\":", JsonSerializer.Serialize(legacy, HarnessJson.Options), StringComparison.Ordinal);
        Assert.DoesNotContain("\"include_context\":",
            JsonSerializer.Serialize(targeted with { IncludeContext = false }, HarnessJson.Options), StringComparison.Ordinal);
        using (var remote = new RemoteServiceFactory(new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, fixture.Client))
        {
            var rpc = await remote.Create<IAdminService>().GetChatActivitySnapshotsAsync(project, branch, targeted);
            Assert.Equal(JsonSerializer.Serialize(detail, HarnessJson.Options), JsonSerializer.Serialize(rpc, HarnessJson.Options));
        }
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.GetChatActivitySnapshotsAsync(project, branch, targeted))).Code);
        await Admin.ClearConversationBranchHistoryAsync(project, branch, fixture.Options());
        Assert.Empty((await Admin.GetChatActivitySnapshotsAsync(project, branch, targeted)).Items);
        Assert.Empty((await Admin.GetChatActivitySnapshotsAsync(project, branch, new())).Items);
    }

    [Fact]
    public async Task Chat_snapshots_keep_parallel_members_distinct_and_scope_pagination_to_branch()
    {
        var route = await RouteAsync();
        var project = route.ProjectId;
        var branch = (await Queries.GetSnapshotAsync(project)).Project.ActiveBranchId!.Value;
        var lead = route.World.Lead;
        var invite = await Admin.InviteProjectMembersAsync(project, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = lead.Agent.AgentId, ConnectorId = lead.Connector.ConnectorId }] }, fixture.Options());
        var leadMembership = invite.Data.Members.Single(row => row.AgentId == lead.Agent.AgentId).MembershipId;
        var leadBinding = (await Queries.GetMembersAsync(project)).Members.Single(row => row.AgentId == lead.Agent.AgentId).Workspace!;
        var leadRoute = new Route { World = route.World, ProjectId = project, MembershipId = leadMembership, Binding = leadBinding };
        await ReportAsync(leadRoute, client: lead.Client);
        async Task<(Guid MessageId, Guid EventId)> Input(Guid[] mentions, Guid? reply = null)
        {
            var sent = await fixture.GetService<ICommandService>().SendMessageAsync(project, new SendMessageCommand
            { Body = "Synthetic input", Mentions = mentions, ParentMessageId = reply,
                ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            var evt = read.QueryNoTracking<EventRecord>().Single(row => row.ProjectId == project &&
                row.Type == "message.created" && row.EntityId == sent.Data.MessageId);
            return (sent.Data.MessageId, evt.EventId);
        }
        var dev = route.World.Developer.Agent.AgentId;
        var root = await Input([dev, lead.Agent.AgentId]);
        var action = ReceiverKeys.ActionId(root.EventId);
        var first = new ReceiverActiveTurn { ActionId = action, ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow };
        var parallel = first with { ExecutionId = Guid.NewGuid() };
        await ReportAsync(route, first);
        await ReportAsync(leadRoute, parallel, client: lead.Client);
        var initial = await Admin.GetChatActivitySnapshotsAsync(project, branch, new());
        Assert.Equal(2, initial.Items.Count);
        Assert.Equal(2, initial.Items.Select(row => row.Attribution.MembershipId).Distinct().Count());
        var reply = await Input([dev], root.MessageId);
        var replyAction = ReceiverKeys.ActionId(reply.EventId);
        // An actual reported outcome can prove a silent completed action, even if no
        // active heartbeat was observed. Its start/execution remain unknown.
        var result = new ReceiverOutcome { EventId = reply.EventId, ActionId = replyAction,
            Outcome = ReceiverOutcomes.NoPublicReply, At = fixture.Clock.UtcNow };
        await ReportAsync(route, outcome: result);
        var query = new ChatActivitySnapshotQuery { AfterSequence = initial.LatestSequence,
            Turns = [new(leadMembership, action), new(route.MembershipId, replyAction)] };
        var updated = await Admin.GetChatActivitySnapshotsAsync(project, branch, query);
        Assert.Equal(2, updated.Items.Count);
        var newItem = Assert.Single(updated.Items, row => row.Attribution.ActionId == replyAction);
        Assert.Equal(reply.MessageId, newItem.Attribution.AnchorMessageId);
        Assert.Equal(result, newItem.LastOutcome);
        Assert.Null(newItem.LastExecution);
        Assert.Null(newItem.FirstStartedAt);
        Assert.Equal(newItem.Sequence, updated.NextSequence);
        var unchanged = Assert.Single(updated.Items, row => row.Attribution.MembershipId == leadMembership);
        Assert.Equal(root.MessageId, unchanged.Attribution.AnchorMessageId);
        Assert.Equal(parallel, unchanged.LastExecution);
        Assert.Null(unchanged.LastOutcome);
        Assert.Equal(3, (await Admin.GetChatActivitySnapshotsAsync(project, branch, new())).Items.Count);
        var branches = await Queries.GetConversationBranchesAsync(project);
        var created = (await Admin.CreateConversationBranchAsync(project,
            new HarnessHub.Contracts.Branches.CreateConversationBranchCommand { ExpectedBranchRevision = branches.BranchRevision,
                ExpectedActiveBranchId = branches.ActiveBranchId, CreateOnly = true }, fixture.Options())).Data;
        var other = created.Branches.Single(item => item.BranchId != branch).BranchId;
        Assert.Empty((await Admin.GetChatActivitySnapshotsAsync(project, other, query)).Items);
    }

    [Fact]
    public async Task Member_turn_snapshots_follow_native_turns_across_pages_and_clear()
    {
        var route = await RouteAsync();
        var project = route.ProjectId;
        var branch = (await Queries.GetSnapshotAsync(project)).Project.ActiveBranchId!.Value;
        async Task<Guid> Input(string body, bool steer = false)
        {
            var sent = await fixture.GetService<ICommandService>().SendMessageAsync(project, new SendMessageCommand
            {
                Body = body, Mentions = [route.World.Developer.Agent.AgentId],
                SteerActiveTurn = steer, ClientMessageId = Guid.NewGuid().ToString("N")
            }, fixture.Options());
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(default);
            return read.QueryNoTracking<EventRecord>().Single(e => e.ProjectId == project &&
                e.Type == "message.created" && e.EntityId == sent.Data.MessageId).EventId;
        }
        var trigger = await Input("Synthetic start");
        var unrelated = await Input("Unrelated input");
        var steer = await Input("Synthetic follow-up", true);
        static string Hash(string text) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var counter = new CounterValue { Value = 2, Quality = MetricQuality.Reported, Source = "fixture" };
        ReceiverUsageEntry Turn(int n, Guid received) => new()
        {
            ProjectId = project, MembershipId = route.MembershipId, BranchId = branch, SourceEventId = trigger,
            SessionKey = Hash("ledger"), TurnKey = Hash($"usage-{n}"),
            EntryId = Hash(Hash("ledger") + ":" + Hash($"usage-{n}")), ActivitySourceConfirmed = true,
            OccurredAt = At.AddMinutes(n), ObservedAt = fixture.Clock.UtcNow,
            Usage = new() { Coverage = "self", InputTokens = counter, OutputTokens = counter,
                CachedInputTokens = counter, ReasoningOutputTokens = counter },
            TurnSnapshot = new() { TimelineTurnKey = Hash($"timeline-{n}"), ReceivedEventIds = [received, unrelated],
                SubagentCount = 1, SubagentLabels = [$"helper-{n}"] }
        };
        var sync = new ReceiverUsageSync { ReceiverInstanceId = route.InstanceId,
            Entries = [Turn(1, trigger), Turn(2, steer), Turn(0, trigger) with { TurnSnapshot = null }] };
        using var response = await route.World.Developer.Client.PostAsync("/api/v1/receiver-usage/sync",
            new StringContent(JsonSerializer.Serialize(sync, HarnessJson.Options), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Work sync can arrive after usage. Both turns have the same action and different native keys.
        for (var n = 1; n <= 2; n++)
        {
            var key = Hash($"timeline-{n}");
            var work = Command(route, "work-session", n);
            var step = work.Snapshot.Steps[0];
            var item = step.Items[1] with { Id = $"shell-{n}", Command = $"echo {n}" };
            Assert.True((await SyncAsync(route, work with
            {
                Snapshot = work.Snapshot with
                {
                    Steps = [step with { Items = [step.Items[0], item] }],
                    Plan = [work.Snapshot.Plan[0] with { Text = $"Task {n}", Status = ReceiverWorkPlanStatuses.Completed,
                        CompletedAt = At.AddSeconds(n) }],
                    PlanUpdatedAt = At.AddSeconds(n)
                },
                TimelineAttribution = [new() { ItemId = item.Id, TurnKey = key, SourceEventId = trigger }],
                TimelinePlanSourceEventId = trigger, TimelinePlanTurnKey = key
            })).Accepted);
        }
        var clear = Command(route, "work-session", 3);
        Assert.True((await SyncAsync(route, clear with
        {
            Snapshot = clear.Snapshot with { Plan = [], Steps = [], PlanUpdatedAt = At.AddSeconds(3) },
            TimelinePlanSourceEventId = trigger, TimelinePlanTurnKey = Hash("timeline-2")
        })).Accepted);
        var timeline = await Admin.GetTimelineActivitiesAsync(project, branch, new());
        Assert.Contains(timeline.Items, item => item.TurnKey == Hash("timeline-2") && item.Subtype == "cleared");
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
            { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, fixture.Client);
        var admin = remote.Create<IAdminService>();
        Assert.All((await admin.GetMemberTurnHistoryAsync(project, branch, route.MembershipId, new())).Items,
            item => Assert.Null(item.Snapshot));
        Task<MemberTurnHistoryPage> Page(string? before = null) =>
            admin.GetMemberTurnHistoryAsync(project, branch, route.MembershipId,
                new() { IncludeSnapshots = true, Limit = 1, Before = before });
        string? cursor = null;
        for (var n = 2; n >= 1; n--)
        {
            var page = await Page(cursor);
            var row = Assert.Single(page.Items);
            Assert.Equal(sync.Entries[n - 1].EntryId, row.Turn.EntryId);
            var snapshot = Assert.IsType<MemberTurnSnapshotView>(row.Snapshot);
            Assert.Equal($"echo {n}", Assert.Single(snapshot.Commands).Preview);
            Assert.Equal(new MemberTurnTaskView($"Task {n}", "completed"), Assert.Single(snapshot.Tasks));
            Assert.Equal($"helper-{n}", Assert.Single(snapshot.SubagentLabels));
            Assert.Equal(n == 1 ? "Synthetic start" : "Synthetic follow-up", Assert.Single(snapshot.Messages));
            Assert.DoesNotContain(FakeThought, JsonSerializer.Serialize(snapshot));
            cursor = Assert.IsType<string>(page.NextCursor);
        }
        Assert.Null(Assert.Single((await Page(cursor)).Items).Snapshot);
        await Admin.ClearConversationBranchHistoryAsync(project, branch, fixture.Options());
        Assert.Empty((await Page()).Items);
    }

    [Fact]
    public async Task Activity_attribution_uses_the_original_delivery_and_never_rebinds_late_work()
    {
        var route = await RouteAsync();
        var project = route.ProjectId;
        var branch = (await Queries.GetSnapshotAsync(project)).Project.ActiveBranchId!.Value;
        var agent = route.World.Developer.Agent.AgentId;
        var commands = fixture.GetService<ICommandService>();
        async Task<(Guid MessageId, Guid EventId)> Input()
        {
            var sent = await commands.SendMessageAsync(project, new SendMessageCommand
            { Body = "Fixed synthetic input", Mentions = [agent], ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            var evt = read.QueryNoTracking<EventRecord>().Single(row => row.ProjectId == project &&
                row.Type == "message.created" && row.EntityId == sent.Data.MessageId);
            return (sent.Data.MessageId, evt.EventId);
        }
        var a = await Input();
        var b = await Input();
        var turnA = new ActivityTurnRef(route.MembershipId, ReceiverKeys.ActionId(a.EventId));
        var turnB = new ActivityTurnRef(route.MembershipId, ReceiverKeys.ActionId(b.EventId));
        var key = $"act:{turnA.ActionId}:1";
        var sent = await fixture.SendCommandAsync<SendMessageResult>(route.World.Developer.Client, project,
            CommandOperations.MessagesSend, new SendMessageCommand { MembershipId = route.MembershipId,
                Body = "Fixed reply without a parent", ClientMessageId = key }, key);
        var replyId = sent.Data.MessageId;
        var command = Command(route, "activity-proof", 1);
        var nativeKey = new string('a', 64);
        var background = new ReceiverBackgroundTask { Id = "fixed-bg", Kind = "command", Status = "running", StartedAt = At, UpdatedAt = At };
        command = command with
        {
            Snapshot = command.Snapshot with
            {
                BackgroundTasks = [background],
                UnplannedActivity = new ReceiverWorkActivity { Items = [new ReceiverWorkItem
                { Id = "unknown-delivery-tool", Kind = "tool", Status = "completed", StartedAt = At }] }
            },
            TimelineAttribution = [new() { ItemId = "call-1", TurnKey = nativeKey, SourceEventId = a.EventId },
                new() { ItemId = "unknown-delivery-tool", TurnKey = nativeKey, SourceEventId = Guid.NewGuid() }],
            TimelinePlanTurnKey = nativeKey, TimelinePlanSourceEventId = a.EventId,
            BackgroundAttribution = [new(background.Id, a.EventId)]
        };
        Assert.True((await SyncAsync(route, command)).Accepted);
        var timeline = await Admin.GetTimelineActivitiesAsync(project, branch, new());
        Assert.Equal(3, timeline.Items.Count);
        var bgRef = new ActivityBackgroundRef(route.MembershipId, command.SessionKey, background.Id);
        var query = new ActivityAttributionQuery
        {
            Turns = [turnA, turnB, new(Guid.NewGuid(), turnA.ActionId)],
            MessageIds = [a.MessageId, replyId, Guid.NewGuid()],
            ActivityIds = timeline.Items.Select(item => item.ActivityId).ToArray(),
            BackgroundTasks = [bgRef]
        };
        var result = await Admin.GetActivityAttributionsAsync(project, branch, query);
        using (var remote = new RemoteServiceFactory(new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, fixture.Client))
        {
            var rpc = await remote.Create<IAdminService>().GetActivityAttributionsAsync(project, branch, query);
            Assert.Equal(result.Turns, rpc.Turns);
            Assert.Equal(result.Messages, rpc.Messages);
            Assert.Equal(result.Activities, rpc.Activities);
            Assert.Equal(result.BackgroundTasks, rpc.BackgroundTasks);
        }
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.GetActivityAttributionsAsync(project, branch, query))).Code);
        Assert.Equal(2, result.Turns.Count);
        Assert.Equal(a.MessageId, Assert.Single(result.Turns, turn => turn.ActionId == turnA.ActionId).AnchorMessageId);
        Assert.Equal(b.MessageId, Assert.Single(result.Turns, turn => turn.ActionId == turnB.ActionId).AnchorMessageId);
        var reply = Assert.Single(result.Messages);
        Assert.Equal(replyId, reply.MessageId);
        Assert.Equal(a.MessageId, reply.Attribution.SourceMessageId);
        Assert.Equal(a.MessageId, reply.Attribution.AnchorMessageId);
        Assert.Equal(2, result.Activities.Count);
        Assert.All(result.Activities, item => Assert.Equal(a.EventId, item.Attribution.SourceEventId));
        Assert.Equal(a.EventId, Assert.Single(result.BackgroundTasks).Attribution.SourceEventId);

        // A real later input, but not the origin of these already observed items.
        var completed = background with { Status = "completed", EndedAt = At.AddSeconds(9), UpdatedAt = At.AddSeconds(9) };
        Assert.True((await SyncAsync(route, command with
        {
            Revision = 2, Snapshot = command.Snapshot with { BackgroundTasks = [completed] },
            TimelineAttribution = [new() { ItemId = "call-1", TurnKey = nativeKey, SourceEventId = b.EventId }],
            BackgroundAttribution = [new(background.Id, b.EventId)]
        })).Accepted);
        var after = await Admin.GetActivityAttributionsAsync(project, branch, query);
        Assert.Equal(result.Activities, after.Activities);
        Assert.Equal(result.BackgroundTasks, after.BackgroundTasks);
        // Older Receiver omitted the opt-in fields; known bindings remain immutable.
        Assert.True((await SyncAsync(route, command with { Revision = 3, TimelineAttribution = null, TimelinePlanSourceEventId = null,
            TimelinePlanTurnKey = null, BackgroundAttribution = null })).Accepted);
        Assert.Equal(result.BackgroundTasks, (await Admin.GetActivityAttributionsAsync(project, branch, query)).BackgroundTasks);

        var branches = await Queries.GetConversationBranchesAsync(project);
        var created = (await Admin.CreateConversationBranchAsync(project,
            new HarnessHub.Contracts.Branches.CreateConversationBranchCommand { ExpectedBranchRevision = branches.BranchRevision,
                ExpectedActiveBranchId = branches.ActiveBranchId, CreateOnly = true }, fixture.Options())).Data;
        var other = created.Branches.Single(item => item.BranchId != branch).BranchId;
        var isolated = await Admin.GetActivityAttributionsAsync(project, other, query);
        Assert.Empty(isolated.Turns);
        Assert.Empty(isolated.Messages);
        Assert.Empty(isolated.Activities);
        Assert.Empty(isolated.BackgroundTasks);
        await Admin.ClearConversationBranchHistoryAsync(project, branch, fixture.Options());
        var cleared = await Admin.GetActivityAttributionsAsync(project, branch, query);
        Assert.Empty(cleared.Turns);
        Assert.Empty(cleared.Messages);
        Assert.Empty(cleared.Activities);
        Assert.Empty(cleared.BackgroundTasks);
    }

    [Fact]
    public async Task Activity_attribution_keeps_broadcast_memberships_separate_and_follows_friend_relay()
    {
        var route = await RouteAsync();
        var project = route.ProjectId;
        var branch = (await Queries.GetSnapshotAsync(project)).Project.ActiveBranchId!.Value;
        var lead = route.World.Lead;
        var dev = route.World.Developer;
        var invited = await Admin.InviteProjectMembersAsync(project, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = lead.Agent.AgentId, ConnectorId = lead.Connector.ConnectorId }] }, fixture.Options());
        var leadMember = invited.Data.Members.Single(row => row.AgentId == lead.Agent.AgentId).MembershipId;
        var sent = await fixture.GetService<ICommandService>().SendMessageAsync(project, new SendMessageCommand
        { Body = "Fixed broadcast input", Mentions = [dev.Agent.AgentId, lead.Agent.AgentId], ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        async Task<Guid> EventId(Guid messageId)
        {
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            return read.QueryNoTracking<EventRecord>().Single(row => row.ProjectId == project &&
                row.Type == "message.created" && row.EntityId == messageId).EventId;
        }
        var source = await EventId(sent.Data.MessageId);
        var a = await fixture.GetService<ICommandService>().SendMessageAsync(project, new SendMessageCommand
        { Body = "Fixed independent input A", Mentions = [dev.Agent.AgentId], ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var b = await fixture.GetService<ICommandService>().SendMessageAsync(project, new SendMessageCommand
        { Body = "Fixed independent input B", Mentions = [lead.Agent.AgentId], ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var actionA = ReceiverKeys.ActionId(await EventId(a.Data.MessageId));
        var actionB = ReceiverKeys.ActionId(await EventId(b.Data.MessageId));
        var action = ReceiverKeys.ActionId(source);
        var key = $"act:{action}:1";
        var relay = await fixture.SendCommandAsync<SendMessageResult>(dev.Client, project, CommandOperations.MessagesSend,
            new SendMessageCommand { MembershipId = route.MembershipId, Body = "Fixed friend relay",
                Mentions = [lead.Agent.AgentId], ClientMessageId = key }, key);
        var relayEvent = await EventId(relay.Data.MessageId);
        var unknown = await fixture.SendCommandAsync<SendMessageResult>(lead.Client, project, CommandOperations.MessagesSend,
            new SendMessageCommand { MembershipId = leadMember, Body = "Fixed unbound message", ClientMessageId = Guid.NewGuid().ToString("N") });
        var query = new ActivityAttributionQuery
        {
            Turns = [new(route.MembershipId, action), new(leadMember, action), new(leadMember, ReceiverKeys.ActionId(relayEvent)),
                new(route.MembershipId, actionA), new(leadMember, actionB)],
            MessageIds = [relay.Data.MessageId, unknown.Data.MessageId]
        };
        var result = await Admin.GetActivityAttributionsAsync(project, branch, query);
        Assert.Equal(5, result.Turns.Count);
        Assert.Equal(2, result.Turns.Where(row => row.ActionId == action).Select(row => row.MembershipId).Distinct().Count());
        var relayTurn = Assert.Single(result.Turns, row => row.SourceEventId == relayEvent);
        Assert.Equal(relay.Data.MessageId, relayTurn.SourceMessageId);
        Assert.Equal(sent.Data.MessageId, relayTurn.AnchorMessageId);
        Assert.Equal(relay.Data.MessageId, Assert.Single(result.Messages).MessageId);
        Assert.All(result.Turns.Where(row => row.ActionId == action), row => Assert.Equal(sent.Data.MessageId, row.AnchorMessageId));
        Assert.Equal(a.Data.MessageId, Assert.Single(result.Turns, row => row.ActionId == actionA).AnchorMessageId);
        Assert.Equal(b.Data.MessageId, Assert.Single(result.Turns, row => row.ActionId == actionB).AnchorMessageId);
    }

    [Fact]
    public async Task Timeline_observes_real_changes_without_private_payload_or_inferred_ancestry()
    {
        var route = await RouteAsync();
        var branch = (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveBranchId!.Value;
        var cursor = (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor;
        var skill = new ReceiverWorkItem { Id = "native-skill", Kind = ReceiverWorkItemKinds.Tool, Title = "PRIVATE-SKILL-TITLE",
            Status = ReceiverWorkItemStatuses.Running, StartedAt = At.AddSeconds(5), DurationMs = 100 };
        var live = skill with { Id = "live-" + new string('a', 40) };
        var labeled = skill with { Id = "system-marker", SystemLabel = ReceiverWorkSystemLabels.Waiting };
        var key = new string('a', 64);
        var command = Command(route, "timeline-session", 1);
        command = command with
        {
            Snapshot = command.Snapshot with { UnplannedActivity = new ReceiverWorkActivity { Items = [skill, live, labeled], ItemsTruncated = false } },
            TimelineAttribution = [new() { ItemId = skill.Id, TurnKey = key, Skill = true }], TimelinePlanTurnKey = key
        };
        Assert.True((await SyncAsync(route, command)).Accepted);
        var first = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new());
        Assert.Equal("partial", first.Coverage);
        Assert.Equal(3, first.Items.Count);
        Assert.All(first.Items, item => { Assert.Equal(branch, item.BranchId); Assert.Equal(route.MembershipId, item.MembershipId); });
        var plan = Assert.Single(first.Items, item => item.Kind == "plan");
        Assert.Equal("initial", plan.Subtype);
        Assert.Equal(2, plan.StepsTotal);
        Assert.Equal(1, plan.StepsInProgress);
        Assert.Equal(key, plan.TurnKey);
        var commandItem = Assert.Single(first.Items, item => item.Subtype == "command");
        Assert.Equal("0", commandItem.PlanEntryId);
        Assert.NotNull(commandItem.SessionTaskId);
        Assert.Equal(At, commandItem.PlanUpdatedAt);
        var beforeSkill = Assert.Single(first.Items, item => item.Subtype == "skill");
        Assert.Equal("Skill", beforeSkill.Summary);
        Assert.Equal(key, beforeSkill.TurnKey);
        Assert.Null(beforeSkill.SessionTaskId);
        Assert.Null(beforeSkill.PlanEntryId);
        Assert.Null(beforeSkill.PlanUpdatedAt);
        Assert.False((await SyncAsync(route, command)).Accepted);
        Assert.True((await SyncAsync(route, command with { Revision = 2 })).Accepted);
        Assert.Empty((await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: first.LatestSequence))).Items);

        // Native completion is a new version, preserving first observation and not
        // rebinding work into the plan which now happens to group it.
        var completedSkill = skill with { Status = ReceiverWorkItemStatuses.Completed, EndedAt = At.AddSeconds(7), DurationMs = 2000 };
        var planEntries = command.Snapshot.Plan.Select((item, index) => index == 0 ? item with { Status = ReceiverWorkPlanStatuses.Completed } : item).ToArray();
        var adjusted = command with
        {
            Revision = 3, TimelineAttribution = null, TimelinePlanTurnKey = null,
            Snapshot = command.Snapshot with
            {
                Plan = planEntries, PlanUpdatedAt = At.AddSeconds(2), UnplannedActivity = null,
                Steps = [command.Snapshot.Steps[0] with { Items = [..command.Snapshot.Steps[0].Items, completedSkill] }]
            }
        };
        Assert.True((await SyncAsync(route, adjusted)).Accepted);
        var delta = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: first.LatestSequence));
        Assert.Equal(2, delta.Items.Count);
        var afterSkill = Assert.Single(delta.Items, item => item.Subtype == "skill");
        Assert.Equal(beforeSkill.ActivityId, afterSkill.ActivityId);
        Assert.Equal(ReceiverWorkItemStatuses.Completed, afterSkill.Status);
        Assert.Equal(2000, afterSkill.DurationMs);
        Assert.Equal(beforeSkill.StartedAt, afterSkill.StartedAt);
        Assert.Equal(key, afterSkill.TurnKey);
        Assert.Null(afterSkill.SessionTaskId);
        Assert.Null(afterSkill.PlanEntryId);
        Assert.Null(afterSkill.PlanUpdatedAt);
        var adjustedPlan = Assert.Single(delta.Items, item => item.Kind == "plan");
        Assert.Equal("adjustment", adjustedPlan.Subtype);
        Assert.NotEqual(plan.ActivityId, adjustedPlan.ActivityId);
        Assert.Equal(1, adjustedPlan.StepsCompleted);

        var regressed = adjusted with { Revision = 4, Snapshot = adjusted.Snapshot with { Steps = [adjusted.Snapshot.Steps[0] with
            { Items = [..command.Snapshot.Steps[0].Items, skill] }] } };
        Assert.True((await SyncAsync(route, regressed)).Accepted);
        Assert.Empty((await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: delta.LatestSequence))).Items);
        var all = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new());
        Assert.Equal(5, all.Items.Count);
        using (var remote = new RemoteServiceFactory(new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, fixture.Client))
        {
            var rpc = await remote.Create<IAdminService>().GetTimelineActivitiesAsync(route.ProjectId, branch, new(Limit: 2));
            Assert.Equal(all.Items.Take(2).Select(item => item.Sequence), rpc.Items.Select(item => item.Sequence));
            Assert.True(rpc.HasMore);
        }
        var serialized = JsonSerializer.Serialize(all, HarnessJson.Options);
        foreach (var forbidden in new[] { FakeThought, FakeCommand, FakePath, "Fixed first step", "Fixed title", "PRIVATE-SKILL-TITLE", "native-skill", "system-marker" })
            Assert.DoesNotContain(forbidden, serialized, StringComparison.Ordinal);
        Assert.Equal(cursor, (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor);

        var latestPage = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(Limit: 2));
        Assert.True(latestPage.HasMore);
        Assert.Equal(latestPage.Items.Last().Sequence, latestPage.NextSequence);
        var olderPage = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(BeforeSequence: latestPage.NextSequence, Limit: 2));
        Assert.True(olderPage.Items.All(item => item.Sequence < latestPage.NextSequence));
        var forward = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: 0, Limit: 2));
        Assert.True(forward.HasMore);
        Assert.Equal(forward.Items.Last().Sequence, forward.NextSequence);
        Assert.True(forward.NextSequence < forward.LatestSequence);
        Assert.Equal(all.Items.Reverse().Take(2).Select(item => item.Sequence), forward.Items.Select(item => item.Sequence));

        // A new Receiver instance resuming the same native session may restart its
        // revision counter, but must not create a duplicate logical item observation.
        route.InstanceId = Guid.NewGuid(); route.StartedAt = route.StartedAt.AddSeconds(1);
        await ReportAsync(route);
        Assert.True((await SyncAsync(route, adjusted with { Revision = 1, ReceiverInstanceId = route.InstanceId })).Accepted);
        Assert.Empty((await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: all.LatestSequence))).Items);
        Assert.True((await SyncAsync(route, adjusted with { Revision = 1, ReceiverInstanceId = route.InstanceId, SessionKey = "next-native-session" })).Accepted);
        var nextSession = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: all.LatestSequence));
        Assert.Equal(3, nextSession.Items.Count);
        Assert.DoesNotContain(nextSession.Items, item => item.ActivityId == beforeSkill.ActivityId);
        // The stream appended new observations after the earlier forward page.
        // Resuming that page's actual boundary includes every unread old and new version.
        var resumed = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: forward.NextSequence));
        Assert.Equal(all.Items.Reverse().Skip(2).Concat(nextSession.Items).Select(item => item.Sequence),
            resumed.Items.Select(item => item.Sequence));
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new()))).Code);
        using var publicRead = await route.World.Developer.Client.GetAsync($"/api/v1/projects/{route.ProjectId}/timeline-activities");
        Assert.False(publicRead.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Timeline_clear_fence_blocks_later_versions_and_invalid_attribution_is_rejected()
    {
        var route = await RouteAsync();
        var branch = (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveBranchId!.Value;
        var command = Command(route, "clear-timeline", 1);
        var running = command.Snapshot.Steps[0].Items[1] with { Status = ReceiverWorkItemStatuses.Running, EndedAt = null, DurationMs = null };
        command = command with { Snapshot = command.Snapshot with { Plan = [], PlanUpdatedAt = null, Steps = [],
            UnplannedActivity = new ReceiverWorkActivity { Items = [running] } } };
        using (var invalid = await SyncRawAsync(route, command with { TimelineAttribution = [new() { ItemId = "not-in-snapshot", TurnKey = new string('a', 64) }] }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using (var invalid = await SyncRawAsync(route, command with { TimelinePlanTurnKey = new string('a', 64) }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.True((await SyncAsync(route, command)).Accepted);
        var before = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new());
        Assert.Single(before.Items);
        await Admin.ClearConversationBranchHistoryAsync(route.ProjectId, branch, fixture.Options());
        Assert.Empty((await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new())).Items);
        var completed = running with { Status = ReceiverWorkItemStatuses.Completed, EndedAt = At.AddSeconds(8), DurationMs = 5000 };
        var newItem = running with { Id = "fresh-native-operation", StartedAt = fixture.Clock.UtcNow.AddSeconds(1) };
        Assert.True((await SyncAsync(route, command with { Revision = 2, Snapshot = command.Snapshot with
        { UnplannedActivity = new ReceiverWorkActivity { Items = [completed, newItem] } } })).Accepted);
        var visible = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new());
        Assert.Single(visible.Items);
        Assert.NotEqual(before.Items[0].ActivityId, visible.Items[0].ActivityId);
        var another = await RouteAsync();
        var differentBranch = (await Queries.GetSnapshotAsync(another.ProjectId)).Project.ActiveBranchId!.Value;
        Assert.Empty((await Admin.GetTimelineActivitiesAsync(another.ProjectId, differentBranch, new())).Items);
        Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetTimelineActivitiesAsync(route.ProjectId, differentBranch, new()))).Code);
    }

    [Fact]
    public async Task Timeline_old_cropped_items_and_plans_do_not_resurrect_after_clear_and_retention()
    {
        var route = await RouteAsync();
        var branch = (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveBranchId!.Value;
        var old = Command(route, "same-native-session", 1);
        Assert.True((await SyncAsync(route, old)).Accepted);
        Assert.Equal(2, (await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new())).Items.Count);
        await Admin.ClearConversationBranchHistoryAsync(route.ProjectId, branch, fixture.Options());
        // The next accepted snapshot clips old activities and no longer carries a plan.
        Assert.True((await SyncAsync(route, old with { Revision = 2, Snapshot = old.Snapshot with { Plan = [], Steps = [], PlanUpdatedAt = null } })).Accepted);
        // Simulate the exact outcome of bounded history eviction without thousands of
        // unrelated fixtures. The previous work snapshot also lacks the old native item.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            foreach (var row in write.Query<TimelineActivityRecord>().Where(row => row.ProjectId == route.ProjectId).ToList()) write.Remove(row);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.True((await SyncAsync(route, old with { Revision = 3 })).Accepted);
        Assert.Empty((await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new())).Items);
        var freshAt = fixture.Clock.UtcNow.AddSeconds(1);
        var freshItem = old.Snapshot.Steps[0].Items[1] with { Id = "new-native-item", StartedAt = freshAt.AddSeconds(1), EndedAt = freshAt.AddSeconds(2) };
        var freshPlan = old.Snapshot.Plan.Select(entry => entry with { Text = "new observed plan" + entry.Id }).ToArray();
        var fresh = old with { Revision = 4, Snapshot = old.Snapshot with { Plan = freshPlan, PlanUpdatedAt = freshAt,
            Steps = [old.Snapshot.Steps[0] with { Items = [freshItem] }] } };
        Assert.True((await SyncAsync(route, fresh)).Accepted);
        var visible = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new());
        Assert.Equal(2, visible.Items.Count);
        Assert.All(visible.Items, item => Assert.True(item.StartedAt >= freshAt));
    }

    [Fact]
    public async Task Timeline_late_step_items_bind_only_to_an_observed_plan_version_not_a_new_declaration()
    {
        var route = await RouteAsync();
        var branch = (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveBranchId!.Value;
        var initial = Command(route, "plan-version", 1);
        Assert.True((await SyncAsync(route, initial)).Accepted);
        var first = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new());
        var plan = Assert.Single(first.Items, item => item.Kind == "plan");
        Assert.NotNull(plan.SessionTaskId);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        Guid declaredTask;
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            declaredTask = (await fixture.GetService<ICommandService>().SetSessionTaskAsync(route.ProjectId,
                new SetSessionTaskCommand { Title = "new declared task without a plan change" }, fixture.Options())).Data.TaskId;
        Assert.NotEqual(plan.SessionTaskId, declaredTask);
        var late = initial.Snapshot.Steps[0].Items[1] with { Id = "late-native-item", StartedAt = At.AddSeconds(5), EndedAt = At.AddSeconds(6) };
        var second = initial with { Revision = 2, Snapshot = initial.Snapshot with
        { Steps = [initial.Snapshot.Steps[0] with { Items = [late] }] } };
        Assert.True((await SyncAsync(route, second)).Accepted);
        var lateView = Assert.Single((await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: first.LatestSequence))).Items);
        Assert.Equal(plan.SessionTaskId, lateView.SessionTaskId);
        Assert.Equal(At, lateView.PlanUpdatedAt);
        // If the original plan summary was evicted, a current task cannot substitute it.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            foreach (var row in write.Query<TimelineActivityRecord>().Where(row => row.ProjectId == route.ProjectId && row.Kind == "plan").ToList()) write.Remove(row);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var missingProof = second with { Revision = 3, Snapshot = second.Snapshot with
        { Steps = [second.Snapshot.Steps[0] with { Items = [late with { Id = "unproved-native-item" }] }] } };
        Assert.True((await SyncAsync(route, missingProof)).Accepted);
        var unproved = Assert.Single((await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new(AfterSequence: lateView.Sequence))).Items);
        Assert.Null(unproved.SessionTaskId);
        Assert.Null(unproved.PlanEntryId);
        Assert.Null(unproved.PlanUpdatedAt);
    }

    [Fact]
    public async Task Timeline_retention_is_bounded_and_separate_tenant_storage_cannot_read_it()
    {
        var route = await RouteAsync();
        var branch = (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveBranchId!.Value;
        var initial = Command(route, "bounded-timeline", 1);
        Assert.True((await SyncAsync(route, initial)).Accepted);
        var first = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch, new());
        Assert.Equal(2, first.Items.Count);

        // Seed only safe synthetic observation versions at the documented cap,
        // then exercise real work sync and the actual eviction/paging path.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var sample = write.Query<TimelineActivityRecord>().First(item => item.ProjectId == route.ProjectId);
            for (var index = first.Items.Count; index < TimelineActivityLimits.RetainedVersionsPerRoute; index++)
                write.Add(new TimelineActivityRecord
                {
                    ProjectId = sample.ProjectId, AgentId = sample.AgentId, MembershipId = sample.MembershipId,
                    BranchId = sample.BranchId, ConnectorId = sample.ConnectorId, SessionKey = sample.SessionKey,
                    ActivityId = $"synthetic-{index}", Kind = "tool", Subtype = "read", Status = "completed",
                    StartedAt = At, ObservedAt = At, TimeSource = "receiver_observed", FirstObservedEventSeq = sample.FirstObservedEventSeq
                });
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var next = initial.Snapshot.Steps[0].Items[1] with { Id = "new-bounded-operation" };
        Assert.True((await SyncAsync(route, initial with { Revision = 2, Snapshot = initial.Snapshot with
        { Steps = [initial.Snapshot.Steps[0] with { Items = [..initial.Snapshot.Steps[0].Items, next] }] } })).Accepted);

        var oldestEvicted = first.Items.Min(item => item.Sequence);
        var count = 0;
        var cursor = 0L;
        TimelineActivityPage page;
        do
        {
            page = await Admin.GetTimelineActivitiesAsync(route.ProjectId, branch,
                new(AfterSequence: cursor, Limit: TimelineActivityLimits.MaxPageSize));
            Assert.All(page.Items, item => Assert.True(item.Sequence > cursor && item.Sequence > oldestEvicted));
            count += page.Items.Count;
            cursor = page.NextSequence!.Value;
        } while (page.HasMore);
        Assert.Equal(TimelineActivityLimits.RetainedVersionsPerRoute, count);
        Assert.Equal(page.LatestSequence, cursor);

        // Each tenant worker has its own data directory/session factory. A second
        // isolated host with its own desktop admin still cannot read the first.
        var other = new ServerTestFixture();
        try
        {
            await other.InitializeAsync();
            Assert.NotEqual(fixture.DataDirectory, other.DataDirectory);
            Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                other.GetService<IAdminService>().GetTimelineActivitiesAsync(route.ProjectId, branch, new()))).Code);
            Assert.Equal(BusinessErrorCodes.NotFound, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                other.GetService<IAdminService>().GetActivityAttributionsAsync(route.ProjectId, branch, new()))).Code);
            await using var read = await other.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            Assert.Empty(read.QueryNoTracking<TimelineActivityRecord>().ToList());
        }
        finally { await other.DisposeAsync(); }
    }

    [Fact]
    public async Task Timeline_capability_is_opt_in_for_public_and_desktop_meta()
    {
        foreach (var optIn in new[] { false, true })
        foreach (var activityOptIn in new[] { false, true })
        foreach (var snapshotOptIn in new[] { false, true })
        foreach (var contextOptIn in new[] { false, true })
        foreach (var desktop in new[] { false, true })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, desktop ? "/desktop/v1/connection" : "/api/v1/meta");
            if (desktop)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
                request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            }
            if (optIn) request.Headers.Add(DesktopProtocol.TimelineActivitiesHeader, DesktopProtocol.Version);
            if (activityOptIn) request.Headers.Add(DesktopProtocol.ActivityAttributionsHeader, DesktopProtocol.Version);
            if (snapshotOptIn) request.Headers.Add(DesktopProtocol.ChatActivitySnapshotsHeader, DesktopProtocol.Version);
            if (contextOptIn) request.Headers.Add(DesktopProtocol.ChatActivitySnapshotContextHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var entries = json.RootElement.GetProperty(desktop ? "meta" : "data").GetProperty("entries");
            Assert.Equal(optIn, entries.TryGetProperty("timeline_activities", out var flag));
            if (optIn) Assert.True(flag.GetBoolean());
            Assert.Equal(activityOptIn, entries.TryGetProperty("activity_attributions", out var activityFlag));
            if (activityOptIn) Assert.True(activityFlag.GetBoolean());
            Assert.Equal(snapshotOptIn, entries.TryGetProperty("chat_activity_snapshots", out var snapshotFlag));
            if (snapshotOptIn) Assert.True(snapshotFlag.GetBoolean());
            Assert.Equal(contextOptIn, entries.TryGetProperty("chat_activity_snapshot_context", out var contextFlag));
            if (contextOptIn) Assert.True(contextFlag.GetBoolean());
        }
    }

    private async Task AssertNoStoredThoughtAsync(Route route)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var row = read.QueryNoTracking<ReceiverWorkState>().Single(item => item.ProjectId == route.ProjectId);
        Assert.DoesNotContain("FAKE-WORK-THOUGHT", row.SnapshotJson, StringComparison.Ordinal);
    }

    private async Task<int> CountAsync(Guid projectId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<ReceiverWorkState>().Count(row => row.ProjectId == projectId);
    }

    private static ReceiverWorkSyncCommand Invalid(ReceiverWorkSyncCommand command, string sample)
    {
        var snapshot = command.Snapshot;
        var file = snapshot.Files[0];
        var step = snapshot.Steps[0];
        var thought = step.Items[0];
        var shell = step.Items[1];
        ReceiverWorkSyncCommand WithFile(ReceiverWorkFile value) => command with { Snapshot = snapshot with { Files = [value] } };
        ReceiverWorkSyncCommand WithPlan(params ReceiverWorkPlanEntry[] plan) => command with { Snapshot = snapshot with { Plan = plan } };
        ReceiverWorkSyncCommand WithSteps(params ReceiverWorkStep[] steps) => command with { Snapshot = snapshot with { Steps = steps } };
        ReceiverWorkSyncCommand WithUnplanned(params ReceiverWorkItem[] items) => command with
        { Snapshot = snapshot with { UnplannedActivity = new ReceiverWorkActivity { Items = items } } };
        ReceiverWorkSyncCommand WithThought(ReceiverWorkItem value) => WithSteps(step with { Items = [value, shell] });
        ReceiverWorkSyncCommand WithShell(ReceiverWorkItem value) => WithSteps(step with { Items = [thought, value] });
        return sample switch
        {
            "session_key_empty" => command with { SessionKey = "" },
            "session_key_long" => command with { SessionKey = new string('k', ReceiverWorkLimits.MaxSessionKeyLength + 1) },
            "session_key_control" => command with { SessionKey = "session\n" },
            "revision_zero" => command with { Revision = 0 },
            "too_many_files" => command with { Snapshot = snapshot with { Files = Enumerable.Repeat(file, ReceiverWorkLimits.MaxFiles + 1).ToArray() } },
            "path_empty" => WithFile(file with { Path = "" }),
            "path_long" => WithFile(file with { Path = new string('p', ReceiverWorkLimits.MaxPathLength + 1) }),
            "path_control" => WithFile(file with { Path = "src/\tFakeWorkFile.cs" }),
            "path_unpaired" => WithFile(file with { Path = "src/\uD800FakeWorkFile.cs" }),
            "change_unknown" => WithFile(file with { Change = "copied" }),
            "renamed_without_previous" => WithFile(file with { Change = ReceiverWorkFileChanges.Renamed }),
            "negative_lines" => WithFile(file with { AddedLines = -1 }),
            "too_many_plan" => WithPlan(Enumerable.Range(0, ReceiverWorkLimits.MaxPlanEntries + 1)
                .Select(index => new ReceiverWorkPlanEntry { Id = index.ToString(), Text = "Fixed plan", Status = "pending" }).ToArray()),
            "plan_id_duplicate" => WithPlan(snapshot.Plan[0], snapshot.Plan[1] with { Id = snapshot.Plan[0].Id }),
            "plan_id_long" => WithPlan(snapshot.Plan[0] with { Id = new string('i', ReceiverWorkLimits.MaxPlanEntryIdLength + 1) }, snapshot.Plan[1]),
            "plan_text_empty" => WithPlan(snapshot.Plan[0] with { Text = "" }, snapshot.Plan[1]),
            "plan_text_long" => WithPlan(snapshot.Plan[0] with { Text = new string('t', ReceiverWorkLimits.MaxPlanTextLength + 1) }, snapshot.Plan[1]),
            "plan_status_unknown" => WithPlan(snapshot.Plan[0] with { Status = "blocked" }, snapshot.Plan[1]),
            "too_many_steps" => WithSteps(Enumerable.Repeat(step, ReceiverWorkLimits.MaxSteps + 1).ToArray()),
            "step_unknown_plan" => WithSteps(step with { PlanEntryId = "missing" }),
            "step_duplicate" => WithSteps(step, step),
            "too_many_items" => WithSteps(step with { Items = Enumerable.Repeat(shell, ReceiverWorkLimits.MaxItemsPerStep + 1).ToArray() }),
            "too_many_unplanned_items" => WithUnplanned(Enumerable.Repeat(shell, ReceiverWorkLimits.MaxItemsPerStep + 1).ToArray()),
            "unplanned_item_id_control" => WithUnplanned(shell with { Id = "fixed\ncommand" }),
            "item_id_empty" => WithThought(thought with { Id = "" }),
            "item_id_long" => WithThought(thought with { Id = new string('x', ReceiverWorkLimits.MaxItemIdLength + 1) }),
            "kind_unknown" => WithThought(thought with { Kind = "plan" }),
            "status_unknown" => WithThought(thought with { Status = "paused" }),
            "title_long" => WithThought(thought with { Title = new string('t', ReceiverWorkLimits.MaxTitleLength + 1) }),
            "command_on_thought" => WithThought(thought with { Command = FakeCommand }),
            "command_long" => WithShell(shell with { Command = FakeCommand + new string('c', ReceiverWorkLimits.MaxCommandLength) }),
            "text_on_command" => WithShell(shell with { Text = FakeThought }),
            "text_long" => WithThought(thought with { Text = FakeThought + new string('x', ReceiverWorkLimits.MaxThoughtLength) }),
            "text_control" => WithThought(thought with { Text = FakeThought + "\u0007" }),
            "text_unpaired" => WithThought(thought with { Text = FakeThought + "\uDC00" }),
            "too_many_paths" => WithShell(shell with { Paths = Enumerable.Repeat(FakePath, ReceiverWorkLimits.MaxItemPaths + 1).ToArray() }),
            "item_path_control" => WithShell(shell with { Paths = ["src/\u0001FakeWorkFile.cs"] }),
            "ended_before_started" => WithShell(shell with { EndedAt = shell.StartedAt.AddSeconds(-1) }),
            "negative_duration" => WithShell(shell with { DurationMs = -1 }),
            _ => throw new ArgumentOutOfRangeException(nameof(sample))
        };
    }

    private static ReceiverWorkSyncCommand Command(Route route, string sessionKey, long revision, IReadOnlyList<ReceiverWorkFile>? files = null) => new()
    {
        MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = route.Binding.Generation,
        SessionKey = sessionKey, Revision = revision,
        Snapshot = new ReceiverWorkSnapshot
        {
            UpdatedAt = At,
            Files = files ?? [new ReceiverWorkFile { Path = FakePath, Change = ReceiverWorkFileChanges.Modified, AddedLines = 3, RemovedLines = null, UpdatedAt = At }],
            Plan =
            [
                new ReceiverWorkPlanEntry { Id = "0", Text = "Fixed first step", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = At },
                new ReceiverWorkPlanEntry { Id = "1", Text = "Fixed second step", Status = ReceiverWorkPlanStatuses.Pending }
            ],
            PlanUpdatedAt = At,
            Steps =
            [
                new ReceiverWorkStep
                {
                    PlanEntryId = "0",
                    Items =
                    [
                        new ReceiverWorkItem { Id = "thought-1", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Completed,
                            StartedAt = At, EndedAt = At.AddSeconds(2), DurationMs = 2000, Text = FakeThought },
                        new ReceiverWorkItem { Id = "call-1", Kind = ReceiverWorkItemKinds.Command, Title = "Fixed title", Status = ReceiverWorkItemStatuses.Completed,
                            StartedAt = At.AddSeconds(3), EndedAt = At.AddSeconds(4), DurationMs = 1000, Command = FakeCommand, ExitCode = 0, Paths = [FakePath] }
                    ]
                }
            ]
        }
    };

    private sealed class OversizedContent(bool known) : HttpContent
    {
        private const int Size = ReceiverWorkLimits.MaxBodyBytes + 1;
        protected override bool TryComputeLength(out long length) { length = Size; return known; }
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            // Leading JSON whitespace forces the parser to consume the full bounded input.
            var buffer = Enumerable.Repeat((byte)' ', 8192).ToArray();
            var remaining = Size;
            while (remaining > 0) { var count = Math.Min(remaining, buffer.Length); await stream.WriteAsync(buffer.AsMemory(0, count)); remaining -= count; }
        }
    }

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

    private async Task ReportAsync(Route route, ReceiverActiveTurn? active = null, ReceiverOutcome? outcome = null,
        HttpClient? client = null, ReceiverRuntime? runtime = null)
    {
        var seq = ++route.Seq;
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
            Session = "ready", Activity = active is null ? "idle" : "responding", ActivitySince = route.StartedAt, WaitingInteractionIds = [],
            ActiveTurn = active, LastOutcome = outcome, Runtime = runtime,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = active is null ? 0 : 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport { Generation = route.Binding.Generation, RequestId = route.Binding.RequestId, State = "ready",
                ActualPath = fixture.DataDirectory, HostName = Environment.MachineName, PathKind = "windows" }
        };
        using var response = await fixture.PostCommandRawAsync(client ?? route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task<HttpResponseMessage> SyncRawAsync(Route route, ReceiverWorkSyncCommand command, HttpClient? client = null) =>
        (client ?? route.World.Developer.Client).PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-work/sync",
            new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private static async Task<ReceiverWorkSyncResult> SyncAsync(Route route, ReceiverWorkSyncCommand command)
    {
        using var response = await SyncRawAsync(route, command);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").Deserialize<ReceiverWorkSyncResult>(HarnessJson.Options)!;
    }
}
