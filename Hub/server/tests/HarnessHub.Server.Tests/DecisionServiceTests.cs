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
