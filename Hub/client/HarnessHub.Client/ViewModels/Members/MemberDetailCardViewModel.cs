using System.Collections.ObjectModel;
using System.Globalization;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>Click-avatar card. Native session totals and the branch's reported turns have separate scopes.</summary>
public sealed partial class MemberDetailCardViewModel : ObservableObject
{
    private const string ActiveTurnKey = "active";
    private const string LatestTurnKey = "latest";

    private readonly HashSet<string> expandedTurnKeys = new(StringComparer.Ordinal);
    private MemberViewModel? member;
    private GroupViewModel? group;

    public MemberDetailCardViewModel()
    {
        ToggleHistoryCommand = new RelayCommand(ToggleHistory);
        MoreHistoryCommand = new RelayCommand(() => { if (CanLoadMore) _ = ReadHistoryAsync(nextCursor); });
        RetryHistoryCommand = new RelayCommand(() => _ = ReadHistoryAsync(retryCursor));
        ObserveLanguage<MemberDetailCardViewModel>(static self =>
        {
            self.Refresh(self.member, self.group, self.historyScope is not null);
            self.NotifyHistoryChanged();
            foreach (var turn in self.Turns.Where(turn => turn.IsExpanded)) turn.RefreshDetailLabels();
        });
    }

    // ---- Summary strip (hidden per cell when missing; unsourced total turn count stays hidden) ----

    public bool HasLifetimeCost { get; private set; }
    public string LifetimeCostCompactText { get; private set; } = string.Empty;
    public bool IsLifetimeCostPartial { get; private set; }
    public string LifetimeCostToolTip { get; private set; } = string.Empty;
    public string LifetimeCostAccessibleText { get; private set; } = string.Empty;

    public bool HasSessionTokens { get; private set; }
    public string SessionTokensCompactText { get; private set; } = string.Empty;
    public string SessionTokensToolTip { get; private set; } = string.Empty;

    /// <summary>No authoritative native-session turn total exists in current contracts; keep hidden instead of guessing.</summary>
    public bool HasTurnCount => false;
    public string TurnCountText => string.Empty;
    public string TurnCountToolTip => string.Empty;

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

    // ---- Live turn and reported history ----

    public ObservableCollection<MemberDetailTurnViewModel> Turns { get; } = [];
    public bool HasTurns => Turns.Count > 0;

    // Older receivers or cards without a group still use the compact running row.
    internal bool HasLivePanel { get; set; }

    public void Refresh(MemberViewModel? nextMember, GroupViewModel? nextGroup, bool loadHistory = false)
    {
        var identityChanged = !ReferenceEquals(member, nextMember) || !ReferenceEquals(group, nextGroup);
        member = nextMember;
        group = nextGroup;
        UpdateHistoryScope(loadHistory, identityChanged);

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

        // Reconcile in place by stable key so live refreshes never rebuild WPF containers or drop keyboard focus.
        RefreshTurns();

        NotifySummaryAndSectionsChanged();
    }

    public void ToggleTurn(MemberDetailTurnViewModel turn)
    {
        if (!turn.CanExpand) return;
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

        HasQuota = false;
        QuotaSources = [];
        QuotaUpdatedText = null;
        QuotaWarningNote = null;
        QuotaAccessibleText = string.Empty;

        Turns.Clear();
        OnPropertyChanged(nameof(HasTurns));
        NotifySummaryAndSectionsChanged();
    }

    private void NotifySummaryAndSectionsChanged()
    {
        OnPropertyChanged(nameof(HasLifetimeCost));
        OnPropertyChanged(nameof(LifetimeCostCompactText));
        OnPropertyChanged(nameof(IsLifetimeCostPartial));
        OnPropertyChanged(nameof(LifetimeCostToolTip));
        OnPropertyChanged(nameof(LifetimeCostAccessibleText));
        OnPropertyChanged(nameof(HasSessionTokens));
        OnPropertyChanged(nameof(SessionTokensCompactText));
        OnPropertyChanged(nameof(SessionTokensToolTip));
        OnPropertyChanged(nameof(HasTurnCount));
        OnPropertyChanged(nameof(TurnCountText));
        OnPropertyChanged(nameof(TurnCountToolTip));
        OnPropertyChanged(nameof(HasSummaryStats));
        OnPropertyChanged(nameof(ShowDividerAfterCost));
        OnPropertyChanged(nameof(ShowDividerAfterTokens));
        OnPropertyChanged(nameof(HasQuota));
        OnPropertyChanged(nameof(QuotaUpdatedText));
        OnPropertyChanged(nameof(QuotaSources));
        OnPropertyChanged(nameof(HasMultipleQuotaSources));
        OnPropertyChanged(nameof(QuotaWarningNote));
        OnPropertyChanged(nameof(QuotaAccessibleText));
        OnPropertyChanged(nameof(ShowTurnSection));
        OnPropertyChanged(nameof(HistoryCaption));
    }

