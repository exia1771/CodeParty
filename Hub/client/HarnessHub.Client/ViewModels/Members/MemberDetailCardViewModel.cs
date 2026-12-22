using System.Collections.ObjectModel;
using System.Globalization;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Presentation model for the click-avatar profile card (<c>MemberDetailView</c>, 2026-12-22 refresh).
/// Separates click-card presentation from the hover card (<see cref="MemberRuntimeCardViewModel"/>):
/// omits context, model config, and turn duration; hides missing stats instead of fabricating zeroes;
/// lists observed per-turn usage from <see cref="IFriendTurnAnchorResolver.GetSnapshots"/> (with active
/// turn pinned at top and single-turn fallback from <see cref="ChatRuntimeViewModel"/> when no snapshot
/// history is cached); and attributes tools/subagents only when reliably scoped to a single native turn.
/// </summary>
public sealed class MemberDetailCardViewModel : ObservableObject
{
    private readonly HashSet<string> expandedTurnKeys = new(StringComparer.Ordinal);
    private MemberViewModel? member;
    private GroupViewModel? group;

    public MemberDetailCardViewModel()
    {
        ObserveLanguage<MemberDetailCardViewModel>(static self => self.Refresh(self.member, self.group));
    }

    // ---- 3-cell summary strip ----

    public bool HasLifetimeCost { get; private set; }
    public string LifetimeCostCompactText { get; private set; } = string.Empty;
    public bool IsLifetimeCostPartial { get; private set; }
    public string LifetimeCostToolTip { get; private set; } = string.Empty;
    public string LifetimeCostAccessibleText { get; private set; } = string.Empty;

    public bool HasSessionTokens { get; private set; }
    public string SessionTokensCompactText { get; private set; } = string.Empty;
    public string SessionTokensToolTip { get; private set; } = string.Empty;

    public bool HasTurnCount { get; private set; }
    public string TurnCountText { get; private set; } = string.Empty;
    public string TurnCountToolTip { get; private set; } = string.Empty;

    public bool HasSummaryStats => HasLifetimeCost || HasSessionTokens || HasTurnCount;
    public bool ShowDividerAfterCost => HasLifetimeCost && (HasSessionTokens || HasTurnCount);
    public bool ShowDividerAfterTokens => HasSessionTokens && HasTurnCount;

    // ---- Remaining quota ----

    public bool HasQuota { get; private set; }
    public string? QuotaUpdatedText { get; private set; }
    public IReadOnlyList<QuotaSourceViewModel> QuotaSources { get; private set; } = [];
    public bool HasMultipleQuotaSources => QuotaSources.Count > 1;
    public string? QuotaWarningNote { get; private set; }
    public string QuotaAccessibleText { get; private set; } = string.Empty;

    // ---- Turns ----

    public ObservableCollection<MemberDetailTurnViewModel> Turns { get; } = [];
    public bool HasTurns => Turns.Count > 0;

    public void Refresh(MemberViewModel? nextMember, GroupViewModel? nextGroup)
    {
        if (!ReferenceEquals(member, nextMember))
        {
            expandedTurnKeys.Clear();
        }

        member = nextMember;
        group = nextGroup;

        if (member is null)
        {
            Clear();
            return;
        }

        // 1. Lifetime cost (hidden when unknown / missing)
        var lifetimeEstimate = member.LifetimeCost?.Estimate;
        var compactCost = ReceiverCostText.CompactEstimate(lifetimeEstimate);
        HasLifetimeCost = compactCost is not null;
        LifetimeCostCompactText = compactCost ?? string.Empty;
        IsLifetimeCostPartial = ReceiverCostText.IsPartial(lifetimeEstimate);
        LifetimeCostToolTip = BuildLifetimeCostToolTip(member);
        LifetimeCostAccessibleText = member.LifetimeCostAccessibleText;

        // 2. Session tokens (only from session-scoped usage, never fabricated by summing partial turn samples)
        var sessionTokens = MemberRuntimeCardViewModel.FormatSessionTokensCompact(member.ChatRuntime?.Runtime.SessionUsage);
        HasSessionTokens = sessionTokens is not null;
        SessionTokensCompactText = sessionTokens ?? string.Empty;
        SessionTokensToolTip = member.ChatRuntime?.ChatSessionTokenNote ?? string.Empty;

        // 3. Quota
        HasQuota = member.HasQuota;
        QuotaSources = member.Quota?.Sources ?? [];
        QuotaUpdatedText = member.Quota?.UpdatedShortTimeText;
        QuotaWarningNote = member.Quota?.FirstWarningNote;
        QuotaAccessibleText = member.QuotaAccessibleText;

        // 4. Turns (active running turn first, then completed native turns newest-first)
        var builtTurns = BuildTurns(member, group);
        Turns.Clear();
        foreach (var turn in builtTurns)
        {
            Turns.Add(turn);
        }

        HasTurnCount = Turns.Count > 0;
        TurnCountText = HasTurnCount ? Turns.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        TurnCountToolTip = HasTurnCount ? Loc.T("Member.Card.Turns") : string.Empty;

        OnPropertyChanged(string.Empty);
    }

