using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Client-side projection of <see cref="ActivityTurnAttribution"/> against the currently loaded timeline.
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
/// Directly consumes backend <see cref="ActivityAttributionPage"/> mappings without re-inferring
/// attribution by timestamp, agent recency, bare task ID, or native turn key.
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
    /// Returns the confirmed attribution (including <c>MembershipId</c>, <c>ActionId</c>, and loaded anchor)
    /// for a single message, or null when unattributed.
    /// </summary>
    FriendTurnAttribution? ResolveMessageAttribution(GroupViewModel group, MessageItemViewModel message);

    /// <summary>Returns the confirmed attribution for an arbitrary message/card ID in the viewed branch, or null.</summary>
    FriendTurnAttribution? ResolveMessageAttribution(GroupViewModel group, Guid messageId);

    /// <summary>Returns the confirmed loaded top-level anchor for a single message (or null when unattributed/unloaded).</summary>
    Guid? ResolveMessageAnchor(GroupViewModel group, MessageItemViewModel message);

    /// <summary>Returns the confirmed attribution for a background task using its exact <c>(BranchId, MembershipId, SessionKey, TaskId)</c> key.</summary>
    FriendTurnAttribution? ResolveBackgroundTaskAttribution(GroupViewModel group, BackgroundTaskItemViewModel task);

    IReadOnlyList<OldRoundBackgroundAttachment> ResolveOldRoundBackgroundTasks(
        GroupViewModel group,
        IReadOnlyDictionary<Guid, Guid?> currentAnchors,
        IReadOnlyDictionary<Guid, string?> currentActionIds);
}

/// <summary>
/// Authoritative attribution store backed directly by Sol's <see cref="ActivityAttributionPage"/> DTOs:
/// <list type="bullet">
/// <item><description>Turns: <c>(BranchId, MembershipId, ActionId)</c></description></item>
/// <item><description>Messages: <c>(BranchId, MessageId)</c></description></item>
/// <item><description>Activities: <c>(BranchId, ActivityId)</c></description></item>
/// <item><description>BackgroundTasks: <c>(BranchId, MembershipId, SessionKey, TaskId)</c></description></item>
/// </list>
/// Confirmed old-round mappings are never overwritten by newer turns, replays, or late reads.
/// When a live <c>ActiveTurn.ActionId</c> has no confirmed mapping, resolution stays unattributed
/// instead of falling back to an earlier round or latest thread.
/// </summary>
public sealed class DefaultFriendTurnAnchorResolver : IFriendTurnAnchorResolver
{
    private readonly Dictionary<(Guid BranchId, Guid MembershipId, string ActionId), ActivityTurnAttribution> turnAttributions = [];
    private readonly Dictionary<(Guid BranchId, Guid MessageId), ActivityTurnAttribution> messageAttributions = [];
    private readonly Dictionary<(Guid BranchId, string ActivityId), ActivityTurnAttribution> activityAttributions = [];
    private readonly Dictionary<(Guid BranchId, Guid MembershipId, string SessionKey, string TaskId), ActivityTurnAttribution> backgroundAttributions = [];

    private static Guid BranchKeyOf(GroupViewModel group) =>
        group.Branches?.ViewedBranchId ?? Guid.Empty;

