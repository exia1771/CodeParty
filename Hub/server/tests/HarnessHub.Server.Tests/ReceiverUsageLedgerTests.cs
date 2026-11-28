using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverUsageLedgerTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-usage/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Completed_turn_is_counted_once_and_survives_replay()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var entry = Entry(receiver, "turn-a", 100, 50, occurredAt: fixture.Clock.UtcNow);
        await Accept(receiver, entry);

        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(100, dashboard.InputTokens.Value);
        Assert.Equal(50, dashboard.OutputTokens.Value);
        Assert.Equal(150, dashboard.TotalTokens.Value);
        Assert.Equal("partial", dashboard.Completeness);
        Assert.Contains("cost", dashboard.MissingDimensions);
        Assert.Equal(1, dashboard.TurnCount);

        await Accept(receiver, entry);
        dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(150, dashboard.TotalTokens.Value);

        using var conflict = await Send(receiver, entry with
        {
            EntryId = EntryId(entry.SessionKey, entry.TurnKey),
            Usage = entry.Usage with { InputTokens = Counter(101) }
        });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        using var mismatchedEntry = await Send(receiver, entry with { EntryId = Sha("not-the-same-turn") });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatchedEntry.StatusCode);
    }

    [Fact]
    public async Task Legacy_usage_without_branch_is_replayed_using_its_scoped_inbox_delivery()
    {
        var receiver = await CreateAsync();
        await Admin.InviteProjectMembersAsync(receiver.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = receiver.AgentId, ConnectorId = receiver.ConnectorId }]
        }, fixture.Options());
        var project = (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == receiver.ProjectId);
        await Admin.UpdateProjectAsync(receiver.ProjectId, new()
        {
            ExpectedVersion = project.Version,
            NotifyUnmentionedMembers = true
        }, fixture.Options());
        var branches = await Queries.GetConversationBranchesAsync(receiver.ProjectId);
        var created = await Admin.CreateConversationBranchAsync(receiver.ProjectId, new()
        {
            ExpectedBranchRevision = branches.BranchRevision,
            ExpectedActiveBranchId = branches.ActiveBranchId,
            CreateOnly = true,
            Title = "Other usage branch"
        }, fixture.Options());
        var otherBranch = created.Data.Branches.Single(item => item.BranchId != branches.ActiveBranchId);
        await Renew(receiver);

        await Commands.SendMessageAsync(receiver.ProjectId, new()
        {
            Body = "Synthetic usage input",
            ClientMessageId = Guid.NewGuid().ToString("N")
        }, fixture.Options());
        using var inbox = await fixture.GetJsonAsync(receiver.Client, $"/api/v1/projects/{receiver.ProjectId}/inbox?after=0");
        var delivery = Assert.Single(inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(),
            item => item.GetProperty("event_type").GetString() == "message.created");
        Assert.Equal(branches.ActiveBranchId, delivery.GetProperty("branch_id").GetGuid());
        var legacy = Entry(receiver, "legacy-branch", 100, 50, fixture.Clock.UtcNow) with
        {
            SourceEventId = delivery.GetProperty("event_id").GetGuid()
        };

        using var wrongBranch = await Send(receiver, legacy with { BranchId = otherBranch.BranchId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongBranch.StatusCode);
        using var error = JsonDocument.Parse(await wrongBranch.Content.ReadAsStringAsync());
        var details = error.RootElement.GetProperty("error");
        Assert.Equal(BusinessErrorCodes.ValidationError, details.GetProperty("code").GetString());
        Assert.Equal("entries.branch_id", details.GetProperty("details").GetProperty("field").GetString());
        await Accept(receiver, legacy);
        await Accept(receiver, legacy with { BranchId = branches.ActiveBranchId });
        await Accept(receiver, legacy);
        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(1, dashboard.TurnCount);
        Assert.Equal(150, dashboard.TotalTokens.Value);
    }

    [Fact]
    public async Task Missing_date_is_kept_for_all_history_and_excluded_from_a_range()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var known = Entry(receiver, "turn-known", 10, 5, occurredAt: fixture.Clock.UtcNow);
        var unknown = Entry(receiver, "turn-unknown", 7, 3, occurredAt: null);
        await Accept(receiver, known, unknown);

        var all = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(25, all.TotalTokens.Value);
        Assert.Equal(2, all.TurnCount);
        Assert.Contains(all.ByDay, day => day.DateUnknown && day.TotalTokens.Value == 10);

        var ranged = await Admin.GetUsageDashboardAsync(receiver.TeamId, new()
        {
            From = fixture.Clock.UtcNow.AddDays(-1),
            To = fixture.Clock.UtcNow.AddDays(1)
        });
        Assert.Equal(15, ranged.TotalTokens.Value);
        Assert.Contains(ranged.Notes, note => note.Contains("no native completion time", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Model_provider_grouping_and_unknown_model_are_separate()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        await Accept(receiver,
            Entry(receiver, "turn-model", 10, 5, fixture.Clock.UtcNow, provider: "p", model: "m"),
            Entry(receiver, "turn-no-model", 3, 2, fixture.Clock.UtcNow, model: null));

        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Contains(dashboard.ByModel, row => row.Provider == "p" && row.ModelId == "m" && !row.ModelUnknown);
        Assert.Contains(dashboard.ByModel, row => row.ModelUnknown && row.TotalTokens.Value == 5);

        var unknown = await Admin.GetUsageDashboardAsync(receiver.TeamId,
            new() { ModelId = UsageDashboardQuery.UnknownModelId });
        Assert.Equal(5, unknown.TotalTokens.Value);
        Assert.True(Assert.Single(unknown.ByModel).ModelUnknown);

        var known = await Admin.GetUsageDashboardAsync(receiver.TeamId,
            new() { ModelProvider = " p ", ModelId = " m " });
        Assert.Equal(15, known.TotalTokens.Value);
        Assert.False(Assert.Single(known.ByModel).ModelUnknown);
    }

    [Fact]
    public async Task Performance_averages_use_paired_samples_and_zero_output_is_valid()
    {
        var receiver = await CreateAsync();
        await Renew(receiver);
        var sample = new ReceiverOutputThroughput
        {
            SampleId = "sample-1",
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.VisibleOutput,
            OutputTokens = Counter(100),
            ElapsedMs = new CounterValue { Value = 1000, Quality = MetricQuality.Reported, Source = "fixture" }
        };
        await Accept(receiver,
            Entry(receiver, "turn-perf", 10, 100, fixture.Clock.UtcNow) with
            {
                TurnDurationMs = 2000,
                OutputThroughput = sample
            },
            Entry(receiver, "turn-zero", 10, 0, fixture.Clock.UtcNow) with
            {
                TurnDurationMs = 1000,
                OutputThroughput = new ReceiverOutputThroughput
                {
                    SampleId = "sample-2",
                    TimingBasis = ReceiverTimingBases.TurnWall,
                    Scope = ReceiverThroughputScopes.Turn,
                    TokenBasis = ReceiverTokenBases.VisibleOutput,
                    OutputTokens = Counter(0),
                    ElapsedMs = new CounterValue { Value = 1000, Quality = MetricQuality.Reported, Source = "fixture" }
                }
            });

        var dashboard = await Admin.GetUsageDashboardAsync(receiver.TeamId, new());
        Assert.Equal(1500, dashboard.Performance!.AverageTurnDurationMs);
        Assert.Equal(2, dashboard.Performance.TurnDurationSampleCount);
        var throughput = Assert.Single(dashboard.Performance.OutputThroughput);
        Assert.Equal(50, throughput.TokensPerSecond);
        Assert.Equal(2, throughput.SampleCount);
    }

    [Fact]
    public async Task Dashboard_rolls_up_clone_history_by_source_through_archive_and_filters()
    {
        var source = await CreateAsync();
        var branches = await Queries.GetConversationBranchesAsync(source.ProjectId);
        var created = await Admin.CreateConversationBranchAsync(source.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = branches.BranchRevision,
            ExpectedActiveBranchId = branches.ActiveBranchId,
            CreateOnly = true,
            Title = "Fixed clone usage branch"
        }, fixture.Options());
        var cloneBranch = created.Data.Branches.Single(branch => branch.BranchId != branches.ActiveBranchId);

        async Task<Receiver> CloneAsync(Receiver parent)
        {
            var clone = (await Admin.CreateFriendCloneAsync(parent.ProjectId, new CreateFriendCloneCommand
            {
                SourceMembershipId = parent.MembershipId,
                BranchId = cloneBranch.BranchId,
                ExpectedBranchRevision = created.Data.BranchRevision
            }, fixture.Options())).Data;
            var token = (await Admin.IssueAccessTokenAsync(clone.ConnectorId, new(), fixture.Options())).Data.Token!;
            return new(parent.TeamId, clone.AgentId, parent.ProjectId, clone.MembershipId, clone.ConnectorId,
                fixture.CreateClient(token), Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
        }

        var clone = await CloneAsync(source);
        var nested = await CloneAsync(clone);
        var now = fixture.Clock.UtcNow;
        await Renew(source);
        await Renew(clone);
        await Renew(nested);

        static ReceiverOutputThroughput Throughput(string id, long tokens, long elapsed) => new()
        {
            SampleId = id,
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.VisibleOutput,
            OutputTokens = Counter(tokens),
            ElapsedMs = Counter(elapsed)
        };
        static ReceiverCostEstimate Cost(string currency, string amount) => new()
        {
            Amounts = [new() { Currency = currency, Amount = amount }],
            Quality = "estimated",
            Completeness = "complete",
            Source = "receiver.configured_prices"
        };
        async Task SyncLifetimeAsync(Receiver receiver, string currency, string amount)
        {
            using var response = await receiver.Client.PostAsync("/api/v1/receiver-costs/sync",
                new StringContent(JsonSerializer.Serialize(new ReceiverCostSync
                {
                    ReceiverInstanceId = receiver.InstanceId,
                    Scopes = [new() { ScopeId = Sha("lifetime"), Revision = 1, Estimate = Cost(currency, amount) }]
                }, HarnessJson.Options), Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
        }
        await SyncLifetimeAsync(source, "USD", "2");
        await SyncLifetimeAsync(clone, "CNY", "8");
        await SyncLifetimeAsync(nested, "USD", "3");
        await Accept(source, Entry(source, "source", 10, 100, now.AddDays(-1), model: "source-model") with
        {
            TurnDurationMs = 1000,
            OutputThroughput = Throughput("source-sample", 100, 1000),
            Cost = Cost("USD", "2")
        });
        await Accept(clone, Entry(clone, "clone", 30, 60, now, model: "clone-model") with
        {
            BranchId = cloneBranch.BranchId,
            TurnDurationMs = 3000,
            OutputThroughput = Throughput("clone-sample", 60, 3000),
            Cost = Cost("CNY", "8")
        });
        await Accept(nested, Entry(nested, "nested", 5, 20, now, model: "clone-model") with
        {
            TurnDurationMs = 6000,
            OutputThroughput = Throughput("nested-sample", 20, 6000)
        });

        var beforeArchive = await Admin.GetUsageDashboardAsync(source.TeamId, new());
        Assert.Equal(source.AgentId, Assert.Single(beforeArchive.Friends).AgentId);
        Assert.Equal(225, beforeArchive.TotalTokens.Value);

        var latest = await Queries.GetConversationBranchesAsync(source.ProjectId);
        await Admin.DeleteConversationBranchAsync(source.ProjectId, cloneBranch.BranchId, new DeleteConversationBranchCommand
        {
            ExpectedActiveBranchId = latest.ActiveBranchId,
            ExpectedBranchRevision = latest.BranchRevision,
            ExpectedVersion = cloneBranch.Version
        }, fixture.Options());
        var roster = (await Admin.GetTeamAgentsAsync(source.TeamId)).Agents;
        var sourceProfile = Assert.Single(roster);
        Assert.Equal(source.AgentId, sourceProfile.AgentId);

        var dashboard = await Admin.GetUsageDashboardAsync(source.TeamId, new() { AgentIds = [source.AgentId] });
        var friend = Assert.Single(dashboard.Friends);
        Assert.Equal(source.AgentId, friend.AgentId);
        Assert.False(friend.IsClone);
        Assert.Equal(225, friend.TotalTokens.Value);
        Assert.Equal(225, dashboard.TotalTokens.Value);
        Assert.Equal(3, friend.TurnCount);
        Assert.Contains(friend.CostByCurrency, cost => cost.Currency == "USD" && cost.Amount == "2");
        Assert.Contains(friend.CostByCurrency, cost => cost.Currency == "CNY" && cost.Amount == "8");
        Assert.Contains("cost", friend.MissingDimensions);
        Assert.Equal(18, Assert.Single(friend.Performance!.OutputThroughput).TokensPerSecond);
        Assert.Equal(3, friend.Performance.TurnDurationSampleCount);
        Assert.Equal(2, friend.ByDay.Count);

        var filtered = await Admin.GetUsageDashboardAsync(source.TeamId, new()
        {
            AgentIds = [source.AgentId, nested.AgentId],
            From = now.AddHours(-1),
            ModelId = "clone-model"
        });
        Assert.Equal(source.AgentId, Assert.Single(filtered.Friends).AgentId);
        Assert.Equal(115, filtered.TotalTokens.Value);
        Assert.Equal(115, Assert.Single(filtered.ByModel).TotalTokens.Value);
        Assert.Equal(115, Assert.Single(filtered.ByDay).TotalTokens.Value);
        Assert.Contains(filtered.LifetimeCostByCurrency, cost => cost.Currency == "USD" && cost.Amount == "5");
        Assert.Contains(filtered.LifetimeCostByCurrency, cost => cost.Currency == "CNY" && cost.Amount == "8");
        Assert.Equal(filtered.LifetimeCostByCurrency, Assert.Single(filtered.Friends).LifetimeCostByCurrency);
        var legacy = await Admin.GetUsageDashboardAsync(source.TeamId, new() { AgentIds = [nested.AgentId] });
        Assert.Equal(225, legacy.TotalTokens.Value);

        await Admin.UpdateAgentAsync(source.AgentId, new() { ExpectedVersion = sourceProfile.Version, Archived = true }, fixture.Options());
        Assert.Empty((await Admin.GetUsageDashboardAsync(source.TeamId, new())).Friends);
        var includingArchived = Assert.Single((await Admin.GetUsageDashboardAsync(source.TeamId, new() { IncludeArchived = true })).Friends);
        Assert.True(includingArchived.Archived);
        Assert.Equal(225, includingArchived.TotalTokens.Value);
    }

    private async Task<Receiver> CreateAsync()
    {
        fixture.Clock.Offset = TimeSpan.Zero;
        var team = (await Admin.CreateTeamAsync(new() { Name = "Fixed usage ledger fixture" }, fixture.Options())).Data;
        await fixture.EnsureRoleAsync(team.TeamId, "developer");
        var agent = (await Admin.CreateAgentAsync(team.TeamId,
            new() { Name = "Fixed usage ledger friend", Role = "developer", Responsibilities = "Fixed" }, fixture.Options())).Data;
        var project = (await Admin.CreateProjectAsync(team.TeamId,
            new() { Name = "Fixed usage ledger group", MemberAgentIds = [agent.AgentId] }, fixture.Options())).Data;
        await Admin.SetAgentProjectAccessAsync(project.ProjectId, agent.AgentId, new() { Granted = true }, fixture.Options());
        var connector = (await Admin.CreateConnectorAsync(agent.AgentId,
            new() { EntryType = "http", ProjectAllowlist = [project.ProjectId] }, fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new(), fixture.Options())).Data.Token!;
        var members = await Queries.GetMembersAsync(project.ProjectId);
        return new(team.TeamId, agent.AgentId, project.ProjectId, members.Members.Single().MembershipId,
            connector.ConnectorId, fixture.CreateClient(token), Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
    }

    private async Task Renew(Receiver receiver)
    {
        using var response = await fixture.PostCommandRawAsync(receiver.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand
            {
                InstallationId = receiver.InstallationId,
                ReceiverInstanceId = receiver.InstanceId,
                InstanceStartedAt = receiver.StartedAt,
                Seq = 1,
                TtlSeconds = 120
            }, HarnessJson.Options), ReceiverKeys.Renew(receiver.InstanceId, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private ReceiverUsageEntry Entry(Receiver receiver, string seed, long input, long output,
        DateTimeOffset? occurredAt, string? provider = null, string? model = "fixed-model")
    {
        var sessionKey = Sha(seed + ":session");
        var turnKey = Sha(seed + ":turn");
        return new()
        {
            EntryId = EntryId(sessionKey, turnKey),
            SessionKey = sessionKey,
            TurnKey = turnKey,
            ProjectId = receiver.ProjectId,
            MembershipId = receiver.MembershipId,
            OccurredAt = occurredAt,
            Model = model is null ? null : new() { Provider = provider, ModelId = model },
            Usage = new()
            {
                Coverage = "self",
                InputTokens = Counter(input),
                OutputTokens = Counter(output),
                CachedInputTokens = Counter(0),
                ReasoningOutputTokens = Counter(0)
            },
            ObservedAt = fixture.Clock.UtcNow
        };
    }

    private static CounterValue Counter(long value) => new()
    { Value = value, Quality = MetricQuality.Reported, Source = "fixture" };

    private static string EntryId(string sessionKey, string turnKey) => Sha(sessionKey + ":" + turnKey);
    private static string Sha(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));

    private Task<HttpResponseMessage> Send(Receiver receiver, params ReceiverUsageEntry[] entries) =>
        receiver.Client.PostAsync(Endpoint, new StringContent(JsonSerializer.Serialize(new ReceiverUsageSync
        {
            ReceiverInstanceId = receiver.InstanceId,
            Entries = entries
        }, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private async Task Accept(Receiver receiver, params ReceiverUsageEntry[] entries)
    {
        using var response = await Send(receiver, entries);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
    }

    private sealed record Receiver(Guid TeamId, Guid AgentId, Guid ProjectId, Guid MembershipId, Guid ConnectorId,
        HttpClient Client, Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt);
}
