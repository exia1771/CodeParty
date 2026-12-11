using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Client-side projection of Sol's authoritative turn/delivery attribution contract
/// (<c>ActivityTurnAttribution</c>: <c>MembershipId, AgentId, ActionId, SourceEventId, SourceMessageId?, AnchorMessageId?</c>).
/// Logical turn identity is <c>(BranchId, MembershipId, ActionId)</c>; <c>ExecutionId</c> is an execution attempt
/// and native <c>TurnKey</c> is never used to deduce a root message.
/// When no confirmed attribution or explicit wire parent graph exists, <see cref="AnchorRootMessageId"/> stays null
/// so the record stays at its real chronological position.
/// </summary>
public sealed record FriendTurnAttribution(
    Guid? AnchorRootMessageId,
    Guid? SourceMessageId = null,
    string? ActionId = null,
    Guid? MembershipId = null,
    Guid? AgentId = null,
    Guid? SourceEventId = null,
    Guid? UnloadedAnchorMessageId = null,
    bool IsConfirmed = false)
{
    public bool HasUnloadedAnchor => AnchorRootMessageId is null && UnloadedAnchorMessageId is not null;
}

/// <summary>
/// An earlier-round running background task that remains anchored under its original confirmed root message
/// after the friend's active bubble moved on to a newer round.
/// </summary>
public sealed record OldRoundBackgroundAttachment(
    Guid AnchorRootMessageId,
    Guid AgentId,
    BackgroundTaskItemViewModel Task);

/// <summary>
/// Pluggable attribution resolver for Phase 1 message-anchored friend activity bubbles.
/// Directly consumes backend <c>ActivityAttributionPage</c> mappings (or explicit test fixtures matching the
/// same schema) without re-inferring attribution by timestamp or native turn key.
/// </summary>
public interface IFriendTurnAnchorResolver
{
    FriendTurnAttribution ResolveAnchor(
        GroupViewModel group,
        MemberViewModel member,
        IReadOnlyList<MessageItemViewModel> friendMessages,
        IReadOnlyList<InteractionCardViewModel> pendingInteractions,
        ActivityRowViewModel? activityRow);

    /// <summary>
    /// Returns the confirmed loaded top-level anchor for a single message (or null when unattributed/unloaded).
    /// Used so current-round messages hosted in the anchored bubble are not duplicated while earlier rounds
    /// stay in timeline history at their original positions.
    /// </summary>
    Guid? ResolveMessageAnchor(GroupViewModel group, MessageItemViewModel message);

    IReadOnlyList<OldRoundBackgroundAttachment> ResolveOldRoundBackgroundTasks(
        GroupViewModel group,
        IReadOnlyDictionary<Guid, Guid?> currentAnchors);
}

/// <summary>
/// Default deterministic attribution resolver aligned with Sol's 4-map <c>ActivityAttributionPage</c> schema:
/// <list type="bullet">
/// <item><description>Turns: <c>(BranchId, MembershipId, ActionId)</c></description></item>
/// <item><description>Messages: <c>(BranchId, MessageId)</c></description></item>
/// <item><description>BackgroundTasks: <c>(BranchId, MembershipId, SessionKey, TaskId)</c></description></item>
/// </list>
/// Confirmed old-round mappings are never overwritten by newer rounds. When no backend attribution is present
/// (e.g. older Hub or demo data), only explicit wire <c>ParentMessageId</c>/<c>ReplyToMessageId</c> links are traced;
/// unattributed items always stay at their actual chronological timeline position.
/// </summary>
public sealed class DefaultFriendTurnAnchorResolver : IFriendTurnAnchorResolver
{
    private readonly record struct StoredAttribution(
        Guid MembershipId,
        Guid AgentId,
        string? ActionId,
        Guid? SourceEventId,
        Guid? SourceMessageId,
        Guid? AnchorMessageId,
        long Sequence);

