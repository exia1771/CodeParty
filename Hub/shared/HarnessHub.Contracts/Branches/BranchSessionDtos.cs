using System.Text.Json.Serialization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts.Branches;

/// <summary>branch-sessions.md §5 / §11: one friend's session in one branch, desktop only.</summary>
public sealed record BranchSessionView
{
    [JsonPropertyName("historical_runtime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverHistoricalRuntime? HistoricalRuntime { get; init; }

    /// <summary>Desktop status derived from the current model settings receipt.</summary>
    public const string ModelUnavailableErrorCode = "model_unavailable";

    [JsonPropertyName("steered_input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverSteeredInput? SteeredInput { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("agent_name")]
    public required string AgentName { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    /// <summary>True for the route's base session (the member row), false for a branch session row.</summary>
    [JsonPropertyName("is_base")]
    public required bool IsBase { get; init; }

    /// <summary>open or closed.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("close_reason")]
    public string? CloseReason { get; init; }

    /// <summary>The session's intent and receipt (pending / ready / failed).</summary>
    [JsonPropertyName("workspace")]
    public required ReceiverWorkspaceView Workspace { get; init; }

    /// <summary>A desktop window currently shows this branch.</summary>
    [JsonPropertyName("foreground")]
    public required bool Foreground { get; init; }

    /// <summary>When the session will be closed if it stays idle in the background; null while foreground, busy or closed.</summary>
    [JsonPropertyName("idle_deadline_at")]
    public DateTimeOffset? IdleDeadlineAt { get; init; }

    /// <summary>The selected connector; together with receiver_instance_id and workspace.generation fences controls.</summary>
    [JsonPropertyName("connector_id")]
    public Guid? ConnectorId { get; init; }

    /// <summary>Null when there is no live report of the current session generation.</summary>
    [JsonPropertyName("receiver_instance_id")]
    public Guid? ReceiverInstanceId { get; init; }

    [JsonPropertyName("session")]
    public string? Session { get; init; }

    /// <summary>Null means unknown, including a missing branch in the latest aggregate report.</summary>
    [JsonPropertyName("activity")]
    public string? Activity { get; init; }

    [JsonPropertyName("activity_since")]
    public DateTimeOffset? ActivitySince { get; init; }

    [JsonPropertyName("queue")]
    public ReceiverQueueCounts? Queue { get; init; }

    [JsonPropertyName("active_turn")]
    public ReceiverActiveTurn? ActiveTurn { get; init; }

    [JsonPropertyName("waiting_interaction_ids")]
    public IReadOnlyList<Guid>? WaitingInteractionIds { get; init; }

    [JsonPropertyName("reported_at")]
    public DateTimeOffset? ReportedAt { get; init; }

    /// <summary>The latest outcome reported by this session's current receiver and generation.</summary>
    [JsonPropertyName("last_outcome")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverOutcome? LastOutcome { get; init; }

    /// <summary>A current receiver error or a desktop status derived from a model settings receipt.</summary>
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverError? Error { get; init; }

    /// <summary>Desktop-only metrics of this session; unknown, closed or expired sessions never inherit the base session's metrics.</summary>
    [JsonPropertyName("runtime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverRuntime? Runtime { get; init; }

    [JsonPropertyName("turn_stop")]
    public ReceiverTurnStopView? TurnStop { get; init; }
}

public sealed record BranchSessionListView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    /// <summary>False when the receivers of some friends cannot run several branches (they stay on their base branch).</summary>
    [JsonPropertyName("unsupported_membership_ids")]
    public required IReadOnlyList<Guid> UnsupportedMembershipIds { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<BranchSessionView> Items { get; init; }
}

public sealed record BranchSessionSweepResult
{
    [JsonPropertyName("closed_sessions")]
    public required int ClosedSessions { get; init; }

    [JsonPropertyName("expired_interactions")]
    public required int ExpiredInteractions { get; init; }
}

public static class BranchSessionLimits
{
    /// <summary>§6.4: pending approvals / questions in a background branch session expire after this long.</summary>
    public static readonly TimeSpan BackgroundInteractionTimeout = TimeSpan.FromMinutes(10);
    public const int DefaultIdleCloseMinutes = 30;
    public const int MinIdleCloseMinutes = 5;
    public const int MaxIdleCloseMinutes = 30;
    public const int MaxForegroundBranches = 200;
}