    private static string? NormalizeAction(string? actionId)
    {
        var trimmed = actionId?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// Applies a real <see cref="ActivityAttributionPage"/> returned by <c>IAdminService.GetActivityAttributionsAsync</c>.
    /// Confirmed entries are insert-only (<c>TryAdd</c>) so earlier-round evidence is never overwritten.
    /// </summary>
    public bool ApplyPage(ActivityAttributionPage page)
    {
        if (page is null) return false;
        var branchKey = page.BranchId;
        var changed = false;

        foreach (var turn in page.Turns)
        {
            var action = NormalizeAction(turn.ActionId);
            if (turn.MembershipId != Guid.Empty && action is not null)
                changed |= turnAttributions.TryAdd((branchKey, turn.MembershipId, action), turn);
        }

        foreach (var item in page.Messages)
        {
            if (item.MessageId != Guid.Empty)
            {
                changed |= messageAttributions.TryAdd((branchKey, item.MessageId), item.Attribution);
                var action = NormalizeAction(item.Attribution.ActionId);
                if (item.Attribution.MembershipId != Guid.Empty && action is not null)
                    changed |= turnAttributions.TryAdd((branchKey, item.Attribution.MembershipId, action), item.Attribution);
            }
        }

        foreach (var item in page.Activities)
        {
            if (!string.IsNullOrEmpty(item.ActivityId))
            {
                changed |= activityAttributions.TryAdd((branchKey, item.ActivityId), item.Attribution);
                var action = NormalizeAction(item.Attribution.ActionId);
                if (item.Attribution.MembershipId != Guid.Empty && action is not null)
                    changed |= turnAttributions.TryAdd((branchKey, item.Attribution.MembershipId, action), item.Attribution);
            }
        }

        foreach (var item in page.BackgroundTasks)
        {
            var bg = item.BackgroundTask;
            if (bg.MembershipId != Guid.Empty && !string.IsNullOrEmpty(bg.SessionKey) && !string.IsNullOrEmpty(bg.TaskId))
            {
                changed |= backgroundAttributions.TryAdd(
                    (branchKey, bg.MembershipId, bg.SessionKey.Trim(), bg.TaskId.Trim()),
                    item.Attribution);
            }
        }

        return changed;
    }

    public bool TryGetTurn(Guid branchId, Guid membershipId, string actionId, out ActivityTurnAttribution attribution)
    {
        var action = NormalizeAction(actionId);
        if (membershipId == Guid.Empty || action is null)
        {
            attribution = default!;
            return false;
        }
        return turnAttributions.TryGetValue((branchId, membershipId, action), out attribution!);
    }

    public bool TryGetMessage(Guid branchId, Guid messageId, out ActivityTurnAttribution attribution)
    {
        if (messageId == Guid.Empty)
        {
            attribution = default!;
            return false;
        }
        return messageAttributions.TryGetValue((branchId, messageId), out attribution!);
    }

    public bool TryGetActivity(Guid branchId, string activityId, out ActivityTurnAttribution attribution)
    {
        if (string.IsNullOrEmpty(activityId))
        {
            attribution = default!;
            return false;
        }
        return activityAttributions.TryGetValue((branchId, activityId), out attribution!);
    }

    public bool TryGetBackgroundTask(Guid branchId, Guid membershipId, string sessionKey, string taskId, out ActivityTurnAttribution attribution)
    {
        var session = sessionKey?.Trim();
        var task = taskId?.Trim();
        if (membershipId == Guid.Empty || string.IsNullOrEmpty(session) || string.IsNullOrEmpty(task))
        {
            attribution = default!;
            return false;
        }
        return backgroundAttributions.TryGetValue((branchId, membershipId, session, task), out attribution!);
    }

    /// <summary>Returns all confirmed turn attributions cached for the given branch (deduplicated by logical key).</summary>
    public IReadOnlyList<ActivityTurnAttribution> GetConfirmedTurns(Guid branchId) =>
        turnAttributions.Where(entry => entry.Key.BranchId == branchId).Select(entry => entry.Value).ToArray();

    /// <summary>Registers a confirmed turn attribution for the exact <c>(branchId, membershipId, actionId)</c> key.</summary>
    public void SetTurnAttribution(
        Guid? branchId,
        Guid membershipId,
        Guid agentId,
        string actionId,
        Guid? sourceMessageId,
        Guid? anchorMessageId,
        Guid? sourceEventId = null)
    {
        var action = NormalizeAction(actionId);
        if (membershipId == Guid.Empty || agentId == Guid.Empty || action is null) return;
        turnAttributions.TryAdd(
            (branchId ?? Guid.Empty, membershipId, action),
            new ActivityTurnAttribution(membershipId, agentId, action, sourceEventId ?? Guid.Empty, sourceMessageId, anchorMessageId));
    }

    /// <summary>Registers a confirmed message attribution (<c>ActivityAttributionPage.Messages</c>); insert-only.</summary>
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
        var action = NormalizeAction(actionId) ?? string.Empty;
        var attribution = new ActivityTurnAttribution(membershipId, agentId, action, sourceEventId ?? Guid.Empty, sourceMessageId, anchorMessageId);
        messageAttributions.TryAdd((branchId ?? Guid.Empty, messageId), attribution);
        if (membershipId != Guid.Empty && !string.IsNullOrEmpty(action))
            turnAttributions.TryAdd((branchId ?? Guid.Empty, membershipId, action), attribution);
    }

