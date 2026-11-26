using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Commands;

/// <summary>Operation names used by the HTTP command envelope and canonical request hashes.</summary>
public static class CommandOperations
{
    public const string MessagesSend = "messages.send";
    public const string TasksCreate = "tasks.create";
    public const string TasksClaim = "tasks.claim";
    public const string TasksDelegate = "tasks.delegate";
    public const string RunsStarted = "runs.started";
    public const string RunsFinish = "runs.finish";
    public const string RunsMarkUnknown = "runs.mark_unknown";
    public const string ResourcesRelease = "resources.release";
    public const string TasksWait = "tasks.wait";
    public const string TasksAnswer = "tasks.answer";
    public const string HandoffsPropose = "handoffs.propose";
    public const string HandoffsResolve = "handoffs.resolve";
    public const string ArtifactsSubmit = "artifacts.submit";
    public const string TasksAdoptResult = "tasks.adopt_result";
    public const string ReviewsRequest = "reviews.request";
    public const string ReviewsSubmit = "reviews.submit";
    public const string TasksComplete = "tasks.complete";
    public const string TasksCancel = "tasks.cancel";
    public const string TasksRetry = "tasks.retry";
    public const string InboxAck = "inbox.ack";
    public const string ConnectionsHeartbeat = "connections.heartbeat";
    public const string ParticipationReceipt = "participation.receipt";
    public const string InteractionsCreate = "interactions.create";

    /// <summary>Desktop-only: the local user answers a card. Not routed on HTTP or MCP.</summary>
    public const string InteractionsRespond = "interactions.respond";
    public const string InteractionsWithdraw = "interactions.withdraw";
    public const string InteractionsDelivery = "interactions.delivery";
    public const string InteractionsApprovalUse = "interactions.approval_use";
    public const string InteractionsApprovalFinish = "interactions.approval_finish";
    /// <summary>Desktop-only: stop further operation approval use.</summary>
    public const string InteractionsApprovalRevoke = "interactions.approval_revoke";
    public const string ProposalsCreate = "proposals.create";
    public const string ProposalsRevise = "proposals.revise";
    public const string ProposalsWithdraw = "proposals.withdraw";

    /// <summary>Desktop-only: the local user confirms or declines a proposal. Not routed on HTTP or MCP.</summary>
    public const string ProposalsDecide = "proposals.decide";
    public const string ExecutionsRequest = "executions.request";
    public const string ExecutionsWithdraw = "executions.withdraw";

    /// <summary>Desktop-only: the local user approves or rejects an execution. Not routed on HTTP or MCP.</summary>
    public const string ExecutionsDecide = "executions.decide";
    /// <summary>Selected connector reports one route's receiver state. HTTP only; not an MCP tool.</summary>
    public const string ReceiversReport = "receivers.report";

    /// <summary>Global: extends or takes the connector's receiver lease. HTTP only.</summary>
    public const string ReceiversRenew = "receivers.renew";

    /// <summary>Global: ends the receiver lease held by this instance. HTTP only.</summary>
    public const string ReceiversRelease = "receivers.release";
    /// <summary>The selected connector's harness declares, switches or ends its session's current task (session-tasks.md §3). HTTP and MCP.</summary>
    public const string SessionTasksSet = "session_tasks.set";
    public const string SpansCreate = "spans.create";
    public const string TelemetryReport = "telemetry.report";
}

/// <summary>HTTP command envelope: contract_version, operation and typed payload.</summary>
public sealed record CommandEnvelope
{
    [JsonPropertyName("contract_version")]
    public required string ContractVersion { get; init; }

    [JsonPropertyName("operation")]
    public required string Operation { get; init; }

    [JsonPropertyName("payload")]
    public required System.Text.Json.JsonElement Payload { get; init; }
}
