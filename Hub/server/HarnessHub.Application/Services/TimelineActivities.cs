using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Append only safe, observed changes inside the already-authorized work-sync transaction.</summary>
internal static class TimelineActivities
{
    private sealed record ItemObservation(ReceiverWorkItem Item, string? PlanEntryId);

    private static bool LowerHex(string? text, int length) => text is not null && text.Length == length &&
        text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsRealTool(ReceiverWorkItem item) =>
        item.Kind != ReceiverWorkItemKinds.Thought && item.SystemLabel is null &&
        // Old Receivers can omit system_label on transient generation markers. This
        // reserved identity is produced by LiveActivity; linked real tools use native IDs.
        !(item.Id.StartsWith("live-", StringComparison.Ordinal) && LowerHex(item.Id[5..], 40));

    private static IEnumerable<ItemObservation> Items(ReceiverWorkSnapshot snapshot) =>
        snapshot.Steps.SelectMany(step => step.Items.Select(item => new ItemObservation(item, step.PlanEntryId)))
            .Concat((snapshot.UnplannedActivity?.Items ?? []).Select(item => new ItemObservation(item, null)))
            .Where(observation => IsRealTool(observation.Item));

    public static void ValidateAttribution(ReceiverWorkSyncCommand command)
    {
        if (command.TimelinePlanTurnKey is { } planTurnKey && (!LowerHex(planTurnKey, 64) || PlanTime(command.Snapshot) is null))
            throw Fail.Validation("A timeline plan turn key must be a lowercase SHA-256 digest with an observed plan timestamp.", "timeline_plan_turn_key");
        if (command.TimelinePlanSourceEventId is { } planSource && (planSource == Guid.Empty || command.TimelinePlanTurnKey is null))
            throw Fail.Validation("A plan source requires its observed native turn key.", "timeline_plan_source_event_id");
        if (command.BackgroundAttribution is { } background)
        {
            var taskIds = (command.Snapshot.BackgroundTasks ?? []).Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
            if (background.Count > ReceiverBackgroundTaskLimits.MaxTasks || background.Any(row =>
                row is null || row.SourceEventId == Guid.Empty || !taskIds.Contains(row.TaskId)) ||
                background.Select(row => row.TaskId).Distinct(StringComparer.Ordinal).Count() != background.Count)
                throw Fail.Validation("Background attribution must uniquely reference reported tasks.", "background_attribution");
        }
        if (command.TimelineAttribution is not { } attribution) return;
        if (attribution.Count > TimelineActivityLimits.MaxAttributions)
            throw Fail.Validation("Too many timeline attribution records.", "timeline_attribution");
        var items = Items(command.Snapshot).ToLookup(value => value.Item.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < attribution.Count; index++)
        {
            var field = $"timeline_attribution[{index}]";
            var entry = attribution[index] ?? throw Fail.Validation("Timeline attribution is required.", field);
            ReceiverWorkRules.Single(entry.ItemId, field + ".item_id", 1, ReceiverWorkLimits.MaxItemIdLength);
            if (!seen.Add(entry.ItemId) || !items.Contains(entry.ItemId))
                throw Fail.Validation("Timeline attribution must uniquely reference a real snapshot tool item.", field + ".item_id");
            if (entry.TurnKey is { } turnKey && !LowerHex(turnKey, 64))
                throw Fail.Validation("A turn key must be a lowercase SHA-256 digest.", field + ".turn_key");
            if (entry.SourceEventId is { } evidence && (evidence == Guid.Empty || entry.TurnKey is null))
                throw Fail.Validation("A source requires its observed native turn key.", field + ".source_event_id");
            if (entry.Skill == false || entry.Skill == true && items[entry.ItemId].Any(value => value.Item.Kind != ReceiverWorkItemKinds.Tool))
                throw Fail.Validation("Skill attribution requires a tool item and true.", field + ".skill");
        }
    }

