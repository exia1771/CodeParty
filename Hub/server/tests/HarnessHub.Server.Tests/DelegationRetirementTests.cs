using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class DelegationRetirementTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Http_rejects_all_legacy_delegation_commands_without_creating_state()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var operations = new[] { "proposals.create", "proposals.revise", "proposals.withdraw", "proposals.decide",
            "executions.request", "executions.withdraw", "executions.decide", "tasks.create", "tasks.claim",
            "tasks.delegate", "tasks.wait", "tasks.answer", "tasks.adopt_result", "tasks.complete", "tasks.cancel",
            "tasks.retry", "tasks.finalize", "handoffs.propose", "handoffs.resolve", "artifacts.submit", "reviews.request", "reviews.submit" };
        foreach (var operation in operations)
        {
            using var response = await fixture.PostCommandRawAsync(world.Lead.Client, world.Project.ProjectId,
                operation, JsonSerializer.SerializeToElement(new { }, HarnessJson.Options));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, json.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        using var acceptance = await fixture.PostCommandRawAsync(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(new { kind = "task_acceptance", title = "synthetic retired card", native_ref = "synthetic", expires_in_seconds = 60 }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, acceptance.StatusCode);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Empty(read.QueryNoTracking<TaskProposal>().Where(row => row.ProjectId == world.Project.ProjectId));
        Assert.Empty(read.QueryNoTracking<TaskItem>().Where(row => row.ProjectId == world.Project.ProjectId));
        Assert.Empty(read.QueryNoTracking<Interaction>().Where(row => row.ProjectId == world.Project.ProjectId));
        using var meta = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/meta");
        Assert.False(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("task_conversations").GetBoolean());
        Assert.False(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("task_acceptance_cards").GetBoolean());
        Assert.True(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("delegation_retired").GetBoolean());
    }

    [Fact]
    public async Task Mcp_only_advertises_chat_and_runtime_and_rejects_acceptance_cards()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            world.Lead.Client, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var tools = await client.ListToolsAsync();
        Assert.DoesNotContain(tools, tool => new[] { "proposals_", "executions_", "tasks_", "handoffs_", "artifacts_", "reviews_" }
            .Any(prefix => tool.Name.StartsWith(prefix, StringComparison.Ordinal)));
        Assert.Contains(tools, tool => tool.Name == "messages_send");
        Assert.Contains(tools, tool => tool.Name == "interactions_create");
        Assert.Contains(tools, tool => tool.Name == "runs_started");
        Assert.Contains(tools, tool => tool.Name == "telemetry_report");
        var result = await client.CallToolAsync("interactions_create", new Dictionary<string, object?>
        {
            ["project_id"] = world.Project.ProjectId, ["idempotency_key"] = Guid.NewGuid().ToString("N"),
            ["payload"] = new { kind = "task_acceptance", title = "synthetic retired card", native_ref = "synthetic", expires_in_seconds = 60 }
        });
        Assert.True(result.IsError);
        using var error = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, error.RootElement.GetProperty("error").GetProperty("business_code").GetString());
    }
}
