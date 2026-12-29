using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

public sealed partial class ProjectConnection
{
    /// <summary>Load a continuous part of the existing conversation; never splice a search window into it.</summary>
    public async Task<MessageNavigationTarget> EnsureMessageVisibleAsync(Guid messageId, CancellationToken cancellationToken)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        var token = source.Token;
        await WaitForBranchReloadAsync(token);
        var version = activationVersion;
        await historyGate.WaitAsync(token);
        try
        {
            VerifyNavigation(version, token);
            if (!loaded) throw new InvalidOperationException(Loc.T("Conn.0001"));
            // Reauthorize every click, even if an old search result or bubble is already in memory.
            var target = await gateway.QueryAsync((queries, ct) => queries.GetMessageAsync(projectId, messageId, ct), token);
            VerifyNavigation(version, token);
            // conversation-branches §4: never jump into (or silently switch to) another branch.
            if (!InShownBranch(target))
                throw new InvalidOperationException(Loc.F("Conn.0003", (target.BranchId is { } other ? branches.TitleOf(other) : null) ?? Loc.T("Conn.0002")));
            // A flat reply has its own location, even if its thread root is outside the loaded window.
            var direct = group.FlatMessageTimeline || group.FindTimelineMessage(messageId) is not null;
            var rootId = direct ? target.MessageId : target.ThreadId;
            var rootView = target.MessageId == rootId ? target :
                await gateway.QueryAsync((queries, ct) => queries.GetMessageAsync(projectId, rootId, ct), token);
            VerifyNavigation(version, token);
            if (target.ProjectId != projectId || rootView.ProjectId != projectId || !InShownBranch(rootView)
                || (!direct && rootView.ParentMessageId is not null))
                throw new InvalidOperationException(Loc.T("Conn.0004"));

            var cursors = new HashSet<string>(StringComparer.Ordinal);
            while (FindTimelineItem(rootId) is null)
            {
                VerifyNavigation(version, token);
                if (olderCursor is not { } cursor) throw new InvalidOperationException(Loc.T("Conn.0004"));
                if (!cursors.Add(cursor)) throw new InvalidOperationException(Loc.T("Conn.0005"));
                await LoadOlderCoreAsync(token, version);
            }
            var location = group.ResolveTimelineLocation(rootId) ?? throw new InvalidOperationException(Loc.T("Conn.0004"));
            var rootItem = location.Target;
            if (target.MessageId == rootId)
                return new MessageNavigationTarget(group, rootItem, null, location.Outer);

            // A special card can own a thread too; its plain root is used only inside the thread.
            var root = rootItem as MessageItemViewModel ?? MapMessage(rootView);
            await OpenThreadCoreAsync(root, token, version);
            VerifyNavigation(version, token);
            var thread = group.FindInlineThread(rootId) ?? throw new InvalidOperationException(Loc.T("Conn.0006"));
            thread.TimelineRoot = location.Outer;
            cursors.Clear();
            while (!thread.IsShown(messageId))
            {
                VerifyNavigation(version, token);
                if (!group.ContainsInlineThread(thread)) throw new OperationCanceledException(token);
                if (thread.OlderCursor is not { } cursor) throw new InvalidOperationException(Loc.T("Conn.0007"));
                if (!cursors.Add(cursor)) throw new InvalidOperationException(Loc.T("Conn.0005"));
                await LoadOlderRepliesCoreAsync(thread, token, version);
            }
            VerifyNavigation(version, token);
            var reply = thread.Replies.OfType<MessageItemViewModel>().FirstOrDefault(item => item.MessageId == messageId)
                ?? throw new InvalidOperationException(Loc.T("Conn.0007"));
            thread.Root.IsThreadFolded = false;
            return new MessageNavigationTarget(group, reply, thread, location.Outer);
        }
        finally { historyGate.Release(); }
    }

    private void VerifyNavigation(int version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Lifetime.IsCancellationRequested || suspended || version != activationVersion)
            throw new OperationCanceledException(cancellationToken);
    }

    private ChatItemViewModel? FindTimelineItem(Guid messageId) => group.ResolveTimelineLocation(messageId)?.Target;
}
