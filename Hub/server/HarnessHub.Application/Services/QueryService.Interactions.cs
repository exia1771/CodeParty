using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Interactions;
using HarnessHub.Application.Serialization;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class QueryService
{
    public async Task<PageResult<InteractionView>> GetInteractionsAsync(
        Guid projectId,
        string? state,
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        if (state is not (null or "" or InteractionStates.Pending or InteractionStates.Answered or InteractionStates.Closed))
        {
            throw Fail.Validation("state must be pending, answered or closed.", "state");
        }

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        DateTimeOffset? beforeAt = null;
        Guid beforeId = default;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!CursorCodec.TryDecode(cursor, out var decodedAt, out var decodedId))
            {
                throw new BusinessException(BusinessErrorCodes.InvalidCursor, "cursor is not a valid interaction cursor.");
            }

            beforeAt = decodedAt;
            beforeId = decodedId;
        }

        var query = session.QueryNoTracking<Interaction>().Where(item => item.ProjectId == projectId);
        var pageSize = options.PageSizeEffective;
        var ordered = query.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id);

        // Same tie handling as messages: Guid ordering is resolved in memory.
        var rows = beforeAt is null
            ? ordered.Take(pageSize + 1).ToList()
            : ordered.Where(item => item.CreatedAt < beforeAt.Value).Take(pageSize + 1).ToList();
        if (beforeAt is not null)
        {
            var ties = query
                .Where(item => item.CreatedAt == beforeAt.Value)
                .ToList()
                .Where(item => item.Id.CompareTo(beforeId) < 0);
            rows = rows
                .Concat(ties)
                .OrderByDescending(item => item.CreatedAt)
                .ThenByDescending(item => item.Id)
                .Take(pageSize + 1)
                .ToList();
        }

        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        // The state filter applies after read-time expiry, so a page can hold fewer items than its size.
        var now = clock.UtcNow;
        var items = rows
            .Select(item => Project(session, item, now))
            .Where(view => string.IsNullOrEmpty(state) || view.State == state)
            .ToArray();

        return new PageResult<InteractionView>
        {
            Items = items,
            NextCursor = hasMore && rows.Count > 0 ? CursorCodec.Encode(rows[^1].CreatedAt, rows[^1].Id) : null
        };
    }

    public async Task<InteractionView> GetInteractionAsync(
        Guid projectId,
        Guid interactionId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        var interaction = session.QueryNoTracking<Interaction>()
            .SingleOrDefault(item => item.Id == interactionId && item.ProjectId == projectId)
            ?? throw Fail.NotFound("Interaction");
        return Project(session, interaction, clock.UtcNow);
    }

    private Dictionary<Guid, InteractionView> LoadHistoryCards(IDataSession session, Guid projectId, IReadOnlyList<Message> messages)
    {
        if (!accessor.Current.IsAdmin) return [];
        var ids = messages.Where(message => message.Kind == "interaction" && message.InteractionId.HasValue)
            .Select(message => message.InteractionId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var rows = session.QueryNoTracking<Interaction>()
            .Where(item => item.ProjectId == projectId && ids.Contains(item.Id)).ToList();
        var now = clock.UtcNow;
        return rows.ToDictionary(item => item.MessageId, item => Project(session, item, now));
    }

    /// <summary>The answer goes to the local user and the requesting connector; the native reference only to the latter.</summary>
    private InteractionView Project(IDataSession session, Interaction interaction, DateTimeOffset now)
    {
        var principal = accessor.Current;
        var isRequester = !principal.IsAdmin && principal.ConnectorId == interaction.RequesterConnectorId;
        return InteractionRules.ToView(
            interaction,
            InteractionRules.StaleReason(session, interaction, now),
            includeResponse: principal.IsAdmin || isRequester,
            includeNativeRef: isRequester,
            approvalSessionState: NativeInteractionBindings.SessionState(session, interaction, now),
            operation: OperationInteractionBindings.ToView(session, interaction, now));
    }
}
