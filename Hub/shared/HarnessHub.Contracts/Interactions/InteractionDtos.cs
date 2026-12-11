using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Interactions;

/// <summary>Conversation card kinds; task_acceptance is explicitly advertised through meta.</summary>
public static class InteractionKinds
{
    public const string Text = "text";
    public const string SingleChoice = "single_choice";
    public const string MultiChoice = "multi_choice";
    public const string OrderedMultiChoice = "ordered_multi_choice";
    public const string MultiStep = "multi_step";
    public const string Confirm = "confirm";
    public const string ToolApproval = "tool_approval";
    public const string TaskAcceptance = "task_acceptance";
}

/// <summary>Pins the current task and immutable artifact for a local user's acceptance.</summary>
public sealed record TaskAcceptanceRequest
{
    [JsonPropertyName("expected_task_version")]
    public required int ExpectedTaskVersion { get; init; }
    [JsonPropertyName("artifact_id")]
    public required Guid ArtifactId { get; init; }
}

/// <summary>Authoritative acceptance context, captured by the service rather than supplied as display text.</summary>
public sealed record TaskAcceptanceView
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }
    [JsonPropertyName("task_version")]
    public required int TaskVersion { get; init; }
    [JsonPropertyName("artifact_id")]
    public required Guid ArtifactId { get; init; }
    [JsonPropertyName("revision_digest")]
    public required string RevisionDigest { get; init; }
    [JsonPropertyName("task_title")]
    public required string TaskTitle { get; init; }
    [JsonPropertyName("acceptance")]
    public required IReadOnlyList<string> Acceptance { get; init; }
}

/// <summary>Request lifecycle. A closed request carries a <see cref="InteractionCloseReasons"/> value.</summary>
public static class InteractionStates
{
    public const string Pending = "pending";
    public const string Answered = "answered";
    public const string Closed = "closed";
}

public static class InteractionCloseReasons
{
    public const string SessionChanged = "session_changed";
    public const string ReceiverUnavailable = "receiver_unavailable";
    public const string Expired = "expired";
    public const string Withdrawn = "withdrawn";
    public const string Superseded = "superseded";
    public const string TaskClosed = "task_closed";
    public const string RunEnded = "run_ended";
    public const string RequesterLeft = "requester_left";
}

/// <summary>A native receiver control-channel request, fenced independently of model action outputs.</summary>
public sealed record InteractionReceiverContext
{
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    [JsonPropertyName("session_generation")]
    public required long SessionGeneration { get; init; }

    [JsonPropertyName("session_request_id")]
    public Guid? SessionRequestId { get; init; }

    /// <summary>Opaque native session identity; shown only to the local user and requesting connector.</summary>
    [JsonPropertyName("native_session_ref")]
    public required string NativeSessionRef { get; init; }

    /// <summary>branch-sessions.md §8: the branch session the generation belongs to; omitted = the route's base session.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }
}

/// <summary>One receiver processing attempt for one delivered Hub source event.</summary>
public sealed record InteractionOperationContext
{
    [JsonPropertyName("operation_id")]
    public required Guid OperationId { get; init; }

    [JsonPropertyName("source_event_id")]
    public required Guid SourceEventId { get; init; }
}

public sealed record InteractionOperationView
{
    [JsonPropertyName("operation_id")]
    public required Guid OperationId { get; init; }

    [JsonPropertyName("source_event_id")]
    public required Guid SourceEventId { get; init; }

    /// <summary>pending / active / not_granted / completed / cancelled / failed / revoked / expired / unavailable.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    /// <summary>Native requests authorized, not tools successfully executed.</summary>
    [JsonPropertyName("approved_steps")]
    public required int ApprovedSteps { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record UseInteractionApprovalCommand
{
    [JsonPropertyName("interaction_id")]
    public required Guid InteractionId { get; init; }
    [JsonPropertyName("receiver_context")]
    public required InteractionReceiverContext ReceiverContext { get; init; }
    [JsonPropertyName("operation_context")]
    public required InteractionOperationContext OperationContext { get; init; }
    /// <summary>The actual reviewed native command request, with its distinct fingerprint.</summary>
    [JsonPropertyName("action")]
    public required InteractionAction Action { get; init; }
}

public sealed record FinishInteractionApprovalCommand
{
    [JsonPropertyName("interaction_id")]
    public required Guid InteractionId { get; init; }
    [JsonPropertyName("receiver_context")]
    public required InteractionReceiverContext ReceiverContext { get; init; }
    [JsonPropertyName("operation_context")]
    public required InteractionOperationContext OperationContext { get; init; }
    /// <summary>completed / cancelled / failed.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }
}

/// <summary>Desktop-only: stop authorizing subsequent native requests, without claiming to undo prior tools.</summary>
public sealed record RevokeInteractionApprovalCommand
{
    [JsonPropertyName("interaction_id")]
    public required Guid InteractionId { get; init; }
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }
}

/// <summary>An explicit operation or native-session choice, never a global or persistent rule.</summary>
public sealed record InteractionApprovalOption
{
    [JsonPropertyName("option_id")]
    public required string OptionId { get; init; }

