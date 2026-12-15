using System.Globalization;
using System.Windows.Threading;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// "大肥鱼 思考中 · 12 秒" above the composer. Shown only from real receiver reports: a member of the
/// open conversation whose live report says it sent a turn to its Harness (activity responding); while
/// its Harness retries an unreachable model service it reads "连不上服务，重试中" instead. A friend
/// drops out after a changed or expired report remains stopped for three seconds. An authoritative active-turn identity survives public
/// progress messages; old reports without that identity can be ended by a reply until a newer report arrives.
/// One 1 s timer runs only while something is shown.
/// Screen readers hear only the start and the end, not every second.
/// </summary>
public sealed class ThinkingIndicatorViewModel : ObservableObject
{
    private const int MaxNames = 3;
    private static readonly TimeSpan StopDelay = TimeSpan.FromSeconds(3);
    private readonly TimeProvider time;
    private readonly Dictionary<Guid, DateTimeOffset> stoppingSince = [];

    private readonly DispatcherTimer timer;
    private readonly Dictionary<Guid, DateTimeOffset> lastMessageAt = [];
    private readonly Dictionary<Guid, DateTimeOffset> respondingSeenAt = [];
    private readonly HashSet<Guid> endedByMessage = [];
    private IReadOnlyList<Candidate> candidates = [];
    private IReadOnlyList<Candidate> shown = [];
    private IReadOnlyList<Entry> entries = [];
    private string text = string.Empty;
    private string? announcement;
    private bool paused;

    /// <summary><paramref name="Retrying"/>: the Harness cannot reach its own model service and retries the turn.</summary>
    private sealed record Candidate(Guid AgentId, MemberViewModel Member, DateTimeOffset? Since, DateTimeOffset? ExpiresAt,
        bool Retrying, bool ProgressConfirmed, Guid? ExecutionId, bool HasActiveTurn, DateTimeOffset? FallbackEndClock, DateTimeOffset? ReportedAt);

    public ThinkingIndicatorViewModel(TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Recompute();
    }

    public bool IsVisible => shown.Count > 0;

    /// <summary>One friend shown in the active turn bar: when E5 work progress began (null = unconfirmed), whether retrying, and whether E5 progress is confirmed.</summary>
    public sealed record Entry(Guid AgentId, MemberViewModel Member, DateTimeOffset? Since, bool Retrying, bool ProgressConfirmed = false);

    /// <summary>Who is shown right now, in report order (the activity bar above the composer builds its rows from this).</summary>
    public IReadOnlyList<Entry> Entries => entries;

    /// <summary>After every recompute (once a second while someone is shown, and on every report).</summary>
    public event Action? EntriesChanged;

    /// <summary>The shown conversation or branch changed (<see cref="Reset"/>): what was shown no longer belongs here.</summary>
    public event Action? Cleared;

    /// <summary>The visible line; changes every second while one friend is shown.</summary>
    public string Text
    {
        get => text;
        private set => SetProperty(ref text, value);
    }

    /// <summary>Stable name for UI Automation (no ticking seconds).</summary>
    public string AccessibleText => shown.Count == 0 ? string.Empty : Grouped(shown);
    public string NamesText => shown.Count == 0 ? string.Empty : Names(shown);

    /// <summary>Live-region text: set only when someone starts or stops (cleared first so a repeat is announced again).</summary>
    public string? Announcement
    {
        get => announcement;
        private set => SetProperty(ref announcement, value);
    }

    /// <summary>Takes the members' current receiver reports (after every member re-read).</summary>
    public void Update(IEnumerable<MemberViewModel> members)
    {
        var now = time.GetUtcNow();
        var next = new List<Candidate>();
        foreach (var member in members)
        {
            if (member.AgentId is not { } agentId)
            {
                // Demo members never claim to be thinking.
                continue;
            }

            var receiver = member.Receiver;
            if (receiver.IsResponding || receiver.IsRetrying)
            {
                if (!respondingSeenAt.ContainsKey(agentId))
                {
                    respondingSeenAt[agentId] = now;
                }

                var retrying = receiver.IsRetrying;
                var progressAt = !retrying ? receiver.ActiveTurn?.NativeProgressAt : null;
                var progressConfirmed = !retrying && progressAt is not null;
                var fallbackEnd = receiver.ActiveTurn?.StartedAt ?? receiver.ActivitySince;
                var since = retrying ? (fallbackEnd ?? respondingSeenAt.GetValueOrDefault(agentId, now)) : progressAt;
                next.Add(new Candidate(agentId, member, since, receiver.ExpiresAt, retrying, progressConfirmed,
                    receiver.ActiveTurn?.ExecutionId, receiver.ActiveTurn is not null, fallbackEnd, receiver.ReportedAt));
            }
        }

        candidates = next;
        Recompute();
    }

