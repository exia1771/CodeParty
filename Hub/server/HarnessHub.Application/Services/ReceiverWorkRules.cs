using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Validation and storage of receivers.work snapshots (docs/contracts/receiver-work.md §3, §5).
/// Errors name the failed rule and field only; they never echo paths, commands, titles or thinking text.
/// </summary>
internal static class ReceiverWorkRules
{
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };

    private static readonly HashSet<string> FileChanges = new(StringComparer.Ordinal)
    { ReceiverWorkFileChanges.Added, ReceiverWorkFileChanges.Modified, ReceiverWorkFileChanges.Deleted, ReceiverWorkFileChanges.Renamed };

    private static readonly HashSet<string> PlanStatuses = new(StringComparer.Ordinal)
    { ReceiverWorkPlanStatuses.Pending, ReceiverWorkPlanStatuses.InProgress, ReceiverWorkPlanStatuses.Completed };

    private static readonly HashSet<string> ItemKinds = new(StringComparer.Ordinal)
    {
        ReceiverWorkItemKinds.Thought, ReceiverWorkItemKinds.Command, ReceiverWorkItemKinds.Edit, ReceiverWorkItemKinds.Read,
        ReceiverWorkItemKinds.Search, ReceiverWorkItemKinds.Fetch, ReceiverWorkItemKinds.Tool
    };

    private static readonly HashSet<string> ItemStatuses = new(StringComparer.Ordinal)
    {
        ReceiverWorkItemStatuses.Running, ReceiverWorkItemStatuses.Completed, ReceiverWorkItemStatuses.Failed,
        ReceiverWorkItemStatuses.Cancelled, ReceiverWorkItemStatuses.Unknown
    };

    private static readonly HashSet<string> BackgroundTaskKinds = new(StringComparer.Ordinal)
    { ReceiverBackgroundTaskKinds.Subagent, ReceiverBackgroundTaskKinds.Command, ReceiverBackgroundTaskKinds.Other };

    public static void ValidateCommand(ReceiverWorkSyncCommand? command)
    {
        if (command is null) throw Fail.Validation("A work synchronization body is required.");
        if (command.MembershipId == Guid.Empty) throw Fail.Validation("membership_id is required.", "membership_id");
        if (command.ReceiverInstanceId == Guid.Empty) throw Fail.Validation("receiver_instance_id is required.", "receiver_instance_id");
        if (command.Generation < 0) throw Fail.Validation("generation must be nonnegative.", "generation");
        Single(command.SessionKey, "session_key", 1, ReceiverWorkLimits.MaxSessionKeyLength);
        if (command.Revision < 1) throw Fail.Validation("revision must be at least 1.", "revision");
        ValidateSnapshot(command.Snapshot);
        TimelineActivities.ValidateAttribution(command);
    }

    public static void ValidateSnapshot(ReceiverWorkSnapshot? snapshot)
    {
        if (snapshot is null) throw Fail.Validation("snapshot is required.", "snapshot");
        if (snapshot.Files is null) throw Fail.Validation("snapshot.files is required.", "snapshot.files");
        if (snapshot.Files.Count > ReceiverWorkLimits.MaxFiles)
            throw Fail.Validation($"At most {ReceiverWorkLimits.MaxFiles} files per snapshot.", "snapshot.files");
        for (var index = 0; index < snapshot.Files.Count; index++)
        {
            var field = $"snapshot.files[{index}]";
            var file = snapshot.Files[index] ?? throw Fail.Validation("A file entry is required.", field);
            Single(file.Path, field + ".path", 1, ReceiverWorkLimits.MaxPathLength);
            WorkspaceBindings.ValidateWorktree(file.Worktree, field + ".worktree");
            if (file.Change is null || !FileChanges.Contains(file.Change))
                throw Fail.Validation("change must be added, modified, deleted or renamed.", field + ".change");
            if (file.Change == ReceiverWorkFileChanges.Renamed && file.PreviousPath is null)
                throw Fail.Validation("A renamed file requires previous_path.", field + ".previous_path");
            if (file.PreviousPath is not null) Single(file.PreviousPath, field + ".previous_path", 1, ReceiverWorkLimits.MaxPathLength);
            Lines(file.AddedLines, field + ".added_lines");
            Lines(file.RemovedLines, field + ".removed_lines");
        }

        if (snapshot.Plan is null) throw Fail.Validation("snapshot.plan is required.", "snapshot.plan");
        if (snapshot.Plan.Count > ReceiverWorkLimits.MaxPlanEntries)
            throw Fail.Validation($"At most {ReceiverWorkLimits.MaxPlanEntries} plan entries per snapshot.", "snapshot.plan");
        var planIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < snapshot.Plan.Count; index++)
        {
            var field = $"snapshot.plan[{index}]";
            var entry = snapshot.Plan[index] ?? throw Fail.Validation("A plan entry is required.", field);
            Single(entry.Id, field + ".id", 1, ReceiverWorkLimits.MaxPlanEntryIdLength);
            if (!planIds.Add(entry.Id)) throw Fail.Validation("Plan entry ids must be unique.", field + ".id");
            Text(entry.Text, field + ".text", 1, ReceiverWorkLimits.MaxPlanTextLength);
            if (entry.Status is null || !PlanStatuses.Contains(entry.Status))
                throw Fail.Validation("status must be pending, in_progress or completed.", field + ".status");
        }

        if (snapshot.Steps is null) throw Fail.Validation("snapshot.steps is required.", "snapshot.steps");
        if (snapshot.Steps.Count > ReceiverWorkLimits.MaxSteps)
            throw Fail.Validation($"At most {ReceiverWorkLimits.MaxSteps} steps per snapshot.", "snapshot.steps");
        var stepIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < snapshot.Steps.Count; index++)
        {
            var field = $"snapshot.steps[{index}]";
            var step = snapshot.Steps[index] ?? throw Fail.Validation("A step is required.", field);
            if (step.PlanEntryId is null || !planIds.Contains(step.PlanEntryId))
                throw Fail.Validation("plan_entry_id must reference an entry of plan.", field + ".plan_entry_id");
            if (!stepIds.Add(step.PlanEntryId)) throw Fail.Validation("Each plan entry has at most one step.", field + ".plan_entry_id");
            ValidateItems(step.Items, field + ".items");
        }

        if (snapshot.UnplannedActivity is { } activity) ValidateItems(activity.Items, "snapshot.unplanned_activity.items");
        if (snapshot.BackgroundTasks is { } tasks) ValidateBackgroundTasks(tasks);
    }

    private static void ValidateItems(IReadOnlyList<ReceiverWorkItem>? items, string field)
    {
        if (items is null) throw Fail.Validation("items is required.", field);
        if (items.Count > ReceiverWorkLimits.MaxItemsPerStep)
            throw Fail.Validation($"At most {ReceiverWorkLimits.MaxItemsPerStep} items per group.", field);
        for (var index = 0; index < items.Count; index++) ValidateItem(items[index], $"{field}[{index}]");
    }

    /// <summary>receiver-background-tasks.md §3; null = not reported, so nothing to check.</summary>
    private static void ValidateBackgroundTasks(IReadOnlyList<ReceiverBackgroundTask> tasks)
    {
        if (tasks.Count > ReceiverBackgroundTaskLimits.MaxTasks)
            throw Fail.Validation($"At most {ReceiverBackgroundTaskLimits.MaxTasks} background tasks per snapshot.", "snapshot.background_tasks");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < tasks.Count; index++)
        {
            var field = $"snapshot.background_tasks[{index}]";
            var task = tasks[index] ?? throw Fail.Validation("A background task is required.", field);
            Single(task.Id, field + ".id", 1, ReceiverBackgroundTaskLimits.MaxIdLength);
            if (!ids.Add(task.Id)) throw Fail.Validation("Background task ids must be unique.", field + ".id");
            if (task.Kind is null || !BackgroundTaskKinds.Contains(task.Kind))
                throw Fail.Validation("kind must be subagent, command or other.", field + ".kind");
            if (task.Status is null || !ItemStatuses.Contains(task.Status))
                throw Fail.Validation("status must be running, completed, failed, cancelled or unknown.", field + ".status");
            if (task.Title is not null) Text(task.Title, field + ".title", 0, ReceiverBackgroundTaskLimits.MaxTitleLength);
            if (task.Detail is not null) Text(task.Detail, field + ".detail", 0, ReceiverBackgroundTaskLimits.MaxDetailLength);
            if (task.AgentLabel is not null) Text(task.AgentLabel, field + ".agent_label", 0, ReceiverBackgroundTaskLimits.MaxAgentLabelLength);
            if (task.Model is not null) Text(task.Model, field + ".model", 0, ReceiverBackgroundTaskLimits.MaxModelLength);
            if (task.LatestActivity is not null)
                Text(task.LatestActivity, field + ".latest_activity", 0, ReceiverBackgroundTaskLimits.MaxLatestActivityLength);
            if (task.Result is not null) Text(task.Result, field + ".result", 0, ReceiverBackgroundTaskLimits.MaxResultLength);
            if (task.StartedAt == default) throw Fail.Validation("started_at is required.", field + ".started_at");
            if (task.UpdatedAt == default) throw Fail.Validation("updated_at is required.", field + ".updated_at");
            if (task.EndedAt is { } ended && ended < task.StartedAt)
                throw Fail.Validation("ended_at must not be earlier than started_at.", field + ".ended_at");
            if (task.DurationMs is < 0) throw Fail.Validation("duration_ms must be null or nonnegative.", field + ".duration_ms");
            if (task.ActivityCount is < 0) throw Fail.Validation("activity_count must be null or nonnegative.", field + ".activity_count");
            if (task.ExitCode is not null && task.Kind != ReceiverBackgroundTaskKinds.Command)
                throw Fail.Validation("exit_code is allowed only on kind=command.", field + ".exit_code");
            if (task.TitleKey is not null) ValidateKeyIdentifier(task.TitleKey, field + ".title_key");
            if (task.LatestActivityKey is not null) ValidateKeyIdentifier(task.LatestActivityKey, field + ".latest_activity_key");
            if (task.ResultKey is not null) ValidateKeyIdentifier(task.ResultKey, field + ".result_key");
            if (task.Operations is { } operations)
                ValidateTaskOperations(task.Kind, operations, field + ".operations");
        }
    }

    private static void ValidateTaskOperations(string kind, IReadOnlyList<ReceiverBackgroundTaskOperation> operations, string field)
    {
        if (kind != ReceiverBackgroundTaskKinds.Subagent)
            throw Fail.Validation("operations is allowed only on a subagent.", field);
        if (operations.Count > ReceiverBackgroundTaskLimits.RetainedOperationsPerTask)
            throw Fail.Validation($"At most {ReceiverBackgroundTaskLimits.RetainedOperationsPerTask} operations per task.", field);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < operations.Count; index++)
        {
            var itemField = $"{field}[{index}]";
            var operation = operations[index] ?? throw Fail.Validation("An operation is required.", itemField);
            ValidateOperationField(operation.Id, itemField + ".id");
            if (!ids.Add(operation.Id))
                throw Fail.Validation("Operation ids must be unique per task.", itemField + ".id");
            ValidateOperationField(operation.Tool, itemField + ".tool");
            if (operation.At == default)
                throw Fail.Validation("An operation timestamp is required.", itemField + ".at");
            if (operation.Summary is { } summary)
                Single(summary, itemField + ".summary", 1, ReceiverBackgroundTaskLimits.MaxOperationSummaryLength);
            if (operation.Status is { } status && !ItemStatuses.Contains(status))
                throw Fail.Validation("Invalid operation status.", itemField + ".status");
            if (operation.DurationMs is < 0 or > ReceiverBackgroundTaskLimits.MaxOperationDurationMs)
                throw Fail.Validation("Invalid operation duration.", itemField + ".duration_ms");
            if (operation.MessageId == Guid.Empty)
                throw Fail.Validation("A message id is required.", itemField + ".message_id");
            if (operation.Files is { } files) ValidateOperationFiles(files, itemField + ".files");
        }
    }

    private static void ValidateOperationFiles(IReadOnlyList<ReceiverBackgroundTaskOperationFile> files, string field)
    {
        if (files.Count > ReceiverBackgroundTaskLimits.MaxOperationFiles)
            throw Fail.Validation($"At most {ReceiverBackgroundTaskLimits.MaxOperationFiles} files per operation.", field);
        var targets = new HashSet<(string Path, string Kind)>();
        for (var index = 0; index < files.Count; index++)
        {
            var fileField = $"{field}[{index}]";
            var file = files[index] ?? throw Fail.Validation("A file target is required.", fileField);
            Single(file.Path, fileField + ".path", 1, ReceiverWorkLimits.MaxPathLength);
            var isChange = FileChanges.Contains(file.Kind);
            if (!isChange && file.Kind is not ("read" or "list" or "search"))
                throw Fail.Validation("Invalid operation file kind.", fileField + ".kind");
            if (!targets.Add((file.Path, file.Kind)))
                throw Fail.Validation("Operation file targets must be unique.", fileField + ".path");
            if (file.PreviousPath is not null)
            {
                if (file.Kind != ReceiverWorkFileChanges.Renamed)
                    throw Fail.Validation("Previous path requires a rename.", fileField + ".previous_path");
                Single(file.PreviousPath, fileField + ".previous_path", 1, ReceiverWorkLimits.MaxPathLength);
            }
            if (file.AddedLines is < 0 || !isChange && file.AddedLines.HasValue)
                throw Fail.Validation("Invalid added line count.", fileField + ".added_lines");
            if (file.RemovedLines is < 0 || !isChange && file.RemovedLines.HasValue)
                throw Fail.Validation("Invalid removed line count.", fileField + ".removed_lines");
        }
    }

    private static void ValidateOperationField(string value, string field)
    {
        if (value is not { Length: > 0 and <= ReceiverBackgroundTaskLimits.MaxOperationFieldLength } ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.' or ':' or '/')))
            throw Fail.Validation("Expected a short native identifier.", field);
    }

    private static void ValidateItem(ReceiverWorkItem? item, string field)
    {
        if (item is null) throw Fail.Validation("An item is required.", field);
        Single(item.Id, field + ".id", 1, ReceiverWorkLimits.MaxItemIdLength);
        if (item.Kind is null || !ItemKinds.Contains(item.Kind))
            throw Fail.Validation("kind must be thought, command, edit, read, search, fetch or tool.", field + ".kind");
        if (item.Status is null || !ItemStatuses.Contains(item.Status))
            throw Fail.Validation("status must be running, completed, failed, cancelled or unknown.", field + ".status");
        if (item.Title is not null) Text(item.Title, field + ".title", 0, ReceiverWorkLimits.MaxTitleLength);
        if (item.Command is not null)
        {
            if (item.Kind != ReceiverWorkItemKinds.Command) throw Fail.Validation("command is allowed only on kind=command.", field + ".command");
            Text(item.Command, field + ".command", 0, ReceiverWorkLimits.MaxCommandLength);
        }
        if (item.Text is not null)
        {
            if (item.Kind != ReceiverWorkItemKinds.Thought) throw Fail.Validation("text is allowed only on kind=thought.", field + ".text");
            Text(item.Text, field + ".text", 0, ReceiverWorkLimits.MaxThoughtLength);
        }
        if (item.EndedAt is { } ended && ended < item.StartedAt)
            throw Fail.Validation("ended_at must not be earlier than started_at.", field + ".ended_at");
        if (item.DurationMs is < 0) throw Fail.Validation("duration_ms must be nonnegative.", field + ".duration_ms");
        if (item.Paths is null) throw Fail.Validation("paths must be a list.", field + ".paths");
        if (item.Paths.Count > ReceiverWorkLimits.MaxItemPaths)
            throw Fail.Validation($"At most {ReceiverWorkLimits.MaxItemPaths} paths per item.", field + ".paths");
        for (var index = 0; index < item.Paths.Count; index++)
            Single(item.Paths[index], $"{field}.paths[{index}]", 1, ReceiverWorkLimits.MaxPathLength);
        Lines(item.AddedLines, field + ".added_lines");
        Lines(item.RemovedLines, field + ".removed_lines");
        if (item.SystemLabel is not null) ValidateKeyIdentifier(item.SystemLabel, field + ".system_label");
        if (item.SystemDetail is not null)
            Single(item.SystemDetail, field + ".system_detail", 1, 128);
    }

    private static void ValidateKeyIdentifier(string value, string field)
    {
        if (value.Length is 0 or > 64 || !value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-'))
            throw Fail.Validation($"{field} must be a bounded identifier.", field);
    }

    private static void Lines(int? value, string field)
    {
        if (value is < 0) throw Fail.Validation("Line counts must be null or nonnegative.", field);
    }

    /// <summary>Identifiers and paths: no control characters at all.</summary>
    internal static void Single(string? value, string field, int min, int max) => Check(value, field, min, max, allowLineBreaks: false);

    /// <summary>Display text: \n, \r and \t allowed.</summary>
    internal static void Text(string? value, string field, int min, int max) => Check(value, field, min, max, allowLineBreaks: true);

    private static void Check(string? value, string field, int min, int max, bool allowLineBreaks)
    {
        if (value is null || value.Length < min || value.Length > max)
            throw Fail.Validation($"The value must be {min}-{max} characters.", field);
        for (var index = 0; index < value.Length; index++)
        {
            var c = value[index];
            if (char.IsHighSurrogate(c))
            {
                if (index + 1 < value.Length && char.IsLowSurrogate(value[index + 1])) { index++; continue; }
                throw Fail.Validation("The value contains an unpaired surrogate.", field);
            }
            if (char.IsLowSurrogate(c)) throw Fail.Validation("The value contains an unpaired surrogate.", field);
            if (char.IsControl(c) && !(allowLineBreaks && c is '\n' or '\r' or '\t'))
                throw Fail.Validation(allowLineBreaks
                    ? "The value may contain line breaks and tabs but no other control characters."
                    : "The value contains control characters.", field);
        }
    }

    /// <summary>Keeps every thought item and its timing but drops the thinking text.</summary>
    public static ReceiverWorkSnapshot WithoutThoughtText(ReceiverWorkSnapshot snapshot, out bool changed)
    {
        var stepText = snapshot.Steps.Any(step => HasThoughtText(step.Items));
        var unplanned = snapshot.UnplannedActivity;
        var unplannedText = unplanned is not null && HasThoughtText(unplanned.Items);
        changed = stepText || unplannedText;
        if (!changed) return snapshot;
        return snapshot with
        {
            Steps = stepText ? snapshot.Steps.Select(step => step with { Items = StripThoughtText(step.Items) }).ToArray() : snapshot.Steps,
            UnplannedActivity = unplanned is not null && unplannedText ? unplanned with { Items = StripThoughtText(unplanned.Items) } : unplanned
        };
    }

    private static bool HasThoughtText(IReadOnlyList<ReceiverWorkItem> items) => items.Any(item => item.Text is not null);

    private static IReadOnlyList<ReceiverWorkItem> StripThoughtText(IReadOnlyList<ReceiverWorkItem> items) =>
        items.Select(item => item.Text is null ? item : item with { Text = null }).ToArray();

    public static string Serialize(ReceiverWorkSnapshot snapshot) => JsonSerializer.Serialize(snapshot, HarnessJson.Options);

    public static ReceiverWorkSnapshot? Read(string json)
    {
        try { return JsonSerializer.Deserialize<ReceiverWorkSnapshot>(json, StoredOptions); }
        catch (JsonException) { return null; }
    }

    public static string SerializeTask(ReceiverBackgroundTask task) => JsonSerializer.Serialize(task, HarnessJson.Options);

    public static ReceiverBackgroundTask? ReadTask(string json)
    {
        try { return JsonSerializer.Deserialize<ReceiverBackgroundTask>(json, StoredOptions); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// receiver-background-tasks.md §4, inside the accepted sync's transaction: every reported task replaces its
    /// (session_key, task_id) row, absent ones stay as history, then the route keeps its newest
    /// <see cref="ReceiverBackgroundTaskLimits.RetainedPerRoute"/> rows by updated_at.
    /// </summary>
    public static void StoreBackgroundTasks(IDataSession session, ProjectMember member, Guid branchId, Guid connectorId,
        ReceiverWorkSyncCommand command, DateTimeOffset now)
    {
        if (command.Snapshot.BackgroundTasks is not { Count: > 0 } tasks) return;
        var rows = session.Query<ReceiverBackgroundTaskRecord>().Where(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.BranchId == branchId).ToList();
        var sources = (command.BackgroundAttribution ?? []).ToDictionary(row => row.TaskId, row => row.SourceEventId, StringComparer.Ordinal);
        ActivitySourceResolver? resolver = null;
        var byKey = rows.Where(item => item.SessionKey == command.SessionKey)
            .ToDictionary(item => item.TaskId, StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            if (!byKey.TryGetValue(task.Id, out var row))
            {
                row = ReceiverBackgroundTaskRecord.Create(member.ProjectId, member.AgentId, member.MembershipId, branchId,
                    command.SessionKey, task.Id);
                session.Add(row);
                rows.Add(row);
                byKey[task.Id] = row;
            }
            if (row.SourceEventId is null && sources.TryGetValue(task.Id, out var eventId) &&
                (resolver ??= new ActivitySourceResolver(session, member.ProjectId, branchId))
                    .Delivered(member.MembershipId, member.AgentId, connectorId, eventId) is not null)
                row.BindSource(eventId);
            var stored = task;
            if (task.Kind == ReceiverBackgroundTaskKinds.Subagent)
            {
                var earlier = row.Kind == ReceiverBackgroundTaskKinds.Subagent ? ReadTask(row.TaskJson)?.Operations : null;
                stored = task with { Operations = MergeOperations(earlier, task.Operations) };
            }
            row.Replace(connectorId, command.ReceiverInstanceId, command.Generation, task.Kind, task.Status,
                task.StartedAt, task.UpdatedAt, SerializeTask(stored), now);
        }
        if (rows.Count <= ReceiverBackgroundTaskLimits.RetainedPerRoute) return;
        // Oldest updated_at first out; among equals the earlier-received, then the older row goes first.
        foreach (var stale in rows.OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.ReceivedAt)
                     .ThenByDescending(item => item.Id == 0 ? long.MaxValue : item.Id)
                     .Skip(ReceiverBackgroundTaskLimits.RetainedPerRoute).ToList())
            session.Remove(stale);
    }

    private static IReadOnlyList<ReceiverBackgroundTaskOperation>? MergeOperations(
        IReadOnlyList<ReceiverBackgroundTaskOperation>? earlier, IReadOnlyList<ReceiverBackgroundTaskOperation>? incoming)
    {
        if (incoming is null || incoming.Count == 0 && earlier is not null) return earlier;
        var operations = (earlier ?? []).ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var item in incoming)
        {
            if (!operations.TryGetValue(item.Id, out var previous))
            {
                operations.Add(item.Id, item);
            }
            else if (previous.Tool == item.Tool)
            {
                // The first observation owns the identity and timestamp. A later completion can
                // enrich it, and legacy or replayed running observations cannot erase that outcome.
                var previousTerminal = previous.Status is ReceiverWorkItemStatuses.Completed or
                    ReceiverWorkItemStatuses.Failed or ReceiverWorkItemStatuses.Cancelled;
                var compatible = !previousTerminal || item.Status is null || item.Status == previous.Status;
                var expandsSummary = previous.Summary is not null &&
                    item.Summary?.StartsWith(previous.Summary + " · ", StringComparison.Ordinal) == true;
                var canUpdateStatus = !previousTerminal &&
                    (previous.Status != ReceiverWorkItemStatuses.Unknown || item.Status != ReceiverWorkItemStatuses.Running);
                operations[item.Id] = previous with
                {
                    Summary = compatible && expandsSummary ? item.Summary : previous.Summary ?? item.Summary,
                    Status = canUpdateStatus ? item.Status ?? previous.Status : previous.Status,
                    DurationMs = previous.DurationMs ?? (compatible ? item.DurationMs : null),
                    ExitCode = previous.ExitCode ?? (compatible ? item.ExitCode : null),
                    Files = compatible && item.Files is { Count: > 0 } && (!previousTerminal || item.Status == previous.Status)
                        ? item.Files : previous.Files ?? (compatible ? item.Files : null),
                    MessageId = previous.MessageId ?? (compatible ? item.MessageId : null)
                };
            }
        }

        return operations.Values
            .OrderBy(item => item.At).ThenBy(item => item.Id, StringComparer.Ordinal)
            .TakeLast(ReceiverBackgroundTaskLimits.RetainedOperationsPerTask).ToArray();
    }

    /// <summary>A Hub-side native session restart replaces the session; its work panel starts empty.</summary>
    public static void Clear(IDataSession session, Guid projectId, Guid membershipId, Guid branchId)
    {
        foreach (var row in session.Query<ReceiverWorkState>().Where(item => item.ProjectId == projectId &&
                     item.MembershipId == membershipId && item.BranchId == branchId).ToList())
            session.Remove(row);
    }

    /// <summary>ClearAgentThoughtsAsync: strip thinking text from this friend's stored work snapshots.</summary>
    public static void ClearThoughts(IDataSession session, Guid agentId)
    {
        foreach (var row in session.Query<ReceiverWorkState>().Where(item => item.AgentId == agentId).ToList())
        {
            var snapshot = Read(row.SnapshotJson);
            if (snapshot is null) { session.Remove(row); continue; } // Unreadable: drop rather than keep possible text.
            var stripped = WithoutThoughtText(snapshot, out var changed);
            if (changed) row.RewriteSnapshot(Serialize(stripped));
        }
    }
}
