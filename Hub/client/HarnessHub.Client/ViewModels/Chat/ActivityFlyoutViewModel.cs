using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>What a pill's flyout shows: the friend's task list, or one step's (or the unplanned) activity.</summary>
public enum ActivityFlyoutMode { Plan, Activity }

/// <summary>
/// The flyout a pill segment opens in place (2026-11-07 user: “点击 Step 后在所在的位置弹开任务清单，点击后面的活动弹开活动界面”).
/// Plan: the friend's task list (current task, progress, steps); a step opens its own activity. Activity: the timeline of the step
/// in progress (or the step picked from the list, or the unplanned activity), newest first, the running item ticking each second.
/// Reads the conversation's work snapshots (kept coming while open); a refresh keeps the rows (stable items); nothing is invented.
/// </summary>
public sealed class ActivityFlyoutViewModel : ObservableObject, IDisposable
{
    private readonly GroupViewModel group;
    private readonly Action<WorkChange> onWork;
    private (string SessionKey, string Id)? pinned;
    private bool disposed;

    public ActivityFlyoutViewModel(GroupViewModel group, MemberViewModel member, ActivityFlyoutMode mode)
    {
        this.group = group;
        Member = member;
        AgentId = member.AgentId!.Value;
        Mode = mode;
        onWork = _ => Refresh();
        group.Work.Changed += onWork;
        group.Thinking.EntriesChanged += Refresh;
        group.Work.SetWatched(this, true);
        Refresh();
    }

    public MemberViewModel Member { get; }
    public Guid AgentId { get; }
    public string Name => Member.Name;
    public ActivityFlyoutMode Mode { get; private set; }
    public bool IsPlanMode => Mode == ActivityFlyoutMode.Plan;
    public bool IsActivityMode => Mode == ActivityFlyoutMode.Activity;

    public bool IsThinking { get; private set; }
    public bool IsRetrying { get; private set; }
    /// <summary>thinking / retrying / stopped: the same status dot as the pill.</summary>
    public string Status => IsRetrying ? "retrying" : IsThinking ? "thinking" : "stopped";
    public string StateText { get; private set; } = string.Empty;

    public WorkPlanViewModel? Plan { get; private set; }
    public bool HasPlan => Plan is { HasPlan: true };
    public bool HasCurrentTask => Plan?.HasCurrentTask == true;

    /// <summary>The activity shown in <see cref="ActivityFlyoutMode.Activity"/>.</summary>
    public WorkPlanEntryViewModel? Entry { get; private set; }
    public bool HasEntry => Entry is not null;
    public bool HasItems => Entry?.HasActivity == true;
    /// <summary>Back to the task list from a step's activity.</summary>
    public bool CanShowPlan => IsActivityMode && HasPlan;

    public string Heading => IsPlanMode ? "任务清单" : Entry is { IsPlanStep: true } step ? step.StepText : "执行历史";
    public string? SubHeading => IsPlanMode
        ? HasPlan ? $"{Plan!.StepText} · 已完成 {Plan.ProgressText}" : null
        : Entry is { IsPlanStep: true } step ? step.Text : Entry is null ? null : "无计划活动";
    public string EmptyText => IsPlanMode ? $"{Name} 还没有任务清单"
        : Entry?.EmptyActivityText ?? $"{Name} 还没有活动记录";
    public bool ShowsEmpty => IsPlanMode ? !HasPlan : !HasItems;
    public string AccessibleName => $"{Name} 的{Heading}" + (SubHeading is { } sub ? "，" + sub : string.Empty) + "，" + StateText;

    public void ShowPlan()
    {
        pinned = null;
        Mode = ActivityFlyoutMode.Plan;
        Refresh();
    }

    /// <summary>One step's activity, kept across refreshes while the step exists.</summary>
    public void ShowStep(WorkPlanEntryViewModel entry)
    {
        pinned = (entry.SessionKey, entry.Id);
        Mode = ActivityFlyoutMode.Activity;
        Refresh();
    }

    public void ShowActivity()
    {
        pinned = null;
        Entry = null; // an explicit request picks afresh instead of staying on what was shown
        Mode = ActivityFlyoutMode.Activity;
        Refresh();
    }

    private void Refresh()
    {
        if (disposed) return;
        var now = DateTimeOffset.UtcNow;
        var entry = group.Thinking.Entries.FirstOrDefault(item => item.AgentId == AgentId);
        IsThinking = entry is not null;
        IsRetrying = entry?.Retrying == true;
        StateText = entry is null ? (Member.Receiver.IsPaused ? "已暂停" : "已停止")
            : (entry.Retrying ? "连不上服务，重试中" : "思考中") + (entry.Since is { } since ? " · 已 " + WorkText.Duration(now - since) : string.Empty);

        Plan = group.Work.FindPlan(AgentId);
        var picked = pinned is { } key ? Plan?.Entries.FirstOrDefault(step => step.SessionKey == key.SessionKey && step.Id == key.Id) : null;
        // Between two steps no step is active for a moment; falling back to the unplanned activity then swapped the whole
        // timeline away and back, which looked like a re-render (2026-11-08 user: “活动列表偶尔还是会发生抖动”). Keep showing
        // the entry already on screen while it still exists, until another step actually becomes active.
        var shown = Entry is { } previous
            ? Plan?.Entries.FirstOrDefault(step => step.SessionKey == previous.SessionKey && step.Id == previous.Id)
              ?? (Plan?.UnplannedActivity is { } unplanned && unplanned.SessionKey == previous.SessionKey && unplanned.Id == previous.Id ? unplanned : null)
            : null;
        // With no step in progress, show whichever timeline has the newest activity. After the last step is marked done a
        // receiver keeps recording into that step, while the unplanned timeline can be hours old; preferring the unplanned
        // one froze the flyout on stale activity (2026-11-08 user: “实际上最近都没有活动更新”). Ties keep what is shown.
        Entry = picked
            ?? (Plan?.Current is { IsActive: true } active ? active : null)
            ?? Newest(shown, Plan?.LatestTimeline);
        foreach (var item in Entry?.Items ?? []) item.Tick(now);
        OnPropertyChanged(string.Empty);
    }

    /// <summary>The candidate whose latest activity started last; earlier candidates win ties, entries without activity lose.</summary>
    private static WorkPlanEntryViewModel? Newest(params WorkPlanEntryViewModel?[] candidates)
    {
        WorkPlanEntryViewModel? best = null;
        DateTimeOffset? bestAt = null;
        foreach (var candidate in candidates)
        {
            if (candidate is null) continue;
            DateTimeOffset? at = candidate.Items.Count == 0 ? null : candidate.Items.Max(item => item.StartedAt);
            if (best is null || at > bestAt || bestAt is null && at is not null)
            {
                best = candidate;
                bestAt = at;
            }
        }

        return best;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        group.Work.Changed -= onWork;
        group.Thinking.EntriesChanged -= Refresh;
        group.Work.SetWatched(this, false);
    }
}