    private static string BuildLifetimeCostToolTip(MemberViewModel target)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(target.LifetimeCostText)) parts.Add(target.LifetimeCostText);
        if (!string.IsNullOrWhiteSpace(target.LifetimeCostNote)) parts.Add(target.LifetimeCostNote);
        if (!string.IsNullOrWhiteSpace(target.LifetimeCostUpdatedText)) parts.Add(target.LifetimeCostUpdatedText);
        if (!string.IsNullOrWhiteSpace(target.LifetimeCostFrozenNote)) parts.Add(target.LifetimeCostFrozenNote);
        return string.Join("\n", parts);
    }

    private void RefreshTurns()
    {
        if (member is null) return;
        ReconcileTurnsInPlace(BuildTurnSnapshots(member, group));
        OnPropertyChanged(nameof(HasTurns));
    }

    private List<TurnSnapshot> BuildTurnSnapshots(MemberViewModel target, GroupViewModel? ownerGroup)
    {
        var now = DateTimeOffset.Now;
        var list = new List<TurnSnapshot>(2);

        // Never duplicate live work in reported history.
        var isRunning = target.Receiver.IsLive && (target.Receiver.IsResponding || target.Receiver.ActiveTurn is not null);
        if (isRunning && !HasLivePanel)
        {
            var activeTurn = target.Receiver.ActiveTurn;
            var startedAt = activeTurn?.StartedAt ?? target.Receiver.ActivitySince;
            var plan = ownerGroup is not null && target.AgentId is { } aid ? ownerGroup.Work.FindPlan(aid) : target.CurrentPlan;
            var runningSummary = ResolveRunningSummary(target, plan);
            var elapsed = startedAt is { } start ? FormatCompactElapsed(now - start) : string.Empty;
            var rawThroughput = target.ChatRuntime?.Runtime.OutputThroughput;
            var (runningThroughputValue, runningThroughputUnit) = IsLiveTurnThroughput(rawThroughput, isRunning)
                ? FormatThroughputParts(rawThroughput)
                : (null, null);
            list.Add(new TurnSnapshot(
                Key: ActiveTurnKey,
                TimeText: startedAt?.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
                IsRunning: true,
                RunningSummary: runningSummary,
                ElapsedText: elapsed,
                InputText: null,
                OutputText: null,
                CachedText: null,
                ReasoningText: null,
                ThroughputValue: runningThroughputValue,
                ThroughputUnit: runningThroughputUnit,
                ToolCount: null,
                CostText: null,
                IsCostPartial: false));
        }

        // Runtime has no ledger entry identifier. Never infer a match from time, costs or token counts.
        if (history.Count > 0)
        {
            list.AddRange(historyExpanded ? history : history.Take(CollapsedTurnLimit));
        }
        // Runtime cannot prove its latest completed turn was delivered after a history clear.
        else if (ownerGroup?.Branches?.ViewedHistoryClearedAfterSeq is not > 0
                 && target.ChatRuntime is { } runtime && BuildLatestTurnFromChatRuntime(runtime, isRunning) is { } latest)
        {
            list.Add(latest);
        }

        return list;
    }

    private void ReconcileTurnsInPlace(IReadOnlyList<TurnSnapshot> desired)
    {
        var wantedKeys = new HashSet<string>(desired.Select(item => item.Key), StringComparer.Ordinal);
        for (var i = Turns.Count - 1; i >= 0; i--)
        {
            if (!wantedKeys.Contains(Turns[i].Key))
            {
                Turns.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var snapshot = desired[i];
            var showTopDivider = i > 0;
            var existingIndex = i < Turns.Count && Turns[i].Key == snapshot.Key ? i : FindTurnIndexByKey(snapshot.Key, i);
            if (existingIndex >= 0)
            {
                if (existingIndex != i)
                {
                    Turns.Move(existingIndex, i);
                }
                var existing = Turns[i];
                var expanded = existing.IsExpanded || expandedTurnKeys.Contains(snapshot.Key);
                existing.Apply(snapshot, showTopDivider, expanded);
                if (existing.IsExpanded) expandedTurnKeys.Add(existing.Key);
                else expandedTurnKeys.Remove(existing.Key);
            }
            else
            {
                var created = new MemberDetailTurnViewModel(snapshot, showTopDivider, expandedTurnKeys.Contains(snapshot.Key));
                Turns.Insert(i, created);
            }
        }
    }

    private int FindTurnIndexByKey(string key, int start)
    {
        for (var i = start; i < Turns.Count; i++)
        {
            if (string.Equals(Turns[i].Key, key, StringComparison.Ordinal)) return i;
        }
        return -1;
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

    /// <summary>
    /// Live in-progress throughput reported while a turn is running — either a stage checkpoint
    /// (<c>turn_elapsed / turn</c>) or a single-call decode sample (<c>decode / call</c>, e.g. live DSH/MiniMax
    /// reports with <c>runtime.turn = null</c> and no completed-turn usage) — belongs to the active running
    /// turn row and must not fabricate or leak onto a completed "latest turn" row.
    /// </summary>
    private static bool IsLiveTurnThroughput(ReceiverOutputThroughput? sample, bool isRunning)
    {
        if (!isRunning || sample is null) return false;
        return (string.Equals(sample.TimingBasis, ReceiverTimingBases.TurnElapsed, StringComparison.OrdinalIgnoreCase)
                && string.Equals(sample.Scope, ReceiverThroughputScopes.Turn, StringComparison.OrdinalIgnoreCase))
            || (string.Equals(sample.TimingBasis, ReceiverTimingBases.Decode, StringComparison.OrdinalIgnoreCase)
                && string.Equals(sample.Scope, ReceiverThroughputScopes.Call, StringComparison.OrdinalIgnoreCase));
    }

    private static TurnSnapshot? BuildLatestTurnFromChatRuntime(ChatRuntimeViewModel runtime, bool isRunning)
    {
        var raw = runtime.Runtime;
        var hasUsage = raw.Usage is not null && raw.Usage.Coverage != "unsupported"
            && (MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.InputTokens)
                || MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.OutputTokens)
                || MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.CachedInputTokens)
                || MemberRuntimeCardViewModel.IsKnownCounter(raw.Usage.ReasoningOutputTokens));
        var costText = ReceiverCostText.CompactEstimate(raw.CostEstimates?.LatestTurn, roundToCents: true);
        var isCostPartial = ReceiverCostText.IsPartial(raw.CostEstimates?.LatestTurn);
        var (throughputValue, throughputUnit) = IsLiveTurnThroughput(raw.OutputThroughput, isRunning)
            ? (null, null)
            : FormatThroughputParts(raw.OutputThroughput);

        // While a turn is actively running, live tool counters or live turn_elapsed/turn throughput alone belong
        // to the active turn and must not fabricate a separate completed-looking "latest turn" row. Also avoid
        // attributing an actively executing tool counter onto a previous completed turn row.
        var hasCompletedTurnEvidence = hasUsage || costText is not null || throughputValue is not null || raw.Turn is not null;
        if (isRunning && !hasCompletedTurnEvidence) return null;

        var toolCount = !(isRunning && raw.Tools?.Active is not null)
            && raw.Tools?.Calls is { Value: > 0, Quality: MetricQuality.Reported or MetricQuality.Estimated } calls
            ? (int)Math.Min(int.MaxValue, calls.Value.Value)
            : (int?)null;

        if (!hasCompletedTurnEvidence && toolCount is null) return null;

        return new TurnSnapshot(
            Key: LatestTurnKey,
            TimeText: (raw.Turn?.EndedAt ?? raw.ObservedAt).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
            IsRunning: false,
            RunningSummary: string.Empty,
            ElapsedText: raw.Turn is { } turn ? MetricText.ReadableDuration(turn.DurationMs) : string.Empty,
            InputText: hasUsage ? FormatKnownTokens(raw.Usage?.InputTokens) : null,
            OutputText: hasUsage ? FormatKnownTokens(raw.Usage?.OutputTokens) : null,
            CachedText: hasUsage ? FormatKnownTokens(raw.Usage?.CachedInputTokens) : null,
            ReasoningText: hasUsage ? FormatKnownTokens(raw.Usage?.ReasoningOutputTokens) : null,
            ThroughputValue: throughputValue,
            ThroughputUnit: throughputUnit,
            ToolCount: toolCount,
            CostText: costText,
            IsCostPartial: isCostPartial,
            ExactInput: hasUsage ? ExactTokens(raw.Usage?.InputTokens) : null,
            ExactOutput: hasUsage ? ExactTokens(raw.Usage?.OutputTokens) : null);
    }

    private static string FormatCompactElapsed(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        var totalSeconds = (int)Math.Floor(span.TotalSeconds);
        if (totalSeconds < 60) return $"{totalSeconds}s";
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return $"{minutes}:{seconds:00}";
    }

    private static string? FormatKnownTokens(CounterValue? counter)
    {
        if (!MemberRuntimeCardViewModel.IsKnownCounter(counter)) return null;
        return (counter!.Quality == MetricQuality.Estimated ? "≈" : "") + MetricText.Readable(counter.Value!.Value);
    }

    private static (string? Value, string? Unit) FormatThroughputParts(ReceiverOutputThroughput? sample)
    {
        if (sample is null) return (null, null);
        if (string.IsNullOrWhiteSpace(sample.TokenBasis) || string.Equals(sample.TokenBasis, "unknown", StringComparison.OrdinalIgnoreCase))
            return (null, null);
        if (!MemberRuntimeCardViewModel.IsKnownCounter(sample.OutputTokens) || !MemberRuntimeCardViewModel.IsKnownCounter(sample.ElapsedMs))
            return (null, null);
        var elapsedMs = sample.ElapsedMs.Value!.Value;
        if (elapsedMs <= 0) return (null, null);
        var rate = sample.OutputTokens.Value!.Value * 1000d / elapsedMs;
        if (!double.IsFinite(rate) || rate < 0) return (null, null);

        var formatted = MetricText.ReadableTokenRate(rate);

        var estimated = sample.OutputTokens.Quality == MetricQuality.Estimated
            || sample.ElapsedMs.Quality == MetricQuality.Estimated;
        var parts = formatted.Split(' ', 2);
        return (estimated ? $"≈{parts[0]}" : parts[0], parts[1]);
    }

    internal readonly record struct TurnSnapshot(
        string Key,
        string TimeText,
        bool IsRunning,
        string RunningSummary,
        string ElapsedText,
        string? InputText,
        string? OutputText,
        string? CachedText,
        string? ReasoningText,
        string? ThroughputValue,
        string? ThroughputUnit,
        int? ToolCount,
        string? CostText,
        bool IsCostPartial,
        string? ExactInput = null,
        string? ExactOutput = null,
        string? Timestamp = null,
        MemberTurnSnapshotView? Activity = null);
}

