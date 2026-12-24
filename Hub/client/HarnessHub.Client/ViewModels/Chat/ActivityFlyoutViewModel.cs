using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>What a pill's flyout shows: the friend's task list, or one step's (or the unplanned) activity.</summary>
public enum ActivityFlyoutMode { Plan, Activity, Subagents, Messages }

/// <summary>
/// The flyout a pill segment opens in place (2026-11-07 user: “点击 Step 后在所在的位置弹开任务清单，点击后面的活动弹开活动界面”).
/// Plan: the friend's task list (current task, progress, steps); a step opens its own activity. Activity: the timeline of the step
/// in progress (or the step picked from the list, or the unplanned activity), newest first, the running item ticking each second.
/// Reads the conversation's work snapshots (kept coming while open) for live rounds, or strictly isolates a historical round's
/// own persisted/frozen plan and attributed operations so clicking a historical Step never pulls a newer round's live plan.
/// </summary>
public sealed class ActivityFlyoutViewModel : ObservableObject, IDisposable
{
    private readonly GroupViewModel group;
    private Action<WorkChange>? onWork;
    private readonly FriendActivityBubbleViewModel? sourceBubble;
    private bool isHistoricalRound;
    private WorkPlanViewModel? historicalPlan;
    private WorkPlanEntryViewModel? historicalActivityEntry;
    private bool hasPlanEntriesNotRecorded;
    private string? historicalStepBadge;
    private IReadOnlyList<PlanSegmentItem> historicalPlanSegments = [];
    private (string SessionKey, string Id)? pinned;
    private ActivityLocateTarget? locateTarget;
    private WorkItemViewModel? highlightedItem;
    private int locateVersion;
    private int expandedLocateVersion;
    private bool disposed;
    private bool showsAllItems;
    private (string SessionKey, string Id)? displayScope;

    /// <summary>How many activities a timeline lists before the reader asks for the rest.</summary>
    public const int InitialItemLimit = 12;

    public ActivityFlyoutViewModel(GroupViewModel group, MemberViewModel member, ActivityFlyoutMode mode, FriendActivityBubbleViewModel? sourceBubble = null)
    {
        this.group = group;
        this.sourceBubble = sourceBubble;
        Member = member;
        AgentId = member.AgentId ?? Guid.Empty;
        Mode = mode;
        if (sourceBubble?.IsHistoricalSnapshot != true)
        {
            onWork = _ => Refresh();
            group.Work.Changed += onWork;
            group.Thinking.EntriesChanged += Refresh;
            if (sourceBubble is not null) sourceBubble.PropertyChanged += OnBubbleChanged;
            group.Work.SetWatched(this, true);
        }
        Refresh();
    }

    // Native turn history is a closed data source. Never subscribe this instance to current
    // activity, or assume that a recorded command belongs to any particular plan step.
    internal ActivityFlyoutViewModel(GroupViewModel group, MemberViewModel member, MemberDetailTurnViewModel.Section section)
    {
        this.group = group;
        Member = member;
        AgentId = member.AgentId ?? Guid.Empty;
        Mode = section.Mode;
        isHistoricalRound = true;
        IsTurnSnapshot = true;
        var data = section.Snapshot;
        var owner = new WorkOwner(AgentId, member.Name, member.Initial, member.StartColor, member.EndColor,
            member.AvatarImage, IsCurrent: false);
        switch (Mode)
        {
            case ActivityFlyoutMode.Plan:
                var plan = new ReceiverWorkSnapshot
                {
                    UpdatedAt = default, Files = [], Steps = [],
                    Plan = data.Tasks.Select((task, index) => new ReceiverWorkPlanEntry
                    {
                        Id = $"{section.TurnKey}/task/{index}", Text = task.Text, Status = task.Status
                    }).ToArray()
                };
                historicalPlan = new WorkPlanViewModel(owner, section.TurnKey, plan, showOwner: false, default);
                break;
            case ActivityFlyoutMode.Activity:
                var commands = new ReceiverWorkActivity
                {
                    Items = data.Commands.Select((command, index) => new ReceiverWorkItem
                    {
                        Id = $"{section.TurnKey}/command/{index}", Kind = ReceiverWorkItemKinds.Command,
                        Command = command.Preview, Status = command.Status, StartedAt = default,
                        DurationMs = command.DurationMs is { } ms ? (int)Math.Clamp(ms, 0, int.MaxValue) : null
                    }).ToArray()
                };
                historicalActivityEntry = new WorkPlanEntryViewModel(owner, section.TurnKey, commands, default);
                break;
            case ActivityFlyoutMode.Subagents:
                var labels = data.SubagentLabels.ToList();
                if (data.SubagentCount is { } count && count > labels.Count)
                    labels.Add(Loc.F("Member.Card.UnnamedAgents", count - labels.Count));
                Records = labels;
                break;
            case ActivityFlyoutMode.Messages:
                Records = data.Messages;
                break;
        }
        Refresh();
    }

