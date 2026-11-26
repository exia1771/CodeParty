using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class AuthAndTransportTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public AuthAndTransportTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Requests_without_a_bearer_token_are_rejected()
    {
        using var response = await fixture.Client.GetAsync("/api/v1/projects");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("UNAUTHENTICATED", await ReadErrorCode(response));
    }

    [Fact]
    public async Task Revoked_token_cannot_read_write_or_replay_an_idempotent_command()
    {
        var world = await fixture.CreateWorldAsync();
        var key = Guid.NewGuid().ToString("N");
        var task = await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            "Task",
            "Description");

        var admin = fixture.GetService<IAdminService>();
        await admin.RevokeConnectorAsync(world.Lead.Connector.ConnectorId, fixture.Options());

        using var read = await world.Lead.Client.GetAsync($"/api/v1/projects/{world.Project.ProjectId}/messages");
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        Assert.Equal("TOKEN_REVOKED", await ReadErrorCode(read));

        var claim = new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 };
        var envelope = new CommandEnvelope
        {
            ContractVersion = "1.0",
            Operation = CommandOperations.TasksClaim,
            Payload = JsonSerializer.SerializeToElement(claim, HarnessJson.Options)
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/projects/{world.Project.ProjectId}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(envelope, HarnessJson.Options),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("Idempotency-Key", key);

        using var write = await world.Lead.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, write.StatusCode);
        Assert.Equal("TOKEN_REVOKED", await ReadErrorCode(write));
    }

    [Fact]
    public async Task Revoked_access_token_cannot_read_business_data()
    {
        var world = await fixture.CreateWorldAsync();
        var admin = fixture.GetService<IAdminService>();
        await admin.RevokeAccessTokenAsync(world.Lead.AccessTokenId, fixture.Options());

        using var response = await world.Lead.Client.GetAsync($"/api/v1/projects/{world.Project.ProjectId}/messages");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("TOKEN_REVOKED", await ReadErrorCode(response));
    }

    [Fact]
    public async Task Issued_token_plaintext_is_returned_only_once_and_is_not_replayed()
    {
        var admin = fixture.GetService<IAdminService>();
        var team = await admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Token Team " + Guid.NewGuid().ToString("N")[..6] },
            fixture.Options());
        var project = await admin.CreateProjectAsync(
            team.Data.TeamId,
            new CreateProjectCommand { Name = "Token Project" },
            fixture.Options());
        await fixture.EnsureRoleAsync(team.Data.TeamId, "lead");
        var agent = await admin.CreateAgentAsync(
            team.Data.TeamId,
            new CreateAgentCommand { Name = "Token Agent", Role = "lead", Responsibilities = "test" },
            fixture.Options());
        var connector = await admin.CreateConnectorAsync(
            agent.Data.AgentId,
            new CreateConnectorCommand
            {
                EntryType = "http",
                ProjectAllowlist = new[] { project.Data.ProjectId }
            },
            fixture.Options());

        var key = Guid.NewGuid().ToString("N");
        var first = await admin.IssueAccessTokenAsync(
            connector.Data.ConnectorId,
            new IssueAccessTokenCommand(),
            new CommandOptions { IdempotencyKey = key });
        var second = await admin.IssueAccessTokenAsync(
            connector.Data.ConnectorId,
            new IssueAccessTokenCommand(),
            new CommandOptions { IdempotencyKey = key });

        Assert.False(string.IsNullOrWhiteSpace(first.Data.Token));
        Assert.Null(second.Data.Token);
        Assert.Equal(first.Data.AccessTokenId, second.Data.AccessTokenId);
    }

    [Fact]
    public async Task Disallowed_host_and_browser_origin_are_rejected()
    {
        var world = await fixture.CreateWorldAsync();

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/projects/{world.Project.ProjectId}/messages");
        request.Headers.Host = "evil.example";
        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", world.Lead.Token);
        using var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("FORBIDDEN", await ReadErrorCode(response));

        using var originRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/projects/{world.Project.ProjectId}/messages");
        originRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", world.Lead.Token);
        originRequest.Headers.Add("Origin", "https://evil.example");
        using var originResponse = await fixture.Client.SendAsync(originRequest);

        Assert.Equal(HttpStatusCode.Forbidden, originResponse.StatusCode);
        Assert.Equal("FORBIDDEN", await ReadErrorCode(originResponse));
    }

    [Fact]
    public async Task Health_and_meta_advertise_only_implemented_entries()
    {
        using var ready = await fixture.Client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        using var live = await fixture.Client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        using var meta = await fixture.Client.GetAsync("/api/v1/meta");
        Assert.Equal(HttpStatusCode.OK, meta.StatusCode);
        using var document = JsonDocument.Parse(await meta.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("entries").GetProperty("http").GetBoolean());
        Assert.True(data.GetProperty("entries").GetProperty("mcp").GetBoolean());
        Assert.False(data.GetProperty("entries").GetProperty("a2a").GetBoolean());
        Assert.Contains(
            data.GetProperty("protocol_support").EnumerateArray(),
            item => item.GetString() == "mcp/2025-11-25");
        Assert.True(data.GetProperty("entries").GetProperty("event_stream").GetBoolean());
        // acp-participation §16: attachments are served, with their limits.
        Assert.True(data.GetProperty("entries").GetProperty("message_attachments").GetBoolean());
        var limits = data.GetProperty("limits");
        Assert.Equal(10 * 1024 * 1024, limits.GetProperty("attachment_bytes").GetInt32());
        Assert.Equal(10 * 1024 * 1024, limits.GetProperty("inline_attachment_bytes").GetInt32());
        Assert.Equal(64 * 1024 * 1024, limits.GetProperty("command_body_bytes").GetInt32());
        Assert.Equal(12, limits.GetProperty("attachments_per_message").GetInt32());
    }

    [Fact]
    public async Task Cross_project_reads_and_commands_return_not_found()
    {
        var world = await fixture.CreateWorldAsync();
        var admin = fixture.GetService<IAdminService>();
        var other = await admin.CreateProjectAsync(
            world.Team.TeamId,
            new CreateProjectCommand { Name = "Other" },
            fixture.Options());

        using var read = await world.Lead.Client.GetAsync($"/api/v1/projects/{other.Data.ProjectId}/messages");
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal("NOT_FOUND", await ReadErrorCode(read));

        using var command = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            other.Data.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand { Body = "hi", ClientMessageId = "m-1" },
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.NotFound, command.StatusCode);
        Assert.Equal("NOT_FOUND", await ReadErrorCode(command));
    }

    [Fact]
    public async Task External_payload_cannot_forge_an_actor_or_an_admin_operation()
    {
        var world = await fixture.CreateWorldAsync();

        var forged = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>
            {
                ["body"] = "hello",
                ["client_message_id"] = "m-forged",
                ["actor_id"] = world.Reviewer!.Agent.AgentId,
                ["role"] = "lead"
            },
            HarnessJson.Options);

        using var forgedResponse = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            forged);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, forgedResponse.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(forgedResponse));

        var adminPayload = JsonSerializer.SerializeToElement(
            new CreateAgentCommand
            {
                Name = "Injected",
                Role = "lead",
                Responsibilities = "none"
            },
            HarnessJson.Options);

        using var adminResponse = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            "admin.agents.create",
            adminPayload);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, adminResponse.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(adminResponse));
    }

    [Fact]
    public async Task Unsupported_contract_version_is_rejected()
    {
        var world = await fixture.CreateWorldAsync();
        var payload = JsonSerializer.SerializeToElement(
            new SendMessageCommand { Body = "hello", ClientMessageId = "m-1" },
            HarnessJson.Options);

        using var response = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            payload,
            contractVersion: "2.0");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("UNSUPPORTED_CONTRACT_VERSION", await ReadErrorCode(response));
    }

    [Fact]
    public async Task Missing_idempotency_key_is_rejected()
    {
        var world = await fixture.CreateWorldAsync();
        var envelope = new CommandEnvelope
        {
            ContractVersion = "1.0",
            Operation = CommandOperations.MessagesSend,
            Payload = JsonSerializer.SerializeToElement(
                new SendMessageCommand { Body = "hello", ClientMessageId = "m-1" },
                HarnessJson.Options)
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/projects/{world.Project.ProjectId}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(envelope, HarnessJson.Options),
                System.Text.Encoding.UTF8,
                "application/json")
        };

        using var response = await world.Lead.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(response));
    }

    [Fact]
    public async Task Authenticated_requests_refresh_the_connector_last_seen_time_at_most_once_a_minute()
    {
        var world = await fixture.CreateWorldAsync();
        Assert.Null(await LeadLastSeenAsync(world));

        var before = fixture.Clock.UtcNow;
        using (var first = await world.Lead.Client.GetAsync("/api/v1/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        var firstSeen = await LeadLastSeenAsync(world);
        Assert.NotNull(firstSeen);
        Assert.InRange(firstSeen!.Value, before, fixture.Clock.UtcNow);

        using (var second = await world.Lead.Client.GetAsync("/api/v1/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        Assert.Equal(firstSeen, await LeadLastSeenAsync(world));

        try
        {
            fixture.Clock.Offset += TimeSpan.FromSeconds(61);
            using (var later = await world.Lead.Client.GetAsync("/api/v1/projects"))
            {
                Assert.Equal(HttpStatusCode.OK, later.StatusCode);
            }

            var laterSeen = await LeadLastSeenAsync(world);
            Assert.NotNull(laterSeen);
            Assert.True(laterSeen!.Value - firstSeen.Value >= TimeSpan.FromSeconds(60));
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
        }
    }

    private async Task<DateTimeOffset?> LeadLastSeenAsync(World world)
    {
        var connectors = await fixture.GetService<IAdminService>()
            .GetTeamConnectorsAsync(world.Team.TeamId);
        return connectors.Connectors.Single(item => item.ConnectorId == world.Lead.Connector.ConnectorId).LastSeenAt;
    }

    private static async Task<string> ReadErrorCode(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
