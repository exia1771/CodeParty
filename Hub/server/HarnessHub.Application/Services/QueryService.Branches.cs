using System.Globalization;
using System.Text;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Branches;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Branch list and the @branch transcript read (docs/contracts/conversation-branches.md §6–§7).</summary>
public sealed partial class QueryService
{
    public async Task<ConversationBranchesView> GetConversationBranchesAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        return ConversationBranches.ListView(session, project, clock.UtcNow, includeWorkspace: accessor.Current.IsAdmin);
    }

    /// <summary>
    /// The message itself is the grant: only the branches it references, only their public messages written before it.
    /// Read-only; nothing is acknowledged or recorded, so a crash replay reads the same text.
    /// </summary>
    public async Task<MessageBranchContextView> GetMessageBranchContextAsync(Guid projectId, Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        var reference = ConversationBranches.VisibleMessages(session).SingleOrDefault(item => item.Id == messageId && item.ProjectId == projectId)
            ?? throw Fail.NotFound("Message");
        var branchIds = reference.ContextBranchIds ?? [];
        if (branchIds.Count == 0)
            return new MessageBranchContextView { ProjectId = projectId, MessageId = messageId, Items = [] };

        var creations = MessageCreations(session, projectId);
        var referenceSeq = creations.Where(row => row.Message.Id == messageId).Select(row => (long?)row.Seq).SingleOrDefault()
            ?? throw Fail.NotFound("Message");
        var referenceBranch = session.QueryNoTracking<ConversationBranch>()
            .SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == reference.BranchId);
        var hasSideQuestionAnchor = false;
        long? sideQuestionAnchorSeq = null;
        if (referenceBranch is { IsSideQuestion: true, SideQuestionSourceBranchId: { } sourceBranchId, SideQuestionSourceMessageId: { } anchorMessageId }
            && branchIds.Contains(sourceBranchId))
        {
            var isFirstInBranch = !(from message in session.QueryNoTracking<Message>()
                                    join created in session.QueryNoTracking<EventRecord>() on message.Id equals created.EntityId
                                    where message.ProjectId == projectId && message.BranchId == reference.BranchId
                                          && created.ProjectId == projectId && created.Type == "message.created"
                                          && created.Seq < referenceSeq
                                    select message.Id).Any();
            if (isFirstInBranch)
            {
                hasSideQuestionAnchor = true;
                sideQuestionAnchorSeq = creations
                    .Where(row => row.Message.BranchId == sourceBranchId && row.Message.Id == anchorMessageId)
                    .Select(row => (long?)row.Seq)
                    .SingleOrDefault();
            }
        }
        var budget = ConversationBranchLimits.BranchContextChars / branchIds.Count;
        var branches = session.QueryNoTracking<ConversationBranch>()
            .Where(branch => branch.ProjectId == projectId && branchIds.Contains(branch.BranchId))
            .ToDictionary(branch => branch.BranchId);
        var items = new List<BranchContextItemView>(branchIds.Count);
        foreach (var branchId in branchIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!branches.TryGetValue(branchId, out var branch) || branch.DeletedAt is not null)
            {
                // Receivers require one item per referenced id in its original order. Never turn an
                // otherwise valid current message into BRANCH_CONTEXT_INVALID after deleting its source.
                items.Add(new BranchContextItemView { BranchId = branchId, Title = "已删除的会话",
                    Transcript = "该会话已删除，内容不可用。", MessageCount = 0, IncludedMessageCount = 0, Truncated = false });
                continue;
            }
            if (hasSideQuestionAnchor && branchId == referenceBranch!.SideQuestionSourceBranchId)
            {
                if (sideQuestionAnchorSeq is not { } anchorSeq)
                {
                    items.Add(new BranchContextItemView
                    {
                        BranchId = branchId,
                        Title = branch.Title,
                        Transcript = string.Empty,
                        MessageCount = 0,
                        IncludedMessageCount = 0,
                        Truncated = false
                    });
                    continue;
                }
                var anchorEligible = creations.Where(row => row.Message.BranchId == branchId && row.Seq <= anchorSeq && row.Seq < referenceSeq);
                var anchorTotal = anchorEligible.Count();
                var anchorNewest = anchorEligible.OrderByDescending(row => row.Seq).Take(ConversationBranchLimits.BranchContextMessages)
                    .Select(row => row.Message).ToList();
                var (anchorTranscript, anchorIncluded, anchorTruncated) = RenderBranchTranscript(session, anchorNewest, anchorTotal, budget);
                items.Add(new BranchContextItemView
                {
                    BranchId = branchId,
                    Title = branch.Title,
                    Transcript = anchorTranscript,
                    MessageCount = anchorTotal,
                    IncludedMessageCount = anchorIncluded,
                    Truncated = anchorTruncated
                });
                continue;
            }
            var eligible = creations.Where(row => row.Message.BranchId == branchId && row.Seq < referenceSeq);
            var total = eligible.Count();
            var newest = eligible.OrderByDescending(row => row.Seq).Take(ConversationBranchLimits.BranchContextMessages)
                .Select(row => row.Message).ToList();
            var (transcript, included, truncated) = RenderBranchTranscript(session, newest, total, budget);
            items.Add(new BranchContextItemView
            {
                BranchId = branchId,
                Title = branch.Title,
                Transcript = transcript,
                MessageCount = total,
                IncludedMessageCount = included,
                Truncated = truncated
            });
        }

        return new MessageBranchContextView { ProjectId = projectId, MessageId = messageId, Items = items };
    }

    /// <summary>
    /// §7.3: whole entries from the newest backwards while they fit; an omission line when older ones are left out;
    /// a single newest entry larger than the budget keeps only its tail after "…".
    /// </summary>
    internal static (string Transcript, int Included, bool Truncated) RenderBranchTranscript(
        Abstractions.IDataSession session, IReadOnlyList<Message> newestFirst, int total, int budget)
    {
        if (newestFirst.Count == 0) return (string.Empty, 0, false);
        var replyTargets = newestFirst.Where(message => message.ParentMessageId is not null)
            .Select(message => message.ReplyToMessageId ?? message.ParentMessageId!.Value).Distinct().ToArray();
        var targetAuthors = session.QueryNoTracking<Message>().Where(message => replyTargets.Contains(message.Id))
            .Select(message => new { message.Id, message.AuthorAgentId }).ToList()
            .ToDictionary(item => item.Id, item => item.AuthorAgentId);
        var agentIds = newestFirst.Select(message => message.AuthorAgentId).Concat(targetAuthors.Values)
            .Where(id => id is not null).Select(id => id!.Value).Distinct().ToArray();
        var names = session.QueryNoTracking<Agent>().Where(agent => agentIds.Contains(agent.Id)).ToDictionary(agent => agent.Id, agent => agent.Name);
        var messageIds = newestFirst.Select(message => message.Id).ToArray();
        var attachments = session.QueryNoTracking<MessageAttachment>().Where(item => messageIds.Contains(item.MessageId)).ToList()
            .GroupBy(item => item.MessageId).ToDictionary(group => group.Key, group => group.OrderBy(item => item.Ordinal).ToList());

        string Author(Guid? agentId) => agentId is null ? "用户" : names.GetValueOrDefault(agentId.Value) ?? "好友";
        string Entry(Message message)
        {
            var text = new StringBuilder();
            if (message.ParentMessageId is { } root)
            {
                var target = message.ReplyToMessageId ?? root;
                text.Append("  ↳ 回复 ").Append(targetAuthors.TryGetValue(target, out var targetAuthor) ? Author(targetAuthor) : "用户").Append(": ");
            }
            text.Append('[').Append(message.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC] ")
                .Append(Author(message.AuthorAgentId)).Append(": ");
            if (message.Kind != "text") text.Append("[卡片]");
            text.Append(message.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\n  ", StringComparison.Ordinal));
            foreach (var attachment in attachments.GetValueOrDefault(message.Id) ?? [])
                text.Append(" [附件: ").Append(attachment.Name).Append(" (").Append(attachment.Kind).Append(", ")
                    .Append(attachment.MediaType).Append(", ").Append(Size(attachment.ByteSize)).Append(")]");
            return text.ToString();
        }

        static string Omitted(int count) => $"（较早的 {count} 条消息已省略）";
        int HeaderCost(int omitted) => omitted > 0 ? Omitted(omitted).Length + 1 : 0;

        var entries = newestFirst.Select(Entry).ToList();
        var kept = new List<string>();
        var used = 0;
        foreach (var entry in entries)
        {
            var cost = entry.Length + (kept.Count > 0 ? 1 : 0);
            if (used + cost + HeaderCost(total - kept.Count - 1) > budget) break;
            kept.Add(entry);
            used += cost;
        }

        var cut = false;
        if (kept.Count == 0)
        {
            var available = Math.Max(0, budget - HeaderCost(total - 1) - 1);
            var newest = entries[0];
            var start = newest.Length - available;
            if (start < newest.Length && char.IsLowSurrogate(newest[start])) start++;
            kept.Add("…" + newest[start..]);
            cut = true;
        }

        kept.Reverse();
        var omittedCount = total - kept.Count;
        var body = string.Join("\n", kept);
        return (omittedCount > 0 ? Omitted(omittedCount) + "\n" + body : body, kept.Count, cut || omittedCount > 0);
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / (1024d * 1024d)).ToString("0.#", CultureInfo.InvariantCulture) + " MB"
    };
}
