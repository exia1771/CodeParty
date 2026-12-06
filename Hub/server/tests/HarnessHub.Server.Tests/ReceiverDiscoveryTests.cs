using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Security;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>docs/contracts/receiver-discovery.md: credentials, announce state rules, accept / dismiss.</summary>
public sealed class ReceiverDiscoveryTests : IClassFixture<ServerTestFixture>
{
    private const string AnnouncePath = "/api/v1/receivers/announce";

    private readonly ServerTestFixture fixture;

    public ReceiverDiscoveryTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
        fixture.Clock.Offset = TimeSpan.Zero;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task First_announce_creates_a_pending_record_and_later_ones_refresh_it_without_commands_or_events()
    {
        var team = await NewTeamAsync();
        var (credential, token) = await IssueAsync(team.TeamId, "  WSL on this PC  ");
        Assert.Equal("WSL on this PC", credential.Label);
        Assert.Null(credential.LastUsedAt);

        var receiver = CreateClient(token);
        var installation = Guid.NewGuid();
        var commandsBefore = CountRows("commands");
        var eventsBefore = CountRows("events");

        using var first = await AnnounceAsync(receiver, Body(installation, NewToken(), harnessVersion: "0.2.1"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains("no-store", first.Headers.CacheControl?.ToString());
        var firstData = await DataAsync(first);
        var discoveryId = firstData.GetProperty("discovery_id").GetGuid();
        Assert.Equal(DiscoveryStatuses.Pending, firstData.GetProperty("status").GetString());
        Assert.Equal(5000, firstData.GetProperty("poll_after_ms").GetInt32());
        Assert.Equal(JsonValueKind.Null, firstData.GetProperty("agent_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, firstData.GetProperty("connector_id").ValueKind);

        var listed = Assert.Single((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
        Assert.Equal(discoveryId, listed.DiscoveryId);
        Assert.Equal(credential.CredentialId, listed.CredentialId);
        Assert.Equal("WSL on this PC", listed.CredentialLabel);
        Assert.Equal(installation, listed.InstallationId);
        Assert.Equal("DeepSeek Harness", listed.HarnessName);
        Assert.Equal("0.2.1", listed.HarnessVersion);
        Assert.Equal("dsh-acp", listed.ReceiverName);
        Assert.Equal("0.1.0", listed.ReceiverVersion);
        Assert.Equal("WSL Ubuntu-24.04 @ DESKTOP-01", listed.Host);
        Assert.Equal("DeepSeek", listed.SuggestedName);
        Assert.Equal("acp", listed.EntryType);
        Assert.Equal(new[] { "chat", "tools" }, listed.Capabilities);
        var firstSeen = listed.FirstSeenAt;

        using var second = await AnnounceAsync(receiver, Body(installation, NewToken(), harnessVersion: "0.3.0"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondData = await DataAsync(second);
        Assert.Equal(discoveryId, secondData.GetProperty("discovery_id").GetGuid());
        Assert.Equal(DiscoveryStatuses.Pending, secondData.GetProperty("status").GetString());

        var refreshed = Assert.Single((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
        Assert.Equal("0.3.0", refreshed.HarnessVersion);
        Assert.Equal(firstSeen, refreshed.FirstSeenAt);
        Assert.True(refreshed.LastSeenAt >= firstSeen);

        var credentials = (await Admin.GetReceiverCredentialsAsync(team.TeamId)).Credentials;
        Assert.NotNull(Assert.Single(credentials).LastUsedAt);

        // Announce is not a command and is not visible to any group.
        Assert.Equal(commandsBefore, CountRows("commands"));
        Assert.Equal(eventsBefore, CountRows("events"));
    }

    [Fact]
    public async Task Dismissed_receiver_stays_dismissed_and_polls_slowly()
    {
        var team = await NewTeamAsync();
        var (_, token) = await IssueAsync(team.TeamId);
        var receiver = CreateClient(token);
        var installation = Guid.NewGuid();
        var discoveryId = await AnnounceIdAsync(receiver, Body(installation, NewToken()));

        await Admin.DismissDiscoveredReceiverAsync(discoveryId, fixture.Options());
        await Admin.DismissDiscoveredReceiverAsync(discoveryId, fixture.Options());

        using var again = await AnnounceAsync(receiver, Body(installation, NewToken()));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var data = await DataAsync(again);
        Assert.Equal(DiscoveryStatuses.Dismissed, data.GetProperty("status").GetString());
        Assert.Equal(60000, data.GetProperty("poll_after_ms").GetInt32());

        var listed = Assert.Single((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
        Assert.Equal(DiscoveryStatuses.Dismissed, listed.Status);

        // A dismissed receiver can still be added later.
        var accepted = await Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "Later", Role = string.Empty },
            fixture.Options());
        Assert.Equal(string.Empty, accepted.Data.Agent.Role);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Accepting_without_a_role_creates_a_friend_with_the_base_permissions(string? role)
    {
        var team = await NewTeamAsync();
        var (_, credentialToken) = await IssueAsync(team.TeamId);
        var receiver = CreateClient(credentialToken);
        var installation = Guid.NewGuid();
        var proposed = NewToken();
        var discoveryId = await AnnounceIdAsync(receiver, Body(installation, proposed, entryType: "acp-v2"));

        var result = await Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "  Deep  ", Role = role },
            fixture.Options());

        var agent = result.Data.Agent;
        Assert.Equal(team.TeamId, agent.TeamId);
        Assert.Equal("Deep", agent.Name);
        Assert.Equal(string.Empty, agent.Role);
        Assert.Null(agent.RoleDisplayName);
        Assert.Equal(string.Empty, agent.Responsibilities);
        Assert.Equal(
            PermissionNames.BaseRolePermissions.OrderBy(p => p, StringComparer.Ordinal),
            agent.Permissions);

        var connector = result.Data.Connector;
        Assert.Equal(agent.AgentId, connector.AgentId);
        Assert.Equal("acp-v2", connector.EntryType);
        Assert.Equal(new[] { "chat", "tools" }, connector.Capabilities);
        Assert.Empty(connector.ProjectAllowlist);
        Assert.Equal("DeepSeek Harness", connector.HarnessName);
        Assert.Equal("0.2.1-rc.2", connector.HarnessVersion);
        Assert.Equal(1, connector.ActiveTokenCount);

        var listedConnector = Assert.Single(
            (await Admin.GetTeamConnectorsAsync(team.TeamId)).Connectors,
            item => item.ConnectorId == connector.ConnectorId);
        Assert.Equal(1, listedConnector.ActiveTokenCount);
        Assert.Empty((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);

        // The bound token works like a manually issued one.
        using (var projects = await CreateClient(proposed).GetAsync("/api/v1/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, projects.StatusCode);
        }

        // Same token: accepted, nothing else to do.
        using (var same = await AnnounceAsync(receiver, Body(installation, proposed)))
        {
            Assert.Equal(HttpStatusCode.OK, same.StatusCode);
            var data = await DataAsync(same);
            Assert.Equal(discoveryId, data.GetProperty("discovery_id").GetGuid());
            Assert.Equal(DiscoveryStatuses.Accepted, data.GetProperty("status").GetString());
            Assert.Equal(agent.AgentId, data.GetProperty("agent_id").GetGuid());
            Assert.Equal(connector.ConnectorId, data.GetProperty("connector_id").GetGuid());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("poll_after_ms").ValueKind);
        }

        // A different token while the friend is active is a conflict.
        using (var different = await AnnounceAsync(receiver, Body(installation, NewToken())))
        {
            Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
            Assert.Equal(BusinessErrorCodes.DiscoveryConflict, (await ErrorAsync(different)).Code);
        }

        var again = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "Twice", Role = string.Empty },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, again.Code);

        var dismiss = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.DismissDiscoveredReceiverAsync(discoveryId, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, dismiss.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revoked_connector_or_deleted_friend_turns_the_receiver_back_into_a_candidate(bool archive)
    {
        var team = await NewTeamAsync();
        var (_, credentialToken) = await IssueAsync(team.TeamId);
        var receiver = CreateClient(credentialToken);
        var installation = Guid.NewGuid();
        var discoveryId = await AnnounceIdAsync(receiver, Body(installation, NewToken()));
        var accepted = await Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "First", Role = string.Empty },
            fixture.Options());

        if (archive)
        {
            await Admin.UpdateAgentAsync(
                accepted.Data.Agent.AgentId,
                new UpdateAgentCommand { ExpectedVersion = accepted.Data.Agent.Version, Archived = true },
                fixture.Options());
        }
        else
        {
            await Admin.RevokeConnectorAsync(accepted.Data.Connector.ConnectorId, fixture.Options());
        }

        var fresh = NewToken();
        using (var back = await AnnounceAsync(receiver, Body(installation, fresh, harnessVersion: "9.9")))
        {
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
            var data = await DataAsync(back);
            Assert.Equal(discoveryId, data.GetProperty("discovery_id").GetGuid());
            Assert.Equal(DiscoveryStatuses.Pending, data.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("agent_id").ValueKind);
            Assert.Equal(JsonValueKind.Null, data.GetProperty("connector_id").ValueKind);
        }

        var listed = Assert.Single((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
        Assert.Equal("9.9", listed.HarnessVersion);

        var second = await Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "Second", Role = string.Empty },
            fixture.Options());
        Assert.NotEqual(accepted.Data.Agent.AgentId, second.Data.Agent.AgentId);
        using var projects = await CreateClient(fresh).GetAsync("/api/v1/projects");
        Assert.Equal(HttpStatusCode.OK, projects.StatusCode);
    }

    [Fact]
    public async Task Credentials_and_access_tokens_are_not_interchangeable()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var (_, credentialToken) = await IssueAsync(world.Team.TeamId);
        var body = Body(Guid.NewGuid(), NewToken());

        using (var withAccessToken = await AnnounceAsync(world.Lead.Client, body))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, withAccessToken.StatusCode);
            Assert.Equal(BusinessErrorCodes.Unauthenticated, (await ErrorAsync(withAccessToken)).Code);
            Assert.Contains("no-store", withAccessToken.Headers.CacheControl?.ToString());
        }

        using (var anonymous = await AnnounceAsync(fixture.Client, body))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(BusinessErrorCodes.Unauthenticated, (await ErrorAsync(anonymous)).Code);
            Assert.Contains("no-store", anonymous.Headers.CacheControl?.ToString());
        }

        using (var unknown = await AnnounceAsync(CreateClient("hhr_" + NewToken()), body))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
            Assert.Equal(BusinessErrorCodes.Unauthenticated, (await ErrorAsync(unknown)).Code);
        }

        var credentialClient = CreateClient(credentialToken);
        using (var projects = await credentialClient.GetAsync("/api/v1/projects"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, projects.StatusCode);
            Assert.Equal(BusinessErrorCodes.Unauthenticated, (await ErrorAsync(projects)).Code);
        }

        using (var command = await fixture.PostCommandRawAsync(
            credentialClient,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new { body = "hello" })))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, command.StatusCode);
        }

        // The pushed principal is permission-less and never the desktop administrator.
        var principal = await fixture.GetService<HarnessHub.Application.Services.IReceiverDiscoveryService>()
            .AuthenticateAsync(credentialToken, CancellationToken.None);
        Assert.Equal(PrincipalKind.ReceiverCredential, principal.Kind);
        Assert.False(principal.IsAdmin);
        Assert.Empty(principal.Permissions);
        Assert.Empty(principal.AllowedProjectIds);
        Assert.Null(principal.ConnectorId);
    }