    public void ToggleTurn(MemberDetailTurnViewModel turn)
    {
        if (turn is null || !turn.CanExpand) return;
        turn.IsExpanded = !turn.IsExpanded;
        if (turn.IsExpanded) expandedTurnKeys.Add(turn.Key);
        else expandedTurnKeys.Remove(turn.Key);
    }

    private void Clear()
    {
        HasLifetimeCost = false;
        LifetimeCostCompactText = string.Empty;
        IsLifetimeCostPartial = false;
        LifetimeCostToolTip = string.Empty;
        LifetimeCostAccessibleText = string.Empty;
        HasSessionTokens = false;
        SessionTokensCompactText = string.Empty;
        SessionTokensToolTip = string.Empty;
        HasTurnCount = false;
        TurnCountText = string.Empty;
        TurnCountToolTip = string.Empty;
        HasQuota = false;
        QuotaUpdatedText = null;
        QuotaSources = [];
        QuotaWarningNote = null;
        QuotaAccessibleText = string.Empty;
        Turns.Clear();
        OnPropertyChanged(string.Empty);
    }

    private static string BuildLifetimeCostToolTip(MemberViewModel target)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(target.LifetimeCostNote)) parts.Add(target.LifetimeCostNote);
        if (!string.IsNullOrWhiteSpace(target.LifetimeCostUpdatedText)) parts.Add(target.LifetimeCostUpdatedText);
        if (!string.IsNullOrWhiteSpace(target.LifetimeCostFrozenNote)) parts.Add(target.LifetimeCostFrozenNote);
        return string.Join("\n", parts);
    }

    private List<MemberDetailTurnViewModel> BuildTurns(MemberViewModel target, GroupViewModel? ownerGroup)
    {
        var now = DateTimeOffset.Now;
        var completedRecords = CollectCompletedSnapshotTurns(target, ownerGroup);

        // Fallback when no branch snapshot history is cached (e.g. Friends view, older Hub, or standalone fixtures):
        // show the latest reported turn from ChatRuntime if it has any real turn-level measurement.
        if (completedRecords.Count == 0 && target.ChatRuntime is { } runtime)
        {
            var fallback = BuildFallbackTurnFromChatRuntime(runtime);
            if (fallback is not null) completedRecords.Add(fallback);
        }

        // Order oldest-first to assign stable 1-based turn numbers (#1..#K), then present newest-first.
        completedRecords.Sort(static (a, b) => a.SortTime.CompareTo(b.SortTime));
        var isRunning = target.Receiver.IsLive && (target.Receiver.IsResponding || target.Receiver.ActiveTurn is not null);
        var totalCount = completedRecords.Count + (isRunning ? 1 : 0);

        var result = new List<MemberDetailTurnViewModel>(totalCount);

        // Pin active / in-progress turn at the very top.
        if (isRunning)
        {
            var activeTurn = target.Receiver.ActiveTurn;
            var startedAt = activeTurn?.StartedAt ?? target.Receiver.ActivitySince;
            var plan = ownerGroup is not null && target.AgentId is { } aid ? ownerGroup.Work.FindPlan(aid) : target.CurrentPlan;
            var runningSummary = ResolveRunningSummary(target, plan);
            var elapsed = startedAt is { } start ? FormatCompactElapsed(now - start) : string.Empty;
            var activeKey = "active:" + (activeTurn is { } current ? current.ExecutionId.ToString("N") : "live");
            result.Add(MemberDetailTurnViewModel.CreateRunning(
                key: activeKey,
                number: totalCount,
                timeText: startedAt?.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
                runningSummary: runningSummary,
                elapsedText: elapsed));
        }

        for (var i = completedRecords.Count - 1; i >= 0; i--)
        {
            var number = i + 1;
            var vm = completedRecords[i].Build(number, expandedTurnKeys.Contains(completedRecords[i].Key));
            result.Add(vm);
        }

        for (var idx = 0; idx < result.Count; idx++)
        {
            result[idx].ShowTopDivider = idx > 0;
        }

        return result;
    }

    private static string ResolveRunningSummary(MemberViewModel target, WorkPlanViewModel? plan)
    {
        if (plan?.CurrentOperation is { SummaryText.Length: > 0 } op) return op.SummaryText;
        if (plan?.Current is { Text.Length: > 0 } step) return step.Text;
        if (target.ChatRuntime?.Runtime.Tools?.Active is not null) return target.ChatRuntime.ToolsActiveText;
        return !string.IsNullOrWhiteSpace(target.ChatStatusText)
            ? target.ChatStatusText
            : Loc.T("Member.Card.TurnRunning");
    }

    private static List<CompletedTurnRecord> CollectCompletedSnapshotTurns(MemberViewModel target, GroupViewModel? ownerGroup)
    {
        var list = new List<CompletedTurnRecord>();
        if (ownerGroup is null) return list;

        var snapshots = ownerGroup.TurnAnchorResolver.GetSnapshots(ownerGroup);
        if (snapshots.Count == 0) return list;

        var seenEntries = new HashSet<string>(StringComparer.Ordinal);
        var matchingSnapshots = new List<ChatActivitySnapshotView>();
        foreach (var snapshot in snapshots)
        {
            if (snapshot?.Attribution is not { } attr || snapshot.Usage.Count == 0) continue;
            if (!MatchesMember(target, attr)) continue;
            matchingSnapshots.Add(snapshot);
        }

        if (matchingSnapshots.Count == 0) return list;

        // Pre-index reliably attributed tools & subagents ONLY for actions that map 1-to-1 to a single native turn.
        var samplesPerAction = new Dictionary<(Guid MembershipId, string ActionId), int>();
        foreach (var snap in matchingSnapshots)
        {
            if (string.IsNullOrWhiteSpace(snap.Attribution.ActionId)) continue;
            var key = (snap.Attribution.MembershipId, snap.Attribution.ActionId.Trim());
            samplesPerAction[key] = samplesPerAction.GetValueOrDefault(key) + snap.Usage.Count;
        }

        var singleTurnActions = new HashSet<(Guid MembershipId, string ActionId)>(
            samplesPerAction.Where(pair => pair.Value == 1).Select(pair => pair.Key));

        var toolsByAction = new Dictionary<(Guid MembershipId, string ActionId), List<TimelineActivityView>>();
        if (singleTurnActions.Count > 0 && ownerGroup.TimelineActivities is { Items.Count: > 0 } feed)
        {
            foreach (var row in feed.Items)
            {
                var view = row.View;
                if (!string.Equals(view.Kind, "tool", StringComparison.OrdinalIgnoreCase)) continue;
                var attr = ownerGroup.TurnAnchorResolver.ResolveActivityAttribution(ownerGroup, view);
                if (attr is not { IsConfirmed: true, MembershipId: { } mid, ActionId: { Length: > 0 } actId }) continue;
                var key = (mid, actId.Trim());
                if (!singleTurnActions.Contains(key)) continue;
                if (!toolsByAction.TryGetValue(key, out var bucket)) toolsByAction[key] = bucket = [];
                bucket.Add(view);
            }
        }

        var subagentsByAction = new Dictionary<(Guid MembershipId, string ActionId), List<string>>();
        if (singleTurnActions.Count > 0 && ownerGroup.Background is { Items.Count: > 0 } background)
        {
            foreach (var task in background.Items)
            {
                if (!task.IsSubagent) continue;
                var attr = ownerGroup.TurnAnchorResolver.ResolveBackgroundTaskAttribution(ownerGroup, task);
                if (attr is not { IsConfirmed: true, MembershipId: { } mid, ActionId: { Length: > 0 } actId }) continue;
                var key = (mid, actId.Trim());
                if (!singleTurnActions.Contains(key)) continue;
                if (!subagentsByAction.TryGetValue(key, out var bucket)) subagentsByAction[key] = bucket = [];
                if (!string.IsNullOrWhiteSpace(task.Title)) bucket.Add(task.Title.Trim());
            }
        }

        foreach (var snapshot in matchingSnapshots)
        {
            var actionKey = (snapshot.Attribution.MembershipId, snapshot.Attribution.ActionId?.Trim() ?? string.Empty);
            var canAttachActionDetails = snapshot.Usage.Count == 1 && singleTurnActions.Contains(actionKey);
            toolsByAction.TryGetValue(actionKey, out var actionTools);
            subagentsByAction.TryGetValue(actionKey, out var actionSubagents);

            foreach (var sample in snapshot.Usage)
            {
                var key = string.IsNullOrWhiteSpace(sample.EntryId)
                    ? $"{actionKey.Item1:N}:{actionKey.Item2}:{sample.ObservedAt.UtcTicks}"
                    : sample.EntryId;
                if (!seenEntries.Add(key)) continue;

                var sortTime = sample.OccurredAt ?? sample.ObservedAt;
                var toolCount = canAttachActionDetails && actionTools is { Count: > 0 } ? actionTools.Count : (int?)null;
                var subagentCount = canAttachActionDetails && actionSubagents is { Count: > 0 } ? actionSubagents.Count : (int?)null;
                var tags = canAttachActionDetails ? BuildTags(actionTools, actionSubagents) : [];

                list.Add(new CompletedTurnRecord(
                    Key: key,
                    SortTime: sortTime,
                    Usage: sample.Usage,
                    Throughput: sample.OutputThroughput,
                    Cost: sample.Cost,
                    ToolCount: toolCount,
                    SubagentCount: subagentCount,
                    ChangedFileCount: null,
                    Tags: tags));
            }
        }

        return list;
    }

    private static CompletedTurnRecord? BuildFallbackTurnFromChatRuntime(ChatRuntimeViewModel runtime)
    {
        var raw = runtime.Runtime;
        var hasUsage = raw.Usage is not null && raw.Usage.Coverage != "unsupported"
            && (MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.InputTokens)
                || MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.OutputTokens)
                || MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.CachedInputTokens)
                || MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.ReasoningOutputTokens));
        var hasCost = ReceiverCostText.HasEstimate(raw.CostEstimates?.LatestTurn);
        var toolCount = raw.Tools?.Calls is { Value: > 0, Quality: MetricQuality.Reported or MetricQuality.Estimated } calls
            ? (int)Math.Min(int.MaxValue, calls.Value.Value)
            : (int?)null;
        var hasThroughput = runtime.HasThroughputValue;

        if (!hasUsage && !hasCost && toolCount is null && !hasThroughput) return null;

        return new CompletedTurnRecord(
            Key: "latest:" + raw.ObservedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
            SortTime: raw.ObservedAt,
            Usage: raw.Usage,
            Throughput: raw.OutputThroughput,
            Cost: raw.CostEstimates?.LatestTurn,
            ToolCount: toolCount,
            SubagentCount: null,
            ChangedFileCount: null,
            Tags: []);
    }

    private static bool MatchesMember(MemberViewModel target, ActivityTurnAttribution attr)
    {
        if (target.MembershipId is { } mid && mid != Guid.Empty && attr.MembershipId != Guid.Empty)
            return attr.MembershipId == mid;
        if (target.AgentId is { } aid && aid != Guid.Empty && attr.AgentId != Guid.Empty)
            return attr.AgentId == aid;
        return false;
    }

    private static IReadOnlyList<MemberDetailTagItem> BuildTags(
        List<TimelineActivityView>? tools,
        List<string>? subagents)
    {
        var tags = new List<MemberDetailTagItem>();
        if (tools is { Count: > 0 })
        {
            foreach (var group in tools
                .GroupBy(item => NormalizeSubtypeLabel(item.Subtype))
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                tags.Add(new MemberDetailTagItem(group.Key, group.Count().ToString(CultureInfo.InvariantCulture), IsSubagent: false));
            }
        }

        if (subagents is { Count: > 0 })
        {
            foreach (var name in subagents)
            {
                tags.Add(new MemberDetailTagItem(name, null, IsSubagent: true));
            }
        }

        return tags;
    }

    private static string NormalizeSubtypeLabel(string? subtype) => (subtype ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "command" => Loc.T("Settings.0171"),
        "read" => Loc.T("Member.0198"),
        "edit" => Loc.T("Member.0199"),
        "search" => Loc.T("Background.0048"),
        "fetch" => Loc.T("Member.0200"),
        "skill" => "Skill",
        _ => Loc.T("Ui.0010")
    };

    private static string FormatCompactElapsed(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        var totalSeconds = (int)Math.Floor(span.TotalSeconds);
        if (totalSeconds < 60) return $"{totalSeconds}s";
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return $"{minutes}:{seconds:00}";
    }

    private sealed record CompletedTurnRecord(
        string Key,
        DateTimeOffset SortTime,
        ReceiverRuntimeUsage? Usage,
        ReceiverOutputThroughput? Throughput,
        ReceiverCostEstimate? Cost,
        int? ToolCount,
        int? SubagentCount,
        int? ChangedFileCount,
        IReadOnlyList<MemberDetailTagItem> Tags)
    {
        public MemberDetailTurnViewModel Build(int number, bool isExpanded)
        {
            var inputText = FormatKnownTokens(Usage?.InputTokens);
            var outputText = FormatKnownTokens(Usage?.OutputTokens);
            var cachedText = FormatKnownTokens(Usage?.CachedInputTokens);
            var reasoningText = FormatKnownTokens(Usage?.ReasoningOutputTokens);
            var (throughputValue, throughputUnit) = FormatThroughputParts(Throughput);
            var costText = ReceiverCostText.CompactEstimate(Cost);
            var isCostPartial = ReceiverCostText.IsPartial(Cost);

            return MemberDetailTurnViewModel.CreateCompleted(
                key: Key,
                number: number,
                timeText: SortTime.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
                inputText: inputText,
                outputText: outputText,
                cachedText: cachedText,
                reasoningText: reasoningText,
                throughputValue: throughputValue,
                throughputUnit: throughputUnit,
                toolCount: ToolCount,
                subagentCount: SubagentCount,
                changedFileCount: ChangedFileCount,
                costText: costText,
                isCostPartial: isCostPartial,
                tags: Tags,
                isExpanded: isExpanded);
        }

        private static string? FormatKnownTokens(CounterValue? counter)
        {
            if (!MemberRuntimeCardViewModel.IsKnownCounter(counter)) return null;
            var text = MetricText.Readable(counter!.Value!.Value);
            return counter.Quality == MetricQuality.Estimated ? Loc.F("Usage.0021", text) : text;
        }

        private static (string? Value, string? Unit) FormatThroughputParts(ReceiverOutputThroughput? sample)
        {
            if (sample is null) return (null, null);
            if (sample.OutputTokens.Quality == MetricQuality.Unsupported
                || sample.ElapsedMs.Quality == MetricQuality.Unsupported
                || sample.TokenBasis == ReceiverTokenBases.Unknown)
                return (null, null);
            if (sample.OutputTokens.Value is not { } tokens || sample.ElapsedMs.Value is not { } elapsed || elapsed <= 0)
                return (null, null);

            var rate = tokens * 1000m / elapsed;
            var number = rate == 0m
                ? "0"
                : rate >= 100m
                    ? rate.ToString("0", CultureInfo.InvariantCulture)
                    : rate >= 10m
                        ? rate.ToString("0.0", CultureInfo.InvariantCulture)
                        : rate.ToString("0.00", CultureInfo.InvariantCulture);
            var estimated = sample.OutputTokens.Quality == MetricQuality.Estimated
                || sample.ElapsedMs.Quality == MetricQuality.Estimated;
            return ((estimated ? "≈" : string.Empty) + number, "tok/s");
        }
    }
}

