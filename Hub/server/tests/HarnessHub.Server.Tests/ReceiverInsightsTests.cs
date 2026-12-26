using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>docs/contracts/acp-participation.md §15: chat runtime on receivers.report and receivers.thoughts.</summary>
public sealed partial class ReceiverInsightsTests : IClassFixture<ServerTestFixture>
{
    private const string Thoughts = "receivers.thoughts";

    /// <summary>Fixed fake thinking text; real model output never enters tests.</summary>
    private const string FakeThought = "FAKE-THOUGHT-7f3a 固定假文本\n第二行\t制表";

    private readonly ServerTestFixture fixture;

    public ReceiverInsightsTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
        fixture.Clock.Offset = TimeSpan.Zero;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Runtime_is_projected_kept_without_runtime_and_an_older_one_is_dropped()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        var observed = DateTimeOffset.UtcNow.AddSeconds(-30);

        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 1, Runtime(observed, 41250))).StatusCode);

        var view = (await ReceiverOfAsync(route))!.Runtime;
        Assert.NotNull(view);
        Assert.Equal("deepseek-v4", view.Model!.Id);
        Assert.Equal(ModelBasis.Configured, view.Model.Basis);
        Assert.Equal("high", view.Reasoning!.EffortRaw);
        Assert.Equal(41250, view.Context!.UsedTokens.Value);
        Assert.Equal(MetricQuality.Estimated, view.Context.UsedTokens.Quality);
        Assert.Equal(131072, view.Context.WindowTokens.Value);
        Assert.Equal("unsupported", view.Usage!.Coverage);
        Assert.Null(view.Usage.InputTokens.Value);
        Assert.Equal(12400, view.Turn!.DurationMs);

        // The route's own connector sees it over HTTP; another group member's connector does not.
        using (var own = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.Project.ProjectId}/members"))
        {
            var runtime = WorkerOf(own, route).GetProperty("receiver").GetProperty("runtime");
            Assert.Equal("deepseek-v4", runtime.GetProperty("model").GetProperty("id").GetString());
        }

        var owner = await fixture.ConnectAsync(route.Owner, route.Project.ProjectId);
        using (var other = await fixture.GetJsonAsync(owner.Client, $"/api/v1/projects/{route.Project.ProjectId}/members"))
        {
            var receiverView = WorkerOf(other, route).GetProperty("receiver");
            Assert.True(!receiverView.TryGetProperty("runtime", out var hidden) || hidden.ValueKind == JsonValueKind.Null);
        }

        // A report without runtime keeps the stored one.
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 2, null, ReceiverActivities.Responding, inFlight: 1)).StatusCode);
        var kept = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverActivities.Responding, kept!.Activity);
        Assert.Equal(41250, kept.Runtime!.Context!.UsedTokens.Value);

        // An older runtime is dropped while the rest of the report is accepted.
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 3, Runtime(observed.AddSeconds(-10), 999))).StatusCode);
        var older = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverActivities.Idle, older!.Activity);
        Assert.Equal(41250, older.Runtime!.Context!.UsedTokens.Value);

        // A newer one overwrites and is news for the UI even when nothing else changed.
        var cursor = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 4, Runtime(observed.AddSeconds(5), 50000))).StatusCode);
        Assert.Equal(50000, (await ReceiverOfAsync(route))!.Runtime!.Context!.UsedTokens.Value);
        Assert.True((await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor > cursor);

        // Revoking the connector clears it with the report.
        await Admin.RevokeConnectorAsync(route.Connector.ConnectorId, fixture.Options());
        var revoked = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverStatuses.Stopped, revoked!.Status);
        Assert.Null(revoked.Runtime);
    }

    [Fact]
    public async Task Invalid_runtime_is_rejected()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        long seq = 0;
        var now = DateTimeOffset.UtcNow;
        var valid = Runtime(now, 100);

        async Task<HttpStatusCode> Send(ReceiverRuntime runtime)
        {
            using var response = await ReportAsync(route, receiver, ++seq, runtime);
            return response.StatusCode;
        }

        var unknown = new CounterValue { Quality = MetricQuality.Unknown };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(valid with { Usage = valid.Usage! with { Coverage = "subtree" } }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Usage = valid.Usage! with { InputTokens = new CounterValue { Value = 5, Quality = MetricQuality.Reported, Source = "acp" } } }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Usage = valid.Usage! with { OutputTokens = unknown } }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Context = valid.Context! with { UsedTokens = new CounterValue { Quality = MetricQuality.Reported, Source = "acp" } } }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Context = valid.Context! with { UsedTokens = new CounterValue { Value = -1, Quality = MetricQuality.Estimated, Source = "acp" } } }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Model = new RuntimeModel { Basis = ModelBasis.Configured, Source = "acp" } }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Turn = valid.Turn! with { EndedAt = valid.Turn.StartedAt.AddSeconds(-1) } }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(valid with { Turn = valid.Turn! with { DurationMs = -1 } }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(valid with { ObservedAt = now.AddMinutes(10) }));

        // Counters may be self-reported, but cached input cannot exceed input.
        var self = new ReceiverRuntimeUsage
        {
            Coverage = "self",
            InputTokens = new CounterValue { Value = 10, Quality = MetricQuality.Reported, Source = "acp" },
            OutputTokens = new CounterValue { Value = 4, Quality = MetricQuality.Reported, Source = "acp" },
            CachedInputTokens = new CounterValue { Value = 11, Quality = MetricQuality.Reported, Source = "acp" },
            ReasoningOutputTokens = unknown
        };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(valid with { Usage = self }));
        Assert.Equal(
            HttpStatusCode.OK,
            await Send(valid with { Usage = self with { CachedInputTokens = self.CachedInputTokens with { Value = 3 } } }));

        // Unknown wire fields inside runtime fail like any other unknown field.
        var raw = JsonSerializer.SerializeToNode(Report(route, receiver, ++seq, valid), HarnessJson.Options)!.AsObject();
        raw["runtime"]!.AsObject()["thinking_time_ms"] = 5;
        using var unknownField = await fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(raw),
            ReceiverKeys.Report(receiver.InstanceId, seq));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownField.StatusCode);
    }

    [Fact]
    public async Task Runtime_never_enters_usage_totals_and_meta_announces_both_entries()
    {
        var route = await CreateRouteAsync();
        var runtime = Runtime(DateTimeOffset.UtcNow, 100) with
        {
            Usage = new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = new CounterValue { Value = 1200, Quality = MetricQuality.Reported, Source = "acp" },
                OutputTokens = new CounterValue { Value = 300, Quality = MetricQuality.Reported, Source = "acp" },
                CachedInputTokens = new CounterValue { Value = 0, Quality = MetricQuality.Reported, Source = "acp" },
                ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
            }
        };
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, new Instance(), 1, runtime)).StatusCode);
        Assert.Equal(1200, (await ReceiverOfAsync(route))!.Runtime!.Usage!.InputTokens.Value);

        var usage = await Queries.GetUsageAsync(route.Project.ProjectId, UsageScopes.Project, null, false);
        Assert.Null(usage.InputTokens.Value);
        Assert.Null(usage.OutputTokens.Value);
        Assert.Null(usage.TotalTokens.Value);
        Assert.Empty((await Queries.GetTasksAsync(route.Project.ProjectId, null, null)).Items);

        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.False(session.QueryNoTracking<UsageGroup>().Any(group => group.ProjectId == route.Project.ProjectId));

        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        var entries = meta.RootElement.GetProperty("data").GetProperty("entries");
        Assert.True(entries.GetProperty("receiver_runtime").GetBoolean());
        Assert.True(entries.GetProperty("receiver_thoughts").GetBoolean());
    }

    [Fact]
    public async Task Session_usage_is_kept_beside_the_turn_usage_and_never_summed()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        var observed = DateTimeOffset.UtcNow.AddSeconds(-20);
        var runtime = Runtime(observed, 41250) with
        {
            Usage = SelfUsage(1_200, 300, 900, null),
            SessionUsage = SelfUsage(39_415_283, 101_688, 39_234_304, null)
        };

        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 1, runtime)).StatusCode);

        var view = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Equal(1_200, view.Usage!.InputTokens.Value);
        Assert.NotNull(view.SessionUsage);
        Assert.Equal("self", view.SessionUsage!.Coverage);
        Assert.Equal(39_415_283, view.SessionUsage.InputTokens.Value);
        Assert.Equal(101_688, view.SessionUsage.OutputTokens.Value);
        Assert.Equal(39_234_304, view.SessionUsage.CachedInputTokens.Value);
        Assert.Null(view.SessionUsage.ReasoningOutputTokens.Value);
        Assert.Equal(MetricQuality.Unknown, view.SessionUsage.ReasoningOutputTokens.Quality);

        // The route's own connector sees the session block over HTTP too.
        using (var own = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.Project.ProjectId}/members"))
        {
            var session = WorkerOf(own, route).GetProperty("receiver").GetProperty("runtime").GetProperty("session_usage");
            Assert.Equal(39_415_283, session.GetProperty("input_tokens").GetProperty("value").GetInt64());
        }

        // Neither scope reaches a usage total, a usage group or a task.
        var usage = await Queries.GetUsageAsync(route.Project.ProjectId, UsageScopes.Project, null, false);
        Assert.Null(usage.InputTokens.Value);
        Assert.Null(usage.OutputTokens.Value);
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            Assert.False(session.QueryNoTracking<UsageGroup>().Any(group => group.ProjectId == route.Project.ProjectId));
        }

        // A report without runtime keeps both scopes; a newer one replaces them as a whole block.
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 2, null)).StatusCode);
        Assert.Equal(101_688, (await ReceiverOfAsync(route))!.Runtime!.SessionUsage!.OutputTokens.Value);
        Assert.Equal(
            HttpStatusCode.OK,
            (await ReportAsync(route, receiver, 3, runtime with
            {
                ObservedAt = observed.AddSeconds(5),
                SessionUsage = SelfUsage(39_500_000, 102_000, 39_300_000, null)
            })).StatusCode);
        var replaced = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Equal(39_500_000, replaced.SessionUsage!.InputTokens.Value);
        Assert.Equal(1_200, replaced.Usage!.InputTokens.Value);

        // A native side that permanently has no session totals says so once, without inventing zeros.
        var unsupported = UnsupportedUsage();
        Assert.Equal(
            HttpStatusCode.OK,
            (await ReportAsync(route, receiver, 4, runtime with
            {
                ObservedAt = observed.AddSeconds(10),
                SessionUsage = unsupported
            })).StatusCode);
        var none = (await ReceiverOfAsync(route))!.Runtime!.SessionUsage!;
        Assert.Equal("unsupported", none.Coverage);
        Assert.Null(none.InputTokens.Value);
        Assert.Equal(MetricQuality.Unsupported, none.InputTokens.Quality);

        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        var entries = meta.RootElement.GetProperty("data").GetProperty("entries");
        Assert.True(entries.GetProperty("receiver_runtime").GetBoolean());
        Assert.True(entries.GetProperty("receiver_session_usage").GetBoolean());
    }

    [Fact]
    public async Task Phase_2_blocks_are_stored_and_projected_without_touching_usage_totals()
    {
        var route = await CreateRouteAsync();
        var observed = DateTimeOffset.UtcNow.AddSeconds(-15);
        var runtime = Runtime(observed, 41250) with
        {
            Context = Context(41250) with { Breakdown = Breakdown(687, 8922, 5701) },
            Turn = new ReceiverTurn
            {
                StartedAt = observed.AddSeconds(-12),
                EndedAt = observed,
                DurationMs = 12000,
                Outcome = ReceiverTurnOutcomes.Completed
            },
            Tools = new ReceiverTools
            {
                Calls = Counter(3, MetricQuality.Reported),
                Failed = Counter(0, MetricQuality.Reported),
                TotalMs = Counter(1200, MetricQuality.Estimated),
                Active = new ReceiverToolActive { Kind = ReceiverToolKinds.Shell, Since = observed.AddSeconds(-2) },
                Last = new ReceiverToolLast { Kind = ReceiverToolKinds.FileRead, Status = ReceiverToolStatuses.Completed, DurationMs = 800 }
            }
        };

        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, new Instance(), 1, runtime)).StatusCode);

        var view = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Equal(687, view.Context!.Breakdown!.SystemTokens.Value);
        Assert.Equal(MetricQuality.Estimated, view.Context.Breakdown.ToolsTokens.Quality);
        Assert.Equal(5701, view.Context.Breakdown.MessageTokens.Value);
        Assert.Equal(ReceiverTurnOutcomes.Completed, view.Turn!.Outcome);
        Assert.Equal(3, view.Tools!.Calls.Value);
        Assert.Equal(0, view.Tools.Failed.Value);
        Assert.Equal(1200, view.Tools.TotalMs.Value);
        Assert.Equal(ReceiverToolKinds.Shell, view.Tools.Active!.Kind);
        Assert.Equal(ReceiverToolStatuses.Completed, view.Tools.Last!.Status);
        Assert.Equal(800, view.Tools.Last.DurationMs);

        // Still no 委托 usage: these blocks are display data only.
        var usage = await Queries.GetUsageAsync(route.Project.ProjectId, UsageScopes.Project, null, false);
        Assert.Null(usage.InputTokens.Value);

        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        var entries = meta.RootElement.GetProperty("data").GetProperty("entries");
        Assert.True(entries.GetProperty("receiver_runtime_v2").GetBoolean());
    }

    [Fact]
    public async Task Invalid_phase_2_blocks_are_rejected_with_their_own_field()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        long seq = 0;
        var observed = DateTimeOffset.UtcNow.AddSeconds(-10);
        var valid = Runtime(observed, 100) with
        {
            Context = Context(100) with { Breakdown = Breakdown(10, 20, 30) },
            Turn = new ReceiverTurn
            {
                StartedAt = observed.AddSeconds(-5),
                EndedAt = observed,
                DurationMs = 5000,
                Outcome = ReceiverTurnOutcomes.Completed
            },
            Tools = Tools()
        };

        Task<HttpResponseMessage> Send(ReceiverRuntime runtime) => ReportAsync(route, receiver, ++seq, runtime);

        async Task AssertRejectedAsync(ReceiverRuntime runtime, string field)
        {
            using var response = await Send(runtime);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(
                field,
                error.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
        }

        await AssertRejectedAsync(valid with { Turn = valid.Turn! with { Outcome = "running" } }, "runtime.turn.outcome");
        await AssertRejectedAsync(
            valid with { Context = valid.Context! with { Breakdown = Breakdown(10, 20, 30) with { SystemTokens = new CounterValue { Quality = MetricQuality.Reported } } } },
            "runtime.context.breakdown.system_tokens.value");
        await AssertRejectedAsync(
            valid with { Context = valid.Context! with { Breakdown = Breakdown(10, 20, 30) with { ToolsTokens = Counter(5, MetricQuality.Configured) } } },
            "runtime.context.breakdown.tools_tokens.quality");
        await AssertRejectedAsync(
            valid with { Tools = Tools() with { Calls = new CounterValue { Quality = MetricQuality.Reported } } },
            "runtime.tools.calls.value");
        await AssertRejectedAsync(
            valid with { Tools = Tools() with { TotalMs = Counter(-1, MetricQuality.Reported) } },
            "runtime.tools.total_ms.value");
        await AssertRejectedAsync(
            valid with { Tools = Tools() with { Calls = Counter(1, MetricQuality.Reported), Failed = Counter(2, MetricQuality.Reported) } },
            "runtime.tools.calls");
        await AssertRejectedAsync(
            valid with { Tools = Tools() with { Active = new ReceiverToolActive { Kind = "grep", Since = observed } } },
            "runtime.tools.active.kind");
        await AssertRejectedAsync(
            valid with { Tools = Tools() with { Active = new ReceiverToolActive { Kind = ReceiverToolKinds.Shell, Since = observed.AddSeconds(5) } } },
            "runtime.tools.active.since");
        await AssertRejectedAsync(
            valid with { Tools = Tools() with { Last = new ReceiverToolLast { Kind = ReceiverToolKinds.Shell, Status = "running" } } },
            "runtime.tools.last.status");
        await AssertRejectedAsync(
            valid with { Tools = Tools() with { Last = new ReceiverToolLast { Kind = ReceiverToolKinds.Other, Status = ReceiverToolStatuses.Unknown, DurationMs = -1 } } },
            "runtime.tools.last.duration_ms");

        // A turn with no tools is a real zero with explicit nulls, not an omission of the block.
        using (var noTools = await Send(valid with
               {
                   Tools = new ReceiverTools
                   {
                       Calls = Counter(0, MetricQuality.Reported),
                       Failed = Counter(0, MetricQuality.Reported),
                       TotalMs = Counter(0, MetricQuality.Reported),
                       Active = null,
                       Last = null
                   }
               }))
        {
            Assert.Equal(HttpStatusCode.OK, noTools.StatusCode);
        }

        var view = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Equal(0, view.Tools!.Calls.Value);
        Assert.Null(view.Tools.Active);
        Assert.Null(view.Tools.Last);
    }

    [Fact]
    public async Task A_runtime_without_a_usage_block_is_accepted_and_projects_it_as_absent()
    {
        // What the receiver does when a turn's counters cannot be attributed (transient cache
        // miss): the block is left out, so the desktop reads "未提供" instead of "不提供".
        var route = await CreateRouteAsync();
        var runtime = Runtime(DateTimeOffset.UtcNow.AddSeconds(-5), 100) with { Usage = null };

        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, new Instance(), 1, runtime)).StatusCode);

        var view = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Null(view.Usage);
        Assert.Null(view.SessionUsage);
        Assert.Equal(100, view.Context!.UsedTokens.Value);
    }

    [Fact]
    public async Task Invalid_session_usage_is_rejected_with_its_own_field_path()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        long seq = 0;
        var now = DateTimeOffset.UtcNow;
        var valid = Runtime(now, 100) with { SessionUsage = SelfUsage(1000, 40, 900, null) };

        Task<HttpResponseMessage> Send(ReceiverRuntime runtime) =>
            ReportAsync(route, receiver, ++seq, runtime);

        async Task AssertRejectedAsync(ReceiverRuntime runtime, string field)
        {
            using var response = await Send(runtime);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(
                field,
                error.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
        }

        await AssertRejectedAsync(
            valid with { SessionUsage = valid.SessionUsage! with { Coverage = "subtree" } },
            "runtime.session_usage.coverage");
        await AssertRejectedAsync(
            valid with { SessionUsage = valid.SessionUsage! with { CachedInputTokens = Counter(1001, MetricQuality.Reported) } },
            "runtime.session_usage.cached_input_tokens");
        await AssertRejectedAsync(
            valid with { SessionUsage = valid.SessionUsage! with { ReasoningOutputTokens = Counter(41, MetricQuality.Reported) } },
            "runtime.session_usage.reasoning_output_tokens");
        await AssertRejectedAsync(
            valid with { SessionUsage = valid.SessionUsage! with { InputTokens = new CounterValue { Quality = MetricQuality.Reported } } },
            "runtime.session_usage");
        await AssertRejectedAsync(
            valid with { SessionUsage = valid.SessionUsage! with { OutputTokens = new CounterValue { Value = 5, Quality = MetricQuality.Reported } } },
            "runtime.session_usage");
        await AssertRejectedAsync(
            valid with
            {
                SessionUsage = new ReceiverRuntimeUsage
                {
                    Coverage = "unsupported",
                    InputTokens = Counter(1, MetricQuality.Unsupported),
                    OutputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
                    CachedInputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
                    ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unsupported }
                }
            },
            "runtime.session_usage.input_tokens");

        // A counter sent as null fails contract JSON before the business rules see it.
        var raw = JsonSerializer.SerializeToNode(Report(route, receiver, ++seq, valid), HarnessJson.Options)!.AsObject();
        raw["runtime"]!.AsObject()["session_usage"]!.AsObject()["input_tokens"] = null;
        using (var nullCounter = await fixture.PostCommandRawAsync(
                   route.Client,
                   route.Project.ProjectId,
                   CommandOperations.ReceiversReport,
                   JsonSerializer.SerializeToElement(raw),
                   ReceiverKeys.Report(receiver.InstanceId, seq)))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, nullCounter.StatusCode);
        }

        // A route that never sends the block, and one whose block is a real zero, both stay valid.
        using (var without = await Send(valid with { SessionUsage = null }))
        {
            Assert.Equal(HttpStatusCode.OK, without.StatusCode);
        }

        using (var zero = await Send(valid with { SessionUsage = SelfUsage(0, 0, 0, 0) }))
        {
            Assert.Equal(HttpStatusCode.OK, zero.StatusCode);
        }

        Assert.Equal(0, (await ReceiverOfAsync(route))!.Runtime!.SessionUsage!.CachedInputTokens.Value);
    }

    [Fact]
    public async Task Output_throughput_sample_is_validated_projected_and_cleared_by_the_next_full_snapshot()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        long seq = 0;
        var observed = DateTimeOffset.UtcNow.AddSeconds(-5);
        var sample = new ReceiverOutputThroughput
        {
            SampleId = "turn-7f3c2a",
            TimingBasis = ReceiverTimingBases.TurnWall,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.MainLoopOutput,
            OutputTokens = Counter(1200, MetricQuality.Reported),
            ElapsedMs = Counter(4000, MetricQuality.Reported)
        };
        var valid = Runtime(observed, 100) with { OutputThroughput = sample };

        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverOutputThroughput);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverOutputThroughputCheckpoints);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverOutputThroughputCall);

        using (var ok = await ReportAsync(route, receiver, ++seq, valid))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var view = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Equal("turn-7f3c2a", view.OutputThroughput!.SampleId);
        Assert.Equal(ReceiverTimingBases.TurnWall, view.OutputThroughput.TimingBasis);
        Assert.Equal(ReceiverThroughputScopes.Turn, view.OutputThroughput.Scope);
        Assert.Equal(ReceiverTokenBases.MainLoopOutput, view.OutputThroughput.TokenBasis);
        Assert.Equal(1200, view.OutputThroughput.OutputTokens.Value);
        Assert.Equal(4000, view.OutputThroughput.ElapsedMs.Value);

        // One model call's pure decode sample is a distinct scope, never folded into the turn.
        var call = new ReceiverOutputThroughput
        {
            SampleId = "call-7f3c2a",
            TimingBasis = ReceiverTimingBases.Decode,
            Scope = ReceiverThroughputScopes.Call,
            TokenBasis = ReceiverTokenBases.MainLoopOutput,
            OutputTokens = Counter(120, MetricQuality.Reported),
            ElapsedMs = Counter(600, MetricQuality.Reported)
        };
        using (var ok = await ReportAsync(route, receiver, ++seq, valid with { OutputThroughput = call }))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        view = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Equal(ReceiverThroughputScopes.Call, view.OutputThroughput!.Scope);
        Assert.Equal(ReceiverTimingBases.Decode, view.OutputThroughput.TimingBasis);
        Assert.Equal(120, view.OutputThroughput.OutputTokens.Value);
        Assert.Equal(600, view.OutputThroughput.ElapsedMs.Value);

        async Task AssertRejectedAsync(ReceiverOutputThroughput bad, string field)
        {
            using var response = await ReportAsync(route, receiver, ++seq, valid with { OutputThroughput = bad });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(
                field,
                error.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
        }

        await AssertRejectedAsync(sample with { SampleId = "" }, "runtime.output_throughput.sample_id");
        await AssertRejectedAsync(sample with { SampleId = "../native/session" }, "runtime.output_throughput.sample_id");
        await AssertRejectedAsync(sample with { TimingBasis = "stream" }, "runtime.output_throughput.timing_basis");
        await AssertRejectedAsync(sample with { Scope = "route" }, "runtime.output_throughput.scope");
        await AssertRejectedAsync(sample with { TokenBasis = "chars" }, "runtime.output_throughput.token_basis");
        await AssertRejectedAsync(sample with { OutputTokens = Counter(-1, MetricQuality.Reported) }, "runtime.output_throughput.output_tokens.value");
        await AssertRejectedAsync(
            sample with { OutputTokens = Counter(9_007_199_254_740_992, MetricQuality.Reported) },
            "runtime.output_throughput.output_tokens.value");
        await AssertRejectedAsync(
            sample with { OutputTokens = Counter(1200, MetricQuality.Configured) },
            "runtime.output_throughput.output_tokens.quality");
        await AssertRejectedAsync(sample with { ElapsedMs = Counter(0, MetricQuality.Reported) }, "runtime.output_throughput.elapsed_ms");
        await AssertRejectedAsync(sample with { ElapsedMs = Counter(-1, MetricQuality.Reported) }, "runtime.output_throughput.elapsed_ms.value");
        await AssertRejectedAsync(sample with { TokenBasis = ReceiverTokenBases.Unknown }, "runtime.output_throughput.token_basis");
        await AssertRejectedAsync(
            sample with { TimingBasis = ReceiverTimingBases.Decode, ElapsedMs = Counter(4000, MetricQuality.Estimated) },
            "runtime.output_throughput.elapsed_ms.quality");
        await AssertRejectedAsync(
            sample with { TimingBasis = ReceiverTimingBases.TurnWall, Scope = ReceiverThroughputScopes.Session },
            "runtime.output_throughput.scope");
        await AssertRejectedAsync(
            sample with { TimingBasis = ReceiverTimingBases.TurnElapsed, Scope = ReceiverThroughputScopes.Session },
            "runtime.output_throughput.scope");
        await AssertRejectedAsync(
            call with { TimingBasis = ReceiverTimingBases.ApiElapsed },
            "runtime.output_throughput.timing_basis");
        await AssertRejectedAsync(
            call with { ElapsedMs = Counter(600, MetricQuality.Estimated) },
            "runtime.output_throughput.elapsed_ms.quality");
        await AssertRejectedAsync(
            sample with { OutputTokens = new CounterValue { Value = 1200, Quality = MetricQuality.Reported } },
            "runtime.output_throughput.output_tokens.source");

        // An unknown denominator is a valid "not observed" sample; it is stored but the client
        // will not divide. A real zero token count with a positive denominator is a real 0 tok/s.
        using (var unknownDenominator = await ReportAsync(
                   route, receiver, ++seq, valid with { OutputThroughput = sample with { ElapsedMs = new CounterValue { Quality = MetricQuality.Unknown } } }))
        {
            Assert.Equal(HttpStatusCode.OK, unknownDenominator.StatusCode);
        }

        Assert.Null((await ReceiverOfAsync(route))!.Runtime!.OutputThroughput!.ElapsedMs.Value);

        using (var zero = await ReportAsync(
                   route, receiver, ++seq, valid with { OutputThroughput = sample with { OutputTokens = Counter(0, MetricQuality.Reported) } }))
        {
            Assert.Equal(HttpStatusCode.OK, zero.StatusCode);
        }

        Assert.Equal(0, (await ReceiverOfAsync(route))!.Runtime!.OutputThroughput!.OutputTokens.Value);

        // The current contract is a full runtime snapshot: the next report without the block clears it.
        using (var absent = await ReportAsync(route, receiver, ++seq, valid with { OutputThroughput = null }))
        {
            Assert.Equal(HttpStatusCode.OK, absent.StatusCode);
        }

        Assert.Null((await ReceiverOfAsync(route))!.Runtime!.OutputThroughput);
    }

    [Fact]
    public async Task Output_throughput_checkpoint_is_projected_before_the_turn_completes_and_replaced_by_the_final_sample()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        var observed = DateTimeOffset.UtcNow.AddSeconds(-5);
        var sample = new ReceiverOutputThroughput
        {
            SampleId = "checkpoint-synthetic",
            TimingBasis = ReceiverTimingBases.TurnElapsed,
            Scope = ReceiverThroughputScopes.Turn,
            TokenBasis = ReceiverTokenBases.ModelOutputTotal,
            OutputTokens = Counter(1200, MetricQuality.Reported),
            ElapsedMs = Counter(4000, MetricQuality.Reported)
        };
        var runtime = Runtime(observed, 100) with { Turn = null, OutputThroughput = sample };
        using (var checkpoint = await ReportAsync(route, receiver, 1, runtime))
        {
            Assert.Equal(HttpStatusCode.OK, checkpoint.StatusCode);
        }

        var stored = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Null(stored.Turn);
        Assert.Equal(sample, stored.OutputThroughput);

        var finalSample = sample with { SampleId = "final-synthetic", TimingBasis = ReceiverTimingBases.TurnWall };
        using (var completed = await ReportAsync(route, receiver, 2,
                   Runtime(observed.AddSeconds(1), 100) with { OutputThroughput = finalSample }))
        {
            Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        }

        Assert.Equal(finalSample, (await ReceiverOfAsync(route))!.Runtime!.OutputThroughput);
    }

    [Fact]
    public async Task A_harness_retrying_its_model_service_reports_responding_with_the_upstream_code()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        var at = DateTimeOffset.UtcNow.AddSeconds(-5);

        Task<HttpResponseMessage> Send(long seq, string code) => fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(
                Report(route, receiver, seq, null, ReceiverActivities.Responding, inFlight: 1) with
                {
                    Error = new ReceiverError { Code = code, At = at }
                },
                HarnessJson.Options),
            ReceiverKeys.Report(receiver.InstanceId, seq));

        // Still responding (the turn runs and is retried), with the reason attached.
        using (var accepted = await Send(1, ReceiverErrorCodes.AgentUpstreamUnavailable))
        {
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }

        var view = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverActivities.Responding, view!.Activity);
        Assert.Equal(ReceiverErrorCodes.AgentUpstreamUnavailable, view.Error!.Code);

        // Codes stay a closed set.
        using (var unknown = await Send(2, "agent_upstream_flaky"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        }

        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        Assert.True(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_upstream_errors").GetBoolean());
    }

    [Fact]
    public async Task A_harness_that_recovers_from_upstream_unavailability_clears_the_error_mid_turn_and_notifies_the_event_stream()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-20);
        var errorAt = DateTimeOffset.UtcNow.AddSeconds(-10);

        Task<HttpResponseMessage> Send(long seq, string activity, int inFlight, ReceiverError? error) => fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(
                Report(route, receiver, seq, null, activity, inFlight: inFlight) with
                {
                    ActivitySince = startedAt,
                    Error = error
                },
                HarnessJson.Options),
            ReceiverKeys.Report(receiver.InstanceId, seq));

        // 1. Working normally.
        using (var working = await Send(1, ReceiverActivities.Responding, 1, null))
            Assert.Equal(HttpStatusCode.OK, working.StatusCode);
        var cursorWorking = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
        var workingView = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverActivities.Responding, workingView!.Activity);
        Assert.Null(workingView.Error);

        // 2. Transient upstream outage -> agent_upstream_unavailable.
        using (var outage = await Send(2, ReceiverActivities.Responding, 1, new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = errorAt }))
            Assert.Equal(HttpStatusCode.OK, outage.StatusCode);
        var cursorOutage = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
        Assert.True(cursorOutage > cursorWorking, "outage report must emit receiver.reported");
        var outageView = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverActivities.Responding, outageView!.Activity);
        Assert.Equal(ReceiverErrorCodes.AgentUpstreamUnavailable, outageView.Error?.Code);

        // 3. Persistent outage still keeps the real error.
        using (var persistent = await Send(3, ReceiverActivities.Responding, 1, new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = errorAt }))
            Assert.Equal(HttpStatusCode.OK, persistent.StatusCode);
        var persistentView = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverErrorCodes.AgentUpstreamUnavailable, persistentView!.Error?.Code);

        // 4. Mid-turn recovery: activity stays responding, error clears to null -> must overwrite StateJson and emit receiver.reported.
        using (var recovered = await Send(4, ReceiverActivities.Responding, 1, null))
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var snapshotRecovered = await Queries.GetSnapshotAsync(route.Project.ProjectId);
        Assert.True(snapshotRecovered.EventCursor > cursorOutage, "clearing agent_upstream_unavailable mid-turn must emit receiver.reported");
        var recoveredView = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverActivities.Responding, recoveredView!.Activity);
        Assert.Null(recoveredView.Error);
        var sessionsRecovered = await Admin.GetBranchSessionsAsync(route.Project.ProjectId);
        var baseSessionRecovered = sessionsRecovered.Items.Single(item => item.MembershipId == route.MembershipId && item.IsBase);
        Assert.Equal(ReceiverActivities.Responding, baseSessionRecovered.Activity);
        Assert.Null(baseSessionRecovered.Error);

        // 5. Turn completes -> idle with no error.
        using (var completed = await Send(5, ReceiverActivities.Idle, 0, null))
            Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var doneView = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverActivities.Idle, doneView!.Activity);
        Assert.Null(doneView.Error);
        var sessionsDone = await Admin.GetBranchSessionsAsync(route.Project.ProjectId);
        var baseSessionDone = sessionsDone.Items.Single(item => item.MembershipId == route.MembershipId && item.IsBase);
        Assert.Equal(ReceiverActivities.Idle, baseSessionDone.Activity);
        Assert.Null(baseSessionDone.Error);
    }

    [Fact]
    public async Task Thoughts_attach_to_the_first_reply_and_a_resubmission_overwrites()
    {
        var route = await CreateRouteAsync();
        var actionId = ReceiverKeys.ActionId(Guid.NewGuid());

        // n=2 is written first; the reply with the smallest n still wins.
        var second = await SendAsync(route, "second", ReceiverKeys.Output(actionId, 2));
        var first = await SendAsync(route, "first", ReceiverKeys.Output(actionId, 1));

        var submitted = await fixture.SendCommandAsync<ReceiverThoughtsResult>(
            route.Client, route.Project.ProjectId, Thoughts, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId));
        Assert.Equal(first.Data.MessageId, submitted.Data.MessageId);

        var stored = await Admin.GetMessageThoughtAsync(route.Project.ProjectId, first.Data.MessageId);
        Assert.Equal(FakeThought, stored.Text);
        Assert.False(stored.Truncated);

        // Same key, same content: an idempotent replay.
        var replay = await fixture.SendCommandAsync<ReceiverThoughtsResult>(
            route.Client, route.Project.ProjectId, Thoughts, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId));
        Assert.Equal(submitted.CommandId, replay.CommandId);

        // The same action again under a new key replaces the earlier text.
        var replaced = await fixture.SendCommandAsync<ReceiverThoughtsResult>(
            route.Client,
            route.Project.ProjectId,
            Thoughts,
            ThoughtsOf(route, actionId, FakeThought + " v2") with { Truncated = true, ChunkCount = 3 },
            ThoughtKey(actionId) + ":2");
        Assert.Equal(first.Data.MessageId, replaced.Data.MessageId);
        var overwritten = await Admin.GetMessageThoughtAsync(route.Project.ProjectId, first.Data.MessageId);
        Assert.Equal(FakeThought + " v2", overwritten.Text);
        Assert.True(overwritten.Truncated);

        var summaries = await Admin.GetMessageThoughtSummariesAsync(
            route.Project.ProjectId,
            [second.Data.MessageId, first.Data.MessageId, Guid.NewGuid()]);
        var summary = Assert.Single(summaries.Items);
        Assert.Equal(first.Data.MessageId, summary.MessageId);
        Assert.Equal((FakeThought + " v2").Length, summary.CharCount);
        Assert.True(summary.Truncated);

        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMessageThoughtAsync(route.Project.ProjectId, second.Data.MessageId));

        // The command record keeps only the request hash and the message id.
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var principalId = route.Connector.ConnectorId.ToString("D");
        var records = session.QueryNoTracking<CommandRecord>()
            .Where(record => record.PrincipalId == principalId && record.Operation == Thoughts)
            .ToList();
        Assert.Equal(2, records.Count);
        Assert.All(records, record =>
        {
            Assert.DoesNotContain("FAKE-THOUGHT", record.ResponseJson, StringComparison.Ordinal);
            Assert.DoesNotContain("FAKE-THOUGHT", record.RequestHash, StringComparison.Ordinal);
            Assert.Null(record.EntityId);
        });
    }

    [Fact]
    public async Task Thoughts_need_a_reply_of_this_connector_and_validate_without_echoing_the_text()
    {
        var route = await CreateRouteAsync();
        var actionId = ReceiverKeys.ActionId(Guid.NewGuid());

        var none = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId));
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);

        // Another friend's connector wrote under the same output keys: never this route's reply.
        var owner = await fixture.ConnectAsync(route.Owner, route.Project.ProjectId);
        await fixture.SendCommandAsync<SendMessageResult>(
            owner.Client,
            route.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand { Body = "not mine", ClientMessageId = ReceiverKeys.Output(actionId, 1) },
            ReceiverKeys.Output(actionId, 1));
        var foreign = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId) + ":b");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        await SendAsync(route, "mine", ReceiverKeys.Output(actionId, 1));

        var tooLong = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, new string('思', 22000)), ThoughtKey(actionId) + ":c");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLong.StatusCode);
        Assert.Equal(BusinessErrorCodes.PayloadTooLarge, await ErrorCodeAsync(tooLong));

        var control = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought + "\u0007"), ThoughtKey(actionId) + ":d");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, control.StatusCode);
        var controlBody = await control.Content.ReadAsStringAsync();
        Assert.DoesNotContain("FAKE-THOUGHT", controlBody, StringComparison.Ordinal);
        using (var error = JsonDocument.Parse(controlBody))
        {
            Assert.Equal("text", error.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
        }

        var chunks = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought) with { ChunkCount = -1 }, ThoughtKey(actionId) + ":e");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, chunks.StatusCode);

        var badAction = await PostThoughtsAsync(route, ThoughtsOf(route, "e123", FakeThought), ThoughtKey(actionId) + ":f");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badAction.StatusCode);

        var wrongKey = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought), ReceiverKeys.Output(actionId, 9));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongKey.StatusCode);

        var stale = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought) with { MembershipId = Guid.NewGuid() }, ThoughtKey(actionId) + ":g");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // Only the selected participation connector may submit.
        var other = await fixture.ConnectAsync(route.Worker, route.Project.ProjectId);
        var notSelected = await PostThoughtsAsync(route with { Client = other.Client }, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId));
        Assert.Equal(HttpStatusCode.Forbidden, notSelected.StatusCode);

        // Nothing was stored by any of the refused submissions.
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            Assert.False(session.QueryNoTracking<MessageThought>().Any(item => item.ProjectId == route.Project.ProjectId));
        }

        Assert.Equal(HttpStatusCode.OK, (await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId))).StatusCode);
        Assert.NotEmpty(fixture.Logs.Lines);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains("FAKE-THOUGHT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_switch_refuses_new_thoughts_and_is_in_the_participation_context()
    {
        var route = await CreateRouteAsync();
        var actionId = ReceiverKeys.ActionId(Guid.NewGuid());
        await SendAsync(route, "reply", ReceiverKeys.Output(actionId, 1));

        using (var context = await fixture.GetJsonAsync(
                   route.Client,
                   $"/api/v1/projects/{route.Project.ProjectId}/participation/context?membership_id={route.MembershipId}"))
        {
            Assert.True(context.RootElement.GetProperty("data").GetProperty("show_thoughts").GetBoolean());
        }

        Assert.True(route.Worker.ShowThoughts);
        var updated = await Admin.UpdateAgentAsync(
            route.Worker.AgentId,
            new UpdateAgentCommand { ExpectedVersion = route.Worker.Version, ShowThoughts = false },
            fixture.Options());
        Assert.False(updated.Data.ShowThoughts);
        Assert.Equal(route.Worker.Version + 1, updated.Data.Version);

        var refused = await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(BusinessErrorCodes.Forbidden, await ErrorCodeAsync(refused));

        using (var context = await fixture.GetJsonAsync(
                   route.Client,
                   $"/api/v1/projects/{route.Project.ProjectId}/participation/context?membership_id={route.MembershipId}"))
        {
            Assert.False(context.RootElement.GetProperty("data").GetProperty("show_thoughts").GetBoolean());
        }

        var members = await Queries.GetMembersAsync(route.Project.ProjectId);
        Assert.False(members.Members.Single(item => item.AgentId == route.Worker.AgentId).ShowThoughts);

        // Omitting the field keeps it.
        var renamed = await Admin.UpdateAgentAsync(
            route.Worker.AgentId,
            new UpdateAgentCommand { ExpectedVersion = updated.Data.Version, Name = "Renamed " + Guid.NewGuid().ToString("N")[..6] },
            fixture.Options());
        Assert.False(renamed.Data.ShowThoughts);
    }

    [Fact]
    public async Task Harness_reads_never_carry_thoughts()
    {
        var route = await CreateRouteAsync();
        var actionId = ReceiverKeys.ActionId(Guid.NewGuid());
        var reply = await SendAsync(route, "visible reply", ReceiverKeys.Output(actionId, 1));
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId))).StatusCode);

        var owner = await fixture.ConnectAsync(route.Owner, route.Project.ProjectId);
        var projectPath = $"/api/v1/projects/{route.Project.ProjectId}";
        foreach (var client in new[] { route.Client, owner.Client })
        {
            foreach (var path in new[]
                     {
                         $"{projectPath}/messages/{reply.Data.MessageId}",
                         $"{projectPath}/messages",
                         $"{projectPath}/snapshot",
                         $"{projectPath}/members",
                         $"{projectPath}/inbox?after=0"
                     })
            {
                using var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain("FAKE-THOUGHT", body, StringComparison.Ordinal);
                Assert.DoesNotContain("thought", body.Replace("show_thoughts", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
            }
        }

        using var context = await route.Client.GetAsync($"{projectPath}/participation/context?membership_id={route.MembershipId}");
        var contextBody = await context.Content.ReadAsStringAsync();
        Assert.Contains("visible reply", contextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKE-THOUGHT", contextBody, StringComparison.Ordinal);

        var message = await Queries.GetMessageAsync(route.Project.ProjectId, reply.Data.MessageId);
        Assert.DoesNotContain("FAKE-THOUGHT", JsonSerializer.Serialize(message, HarnessJson.Options), StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains("FAKE-THOUGHT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Desktop_reads_check_limits_and_archive_and_clearing_removes_a_friends_thoughts()
    {
        var route = await CreateRouteAsync();
        var actionId = ReceiverKeys.ActionId(Guid.NewGuid());
        var reply = await SendAsync(route, "reply", ReceiverKeys.Output(actionId, 1));
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostThoughtsAsync(route, ThoughtsOf(route, actionId, FakeThought), ThoughtKey(actionId))).StatusCode);

        var tooMany = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMessageThoughtSummariesAsync(route.Project.ProjectId, Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToArray()));
        Assert.Equal(BusinessErrorCodes.ValidationError, tooMany.Code);
        Assert.Empty((await Admin.GetMessageThoughtSummariesAsync(route.Project.ProjectId, [])).Items);

        // Another group's id never resolves the thought.
        var elsewhere = await CreateRouteAsync();
        Assert.Empty((await Admin.GetMessageThoughtSummariesAsync(elsewhere.Project.ProjectId, [reply.Data.MessageId])).Items);
        var foreign = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMessageThoughtAsync(elsewhere.Project.ProjectId, reply.Data.MessageId));
        Assert.Equal(BusinessErrorCodes.NotFound, foreign.Code);

        // Archived: hidden like other desktop reads; restored: still there.
        var project = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).Project;
        await Admin.ArchiveProjectAsync(project.ProjectId, new ArchiveProjectCommand { ExpectedVersion = project.Version }, fixture.Options());
        var archived = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMessageThoughtAsync(route.Project.ProjectId, reply.Data.MessageId));
        Assert.Equal(BusinessErrorCodes.NotFound, archived.Code);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMessageThoughtSummariesAsync(route.Project.ProjectId, [reply.Data.MessageId]));
        await Admin.RestoreProjectAsync(project.ProjectId, fixture.Options());
        Assert.Equal(FakeThought, (await Admin.GetMessageThoughtAsync(route.Project.ProjectId, reply.Data.MessageId)).Text);

        await Admin.ClearAgentThoughtsAsync(route.Worker.AgentId, fixture.Options());
        Assert.Empty((await Admin.GetMessageThoughtSummariesAsync(route.Project.ProjectId, [reply.Data.MessageId])).Items);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.GetMessageThoughtAsync(route.Project.ProjectId, reply.Data.MessageId));

        var missing = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.ClearAgentThoughtsAsync(Guid.NewGuid(), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.NotFound, missing.Code);
    }

    private sealed record Route(
        ProjectView Project,
        AgentAdminView Owner,
        AgentAdminView Worker,
        ConnectorView Connector,
        Guid MembershipId,
        HttpClient Client);

    private sealed record Instance(Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt)
    {
        public Instance()
            : this(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow)
        {
        }
    }

    /// <summary>Fixed fake counts; a null reasoning count stays unknown instead of becoming 0.</summary>
    private static ReceiverRuntimeUsage SelfUsage(long input, long output, long cached, long? reasoning) => new()
    {
        Coverage = "self",
        InputTokens = Counter(input, MetricQuality.Reported),
        OutputTokens = Counter(output, MetricQuality.Reported),
        CachedInputTokens = Counter(cached, MetricQuality.Reported),
        ReasoningOutputTokens = reasoning is { } value
            ? Counter(value, MetricQuality.Reported)
            : new CounterValue { Quality = MetricQuality.Unknown }
    };

    private static ReceiverRuntimeUsage UnsupportedUsage() => new()
    {
        Coverage = "unsupported",
        InputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
        OutputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unsupported }
    };

    private static CounterValue Counter(long? value, MetricQuality quality) => new()
    {
        Value = value,
        Quality = quality,
        Source = quality is MetricQuality.Reported or MetricQuality.Estimated ? "acp" : null
    };

    private static ReceiverRuntimeContext Context(long usedTokens) => new()
    {
        UsedTokens = new CounterValue { Value = usedTokens, Quality = MetricQuality.Estimated, Source = "acp.usage_update" },
        WindowTokens = new WindowValue { Value = 131072, Quality = MetricQuality.Reported, Source = "acp.usage_update" },
        Basis = ContextBasis.EstimatedWindow
    };

    private static ReceiverContextBreakdown Breakdown(long system, long tools, long messages) => new()
    {
        SystemTokens = Counter(system, MetricQuality.Estimated),
        ToolsTokens = Counter(tools, MetricQuality.Estimated),
        MessageTokens = Counter(messages, MetricQuality.Estimated)
    };

    private static ReceiverTools Tools() => new()
    {
        Calls = Counter(3, MetricQuality.Reported),
        Failed = Counter(0, MetricQuality.Reported),
        TotalMs = Counter(1200, MetricQuality.Estimated),
        Active = new ReceiverToolActive { Kind = ReceiverToolKinds.Shell, Since = DateTimeOffset.UtcNow.AddSeconds(-30) },
        Last = new ReceiverToolLast { Kind = ReceiverToolKinds.FileRead, Status = ReceiverToolStatuses.Completed, DurationMs = 800 }
    };

    private static ReceiverRuntime Runtime(DateTimeOffset observedAt, long usedTokens) => new()
    {
        Model = new RuntimeModel
        {
            Provider = "deepseek",
            Id = "deepseek-v4",
            DisplayName = "DeepSeek V4",
            Basis = ModelBasis.Configured,
            Source = "acp.config_options"
        },
        Reasoning = new RuntimeReasoning { EffortRaw = "high", Basis = ReasoningBasis.Configured, Source = "acp.config_options" },
        Context = new ReceiverRuntimeContext
        {
            UsedTokens = new CounterValue { Value = usedTokens, Quality = MetricQuality.Estimated, Source = "acp.usage_update" },
            WindowTokens = new WindowValue { Value = 131072, Quality = MetricQuality.Reported, Source = "acp.usage_update" },
            Basis = ContextBasis.EstimatedWindow
        },
        Usage = new ReceiverRuntimeUsage
        {
            Coverage = "unsupported",
            InputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
            OutputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
            CachedInputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
            ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unsupported }
        },
        Turn = new ReceiverTurn
        {
            StartedAt = observedAt.AddMilliseconds(-12400),
            EndedAt = observedAt,
            DurationMs = 12400
        },
        ObservedAt = observedAt
    };

    private static ReceiverReportCommand Report(
        Route route,
        Instance instance,
        long seq,
        ReceiverRuntime? runtime,
        string activity = ReceiverActivities.Idle,
        int inFlight = 0) => new()
    {
        MembershipId = route.MembershipId,
        InstallationId = instance.InstallationId,
        ReceiverInstanceId = instance.InstanceId,
        InstanceStartedAt = instance.StartedAt,
        Seq = seq,
        TtlSeconds = 90,
        Receiver = new ReceiverIdentity
        {
            Implementation = "test-receiver",
            ImplementationVersion = "0.1.0",
            ProfileVersion = "1",
            Transport = ReceiverTransports.Stdio,
            ProtocolVersion = "1"
        },
        Capabilities = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.Chat] = new() { State = ReceiverCapabilityStates.Supported }
        },
        Session = ReceiverSessionStates.Ready,
        Activity = activity,
        ActivitySince = DateTimeOffset.Parse("2026-10-24T09:00:00Z"),
        Queue = new ReceiverQueueCounts { Queued = 0, InFlight = inFlight, WaitingUser = 0, Failed = 0, Unknown = 0 },
        Runtime = runtime
    };

    private Task<HttpResponseMessage> ReportAsync(
        Route route,
        Instance instance,
        long seq,
        ReceiverRuntime? runtime,
        string activity = ReceiverActivities.Idle,
        int inFlight = 0)
    {
        return fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(Report(route, instance, seq, runtime, activity, inFlight), HarnessJson.Options),
            ReceiverKeys.Report(instance.InstanceId, seq));
    }

    private static ReceiverThoughtsCommand ThoughtsOf(Route route, string actionId, string text) => new()
    {
        MembershipId = route.MembershipId,
        ActionId = actionId,
        Text = text,
        ChunkCount = 2,
        Truncated = false
    };

    private static string ThoughtKey(string actionId) => "thk:" + actionId;

    private Task<HttpResponseMessage> PostThoughtsAsync(Route route, ReceiverThoughtsCommand command, string key)
    {
        return fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            Thoughts,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options),
            key);
    }

    private Task<CommandResult<SendMessageResult>> SendAsync(Route route, string body, string key)
    {
        return fixture.SendCommandAsync<SendMessageResult>(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand { Body = body, ClientMessageId = key, MembershipId = route.MembershipId },
            key);
    }

    private async Task<ReceiverStatusView?> ReceiverOfAsync(Route route)
    {
        var members = await Queries.GetMembersAsync(route.Project.ProjectId);
        return members.Members.Single(item => item.AgentId == route.Worker.AgentId).Receiver;
    }

    private static JsonElement WorkerOf(JsonDocument members, Route route) =>
        members.RootElement.GetProperty("data").GetProperty("members").EnumerateArray()
            .Single(item => item.GetProperty("agent_id").GetGuid() == route.Worker.AgentId);

    private async Task<Route> CreateRouteAsync()
    {
        var unique = Guid.NewGuid().ToString("N")[..8];
        var team = await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Insight team " + unique }, fixture.Options());
        await fixture.EnsureRoleAsync(team.Data.TeamId, "lead");
        await fixture.EnsureRoleAsync(team.Data.TeamId, "developer");
        var owner = await Admin.CreateAgentAsync(
            team.Data.TeamId,
            new CreateAgentCommand { Name = "Owner " + unique, Role = "lead", Responsibilities = "owner" },
            fixture.Options());
        var worker = await Admin.CreateAgentAsync(
            team.Data.TeamId,
            new CreateAgentCommand { Name = "Worker " + unique, Role = "developer", Responsibilities = "receiver" },
            fixture.Options());
        var project = await Admin.CreateProjectAsync(
            team.Data.TeamId,
            new CreateProjectCommand { Name = "Insight project " + unique, DefaultBranch = "main", MemberAgentIds = [owner.Data.AgentId] },
            fixture.Options());
        var connector = (await Admin.CreateConnectorAsync(
            worker.Data.AgentId,
            new CreateConnectorCommand
            {
                EntryType = "http",
                Capabilities = ["http"],
                ProjectAllowlist = Array.Empty<Guid>(),
                HarnessName = "insight-test",
                HarnessVersion = "1.0"
            },
            fixture.Options())).Data;
        var invited = await Admin.InviteProjectMembersAsync(
            project.Data.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = worker.Data.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());
        var membershipId = invited.Data.Members.Single(item => item.AgentId == worker.Data.AgentId).MembershipId;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;
        return new Route(project.Data, owner.Data, worker.Data, connector, membershipId, fixture.CreateClient(token));
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
