using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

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
            if (!loaded) throw new InvalidOperationException("会话仍在加载，请稍后重试");
            // Reauthorize every click, even if an old search result or bubble is already in memory.
            var target = await gateway.QueryAsync((queries, ct) => queries.GetMessageAsync(projectId, messageId, ct), token);
            VerifyNavigation(version, token);
            // conversation-branches §4: never jump into (or silently switch to) another branch.
            if (!InShownBranch(target))
                throw new InvalidOperationException($"这条消息在分支「{(target.BranchId is { } other ? branches.TitleOf(other) : null) ?? "其他分支"}」，请在历史窗口查看，或先切换到该分支");
            var rootId = target.ThreadId;
            var rootView = target.MessageId == rootId ? target :
                await gateway.QueryAsync((queries, ct) => queries.GetMessageAsync(projectId, rootId, ct), token);
            VerifyNavigation(version, token);
            if (target.ProjectId != projectId || rootView.ProjectId != projectId || rootView.ParentMessageId is not null)
                throw new InvalidOperationException("找不到此消息");

            var cursors = new HashSet<string>(StringComparer.Ordinal);
            while (FindTimelineItem(rootId) is null)
            {
                VerifyNavigation(version, token);
                if (olderCursor is not { } cursor) throw new InvalidOperationException("找不到此消息");
                if (!cursors.Add(cursor)) throw new InvalidOperationException("历史分页未推进，请重试");
                await LoadOlderCoreAsync(token, version);
            }
            var location = group.ResolveTimelineLocation(rootId) ?? throw new InvalidOperationException("找不到此消息");
            var rootItem = location.Target;
            if (target.MessageId == rootId)
                return new MessageNavigationTarget(group, rootItem, null, location.Outer);

            // A special card can own a thread too; its plain root is used only inside the thread.
            var root = rootItem as MessageItemViewModel ?? ContractMapping.ToMessage(rootView, FindMember, attachments);
            await OpenThreadCoreAsync(root, token, version);
            VerifyNavigation(version, token);
            var thread = group.FindInlineThread(rootId) ?? throw new InvalidOperationException("找不到此话题");
            thread.TimelineRoot = location.Outer;
            cursors.Clear();
            while (!thread.IsShown(messageId))
            {
                VerifyNavigation(version, token);
                if (!group.ContainsInlineThread(thread)) throw new OperationCanceledException(token);
                if (thread.OlderCursor is not { } cursor) throw new InvalidOperationException("找不到此回复");
                if (!cursors.Add(cursor)) throw new InvalidOperationException("历史分页未推进，请重试");
                await LoadOlderRepliesCoreAsync(thread, token, version);
            }
            VerifyNavigation(version, token);
            var reply = thread.Replies.OfType<MessageItemViewModel>().FirstOrDefault(item => item.MessageId == messageId)
                ?? throw new InvalidOperationException("找不到此回复");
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
