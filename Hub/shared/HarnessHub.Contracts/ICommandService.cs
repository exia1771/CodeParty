using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Contracts;

/// <summary>
/// In-process business commands. Every entry is also a remote HTTP command except the
/// user-only controls (mark unknown / release resources), which are desktop-only.
/// </summary>
public interface ICommandService
{
    Task<CommandResult<SendMessageResult>> SendMessageAsync(Guid projectId, SendMessageCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Starts a branch-scoped clone as a Connector in this branch.</summary>
    Task<CommandResult<FriendCloneResult>> CreateFriendCloneAsync(Guid projectId, CreateFriendCloneCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Friend cloning is unavailable.");

    Task<CommandResult<CreateTaskResult>> CreateTaskAsync(Guid projectId, CreateTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ClaimTaskResult>> ClaimTaskAsync(Guid projectId, ClaimTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<CreateTaskResult>> DelegateTaskAsync(Guid projectId, DelegateTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<RunStateResult>> StartRunAsync(Guid projectId, StartRunCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<RunStateResult>> FinishRunAsync(Guid projectId, FinishRunCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<RunStateResult>> MarkRunUnknownAsync(Guid projectId, MarkRunUnknownCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<RunStateResult>> ReleaseResourcesAsync(Guid projectId, ReleaseResourcesCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<TaskWaitResult>> WaitTaskAsync(Guid projectId, WaitTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<TaskWaitResult>> AnswerTaskAsync(Guid projectId, AnswerTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<HandoffResult>> ProposeHandoffAsync(Guid projectId, ProposeHandoffCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<HandoffResult>> ResolveHandoffAsync(Guid projectId, ResolveHandoffCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ArtifactResult>> SubmitArtifactAsync(Guid projectId, SubmitArtifactCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ArtifactResult>> AdoptResultAsync(Guid projectId, AdoptResultCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ReviewResult>> RequestReviewAsync(Guid projectId, RequestReviewCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ReviewResult>> SubmitReviewAsync(Guid projectId, SubmitReviewCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<TaskStateResult>> CompleteTaskAsync(Guid projectId, CompleteTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<TaskStateResult>> CancelTaskAsync(Guid projectId, CancelTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<TaskStateResult>> RetryTaskAsync(Guid projectId, RetryTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<InboxAckResult>> AcknowledgeInboxAsync(Guid projectId, AcknowledgeInboxCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<HeartbeatResult>> HeartbeatAsync(HeartbeatCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ParticipationReceiptView>> RecordParticipationReceiptAsync(Guid projectId, ParticipationReceiptCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<InteractionView>> CreateInteractionAsync(Guid projectId, CreateInteractionCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only: only the local administrator may answer.</summary>
    Task<CommandResult<InteractionView>> RespondInteractionAsync(Guid projectId, RespondInteractionCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<InteractionView>> WithdrawInteractionAsync(Guid projectId, WithdrawInteractionCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<InteractionView>> ReportInteractionDeliveryAsync(Guid projectId, ReportInteractionDeliveryCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<InteractionView>> UseInteractionApprovalAsync(Guid projectId, UseInteractionApprovalCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<InteractionView>> FinishInteractionApprovalAsync(Guid projectId, FinishInteractionApprovalCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only: revoke further use of an operation approval.</summary>
    Task<CommandResult<InteractionView>> RevokeInteractionApprovalAsync(Guid projectId, RevokeInteractionApprovalCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProposalView>> CreateProposalAsync(Guid projectId, CreateProposalCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProposalView>> ReviseProposalAsync(Guid projectId, ReviseProposalCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProposalView>> WithdrawProposalAsync(Guid projectId, WithdrawProposalCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only: only the local administrator may confirm or decline.</summary>
    Task<CommandResult<ProposalView>> DecideProposalAsync(Guid projectId, DecideProposalCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ExecutionApprovalView>> RequestExecutionAsync(Guid projectId, RequestExecutionCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ExecutionApprovalView>> WithdrawExecutionRequestAsync(Guid projectId, WithdrawExecutionRequestCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only: only the local administrator may approve or reject.</summary>
    Task<CommandResult<ExecutionApprovalView>> DecideExecutionAsync(Guid projectId, DecideExecutionCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<CreateSpanResult>> CreateSpanAsync(Guid projectId, CreateSpanCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ReportTelemetryResult>> ReportTelemetryAsync(Guid projectId, RuntimeReport report, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Selected connector reports one route's receiver state; see docs/contracts/acp-participation.md §5.2.</summary>
    Task<CommandResult<ReceiverLeaseResult>> ReportReceiverAsync(Guid projectId, ReceiverReportCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>receivers.thoughts (acp-participation §15.2): HTTP command only, not MCP.</summary>
    Task<CommandResult<ReceiverThoughtsResult>> SubmitReceiverThoughtsAsync(Guid projectId, ReceiverThoughtsCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Global: extends or takes the connector's receiver lease; writes no event.</summary>
    Task<CommandResult<ReceiverLeaseResult>> RenewReceiverAsync(ReceiverRenewCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>session_tasks.set (session-tasks.md §3): the selected connector's harness declares, switches or ends its session's current task.</summary>
    Task<CommandResult<SessionTaskSetResult>> SetSessionTaskAsync(Guid projectId, SetSessionTaskCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Global: ends the lease if this instance still holds it and marks its routes stopped.</summary>
    Task<CommandResult<ReceiverReleaseResult>> ReleaseReceiverAsync(ReceiverReleaseCommand command, CommandOptions options, CancellationToken cancellationToken = default);
}