    /// <summary>Registers a confirmed background-task attribution for the exact <c>(branchId, membershipId, sessionKey, taskId)</c> key; insert-only.</summary>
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
        var session = sessionKey?.Trim();
        var task = taskId?.Trim();
        if (membershipId == Guid.Empty || string.IsNullOrEmpty(session) || string.IsNullOrEmpty(task)) return;
        var action = NormalizeAction(actionId) ?? string.Empty;
        backgroundAttributions.TryAdd(
            (branchId ?? Guid.Empty, membershipId, session, task),
            new ActivityTurnAttribution(membershipId, agentId, action, sourceEventId ?? Guid.Empty, sourceMessageId, anchorMessageId));
    }

    public void ClearBranch(Guid? branchId)
    {
        var key = branchId ?? Guid.Empty;
        foreach (var entry in turnAttributions.Keys.Where(pair => pair.BranchId == key).ToArray())
            turnAttributions.Remove(entry);
        foreach (var entry in messageAttributions.Keys.Where(pair => pair.BranchId == key).ToArray())
            messageAttributions.Remove(entry);
        foreach (var entry in activityAttributions.Keys.Where(pair => pair.BranchId == key).ToArray())
            activityAttributions.Remove(entry);
        foreach (var entry in backgroundAttributions.Keys.Where(pair => pair.BranchId == key).ToArray())
            backgroundAttributions.Remove(entry);
    }

    public void ClearAll()
    {
        turnAttributions.Clear();
        messageAttributions.Clear();
        activityAttributions.Clear();
        backgroundAttributions.Clear();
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
        var membershipId = member.MembershipId ?? Guid.Empty;
        var activeActionId = ActiveActionOf(group, member);

        // 1. Live ActiveTurn with an explicit ActionId: ONLY accept confirmed attribution for this exact
        //    (branch, membership, activeActionId). Never fall back to an earlier round or latest thread!
        if (activeActionId is not null)
        {
            if (membershipId != Guid.Empty
                && turnAttributions.TryGetValue((branchKey, membershipId, activeActionId), out var byTurn))
            {
                return ProjectStored(byTurn, byId, group);
            }

            foreach (var pending in pendingInteractions)
            {
                if (pending.MessageId != Guid.Empty
                    && messageAttributions.TryGetValue((branchKey, pending.MessageId), out var byPending)
                    && byPending.MembershipId == membershipId
                    && string.Equals(NormalizeAction(byPending.ActionId), activeActionId, StringComparison.Ordinal))
                {
                    return ProjectStored(byPending, byId, group);
                }
            }

            return new FriendTurnAttribution(
                AnchorRootMessageId: null,
                SourceMessageId: null,
                ActionId: activeActionId,
                MembershipId: membershipId == Guid.Empty ? null : membershipId,
                AgentId: member.AgentId,
                IsConfirmed: false);
        }

        // 2. Actively working without an ActionId: do not attach unattributed live work to an old thread.
        var isWorkingWithoutAction = member.Receiver.IsResponding || activityRow?.IsWorking == true;
        if (isWorkingWithoutAction)
        {
            foreach (var pending in pendingInteractions)
            {
                if (pending.MessageId != Guid.Empty
                    && messageAttributions.TryGetValue((branchKey, pending.MessageId), out var byPending))
                {
                    return ProjectStored(byPending, byId, group);
                }
            }

            return new FriendTurnAttribution(
                AnchorRootMessageId: null,
                MembershipId: membershipId == Guid.Empty ? null : membershipId,
                AgentId: member.AgentId,
                IsConfirmed: false);
        }

        // 3. Priority pending interaction card with confirmed attribution or explicit wire thread.
        foreach (var pending in pendingInteractions)
        {
            if (pending.MessageId != Guid.Empty
                && messageAttributions.TryGetValue((branchKey, pending.MessageId), out var byPending))
            {
                return ProjectStored(byPending, byId, group);
            }
        }

        foreach (var pending in pendingInteractions)
        {
            var threadRoot = FindThreadRootContainingMessage(group, pending.MessageId);
            if (threadRoot is not null)
                return new FriendTurnAttribution(threadRoot, pending.MessageId, AgentId: member.AgentId, MembershipId: member.MembershipId, IsConfirmed: true);
        }

        // 4. LastOutcome with confirmed attribution when newer than the friend's latest loaded message (e.g. finished/stopped without new text).
        var lastOutcomeAction = NormalizeAction(member.Receiver.LastOutcome?.ActionId);
        ActivityTurnAttribution? confirmedOutcome = null;
        if (membershipId != Guid.Empty && lastOutcomeAction is not null
            && turnAttributions.TryGetValue((branchKey, membershipId, lastOutcomeAction), out var outcomeAttr))
        {
            confirmedOutcome = outcomeAttr;
            if (friendMessages.Count == 0 || member.Receiver.LastOutcome!.At > friendMessages[^1].CreatedAt)
                return ProjectStored(outcomeAttr, byId, group);
        }

        // 5. Confirmed message attribution on the friend's latest loaded message.
        if (friendMessages.Count > 0 && friendMessages[^1].MessageId is { } latestMsgId
            && messageAttributions.TryGetValue((branchKey, latestMsgId), out var byMsg))
        {
            return ProjectStored(byMsg, byId, group);
        }

        if (confirmedOutcome is not null && friendMessages.Count == 0)
            return ProjectStored(confirmedOutcome, byId, group);

        // 6. Explicit wire-graph ParentMessageId / ReplyToMessageId on the friend's latest message
        //    (covers direct thread replies on older Hubs without backend attribution; never guesses by timestamp).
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

        // 7. Unattributed / legacy / older Hub record: stay at real chronological position.
        return new FriendTurnAttribution(null, MembershipId: membershipId == Guid.Empty ? null : membershipId, AgentId: member.AgentId);
    }

    public FriendTurnAttribution? ResolveMessageAttribution(GroupViewModel group, MessageItemViewModel message)
    {
        var branchKey = BranchKeyOf(group);
        var byId = BuildMessageIndex(group);

        if (message.MessageId is { } msgId && messageAttributions.TryGetValue((branchKey, msgId), out var stored))
            return ProjectStored(stored, byId, group);

        if (message.ParentMessageId is { } parentId)
        {
            var rootId = TraceToExistingTopLevelRoot(parentId, byId, group);
            if (rootId is not null)
                return new FriendTurnAttribution(rootId, message.ReplyToMessageId ?? parentId, AgentId: message.Author?.AgentId, MembershipId: message.Author?.MembershipId, IsConfirmed: true);
        }

        if (message.ReplyToMessageId is { } replyToId)
        {
            var rootId = TraceToExistingTopLevelRoot(replyToId, byId, group);
            if (rootId is not null)
                return new FriendTurnAttribution(rootId, replyToId, AgentId: message.Author?.AgentId, MembershipId: message.Author?.MembershipId, IsConfirmed: true);
        }

        return null;
    }

    public FriendTurnAttribution? ResolveMessageAttribution(GroupViewModel group, Guid messageId)
    {
        if (messageId == Guid.Empty) return null;
        var branchKey = BranchKeyOf(group);
        if (!messageAttributions.TryGetValue((branchKey, messageId), out var stored))
            return null;
        return ProjectStored(stored, BuildMessageIndex(group), group);
    }

    public Guid? ResolveMessageAnchor(GroupViewModel group, MessageItemViewModel message) =>
        ResolveMessageAttribution(group, message)?.AnchorRootMessageId;

    public FriendTurnAttribution? ResolveBackgroundTaskAttribution(GroupViewModel group, BackgroundTaskItemViewModel task)
    {
        var branchKey = BranchKeyOf(group);
        var source = task.Row.Source;
        if (branchKey != Guid.Empty && source.BranchId != branchKey)
            return null;

        var membershipId = source.MembershipId;
        var sessionKey = source.SessionKey?.Trim() ?? string.Empty;
        var rawTaskId = source.Task.Id?.Trim() ?? string.Empty;
        if (membershipId == Guid.Empty)
            return null;

        var byId = BuildMessageIndex(group);

        if (!string.IsNullOrEmpty(sessionKey) && !string.IsNullOrEmpty(rawTaskId)
            && backgroundAttributions.TryGetValue((branchKey, membershipId, sessionKey, rawTaskId), out var exact))
        {
            return ProjectStored(exact, byId, group);
        }

        // Only allow operation-message evidence when confirmed for the SAME branch and membership (never cross-member).
        if (source.Task.Operations is { Count: > 0 } operations)
        {
            foreach (var op in operations)
            {
                if (op.MessageId is not { } opMsgId || opMsgId == Guid.Empty) continue;
                if (messageAttributions.TryGetValue((branchKey, opMsgId), out var opStored)
                    && opStored.MembershipId == membershipId)
                {
                    return ProjectStored(opStored, byId, group);
                }
            }
        }

        return null;
    }

    public IReadOnlyList<OldRoundBackgroundAttachment> ResolveOldRoundBackgroundTasks(
        GroupViewModel group,
        IReadOnlyDictionary<Guid, Guid?> currentAnchors,
        IReadOnlyDictionary<Guid, string?> currentActionIds)
    {
        if (group.Background.Items.Count == 0) return [];
        var attachments = new List<OldRoundBackgroundAttachment>();

        foreach (var task in group.Background.Items)
        {
            if (!task.IsLiveRunning) continue;
            var taskAttr = ResolveBackgroundTaskAttribution(group, task);
            if (taskAttr?.AnchorRootMessageId is not { } taskRoot) continue;

            var agentId = task.Owner.AgentId;
            var sameAnchor = currentAnchors.TryGetValue(agentId, out var activeAnchor) && activeAnchor == taskRoot;
            var taskAction = NormalizeAction(taskAttr.ActionId);
            var hasDifferentAction = currentActionIds.TryGetValue(agentId, out var activeAction)
                && taskAction is not null
                && !string.IsNullOrEmpty(activeAction)
                && !string.Equals(taskAction, activeAction, StringComparison.Ordinal);

            if (sameAnchor && !hasDifferentAction)
                continue;

            attachments.Add(new OldRoundBackgroundAttachment(taskRoot, agentId, task));
        }

        return attachments;
    }

    internal static string? ActiveActionOf(GroupViewModel group, MemberViewModel member)
    {
        var fromReceiver = NormalizeAction(member.Receiver.ActiveTurn?.ActionId);
        if (fromReceiver is not null) return fromReceiver;
        if (member.MembershipId is { } membershipId && group.TurnControls is { } controls)
        {
            var fromTarget = controls.Targets.FirstOrDefault(target => target.View.MembershipId == membershipId)?.View.ActiveTurn.ActionId;
            return NormalizeAction(fromTarget);
        }
        return null;
    }

    private static FriendTurnAttribution ProjectStored(
        ActivityTurnAttribution stored,
        IReadOnlyDictionary<Guid, MessageItemViewModel> byId,
        GroupViewModel group)
    {
        var action = NormalizeAction(stored.ActionId);
        var sourceEvent = stored.SourceEventId == Guid.Empty ? (Guid?)null : stored.SourceEventId;
        var membership = stored.MembershipId == Guid.Empty ? (Guid?)null : stored.MembershipId;
        var agent = stored.AgentId == Guid.Empty ? (Guid?)null : stored.AgentId;

        if (stored.AnchorMessageId is null)
        {
            return new FriendTurnAttribution(
                AnchorRootMessageId: null,
                SourceMessageId: stored.SourceMessageId,
                ActionId: action,
                MembershipId: membership,
                AgentId: agent,
                SourceEventId: sourceEvent,
                UnloadedAnchorMessageId: null,
                IsConfirmed: true);
        }

        var loadedRoot = ResolveVisibleAnchor(stored.AnchorMessageId, byId, group);
        return new FriendTurnAttribution(
            AnchorRootMessageId: loadedRoot,
            SourceMessageId: stored.SourceMessageId,
            ActionId: action,
            MembershipId: membership,
            AgentId: agent,
            SourceEventId: sourceEvent,
            UnloadedAnchorMessageId: loadedRoot is null ? stored.AnchorMessageId : null,
            IsConfirmed: true);
    }

    /// <summary>
    /// Resolves an authoritative <c>AnchorMessageId</c> to the exact visible user message/reply row when it is
    /// currently visible in the chat stream (so replying inside an expanded thread anchors the new round right
    /// below that reply), falling back to its loaded top-level root when the reply is folded.
    /// </summary>
    private static Guid? ResolveVisibleAnchor(
        Guid? anchorMessageId,
        IReadOnlyDictionary<Guid, MessageItemViewModel> byId,
        GroupViewModel group)
    {
        if (anchorMessageId is not { } id || id == Guid.Empty) return null;
        if (HasTopLevelAnchor(group, id)) return id;
        foreach (var thread in EnumerateThreads(group))
        {
            if (thread.Root.IsThreadExpanded
                && thread.Replies.OfType<MessageItemViewModel>().Any(reply => reply.MessageId == id))
            {
                return id;
            }
        }
        return TraceToExistingTopLevelRoot(id, byId, group);
    }

    internal static IEnumerable<ThreadViewModel> EnumerateThreads(GroupViewModel group)
    {
        var seen = new HashSet<ThreadViewModel>(ReferenceEqualityComparer.Instance);
        foreach (var thread in group.InlineThreads)
        {
            if (seen.Add(thread)) yield return thread;
        }
        foreach (var msg in group.Items.OfType<MessageItemViewModel>())
        {
            if (msg.InlineThread is { } thread && seen.Add(thread))
                yield return thread;
        }
    }

    private static Dictionary<Guid, MessageItemViewModel> BuildMessageIndex(GroupViewModel group)
    {
        var index = new Dictionary<Guid, MessageItemViewModel>();
        foreach (var item in group.Items)
        {
            if (item is MessageItemViewModel { MessageId: { } id } msg)
                index[id] = msg;
        }
        foreach (var thread in EnumerateThreads(group))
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
        foreach (var thread in EnumerateThreads(group))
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
