using System.Text.Json.Serialization;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Effective receiver capability keys; optional additions are gated by meta entries.</summary>
public static class ReceiverCapabilityKeys
{
    public const string WorkspaceSessions = "workspace_sessions";
    public const string SessionPermissionModes = "session_permission_modes";
    public const string LivePermissionModes = "live_permission_modes";
    public const string WorkspaceResources = "workspace_resources";
    public const string MemorySettings = "memory_settings";
    public const string TaskConversations = "task_conversations";
    public const string TurnControls = "turn_controls";
    /// <summary>Per-branch native sessions, honest resume receipts and @branch context (conversation-branches.md §5).</summary>
    public const string ConversationBranches = "conversation_branches";
    /// <summary>Several branches of one conversation each run their own native session concurrently (branch-sessions.md §2).</summary>
    public const string BranchSessions = "branch_sessions";
    public const string Chat = "chat";
    public const string HubPublish = "hub_publish";
    public const string Resume = "resume";
    public const string Load = "load";
    public const string Close = "close";
    public const string Cancel = "cancel";
    public const string MultiSession = "multi_session";
    public const string NativePermission = "native_permission";
    public const string StructuredQuestion = "structured_question";
    public const string RichContent = "rich_content";
}

public static class ReceiverCapabilityStates
{
    public const string Supported = "supported";
    public const string Limited = "limited";
    public const string Unsupported = "unsupported";

    /// <summary>Also the meaning of a key that is missing from the report.</summary>
    public const string Unverified = "unverified";
}

public static class ReceiverCapabilityReasons
{
    public const string NotDeclared = "not_declared";
    public const string VersionUnsupported = "version_unsupported";
    public const string NotImplemented = "not_implemented";
    public const string PolicyDisabled = "policy_disabled";
    public const string FailedCheck = "failed_check";
    public const string Untested = "untested";
}

/// <summary>State of the native session behind one route.</summary>
public static class ReceiverSessionStates
{
    public const string None = "none";
    public const string Starting = "starting";
    public const string Ready = "ready";
    public const string NeedsAuth = "needs_auth";
    public const string NeedsNewSession = "needs_new_session";
    public const string Failed = "failed";
    public const string Closed = "closed";
}

/// <summary>What a route is doing now. Only <see cref="Responding"/> may be shown as "responding".</summary>
public static class ReceiverActivities
{
    public const string Idle = "idle";
    public const string Queued = "queued";
    public const string Responding = "responding";
    public const string WaitingUser = "waiting_user";
    public const string Blocked = "blocked";
}

public static class ReceiverOutcomes
{
    public const string Replied = "replied";
    public const string NoPublicReply = "no_public_reply";
    public const string Failed = "failed";
    public const string Unknown = "unknown";
    public const string Skipped = "skipped";
}

/// <summary>Fixed receiver-side error codes; reports carry no free text.</summary>
public static class ReceiverErrorCodes
{
    public const string ParticipationStale = "participation_stale";
    public const string HubUnauthenticated = "hub_unauthenticated";
    public const string HubForbidden = "hub_forbidden";
    public const string AgentStartFailed = "agent_start_failed";
    public const string AgentExited = "agent_exited";
    public const string ProtocolViolation = "protocol_violation";
    public const string ProtocolVersionMismatch = "protocol_version_mismatch";
    public const string AuthRequired = "auth_required";
    public const string CapabilityMissing = "capability_missing";
    public const string SessionResumeUnsupported = "session_resume_unsupported";
    public const string PromptTimeout = "prompt_timeout";
    /// <summary>Native startup/control RPC timed out; never a total thinking/execution deadline.</summary>
    public const string NativeRequestTimeout = "native_request_timeout";
    public const string QueueFull = "queue_full";
    public const string ChainLimitReached = "chain_limit_reached";
    public const string PublishUnsupported = "publish_unsupported";
    public const string Internal = "internal";

    /// <summary>
    /// The Harness cannot reach its own model service (network, proxy, rate limit) and is retrying the turn;
    /// reported with activity responding while that turn still runs (acp-participation §4.9).
    /// </summary>
    public const string AgentUpstreamUnavailable = "agent_upstream_unavailable";
}

public static class ReceiverTransports
{
    public const string Stdio = "stdio";
}