    [Fact]
    public async Task Revoking_a_credential_rejects_it_and_deletes_only_its_waiting_records()
    {
        var team = await NewTeamAsync();
        var (credential, token) = await IssueAsync(team.TeamId);
        var (_, otherToken) = await IssueAsync(team.TeamId, "Other");
        var receiver = CreateClient(token);

        var pendingId = await AnnounceIdAsync(receiver, Body(Guid.NewGuid(), NewToken()));
        var dismissedId = await AnnounceIdAsync(receiver, Body(Guid.NewGuid(), NewToken()));
        await Admin.DismissDiscoveredReceiverAsync(dismissedId, fixture.Options());
        var acceptedToken = NewToken();
        var acceptedId = await AnnounceIdAsync(receiver, Body(Guid.NewGuid(), acceptedToken));
        await Admin.AcceptDiscoveredReceiverAsync(
            acceptedId,
            new AcceptDiscoveredReceiverCommand { Name = "Kept", Role = string.Empty },
            fixture.Options());
        var otherId = await AnnounceIdAsync(CreateClient(otherToken), Body(Guid.NewGuid(), NewToken()));

        await Admin.RevokeReceiverCredentialAsync(credential.CredentialId, fixture.Options());
        await Admin.RevokeReceiverCredentialAsync(credential.CredentialId, fixture.Options());

        using (var revoked = await AnnounceAsync(receiver, Body(Guid.NewGuid(), NewToken())))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
            Assert.Equal(BusinessErrorCodes.TokenRevoked, (await ErrorAsync(revoked)).Code);
            Assert.Contains("no-store", revoked.Headers.CacheControl?.ToString());
        }