    [JsonPropertyName("label")]
    public required string Label { get; init; }

    /// <summary>User-readable target, authorization lifetime and expiry/reset semantics.</summary>
    [JsonPropertyName("description")]
    public required string Description { get; init; }

    /// <summary>native_session or operation when the corresponding capability is advertised. Once remains implicit.</summary>
    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    /// <summary>Pins the original native choice and its scope, not its display text.</summary>
    [JsonPropertyName("fingerprint")]
    public required string Fingerprint { get; init; }

    /// <summary>Optional structured key describing fixed approval option scope text.</summary>
    [JsonPropertyName("description_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DescriptionKey { get; init; }

    /// <summary>Optional unlocalized detail fragment paired with description_key (e.g. command prefix).</summary>
    [JsonPropertyName("description_detail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DescriptionDetail { get; init; }
}

/// <summary>What the requesting connector reported after an answer; separate from the answer itself.</summary>
public static class InteractionDeliveryStates
{
    public const string PendingDelivery = "pending_delivery";
    public const string Received = "received";
    public const string Applied = "applied";
    public const string Failed = "failed";
    public const string Unsupported = "unsupported";
    public const string Unknown = "unknown";
}

public static class InteractionDecisions
{
    /// <summary>Tool approval: once unless an explicitly offered ApprovalOptionId is also selected.</summary>
    public const string Approve = "approve";

    /// <summary>Tool approval: do not allow it.</summary>
    public const string Reject = "reject";

    /// <summary>Plan confirmation: go ahead.</summary>
    public const string Confirm = "confirm";

    /// <summary>Plan confirmation: do not go ahead.</summary>
    public const string Decline = "decline";
}

public sealed record InteractionOption
{
    /// <summary>Stable id chosen by the Harness; visible ASCII, at most 64 characters.</summary>
    [JsonPropertyName("option_id")]
    public required string OptionId { get; init; }

    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

/// <summary>The one concrete action a tool approval covers; the fingerprint pins it.</summary>
public sealed record InteractionAction
{
    /// <summary>Tool or command name as the Harness knows it.</summary>
    [JsonPropertyName("tool")]
    public required string Tool { get; init; }

    /// <summary>Plain-language description of what will happen.</summary>
    [JsonPropertyName("summary")]
    public required string Summary { get; init; }

    /// <summary>What it can affect (paths, network, accounts); null means the Harness did not say.</summary>
    [JsonPropertyName("scope")]
    public string? Scope { get; init; }

    /// <summary>Safe summary of the arguments; never secrets.</summary>
    [JsonPropertyName("parameters_summary")]
    public string? ParametersSummary { get; init; }

    /// <summary>Opaque fingerprint of the exact native request; visible ASCII, at most 128 characters.</summary>
    [JsonPropertyName("fingerprint")]
    public required string Fingerprint { get; init; }

    /// <summary>Unlocalized Harness name used when rendering localized tool-approval card titles.</summary>
    [JsonPropertyName("title_harness")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TitleHarness { get; init; }

    /// <summary>Structured key for system-generated approval action summaries.</summary>
    [JsonPropertyName("summary_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SummaryKey { get; init; }

    /// <summary>Structured system metadata explaining native approval reasons for cross-end display.</summary>
    [JsonPropertyName("approval_body")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InteractionApprovalBodyMetadata? ApprovalBody { get; init; }
}

/// <summary>Structured system reasons displayed in tool-approval card bodies across locales.</summary>
public sealed record InteractionApprovalBodyMetadata
{
    [JsonPropertyName("is_background_subagent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsBackgroundSubagent { get; init; }

    [JsonPropertyName("force_prompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ForcePrompt { get; init; }

    [JsonPropertyName("missing_description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MissingDescription { get; init; }

    [JsonPropertyName("approval_mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApprovalMode { get; init; }

    [JsonPropertyName("harness_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HarnessName { get; init; }
}

public sealed record CreateInteractionCommand
{
    /// <summary>Optional native receiver display attribution only. Never grants or extends approval scope.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ActivitySourceEventId { get; init; }

    /// <summary>Ordered questions for a multi_step card.</summary>
    [JsonPropertyName("steps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InteractionStep>? Steps { get; init; }

    /// <summary>Omitted retains plain text; markdown uses the client's existing safe rich-text renderer.</summary>
    [JsonPropertyName("body_format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BodyFormat { get; init; }

    /// <summary>Only task_acceptance; TaskId is supplied at the top level.</summary>
    [JsonPropertyName("acceptance")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskAcceptanceRequest? Acceptance { get; init; }

    [JsonPropertyName("operation_context")]
    public InteractionOperationContext? OperationContext { get; init; }
    [JsonPropertyName("receiver_context")]
    public InteractionReceiverContext? ReceiverContext { get; init; }

    /// <summary>tool_approval only; explicit approval scopes, at most four.</summary>
    [JsonPropertyName("approval_options")]
    public IReadOnlyList<InteractionApprovalOption>? ApprovalOptions { get; init; }
    /// <summary>One of <see cref="InteractionKinds"/>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary>The Harness-authored content; plain text unless BodyFormat explicitly selects markdown.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; init; }

    /// <summary>Required for single_choice and multi_choice (2–20 options); not allowed otherwise.</summary>
    [JsonPropertyName("options")]
    public IReadOnlyList<InteractionOption>? Options { get; init; }

    /// <summary>multi_choice only; defaults to 1.</summary>
    [JsonPropertyName("min_selections")]
    public int? MinSelections { get; init; }

    /// <summary>multi_choice only; defaults to the option count.</summary>
    [JsonPropertyName("max_selections")]
    public int? MaxSelections { get; init; }

    /// <summary>Whether a free-text note may accompany a choice, confirmation or approval.</summary>
    [JsonPropertyName("allow_text")]
    public bool? AllowText { get; init; }

    /// <summary>Required for tool_approval; not allowed otherwise.</summary>
    [JsonPropertyName("action")]
    public InteractionAction? Action { get; init; }

    /// <summary>Opaque reference to the native question / permission request; returned only to the requesting connector.</summary>
    [JsonPropertyName("native_ref")]
    public required string NativeRef { get; init; }

    [JsonPropertyName("task_id")]
    public Guid? TaskId { get; init; }

    /// <summary>tool_approval may name the requester's own active run.</summary>
    [JsonPropertyName("run_id")]
    public Guid? RunId { get; init; }

    /// <summary>60 seconds to 7 days.</summary>
    [JsonPropertyName("expires_in_seconds")]
    public required int ExpiresInSeconds { get; init; }

    /// <summary>A pending request of the same connector that this one replaces.</summary>
    [JsonPropertyName("supersedes_interaction_id")]
    public Guid? SupersedesInteractionId { get; init; }

    /// <summary>Required for an auto-participation member, as for messages.</summary>
    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }
}

/// <summary>Desktop-only: the local user's typed answer.</summary>
public sealed record RespondInteractionCommand
{
    [JsonPropertyName("step_answers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InteractionStepAnswer>? StepAnswers { get; init; }

    /// <summary>Only with approve; null retains the v1 one-time meaning.</summary>
    [JsonPropertyName("approval_option_id")]
    public string? ApprovalOptionId { get; init; }
    [JsonPropertyName("interaction_id")]
    public required Guid InteractionId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    /// <summary>approve / reject for tool_approval or task_acceptance, confirm / decline for confirm. A task acceptance is never a native grant.</summary>
    [JsonPropertyName("decision")]
    public string? Decision { get; init; }

    /// <summary>Preserves the selection sequence for ordered_multi_choice.</summary>
    [JsonPropertyName("option_ids")]
    public IReadOnlyList<string>? OptionIds { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }
}

public sealed record WithdrawInteractionCommand
{
    [JsonPropertyName("receiver_context")]
    public InteractionReceiverContext? ReceiverContext { get; init; }
    [JsonPropertyName("interaction_id")]
    public required Guid InteractionId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public sealed record ReportInteractionDeliveryCommand
{
    [JsonPropertyName("receiver_context")]
    public InteractionReceiverContext? ReceiverContext { get; init; }
    [JsonPropertyName("interaction_id")]
    public required Guid InteractionId { get; init; }

    /// <summary>received, applied, failed, unsupported or unknown.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}

public sealed record InteractionResponseView
{
    [JsonPropertyName("step_answers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InteractionStepAnswer>? StepAnswers { get; init; }

    [JsonPropertyName("approval_option_id")]
    public string? ApprovalOptionId { get; init; }
    [JsonPropertyName("decision")]
    public string? Decision { get; init; }

    [JsonPropertyName("option_ids")]
    public required IReadOnlyList<string> OptionIds { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    /// <summary>Who answered; v1 always "local_user".</summary>
    [JsonPropertyName("answered_by")]
    public required string AnsweredBy { get; init; }

    [JsonPropertyName("answered_at")]
    public required DateTimeOffset AnsweredAt { get; init; }
}

public sealed record InteractionView
{
    [JsonPropertyName("steps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InteractionStep>? Steps { get; init; }

    [JsonPropertyName("body_format")]
    public string BodyFormat { get; init; } = "plain";

    [JsonPropertyName("acceptance")]
    public TaskAcceptanceView? Acceptance { get; init; }

    [JsonPropertyName("operation")]
    public InteractionOperationView? Operation { get; init; }
    /// <summary>Approval scopes as offered when the card was created; empty for v1 cards.</summary>
    [JsonPropertyName("approval_options")]
    public IReadOnlyList<InteractionApprovalOption> ApprovalOptions { get; init; } = [];

    /// <summary>Only for the local user and requesting connector.</summary>
    [JsonPropertyName("receiver_context")]
    public InteractionReceiverContext? ReceiverContext { get; init; }

    /// <summary>current / ended / unavailable for a bound native session; null for legacy cards. This is not a grant receipt.</summary>
    [JsonPropertyName("approval_session_state")]
    public string? ApprovalSessionState { get; init; }
    [JsonPropertyName("interaction_id")]
    public required Guid InteractionId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    /// <summary>The chat message that places this card in the group timeline.</summary>
    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    [JsonPropertyName("requester_agent_id")]
    public required Guid RequesterAgentId { get; init; }

    [JsonPropertyName("requester_connector_id")]
    public required Guid RequesterConnectorId { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("options")]
    public required IReadOnlyList<InteractionOption> Options { get; init; }

    [JsonPropertyName("min_selections")]
    public int? MinSelections { get; init; }

    [JsonPropertyName("max_selections")]
    public int? MaxSelections { get; init; }

    [JsonPropertyName("allow_text")]
    public required bool AllowText { get; init; }

    [JsonPropertyName("action")]
    public InteractionAction? Action { get; init; }

    [JsonPropertyName("task_id")]
    public Guid? TaskId { get; init; }

    [JsonPropertyName("run_id")]
    public Guid? RunId { get; init; }

    /// <summary>pending, answered or closed; evaluated at read time, so an overdue request reads as closed.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("close_reason")]
    public string? CloseReason { get; init; }

    [JsonPropertyName("close_detail")]
    public string? CloseDetail { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("expires_at")]
    public required DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("closed_at")]
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>Only for the local user and the requesting connector; null for everyone else.</summary>
    [JsonPropertyName("response")]
    public InteractionResponseView? Response { get; init; }

    /// <summary>Set once answered; what the requesting connector last reported.</summary>
    [JsonPropertyName("delivery_state")]
    public string? DeliveryState { get; init; }

    [JsonPropertyName("delivery_detail")]
    public string? DeliveryDetail { get; init; }

    [JsonPropertyName("delivery_updated_at")]
    public DateTimeOffset? DeliveryUpdatedAt { get; init; }

    /// <summary>Only for the requesting connector.</summary>
    [JsonPropertyName("native_ref")]
    public string? NativeRef { get; init; }
}