    /// <summary>A message of this friend was stored at <paramref name="at"/> (service time): it ends a turn that began before it.</summary>
    public void MessageArrived(Guid agentId, DateTimeOffset at)
    {
        if (lastMessageAt.TryGetValue(agentId, out var previous) && previous >= at)
        {
            return;
        }

        lastMessageAt[agentId] = at;
        if (shown.Any(candidate => candidate.AgentId == agentId && !candidate.HasActiveTurn))
        {
            endedByMessage.Add(agentId);
        }

        Recompute();
    }

    /// <summary>Minimized / in the tray: stop ticking; coming back recomputes at once.</summary>
    public void SetPaused(bool value)
    {
        paused = value;
        if (paused)
        {
            timer.Stop();
        }
        else
        {
            Recompute();
        }
    }

    /// <summary>The shown conversation or branch changed: forget its activity and messages without announcing.</summary>
    public void Reset()
    {
        timer.Stop();
        candidates = [];
        shown = [];
        entries = [];
        lastMessageAt.Clear();
        respondingSeenAt.Clear();
        endedByMessage.Clear();
        stoppingSince.Clear();
        Text = string.Empty;
        Announcement = null;
        Cleared?.Invoke();
        EntriesChanged?.Invoke();
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(AccessibleText));
        OnPropertyChanged(nameof(NamesText));
    }

    public void RefreshClock() => Recompute();

    private void Recompute()
    {
        var now = time.GetUtcNow();
        var visible = candidates.Where(candidate => IsShown(candidate, now)).ToList();
        // Starts are immediate. A brief idle/stale report keeps the same presentation and elapsed origin;
        // only a stable stop removes it. This also avoids repeatedly announcing one native turn.
        foreach (var current in visible.ToArray())
        {
            stoppingSince.Remove(current.AgentId);
            if (shown.FirstOrDefault(old => old.AgentId == current.AgentId) is { } old &&
                old.Retrying == current.Retrying && old.ExecutionId == current.ExecutionId)
            {
                visible[visible.IndexOf(current)] = current with
                {
                    Since = current.Retrying ? (old.Since ?? current.Since) : (old.ProgressConfirmed ? old.Since : current.Since),
                    ProgressConfirmed = current.Retrying ? false : (old.ProgressConfirmed || current.ProgressConfirmed)
                };
            }
        }
        foreach (var old in shown.Where(old => visible.All(next => next.AgentId != old.AgentId)))
        {
            if (!stoppingSince.TryGetValue(old.AgentId, out var stoppedAt)) stoppingSince[old.AgentId] = stoppedAt = now;
            if (now - stoppedAt < StopDelay) visible.Add(old);
            else
            {
                stoppingSince.Remove(old.AgentId);
                respondingSeenAt.Remove(old.AgentId);
            }
        }
        var started = visible.Where(candidate => shown.All(old => old.AgentId != candidate.AgentId)).ToList();
        var ended = shown.Where(old => visible.All(candidate => candidate.AgentId != old.AgentId)).ToList();
        var changed = started.Count > 0 || ended.Count > 0;
        shown = visible;
        UpdateEntries(visible);

        Text = visible.Count switch
        {
            0 => string.Empty,
            1 when visible[0].Since is { } since => $"{visible[0].Member.Name} {State(visible[0])} · {Elapsed(now - since)}",
            _ => Grouped(visible)
        };

        if (changed)
        {
            var parts = new List<string>();
            if (started.Count > 0)
            {
                var startedWorking = started.Where(candidate => !candidate.Retrying && candidate.ProgressConfirmed).ToList();
                var startedProcessing = started.Except(startedWorking).ToList();
                if (startedWorking.Count > 0) parts.Add(Loc.F("Chat.TurnStartedWorking", Names(startedWorking)));
                if (startedProcessing.Count > 0) parts.Add(Loc.F("Chat.TurnStartedProcessing", Names(startedProcessing)));
            }

            var replied = ended.Where(candidate => endedByMessage.Contains(candidate.AgentId)).ToList();
            var stopped = ended.Except(replied).ToList();
            if (replied.Count > 0)
            {
                parts.Add(Loc.F("Chat.0497", Names(replied)));
            }

            if (stopped.Count > 0)
            {
                parts.Add(Loc.F("Chat.TurnFinishedWorking", Names(stopped)));
            }

            foreach (var candidate in ended)
            {
                endedByMessage.Remove(candidate.AgentId);
            }

            Announcement = null;
            Announcement = string.Join("；", parts);
            OnPropertyChanged(nameof(IsVisible));
            OnPropertyChanged(nameof(AccessibleText));
            OnPropertyChanged(nameof(NamesText));
        }

        EntriesChanged?.Invoke();
        if (visible.Count > 0 && !paused)
        {
            if (!timer.IsEnabled)
            {
                timer.Start();
            }
        }
        else
        {
            timer.Stop();
        }
    }

    private void UpdateEntries(IReadOnlyList<Candidate> visible)
    {
        if (visible.Count == 0)
        {
            entries = [];
            return;
        }

        if (entries.Count == visible.Count)
        {
            var same = true;
            for (var i = 0; i < visible.Count; i++)
            {
                var c = visible[i];
                var e = entries[i];
                if (e.AgentId != c.AgentId || !ReferenceEquals(e.Member, c.Member)
                    || e.Since != c.Since || e.Retrying != c.Retrying || e.ProgressConfirmed != c.ProgressConfirmed)
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }

        var next = new Entry[visible.Count];
        for (var i = 0; i < visible.Count; i++)
        {
            var c = visible[i];
            next[i] = new Entry(c.AgentId, c.Member, c.Since, c.Retrying, c.ProgressConfirmed);
        }
        entries = next;
    }

    private bool IsShown(Candidate candidate, DateTimeOffset now)
    {
        // An expired report is re-read by the connection before it is shown as lost; until then it is not "thinking".
        if (candidate.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            return false;
        }

        // A public progress/tool message is not a native turn-completion receipt.
        if (candidate.HasActiveTurn) return true;

        // The turn began at started_at/activity_since (or when we first saw it responding); a message at or after that ends it.
        var since = candidate.FallbackEndClock ?? respondingSeenAt.GetValueOrDefault(candidate.AgentId, now);
        return !(lastMessageAt.TryGetValue(candidate.AgentId, out var at) && at >= since &&
            (candidate.ReportedAt is null || candidate.ReportedAt <= at));
    }

    private static string State(Candidate candidate) => candidate.Retrying
        ? Loc.T("Member.0077")
        : candidate.ProgressConfirmed ? Loc.T("Usage.0033") : Loc.T("Member.TurnProcessingUnconfirmed");

    /// <summary>"甲、乙 工作中；丙 处理中 · 原生进展未确认；丁 连不上服务，重试中" (no ticking seconds).</summary>
    private static string Grouped(IReadOnlyList<Candidate> list) => string.Join("；", list
        .GroupBy(candidate => candidate.Retrying ? 2 : candidate.ProgressConfirmed ? 0 : 1)
        .OrderBy(group => group.Key)
        .Select(group => $"{Names(group.ToList())} {State(group.First())}"));

    private static string Names(IReadOnlyList<Candidate> list)
    {
        var names = list.Take(MaxNames).Select(candidate => candidate.Member.Name);
        var joined = string.Join("、", names);
        return list.Count > MaxNames ? Loc.F("Chat.0499", joined, list.Count) : joined;
    }

    private static string Elapsed(TimeSpan elapsed)
    {
        var seconds = Math.Max(0, (long)elapsed.TotalSeconds);
        return seconds < 60
            ? Loc.F("Chat.0500", seconds.ToString(CultureInfo.InvariantCulture))
            : Loc.F("Chat.0501", (seconds / 60).ToString(CultureInfo.InvariantCulture), (seconds % 60).ToString(CultureInfo.InvariantCulture));
    }
}