/// <summary>Computed at read time from the lease and stop marker.</summary>
public static class ReceiverStatuses
{
    public const string Live = "live";
    public const string Expired = "expired";
    public const string Stopped = "stopped";
}

/// <summary>Idempotency key shapes that are part of the contract (§5, §8.1).</summary>
public static class ReceiverKeys
{
    public const string ReceiverPrefix = "rcv:";
    public const string ActionPrefix = "act:";

    public static string Report(Guid receiverInstanceId, long seq) => $"rcv:{receiverInstanceId:N}:{seq}";

    public static string Renew(Guid receiverInstanceId, long seq) => $"rcv:{receiverInstanceId:N}:{seq}";

    public static string Release(Guid receiverInstanceId) => $"rcv:{receiverInstanceId:N}:release";

    /// <summary>Deterministic action id for a source inbox event.</summary>
    public static string ActionId(Guid eventId) => "e" + eventId.ToString("N");

    /// <summary>Idempotency key and client_message_id for the n-th write of an action (1–50).</summary>
    public static string Output(string actionId, int n) => $"act:{actionId}:{n}";
}

public sealed record ReceiverIdentity
{
    [JsonPropertyName("implementation")]
    public required string Implementation { get; init; }

    [JsonPropertyName("implementation_version")]
    public required string ImplementationVersion { get; init; }

    [JsonPropertyName("profile_id")]
    public string? ProfileId { get; init; }

    [JsonPropertyName("profile_version")]
    public required string ProfileVersion { get; init; }

    [JsonPropertyName("agent_name")]
    public string? AgentName { get; init; }

    /// <summary>Null when unknown; never a guess.</summary>
    [JsonPropertyName("agent_version")]
    public string? AgentVersion { get; init; }

    [JsonPropertyName("transport")]
    public required string Transport { get; init; }

    /// <summary>Negotiated native protocol version; null before initialization.</summary>
    [JsonPropertyName("protocol_version")]
    public string? ProtocolVersion { get; init; }
}

public sealed record ReceiverCapability
{
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>Real counts; a receiver that does not know them reports a failed session instead of zeros.</summary>
public sealed record ReceiverQueueCounts
{
    [JsonPropertyName("queued")]
    public required int Queued { get; init; }

    [JsonPropertyName("in_flight")]
    public required int InFlight { get; init; }

    [JsonPropertyName("waiting_user")]
    public required int WaitingUser { get; init; }

    [JsonPropertyName("failed")]
    public required int Failed { get; init; }

    [JsonPropertyName("unknown")]
    public required int Unknown { get; init; }
}

public sealed record ReceiverOutcome
{
    [JsonPropertyName("event_id")]
    public required Guid EventId { get; init; }

    [JsonPropertyName("action_id")]
    public string? ActionId { get; init; }

    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("at")]
    public required DateTimeOffset At { get; init; }
}

public sealed record ReceiverError
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("at")]
    public required DateTimeOffset At { get; init; }
}

/// <summary>The native adapter accepted this message into a running turn.</summary>
public sealed record ReceiverSteeredInput
{
    [JsonPropertyName("event_id")] public required Guid EventId { get; init; }
    [JsonPropertyName("message_id")] public required Guid MessageId { get; init; }
    [JsonPropertyName("received_at")] public required DateTimeOffset ReceivedAt { get; init; }
}

