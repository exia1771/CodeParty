using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>
/// Optional provider on model catalogs, selections, receipts and route overrides (receiver-model-settings.md §Provider):
/// identity is (provider, model_id); provider-less catalogs keep the v1 hash and old JSON shapes.
/// </summary>
public sealed class ReceiverModelProviderTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-model-settings/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Friend_level_switch_carries_the_provider_and_receipts_must_match_it()
    {
        var setup = await SetupAsync();
        using (var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta"))
            Assert.True(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_model_providers").GetBoolean());

        // The same model id under two providers plus one provider-less entry.
        var catalog = Catalog(("deepseek", "deepseek-chat", ["high"]), ("openrouter", "deepseek-chat", ["high"]), (null, "local-model", []));
        var synced = await AcceptSyncAsync(setup, catalog, supports: null);
        Assert.Equal(catalog.Version, synced.Catalog!.Version);
        Assert.Equal([null, "deepseek", "openrouter"], synced.Catalog.Models.Select(model => model.Provider));

        var view = (await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
        {
            ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 0, Provider = "openrouter", ModelId = "deepseek-chat", ReasoningEffort = "high"
        }, fixture.Options())).Data;
        Assert.Equal(("openrouter", "deepseek-chat"), (view.Desired!.Provider, view.Desired.ModelId));

        // Missing or wrong provider is not the same model.
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId,
            new RequestReceiverModelSettingsCommand { ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 1, ModelId = "deepseek-chat", ReasoningEffort = "high" }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId,
            new RequestReceiverModelSettingsCommand { ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 1, Provider = "other", ModelId = "deepseek-chat", ReasoningEffort = "high" }, fixture.Options()));

        var wrongProvider = new ReceiverModelReceipt { Revision = 1, State = "applied", Provider = "deepseek", ModelId = "deepseek-chat", ReasoningEffort = "high", AppliedRoutes = 1 };
        using (var rejected = await SyncAsync(setup, catalog, null, receipt: wrongProvider)) Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        var accepted = await AcceptSyncAsync(setup, catalog, null, receipt: wrongProvider with { Provider = "openrouter" });
        Assert.Equal("openrouter", accepted.Receipt!.Provider);

        // A provider-less entry still switches without one.
        var local = (await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
            { ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 1, ModelId = "local-model" }, fixture.Options())).Data;
        Assert.Null(local.Desired!.Provider);
    }

    [Fact]
    public async Task Catalog_rules_reject_bad_providers_and_keep_v1_for_provider_less_catalogs()
    {
        var setup = await SetupAsync();
        var providered = Catalog(("deepseek", "deepseek-chat", []));
        foreach (var bad in new[]
        {
            providered with { Version = V1(providered) },
            Catalog(("deepseek", "a", []), ("deepseek", "a", [])),
            providered with { Models = [providered.Models[0] with { Provider = "" }] },
            providered with { Models = [providered.Models[0] with { Provider = "PRIVATE\u0001" }] },
            providered with { Models = [providered.Models[0] with { Provider = new string('p', 129) }] }
        })
        {
            using var rejected = await SyncAsync(setup, bad, null);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.DoesNotContain("PRIVATE", await rejected.Content.ReadAsStringAsync());
        }

        var plain = Catalog((null, "fixed-model", ["high"]));
        Assert.Equal(V1(plain), plain.Version);
        await AcceptSyncAsync(setup, plain, null);
        var desired = (await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
            { ExpectedCatalogVersion = plain.Version, ExpectedRevision = 0, ModelId = "fixed-model", ReasoningEffort = "high" }, fixture.Options())).Data.Desired!;
        // Old shapes: no "provider" key is written when there is none, so stored JSON and idempotency hashes are unchanged.
        Assert.DoesNotContain("provider", JsonSerializer.Serialize(desired, HarnessJson.Options));
        Assert.DoesNotContain("provider", JsonSerializer.Serialize(new RequestReceiverModelSettingsCommand
            { ExpectedCatalogVersion = plain.Version, ExpectedRevision = 0, ModelId = "fixed-model" }, HarnessJson.Options));
    }

    [Fact]
    public async Task Route_override_carries_the_provider_to_the_receiver_and_its_receipt()
    {
        var setup = await SetupAsync();
        var catalog = Catalog(("deepseek", "deepseek-chat", []), ("openrouter", "deepseek-chat", []));
        await AcceptSyncAsync(setup, catalog, supports: true);
        var set = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Route(setup, catalog, 0, "deepseek", "deepseek-chat"), fixture.Options())).Data;
        Assert.Equal("deepseek", set.Override!.Provider);
        Assert.Equal(("deepseek", "deepseek-chat", RouteModelSources.Override), (set.Effective.Provider, set.Effective.ModelId, set.Effective.Source));

        var listed = Assert.Single((await AcceptSyncAsync(setup, catalog, supports: true)).RouteOverrides!);
        Assert.Equal(("deepseek", "deepseek-chat"), (listed.Provider, listed.ModelId));

        var receipt = new RouteModelReceipt { ProjectId = setup.ProjectId, MembershipId = setup.MembershipId, RouteRevision = 1, State = "applied", Provider = "openrouter", ModelId = "deepseek-chat" };
        using (var rejected = await SyncAsync(setup, catalog, true, routeReceipts: [receipt])) Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        await AcceptSyncAsync(setup, catalog, true, routeReceipts: [receipt with { Provider = "deepseek" }]);
        Assert.Equal("deepseek", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt!.Provider);

        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Route(setup, catalog, 1, "deepseek", null), fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Route(setup, catalog, 1, null, "deepseek-chat"), fixture.Options()));
        var cleared = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Route(setup, catalog, 1, null, null), fixture.Options())).Data;
        Assert.Null(cleared.Override);
    }

    private sealed record Setup(Guid ProjectId, Guid MembershipId, Guid ConnectorId, HttpClient Client, Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt);

    private async Task<Setup> SetupAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
            { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var setup = new Setup(world.Project.ProjectId, members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId,
            world.Developer.Connector.ConnectorId, world.Developer.Client, Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
        using var response = await fixture.PostCommandRawAsync(setup.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand { InstallationId = setup.InstallationId, ReceiverInstanceId = setup.InstanceId,
                InstanceStartedAt = setup.StartedAt, Seq = 1, TtlSeconds = 120 }, HarnessJson.Options), ReceiverKeys.Renew(setup.InstanceId, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return setup;
    }

    private async Task<ReceiverModelSettingsView> AcceptSyncAsync(Setup setup, ReceiverModelCatalog catalog, bool? supports,
        ReceiverModelReceipt? receipt = null, IReadOnlyList<RouteModelReceipt>? routeReceipts = null)
    {
        using var response = await SyncAsync(setup, catalog, supports, receipt, routeReceipts);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("data").Deserialize<ReceiverModelSettingsView>(HarnessJson.Options)!;
    }

    private Task<HttpResponseMessage> SyncAsync(Setup setup, ReceiverModelCatalog catalog, bool? supports,
        ReceiverModelReceipt? receipt = null, IReadOnlyList<RouteModelReceipt>? routeReceipts = null) =>
        setup.Client.PostAsync(Endpoint, new StringContent(JsonSerializer.Serialize(new ReceiverModelSettingsSync
        {
            ReceiverInstanceId = setup.InstanceId, Catalog = catalog, Receipt = receipt,
            SupportsRouteOverrides = supports, SupportsBranchOverrides = supports, RouteReceipts = routeReceipts
        }, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private static RequestRouteModelOverrideCommand Route(Setup setup, ReceiverModelCatalog catalog, long revision, string? provider, string? model) => new()
    {
        MembershipId = setup.MembershipId, ExpectedConnectorId = setup.ConnectorId, ExpectedCatalogVersion = catalog.Version,
        ExpectedRouteRevision = revision, Provider = provider, ModelId = model
    };

    private static async Task ErrorAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
        Assert.Equal(code, error.Code);
    }

    /// <summary>Independent implementation of the contract hash: v1 without providers, v2 with any.</summary>
    private static ReceiverModelCatalog Catalog(params (string? Provider, string Id, string[] Efforts)[] entries)
    {
        var models = entries.Select(entry => new ReceiverModelOption { Provider = entry.Provider, ModelId = entry.Id, ReasoningEfforts = entry.Efforts }).ToArray();
        var catalog = new ReceiverModelCatalog { Version = string.Empty, Models = models };
        return catalog with { Version = models.Any(model => model.Provider is not null) ? Hash(catalog, v2: true) : V1(catalog) };
    }

    private static string V1(ReceiverModelCatalog catalog) => Hash(catalog, v2: false);

    private static string Hash(ReceiverModelCatalog catalog, bool v2)
    {
        var text = new StringBuilder(v2 ? "receiver-model-settings-v2\n" : "receiver-model-settings-v1\n")
            .Append(catalog.Models.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var model in catalog.Models.OrderBy(model => model.Provider is null ? 0 : 1)
                     .ThenBy(model => model.Provider ?? string.Empty, StringComparer.Ordinal).ThenBy(model => model.ModelId, StringComparer.Ordinal))
        {
            if (v2) Part(model.Provider ?? string.Empty);
            Part(model.ModelId);
            text.Append(model.ReasoningEfforts.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
            foreach (var effort in model.ReasoningEfforts.OrderBy(value => value, StringComparer.Ordinal)) Part(effort);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        void Part(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }
}
