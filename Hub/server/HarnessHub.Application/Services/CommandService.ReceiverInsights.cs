using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Chat-level runtime on receivers.report and the thinking text of receivers.thoughts
/// (docs/contracts/acp-participation.md §15). Both are display data a receiver states about
/// itself: no Task, Run or usage total comes from them. Thinking text is never logged, never
/// echoed in an error and never stored outside message_thoughts (the command record keeps only
/// the request hash and the result, which carries the message id alone).
/// </summary>
public sealed partial class CommandService
{
    /// <summary>64 KiB of UTF-8 per turn (§15.2).</summary>
    private const int MaxThoughtBytes = 64 * 1024;

    private const int MaxThoughtChunks = 100_000;

    private static readonly TimeSpan MaxRuntimeClockSkew = TimeSpan.FromMinutes(5);

    public Task<CommandResult<ReceiverThoughtsResult>> SubmitReceiverThoughtsAsync(
        Guid projectId,
        ReceiverThoughtsCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            ReceiverOperations.Thoughts,
            projectId,
            options,
            command,
            context =>
            {
                var member = LoadReceiverRoute(context, projectId, command.MembershipId);
                ValidateThoughts(command);

                var messageId = FirstReplyOf(context, projectId, command.ActionId)
                    ?? throw Fail.NotFound("A reply of this action");

                var thought = context.Session.Query<MessageThought>().SingleOrDefault(item => item.MessageId == messageId);
                if (thought is null)
                {
                    context.Session.Add(MessageThought.Create(
                        messageId, projectId, member.AgentId, command.Text, command.ChunkCount, command.Truncated, context.Now));
                }
                else
                {
                    thought.Replace(command.Text, command.ChunkCount, command.Truncated, context.Now);
                }

                // No event: the desktop polls the latest replies, and no Harness may learn of it.
                return Task.FromResult(new ReceiverThoughtsResult { MessageId = messageId });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                _ = RequireReceiverConnector(context);
                if (options.IdempotencyKey is null ||
                    !options.IdempotencyKey.StartsWith(ReceiverOperations.ThoughtsKeyPrefix, StringComparison.Ordinal))
                {
                    throw Fail.Validation(
                        $"idempotency_key must start with '{ReceiverOperations.ThoughtsKeyPrefix}' for receivers.thoughts.",
                        "idempotency_key");
                }

                var member = LoadReceiverRoute(context, projectId, command.MembershipId);

                // Checked before replay: a switched-off friend cannot replay an earlier success either.
                var showThoughts = context.Session.Query<Agent>()
                    .Where(agent => agent.Id == member.AgentId)
                    .Select(agent => agent.ShowThoughts)
                    .Single();
                if (!showThoughts)
                {
                    throw Fail.Forbidden("This friend's thinking process is switched off.");
                }

                return Task.CompletedTask;
            });
    }

    /// <summary>Errors name the rule only; the text itself is never echoed.</summary>
    private static void ValidateThoughts(ReceiverThoughtsCommand command)
    {
        if (command.ActionId is null || !ActionIdPattern.IsMatch(command.ActionId))
        {
            throw Fail.Validation("action_id must be 'e' followed by 32 lowercase hex digits.", "action_id");
        }

        if (string.IsNullOrEmpty(command.Text))
        {
            throw Fail.Validation("text must not be empty.", "text");
        }

        if (Encoding.UTF8.GetByteCount(command.Text) > MaxThoughtBytes)
        {
            throw new BusinessException(
                BusinessErrorCodes.PayloadTooLarge,
                $"text may not exceed {MaxThoughtBytes} bytes of UTF-8; cut it and set truncated.",
                new Dictionary<string, object?> { ["field"] = "text" });
        }

        var text = command.Text;
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (char.IsHighSurrogate(c))
            {
                if (index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
                {
                    index++;
                    continue;
                }

                throw Fail.Validation("text contains an unpaired surrogate.", "text");
            }

            if (char.IsLowSurrogate(c))
            {
                throw Fail.Validation("text contains an unpaired surrogate.", "text");
            }

            if (char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
            {
                throw Fail.Validation("text may contain line breaks and tabs but no other control characters.", "text");
            }
        }

        if (command.ChunkCount is < 0 or > MaxThoughtChunks)
        {
            throw Fail.Validation($"chunk_count must be 0-{MaxThoughtChunks}.", "chunk_count");
        }
    }

    /// <summary>
    /// The message of this connector's messages.send with the smallest n under "act:{action_id}:{n}"
    /// in this project (the same records action outputs list, §8.2); other connectors never count.
    /// </summary>
    private static Guid? FirstReplyOf(CommandContext context, Guid projectId, string actionId)
    {
        var from = ReceiverKeys.ActionPrefix + actionId + ":";
        var to = ReceiverKeys.ActionPrefix + actionId + ";";
        var principalId = context.Principal.PrincipalId;
        var candidates = context.Session.QueryNoTracking<CommandRecord>()
            .Where(record =>
                record.PrincipalId == principalId &&
                string.Compare(record.IdempotencyKey, from) >= 0 &&
                string.Compare(record.IdempotencyKey, to) < 0 &&
                record.ProjectId == projectId &&
                record.Operation == CommandOperations.MessagesSend &&
                record.EntityKind == "message" &&
                record.EntityId != null)
            .Select(record => new { record.IdempotencyKey, record.EntityId })
            .ToList()
            .Select(record => (record.EntityId, N: ActionOutputs.OutputIndex(record.IdempotencyKey, from)))
            .Where(record => record.N is not null)
            .OrderBy(record => record.N)
            .Select(record => record.EntityId!.Value)
            .ToList();

        foreach (var messageId in candidates)
        {
            if (context.Session.QueryNoTracking<Message>().Any(item => item.Id == messageId && item.ProjectId == projectId))
            {
                return messageId;
            }
        }

        return null;
    }

    /// <summary>
    /// Validates a route's runtime with the runtime-report rules for model / reasoning / context
    /// (unknown is not zero, context is never summed) and returns it in canonical form for storage.
    /// </summary>
    private string ValidateReceiverRuntime(ReceiverRuntime runtime, DateTimeOffset now)
    {
        if (runtime.ObservedAt > now + MaxRuntimeClockSkew)
        {
            throw Fail.Validation("runtime.observed_at is more than 5 minutes ahead of the server.", "runtime.observed_at");
        }

        if (runtime.Turn is { } turn)
        {
            Require(turn.EndedAt >= turn.StartedAt, "runtime.turn.ended_at cannot be before started_at.", "runtime.turn.ended_at");
            Require(turn.DurationMs >= 0, "runtime.turn.duration_ms must be non-negative.", "runtime.turn.duration_ms");
            if (turn.Outcome is { } outcome)
            {
                Require(TurnOutcomes.Contains(outcome), "runtime.turn.outcome is not a known outcome.", "runtime.turn.outcome");
            }
        }

        ValidateBreakdown(runtime.Context?.Breakdown);
        if (runtime.Tools is { } tools)
        {
            ValidateTools(tools, runtime.ObservedAt);
        }

        // usage is the latest turn and session_usage the whole native session (receiver-runtime-metrics
        // §3.3 / §4.1); same counter rules, different scope and error path, never added together.
        var usage = ValidateUsageBlock("runtime.usage", runtime.Usage, runtime.ObservedAt);
        if (runtime.SessionUsage is not null)
        {
            _ = ValidateUsageBlock("runtime.session_usage", runtime.SessionUsage, runtime.ObservedAt);
        }

        ValidateCostEstimates(runtime.CostEstimates);
        ValidateOutputThroughput("runtime.output_throughput", runtime.OutputThroughput);

        // Reuse the reviewed runtime-report schema and business rules on a probe report built
        // around this runtime; the parts a route does not have are filled with valid unknowns.
        var probe = Probe(runtime, usage, runtime.ObservedAt);

        var validation = validator.Validate(probe);
        if (!validation.IsValid)
        {
            throw InvalidRuntime("runtime", "runtime failed the runtime report rules for model, reasoning or context.", validation.Errors);
        }

        try
        {
            ValidateReportBusiness(probe);
        }
        catch (BusinessException exception) when (exception.Code == BusinessErrorCodes.ValidationError)
        {
            var field = exception.Details?.GetValueOrDefault("field") as string;
            throw Fail.Validation(exception.Message, field is null ? "runtime" : "runtime." + field);
        }

        return JsonSerializer.Serialize(runtime, HarnessJson.Options);
    }

    /// <summary>
    /// One usage block: coverage self or unsupported, four counters, and the runtime-report counter,
    /// source, subset and quality rules. A null block stands for "not reported" and only feeds the probe.
    /// </summary>
    private RuntimeUsage ValidateUsageBlock(string path, ReceiverRuntimeUsage? reported, DateTimeOffset observedAt)
    {
        if (reported is null)
        {
            return UnsupportedUsage();
        }

        var counters = new[]
        {
            (reported.InputTokens, "input_tokens"),
            (reported.OutputTokens, "output_tokens"),
            (reported.CachedInputTokens, "cached_input_tokens"),
            (reported.ReasoningOutputTokens, "reasoning_output_tokens")
        };
        foreach (var (counter, name) in counters)
        {
            Require(counter is not null, $"{path}.{name} is required.", $"{path}.{name}");
        }

        if (reported.CacheWriteInputTokens is { } write)
        {
            var pathToWrite = path + ".cache_write_input_tokens";
            ValidateCounter(pathToWrite, write);
            Require(write.Quality is MetricQuality.Reported or MetricQuality.Estimated or MetricQuality.Unknown
                or MetricQuality.Unsupported or MetricQuality.NotApplicable,
                "Cache write counter has an invalid quality.", pathToWrite + ".quality");
            if (reported.Coverage == "unsupported")
            {
                Require(write.Value is null && write.Quality == MetricQuality.Unsupported,
                    "An unsupported usage block requires an unsupported cache write counter.", pathToWrite);
            }

            if (write.Value is { } written && reported.InputTokens.Value is { } input)
            {
                // Safe-integer input bounds are checked below; subtraction avoids overflowing a sum.
                Require(written <= input && (reported.CachedInputTokens.Value is not { } read || read <= input - written),
                    "Cache read and write tokens must be disjoint subsets of input.", pathToWrite);
            }
        }

        RuntimeUsage usage;
        if (string.Equals(reported.Coverage, "unsupported", StringComparison.Ordinal))
        {
            foreach (var (counter, name) in counters)
            {
                Require(
                    counter.Value is null && counter.Quality == MetricQuality.Unsupported,
                    "With coverage unsupported every counter must be value null with quality unsupported.",
                    $"{path}.{name}");
            }

            usage = UnsupportedUsage();
        }
        else if (string.Equals(reported.Coverage, "self", StringComparison.Ordinal))
        {
            usage = new RuntimeUsage
            {
                Coverage = UsageCoverage.Self,
                InputTokens = reported.InputTokens,
                OutputTokens = reported.OutputTokens,
                CachedInputTokens = reported.CachedInputTokens,
                ReasoningOutputTokens = reported.ReasoningOutputTokens
            };
        }
        else
        {
            throw Fail.Validation($"{path}.coverage must be self or unsupported.", $"{path}.coverage");
        }

        var probe = Probe(null, usage, observedAt);
        var validation = validator.Validate(probe);
        if (!validation.IsValid)
        {
            throw InvalidRuntime(path, $"{path} failed the runtime report counter rules.", validation.Errors);
        }

        try
        {
            ValidateReportBusiness(probe);
        }
        catch (BusinessException exception) when (exception.Code == BusinessErrorCodes.ValidationError)
        {
            // The report rules name fields "usage.*"; this block is "usage" or "session_usage".
            var field = exception.Details?.GetValueOrDefault("field") as string;
            throw Fail.Validation(
                exception.Message,
                field is null ? path : path + field["usage".Length..]);
        }

        return usage;
    }

    /// <summary>Phase 2 A: three optional counters, usually estimated; they need not add up to used_tokens.</summary>
    private static void ValidateBreakdown(ReceiverContextBreakdown? breakdown)
    {
        if (breakdown is null)
        {
            return;
        }

        ValidateCounter("runtime.context.breakdown.system_tokens", breakdown.SystemTokens);
        ValidateCounter("runtime.context.breakdown.tools_tokens", breakdown.ToolsTokens);
        ValidateCounter("runtime.context.breakdown.message_tokens", breakdown.MessageTokens);
    }

    /// <summary>
    /// Phase 2 D: per-turn counts, coarse kinds and timings only. Never a tool name, argument, command or
    /// result. calls/failed/total_ms are MeasuredValue so "unknown" never reads as zero.
    /// </summary>
    private static void ValidateTools(ReceiverTools tools, DateTimeOffset observedAt)
    {
        ValidateCounter("runtime.tools.calls", tools.Calls);
        ValidateCounter("runtime.tools.failed", tools.Failed);
        ValidateCounter("runtime.tools.total_ms", tools.TotalMs);
        if (tools.Calls.Value is { } calls && tools.Failed.Value is { } failed)
        {
            Require(calls >= failed, "runtime.tools.calls cannot be smaller than failed.", "runtime.tools.calls");
        }

        if (tools.Active is { } active)
        {
            Require(ToolKinds.Contains(active.Kind), "runtime.tools.active.kind is not a known kind.", "runtime.tools.active.kind");
            Require(active.Since <= observedAt, "runtime.tools.active.since cannot be later than observed_at.", "runtime.tools.active.since");
        }

        if (tools.Last is { } last)
        {
            Require(ToolKinds.Contains(last.Kind), "runtime.tools.last.kind is not a known kind.", "runtime.tools.last.kind");
            Require(ToolStatuses.Contains(last.Status), "runtime.tools.last.status is not a finished state.", "runtime.tools.last.status");
            Require(last.DurationMs is not { } duration || duration >= 0, "runtime.tools.last.duration_ms must be non-negative.", "runtime.tools.last.duration_ms");
        }
    }

    /// <summary>
    /// One throughput sample (receiver-output-throughput.md §2): the same sample's output
    /// tokens and positive elapsed time, a known timing basis, scope and token basis. Turn clocks cannot
    /// claim a session span, decode needs a reported (not estimated) elapsed time, and a token value
    /// cannot hide behind an unknown basis. The Hub stores the sample; only the client derives tokens/s.
    /// </summary>
    private static void ValidateOutputThroughput(string path, ReceiverOutputThroughput? sample)
    {
        if (sample is null)
        {
            return;
        }

        Require(
            sample.SampleId is not null && ThroughputSampleIdPattern.IsMatch(sample.SampleId),
            $"{path}.sample_id must be 1-64 characters of A-Z, a-z, 0-9, dot, underscore, colon or hyphen.",
            $"{path}.sample_id");
        Require(TimingBases.Contains(sample.TimingBasis), $"{path}.timing_basis is not a known basis.", $"{path}.timing_basis");
        Require(ThroughputScopes.Contains(sample.Scope), $"{path}.scope must be turn, session or call.", $"{path}.scope");
        Require(TokenBases.Contains(sample.TokenBasis), $"{path}.token_basis is not a known token basis.", $"{path}.token_basis");

        ValidateCounter($"{path}.output_tokens", sample.OutputTokens);
        ValidateCounter($"{path}.elapsed_ms", sample.ElapsedMs);

        if (sample.ElapsedMs.Value is { } elapsed)
        {
            Require(elapsed > 0, $"{path}.elapsed_ms must be positive when a value is present.", $"{path}.elapsed_ms");
        }

        if (sample.OutputTokens.Value is not null)
        {
            Require(sample.TokenBasis != ReceiverTokenBases.Unknown,
                $"{path}.token_basis cannot be unknown when output_tokens has a value.", $"{path}.token_basis");
        }

        if (sample.TimingBasis is ReceiverTimingBases.TurnWall or ReceiverTimingBases.TurnElapsed)
        {
            Require(string.Equals(sample.Scope, ReceiverThroughputScopes.Turn, StringComparison.Ordinal),
                $"{path}.timing_basis {sample.TimingBasis} requires scope turn.", $"{path}.scope");
        }

        if (string.Equals(sample.TimingBasis, ReceiverTimingBases.Decode, StringComparison.Ordinal))
        {
            Require(sample.ElapsedMs.Quality == MetricQuality.Reported,
                $"{path}.timing_basis decode requires a reported elapsed_ms; estimated time cannot claim pure decode.",
                $"{path}.elapsed_ms.quality");
        }

        if (string.Equals(sample.Scope, ReceiverThroughputScopes.Call, StringComparison.Ordinal))
        {
            Require(string.Equals(sample.TimingBasis, ReceiverTimingBases.Decode, StringComparison.Ordinal),
                $"{path}.scope call requires timing_basis decode; one model call cannot be labelled as a turn or session average.",
                $"{path}.timing_basis");
        }
    }

    /// <summary>The runtime-report counter rules for a block the telemetry schema does not cover.</summary>
    private static void ValidateCounter(string path, CounterValue? counter)
    {
        if (counter is null)
        {
            throw Fail.Validation($"{path} is required.", path);
        }

        if (counter.Value is { } value)
        {
            Require(value is >= 0 and <= 9_007_199_254_740_991L, $"{path}.value must be a non-negative safe integer.", $"{path}.value");
        }

        if (counter.Quality is MetricQuality.Reported or MetricQuality.Estimated)
        {
            Require(counter.Value is not null, $"{path}.value is required for {counter.Quality}.", $"{path}.value");
            Require(!string.IsNullOrWhiteSpace(counter.Source) && counter.Source.Length <= 200, $"{path}.source is required for {counter.Quality}.", $"{path}.source");
        }
        else
        {
            Require(counter.Quality != MetricQuality.Configured, $"{path}.quality cannot be configured.", $"{path}.quality");
            Require(counter.Value is null, $"{path}.value must be null for {counter.Quality}.", $"{path}.value");
        }
    }

    private static readonly IReadOnlySet<string> TurnOutcomes = Set(
        ReceiverTurnOutcomes.Completed, ReceiverTurnOutcomes.MaxTokens, ReceiverTurnOutcomes.Cancelled,
        ReceiverTurnOutcomes.Blocked, ReceiverTurnOutcomes.Error, ReceiverTurnOutcomes.Unknown);

    private static readonly Regex ThroughputSampleIdPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$", RegexOptions.CultureInvariant);

    private static readonly IReadOnlySet<string> TimingBases = Set(
        ReceiverTimingBases.TurnWall, ReceiverTimingBases.TurnElapsed, ReceiverTimingBases.ApiElapsed, ReceiverTimingBases.Decode);

    private static readonly IReadOnlySet<string> ThroughputScopes = Set(
        ReceiverThroughputScopes.Turn, ReceiverThroughputScopes.Session, ReceiverThroughputScopes.Call);

    private static readonly IReadOnlySet<string> TokenBases = Set(
        ReceiverTokenBases.VisibleOutput, ReceiverTokenBases.OutputWithReasoning,
        ReceiverTokenBases.MainLoopOutput, ReceiverTokenBases.ModelOutputTotal, ReceiverTokenBases.Unknown);

    private static readonly IReadOnlySet<string> ToolKinds = Set(
        ReceiverToolKinds.Shell, ReceiverToolKinds.FileRead, ReceiverToolKinds.FileWrite, ReceiverToolKinds.Search,
        ReceiverToolKinds.Network, ReceiverToolKinds.Hub, ReceiverToolKinds.Delegate, ReceiverToolKinds.Other,
        ReceiverToolKinds.Unknown);

    private static readonly IReadOnlySet<string> ToolStatuses = Set(
        ReceiverToolStatuses.Completed, ReceiverToolStatuses.Failed, ReceiverToolStatuses.Cancelled,
        ReceiverToolStatuses.Unknown);

    /// <summary>A runtime-report probe around one runtime; model/reasoning/context come from it when given.</summary>
    private static RuntimeReport Probe(ReceiverRuntime? runtime, RuntimeUsage usage, DateTimeOffset observedAt) => new()
    {
        ContractVersion = "1.0",
        ReportId = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        SpanId = Guid.NewGuid(),
        Seq = 1,
        ObservedAt = observedAt,
        UsageGroupId = "receiver-runtime",
        Model = runtime?.Model ?? new RuntimeModel { Basis = ModelBasis.Unknown },
        Reasoning = runtime?.Reasoning ?? new RuntimeReasoning { Basis = ReasoningBasis.Unknown },
        Activity = new RuntimeActivity { State = ActivityState.Unknown },
        Context = runtime?.Context is { } context
            ? new RuntimeContext
            {
                UsedTokens = context.UsedTokens,
                WindowTokens = context.WindowTokens,
                Basis = context.Basis,
                CompactionCount = context.CompactionCount,
                PublicSummary = context.PublicSummary
            }
            : new RuntimeContext
            {
                UsedTokens = new CounterValue { Quality = MetricQuality.Unknown },
                WindowTokens = new WindowValue { Quality = MetricQuality.Unknown },
                Basis = ContextBasis.Unknown
            },
        Usage = usage,
        Cost = new RuntimeCost { Quality = MetricQuality.Unknown, Coverage = UsageCoverage.Self },
        ChildrenVisibility = ChildrenVisibility.Unknown
    };

    private static BusinessException InvalidRuntime(string field, string message, IReadOnlyList<string> errors) => new(
        BusinessErrorCodes.ValidationError,
        message,
        new Dictionary<string, object?>
        {
            ["field"] = field,
            ["errors"] = errors.Take(5).ToArray()
        });

    private static RuntimeUsage UnsupportedUsage() => new()
    {
        Coverage = UsageCoverage.Self,
        InputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
        OutputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unsupported },
        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unsupported }
    };
}
