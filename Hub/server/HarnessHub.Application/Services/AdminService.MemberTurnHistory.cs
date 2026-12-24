using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<MemberTurnHistoryPage> GetMemberTurnHistoryAsync(Guid projectId, Guid branchId, Guid membershipId,
        MemberTurnHistoryQuery query, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        if (query is null || query.Limit is < 1 or > MemberTurnHistoryQuery.MaxPageSize)
            throw Fail.Validation("Invalid member turn history page size.", "limit");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var route = (from project in session.QueryNoTracking<Project>()
                     join branch in session.QueryNoTracking<ConversationBranch>() on project.Id equals branch.ProjectId
                     join member in session.QueryNoTracking<ProjectMember>() on project.Id equals member.ProjectId
                     join agent in session.QueryNoTracking<Agent>() on member.AgentId equals agent.Id
                     where project.Id == projectId && project.ArchivedAt == null && branch.BranchId == branchId &&
                           branch.DeletedAt == null && member.MembershipId == membershipId &&
                           (member.ScopeBranchId == null || member.ScopeBranchId == branchId) &&
                           agent.TeamId == project.TeamId && !agent.Archived
                     select new { project.TeamId, member.AgentId, branch.HistoryClearedAfterSeq }).SingleOrDefault()
            ?? throw Fail.NotFound("Project member");

        // Every connector of this exact membership counts. CoveredByRun prevents double counting in
        // aggregate dashboards, but does not invalidate a receiver's completed native turn here.
        var scope = session.QueryNoTracking<ReceiverUsageEntryState>().Where(row =>
            row.TeamId == route.TeamId && row.ProjectId == projectId && row.BranchId == branchId &&
            row.MembershipId == membershipId && row.AgentId == route.AgentId);
        if (route.HistoryClearedAfterSeq > 0)
        {
            // ReceiverUsageService sets ActivitySourceConfirmed only after verifying Delivered() for
            // this branch, membership, agent and connector. Report and completion times cannot prove visibility.
            var events = session.QueryNoTracking<EventRecord>();
            scope = scope.Where(row => row.ActivitySourceConfirmed && events.Any(evt =>
                evt.ProjectId == projectId && evt.EventId == row.SourceEventId && evt.Seq > route.HistoryClearedAfterSeq));
        }

        var total = scope.Count();
        var page = scope;
        if (query.Before is { } cursor)
        {
            // Look up the immutable ledger key inside the same visibility boundary. This also rejects
            // cursors from another member, another branch, or history cleared between page requests.
            if (cursor.Length != 97 || cursor[32] != ':' || !Guid.TryParseExact(cursor.AsSpan(0, 32), "N", out var connectorId))
                throw InvalidTurnCursor();
            var entryId = cursor[33..];
            var anchor = scope.Where(row => row.ConnectorId == connectorId && row.EntryId == entryId)
                .Select(row => new { Time = row.OccurredAt ?? row.ObservedAt, Connector = row.ConnectorId.ToString() })
                .SingleOrDefault() ?? throw InvalidTurnCursor();

            // SQLite stores GUIDs as text and does not translate Guid.CompareTo.
            page = scope.Where(row => (row.OccurredAt ?? row.ObservedAt) < anchor.Time ||
                (row.OccurredAt ?? row.ObservedAt) == anchor.Time && (string.Compare(row.EntryId, entryId) < 0 ||
                    row.EntryId == entryId && string.Compare(row.ConnectorId.ToString(), anchor.Connector) < 0));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var rows = page.OrderByDescending(row => row.OccurredAt ?? row.ObservedAt)
            .ThenByDescending(row => row.EntryId).ThenByDescending(row => row.ConnectorId)
            .Take(query.Limit + 1)
            .Select(row => new
            {
                row.ConnectorId, row.EntryId, row.OccurredAt, row.ObservedAt, row.ModelId, row.ModelProvider,
                row.UsageJson, row.TurnDurationMs, row.OutputThroughputJson, row.CostJson, row.SourceEventId,
                Proof = query.IncludeSnapshots && row.ActivitySourceConfirmed ? row.TurnSnapshotJson : null
            }).ToList();
        var visible = rows.Take(query.Limit).ToArray();
        var proofs = visible.Select(row => ReadSnapshotJson<StoredTurnSnapshot>(row.Proof)).ToArray();
        var keys = proofs.OfType<StoredTurnSnapshot>().Select(p => p.TimelineTurnKey).Distinct().ToArray();
        var messageIds = proofs.OfType<StoredTurnSnapshot>().SelectMany(p => p.MessageIds).Distinct().ToArray();
        var messages = messageIds.Length == 0 ? new Dictionary<Guid, string?>() :
            ConversationBranches.VisibleMessages(session).Where(m => m.ProjectId == projectId && m.BranchId == branchId &&
                m.Kind == "text" && messageIds.Contains(m.Id)).Select(m => new { m.Id, m.Body })
                .ToDictionary(m => m.Id, m => TimelineActivities.Preview(m.Body));

        // One delivery may start several native turns. Never join by the action or by wall time alone.
        // Read just this page's retained observations once, independently of usage/work sync order.
        List<TimelineActivityRecord> observations = keys.Length == 0 ? [] :
            session.QueryNoTracking<TimelineActivityRecord>().Where(a =>
                a.ProjectId == projectId && a.BranchId == branchId && a.MembershipId == membershipId &&
                a.AgentId == route.AgentId && a.SourceEventId != null && a.TurnKey != null && keys.Contains(a.TurnKey) &&
                (a.Kind == "plan" || a.Kind == "tool" && a.Subtype == ReceiverWorkItemKinds.Command) &&
                (route.HistoryClearedAfterSeq == 0 || a.FirstObservedEventSeq > route.HistoryClearedAfterSeq))
                .OrderBy(a => a.Id).ToList();
        var byTurn = observations.ToLookup(a => (a.ConnectorId, a.SourceEventId, a.TurnKey));
        var items = visible.Select((row, index) => new MemberTurnUsageView(row.ConnectorId,
            new ChatActivityUsageView(row.EntryId, row.OccurredAt, row.ObservedAt,
                row.ModelId is { } model ? new() { ModelId = model, Provider = row.ModelProvider } : null,
                ReadSnapshotJson<ReceiverRuntimeUsage>(row.UsageJson) ?? throw new InvalidOperationException("Unreadable turn usage."),
                row.TurnDurationMs, ReadSnapshotJson<ReceiverOutputThroughput>(row.OutputThroughputJson),
                ReadSnapshotJson<ReceiverCostEstimate>(row.CostJson)))
        {
            Snapshot = proofs[index] is { } proof
                ? BuildTurnSnapshot(proof, byTurn[(row.ConnectorId, row.SourceEventId, proof.TimelineTurnKey)], messages)
                : null
        }).ToArray();
        return new MemberTurnHistoryPage
        {
            Items = items,
            TotalCount = total,
            NextCursor = rows.Count > query.Limit ? $"{items[^1].ConnectorId:N}:{items[^1].Turn.EntryId}" : null
        };
    }

    private static MemberTurnSnapshotView? BuildTurnSnapshot(StoredTurnSnapshot proof,
        IEnumerable<TimelineActivityRecord> activity, IReadOnlyDictionary<Guid, string?> messages)
    {
        var commands = activity.Where(a => a.Kind == "tool").GroupBy(a => a.ActivityId)
            .Select(group => group.Last()).OrderBy(a => a.StartedAt)
            .Select(a => new MemberTurnCommandView(a.CommandPreview, a.Status, a.DurationMs)).ToArray();
        // Clearing the live checklist does not erase the work observed in this native turn.
        var plan = activity.LastOrDefault(a => a.Kind == "plan" && a.StepsTotal > 0 && a.PlanEntriesJson != null);
        var tasks = (ReadSnapshotJson<ReceiverWorkPlanEntry[]>(plan?.PlanEntriesJson) ?? [])
            .Select(e => new MemberTurnTaskView(e.Text, e.Status)).ToArray();
        var received = proof.MessageIds.Select(id => messages.GetValueOrDefault(id)).OfType<string>().ToArray();
        return commands.Length == 0 && tasks.Length == 0 && received.Length == 0 &&
            proof.SubagentLabels.Count == 0 && proof.SubagentCount is not > 0 ? null :
            new(commands, tasks, proof.SubagentLabels, proof.SubagentCount, received);
    }

    private static BusinessException InvalidTurnCursor() =>
        new(BusinessErrorCodes.InvalidCursor, "The member turn history cursor is invalid for this request.");
}