    private void OnBubbleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(FriendActivityBubbleViewModel.AttributedTimelineActivities))
            Refresh();
    }

    internal GroupViewModel Group => group;
    public MemberViewModel Member { get; }
    public Guid AgentId { get; }
    public string Name => Member.Name;
    public bool IsHistoricalRound => isHistoricalRound;
    public bool IsTurnSnapshot { get; }
    public IReadOnlyList<string> Records { get; } = [];
    public bool CanPopOut => !IsTurnSnapshot && sourceBubble is null && Member.AgentId is not null;
    public ActivityFlyoutMode Mode { get; private set; }
    public bool IsPlanMode => Mode == ActivityFlyoutMode.Plan;
    public bool IsActivityMode => Mode == ActivityFlyoutMode.Activity;

    public WorkPlanViewModel? Plan { get; private set; }
    public bool HasPlan => Plan is { HasPlan: true };
    public bool HasPlanEntriesNotRecorded => hasPlanEntriesNotRecorded;
    public IReadOnlyList<PlanSegmentItem> HistoricalPlanSegments => historicalPlanSegments;
    public bool HasCurrentTask => Plan?.HasCurrentTask == true;

    /// <summary>The activity shown in <see cref="ActivityFlyoutMode.Activity"/>.</summary>
    public WorkPlanEntryViewModel? Entry { get; private set; }
    public ActivityLocateTarget? LocateTarget => locateTarget;
    /// <summary>The exact work item located by <see cref="ShowActivityItem"/>, matched by ID (never by text).</summary>
    public WorkItemViewModel? LocatedItem { get; private set; }
    public int LocateVersion => locateVersion;
    public bool HasEntry => Entry is not null;
    public bool HasItems => Entry?.HasActivity == true;
    /// <summary>The activities actually listed: the newest <see cref="InitialItemLimit"/> until the reader expands the rest.</summary>
    public IReadOnlyList<WorkItemViewModel> DisplayItems { get; private set; } = [];
    public int TotalItemCount => Entry?.Items.Count ?? 0;
    public int HiddenItemCount => Math.Max(0, TotalItemCount - DisplayItems.Count);
    public bool HasHiddenItems => HiddenItemCount > 0;
    /// <summary>A long timeline keeps its total on screen, folded or not.</summary>
    public bool ShowsItemCount => TotalItemCount > InitialItemLimit;
    public string TotalItemsText => Loc.F("Chat.Activity.TotalItems", TotalItemCount);
    public string ShowAllItemsText => Loc.F("Chat.Activity.ShowAllItems", HiddenItemCount);
    /// <summary>Back to the task list from a step's activity.</summary>
    public bool CanShowPlan => IsActivityMode && (HasPlan || HasPlanEntriesNotRecorded);

    public string Heading => Mode switch
    {
        ActivityFlyoutMode.Plan => Loc.T("Chat.0098"),
        ActivityFlyoutMode.Subagents => Loc.T("Chat.List.Subagents"),
        ActivityFlyoutMode.Messages => Loc.T("Member.Card.Received"),
        _ => Entry is { IsPlanStep: true } step ? step.StepText : Loc.T("Chat.0099")
    };
    public string? SubHeading => IsPlanMode
        ? HasPlan ? Plan!.StepText : HasPlanEntriesNotRecorded ? historicalStepBadge : null
        : Entry is { IsPlanStep: true } step ? step.Text : Entry is null || IsHistoricalRound ? null : Loc.T("Chat.0100");
    public string EmptyText => IsPlanMode ? Loc.F("Chat.0101", Name)
        : Entry?.EmptyActivityText ?? Loc.F("Chat.0102", Name);
    public bool ShowsEmpty => IsPlanMode ? (!HasPlan && !HasPlanEntriesNotRecorded) : IsActivityMode && !HasItems;
    public string AccessibleName => Loc.F("Chat.0103", Name, Heading) + (SubHeading is { } sub ? "，" + sub : string.Empty);

    public void ShowPlan()
    {
        ClearLocateTarget();
        pinned = null;
        Mode = ActivityFlyoutMode.Plan;
        Refresh();
    }

    /// <summary>One step's activity, kept across refreshes while the step exists.</summary>
    public void ShowStep(WorkPlanEntryViewModel entry)
    {
        ClearLocateTarget();
        pinned = (entry.SessionKey, entry.Id);
        Mode = ActivityFlyoutMode.Activity;
        Refresh();
    }

    public void ShowActivity()
    {
        ClearLocateTarget();
        pinned = null;
        Entry = null; // an explicit request picks afresh instead of staying on what was shown
        Mode = ActivityFlyoutMode.Activity;
        Refresh();
    }

    /// <summary>
    /// Opens the timeline containing <paramref name="target"/> and locates that exact work item by ID
    /// (unfolding hidden older rows if needed and expanding/highlighting only the matched item).
    /// </summary>
    public void ShowActivityItem(ActivityLocateTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ClearHighlight();
        locateTarget = target;
        pinned = (target.SessionKey, target.StepId);
        locateVersion++;
        Mode = ActivityFlyoutMode.Activity;
        Refresh();
    }

    /// <summary>Lists the activities the first screen left out (2026-12-13 用户：“命令窗口打开全部的活动…限制首屏展开量”).</summary>
    public void ShowAllItems()
    {
        if (showsAllItems) return;
        showsAllItems = true;
        Refresh();
    }

    /// <summary>Publishes the timeline and the folded view of it. Another timeline starts folded again.</summary>
    private void Publish()
    {
        var scope = Entry is { } entry ? (entry.SessionKey, entry.Id) : ((string, string)?)null;
        if (scope != displayScope)
        {
            displayScope = scope;
            showsAllItems = false;
        }

        var items = Entry?.Items ?? [];
        if (locateTarget is { ItemId: { Length: > 0 } targetId } && items.Count > InitialItemLimit)
        {
            var matchIndex = -1;
            for (var index = 0; index < items.Count; index++)
            {
                if (items[index].Id == targetId) { matchIndex = index; break; }
            }
            if (matchIndex >= 0 && matchIndex < items.Count - InitialItemLimit)
                showsAllItems = true;
        }

        DisplayItems = showsAllItems || items.Count <= InitialItemLimit
            ? items
            : items.Skip(items.Count - InitialItemLimit).ToArray();

        UpdateLocatedItem(items);
        OnPropertyChanged(string.Empty);
    }

    private void UpdateLocatedItem(IReadOnlyList<WorkItemViewModel> items)
    {
        if (locateTarget is not { ItemId: { Length: > 0 } targetId })
        {
            ClearHighlight();
            LocatedItem = null;
            return;
        }

        var found = DisplayItems.FirstOrDefault(item => item.Id == targetId);
        if (!ReferenceEquals(highlightedItem, found))
        {
            ClearHighlight();
        }
        foreach (var item in items)
        {
            if (!ReferenceEquals(item, found) && item.IsHighlighted)
                item.IsHighlighted = false;
        }
        LocatedItem = found;
        if (found is not null)
        {
            highlightedItem = found;
            found.IsHighlighted = true;
            if (expandedLocateVersion != locateVersion)
            {
                expandedLocateVersion = locateVersion;
                if (found.CanExpand) found.IsExpanded = true;
            }
        }
    }

    private void ClearLocateTarget()
    {
        locateTarget = null;
        ClearHighlight();
        LocatedItem = null;
    }

    private void ClearHighlight()
    {
        if (highlightedItem is null) return;
        highlightedItem.IsHighlighted = false;
        highlightedItem = null;
    }

    private void Refresh()
    {
        if (disposed) return;
        var now = DateTimeOffset.UtcNow;

        // A member's current plan can change rounds while the popup is still open.
        // Follow the originating bubble until it freezes, then keep that round only.
        if (!isHistoricalRound && sourceBubble is { IsHistoricalSnapshot: true })
        {
            isHistoricalRound = true;
            StopWatching();
            (historicalPlan, historicalActivityEntry, hasPlanEntriesNotRecorded, historicalStepBadge, historicalPlanSegments) =
                BuildHistoricalRoundData(sourceBubble);
        }
        if (isHistoricalRound)
        {
            Plan = historicalPlan;
            // Persisted steps can be reconstructed under a different session key within this round.
            Entry = pinned is { } histKey
                ? WithStepActivity(Plan?.Entries.FirstOrDefault(step => step.Id == histKey.Id), now)
                : historicalActivityEntry;
            Publish();
            return;
        }

        Plan = sourceBubble is not null && (locateTarget is null || sourceBubble.Plan?.SessionKey == locateTarget.SessionKey)
            ? sourceBubble.Plan
            : AgentId != Guid.Empty ? group.Work.FindPlan(AgentId) : null;
        if (pinned is { } key)
        {
            var matched = ResolvePinnedEntry(Plan, key, locateTarget?.ItemId);
            Entry = WithStepActivity(matched, now);
            foreach (var item in Entry?.Items ?? []) item.Tick(now);
            Publish();
            return;
        }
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
        Entry = (Plan?.Current is { IsActive: true } active ? active : null)
            ?? Newest(shown, Plan?.LatestTimeline);
        Entry = WithStepActivity(Entry, now);
        // Only this unpinned tool-count entry can fall back to the round's activity.
        if (Entry is not { HasActivity: true } && sourceBubble is { AttributedTimelineActivities.Count: > 0 })
            Entry = BuildAttributedActivityEntry(sourceBubble, live: true, now);
        foreach (var item in Entry?.Items ?? []) item.Tick(now);
        Publish();
    }

    private WorkPlanEntryViewModel? WithStepActivity(WorkPlanEntryViewModel? step, DateTimeOffset now)
    {
        if (step is not { IsPlanStep: true, HasActivity: false } || sourceBubble is null) return step;
        // The projection has already restricted this timeline to the bubble's action.
        var items = sourceBubble.AttributedTimelineActivities
            .Where(activity => activity.SessionKey == step.SessionKey && activity.PlanEntryId == step.Id)
            .Select(ToWorkItem).ToArray();
        if (items.Length == 0) return step;
        var entry = new ReceiverWorkPlanEntry
        {
            Id = step.Id, Text = step.Text, Status = step.Status, StartedAt = step.StartedAt, CompletedAt = step.CompletedAt
        };
        return new WorkPlanEntryViewModel(step.Owner with { IsCurrent = !isHistoricalRound }, step.SessionKey,
            entry, step.Index, step.Total,
            new ReceiverWorkStep { PlanEntryId = step.Id, Items = items, ItemsTruncated = step.ItemsTruncated }, now);
    }

    private static (WorkPlanViewModel? Plan, WorkPlanEntryViewModel? FallbackActivity, bool EntriesNotRecorded, string? StepBadge, IReadOnlyList<PlanSegmentItem> Segments)
        BuildHistoricalRoundData(FriendActivityBubbleViewModel bubble)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new WorkOwner(
            bubble.Member.AgentId ?? Guid.Empty,
            bubble.Member.Name,
            bubble.Member.Initial,
            bubble.Member.StartColor,
            bubble.Member.EndColor,
            bubble.Member.AvatarImage,
            IsCurrent: false);
        var attributedEntry = BuildAttributedActivityEntry(bubble, live: false, now);
        if (attributedEntry is null && bubble.Plan is { } frozen && bubble.HasTools)
        {
            var activity = new ReceiverWorkActivity
            {
                Items = bubble.FrozenTools().Select(item => item.Source).ToArray(),
                ItemsTruncated = frozen.Entries.Any(step => step.ItemsTruncated) || frozen.UnplannedActivity?.ItemsTruncated == true
            };
            attributedEntry = new WorkPlanEntryViewModel(owner, frozen.SessionKey, activity, now);
        }

        if (bubble.DurableSnapshot?.Plan is { } durablePlan)
        {
            if (durablePlan.Entries is { Count: > 0 } persistedEntries)
            {
                var sessionKey = bubble.AttributedTimelineActivities.FirstOrDefault()?.SessionKey
                    ?? bubble.ActionId
                    ?? "snapshot";
                var groupedSteps = new Dictionary<string, List<ReceiverWorkItem>>(StringComparer.Ordinal);
                var unplannedItems = new List<ReceiverWorkItem>();
                foreach (var act in bubble.AttributedTimelineActivities)
                {
                    var item = ToWorkItem(act);
                    if (!string.IsNullOrWhiteSpace(act.PlanEntryId))
                    {
                        if (!groupedSteps.TryGetValue(act.PlanEntryId!, out var list))
                            groupedSteps[act.PlanEntryId!] = list = [];
                        list.Add(item);
                    }
                    else
                    {
                        unplannedItems.Add(item);
                    }
                }

                var steps = groupedSteps.Select(pair => new ReceiverWorkStep
                {
                    PlanEntryId = pair.Key,
                    Items = pair.Value
                }).ToArray();

                var snapshot = new ReceiverWorkSnapshot
                {
                    UpdatedAt = durablePlan.PlanUpdatedAt ?? bubble.DurableSnapshot.ObservedAt ?? now,
                    PlanUpdatedAt = durablePlan.PlanUpdatedAt,
                    Plan = persistedEntries,
                    Steps = steps,
                    UnplannedActivity = unplannedItems.Count > 0 ? new ReceiverWorkActivity { Items = unplannedItems } : null,
                    Files = []
                };
                var planVm = new WorkPlanViewModel(owner, sessionKey, snapshot, showOwner: false, now);
                return (planVm, attributedEntry, false, bubble.StepBadge, bubble.PlanSegments.ToArray());
            }

            if (durablePlan.Entries is null && durablePlan.StepsTotal is > 0)
            {
                return (null, attributedEntry, true, bubble.StepBadge, bubble.PlanSegments.ToArray());
            }
        }

        return (bubble.Plan, attributedEntry, bubble.HasPlanEntriesNotRecorded, bubble.StepBadge, bubble.PlanSegments.ToArray());
    }

    private static WorkPlanEntryViewModel? BuildAttributedActivityEntry(FriendActivityBubbleViewModel bubble, bool live, DateTimeOffset now)
    {
        if (bubble.AttributedTimelineActivities.Count == 0) return null;
        var owner = new WorkOwner(
            bubble.Member.AgentId ?? Guid.Empty,
            bubble.Member.Name,
            bubble.Member.Initial,
            bubble.Member.StartColor,
            bubble.Member.EndColor,
            bubble.Member.AvatarImage,
            IsCurrent: live);
        var sessionKey = bubble.AttributedTimelineActivities[0].SessionKey ?? bubble.ActionId ?? "round";
        var items = bubble.AttributedTimelineActivities.Select(ToWorkItem).ToArray();
        return new WorkPlanEntryViewModel(owner, sessionKey, new ReceiverWorkActivity { Items = items }, now);
    }

    private static ReceiverWorkItem ToWorkItem(TimelineActivityView act)
    {
        var kind = act.Subtype?.ToLowerInvariant() switch
        {
            "command" or "shell" or "bash" => ReceiverWorkItemKinds.Command,
            "read" => ReceiverWorkItemKinds.Read,
            "edit" or "write" => ReceiverWorkItemKinds.Edit,
            "search" => ReceiverWorkItemKinds.Search,
            "web" or "fetch" => ReceiverWorkItemKinds.Fetch,
            _ => ReceiverWorkItemKinds.Tool
        };
        return new ReceiverWorkItem
        {
            Id = act.ActivityId,
            Kind = kind,
            Title = string.IsNullOrWhiteSpace(act.Summary) ? act.Subtype : act.Summary,
            Status = act.Status,
            StartedAt = act.StartedAt == default ? act.ObservedAt : act.StartedAt,
            EndedAt = act.EndedAt,
            DurationMs = act.DurationMs.HasValue ? (int)Math.Clamp(act.DurationMs.Value, 0, int.MaxValue) : null
        };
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

    private static WorkPlanEntryViewModel? ResolvePinnedEntry(WorkPlanViewModel? plan, (string SessionKey, string Id) key, string? targetItemId)
    {
        if (plan is null) return null;
        var direct = string.IsNullOrEmpty(key.Id)
            ? (plan.UnplannedActivity is { } unplanned && unplanned.SessionKey == key.SessionKey ? unplanned : null)
            : plan.Entries.FirstOrDefault(step => step.SessionKey == key.SessionKey && step.Id == key.Id);
        if (string.IsNullOrEmpty(targetItemId)) return direct;
        if (direct is not null && direct.Items.Any(item => item.Id == targetItemId)) return direct;

        // If the target item moved to another timeline in the same current-branch plan, locate strictly by ID.
        if (plan.UnplannedActivity is { } fallbackUnplanned
            && fallbackUnplanned.SessionKey == key.SessionKey
            && fallbackUnplanned.Items.Any(item => item.Id == targetItemId))
        {
            return fallbackUnplanned;
        }

        foreach (var step in plan.Entries)
        {
            if (step.SessionKey == key.SessionKey && step.Items.Any(item => item.Id == targetItemId))
                return step;
        }

        return direct;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ClearLocateTarget();
        StopWatching();
    }

    private void StopWatching()
    {
        if (onWork is null) return;
        if (sourceBubble is not null) sourceBubble.PropertyChanged -= OnBubbleChanged;
        group.Work.Changed -= onWork;
        group.Thinking.EntriesChanged -= Refresh;
        onWork = null;
        group.Work.SetWatched(this, false);
    }
}