public sealed record MemberDetailTagItem(string Label, string? Count, bool IsSubagent)
{
    public bool HasCount => !string.IsNullOrEmpty(Count);
}

public sealed class MemberDetailTurnViewModel : ObservableObject
{
    private bool isExpanded;

    private MemberDetailTurnViewModel(
        string key,
        int number,
        string timeText,
        bool isRunning,
        string? runningSummary,
        string? elapsedText,
        string? inputText,
        string? outputText,
        string? cachedText,
        string? reasoningText,
        string? throughputValue,
        string? throughputUnit,
        int? toolCount,
        int? subagentCount,
        int? changedFileCount,
        string? costText,
        bool isCostPartial,
        IReadOnlyList<MemberDetailTagItem> tags,
        bool isExpanded)
    {
        Key = key;
        Number = number;
        NumberText = "#" + number.ToString(CultureInfo.InvariantCulture);
        TimeText = timeText;
        IsRunning = isRunning;
        RunningSummary = runningSummary ?? string.Empty;
        ElapsedText = elapsedText ?? string.Empty;
        InputText = inputText;
        OutputText = outputText;
        CachedText = cachedText;
        ReasoningText = reasoningText;
        ThroughputValue = throughputValue;
        ThroughputUnit = throughputUnit;
        ToolCountText = toolCount is > 0 ? toolCount.Value.ToString(CultureInfo.InvariantCulture) : null;
        SubagentCountText = subagentCount is > 0 ? subagentCount.Value.ToString(CultureInfo.InvariantCulture) : null;
        ChangedFileCountText = changedFileCount is > 0 ? changedFileCount.Value.ToString(CultureInfo.InvariantCulture) : null;
        CostText = costText;
        IsCostPartial = isCostPartial;
        Tags = tags;
        this.isExpanded = isExpanded && CanExpand;
    }

