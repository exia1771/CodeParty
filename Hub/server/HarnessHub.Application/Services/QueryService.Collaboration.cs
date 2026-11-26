using HarnessHub.Application.Errors;
using HarnessHub.Application.FreeCollaboration;
using HarnessHub.Application.Serialization;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Proposal and execution-approval cards; every group member may read them.</summary>
public sealed partial class QueryService
{
    public async Task<PageResult<ProposalView>> GetProposalsAsync(
        Guid projectId,
        string? state,
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(state) && !FreeCollaborationRules.ProposalStateValues.Contains(state))
        {
            throw Fail.Validation("state must be pending, confirmed, declined or withdrawn.", "state");
        }

        var (beforeAt, beforeId) = DecodeCardCursor(cursor);
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        var query = session.QueryNoTracking<TaskProposal>().Where(item => item.ProjectId == projectId);
        if (!string.IsNullOrEmpty(state))
        {
            query = query.Where(item => item.State == state);
        }

        var pageSize = options.PageSizeEffective;
        var ordered = query.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id);

        // Same tie handling as interactions: Guid ordering is resolved in memory.
        var rows = beforeAt is null
            ? ordered.Take(pageSize + 1).ToList()
            : ordered.Where(item => item.CreatedAt < beforeAt.Value).Take(pageSize + 1).ToList();
        if (beforeAt is not null)
        {
            var ties = query
                .Where(item => item.CreatedAt == beforeAt.Value)
                .ToList()
                .Where(item => item.Id.CompareTo(beforeId) < 0);
            rows = rows.Concat(ties).ToList();
        }

        rows = rows
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Take(pageSize + 1)
            .ToList();
        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var names = FreeCollaborationRules.AgentNames(
            session,
            rows.SelectMany(item => new[] { (Guid?)item.ProposerAgentId, item.SuggestedExecutorAgentId }).ToArray());
        var taskIds = rows.Where(item => item.TaskId != null).Select(item => item.TaskId!.Value).ToArray();
        var conversations = session.QueryNoTracking<Project>().Where(project => project.RootTaskId != null && taskIds.Contains(project.RootTaskId.Value))
            .ToDictionary(project => project.RootTaskId!.Value, project => project.Id);
        return new PageResult<ProposalView>
        {
            Items = rows.Select(item => FreeCollaborationRules.ToView(item, names) with
                { ConversationProjectId = item.TaskId is { } task ? conversations.GetValueOrDefault(task) is var scope && scope != Guid.Empty ? scope : null : null }).ToArray(),
            NextCursor = hasMore && rows.Count > 0 ? CursorCodec.Encode(rows[^1].CreatedAt, rows[^1].Id) : null
        };
    }

    public async Task<ProposalView> GetProposalAsync(
        Guid projectId,
        Guid proposalId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        var proposal = session.QueryNoTracking<TaskProposal>()
            .SingleOrDefault(item => item.Id == proposalId && item.ProjectId == projectId)
            ?? throw Fail.NotFound("Proposal");
        return FreeCollaborationRules.ToView(session, proposal);
    }

    public async Task<PageResult<ExecutionApprovalView>> GetExecutionApprovalsAsync(
        Guid projectId,
        string? state,
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(state) && !FreeCollaborationRules.ExecutionApprovalStateValues.Contains(state))
        {
            throw Fail.Validation("state must be pending, approved, rejected, withdrawn or closed.", "state");
        }

        var (beforeAt, beforeId) = DecodeCardCursor(cursor);
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        var query = session.QueryNoTracking<ExecutionApproval>().Where(item => item.ProjectId == projectId);
        if (!string.IsNullOrEmpty(state))
        {
            query = query.Where(item => item.State == state);
        }

        var pageSize = options.PageSizeEffective;
        var ordered = query.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id);
        var rows = beforeAt is null
            ? ordered.Take(pageSize + 1).ToList()
            : ordered.Where(item => item.CreatedAt < beforeAt.Value).Take(pageSize + 1).ToList();
        if (beforeAt is not null)
        {
            var ties = query
                .Where(item => item.CreatedAt == beforeAt.Value)
                .ToList()
                .Where(item => item.Id.CompareTo(beforeId) < 0);
            rows = rows.Concat(ties).ToList();
        }

        rows = rows
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Take(pageSize + 1)
            .ToList();
        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var names = FreeCollaborationRules.AgentNames(
            session,
            rows.Select(item => (Guid?)item.ExecutorAgentId).ToArray());
        var titles = FreeCollaborationRules.TaskTitles(session, rows.Select(item => item.TaskId).ToArray());
        return new PageResult<ExecutionApprovalView>
        {
            Items = rows.Select(item => FreeCollaborationRules.ToView(item, names, titles)).ToArray(),
            NextCursor = hasMore && rows.Count > 0 ? CursorCodec.Encode(rows[^1].CreatedAt, rows[^1].Id) : null
        };
    }

    public async Task<ExecutionApprovalView> GetExecutionApprovalAsync(
        Guid projectId,
        Guid approvalId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        var visibleProjectIds = VisibleTaskProjects(session, projectId).Keys.ToArray();
        var approval = session.QueryNoTracking<ExecutionApproval>()
            .SingleOrDefault(item => item.Id == approvalId && visibleProjectIds.Contains(item.ProjectId))
            ?? throw Fail.NotFound("Execution approval");
        return FreeCollaborationRules.ToView(session, approval);
    }

    private static (DateTimeOffset? At, Guid Id) DecodeCardCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return (null, default);
        }

        if (!CursorCodec.TryDecode(cursor, out var at, out var id))
        {
            throw new BusinessException(BusinessErrorCodes.InvalidCursor, "cursor is not a valid cursor.");
        }

        return (at, id);
    }
}
