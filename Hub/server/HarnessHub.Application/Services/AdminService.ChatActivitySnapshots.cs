using System.Text.Json;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    private static readonly JsonSerializerOptions SnapshotStoredOptions = new(HarnessJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
    };

    public async Task<ChatActivitySnapshotPage> GetChatActivitySnapshotsAsync(Guid projectId, Guid branchId,
        ChatActivitySnapshotQuery query, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        if (query is null || query.Turns is null || query.Turns.Count > ChatActivitySnapshotQuery.MaxReferences ||
            query.Limit is < 1 or > ChatActivitySnapshotQuery.MaxPageSize || query.BeforeSequence is <= 0 ||
            query.AfterSequence is < 0 || query.BeforeSequence != null && query.AfterSequence != null ||
            query.Turns.Any(row => row is null || row.MembershipId == Guid.Empty || ActivitySourceResolver.EventId(row.ActionId) is null))
            throw Fail.Validation("Invalid chat activity snapshot query.", "query");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        RequireBranch(session, projectId, branchId);
        var cutoff = session.QueryNoTracking<ConversationBranch>().Where(row =>
            row.ProjectId == projectId && row.BranchId == branchId).Select(row => row.HistoryClearedAfterSeq).Single();
        var events = session.QueryNoTracking<EventRecord>();
        var scope = session.QueryNoTracking<ChatActivityTurnRecord>().Where(row =>
            row.ProjectId == projectId && row.BranchId == branchId &&
            events.Any(evt => evt.ProjectId == projectId && evt.EventId == row.SourceEventId && evt.Seq > cutoff));
        var latest = scope.Select(row => (long?)row.Id).Max() ?? 0;
        List<ChatActivityTurnRecord> page = [];
        if (query.IncludeHistory)
        {
            var window = scope;
            if (query.BeforeSequence is { } before) window = window.Where(row => row.Id < before);
            if (query.AfterSequence is { } after) window = window.Where(row => row.Id > after);
            page = (query.AfterSequence is not null ? window.OrderBy(row => row.Id) : window.OrderByDescending(row => row.Id))
                .Take(query.Limit + 1).ToList();
        }
        var hasMore = page.Count > query.Limit;
        if (hasMore) page.RemoveAt(page.Count - 1);
        var next = page.Count > 0 ? (long?)page[^1].Id : null;
        var keys = page.Select(row => (row.MembershipId, row.SourceEventId))
            .Concat(query.Turns.Select(row => (row.MembershipId, SourceEventId: ActivitySourceResolver.EventId(row.ActionId)!.Value)))
            .Distinct().ToArray();
        var rows = page.ToDictionary(row => (row.MembershipId, row.SourceEventId));
        var requestedSources = query.Turns.Select(row => ActivitySourceResolver.EventId(row.ActionId)!.Value).Distinct().ToArray();
        var requestedMembers = query.Turns.Select(row => row.MembershipId).Distinct().ToArray();
        foreach (var row in scope.Where(row => requestedSources.Contains(row.SourceEventId) &&
            requestedMembers.Contains(row.MembershipId)).ToList())
            rows.TryAdd((row.MembershipId, row.SourceEventId), row);
        var resolver = new ActivitySourceResolver(session, projectId, branchId);
        var items = new List<ChatActivitySnapshotView>();
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observed = rows.GetValueOrDefault(key);
            var planRows = session.QueryNoTracking<TimelineActivityRecord>().Where(row =>
                row.ProjectId == projectId && row.BranchId == branchId && row.MembershipId == key.MembershipId &&
                row.SourceEventId == key.SourceEventId && row.Kind == "plan" &&
                (cutoff == 0 || row.FirstObservedEventSeq > cutoff)).OrderByDescending(row => row.Id).ToList();
            var plan = planRows.FirstOrDefault(row =>
                resolver.Delivered(row.MembershipId, row.AgentId, row.ConnectorId, key.SourceEventId) is not null);
            var usageRows = session.QueryNoTracking<ReceiverUsageEntryState>().Where(row =>
                row.ProjectId == projectId && row.BranchId == branchId && row.MembershipId == key.MembershipId &&
                row.SourceEventId == key.SourceEventId && row.ActivitySourceConfirmed)
                .OrderByDescending(row => row.ReceivedAt).ThenBy(row => row.EntryId)
                .Take(ChatActivitySnapshotQuery.MaxUsageSamplesPerTurn + 1).ToList()
                .Where(row => resolver.Delivered(row.MembershipId, row.AgentId, row.ConnectorId, key.SourceEventId) is not null).ToList();
            var usageHasMore = usageRows.Count > ChatActivitySnapshotQuery.MaxUsageSamplesPerTurn;
            if (usageHasMore) usageRows.RemoveAt(usageRows.Count - 1);
            var agent = observed?.AgentId ?? plan?.AgentId ?? usageRows.FirstOrDefault()?.AgentId;
            var connector = observed?.ConnectorId ?? plan?.ConnectorId ?? usageRows.FirstOrDefault()?.ConnectorId;
            if (agent is null || resolver.Delivered(key.MembershipId, agent.Value, connector, key.SourceEventId) is not { } source)
                continue;
            var anchors = observed is null ? null : ChatActivityTurns.DisplayAnchors(observed)
                .Where(anchor => resolver.VisibleMessage(anchor.MessageId) is { AuthorKind: "user" }).ToArray();
            items.Add(new ChatActivitySnapshotView
            {
                Attribution = resolver.Turn(key.MembershipId, agent.Value, source),
                DisplayAnchor = anchors?.LastOrDefault(),
                DisplayAnchors = anchors is { Length: > 0 } ? anchors : null,
                Sequence = observed?.Id,
                FirstStartedAt = observed?.FirstStartedAt,
                ObservedAt = observed?.ObservedAt,
                LastExecution = observed is { LastExecutionId: { } execution, LastExecutionStartedAt: { } started }
                    ? new() { ActionId = ReceiverKeys.ActionId(key.SourceEventId), ExecutionId = execution,
                        StartedAt = started, NativeProgressAt = observed.NativeProgressAt } : null,
                LastOutcome = observed is { LastOutcome: { } outcome, LastOutcomeAt: { } at }
                    ? new() { ActionId = ReceiverKeys.ActionId(key.SourceEventId), EventId = key.SourceEventId,
                        Outcome = outcome, At = at } : null,
                Plan = plan is null ? null : new(plan.ActivityId, plan.SessionTaskId, plan.PlanUpdatedAt, plan.StepsTotal,
                    plan.StepsCompleted, plan.StepsInProgress, ReadSnapshotJson<ReceiverWorkPlanEntry[]>(plan.PlanEntriesJson)),
                Context = query.IncludeContext ? ReadSnapshotJson<ReceiverRuntimeContext>(observed?.ContextJson) : null,
                Usage = usageRows.Select(row =>
                {
                    var usage = ReadSnapshotJson<ReceiverRuntimeUsage>(row.UsageJson);
                    return usage is null ? null : new ChatActivityUsageView(row.EntryId, row.OccurredAt, row.ObservedAt,
                        row.ModelId is { } model ? new() { ModelId = model, Provider = row.ModelProvider } : null,
                        usage, row.TurnDurationMs, ReadSnapshotJson<ReceiverOutputThroughput>(row.OutputThroughputJson),
                        ReadSnapshotJson<ReceiverCostEstimate>(row.CostJson));
                }).OfType<ChatActivityUsageView>().ToArray(),
                UsageHasMore = usageHasMore
            });
        }
        return new(projectId, branchId, items, hasMore, latest, next);
    }

    private static T? ReadSnapshotJson<T>(string? json) where T : class
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<T>(json, SnapshotStoredOptions); }
        catch (JsonException) { return null; }
    }
}
