using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Transports;
using HarnessHub.Transports.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class McpModelSurfaceTests : IClassFixture<ServerTestFixture>
{
    private static readonly string[] ExpectedModelTools =
    [
        "attachments_get",
        "decision_evaluate",
        "decision_route",
        "friends_clone",
        "friends_clone_preview",
        "interactions_create",
        "interactions_get",
        "interactions_list",
        "interactions_withdraw",
        "messages_branch_context",
        "messages_get",
        "messages_send",
        "participation_context",
        "projects_list",
        "session_tasks_set",
        "team_list_members",
        "tool_help"
    ];

    private static readonly string[] ExpectedRemovedControlTools =
    [
        "connections_heartbeat",
        "inbox_ack",
        "inbox_read",
        "interactions_report_delivery",
        "participation_receipt",
        "runs_finish",
        "runs_started",
        "spans_create",
        "telemetry_report"
    ];

    private readonly ServerTestFixture fixture;

    public McpModelSurfaceTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Model_mcp_surface_capability_is_opt_in_and_tracks_mcp_enabled()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ModelMcpSurface);

        // HTTP /api/v1/meta without opt-in header omits model_mcp_surface completely.
        using (var legacy = await fixture.Client.GetAsync("/api/v1/meta"))
        {
            Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
            using var doc = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("entries")
                .TryGetProperty("model_mcp_surface", out _));
        }

        // Wrong header version also omits model_mcp_surface.
        using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            wrong.Headers.Add(DesktopProtocol.ModelMcpSurfaceHeader, "2");
            using var response = await fixture.Client.SendAsync(wrong);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("entries")
                .TryGetProperty("model_mcp_surface", out _));
        }

        // HTTP /api/v1/meta with X-HarnessHub-Model-Mcp: 1 advertises model_mcp_surface=true.
        using (var optedIn = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            optedIn.Headers.Add(DesktopProtocol.ModelMcpSurfaceHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(optedIn);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("entries")
                .GetProperty("model_mcp_surface").GetBoolean());
        }

        // Desktop /desktop/v1/connection and /desktop/v1/rpc/meta honor opt-in cleanly.
        using (var desktopLegacy = DesktopRequest(HttpMethod.Get, "/connection"))
        using (var response = await fixture.Client.SendAsync(desktopLegacy))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("meta").GetProperty("entries")
                .TryGetProperty("model_mcp_surface", out _));
        }

        using (var desktopModern = DesktopRequest(HttpMethod.Get, "/connection"))
        {
            desktopModern.Headers.Add(DesktopProtocol.ModelMcpSurfaceHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(desktopModern);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("meta").GetProperty("entries")
                .GetProperty("model_mcp_surface").GetBoolean());
        }

        var getMetaKey = DesktopProtocol.MethodKey(typeof(IMetaQuery).GetMethod(nameof(IMetaQuery.GetMeta))!);
        using (var rpcLegacy = DesktopRequest(HttpMethod.Post, "/rpc/meta"))
        {
            rpcLegacy.Content = JsonContent.Create(new DesktopCall { Method = getMetaKey, Arguments = [] }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(rpcLegacy);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("entries").TryGetProperty("model_mcp_surface", out _));
        }

        using (var rpcModern = DesktopRequest(HttpMethod.Post, "/rpc/meta"))
        {
            rpcModern.Headers.Add(DesktopProtocol.ModelMcpSurfaceHeader, DesktopProtocol.Version);
            rpcModern.Content = JsonContent.Create(new DesktopCall { Method = getMetaKey, Arguments = [] }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(rpcModern);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("entries").GetProperty("model_mcp_surface").GetBoolean());
        }

        // When MCP is disabled, MetaQuery reports ModelMcpSurface=false and omits JSON field,
        // and /mcp/model is not mapped even if the caller opts in.
        var disabledQuery = new MetaQuery(
            new HarnessHubServerOptions { McpEnabled = false },
            fixture.GetService<IClock>(),
            fixture.GetService<IStorageInitializer>());
        var disabledMeta = disabledQuery.GetMeta();
        Assert.False(disabledMeta.Entries.ModelMcpSurface);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(disabledMeta, HarnessJson.Options)))
        {
            Assert.False(doc.RootElement.GetProperty("entries").TryGetProperty("model_mcp_surface", out _));
        }

        var disabledBuilder = WebApplication.CreateBuilder();
        disabledBuilder.Logging.ClearProviders();
        disabledBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        disabledBuilder.Services.AddHarnessHubServer(options =>
        {
            options.AppDataDirectory = fixture.DataDirectory;
            options.McpEnabled = false;
        });
        await using var disabledApp = disabledBuilder.Build();
        disabledApp.MapHarnessHubEndpoints();
        await disabledApp.StartAsync();
        using var disabledClient = new HttpClient { BaseAddress = new Uri(Assert.Single(disabledApp.Urls)) };
        using (var metaReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            metaReq.Headers.Add(DesktopProtocol.ModelMcpSurfaceHeader, DesktopProtocol.Version);
            using var metaResp = await disabledClient.SendAsync(metaReq);
            Assert.Equal(HttpStatusCode.OK, metaResp.StatusCode);
            using var doc = JsonDocument.Parse(await metaResp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("entries")
                .TryGetProperty("model_mcp_surface", out _));
        }
        using (var mcpResp = await disabledClient.PostAsync("/mcp/model", new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.NotFound, mcpResp.StatusCode);
        }
        await disabledApp.StopAsync();
    }

    [Fact]
    public async Task Model_surface_exposes_exact_allowlist_preserves_schemas_and_keeps_legacy_unchanged()
    {
        var world = await fixture.CreateWorldAsync();
        await using var legacyClient = await CreateClientAsync(world.Lead, "/mcp");
        await using var modelClient = await CreateClientAsync(world.Lead, "/mcp/model");

        var legacyTools = (await legacyClient.ListToolsAsync()).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var modelTools = (await modelClient.ListToolsAsync()).ToDictionary(t => t.Name, StringComparer.Ordinal);

        Assert.Equal(26, legacyTools.Count);
        Assert.Equal(ExpectedModelTools, modelTools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());

        foreach (var removed in ExpectedRemovedControlTools)
        {
            Assert.True(legacyTools.ContainsKey(removed), $"Legacy surface missing {removed}");
            Assert.False(modelTools.ContainsKey(removed), $"Model surface leaked {removed}");
        }

        // Every retained tool keeps identical description and JSON schema across both surfaces.
        foreach (var name in ExpectedModelTools)
        {
            var legacyTool = legacyTools[name];
            var modelTool = modelTools[name];
            Assert.Equal(legacyTool.Description, modelTool.Description);
            Assert.Equal(
                JsonSerializer.Serialize(legacyTool.JsonSchema, HarnessJson.Options),
                JsonSerializer.Serialize(modelTool.JsonSchema, HarnessJson.Options));
        }

        // MiniMax Code 0.8.2 rejects the whole tools/list if any top-level
        // parameter schema is boolean. JsonElement's unrestricted `true`
        // schema must be represented by its equivalent empty object.
        foreach (var tool in legacyTools.Values.Concat(modelTools.Values))
        {
            if (!tool.JsonSchema.TryGetProperty("properties", out var properties)) continue;
            foreach (var property in properties.EnumerateObject())
                Assert.Equal(JsonValueKind.Object, property.Value.ValueKind);
        }
        foreach (var name in new[] { "friends_clone", "interactions_create", "interactions_withdraw", "session_tasks_set" })
        {
            var payload = modelTools[name].JsonSchema.GetProperty("properties").GetProperty("payload");
            Assert.Empty(payload.EnumerateObject());
            Assert.Contains(modelTools[name].JsonSchema.GetProperty("required").EnumerateArray(), value => value.GetString() == "payload");
        }

        // decision_evaluate advertises questions as an array of typed objects with snake_case fields,
        // so MCP clients serialize a JSON array instead of encoding the list as one string.
        var questionsSchema = modelTools["decision_evaluate"].JsonSchema
            .GetProperty("properties").GetProperty("questions");
        Assert.Equal("array", questionsSchema.GetProperty("type").GetString());
        var questionItem = questionsSchema.GetProperty("items");
        Assert.Equal("object", questionItem.GetProperty("type").GetString());
        var questionProperties = questionItem.GetProperty("properties");
        foreach (var name in new[] { "id", "kind", "instructions", "true_description", "false_description", "options", "levels" })
        {
            Assert.True(questionProperties.TryGetProperty(name, out _),
                $"decision_evaluate questions schema missing '{name}'");
        }
        var questionRequired = questionItem.GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()).ToArray();
        Assert.Contains("id", questionRequired);
        Assert.Contains("kind", questionRequired);
        Assert.Contains("instructions", questionRequired);
        var optionProperties = questionProperties.GetProperty("options").GetProperty("items").GetProperty("properties");
        Assert.True(optionProperties.TryGetProperty("id", out _));
        Assert.True(optionProperties.TryGetProperty("description", out _));

        // Trailing slash variant resolves to the same model surface, while unmapped subpath returns 404.
        await using var slashClient = await CreateClientAsync(world.Lead, "/mcp/model/");
        var slashNames = (await slashClient.ListToolsAsync()).Select(t => t.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(ExpectedModelTools, slashNames);

        using var otherReq = new HttpRequestMessage(HttpMethod.Post, "/mcp/other")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        otherReq.Headers.Accept.ParseAdd("application/json");
        otherReq.Headers.Accept.ParseAdd("text/event-stream");
        using var otherResp = await world.Lead.Client.SendAsync(otherReq);
        Assert.Equal(HttpStatusCode.NotFound, otherResp.StatusCode);
    }

    [Fact]
    public async Task Decision_questions_schema_is_patched_for_each_host_and_both_surfaces()
    {
        // A second independent host must patch its own tool instances, not rely on process-wide state.
        var second = new ServerTestFixture();
        await second.InitializeAsync();
        try
        {
            var world = await second.CreateWorldAsync(includeReviewer: false);
            await using var legacy = await CreateClientAsync(world.Lead, "/mcp");
            await using var model = await CreateClientAsync(world.Lead, "/mcp/model");

            var legacyTool = (await legacy.ListToolsAsync()).Single(tool => tool.Name == "decision_evaluate");
            var modelTool = (await model.ListToolsAsync()).Single(tool => tool.Name == "decision_evaluate");
            Assert.Equal("array", legacyTool.JsonSchema.GetProperty("properties")
                .GetProperty("questions").GetProperty("type").GetString());
            Assert.Equal(
                JsonSerializer.Serialize(legacyTool.JsonSchema, HarnessJson.Options),
                JsonSerializer.Serialize(modelTool.JsonSchema, HarnessJson.Options));
        }
        finally
        {
            await second.DisposeAsync();
        }
    }

    [Fact]
    public async Task Removed_control_tools_are_unavailable_on_model_surface_without_side_effects_but_work_on_legacy_and_http()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await using var legacyClient = await CreateClientAsync(world.Lead, "/mcp");
        await using var modelClient = await CreateClientAsync(world.Lead, "/mcp/model");

        // Ensure Lead has a message in inbox so inbox_read / inbox_ack have observable state if invoked.
        var send = await fixture.SendCommandAsync<SendMessageResult>(
            world.Developer.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "@Lead check inbox",
                ClientMessageId = Guid.NewGuid().ToString("N"),
                Mentions = [world.Lead.Agent.AgentId]
            });
        Assert.NotEqual(Guid.Empty, send.Data.MessageId);

        // Calling any of the 9 removed tools on /mcp/model returns standard JSON-RPC -32602 Unknown tool,
        // and does not execute any business action or record idempotency.
        foreach (var removed in ExpectedRemovedControlTools)
        {
            var args = new Dictionary<string, object?> { ["project_id"] = world.Project.ProjectId };
            if (removed == "connections_heartbeat")
            {
                args = new Dictionary<string, object?> { ["idempotency_key"] = "blocked-" + removed };
            }
            else if (removed != "inbox_read")
            {
                args["idempotency_key"] = "blocked-" + removed;
                args["payload"] = new { };
            }

            var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
                modelClient.CallToolAsync(removed, args, cancellationToken: CancellationToken.None).AsTask());
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Contains(removed, ex.Message, StringComparison.Ordinal);
        }

        // Verify inbox_read on legacy /mcp still finds the unacknowledged message, and HTTP inbox + ack work identically.
        var inboxResult = await legacyClient.CallToolAsync("inbox_read",
            new Dictionary<string, object?> { ["project_id"] = world.Project.ProjectId },
            cancellationToken: CancellationToken.None);
        Assert.NotEqual(true, inboxResult.IsError);
        using var inboxDoc = JsonDocument.Parse(Text(inboxResult));
        var inboxItems = inboxDoc.RootElement.GetProperty("items").EnumerateArray().ToArray();
        var entry = Assert.Single(inboxItems, item =>
            item.GetProperty("event_type").GetString() == "message.created" &&
            item.GetProperty("entity_id").GetGuid() == send.Data.MessageId);
        Assert.False(entry.TryGetProperty("acknowledged_at", out var ackProp) && ackProp.ValueKind != JsonValueKind.Null);
        var seq = entry.GetProperty("event_seq").GetInt64();
        var unacknowledgedThroughSeq = inboxItems.Count(item =>
            item.GetProperty("event_seq").GetInt64() <= seq &&
            (!item.TryGetProperty("acknowledged_at", out var itemAck) || itemAck.ValueKind == JsonValueKind.Null));

        using var httpInbox = await fixture.GetJsonAsync(world.Lead.Client, $"/api/v1/projects/{world.Project.ProjectId}/inbox?after=0");
        Assert.Equal(inboxItems.Length, httpInbox.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());

        var ack = await fixture.SendCommandAsync<InboxAckResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = seq });
        Assert.Equal(seq, ack.Data.ThroughEventCursor);
        Assert.Equal(unacknowledgedThroughSeq, ack.Data.AcknowledgedCount);

        // Retained model tools execute against the same application services and idempotency ledger as /mcp and HTTP.
        var msgKey = Guid.NewGuid().ToString("N");
        var sentFromModel = await modelClient.CallToolAsync("messages_send", new Dictionary<string, object?>
        {
            ["project_id"] = world.Project.ProjectId,
            ["idempotency_key"] = msgKey,
            ["payload"] = new { body = "from model surface", client_message_id = msgKey }
        }, cancellationToken: CancellationToken.None);
        Assert.NotEqual(true, sentFromModel.IsError);
        var modelMsgId = JsonDocument.Parse(Text(sentFromModel)).RootElement.GetProperty("data").GetProperty("message_id").GetGuid();

        var replayOnLegacy = await legacyClient.CallToolAsync("messages_send", new Dictionary<string, object?>
        {
            ["project_id"] = world.Project.ProjectId,
            ["idempotency_key"] = msgKey,
            ["payload"] = new { body = "from model surface", client_message_id = msgKey }
        }, cancellationToken: CancellationToken.None);
        Assert.Equal(modelMsgId, JsonDocument.Parse(Text(replayOnLegacy)).RootElement.GetProperty("data").GetProperty("message_id").GetGuid());
    }

    [Fact]
    public async Task Tool_help_adapts_to_surface_without_changing_schema()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await using var legacyClient = await CreateClientAsync(world.Lead, "/mcp");
        await using var modelClient = await CreateClientAsync(world.Lead, "/mcp/model");

        // Index on /mcp/model excludes removed control tools from cards and runtime, while legacy keeps all 26.
        var modelIndex = await modelClient.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = "index" });
        Assert.NotEqual(true, modelIndex.IsError);
        using (var doc = JsonDocument.Parse(Text(modelIndex)))
        {
            var topics = doc.RootElement.GetProperty("topics").EnumerateArray()
                .ToDictionary(item => item.GetProperty("topic").GetString()!, StringComparer.Ordinal);
            var cardsTools = topics["cards"].GetProperty("tools").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["interactions_create", "interactions_list", "interactions_get", "interactions_withdraw"], cardsTools);
            Assert.DoesNotContain("interactions_report_delivery", cardsTools);
            Assert.Empty(topics["runtime"].GetProperty("tools").EnumerateArray());
            var runtimeSummary = topics["runtime"].GetProperty("summary").GetString()!;
            Assert.Contains("not callable", runtimeSummary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("executed internally", runtimeSummary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("over Hub HTTP", runtimeSummary, StringComparison.OrdinalIgnoreCase);
        }

        // Querying cards or delivery alias on /mcp/model keeps callable card tools and avoids claiming modern HTTP execution.
        var modelCards = await modelClient.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = "interactions_report_delivery" });
        Assert.NotEqual(true, modelCards.IsError);
        using (var doc = JsonDocument.Parse(Text(modelCards)))
        {
            var tools = doc.RootElement.GetProperty("tools").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["interactions_create", "interactions_list", "interactions_get", "interactions_withdraw"], tools);
            var fields = doc.RootElement.GetProperty("fields").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.DoesNotContain(fields, f => f.StartsWith("interactions_report_delivery:", StringComparison.Ordinal));
            var rules = doc.RootElement.GetProperty("rules").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Contains(rules, r => r.Contains("interactions_report_delivery", StringComparison.Ordinal) &&
                                        r.Contains("not callable", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(rules, r => r.Contains("over Hub HTTP", StringComparison.OrdinalIgnoreCase) ||
                                             r.Contains("executed internally", StringComparison.OrdinalIgnoreCase));
        }

        // Querying runtime or removed tool alias on /mcp/model reports tools=[] and frames removed items as compatibility/receiver-internal controls.
        var modelRuntime = await modelClient.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = "inbox_read" });
        Assert.NotEqual(true, modelRuntime.IsError);
        using (var doc = JsonDocument.Parse(Text(modelRuntime)))
        {
            Assert.Empty(doc.RootElement.GetProperty("tools").EnumerateArray());
            var rules = doc.RootElement.GetProperty("rules").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Contains(rules, r => r.Contains("not callable", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(rules, r => r.Contains("over Hub HTTP", StringComparison.OrdinalIgnoreCase) ||
                                             r.Contains("executed internally", StringComparison.OrdinalIgnoreCase));
        }

        // Legacy /mcp keeps original cards and runtime help intact.
        var legacyRuntime = await legacyClient.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = "runtime" });
        using (var doc = JsonDocument.Parse(Text(legacyRuntime)))
        {
            Assert.Equal(8, doc.RootElement.GetProperty("tools").GetArrayLength());
        }
    }

    [Fact]
    public async Task Protocol_2026_07_28_requests_respect_surface_isolation()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var meta = new Dictionary<string, object>
        {
            ["io.modelcontextprotocol/protocolVersion"] = McpProtocolSupport.July2026,
            ["io.modelcontextprotocol/clientCapabilities"] = new { },
            ["io.modelcontextprotocol/clientInfo"] = new { name = "surface-test", version = "1.0" }
        };

        using var listLegacy = await Post2026Async(world.Lead.Client, "/mcp", "tools/list", null,
            new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { _meta = meta } });
        Assert.Equal(HttpStatusCode.OK, listLegacy.StatusCode);
        using (var doc = ParseSseJson(await listLegacy.Content.ReadAsStringAsync()))
        {
            Assert.Equal(26, doc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());
        }

        using var listModel = await Post2026Async(world.Lead.Client, "/mcp/model", "tools/list", null,
            new { jsonrpc = "2.0", id = 2, method = "tools/list", @params = new { _meta = meta } });
        Assert.Equal(HttpStatusCode.OK, listModel.StatusCode);
        using (var doc = ParseSseJson(await listModel.Content.ReadAsStringAsync()))
        {
            var names = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(t => t.GetProperty("name").GetString()!).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(ExpectedModelTools, names);
        }

        using var callRemoved = await Post2026Async(world.Lead.Client, "/mcp/model", "tools/call", "inbox_read",
            new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "inbox_read", arguments = new { project_id = world.Project.ProjectId }, _meta = meta }
            });
        Assert.Equal(HttpStatusCode.OK, callRemoved.StatusCode);
        using (var doc = ParseSseJson(await callRemoved.Content.ReadAsStringAsync()))
        {
            Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Contains("inbox_read", doc.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Concurrent_mixed_surface_requests_never_bleed_or_mutate_tools()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await using var legacyClient = await CreateClientAsync(world.Lead, "/mcp");
        await using var modelClient = await CreateClientAsync(world.Lead, "/mcp/model");

        var tasks = Enumerable.Range(0, 40).Select(async index =>
        {
            var useModel = (index & 1) == 0;
            var client = useModel ? modelClient : legacyClient;
            var tools = (await client.ListToolsAsync(cancellationToken: CancellationToken.None))
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            if (useModel)
            {
                Assert.Equal(ExpectedModelTools, tools);
                var help = await client.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = "cards" },
                    cancellationToken: CancellationToken.None);
                using var doc = JsonDocument.Parse(Text(help));
                Assert.Equal(4, doc.RootElement.GetProperty("tools").GetArrayLength());
            }
            else
            {
                Assert.Equal(26, tools.Length);
                var help = await client.CallToolAsync("tool_help", new Dictionary<string, object?> { ["topic"] = "cards" },
                    cancellationToken: CancellationToken.None);
                using var doc = JsonDocument.Parse(Text(help));
                Assert.Equal(5, doc.RootElement.GetProperty("tools").GetArrayLength());
            }
        });

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Model_surface_enforces_bearer_auth_revocation_host_origin_and_cross_project_isolation()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);

        // Missing bearer token -> 401
        using (var unauth = new HttpRequestMessage(HttpMethod.Post, "/mcp/model")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        })
        using (var resp = await fixture.Client.SendAsync(unauth))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Disallowed Host and Origin -> 403
        using (var badHost = new HttpRequestMessage(HttpMethod.Post, "/mcp/model")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        })
        {
            badHost.Headers.Host = "evil.example";
            badHost.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
            using var resp = await fixture.Client.SendAsync(badHost);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        using (var badOrigin = new HttpRequestMessage(HttpMethod.Post, "/mcp/model")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        })
        {
            badOrigin.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
            badOrigin.Headers.Add("Origin", "https://evil.example");
            using var resp = await fixture.Client.SendAsync(badOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // Cross-project read -> NOT_FOUND
        var other = await fixture.GetService<IAdminService>().CreateProjectAsync(
            world.Team.TeamId,
            new HarnessHub.Contracts.Admin.CreateProjectCommand { Name = "Other" },
            fixture.Options());
        await using (var client = await CreateClientAsync(world.Lead, "/mcp/model"))
        {
            var cross = await client.CallToolAsync("team_list_members",
                new Dictionary<string, object?> { ["project_id"] = other.Data.ProjectId });
            Assert.True(cross.IsError == true);
            using var err = JsonDocument.Parse(Text(cross));
            Assert.Equal("NOT_FOUND", err.RootElement.GetProperty("error").GetProperty("business_code").GetString());
        }

        // Revoked token -> 401 TOKEN_REVOKED
        await fixture.GetService<IAdminService>().RevokeAccessTokenAsync(world.Lead.AccessTokenId, fixture.Options());
        using (var revoked = new HttpRequestMessage(HttpMethod.Post, "/mcp/model")
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")
        })
        {
            revoked.Headers.Accept.ParseAdd("application/json");
            revoked.Headers.Accept.ParseAdd("text/event-stream");
            using var resp = await world.Lead.Client.SendAsync(revoked);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("TOKEN_REVOKED", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Kestrel_body_limit_and_list_cursor_behave_consistently_on_model_surface()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddHarnessHubServer(options => options.AppDataDirectory = fixture.DataDirectory);
        await using var app = builder.Build();
        app.MapHarnessHubEndpoints();
        await app.StartAsync();

        var address = new Uri(Assert.Single(app.Urls));

        // An oversized known-length request is rejected before the body is read. Give Kestrel enough
        // time to return 413 under cold-start load, and do not reuse its possibly closing connection
        // for the independent MCP discovery assertion below.
        using (var oversizedClient = new HttpClient(new SocketsHttpHandler
        {
            Expect100ContinueTimeout = TimeSpan.FromSeconds(30)
        }) { BaseAddress = address })
        using (var oversized = new HttpRequestMessage(HttpMethod.Post, "/mcp/model")
        {
            Content = new StringContent(
                "{\"payload\":{\"padding\":\"" + new string(' ', Domain.BusinessLimits.CommandBodyBytes + 1) + "\"}}",
                Encoding.UTF8,
                "application/json")
        })
        {
            oversizedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
            oversized.Headers.ExpectContinue = true;
            oversized.Headers.ConnectionClose = true;
            oversized.Headers.Accept.ParseAdd("application/json");
            oversized.Headers.Accept.ParseAdd("text/event-stream");
            using var resp = await oversizedClient.SendAsync(oversized);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("PAYLOAD_TOO_LARGE", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // Real StreamableHttp client over Kestrel returns complete 17 tools with no truncated cursor leak.
        using var client = NewBearerClient(address, world.Lead.Token);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp/model"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var mcpClient = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var tools = (await mcpClient.ListToolsAsync()).Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(ExpectedModelTools, tools);

        await app.StopAsync();
    }

    [Fact]
    public async Task Cached_model_primitives_resolve_caller_identity_and_scoped_services_per_request_across_connectors_and_projects()
    {
        var worldA = await fixture.CreateWorldAsync(includeReviewer: false, projectName: "AlphaProject");
        var worldB = await fixture.CreateWorldAsync(includeReviewer: false, projectName: "BetaProject");

        var alphaOne = await CreateParticipatingConnectorAsync(worldA.Team.TeamId, worldA.Project.ProjectId, worldA.Lead.Agent.Role, "Alpha-One");
        var alphaTwo = await CreateParticipatingConnectorAsync(worldA.Team.TeamId, worldA.Project.ProjectId, worldA.Developer.Agent.Role, "Alpha-Two");
        var betaOne = await CreateParticipatingConnectorAsync(worldB.Team.TeamId, worldB.Project.ProjectId, worldB.Lead.Agent.Role, "Beta-One");

        var msgA = (await fixture.SendCommandAsync<SendMessageResult>(
            worldA.Lead.Client,
            worldA.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand { Body = "alpha-only secret", ClientMessageId = Guid.NewGuid().ToString("N") })).Data.MessageId;
        var msgB = (await fixture.SendCommandAsync<SendMessageResult>(
            worldB.Lead.Client,
            worldB.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand { Body = "beta-only secret", ClientMessageId = Guid.NewGuid().ToString("N") })).Data.MessageId;

        // Fresh host with cold HarnessHubMcpSurfaceCatalog so request #1 builds and caches /mcp/model primitives.
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddHarnessHubServer(options => options.AppDataDirectory = fixture.DataDirectory);
        await using var app = builder.Build();
        app.MapHarnessHubEndpoints();
        await app.StartAsync();

        var baseUri = new Uri(Assert.Single(app.Urls));
        using var httpAlphaOne = NewBearerClient(baseUri, alphaOne.Token);
        using var httpAlphaTwo = NewBearerClient(baseUri, alphaTwo.Token);
        using var httpBetaOne = NewBearerClient(baseUri, betaOne.Token);
        await using var clientAlphaOne = await CreateClientAsync(httpAlphaOne, "/mcp/model");
        await using var clientAlphaTwo = await CreateClientAsync(httpAlphaTwo, "/mcp/model");
        await using var clientBetaOne = await CreateClientAsync(httpBetaOne, "/mcp/model");

        async Task AssertCallerIsolationAsync(
            McpClient client,
            (Guid AgentId, Guid ConnectorId, Guid MembershipId, string Token) identity,
            Guid ownProjectId,
            string ownProjectName,
            Guid ownMessageId,
            string ownMessageBody,
            Guid foreignProjectId,
            Guid foreignMessageId,
            Guid foreignMembershipId)
        {
            var projects = await client.CallToolAsync("projects_list", new Dictionary<string, object?>(), cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, projects.IsError);
            using (var doc = JsonDocument.Parse(Text(projects)))
            {
                var ids = doc.RootElement.GetProperty("projects").EnumerateArray()
                    .Select(p => (Id: p.GetProperty("project_id").GetGuid(), Name: p.GetProperty("name").GetString()))
                    .ToArray();
                var single = Assert.Single(ids);
                Assert.Equal(ownProjectId, single.Id);
                Assert.Equal(ownProjectName, single.Name);
                Assert.DoesNotContain(ids, p => p.Id == foreignProjectId);
            }

            var members = await client.CallToolAsync("team_list_members",
                new Dictionary<string, object?> { ["project_id"] = ownProjectId },
                cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, members.IsError);
            using (var doc = JsonDocument.Parse(Text(members)))
            {
                var entries = doc.RootElement.GetProperty("members").EnumerateArray().ToArray();
                Assert.Contains(entries, m =>
                    m.GetProperty("agent_id").GetGuid() == identity.AgentId &&
                    m.GetProperty("membership_id").GetGuid() == identity.MembershipId);
            }

            var context = await client.CallToolAsync("participation_context",
                new Dictionary<string, object?> { ["project_id"] = ownProjectId, ["membership_id"] = identity.MembershipId },
                cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, context.IsError);
            using (var doc = JsonDocument.Parse(Text(context)))
            {
                Assert.Equal(identity.AgentId, doc.RootElement.GetProperty("agent_id").GetGuid());
                Assert.Equal(identity.ConnectorId, doc.RootElement.GetProperty("connector_id").GetGuid());
                Assert.Equal(identity.MembershipId, doc.RootElement.GetProperty("membership_id").GetGuid());
            }

            // Calling with another connector's membership or foreign project fails rather than reusing the cache warmer's principal.
            var wrongMembership = await client.CallToolAsync("participation_context",
                new Dictionary<string, object?> { ["project_id"] = ownProjectId, ["membership_id"] = foreignMembershipId },
                cancellationToken: CancellationToken.None);
            Assert.True(wrongMembership.IsError == true);

            var msg = await client.CallToolAsync("messages_get",
                new Dictionary<string, object?> { ["project_id"] = ownProjectId, ["message_id"] = ownMessageId },
                cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, msg.IsError);
            using (var doc = JsonDocument.Parse(Text(msg)))
            {
                Assert.Equal(ownMessageBody, doc.RootElement.GetProperty("body").GetString());
            }

            var crossMembers = await client.CallToolAsync("team_list_members",
                new Dictionary<string, object?> { ["project_id"] = foreignProjectId },
                cancellationToken: CancellationToken.None);
            Assert.True(crossMembers.IsError == true);
            using (var doc = JsonDocument.Parse(Text(crossMembers)))
            {
                Assert.Equal("NOT_FOUND", doc.RootElement.GetProperty("error").GetProperty("business_code").GetString());
            }

            var crossMessage = await client.CallToolAsync("messages_get",
                new Dictionary<string, object?> { ["project_id"] = foreignProjectId, ["message_id"] = foreignMessageId },
                cancellationToken: CancellationToken.None);
            Assert.True(crossMessage.IsError == true);
            using (var doc = JsonDocument.Parse(Text(crossMessage)))
            {
                Assert.Equal("NOT_FOUND", doc.RootElement.GetProperty("error").GetProperty("business_code").GetString());
            }
        }

        // Warm cache explicitly as Alpha-One first, then alternate across Beta-One, Alpha-Two (same project, distinct connector), and Alpha-One.
        await AssertCallerIsolationAsync(clientAlphaOne, alphaOne, worldA.Project.ProjectId, worldA.Project.Name, msgA, "alpha-only secret", worldB.Project.ProjectId, msgB, alphaTwo.MembershipId);
        await AssertCallerIsolationAsync(clientBetaOne, betaOne, worldB.Project.ProjectId, worldB.Project.Name, msgB, "beta-only secret", worldA.Project.ProjectId, msgA, alphaOne.MembershipId);
        await AssertCallerIsolationAsync(clientAlphaTwo, alphaTwo, worldA.Project.ProjectId, worldA.Project.Name, msgA, "alpha-only secret", worldB.Project.ProjectId, msgB, alphaOne.MembershipId);
        await AssertCallerIsolationAsync(clientBetaOne, betaOne, worldB.Project.ProjectId, worldB.Project.Name, msgB, "beta-only secret", worldA.Project.ProjectId, msgA, alphaTwo.MembershipId);

        // Concurrent interleaved calls across all 3 connectors and 2 projects.
        var concurrentChecks = Enumerable.Range(0, 18).Select(i => (i % 3) switch
        {
            0 => AssertCallerIsolationAsync(clientAlphaOne, alphaOne, worldA.Project.ProjectId, worldA.Project.Name, msgA, "alpha-only secret", worldB.Project.ProjectId, msgB, alphaTwo.MembershipId),
            1 => AssertCallerIsolationAsync(clientBetaOne, betaOne, worldB.Project.ProjectId, worldB.Project.Name, msgB, "beta-only secret", worldA.Project.ProjectId, msgA, alphaOne.MembershipId),
            _ => AssertCallerIsolationAsync(clientAlphaTwo, alphaTwo, worldA.Project.ProjectId, worldA.Project.Name, msgA, "alpha-only secret", worldB.Project.ProjectId, msgB, alphaOne.MembershipId)
        });
        await Task.WhenAll(concurrentChecks);

        await app.StopAsync();
    }

    private async Task<(Guid AgentId, Guid ConnectorId, Guid MembershipId, string Token)> CreateParticipatingConnectorAsync(
        Guid teamId,
        Guid projectId,
        string? role,
        string namePrefix)
    {
        var admin = fixture.GetService<IAdminService>();
        var agent = (await admin.CreateAgentAsync(
            teamId,
            new HarnessHub.Contracts.Admin.CreateAgentCommand
            {
                Name = $"{namePrefix} {Guid.NewGuid().ToString("N")[..6]}",
                Role = role,
                Responsibilities = $"Scope check for {namePrefix}"
            },
            fixture.Options())).Data;
        var connector = (await admin.CreateConnectorAsync(
            agent.AgentId,
            new HarnessHub.Contracts.Admin.CreateConnectorCommand
            {
                EntryType = "http",
                Capabilities = ["http"],
                ProjectAllowlist = [],
                HarnessName = "codex",
                HarnessVersion = "1.0"
            },
            fixture.Options())).Data;
        var token = (await admin.IssueAccessTokenAsync(
            connector.ConnectorId,
            new HarnessHub.Contracts.Admin.IssueAccessTokenCommand(),
            fixture.Options())).Data.Token!;
        var invited = await admin.InviteProjectMembersAsync(
            projectId,
            new HarnessHub.Contracts.Admin.InviteProjectMembersCommand
            {
                Members = [new HarnessHub.Contracts.Admin.InviteMemberSelection { AgentId = agent.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());
        var membershipId = invited.Data.Members.Single(item => item.AgentId == agent.AgentId).MembershipId;
        return (agent.AgentId, connector.ConnectorId, membershipId, token);
    }

    private static HttpClient NewBearerClient(Uri baseAddress, string token)
    {
        var client = new HttpClient { BaseAddress = baseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<McpClient> CreateClientAsync(Member member, string path) =>
        CreateClientAsync(member.Client, path);

    private static Task<McpClient> CreateClientAsync(HttpClient httpClient, string path)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(httpClient.BaseAddress ?? new Uri("http://localhost"), path),
            TransportMode = HttpTransportMode.StreamableHttp
        }, httpClient, NullLoggerFactory.Instance, ownsHttpClient: false);
        return McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
    }

    private static HttpRequestMessage DesktopRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, DesktopProtocol.Path + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        return request;
    }

    private static async Task<HttpResponseMessage> Post2026Async(
        HttpClient client,
        string path,
        string mcpMethod,
        string? mcpName,
        object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("Mcp-Protocol-Version", McpProtocolSupport.July2026);
        request.Headers.Add("Mcp-Method", mcpMethod);
        if (mcpName is not null)
        {
            request.Headers.Add("Mcp-Name", mcpName);
        }

        return await client.SendAsync(request);
    }

    private static JsonDocument ParseSseJson(string body)
    {
        var dataLine = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
        var payload = dataLine is not null ? dataLine["data:".Length..].Trim() : body.Trim();
        return JsonDocument.Parse(payload);
    }

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;
}
