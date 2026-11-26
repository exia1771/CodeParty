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
using HarnessHub.Contracts.Sessions;
using HarnessHub.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Session tasks (docs/contracts/session-tasks.md). Only fixed fake text is used.</summary>
public sealed class SessionTaskTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Marker = "FAKE-ST";
    private static readonly DateTimeOffset At = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Harness_declares_updates_switches_and_ends_its_current_task()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.SessionTasks);
        var route = await RouteAsync();

        var first = await SetAsync(route, new SetSessionTaskCommand { Title = "  Fix login  ", Summary = Marker + " first" }, "k1");
        Assert.Equal(SessionTaskStatuses.Active, first.Status);
        Assert.Equal(SessionTaskOrigins.Declared, first.Origin);
        Assert.Equal("Fix login", first.Title);
        Assert.Null(first.ReplacedTaskId);

        // Replaying the same key returns the stored answer; the same title only updates summary and scope.
        Assert.Equal(first.TaskId, (await SetAsync(route, new SetSessionTaskCommand { Title = "  Fix login  ", Summary = Marker + " first" }, "k1")).TaskId);
        var same = await SetAsync(route, new SetSessionTaskCommand { Title = "Fix login", Summary = Marker + " second", Scope = ["client/Login"] }, "k2");
        Assert.Equal(first.TaskId, same.TaskId);
        var current = Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);
        Assert.Equal(Marker + " second", current.Summary);
        Assert.Equal(["client/Login"], current.Scope);
        Assert.Null(current.StepsTotal);
        Assert.Null(current.StepsCompleted);
        Assert.Null(current.Plan);
        Assert.False(current.PreviousSession);
        Assert.Equal(route.MembershipId, current.MembershipId);
        Assert.Equal(route.World.Developer.Agent.Name, current.AgentName);

        var second = await SetAsync(route, new SetSessionTaskCommand { Title = "Write tests" }, "k3");
        Assert.NotEqual(first.TaskId, second.TaskId);
        Assert.Equal(first.TaskId, second.ReplacedTaskId);

        var done = await SetAsync(route, new SetSessionTaskCommand { Status = SessionTaskStatuses.Completed }, "k4");
        Assert.Equal(second.TaskId, done.TaskId);
        Assert.Equal(SessionTaskStatuses.Completed, done.Status);
        Assert.Equal("Write tests", done.Title);

        // Nothing current: ending needs a title, which records an already finished task.
        using (var missing = await PostAsync(route, new SetSessionTaskCommand { Status = SessionTaskStatuses.Abandoned }, "k5"))
            await AssertErrorAsync(missing, HttpStatusCode.UnprocessableEntity, BusinessErrorCodes.InvalidTransition);
        var logged = await SetAsync(route, new SetSessionTaskCommand { Status = SessionTaskStatuses.Abandoned, Title = "Spike" }, "k6");
        Assert.Equal(SessionTaskStatuses.Abandoned, logged.Status);

        var history = (await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal([logged.TaskId, second.TaskId, first.TaskId], history.Select(item => item.TaskId));
        Assert.Equal([SessionTaskStatuses.Abandoned, SessionTaskStatuses.Completed, SessionTaskStatuses.Replaced], history.Select(item => item.Status));
        Assert.All(history, item => Assert.NotNull(item.EndedAt));
        Assert.All(history, item => Assert.Equal(SessionTaskOrigins.Declared, item.Origin));
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(Marker, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("status_unknown")]
    [InlineData("title_missing")]
    [InlineData("title_blank")]
    [InlineData("title_long")]
    [InlineData("title_newline")]
    [InlineData("summary_long")]
    [InlineData("summary_control")]
    [InlineData("scope_too_many")]
    [InlineData("scope_duplicate")]
    [InlineData("scope_empty")]
    public async Task Invalid_declarations_are_rejected_without_echoing_text(string sample)
    {
        var route = await RouteAsync();
        var command = sample switch
        {
            "status_unknown" => new SetSessionTaskCommand { Status = "paused", Title = Marker },
            "title_missing" => new SetSessionTaskCommand { Summary = Marker },
            "title_blank" => new SetSessionTaskCommand { Title = "   " },
            "title_long" => new SetSessionTaskCommand { Title = Marker + new string('t', SessionTaskLimits.MaxTitleLength) },
            "title_newline" => new SetSessionTaskCommand { Title = Marker + "\nsecond" },
            "summary_long" => new SetSessionTaskCommand { Title = "ok", Summary = Marker + new string('s', SessionTaskLimits.MaxSummaryLength) },
            "summary_control" => new SetSessionTaskCommand { Title = "ok", Summary = Marker + "\u0007" },
            "scope_too_many" => new SetSessionTaskCommand { Title = "ok", Scope = Enumerable.Range(0, SessionTaskLimits.MaxScopeEntries + 1).Select(index => $"s{index}").ToArray() },
            "scope_duplicate" => new SetSessionTaskCommand { Title = "ok", Scope = [Marker, Marker] },
            "scope_empty" => new SetSessionTaskCommand { Title = "ok", Scope = [""] },
            _ => throw new ArgumentOutOfRangeException(nameof(sample))
        };
        using var response = await PostAsync(route, command, "bad");
        var body = await AssertErrorAsync(response, HttpStatusCode.UnprocessableEntity, BusinessErrorCodes.ValidationError);
        Assert.DoesNotContain(Marker, body, StringComparison.Ordinal);
        Assert.Empty((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);
    }

    [Fact]
    public async Task Desktop_cannot_declare_and_connectors_cannot_read()
    {
        var route = await RouteAsync();
        var admin = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => fixture.GetService<ICommandService>()
            .SetSessionTaskAsync(route.ProjectId, new SetSessionTaskCommand { Title = "x" }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.Forbidden, admin.Code);

        await SetAsync(route, new SetSessionTaskCommand { Title = "visible to desktop" }, "k1");
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetSessionTasksAsync(route.ProjectId, null));
            Assert.Equal(BusinessErrorCodes.Forbidden, denied.Code);
        }
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetSessionTasksAsync(route.ProjectId, Guid.NewGuid()));
    }

    [Fact]
    public async Task Plan_changes_infer_task_boundaries()
    {
        var route = await RouteAsync();
        // An empty plan starts nothing.
        Assert.True((await SyncAsync(route, Work(route, "session-a", 1, []))).Accepted);
        Assert.Empty((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);

        Assert.True((await SyncAsync(route, Work(route, "session-a", 2,
            [Entry("0", "Read the code", ReceiverWorkPlanStatuses.Completed), Entry("1", "Patch   the\nbug", ReceiverWorkPlanStatuses.InProgress)],
            thought: true))).Accepted);
        var inferred = Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);
        Assert.Equal(SessionTaskOrigins.Inferred, inferred.Origin);
        Assert.Equal(SessionTaskStatuses.Active, inferred.Status);
        Assert.Equal("Patch the bug", inferred.Title);
        Assert.Equal(2, inferred.StepsTotal);
        Assert.Equal(1, inferred.StepsCompleted);
        var step = Assert.Single(inferred.Plan!.Steps);
        Assert.All(step.Items, item => Assert.Null(item.Text));
        Assert.True(step.Items.Count <= SessionTaskLimits.MaxItemsPerStep);
        Assert.True(step.ItemsTruncated);

        // The same plan moving forward updates the task; an empty plan leaves it alone.
        Assert.True((await SyncAsync(route, Work(route, "session-a", 3,
            [Entry("0", "Read the code", ReceiverWorkPlanStatuses.Completed), Entry("1", "Patch   the\nbug", ReceiverWorkPlanStatuses.Completed),
             Entry("2", "Verify", ReceiverWorkPlanStatuses.Pending)]))).Accepted);
        Assert.True((await SyncAsync(route, Work(route, "session-a", 4, []))).Accepted);
        var moved = Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);
        Assert.Equal(inferred.TaskId, moved.TaskId);
        Assert.Equal(3, moved.StepsTotal);
        Assert.Equal(2, moved.StepsCompleted);

        // A replacement plan before the old one finished ends it as replaced.
        Assert.True((await SyncAsync(route, Work(route, "session-a", 5, [Entry("0", "Draft docs", ReceiverWorkPlanStatuses.InProgress)]))).Accepted);
        // Finishing that plan and starting another ends it as completed.
        Assert.True((await SyncAsync(route, Work(route, "session-a", 6, [Entry("0", "Draft docs", ReceiverWorkPlanStatuses.Completed)]))).Accepted);
        Assert.True((await SyncAsync(route, Work(route, "session-a", 7, [Entry("0", "Ship it", ReceiverWorkPlanStatuses.Pending)]))).Accepted);

        var items = (await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal(["Ship it", "Draft docs", "Patch the bug"], items.Select(item => item.Title));
        Assert.Equal([SessionTaskStatuses.Active, SessionTaskStatuses.Completed, SessionTaskStatuses.Replaced], items.Select(item => item.Status));
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.All(read.QueryNoTracking<SessionTaskRecord>().Where(row => row.ProjectId == route.ProjectId).ToList(),
            row => Assert.DoesNotContain(Marker, row.PlanJson ?? string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Declared_tasks_collect_plans_but_are_never_ended_by_them()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Work(route, "session-a", 1, [Entry("0", "Guessed", ReceiverWorkPlanStatuses.InProgress)]))).Accepted);
        var inferred = Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);

        // Claiming the inferred task under its own title keeps it and makes it declared.
        var claimed = await SetAsync(route, new SetSessionTaskCommand { Title = "Guessed" }, "k1");
        Assert.Equal(inferred.TaskId, claimed.TaskId);
        Assert.Equal(SessionTaskOrigins.Declared, claimed.Origin);

        Assert.True((await SyncAsync(route, Work(route, "session-a", 2, [Entry("0", "Totally new", ReceiverWorkPlanStatuses.InProgress)]))).Accepted);
        Assert.True((await SyncAsync(route, Work(route, "session-a", 3, [Entry("0", "Another one", ReceiverWorkPlanStatuses.Completed)]))).Accepted);
        var only = Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);
        Assert.Equal(inferred.TaskId, only.TaskId);
        Assert.Equal(SessionTaskStatuses.Active, only.Status);
        Assert.Equal("Another one", Assert.Single(only.Plan!.Plan).Text);
    }

    [Fact]
    public async Task A_new_native_session_or_a_reset_interrupts_the_current_task_and_keeps_history()
    {
        var route = await RouteAsync();
        Assert.True((await SyncAsync(route, Work(route, "session-a", 1, [Entry("0", "Old work", ReceiverWorkPlanStatuses.InProgress)]))).Accepted);
        Assert.True((await SyncAsync(route, Work(route, "session-b", 1, [Entry("0", "Old work", ReceiverWorkPlanStatuses.InProgress)]))).Accepted);
        var items = (await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal([SessionTaskStatuses.Active, SessionTaskStatuses.Interrupted], items.Select(item => item.Status));
        Assert.Equal([false, true], items.Select(item => item.PreviousSession));

        // A Hub-side fresh session ends the current task; the work panel is gone, so all of it is an earlier session.
        await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ExpectedGeneration = route.Binding.Generation }, fixture.Options());
        var afterReset = (await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal(2, afterReset.Count);
        Assert.All(afterReset, item => Assert.Equal(SessionTaskStatuses.Interrupted, item.Status));
        Assert.All(afterReset, item => Assert.True(item.PreviousSession));
    }

    [Fact]
    public async Task Each_route_and_branch_keeps_the_newest_100_tasks()
    {
        var route = await RouteAsync();
        for (var index = 0; index < SessionTaskLimits.RetainedPerRoute + 5; index++)
            await SetAsync(route, new SetSessionTaskCommand { Title = $"task {index:D3}" }, $"k{index}");
        var items = (await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items;
        Assert.Equal(SessionTaskLimits.RetainedPerRoute, items.Count);
        Assert.Equal($"task {SessionTaskLimits.RetainedPerRoute + 4:D3}", items[0].Title);
        Assert.Equal(SessionTaskStatuses.Active, items[0].Status);
        Assert.Equal("task 005", items[^1].Title);
    }

    [Fact]
    public async Task Direct_conversations_and_mcp_support_session_tasks()
    {
        var route = await RouteAsync();
        var direct = (await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = route.World.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        using (var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, direct.ProjectId, CommandOperations.SessionTasksSet,
                   JsonSerializer.SerializeToElement(new SetSessionTaskCommand { Title = "Direct work" }, HarnessJson.Options), "direct-1"))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Direct work", Assert.Single((await Admin.GetSessionTasksAsync(direct.ProjectId, null)).Items).Title);

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            route.World.Developer.Client, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var mcp = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var result = await mcp.CallToolAsync("session_tasks_set", new Dictionary<string, object?>
        {
            ["project_id"] = route.ProjectId,
            ["idempotency_key"] = "mcp-1",
            ["payload"] = JsonSerializer.SerializeToElement(new SetSessionTaskCommand { Title = "From MCP" }, HarnessJson.Options)
        });
        Assert.NotEqual(true, result.IsError);
        var stored = Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, null)).Items);
        Assert.Equal("From MCP", stored.Title);
        Assert.Equal(SessionTaskOrigins.Declared, stored.Origin);
    }

    private static ReceiverWorkPlanEntry Entry(string id, string text, string status) => new() { Id = id, Text = text, Status = status };

    private static ReceiverWorkSyncCommand Work(Route route, string sessionKey, long revision, IReadOnlyList<ReceiverWorkPlanEntry> plan,
        bool thought = false) => new()
    {
        MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = route.Binding.Generation,
        SessionKey = sessionKey, Revision = revision,
        Snapshot = new ReceiverWorkSnapshot
        {
            UpdatedAt = At, Files = [], Plan = plan, PlanUpdatedAt = plan.Count > 0 ? At : null,
            Steps = thought && plan.Count > 0
                ? [new ReceiverWorkStep
                {
                    PlanEntryId = plan[0].Id,
                    Items = Enumerable.Range(0, SessionTaskLimits.MaxItemsPerStep + 3).Select(index => new ReceiverWorkItem
                    {
                        Id = $"t{index}", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Completed,
                        StartedAt = At.AddSeconds(index), Text = Marker + " thinking"
                    }).ToArray()
                }]
                : []
        }
    };

    private async Task<SessionTaskSetResult> SetAsync(Route route, SetSessionTaskCommand command, string key)
    {
        using var response = await PostAsync(route, command, key);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}");
        using var json = JsonDocument.Parse(text);
        return json.RootElement.GetProperty("data").Deserialize<SessionTaskSetResult>(HarnessJson.Options)!;
    }

    private Task<HttpResponseMessage> PostAsync(Route route, SetSessionTaskCommand command, string key) =>
        fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.SessionTasksSet,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options), key + "-" + route.ProjectId.ToString("N"));

    private static async Task<string> AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(code, json.RootElement.GetProperty("error").GetProperty("code").GetString());
        return body;
    }

    private sealed class Route
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; init; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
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

    private static async Task<ReceiverWorkSyncResult> SyncAsync(Route route, ReceiverWorkSyncCommand command)
    {
        using var response = await route.World.Developer.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-work/sync",
            new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").Deserialize<ReceiverWorkSyncResult>(HarnessJson.Options)!;
    }
}
