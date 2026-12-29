using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>docs/contracts/receiver-quotas.md §3–§4 over real HTTP, connector auth and isolated SQLite.</summary>
public sealed class ReceiverQuotaTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-quotas/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Sync_requires_a_live_lease_advertises_the_gate_and_projects_to_the_friend()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        Assert.Empty((await Quota(receiver)).Sources);
        using (var noLease = await Send(receiver, Snapshot(fixture.Clock.UtcNow))) Assert.Equal(HttpStatusCode.Conflict, noLease.StatusCode);
        await Renew(receiver);
        var observed = fixture.Clock.UtcNow.AddSeconds(-5);
        var result = await Accept(receiver, Snapshot(observed));
        Assert.Equal(receiver.ConnectorId, result.ConnectorId);
        Assert.Equal(observed, result.AcceptedObservedAt);
        using (var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta"))
            Assert.True(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_quotas").GetBoolean());

        var source = (await Quota(receiver)).Sources.Single();
        Assert.Equal(receiver.ConnectorId, source.ConnectorId);
        Assert.Null(source.HarnessName);
        Assert.True(source.Live);
        Assert.Equal("Max 套餐", source.Snapshot.Plan);
        Assert.Equal(["five_hour", "balance"], source.Snapshot.Meters.Select(meter => meter.Id));
        Assert.Equal("CNY", source.Snapshot.Meters[1].Currency);
        Assert.Null(source.Snapshot.Meters[1].Limit);

        fixture.Clock.Offset += TimeSpan.FromMinutes(5);
        Assert.False((await Quota(receiver)).Sources.Single().Live);
    }

    [Fact]
    public async Task Unnamed_quota_sources_use_only_their_own_reported_identity_and_keep_explicit_names()
    {
        var first = await CreateAsync();
        using var client = first.Client;
        var second = (await AddConnector(first.AgentId)) with { TeamId = first.TeamId, InstallationId = first.InstallationId };
        using var secondClient = second.Client;
        var named = (await AddConnector(first.AgentId, "Explicit Harness")) with { TeamId = first.TeamId };
        using var namedClient = named.Client;

        await Report(first, 1, "deepseek-harness-acp", "native-agent");
        await Report(second, 1, null, "other-native-agent");
        await Report(named, 1, "deepseek-harness-acp", "native-agent");
        var snapshot = new ReceiverQuotaSnapshot { ObservedAt = fixture.Clock.UtcNow, Meters = [Balance() with { Id = "balance_cny" }] };
        await Accept(first, snapshot);
        await Accept(second, snapshot);
        await Accept(named, snapshot);

        var sources = (await Quota(first)).Sources.ToDictionary(source => source.ConnectorId);
        Assert.Equal("deepseek-harness-acp", sources[first.ConnectorId].HarnessName);
        Assert.Equal("other-native-agent", sources[second.ConnectorId].HarnessName);
        Assert.Equal("Explicit Harness", sources[named.ConnectorId].HarnessName);

        await Report(second, 2, "deepseek-harness-acp", null);
        var sameName = (await Quota(first)).Sources.Where(source => source.HarnessName == "deepseek-harness-acp");
        Assert.Equal(2, sameName.Select(source => source.ConnectorId).Distinct().Count());
    }

    [Fact]
    public async Task Cached_quota_uses_the_latest_report_only_within_the_leased_installation()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await Report(receiver, 1, "previous-profile", null);
        await Accept(receiver, Snapshot(fixture.Clock.UtcNow));
        Assert.Equal("previous-profile", (await Quota(receiver)).Sources.Single().HarnessName);

        fixture.Clock.Offset += TimeSpan.FromSeconds(1);
        await Report(receiver, 2, "current-profile", null);
        fixture.Clock.Offset += TimeSpan.FromMinutes(5);
        var offline = (await Quota(receiver)).Sources.Single();
        Assert.False(offline.Live);
        Assert.Equal("current-profile", offline.HarnessName);

        var replacement = receiver with { InstallationId = Guid.NewGuid(), InstanceId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow };
        await Renew(replacement);
        Assert.Null((await Quota(receiver)).Sources.Single().HarnessName);
        await Report(replacement, 2, null, null);
        Assert.Null((await Quota(receiver)).Sources.Single().HarnessName);
    }

    [Fact]
    public async Task Whole_snapshots_replace_older_ones_are_ignored_and_null_clears()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await Renew(receiver);
        var now = fixture.Clock.UtcNow;
        await Accept(receiver, Snapshot(now));
        var late = await Accept(receiver, Snapshot(now.AddMinutes(-1), remaining: "90"));
        Assert.Equal(now, late.AcceptedObservedAt);
        Assert.Equal("37", (await Quota(receiver)).Sources.Single().Snapshot.Meters[0].Remaining);

        await Accept(receiver, new ReceiverQuotaSnapshot { ObservedAt = now, Meters = [Percent("weekly", "12")] });
        Assert.Equal(["weekly"], (await Quota(receiver)).Sources.Single().Snapshot.Meters.Select(meter => meter.Id));

        var failed = new ReceiverQuotaSnapshot
        {
            ObservedAt = now.AddSeconds(30), Meters = [Percent("weekly", "12") with { ObservedAt = now }],
            Error = new ReceiverQuotaError { Code = "unauthorized", At = now.AddSeconds(30) }
        };
        await Accept(receiver, failed);
        Assert.Equal("unauthorized", (await Quota(receiver)).Sources.Single().Snapshot.Error!.Code);

        var cleared = await Accept(receiver, null);
        Assert.Null(cleared.AcceptedObservedAt);
        Assert.Empty((await Quota(receiver)).Sources);
    }

    [Fact]
    public async Task Malformed_snapshots_are_rejected_without_echoing_input()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await Renew(receiver);
        var now = fixture.Clock.UtcNow;
        ReceiverQuotaSnapshot With(params ReceiverQuotaMeter[] meters) => new() { ObservedAt = now, Meters = meters };
        foreach (var snapshot in new[]
        {
            With() with { ObservedAt = now.AddMinutes(10) },
            With() with { Plan = "PRIVATE_" + new string('x', 40) },
            With() with { StaleAfterSeconds = 10 },
            With(Enumerable.Range(0, 17).Select(index => Percent($"m{index}", "1")).ToArray()),
            With(Percent("PRIVATE_BAD_ID", "1")),
            With(Percent("a", "1"), Percent("a", "2")),
            With(Percent("a", "1") with { Label = "PRIVATE\u0007" }),
            With(Percent("a", "1") with { Kind = "PRIVATE_KIND" }),
            With(Percent("a", "1") with { Unit = "PRIVATE_UNIT" }),
            With(Percent("a", "101")),
            With(Percent("a", "50") with { Limit = "100" }),
            With(Percent("a", "1e2")),
            With(Percent("a", "1") with { Currency = "USD" }),
            With(Balance() with { Currency = "usd" }),
            With(Balance() with { Currency = null }),
            With(Balance() with { Limit = "-1" }),
            With(Balance() with { Remaining = "0.1234567890123" }),
            With(Balance() with { UnitLabel = "积分" }),
            With(Percent("a", "1") with { WindowSeconds = 0 }),
            With(Percent("a", "1") with { Level = "PRIVATE_LEVEL" }),
            With(Percent("a", "1") with { Quality = "PRIVATE_QUALITY" }),
            With(Percent("a", "1") with { ObservedAt = now.AddSeconds(1) }),
            With() with { Error = new ReceiverQuotaError { Code = "PRIVATE_NATIVE_ERROR", At = now } }
        })
        {
            using var rejected = await Send(receiver, snapshot);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.DoesNotContain("PRIVATE", await rejected.Content.ReadAsStringAsync());
        }
        Assert.Empty((await Quota(receiver)).Sources);

        // Legal edge values: overdraft balance, empty meter list, credits with a unit label.
        await Accept(receiver, With(Balance() with { Remaining = "-3.2" }, new ReceiverQuotaMeter
        {
            Id = "credits", Label = "积分", Kind = "credits", Unit = "credits", UnitLabel = "点", Remaining = "1200", Limit = "2000", Quality = "estimated"
        }));
        await Accept(receiver, With());
        Assert.Empty((await Quota(receiver)).Sources.Single().Snapshot.Meters);
    }

    [Fact]
    public async Task Sources_follow_connectors_and_friends_and_stay_desktop_only()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        var second = await AddConnector(receiver.AgentId);
        using var secondClient = second.Client;
        await Renew(receiver);
        await Renew(second);
        await Accept(receiver, Snapshot(fixture.Clock.UtcNow));
        fixture.Clock.Offset += TimeSpan.FromSeconds(1);
        await Accept(second, Snapshot(fixture.Clock.UtcNow, remaining: "5"));
        Assert.Equal([second.ConnectorId, receiver.ConnectorId], (await Quota(receiver)).Sources.Select(source => source.ConnectorId));
        using (var foreign = await Send(receiver with { InstanceId = Guid.NewGuid() }, Snapshot(fixture.Clock.UtcNow))) Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);

        var project = (await Admin.CreateProjectAsync(receiver.TeamId, new() { Name = "Fixed quota group", MemberAgentIds = [receiver.AgentId] }, fixture.Options())).Data;
        await Admin.SetAgentProjectAccessAsync(project.ProjectId, receiver.AgentId, new() { Granted = true }, fixture.Options());
        var members = await fixture.GetService<IQueryService>().GetMembersAsync(project.ProjectId);
        Assert.Equal(2, members.Members.Single().Quota!.Sources.Count);
        using (var remote = await fixture.GetJsonAsync(client, $"/api/v1/projects/{project.ProjectId}/members"))
            Assert.Equal(JsonValueKind.Null, remote.RootElement.GetProperty("data").GetProperty("members")[0].GetProperty("quota").ValueKind);

        await Admin.RevokeConnectorAsync(second.ConnectorId, fixture.Options());
        Assert.Equal([receiver.ConnectorId], (await Quota(receiver)).Sources.Select(source => source.ConnectorId));

        var archived = (await Admin.UpdateAgentAsync(receiver.AgentId, new() { ExpectedVersion = 1, Archived = true }, fixture.Options())).Data;
        Assert.Empty(archived.Quota!.Sources);
        using (var rejected = await Send(receiver, Snapshot(fixture.Clock.UtcNow))) Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        var restored = (await Admin.UpdateAgentAsync(receiver.AgentId, new() { ExpectedVersion = archived.Version, Archived = false }, fixture.Options())).Data;
        Assert.Empty(restored.Quota!.Sources);
    }

    private async Task<Receiver> CreateAsync()
    {
        fixture.Clock.Offset = TimeSpan.Zero;
        var team = (await Admin.CreateTeamAsync(new() { Name = "Fixed quota fixture" }, fixture.Options())).Data;
        await fixture.EnsureRoleAsync(team.TeamId, "developer");
        var agent = (await Admin.CreateAgentAsync(team.TeamId, new() { Name = "Fixed quota friend", Role = "developer", Responsibilities = "Fixed quota test" }, fixture.Options())).Data;
        return (await AddConnector(agent.AgentId)) with { TeamId = team.TeamId };
    }

    private async Task<Receiver> AddConnector(Guid agentId, string? harnessName = null)
    {
        var connector = (await Admin.CreateConnectorAsync(agentId, new() { EntryType = "http", ProjectAllowlist = [], HarnessName = harnessName }, fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new(), fixture.Options())).Data.Token!;
        return new(Guid.Empty, agentId, connector.ConnectorId, fixture.CreateClient(token), Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
    }

    private async Task Report(Receiver receiver, long seq, string? profileId, string? agentName)
    {
        var project = (await Admin.CreateProjectAsync(receiver.TeamId,
            new() { Name = "Quota identity " + Guid.NewGuid().ToString("N")[..8], MemberAgentIds = [] }, fixture.Options())).Data;
        var invited = (await Admin.InviteProjectMembersAsync(project.ProjectId, new()
        {
            Members = [new() { AgentId = receiver.AgentId, ConnectorId = receiver.ConnectorId }]
        }, fixture.Options())).Data;
        var report = new ReceiverReportCommand
        {
            MembershipId = invited.Members.Single().MembershipId,
            InstallationId = receiver.InstallationId, ReceiverInstanceId = receiver.InstanceId,
            InstanceStartedAt = receiver.StartedAt, Seq = seq, TtlSeconds = 120,
            Receiver = new ReceiverIdentity
            {
                Implementation = "private-test-implementation", ImplementationVersion = "1", Transport = ReceiverTransports.Stdio,
                ProfileVersion = "1", ProfileId = profileId, AgentName = agentName
            },
            Capabilities = new Dictionary<string, ReceiverCapability>(),
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = fixture.Clock.UtcNow,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
        };
        using var response = await fixture.PostCommandRawAsync(receiver.Client, project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(receiver.InstanceId, seq));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task Renew(Receiver receiver)
    {
        using var response = await fixture.PostCommandRawAsync(receiver.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand { InstallationId = receiver.InstallationId, ReceiverInstanceId = receiver.InstanceId,
                InstanceStartedAt = receiver.StartedAt, Seq = 1, TtlSeconds = 120 }, HarnessJson.Options), ReceiverKeys.Renew(receiver.InstanceId, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<AgentQuotaView> Quota(Receiver receiver) =>
        (await Admin.GetTeamAgentsAsync(receiver.TeamId)).Agents.Single(agent => agent.AgentId == receiver.AgentId).Quota!;

    private Task<HttpResponseMessage> Send(Receiver receiver, ReceiverQuotaSnapshot? snapshot) => receiver.Client.PostAsync(Endpoint,
        new StringContent(JsonSerializer.Serialize(new ReceiverQuotaSync { ReceiverInstanceId = receiver.InstanceId, Snapshot = snapshot }, HarnessJson.Options),
            Encoding.UTF8, "application/json"));

    private async Task<ReceiverQuotaSyncResult> Accept(Receiver receiver, ReceiverQuotaSnapshot? snapshot)
    {
        using var response = await Send(receiver, snapshot);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var body = JsonDocument.Parse(text);
        return body.RootElement.GetProperty("data").Deserialize<ReceiverQuotaSyncResult>(HarnessJson.Options)!;
    }

    private static ReceiverQuotaSnapshot Snapshot(DateTimeOffset observedAt, string remaining = "37") => new()
    {
        ObservedAt = observedAt, Plan = "Max 套餐", StaleAfterSeconds = 900,
        Meters =
        [
            Percent("five_hour", remaining) with { Kind = "window", WindowSeconds = 18000, ResetsAt = observedAt.AddHours(2) },
            Balance() with { Level = "low" }
        ]
    };

    private static ReceiverQuotaMeter Percent(string id, string remaining) => new()
        { Id = id, Label = "5 小时", Kind = "period", Unit = "percent", Remaining = remaining, Quality = "reported" };

    private static ReceiverQuotaMeter Balance() => new()
        { Id = "balance", Label = "余额", Kind = "balance", Unit = "currency", Currency = "CNY", Remaining = "12.5", Quality = "reported" };

    private sealed record Receiver(Guid TeamId, Guid AgentId, Guid ConnectorId, HttpClient Client, Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt);
}
