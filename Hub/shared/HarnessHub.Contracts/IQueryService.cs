using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>Shared read projections; dedicated desktop and Connector entries apply their own authentication.</summary>
public interface IQueryService
{
    Task<ProjectsResult> GetProjectsAsync(CancellationToken cancellationToken = default, bool includeTaskConversations = false);

    Task<MembersResult> GetMembersAsync(Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>Visible members of one bound branch, including its temporary friends.</summary>
    Task<MembersResult> GetBranchMembersAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default) => throw new NotSupportedException("Branch members are unavailable.");

    Task<FriendClonePreviewView> GetFriendClonePreviewAsync(Guid projectId, FriendClonePreviewQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException("Friend cloning is unavailable.");

    Task<PageResult<MessageView>> GetMessagesAsync(Guid projectId, string? before, Guid? threadId, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only batch lookup by ID for newly arrived messages; preserves receipts and page cursor.</summary>
    Task<PageResult<MessageView>> GetMessagesByIdsAsync(Guid projectId, IReadOnlyList<Guid> messageIds, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Batch message lookup is unavailable.");

    /// <summary>Desktop-only history of a specified live branch. Does not activate it or notify Harnesses.</summary>
    Task<PageResult<MessageView>> GetBranchMessagesAsync(Guid projectId, Guid branchId, string? before, Guid? threadId, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only chronological page of roots and replies. A null branch selects the active branch.</summary>
    Task<PageResult<MessageView>> GetTimelineMessagesAsync(Guid projectId, Guid? branchId, string? before, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Flat message timeline is unavailable.");

    /// <summary>Desktop message marks for the supplied, currently loaded roots and their replies.</summary>
    Task<MessageMarkerPage> GetMessageMarkersAsync(Guid projectId, Guid? branchId, IReadOnlyList<Guid> rootIds, long? afterSequence,
        CancellationToken cancellationToken = default) => Task.FromResult(new MessageMarkerPage([], null));

    /// <summary>Desktop history search over public Body, including replies. Not exposed by HTTP/MCP.</summary>
    Task<PageResult<MessageSearchHitView>> SearchMessagesAsync(Guid projectId, string query, string? cursor, CancellationToken cancellationToken = default);

    /// <summary>Desktop only. Viewed branch first, then its project, then other listed projects.</summary>
    Task<PageResult<MessageSearchHitView>> SearchGlobalMessagesAsync(Guid projectId, Guid? viewedBranchId,
        IReadOnlyList<Guid> otherProjectIds, string query, string? cursor, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Global message search is unavailable.");

    /// <summary>A bounded, independent history window. A reply always opens its own thread.</summary>
    Task<MessageContextView> GetMessageContextAsync(Guid projectId, Guid messageId, bool openThread, string? cursor, CancellationToken cancellationToken = default);

    Task<PageResult<TaskSummaryView>> GetTasksAsync(Guid projectId, string? state, string? cursor, CancellationToken cancellationToken = default);

    Task<TaskDetailView> GetTaskAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only public task-tree history, including replies, with independent bounded pagination.</summary>
    Task<PageResult<MessageView>> GetTaskMessagesAsync(Guid groupProjectId, Guid taskId, string? before, CancellationToken cancellationToken = default);

    Task<PageResult<InboxItemView>> GetInboxAsync(Guid projectId, long after, CancellationToken cancellationToken = default);

    Task<ProjectSnapshotView> GetSnapshotAsync(Guid projectId, CancellationToken cancellationToken = default);

    Task<ParticipationContextView> GetParticipationContextAsync(
        Guid projectId,
        Guid membershipId,
        CancellationToken cancellationToken = default);

    /// <summary>branch-sessions.md §5: the context of the route's open session in <paramref name="branchId"/> (null = as above).</summary>
    Task<ParticipationContextView> GetParticipationContextAsync(
        Guid projectId,
        Guid membershipId,
        Guid? branchId,
        CancellationToken cancellationToken = default);

    /// <summary>Newest first. state filters by pending / answered / closed after expiry is applied.</summary>
    Task<PageResult<InteractionView>> GetInteractionsAsync(Guid projectId, string? state, string? cursor, CancellationToken cancellationToken = default);

    Task<InteractionView> GetInteractionAsync(Guid projectId, Guid interactionId, CancellationToken cancellationToken = default);

    /// <summary>Newest first; state filters by pending / confirmed / declined / withdrawn.</summary>
    Task<PageResult<ProposalView>> GetProposalsAsync(Guid projectId, string? state, string? cursor, CancellationToken cancellationToken = default);

    Task<ProposalView> GetProposalAsync(Guid projectId, Guid proposalId, CancellationToken cancellationToken = default);

    /// <summary>Newest first; state filters by pending / approved / rejected / withdrawn / closed.</summary>
    Task<PageResult<ExecutionApprovalView>> GetExecutionApprovalsAsync(Guid projectId, string? state, string? cursor, CancellationToken cancellationToken = default);

    Task<ExecutionApprovalView> GetExecutionApprovalAsync(Guid projectId, Guid approvalId, CancellationToken cancellationToken = default);

    Task<RunTreeView> GetRunTreeAsync(Guid projectId, Guid runId, CancellationToken cancellationToken = default);

    Task<MemberStatusView> GetMemberStatusAsync(Guid projectId, Guid agentId, CancellationToken cancellationToken = default);

    Task<UsageSummaryView> GetUsageAsync(Guid projectId, string scope, Guid? scopeId, bool activeOnly, CancellationToken cancellationToken = default);

    /// <summary>One message by id with the same visibility as the message list; 404 when not visible.</summary>
    Task<MessageView> GetMessageAsync(Guid projectId, Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>conversation-branches.md §6: public branch list; desktop, HTTP GET /projects/{id}/branches. No per-member state.</summary>
    Task<ConversationBranchesView> GetConversationBranchesAsync(Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>conversation-branches.md §7: bounded transcripts of exactly the branches this message references; HTTP and MCP messages_branch_context.</summary>
    Task<MessageBranchContextView> GetMessageBranchContextAsync(Guid projectId, Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>The caller connector's recorded writes for one action in this project (acp-participation §8.2).</summary>
    Task<ActionOutputsView> GetActionOutputsAsync(Guid projectId, string actionId, CancellationToken cancellationToken = default);
}