public sealed class MemberDetailTurnViewModel : ObservableObject
{
    private MemberDetailCardViewModel.TurnSnapshot lastSnapshot;
    private bool isExpanded;
    private bool showTopDivider;
    private string timeText = string.Empty;
    private bool isRunning;
    private string runningSummary = string.Empty;
    private string elapsedText = string.Empty;
    private string? inputText;
    private string? outputText;
    private string? cachedText;
    private string? reasoningText;
    private string? throughputValue;
    private string? throughputUnit;
    private string? toolCountText;
    private string? costText;
    private bool isCostPartial;

    internal MemberDetailTurnViewModel(MemberDetailCardViewModel.TurnSnapshot snapshot, bool showTopDivider, bool isExpanded)
    {
        Key = snapshot.Key;
        Apply(snapshot, showTopDivider, isExpanded, notify: false);
    }

    public string Key { get; }

    public bool ShowTopDivider => showTopDivider;
    public string TimeText => timeText;
    public bool IsRunning => isRunning;
    public string RunningSummary => runningSummary;
    public string ElapsedText => elapsedText;
    public bool HasElapsed => elapsedText.Length > 0;

    public string? InputText => inputText;
    public bool HasInput => !string.IsNullOrEmpty(inputText);
    public string? OutputText => outputText;
    public bool HasOutput => !string.IsNullOrEmpty(outputText);

