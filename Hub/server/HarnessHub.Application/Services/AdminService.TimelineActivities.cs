using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<TimelineActivityPage> GetTimelineActivitiesAsync(Guid projectId, Guid branchId, TimelineActivityQuery query,
        CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        if (query is null || query.BeforeSequence is <= 0 || query.AfterSequence is < 0 ||
            (query.BeforeSequence is not null && query.AfterSequence is not null) ||
            query.Limit is < 1 or > TimelineActivityLimits.MaxPageSize)
            throw Fail.Validation("Invalid timeline activity sequence range or limit.", "query");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        RequireBranch(session, projectId, branchId);
        var cutoff = session.QueryNoTracking<ConversationBranch>()
            .Where(branch => branch.ProjectId == projectId && branch.BranchId == branchId)
            .Select(branch => branch.HistoryClearedAfterSeq).Single();
        var scope = session.QueryNoTracking<TimelineActivityRecord>()
            .Where(row => row.ProjectId == projectId && row.BranchId == branchId && (cutoff == 0 || row.FirstObservedEventSeq > cutoff));
        var latest = scope.Select(row => (long?)row.Id).Max() ?? 0;
        // Page immutable observations, not grouped logical IDs: a later observation may
        // arrive between two reads. The desktop upserts by ActivityId/Sequence. Neither
        // history pagination nor a forward batch can skip an unread sequence.
        var pageQuery = query.AfterSequence is { } after
            ? scope.Where(row => row.Id > after).OrderBy(row => row.Id)
            : (query.BeforeSequence is { } before ? scope.Where(row => row.Id < before) : scope).OrderByDescending(row => row.Id);
        var rows = pageQuery.Take(query.Limit + 1).ToList();
        cancellationToken.ThrowIfCancellationRequested();
        var hasMore = rows.Count > query.Limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        return new TimelineActivityPage(projectId, branchId, rows.Select(row => new TimelineActivityView
        {
            Sequence = row.Id, ActivityId = row.ActivityId, AgentId = row.AgentId, MembershipId = row.MembershipId, BranchId = row.BranchId,
            SessionKey = row.SessionKey, Kind = row.Kind, Subtype = row.Subtype, Summary = row.Summary, Status = row.Status,
            StartedAt = row.StartedAt, EndedAt = row.EndedAt, ObservedAt = row.ObservedAt, DurationMs = row.DurationMs,
            TimeSource = row.TimeSource, SessionTaskId = row.SessionTaskId, PlanEntryId = row.PlanEntryId, TurnKey = row.TurnKey,
            StepsTotal = row.StepsTotal, StepsCompleted = row.StepsCompleted, StepsInProgress = row.StepsInProgress, PlanUpdatedAt = row.PlanUpdatedAt
        }).ToArray(), hasMore, latest, rows.LastOrDefault()?.Id);
    }
}