    private readonly Dictionary<(Guid BranchKey, Guid MembershipId, string ActionId), StoredAttribution> turnAttributions = [];
    private readonly Dictionary<(Guid BranchKey, Guid AgentId), StoredAttribution> latestAgentTurn = [];
    private readonly Dictionary<(Guid BranchKey, Guid MessageId), StoredAttribution> messageAttributions = [];
    private readonly Dictionary<(Guid BranchKey, Guid MembershipId, string SessionKey, string TaskId), StoredAttribution> backgroundAttributions = [];
    private readonly Dictionary<(Guid BranchKey, string TaskId), StoredAttribution> backgroundByTaskId = [];
    private long sequence;

    private static Guid BranchKeyOf(GroupViewModel group) =>
        group.Branches?.ViewedBranchId ?? Guid.Empty;

    /// <summary>
    /// Registers an authoritative turn attribution matching Sol's <c>ActivityTurnAttribution</c> shape.
    /// Logical turn key = <c>(branchId, membershipId, actionId)</c>.
    /// </summary>
    public void SetTurnAttribution(
        Guid? branchId,
        Guid membershipId,
        Guid agentId,
        string actionId,
        Guid? sourceMessageId,
        Guid? anchorMessageId,
        Guid? sourceEventId = null)
    {
        if (agentId == Guid.Empty) return;
        var branchKey = branchId ?? Guid.Empty;
        var normalizedAction = actionId?.Trim() ?? string.Empty;
        var entry = new StoredAttribution(
            membershipId,
            agentId,
            string.IsNullOrEmpty(normalizedAction) ? null : normalizedAction,
            sourceEventId,
            sourceMessageId,
            anchorMessageId,
            ++sequence);
        if (membershipId != Guid.Empty && !string.IsNullOrEmpty(normalizedAction))
            turnAttributions[(branchKey, membershipId, normalizedAction)] = entry;
        latestAgentTurn[(branchKey, agentId)] = entry;
    }

    /// <summary>
    /// Registers an authoritative message attribution (<c>ActivityAttributionPage.Messages</c>).
    /// Never overwrites an already confirmed attribution for an earlier message unless explicitly cleared.
    /// </summary>
    public void SetMessageAttribution(
        Guid? branchId,
        Guid messageId,
        Guid membershipId,
        Guid agentId,
        string? actionId,
        Guid? sourceMessageId,
        Guid? anchorMessageId,
        Guid? sourceEventId = null)
    {
        if (messageId == Guid.Empty) return;
        var key = (branchId ?? Guid.Empty, messageId);
        if (messageAttributions.ContainsKey(key)) return;
        messageAttributions[key] = new StoredAttribution(
            membershipId,
            agentId,
            string.IsNullOrWhiteSpace(actionId) ? null : actionId.Trim(),
            sourceEventId,
            sourceMessageId,
            anchorMessageId,
            ++sequence);
    }