    public string? CachedText => cachedText;
    public bool HasCached => !string.IsNullOrEmpty(cachedText);

    public string? ReasoningText => reasoningText;
    public bool HasReasoning => !string.IsNullOrEmpty(reasoningText);

    public string? ThroughputValue => throughputValue;
    public string? ThroughputUnit => throughputUnit;
    public bool HasThroughput => !string.IsNullOrEmpty(throughputValue);
    public string ThroughputCompactText => HasThroughput ? $"{throughputValue} {throughputUnit}" : string.Empty;

    public string? ToolCountText => toolCountText;
    public bool HasToolCount => !string.IsNullOrEmpty(toolCountText);

    public string? CostText => costText;
    public bool HasCost => !string.IsNullOrEmpty(costText);
    public bool IsCostPartial => isCostPartial;

    public string? Timestamp => lastSnapshot.Timestamp;
    public bool CanExpand => !isRunning && (HasInput || HasOutput || HasThroughput || HasCached || HasReasoning ||
        HasCost || HasElapsed || Timestamp is not null || lastSnapshot.Activity is not null);

    public sealed record Metric(string Label, string Value, string? Hint = null);
    public sealed record Section(ActivityFlyoutMode Mode, string TurnKey, MemberTurnSnapshotView Snapshot,
        string Heading, string Count, string? StepText = null)
    {
        public string Icon => Mode switch
        {
            ActivityFlyoutMode.Plan => "Tasks",
            ActivityFlyoutMode.Activity => "Terminal",
            ActivityFlyoutMode.Subagents => "Bot",
            _ => "Chat"
        };
        public string Caption => $"{Heading} {Count} {StepText}".TrimEnd();
    }

