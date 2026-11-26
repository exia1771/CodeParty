using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverLifetimeCostTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-costs/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task No_route_identity_sync_requires_a_live_lease_and_advertises_capability()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        using (var noLease = await Send(receiver)) Assert.Equal(HttpStatusCode.Conflict, noLease.StatusCode);
        await Renew(receiver);
        var result = await Accept(receiver);
        Assert.Equal(receiver.ConnectorId, result.ConnectorId);
        Assert.Empty(result.Accepted);
        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        Assert.True(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_lifetime_costs").GetBoolean());
        var total = await Total(receiver);
        Assert.Equal("unknown", total.Estimate.Quality);
        Assert.Empty(total.Estimate.Amounts);
    }

    [Fact]
    public async Task Snapshots_are_deduplicated_canonical_monotonic_and_atomic()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await Renew(receiver);
        await Accept(receiver, Scope('a', 1, "0.0100"));
        await Accept(receiver, Scope('a', 1, "0.01"));
        Assert.Equal("0.01", (await Total(receiver)).Estimate.Amounts.Single().Amount);
        using (var conflict = await Send(receiver, Scope('a', 1, "0.02"))) Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await Accept(receiver, Scope('a', 2, "0.03"));
        var old = await Accept(receiver, Scope('a', 1, "0.01"));
        Assert.Equal(2, old.Accepted.Single().Revision);
        using (var reduced = await Send(receiver, Scope('a', 3, "0.02"))) Assert.Equal(HttpStatusCode.Conflict, reduced.StatusCode);
        using (var atomic = await Send(receiver, Scope('b', 1, "1"), Scope('a', 3, "0.02"))) Assert.Equal(HttpStatusCode.Conflict, atomic.StatusCode);
        Assert.Equal("0.03", (await Total(receiver)).Estimate.Amounts.Single().Amount);
        await Accept(receiver, Scope('a', 3, "0.03") with { Estimate = Estimate("0.03") with { Completeness = "partial" } });
        using (var erasedGap = await Send(receiver, Scope('a', 4, "0.04"))) Assert.Equal(HttpStatusCode.Conflict, erasedGap.StatusCode);
        using (var erasedCurrency = await Send(receiver, Scope('a', 4, "0.04", "CNY"))) Assert.Equal(HttpStatusCode.Conflict, erasedCurrency.StatusCode);
    }

    [Fact]
    public async Task All_scopes_and_connectors_sum_exactly_by_currency_and_survive_revocation()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        var second = await AddConnector(receiver.TeamId, receiver.AgentId);
        using var secondClient = second.Client;
        await Renew(receiver);
        await Renew(second);
        await Accept(receiver, Scope('a', 1, "999999999999999999.999999999999"), Scope('b', 1, "0.000000000001"));
        await Accept(second, Scope('a', 1, "1"), Scope('c', 1, "2.75", "CNY"));
        var total = await Total(receiver);
        Assert.Equal("1000000000000000001", total.Estimate.Amounts.Single(item => item.Currency == "USD").Amount);
        Assert.Equal("2.75", total.Estimate.Amounts.Single(item => item.Currency == "CNY").Amount);
        Assert.Equal("partial", total.Estimate.Completeness);
        Assert.NotNull(total.UpdatedAt);
        await Admin.RevokeConnectorAsync(receiver.ConnectorId, fixture.Options());
        Assert.Equal(total.Estimate.Amounts.Select(item => item.Amount), (await Total(receiver)).Estimate.Amounts.Select(item => item.Amount));
        using var rejected = await Send(receiver, Scope('a', 2, "1"));
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public async Task Friend_archive_freezes_restore_keeps_totals_and_a_new_friend_starts_unknown()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await Renew(receiver);
        await Accept(receiver, Scope('a', 1, "1.2"));
        var archived = (await Admin.UpdateAgentAsync(receiver.AgentId, new() { ExpectedVersion = 1, Archived = true }, fixture.Options())).Data;
        Assert.True(archived.LifetimeCost!.IsFrozen);
        Assert.Equal("1.2", archived.LifetimeCost.Estimate.Amounts.Single().Amount);
        using (var rejected = await Send(receiver, Scope('a', 2, "2"))) Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.True((await Total(receiver)).IsFrozen);
        var restored = (await Admin.UpdateAgentAsync(receiver.AgentId, new() { ExpectedVersion = archived.Version, Archived = false }, fixture.Options())).Data;
        Assert.False(restored.LifetimeCost!.IsFrozen);
        Assert.Equal("1.2", restored.LifetimeCost.Estimate.Amounts.Single().Amount);
        var newFriend = (await Admin.CreateAgentAsync(receiver.TeamId, new() { Name = restored.Name, Role = "developer", Responsibilities = "Fixed lifetime test" }, fixture.Options())).Data;
        Assert.NotEqual(receiver.AgentId, newFriend.AgentId);
        Assert.Empty(newFriend.LifetimeCost!.Estimate.Amounts);
    }

    [Fact]
    public async Task Desktop_member_totals_are_independent_of_reports_and_hidden_from_connector_queries()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await Renew(receiver);
        await Accept(receiver, Scope('a', 1, "2"));
        var project = (await Admin.CreateProjectAsync(receiver.TeamId, new() { Name = "Fixed lifetime group", MemberAgentIds = [receiver.AgentId] }, fixture.Options())).Data;
        await Admin.SetAgentProjectAccessAsync(project.ProjectId, receiver.AgentId, new() { Granted = true }, fixture.Options());
        var queries = fixture.GetService<IQueryService>();
        var members = await queries.GetMembersAsync(project.ProjectId);
        Assert.Null(members.Members.Single().Receiver);
        Assert.Equal("2", members.Members.Single().LifetimeCost!.Estimate.Amounts.Single().Amount);
        using (var remote = await fixture.GetJsonAsync(client, $"/api/v1/projects/{project.ProjectId}/members"))
            Assert.Equal(JsonValueKind.Null, remote.RootElement.GetProperty("data").GetProperty("members")[0].GetProperty("lifetime_cost").ValueKind);
        var snapshot = await queries.GetSnapshotAsync(project.ProjectId);
        Assert.Empty(snapshot.Usage.CostByCurrency);
        await Admin.ArchiveProjectAsync(project.ProjectId, new() { ExpectedVersion = project.Version }, fixture.Options());
        Assert.Equal("2", (await Total(receiver)).Estimate.Amounts.Single().Amount);
        await Accept(receiver, Scope('b', 1, "3"));
        Assert.Equal("5", (await Total(receiver)).Estimate.Amounts.Single().Amount);
    }

    [Fact]
    public async Task Malformed_scopes_unknown_free_and_cross_instance_identity_follow_contract()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await Renew(receiver);
        foreach (var scope in new[]
        {
            Scope('a', 0, "1"), Scope('a', 9_007_199_254_740_992L, "1"),
            Scope('a', 1, "-1"), Scope('a', 1, "1e2"), Scope('a', 1, "0.1234567890123"),
            Scope('a', 1, "1") with { ScopeId = "PRIVATE_BAD_SCOPE" },
            Scope('a', 1, "1") with { Estimate = Estimate("1") with { ModelId = "PRIVATE_MODEL", PricingVersion = new string('a', 64) } }
        })
        {
            using var rejected = await Send(receiver, scope);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.DoesNotContain("PRIVATE", await rejected.Content.ReadAsStringAsync());
        }
        using (var duplicate = await Send(receiver, Scope('a', 1, "1"), Scope('a', 1, "1"))) Assert.Equal(HttpStatusCode.UnprocessableEntity, duplicate.StatusCode);
        using (var tooMany = await Send(receiver, Enumerable.Repeat(Scope('a', 1, "1"), 65).ToArray())) Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany.StatusCode);
        using (var foreign = await Send(receiver with { InstanceId = Guid.NewGuid() }, Scope('a', 1, "1"))) Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
        await Accept(receiver, Scope('a', 1, "1") with { Estimate = Estimate("1") with { Amounts = [], Quality = "unknown", Completeness = "unknown" } });
        Assert.Equal("unknown", (await Total(receiver)).Estimate.Quality);
        await Accept(receiver, Scope('b', 1, "0"));
        Assert.Equal("estimated", (await Total(receiver)).Estimate.Quality);
        Assert.Equal("0", (await Total(receiver)).Estimate.Amounts.Single().Amount);
    }

    private async Task<Receiver> CreateAsync()
    {
        fixture.Clock.Offset = TimeSpan.Zero;
        var team = (await Admin.CreateTeamAsync(new() { Name = "Fixed lifetime fixture" }, fixture.Options())).Data;
        await fixture.EnsureRoleAsync(team.TeamId, "developer");
        var agent = (await Admin.CreateAgentAsync(team.TeamId, new() { Name = "Fixed lifetime friend", Role = "developer", Responsibilities = "Fixed lifetime test" }, fixture.Options())).Data;
        return await AddConnector(team.TeamId, agent.AgentId);
    }

    private async Task<Receiver> AddConnector(Guid teamId, Guid agentId)
    {
        var connector = (await Admin.CreateConnectorAsync(agentId, new() { EntryType = "http", ProjectAllowlist = [] }, fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new(), fixture.Options())).Data.Token!;
        return new(teamId, agentId, connector.ConnectorId, fixture.CreateClient(token), Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
    }

    private async Task Renew(Receiver receiver)
    {
        using var response = await fixture.PostCommandRawAsync(receiver.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand { InstallationId = receiver.InstallationId, ReceiverInstanceId = receiver.InstanceId,
                InstanceStartedAt = receiver.StartedAt, Seq = 1, TtlSeconds = 120 }, HarnessJson.Options), ReceiverKeys.Renew(receiver.InstanceId, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<AgentLifetimeCostView> Total(Receiver receiver) =>
        (await Admin.GetTeamAgentsAsync(receiver.TeamId)).Agents.Single(agent => agent.AgentId == receiver.AgentId).LifetimeCost!;
    private Task<HttpResponseMessage> Send(Receiver receiver, params ReceiverCostScope[] scopes) => receiver.Client.PostAsync(Endpoint,
        new StringContent(JsonSerializer.Serialize(new ReceiverCostSync { ReceiverInstanceId = receiver.InstanceId, Scopes = scopes }, HarnessJson.Options), Encoding.UTF8, "application/json"));
    private async Task<ReceiverCostSyncResult> Accept(Receiver receiver, params ReceiverCostScope[] scopes)
    {
        using var response = await Send(receiver, scopes);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var body = JsonDocument.Parse(text);
        return body.RootElement.GetProperty("data").Deserialize<ReceiverCostSyncResult>(HarnessJson.Options)!;
    }

    private static ReceiverCostScope Scope(char id, long revision, string amount, string currency = "USD") => new()
        { ScopeId = new string(id, 64), Revision = revision, Estimate = Estimate(amount, currency) };
    private static ReceiverCostEstimate Estimate(string amount, string currency = "USD") => new()
        { Amounts = [new() { Currency = currency, Amount = amount }], Quality = "estimated", Completeness = "complete", Source = "receiver.configured_prices" };
    private sealed record Receiver(Guid TeamId, Guid AgentId, Guid ConnectorId, HttpClient Client, Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt);
}
