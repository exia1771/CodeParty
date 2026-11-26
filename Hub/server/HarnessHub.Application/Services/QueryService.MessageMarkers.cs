using HarnessHub.Application.Errors;
using HarnessHub.Application.Mapping;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class QueryService
{
    public async Task<MessageMarkerPage> GetMessageMarkersAsync(
        Guid projectId, Guid? branchId, IReadOnlyList<Guid> rootIds, long? afterSequence, CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may read personal message marks.");
        if (rootIds.Count > MessageMarkerPage.MaxRoots) throw Fail.Validation("Too many message roots.", nameof(rootIds));
        if (afterSequence is < 0) throw Fail.Validation("Invalid marker sequence.", nameof(afterSequence));

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        var branch = branchId ?? project.ActiveBranchId;
        if (!session.QueryNoTracking<ConversationBranch>().Any(row => row.ProjectId == projectId && row.BranchId == branch && row.DeletedAt == null))
            throw Fail.NotFound("Conversation branch");
        if (rootIds.Count == 0) return new MessageMarkerPage([], null);

        var visible = ConversationBranches.VisibleMessages(session).Where(message =>
            message.ProjectId == projectId && message.BranchId == branch);
        var roots = visible.Where(message => message.ParentMessageId == null && rootIds.Contains(message.Id))
            .Select(message => message.Id).ToArray();
        if (roots.Length == 0) return new MessageMarkerPage([], null);

        var userMessages = visible.Where(message => message.AuthorAgentId == null).Select(message => (Guid?)message.Id);
        var callName = AuthorNames.UserCallName(session, project.TeamId);
        var needle = "@" + SelfMention.Name(callName);
        const int pageSize = 128;
        var after = afterSequence ?? 0;
        var candidates = MessageCreations(session, projectId).Where(row =>
            row.Seq > after && row.Message.BranchId == branch
            && (roots.Contains(row.Message.Id)
                || row.Message.ParentMessageId != null && roots.Contains(row.Message.ParentMessageId.Value))
            && (row.Message.AuthorAgentId == null || row.Message.Body.Contains(needle)
                || userMessages.Contains(row.Message.ReplyToMessageId ?? row.Message.ParentMessageId)));
        cancellationToken.ThrowIfCancellationRequested();
        var page = candidates.OrderBy(row => row.Seq).Take(pageSize + 1).Select(row => new
        {
            row.Seq,
            row.Message.Id,
            RootId = row.Message.ParentMessageId ?? row.Message.Id,
            row.Message.AuthorAgentId,
            row.Message.CreatedAt,
            CandidateText = row.Message.AuthorAgentId != null && row.Message.Body.Contains(needle) ? row.Message.Body : null,
            RepliesToSelf = userMessages.Contains(row.Message.ReplyToMessageId ?? row.Message.ParentMessageId)
        }).ToList();

        var markers = new List<MessageMarkerView>(Math.Min(page.Count, pageSize));
        foreach (var item in page.Take(pageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mentionsSelf = SelfMention.Matches(item.CandidateText, callName);
            if (item.AuthorAgentId is null || item.RepliesToSelf || mentionsSelf)
                markers.Add(new MessageMarkerView(item.Id, item.RootId, item.AuthorAgentId, item.CreatedAt, mentionsSelf, item.RepliesToSelf));
        }
        return new MessageMarkerPage(markers, page.Count > pageSize ? page[pageSize - 1].Seq : null);
    }
}