/// <summary>
/// receivers.report: the current state of one route (project + membership). Sent on visible
/// change only; liveness is renewed separately. Connector and agent come from the principal.
/// </summary>
public sealed record ReceiverReportCommand
{
    [JsonPropertyName("steered_input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverSteeredInput? SteeredInput { get; init; }

    [JsonPropertyName("active_turn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverActiveTurn? ActiveTurn { get; init; }

    /// <summary>Only sent when meta.entries.receiver_workspaces is true.</summary>
    [JsonPropertyName("workspace")]
    public ReceiverWorkspaceReport? Workspace { get; init; }
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("installation_id")]
    public required Guid InstallationId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    [JsonPropertyName("instance_started_at")]
    public required DateTimeOffset InstanceStartedAt { get; init; }

    [JsonPropertyName("seq")]
    public required long Seq { get; init; }

    /// <summary>30–300; the server adds it to its own receive time.</summary>
    [JsonPropertyName("ttl_seconds")]
    public required int TtlSeconds { get; init; }

    [JsonPropertyName("receiver")]
    public required ReceiverIdentity Receiver { get; init; }

    /// <summary>Keyed by <see cref="ReceiverCapabilityKeys"/>; a missing key means unverified.</summary>
    [JsonPropertyName("capabilities")]
    public required IReadOnlyDictionary<string, ReceiverCapability> Capabilities { get; init; }

    [JsonPropertyName("session")]
    public required string Session { get; init; }

    [JsonPropertyName("activity")]
    public required string Activity { get; init; }

    [JsonPropertyName("activity_since")]
    public required DateTimeOffset ActivitySince { get; init; }

    /// <summary>Non-empty exactly when activity is waiting_user; at most 20, all raised by this connector here.</summary>
    [JsonPropertyName("waiting_interaction_ids")]
    public IReadOnlyList<Guid> WaitingInteractionIds { get; init; } = Array.Empty<Guid>();

    [JsonPropertyName("queue")]
    public required ReceiverQueueCounts Queue { get; init; }

    [JsonPropertyName("last_received_event_seq")]
    public long? LastReceivedEventSeq { get; init; }

    [JsonPropertyName("last_handled_event_seq")]
    public long? LastHandledEventSeq { get; init; }

    [JsonPropertyName("last_outcome")]
    public ReceiverOutcome? LastOutcome { get; init; }

    /// <summary>Required when activity is blocked.</summary>
    [JsonPropertyName("error")]
    public ReceiverError? Error { get; init; }

    /// <summary>Chat-level runtime of this route's latest turn (acp-participation §15.1); only when meta entries.receiver_runtime is true.</summary>
    [JsonPropertyName("runtime")]
    public ReceiverRuntime? Runtime { get; init; }

    /// <summary>
    /// branch-sessions.md §7: the route's open sessions in branches other than its base session (the top-level fields).
    /// Only when meta.entries.branch_sessions is true and the receiver declares branch_sessions; null = not reported.
    /// </summary>
    [JsonPropertyName("branch_sessions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReceiverBranchSessionReport>? BranchSessions { get; init; }
}

/// <summary>One branch session's state inside receivers.report (branch-sessions.md §7); same rules as the top-level fields.</summary>
public sealed record ReceiverBranchSessionReport
{
    [JsonPropertyName("steered_input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverSteeredInput? SteeredInput { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("generation")]
    public required long Generation { get; init; }

    [JsonPropertyName("request_id")]
    public Guid? RequestId { get; init; }

    [JsonPropertyName("workspace")]
    public ReceiverWorkspaceReport? Workspace { get; init; }

    [JsonPropertyName("session")]
    public required string Session { get; init; }

    [JsonPropertyName("activity")]
    public required string Activity { get; init; }

    [JsonPropertyName("activity_since")]
    public required DateTimeOffset ActivitySince { get; init; }

    [JsonPropertyName("waiting_interaction_ids")]
    public IReadOnlyList<Guid> WaitingInteractionIds { get; init; } = Array.Empty<Guid>();

    [JsonPropertyName("queue")]
    public required ReceiverQueueCounts Queue { get; init; }

    [JsonPropertyName("active_turn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverActiveTurn? ActiveTurn { get; init; }

    [JsonPropertyName("last_outcome")]
    public ReceiverOutcome? LastOutcome { get; init; }

    [JsonPropertyName("error")]
    public ReceiverError? Error { get; init; }

    [JsonPropertyName("runtime")]
    public ReceiverRuntime? Runtime { get; init; }
}

/// <summary>receivers.renew: extends or takes the connector lease. Writes no event.</summary>
public sealed record ReceiverRenewCommand
{
    [JsonPropertyName("installation_id")]
    public required Guid InstallationId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    [JsonPropertyName("instance_started_at")]
    public required DateTimeOffset InstanceStartedAt { get; init; }

    [JsonPropertyName("seq")]
    public required long Seq { get; init; }

    [JsonPropertyName("ttl_seconds")]
    public required int TtlSeconds { get; init; }
}

/// <summary>receivers.release: ends the lease if this instance still holds it; otherwise a harmless no-op.</summary>
public sealed record ReceiverReleaseCommand
{
    [JsonPropertyName("installation_id")]
    public required Guid InstallationId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }
}

public sealed record ReceiverLeaseResult
{
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    /// <summary>Server time; receivers fence themselves with their own monotonic clock, not this value.</summary>
    [JsonPropertyName("lease_expires_at")]
    public required DateTimeOffset LeaseExpiresAt { get; init; }

    [JsonPropertyName("server_time")]
    public required DateTimeOffset ServerTime { get; init; }
}

public sealed record ReceiverReleaseResult
{
    /// <summary>False when another instance already held the lease or none existed.</summary>
    [JsonPropertyName("released")]
    public required bool Released { get; init; }
}

/// <summary>
/// MemberView.receiver. The desktop admin and the reporting connector see everything; other
/// connectors only see <see cref="Status"/>, <see cref="Session"/> and <see cref="Activity"/>.
/// When status is not live the remaining fields are last-known values, not current state.
/// </summary>
public sealed record ReceiverStatusView
{
    [JsonPropertyName("steered_input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverSteeredInput? SteeredInput { get; init; }

    [JsonPropertyName("active_turn")]
    public ReceiverActiveTurn? ActiveTurn { get; init; }

    [JsonPropertyName("turn_stop")]
    public ReceiverTurnStopView? TurnStop { get; init; }

    [JsonPropertyName("workspace")]
    public ReceiverWorkspaceReport? Workspace { get; init; }
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("installation_id")]
    public Guid? InstallationId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public Guid? ReceiverInstanceId { get; init; }

    [JsonPropertyName("instance_started_at")]
    public DateTimeOffset? InstanceStartedAt { get; init; }

    [JsonPropertyName("reported_at")]
    public DateTimeOffset? ReportedAt { get; init; }

    /// <summary>Lease expiry; re-read members before treating it as lost (§6).</summary>
    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }

    [JsonPropertyName("stopped_at")]
    public DateTimeOffset? StoppedAt { get; init; }

    [JsonPropertyName("receiver")]
    public ReceiverIdentity? Receiver { get; init; }

    [JsonPropertyName("capabilities")]
    public IReadOnlyDictionary<string, ReceiverCapability>? Capabilities { get; init; }

    [JsonPropertyName("session")]
    public required string Session { get; init; }

    [JsonPropertyName("activity")]
    public required string Activity { get; init; }

    [JsonPropertyName("activity_since")]
    public DateTimeOffset? ActivitySince { get; init; }

    [JsonPropertyName("waiting_interaction_ids")]
    public IReadOnlyList<Guid>? WaitingInteractionIds { get; init; }

    [JsonPropertyName("queue")]
    public ReceiverQueueCounts? Queue { get; init; }

    [JsonPropertyName("last_received_event_seq")]
    public long? LastReceivedEventSeq { get; init; }

    [JsonPropertyName("last_handled_event_seq")]
    public long? LastHandledEventSeq { get; init; }

    [JsonPropertyName("last_outcome")]
    public ReceiverOutcome? LastOutcome { get; init; }

    [JsonPropertyName("error")]
    public ReceiverError? Error { get; init; }

    /// <summary>The route's latest accepted runtime (§15.1); null when the receiver never sent one.</summary>
    [JsonPropertyName("runtime")]
    public ReceiverRuntime? Runtime { get; init; }
}

public sealed record ActionOutputView
{
    [JsonPropertyName("idempotency_key")]
    public required string IdempotencyKey { get; init; }

    [JsonPropertyName("operation")]
    public required string Operation { get; init; }

    /// <summary>message, interaction, proposal, execution_approval, task, task_wait, artifact, review or handoff.</summary>
    [JsonPropertyName("entity_kind")]
    public required string EntityKind { get; init; }

    [JsonPropertyName("entity_id")]
    public required Guid EntityId { get; init; }

    /// <summary>False for withdrawals.</summary>
    [JsonPropertyName("counts_as_reply")]
    public required bool CountsAsReply { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>The caller connector's own recorded writes for one action in one project, ordered by n.</summary>
public sealed record ActionOutputsView
{
    [JsonPropertyName("action_id")]
    public required string ActionId { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<ActionOutputView> Items { get; init; }
}

/// <summary>
/// What a receiver says about the model behind a route, as display data (acp-participation §15.1).
/// It creates no Task or Run and never enters 委托 usage totals; unknown is not zero.
/// </summary>
public sealed record ReceiverRuntime
{
    [JsonPropertyName("model")]
    public RuntimeModel? Model { get; init; }

    [JsonPropertyName("reasoning")]
    public RuntimeReasoning? Reasoning { get; init; }

    /// <summary>Latest context occupancy; never summed. Carries the optional Phase 2 breakdown.</summary>
    [JsonPropertyName("context")]
    public ReceiverRuntimeContext? Context { get; init; }

    [JsonPropertyName("usage")]
    public ReceiverRuntimeUsage? Usage { get; init; }

    /// <summary>
    /// Token counts of the whole native session behind this route (receiver-runtime-metrics §4.1, Phase 1).
    /// Never added to <see cref="Usage"/> and never part of a usage total. Older receivers do not send it and
    /// older hubs reject it, so it is gated by meta entries.receiver_session_usage.
    /// </summary>
    [JsonPropertyName("session_usage")]
    public ReceiverRuntimeUsage? SessionUsage { get; init; }

    /// <summary>Receiver-configured price estimates; display only, gated by receiver_cost_estimates.</summary>
    [JsonPropertyName("cost_estimates")]
    public ReceiverCostEstimates? CostEstimates { get; init; }

    /// <summary>
    /// Tool activity of the latest turn (receiver-runtime-metrics §4.2 D, Phase 2): counts, coarse kinds and
    /// timings only — never a tool name, an argument, a command line or a result. Gated by meta
    /// entries.receiver_runtime_v2. absent = not observed; null counts mean the native side does not say.
    /// </summary>
    [JsonPropertyName("tools")]
    public ReceiverTools? Tools { get; init; }

    /// <summary>Wall-clock response time of the latest turn (not thinking time); null before the first turn.</summary>
    [JsonPropertyName("turn")]
    public ReceiverTurn? Turn { get; init; }

    /// <summary>
    /// Latest output-throughput sample (receiver-output-throughput.md), including negotiated
    /// turn_elapsed checkpoints and single-call decode samples. Display data only:
    /// the client derives tokens/s from the same sample's tokens and elapsed time; it is never added
    /// to <see cref="Usage"/> or cost totals. Gated by meta entries.receiver_output_throughput.
    /// </summary>
    [JsonPropertyName("output_throughput")]
    public ReceiverOutputThroughput? OutputThroughput { get; init; }

    /// <summary>When the receiver observed these values; an older value than the stored one is dropped.</summary>
    [JsonPropertyName("observed_at")]
    public required DateTimeOffset ObservedAt { get; init; }
}

/// <summary>
/// One output-throughput sample (receiver-output-throughput.md): the same sample's output
/// tokens and elapsed time, how the time was measured, the statistical scope and the token basis.
/// A receiver sends this only for a sample it actually observed; no character, chunk or
/// tool-subtraction estimates are allowed. The client derives tokens/s; the Hub stores the sample
/// as reported and never turns the derived float into a reported counter.
/// </summary>
public sealed record ReceiverOutputThroughput
{
    /// <summary>
    /// Opaque per-sample correlation id (1–64 characters, <c>[A-Za-z0-9._:-]</c>). It only proves the
    /// tokens and elapsed time belong to one sample; it carries no native path, prompt or message text.
    /// </summary>
    [JsonPropertyName("sample_id")]
    public required string SampleId { get; init; }

    /// <summary>How the elapsed time was measured; see <see cref="ReceiverTimingBases"/>.</summary>
    [JsonPropertyName("timing_basis")]
    public required string TimingBasis { get; init; }

    /// <summary>What the sample covers; see <see cref="ReceiverThroughputScopes"/>.</summary>
    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    /// <summary>Which output tokens the numerator covers; see <see cref="ReceiverTokenBases"/>.</summary>
    [JsonPropertyName("token_basis")]
    public required string TokenBasis { get; init; }

    /// <summary>Output tokens of this sample; quality and source travel with the value.</summary>
    [JsonPropertyName("output_tokens")]
    public required CounterValue OutputTokens { get; init; }

    /// <summary>Elapsed milliseconds of the same sample; a present value must be positive.</summary>
    [JsonPropertyName("elapsed_ms")]
    public required CounterValue ElapsedMs { get; init; }
}

/// <summary>
/// How a throughput sample's elapsed time was measured (receiver-output-throughput.md §2).
/// turn_wall and turn_elapsed may contain tools, approvals and network waits; api_elapsed may contain first-token
/// waiting, retries and request overhead; only decode claims pure generation time.
/// </summary>
public static class ReceiverTimingBases
{
    public const string TurnWall = "turn_wall";
    /// <summary>Turn start through the latest observed token snapshot, independent of tool completion.</summary>
    public const string TurnElapsed = "turn_elapsed";
    public const string ApiElapsed = "api_elapsed";
    public const string Decode = "decode";
}

/// <summary>The statistical scope of one throughput sample; never add scopes together.</summary>
public static class ReceiverThroughputScopes
{
    public const string Turn = "turn";
    public const string Session = "session";
    /// <summary>One model call (one step) only; currently paired with decode timing.</summary>
    public const string Call = "call";
}

/// <summary>
/// Which output tokens a throughput sample counts. Receivers must not splice different bases into
/// one value; when the native side cannot say, use <see cref="Unknown"/> with no token value.
/// </summary>
public static class ReceiverTokenBases
{
    public const string VisibleOutput = "visible_output";
    public const string OutputWithReasoning = "output_with_reasoning";
    public const string MainLoopOutput = "main_loop_output";
    public const string ModelOutputTotal = "model_output_total";
    public const string Unknown = "unknown";
}

/// <summary>
/// Token counts for one scope: the latest turn in <see cref="ReceiverRuntime.Usage"/>, the whole native
/// session in <see cref="ReceiverRuntime.SessionUsage"/>. coverage is self, or unsupported when the native
/// side reports none. Cached input is a subset of input; the two scopes are never added together.
/// </summary>
public sealed record ReceiverRuntimeUsage
{
    /// <summary>self or unsupported.</summary>
    [JsonPropertyName("coverage")]
    public required string Coverage { get; init; }

    [JsonPropertyName("input_tokens")]
    public required CounterValue InputTokens { get; init; }

    [JsonPropertyName("output_tokens")]
    public required CounterValue OutputTokens { get; init; }

    [JsonPropertyName("cached_input_tokens")]
    public required CounterValue CachedInputTokens { get; init; }

    [JsonPropertyName("reasoning_output_tokens")]
    public required CounterValue ReasoningOutputTokens { get; init; }

    /// <summary>Disjoint from cached reads, both subsets of input. Absence is unknown, never zero.</summary>
    [JsonPropertyName("cache_write_input_tokens")]
    public CounterValue? CacheWriteInputTokens { get; init; }
}

public sealed record ReceiverTurn
{
    [JsonPropertyName("started_at")]
    public required DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("ended_at")]
    public required DateTimeOffset EndedAt { get; init; }

    [JsonPropertyName("duration_ms")]
    public required long DurationMs { get; init; }

    /// <summary>How this turn ended (see <see cref="ReceiverTurnOutcomes"/>); null = not stated.</summary>
    [JsonPropertyName("outcome")]
    public string? Outcome { get; init; }
}

/// <summary>How the latest turn ended (receiver-runtime-metrics §4.2 B); not whether the 委托 finished.</summary>
public static class ReceiverTurnOutcomes
{
    public const string Completed = "completed";
    public const string MaxTokens = "max_tokens";
    public const string Cancelled = "cancelled";
    public const string Blocked = "blocked";
    public const string Error = "error";
    public const string Unknown = "unknown";
}

/// <summary>Coarse tool kinds; a receiver maps native tool names onto these and never sends the raw name.</summary>
public static class ReceiverToolKinds
{
    public const string Shell = "shell";
    public const string FileRead = "file_read";
    public const string FileWrite = "file_write";
    public const string Search = "search";
    public const string Network = "network";
    public const string Hub = "hub";
    public const string Delegate = "delegate";
    public const string Other = "other";
    public const string Unknown = "unknown";
}

/// <summary>Terminal state of the latest finished tool; a running tool is only ever <c>active</c>.</summary>
public static class ReceiverToolStatuses
{
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Unknown = "unknown";
}

/// <summary>Context occupancy of this route; the same shape the telemetry context uses plus the optional breakdown.</summary>
public sealed record ReceiverRuntimeContext
{
    [JsonPropertyName("used_tokens")]
    public required CounterValue UsedTokens { get; init; }

    [JsonPropertyName("window_tokens")]
    public required WindowValue WindowTokens { get; init; }

    [JsonPropertyName("basis")]
    public required ContextBasis Basis { get; init; }

    [JsonPropertyName("compaction_count")]
    public long? CompactionCount { get; init; }

    [JsonPropertyName("public_summary")]
    public string? PublicSummary { get; init; }

    /// <summary>
    /// What the occupied context is made of (receiver-runtime-metrics §4.2 A). Usually heuristic, so the
    /// three counters are normally estimated; they do not have to add up to used_tokens. Gated by meta
    /// entries.receiver_runtime_v2; absent = not observed.
    /// </summary>
    [JsonPropertyName("breakdown")]
    public ReceiverContextBreakdown? Breakdown { get; init; }
}

/// <summary>System / tool / message share of the context estimate; three parts, never a bill.</summary>
public sealed record ReceiverContextBreakdown
{
    [JsonPropertyName("system_tokens")]
    public required CounterValue SystemTokens { get; init; }

    [JsonPropertyName("tools_tokens")]
    public required CounterValue ToolsTokens { get; init; }

    [JsonPropertyName("message_tokens")]
    public required CounterValue MessageTokens { get; init; }
}

/// <summary>
/// Tool activity of the latest turn (receiver-runtime-metrics §4.2 D). Counts are per turn and deduplicated by
/// the native tool-call id; total_ms is the sum of the calls (not wall-clock when they run in parallel).
/// </summary>
public sealed record ReceiverTools
{
    [JsonPropertyName("calls")]
    public required CounterValue Calls { get; init; }

    [JsonPropertyName("failed")]
    public required CounterValue Failed { get; init; }

    [JsonPropertyName("total_ms")]
    public required CounterValue TotalMs { get; init; }

    /// <summary>The most recently started tool still running; null = no tool running now.</summary>
    [JsonPropertyName("active")]
    public ReceiverToolActive? Active { get; init; }

    /// <summary>The most recently finished tool of this turn; null = this turn ran no tool.</summary>
    [JsonPropertyName("last")]
    public ReceiverToolLast? Last { get; init; }
}

public sealed record ReceiverToolActive
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("since")]
    public required DateTimeOffset Since { get; init; }
}

public sealed record ReceiverToolLast
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    /// <summary>How long the tool ran; null when the native side did not time it (never 0).</summary>
    [JsonPropertyName("duration_ms")]
    public long? DurationMs { get; init; }
}

/// <summary>
/// One turn's thinking text, attached to that turn's first public reply (acp-participation §15.2).
/// Only when meta entries.receiver_thoughts is true and the friend's show_thoughts is on.
/// </summary>
public sealed record ReceiverThoughtsCommand
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    /// <summary>"e" + the source event id as 32 lower-case hex (§8.1).</summary>
    [JsonPropertyName("action_id")]
    public required string ActionId { get; init; }

    /// <summary>At most 64 KiB of UTF-8; newlines allowed, other control characters rejected.</summary>
    [JsonPropertyName("text")]
    public required string Text { get; init; }

    [JsonPropertyName("chunk_count")]
    public required int ChunkCount { get; init; }

    /// <summary>The receiver cut the text to the limit.</summary>
    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }
}

public sealed record ReceiverThoughtsResult
{
    /// <summary>The reply the thoughts now hang under.</summary>
    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }
}

/// <summary>Desktop-only: which of the given messages have thoughts, without the text.</summary>
public sealed record MessageThoughtSummary
{
    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    /// <summary>Characters (UTF-16 code units are fine for "约 N 字").</summary>
    [JsonPropertyName("char_count")]
    public required int CharCount { get; init; }

    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record MessageThoughtSummariesResult
{
    [JsonPropertyName("items")]
    public required IReadOnlyList<MessageThoughtSummary> Items { get; init; }
}

/// <summary>Desktop-only: the thinking text under one reply.</summary>
public sealed record MessageThoughtView
{
    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }

    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }
}
