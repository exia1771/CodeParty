using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Interactions;

/// <summary>
/// Shared interaction rules: input shapes from docs/contracts/harness-interactions.md, the
/// read-time liveness check, and the view with per-reader redaction.
/// </summary>
public static class InteractionRules
{
    public const int MaxTitle = 200;
    public const int MaxBody = 4000;
    public const int MaxText = 4000;
    public const int MaxOptions = 20;
    public const int MaxOptionId = 64;
    public const int MaxOptionLabel = 200;
    public const int MaxOptionDescription = 1000;
    public const int MaxNativeRef = 256;
    public const int MaxFingerprint = 128;
    public const int MaxDetail = 2000;
    public const int MinExpirySeconds = 60;
    public const int MaxExpirySeconds = 7 * 24 * 3600;

    /// <summary>The local desktop user; v1 has no other answerer.</summary>
    public const string LocalUser = "local_user";

    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal)
    {
        InteractionKinds.Text,
        InteractionKinds.SingleChoice,
        InteractionKinds.MultiChoice,
        InteractionKinds.OrderedMultiChoice,
        InteractionKinds.MultiStep,
        InteractionKinds.Confirm,
        InteractionKinds.ToolApproval,
        InteractionKinds.TaskAcceptance
    };

    public static IReadOnlyList<InteractionOption> ValidateOptions(string kind, IReadOnlyList<InteractionOption>? options)
    {
        var isChoice = kind is InteractionKinds.SingleChoice or InteractionKinds.MultiChoice
            or InteractionKinds.OrderedMultiChoice;
        if (!isChoice)
        {
            if (options is { Count: > 0 })
            {
                throw Fail.Validation("options are only allowed for single_choice and multi_choice.", "options");
            }

            return [];
        }

        if (options is null || options.Count < 2 || options.Count > MaxOptions)
        {
            throw Fail.Validation($"options must have 2-{MaxOptions} entries.", "options");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<InteractionOption>();
        foreach (var option in options)
        {
            var id = CommandValidation.VisibleAscii(option.OptionId, "options.option_id", MaxOptionId);
            if (!seen.Add(id))
            {
                throw Fail.Validation("option_id values must be unique.", "options.option_id");
            }

            result.Add(new InteractionOption
            {
                OptionId = id,
                Label = CommandValidation.Text(option.Label, "options.label", 1, MaxOptionLabel),
                Description = CommandValidation.OptionalText(option.Description, "options.description", MaxOptionDescription)
            });
        }

        return result;
    }

    public static (int? Min, int? Max) ValidateSelections(string kind, int? min, int? max, int optionCount)
    {
        if (kind is not (InteractionKinds.MultiChoice or InteractionKinds.OrderedMultiChoice))
        {
            if (min is not null || max is not null)
            {
                throw Fail.Validation("min_selections / max_selections are only allowed for multi_choice and ordered_multi_choice.", "min_selections");
            }

            return kind == InteractionKinds.SingleChoice ? (1, 1) : (null, null);
        }

        var lower = min ?? 1;
        var upper = max ?? optionCount;
        if (lower < 1 || upper > optionCount || lower > upper)
        {
            throw Fail.Validation("selections must satisfy 1 <= min_selections <= max_selections <= option count.", "min_selections");
        }

        return (lower, upper);
    }

    public static InteractionAction? ValidateAction(string kind, InteractionAction? action)
    {
        if (kind != InteractionKinds.ToolApproval)
        {
            if (action is not null)
            {
                throw Fail.Validation("action is only allowed for tool_approval.", "action");
            }

            return null;
        }

        if (action is null)
        {
            throw Fail.Validation("tool_approval requires action.", "action");
        }

        var body = action.ApprovalBody is null
            ? null
            : new InteractionApprovalBodyMetadata
            {
                IsBackgroundSubagent = action.ApprovalBody.IsBackgroundSubagent,
                ForcePrompt = action.ApprovalBody.ForcePrompt,
                MissingDescription = action.ApprovalBody.MissingDescription,
                ApprovalMode = ValidateBoundedIdentifier(action.ApprovalBody.ApprovalMode, "approval_body.approval_mode", 64),
                HarnessName = CommandValidation.OptionalText(action.ApprovalBody.HarnessName, "approval_body.harness_name", 128)
            };

        return new InteractionAction
        {
            Tool = CommandValidation.Text(action.Tool, "action.tool", 1, 200),
            Summary = CommandValidation.Text(action.Summary, "action.summary", 1, 2000),
            Scope = CommandValidation.OptionalText(action.Scope, "action.scope", 2000),
            ParametersSummary = CommandValidation.OptionalText(action.ParametersSummary, "action.parameters_summary", 4000),
            Fingerprint = CommandValidation.VisibleAscii(action.Fingerprint, "action.fingerprint", MaxFingerprint),
            TitleHarness = CommandValidation.OptionalText(action.TitleHarness, "title_harness", 128),
            SummaryKey = ValidateBoundedIdentifier(action.SummaryKey, "summary_key", 64),
            ApprovalBody = body
        };
    }

    public static IReadOnlyList<InteractionApprovalOption> ValidateApprovalOptions(CreateInteractionCommand command)
    {
        var options = command.ApprovalOptions ?? [];
        if (command.OperationContext is not null && !options.Any(option => option?.Scope == "operation"))
            throw Fail.Validation("operation_context requires an operation approval option.", "operation_context");
        if (options.Count == 0) return [];
        if (command.Kind != InteractionKinds.ToolApproval || command.ReceiverContext is null)
            throw Fail.Validation("approval_options require a session-bound tool_approval.", "approval_options");
        if (options.Count > 4) throw Fail.Validation("approval_options must contain at most four choices.", "approval_options");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return options.Select(option =>
        {
            if (option is null) throw Fail.Validation("approval_options cannot contain null.", "approval_options");
            if (option.Scope is not ("native_session" or "operation")) throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "Unknown approval scope.");
            if (option.Scope == "operation" && (command.OperationContext is null || command.Action?.Tool != "command"))
                throw Fail.Validation("Operation approvals require operation_context and the command tool.", "approval_options");
            var id = CommandValidation.VisibleAscii(option.OptionId, "approval_options.option_id", MaxOptionId);
            if (!seen.Add(id)) throw Fail.Validation("approval option IDs must be unique.", "approval_options.option_id");
            return new InteractionApprovalOption
            {
                OptionId = id,
                Label = CommandValidation.Text(option.Label, "approval_options.label", 1, MaxOptionLabel),
                Description = CommandValidation.Text(option.Description, "approval_options.description", 1, MaxOptionDescription),
                Scope = option.Scope,
                Fingerprint = CommandValidation.VisibleAscii(option.Fingerprint, "approval_options.fingerprint", MaxFingerprint),
                DescriptionKey = ValidateBoundedIdentifier(option.DescriptionKey, "description_key", 64),
                DescriptionDetail = CommandValidation.OptionalText(option.DescriptionDetail, "description_detail", 256)
            };
        }).ToArray();
    }

    private static string? ValidateBoundedIdentifier(string? value, string field, int maxLength)
    {
        if (value is null) return null;
        if (value.Length is 0 || value.Length > maxLength ||
            !value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-'))
        {
            throw Fail.Validation($"{field} must be a bounded identifier.", field);
        }
        return value;
    }

    public const int MaxSteps = 20;

    public static IReadOnlyList<InteractionStep>? ValidateSteps(CreateInteractionCommand command)
    {
        if (command.Kind != InteractionKinds.MultiStep)
        {
            if (command.Steps is { Count: > 0 })
                throw Fail.Validation("steps are only allowed for multi_step.", "steps");
            return null;
        }

        if (command.Steps is null || command.Steps.Count is < 1 or > MaxSteps)
            throw Fail.Validation($"multi_step requires 1-{MaxSteps} steps.", "steps");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<InteractionStep>();
        foreach (var step in command.Steps)
        {
            if (step is null) throw Fail.Validation("steps cannot contain null.", "steps");
            var id = CommandValidation.VisibleAscii(step.StepId, "steps.step_id", MaxOptionId);
            if (!seen.Add(id)) throw Fail.Validation("step_id values must be unique.", "steps.step_id");
            if (step.Kind is not (InteractionKinds.Text or InteractionKinds.SingleChoice
                or InteractionKinds.MultiChoice or InteractionKinds.OrderedMultiChoice or InteractionKinds.Confirm))
                throw Fail.Validation("step kind is not a supported question type.", "steps.kind");
            var title = CommandValidation.Text(step.Title, "steps.title", 1, MaxTitle);
            var body = CommandValidation.OptionalText(step.Body, "steps.body", MaxBody);
            var bodyFormat = step.BodyFormat ?? "plain";
            if (bodyFormat is not ("plain" or "markdown"))
                throw Fail.Validation("steps.body_format must be plain or markdown.", "steps.body_format");
            var options = ValidateOptions(step.Kind, step.Options);
            var (min, max) = ValidateSelections(step.Kind, step.MinSelections, step.MaxSelections, options.Count);
            if (step.Kind == InteractionKinds.Text && step.AllowText == true)
                throw Fail.Validation("A text step already accepts text; allow_text is not used.", "steps.allow_text");
            result.Add(new InteractionStep
            {
                StepId = id,
                Kind = step.Kind,
                Title = title,
                Body = body,
                BodyFormat = bodyFormat,
                Options = options,
                MinSelections = min,
                MaxSelections = max,
                AllowText = step.Kind != InteractionKinds.Text && step.AllowText == true,
                Required = step.Required
            });
        }

        return result;
    }

    public static IReadOnlyList<InteractionStepAnswer> ValidateStepAnswers(
        Interaction interaction,
        RespondInteractionCommand command)
    {
        if (command.Decision is not null || command.OptionIds is { Count: > 0 } || command.Text is not null)
            throw Fail.Validation("multi_step uses step_answers only.", "step_answers");
        if (command.StepAnswers is null || command.StepAnswers.Count == 0)
            throw Fail.Validation("step_answers is required for multi_step.", "step_answers");
        var steps = ReadSteps(interaction);
        var answers = command.StepAnswers;
        var answerIndex = 0;
        var normalized = new List<InteractionStepAnswer>();
        foreach (var step in steps)
        {
            if (answerIndex < answers.Count && string.Equals(answers[answerIndex]?.StepId, step.StepId, StringComparison.Ordinal))
            {
                normalized.Add(ValidateStepAnswer(step, answers[answerIndex]!));
                answerIndex++;
                continue;
            }

            if (step.Required)
                throw Fail.Validation($"Required step '{step.StepId}' is missing.", "step_answers");
        }

        if (answerIndex != answers.Count)
            throw Fail.Validation("step_answers contains an unknown, duplicate or out-of-order step.", "step_answers");
        return normalized;
    }

    private static InteractionStepAnswer ValidateStepAnswer(InteractionStep step, InteractionStepAnswer answer)
    {
        var path = $"step_answers[{step.StepId}]";
        if (step.Kind == InteractionKinds.Text)
        {
            if (answer.OptionIds is { Count: > 0 } || answer.Decision is not null)
                throw Fail.Validation("A text step accepts text only.", path);
            return new() { StepId = step.StepId, Text = CommandValidation.Text(answer.Text, path + ".text", 1, MaxText) };
        }

        if (step.Kind == InteractionKinds.Confirm)
        {
            if (answer.OptionIds is { Count: > 0 })
                throw Fail.Validation("A confirm step does not accept option_ids.", path);
            if (answer.Decision is not (InteractionDecisions.Confirm or InteractionDecisions.Decline))
                throw Fail.Validation("A confirm step needs confirm or decline.", path);
            return new() { StepId = step.StepId, Decision = answer.Decision,
                Text = OptionalNote(step, answer.Text, path) };
        }

        var ids = answer.OptionIds ?? [];
        if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count())
            throw Fail.Validation("option_ids must not repeat.", path);
        var known = (step.Options ?? []).Select(option => option.OptionId).ToHashSet(StringComparer.Ordinal);
        if (ids.Any(id => !known.Contains(id)))
            throw Fail.Validation("option_ids contains an unknown option.", path);
        var min = step.MinSelections ?? 1;
        var max = step.MaxSelections ?? (step.Kind == InteractionKinds.SingleChoice ? 1 : known.Count);
        if (ids.Count < min || ids.Count > max)
            throw Fail.Validation($"Choose {min}-{max} options.", path);
        return new() { StepId = step.StepId, OptionIds = ids.ToArray(), Text = OptionalNote(step, answer.Text, path) };
    }

    private static string? OptionalNote(InteractionStep step, string? text, string path)
    {
        if (text is null) return null;
        if (step.AllowText != true) throw Fail.Validation("This step does not accept a note.", path + ".text");
        var normalized = CommandValidation.OptionalText(text, path + ".text", MaxText);
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    public static IReadOnlyList<InteractionStep> ReadSteps(Interaction interaction) =>
        string.IsNullOrWhiteSpace(interaction.StepsJson)
            ? []
            : JsonSerializer.Deserialize<IReadOnlyList<InteractionStep>>(interaction.StepsJson, HarnessJson.Options) ?? [];

    public static IReadOnlyList<InteractionStepAnswer> ReadStepAnswers(Interaction interaction) =>
        string.IsNullOrWhiteSpace(interaction.ResponseStepAnswersJson)
            ? []
            : JsonSerializer.Deserialize<IReadOnlyList<InteractionStepAnswer>>(interaction.ResponseStepAnswersJson, HarnessJson.Options) ?? [];

    public static string SerializeSteps(IReadOnlyList<InteractionStep>? steps) =>
        JsonSerializer.Serialize(steps ?? [], HarnessJson.Options);

    public static string? SerializeStepAnswers(IReadOnlyList<InteractionStepAnswer>? answers) =>
        answers is null ? null : JsonSerializer.Serialize(answers, HarnessJson.Options);

    /// <summary>Checks a typed answer against the request; returns the normalized answer.</summary>
    public static (string? Decision, IReadOnlyList<string> OptionIds, string? Text) ValidateResponse(
        Interaction interaction,
        RespondInteractionCommand command)
    {
        var options = ReadOptions(interaction);
        var optionIds = command.OptionIds ?? [];
        var text = command.Text;
        string? decision = null;

        if (command.ApprovalOptionId is not null)
        {
            if (interaction.Kind != InteractionKinds.ToolApproval || command.Decision != InteractionDecisions.Approve)
                throw Fail.Validation("approval_option_id is only allowed with tool approval approve.", "approval_option_id");
            CommandValidation.VisibleAscii(command.ApprovalOptionId, "approval_option_id", MaxOptionId);
            if (!ReadApprovalOptions(interaction).Any(option => option.OptionId == command.ApprovalOptionId))
                throw Fail.Validation("approval_option_id was not offered by this request.", "approval_option_id");
        }

        switch (interaction.Kind)
        {
            case InteractionKinds.Text:
                RequireNoDecision(command);
                RequireNoOptions(optionIds);
                text = CommandValidation.Text(text, "text", 1, MaxText);
                return (null, [], text);

            case InteractionKinds.SingleChoice:
            case InteractionKinds.MultiChoice:
            case InteractionKinds.OrderedMultiChoice:
                RequireNoDecision(command);
                if (optionIds.Count != optionIds.Distinct(StringComparer.Ordinal).Count())
                {
                    throw Fail.Validation("option_ids must not repeat.", "option_ids");
                }

                var known = options.Select(option => option.OptionId).ToHashSet(StringComparer.Ordinal);
                if (optionIds.Any(id => !known.Contains(id)))
                {
                    throw Fail.Validation("option_ids contains an unknown option.", "option_ids");
                }

                var min = interaction.MinSelections ?? 1;
                var max = interaction.MaxSelections ?? 1;
                if (optionIds.Count < min || optionIds.Count > max)
                {
                    throw Fail.Validation($"Choose {min}-{max} options.", "option_ids");
                }

                break;

            case InteractionKinds.Confirm:
                RequireNoOptions(optionIds);
                decision = command.Decision is InteractionDecisions.Confirm or InteractionDecisions.Decline
                    ? command.Decision
                    : throw Fail.Validation("decision must be confirm or decline.", "decision");
                break;

            case InteractionKinds.ToolApproval:
            case InteractionKinds.TaskAcceptance:
                RequireNoOptions(optionIds);
                decision = command.Decision is InteractionDecisions.Approve or InteractionDecisions.Reject
                    ? command.Decision
                    : throw Fail.Validation("decision must be approve or reject.", "decision");
                break;

            default:
                throw Fail.Validation("Unknown interaction kind.", "kind");
        }

        if (text is not null)
        {
            if (!interaction.AllowText)
            {
                throw Fail.Validation("This request does not accept a note.", "text");
            }

            text = CommandValidation.OptionalText(text, "text", MaxText);
            if (string.IsNullOrWhiteSpace(text))
            {
                text = null;
            }
        }

        return (decision, optionIds.ToList(), text);
    }

    /// <summary>
    /// Why a pending request can no longer be answered, evaluated now; null while it is live.
    /// There is no background sweeper, so every read and write asks this.
    /// </summary>
    public static (string Reason, string? Detail)? StaleReason(IDataSession session, Interaction interaction, DateTimeOffset now)
    {
        if (!interaction.IsPending)
        {
            return null;
        }

        if (now >= interaction.ExpiresAt)
        {
            return (InteractionCloseReasons.Expired, null);
        }

        if (TaskAcceptanceRules.StaleReason(session, interaction) is { } acceptanceStale) return acceptanceStale;

        var member = session.QueryNoTracking<ProjectMember>()
            .SingleOrDefault(item => item.ProjectId == interaction.ProjectId && item.AgentId == interaction.RequesterAgentId);
        var archived = session.QueryNoTracking<Agent>()
            .Where(agent => agent.Id == interaction.RequesterAgentId)
            .Select(agent => agent.Archived)
            .SingleOrDefault();
        if (member is null || member.MembershipId != interaction.MembershipId || archived)
        {
            return (InteractionCloseReasons.RequesterLeft, null);
        }

        var sessionState = NativeInteractionBindings.SessionState(session, interaction, now);
        if (sessionState == "ended") return (InteractionCloseReasons.SessionChanged, null);
        if (sessionState == "unavailable") return (InteractionCloseReasons.ReceiverUnavailable, null);
        if (OperationInteractionBindings.Read(interaction) is { } operation &&
            (interaction.OperationState != "pending" ||
            !OperationInteractionBindings.SourceAvailable(session, interaction.ProjectId, interaction.RequesterAgentId, interaction.MembershipId, operation)))
            return (InteractionCloseReasons.SessionChanged, null);

        if (interaction.TaskId is { } taskId)
        {
            var state = session.QueryNoTracking<TaskItem>()
                .Where(task => task.Id == taskId)
                .Select(task => (TaskState?)task.State)
                .SingleOrDefault();
            if (state is null || TaskStateRules.IsTerminal(state.Value))
            {
                return (InteractionCloseReasons.TaskClosed, null);
            }
        }

        if (interaction.RunId is { } runId)
        {
            var state = session.QueryNoTracking<Run>()
                .Where(run => run.Id == runId)
                .Select(run => (RunState?)run.ExecutionState)
                .SingleOrDefault();
            if (state is null || !RunStateRules.IsActive(state.Value))
            {
                return (InteractionCloseReasons.RunEnded, null);
            }
        }

        return null;
    }

    public static bool IsValidDeliveryStep(string? from, string to) => (from, to) switch
    {
        (InteractionDeliveryStates.PendingDelivery, InteractionDeliveryStates.Received or InteractionDeliveryStates.Applied
            or InteractionDeliveryStates.Failed or InteractionDeliveryStates.Unsupported or InteractionDeliveryStates.Unknown) => true,
        (InteractionDeliveryStates.Received, InteractionDeliveryStates.Applied or InteractionDeliveryStates.Failed
            or InteractionDeliveryStates.Unknown) => true,
        (InteractionDeliveryStates.Unknown, InteractionDeliveryStates.Applied or InteractionDeliveryStates.Failed) => true,
        _ => false
    };

    public static string SerializeOptions(IReadOnlyList<InteractionOption> options) =>
        JsonSerializer.Serialize(options, HarnessJson.Options);

    public static string? SerializeAction(InteractionAction? action) =>
        action is null ? null : JsonSerializer.Serialize(action, HarnessJson.Options);

    public static IReadOnlyList<InteractionOption> ReadOptions(Interaction interaction) =>
        JsonSerializer.Deserialize<List<InteractionOption>>(interaction.OptionsJson, HarnessJson.Options) ?? [];

    public static IReadOnlyList<InteractionApprovalOption> ReadApprovalOptions(Interaction interaction) =>
        JsonSerializer.Deserialize<List<InteractionApprovalOption>>(interaction.ApprovalOptionsJson, HarnessJson.Options) ?? [];

    /// <param name="stale">A read-time closure to show instead of the stored pending state.</param>
    /// <param name="includeResponse">The local user and the requesting connector.</param>
    /// <param name="includeNativeRef">The requesting connector only.</param>
    public static InteractionView ToView(
        Interaction interaction,
        (string Reason, string? Detail)? stale,
        bool includeResponse,
        bool includeNativeRef,
        string? approvalSessionState = null,
        InteractionOperationView? operation = null)
    {
        var answered = interaction.State == InteractionStates.Answered;
        return new InteractionView
        {
            InteractionId = interaction.Id,
            ProjectId = interaction.ProjectId,
            MessageId = interaction.MessageId,
            RequesterAgentId = interaction.RequesterAgentId,
            RequesterConnectorId = interaction.RequesterConnectorId,
            Kind = interaction.Kind,
            Title = interaction.Title,
            Body = interaction.Body,
            BodyFormat = interaction.BodyFormat,
            Acceptance = TaskAcceptanceRules.Read(interaction)?.View,
            Options = ReadOptions(interaction),
            Steps = interaction.Kind == InteractionKinds.MultiStep ? ReadSteps(interaction) : null,
            ApprovalOptions = ReadApprovalOptions(interaction),
            ReceiverContext = includeResponse ? NativeInteractionBindings.Read(interaction) : null,
            ApprovalSessionState = approvalSessionState,
            Operation = includeResponse ? operation : null,
            MinSelections = interaction.MinSelections,
            MaxSelections = interaction.MaxSelections,
            AllowText = interaction.AllowText,
            Action = interaction.ActionJson is null
                ? null
                : JsonSerializer.Deserialize<InteractionAction>(interaction.ActionJson, HarnessJson.Options),
            TaskId = interaction.TaskId,
            RunId = interaction.RunId,
            State = stale is null ? interaction.State : InteractionStates.Closed,
            CloseReason = stale?.Reason ?? interaction.CloseReason,
            CloseDetail = stale is null ? interaction.CloseDetail : stale.Value.Detail,
            Version = interaction.Version,
            CreatedAt = interaction.CreatedAt,
            ExpiresAt = interaction.ExpiresAt,
            ClosedAt = interaction.ClosedAt,
            Response = answered && includeResponse
                ? new InteractionResponseView
                {
                    Decision = interaction.ResponseDecision,
                    ApprovalOptionId = interaction.ResponseApprovalOptionId,
                    OptionIds = interaction.ResponseOptionIds.ToArray(),
                    StepAnswers = interaction.Kind == InteractionKinds.MultiStep ? ReadStepAnswers(interaction) : null,
                    Text = interaction.ResponseText,
                    AnsweredBy = interaction.AnsweredBy ?? LocalUser,
                    AnsweredAt = interaction.AnsweredAt ?? interaction.CreatedAt
                }
                : null,
            DeliveryState = interaction.DeliveryState,
            DeliveryDetail = interaction.DeliveryDetail,
            DeliveryUpdatedAt = interaction.DeliveryUpdatedAt,
            NativeRef = includeNativeRef ? interaction.NativeRef : null
        };
    }

    private static void RequireNoDecision(RespondInteractionCommand command)
    {
        if (command.Decision is not null)
        {
            throw Fail.Validation("decision is not used for this request.", "decision");
        }
    }

    private static void RequireNoOptions(IReadOnlyList<string> optionIds)
    {
        if (optionIds.Count > 0)
        {
            throw Fail.Validation("option_ids is not used for this request.", "option_ids");
        }
    }
}
