using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;

namespace HarnessHub.Client.ViewModels.Overview.Work;

/// <summary>One friend's projected snapshot and session tasks (session-tasks.md; <see cref="FriendTasks.None"/> on hosts without them).</summary>
public sealed record FriendWork(WorkOwner Owner, string SessionKey, IReadOnlyList<ReceiverWorkFile> Files, bool FilesTruncated, ReceiverWorkSnapshot Snapshot)
{
    public FriendTasks Tasks { get; init; } = FriendTasks.None;
    public Guid MembershipId { get; init; }
    public Guid BranchId { get; init; }
    internal long Revision { get; init; }
    internal DateTimeOffset ReceivedAt { get; init; }
}

/// <summary>
/// Immutable projection of one <see cref="ReceiverWorkListView"/>. Built off the Dispatcher (sorting and
/// row construction); the panel only swaps references. <see cref="Signature"/> carries every revision, so an
/// unchanged read skips rebuilding entirely.
/// </summary>
public sealed class WorkBuild
{
    private WorkBuild(IReadOnlyList<FriendWork> friends, string signature, IReadOnlyDictionary<string, DateTimeOffset> seen, DateTimeOffset builtAt)
    {
        Friends = friends;
        Signature = signature;
        Seen = seen;
        BuiltAt = builtAt;
    }

    public static WorkBuild Empty { get; } = new([], string.Empty, new Dictionary<string, DateTimeOffset>(), DateTimeOffset.MinValue);

    public IReadOnlyList<FriendWork> Friends { get; }
    public string Signature { get; }
    /// <summary>Latest updated_at per (friend, path): rows newer than the previous build pulse once.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> Seen { get; }
    public DateTimeOffset BuiltAt { get; }
    public bool IsEmpty => Friends.Count == 0;

    /// <summary>Revision identity of a read; equal signatures mean nothing to redraw.</summary>
    public static string SignatureOf(ReceiverWorkListView list, SessionTaskListView? tasks = null) => string.Join(";", list.Items
        .OrderBy(item => item.AgentId)
        .Select(item => $"{item.AgentId:N}|{item.MembershipId:N}|{(item.BranchId ?? Guid.Empty):N}|{item.SessionKey}|{item.Revision}|{item.ReceivedAt.UtcTicks}|{(item.Current ? 1 : 0)}|{item.AgentName}"))
        + (tasks is null ? string.Empty : "#" + string.Join(";", tasks.Items.OrderBy(item => item.TaskId)
            .Select(item => $"{item.TaskId:N}|{item.Status}|{item.UpdatedAt.UtcTicks}|{(item.PreviousSession ? 1 : 0)}|{item.AgentName}")));

    /// <summary>Thread-free: <paramref name="owners"/> is captured on the UI thread beforehand.</summary>
    public static WorkBuild Create(ReceiverWorkListView list, IReadOnlyDictionary<Guid, WorkOwner> owners, DateTimeOffset now) =>
        Create(list, null, owners, now);