    public static MemberDetailTurnViewModel CreateRunning(
        string key, int number, string timeText, string runningSummary, string elapsedText) =>
        new(key, number, timeText, isRunning: true, runningSummary, elapsedText,
            null, null, null, null, null, null, null, null, null, null, false, [], false);

    public static MemberDetailTurnViewModel CreateCompleted(
        string key,
        int number,
        string timeText,
        string? inputText,
        string? outputText,
        string? cachedText,
        string? reasoningText,
        string? throughputValue,
        string? throughputUnit,
        int? toolCount,
        int? subagentCount,
        int? changedFileCount,
        string? costText,
        bool isCostPartial,
        IReadOnlyList<MemberDetailTagItem> tags,
        bool isExpanded) =>
        new(key, number, timeText, isRunning: false, null, null,
            inputText, outputText, cachedText, reasoningText, throughputValue, throughputUnit,
            toolCount, subagentCount, changedFileCount, costText, isCostPartial, tags, isExpanded);

    public string Key { get; }
    public int Number { get; }
    public string NumberText { get; }
    public string TimeText { get; }
    public bool IsRunning { get; }
    public bool ShowTopDivider { get; set; }
    public string RunningSummary { get; }
    public string ElapsedText { get; }
    public bool HasElapsed => ElapsedText.Length > 0;

