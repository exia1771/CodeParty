using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Transports.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class McpToolHelpTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public McpToolHelpTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Tool_help_capability_is_opt_in_across_http_and_desktop_meta_and_tracks_mcp_enabled()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ToolHelp);

        // HTTP /api/v1/meta without opt-in header omits tool_help completely.
        using (var legacy = await fixture.Client.GetAsync("/api/v1/meta"))
        {
            Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
            using var doc = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync());
            var entries = doc.RootElement.GetProperty("data").GetProperty("entries");
            Assert.False(entries.TryGetProperty("tool_help", out _));
        }

        // Wrong header version also omits tool_help.
        using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            wrong.Headers.Add(DesktopProtocol.ToolHelpHeader, "2");
            using var response = await fixture.Client.SendAsync(wrong);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("tool_help", out _));
        }

        // HTTP /api/v1/meta with X-HarnessHub-Tool-Help: 1 advertises tool_help=true.
        using (var optedIn = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            optedIn.Headers.Add(DesktopProtocol.ToolHelpHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(optedIn);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("entries").GetProperty("tool_help").GetBoolean());
        }

        // Desktop /desktop/v1/connection without opt-in omits tool_help; with opt-in advertises true.
        using (var desktopLegacy = DesktopRequest(HttpMethod.Get, "/connection"))
        using (var response = await fixture.Client.SendAsync(desktopLegacy))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("meta").GetProperty("entries").TryGetProperty("tool_help", out _));
        }

        using (var desktopModern = DesktopRequest(HttpMethod.Get, "/connection"))
        {
            desktopModern.Headers.Add(DesktopProtocol.ToolHelpHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(desktopModern);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("meta").GetProperty("entries").GetProperty("tool_help").GetBoolean());
        }

        // Desktop RPC /desktop/v1/rpc/meta GetMeta() also honors opt-in.
        var getMetaKey = DesktopProtocol.MethodKey(typeof(IMetaQuery).GetMethod(nameof(IMetaQuery.GetMeta))!);
        using (var rpcLegacy = DesktopRequest(HttpMethod.Post, "/rpc/meta"))
        {
            rpcLegacy.Content = JsonContent.Create(new DesktopCall { Method = getMetaKey, Arguments = [] }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(rpcLegacy);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("entries").TryGetProperty("tool_help", out _));
        }

        using (var rpcModern = DesktopRequest(HttpMethod.Post, "/rpc/meta"))
        {
            rpcModern.Headers.Add(DesktopProtocol.ToolHelpHeader, DesktopProtocol.Version);
            rpcModern.Content = JsonContent.Create(new DesktopCall { Method = getMetaKey, Arguments = [] }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(rpcModern);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("entries").GetProperty("tool_help").GetBoolean());
        }

        // When MCP is disabled, MetaQuery reports ToolHelp=false and JSON omits tool_help.
        var disabledQuery = new MetaQuery(
            new HarnessHubServerOptions { McpEnabled = false },
            fixture.GetService<IClock>(),
            fixture.GetService<IStorageInitializer>());
        var disabledMeta = disabledQuery.GetMeta();
        Assert.False(disabledMeta.Entries.ToolHelp);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(disabledMeta, HarnessJson.Options)))
        {
            Assert.False(doc.RootElement.GetProperty("entries").TryGetProperty("tool_help", out _));
        }
    }

    [Fact]
    public async Task Tool_help_serves_versioned_index_topics_aliases_and_unknown_without_side_effects()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await using var client = await CreateClientAsync(world);

        var expectedTopics = new[]
        {
            "messages_send", "attachments", "cards", "web", "browser", "decision",
            "friends_clone", "branch_context", "plan", "memory", "extensions", "runtime"
        };

        // Omitted, empty, whitespace, and index aliases all return the versioned index.
        foreach (var indexArgs in new Dictionary<string, object?>[]
        {
            new(),
            new() { ["topic"] = "" },
            new() { ["topic"] = "   " },
            new() { ["topic"] = "index" },
            new() { ["topic"] = "TOOL_HELP" }
        })
        {
            var result = await client.CallToolAsync("tool_help", indexArgs, cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, result.IsError);
            using var doc = JsonDocument.Parse(Text(result));
            var root = doc.RootElement;
            Assert.Equal(HarnessHubMcpTools.ToolHelpVersion, root.GetProperty("help_version").GetString());
            Assert.Equal("index", root.GetProperty("kind").GetString());
            Assert.True(root.GetProperty("found").GetBoolean());
            Assert.True(root.GetProperty("read_only").GetBoolean());
            var listed = root.GetProperty("topics").EnumerateArray().Select(item => item.GetProperty("topic").GetString()).ToArray();
            Assert.Equal(expectedTopics, listed);
        }

        // Every canonical topic returns non-empty static rules and fields; local-tool topics include explicit binding/capability disclaimers.
        var localTopics = new HashSet<string>(StringComparer.Ordinal)
        {
            "messages_send", "attachments", "web", "browser", "plan", "memory", "extensions"
        };
        foreach (var topic in expectedTopics)
        {
            var result = await client.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = topic }, cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, result.IsError);
            using var doc = JsonDocument.Parse(Text(result));
            var root = doc.RootElement;
            Assert.Equal(HarnessHubMcpTools.ToolHelpVersion, root.GetProperty("help_version").GetString());
            Assert.Equal("topic", root.GetProperty("kind").GetString());
            Assert.True(root.GetProperty("found").GetBoolean());
            Assert.True(root.GetProperty("read_only").GetBoolean());
            Assert.Equal(topic, root.GetProperty("topic").GetString());
            Assert.False(root.TryGetProperty("matched_alias", out _));
            Assert.True(root.GetProperty("rules").GetArrayLength() > 0);
            Assert.True(root.GetProperty("fields").GetArrayLength() > 0);
            Assert.True(root.GetProperty("tools").GetArrayLength() > 0);
            if (localTopics.Contains(topic))
            {
                Assert.True(root.TryGetProperty("local_tools_note", out var note) && !string.IsNullOrWhiteSpace(note.GetString()));
            }
            else
            {
                Assert.False(root.TryGetProperty("local_tools_note", out _));
            }
        }

        // Every existing Hub MCP tool name and representative local tool names resolve cleanly.
        var aliasExpectations = new (string Input, string ExpectedTopic)[]
        {
            ("projects_list", "branch_context"),
            ("participation_context", "branch_context"),
            ("participation_receipt", "runtime"),
            ("friends_clone_preview", "friends_clone"),
            ("friends_clone", "friends_clone"),
            ("interactions_create", "cards"),
            ("interactions_list", "cards"),
            ("interactions_get", "cards"),
            ("interactions_withdraw", "cards"),
            ("interactions_report_delivery", "cards"),
            ("messages_get", "attachments"),
            ("attachments_get", "attachments"),
            ("messages_branch_context", "branch_context"),
            ("team_list_members", "messages_send"),
            ("inbox_read", "runtime"),
            ("messages_send", "messages_send"),
            ("runs_started", "runtime"),
            ("runs_finish", "runtime"),
            ("spans_create", "runtime"),
            ("telemetry_report", "runtime"),
            ("inbox_ack", "runtime"),
            ("session_tasks_set", "plan"),
            ("connections_heartbeat", "runtime"),
            ("decision_evaluate", "decision"),
            ("decision_route", "decision"),
            ("web_artifact_publish", "web"),
            ("web_draft_open", "web"),
            ("browser_open", "browser"),
            ("browser_open_site", "browser"),
            ("browser_observe", "browser"),
            ("attachments_cache", "attachments"),
            ("memory_save", "memory"),
            ("extension_activate", "extensions")
        };
        foreach (var (input, expectedTopic) in aliasExpectations)
        {
            var result = await client.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = input }, cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, result.IsError);
            using var doc = JsonDocument.Parse(Text(result));
            var root = doc.RootElement;
            Assert.True(root.GetProperty("found").GetBoolean());
            Assert.Equal(expectedTopic, root.GetProperty("topic").GetString());
        }

        // Unknown, path-like, JSON-like, and overlong topics never execute, read files, or echo raw untrusted strings.
        foreach (var bad in new[] { "unknown_topic", "../../etc/passwd", "{\"cmd\":\"ls\"}", new string('x', 512) })
        {
            var result = await client.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = bad }, cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, result.IsError);
            var rawText = Text(result);
            Assert.DoesNotContain(bad, rawText, StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(rawText);
            var root = doc.RootElement;
            Assert.Equal(HarnessHubMcpTools.ToolHelpVersion, root.GetProperty("help_version").GetString());
            Assert.Equal("unknown", root.GetProperty("kind").GetString());
            Assert.False(root.GetProperty("found").GetBoolean());
            Assert.True(root.GetProperty("read_only").GetBoolean());
            var available = root.GetProperty("available_topics").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Equal(expectedTopics, available);
        }

        // Verify "browser" topic separates local browser_open (root/entry) from approved-site browser_open_site (url) and lists browser_observe.
        var browserHelpResult = await client.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = "browser" }, cancellationToken: CancellationToken.None);
        Assert.NotEqual(true, browserHelpResult.IsError);
        var browserHelpRaw = Text(browserHelpResult);
        using (var browserDoc = JsonDocument.Parse(browserHelpRaw))
        {
            var browserRoot = browserDoc.RootElement;
            var listedTools = browserRoot.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!).ToArray();
            Assert.Equal(["browser_open", "browser_open_site", "browser_observe", "browser_snapshot", "browser_click", "browser_fill", "browser_scroll", "browser_reload", "browser_close"], listedTools);
            var fields = browserRoot.GetProperty("fields").EnumerateArray().Select(f => f.GetString()!).ToArray();
            Assert.Contains(fields, f => f.StartsWith("browser_open:", StringComparison.Ordinal) && f.Contains("root", StringComparison.Ordinal) && f.Contains("entry", StringComparison.Ordinal));
            Assert.Contains(fields, f => f.StartsWith("browser_open_site:", StringComparison.Ordinal) && f.Contains("url", StringComparison.Ordinal));
            Assert.Contains(fields, f => f.Contains("browser_observe", StringComparison.Ordinal) && f.Contains("preview_id", StringComparison.Ordinal));
        }

        // Pure static read-only: calling tool_help leaves project messages and interactions completely untouched.
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Empty(read.QueryNoTracking<Message>().Where(item => item.ProjectId == world.Project.ProjectId));
        Assert.Empty(read.QueryNoTracking<Interaction>().Where(item => item.ProjectId == world.Project.ProjectId));
    }

    [Fact]
    public async Task Existing_25_mcp_tools_preserve_exact_parameter_structure_and_tool_help_accepts_only_optional_topic()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await using var client = await CreateClientAsync(world);
        var tools = (await client.ListToolsAsync()).ToDictionary(tool => tool.Name, StringComparer.Ordinal);

        Assert.Equal(26, tools.Count);

        // tool_help schema: only optional string "topic", no command/arguments/path parameters.
        var helpSchema = tools["tool_help"].JsonSchema;
        var helpProps = helpSchema.GetProperty("properties").EnumerateObject().Select(prop => prop.Name).ToArray();
        Assert.Equal(["topic"], helpProps);
        Assert.False(helpSchema.TryGetProperty("required", out var helpReq) && helpReq.GetArrayLength() > 0);

        // Exact property names and required lists for all 25 existing Hub MCP tools.
        var expectedContracts = new Dictionary<string, (string[] Properties, string[] Required)>(StringComparer.Ordinal)
        {
            ["projects_list"] = ([], []),
            ["participation_context"] = (["branch_id", "membership_id", "project_id"], ["membership_id", "project_id"]),
            ["participation_receipt"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["friends_clone_preview"] = (["branch_id", "expected_branch_revision", "project_id", "source_membership_id"], ["branch_id", "expected_branch_revision", "project_id", "source_membership_id"]),
            ["friends_clone"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["interactions_create"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["interactions_list"] = (["cursor", "project_id", "state"], ["project_id"]),
            ["interactions_get"] = (["interaction_id", "project_id"], ["interaction_id", "project_id"]),
            ["interactions_withdraw"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["interactions_report_delivery"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["messages_get"] = (["attachment_ids", "attachment_output", "max_attachment_bytes", "max_total_bytes", "message_id", "project_id"], ["message_id", "project_id"]),
            ["attachments_get"] = (["attachment_id", "max_attachment_bytes", "message_id", "output", "project_id"], ["attachment_id", "message_id", "project_id"]),
            ["messages_branch_context"] = (["message_id", "project_id"], ["message_id", "project_id"]),
            ["team_list_members"] = (["project_id"], ["project_id"]),
            ["inbox_read"] = (["after", "project_id"], ["project_id"]),
            ["messages_send"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["runs_started"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["runs_finish"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["spans_create"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["telemetry_report"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["inbox_ack"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["session_tasks_set"] = (["idempotency_key", "payload", "project_id"], ["idempotency_key", "payload", "project_id"]),
            ["connections_heartbeat"] = (["activity", "idempotency_key"], ["idempotency_key"]),
            ["decision_evaluate"] = (["branch_id", "input", "project_id", "questions"], ["input", "project_id", "questions"]),
            ["decision_route"] = (["branch_id", "context", "min_confidence", "min_margin", "project_id", "task_text"], ["branch_id", "project_id", "task_text"])
        };

        foreach (var (name, (expectedProps, expectedRequired)) in expectedContracts)
        {
            Assert.True(tools.TryGetValue(name, out var tool), $"Missing tool {name}");
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"Empty description on {name}");
            var actualProps = tool.JsonSchema.TryGetProperty("properties", out var propsElement)
                ? propsElement.EnumerateObject().Select(prop => prop.Name).OrderBy(item => item, StringComparer.Ordinal).ToArray()
                : [];
            var actualRequired = tool.JsonSchema.TryGetProperty("required", out var reqElement)
                ? reqElement.EnumerateArray().Select(item => item.GetString()!).OrderBy(item => item, StringComparer.Ordinal).ToArray()
                : [];
            Assert.Equal(expectedProps, actualProps);
            Assert.Equal(expectedRequired, actualRequired);
        }
    }

    private async Task<McpClient> CreateClientAsync(World world)
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        };

        var transport = new HttpClientTransport(
            options,
            world.Lead.Client,
            NullLoggerFactory.Instance,
            ownsHttpClient: false);

        return await McpClient.CreateAsync(
            transport,
            loggerFactory: NullLoggerFactory.Instance);
    }

    private static HttpRequestMessage DesktopRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, DesktopProtocol.Path + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        return request;
    }

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;
}