    /// <summary>
    /// Thread-free. A friend with session tasks but no work snapshot still gets an (empty-plan) entry so the current task
    /// and the history stay reachable; it is not marked "上次", since nothing last-known is shown for it.
    /// </summary>
    public static WorkBuild Create(ReceiverWorkListView list, SessionTaskListView? tasks, IReadOnlyDictionary<Guid, WorkOwner> owners, DateTimeOffset now)
    {
        var tasksByAgent = (tasks?.Items ?? []).GroupBy(item => item.AgentId)
            .ToDictionary(group => group.Key, group => FriendTasks.Create(group, now));
        var withWork = list.Items
            .GroupBy(item => item.AgentId).Select(group => group.OrderByDescending(item => item.ReceivedAt).First())
            .Select(item =>
            {
                var owner = owners.TryGetValue(item.AgentId, out var known)
                    ? known with { Name = item.AgentName, IsCurrent = item.Current }
                    : new WorkOwner(item.AgentId, item.AgentName, item.AgentName.Length > 0 ? item.AgentName[..1] : "?",
                        System.Windows.Media.Color.FromRgb(0x7A, 0x9E, 0x93), System.Windows.Media.Color.FromRgb(0x9C, 0x8F, 0xC8), null, item.Current);
                var files = item.Snapshot.Files.OrderByDescending(file => file.UpdatedAt).ThenBy(file => file.Path, StringComparer.Ordinal).ToArray();
                return new FriendWork(owner, item.SessionKey, files, item.Snapshot.FilesTruncated, item.Snapshot)
                {
                    Tasks = tasksByAgent.GetValueOrDefault(item.AgentId, FriendTasks.None),
                    MembershipId = item.MembershipId,
                    Revision = item.Revision,
                    ReceivedAt = item.ReceivedAt,
                    BranchId = item.BranchId ?? Guid.Empty
                };
            })
            .ToList();
        foreach (var group in (tasks?.Items ?? []).GroupBy(item => item.AgentId))
        {
            if (withWork.Any(friend => friend.Owner.AgentId == group.Key)) continue;
            var name = group.First().AgentName;
            var owner = owners.TryGetValue(group.Key, out var known)
                ? known with { Name = name, IsCurrent = true }
                : new WorkOwner(group.Key, name, name.Length > 0 ? name[..1] : "?",
                    System.Windows.Media.Color.FromRgb(0x7A, 0x9E, 0x93), System.Windows.Media.Color.FromRgb(0x9C, 0x8F, 0xC8), null, true);
            withWork.Add(new FriendWork(owner, string.Empty, [], false, EmptySnapshot) { Tasks = tasksByAgent[group.Key] });
        }
        var friends = withWork.OrderBy(friend => friend.Owner.Name, StringComparer.CurrentCulture).ToArray();
        var seen = new Dictionary<string, DateTimeOffset>();
        foreach (var friend in friends)
        {
            foreach (var file in friend.Files) seen[Key(friend.Owner.AgentId, friend.SessionKey, file.Path)] = file.UpdatedAt;
        }
        return new WorkBuild(friends, SignatureOf(list, tasks), seen, now);
    }

    private static readonly ReceiverWorkSnapshot EmptySnapshot = new()
    { UpdatedAt = DateTimeOffset.MinValue, Files = [], Plan = [], Steps = [] };

    public static string Key(Guid agentId, string sessionKey, string path) => agentId.ToString("N") + "|" + sessionKey + "|" + path;
}

/// <summary>What the panel shows for one scope; rows are created here, off the Dispatcher when called from the poller.</summary>
public sealed class WorkProjection
{
    public static WorkProjection Empty { get; } = new([], [], false, false, false);

    private WorkProjection(IReadOnlyList<WorkFileViewModel> files, IReadOnlyList<WorkPlanViewModel> plans, bool hasData, bool filesTruncated, bool isAllScope)
    {
        Files = files;
        Plans = plans;
        HasData = hasData;
        FilesTruncated = filesTruncated;
        IsAllScope = isAllScope;

        // All the labels and the ratio bar share a single immutable projection.
        // A missing count on either side is distinct from a reported zero.
        var partial = false;
        FilesLastKnown = files.Count > 0;
        foreach (var file in files)
        {
            if (file.AddedLines is { } added) AddedTotal = checked((AddedTotal ?? 0) + added);
            else partial = true;
            if (file.RemovedLines is { } removed) RemovedTotal = checked((RemovedTotal ?? 0) + removed);
            else partial = true;
            if (!file.IsLastKnown) FilesLastKnown = false;
        }
        TotalsPartial = partial && (AddedTotal.HasValue || RemovedTotal.HasValue);
    }

    public int? AddedTotal { get; }
    public int? RemovedTotal { get; }
    public bool TotalsPartial { get; }
    public bool FilesLastKnown { get; }

    public IReadOnlyList<WorkFileViewModel> Files { get; }
    public IReadOnlyList<WorkPlanViewModel> Plans { get; }
    public bool HasData { get; }
    public bool FilesTruncated { get; }
    public bool IsAllScope { get; }

    /// <param name="agentId">null = all friends (merge files, one plan card per friend), else that friend only.</param>
    /// <param name="previous">The build shown before; null on first show, so nothing pulses on open.</param>
    public static WorkProjection Create(WorkBuild build, Guid? agentId, WorkBuild? previous, DateTimeOffset now) =>
        Create(build, agentId, previous, now, null);