    public static void Observe(IDataSession session, ProjectMember member, Guid branchId, Guid connectorId,
        ReceiverWorkSyncCommand command, ReceiverWorkState? priorState, SessionTaskRecord? task, DateTimeOffset now)
    {
        var prior = priorState is not null && priorState.ConnectorId == connectorId && priorState.SessionKey == command.SessionKey
            ? ReceiverWorkRules.Read(priorState.SnapshotJson) : null;
        var previousItems = prior is null ? new Dictionary<string, ItemObservation>(StringComparer.Ordinal) :
            DistinctItems(prior).ToDictionary(value => value.Item.Id, StringComparer.Ordinal);
        var attribution = (command.TimelineAttribution ?? []).ToDictionary(value => value.ItemId, StringComparer.Ordinal);
        var currentItems = DistinctItems(command.Snapshot)
            .Where(value => !previousItems.TryGetValue(value.Item.Id, out var previous) ||
                !EquivalentItem(previous.Item, value.Item) || previous.PlanEntryId != value.PlanEntryId || attribution.ContainsKey(value.Item.Id))
            .OrderByDescending(value => value.Item.StartedAt).ThenBy(value => value.Item.Id, StringComparer.Ordinal)
            .Select(value => (Observation: value, Id: ActivityId(member, branchId, connectorId, command.SessionKey, "tool", value.Item.Id))).ToArray();
        ActivitySourceResolver? resolver = null;
        Guid? Source(Guid? candidate) => candidate is { } eventId &&
            (resolver ??= new ActivitySourceResolver(session, member.ProjectId, branchId))
                .Delivered(member.MembershipId, member.AgentId, connectorId, eventId) is not null ? eventId : null;
        var plan = command.Snapshot.Plan;
        var previousPlan = prior?.Plan ?? [];
        var planChanged = !SamePlan(previousPlan, plan);
        if (currentItems.Length == 0 && !planChanged) return;
        var scope = session.Query<TimelineActivityRecord>().Where(row => row.ProjectId == member.ProjectId &&
            row.MembershipId == member.MembershipId && row.BranchId == branchId);
        var ids = currentItems.Select(value => value.Id).ToArray();
        var latest = scope.Where(row => ids.Contains(row.ActivityId)).OrderByDescending(row => row.Id).ToList()
            .GroupBy(row => row.ActivityId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        // A cursor is a visibility fence for Clear Conversation History only. It is not
        // the ID of the message which prompted the observation.
        long? eventCursor = null;
        long Cursor()
        {
            eventCursor ??= session.QueryNoTracking<EventRecord>().Where(row => row.ProjectId == member.ProjectId)
                .Select(row => (long?)row.Seq).Max() ?? 0;
            return eventCursor.Value;
        }
        var clearCutoff = session.QueryNoTracking<ConversationBranch>()
            .Where(branch => branch.ProjectId == member.ProjectId && branch.BranchId == branchId)
            .Select(branch => branch.HistoryClearedAfterSeq).Single();
        var clearAt = clearCutoff > 0 ? ClearObservedAt(session, member.ProjectId, branchId, clearCutoff) : null;
        bool NewAfterClear(DateTimeOffset? startedAt) => clearCutoff == 0 ||
            (clearAt is { } cleared && startedAt is { } started && started > cleared);
        // Retention may remove every version of a logical tool AND clipping may remove
        // it from the prior snapshot. Only a reported start provably after the exact
        // clear observation can establish a fresh visible first anchor. Unknown stays hidden.
        long FirstAnchor(TimelineActivityRecord? existing, DateTimeOffset? startedAt) =>
            existing?.FirstObservedEventSeq ?? (NewAfterClear(startedAt) ? Cursor() : clearCutoff);

        var observedPlanTime = PlanTime(command.Snapshot);
        Guid? provedPlanTask = null;
        if (plan.Count > 0 && observedPlanTime is { } planTime && NewAfterClear(planTime))
        {
            if (planChanged) provedPlanTask = task?.TaskId;
            else
                // A separately declared task can switch while the previous plan is
                // unchanged. Only that exact persisted plan observation can attribute
                // a newly visible step item, not the currently active task.
                provedPlanTask = scope.Where(row => row.Kind == "plan" && row.ConnectorId == connectorId &&
                    row.SessionKey == command.SessionKey && row.PlanUpdatedAt == planTime && row.Subtype != "cleared" &&
                    (clearCutoff == 0 || row.FirstObservedEventSeq > clearCutoff))
                    .OrderByDescending(row => row.Id).Select(row => row.SessionTaskId).FirstOrDefault();
        }
        var added = new List<TimelineActivityRecord>();
        foreach (var (observation, id) in currentItems)
        {
            var item = observation.Item;
            latest.TryGetValue(id, out var existing);
            if (existing is null && previousItems.TryGetValue(item.Id, out var previous) && EquivalentItem(previous.Item, item))
                continue; // no startup backfill or resurrection of pruned unchanged items
            // A stable native identity cannot change tool type. Do not adopt a conflicting
            // new observation or let a repeated running projection undo a terminal result.
            if (existing is not null && existing.Subtype != item.Kind &&
                !(existing.Subtype == "skill" && item.Kind == ReceiverWorkItemKinds.Tool)) continue;
            var proof = attribution.GetValueOrDefault(item.Id);
            var subtype = existing?.Subtype == "skill" || proof?.Skill == true ? "skill" : item.Kind;
            var status = existing is not null && IsTerminal(existing.Status) ? existing.Status : item.Status;
            var started = existing?.StartedAt ?? item.StartedAt;
            var matchingStatus = existing is null || !IsTerminal(existing.Status) || existing.Status == item.Status;
            var ended = existing?.EndedAt ?? (matchingStatus && item.EndedAt >= started ? item.EndedAt : null);
            var duration = matchingStatus && IsTerminal(item.Status) ? item.DurationMs ?? existing?.DurationMs :
                existing?.DurationMs ?? (matchingStatus ? item.DurationMs : null);
            var turnKey = existing?.TurnKey ?? proof?.TurnKey;
            var sourceEventId = existing?.SourceEventId ??
                (turnKey != null && turnKey == proof?.TurnKey ? Source(proof?.SourceEventId) : null);
            // The first observed plan/step is the binding. A later plan may reuse its
            // index or move the tool into another grouping; that is not a new ancestry.
            var taskId = existing is not null ? existing.SessionTaskId :
                observation.PlanEntryId is not null && observedPlanTime is { } boundAt && item.StartedAt >= boundAt ? provedPlanTask : null;
            var planEntryId = existing is not null ? existing.PlanEntryId : taskId is not null ? observation.PlanEntryId : null;
            var planUpdated = existing is not null ? existing.PlanUpdatedAt : planEntryId is not null ? PlanTime(command.Snapshot) : null;
            var preview = existing?.CommandPreview;
            if (preview is null && sourceEventId is not null && subtype == ReceiverWorkItemKinds.Command)
                preview = Preview(item.Command ?? item.Title);
            if (existing is not null && existing.CommandPreview == preview && existing.Subtype == subtype && existing.Status == status && existing.EndedAt == ended &&
                existing.DurationMs == duration && existing.TurnKey == turnKey && existing.SourceEventId == sourceEventId && existing.SessionTaskId == taskId &&
                existing.PlanEntryId == planEntryId) continue;
            added.Add(new TimelineActivityRecord
            {
                ProjectId = member.ProjectId, AgentId = member.AgentId, MembershipId = member.MembershipId,
                BranchId = branchId, ConnectorId = connectorId, SessionKey = command.SessionKey, ActivityId = id,
                Kind = "tool", Subtype = subtype, CommandPreview = preview, Summary = subtype == "skill" ? "Skill" : null,
                Status = status, StartedAt = started, EndedAt = ended,
                DurationMs = duration, ObservedAt = now, TimeSource = "receiver_observed", TurnKey = turnKey, SourceEventId = sourceEventId,
                SessionTaskId = taskId, PlanEntryId = planEntryId, PlanUpdatedAt = planUpdated,
                FirstObservedEventSeq = FirstAnchor(existing, item.StartedAt)
            });
            if (added.Count == TimelineActivityLimits.MaxToolsPerSync) break;
        }

        if (planChanged)
        {
            var subtype = plan.Count == 0 ? "cleared" : previousPlan.Count == 0 ? "initial" : "adjustment";
            var updated = observedPlanTime;
            var planSource = Source(command.TimelinePlanSourceEventId);
            // Plan IDs may just be indexes reused by later plans. Each observed change
            // has a distinct identity from its accepted stream/revision, not its text.
            var id = ActivityId(member, branchId, connectorId, command.SessionKey, "plan",
                $"{command.ReceiverInstanceId:N}:{command.Generation}:{command.Revision}");
            added.Add(new TimelineActivityRecord
            {
                ProjectId = member.ProjectId, AgentId = member.AgentId, MembershipId = member.MembershipId,
                BranchId = branchId, ConnectorId = connectorId, SessionKey = command.SessionKey, ActivityId = id,
                Kind = "plan", Subtype = subtype, Status = "observed", StartedAt = updated ?? now, ObservedAt = now,
                TimeSource = updated is null ? "hub_observed" : "receiver_observed", SessionTaskId = plan.Count == 0 ? null : task?.TaskId,
                TurnKey = command.TimelinePlanTurnKey, SourceEventId = planSource, PlanUpdatedAt = updated, StepsTotal = plan.Count,
                PlanEntriesJson = planSource is not null ? JsonSerializer.Serialize(plan, HarnessJson.Options) : null,
                StepsCompleted = plan.Count(entry => entry.Status == ReceiverWorkPlanStatuses.Completed),
                StepsInProgress = plan.Count(entry => entry.Status == ReceiverWorkPlanStatuses.InProgress), FirstObservedEventSeq = FirstAnchor(null, updated)
            });
        }
        if (added.Count == 0) return;
        // Deterministic observation order in a batch. The server observation sequence is
        // still authoritative: native clocks do not determine history cursor order.
        foreach (var row in added.OrderBy(value => value.StartedAt).ThenBy(value => value.ActivityId, StringComparer.Ordinal))
            session.Add(row);
        var excess = scope.Count() + added.Count - TimelineActivityLimits.RetainedVersionsPerRoute;
        if (excess > 0)
            foreach (var row in scope.OrderBy(row => row.Id).Take(excess).ToList()) session.Remove(row);
    }

    internal static string? Preview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim().ReplaceLineEndings(" ");
        if (text.Length <= 160) return text;
        return text[..(char.IsHighSurrogate(text[158]) ? 158 : 159)] + "…";
    }

