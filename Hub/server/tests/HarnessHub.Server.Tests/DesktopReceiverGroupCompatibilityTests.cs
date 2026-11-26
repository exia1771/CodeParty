using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class DesktopReceiverGroupCompatibilityTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Desktop_opt_in_covers_probe_projects_connectors_members_and_branch_sessions()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var lead = world.Lead.Client;
        using var developer = world.Developer.Client;
        using var presence = await fixture.GetJsonAsync(lead, "/api/v1/projects");
        using var desktop = fixture.App.GetTestClient();
        await using var remote = RemoteFactory(desktop);
        var admin = remote.Create<IAdminService>();
        var queries = remote.Create<IQueryService>();
        var project = (await admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
        {
            Name = "Desktop compatibility fixture", LockReceivers = true,
            Members = [new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId }]
        }, fixture.Options())).Data;
        Assert.True(project.ReceiversLocked);
        await SeedReceiverDataAsync(project, world.Lead);

        Assert.True((await remote.ProbeAsync()).Meta.Entries.ReceiverEndpointProfiles);
        var projects = await queries.GetProjectsAsync();
        Assert.True(Assert.Single(projects.Projects, item => item.ProjectId == project.ProjectId).ReceiversLocked);
        var receiver = Assert.Single((await admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors,
            item => item.ConnectorId == world.Lead.Connector.ConnectorId);
        Assert.Equal("/synthetic/checkout", receiver.ReceiverDefaultWorkspace);
        Assert.NotNull(Assert.Single((await queries.GetMembersAsync(project.ProjectId)).Members).HistoricalRuntime);
        Assert.NotNull(Assert.Single((await admin.GetBranchSessionsAsync(project.ProjectId)).Items).HistoricalRuntime);

        using var probe = DesktopRequest(HttpMethod.Get, "/connection");
        var legacyProbe = await ReadAsync(desktop, probe);
        Assert.False(legacyProbe.GetProperty("meta").GetProperty("entries").TryGetProperty("receiver_endpoint_profiles", out _));
        using var meta = RpcRequest("meta", nameof(IMetaQuery.GetMeta));
        Assert.False((await ReadAsync(desktop, meta)).GetProperty("entries").TryGetProperty("receiver_endpoint_profiles", out _));
        using var list = RpcRequest("queries", nameof(IQueryService.GetProjectsAsync), false);
        var legacyProject = Assert.Single((await ReadAsync(desktop, list)).GetProperty("projects").EnumerateArray(),
            item => item.GetProperty("project_id").GetGuid() == project.ProjectId);
        Assert.False(legacyProject.TryGetProperty("receivers_locked", out _));

        using var update = RpcRequest("admin", nameof(IAdminService.UpdateProjectAsync), project.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = project.Version, Name = "Renamed by legacy desktop" }, fixture.Options());
        var updateResult = (await ReadAsync(desktop, update)).GetProperty("data");
        Assert.Equal("Renamed by legacy desktop", updateResult.GetProperty("name").GetString());
        Assert.False(updateResult.TryGetProperty("receivers_locked", out _));

        using var connectors = RpcRequest("admin", nameof(IAdminService.GetTeamConnectorsAsync), world.Team.TeamId);
        var legacyReceiver = Assert.Single((await ReadAsync(desktop, connectors)).GetProperty("connectors").EnumerateArray(),
            item => item.GetProperty("connector_id").GetGuid() == world.Lead.Connector.ConnectorId);
        Assert.Equal("Synthetic receiver", legacyReceiver.GetProperty("display_name").GetString());
        foreach (var field in new[] { "receiver_pending", "can_invite", "receiver_default_workspace", "receiver_path_kind",
                     "receiver_browse_roots", "receiver_device_fingerprint" })
            Assert.False(legacyReceiver.TryGetProperty(field, out _));
        using var members = RpcRequest("queries", nameof(IQueryService.GetMembersAsync), project.ProjectId);
        Assert.False(Assert.Single((await ReadAsync(desktop, members)).GetProperty("members").EnumerateArray())
            .TryGetProperty("historical_runtime", out _));
        using var sessions = RpcRequest("admin", nameof(IAdminService.GetBranchSessionsAsync), project.ProjectId);
        Assert.False(Assert.Single((await ReadAsync(desktop, sessions)).GetProperty("items").EnumerateArray())
            .TryGetProperty("historical_runtime", out _));
    }

    [Fact]
    public async Task Old_desktop_message_shapes_omit_provenance_even_inside_receipts()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var lead = world.Lead.Client;
        using var developer = world.Developer.Client;
        using var desktop = fixture.App.GetTestClient();
        await using var remote = RemoteFactory(desktop);
        var projectId = world.Project.ProjectId;
        var send = new SendMessageCommand { Body = "Synthetic message", ClientMessageId = Guid.NewGuid().ToString("N") };
        var messageId = (await fixture.SendCommandAsync<SendMessageResult>(lead, projectId, CommandOperations.MessagesSend, send)).Data.MessageId;
        var current = await remote.Create<IQueryService>().GetMessageAsync(projectId, messageId);
        Assert.Equal(world.Lead.Connector.HarnessName, current.AuthorConnectorName);
        Assert.Equal(send.ClientMessageId, current.ClientMessageId);

        using var plain = RpcRequest("queries", nameof(IQueryService.GetMessageAsync), projectId, messageId);
        Assert.False((await ReadAsync(desktop, plain)).TryGetProperty("author_connector_name", out _));
        using var receipt = RpcRequest("queries", nameof(IQueryService.GetMessagesAsync), projectId, null, null);
        receipt.Headers.Add(DesktopMessageReceipts.Header, DesktopMessageReceipts.Version);
        var envelope = await ReadAsync(desktop, receipt);
        Assert.Equal(DesktopMessageReceipts.Version, envelope.GetProperty(DesktopMessageReceipts.VersionProperty).GetString());
        Assert.Equal(send.ClientMessageId, envelope.GetProperty("client_message_ids").GetProperty(messageId.ToString()).GetString());
        Assert.False(Assert.Single(envelope.GetProperty("data").GetProperty("items").EnumerateArray())
            .TryGetProperty("author_connector_name", out _));

        using var connector = await fixture.GetJsonAsync(lead, $"/api/v1/projects/{projectId}/messages/{messageId}");
        Assert.Equal(world.Lead.Connector.HarnessName,
            connector.RootElement.GetProperty("data").GetProperty("author_connector_name").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Desktop_response_negotiation_keeps_request_arguments_strict(bool optIn)
    {
        using var request = RpcRequest("admin", nameof(IAdminService.CreateTeamAsync),
            new { Name = "Rejected team", Unrecognized = true }, fixture.Options());
        if (optIn) request.Headers.Add(DesktopProtocol.ReceiverGroupWorkflowsHeader, DesktopProtocol.Version);
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(BusinessErrorCodes.ValidationError, body.GetProperty("error").GetProperty("code").GetString());
    }

    private async Task SeedReceiverDataAsync(ProjectView project, Member friend)
    {
        await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var connectorId = friend.Connector.ConnectorId;
        var endpoint = ReceiverEndpoint.Create(connectorId);
        endpoint.Register(Guid.NewGuid(), Guid.NewGuid(), "Synthetic receiver", "/synthetic/checkout", "posix", null, ["/synthetic"]);
        write.Add(endpoint);
        var route = write.Query<ProjectMember>().Single(item => item.ProjectId == project.ProjectId && item.AgentId == friend.Agent.AgentId);
        var sessionKey = route.SessionRequestId?.ToString("N") ?? "legacy-" + route.ReceiverRoutingRevision.ToString(CultureInfo.InvariantCulture);
        var now = fixture.Clock.UtcNow;
        write.Add(ReceiverRuntimeSnapshot.Create(project.ProjectId, route.MembershipId, project.ActiveBranchId!.Value,
            connectorId, route.SessionGeneration, sessionKey, now, JsonSerializer.Serialize(new ReceiverRuntime { ObservedAt = now }, HarnessJson.Options)));
        await write.SaveChangesAsync(CancellationToken.None);
        await write.CommitAsync(CancellationToken.None);
    }

    private static RemoteServiceFactory RemoteFactory(HttpClient desktop) =>
        new(new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, desktop);

    private static HttpRequestMessage DesktopRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, DesktopProtocol.Path + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        return request;
    }

    private static HttpRequestMessage RpcRequest(string service, string methodName, params object?[] arguments)
    {
        var request = DesktopRequest(HttpMethod.Post, "/rpc/" + service);
        request.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(DesktopProtocol.Services[service].GetMethod(methodName)!),
            Arguments = arguments.Select(argument => JsonSerializer.SerializeToElement(argument, HarnessJson.Options)).ToArray()
        }, options: HarnessJson.Options);
        return request;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, HttpRequestMessage request)
    {
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
