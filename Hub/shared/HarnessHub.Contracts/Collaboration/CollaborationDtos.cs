using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Collaboration;

/// <summary>Group policy: whether a claim needs an approved execution approval. See docs/contracts/free-collaboration.md.</summary>
public static class ExecutionApprovalPolicies
{
    public const string NotRequired = "not_required";
    public const string Required = "required";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { NotRequired, Required };
}

/// <summary>Group policy: what a completion needs from reviews.</summary>
public static class ReviewPolicies
{
    /// <summary>Any approved review (self-review included), or the local user's acceptance.</summary>
    public const string Flexible = "flexible";

    /// <summary>An approved review by someone other than the artifact author.</summary>
    public const string Independent = "independent";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { Flexible, Independent };
}

public static class ProposalStates
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string Withdrawn = "withdrawn";
}

public static class ProposalDecisions
{
    public const string Confirm = "confirm";
    public const string Decline = "decline";
}

public static class ExecutionApprovalStates
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";

    /// <summary>The task ended while the request was still pending.</summary>
    public const string Closed = "closed";
}

public static class ExecutionApprovalSources
{
    /// <summary>The executor asked for it; the local user decided on a card.</summary>
    public const string Request = "request";

    /// <summary>Granted together with a proposal confirmation for its suggested executor.</summary>
    public const string Proposal = "proposal";
}

public static class ExecutionApprovalDecisions
{
    public const string Approve = "approve";
    public const string Reject = "reject";
}

/// <summary>Completion basis recorded on task.completed.</summary>
public static class CompletionBasis
{
    public const string Review = "review";
    public const string SelfReview = "self_review";
    public const string UserAcceptance = "user_acceptance";
    public const string Override = "override";
}

public sealed record CreateProposalCommand
{
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("acceptance")]
    public IReadOnlyList<string>? Acceptance { get; init; }

    /// <summary>Who would do it; may be the proposer. Must qualify as a task owner.</summary>
    [JsonPropertyName("suggested_executor_agent_id")]
    public Guid? SuggestedExecutorAgentId { get; init; }

    /// <summary>Required for an auto-participation member; ignored for manual members.</summary>
    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }
}

/// <summary>Replaces the whole proposal content; the revision and version both advance.</summary>
public sealed record ReviseProposalCommand
{
    [JsonPropertyName("proposal_id")]
    public required Guid ProposalId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("acceptance")]
    public IReadOnlyList<string>? Acceptance { get; init; }

    [JsonPropertyName("suggested_executor_agent_id")]
    public Guid? SuggestedExecutorAgentId { get; init; }

    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }
}

public sealed record WithdrawProposalCommand
{
    [JsonPropertyName("proposal_id")]
    public required Guid ProposalId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>Desktop-only. expected_version pins the revision the user actually saw.</summary>
public sealed record DecideProposalCommand
{
    /// <summary>Nonempty immutable task directory opts into an isolated task conversation.</summary>
    [JsonPropertyName("workspace_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspacePath { get; init; }

    [JsonPropertyName("proposal_id")]
    public required Guid ProposalId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    /// <summary>confirm or decline.</summary>
    [JsonPropertyName("decision")]
    public required string Decision { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    /// <summary>
    /// Only in a group whose execution_approval is required: also approve the suggested executor
    /// for the new task, so the same consent is not asked twice.
    /// </summary>
    [JsonPropertyName("approve_execution")]
    public bool ApproveExecution { get; init; }
}

public sealed record ProposalView
{
    [JsonPropertyName("conversation_project_id")]
    public Guid? ConversationProjectId { get; init; }

    [JsonPropertyName("proposal_id")]
    public required Guid ProposalId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    [JsonPropertyName("proposer_agent_id")]
    public required Guid ProposerAgentId { get; init; }

    [JsonPropertyName("proposer_name")]
    public string? ProposerName { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("acceptance")]
    public required IReadOnlyList<string> Acceptance { get; init; }

    [JsonPropertyName("suggested_executor_agent_id")]
    public Guid? SuggestedExecutorAgentId { get; init; }

    [JsonPropertyName("suggested_executor_name")]
    public string? SuggestedExecutorName { get; init; }

    /// <summary>pending, confirmed, declined or withdrawn.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    /// <summary>Content revision, starting at 1.</summary>
    [JsonPropertyName("revision")]
    public required int Revision { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    /// <summary>The task created on confirmation.</summary>
    [JsonPropertyName("task_id")]
    public Guid? TaskId { get; init; }

    /// <summary>The execution approval granted together with the confirmation, if any.</summary>
    [JsonPropertyName("execution_approval_id")]
    public Guid? ExecutionApprovalId { get; init; }

    /// <summary>The user's note on confirm / decline, or the proposer's withdraw reason.</summary>
    [JsonPropertyName("decision_note")]
    public string? DecisionNote { get; init; }

    [JsonPropertyName("decided_at")]
    public DateTimeOffset? DecidedAt { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>The executor asks for itself; an approved or pending request is returned as is.</summary>
public sealed record RequestExecutionCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }
}

public sealed record WithdrawExecutionRequestCommand
{
    [JsonPropertyName("approval_id")]
    public required Guid ApprovalId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>Desktop-only.</summary>
public sealed record DecideExecutionCommand
{
    [JsonPropertyName("approval_id")]
    public required Guid ApprovalId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    /// <summary>approve or reject.</summary>
    [JsonPropertyName("decision")]
    public required string Decision { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }
}

public sealed record ExecutionApprovalView
{
    [JsonPropertyName("approval_id")]
    public required Guid ApprovalId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("task_title")]
    public string? TaskTitle { get; init; }

    [JsonPropertyName("executor_agent_id")]
    public required Guid ExecutorAgentId { get; init; }

    [JsonPropertyName("executor_name")]
    public string? ExecutorName { get; init; }

    /// <summary>Null when granted together with a proposal confirmation.</summary>
    [JsonPropertyName("requested_by_agent_id")]
    public Guid? RequestedByAgentId { get; init; }

    /// <summary>The card message for a request; null for a proposal-sourced approval.</summary>
    [JsonPropertyName("message_id")]
    public Guid? MessageId { get; init; }

    /// <summary>request or proposal.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    /// <summary>pending, approved, rejected, withdrawn or closed.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    /// <summary>The executor's note when asking.</summary>
    [JsonPropertyName("note")]
    public string? Note { get; init; }

    [JsonPropertyName("decision_note")]
    public string? DecisionNote { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("decided_at")]
    public DateTimeOffset? DecidedAt { get; init; }
}