    public string? InputText { get; }
    public bool HasInput => !string.IsNullOrEmpty(InputText);
    public string? OutputText { get; }
    public bool HasOutput => !string.IsNullOrEmpty(OutputText);

    public string? CachedText { get; }
    public bool HasCached => !string.IsNullOrEmpty(CachedText);
    public string CachedSuffixText => HasCached ? Loc.F("Member.Card.CacheShort", CachedText!) : string.Empty;

    public string? ReasoningText { get; }
    public bool HasReasoning => !string.IsNullOrEmpty(ReasoningText);
    public string ReasoningSuffixText => HasReasoning ? Loc.F("Member.Card.ReasoningShort", ReasoningText!) : string.Empty;

    public string? ThroughputValue { get; }
    public string? ThroughputUnit { get; }
    public bool HasThroughput => !string.IsNullOrEmpty(ThroughputValue);

    public string? ToolCountText { get; }
    public bool HasToolCount => !string.IsNullOrEmpty(ToolCountText);
    public string? SubagentCountText { get; }
    public bool HasSubagentCount => !string.IsNullOrEmpty(SubagentCountText);
    public string? ChangedFileCountText { get; }
    public bool HasChangedFileCount => !string.IsNullOrEmpty(ChangedFileCountText);

    public string? CostText { get; }
    public bool HasCost => !string.IsNullOrEmpty(CostText);
    public bool IsCostPartial { get; }

