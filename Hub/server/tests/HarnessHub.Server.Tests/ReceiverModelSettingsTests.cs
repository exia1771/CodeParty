using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverModelSettingsTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-model-settings/sync";
    private const string IntentEndpoint = "/api/v1/receiver-model-settings/intent";
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task No_project_friend_renews_and_syncs_without_consuming_seq_or_creating_work()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        var empty = await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId);
        Assert.Null(empty.Catalog);
        Assert.False(empty.Online);
        var catalog = Catalog(new Model("fixed-model", ["high", ""]));
        using (var missingLease = await SyncAsync(receiver, catalog)) Assert.Equal(HttpStatusCode.Conflict, missingLease.StatusCode);
        await RenewAsync(receiver, 1);
        var first = await AcceptSyncAsync(receiver, catalog);
        Assert.True(first.Online);
        Assert.Equal(receiver.ConnectorId, first.ConnectorId);
        Assert.Equal(receiver.InstanceId, first.ReceiverInstanceId);
        Assert.Null(first.Desired);
        Assert.Null(first.Receipt);
        Assert.Equal(0, first.Revision);
        await AcceptSyncAsync(receiver, catalog);
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var lease = session.QueryNoTracking<ReceiverLease>().Single(item => item.ConnectorId == receiver.ConnectorId);
        Assert.Equal(1, lease.MaxSeq);
        Assert.Empty(session.QueryNoTracking<ProjectMember>().Where(item => item.AgentId == receiver.AgentId));
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverModelSettings);
    }

    [Fact]
    public async Task Intent_read_checks_current_lease_and_leaves_the_first_catalog_unpublished()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        var uri = $"{IntentEndpoint}?receiver_instance_id={receiver.InstanceId:D}";
        using (var missingLease = await client.GetAsync(uri)) Assert.Equal(HttpStatusCode.Conflict, missingLease.StatusCode);
        await RenewAsync(receiver, 1);
        using (var wrongInstance = await client.GetAsync($"{IntentEndpoint}?receiver_instance_id={Guid.NewGuid():D}"))
            Assert.Equal(HttpStatusCode.Conflict, wrongInstance.StatusCode);
        var unrelated = await CreateAsync();
        using var unrelatedClient = unrelated.Client;
        await RenewAsync(unrelated, 1);
        using (var wrongConnector = await unrelatedClient.GetAsync(uri))
            Assert.Equal(HttpStatusCode.Conflict, wrongConnector.StatusCode);

        await using (var writer = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            using var response = await client.GetAsync(uri).WaitAsync(TimeSpan.FromSeconds(5));
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var data = document.RootElement.GetProperty("data");
            Assert.False(data.TryGetProperty("catalog", out _));
            Assert.False(data.TryGetProperty("receipt", out _));
            Assert.False(data.TryGetProperty("route_overrides", out _));
            var intent = data.Deserialize<ReceiverModelSettingsIntentView>(HarnessJson.Options)!;
            Assert.Equal(receiver.ConnectorId, intent.ConnectorId);
            Assert.Equal(receiver.InstanceId, intent.ReceiverInstanceId);
            Assert.Equal(0, intent.Revision);
            Assert.Null(intent.Desired);
        }

        Assert.Null((await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId)).Catalog);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverModelSettingsIntentRead);

        var native = new ReceiverNativeModelDefault { ModelId = "observed-model", ReasoningEffort = "high" };
        using var published = await client.PostAsync(Endpoint,
            Body(new ReceiverModelSettingsSync { ReceiverInstanceId = receiver.InstanceId, NativeDefault = native }));
        published.EnsureSuccessStatusCode();
        var catalog = (await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId)).Catalog!;
        Assert.Equal(native, catalog.NativeDefault);
        Assert.Equal(Catalog().Version, catalog.Version);
        Assert.Empty(catalog.Models);
    }

    [Fact]
    public async Task Intent_capability_is_advertised_only_to_opted_in_meta_clients()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        using (var legacy = await client.GetAsync("/api/v1/meta"))
        {
            legacy.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync());
            Assert.False(document.RootElement.GetProperty("data").GetProperty("entries")
                .TryGetProperty("receiver_model_settings_intent_read", out _));
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        request.Headers.Add(DesktopProtocol.ReceiverModelSettingsIntentReadHeader, DesktopProtocol.Version);
        using (var optedIn = await client.SendAsync(request))
        {
            optedIn.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await optedIn.Content.ReadAsStringAsync());
            Assert.True(document.RootElement.GetProperty("data").GetProperty("entries")
                .GetProperty("receiver_model_settings_intent_read").GetBoolean());
        }

        using var desktopClient = fixture.CreateClient(ServerTestFixture.DesktopToken);
        using var legacyProbe = new HttpRequestMessage(HttpMethod.Get, DesktopProtocol.Path + "/connection");
        legacyProbe.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        using (var legacyDesktop = await desktopClient.SendAsync(legacyProbe))
        {
            legacyDesktop.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await legacyDesktop.Content.ReadAsStringAsync());
            Assert.False(document.RootElement.GetProperty("meta").GetProperty("entries")
                .TryGetProperty("receiver_model_settings_intent_read", out _));
        }

        await using var desktop = new RemoteServiceFactory(new DesktopConnectionOptions
            { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, desktopClient);
        Assert.True((await desktop.ProbeAsync()).Meta.Entries.ReceiverModelSettingsIntentRead);
    }

    [Fact]
    public async Task Unchanged_model_sync_reads_the_latest_intent_while_the_writer_is_in_use()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = Catalog(new Model("fixed-model", ["high"]));
        await AcceptSyncAsync(receiver, catalog);
        await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog), fixture.Options());
        var receipt = Receipt(1, "applied", applied: 1);
        await AcceptSyncAsync(receiver, catalog, receipt);

        await using var writer = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var current = await AcceptSyncAsync(receiver, catalog, receipt).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, current.Desired!.Revision);
        Assert.Equal("applied", current.Receipt!.State);
    }

    [Fact]
    public async Task Catalog_hash_matches_cross_language_vector_and_ignores_model_and_effort_order()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = new ReceiverModelCatalog
        {
            Version = "3f677ccc14ef418978fddeb12c6d3059e9f033f667aba22fa46dfb318b85e9ff",
            Models = [new() { ModelId = "test-模型", ReasoningEfforts = ["high", "", "medium"] },
                new() { ModelId = "test-a", ReasoningEfforts = [] }]
        };
        var first = await AcceptSyncAsync(receiver, catalog);
        var second = await AcceptSyncAsync(receiver, catalog with { Models = catalog.Models.Reverse()
            .Select(model => model with { ReasoningEfforts = model.ReasoningEfforts.Reverse().ToArray() }).ToArray() });
        Assert.Equal(catalog.Version, first.Catalog!.Version);
        Assert.Equal(JsonSerializer.Serialize(first.Catalog, HarnessJson.Options), JsonSerializer.Serialize(second.Catalog, HarnessJson.Options));
        Assert.Equal("test-a", first.Catalog.Models[0].ModelId);
    }

    [Fact]
    public async Task Desktop_request_is_cas_idempotent_and_applied_requires_a_matching_native_receipt()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = Catalog(new Model("fixed-model", ["high", "low"]));
        await AcceptSyncAsync(receiver, catalog);
        var command = Request(catalog);
        var options = fixture.Options();
        var result = await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, command, options);
        Assert.Equal(1, result.Data.Revision);
        Assert.Equal("high", result.Data.Desired!.ReasoningEffort);
        Assert.Null(result.Data.Receipt);
        Assert.Equal(result.CommandId, (await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, command, options)).CommandId);
        var changedKey = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, command with { ReasoningEffort = "low" }, options));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, changedKey.Code);
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, command, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);
        var response = await AcceptSyncAsync(receiver, catalog, Receipt(1, "applied", applied: 2));
        Assert.Equal("applied", response.Receipt!.State);
        Assert.Equal(2, response.Receipt.AppliedRoutes);
        var next = await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog, 1, "low"), fixture.Options());
        Assert.Equal(2, next.Data.Revision);
        Assert.Null(next.Data.Receipt);
        var late = await AcceptSyncAsync(receiver, catalog, Receipt(1, "applied", applied: 2));
        Assert.Equal(2, late.Desired!.Revision);
        Assert.Null(late.Receipt);
    }

    [Fact]
    public async Task Busy_partial_and_no_session_receipts_do_not_claim_applied()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = Catalog(new Model("fixed-model", ["high"]));
        await AcceptSyncAsync(receiver, catalog);
        await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog), fixture.Options());
        foreach (var receipt in new[] { Receipt(1, "pending"), Receipt(1, "deferred", pending: 2), Receipt(1, "applying", applied: 1, pending: 1) })
        {
            var current = await AcceptSyncAsync(receiver, catalog, receipt);
            Assert.Equal(receipt.State, current.Receipt!.State);
            Assert.Equal(receipt.PendingRoutes, current.Receipt.PendingRoutes);
        }
        foreach (var receipt in new[] { Receipt(1, "applied"), Receipt(1, "applied", applied: 1, pending: 1), Receipt(1, "applying", pending: -1),
            Receipt(1, "applied", applied: 10001), Receipt(1, "failed"), Receipt(1, "failed") with { ErrorCode = "PRIVATE_RAW_NATIVE_ERROR" },
            Receipt(1, "deferred") with { ErrorCode = "unavailable" }, Receipt(1, "applied", applied: 1) with { ModelId = "other-model" },
            Receipt(1, "applied", applied: 1) with { ReasoningEffort = "other-effort" }, Receipt(1, "unknown") })
        {
            using var response = await SyncAsync(receiver, catalog, receipt);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.DoesNotContain("PRIVATE_RAW_NATIVE_ERROR", await response.Content.ReadAsStringAsync());
        }
        using var future = await SyncAsync(receiver, catalog, Receipt(2, "applied", applied: 1));
        Assert.Equal(HttpStatusCode.Conflict, future.StatusCode);
        Assert.Equal("applying", (await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId)).Receipt!.State);
    }

    [Fact]
    public async Task Empty_effort_and_no_effort_models_have_distinct_valid_selections()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = Catalog(new Model("fixed-model", [""]), new Model("plain-model", []));
        await AcceptSyncAsync(receiver, catalog);
        var selected = await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog, effort: ""), fixture.Options());
        Assert.Equal("", selected.Data.Desired!.ReasoningEffort);
        var wrongNull = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog, 1, null), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, wrongNull.Code);
        var plain = await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog, 1, null) with { ModelId = "plain-model" }, fixture.Options());
        Assert.Null(plain.Data.Desired!.ReasoningEffort);
        Assert.Equal(2, plain.Data.Revision);
    }

    [Fact]
    public async Task Changed_catalog_preserves_desired_and_allows_explicit_catalog_changed_failure()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = Catalog(new Model("fixed-model", ["high"]));
        await AcceptSyncAsync(receiver, catalog);
        await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog), fixture.Options());
        await AcceptSyncAsync(receiver, catalog, Receipt(1, "applied", applied: 1));
        var withdrawn = Catalog();
        var result = await AcceptSyncAsync(receiver, withdrawn);
        Assert.Empty(result.Catalog!.Models);
        Assert.Equal("fixed-model", result.Desired!.ModelId);
        Assert.Null(result.Receipt);
        using (var falseSuccess = await SyncAsync(receiver, withdrawn, Receipt(1, "applied", applied: 1)))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, falseSuccess.StatusCode);
        var failed = await AcceptSyncAsync(receiver, withdrawn, Receipt(1, "failed") with { ErrorCode = "catalog_changed" });
        Assert.Equal("catalog_changed", failed.Receipt!.ErrorCode);
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog, 1), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, conflict.Code);
    }

    [Fact]
    public async Task Receiver_restart_discards_old_receipt_but_preserves_intent_until_new_ack()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = Catalog(new Model("fixed-model", ["high"]));
        await AcceptSyncAsync(receiver, catalog);
        await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog), fixture.Options());
        await AcceptSyncAsync(receiver, catalog, Receipt(1, "applied", applied: 1));
        var replacement = receiver with { InstanceId = Guid.NewGuid(), StartedAt = receiver.StartedAt.AddSeconds(1) };
        await RenewAsync(replacement, 1);
        var between = await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId);
        Assert.False(between.Online);
        Assert.Null(between.Receipt);
        using (var stale = await SyncAsync(receiver, catalog)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var staleIntent = await client.GetAsync($"{IntentEndpoint}?receiver_instance_id={receiver.InstanceId:D}"))
            Assert.Equal(HttpStatusCode.Conflict, staleIntent.StatusCode);
        using (var intentRead = await client.GetAsync($"{IntentEndpoint}?receiver_instance_id={replacement.InstanceId:D}"))
        {
            intentRead.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await intentRead.Content.ReadAsStringAsync());
            var intent = document.RootElement.GetProperty("data").Deserialize<ReceiverModelSettingsIntentView>(HarnessJson.Options)!;
            Assert.Equal(replacement.InstanceId, intent.ReceiverInstanceId);
            Assert.Equal(1, intent.Desired!.Revision);
        }
        var current = await AcceptSyncAsync(replacement, null);
        Assert.True(current.Online);
        Assert.Equal(replacement.InstanceId, current.ReceiverInstanceId);
        Assert.Equal(1, current.Desired!.Revision);
        Assert.Equal(catalog.Version, current.Catalog!.Version);
        Assert.Null(current.Receipt);
        Assert.Equal("applied", (await AcceptSyncAsync(replacement, null, Receipt(1, "applied", applied: 1))).Receipt!.State);
    }

    [Fact]
    public async Task Lease_expiry_release_and_token_revocation_disable_submissions()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var catalog = Catalog(new Model("fixed-model", ["high"]));
        await AcceptSyncAsync(receiver, catalog);
        try
        {
            fixture.Clock.Offset = TimeSpan.FromMinutes(10);
            Assert.False((await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId)).Online);
            using var expired = await SyncAsync(receiver, catalog);
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
            var failure = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ResourceBusy, failure.Code);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        await Admin.RevokeAccessTokenAsync(receiver.AccessTokenId, fixture.Options());
        Assert.False((await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId)).Online);
        using var revoked = await SyncAsync(receiver, catalog);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Revoked_target_and_archived_friend_cannot_replay_desktop_success()
    {
        foreach (var archiveFriend in new[] { false, true })
        {
            var receiver = await CreateAsync();
            using var client = receiver.Client;
            await RenewAsync(receiver, 1);
            var catalog = Catalog(new Model("fixed-model", ["high"]));
            await AcceptSyncAsync(receiver, catalog);
            var command = Request(catalog);
            var options = fixture.Options();
            await Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, command, options);
            if (archiveFriend)
                await Admin.UpdateAgentAsync(receiver.AgentId, new UpdateAgentCommand { ExpectedVersion = 1, Archived = true }, fixture.Options());
            else await Admin.RevokeConnectorAsync(receiver.ConnectorId, fixture.Options());
            var replay = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, command, options));
            Assert.Equal(BusinessErrorCodes.TokenRevoked, replay.Code);
            using var unauthorized = await SyncAsync(receiver, catalog);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }
    }

    [Fact]
    public async Task Unauthorized_cross_instance_and_remote_admin_attempts_are_rejected()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        var other = await CreateAsync();
        using var otherClient = other.Client;
        var catalog = Catalog(new Model("fixed-model", ["high"]));
        using (var anonymous = await fixture.Client.PostAsync(Endpoint, Body(new ReceiverModelSettingsSync { ReceiverInstanceId = receiver.InstanceId, Catalog = catalog })))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await RenewAsync(receiver, 1);
        await RenewAsync(other, 1);
        using (var foreign = await SyncAsync(receiver with { InstanceId = other.InstanceId }, catalog))
            Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
        await AcceptSyncAsync(receiver, catalog);
        await AcceptSyncAsync(other, Catalog(new Model("other-model", [])));
        Assert.Equal("fixed-model", (await Admin.GetReceiverModelSettingsAsync(receiver.ConnectorId)).Catalog!.Models[0].ModelId);
        Assert.Equal("other-model", (await Admin.GetReceiverModelSettingsAsync(other.ConnectorId)).Catalog!.Models[0].ModelId);
        var authenticator = fixture.GetService<HarnessHub.Application.Services.IConnectorAuthenticator>();
        var principal = await authenticator.AuthenticateAsync(receiver.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetReceiverModelSettingsAsync(other.ConnectorId));
            Assert.Equal(BusinessErrorCodes.Forbidden, denied.Code);
            var write = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverModelSettingsAsync(receiver.ConnectorId, Request(catalog), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.Forbidden, write.Code);
        }
    }

    [Fact]
    public async Task Malformed_catalogs_and_json_never_expose_supplied_private_values()
    {
        var receiver = await CreateAsync();
        using var client = receiver.Client;
        await RenewAsync(receiver, 1);
        var good = Catalog(new Model("fixed-model", ["high"]));
        foreach (var catalog in new[] {
            good with { Version = "bad-private-hash" },
            good with { Models = [new() { ModelId = "", ReasoningEfforts = [] }] },
            good with { Models = [new() { ModelId = "PRIVATE\nMODEL", ReasoningEfforts = [] }] },
            good with { Models = [good.Models[0], good.Models[0]] },
            good with { Models = [new() { ModelId = "fixed-model", ReasoningEfforts = ["high", "high"] }] },
            good with { Models = Enumerable.Repeat(good.Models[0], 33).ToArray() },
            good with { Models = [new() { ModelId = new string('m', 513), ReasoningEfforts = [] }] },
            good with { Models = [new() { ModelId = "fixed-model", ReasoningEfforts = [new string('e', 65)] }] },
            good with { Models = [new() { ModelId = "fixed-model", ReasoningEfforts = ["PRIVATE\u0085EFFORT"] }] },
        })
        {
            using var result = await SyncAsync(receiver, catalog);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, result.StatusCode);
            Assert.DoesNotContain("PRIVATE", await result.Content.ReadAsStringAsync());
        }
        using var unknownField = await client.PostAsync(Endpoint, new StringContent("{\"receiver_instance_id\":\"" + receiver.InstanceId + "\",\"catalog\":{},\"token\":\"PRIVATE_RAW_TOKEN\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownField.StatusCode);
        Assert.DoesNotContain("PRIVATE", await unknownField.Content.ReadAsStringAsync());
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains("PRIVATE", StringComparison.Ordinal));
    }

    private async Task<Receiver> CreateAsync()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Model settings fixture" }, fixture.Options())).Data;
        await fixture.EnsureRoleAsync(team.TeamId, "developer");
        var agent = (await Admin.CreateAgentAsync(team.TeamId, new CreateAgentCommand { Name = "Fixed receiver", Role = "developer", Responsibilities = "Fixed test role" }, fixture.Options())).Data;
        var connector = (await Admin.CreateConnectorAsync(agent.AgentId, new CreateConnectorCommand { EntryType = "http", ProjectAllowlist = [] }, fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data;
        return new Receiver(agent.AgentId, connector.ConnectorId, token.AccessTokenId, token.Token!, fixture.CreateClient(token.Token!), Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
    }

    private async Task RenewAsync(Receiver receiver, long seq)
    {
        using var response = await fixture.PostCommandRawAsync(receiver.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand { InstallationId = receiver.InstallationId, ReceiverInstanceId = receiver.InstanceId,
                InstanceStartedAt = receiver.StartedAt, Seq = seq, TtlSeconds = 120 }, HarnessJson.Options), ReceiverKeys.Renew(receiver.InstanceId, seq));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<ReceiverModelSettingsView> AcceptSyncAsync(Receiver receiver, ReceiverModelCatalog? catalog, ReceiverModelReceipt? receipt = null)
    {
        using var response = await SyncAsync(receiver, catalog, receipt);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var document = JsonDocument.Parse(text);
        Assert.True(document.RootElement.TryGetProperty("request_id", out _));
        return document.RootElement.GetProperty("data").Deserialize<ReceiverModelSettingsView>(HarnessJson.Options)!;
    }

    private Task<HttpResponseMessage> SyncAsync(Receiver receiver, ReceiverModelCatalog? catalog, ReceiverModelReceipt? receipt = null) =>
        receiver.Client.PostAsync(Endpoint, Body(new ReceiverModelSettingsSync { ReceiverInstanceId = receiver.InstanceId, Catalog = catalog, Receipt = receipt }));
    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value, HarnessJson.Options), Encoding.UTF8, "application/json");
    private static RequestReceiverModelSettingsCommand Request(ReceiverModelCatalog catalog, long revision = 0, string? effort = "high") =>
        new() { ExpectedCatalogVersion = catalog.Version, ExpectedRevision = revision, ModelId = "fixed-model", ReasoningEffort = effort };
    private static ReceiverModelReceipt Receipt(long revision, string state, int applied = 0, int pending = 0) =>
        new() { Revision = revision, State = state, ModelId = "fixed-model", ReasoningEffort = "high", AppliedRoutes = applied, PendingRoutes = pending };

    private sealed record Model(string Id, string[] Efforts);
    private static ReceiverModelCatalog Catalog(params Model[] entries)
    {
        var text = new StringBuilder("receiver-model-settings-v1\n").Append(entries.Length.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var model in entries.OrderBy(model => model.Id, StringComparer.Ordinal))
        {
            Part(model.Id); text.Append(model.Efforts.Length.ToString(CultureInfo.InvariantCulture)).Append(':');
            foreach (var effort in model.Efforts.OrderBy(value => value, StringComparer.Ordinal)) Part(effort);
        }
        return new ReceiverModelCatalog { Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))),
            Models = entries.Select(model => new ReceiverModelOption { ModelId = model.Id, ReasoningEfforts = model.Efforts }).ToArray() };
        void Part(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }

    private sealed record Receiver(Guid AgentId, Guid ConnectorId, Guid AccessTokenId, string Token, HttpClient Client,
        Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt);
}
