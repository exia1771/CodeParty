using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Mapping;
using HarnessHub.Application.Serialization;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class QueryService
{
    private sealed class CreationRow
    {
        public required Message Message { get; init; }
        public long Seq { get; init; }
        public int Scope { get; init; }
    }

    // These cursors are request bindings, never authorization credentials. No source text is stored.
    private sealed record HistoryCursor(int Version, string Kind, Guid Project, string? QueryHash,
        Guid? Target, Guid? Root, long Upper, long Boundary, string Direction);

    private static IQueryable<CreationRow> MessageCreations(IDataSession session, Guid projectId) =>
        from message in ConversationBranches.VisibleMessages(session)
        join created in session.QueryNoTracking<EventRecord>() on message.Id equals created.EntityId
        where message.ProjectId == projectId && created.ProjectId == projectId && created.Type == "message.created"
        select new CreationRow { Message = message, Seq = created.Seq };

    public Task<PageResult<MessageSearchHitView>> SearchMessagesAsync(
        Guid projectId, string query, string? cursor, CancellationToken cancellationToken = default) =>
        SearchBodyAsync(projectId, null, null, query, cursor, cancellationToken);

    public Task<PageResult<MessageSearchHitView>> SearchGlobalMessagesAsync(Guid projectId, Guid? viewedBranchId,
        IReadOnlyList<Guid> otherProjectIds, string query, string? cursor, CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.NotFound("Project");
        return SearchBodyAsync(projectId, viewedBranchId, otherProjectIds, query, cursor, cancellationToken);
    }

    private async Task<PageResult<MessageSearchHitView>> SearchBodyAsync(Guid projectId, Guid? viewedBranchId,
        IReadOnlyList<Guid>? otherProjectIds, string query, string? cursor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        SearchText.ValidateQuery(query);
        var kind = otherProjectIds is null ? "search" : "global-search";
        var hash = CanonicalJson.Sha256(query);
        var creations = MessageCreations(session, projectId);
        if (otherProjectIds is not null)
        {
            var ids = otherProjectIds.Append(projectId).Distinct().Order().ToArray();
            hash = CanonicalJson.Sha256($"{hash}/{viewedBranchId:N}/{string.Join(',', ids)}");
            creations = from message in ConversationBranches.VisibleMessages(session)
                        join project in session.QueryNoTracking<Project>() on message.ProjectId equals project.Id
                        join created in session.QueryNoTracking<EventRecord>() on message.Id equals created.EntityId
                        where ids.Contains(project.Id) && project.ArchivedAt == null && project.ConversationKind != "task"
                            && created.ProjectId == project.Id && created.Type == "message.created"
                        select new CreationRow
                        {
                            Message = message, Seq = created.Seq,
                            Scope = message.ProjectId != projectId ? 2 : message.BranchId == viewedBranchId ? 0 : 1
                        };
        }
        cancellationToken.ThrowIfCancellationRequested();
        var maximum = creations.Select(row => (long?)row.Seq).Max() ?? 0;
        var state = cursor is null ? null : ReadHistoryCursor(cursor);
        if (state is not null && (state.Kind != kind || state.Project != projectId ||
            state.QueryHash != hash || state.Target is not null || state.Root is not null || state.Direction != "older" ||
            state.Upper > maximum)) throw InvalidHistoryCursor();
        var upper = state?.Upper ?? maximum;
        var normalized = SearchText.FoldAscii(query);
        // SQLite lower() folds ASCII only. Contains becomes instr(), so % _ and backslash are literal.
        var matches = creations.Where(row => row.Seq <= upper && row.Message.Body.ToLower().Contains(normalized));
        if (state is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (otherProjectIds is null)
            {
                if (!matches.Any(row => row.Seq == state.Boundary)) throw InvalidHistoryCursor();
                matches = matches.Where(row => row.Seq < state.Boundary);
            }
            else
            {
                var scope = matches.Where(row => row.Seq == state.Boundary).Select(row => (int?)row.Scope).SingleOrDefault()
                    ?? throw InvalidHistoryCursor();
                matches = matches.Where(row => row.Scope > scope || row.Scope == scope && row.Seq < state.Boundary);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var ordered = otherProjectIds is null ? matches.OrderByDescending(row => row.Seq)
            : matches.OrderBy(row => row.Scope).ThenByDescending(row => row.Seq);
        var rows = ordered.Take(options.PageSizeEffective + 1).ToList();
        var hasMore = rows.Count > options.PageSizeEffective;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        cancellationToken.ThrowIfCancellationRequested();
        var names = SearchAuthorNames(session, rows.Select(row => row.Message).ToArray());
        var threadIds = rows.Select(row => row.Message.ParentMessageId ?? row.Message.Id).Distinct().ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        // One aggregate row per thread in this page; reply bodies and private thoughts are never loaded.
        var projects = rows.Select(row => row.Message.ProjectId).Distinct().ToArray();
        var replyCounts = threadIds.Length == 0 ? new Dictionary<(Guid, Guid), int>() : ConversationBranches.VisibleMessages(session)
            .Where(message => projects.Contains(message.ProjectId) && message.ParentMessageId != null && threadIds.Contains(message.ParentMessageId.Value))
            .GroupBy(message => new { message.ProjectId, message.ParentMessageId })
            .Select(group => new { group.Key.ProjectId, ThreadId = group.Key.ParentMessageId!.Value, Count = group.Count() })
            .ToDictionary(group => (group.ProjectId, group.ThreadId), group => group.Count);
        var branchIds = rows.Select(row => row.Message.BranchId).Distinct().ToArray();
        var titles = otherProjectIds is null || rows.Count == 0 ? null : session.QueryNoTracking<ConversationBranch>()
            .Where(branch => projects.Contains(branch.ProjectId) && branchIds.Contains(branch.BranchId))
            .ToDictionary(branch => (branch.ProjectId, branch.BranchId), branch => branch.Title);
        cancellationToken.ThrowIfCancellationRequested();
        var items = new List<MessageSearchHitView>(rows.Count);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = row.Message;
            var replyCount = replyCounts.GetValueOrDefault((message.ProjectId, message.ParentMessageId ?? message.Id));
            var (excerpt, start) = SearchText.Excerpt(message.Body, normalized);
            items.Add(new MessageSearchHitView
            {
                MessageId = message.Id, ProjectId = message.ProjectId, ParentMessageId = message.ParentMessageId,
                BranchTitle = titles?.GetValueOrDefault((message.ProjectId, message.BranchId)),
                HasThread = message.ParentMessageId is not null || replyCount > 0, ThreadReplyCount = replyCount,
                ThreadId = message.ParentMessageId ?? message.Id, AuthorAgentId = message.AuthorAgentId,
                AuthorName = names.Of(message),
                Kind = message.Kind, CreatedAt = message.CreatedAt, BranchId = message.BranchId, Excerpt = excerpt, MatchStart = start, MatchLength = query.Length
            });
        }
        return new PageResult<MessageSearchHitView>
        {
            Items = items,
            NextCursor = hasMore ? WriteHistoryCursor(new(1, kind, projectId, hash, null, null, upper, rows[^1].Seq, "older")) : null
        };
    }

    public async Task<MessageContextView> GetMessageContextAsync(Guid projectId, Guid messageId,
        bool openThread, string? cursor, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        var creations = MessageCreations(session, projectId);
        cancellationToken.ThrowIfCancellationRequested();
        var target = creations.SingleOrDefault(row => row.Message.Id == messageId) ?? throw Fail.NotFound("Message");
        var rootId = target.Message.ParentMessageId ?? (openThread ? messageId : (Guid?)null);
        cancellationToken.ThrowIfCancellationRequested();
        var root = rootId is null ? null : ConversationBranches.VisibleMessages(session)
            .SingleOrDefault(message => message.Id == rootId && message.ProjectId == projectId && message.ParentMessageId == null)
            ?? (rootId is null ? null : throw Fail.NotFound("Message"));
        cancellationToken.ThrowIfCancellationRequested();
        var maximum = creations.Select(row => (long?)row.Seq).Max() ?? 0;
        var state = cursor is null ? null : ReadHistoryCursor(cursor);
        if (state is not null && (state.Kind != "context" || state.Project != projectId || state.Target != messageId ||
            state.Root != rootId || state.QueryHash is not null || state.Upper > maximum || target.Seq > state.Upper))
            throw InvalidHistoryCursor();
        var upper = state?.Upper ?? maximum;
        // conversation-branches.md §4: the read-only window shows the target's own branch, whichever is active.
        var targetBranch = target.Message.BranchId;
        var scope = creations.Where(row => row.Seq <= upper && row.Message.BranchId == targetBranch);
        scope = rootId is null ? scope.Where(row => row.Message.ParentMessageId == null)
            : scope.Where(row => row.Message.ParentMessageId == rootId);
        cancellationToken.ThrowIfCancellationRequested();
        if (state is not null && !scope.Any(row => row.Seq == state.Boundary)) throw InvalidHistoryCursor();
        cancellationToken.ThrowIfCancellationRequested();
        List<CreationRow> rows;
        if (state is not null)
        {
            rows = state.Direction == "older"
                ? scope.Where(row => row.Seq < state.Boundary).OrderByDescending(row => row.Seq).Take(50).ToList()
                : scope.Where(row => row.Seq > state.Boundary).OrderBy(row => row.Seq).Take(50).ToList();
        }
        else if (rootId == messageId)
        {
            rows = scope.OrderByDescending(row => row.Seq).Take(50).ToList();
        }
        else
        {
            rows = scope.Where(row => row.Seq < target.Seq).OrderByDescending(row => row.Seq).Take(20).ToList();
            rows.Add(target);
            cancellationToken.ThrowIfCancellationRequested();
            rows.AddRange(scope.Where(row => row.Seq > target.Seq).OrderBy(row => row.Seq).Take(20).ToList());
        }
        rows.Sort((left, right) => left.Seq.CompareTo(right.Seq));
        cancellationToken.ThrowIfCancellationRequested();
        var messages = rows.Select(row => row.Message).ToList();
        if (root is not null) messages.Add(root);
        var names = SearchAuthorNames(session, messages);
        cancellationToken.ThrowIfCancellationRequested();
        var stats = LoadReplyStats(session, messages);
        cancellationToken.ThrowIfCancellationRequested();
        var attachments = LoadAttachments(session, messages);
        var cards = LoadHistoryCards(session, projectId,
            messages.Where(message => message.ParentMessageId is null).ToArray());
        MessageView View(Message message)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (count, last) = ReplyStatsOf(stats, message);
            return Projections.ToView(message, names.Of(message),
                count, last, AttachmentsOf(attachments, message)) with
            {
                DesktopInteraction = cards.GetValueOrDefault(message.Id)
            };
        }
        string? PageCursor(string direction)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rows.Count == 0) return null;
            var edge = direction == "older" ? rows[0].Seq : rows[^1].Seq;
            var exists = direction == "older" ? scope.Any(row => row.Seq < edge) : scope.Any(row => row.Seq > edge);
            return exists ? WriteHistoryCursor(new(1, "context", projectId, null, messageId, rootId, upper, edge, direction)) : null;
        }
        return new MessageContextView
        {
            ProjectId = projectId, TargetMessageId = messageId, IsThread = rootId is not null,
            Root = root is null ? null : View(root), Items = rows.Select(row => View(row.Message)).ToArray(),
            OlderCursor = PageCursor("older"), NewerCursor = PageCursor("newer")
        };
    }

    private static AuthorNames SearchAuthorNames(IDataSession session, IReadOnlyList<Message> messages) =>
        AuthorNames.Load(session, messages);

    private static string WriteHistoryCursor(HistoryCursor value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value));

    private static HistoryCursor ReadHistoryCursor(string value)
    {
        if (value.Length > 2048) throw InvalidHistoryCursor();
        try
        {
            var result = JsonSerializer.Deserialize<HistoryCursor>(Convert.FromBase64String(value));
            if (result is null || result.Version != 1 || result.Upper <= 0 || result.Boundary <= 0 ||
                result.Boundary > result.Upper || result.Direction is not ("older" or "newer")) throw InvalidHistoryCursor();
            return result;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException)
        {
            throw InvalidHistoryCursor();
        }
    }

    private static BusinessException InvalidHistoryCursor() => new(BusinessErrorCodes.InvalidCursor, "The history cursor is invalid for this request.");
}