    private static DateTimeOffset? ClearObservedAt(IDataSession session, Guid projectId, Guid branchId, long cutoff)
    {
        // ClearHistory records the old project cursor and emits its own branch_updated
        // in that transaction. The first subsequent event for this project must be that
        // exact event, not a later branch rename or a timestamp inferred from a message.
        var item = session.QueryNoTracking<EventRecord>().Where(row => row.ProjectId == projectId && row.Seq > cutoff)
            .OrderBy(row => row.Seq).FirstOrDefault();
        if (item is null || item.Type != "conversation.branch_updated" || item.EntityId != branchId || item.CreatedAt == default)
            return null;
        try
        {
            using var json = JsonDocument.Parse(item.PayloadJson);
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("history_cleared_after_seq", out var seq) && seq.ValueKind == JsonValueKind.Number &&
                seq.TryGetInt64(out var observedCutoff) && observedCutoff == cutoff &&
                root.TryGetProperty("branch_id", out var branch) && branch.ValueKind == JsonValueKind.String &&
                branch.TryGetGuid(out var observedBranch) && observedBranch == branchId ? item.CreatedAt : null;
        }
        catch (JsonException) { return null; }
    }

    private static IEnumerable<ItemObservation> DistinctItems(ReceiverWorkSnapshot snapshot)
    {
        foreach (var group in Items(snapshot).GroupBy(value => value.Item.Id, StringComparer.Ordinal))
        {
            var first = group.First();
            // A conflicting duplicate native ID has no reliable identity. Exact duplicate
            // copies can be condensed; differing step attribution is left unknown.
            if (group.Any(value => !EquivalentItem(first.Item, value.Item))) continue;
            yield return group.All(value => value.PlanEntryId == first.PlanEntryId) ? first : first with { PlanEntryId = null };
        }
    }

