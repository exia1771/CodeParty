using System.Globalization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Overview.Work;

/// <summary>
/// 全景 work panel of one conversation (receiver-work.md): files the harnesses changed in their current native
/// sessions and each harness's own plan. Desktop display data only; it grants nothing and is never sent anywhere.
/// The connection polls while a panel watches (<see cref="SetWatched"/>); the overview scope picks one friend or
/// all of them. Nothing here is invented: no snapshot is an empty state, unknown line counts stay "--".
/// </summary>
public sealed class ConversationWorkViewModel : ObservableObject
{
    private readonly HashSet<object> viewers = [];
    private WorkBuild build = WorkBuild.Empty;
    private WorkProjection projection = WorkProjection.Empty;
    private Guid? scope;
    private int version;

    /// <summary>A panel started or stopped showing this conversation's 全景 page.</summary>
    public event Action? WatchChanged;

    /// <summary>Raised after every re-projection (new data, scope switch, clear); open flyouts re-check themselves.</summary>
    public event Action<WorkChange>? Changed;

    public bool IsWatched => viewers.Count > 0;

    public void SetWatched(object viewer, bool watching)
    {
        var before = IsWatched;
        if (watching) viewers.Add(viewer);
        else viewers.Remove(viewer);
        if (before != IsWatched)
        {
            OnPropertyChanged(nameof(IsWatched));
            WatchChanged?.Invoke();
        }
    }

    public WorkBuild Build => build;
    public string Signature => build.Signature;
    public Guid? Scope => scope;
    /// <summary>Bumped on every re-projection.</summary>
    public int Version => version;

    public IReadOnlyList<WorkFileViewModel> Files => projection.Files;
    public IReadOnlyList<WorkPlanViewModel> Plans => projection.Plans;
    public bool HasFiles => projection.Files.Count > 0;
    public bool HasPlans => projection.Plans.Count > 0;
    /// <summary>Some friend in scope has a snapshot (possibly with nothing in it yet).</summary>
    public bool HasData => projection.HasData;
    public bool IsEmpty => !HasFiles && !HasPlans;
    public bool FilesTruncated => projection.FilesTruncated;
    public bool IsAllScope => projection.IsAllScope;
    public bool HasLastKnown => projection.Files.Any(file => file.IsLastKnown) || projection.Plans.Any(plan => plan.IsLastKnown);
    public bool FilesLastKnown => projection.Files.Count > 0 && projection.Files.All(file => file.IsLastKnown);
    public string FileCountText => projection.Files.Count.ToString(CultureInfo.InvariantCulture);

    public int? AddedTotal => Total(file => file.AddedLines);
    public int? RemovedTotal => Total(file => file.RemovedLines);
    public string AddedTotalText => WorkText.AddedLines(AddedTotal);
    public string RemovedTotalText => WorkText.RemovedLines(RemovedTotal);
    /// <summary>Some rows have unknown counts: the totals are known subtotals.</summary>
    public bool TotalsPartial => projection.Files.Any(file => file.AddedLines is null || file.RemovedLines is null)
        && projection.Files.Any(file => file.AddedLines is not null || file.RemovedLines is not null);

    public string FilesSummary => Loc.F("Work.0099", FileCountText, Describe(AddedTotal), Describe(RemovedTotal))
        + (TotalsPartial ? Loc.T("Work.0100") : string.Empty) + (FilesTruncated ? Loc.T("Work.0101") : string.Empty)
        + (FilesLastKnown ? Loc.T("Work.0102") : string.Empty);

    /// <summary>The thin added/removed ratio bar under the header; only when both sides are known and non-zero in sum.</summary>
    public bool HasDiffBar => AddedTotal is { } added && RemovedTotal is { } removed && added + removed > 0;
    public System.Windows.GridLength AddedColumn => new(HasDiffBar ? AddedTotal!.Value : 0, System.Windows.GridUnitType.Star);
    public System.Windows.GridLength RemovedColumn => new(HasDiffBar ? RemovedTotal!.Value : 0, System.Windows.GridUnitType.Star);

