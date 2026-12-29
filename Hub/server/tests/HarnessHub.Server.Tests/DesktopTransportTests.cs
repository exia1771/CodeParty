using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;
using HarnessHub.Transports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Real SQLite/TestServer coverage for the desktop boundary; all content and credentials are synthetic.</summary>
public sealed class DesktopTransportTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Retired_task_conversation_mutations_no_longer_have_desktop_rpc_entries()
    {
        var names = new[] { nameof(IAdminService.OpenTaskConversationAsync), nameof(IAdminService.ArchiveTaskConversationAsync),
            nameof(IAdminService.RestoreTaskConversationAsync), nameof(IAdminService.MarkTaskDirectoryUnavailableAsync) };
        foreach (var name in names)
        {
            var method = typeof(IAdminService).GetMethod(name)!;
            Assert.False(DesktopProtocol.IsDesktopMethod(method));
            using var request = DesktopRequest(HttpMethod.Post, "/rpc/admin");
            request.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(method), Arguments = []
            }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var failure = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, failure.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Native_prewarm_meta_is_only_exposed_to_opted_in_receivers()
    {
        using var receiver = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        using var legacy = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        using var desktop = DesktopRequest(HttpMethod.Get, "/connection");
        receiver.Headers.Add(DesktopProtocol.NativePrewarmHeader, DesktopProtocol.Version);
        foreach (var request in new[] { receiver, legacy, desktop })
        {
            using var response = await fixture.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var entries = json.GetProperty(request == desktop ? "meta" : "data").GetProperty("entries");
            Assert.Equal(request == receiver, entries.TryGetProperty("receiver_native_prewarm", out var flag));
            if (request == receiver) Assert.True(flag.GetBoolean());
        }
    }

    [Fact]
    public async Task Flat_message_timeline_is_advertised_only_to_opted_in_desktops()
    {
        using var legacy = DesktopRequest(HttpMethod.Get, "/connection");
        using var receiver = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        receiver.Headers.Add(DesktopProtocol.FlatMessageTimelineHeader, DesktopProtocol.Version);
        foreach (var request in new[] { legacy, receiver })
        {
            using var response = await fixture.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var entries = json.GetProperty(request == legacy ? "meta" : "data").GetProperty("entries");
            Assert.False(entries.TryGetProperty("flat_message_timeline", out _));
            Assert.False(entries.Deserialize<MetaEntriesView>(HarnessJson.Options)!.FlatMessageTimeline);
        }

        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        Assert.True((await remote.ProbeAsync()).Meta.Entries.FlatMessageTimeline);
    }

    [Fact]
    public async Task Authenticated_probe_prefetches_metadata_without_synchronous_network_requests()
    {
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var result = await remote.ProbeAsync();
        Assert.Equal(ContractInfo.Version, result.Meta.ContractVersion);
        Assert.Equal(ContractInfo.Version, result.ApplicationInfo.ContractVersion);

        // A second network request would throw once the injected client is disposed.
        client.Dispose();
        Assert.Same(result.Meta, remote.Create<IMetaQuery>().GetMeta());
        Assert.Same(result.ApplicationInfo, remote.Create<IApplicationInfoQuery>().GetApplicationInfo());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Request_usage_and_memory_meta_fields_are_independently_opt_in(bool usage, bool memory)
    {
        using var publicRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        using var desktopRequest = DesktopRequest(HttpMethod.Get, "/connection");
        foreach (var request in new[] { publicRequest, desktopRequest })
        {
            if (usage) request.Headers.Add(DesktopProtocol.RequestUsageHeader, DesktopProtocol.Version);
            if (memory) request.Headers.Add(DesktopProtocol.MemorySettingsHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var entries = (request == publicRequest ? json.GetProperty("data") : json.GetProperty("meta")).GetProperty("entries");
            Assert.Equal(usage, entries.TryGetProperty("receiver_request_usage", out var usageFlag));
            Assert.Equal(memory, entries.TryGetProperty("receiver_memory_settings", out var memoryFlag));
            if (usage) Assert.True(usageFlag.GetBoolean());
            if (memory) Assert.True(memoryFlag.GetBoolean());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cache_usage_is_independently_opt_in_for_meta_and_dashboard_responses(bool cache)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var publicRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        using var desktopRequest = DesktopRequest(HttpMethod.Get, "/connection");
        foreach (var request in new[] { publicRequest, desktopRequest })
        {
            if (cache) request.Headers.Add(DesktopProtocol.CacheUsageHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var entries = (request == publicRequest ? json.GetProperty("data") : json.GetProperty("meta")).GetProperty("entries");
            Assert.Equal(cache, entries.TryGetProperty("usage_cache_hits", out var flag));
            if (cache) Assert.True(flag.GetBoolean());
            Assert.False(entries.TryGetProperty("receiver_request_usage", out _));
        }
        foreach (var (method, query) in new (string, UsageDashboardQuery)[]
        {
            (nameof(IAdminService.GetUsageDashboardAsync), new UsageDashboardQuery()),
            (nameof(IAdminService.GetRequestUsageAsync), new RequestUsageQuery())
        })
        {
            using var request = DesktopRequest(HttpMethod.Post, "/rpc/admin");
            request.Headers.Add(DesktopProtocol.RequestUsageHeader, DesktopProtocol.Version);
            if (cache) request.Headers.Add(DesktopProtocol.CacheUsageHeader, DesktopProtocol.Version);
            request.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(method)!),
                Arguments = [JsonSerializer.SerializeToElement(world.Team.TeamId, HarnessJson.Options),
                    JsonSerializer.SerializeToElement(query, query.GetType(), HarnessJson.Options)]
            }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var totals = method == nameof(IAdminService.GetRequestUsageAsync) ? json.GetProperty("totals") : json;
            Assert.Equal(cache, totals.TryGetProperty("cache_hits", out var summary));
            if (cache)
            {
                Assert.Equal("unknown", summary.GetProperty("quality").GetString());
                Assert.Equal(JsonValueKind.Null, summary.GetProperty("hit_rate").ValueKind);
            }
            if (method == nameof(IAdminService.GetUsageDashboardAsync))
            {
                Assert.NotEmpty(json.GetProperty("friends").EnumerateArray());
                foreach (var friend in json.GetProperty("friends").EnumerateArray())
                    Assert.Equal(cache, friend.TryGetProperty("cache_hits", out _));
            }
        }
    }

    [Fact]
    public async Task Request_usage_and_memory_are_desktop_only_RPC_methods()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var meta = await remote.ProbeAsync();
        Assert.True(meta.Meta.Entries.ReceiverRequestUsage);
        Assert.True(meta.Meta.Entries.UsageCacheHits);
        Assert.True(meta.Meta.Entries.ReceiverMemorySettings);
        var usage = await remote.Create<IAdminService>().GetRequestUsageAsync(world.Team.TeamId, new());
        Assert.Equal("partial", usage.Coverage);
        Assert.Empty(usage.Rows);
        foreach (var (service, method) in new[]
        {
            ("admin", typeof(IAdminService).GetMethod(nameof(IAdminService.GetRequestUsageAsync))!),
            ("memory", typeof(IReceiverMemoryService).GetMethod(nameof(IReceiverMemoryService.GetSettingsAsync))!)
        })
        {
            using var request = DesktopRequest(HttpMethod.Post, "/rpc/" + service, world.Developer.Token);
            request.Content = JsonContent.Create(new DesktopCall { Method = DesktopProtocol.MethodKey(method), Arguments = [] },
                options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using var noSync = DesktopRequest(HttpMethod.Post, "/rpc/memory");
        noSync.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IReceiverMemoryService).GetMethod(nameof(IReceiverMemoryService.SyncSettingsAsync))!),
            Arguments = []
        }, options: HarnessJson.Options);
        using var rejected = await fixture.Client.SendAsync(noSync);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, await ErrorCodeAsync(rejected));
    }

    [Fact]
    public async Task Branch_workspaces_are_visible_only_to_desktops_that_opt_in()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var queries = remote.Create<IQueryService>();
        var branch = Assert.Single((await queries.GetConversationBranchesAsync(projectId)).Branches);
        Assert.False(branch.WorkspaceFolderLocked);
        var admin = remote.Create<IAdminService>();
        const string folder = "/fixed/private-branch-folder";
        var saved = await admin.UpdateConversationBranchSettingsAsync(projectId, branch.BranchId,
            new UpdateConversationBranchSettingsCommand { ExpectedVersion = branch.Version, WorkspacePath = folder }, fixture.Options());
        Assert.Equal(folder, saved.Data.WorkspacePath);
        Assert.Equal(folder, Assert.Single((await queries.GetConversationBranchesAsync(projectId)).Branches).WorkspacePath);

        using var legacy = DesktopRequest(HttpMethod.Post, "/rpc/queries");
        legacy.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IQueryService).GetMethod(nameof(IQueryService.GetConversationBranchesAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(projectId, HarnessJson.Options)]
        }, options: HarnessJson.Options);
        using var legacyResponse = await client.SendAsync(legacy);
        legacyResponse.EnsureSuccessStatusCode();
        var legacyBranch = Assert.Single((await legacyResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("branches").EnumerateArray());
        Assert.False(legacyBranch.TryGetProperty("workspace_path", out _));
        Assert.False(legacyBranch.TryGetProperty("workspace_folder_locked", out _));

        using var publicResponse = await world.Lead.Client.GetAsync($"/api/v1/projects/{projectId}/branches");
        publicResponse.EnsureSuccessStatusCode();
        var publicResult = await publicResponse.Content.ReadFromJsonAsync<JsonElement>();
        var publicBranch = Assert.Single(publicResult.GetProperty("data").GetProperty("branches").EnumerateArray());
        Assert.False(publicBranch.TryGetProperty("workspace_path", out _));
        Assert.False(publicBranch.TryGetProperty("workspace_folder_locked", out _));
    }

    [Fact]
    public async Task Missing_wrong_and_connector_credentials_cannot_open_desktop_administration()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        foreach (var token in new string?[] { null, "wrong-desktop-token", world.Lead.Token })
        {
            using var request = DesktopRequest(HttpMethod.Post, "/rpc/admin", token);
            request.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.CreateTeamAsync))!),
                Arguments = [JsonSerializer.SerializeToElement(new CreateTeamCommand { Name = "Never created" }, HarnessJson.Options),
                    JsonSerializer.SerializeToElement(fixture.Options(), HarnessJson.Options)]
            }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(BusinessErrorCodes.DesktopUnauthorized, await ErrorCodeAsync(response));
        }
        Assert.DoesNotContain((await fixture.GetService<IAdminService>().GetTeamsAsync()).Teams,
            team => team.Name == "Never created");
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(ServerTestFixture.DesktopToken, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Probe_rejects_wrong_token_and_protocol_version()
    {
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client, "incorrect-token");
        var unauthorized = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => remote.ProbeAsync());
        Assert.Equal(BusinessErrorCodes.DesktopUnauthorized, unauthorized.Code);
        Assert.False(unauthorized.Retryable);

        using var request = DesktopRequest(HttpMethod.Get, "/connection");
        request.Headers.Remove(DesktopProtocol.VersionHeader);
        request.Headers.Add(DesktopProtocol.VersionHeader, "unsupported-future-version");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(BusinessErrorCodes.UnsupportedContractVersion, await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task Administrator_RPC_preserves_idempotency_and_business_error_details()
    {
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var admin = remote.Create<IAdminService>();
        var options = fixture.Options();
        var command = new CreateTeamCommand { Name = "Remote synthetic team" };
        var first = await admin.CreateTeamAsync(command, options);
        var replay = await admin.CreateTeamAsync(command, options);
        Assert.Equal(first.CommandId, replay.CommandId);
        Assert.Equal(first.Data.TeamId, replay.Data.TeamId);
        Assert.Contains((await admin.GetTeamsAsync()).Teams, team => team.TeamId == first.Data.TeamId);

        var conflict = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            admin.CreateTeamAsync(new CreateTeamCommand { Name = "Different synthetic team" }, options));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, conflict.Code);
        Assert.False(conflict.Retryable);

        var invalid = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            admin.CreateTeamAsync(new CreateTeamCommand { Name = "" }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
        Assert.NotNull(invalid.Details);
        Assert.Equal("name", JsonSerializer.SerializeToElement(invalid.Details["field"]).GetString());
    }

    [Fact]
    public async Task Remote_messages_keep_command_results_and_query_projections()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var commands = remote.Create<ICommandService>();
        var queries = remote.Create<IQueryService>();
        var command = Message("Fixed desktop text");
        var options = fixture.Options();
        var first = await commands.SendMessageAsync(world.Project.ProjectId, command, options);
        var replay = await commands.SendMessageAsync(world.Project.ProjectId, command, options);
        Assert.Equal(first.CommandId, replay.CommandId);
        Assert.Equal(first.Data.MessageId, replay.Data.MessageId);
        var lookup = await queries.GetMessageAsync(world.Project.ProjectId, first.Data.MessageId);
        Assert.Equal(command.Body, lookup.Body);
        Assert.Null(lookup.AuthorAgentId);
        Assert.Contains((await queries.GetProjectsAsync()).Projects, project => project.ProjectId == world.Project.ProjectId);
        var source = (await fixture.CreateWorldAsync(includeReviewer: false)).Project;
        var results = await queries.SearchGlobalMessagesAsync(source.ProjectId, source.ActiveBranchId,
            [world.Project.ProjectId], "Fixed desktop text", null);
        var hit = Assert.Single(results.Items);
        Assert.Equal(lookup.MessageId, hit.MessageId);
        Assert.Equal(lookup.ProjectId, hit.ProjectId);
        Assert.Equal(lookup.BranchId, hit.BranchId);
        Assert.False(string.IsNullOrWhiteSpace(hit.BranchTitle));
    }

    [Fact]
    public async Task Overloaded_contract_methods_dispatch_to_their_own_signatures()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var queries = remote.Create<IQueryService>();
        var member = (await queries.GetMembersAsync(world.Project.ProjectId)).Members[0];
        // Both overloads are connector-only at the business layer. FORBIDDEN demonstrates
        // each overload reached that layer rather than failing desktop method resolution.
        var first = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            queries.GetParticipationContextAsync(world.Project.ProjectId, member.MembershipId));
        var second = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            queries.GetParticipationContextAsync(world.Project.ProjectId, member.MembershipId, world.Project.ActiveBranchId));
        Assert.Equal(BusinessErrorCodes.Forbidden, first.Code);
        Assert.Equal(first.Code, second.Code);
    }

    [Theory]
    [InlineData("System.IO.File.ReadAllText(System.String)")]
    [InlineData("SweepBranchSessionsAsync()")]
    [InlineData("CloseBranchSessionsForRestartAsync()")]
    public async Task RPC_rejects_arbitrary_and_server_maintenance_methods(string method)
    {
        using var request = DesktopRequest(HttpMethod.Post, "/rpc/admin");
        request.Content = JsonContent.Create(new DesktopCall { Method = method, Arguments = [] }, options: HarnessJson.Options);
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task RPC_rejects_null_required_arguments_before_calling_business_code()
    {
        using var request = DesktopRequest(HttpMethod.Post, "/rpc/admin");
        request.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.CreateTeamAsync))!),
            Arguments = [JsonSerializer.SerializeToElement<object?>(null), JsonSerializer.SerializeToElement(fixture.Options(), HarnessJson.Options)]
        }, options: HarnessJson.Options);
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(BusinessErrorCodes.ValidationError, await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task Event_reconnect_replays_only_events_after_the_cursor_and_cancellation_stops_reading()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var query = remote.Create<IQueryService>();
        var commands = remote.Create<ICommandService>();
        var cursor = (await query.GetSnapshotAsync(world.Project.ProjectId)).EventCursor;
        var first = await commands.SendMessageAsync(world.Project.ProjectId, Message("Fixed first event"), fixture.Options());
        var firstEvent = await ReadOneAsync(remote.Events, world.Project.ProjectId, cursor);
        Assert.Equal(first.Data.MessageId, firstEvent.EntityId);
        Assert.True(firstEvent.Seq > cursor);

        var second = await commands.SendMessageAsync(world.Project.ProjectId, Message("Fixed second event"), fixture.Options());
        var secondEvent = await ReadOneAsync(remote.Events, world.Project.ProjectId, firstEvent.Seq);
        Assert.Equal(second.Data.MessageId, secondEvent.EntityId);
        Assert.True(secondEvent.Seq > firstEvent.Seq);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadOneAsync(remote.Events,
            world.Project.ProjectId, secondEvent.Seq, canceled.Token));
    }

    [Fact]
    public async Task Unexpected_event_stream_end_is_a_retryable_connection_failure()
    {
        var item = new ProjectEventView
        {
            Seq = 15, EventId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), Type = "message.created",
            EntityId = Guid.NewGuid(), Payload = JsonSerializer.SerializeToElement(new { }), CreatedAt = DateTimeOffset.UtcNow
        };
        using var client = new HttpClient(new SyntheticHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: " + JsonSerializer.Serialize(item, HarnessJson.Options) + "\n\n", Encoding.UTF8, "text/event-stream")
        }));
        await using var remote = Factory(client);
        await using var iterator = remote.Events.ReadAsync(item.ProjectId, 0).GetAsyncEnumerator();
        Assert.True(await iterator.MoveNextAsync());
        Assert.Equal(item.EventId, iterator.Current.EventId);
        var error = await Assert.ThrowsAsync<DesktopTransportException>(async () => { await iterator.MoveNextAsync(); });
        Assert.Equal(BusinessErrorCodes.ServiceUnreachable, error.Code);
        Assert.True(error.Retryable);
    }

    [Fact]
    public async Task Event_stream_heartbeats_extend_the_deadline_until_the_connection_goes_silent()
    {
        var item = new ProjectEventView
        {
            Seq = 15, EventId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), Type = "message.created",
            EntityId = Guid.NewGuid(), Payload = JsonSerializer.SerializeToElement(new { }), CreatedAt = DateTimeOffset.UtcNow
        };
        var pipe = new Pipe();
        await using var writer = pipe.Writer.AsStream();
        using var client = new HttpClient(new SyntheticHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(pipe.Reader.AsStream())
        }));
        var clock = new StepIdleTimeProvider();
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken
        }, client, TimeSpan.FromSeconds(1), clock);
        await using var iterator = remote.Events.ReadAsync(item.ProjectId, 0).GetAsyncEnumerator();
        var firstEvent = iterator.MoveNextAsync().AsTask();
        var timer = await clock.NextTimerAsync();
        for (var index = 0; index < 5; index++)
        {
            // Five intervals exceed one idle window in total; each received comment
            // must arm a fresh deadline. Advance only after the reader is ready.
            timer.Advance(TimeSpan.FromMilliseconds(250));
            await writer.WriteAsync(": heartbeat\n"u8.ToArray());
            timer = await clock.NextTimerAsync();
        }

        Assert.False(firstEvent.IsCompleted);
        await writer.WriteAsync(Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(item, HarnessJson.Options) + "\n"));
        Assert.True(await firstEvent.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(item.EventId, iterator.Current.EventId);

        var silent = iterator.MoveNextAsync().AsTask();
        timer = await clock.NextTimerAsync();
        timer.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(silent.IsCompleted);
        timer.Advance(TimeSpan.FromMilliseconds(1));
        var error = await Assert.ThrowsAsync<DesktopTransportException>(async () =>
            await silent.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(DesktopTransportError.Timeout, error.Error);
        Assert.True(error.Retryable);
    }

    // The SSE reader owns one one-shot timer per input line. Expose each timer
    // to the test so virtual time advances independently of the CI thread pool.
    private sealed class StepIdleTimeProvider : TimeProvider
    {
        private readonly global::System.Threading.Channels.Channel<StepTimer> timers =
            global::System.Threading.Channels.Channel.CreateUnbounded<StepTimer>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new StepTimer(callback, state);
            timer.Change(dueTime, period);
            timers.Writer.TryWrite(timer);
            return timer;
        }

        public Task<StepTimer> NextTimerAsync() => timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public sealed class StepTimer(TimerCallback callback, object? state) : ITimer
        {
            private readonly object gate = new();
            private TimeSpan remaining;
            private bool disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (gate)
                {
                    if (disposed) return false;
                    remaining = dueTime;
                    return true;
                }
            }

            public void Advance(TimeSpan elapsed)
            {
                lock (gate)
                {
                    Assert.False(disposed);
                    Assert.NotEqual(Timeout.InfiniteTimeSpan, remaining);
                    remaining -= elapsed;
                    if (remaining > TimeSpan.Zero) return;
                    remaining = Timeout.InfiniteTimeSpan;
                }
                callback(state);
            }

            public void Dispose() { lock (gate) disposed = true; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_of_an_open_event_stream_remains_a_cancellation(bool disposeFactory)
    {
        var pipe = new Pipe();
        await using var writer = pipe.Writer.AsStream();
        using var client = new HttpClient(new SyntheticHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(pipe.Reader.AsStream())
        }));
        using var remote = Factory(client);
        using var canceled = new CancellationTokenSource();
        await using var iterator = remote.Events.ReadAsync(Guid.NewGuid(), 0, canceled.Token).GetAsyncEnumerator();
        var firstEvent = iterator.MoveNextAsync().AsTask();
        Assert.False(firstEvent.IsCompleted);

        if (disposeFactory) remote.Dispose();
        else canceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await firstEvent.WaitAsync(TimeSpan.FromSeconds(3));
        });
    }

    [Fact]
    public async Task Disposing_client_factory_leaves_server_ready_for_a_new_connection()
    {
        using var firstClient = fixture.App.GetTestClient();
        var first = Factory(firstClient);
        await first.ProbeAsync();
        await first.DisposeAsync();
        using var ready = await fixture.Client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var secondClient = fixture.App.GetTestClient();
        await using var second = Factory(secondClient);
        Assert.Equal(ContractInfo.Version, (await second.ProbeAsync()).Meta.ContractVersion);
    }

    [Fact]
    public async Task Avatars_roundtrip_by_content_hash_and_invalid_images_are_rejected()
    {
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var png = GeneratedPng(256, 256);
        var reference = await remote.UploadAvatarAsync(png);
        Assert.Equal("avatar:" + Convert.ToHexStringLower(SHA256.HashData(png))[..32] + ".png", reference);
        Assert.Equal(png, await remote.DownloadFileAsync(reference));
        Assert.Equal(reference, await remote.UploadAvatarAsync(png));

        var wrongHash = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            remote.UploadAvatarAsync("avatar:" + new string('0', 32) + ".png", png));
        Assert.Equal(BusinessErrorCodes.ValidationError, wrongHash.Code);
        var oversized = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            remote.UploadAvatarAsync(GeneratedPng(257, 1)));
        Assert.Equal(BusinessErrorCodes.ValidationError, oversized.Code);
        var malformed = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => remote.UploadAvatarAsync("fixed fake text"u8.ToArray()));
        Assert.Equal(BusinessErrorCodes.ValidationError, malformed.Code);
    }

    [Fact]
    public async Task Avatars_reject_corrupt_checksums_and_invalid_pixels_even_with_valid_chunk_checksums()
    {
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var corruptChecksum = GeneratedPng(2, 2);
        corruptChecksum[32] ^= 1; // Last byte of the IHDR checksum; dimensions and structure remain valid.
        var invalidCompressedPixels = GeneratedPng(2, 2, corruptImageData: true);
        var invalidPixelFormat = GeneratedPng(2, 2, colorType: 1);

        foreach (var png in new[] { corruptChecksum, invalidCompressedPixels, invalidPixelFormat })
        {
            var error = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => remote.UploadAvatarAsync(png));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            var reference = "avatar:" + Convert.ToHexStringLower(SHA256.HashData(png))[..32] + ".png";
            var missing = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => remote.DownloadFileAsync(reference));
            Assert.Equal(BusinessErrorCodes.NotFound, missing.Code);
        }
    }

    [Theory]
    [InlineData("../harnesshub.db")]
    [InlineData("attachments/../../harnesshub.db")]
    [InlineData("avatar:../../harnesshub.db")]
    public async Task Files_do_not_allow_arbitrary_server_paths(string reference)
    {
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var error = await Assert.ThrowsAsync<HarnessHubBusinessException>(() => remote.DownloadFileAsync(reference));
        Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
    }

    [Fact]
    public async Task Attachments_download_only_from_the_requested_project()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var other = await fixture.CreateWorldAsync(includeReviewer: false);
        using var client = fixture.App.GetTestClient();
        await using var remote = Factory(client);
        var png = GeneratedPng(3, 2);
        var sent = await remote.Create<ICommandService>().SendMessageAsync(world.Project.ProjectId,
            Message("Fixed synthetic attachment") with
            {
                Attachments = [new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(png), Name = "synthetic.png" }]
            }, fixture.Options());
        var message = await remote.Create<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        var reference = Assert.Single(message.Attachments).StorageRef;
        Assert.Equal(png, await remote.DownloadAttachmentAsync(world.Project.ProjectId, reference));
        var denied = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            remote.DownloadAttachmentAsync(other.Project.ProjectId, reference));
        Assert.Equal(BusinessErrorCodes.NotFound, denied.Code);
    }

    [Fact]
    public async Task Expired_desktop_session_clears_foreground_without_changing_unrelated_direct_presence()
    {
        var conversation = await CreateDesktopConversationAsync();
        var unrelated = await CreateDesktopConversationAsync();
        var admin = fixture.GetService<IAdminService>();
        await admin.SetForegroundBranchesAsync(unrelated.ProjectId, [unrelated.BranchId]);
        var session = Guid.NewGuid();
        var originalOffset = fixture.Clock.Offset;
        try
        {
            await ReportForegroundAsync(session, conversation.ProjectId, [conversation.BranchId]);
            Assert.True(await IsForegroundAsync(conversation.ProjectId, conversation.BranchId));
            fixture.Clock.Offset = originalOffset + TimeSpan.FromSeconds(46);
            var elapsed = Stopwatch.StartNew();
            while (await IsForegroundAsync(conversation.ProjectId, conversation.BranchId) && elapsed.Elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(100);
            Assert.False(await IsForegroundAsync(conversation.ProjectId, conversation.BranchId));
            Assert.True(await IsForegroundAsync(unrelated.ProjectId, unrelated.BranchId));
        }
        finally
        {
            fixture.Clock.Offset = originalOffset;
            await EndDesktopSessionAsync(session);
            await admin.SetForegroundBranchesAsync(unrelated.ProjectId, []);
        }
    }

    [Fact]
    public async Task Session_renewal_and_release_preserve_other_desktops_foreground_union()
    {
        var conversation = await CreateDesktopConversationAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var originalOffset = fixture.Clock.Offset;
        try
        {
            await ReportForegroundAsync(first, conversation.ProjectId, [conversation.BranchId]);
            await ReportForegroundAsync(second, conversation.ProjectId, [conversation.BranchId]);
            await EndDesktopSessionAsync(first);
            Assert.True(await IsForegroundAsync(conversation.ProjectId, conversation.BranchId));

            fixture.Clock.Offset = originalOffset + TimeSpan.FromSeconds(40);
            using var renew = DesktopRequest(HttpMethod.Post, "/session/renew");
            renew.Headers.Add(DesktopProtocol.SessionHeader, second.ToString());
            using var renewed = await fixture.Client.SendAsync(renew);
            renewed.EnsureSuccessStatusCode();
            fixture.Clock.Offset = originalOffset + TimeSpan.FromSeconds(50);
            await Task.Delay(1200); // Allow the server's one-second expiry pass to run.
            Assert.True(await IsForegroundAsync(conversation.ProjectId, conversation.BranchId));

            await EndDesktopSessionAsync(second);
            Assert.False(await IsForegroundAsync(conversation.ProjectId, conversation.BranchId));
        }
        finally
        {
            fixture.Clock.Offset = originalOffset;
            await EndDesktopSessionAsync(first);
            await EndDesktopSessionAsync(second);
        }
    }

    [Fact]
    public async Task Foreground_union_limit_rejects_report_without_remembering_failed_presence()
    {
        var conversation = await CreateDesktopConversationAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        try
        {
            var branches = Enumerable.Range(1, BranchSessionLimits.MaxForegroundBranches - 1)
                .Select(_ => Guid.NewGuid()).Prepend(conversation.BranchId).ToArray();
            await ReportForegroundAsync(first, conversation.ProjectId, branches);
            using var request = ForegroundRequest(second, conversation.ProjectId, [conversation.BranchId, Guid.NewGuid()]);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(BusinessErrorCodes.ValidationError, await ErrorCodeAsync(response));
            Assert.True(await IsForegroundAsync(conversation.ProjectId, conversation.BranchId));

            await EndDesktopSessionAsync(first);
            Assert.False(await IsForegroundAsync(conversation.ProjectId, conversation.BranchId));
        }
        finally
        {
            await EndDesktopSessionAsync(first);
            await EndDesktopSessionAsync(second);
        }
    }

    private async Task<(Guid ProjectId, Guid BranchId)> CreateDesktopConversationAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var direct = (await fixture.GetService<IAdminService>().OpenDirectConversationAsync(world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        return (direct.ProjectId, direct.ActiveBranchId!.Value);
    }

    private async Task<bool> IsForegroundAsync(Guid projectId, Guid branchId)
    {
        var sessions = await fixture.GetService<IAdminService>().GetBranchSessionsAsync(projectId);
        var baseSession = Assert.Single(sessions.Items, item => item.IsBase && item.BranchId == branchId);
        return baseSession.Foreground;
    }

    private async Task ReportForegroundAsync(Guid sessionId, Guid projectId, IReadOnlyList<Guid> branches)
    {
        using var request = ForegroundRequest(sessionId, projectId, branches);
        using var response = await fixture.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    private static HttpRequestMessage ForegroundRequest(Guid sessionId, Guid projectId, IReadOnlyList<Guid> branches)
    {
        var request = DesktopRequest(HttpMethod.Post, "/rpc/admin");
        request.Headers.Add(DesktopProtocol.SessionHeader, sessionId.ToString());
        request.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.SetForegroundBranchesAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(projectId, HarnessJson.Options), JsonSerializer.SerializeToElement(branches, HarnessJson.Options)]
        }, options: HarnessJson.Options);
        return request;
    }

    private async Task EndDesktopSessionAsync(Guid sessionId)
    {
        using var request = DesktopRequest(HttpMethod.Delete, "/session");
        request.Headers.Add(DesktopProtocol.SessionHeader, sessionId.ToString());
        using var response = await fixture.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    private static RemoteServiceFactory Factory(HttpClient client, string token = ServerTestFixture.DesktopToken) =>
        new(new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = token }, client);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_service_closes_idle_event_streams_without_waiting_for_clients(bool desktop)
    {
        var directory = Path.Combine(Path.GetTempPath(), "harnesshub-desktop-stop", Guid.NewGuid().ToString("N"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddHarnessHubServer(options => options.AppDataDirectory = directory);
        builder.Services.AddHarnessHubDesktopServer(ServerTestFixture.DesktopToken);
        await using var app = builder.Build();
        app.MapHarnessHubEndpoints();
        app.MapHarnessHubDesktopEndpoints();
        await app.Services.InitializeHarnessHubStorageAsync();
        await app.StartAsync();
        try
        {
            // Kestrel (unlike TestServer) exercises real connection drain/EOF behavior.
            var admin = app.Services.GetRequiredService<IAdminService>();
            var team = await admin.CreateTeamAsync(new CreateTeamCommand { Name = "Stop test" }, fixture.Options());
            var agent = await admin.CreateAgentAsync(team.Data.TeamId, new CreateAgentCommand
            { Name = "Synthetic reader", Role = null, Responsibilities = "" }, fixture.Options());
            var project = await admin.CreateProjectAsync(team.Data.TeamId, new CreateProjectCommand
            { Name = "Stop stream", DefaultBranch = "main", MemberAgentIds = [agent.Data.AgentId] }, fixture.Options());
            var connector = await admin.CreateConnectorAsync(agent.Data.AgentId, new CreateConnectorCommand
            { EntryType = "http", ProjectAllowlist = [project.Data.ProjectId] }, fixture.Options());
            var issued = await admin.IssueAccessTokenAsync(connector.Data.ConnectorId, new IssueAccessTokenCommand(), fixture.Options());
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            if (!desktop) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.Data.Token);
            using var request = desktop
                ? DesktopRequest(HttpMethod.Get, $"/projects/{project.Data.ProjectId}/events?after={long.MaxValue}")
                : new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{project.Data.ProjectId}/events?after={long.MaxValue}");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(body);
            Assert.Equal(": connected", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
            var pendingRead = reader.ReadLineAsync(timeout.Token).AsTask();
            await app.StopAsync(timeout.Token);
            Assert.Null(await pendingRead.WaitAsync(timeout.Token));
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task Disposing_factory_cancels_asset_body_even_with_an_injected_client()
    {
        using var body = new BlockingBodyStream();
        using var client = new HttpClient(new SyntheticHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body)
        }));
        var remote = Factory(client);
        var download = remote.DownloadFileAsync("avatar:" + new string('0', 32) + ".png");
        await body.Reading.Task.WaitAsync(TimeSpan.FromSeconds(3));
        remote.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Oversized_asset_is_refused_before_its_body_is_buffered()
    {
        var content = new OversizedContent();
        using var client = new HttpClient(new SyntheticHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        using var remote = Factory(client);
        var error = await Assert.ThrowsAsync<DesktopTransportException>(() =>
            remote.DownloadFileAsync("avatar:" + new string('0', 32) + ".png"));
        Assert.Equal(BusinessErrorCodes.ServiceUnreachable, error.Code);
        Assert.False(content.BodyRequested);
    }

    private sealed class BlockingBodyStream : Stream
    {
        public TaskCompletionSource<bool> Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class OversizedContent : HttpContent
    {
        public bool BodyRequested { get; private set; }
        protected override bool TryComputeLength(out long length) { length = 10 * 1024 * 1024 + 1; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            BodyRequested = true;
            throw new InvalidOperationException("The oversized body must not be requested.");
        }
    }

    private static HttpRequestMessage DesktopRequest(HttpMethod method, string path, string? token = ServerTestFixture.DesktopToken)
    {
        var request = new HttpRequestMessage(method, DesktopProtocol.Path + path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        return request;
    }

    private static SendMessageCommand Message(string body) => new()
    {
        Body = body,
        ClientMessageId = "desktop-" + Guid.NewGuid().ToString("N")
    };

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        var error = await response.Content.ReadFromJsonAsync<CommandErrorResponse>(HarnessJson.Options);
        return Assert.IsType<CommandErrorResponse>(error).Error.Code;
    }

    private static async Task<ProjectEventView> ReadOneAsync(IEventStreamService events, Guid projectId, long after,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await foreach (var item in events.ReadAsync(projectId, after, timeout.Token)) return item;
        throw new InvalidOperationException("The event stream ended without an event.");
    }

    internal static byte[] GeneratedPng(int width, int height, bool corruptImageData = false, byte colorType = 2)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
        header[8] = 8;
        header[9] = colorType;
        WritePngChunk(output, "IHDR"u8, header);

        // Opaque RGB with filter 0 on every scanline; genuinely decodable zlib pixels.
        var rowBytes = 1 + width * 3;
        var pixels = new byte[height * rowBytes];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var pixel = row * rowBytes + 1 + column * 3;
                pixels[pixel] = 0x39;
                pixels[pixel + 1] = 0x7B;
                pixels[pixel + 2] = 0xB1;
            }
        }
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(pixels);
        // The chunk helper recomputes CRC even for invalid zlib data, isolating pixel validation.
        WritePngChunk(output, "IDAT"u8, corruptImageData ? [0x00, 0x01, 0x02, 0x03] : compressed.ToArray());
        WritePngChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WritePngChunk(Stream output, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> payload)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, payload.Length);
        output.Write(number);
        output.Write(kind);
        output.Write(payload);
        var crc = uint.MaxValue;
        foreach (var value in kind.ToArray().Concat(payload.ToArray()))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        output.Write(number);
    }

    private sealed class SyntheticHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response());
    }
}
