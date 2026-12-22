using System.Collections.ObjectModel;
using System.Globalization;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Presentation model for the click-avatar profile card (<c>MemberDetailView</c>, 2026-12-22 refresh).
/// Separates click-card presentation from the hover card (<see cref="MemberRuntimeCardViewModel"/>):
/// omits context, model config, and turn duration; hides missing stats instead of fabricating zeroes;
/// keeps total turn count hidden when no authoritative native-session total exists; shows only the
/// current session's confirmed latest turn (plus live in-progress turn at top when running); and
/// reconciles rows in place by key so live refreshes preserve keyboard focus and expanded state.
/// </summary>
public sealed class MemberDetailCardViewModel : ObservableObject
{
    private const string ActiveTurnKey = "active";
    private const string LatestTurnKey = "latest";

    private readonly HashSet<string> expandedTurnKeys = new(StringComparer.Ordinal);
    private MemberViewModel? member;
    private GroupViewModel? group;

    public MemberDetailCardViewModel()
    {
        ObserveLanguage<MemberDetailCardViewModel>(static self => self.Refresh(self.member, self.group));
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

    // ---- Current session latest turn (+ live running turn at top) ----

    public ObservableCollection<MemberDetailTurnViewModel> Turns { get; } = [];
    public bool HasTurns => Turns.Count > 0;

    public void Refresh(MemberViewModel? nextMember, GroupViewModel? nextGroup)
    {
        var memberChanged = !ReferenceEquals(member, nextMember);
        if (memberChanged)
        {
            expandedTurnKeys.Clear();
            Turns.Clear();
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

        // 4. Current-session turns (active live turn pinned at top, followed by confirmed latest turn).
        // Reconcile in place by stable key so live refreshes never rebuild WPF containers or drop keyboard focus.
        var desired = BuildTurnSnapshots(member, group);
        ReconcileTurnsInPlace(desired);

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
        OnPropertyChanged(nameof(HasTurns));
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

    private static List<TurnSnapshot> BuildTurnSnapshots(MemberViewModel target, GroupViewModel? ownerGroup)
    {
        var now = DateTimeOffset.Now;
        var list = new List<TurnSnapshot>(2);

        // Pin active / in-progress live turn at the very top when running.
        var isRunning = target.Receiver.IsLive && (target.Receiver.IsResponding || target.Receiver.ActiveTurn is not null);
        if (isRunning)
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

        // Confirmed latest turn of the current native session only (from ChatRuntime; never mixed across sessions).
        if (target.ChatRuntime is { } runtime && BuildLatestTurnFromChatRuntime(runtime, isRunning) is { } latest)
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
            var existingIndex = FindTurnIndexByKey(snapshot.Key);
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

    private int FindTurnIndexByKey(string key)
    {
        for (var i = 0; i < Turns.Count; i++)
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
        var costText = ReceiverCostText.CompactEstimate(raw.CostEstimates?.LatestTurn);
        var isCostPartial = ReceiverCostText.IsPartial(raw.CostEstimates?.LatestTurn);
        var (throughputValue, throughputUnit) = IsLiveTurnThroughput(raw.OutputThroughput, isRunning)
            ? (null, null)
            : FormatThroughputParts(raw.OutputThroughput);

        // While a turn is actively running, live tool counters or live turn_elapsed/turn throughput alone belong
        // to the active turn and must not fabricate a separate completed-looking "latest turn" row. Also avoid
        // attributing an actively executing tool counter onto a previous completed turn row.
        var hasCompletedTurnEvidence = hasUsage || costText is not null || throughputValue is not null;
        if (isRunning && !hasCompletedTurnEvidence) return null;

        var toolCount = !(isRunning && raw.Tools?.Active is not null)
            && raw.Tools?.Calls is { Value: > 0, Quality: MetricQuality.Reported or MetricQuality.Estimated } calls
            ? (int)Math.Min(int.MaxValue, calls.Value.Value)
            : (int?)null;

        if (!hasCompletedTurnEvidence && toolCount is null) return null;

        return new TurnSnapshot(
            Key: LatestTurnKey,
            TimeText: raw.ObservedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
            IsRunning: false,
            RunningSummary: string.Empty,
            ElapsedText: string.Empty,
            InputText: FormatKnownTokens(raw.Usage?.InputTokens),
            OutputText: FormatKnownTokens(raw.Usage?.OutputTokens),
            CachedText: FormatKnownTokens(raw.Usage?.CachedInputTokens),
            ReasoningText: FormatKnownTokens(raw.Usage?.ReasoningOutputTokens),
            ThroughputValue: throughputValue,
            ThroughputUnit: throughputUnit,
            ToolCount: toolCount,
            CostText: costText,
            IsCostPartial: isCostPartial);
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
        return MetricText.Readable(counter!.Value!.Value);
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

        var formatted = rate >= 100
            ? Math.Round(rate, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)
            : rate >= 10
                ? rate.ToString("0.#", CultureInfo.InvariantCulture)
                : rate.ToString("0.##", CultureInfo.InvariantCulture);

        var estimated = sample.OutputTokens.Quality == MetricQuality.Estimated
            || sample.ElapsedMs.Quality == MetricQuality.Estimated;
        var value = estimated ? $"≈{formatted}" : formatted;
        return (value, "tok/s");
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
        bool IsCostPartial);
}

public sealed class MemberDetailTurnViewModel : ObservableObject
{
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
    public string CachedSuffixText => HasCached ? Loc.F("Member.Card.CacheShort", cachedText!) : string.Empty;

    public string? ReasoningText => reasoningText;
    public bool HasReasoning => !string.IsNullOrEmpty(reasoningText);
    public string ReasoningSuffixText => HasReasoning ? Loc.F("Member.Card.ReasoningShort", reasoningText!) : string.Empty;

    public string? ThroughputValue => throughputValue;
    public string? ThroughputUnit => throughputUnit;
    public bool HasThroughput => !string.IsNullOrEmpty(throughputValue);
    public string ThroughputCompactText => HasThroughput ? $"{throughputValue} {throughputUnit}" : string.Empty;

    public string? ToolCountText => toolCountText;
    public bool HasToolCount => !string.IsNullOrEmpty(toolCountText);

    public string? CostText => costText;
    public bool HasCost => !string.IsNullOrEmpty(costText);
    public bool IsCostPartial => isCostPartial;

    public bool HasDetailMetrics => HasInput || HasOutput || HasThroughput;
    public bool CanExpand => !isRunning && (HasCached || HasReasoning || HasThroughput);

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

    public string? ToggleToolTip => !CanExpand
        ? null
        : isExpanded ? Loc.T("Member.Card.CollapseTurn") : Loc.T("Member.Card.ExpandTurn");

    public string AccessibleText
    {
        get
        {
            var parts = new List<string>(6) { isRunning ? Loc.T("Member.Card.TurnRunning") : Loc.T("Member.Card.LatestTurn") };
            if (!string.IsNullOrEmpty(timeText)) parts.Add(timeText);
            if (isRunning)
            {
                if (!string.IsNullOrEmpty(runningSummary)) parts.Add(runningSummary);
                if (HasThroughput) parts.Add(ThroughputCompactText);
                if (HasElapsed) parts.Add(elapsedText);
            }
            else
            {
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
        isExpanded = nextExpanded && CanExpand;

        if (notify)
        {
            OnPropertyChanged(string.Empty);
        }
    }
}