    public string TotalsTip => TotalsPartial ? Loc.T("Work.0103") : Loc.T("Member.0119");

    public string EmptyText => HasData ? Loc.T("Work.0104") : Loc.T("Work.0105");

    /// <summary>Synchronous build for tests and small reads; the poller builds off the Dispatcher and calls <see cref="ApplyBuilt"/>.</summary>
    public void Apply(ReceiverWorkListView list, IReadOnlyDictionary<Guid, WorkOwner> owners,
        HarnessHub.Contracts.Sessions.SessionTaskListView? tasks = null)
    {
        var now = DateTimeOffset.UtcNow;
        var next = WorkBuild.Create(list, tasks, owners, now);
        ApplyBuilt(next, WorkProjection.Create(next, scope, build, now));
    }

    /// <summary>Swaps in a projection built for <paramref name="projectedScope"/>; re-projects if the scope moved meanwhile.</summary>
    public void ApplyBuilt(WorkBuild next, WorkProjection nextProjection, Guid? projectedScope)
    {
        if (projectedScope != scope) nextProjection = WorkProjection.Create(next, scope, build, DateTimeOffset.UtcNow);
        ApplyBuilt(next, nextProjection);
    }

    private void ApplyBuilt(WorkBuild next, WorkProjection nextProjection)
    {
        var sessionsChanged = !SameSessions(build, next);
        build = next;
        SetProjection(nextProjection, new WorkChange(ScopeChanged: false, SessionsChanged: sessionsChanged, Cleared: false));
    }

    /// <summary>All friends (null) or one friend; re-projects the cached read without pulsing.</summary>
    public void SetScope(Guid? agentId)
    {
        if (scope == agentId) return;
        scope = agentId;
        SetProjection(build.IsEmpty ? WorkProjection.Empty : WorkProjection.Create(build, scope, null, DateTimeOffset.UtcNow),
            new WorkChange(ScopeChanged: true, SessionsChanged: false, Cleared: false));
    }

    /// <summary>The conversation's connection closed or was replaced: drop everything shown.</summary>
    public void Clear()
    {
        if (build.IsEmpty && projection == WorkProjection.Empty) return;
        build = WorkBuild.Empty;
        SetProjection(WorkProjection.Empty, new WorkChange(ScopeChanged: false, SessionsChanged: true, Cleared: true));
    }

    /// <summary>Finds the entry an open flyout shows in the current projection (same friend, same native session, same id).</summary>
    public WorkPlanEntryViewModel? FindEntry(Guid agentId, string sessionKey, string entryId) => projection.Plans
        .Where(plan => plan.Owner.AgentId == agentId && plan.SessionKey == sessionKey)
        .Select(plan => entryId.Length == 0 ? plan.UnplannedActivity : plan.Entries.FirstOrDefault(entry => entry.Id == entryId))
        .FirstOrDefault(entry => entry is not null);

    /// <summary>The card an open task-history flyout belongs to in the current projection (same friend).</summary>
    public WorkPlanViewModel? FindPlan(Guid agentId) => projection.Plans.FirstOrDefault(plan => plan.Owner.AgentId == agentId);

    /// <summary>
    /// The computer a friend's session runs on (<c>workspace.applied.host_name</c>), so equal worktree paths on two computers stay
    /// apart. Set by the conversation; changing it regroups the rows.
    /// </summary>
    public Func<Guid, string?>? HostOf
    {
        get => hostOf;
        set
        {
            hostOf = value;
            fileRows = null;
            OnPropertyChanged(nameof(FileRows));
        }
    }

    private Func<Guid, string?>? hostOf;
    private IReadOnlyList<object>? fileRows;
    private readonly Dictionary<FileGroupIdentity, bool> groupExpansion = [];

    /// <summary>
    /// Changed files with group headers (R2 2026-11-10; second round: per-file worktree from receiver-work-file-worktrees.md).
    /// Files group by reported computer, worktree path, and branch. An unknown computer or worktree stays scoped to its friend.
    /// Files without a reported worktree go to “未提供 worktree”. The friend's own workspace is never assumed to be a file's worktree.
    /// </summary>
    public IReadOnlyList<object> FileRows => fileRows ??= BuildFileRows();