    public IReadOnlyList<MemberDetailTagItem> Tags { get; }
    public bool HasTags => Tags.Count > 0;

    public bool HasDetailMetrics => HasInput || HasOutput || HasThroughput;
    public bool CanExpand => !IsRunning && (HasCached || HasReasoning || HasThroughput || HasTags);

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            var next = value && CanExpand;
            if (SetProperty(ref isExpanded, next))
            {
                OnPropertyChanged(nameof(ToggleToolTip));
            }
        }
    }

    public string ToggleToolTip => IsExpanded ? Loc.T("Member.Card.CollapseTurn") : Loc.T("Member.Card.ExpandTurn");

    public string AccessibleText
    {
        get
        {
            if (IsRunning)
            {
                return Loc.F("Member.Card.TurnAccessible", Number, $"{RunningSummary} {ElapsedText}".Trim());
            }

            var parts = new List<string>(6);
            if (HasInput) parts.Add($"{Loc.T("Usage.0002")} {InputText}");
            if (HasOutput) parts.Add($"{Loc.T("Usage.0003")} {OutputText}");
            if (HasToolCount) parts.Add($"{Loc.T("Ui.0010")} {ToolCountText}");
            if (HasSubagentCount) parts.Add($"{Loc.T("Chat.List.Subagents")} {SubagentCountText}");
            if (HasCost) parts.Add(CostText + (IsCostPartial ? "*" : string.Empty));
            return Loc.F("Member.Card.TurnAccessible", Number, string.Join("，", parts));
        }
    }
}
