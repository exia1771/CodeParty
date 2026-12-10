using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Application;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class TelemetryTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public TelemetryTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Dashboard_model_filters_include_unknown_run_telemetry()
    {
        var (world, known) = await CreateRunAsync();
        var unknown = await CreateSecondRunAsync(world, "Unknown model telemetry");
        await fixture.SendCommandAsync<ReportTelemetryResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.TelemetryReport, BuildReport(known.RunId, known.RootSpanId, 1, "known-model", input: 20));
        await fixture.SendCommandAsync<ReportTelemetryResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.TelemetryReport, BuildReport(unknown.RunId, unknown.RootSpanId, 1, "unknown-model", input: 40) with
            {
                Model = new RuntimeModel { Basis = ModelBasis.Unknown }
            });

        var admin = fixture.GetService<IAdminService>();
        var all = await admin.GetUsageDashboardAsync(world.Team.TeamId, new());
        Assert.Equal(2, all.RunCount);
        Assert.Contains(all.ByModel, model => model.ModelUnknown && model.RunCount == 1);

        var unknownModel = await admin.GetUsageDashboardAsync(world.Team.TeamId,
            new() { ModelId = UsageDashboardQuery.UnknownModelId });
        Assert.Equal(1, unknownModel.RunCount);
        Assert.Equal(40, unknownModel.InputTokens.Value);
        Assert.True(Assert.Single(unknownModel.ByModel).ModelUnknown);

        var unknownProvider = await admin.GetUsageDashboardAsync(world.Team.TeamId,
            new() { ModelProvider = UsageDashboardQuery.UnknownModelId });
        Assert.Equal(40, unknownProvider.InputTokens.Value);

        var knownModel = await admin.GetUsageDashboardAsync(world.Team.TeamId,
            new() { ModelProvider = " test-provider ", ModelId = " model-a " });
        Assert.Equal(1, knownModel.RunCount);
        Assert.Equal(20, knownModel.InputTokens.Value);
        Assert.False(Assert.Single(knownModel.ByModel).ModelUnknown);
    }

    [Fact]
    public async Task Dashboard_cache_hits_require_complete_paired_run_coverage()
    {
        var (world, first) = await CreateRunAsync();
        var zero = await CreateSecondRunAsync(world, "Cache zero");
        var partial = await CreateSecondRunAsync(world, "Cache partial");
        var unknown = await CreateSecondRunAsync(world, "Cache unknown");
        foreach (var report in new[]
        {
            BuildReport(first.RunId, first.RootSpanId, 1, "cache-first", input: 100, cached: 50),
            BuildReport(zero.RunId, zero.RootSpanId, 1, "cache-zero", input: 300, cached: 0, inputQuality: MetricQuality.Estimated),
            BuildReport(partial.RunId, partial.RootSpanId, 1, "cache-partial", input: 900, cached: 700) with
            { ChildrenVisibility = ChildrenVisibility.Partial },
            BuildReport(unknown.RunId, unknown.RootSpanId, 1, "cache-unknown", input: 1000, cached: null)
        })
            await fixture.SendCommandAsync<ReportTelemetryResult>(world.Lead.Client, world.Project.ProjectId,
                CommandOperations.TelemetryReport, report);

        var all = await fixture.GetService<IAdminService>().GetUsageDashboardAsync(world.Team.TeamId, new());
        Assert.Equal(4, all.RunCount);
        Assert.Equal(2300, all.InputTokens.Value);
        var summary = all.CacheHits!;
        Assert.Equal(4, summary.RecordCount);
        Assert.Equal(2, summary.SampleCount);
        Assert.Equal(1, summary.EstimatedSampleCount);
        Assert.Equal("50", summary.CachedInputTokens);
        Assert.Equal("400", summary.InputTokens);
        Assert.Equal(0.125, summary.HitRate);
        Assert.Equal("partial", summary.Completeness);
        Assert.Equal("estimated", summary.Quality);
        Assert.Equal("run_telemetry", Assert.Single(summary.EstimatedSources));
    }

    [Fact]
    public async Task Duplicate_reports_succeed_and_conflicting_sequences_are_rejected()
    {
        var (world, run) = await CreateRunAsync();
        var report = BuildReport(run.RunId, run.RootSpanId, 1, "group-1", input: 100);

        var first = await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            report);

        Assert.False(first.Data.Duplicate);

        var duplicate = await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            report);

        Assert.True(duplicate.Data.Duplicate);
        Assert.Equal(1, duplicate.Data.Seq);

        var sameIdDifferentContent = report with
        {
            Usage = report.Usage with { InputTokens = Counter(200) }
        };
        using var sameIdResponse = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            JsonSerializer.SerializeToElement(sameIdDifferentContent, HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Conflict, sameIdResponse.StatusCode);
        Assert.Equal("TELEMETRY_CONFLICT", await ReadErrorCode(sameIdResponse));

        var sameSequenceDifferentId = report with
        {
            ReportId = Guid.NewGuid(),
            Usage = report.Usage with { InputTokens = Counter(300) }
        };
        using var sameSequenceResponse = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            JsonSerializer.SerializeToElement(sameSequenceDifferentId, HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Conflict, sameSequenceResponse.StatusCode);
        Assert.Equal("TELEMETRY_CONFLICT", await ReadErrorCode(sameSequenceResponse));
    }

    [Fact]
    public async Task Reported_regression_is_rejected_while_estimate_to_reported_correction_is_allowed()
    {
        var (world, run) = await CreateRunAsync();

        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(run.RunId, run.RootSpanId, 1, "group-regression", input: 100, inputQuality: MetricQuality.Estimated));

        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(run.RunId, run.RootSpanId, 2, "group-regression", input: 90, inputQuality: MetricQuality.Reported));

        using var regression = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            JsonSerializer.SerializeToElement(
                BuildReport(run.RunId, run.RootSpanId, 3, "group-regression", input: 80),
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, regression.StatusCode);
        Assert.Equal("METRIC_REGRESSION", await ReadErrorCode(regression));
    }

    [Fact]
    public async Task Usage_group_conflict_and_cached_tokens_above_input_are_rejected()
    {
        var (world, run) = await CreateRunAsync();
        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(run.RunId, run.RootSpanId, 1, "group-shared", input: 100));

        var child = await fixture.SendCommandAsync<CreateSpanResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.SpansCreate,
            new CreateSpanCommand
            {
                RunId = run.RunId,
                ParentSpanId = run.RootSpanId,
                Kind = "sub_agent",
                Label = "child"
            });

        using var groupConflict = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            JsonSerializer.SerializeToElement(
                BuildReport(run.RunId, child.Data.SpanId, 1, "group-shared", input: 40),
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.Conflict, groupConflict.StatusCode);
        Assert.Equal("USAGE_GROUP_CONFLICT", await ReadErrorCode(groupConflict));

        using var cachedConflict = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            JsonSerializer.SerializeToElement(
                BuildReport(run.RunId, run.RootSpanId, 2, "group-shared", input: 100, cached: 200),
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, cachedConflict.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(cachedConflict));
    }

    [Fact]
    public async Task Run_usage_sums_self_children_and_keeps_cost_in_decimal()
    {
        var (world, run) = await CreateRunAsync();
        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(run.RunId, run.RootSpanId, 1, "group-root", input: 100, cost: "0.1"));

        var child = await fixture.SendCommandAsync<CreateSpanResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.SpansCreate,
            new CreateSpanCommand
            {
                RunId = run.RunId,
                ParentSpanId = run.RootSpanId,
                Kind = "sub_agent",
                Label = "child"
            });

        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(run.RunId, child.Data.SpanId, 1, "group-child", input: 40, cost: "0.2"));

        using var usage = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/usage?scope=run&scope_id={run.RunId}");
        var data = usage.RootElement.GetProperty("data");

        Assert.Equal(140, data.GetProperty("input_tokens").GetProperty("value").GetInt64());
        Assert.Equal("reported", data.GetProperty("input_tokens").GetProperty("quality").GetString());
        Assert.Equal("complete", data.GetProperty("input_tokens").GetProperty("completeness").GetString());

        var cost = data.GetProperty("cost_by_currency")[0];
        Assert.Equal("USD", cost.GetProperty("currency").GetString());
        Assert.Equal("0.3", cost.GetProperty("amount").GetString());

        using var taskUsage = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/usage?scope=task&scope_id={run.TaskId}");
        Assert.Equal(140, taskUsage.RootElement.GetProperty("data").GetProperty("input_tokens").GetProperty("value").GetInt64());

        using var agentUsage = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/usage?scope=agent&scope_id={world.Lead.Agent.AgentId}");
        Assert.Equal(140, agentUsage.RootElement.GetProperty("data").GetProperty("input_tokens").GetProperty("value").GetInt64());

        using var projectUsage = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/usage?scope=project");
        Assert.Equal(140, projectUsage.RootElement.GetProperty("data").GetProperty("input_tokens").GetProperty("value").GetInt64());

        using var tree = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/runs/{run.RunId}/tree");
        var root = tree.RootElement.GetProperty("data").GetProperty("root");
        Assert.Equal(run.RootSpanId, root.GetProperty("span_id").GetGuid());
        Assert.Equal(1, root.GetProperty("children").GetArrayLength());
        Assert.Equal("child", root.GetProperty("children")[0].GetProperty("label").GetString());
    }

    [Fact]
    public async Task Run_without_telemetry_keeps_project_usage_partial()
    {
        var (world, run) = await CreateRunAsync();
        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(run.RunId, run.RootSpanId, 1, "group-no-telemetry", input: 100));

        // Claimed but no run started and no span reported: its usage is unknown, not zero.
        var silentTask = await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            "Silent run",
            "Claimed without telemetry");
        await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = silentTask.TaskId, ExpectedVersion = 1 });

        using var usage = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/usage?scope=project");
        var data = usage.RootElement.GetProperty("data");

        Assert.Equal(100, data.GetProperty("input_tokens").GetProperty("value").GetInt64());
        Assert.Equal("partial", data.GetProperty("input_tokens").GetProperty("completeness").GetString());
        var cost = data.GetProperty("cost_by_currency")[0];
        Assert.Equal("0.1", cost.GetProperty("amount").GetString());
        Assert.Equal("partial", cost.GetProperty("completeness").GetString());
    }

    [Fact]
    public async Task Context_over_limit_is_flagged_without_clamping_reported_values()
    {
        var (world, run) = await CreateRunAsync();
        var report = BuildReport(run.RunId, run.RootSpanId, 1, "group-limit", input: 10) with
        {
            Context = BuildReport(run.RunId, run.RootSpanId, 1, "group-limit", input: 10).Context with
            {
                UsedTokens = Counter(200000),
                WindowTokens = new WindowValue
                {
                    Value = 128000,
                    Quality = MetricQuality.Reported,
                    Source = "test"
                }
            }
        };

        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            report);

        using var tree = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/runs/{run.RunId}/tree");
        var root = tree.RootElement.GetProperty("data").GetProperty("root");

        Assert.True(root.GetProperty("over_limit").GetBoolean());
        Assert.Equal(
            200000,
            root.GetProperty("latest").GetProperty("context").GetProperty("used_tokens").GetProperty("value").GetInt64());
        Assert.Equal(
            128000,
            root.GetProperty("latest").GetProperty("context").GetProperty("window_tokens").GetProperty("value").GetInt64());
    }

    [Fact]
    public async Task Member_status_returns_each_active_run_instead_of_one_model()
    {
        var (world, first) = await CreateRunAsync("First task");
        var second = await CreateSecondRunAsync(world, "Second task");

        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(first.RunId, first.RootSpanId, 1, "group-a", input: 10, modelId: "model-a"));

        await fixture.SendCommandAsync<ReportTelemetryResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            BuildReport(second.RunId, second.RootSpanId, 1, "group-b", input: 20, modelId: "model-b"));

        using var status = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/members/{world.Lead.Agent.AgentId}/status");
        var data = status.RootElement.GetProperty("data");

        Assert.Equal(2, data.GetProperty("active_run_count").GetInt32());
        var runs = data.GetProperty("runs");
        Assert.Equal(2, runs.GetArrayLength());
        var models = runs.EnumerateArray()
            .Select(run => run.GetProperty("latest").GetProperty("model").GetProperty("id").GetString())
            .ToArray();
        Assert.Contains("model-a", models);
        Assert.Contains("model-b", models);
    }

    [Fact]
    public async Task Another_connector_of_the_same_agent_cannot_report_for_the_run()
    {
        var (world, run) = await CreateRunAsync();
        var admin = fixture.GetService<IAdminService>();
        var connector = await admin.CreateConnectorAsync(
            world.Lead.Agent.AgentId,
            new CreateConnectorCommand
            {
                EntryType = "http",
                ProjectAllowlist = new[] { world.Project.ProjectId }
            },
            fixture.Options());
        var token = await admin.IssueAccessTokenAsync(
            connector.Data.ConnectorId,
            new IssueAccessTokenCommand(),
            fixture.Options());
        using var otherClient = fixture.CreateClient(token.Data.Token!);

        using var response = await fixture.PostCommandRawAsync(
            otherClient,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            JsonSerializer.SerializeToElement(
                BuildReport(run.RunId, run.RootSpanId, 1, "group-hijack", input: 50),
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("FORBIDDEN", await ReadErrorCode(response));
    }

    [Fact]
    public async Task Too_many_reports_return_429_with_retry_after()
    {
        var (world, run) = await CreateRunAsync();
        var options = fixture.GetService<HarnessHubServerOptions>();
        var previousFrozen = fixture.Clock.FrozenUtcNow;
        options.TelemetryRateLimitEnabled = true;
        options.TelemetryMaxPerSpanPerSecond = 1;
        options.TelemetryMaxPerConnectorPerSecond = 10;

        try
        {
            fixture.Clock.FrozenUtcNow = fixture.Clock.UtcNow;

            await fixture.SendCommandAsync<ReportTelemetryResult>(
                world.Lead.Client,
                world.Project.ProjectId,
                CommandOperations.TelemetryReport,
                BuildReport(run.RunId, run.RootSpanId, 1, "group-rate", input: 10));

            using var limited = await fixture.PostCommandRawAsync(
                world.Lead.Client,
                world.Project.ProjectId,
                CommandOperations.TelemetryReport,
                JsonSerializer.SerializeToElement(
                    BuildReport(run.RunId, run.RootSpanId, 2, "group-rate", input: 20),
                    HarnessJson.Options));

            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal("RATE_LIMITED", await ReadErrorCode(limited));
            Assert.Equal("1", limited.Headers.RetryAfter?.ToString());
        }
        finally
        {
            fixture.Clock.FrozenUtcNow = previousFrozen;
            options.TelemetryRateLimitEnabled = false;
            options.TelemetryMaxPerSpanPerSecond = 1;
            options.TelemetryMaxPerConnectorPerSecond = 10;
        }
    }

    [Fact]
    public async Task Span_depth_is_limited_and_missing_parents_are_not_found()
    {
        var (world, run) = await CreateRunAsync();
        var parent = run.RootSpanId;

        for (var depth = 2; depth <= 8; depth++)
        {
            var child = await fixture.SendCommandAsync<CreateSpanResult>(
                world.Lead.Client,
                world.Project.ProjectId,
                CommandOperations.SpansCreate,
                new CreateSpanCommand
                {
                    RunId = run.RunId,
                    ParentSpanId = parent,
                    Kind = "sub_agent",
                    Label = $"depth-{depth}"
                });
            parent = child.Data.SpanId;
        }

        using var tooDeep = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.SpansCreate,
            JsonSerializer.SerializeToElement(
                new CreateSpanCommand
                {
                    RunId = run.RunId,
                    ParentSpanId = parent,
                    Kind = "sub_agent",
                    Label = "depth-9"
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooDeep.StatusCode);

        using var missing = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.SpansCreate,
            JsonSerializer.SerializeToElement(
                new CreateSpanCommand
                {
                    RunId = run.RunId,
                    ParentSpanId = Guid.NewGuid(),
                    Kind = "sub_agent",
                    Label = "orphan"
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("PARENT_NOT_FOUND", await ReadErrorCode(missing));
    }

    [Fact]
    public async Task Exact_window_basis_with_a_configured_window_is_rejected()
    {
        var (world, run) = await CreateRunAsync();
        var report = BuildReport(run.RunId, run.RootSpanId, 1, "group-context", input: 10) with
        {
            Context = BuildReport(run.RunId, run.RootSpanId, 1, "group-context", input: 10).Context with
            {
                Basis = ContextBasis.ExactWindow
            }
        };

        using var response = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TelemetryReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(response));
    }

    [Fact]
    public async Task Duplicate_root_span_and_unauthorized_reporter_are_rejected()
    {
        var (world, run) = await CreateRunAsync();

        using var duplicateRoot = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.SpansCreate,
            JsonSerializer.SerializeToElement(
                new CreateSpanCommand { RunId = run.RunId, Kind = "root", Label = "second root" },
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, duplicateRoot.StatusCode);

        using var unauthorized = await fixture.PostCommandRawAsync(
            world.Reviewer!.Client,
            world.Project.ProjectId,
            CommandOperations.SpansCreate,
            JsonSerializer.SerializeToElement(
                new CreateSpanCommand
                {
                    RunId = run.RunId,
                    ParentSpanId = run.RootSpanId,
                    Kind = "sub_agent",
                    Label = "not mine"
                },
                HarnessJson.Options));

        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
    }

    private async Task<(World World, RunSetup Run)> CreateRunAsync(string title = "Telemetry task")
    {
        var world = await fixture.CreateWorldAsync();
        var run = await CreateSecondRunAsync(world, title);
        return (world, run);
    }

    private async Task<RunSetup> CreateSecondRunAsync(World world, string title)
    {
        var taskId = (await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            title)).TaskId;

        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = taskId, ExpectedVersion = 1 });

        await fixture.SendCommandAsync<RunStateResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.RunsStarted,
            new StartRunCommand
            {
                RunId = claim.Data.RunId,
                TaskId = taskId,
                ExpectedVersion = claim.Data.Version
            });

        var root = await fixture.SendCommandAsync<CreateSpanResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.SpansCreate,
            new CreateSpanCommand
            {
                RunId = claim.Data.RunId,
                Kind = "root",
                Label = "root"
            });

        return new RunSetup(claim.Data.RunId, root.Data.SpanId, taskId);
    }

    private static RuntimeReport BuildReport(
        Guid runId,
        Guid spanId,
        long seq,
        string usageGroup,
        long? input,
        long? output = 10,
        long? cached = null,
        MetricQuality inputQuality = MetricQuality.Reported,
        string cost = "0.1",
        string modelId = "model-a")
    {
        return new RuntimeReport
        {
            ContractVersion = "1.0",
            ReportId = Guid.NewGuid(),
            RunId = runId,
            SpanId = spanId,
            Seq = seq,
            ObservedAt = DateTimeOffset.UtcNow,
            UsageGroupId = usageGroup,
            Model = new RuntimeModel
            {
                Provider = "test-provider",
                Id = modelId,
                DisplayName = "Test Model",
                Basis = ModelBasis.Effective,
                Source = "test"
            },
            Reasoning = new RuntimeReasoning
            {
                EffortRaw = "high",
                Basis = ReasoningBasis.Effective,
                Source = "test"
            },
            Activity = new RuntimeActivity
            {
                State = ActivityState.Working,
                Summary = "working"
            },
            Context = new RuntimeContext
            {
                UsedTokens = Counter(1000),
                WindowTokens = new WindowValue
                {
                    Value = 128000,
                    Quality = MetricQuality.Configured,
                    Source = "config"
                },
                Basis = ContextBasis.EstimatedWindow,
                CompactionCount = 0,
                PublicSummary = "public context"
            },
            Usage = new RuntimeUsage
            {
                Coverage = UsageCoverage.Self,
                InputTokens = Counter(input, inputQuality),
                OutputTokens = Counter(output),
                CachedInputTokens = Counter(cached),
                ReasoningOutputTokens = Counter(null, MetricQuality.Unknown)
            },
            Cost = new RuntimeCost
            {
                Amount = cost,
                Currency = "USD",
                Quality = MetricQuality.Reported,
                Coverage = UsageCoverage.Self,
                Basis = null,
                Source = "test"
            },
            ChildrenVisibility = ChildrenVisibility.Complete
        };
    }

    private static CounterValue Counter(long? value, MetricQuality? quality = null)
    {
        var effective = quality ?? (value is null ? MetricQuality.Unknown : MetricQuality.Reported);
        return new CounterValue
        {
            Value = value,
            Quality = effective,
            Source = value is null ? null : "test"
        };
    }

    private static async Task<string> ReadErrorCode(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }

    private sealed record RunSetup(Guid RunId, Guid RootSpanId, Guid TaskId);
}