    /// <param name="previousPlans">The same view's previous cards. Never share expansion state between windows.</param>
    internal static WorkProjection Create(WorkBuild build, Guid? agentId, WorkBuild? previous, DateTimeOffset now,
        IReadOnlyList<WorkPlanViewModel>? previousPlans)
    {
        var friends = build.Friends.Where(friend => agentId is null || friend.Owner.AgentId == agentId).ToArray();
        if (friends.Length == 0) return agentId is null ? Empty : new([], [], false, false, false);
        var all = agentId is null;
        var showOwner = all && build.Friends.Count > 1;
        var files = friends
            .SelectMany(friend => friend.Files.Select(file => (friend, file)))
            .OrderByDescending(pair => pair.file.UpdatedAt).ThenBy(pair => pair.friend.Owner.Name, StringComparer.CurrentCulture)
            .ThenBy(pair => pair.file.Path, StringComparer.Ordinal)
            .Select(pair => new WorkFileViewModel(pair.friend.Owner, pair.file, IsFresh(previous, pair.friend, pair.file), showOwner, now))
            .ToArray();
        // A poll replaces the whole list even when only one harness advanced.
        // Use the same revision identity as SignatureOf. Session tasks have
        // independent versions, so rebuild cards that contain those.
        var reusable = previousPlans is { Count: > 0 } && previous is not null
            && previous.BuiltAt.LocalDateTime.Date == now.LocalDateTime.Date
            ? previous.Friends.Join(previousPlans, f => f.Owner.AgentId, p => p.Owner.AgentId,
                (friend, plan) => (friend, plan)).ToDictionary(pair => pair.friend.Owner.AgentId)
            : null;
        WorkPlanViewModel ProjectPlan(FriendWork friend)
        {
            if (reusable is not null && reusable.TryGetValue(friend.Owner.AgentId, out var old)
                && friend.Tasks.IsEmpty && old.friend.Tasks.IsEmpty && old.plan.ShowOwner == showOwner
                && old.friend.Revision == friend.Revision && old.friend.ReceivedAt == friend.ReceivedAt
                && old.friend.SessionKey == friend.SessionKey && old.friend.MembershipId == friend.MembershipId
                && old.friend.BranchId == friend.BranchId && old.friend.Owner == friend.Owner
                && SamePlan(old.friend.Snapshot, friend.Snapshot))
                return old.plan;
            return new WorkPlanViewModel(friend.Owner, friend.SessionKey, friend.Snapshot, showOwner, now,
                friend.Tasks, friend.MembershipId, friend.BranchId);
        }

        var plans = friends.Where(friend => friend.Snapshot.Plan.Count > 0 || !friend.Tasks.IsEmpty
                || friend.Snapshot.UnplannedActivity is { Items.Count: > 0 } or { ItemsTruncated: true })
            .Select(ProjectPlan)
            .ToArray();
        return new(files, plans, true, friends.Any(friend => friend.FilesTruncated), all);
    }

    // An in-place update may carry different step items under the same revision.
    // Their IDs, ordering and paths matter for navigation, even with identical titles.
    private static bool SamePlan(ReceiverWorkSnapshot a, ReceiverWorkSnapshot b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.PlanUpdatedAt != b.PlanUpdatedAt || a.UpdatedAt != b.UpdatedAt
            || !a.Plan.SequenceEqual(b.Plan) || a.Steps.Count != b.Steps.Count) return false;
        for (var i = 0; i < a.Steps.Count; i++)
        {
            var left = a.Steps[i];
            var right = b.Steps[i];
            if (left.PlanEntryId != right.PlanEntryId || left.ItemsTruncated != right.ItemsTruncated
                || !SameItems(left.Items, right.Items)) return false;
        }
        return a.UnplannedActivity == b.UnplannedActivity
            || a.UnplannedActivity is { } first && b.UnplannedActivity is { } second
            && first.ItemsTruncated == second.ItemsTruncated && SameItems(first.Items, second.Items);
    }

    private static bool SameItems(IReadOnlyList<ReceiverWorkItem> a, IReadOnlyList<ReceiverWorkItem> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] == b[i]) continue;
            if (a[i] with { Paths = b[i].Paths } != b[i] || !a[i].Paths.SequenceEqual(b[i].Paths)) return false;
        }
        return true;
    }

    private static bool IsFresh(WorkBuild? previous, FriendWork friend, ReceiverWorkFile file)
    {
        if (previous is null || previous.IsEmpty || !friend.Owner.IsCurrent) return false;
        // A reset session starts a new list; it does not pulse every row as "just changed".
        if (!previous.Friends.Any(before => before.Owner.AgentId == friend.Owner.AgentId && before.SessionKey == friend.SessionKey)) return false;
        return !previous.Seen.TryGetValue(WorkBuild.Key(friend.Owner.AgentId, friend.SessionKey, file.Path), out var before) || file.UpdatedAt > before;
    }
}
