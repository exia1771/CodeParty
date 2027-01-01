using System.Text.Json.Serialization;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts.Commands;

/// <summary>One reviewable acceptance statement supplied by a caller; never machine-interpreted.</summary>
public sealed record AcceptanceCriterion
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

/// <summary>A required evidence slot declared when a task is created.</summary>
public sealed record RequiredCheck
{
    [JsonPropertyName("check_id")]
    public required string CheckId { get; init; }

    /// <summary>One of test, build, lint or manual.</summary>
    [JsonPropertyName("evidence_kind")]
    public required string EvidenceKind { get; init; }
}

/// <summary>Evidence linked to one immutable artifact revision.</summary>
public sealed record ArtifactEvidence
{
    [JsonPropertyName("check_id")]
    public required string CheckId { get; init; }

    /// <summary>One of test, build, lint or manual.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>One of passed, failed or unknown.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("revision_digest")]
    public required string RevisionDigest { get; init; }

    [JsonPropertyName("command")]
    public string? Command { get; init; }

    [JsonPropertyName("exit_code")]
    public int? ExitCode { get; init; }

    [JsonPropertyName("report_location")]
    public string? ReportLocation { get; init; }

    [JsonPropertyName("public_summary")]
    public string? PublicSummary { get; init; }
}

public sealed record ReviewFinding
{
    [JsonPropertyName("summary")]
    public required string Summary { get; init; }

    [JsonPropertyName("severity")]
    public string? Severity { get; init; }

    [JsonPropertyName("location")]
    public string? Location { get; init; }
}

public sealed record SendMessageCommand
{
    [JsonPropertyName("steer_active_turn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SteerActiveTurn { get; init; }

    [JsonPropertyName("body")]
    public required string Body { get; init; }

    [JsonPropertyName("client_message_id")]
    public required string ClientMessageId { get; init; }

    [JsonPropertyName("mentions")]
    public IReadOnlyList<Guid>? Mentions { get; init; }

    [JsonPropertyName("parent_message_id")]
    public Guid? ParentMessageId { get; init; }

    [JsonPropertyName("task_id")]
    public Guid? TaskId { get; init; }

    /// <summary>Required for an auto-participation member's new message; ignored for manual members.</summary>
    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }

    /// <summary>
    /// Images or files to show with the message (acp-participation §16). At most 4; the body may be
    /// empty when there is at least one. Only accepted when meta.entries.message_attachments is true.
    /// </summary>
    [JsonPropertyName("attachments")]
    public IReadOnlyList<MessageAttachmentInput>? Attachments { get; init; }

    /// <summary>
    /// conversation-branches.md §7: desktop-only @branch references (1–3 non-active branches of this conversation).
    /// Omitted when null so existing idempotency hashes do not change.
    /// </summary>
    [JsonPropertyName("context_branch_ids")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? ContextBranchIds { get; init; }

    /// <summary>Optional compare-and-set: rejected with BRANCH_CONFLICT unless it equals the target branch (branch_id, or the primary branch when omitted).</summary>
    [JsonPropertyName("expected_branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedBranchId { get; init; }

    /// <summary>
    /// branch-sessions.md §4.1 / §4.3: the branch the message goes to. Desktop: the window's branch (omitted = primary);
    /// a harness: only for messages without a source event, and only into a branch where its session is open.
    /// </summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    /// <summary>
    /// Structured @mcp / @skill references (1-16 distinct team extensions); omitted when null so existing
    /// idempotency hashes and legacy servers stay compatible. Never wakes friends.
    /// </summary>
    [JsonPropertyName("extension_mentions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MessageExtensionMentionInput>? ExtensionMentions { get; init; }

    /// <summary>
    /// Desktop-only atomic side-question start (conversation-branches.md §5): creates the side-question branch,
    /// writes this first message, and delivers to the locked friend in one transaction. Omitted on ordinary sends.
    /// </summary>
    [JsonPropertyName("side_question")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StartSideQuestionInput? SideQuestion { get; init; }

    /// <summary>Desktop-only. Create a normal branch with its first message in the send transaction.</summary>
    [JsonPropertyName("start_new_branch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StartNewBranch { get; init; }

    /// <summary>Desktop only. Per-member overrides for the new branch, committed with its first message.</summary>
    [JsonPropertyName("new_branch_models")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RequestRouteModelOverrideCommand>? NewBranchModels { get; init; }
}

/// <summary>
/// One attachment on messages.send. Give exactly one of <see cref="Path"/> (a file under the group's
/// folder: relative to it, a Windows path, or a WSL "/mnt/x/…" path) or <see cref="DataBase64"/>
/// (small files only; the whole command body is capped). Images are recognised by their bytes.
/// </summary>
public sealed record MessageAttachmentInput
{
    /// <summary>"image" or "file"; optional — inferred from the bytes. Saying "image" for a non-image is rejected.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    /// <summary>Shown file name; defaults to the path's file name or "attachment".</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Hint only; images get their real media type from the bytes.</summary>
    [JsonPropertyName("media_type")]
    public string? MediaType { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("data_base64")]
    public string? DataBase64 { get; init; }
}

public sealed record CreateTaskCommand
{
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("acceptance")]
    public required IReadOnlyList<AcceptanceCriterion> Acceptance { get; init; }

    [JsonPropertyName("required_checks")]
    public IReadOnlyList<RequiredCheck>? RequiredChecks { get; init; }

    [JsonPropertyName("parent_task_id")]
    public Guid? ParentTaskId { get; init; }

    [JsonPropertyName("expected_parent_version")]
    public int? ExpectedParentVersion { get; init; }

    [JsonPropertyName("owner_agent_id")]
    public Guid? OwnerAgentId { get; init; }

    [JsonPropertyName("dependencies")]
    public IReadOnlyList<Guid>? Dependencies { get; init; }
}

public sealed record ClaimTaskCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("resource_id")]
    public string? ResourceId { get; init; }
}

public sealed record DelegateTaskCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("target_agent_id")]
    public required Guid TargetAgentId { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("acceptance")]
    public required IReadOnlyList<AcceptanceCriterion> Acceptance { get; init; }

    [JsonPropertyName("context")]
    public string? Context { get; init; }
}

public sealed record StartRunCommand
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }
}

public sealed record FinishRunCommand
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    /// <summary>One of succeeded, failed or interrupted.</summary>
    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("public_summary")]
    public string? PublicSummary { get; init; }
}

public sealed record MarkRunUnknownCommand
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }
}

