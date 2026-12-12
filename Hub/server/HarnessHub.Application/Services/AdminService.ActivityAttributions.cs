using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<ActivityAttributionPage> GetActivityAttributionsAsync(Guid projectId, Guid branchId,
        ActivityAttributionQuery query, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        if (query is null || query.Turns is null || query.MessageIds is null || query.ActivityIds is null ||
            query.BackgroundTasks is null || query.Turns.Count > ActivityAttributionQuery.MaxReferencesPerKind ||
            query.MessageIds.Count > ActivityAttributionQuery.MaxReferencesPerKind ||
            query.ActivityIds.Count > ActivityAttributionQuery.MaxReferencesPerKind ||
            query.BackgroundTasks.Count > ActivityAttributionQuery.MaxReferencesPerKind ||
            query.Turns.Any(row => row is null || row.MembershipId == Guid.Empty || !ReceiverTurnControls.ValidAction(row.ActionId)) ||
            query.MessageIds.Any(id => id == Guid.Empty) ||
            query.ActivityIds.Any(id => string.IsNullOrEmpty(id) || id.Length > 64) ||
            query.BackgroundTasks.Any(row => row is null || row.MembershipId == Guid.Empty ||
                string.IsNullOrEmpty(row.SessionKey) || row.SessionKey.Length > ReceiverWorkLimits.MaxSessionKeyLength ||
                string.IsNullOrEmpty(row.TaskId) || row.TaskId.Length > ReceiverBackgroundTaskLimits.MaxIdLength))
            throw Fail.Validation("Invalid or excessive activity attribution references.", "query");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        RequireBranch(session, projectId, branchId);
        var resolver = new ActivitySourceResolver(session, projectId, branchId);
        var members = session.QueryNoTracking<ProjectMember>().Where(row => row.ProjectId == projectId &&
            (row.ScopeBranchId == null || row.ScopeBranchId == branchId)).ToDictionary(row => row.MembershipId);
        var turns = new List<ActivityTurnAttribution>();
        foreach (var reference in query.Turns.Distinct())
        {
            if (members.TryGetValue(reference.MembershipId, out var member) &&
                resolver.Delivered(member.MembershipId, member.AgentId, null, ActivitySourceResolver.EventId(reference.ActionId)!.Value) is { } source)
                turns.Add(resolver.Turn(member.MembershipId, member.AgentId, source));
        }
        var messages = new List<ActivityMessageAttribution>();
        foreach (var id in query.MessageIds.Distinct())
        {
            if (resolver.VisibleMessage(id) is { } message && resolver.MessageTurn(message) is { } link)
                messages.Add(new(id, link));
        }
        var activityIds = query.ActivityIds.Distinct().ToArray();
        var cutoff = session.QueryNoTracking<ConversationBranch>()
            .Where(row => row.ProjectId == projectId && row.BranchId == branchId).Select(row => row.HistoryClearedAfterSeq).Single();
        var activities = new List<ActivityItemAttribution>();
        var activityRows = session.QueryNoTracking<TimelineActivityRecord>().Where(row =>
            row.ProjectId == projectId && row.BranchId == branchId && activityIds.Contains(row.ActivityId) &&
            (cutoff == 0 || row.FirstObservedEventSeq > cutoff)).OrderByDescending(row => row.Id).ToList()
            .DistinctBy(row => row.ActivityId);
        foreach (var row in activityRows)
        {
            if (row.SourceEventId is { } eventId &&
                resolver.Delivered(row.MembershipId, row.AgentId, row.ConnectorId, eventId) is { } source)
                activities.Add(new(row.ActivityId, resolver.Turn(row.MembershipId, row.AgentId, source)));
        }
        var background = new List<ActivityBackgroundAttribution>();
        foreach (var reference in query.BackgroundTasks.Distinct())
        {
            var row = session.QueryNoTracking<ReceiverBackgroundTaskRecord>().SingleOrDefault(item =>
                item.ProjectId == projectId && item.BranchId == branchId && item.MembershipId == reference.MembershipId &&
                item.SessionKey == reference.SessionKey && item.TaskId == reference.TaskId);
            if (row?.SourceEventId is { } eventId &&
                resolver.Delivered(row.MembershipId, row.AgentId, null, eventId) is { } source)
                background.Add(new(reference, resolver.Turn(row.MembershipId, row.AgentId, source)));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(projectId, branchId, turns, messages, activities, background);
    }
}