    private static bool EquivalentItem(ReceiverWorkItem left, ReceiverWorkItem right) => left.Kind == right.Kind &&
        left.Status == right.Status && left.StartedAt == right.StartedAt && left.EndedAt == right.EndedAt && left.DurationMs == right.DurationMs;

    private static bool IsTerminal(string status) => status is ReceiverWorkItemStatuses.Completed or ReceiverWorkItemStatuses.Failed or ReceiverWorkItemStatuses.Cancelled;

    private static DateTimeOffset? PlanTime(ReceiverWorkSnapshot snapshot) =>
        snapshot.PlanUpdatedAt is { } at && at != default ? at : null;

    private static bool SamePlan(IReadOnlyList<ReceiverWorkPlanEntry> previous, IReadOnlyList<ReceiverWorkPlanEntry> current) =>
        previous.Count == current.Count && previous.Zip(current).All(pair => pair.First.Id == pair.Second.Id &&
            pair.First.Text == pair.Second.Text && pair.First.Status == pair.Second.Status);

    private static string ActivityId(ProjectMember member, Guid branchId, Guid connectorId, string sessionKey, string kind, string itemId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
            member.ProjectId.ToString("N"), member.MembershipId.ToString("N"), branchId.ToString("N"), connectorId.ToString("N"), sessionKey, kind, itemId))));
}
