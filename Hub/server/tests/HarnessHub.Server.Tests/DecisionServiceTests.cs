using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Decisions;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class DecisionServiceTests : IAsyncLifetime
{
    private const string TypeKey = "fixed_test_decision";
    private const string FakeKey = "SYNTHETIC_DECISION_KEY_VALUE_DO_NOT_ECHO";
    private const string FakeInput = "SYNTHETIC_DECISION_INPUT_VALUE_DO_NOT_ECHO";
    private readonly FixedProvider provider = new();
    private readonly string keyPath = Path.Combine(Path.GetTempPath(), "harnesshub-decision-integration-keys",
        Guid.NewGuid().ToString("N") + ".key");
    private readonly ServerTestFixture fixture;
    private IAdminService Admin => fixture.GetService<IAdminService>();

    public DecisionServiceTests()
    {
        fixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                services.RemoveAll<IDecisionProvider>();
                services.AddSingleton<IDecisionProvider>(provider);
                // Use the production protector/DI with a unique key outside the fixture database directory.
                var options = (HarnessHubServerOptions)services.Single(item => item.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.DecisionSecretKeyFile = keyPath;
            }
        };
    }

    public Task InitializeAsync() => fixture.InitializeAsync();
    public async Task DisposeAsync()
    {
        try { await fixture.DisposeAsync(); }
        finally { if (File.Exists(keyPath)) File.Delete(keyPath); }
    }

    [Fact]
    public async Task Single_active_catalog_and_write_only_credentials_are_transactional_and_draft_tests_do_not_persist()
    {
        using var desktopHttp = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        Assert.Contains(DecisionContract.Capability, (await remote.ProbeAsync()).Meta.UiCapabilities);
        var admin = remote.Create<IAdminService>();
        var empty = await admin.GetDecisionProviderCatalogAsync();
        Assert.Equal(0, empty.Version);
        Assert.Null(empty.ActiveProviderId);
        Assert.Empty(empty.Providers);

        var first = (await admin.SaveDecisionProviderAsync(new()
        {
            ExpectedVersion = empty.Version, Draft = Draft("Fixed first")
        }, fixture.Options())).Data;
        var id = Assert.Single(first.Providers).ProviderId;
        Assert.False(first.Providers[0].HasSecrets["api_key"]);
        var invalidActivation = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.SetActiveDecisionProviderAsync(new() { ProviderId = id, ExpectedVersion = first.Version }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalidActivation.Code);
        Assert.Equal(first.Version, (await admin.GetDecisionProviderCatalogAsync()).Version);

        var keyCommand = new SaveDecisionProviderCommand
        {
            ProviderId = id, ExpectedVersion = first.Version, Draft = Draft("Fixed first", "replace", FakeKey)
        };
        var writeKey = fixture.Options();
        var saved = await admin.SaveDecisionProviderAsync(keyCommand, writeKey);
        Assert.Equal(saved.CommandId, (await admin.SaveDecisionProviderAsync(keyCommand, writeKey)).CommandId);
        Assert.True(saved.Data.Providers[0].HasSecrets["api_key"]);
        Assert.DoesNotContain(FakeKey, JsonSerializer.Serialize(saved.Data, HarnessJson.Options));
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var row = read.QueryNoTracking<DecisionProviderRecord>().Single();
            Assert.DoesNotContain(FakeKey, row.SecretsJson);
            Assert.Contains("v1.", row.SecretsJson);
            var encrypted = JsonSerializer.Deserialize<Dictionary<string, string>>(row.SecretsJson)!["api_key"];
            Assert.Equal(FakeKey, new DecisionSecretProtector(keyPath).Unprotect(id, "api_key", encrypted));
        }
        Assert.True(File.Exists(keyPath));

        var proxy = (await admin.SetDecisionServerProxyAsync(new()
        {
            ExpectedVersion = 0, Mode = "http", Address = " http://127.0.0.1:4321/ "
        }, fixture.Options())).Data;
        Assert.Equal("http://127.0.0.1:4321", proxy.Address);
        var test = await admin.TestDecisionProviderAsync(new()
        {
            ProviderId = id, Draft = Draft("Unsaved", "replace", "SYNTHETIC_TEMPORARY_DRAFT_KEY")
        });
        Assert.True(test.Ok);
        Assert.Equal("SYNTHETIC_TEMPORARY_DRAFT_KEY", provider.LastCredential);
        Assert.Equal(proxy, provider.LastProxy);
        Assert.Equal(saved.Data.Version, (await admin.GetDecisionProviderCatalogAsync()).Version);
        Assert.True((await admin.TestDecisionProviderAsync(new() { ProviderId = id })).Ok);
        Assert.Equal(FakeKey, provider.LastCredential);

        var active = (await admin.SetActiveDecisionProviderAsync(new()
        {
            ProviderId = id, ExpectedVersion = saved.Data.Version
        }, fixture.Options())).Data;
        Assert.Equal<Guid?>(id, active.ActiveProviderId);
        var invalidClear = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.SaveDecisionProviderAsync(new()
            {
                ProviderId = id, ExpectedVersion = active.Version, Draft = Draft("Cannot clear active", "clear")
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalidClear.Code);
        var second = (await admin.SaveDecisionProviderAsync(new()
        {
            ExpectedVersion = active.Version, Draft = Draft("Fixed second", "replace", FakeKey) with { ProxyMode = "direct" }
        }, fixture.Options())).Data;
        var otherId = second.Providers.Single(row => row.ProviderId != id).ProviderId;
        Assert.True((await admin.TestDecisionProviderAsync(new() { ProviderId = otherId })).Ok);
        Assert.Equal("direct", provider.LastProxy!.Mode);
        Assert.Null(provider.LastProxy.Address);

        var competing = await Task.WhenAll(
            Record.ExceptionAsync(async () => { await admin.SetActiveDecisionProviderAsync(new() { ProviderId = otherId, ExpectedVersion = second.Version }, fixture.Options()); }),
            Record.ExceptionAsync(async () => { await admin.SetActiveDecisionProviderAsync(new() { ProviderId = null, ExpectedVersion = second.Version }, fixture.Options()); }));
        Assert.Single(competing, value => value is null);
        Assert.Equal(BusinessErrorCodes.VersionConflict, Assert.IsAssignableFrom<HarnessHubBusinessException>(Assert.Single(competing, value => value is not null)).Code);
        var actual = await admin.GetDecisionProviderCatalogAsync();
        Assert.Equal(actual.ActiveProviderId is null ? 0 : 1, actual.Providers.Count(row => row.Enabled));
        var off = (await admin.SetActiveDecisionProviderAsync(new() { ExpectedVersion = actual.Version }, fixture.Options())).Data;
        Assert.Null(off.ActiveProviderId);
        var cleared = (await admin.SaveDecisionProviderAsync(new()
        {
            ProviderId = id, ExpectedVersion = off.Version, Draft = Draft("Cleared", "clear")
        }, fixture.Options())).Data;
        Assert.False(cleared.Providers.Single(row => row.ProviderId == id).HasSecrets["api_key"]);
        Assert.DoesNotContain(FakeKey, string.Join("\n", fixture.Logs.Lines));
        Assert.DoesNotContain(FakeKey, JsonSerializer.Serialize(fixture.Diagnostics.Records));
    }

    [Fact]
    public async Task Presets_copy_with_versions_and_preserve_missing_members_without_silent_overwrite()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var team = world.Team.TeamId;
        var project = world.Project.ProjectId;
        var branch = world.Project.ActiveBranchId!.Value;
        var developer = world.Developer.Agent.AgentId;
        var lead = world.Lead.Agent.AgentId;
        Assert.Equal(0, (await Admin.GetDecisionProjectRulesAsync(project, branch)).Version);

        var preset = (await Admin.SaveDecisionPresetAsync(team, new()
        {
            ExpectedVersion = 0, Name = "Fixed profile",
            Rules = [Rule("backend", developer), Rule("writing", lead)]
        }, fixture.Options())).Data;
        Assert.Equal(2, Assert.Single((await Admin.GetDecisionPresetsAsync(team)).Presets).RuleCount);
        var duplicate = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SaveDecisionPresetAsync(team, new()
        {
            ExpectedVersion = 0, Name = " fixed PROFILE ", Rules = []
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, duplicate.Code);

        var group = (await Admin.SaveDecisionProjectRulesAsync(project, new()
        {
            BranchId = branch, ExpectedVersion = 0, Rules = [Rule("Backend", lead)]
        }, fixture.Options())).Data;
        var import = new ImportDecisionPresetCommand
        {
            PresetId = preset.PresetId, BranchId = branch, ExpectedPresetVersion = preset.Version, ExpectedVersion = group.Version
        };
        var merged = (await Admin.ImportDecisionPresetAsync(project, import, fixture.Options())).Data;
        Assert.Equal(1, merged.ImportedCount);
        Assert.Equal(1, merged.SkippedCount);
        Assert.Equal(lead, merged.Rules.Rules.Single(rule => rule.TaskText == "Backend").AgentId);
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ImportDecisionPresetAsync(project, import, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var replaced = (await Admin.ImportDecisionPresetAsync(project, import with
        {
            ExpectedVersion = merged.Rules.Version, Mode = "replace"
        }, fixture.Options())).Data;
        Assert.Equal(2, replaced.ImportedCount);
        Assert.Equal(developer, replaced.Rules.Rules.Single(rule => rule.TaskText == "backend").AgentId);
        Assert.DoesNotContain(replaced.Rules.Rules, rule => preset.Rules.Any(source => source.Id == rule.Id));

        var changed = (await Admin.SaveDecisionPresetAsync(team, new()
        {
            PresetId = preset.PresetId, ExpectedVersion = preset.Version, Name = "Changed profile", Rules = []
        }, fixture.Options())).Data;
        Assert.Equal(2, (await Admin.GetDecisionProjectRulesAsync(project, branch)).Rules.Count);
        await Admin.DeleteDecisionPresetAsync(team, changed.PresetId, new() { ExpectedVersion = changed.Version }, fixture.Options());
        Assert.Empty((await Admin.GetDecisionPresetsAsync(team)).Presets);
        await Admin.RemoveProjectMemberAsync(project, developer, fixture.Options());
        var current = await Admin.GetDecisionProjectRulesAsync(project, branch);
        Assert.Equal("not_in_project", current.Rules.Single(rule => rule.AgentId == developer).AgentState);
        Assert.DoesNotContain(current.Candidates, candidate => candidate.AgentId == developer);
        Assert.Equal(2, current.Rules.Count);

        // An unrelated edit can retain the invalid imported row, but a new row cannot target it.
        var preserved = (await Admin.SaveDecisionProjectRulesAsync(project, new()
        {
            BranchId = branch, ExpectedVersion = current.Version,
            Rules = current.Rules.Select(rule => new DecisionRuleDraft
                { Id = rule.Id, TaskText = rule.TaskText, AgentId = rule.AgentId }).ToArray()
        }, fixture.Options())).Data;
        Assert.Equal("not_in_project", preserved.Rules.Single(rule => rule.AgentId == developer).AgentState);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SaveDecisionProjectRulesAsync(project, new()
        {
            BranchId = branch, ExpectedVersion = preserved.Version, Rules = [Rule("new row", developer)]
        }, fixture.Options()));
    }

    [Fact]
    public async Task Multi_target_rules_round_trip_and_route_each_available_friend_once()
    {
        var world = await fixture.CreateWorldAsync();
        var team = world.Team.TeamId;
        var project = world.Project.ProjectId;
        var branch = world.Project.ActiveBranchId!.Value;
        var developer = world.Developer.Agent.AgentId;
        var reviewer = world.Reviewer!.Agent;
        var outside = (await Admin.CreateAgentAsync(team, new CreateAgentCommand
        {
            Name = "Outside group", Role = "developer", Responsibilities = ""
        }, fixture.Options())).Data;
        using var http = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken
        }, http);
        Assert.Contains(DecisionContract.RuleMultiTargetsCapability, (await remote.ProbeAsync()).Meta.UiCapabilities);
        var admin = remote.Create<IAdminService>();
        var shared = Rule("API", developer) with { AdditionalAgentIds = [reviewer.AgentId, outside.AgentId] };
        var review = Rule("review", reviewer.AgentId) with { AdditionalAgentIds = [] };
        Assert.False(JsonSerializer.SerializeToElement(review, HarnessJson.Options).TryGetProperty("additional_agent_ids", out _));
        var preset = (await admin.SaveDecisionPresetAsync(team, new()
        {
            Name = "Shared", ExpectedVersion = 0, Rules = [shared, review]
        }, fixture.Options())).Data;
        var stored = await admin.GetDecisionPresetAsync(team, preset.PresetId);
        Assert.Equal(preset.Rules[0].Id, stored.Rules[0].Id);
        Assert.Equal(developer, stored.Rules[0].AgentId);
        Assert.Collection(stored.Rules[0].AdditionalAgents!,
            item => Assert.Equal(new DecisionRuleAgentView(reviewer.AgentId, reviewer.Name, "available"), item),
            item => Assert.Equal(new DecisionRuleAgentView(outside.AgentId, outside.Name, "available"), item));
        Assert.False(JsonSerializer.SerializeToElement(stored.Rules[1], HarnessJson.Options).TryGetProperty("additional_agents", out _));

        var imported = (await admin.ImportDecisionPresetAsync(project, new()
        {
            BranchId = branch, ExpectedVersion = 0, PresetId = preset.PresetId, ExpectedPresetVersion = preset.Version
        }, fixture.Options())).Data;
        Assert.Equal(2, imported.ImportedCount);
        var row = imported.Rules.Rules[0];
        Assert.NotEqual(stored.Rules[0].Id, row.Id);
        Assert.Equal("not_in_project", row.AdditionalAgents![1].AgentState);
        await ActivateAsync();
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        var service = fixture.GetService<DecisionService>();
        var accessor = fixture.GetService<IPrincipalAccessor>();
        using (accessor.Push(principal))
        {
            var route = await service.RouteAsync(project, branch, new() { TaskText = "API" });
            Assert.Equal("matched", route.Status);
            Assert.Equal<Guid?>(route.Candidates[0].AgentId, route.RecommendedAgentId);
            Assert.Equal(2, route.Candidates.Count);
            Assert.Equal("API", Assert.Single(route.Candidates.Single(c => c.AgentId == developer).RuleTexts));
            Assert.Equal(new[] { "API", "review" }, route.Candidates.Single(c => c.AgentId == reviewer.AgentId).RuleTexts);
            Assert.Equal(3, provider.LastRequest!.Questions.Single().Options.Count);
        }

        // An unavailable additional friend can move to the first position on the same row.
        await Admin.RemoveProjectMemberAsync(project, developer, fixture.Options());
        var edit = new SaveDecisionProjectRulesCommand
        {
            BranchId = branch, ExpectedVersion = imported.Rules.Version,
            Rules = [Rule("edited", outside.AgentId) with { Id = row.Id, AdditionalAgentIds = [developer, reviewer.AgentId] }]
        };
        var saved = (await admin.SaveDecisionProjectRulesAsync(project, edit, fixture.Options())).Data;
        var current = Assert.Single((await admin.GetDecisionProjectRulesAsync(project, branch)).Rules);
        Assert.Equal(row.Id, current.Id);
        Assert.Equal("not_in_project", current.AgentState);
        Assert.Equal("not_in_project", current.AdditionalAgents![0].AgentState);
        using (accessor.Push(principal))
        {
            var route = await service.RouteAsync(project, branch, new() { TaskText = "edited" });
            Assert.Equal<Guid?>(reviewer.AgentId, route.RecommendedAgentId);
            Assert.Equal("edited", Assert.Single(Assert.Single(route.Candidates).RuleTexts));
        }
        var invalid = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.SaveDecisionProjectRulesAsync(project, edit with
            {
                ExpectedVersion = saved.Version, Rules = [Rule("new", reviewer.AgentId) with { AdditionalAgentIds = [developer] }]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
        await Admin.UpdateAgentAsync(outside.AgentId, new() { Archived = true, ExpectedVersion = outside.Version }, fixture.Options());
        Assert.Equal(1, Assert.Single((await admin.GetDecisionPresetsAsync(team)).Presets).InvalidRuleCount);
    }

    [Fact]
    public async Task Multi_target_rules_reject_empty_duplicate_unavailable_and_mixed_bindings()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var lead = world.Lead.Agent.AgentId;
        var developer = world.Developer.Agent.AgentId;
        var shared = Rule("work", lead) with { AdditionalAgentIds = [developer] };
        DecisionRuleDraft[][] invalid =
        [
            [shared with { AdditionalAgentIds = [Guid.Empty] }],
            [shared with { AdditionalAgentIds = [lead] }],
            [shared with { AdditionalAgentIds = [developer, developer] }],
            [shared with { AdditionalAgentIds = [Guid.NewGuid()] }],
            [shared with { AgentId = Guid.Empty }],
            [shared with { AgentId = Guid.Empty, TargetText = world.Lead.Agent.Name }],
            [shared with { TargetText = "also text" }],
            [shared, Rule(" WORK ", developer)]
        ];
        foreach (var rules in invalid)
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.SaveDecisionPresetAsync(world.Team.TeamId, new()
                {
                    ExpectedVersion = 0, Name = "Invalid", Rules = rules
                }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        }
        Assert.Empty((await Admin.GetDecisionPresetsAsync(world.Team.TeamId)).Presets);
    }

    [Fact]
    public async Task Free_text_rule_targets_resolve_unique_available_preserve_unbound_and_keep_legacy_desktop_safe()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: true);
        var team = world.Team.TeamId;
        var project = world.Project.ProjectId;
        var branch = world.Project.ActiveBranchId!.Value;
        var developer = world.Developer.Agent;
        var lead = world.Lead.Agent;
        var reviewer = world.Reviewer!.Agent;

        // Add an archived friend and two same-named available friends to verify strict candidate scoping and ambiguity handling.
        var archived = (await Admin.CreateAgentAsync(team, new CreateAgentCommand { Name = "Archived Target", Role = "developer", Responsibilities = "" }, fixture.Options())).Data;
        await Admin.UpdateAgentAsync(archived.AgentId, new UpdateAgentCommand { Archived = true, ExpectedVersion = archived.Version }, fixture.Options());
        var twin1 = (await Admin.CreateAgentAsync(team, new CreateAgentCommand { Name = "Twin Friend", Role = "developer", Responsibilities = "" }, fixture.Options())).Data;
        var twin2 = (await Admin.CreateAgentAsync(team, new CreateAgentCommand { Name = "Twin Friend", Role = "developer", Responsibilities = "" }, fixture.Options())).Data;

        // 1. Free text matching unique available friend resolves to its AgentId; unmatched, archived, and ambiguous stay unbound; explicit ID keeps exact twin.
        var saved = (await Admin.SaveDecisionPresetAsync(team, new SaveDecisionPresetCommand
        {
            ExpectedVersion = 0,
            Name = "Mixed Targets",
            Rules =
            [
                new DecisionRuleDraft { TaskText = "backend api", AgentId = Guid.Empty, TargetText = $"  {developer.Name.ToUpperInvariant()}  " },
                new DecisionRuleDraft { TaskText = "design review", AgentId = Guid.Empty, TargetText = "External Designer" },
                new DecisionRuleDraft { TaskText = "archived match", AgentId = Guid.Empty, TargetText = "Archived Target" },
                new DecisionRuleDraft { TaskText = "ambiguous match", AgentId = Guid.Empty, TargetText = "Twin Friend" },
                new DecisionRuleDraft { TaskText = "explicit twin", AgentId = twin2.AgentId }
            ]
        }, fixture.Options())).Data;

        var boundRow = saved.Rules.Single(r => r.TaskText == "backend api");
        Assert.Equal(developer.AgentId, boundRow.AgentId);
        Assert.Equal("available", boundRow.AgentState);
        Assert.Null(boundRow.TargetText);

        var unboundRow = saved.Rules.Single(r => r.TaskText == "design review");
        Assert.Equal(Guid.Empty, unboundRow.AgentId);
        Assert.Equal("unbound", unboundRow.AgentState);
        Assert.Equal("External Designer", unboundRow.TargetText);
        Assert.Equal("External Designer", unboundRow.AgentDisplayName);

        var archivedRow = saved.Rules.Single(r => r.TaskText == "archived match");
        Assert.Equal(Guid.Empty, archivedRow.AgentId);
        Assert.Equal("unbound", archivedRow.AgentState);
        Assert.Equal("Archived Target", archivedRow.TargetText);

        var ambiguousRow = saved.Rules.Single(r => r.TaskText == "ambiguous match");
        Assert.Equal(Guid.Empty, ambiguousRow.AgentId);
        Assert.Equal("unbound", ambiguousRow.AgentState);
        Assert.Equal("Twin Friend", ambiguousRow.TargetText);

        var explicitTwinRow = saved.Rules.Single(r => r.TaskText == "explicit twin");
        Assert.Equal(twin2.AgentId, explicitTwinRow.AgentId);
        Assert.Equal("available", explicitTwinRow.AgentState);
        Assert.Null(explicitTwinRow.TargetText);

        var summary = Assert.Single((await Admin.GetDecisionPresetsAsync(team)).Presets, p => p.PresetId == saved.PresetId);
        Assert.Equal(5, summary.RuleCount);
        Assert.Equal(3, summary.InvalidRuleCount);

        // Specifying both agent_id and target_text is rejected.
        var bothError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SaveDecisionPresetAsync(team, new SaveDecisionPresetCommand
        {
            PresetId = saved.PresetId, ExpectedVersion = saved.Version, Name = saved.Name,
            Rules = [new DecisionRuleDraft { TaskText = "invalid", AgentId = lead.AgentId, TargetText = "Lead" }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, bothError.Code);

        // 2. Import preserves unbound free-text targets intact.
        var imported = (await Admin.ImportDecisionPresetAsync(project, new ImportDecisionPresetCommand
        {
            BranchId = branch, PresetId = saved.PresetId, ExpectedPresetVersion = saved.Version, ExpectedVersion = 0, Mode = "replace"
        }, fixture.Options())).Data;
        Assert.Equal(5, imported.ImportedCount);
        var importedUnbound = imported.Rules.Rules.Single(r => r.TaskText == "design review");
        Assert.Equal(Guid.Empty, importedUnbound.AgentId);
        Assert.Equal("unbound", importedUnbound.AgentState);
        Assert.Equal("External Designer", importedUnbound.TargetText);

        // 3. RouteAsync never sends unbound free-text rows to the provider or recommends them.
        await ActivateAsync();
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        var service = fixture.GetService<DecisionService>();
        var accessor = fixture.GetService<IPrincipalAccessor>();
        var callsBeforeOnlyUnbound = provider.Calls;
        var onlyUnbound = (await Admin.SaveDecisionProjectRulesAsync(project, new SaveDecisionProjectRulesCommand
        {
            BranchId = branch, ExpectedVersion = imported.Rules.Version,
            Rules =
            [
                new DecisionRuleDraft { TaskText = "pure unbound", AgentId = Guid.Empty, TargetText = "Nobody Here" },
                // Reviewer is in project, twin1 is not in project; free text for twin1 must not bypass project candidate scope.
                new DecisionRuleDraft { TaskText = "outside project", AgentId = Guid.Empty, TargetText = reviewer.Name + " Missing" }
            ]
        }, fixture.Options())).Data;
        Assert.All(onlyUnbound.Rules, r => Assert.Equal("unbound", r.AgentState));
        using (accessor.Push(principal))
        {
            var route = await service.RouteAsync(project, branch, new DecisionRouteRequest { TaskText = "pure unbound" });
            Assert.Equal("no_candidates", route.Status);
            Assert.Null(route.RecommendedAgentId);
            Assert.Empty(route.Candidates);
        }
        Assert.Equal(callsBeforeOnlyUnbound, provider.Calls);

        // 4. Legacy desktop client (without X-HarnessHub-Decision-Rule-Targets) reads without target_text & unbound downgraded to unknown,
        //    and cannot overwrite rule sets containing free-text targets (UnsupportedCapability).
        using var desktop = fixture.App.GetTestClient();
        using var readLegacyPreset = LegacyDesktopRpc("admin", nameof(IAdminService.GetDecisionPresetAsync), team, saved.PresetId);
        using var readLegacyPresetResponse = await desktop.SendAsync(readLegacyPreset);
        Assert.Equal(HttpStatusCode.OK, readLegacyPresetResponse.StatusCode);
        var legacyPresetJson = await readLegacyPresetResponse.Content.ReadFromJsonAsync<JsonElement>();
        var legacyUnbound = Assert.Single(legacyPresetJson.GetProperty("rules").EnumerateArray(),
            r => r.GetProperty("task_text").GetString() == "design review");
        Assert.False(legacyUnbound.TryGetProperty("target_text", out _));
        Assert.Equal("unknown", legacyUnbound.GetProperty("agent_state").GetString());
        Assert.Equal("External Designer", legacyUnbound.GetProperty("agent_display_name").GetString());

        using var legacyOverwrite = LegacyDesktopRpc("admin", nameof(IAdminService.SaveDecisionPresetAsync), team,
            new SaveDecisionPresetCommand
            {
                PresetId = saved.PresetId, ExpectedVersion = saved.Version, Name = saved.Name,
                Rules = [Rule("backend api", developer.AgentId)]
            }, fixture.Options());
        using var legacyOverwriteResponse = await desktop.SendAsync(legacyOverwrite);
        var legacyOverwriteError = await legacyOverwriteResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, legacyOverwriteError.GetProperty("error").GetProperty("code").GetString());

        // Legacy desktop client can still save a normal preset without free-text targets.
        using var legacyNormal = LegacyDesktopRpc("admin", nameof(IAdminService.SaveDecisionPresetAsync), team,
            new SaveDecisionPresetCommand
            {
                ExpectedVersion = 0, Name = "Legacy Normal Preset",
                Rules = [Rule("normal task", lead.AgentId)]
            }, fixture.Options());
        using var legacyNormalResponse = await desktop.SendAsync(legacyNormal);
        Assert.Equal(HttpStatusCode.OK, legacyNormalResponse.StatusCode);
        var legacyNormalPreset = (await legacyNormalResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        var legacyNormalPresetId = legacyNormalPreset.GetProperty("preset_id").GetGuid();
        var legacyNormalPresetVersion = legacyNormalPreset.GetProperty("version").GetInt32();

        // 5. ImportPresetAsync legacy protection:
        //    - legacy replace on a group containing free-text rules is rejected without overwriting them;
        //    - legacy merge/replace importing a preset containing free-text rules is rejected;
        //    - legacy merge of a normal preset into a group with free-text rules preserves existing free-text rows and strips target_text in response;
        //    - modern merge of a preset containing free-text rules preserves its free-text targets.
        using var legacyReplaceFreeTextGroup = LegacyDesktopRpc("admin", nameof(IAdminService.ImportDecisionPresetAsync), project,
            new ImportDecisionPresetCommand
            {
                BranchId = branch, PresetId = legacyNormalPresetId, ExpectedPresetVersion = legacyNormalPresetVersion,
                ExpectedVersion = onlyUnbound.Version, Mode = "replace"
            }, fixture.Options());
        using var legacyReplaceResp = await desktop.SendAsync(legacyReplaceFreeTextGroup);
        var legacyReplaceErr = await legacyReplaceResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, legacyReplaceErr.GetProperty("error").GetProperty("code").GetString());

        using var legacyMergeFreeTextPreset = LegacyDesktopRpc("admin", nameof(IAdminService.ImportDecisionPresetAsync), project,
            new ImportDecisionPresetCommand
            {
                BranchId = branch, PresetId = saved.PresetId, ExpectedPresetVersion = saved.Version,
                ExpectedVersion = onlyUnbound.Version, Mode = "merge"
            }, fixture.Options());
        using var legacyMergeFreeTextResp = await desktop.SendAsync(legacyMergeFreeTextPreset);
        var legacyMergeFreeTextErr = await legacyMergeFreeTextResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, legacyMergeFreeTextErr.GetProperty("error").GetProperty("code").GetString());

        using var legacyReplaceFreeTextPreset = LegacyDesktopRpc("admin", nameof(IAdminService.ImportDecisionPresetAsync), project,
            new ImportDecisionPresetCommand
            {
                BranchId = branch, PresetId = saved.PresetId, ExpectedPresetVersion = saved.Version,
                ExpectedVersion = onlyUnbound.Version, Mode = "replace"
            }, fixture.Options());
        using var legacyReplaceFreeTextResp = await desktop.SendAsync(legacyReplaceFreeTextPreset);
        var legacyReplaceFreeTextErr = await legacyReplaceFreeTextResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, legacyReplaceFreeTextErr.GetProperty("error").GetProperty("code").GetString());

        // Existing free-text rules are completely intact after all rejected legacy imports.
        var afterLegacyRejections = await Admin.GetDecisionProjectRulesAsync(project, branch);
        Assert.Equal(onlyUnbound.Version, afterLegacyRejections.Version);
        Assert.Contains(afterLegacyRejections.Rules, r => r.TaskText == "pure unbound" && r.TargetText == "Nobody Here" && r.AgentState == "unbound");

        // Legacy merge of a normal preset does not overwrite existing free-text rows and returns legacy-safe JSON.
        using var legacyMergeNormal = LegacyDesktopRpc("admin", nameof(IAdminService.ImportDecisionPresetAsync), project,
            new ImportDecisionPresetCommand
            {
                BranchId = branch, PresetId = legacyNormalPresetId, ExpectedPresetVersion = legacyNormalPresetVersion,
                ExpectedVersion = afterLegacyRejections.Version, Mode = "merge"
            }, fixture.Options());
        using var legacyMergeNormalResp = await desktop.SendAsync(legacyMergeNormal);
        Assert.Equal(HttpStatusCode.OK, legacyMergeNormalResp.StatusCode);
        var legacyMergeNormalBody = await legacyMergeNormalResp.Content.ReadFromJsonAsync<JsonElement>();
        var mergedRulesJson = legacyMergeNormalBody.GetProperty("data").GetProperty("rules").GetProperty("rules").EnumerateArray().ToArray();
        Assert.Equal(3, mergedRulesJson.Length);
        var legacyStillUnbound = Assert.Single(mergedRulesJson, r => r.GetProperty("task_text").GetString() == "pure unbound");
        Assert.False(legacyStillUnbound.TryGetProperty("target_text", out _));
        Assert.Equal("unknown", legacyStillUnbound.GetProperty("agent_state").GetString());
        Assert.Equal("Nobody Here", legacyStillUnbound.GetProperty("agent_display_name").GetString());

        // Modern merge imports free-text preset rules and keeps both existing and imported free-text targets intact.
        var beforeModernMerge = await Admin.GetDecisionProjectRulesAsync(project, branch);
        var modernMerge = (await Admin.ImportDecisionPresetAsync(project, new ImportDecisionPresetCommand
        {
            BranchId = branch, PresetId = saved.PresetId, ExpectedPresetVersion = saved.Version,
            ExpectedVersion = beforeModernMerge.Version, Mode = "merge"
        }, fixture.Options())).Data;
        Assert.Equal(5, modernMerge.ImportedCount);
        Assert.Contains(modernMerge.Rules.Rules, r => r.TaskText == "pure unbound" && r.TargetText == "Nobody Here" && r.AgentState == "unbound");
        Assert.Contains(modernMerge.Rules.Rules, r => r.TaskText == "design review" && r.TargetText == "External Designer" && r.AgentState == "unbound");
    }

    [Fact]
    public async Task Desktop_without_multi_target_support_can_read_and_merge_but_cannot_drop_or_import_hidden_friends()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var team = world.Team.TeamId;
        var project = world.Project.ProjectId;
        var branch = world.Project.ActiveBranchId!.Value;
        var lead = world.Lead.Agent.AgentId;
        var developer = world.Developer.Agent.AgentId;
        var shared = new SaveDecisionPresetCommand
        {
            Name = "Shared", ExpectedVersion = 0, Rules = [Rule("API", lead) with { AdditionalAgentIds = [developer] }]
        };
        var preset = (await Admin.SaveDecisionPresetAsync(team, shared, fixture.Options())).Data;
        var normal = (await Admin.SaveDecisionPresetAsync(team, new()
        {
            Name = "Text", ExpectedVersion = 0, Rules = [Rule("review", Guid.Empty) with { TargetText = "External" }]
        }, fixture.Options())).Data;
        var import = new ImportDecisionPresetCommand
        {
            BranchId = branch, PresetId = preset.PresetId, ExpectedPresetVersion = preset.Version, ExpectedVersion = 0
        };
        using var http = fixture.App.GetTestClient();
        async Task<JsonElement> LegacyAsync(string method, params object?[] arguments)
        {
            using var request = LegacyDesktopRpc("admin", method, arguments);
            request.Headers.Add(DesktopProtocol.DecisionRuleTargetsHeader, DesktopProtocol.Version);
            using var response = await http.SendAsync(request);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        static void Unsupported(JsonElement response) =>
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, response.GetProperty("error").GetProperty("code").GetString());

        var read = await LegacyAsync(nameof(IAdminService.GetDecisionPresetAsync), team, preset.PresetId);
        var first = Assert.Single(read.GetProperty("rules").EnumerateArray());
        Assert.Equal(lead, first.GetProperty("agent_id").GetGuid());
        Assert.False(first.TryGetProperty("additional_agents", out _));
        Unsupported(await LegacyAsync(nameof(IAdminService.SaveDecisionPresetAsync), team,
            shared with { Name = "New" }, fixture.Options()));
        Unsupported(await LegacyAsync(nameof(IAdminService.SaveDecisionPresetAsync), team,
            shared with { PresetId = preset.PresetId, ExpectedVersion = preset.Version, Rules = [] }, fixture.Options()));
        Unsupported(await LegacyAsync(nameof(IAdminService.DeleteDecisionPresetAsync), team, preset.PresetId,
            new DeleteDecisionPresetCommand { ExpectedVersion = preset.Version }, fixture.Options()));
        foreach (var mode in new[] { "merge", "replace" })
            Unsupported(await LegacyAsync(nameof(IAdminService.ImportDecisionPresetAsync), project,
                import with { Mode = mode }, fixture.Options()));

        var group = (await Admin.ImportDecisionPresetAsync(project, import, fixture.Options())).Data.Rules;
        var groupRead = await LegacyAsync(nameof(IAdminService.GetDecisionProjectRulesAsync), project, branch);
        Assert.False(Assert.Single(groupRead.GetProperty("rules").EnumerateArray()).TryGetProperty("additional_agents", out _));
        Unsupported(await LegacyAsync(nameof(IAdminService.SaveDecisionProjectRulesAsync), project,
            new SaveDecisionProjectRulesCommand { ExpectedVersion = group.Version, BranchId = branch, Rules = [] }, fixture.Options()));
        var normalImport = import with
        {
            PresetId = normal.PresetId, ExpectedPresetVersion = normal.Version, ExpectedVersion = group.Version
        };
        Unsupported(await LegacyAsync(nameof(IAdminService.ImportDecisionPresetAsync), project,
            normalImport with { Mode = "replace" }, fixture.Options()));
        var merged = await LegacyAsync(nameof(IAdminService.ImportDecisionPresetAsync), project, normalImport, fixture.Options());
        var mergedRows = merged.GetProperty("data").GetProperty("rules").GetProperty("rules");
        Assert.False(mergedRows[0].TryGetProperty("additional_agents", out _));
        Assert.Equal("External", mergedRows[1].GetProperty("target_text").GetString());
        var current = await Admin.GetDecisionProjectRulesAsync(project, branch);
        Assert.Equal(developer, Assert.Single(current.Rules[0].AdditionalAgents!).AgentId);
        Assert.Equal(group.Rules[0].Id, current.Rules[0].Id);
    }

    private HttpRequestMessage LegacyDesktopRpc(string service, string methodName, params object?[] arguments)
    {
        var method = DesktopProtocol.Services[service].GetMethods().Single(item => item.Name == methodName);
        var call = new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(method),
            Arguments = arguments.Select(arg => JsonSerializer.SerializeToElement(arg, HarnessJson.Options)).ToArray()
        };
        var request = new HttpRequestMessage(HttpMethod.Post, $"{DesktopProtocol.Path}/rpc/{service}")
        {
            Content = JsonContent.Create(call, options: HarnessJson.Options)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.SessionHeader, Guid.NewGuid().ToString());
        return request;
    }

    [Fact]
    public async Task Real_mcp_tools_return_suggestions_only_and_keep_identifiers_privacy_and_errors()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var branch = world.Project.ActiveBranchId!.Value;
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            world.Lead.Client, NullLoggerFactory.Instance, ownsHttpClient: false), loggerFactory: NullLoggerFactory.Instance);
        var routeArgs = new Dictionary<string, object?>
        {
            ["project_id"] = project, ["branch_id"] = branch, ["task_text"] = FakeInput
        };
        Assert.Equal(BusinessErrorCodes.DecisionNotConfigured, ErrorCode(await client.CallToolAsync("decision_route", routeArgs)));
        await ActivateAsync();
        var before = provider.Calls;
        var noCandidates = Parse<DecisionRouteResult>(await client.CallToolAsync("decision_route", routeArgs));
        Assert.Equal("no_candidates", noCandidates.Status);
        Assert.Equal(before, provider.Calls);
        await Admin.SaveDecisionProjectRulesAsync(project, new()
        {
            BranchId = branch, ExpectedVersion = 0, Rules = [Rule("fixed backend work", world.Developer.Agent.AgentId)]
        }, fixture.Options());
        var match = Parse<DecisionRouteResult>(await client.CallToolAsync("decision_route", routeArgs));
        Assert.Equal("matched", match.Status);
        Assert.Equal<Guid?>(world.Developer.Agent.AgentId, match.RecommendedAgentId);
        Assert.Single(match.Candidates);
        Assert.Equal(2, provider.LastRequest!.Questions.Single().Options.Count);
        Assert.Contains(provider.LastRequest.Questions.Single().Options, option => option.Id == "unmatched");
        var sent = JsonSerializer.Serialize(provider.LastRequest, HarnessJson.Options);
        Assert.DoesNotContain(world.Developer.Agent.AgentId.ToString(), sent);
        Assert.DoesNotContain(world.Developer.Agent.Name, sent);

        provider.Mode = "unmatched";
        var noMatch = Parse<DecisionRouteResult>(await client.CallToolAsync("decision_route", routeArgs));
        Assert.Equal("no_match", noMatch.Status);
        Assert.Null(noMatch.RecommendedAgentId);
        provider.Mode = "low";
        var low = Parse<DecisionRouteResult>(await client.CallToolAsync("decision_route", routeArgs));
        Assert.Equal("low_confidence", low.Status);
        Assert.Null(low.RecommendedAgentId);
        provider.Mode = "invalid";
        Assert.Equal(BusinessErrorCodes.DecisionProviderProtocolError, ErrorCode(await client.CallToolAsync("decision_route", routeArgs)));

        provider.Mode = "match";
        var evaluationArgs = new Dictionary<string, object?>
        {
            ["project_id"] = project, ["branch_id"] = branch, ["input"] = FakeInput,
            ["questions"] = JsonSerializer.SerializeToElement(new[]
            {
                new DecisionQuestion { Id = "CheckThis", Kind = "binary", Instructions = "Is the input fixed?" },
                new DecisionQuestion { Id = "选择", Kind = "choice", Instructions = "Pick a label.",
                    Options = [new("KeepCASE", "Selected"), new("别的 项", "Other")] }
            }, HarnessJson.Options)
        };
        var evaluated = Parse<DecisionEvaluationResult>(await client.CallToolAsync("decision_evaluate", evaluationArgs));
        Assert.Equal("CheckThis", evaluated.Answers[0].Id);
        Assert.Equal("KeepCASE", evaluated.Answers[1].SelectedOptionId);
        Assert.Contains("KeepCASE", evaluated.Answers[1].Probabilities!.Keys);
        Assert.Contains("别的 项", evaluated.Answers[1].Probabilities!.Keys);
        provider.Mode = "failure";
        var failure = await client.CallToolAsync("decision_evaluate", evaluationArgs);
        Assert.Equal(BusinessErrorCodes.DecisionProviderUnavailable, ErrorCode(failure));
        Assert.DoesNotContain(FakeInput, ToolText(failure));
        Assert.DoesNotContain(FakeKey, ToolText(failure));

        var outside = await fixture.CreateWorldAsync(includeReviewer: false);
        var foreign = new Dictionary<string, object?>(routeArgs) { ["project_id"] = outside.Project.ProjectId,
            ["branch_id"] = outside.Project.ActiveBranchId };
        Assert.Equal(BusinessErrorCodes.NotFound, ErrorCode(await client.CallToolAsync("decision_route", foreign)));

        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetDecisionProviderCatalogAsync());
            Assert.Equal(BusinessErrorCodes.Forbidden, denied.Code);
        }
        Assert.DoesNotContain(FakeKey, string.Join("\n", fixture.Logs.Lines));
        Assert.DoesNotContain(FakeInput, string.Join("\n", fixture.Logs.Lines));
        Assert.DoesNotContain(FakeInput, JsonSerializer.Serialize(fixture.Diagnostics.Records));
    }

    [Fact]
    public async Task Invalid_mcp_decision_questions_are_rejected_before_the_provider_runs()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            world.Lead.Client, NullLoggerFactory.Instance, ownsHttpClient: false), loggerFactory: NullLoggerFactory.Instance);
        await ActivateAsync();
        var calls = provider.Calls;

        // Malformed lists and members keep the strict contract envelope: the JsonElement parameter
        // still funnels them through HarnessJson instead of failing inside SDK argument binding.
        var invalid = new object?[]
        {
            new[] { new { id = "q", kind = "binary", instructions = "Is it fixed?", unexpected = true } },
            new[] { new { kind = "binary", instructions = "Is it fixed?" } },
            new[] { new { id = "q", kind = "binary" } },
            // Explicit JSON null: the MCP client otherwise omits null properties when serializing.
            new[] { JsonSerializer.SerializeToElement(new { id = "q", kind = "binary", instructions = (string?)null }, HarnessJson.Options) },
            new[] { new { id = "q", kind = "choice", instructions = "Pick.", options = new[] { new { id = "A" } } } },
            "not-an-array",
            Array.Empty<object>(),
            null
        };
        foreach (var questions in invalid)
        {
            var args = new Dictionary<string, object?>
            {
                ["project_id"] = project, ["input"] = FakeInput, ["questions"] = questions
            };
            var result = await client.CallToolAsync("decision_evaluate", args);
            Assert.Equal(BusinessErrorCodes.ValidationError, ErrorCode(result));
            using var json = JsonDocument.Parse(ToolText(result));
            Assert.Equal("questions", json.RootElement.GetProperty("error")
                .GetProperty("details").GetProperty("field").GetString());
        }
        Assert.Equal(calls, provider.Calls);
    }

    [Fact]
    public async Task Explicit_branch_clones_are_never_candidates_in_another_or_deleted_branch()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var firstBranch = world.Project.ActiveBranchId!.Value;
        var queries = fixture.GetService<IQueryService>();
        var source = (await queries.GetMembersAsync(project)).Members.Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var clone = (await Admin.CreateFriendCloneAsync(project, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId, BranchId = firstBranch,
            ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options())).Data;
        Assert.DoesNotContain((await Admin.GetDecisionPresetsAsync(world.Team.TeamId)).Candidates,
            candidate => candidate.AgentId == clone.AgentId);
        var rules = (await Admin.SaveDecisionProjectRulesAsync(project, new()
        {
            BranchId = firstBranch, ExpectedVersion = 0, Rules = [Rule("fixed temporary work", clone.AgentId)]
        }, fixture.Options())).Data;
        Assert.Equal("available", Assert.Single(rules.Rules).AgentState);
        Assert.True(rules.Candidates.Single(candidate => candidate.AgentId == clone.AgentId).IsTemporary);
        await ActivateAsync();
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        var service = fixture.GetService<DecisionService>();
        var accessor = fixture.GetService<IPrincipalAccessor>();
        using (accessor.Push(principal))
        {
            var matched = await service.RouteAsync(project, firstBranch, new() { TaskText = "fixed work" });
            Assert.Equal<Guid?>(clone.AgentId, matched.RecommendedAgentId);
        }
        var oldBranches = await queries.GetConversationBranchesAsync(project);
        var branches = (await Admin.CreateConversationBranchAsync(project, new()
        {
            ExpectedBranchRevision = oldBranches.BranchRevision,
            ExpectedActiveBranchId = oldBranches.ActiveBranchId
        }, fixture.Options())).Data;
        var secondBranch = branches.ActiveBranchId;
        Assert.NotEqual(firstBranch, secondBranch);
        var other = await Admin.GetDecisionProjectRulesAsync(project, secondBranch);
        Assert.Equal("not_in_branch", Assert.Single(other.Rules).AgentState);
        Assert.NotNull(other.Rules[0].AgentDisplayName);
        Assert.DoesNotContain(other.Candidates, candidate => candidate.AgentId == clone.AgentId);
        var unavailable = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.SaveDecisionProjectRulesAsync(project, new()
            {
                BranchId = secondBranch, ExpectedVersion = other.Version,
                Rules = [Rule("new", world.Developer.Agent.AgentId) with { AdditionalAgentIds = [clone.AgentId] }]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, unavailable.Code);
        var count = provider.Calls;
        using (accessor.Push(principal))
        {
            Assert.Equal("no_candidates", (await service.RouteAsync(project, secondBranch, new() { TaskText = "fixed work" })).Status);
        }
        Assert.Equal(count, provider.Calls);
        var obsolete = branches.Branches.Single(branch => branch.BranchId == firstBranch);
        await Admin.DeleteConversationBranchAsync(project, firstBranch, new()
        {
            ExpectedActiveBranchId = secondBranch, ExpectedBranchRevision = branches.BranchRevision,
            ExpectedVersion = obsolete.Version
        }, fixture.Options());
        var afterDelete = await Admin.GetDecisionProjectRulesAsync(project, secondBranch);
        Assert.NotEqual("available", Assert.Single(afterDelete.Rules).AgentState);
        using (accessor.Push(principal))
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                service.RouteAsync(project, firstBranch, new() { TaskText = "fixed work" }));
            Assert.Equal(BusinessErrorCodes.NotFound, error.Code);
        }
    }

    [Fact]
    public async Task Invalid_inputs_and_per_agent_rate_limits_do_not_send_extra_provider_calls()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await ActivateAsync();
        var project = world.Project.ProjectId;
        var service = fixture.GetService<DecisionService>();
        var accessor = fixture.GetService<IPrincipalAccessor>();
        var auth = fixture.GetService<IConnectorAuthenticator>();
        var lead = await auth.AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        var developer = await auth.AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        var request = new DecisionEvaluationRequest
        {
            Input = "Fixed input", Questions = [new() { Id = "fixed", Kind = "binary", Instructions = "Fixed check?" }]
        };
        using (accessor.Push(lead))
        {
            var malformed = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                service.EvaluateAsync(project, null, request with { Questions = [] }));
            Assert.Equal(BusinessErrorCodes.ValidationError, malformed.Code);
            Assert.Equal(0, provider.Calls);
            for (int index = 0; index < 40; index++)
                Assert.Single((await service.EvaluateAsync(project, null, request)).Answers);
            var limited = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                service.EvaluateAsync(project, null, request));
            Assert.Equal(BusinessErrorCodes.DecisionRateLimited, limited.Code);
            Assert.True(limited.Retryable);
            Assert.Equal(40, provider.Calls);
        }
        using (accessor.Push(developer))
            Assert.Single((await service.EvaluateAsync(project, null, request)).Answers);
        Assert.Equal(41, provider.Calls);
        fixture.Clock.Offset = TimeSpan.FromMinutes(2);
        using (accessor.Push(lead))
            Assert.Single((await service.EvaluateAsync(project, null, request)).Answers);
        Assert.Equal(42, provider.Calls);
    }

    [Fact]
    public async Task Bad_protection_path_blocks_only_decision_credential_operations()
    {
        var forbiddenPath = Path.Combine(fixture.DataDirectory, "forbidden-decision-key");
        fixture.GetService<HarnessHubServerOptions>().DecisionSecretKeyFile = forbiddenPath;
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        Assert.Equal(0, (await Admin.GetDecisionProviderCatalogAsync()).Version);
        var failed = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.SaveDecisionProviderAsync(new()
            {
                ExpectedVersion = 0, Draft = Draft("Fixed", "replace", FakeKey)
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, failed.Code);
        Assert.False(File.Exists(forbiddenPath));
        Assert.Equal(0, (await Admin.GetDecisionProviderCatalogAsync()).Version);
        Assert.NotNull(await fixture.GetService<IQueryService>().GetMembersAsync(world.Project.ProjectId));
        using var ready = await fixture.Client.GetAsync("/health/ready");
        Assert.True(ready.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Delete_decision_provider_enforces_auth_versions_idempotency_single_active_and_secret_cleanup()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var desktopHttp = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var probed = await remote.ProbeAsync();
        Assert.Contains(DecisionContract.Capability, probed.Meta.UiCapabilities);
        Assert.Contains(DecisionContract.ProviderDeleteCapability, probed.Meta.UiCapabilities);
        var admin = remote.Create<IAdminService>();

        // 1. Create two providers with distinct secrets and activate the first.
        var firstSave = (await admin.SaveDecisionProviderAsync(new()
        {
            ExpectedVersion = 0, Draft = Draft("Primary Provider", "replace", FakeKey)
        }, fixture.Options())).Data;
        var firstId = Assert.Single(firstSave.Providers).ProviderId;
        var secondKey = "SYNTHETIC_SECOND_PROVIDER_KEY_DO_NOT_ECHO";
        var secondSave = (await admin.SaveDecisionProviderAsync(new()
        {
            ExpectedVersion = firstSave.Version, Draft = Draft("Secondary Provider", "replace", secondKey)
        }, fixture.Options())).Data;
        var secondId = secondSave.Providers.Single(row => row.ProviderId != firstId).ProviderId;
        var active = (await admin.SetActiveDecisionProviderAsync(new()
        {
            ProviderId = firstId, ExpectedVersion = secondSave.Version
        }, fixture.Options())).Data;
        Assert.Equal<Guid?>(firstId, active.ActiveProviderId);

        // 2. Desktop auth required (connector bearer rejected on /desktop/v1/rpc/admin) and non-admin principal forbidden.
        using (var unauthReq = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin"))
        {
            unauthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
            unauthReq.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            unauthReq.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.DeleteDecisionProviderAsync))!),
                Arguments =
                [
                    JsonSerializer.SerializeToElement(new DeleteDecisionProviderCommand { ProviderId = secondId, ExpectedVersion = active.Version }, HarnessJson.Options),
                    JsonSerializer.SerializeToElement(fixture.Options(), HarnessJson.Options)
                ]
            }, options: HarnessJson.Options);
            using var unauthResp = await desktopHttp.SendAsync(unauthReq);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        }
        var connectorPrincipal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(connectorPrincipal))
        {
            var forbidden = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.DeleteDecisionProviderAsync(new() { ProviderId = secondId, ExpectedVersion = active.Version }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.Forbidden, forbidden.Code);
        }

        // 3. Validation, stale version, and missing target reject without mutating catalog or other entries.
        var emptyId = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.DeleteDecisionProviderAsync(new() { ProviderId = Guid.Empty, ExpectedVersion = active.Version }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, emptyId.Code);

        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.DeleteDecisionProviderAsync(new() { ProviderId = secondId, ExpectedVersion = active.Version - 1 }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var missing = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.DeleteDecisionProviderAsync(new() { ProviderId = Guid.NewGuid(), ExpectedVersion = active.Version }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.NotFound, missing.Code);

        var untouched = await admin.GetDecisionProviderCatalogAsync();
        Assert.Equal(active.Version, untouched.Version);
        Assert.Equal(2, untouched.Providers.Count);
        Assert.Equal<Guid?>(firstId, untouched.ActiveProviderId);

        // 4. Delete the ACTIVE provider atomically: clears ActiveProviderId (does not auto-activate secondary),
        //    removes its row & encrypted secrets from SQLite, and replays idempotently on retry.
        var deleteActiveCmd = new DeleteDecisionProviderCommand { ProviderId = firstId, ExpectedVersion = untouched.Version };
        var deleteActiveKey = fixture.Options();
        var afterActiveDelete = await admin.DeleteDecisionProviderAsync(deleteActiveCmd, deleteActiveKey);
        var replayedActiveDelete = await admin.DeleteDecisionProviderAsync(deleteActiveCmd, deleteActiveKey);
        Assert.Equal(afterActiveDelete.CommandId, replayedActiveDelete.CommandId);
        Assert.Equal(untouched.Version + 1, afterActiveDelete.Data.Version);
        Assert.Null(afterActiveDelete.Data.ActiveProviderId);
        Assert.Equal(secondId, Assert.Single(afterActiveDelete.Data.Providers).ProviderId);
        Assert.False(afterActiveDelete.Data.Providers[0].Enabled);

        // Same idempotency key with a different provider target must fail with IDEMPOTENCY_CONFLICT.
        var keyReuse = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.DeleteDecisionProviderAsync(new() { ProviderId = secondId, ExpectedVersion = untouched.Version }, deleteActiveKey));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, keyReuse.Code);

        // An open editor concurrently saving the deleted ProviderId must never recreate it (stale version -> VERSION_CONFLICT; current version -> NOT_FOUND).
        var staleEditorSave = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.SaveDecisionProviderAsync(new()
            {
                ProviderId = firstId, ExpectedVersion = untouched.Version, Draft = Draft("Stale Editor Save", "replace", FakeKey)
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, staleEditorSave.Code);

        var currentEditorSave = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            admin.SaveDecisionProviderAsync(new()
            {
                ProviderId = firstId, ExpectedVersion = afterActiveDelete.Data.Version, Draft = Draft("Resurrect Deleted", "replace", FakeKey)
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.NotFound, currentEditorSave.Code);
        Assert.Equal(secondId, Assert.Single((await admin.GetDecisionProviderCatalogAsync()).Providers).ProviderId);

        // Verify deleted provider row & ciphertext are gone from SQLite, while secondary remains intact and usable.
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var remaining = read.QueryNoTracking<DecisionProviderRecord>().ToList();
            var only = Assert.Single(remaining);
            Assert.Equal(secondId, only.Id);
            Assert.DoesNotContain(FakeKey, only.SecretsJson);
            var settings = read.QueryNoTracking<DecisionTenantSettings>().Single();
            Assert.Null(settings.ActiveProviderId);
        }

        // Subsequent evaluation must report DECISION_NOT_CONFIGURED (no dangling active pointer).
        using (fixture.GetService<IPrincipalAccessor>().Push(connectorPrincipal))
        {
            var notConfigured = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                fixture.GetService<DecisionService>().EvaluateAsync(world.Project.ProjectId, null,
                    new DecisionEvaluationRequest
                    {
                        Input = "Check active cleared",
                        Questions = [new() { Id = "q1", Kind = "binary", Instructions = "Active?" }]
                    }));
            Assert.Equal(BusinessErrorCodes.DecisionNotConfigured, notConfigured.Code);
        }

        // Secondary provider's encrypted secret still decrypts cleanly, and activating then deleting inactive/last works.
        var secondTest = await admin.TestDecisionProviderAsync(new() { ProviderId = secondId });
        Assert.True(secondTest.Ok);
        Assert.Equal(secondKey, provider.LastCredential);

        // Create a third inactive provider, activate secondary, then delete inactive third without disturbing active secondary.
        var withThird = (await admin.SaveDecisionProviderAsync(new()
        {
            ExpectedVersion = afterActiveDelete.Data.Version, Draft = Draft("Tertiary Provider", "replace", "SYNTHETIC_THIRD_KEY")
        }, fixture.Options())).Data;
        var thirdId = withThird.Providers.Single(row => row.ProviderId != secondId).ProviderId;
        var secondaryActive = (await admin.SetActiveDecisionProviderAsync(new()
        {
            ProviderId = secondId, ExpectedVersion = withThird.Version
        }, fixture.Options())).Data;
        Assert.Equal<Guid?>(secondId, secondaryActive.ActiveProviderId);

        var afterInactiveDelete = (await admin.DeleteDecisionProviderAsync(new()
        {
            ProviderId = thirdId, ExpectedVersion = secondaryActive.Version
        }, fixture.Options())).Data;
        Assert.Equal(secondaryActive.Version + 1, afterInactiveDelete.Version);
        Assert.Equal<Guid?>(secondId, afterInactiveDelete.ActiveProviderId);
        Assert.Equal(secondId, Assert.Single(afterInactiveDelete.Providers).ProviderId);
        Assert.True(afterInactiveDelete.Providers[0].Enabled);

        Assert.DoesNotContain(FakeKey, string.Join("\n", fixture.Logs.Lines));
        Assert.DoesNotContain(secondKey, string.Join("\n", fixture.Logs.Lines));
        Assert.DoesNotContain(FakeKey, JsonSerializer.Serialize(fixture.Diagnostics.Records));
    }

    private async Task ActivateAsync()
    {
        var catalog = (await Admin.SaveDecisionProviderAsync(new()
        {
            ExpectedVersion = 0, Draft = Draft("Fixed", "replace", FakeKey)
        }, fixture.Options())).Data;
        await Admin.SetActiveDecisionProviderAsync(new()
        {
            ProviderId = catalog.Providers.Single().ProviderId, ExpectedVersion = catalog.Version
        }, fixture.Options());
    }

    private static DecisionRuleDraft Rule(string task, Guid agent) => new() { TaskText = task, AgentId = agent };

    private static DecisionProviderDraft Draft(string name, string? action = null, string? value = null) => new()
    {
        Name = name, TypeKey = TypeKey,
        Secrets = action is null ? new Dictionary<string, DecisionSecretEdit>() : new Dictionary<string, DecisionSecretEdit>
        { ["api_key"] = new() { Action = action, Value = value } }
    };

    private static string ToolText(CallToolResult result) => result.Content.OfType<TextContentBlock>().First().Text;

    private static T Parse<T>(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        return JsonSerializer.Deserialize<T>(ToolText(result), HarnessJson.Options)!;
    }

    private static string? ErrorCode(CallToolResult result)
    {
        Assert.True(result.IsError);
        using var json = JsonDocument.Parse(ToolText(result));
        return json.RootElement.GetProperty("error").GetProperty("business_code").GetString();
    }

    private sealed class FixedProvider : IDecisionProvider
    {
        public DecisionProviderTypeView Descriptor { get; } = new()
        {
            TypeKey = TypeKey, DisplayName = "Fixed test",
            Capabilities = new() { QuestionKinds = ["binary", "choice", "score"], MaxQuestions = 50,
                MaxOptions = 255, MaxScoreLevels = 255, ProvidesConfidence = true, ProvidesProbabilities = true },
            Fields = [new() { Key = "api_key", Label = "Key", Kind = "secret", Required = true }]
        };
        public int Calls { get; private set; }
        public string Mode { get; set; } = "match";
        public string? LastCredential { get; private set; }
        public DecisionServerProxyView? LastProxy { get; private set; }
        public DecisionEvaluationRequest? LastRequest { get; private set; }
        public void ValidateValues(IReadOnlyDictionary<string, JsonElement> values) { }

        public Task<DecisionEvaluationResult> EvaluateAsync(DecisionProviderConfiguration configuration,
            DecisionEvaluationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastCredential = configuration.Secrets["api_key"];
            LastProxy = configuration.Outbound.Proxy;
            LastRequest = request;
            if (Mode == "failure")
                throw new DecisionProviderException(BusinessErrorCodes.DecisionProviderUnavailable,
                    $"{LastCredential} {request.Input}", true);
            return Task.FromResult(new DecisionEvaluationResult
            {
                Answers = Mode == "invalid" ? [] : request.Questions.Select(Answer).ToArray(),
                Usage = new() { InputTokens = 7, OutputTokens = 0, TotalTokens = 7 }
            });
        }

        private DecisionAnswer Answer(DecisionQuestion question)
        {
            if (question.Kind == "binary")
                return new DecisionAnswer { Id = question.Id, Kind = "binary", ProbabilityTrue = 0.9, Confidence = 0.95 };
            if (question.Kind == "score")
                return new DecisionAnswer { Id = question.Id, Kind = "score", ExpectedScore = 0, Confidence = 0.95,
                    Probabilities = Enumerable.Range(0, question.Levels.Count).ToDictionary(i => i.ToString(), i => i == 0 ? 1.0 : 0.0) };
            var chosen = Mode == "unmatched" && question.Options.Any(option => option.Id == "unmatched")
                ? "unmatched" : question.Options[0].Id;
            var top = Mode == "low" ? 0.51 : 0.9;
            return new DecisionAnswer
            {
                Id = question.Id, Kind = "choice", SelectedOptionId = chosen, Confidence = Mode == "low" ? 0.51 : 0.95,
                Probabilities = question.Options.ToDictionary(option => option.Id,
                    option => option.Id == chosen ? top : (1 - top) / (question.Options.Count - 1), StringComparer.Ordinal)
            };
        }
    }
}