        var remaining = (await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers;
        Assert.Equal(otherId, Assert.Single(remaining).DiscoveryId);
        Assert.Equal(0, CountRows("discovered_receivers", ("id", pendingId)));
        Assert.Equal(0, CountRows("discovered_receivers", ("id", dismissedId)));
        Assert.Equal(1, CountRows("discovered_receivers", ("id", acceptedId)));

        // The friend added through it keeps working with its own access token.
        using (var projects = await CreateClient(acceptedToken).GetAsync("/api/v1/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, projects.StatusCode);
        }

        var credentials = (await Admin.GetReceiverCredentialsAsync(team.TeamId)).Credentials;
        Assert.Equal(2, credentials.Count);
        Assert.True(credentials[0].CreatedAt >= credentials[1].CreatedAt);
        Assert.NotNull(credentials.Single(item => item.CredentialId == credential.CredentialId).RevokedAt);
    }

    [Fact]
    public async Task A_revocation_after_authentication_still_wins_inside_the_write_transaction()
    {
        var team = await NewTeamAsync();
        var (credential, token) = await IssueAsync(team.TeamId);
        var discovery = fixture.GetService<HarnessHub.Application.Services.IReceiverDiscoveryService>();
        var principal = await discovery.AuthenticateAsync(token, CancellationToken.None);

        await Admin.RevokeReceiverCredentialAsync(credential.CredentialId, fixture.Options());

        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => discovery.AnnounceAsync(
                new ReceiverAnnounceCommand
                {
                    InstallationId = Guid.NewGuid(),
                    ProposedToken = NewToken(),
                    Harness = new AnnouncedSoftware { Name = "H" }
                },
                CancellationToken.None));
            Assert.Equal(BusinessErrorCodes.TokenRevoked, error.Code);

            // Under this principal the desktop administration is not available either.
            var forbidden = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.GetDiscoveredReceiversAsync(team.TeamId));
            Assert.Equal(BusinessErrorCodes.Forbidden, forbidden.Code);
        }

        Assert.Empty((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
    }

    [Fact]
    public async Task A_team_holds_at_most_16_active_credentials()
    {
        var team = await NewTeamAsync();
        var issued = new List<ReceiverCredentialView>();
        for (var index = 0; index < 16; index++)
        {
            issued.Add((await IssueAsync(team.TeamId, $"Credential {index}")).Credential);
        }

        var full = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => IssueAsync(team.TeamId, "One too many"));
        Assert.Equal(BusinessErrorCodes.ValidationError, full.Code);
        Assert.Equal("label", full.Details?["field"]?.ToString());

        await Admin.RevokeReceiverCredentialAsync(issued[0].CredentialId, fixture.Options());
        await IssueAsync(team.TeamId, "Replacement");
        Assert.Equal(17, (await Admin.GetReceiverCredentialsAsync(team.TeamId)).Credentials.Count);
    }

    [Fact]
    public async Task A_team_holds_at_most_64_waiting_receivers()
    {
        var team = await NewTeamAsync();
        var (_, token) = await IssueAsync(team.TeamId);
        var receiver = CreateClient(token);
        var ids = new List<Guid>();
        var installations = new List<Guid>();
        for (var index = 0; index < 64; index++)
        {
            var installation = Guid.NewGuid();
            installations.Add(installation);
            ids.Add(await AnnounceIdAsync(receiver, Body(installation, NewToken())));
        }

        using (var limited = await AnnounceAsync(receiver, Body(Guid.NewGuid(), NewToken())))
        {
            Assert.Equal((HttpStatusCode)429, limited.StatusCode);
            Assert.Equal(BusinessErrorCodes.RateLimited, (await ErrorAsync(limited)).Code);
        }

        // Known receivers keep announcing; dismissed records still count.
        using (var known = await AnnounceAsync(receiver, Body(installations[0], NewToken())))
        {
            Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        }

        await Admin.DismissDiscoveredReceiverAsync(ids[0], fixture.Options());
        using (var stillLimited = await AnnounceAsync(receiver, Body(Guid.NewGuid(), NewToken())))
        {
            Assert.Equal((HttpStatusCode)429, stillLimited.StatusCode);
        }

        await Admin.AcceptDiscoveredReceiverAsync(
            ids[1],
            new AcceptDiscoveredReceiverCommand { Name = "Frees a slot", Role = string.Empty },
            fixture.Options());
        using var freed = await AnnounceAsync(receiver, Body(Guid.NewGuid(), NewToken()));
        Assert.Equal(HttpStatusCode.OK, freed.StatusCode);
    }

    [Theory]
    [InlineData("installation_empty", "installation_id")]
    [InlineData("token_short", "proposed_token")]
    [InlineData("token_long", "proposed_token")]
    [InlineData("token_charset", "proposed_token")]
    [InlineData("harness_name_empty", "harness.name")]
    [InlineData("harness_name_long", "harness.name")]
    [InlineData("harness_name_control", "harness.name")]
    [InlineData("harness_version_long", "harness.version")]
    [InlineData("receiver_name_empty", "receiver.name")]
    [InlineData("host_long", "host")]
    [InlineData("suggested_name_control", "suggested_name")]
    [InlineData("entry_type_upper", "entry_type")]
    [InlineData("entry_type_long", "entry_type")]
    [InlineData("capabilities_many", "capabilities")]
    [InlineData("capabilities_empty_item", "capabilities")]
    [InlineData("capabilities_long_item", "capabilities")]
    public async Task Invalid_announce_fields_are_rejected_with_the_field(string variant, string field)
    {
        var team = await NewTeamAsync();
        var (_, token) = await IssueAsync(team.TeamId);
        var body = Body(Guid.NewGuid(), NewToken());
        var harness = (Dictionary<string, object?>)body["harness"]!;
        switch (variant)
        {
            case "installation_empty": body["installation_id"] = Guid.Empty; break;
            case "token_short": body["proposed_token"] = new string('a', 42); break;
            case "token_long": body["proposed_token"] = new string('a', 129); break;
            case "token_charset": body["proposed_token"] = new string('a', 42) + "!"; break;
            case "harness_name_empty": harness["name"] = "   "; break;
            case "harness_name_long": harness["name"] = new string('h', 65); break;
            case "harness_name_control": harness["name"] = "bell\u0007"; break;
            case "harness_version_long": harness["version"] = new string('1', 65); break;
            case "receiver_name_empty": body["receiver"] = new Dictionary<string, object?> { ["name"] = "" }; break;
            case "host_long": body["host"] = new string('w', 129); break;
            case "suggested_name_control": body["suggested_name"] = "two\nlines"; break;
            case "entry_type_upper": body["entry_type"] = "ACP"; break;
            case "entry_type_long": body["entry_type"] = "a" + new string('b', 32); break;
            case "capabilities_many": body["capabilities"] = Enumerable.Range(0, 33).Select(i => $"c{i}").ToArray(); break;
            case "capabilities_empty_item": body["capabilities"] = new[] { "chat", " " }; break;
            case "capabilities_long_item": body["capabilities"] = new[] { new string('c', 65) }; break;
            default: throw new ArgumentOutOfRangeException(nameof(variant));
        }

        using var response = await AnnounceAsync(CreateClient(token), body);
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var error = await ErrorAsync(response);
        Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        Assert.Equal(field, error.Field);
        Assert.Empty((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
    }

    [Fact]
    public async Task Unknown_fields_and_missing_required_fields_are_rejected()
    {
        var team = await NewTeamAsync();
        var (_, token) = await IssueAsync(team.TeamId);
        var client = CreateClient(token);

        var unknown = Body(Guid.NewGuid(), NewToken());
        unknown["model_key"] = "sk-should-not-be-here";
        using (var response = await AnnounceAsync(client, unknown))
        {
            Assert.Equal((HttpStatusCode)422, response.StatusCode);
            var error = await ErrorAsync(response);
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            Assert.DoesNotContain("sk-should-not-be-here", error.Message);
        }

        var missing = Body(Guid.NewGuid(), NewToken());
        missing.Remove("harness");
        using (var response = await AnnounceAsync(client, missing))
        {
            Assert.Equal((HttpStatusCode)422, response.StatusCode);
            Assert.Equal(BusinessErrorCodes.ValidationError, (await ErrorAsync(response)).Code);
        }

        using (var empty = await client.PostAsync(AnnouncePath, new StringContent(string.Empty, Encoding.UTF8, "application/json")))
        {
            Assert.Equal((HttpStatusCode)422, empty.StatusCode);
        }

        Assert.Empty((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
    }

    [Fact]
    public async Task Strings_are_trimmed_and_entry_type_defaults_to_acp()
    {
        var team = await NewTeamAsync();
        var (_, token) = await IssueAsync(team.TeamId);
        var body = new Dictionary<string, object?>
        {
            ["installation_id"] = Guid.NewGuid(),
            ["proposed_token"] = "  " + NewToken() + "  ",
            ["harness"] = new Dictionary<string, object?> { ["name"] = "  Codex  ", ["version"] = "   " },
            ["capabilities"] = new[] { " tools ", "chat", "tools" }
        };

        using var response = await AnnounceAsync(CreateClient(token), body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var listed = Assert.Single((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
        Assert.Equal("Codex", listed.HarnessName);
        Assert.Null(listed.HarnessVersion);
        Assert.Null(listed.ReceiverName);
        Assert.Equal("acp", listed.EntryType);
        Assert.Equal(new[] { "chat", "tools" }, listed.Capabilities);
    }

    [Fact]
    public async Task A_proposed_token_may_not_be_a_receiver_credential()
    {
        var team = await NewTeamAsync();
        var otherTeam = await NewTeamAsync();
        var (_, token) = await IssueAsync(team.TeamId);
        var (_, foreign) = await IssueAsync(otherTeam.TeamId);
        var client = CreateClient(token);

        foreach (var proposed in new[] { token, foreign })
        {
            using var response = await AnnounceAsync(client, Body(Guid.NewGuid(), proposed));
            Assert.Equal((HttpStatusCode)422, response.StatusCode);
            var error = await ErrorAsync(response);
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            Assert.Equal("proposed_token", error.Field);
        }

        Assert.Empty((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers);
    }

    [Fact]
    public async Task Accept_is_atomic_and_refuses_a_digest_already_in_use()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var teamId = world.Team.TeamId;
        var (_, token) = await IssueAsync(teamId);
        var receiver = CreateClient(token);

        // Two installations proposing the same token: only the first can bind it.
        var shared = NewToken();
        var first = await AnnounceIdAsync(receiver, Body(Guid.NewGuid(), shared));
        var second = await AnnounceIdAsync(receiver, Body(Guid.NewGuid(), shared));
        await Admin.AcceptDiscoveredReceiverAsync(
            first,
            new AcceptDiscoveredReceiverCommand { Name = "Bound", Role = string.Empty },
            fixture.Options());

        var agentsBefore = (await Admin.GetTeamAgentsAsync(teamId)).Agents.Count;
        var connectorsBefore = (await Admin.GetTeamConnectorsAsync(teamId)).Connectors.Count;
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AcceptDiscoveredReceiverAsync(
            second,
            new AcceptDiscoveredReceiverCommand { Name = "Clash", Role = string.Empty },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.DiscoveryConflict, conflict.Code);

        // A manually issued access token counts as in use too.
        var manual = await AnnounceIdAsync(receiver, Body(Guid.NewGuid(), world.Lead.Token));
        var manualConflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AcceptDiscoveredReceiverAsync(
            manual,
            new AcceptDiscoveredReceiverCommand { Name = "Clash", Role = string.Empty },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.DiscoveryConflict, manualConflict.Code);

        // Nothing half-created; both records still wait.
        Assert.Equal(agentsBefore, (await Admin.GetTeamAgentsAsync(teamId)).Agents.Count);
        Assert.Equal(connectorsBefore, (await Admin.GetTeamConnectorsAsync(teamId)).Connectors.Count);
        var waiting = (await Admin.GetDiscoveredReceiversAsync(teamId)).Receivers.Select(item => item.DiscoveryId).ToHashSet();
        Assert.Contains(second, waiting);
        Assert.Contains(manual, waiting);

        var invalid = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AcceptDiscoveredReceiverAsync(
            second,
            new AcceptDiscoveredReceiverCommand { Name = "Clash", Role = "boss" },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
        Assert.Equal("role", invalid.Details?["field"]?.ToString());

        var missing = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AcceptDiscoveredReceiverAsync(
            Guid.NewGuid(),
            new AcceptDiscoveredReceiverCommand { Name = "Ghost", Role = string.Empty },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.NotFound, missing.Code);
    }

    [Fact]
    public async Task Accept_respects_the_team_member_limit()
    {
        var team = await NewTeamAsync();
        for (var index = 0; index < 16; index++)
        {
            await Admin.CreateAgentAsync(
                team.TeamId,
                new CreateAgentCommand { Name = $"Member {index}", Role = string.Empty, Responsibilities = string.Empty },
                fixture.Options());
        }

        var (_, token) = await IssueAsync(team.TeamId);
        var discoveryId = await AnnounceIdAsync(CreateClient(token), Body(Guid.NewGuid(), NewToken()));
        var full = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "Seventeenth", Role = string.Empty },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, full.Code);
        Assert.Empty((await Admin.GetTeamConnectorsAsync(team.TeamId)).Connectors);
        Assert.Equal(DiscoveryStatuses.Pending, Assert.Single((await Admin.GetDiscoveredReceiversAsync(team.TeamId)).Receivers).Status);
    }

    [Fact]
    public async Task Historical_and_active_branch_clones_do_not_consume_ordinary_friend_slots()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var teamId = world.Team.TeamId;
        var project = world.Project;
        var queries = fixture.GetService<IQueryService>();
        var source = (await queries.GetMembersAsync(project.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        for (var index = 0; index < 16; index++)
        {
            var clone = (await Admin.CreateFriendCloneAsync(project.ProjectId, new CreateFriendCloneCommand
            {
                SourceMembershipId = source.MembershipId,
                BranchId = project.ActiveBranchId!.Value,
                ExpectedBranchRevision = project.BranchRevision,
                Name = $"Temporary friend {index}"
            }, fixture.Options())).Data;
            if (index == 0)
                await Admin.RemoveProjectMemberAsync(project.ProjectId, clone.AgentId, fixture.Options());
        }

        Assert.Equal(2, (await Admin.GetTeamAgentsAsync(teamId)).Agents.Count);
        var manual = (await Admin.CreateAgentAsync(teamId, new CreateAgentCommand
        {
            Name = "Manual friend", Role = string.Empty, Responsibilities = string.Empty
        }, fixture.Options())).Data;
        await Admin.AddProjectMembersAsync(project.ProjectId,
            new AddProjectMembersCommand { AgentIds = [manual.AgentId] }, fixture.Options());

        var (_, token) = await IssueAsync(teamId);
        var discoveryId = await AnnounceIdAsync(CreateClient(token), Body(Guid.NewGuid(), NewToken()));
        var accepted = (await Admin.AcceptDiscoveredReceiverAsync(discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "Discovered friend", Role = string.Empty }, fixture.Options())).Data;
        await Admin.InviteProjectMembersAsync(project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = accepted.Agent.AgentId, ConnectorId = accepted.Connector.ConnectorId }]
        }, fixture.Options());

        Assert.Equal(4, (await Admin.GetTeamAgentsAsync(teamId)).Agents.Count);
        var members = (await queries.GetMembersAsync(project.ProjectId)).Members;
        Assert.Equal(4, members.Count(member => member.ScopeBranchId is null));
        Assert.Equal(15, members.Count(member => member.ScopeBranchId is not null));
    }

    [Fact]
    public async Task Accepting_with_a_custom_role_takes_its_permissions_and_an_undefined_role_is_rejected()
    {
        var team = await NewTeamAsync();
        var custom = (await Admin.CreateTeamRoleAsync(
            team.TeamId,
            new CreateTeamRoleCommand { DisplayName = "斥候", Prompt = string.Empty, Permissions = [PermissionNames.MessagesSend] },
            fixture.Options())).Data;
        var (_, token) = await IssueAsync(team.TeamId);
        var discoveryId = await AnnounceIdAsync(CreateClient(token), Body(Guid.NewGuid(), NewToken()));

        var undefined = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "Scout", Role = "custom-00000000" },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, undefined.Code);
        Assert.Equal("role", undefined.Details?["field"]);

        var accepted = await Admin.AcceptDiscoveredReceiverAsync(
            discoveryId,
            new AcceptDiscoveredReceiverCommand { Name = "Scout", Role = custom.RoleKey },
            fixture.Options());
        Assert.Equal(custom.RoleKey, accepted.Data.Agent.Role);
        Assert.Equal("斥候", accepted.Data.Agent.RoleDisplayName);
        Assert.Equal(new[] { PermissionNames.MessagesSend }, accepted.Data.Agent.Permissions);
    }

    [Fact]
    public async Task Issue_replay_returns_no_plaintext_and_none_is_stored()
    {
        var team = await NewTeamAsync();
        var options = fixture.Options();
        var command = new IssueReceiverCredentialCommand { Label = "Replay" };

        var first = await Admin.IssueReceiverCredentialAsync(team.TeamId, command, options);
        var token = first.Data.Token;
        Assert.NotNull(token);
        Assert.StartsWith("hhr_", token);
        Assert.Equal(47, token!.Length);
        Assert.Matches("^hhr_[A-Za-z0-9_-]{43}$", token);

        var replay = await Admin.IssueReceiverCredentialAsync(team.TeamId, command, options);
        Assert.Equal(first.CommandId, replay.CommandId);
        Assert.Equal(first.Data.Credential.CredentialId, replay.Data.Credential.CredentialId);
        Assert.Null(replay.Data.Token);
        Assert.Single((await Admin.GetReceiverCredentialsAsync(team.TeamId)).Credentials);

        foreach (var file in Directory.GetFiles(fixture.DataDirectory, "*", SearchOption.AllDirectories))
        {
            var bytes = ReadShared(file);
            Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(token)) < 0, $"Credential plaintext found in {Path.GetFileName(file)}");
        }

        var blank = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => IssueAsync(team.TeamId, "   "));
        Assert.Equal("label", blank.Details?["field"]?.ToString());
        var tooLong = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => IssueAsync(team.TeamId, new string('l', 65)));
        Assert.Equal("label", tooLong.Details?["field"]?.ToString());
    }

    [Fact]
    public async Task Model_key_endpoint_is_gone_and_meta_advertises_discovery()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using (var response = await world.Lead.Client.GetAsync("/api/v1/connector/secrets/DEEPSEEK_API_KEY"))
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        var entries = meta.RootElement.GetProperty("data").GetProperty("entries");
        Assert.True(entries.GetProperty("receiver_discovery").GetBoolean());
        Assert.False(entries.TryGetProperty("connector_secrets", out _));
        Assert.Equal(0, CountRows("sqlite_master", ("name", "connector_secrets")));
    }

    private async Task<TeamView> NewTeamAsync()
    {
        var team = await Admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Discovery " + Guid.NewGuid().ToString("N")[..8] },
            fixture.Options());
        return team.Data;
    }

    private async Task<(ReceiverCredentialView Credential, string Token)> IssueAsync(Guid teamId, string label = "This PC")
    {
        var result = await Admin.IssueReceiverCredentialAsync(
            teamId,
            new IssueReceiverCredentialCommand { Label = label },
            fixture.Options());
        return (result.Data.Credential, result.Data.Token ?? throw new InvalidOperationException("No plaintext credential."));
    }

    private HttpClient CreateClient(string token) => fixture.CreateClient(token);

    private static string NewToken() => new AccessTokenGenerator().CreateToken();

    private static Dictionary<string, object?> Body(
        Guid installationId,
        string proposedToken,
        string harnessVersion = "0.2.1-rc.2",
        string? entryType = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["installation_id"] = installationId,
            ["proposed_token"] = proposedToken,
            ["harness"] = new Dictionary<string, object?> { ["name"] = "DeepSeek Harness", ["version"] = harnessVersion },
            ["receiver"] = new Dictionary<string, object?> { ["name"] = "dsh-acp", ["version"] = "0.1.0" },
            ["host"] = "WSL Ubuntu-24.04 @ DESKTOP-01",
            ["suggested_name"] = "DeepSeek",
            ["capabilities"] = new[] { "tools", "chat" }
        };
        if (entryType is not null)
        {
            body["entry_type"] = entryType;
        }

        return body;
    }

    private static Task<HttpResponseMessage> AnnounceAsync(HttpClient client, Dictionary<string, object?> body) =>
        client.PostAsync(
            AnnouncePath,
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private static async Task<Guid> AnnounceIdAsync(HttpClient client, Dictionary<string, object?> body)
    {
        using var response = await AnnounceAsync(client, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"announce failed: {(int)response.StatusCode} {text}");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("data").GetProperty("discovery_id").GetGuid();
    }

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }

    private static async Task<(string? Code, string? Field, string Message)> ErrorAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        string? field = null;
        if (error.TryGetProperty("details", out var details) &&
            details.ValueKind == JsonValueKind.Object &&
            details.TryGetProperty("field", out var value))
        {
            field = value.GetString();
        }

        return (error.GetProperty("code").GetString(), field, error.GetProperty("message").GetString() ?? string.Empty);
    }

    private long CountRows(string table, (string Column, object Value)? where = null)
    {
        var path = fixture.GetService<HarnessHubServerOptions>().ResolveDatabasePath();
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = where is null
            ? $"select count(*) from {table}"
            : $"select count(*) from {table} where {where.Value.Column} = $value";
        if (where is not null)
        {
            command.Parameters.AddWithValue("$value", where.Value.Value.ToString());
        }

        return (long)command.ExecuteScalar()!;
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