    /// <summary>
    /// Registers an authoritative background-task attribution (<c>ActivityAttributionPage.BackgroundTasks</c>).
    /// Once confirmed for a task, earlier-round tasks keep their original anchor even when newer turns start.
    /// </summary>
    public void SetBackgroundTaskAttribution(
        Guid? branchId,
        Guid membershipId,
        string sessionKey,
        string taskId,
        Guid agentId,
        string? actionId,
        Guid? sourceMessageId,
        Guid? anchorMessageId,
        Guid? sourceEventId = null)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        var branchKey = branchId ?? Guid.Empty;
        var normalizedTask = taskId.Trim();
        var normalizedSession = sessionKey?.Trim() ?? string.Empty;
        var entry = new StoredAttribution(
            membershipId,
            agentId,
            string.IsNullOrWhiteSpace(actionId) ? null : actionId.Trim(),
            sourceEventId,
            sourceMessageId,
            anchorMessageId,
            ++sequence);
        if (membershipId != Guid.Empty)
            backgroundAttributions.TryAdd((branchKey, membershipId, normalizedSession, normalizedTask), entry);
        backgroundByTaskId.TryAdd((branchKey, normalizedTask), entry);
    }

    /// <summary>Convenience helper for tests and callers holding agent + anchor root.</summary>
    public void SetAuthoritativeTurnAnchor(
        Guid? branchId,
        Guid agentId,
        Guid anchorRootMessageId,
        Guid? sourceMessageId = null,
        string? actionId = null,
        Guid? membershipId = null)
    {
        if (agentId == Guid.Empty || anchorRootMessageId == Guid.Empty) return;
        SetTurnAttribution(
            branchId,
            membershipId ?? agentId,
            agentId,
            actionId ?? $"turn:{agentId:N}:{++sequence}",
            sourceMessageId,
            anchorRootMessageId);
    }

    public void ClearAuthoritativeTurnAnchor(Guid? branchId, Guid agentId)
    {
        var branchKey = branchId ?? Guid.Empty;
        latestAgentTurn.Remove((branchKey, agentId));
    }

    /// <summary>Convenience helper for tests registering a background task's confirmed root anchor.</summary>
    public void SetBackgroundTaskAnchor(Guid? branchId, string taskId, Guid anchorRootMessageId, Guid? agentId = null)
    {
        if (string.IsNullOrWhiteSpace(taskId) || anchorRootMessageId == Guid.Empty) return;
        SetBackgroundTaskAttribution(
            branchId,
            Guid.Empty,
            string.Empty,
            taskId,
            agentId ?? Guid.Empty,
            null,
            anchorRootMessageId,
            anchorRootMessageId);
    }

    public void ClearBranch(Guid? branchId)
    {
        var key = branchId ?? Guid.Empty;
        foreach (var entry in turnAttributions.Keys.Where(pair => pair.BranchKey == key).ToArray())
            turnAttributions.Remove(entry);
        foreach (var entry in latestAgentTurn.Keys.Where(pair => pair.BranchKey == key).ToArray())
            latestAgentTurn.Remove(entry);
        foreach (var entry in messageAttributions.Keys.Where(pair => pair.BranchKey == key).ToArray())
            messageAttributions.Remove(entry);
        foreach (var entry in backgroundAttributions.Keys.Where(pair => pair.BranchKey == key).ToArray())
            backgroundAttributions.Remove(entry);
        foreach (var entry in backgroundByTaskId.Keys.Where(pair => pair.BranchKey == key).ToArray())
            backgroundByTaskId.Remove(entry);
    }

    public FriendTurnAttribution ResolveAnchor(
        GroupViewModel group,
        MemberViewModel member,
        IReadOnlyList<MessageItemViewModel> friendMessages,
        IReadOnlyList<InteractionCardViewModel> pendingInteractions,
        ActivityRowViewModel? activityRow)
    {
        var branchKey = BranchKeyOf(group);
        var byId = BuildMessageIndex(group);

        // 1. Authoritative turn attribution by (branch, membership, active ActionId) or latest confirmed turn.
        if (member.AgentId is { } agentId)
        {
            var membershipId = member.MembershipId ?? Guid.Empty;
            var activeActionId = member.Receiver.ActiveTurn?.ActionId;

            if (membershipId != Guid.Empty && !string.IsNullOrWhiteSpace(activeActionId)
                && turnAttributions.TryGetValue((branchKey, membershipId, activeActionId.Trim()), out var byTurn))
            {
                return ProjectStored(byTurn, byId, group);
            }

            if (latestAgentTurn.TryGetValue((branchKey, agentId), out var latestTurn))
            {
                return ProjectStored(latestTurn, byId, group);
            }
        }

        // 2. Authoritative message attribution on the friend's latest pending card or message.
        foreach (var pending in pendingInteractions)
        {
            if (pending.MessageId != Guid.Empty
                && messageAttributions.TryGetValue((branchKey, pending.MessageId), out var byPending))
            {
                return ProjectStored(byPending, byId, group);
            }
        }

        if (friendMessages.Count > 0 && friendMessages[^1].MessageId is { } latestMsgId
            && messageAttributions.TryGetValue((branchKey, latestMsgId), out var byMsg))
        {
            return ProjectStored(byMsg, byId, group);
        }

        // 3. Pending interaction explicitly inside a loaded wire thread.
        foreach (var pending in pendingInteractions)
        {
            var threadRoot = FindThreadRootContainingMessage(group, pending.MessageId);
            if (threadRoot is not null)
                return new FriendTurnAttribution(threadRoot, pending.MessageId, AgentId: member.AgentId, MembershipId: member.MembershipId, IsConfirmed: true);
        }

        // 4. Explicit wire-graph ParentMessageId / ReplyToMessageId on the friend's latest message.
        //    (Covers direct thread replies and friend-to-friend relay within a thread; never guesses by timestamp.)
        if (friendMessages.Count > 0)
        {
            var latest = friendMessages[^1];
            if (latest.ParentMessageId is { } parentId)
            {
                var rootId = TraceToExistingTopLevelRoot(parentId, byId, group);
                if (rootId is not null)
                    return new FriendTurnAttribution(rootId, latest.ReplyToMessageId ?? parentId, AgentId: member.AgentId, MembershipId: member.MembershipId, IsConfirmed: true);
            }
            if (latest.ReplyToMessageId is { } replyToId)
            {
                var rootId = TraceToExistingTopLevelRoot(replyToId, byId, group);
                if (rootId is not null)
                    return new FriendTurnAttribution(rootId, replyToId, AgentId: member.AgentId, MembershipId: member.MembershipId, IsConfirmed: true);
            }
        }

        // 5. Unattributed / legacy / older Hub record: stay at real chronological position.
        return new FriendTurnAttribution(null, AgentId: member.AgentId, MembershipId: member.MembershipId);
    }

    public Guid? ResolveMessageAnchor(GroupViewModel group, MessageItemViewModel message)
    {
        var branchKey = BranchKeyOf(group);
        var byId = BuildMessageIndex(group);

        if (message.MessageId is { } msgId && messageAttributions.TryGetValue((branchKey, msgId), out var stored))
            return ProjectStored(stored, byId, group).AnchorRootMessageId;

        if (message.ParentMessageId is { } parentId)
            return TraceToExistingTopLevelRoot(parentId, byId, group);

        if (message.ReplyToMessageId is { } replyToId)
            return TraceToExistingTopLevelRoot(replyToId, byId, group);

        return null;
    }

    public IReadOnlyList<OldRoundBackgroundAttachment> ResolveOldRoundBackgroundTasks(
        GroupViewModel group,
        IReadOnlyDictionary<Guid, Guid?> currentAnchors)
    {
        if (group.Background.Items.Count == 0) return [];
        var branchKey = BranchKeyOf(group);
        var byId = BuildMessageIndex(group);
        var attachments = new List<OldRoundBackgroundAttachment>();

        foreach (var task in group.Background.Items)
        {
            if (!task.IsLiveRunning) continue;
            var agentId = task.Owner.AgentId;
            var membershipId = task.Row.Source.MembershipId;
            var sessionKey = task.Row.Source.SessionKey ?? string.Empty;
            var rawTaskId = task.Row.Source.Task.Id?.Trim() ?? string.Empty;

            Guid? taskRoot = null;
            if (!string.IsNullOrEmpty(rawTaskId))
            {
                if (membershipId != Guid.Empty
                    && backgroundAttributions.TryGetValue((branchKey, membershipId, sessionKey, rawTaskId), out var exact))
                {
                    taskRoot = ProjectStored(exact, byId, group).AnchorRootMessageId;
                }
                else if (backgroundByTaskId.TryGetValue((branchKey, rawTaskId), out var byTask))
                {
                    taskRoot = ProjectStored(byTask, byId, group).AnchorRootMessageId;
                }
            }

            if (taskRoot is null)
            {
                var operationMessageId = task.Row.Source.Task.Operations?
                    .Select(op => op.MessageId)
                    .FirstOrDefault(id => id is { } valid && valid != Guid.Empty);
                if (operationMessageId is { } opMsgId)
                {
                    if (messageAttributions.TryGetValue((branchKey, opMsgId), out var opStored))
                        taskRoot = ProjectStored(opStored, byId, group).AnchorRootMessageId;
                    else
                        taskRoot = TraceToExistingTopLevelRoot(opMsgId, byId, group);
                }
            }

            if (taskRoot is null) continue;
            if (currentAnchors.TryGetValue(agentId, out var activeAnchor) && activeAnchor == taskRoot)
                continue;

            attachments.Add(new OldRoundBackgroundAttachment(taskRoot.Value, agentId, task));
        }

        return attachments;
    }

    private static FriendTurnAttribution ProjectStored(
        StoredAttribution stored,
        IReadOnlyDictionary<Guid, MessageItemViewModel> byId,
        GroupViewModel group)
    {
        if (stored.AnchorMessageId is null)
        {
            return new FriendTurnAttribution(
                AnchorRootMessageId: null,
                SourceMessageId: stored.SourceMessageId,
                ActionId: stored.ActionId,
                MembershipId: stored.MembershipId == Guid.Empty ? null : stored.MembershipId,
                AgentId: stored.AgentId == Guid.Empty ? null : stored.AgentId,
                SourceEventId: stored.SourceEventId,
                UnloadedAnchorMessageId: null,
                IsConfirmed: true);
        }

        var loadedRoot = TraceToExistingTopLevelRoot(stored.AnchorMessageId, byId, group);
        return new FriendTurnAttribution(
            AnchorRootMessageId: loadedRoot,
            SourceMessageId: stored.SourceMessageId,
            ActionId: stored.ActionId,
            MembershipId: stored.MembershipId == Guid.Empty ? null : stored.MembershipId,
            AgentId: stored.AgentId == Guid.Empty ? null : stored.AgentId,
            SourceEventId: stored.SourceEventId,
            UnloadedAnchorMessageId: loadedRoot is null ? stored.AnchorMessageId : null,
            IsConfirmed: true);
    }

    private static Dictionary<Guid, MessageItemViewModel> BuildMessageIndex(GroupViewModel group)
    {
        var index = new Dictionary<Guid, MessageItemViewModel>();
        foreach (var item in group.Items)
        {
            if (item is MessageItemViewModel { MessageId: { } id } msg)
                index[id] = msg;
        }
        foreach (var thread in group.InlineThreads)
        {
            if (thread.Root.MessageId is { } rootId)
                index.TryAdd(rootId, thread.Root);
            foreach (var reply in thread.Replies.OfType<MessageItemViewModel>())
            {
                if (reply.MessageId is { } replyId)
                    index[replyId] = reply;
            }
        }
        return index;
    }

    private static Guid? TraceToExistingTopLevelRoot(
        Guid? startMessageId,
        IReadOnlyDictionary<Guid, MessageItemViewModel> byId,
        GroupViewModel group)
    {
        if (startMessageId is not { } current || current == Guid.Empty) return null;
        var visited = new HashSet<Guid>();
        while (visited.Add(current))
        {
            if (byId.TryGetValue(current, out var message))
            {
                if (message.ParentMessageId is { } parent && parent != current)
                {
                    current = parent;
                    continue;
                }
                if (message.ReplyToMessageId is { } replyTo && replyTo != current)
                {
                    current = replyTo;
                    continue;
                }
            }
            break;
        }

        return HasTopLevelAnchor(group, current) ? current : null;
    }

    private static Guid? FindThreadRootContainingMessage(GroupViewModel group, Guid messageId)
    {
        if (messageId == Guid.Empty) return null;
        foreach (var thread in group.InlineThreads)
        {
            if (thread.Replies.OfType<MessageItemViewModel>().Any(reply => reply.MessageId == messageId)
                && HasTopLevelAnchor(group, thread.RootId))
            {
                return thread.RootId;
            }
        }
        return null;
    }

    private static bool HasTopLevelAnchor(GroupViewModel group, Guid messageId)
    {
        foreach (var item in group.Items)
        {
            var id = item switch
            {
                MessageItemViewModel msg => msg.MessageId,
                InteractionCardViewModel card => card.MessageId,
                DecisionCardViewModel card => card.MessageId,
                _ => null
            };
            if (id == messageId) return true;
        }
        return false;
    }
}