    private IReadOnlyList<object> BuildFileRows()
    {
        var files = projection.Files;
        if (files.Count == 0) return [];
        var anyWorktree = files.Any(file => file.Worktree is not null);
        var groups = files
            .Select((file, index) => (file, index, key: FileGroupKey(file)))
            .GroupBy(item => item.key)
            .OrderBy(group => group.Key.Path is null ? 1 : 0)
            .ThenBy(group => group.Min(item => item.index))
            .ToArray();
        var rows = new List<object>(files.Count + groups.Length);
        foreach (var group in groups)
        {
            var owners = group.Select(item => item.file.Owner).DistinctBy(owner => owner.AgentId).ToArray();
            var worktree = group.Key.Path is null ? null
                : group.OrderByDescending(item => item.file.UpdatedAt).First().file.Worktree;
            var host = hostOf?.Invoke(group.First().file.Owner.AgentId);
            // The group key already carries host + path + branch (or the friend for unknown sources):
            // a friend joining/leaving or a refresh must not reset a folded group, while a branch
            // switch in the same worktree is a different group.
            var groupKey = group.Key;
            var expanded = !groupExpansion.TryGetValue(groupKey, out var remembered) || remembered;
            var header = new WorkFileGroupHeader(worktree, owners, anyWorktree, host, expanded);
            groupExpansion[groupKey] = header.IsExpanded;
            header.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(WorkFileGroupHeader.IsExpanded)) return;
                groupExpansion[groupKey] = header.IsExpanded;
                fileRows = null;
                OnPropertyChanged(nameof(FileRows));
            };
            rows.Add(header);
            if (header.IsExpanded) rows.AddRange(group.Select(item => item.file));
        }
        return rows;
    }

    // Use the same identity for grouping and remembered folds. Hosts are case-insensitive, but Git refs
    // and Unix paths are not. Only paths recognizable as Windows paths receive Windows normalization.
    private FileGroupIdentity FileGroupKey(WorkFileViewModel file)
    {
        var host = hostOf?.Invoke(file.Owner.AgentId)?.Trim();
        var knownHost = !string.IsNullOrEmpty(host);
        var worktree = file.Worktree;
        return new FileGroupIdentity(knownHost ? host!.ToUpperInvariant() : string.Empty,
            !knownHost || worktree is null ? file.Owner.AgentId : null,
            worktree is null ? null : NormalizeWorktreePath(worktree.Path), worktree?.Branch);
    }

    private static string NormalizeWorktreePath(string path)
    {
        var windows = path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal)
            || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';
        if (windows) return path.Replace('\\', '/').TrimEnd('/').ToUpperInvariant();
        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private sealed record FileGroupIdentity(string Host, Guid? UnknownOwner, string? Path, string? Branch);

    private void SetProjection(WorkProjection next, WorkChange change)
    {
        fileRows = null;
        projection = next;
        version++;
        OnPropertyChanged(string.Empty);
        Changed?.Invoke(change);
    }

    private int? Total(Func<WorkFileViewModel, int?> lines)
    {
        var known = projection.Files.Select(lines).Where(value => value is not null).ToArray();
        return known.Length == 0 ? null : known.Sum(value => value!.Value);
    }

    private static string Describe(int? value) => value is { } known ? known.ToString(CultureInfo.InvariantCulture) : Loc.T("Update.0057");

    private static bool SameSessions(WorkBuild before, WorkBuild after) =>
        before.Friends.Select(friend => (friend.Owner.AgentId, friend.SessionKey)).OrderBy(pair => pair.AgentId)
            .SequenceEqual(after.Friends.Select(friend => (friend.Owner.AgentId, friend.SessionKey)).OrderBy(pair => pair.AgentId));
}

public sealed record WorkChange(bool ScopeChanged, bool SessionsChanged, bool Cleared);