public sealed record ReleaseResourcesCommand
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("evidence")]
    public required string Evidence { get; init; }
}

public sealed record WaitTaskCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("target_agent_id")]
    public required Guid TargetAgentId { get; init; }

    [JsonPropertyName("question")]
    public required string Question { get; init; }
}

public sealed record AnswerTaskCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("wait_id")]
    public required Guid WaitId { get; init; }

    [JsonPropertyName("answer")]
    public required string Answer { get; init; }
}

public sealed record ProposeHandoffCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("target_agent_id")]
    public required Guid TargetAgentId { get; init; }

    [JsonPropertyName("context")]
    public required string Context { get; init; }
}

public sealed record ResolveHandoffCommand
{
    [JsonPropertyName("handoff_id")]
    public required Guid HandoffId { get; init; }

    [JsonPropertyName("expected_handoff_version")]
    public required int ExpectedHandoffVersion { get; init; }

    [JsonPropertyName("expected_task_version")]
    public required int ExpectedTaskVersion { get; init; }

    /// <summary>accept or reject.</summary>
    [JsonPropertyName("decision")]
    public required string Decision { get; init; }
}

public sealed record SubmitArtifactCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("base_revision")]
    public required string BaseRevision { get; init; }

    [JsonPropertyName("revision_digest")]
    public required string RevisionDigest { get; init; }

    [JsonPropertyName("location")]
    public required string Location { get; init; }

    [JsonPropertyName("repository")]
    public string? Repository { get; init; }

    [JsonPropertyName("evidence")]
    public required IReadOnlyList<ArtifactEvidence> Evidence { get; init; }

    /// <summary>Optional report: what was done and how it was checked; at most 4000 characters.</summary>
    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    /// <summary>Optional unfinished items / known gaps; at most 20, each 1-500 characters.</summary>
    [JsonPropertyName("open_items")]
    public IReadOnlyList<string>? OpenItems { get; init; }
}

public sealed record AdoptResultCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("source_artifact_id")]
    public required Guid SourceArtifactId { get; init; }
}

public sealed record RequestReviewCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("artifact_id")]
    public required Guid ArtifactId { get; init; }

    [JsonPropertyName("reviewer_agent_id")]
    public required Guid ReviewerAgentId { get; init; }
}

public sealed record SubmitReviewCommand
{
    [JsonPropertyName("review_id")]
    public required Guid ReviewId { get; init; }

    [JsonPropertyName("expected_review_version")]
    public required int ExpectedReviewVersion { get; init; }

    [JsonPropertyName("expected_task_version")]
    public required int ExpectedTaskVersion { get; init; }

    /// <summary>approve or request_changes.</summary>
    [JsonPropertyName("verdict")]
    public required string Verdict { get; init; }

    [JsonPropertyName("findings")]
    public IReadOnlyList<ReviewFinding>? Findings { get; init; }

    /// <summary>Required for an auto-participation reviewer; ignored for manual members.</summary>
    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }
}

public sealed record ParticipationReceiptCommand
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("context_version")]
    public required string ContextVersion { get; init; }

    /// <summary>loaded, waiting or blocked.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}

public sealed record CompleteTaskCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("artifact_id")]
    public Guid? ArtifactId { get; init; }

    [JsonPropertyName("acceptance_confirmed")]
    public required bool AcceptanceConfirmed { get; init; }

    [JsonPropertyName("override_reason")]
    public string? OverrideReason { get; init; }
}

public sealed record CancelTaskCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }
}

public sealed record RetryTaskCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }
}

public sealed record AcknowledgeInboxCommand
{
    [JsonPropertyName("through_event_cursor")]
    public required long ThroughEventCursor { get; init; }
}

public sealed record HeartbeatCommand
{
    [JsonPropertyName("activity")]
    public string? Activity { get; init; }
}


public sealed record CreateSpanCommand
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("parent_span_id")]
    public Guid? ParentSpanId { get; init; }

    /// <summary>root or sub_agent.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("external_reference")]
    public string? ExternalReference { get; init; }
}
