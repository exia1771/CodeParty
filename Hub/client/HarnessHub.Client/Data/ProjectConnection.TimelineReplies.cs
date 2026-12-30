using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

public sealed partial class ProjectConnection
{
    // Referenced messages outside the current page are quote targets, not paging anchors.
    private readonly Dictionary<Guid, MessageItemViewModel> timelineReferences = [];

    private MessageItemViewModel? ReferenceTarget(Guid id) =>
        group.FindTimelineMessage(id) ?? timelineReferences.GetValueOrDefault(id);

    private async Task LinkTimelineRepliesAsync(IReadOnlyList<MessageView> page)
    {
        var replies = page.Where(message => message.ParentMessageId is not null && InShownBranch(message))
            .Select(message => group.FindTimelineMessage(message.MessageId))
            .OfType<MessageItemViewModel>().ToList();
        if (replies.Count == 0) return;

        var missing = new HashSet<Guid>();
        foreach (var reply in replies)
        {
            if (reply.ParentMessageId is { } root && ReferenceTarget(root) is null) missing.Add(root);
            if (reply.ReplyToMessageId is { } target && ReferenceTarget(target) is null) missing.Add(target);
        }

        var version = activationVersion;
        var history = edge;
        if (!await FetchReferenceTargetsAsync(missing,
            () => version == activationVersion && ReferenceEquals(edge, history), ActivationToken)) return;

        foreach (var reply in replies)
        {
            if (reply.ParentMessageId is not { } rootId) continue;
            if (ReferenceTarget(rootId) is { ParentMessageId: null } root) reply.ChatRoot = root;
            if (reply.ReplyToMessageId is not { } targetId) continue;
            var target = ReferenceTarget(targetId);
            reply.ReplyToText = target is not null && (target.ParentMessageId ?? target.MessageId) == rootId
                ? Loc.F("Shell.0045", target.AuthorName, target.PreviewLine)
                : Loc.T("Chat.0505");
        }
    }

    private async Task LinkThreadRepliesAsync(ThreadViewModel thread, IEnumerable<MessageItemViewModel> items,
        Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        var replies = items.Where(reply => reply.ParentMessageId == thread.RootId
            && reply.ReplyToMessageId is not null && !reply.CanJumpToReplyQuote).ToList();
        if (replies.Count == 0) return;

        MessageItemViewModel? FindTarget(Guid id) => thread.FindReply(id) ?? ReferenceTarget(id);
        var missing = replies.Select(reply => reply.ReplyToMessageId!.Value)
            .Where(id => FindTarget(id) is null).ToHashSet();

        if (!await FetchReferenceTargetsAsync(missing,
            () => group.ContainsInlineThread(thread) && isCurrent(), cancellationToken)) return;

        foreach (var reply in replies)
        {
            if (reply.MessageId is not { } id || !ReferenceEquals(thread.FindReply(id), reply)) continue;
            if (FindTarget(reply.ReplyToMessageId!.Value) is { } target
                && target.ParentMessageId == thread.RootId)
                ThreadViewModel.SetReplyQuote(reply, target);
        }
    }

    private async Task<bool> FetchReferenceTargetsAsync(HashSet<Guid> missing, Func<bool> isCurrent,
        CancellationToken cancellationToken)
    {
        var generation = gateway.Generation;
        bool IsCurrent() => !cancellationToken.IsCancellationRequested && !Lifetime.IsCancellationRequested
            && generation == gateway.Generation && isCurrent();

        if (!IsCurrent()) return false;
        foreach (var ids in missing.Chunk(MaxFastBatchIds))
        {
            IReadOnlyList<MessageView> targets;
            try
            {
                (targets, _) = await FetchMessagesByIdsWithFallbackAsync(ids, generation, cancellationToken);
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception)
            {
                // A deleted target or a failed quote lookup must not hide the reply or fail the history page.
                targets = [];
            }
            if (!IsCurrent()) return false;

            foreach (var target in targets)
            {
                if (target.ProjectId != projectId || !InShownBranch(target) || !missing.Contains(target.MessageId)
                    || ReferenceTarget(target.MessageId) is not null) continue;
                var item = MapMessage(target);
                ApplyReferences(item, target);
                if (target.ParentMessageId is null)
                {
                    var tally = Tally(target.MessageId);
                    tally.Total ??= Math.Max(target.ReplyCount, tally.Seen.Count);
                    ApplyTally(item);
                }
                timelineReferences.Add(target.MessageId, item);
            }
        }

        return true;
    }
}
