using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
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