    public IEnumerable<Metric> DetailMetrics
    {
        get
        {
            if (!IsExpanded) yield break;
            if (HasInput) yield return new(Loc.T("Usage.0002"), $"{InputText} tok", lastSnapshot.ExactInput);
            if (HasOutput) yield return new(Loc.T("Usage.0003"), $"{OutputText} tok", lastSnapshot.ExactOutput);
            if (HasCached) yield return new(Loc.T("Members.Card.CacheShort"), $"{CachedText} tok");
            if (HasReasoning) yield return new(Loc.T("Member.Card.Reasoning"), $"{ReasoningText} tok");
            if (HasElapsed) yield return new(Loc.T("Chat.Activity.Elapsed"), ElapsedText);
            if (HasThroughput) yield return new(Loc.T("Member.Card.Throughput"), ThroughputCompactText);
        }
    }

    public Section? SnapshotPlan { get; private set; }
    public IReadOnlyList<Section> SnapshotMetrics { get; private set; } = [];

    private void UpdateSections()
    {
        SnapshotPlan = null;
        SnapshotMetrics = [];
        if (!IsExpanded || lastSnapshot.Activity is not { } activity) return;

        // The fraction denotes the recorded step index, not the number of completed tasks.
        if (activity.Tasks.Count > 0)
        {
            var tasks = activity.Tasks;
            var index = Enumerable.Range(0, tasks.Count).FirstOrDefault(
                i => tasks[i].Status == ReceiverWorkPlanStatuses.InProgress, -1);
            if (index < 0) index = Enumerable.Range(0, tasks.Count).FirstOrDefault(
                i => tasks[i].Status == ReceiverWorkPlanStatuses.Pending, tasks.Count - 1);
            SnapshotPlan = new(ActivityFlyoutMode.Plan, Key, activity, Loc.T("Chat.List.Tasks"),
                $"{index + 1}/{tasks.Count}", tasks[index].Text);
        }

        var metrics = new List<Section>();
        if (activity.Commands.Count > 0)
            metrics.Add(new(ActivityFlyoutMode.Activity, Key, activity,
                Loc.T("Chat.List.Tool.command"), activity.Commands.Count.ToString()));
        var agents = Math.Max(activity.SubagentLabels.Count, activity.SubagentCount ?? 0);
        if (agents > 0)
            metrics.Add(new(ActivityFlyoutMode.Subagents, Key, activity, Loc.T("Chat.List.Subagents"), agents.ToString()));
        if (activity.Messages.Count > 0)
            metrics.Add(new(ActivityFlyoutMode.Messages, Key, activity, Loc.T("Member.Card.Received"), activity.Messages.Count.ToString()));
        SnapshotMetrics = metrics;
    }

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            var next = value && CanExpand;
            if (SetProperty(ref isExpanded, next))
            {
                RefreshDetailLabels();
            }
        }
    }

    internal void RefreshDetailLabels()
    {
        OnPropertyChanged(nameof(ToggleToolTip));
        OnPropertyChanged(nameof(DetailMetrics));
        UpdateSections();
        OnPropertyChanged(nameof(SnapshotPlan));
        OnPropertyChanged(nameof(SnapshotMetrics));
    }

    public string? ToggleToolTip => !CanExpand
        ? null
        : isExpanded ? Loc.T("Member.Card.CollapseTurn") : Loc.T("Member.Card.ExpandTurn");

    public string AccessibleText
    {
        get
        {
            var parts = new List<string>(6);
            if (isRunning) parts.Add(Loc.T("Member.Card.TurnRunning"));
            else if (Timestamp is null) parts.Add(Loc.T("Member.Card.LatestTurn"));
            if (!string.IsNullOrEmpty(timeText)) parts.Add(Timestamp ?? timeText);
            if (isRunning)
            {
                if (!string.IsNullOrEmpty(runningSummary)) parts.Add(runningSummary);
                if (HasThroughput) parts.Add(ThroughputCompactText);
                if (HasElapsed) parts.Add(elapsedText);
            }
            else
            {
                if (HasElapsed) parts.Add($"{Loc.T("Usage.0321")} {elapsedText}");
                if (HasInput) parts.Add($"{Loc.T("Usage.0002")} {inputText}");
                if (HasOutput) parts.Add($"{Loc.T("Usage.0003")} {outputText}");
                if (HasToolCount) parts.Add($"{Loc.T("Ui.0010")} {toolCountText}");
                if (HasCost) parts.Add(isCostPartial ? $"{costText}*" : costText!);
            }
            return string.Join(" · ", parts);
        }
    }

    internal void Apply(MemberDetailCardViewModel.TurnSnapshot snapshot, bool nextShowTopDivider, bool nextExpanded, bool notify = true)
    {
        var previousActivity = lastSnapshot.Activity;
        var sameActivity = SameActivity(previousActivity, snapshot.Activity);
        if (sameActivity && snapshot.Activity is not null)
            snapshot = snapshot with { Activity = previousActivity };
        if (notify && snapshot == lastSnapshot && nextShowTopDivider == showTopDivider && nextExpanded == isExpanded) return;
        lastSnapshot = snapshot;
        var nextToolCountText = snapshot.ToolCount is > 0 ? snapshot.ToolCount.Value.ToString(CultureInfo.InvariantCulture) : null;
        var nextRunningSummary = snapshot.RunningSummary ?? string.Empty;
        var nextElapsedText = snapshot.ElapsedText ?? string.Empty;

        showTopDivider = nextShowTopDivider;
        timeText = snapshot.TimeText;
        isRunning = snapshot.IsRunning;
        runningSummary = nextRunningSummary;
        elapsedText = nextElapsedText;
        inputText = snapshot.InputText;
        outputText = snapshot.OutputText;
        cachedText = snapshot.CachedText;
        reasoningText = snapshot.ReasoningText;
        throughputValue = snapshot.ThroughputValue;
        throughputUnit = snapshot.ThroughputUnit;
        toolCountText = nextToolCountText;
        costText = snapshot.CostText;
        isCostPartial = snapshot.IsCostPartial;
        var expanded = nextExpanded && CanExpand;
        // Keeping the section instances preserves the popup's anchors when the live row moves
        // or a fresh page contains the same historical records.
        if (expanded != isExpanded || !sameActivity)
        {
            isExpanded = expanded;
            UpdateSections();
        }

        if (notify)
        {
            OnPropertyChanged(string.Empty);
        }
    }

    private static bool SameActivity(MemberTurnSnapshotView? previous, MemberTurnSnapshotView? next) =>
        previous == next ||
        (previous is not null && next is not null &&
         previous.SubagentCount == next.SubagentCount &&
         previous.Commands.SequenceEqual(next.Commands) &&
         previous.Tasks.SequenceEqual(next.Tasks) &&
         previous.SubagentLabels.SequenceEqual(next.SubagentLabels, StringComparer.Ordinal) &&
         previous.Messages.SequenceEqual(next.Messages, StringComparer.Ordinal));
}
