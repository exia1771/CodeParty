using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class McpTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public McpTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Mcp_direct_chat_accepts_multimegabyte_images_and_replays_without_a_folder()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = (await fixture.GetService<IAdminService>().OpenDirectConversationAsync(
            world.Lead.Agent.AgentId,
            new HarnessHub.Contracts.Admin.OpenDirectConversationCommand { ConnectorId = world.Lead.Connector.ConnectorId },
            fixture.Options())).Data;
        var member = Assert.Single((await fixture.GetService<IQueryService>().GetMembersAsync(direct.ProjectId)).Members);
        await using var client = await CreateClientAsync(world);
        var key = Guid.NewGuid().ToString("N");
        var png = MessageAttachmentTests.TinyPng(1024, 900, noise: true);
        var arguments = new Dictionary<string, object?>
        {
            ["project_id"] = direct.ProjectId,
            ["idempotency_key"] = key,
            ["payload"] = new Dictionary<string, object?>
            {
                ["membership_id"] = member.MembershipId,
                ["client_message_id"] = key,
                ["body"] = "",
                ["attachments"] = new[] { new { data_base64 = Convert.ToBase64String(png), name = "generated.png" } }
            }
        };
        var sent = await client.CallToolAsync("messages_send", arguments, cancellationToken: CancellationToken.None);
        Assert.NotEqual(true, sent.IsError);
        var first = Parse<CommandResult<SendMessageResult>>(sent);
        var replay = await client.CallToolAsync("messages_send", arguments, cancellationToken: CancellationToken.None);
        Assert.NotEqual(true, replay.IsError);
        Assert.Equal(first.Data.MessageId, Parse<CommandResult<SendMessageResult>>(replay).Data.MessageId);
        using var lookup = await fixture.GetJsonAsync(world.Lead.Client,
            $"/api/v1/projects/{direct.ProjectId}/messages/{first.Data.MessageId}");
        Assert.Equal(png.Length, lookup.RootElement.GetProperty("data").GetProperty("attachments")[0].GetProperty("byte_size").GetInt32());
    }

    [Fact]
    public async Task Friend_clone_tool_uses_the_caller_membership_and_branch()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = (await fixture.GetService<IQueryService>().GetMembersAsync(world.Project.ProjectId)).Members;
        var caller = members.Single(member => member.AgentId == world.Lead.Agent.AgentId);
        var source = members.Single(member => member.AgentId == world.Developer.Agent.AgentId);
        await using var client = await CreateClientAsync(world);
        var key = Guid.NewGuid().ToString("N");
        var result = await client.CallToolAsync("friends_clone", new Dictionary<string, object?>
        {
            ["project_id"] = world.Project.ProjectId,
            ["idempotency_key"] = key,
            ["payload"] = new Dictionary<string, object?>
            {
                ["source_membership_id"] = source.MembershipId,
                ["branch_id"] = world.Project.ActiveBranchId,
                ["expected_branch_revision"] = world.Project.BranchRevision,
                ["membership_id"] = caller.MembershipId,
                ["name"] = "MCP clone"
            }
        }, cancellationToken: CancellationToken.None);
        Assert.NotEqual(true, result.IsError);
        var clone = Parse<CommandResult<FriendCloneResult>>(result).Data;
        var branch = await fixture.GetService<IQueryService>().GetBranchMembersAsync(world.Project.ProjectId, world.Project.ActiveBranchId!.Value);
        Assert.Contains(branch.Members, member => member.AgentId == clone.AgentId && member.ScopeBranchId == world.Project.ActiveBranchId);
    }

    [Fact]
    public async Task Mcp_endpoint_requires_a_bearer_token()
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await fixture.Client.PostAsync("/mcp", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Mcp_lists_the_fixed_tool_surface_without_control_actions()
    {
        var world = await fixture.CreateWorldAsync();
        await using var client = await CreateClientAsync(world);

        var tools = await client.ListToolsAsync();
        var names = tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "projects_list", "participation_context", "participation_receipt",
            "team_list_members", "inbox_read", "messages_get", "attachments_get", "messages_branch_context", "messages_send",
            "runs_started", "runs_finish", "spans_create", "telemetry_report", "inbox_ack",
            "connections_heartbeat", "interactions_create", "interactions_list", "interactions_get",
            "interactions_withdraw", "interactions_report_delivery", "session_tasks_set", "friends_clone_preview", "friends_clone",
            "decision_route", "decision_evaluate", "tool_help"
        };

        Assert.Equal(expected.OrderBy(name => name), names.OrderBy(name => name));
        Assert.DoesNotContain("runs_mark_unknown", names);
        Assert.DoesNotContain("resources_release", names);
        Assert.DoesNotContain("interactions_respond", names);
        Assert.DoesNotContain("proposals_decide", names);
        Assert.DoesNotContain("executions_decide", names);
        Assert.DoesNotContain("admin.agents.create", names);
    }

    [Fact]
    public async Task Mcp_command_and_http_query_use_the_same_application_service()
    {
        var world = await fixture.CreateWorldAsync();
        await using var client = await CreateClientAsync(world);
        var key = Guid.NewGuid().ToString("N");
        var arguments = new Dictionary<string, object?>
        {
            ["project_id"] = world.Project.ProjectId,
            ["idempotency_key"] = key,
            ["payload"] = new { body = "synthetic MCP message", client_message_id = key }
        };
        var sent = await client.CallToolAsync("messages_send", arguments);
        Assert.NotEqual(true, sent.IsError);
        var created = Parse<CommandResult<SendMessageResult>>(sent);
        var replay = await client.CallToolAsync("messages_send", arguments);
        Assert.Equal(created.CommandId, Parse<CommandResult<SendMessageResult>>(replay).CommandId);
        using var detail = await fixture.GetJsonAsync(world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/messages/{created.Data.MessageId}");
        Assert.Equal("synthetic MCP message", detail.RootElement.GetProperty("data").GetProperty("body").GetString());
        var queried = await client.CallToolAsync("messages_get", new Dictionary<string, object?>
        { ["project_id"] = world.Project.ProjectId, ["message_id"] = created.Data.MessageId });
        Assert.NotEqual(true, queried.IsError);
        using var queryJson = JsonDocument.Parse(Text(queried));
        Assert.Equal(created.Data.MessageId, queryJson.RootElement.GetProperty("message_id").GetGuid());
    }

    [Fact]
    public async Task Mcp_payload_sent_as_a_json_string_is_read_as_the_object()
    {
        var world = await fixture.CreateWorldAsync();
        await using var client = await CreateClientAsync(world);
        var key = Guid.NewGuid().ToString("N");
        var sent = await client.CallToolAsync("messages_send", new Dictionary<string, object?>
        {
            ["project_id"] = world.Project.ProjectId, ["idempotency_key"] = key,
            ["payload"] = JsonSerializer.Serialize(new { body = "synthetic encoded message", client_message_id = key })
        });
        Assert.NotEqual(true, sent.IsError);
        Assert.NotEqual(Guid.Empty, Parse<CommandResult<SendMessageResult>>(sent).Data.MessageId);
        var notObject = await client.CallToolAsync("messages_send", new Dictionary<string, object?>
        {
            ["project_id"] = world.Project.ProjectId, ["idempotency_key"] = Guid.NewGuid().ToString("N"), ["payload"] = "[1, 2]"
        });
        Assert.True(notObject.IsError == true);
        var send = (await client.ListToolsAsync()).Single(tool => tool.Name == "messages_send");
        var payloadSchema = send.JsonSchema.GetProperty("properties").GetProperty("payload");
        Assert.Contains("body", payloadSchema.GetProperty("description").GetString());
        Assert.Contains("attachments", payloadSchema.GetProperty("description").GetString());
        Assert.Contains("data_base64", payloadSchema.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Mcp_business_errors_carry_the_business_code()
    {
        var world = await fixture.CreateWorldAsync();
        await using var client = await CreateClientAsync(world);
        var result = await client.CallToolAsync("messages_get", new Dictionary<string, object?>
        { ["project_id"] = world.Project.ProjectId, ["message_id"] = Guid.NewGuid() });
        Assert.True(result.IsError == true);
        using var error = JsonDocument.Parse(Text(result));
        Assert.Equal("NOT_FOUND", error.RootElement.GetProperty("error").GetProperty("business_code").GetString());
    }

    [Fact]
    public async Task Mcp_requests_refresh_the_connector_last_seen_time()
    {
        var world = await fixture.CreateWorldAsync();
        await using var client = await CreateClientAsync(world);

        _ = await client.ListToolsAsync();

        var connectors = await fixture.GetService<HarnessHub.Contracts.IAdminService>()
            .GetTeamConnectorsAsync(world.Team.TeamId);
        var lead = connectors.Connectors.Single(item => item.ConnectorId == world.Lead.Connector.ConnectorId);
        Assert.NotNull(lead.LastSeenAt);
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

    private static T Parse<T>(CallToolResult result)
    {
        return JsonSerializer.Deserialize<T>(Text(result), HarnessJson.Options)
            ?? throw new InvalidOperationException("The MCP result was empty.");
    }

    private static string Text(CallToolResult result)
    {
        return result.Content.OfType<TextContentBlock>().First().Text;
    }
}
