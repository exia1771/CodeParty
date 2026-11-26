using System.Text.Json;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Serialization;
using HarnessHub.Application.Telemetry;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<CreateSpanResult>> CreateSpanAsync(
        Guid projectId,
        CreateSpanCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.SpansCreate,
            projectId,
            options,
            command,
            context =>
            {
                context.RequirePermission(PermissionNames.RunsExecute);
                if (context.Principal.IsAdmin || context.Principal.ConnectorId is null)
                {
                    throw Fail.Forbidden("Only the run's reporting connector may create execution spans.");
                }

                var run = LoadRunById(context.Session, projectId, command.RunId);
                if (run.ReporterConnectorId != context.Principal.ConnectorId)
                {
                    throw Fail.Forbidden("Only the run's reporting connector may create execution spans.");
                }

                if (run.ExecutionState is not (RunState.Accepted or RunState.Running or RunState.CancelRequested))
                {
                    throw Fail.InvalidTransition("Spans can only be created while the run is active.");
                }

                var label = CommandValidation.Text(command.Label, "label", 1, 200);
                var externalReference = CommandValidation.OptionalText(command.ExternalReference, "external_reference", 500);
                SpanKind kind;
                if (command.Kind == "root")
                {
                    kind = SpanKind.Root;
                }
                else if (command.Kind == "sub_agent")
                {
                    kind = SpanKind.SubAgent;
                }
                else
                {
                    throw Fail.Validation("kind must be root or sub_agent.", "kind");
                }

                var spans = context.Session.Query<ExecutionSpan>().Where(span => span.RunId == run.Id).ToList();
                if (spans.Count >= BusinessLimits.SpansPerRun)
                {
                    throw Fail.Validation($"A run may not exceed {BusinessLimits.SpansPerRun} spans.", "run_id");
                }

                Guid? parentId = null;
                if (kind == SpanKind.Root)
                {
                    if (command.ParentSpanId is not null)
                    {
                        throw Fail.Validation("A root span must not have a parent.", "parent_span_id");
                    }

                    if (spans.Any(span => span.Kind == SpanKind.Root))
                    {
                        throw Fail.Validation("A run already has a root span.", "run_id");
                    }
                }
                else
                {
                    if (command.ParentSpanId is null)
                    {
                        throw Fail.Validation("A sub_agent span requires parent_span_id.", "parent_span_id");
                    }

                    var parent = spans.SingleOrDefault(span => span.Id == command.ParentSpanId.Value)
                        ?? throw new BusinessException(
                            BusinessErrorCodes.ParentNotFound,
                            "The parent span does not exist in this run.");
                    parentId = parent.Id;

                    var depth = 1;
                    var cursor = parent;
                    while (cursor.ParentSpanId is not null)
                    {
                        cursor = spans.SingleOrDefault(span => span.Id == cursor.ParentSpanId.Value)
                            ?? throw new BusinessException(
                                BusinessErrorCodes.ParentNotFound,
                                "The parent span chain is broken.");
                        depth++;
                    }

                    if (depth + 1 > BusinessLimits.SpanDepth)
                    {
                        throw Fail.Validation(
                            $"Span depth may not exceed {BusinessLimits.SpanDepth}.",
                            "parent_span_id");
                    }
                }

                var span = ExecutionSpan.Create(
                    Guid.NewGuid(),
                    run.Id,
                    parentId,
                    kind,
                    label,
                    externalReference,
                    context.Now);

                context.Session.Add(span);
                context.Emit(
                    "span.created",
                    span.Id,
                    null,
                    new
                    {
                        span_id = span.Id,
                        run_id = run.Id,
                        parent_span_id = span.ParentSpanId,
                        kind = DomainEnumText.ToWire(span.Kind),
                        label = span.Label
                    });

                return Task.FromResult(new CreateSpanResult
                {
                    SpanId = span.Id,
                    RunId = run.Id,
                    ParentSpanId = span.ParentSpanId,
                    Kind = DomainEnumText.ToWire(span.Kind),
                    LatestSeq = span.LatestSeq
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ReportTelemetryResult>> ReportTelemetryAsync(
        Guid projectId,
        RuntimeReport report,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TelemetryReport,
            projectId,
            options,
            report,
            context =>
            {
                context.RequirePermission(PermissionNames.RunsExecute);
                if (context.Principal.IsAdmin || context.Principal.ConnectorId is null)
                {
                    throw Fail.Forbidden("Only the run's reporting connector may report telemetry.");
                }

                var serialized = JsonSerializer.SerializeToUtf8Bytes(report, HarnessJson.Options);
                if (serialized.Length > BusinessLimits.TelemetryReportBytes)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.PayloadTooLarge,
                        $"A telemetry report may not exceed {BusinessLimits.TelemetryReportBytes} bytes.");
                }

                var validation = validator.Validate(report);
                if (!validation.IsValid)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ValidationError,
                        "The runtime report failed schema validation.",
                        new Dictionary<string, object?>
                        {
                            ["errors"] = validation.Errors.Take(5).ToArray()
                        });
                }

                ValidateReportBusiness(report);

                var run = LoadRunById(context.Session, projectId, report.RunId);
                if (run.ReporterConnectorId != context.Principal.ConnectorId)
                {
                    throw Fail.Forbidden("Only the run's reporting connector may report telemetry.");
                }

                var span = context.Session.Query<ExecutionSpan>()
                    .SingleOrDefault(item => item.Id == report.SpanId && item.RunId == run.Id)
                    ?? throw Fail.NotFound("Execution span");

                var hash = CanonicalJson.Sha256(CanonicalJson.Serialize(report));

                var existingByReportId = context.Session.Query<TelemetryReport>()
                    .SingleOrDefault(item => item.ReportId == report.ReportId);
                if (existingByReportId is not null)
                {
                    if (string.Equals(existingByReportId.CanonicalHash, hash, StringComparison.Ordinal))
                    {
                        return Task.FromResult(new ReportTelemetryResult
                        {
                            SpanId = span.Id,
                            Seq = existingByReportId.Seq,
                            LatestSeq = span.LatestSeq,
                            ReceivedAt = existingByReportId.ReceivedAt,
                            Duplicate = true
                        });
                    }

                    throw new BusinessException(
                        BusinessErrorCodes.TelemetryConflict,
                        "The report_id was already used with different content.");
                }

                if (context.Session.Query<TelemetryReport>()
                    .Any(item => item.SpanId == span.Id && item.Seq == report.Seq))
                {
                    throw new BusinessException(
                        BusinessErrorCodes.TelemetryConflict,
                        "The span already has a different report at this sequence.");
                }

                if (report.Seq <= span.LatestSeq)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.StaleReport,
                        "The report sequence is older than the latest accepted snapshot.");
                }

                if (!rateLimiter.TryAcquire(
                        span.Id,
                        context.Principal.ConnectorId.Value,
                        context.Now,
                        out var retryAfter))
                {
                    throw new BusinessException(
                        BusinessErrorCodes.RateLimited,
                        "Telemetry reports are arriving too quickly.",
                        new Dictionary<string, object?> { ["retry_after_seconds"] = retryAfter },
                        retryable: true);
                }

                var previous = ReadLatestReport(span);
                var corrections = new List<string>();
                ValidateAgainstPrevious(previous, report, corrections);

                var usageGroup = context.Session.Query<UsageGroup>()
                    .SingleOrDefault(group =>
                        group.ProjectId == projectId && group.UsageGroupId == report.UsageGroupId);
                if (usageGroup is not null && usageGroup.OwnerSpanId != span.Id)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.UsageGroupConflict,
                        "The usage_group_id is already owned by another span.");
                }

                if (usageGroup is null)
                {
                    context.Session.Add(UsageGroup.Create(projectId, report.UsageGroupId, span.Id));
                }

                var receivedAt = context.Now;
                var entity = TelemetryReport.Create(
                    span.Id,
                    report.Seq,
                    report.ReportId,
                    hash,
                    JsonSerializer.Serialize(report, HarnessJson.Options),
                    receivedAt);

                context.Session.Add(entity);
                span.RecordLatest(report.Seq, entity.ReportJson);

                context.Emit(
                    "telemetry.updated",
                    span.Id,
                    null,
                    new
                    {
                        span_id = span.Id,
                        run_id = run.Id,
                        seq = report.Seq,
                        usage_group_id = report.UsageGroupId,
                        activity = report.Activity.State,
                        model_id = report.Model.Id
                    });

                if (corrections.Count > 0)
                {
                    context.Emit(
                        "telemetry.corrected",
                        span.Id,
                        null,
                        new
                        {
                            span_id = span.Id,
                            run_id = run.Id,
                            seq = report.Seq,
                            metrics = corrections
                        });
                }

                return Task.FromResult(new ReportTelemetryResult
                {
                    SpanId = span.Id,
                    Seq = report.Seq,
                    LatestSeq = report.Seq,
                    ReceivedAt = receivedAt,
                    Duplicate = false
                });
            },
            cancellationToken: cancellationToken);
    }

    private static void ValidateReportBusiness(RuntimeReport report)
    {
        foreach (var counter in new[]
                 {
                     report.Usage.InputTokens,
                     report.Usage.OutputTokens,
                     report.Usage.CachedInputTokens,
                     report.Usage.ReasoningOutputTokens
                 })
        {
            if (counter.Quality == MetricQuality.Configured)
            {
                throw Fail.Validation(
                    "Cumulative usage counters cannot use the configured quality.",
                    "usage");
            }
        }

        if (report.Usage.CachedInputTokens.Value is not null &&
            report.Usage.InputTokens.Value is not null &&
            report.Usage.CachedInputTokens.Value > report.Usage.InputTokens.Value)
        {
            throw Fail.Validation("cached_input_tokens cannot exceed input_tokens.", "usage.cached_input_tokens");
        }

        if (report.Usage.ReasoningOutputTokens.Value is not null &&
            report.Usage.OutputTokens.Value is not null &&
            report.Usage.ReasoningOutputTokens.Value > report.Usage.OutputTokens.Value)
        {
            throw Fail.Validation("reasoning_output_tokens cannot exceed output_tokens.", "usage.reasoning_output_tokens");
        }

        if (report.Context.UsedTokens.Quality == MetricQuality.Configured)
        {
            throw Fail.Validation(
                "context.used_tokens cannot use the configured quality.",
                "context.used_tokens");
        }

        if (report.Context.Basis == ContextBasis.ExactWindow &&
            (report.Context.WindowTokens.Quality != MetricQuality.Reported ||
             report.Context.UsedTokens.Quality != MetricQuality.Reported))
        {
            throw Fail.Validation(
                "context.basis cannot be exact_window when the window is configured or usage is estimated.",
                "context.basis");
        }

        if (report.Cost.Quality == MetricQuality.Estimated && string.IsNullOrWhiteSpace(report.Cost.Basis))
        {
            throw Fail.Validation("estimated cost requires a basis.", "cost.basis");
        }
    }

    private static RuntimeReport? ReadLatestReport(ExecutionSpan span)
    {
        if (span.LatestSeq == 0 || string.IsNullOrEmpty(span.LatestReportJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RuntimeReport>(span.LatestReportJson, HarnessJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ValidateAgainstPrevious(
        RuntimeReport? previous,
        RuntimeReport report,
        List<string> corrections)
    {
        if (previous is null)
        {
            return;
        }

        if (previous.UsageGroupId != report.UsageGroupId)
        {
            throw new BusinessException(
                BusinessErrorCodes.UsageGroupConflict,
                "usage_group_id is fixed for the span lifetime.");
        }

        if (previous.Usage.Coverage != report.Usage.Coverage)
        {
            throw Fail.Validation("usage.coverage is fixed for the span lifetime.", "usage.coverage");
        }

        if (previous.Cost.Coverage != report.Cost.Coverage)
        {
            throw Fail.Validation("cost.coverage is fixed for the span lifetime.", "cost.coverage");
        }

        if (previous.Cost.Currency is not null &&
            report.Cost.Currency is not null &&
            !string.Equals(previous.Cost.Currency, report.Cost.Currency, StringComparison.Ordinal))
        {
            throw Fail.Validation("cost.currency is fixed for the span lifetime.", "cost.currency");
        }

        CheckCounter(previous.Usage.InputTokens, report.Usage.InputTokens, "input_tokens", corrections);
        CheckCounter(previous.Usage.OutputTokens, report.Usage.OutputTokens, "output_tokens", corrections);
        CheckCounter(previous.Usage.CachedInputTokens, report.Usage.CachedInputTokens, "cached_input_tokens", corrections);
        CheckCounter(previous.Usage.ReasoningOutputTokens, report.Usage.ReasoningOutputTokens, "reasoning_output_tokens", corrections);

        if (report.Usage.CachedInputTokens.Value is not null &&
            report.Usage.InputTokens.Value is not null &&
            report.Usage.CachedInputTokens.Value > report.Usage.InputTokens.Value)
        {
            throw Fail.Validation("cached_input_tokens cannot exceed input_tokens.", "usage.cached_input_tokens");
        }

        if (report.Usage.ReasoningOutputTokens.Value is not null &&
            report.Usage.OutputTokens.Value is not null &&
            report.Usage.ReasoningOutputTokens.Value > report.Usage.OutputTokens.Value)
        {
            throw Fail.Validation("reasoning_output_tokens cannot exceed output_tokens.", "usage.reasoning_output_tokens");
        }

        CheckCost(previous.Cost, report.Cost, corrections);
    }

    private static void CheckCounter(
        CounterValue previous,
        CounterValue current,
        string field,
        List<string> corrections)
    {
        if (previous.Quality == MetricQuality.Reported && current.Quality == MetricQuality.Estimated)
        {
            throw new BusinessException(
                BusinessErrorCodes.MetricRegression,
                $"{field} cannot be downgraded from reported to estimated.");
        }

        if (previous.Value is not null && IsKnown(previous.Quality) && !IsKnown(current.Quality))
        {
            throw new BusinessException(
                BusinessErrorCodes.MetricRegression,
                $"{field} cannot revert to an unknown value after a known cumulative value.");
        }

        if (previous.Quality == MetricQuality.Reported &&
            current.Quality == MetricQuality.Reported &&
            previous.Value is not null &&
            current.Value is not null &&
            current.Value < previous.Value)
        {
            throw new BusinessException(
                BusinessErrorCodes.MetricRegression,
                $"{field} reported cumulative value cannot decrease.");
        }

        if (previous.Quality == MetricQuality.Estimated &&
            current.Quality == MetricQuality.Reported)
        {
            corrections.Add(field);
        }
    }

    private static void CheckCost(RuntimeCost previous, RuntimeCost current, List<string> corrections)
    {
        if (previous.Quality == MetricQuality.Reported && current.Quality == MetricQuality.Estimated)
        {
            throw new BusinessException(
                BusinessErrorCodes.MetricRegression,
                "cost cannot be downgraded from reported to estimated.");
        }

        if (previous.Amount is not null && IsKnown(previous.Quality) && !IsKnown(current.Quality))
        {
            throw new BusinessException(
                BusinessErrorCodes.MetricRegression,
                "cost cannot revert to unknown after a known cumulative value.");
        }

        if (previous.Quality == MetricQuality.Reported &&
            current.Quality == MetricQuality.Reported &&
            previous.Amount is not null &&
            current.Amount is not null &&
            CostAmount.TryParse(previous.Amount, out var previousAmount) &&
            CostAmount.TryParse(current.Amount, out var currentAmount) &&
            currentAmount < previousAmount)
        {
            throw new BusinessException(
                BusinessErrorCodes.MetricRegression,
                "reported cost cannot decrease.");
        }

        if (previous.Quality == MetricQuality.Estimated &&
            current.Quality == MetricQuality.Reported)
        {
            corrections.Add("cost");
        }
    }

    private static bool IsKnown(MetricQuality quality) =>
        quality is MetricQuality.Reported or MetricQuality.Estimated;
}
