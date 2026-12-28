using System.ComponentModel;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// The one avatar hover card model shared by the chat message avatar and the 全景 dock avatar (2026-11-08).
/// It only formats what the member's current conversation projection already reported: model / reasoning and
/// cache / context / session totals come from <see cref="ChatRuntimeViewModel"/>, the optional task block from the
/// overview plan, and the account-level quota slot from <see cref="MemberViewModel.Quota"/>. Nothing is summed,
/// estimated or invented here, and a legacy task run never stands in for the current chat model.
/// </summary>
public sealed class MemberRuntimeCardViewModel : HarnessHub.Client.Mvvm.ObservableObject
{
    private readonly string? modelName;
    private readonly (string? Provider, string? ModelId, string? ReasoningEffort)? configured;

    public MemberRuntimeCardViewModel(
        MemberViewModel member,
        ChatRuntimeViewModel? runtime,
        ProjectOverviewViewModel? usage = null,
        WorkPlanViewModel? plan = null)
    {
        Member = member;
        Runtime = runtime is not { IsStale: false } && member.HistoricalRuntime is { } history
            ? new ChatRuntimeViewModel(history)
            : runtime;
        Usage = usage;
        Plan = plan;
        Context = new SessionContextViewModel(member, Runtime);

        // No receiver report at all (a new session before its first message): show what this conversation's route
        // is configured to use, marked as not confirmed by the receiver. A reported runtime always wins, and a
        // historical snapshot keeps its own values.
        configured = Runtime is null ? ResolveConfigured(member.RouteModelSettings) : null;

        // Keep the chat-model spelling directly from the runtime model without parsing localized strings.
        var modelBasis = Runtime?.Runtime.Model?.Basis;
        modelName = Runtime?.RawModelName ?? ConfiguredModelName;

        // 2026-12-22 Item 7: hover card no longer shows "（配置）"; only mark unconfirmed values on ModelText.
        ModelSuffix = modelBasis switch
        {
            HarnessHub.Contracts.Telemetry.ModelBasis.Unknown when modelName is not null => Loc.T("Member.0279"),
            _ when Runtime is null && modelName is not null => Loc.T("Member.0279"),
            _ => string.Empty
        };

        CurrentStep = plan?.Current is { IsActive: true } step ? step : null;
        SummaryMetrics = BuildSummaryMetrics();
        PropertyChangedEventManager.AddHandler(member, OnMemberPropertyChanged, string.Empty);
    }

    private void OnMemberPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (null or "" or nameof(MemberViewModel.Name)
            or nameof(MemberViewModel.MemberStatusText) or nameof(MemberViewModel.ChatStatusText)
            or nameof(MemberViewModel.CompactStatusLine) or nameof(MemberViewModel.ConnectionDot)
            or nameof(MemberViewModel.ConnectionText) or nameof(MemberViewModel.Workspace)
            or nameof(MemberViewModel.Receiver) or nameof(MemberViewModel.Presence)
            or nameof(MemberViewModel.StatusText) or nameof(MemberViewModel.CloneStartState)
            or nameof(MemberViewModel.CloneBadgeText) or nameof(MemberViewModel.ParticipationState)))
            return;

        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Connection));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(StatusLine));
        OnPropertyChanged(nameof(HasStatusLine));
        OnPropertyChanged(nameof(HoverStatusLine));
        OnPropertyChanged(nameof(HasHoverStatusLine));
        OnPropertyChanged(nameof(IsOffline));
        OnPropertyChanged(nameof(QualityText));
        OnPropertyChanged(nameof(HasQuality));
        OnPropertyChanged(nameof(ShowStaleNotice));
        OnPropertyChanged(nameof(NumbersOpacity));
        OnPropertyChanged(nameof(FreshnessText));
        OnPropertyChanged(nameof(HasHoverFooterWarning));
        OnPropertyChanged(nameof(HoverFooterWarningText));
        OnPropertyChanged(nameof(HoverFooterWarningTime));
        OnPropertyChanged(nameof(HoverFooterWarningTip));
        OnPropertyChanged(nameof(AccessibleText));
    }

    public MemberViewModel Member { get; }

    public SessionContextViewModel Context { get; }
    private long? CurrentCompactionCount => Runtime?.Runtime.Context?.CompactionCount;
    public string? ContextCompactionText =>
        (CurrentCompactionCount ?? Member.HistoricalRuntime?.Runtime.Context?.CompactionCount) is > 0 and { } count
            ? Loc.F("Member.Card.ContextCompacted", count) : null;
    public string? ContextCompactionToolTip =>
        ContextCompactionText is not null && (CurrentCompactionCount is null || IsHistorical)
            ? Loc.T("Member.Card.ContextCompactionLastKnown") : null;
    // Composition is only painted when all three parts are known. Otherwise the occupancy bar stays used / remaining.
    public double ContextFirstShare => Context.HasComposition ? Context.UsedShare * Context.SystemShare : Context.UsedShare;
    public double ContextSecondShare => Context.HasComposition ? Context.UsedShare * Context.ToolsShare : 0;
    public double ContextThirdShare => Context.HasComposition ? Context.UsedShare * Context.MessageShare : 0;

    /// <summary>The displayed branch statistics, including a historical snapshot if needed.</summary>
    public ChatRuntimeViewModel? Runtime { get; }

    /// <summary>The one-friend overview projection when the 全景 card opened; null for the chat card.</summary>
    public ProjectOverviewViewModel? Usage { get; }

    /// <summary>The overview work plan, or null in chat (the optional task block then collapses).</summary>
    public WorkPlanViewModel? Plan { get; }

    public string Name => Member.Name;

    public string? ConnectionText => Member.ConnectionText;

    public ConnectionState? Connection => Member.HasWorkspaceFailure ? ConnectionState.Blocked : Member.ConnectionDot;

    public string StatusLine => Member.CompactStatusLine;

    /// <summary>Clean hover header subtitle: "工作中 · model · reasoning", omitting any missing part and never writing "（配置）".</summary>
    public string HoverStatusLine
    {
        get
        {
            var parts = new List<string>(3);
            var state = HoverStateToken;
            if (!string.IsNullOrWhiteSpace(state)) parts.Add(state);
            if (!string.IsNullOrWhiteSpace(modelName)) parts.Add(modelName!);
            if (!string.IsNullOrWhiteSpace(CleanReasoningEffort)) parts.Add(CleanReasoningEffort!);
            return string.Join(" · ", parts);
        }
    }

    public bool HasHoverStatusLine => HoverStatusLine.Length > 0;

    private string? HoverStateToken => Member.MemberStatusText;

    /// <summary>Raw effort value without "（配置）" / "未提供" / "默认"; null when not available.</summary>
    public string? CleanReasoningEffort
    {
        get
        {
            if (Runtime?.Runtime is not { } runtime) return ConfiguredReasoningRaw;
            if (runtime.Reasoning is not { } reasoning) return null;
            if (reasoning.Basis is HarnessHub.Contracts.Telemetry.ReasoningBasis.Unsupported
                or HarnessHub.Contracts.Telemetry.ReasoningBasis.NotApplicable)
                return null;
            return string.IsNullOrWhiteSpace(reasoning.EffortRaw) ? null : reasoning.EffortRaw.Trim();
        }
    }

    /// <summary>Deduplicates dot-separated status tokens preserving order and caps at two items.</summary>
    internal static string FormatStatusLine(params string?[] sources)
    {
        var parts = new List<string>(2);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            foreach (var raw in source.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (raw.Length == 0 || !seen.Add(raw)) continue;
                parts.Add(raw);
                if (parts.Count == 2) return string.Join(" · ", parts);
            }
        }
        return string.Join(" · ", parts);
    }

    public bool HasStatusLine => StatusLine.Length > 0;

    /// <summary>"演示" for demo data, "上次" when the last report is stale or the friend is offline; empty otherwise.</summary>
    public string QualityText => IsDemo ? Loc.T("Member.0281") : ShowStaleNotice && !IsHistorical ? Loc.T("Chat.0073") : string.Empty;

    public bool HasQuality => QualityText.Length > 0;

    public bool IsDemo => Usage?.IsDemo == true || Connection == ConnectionState.Demo;

    /// <summary>Lost / disconnected / never seen: keep the header and the last values, but mark them as not live.</summary>
    public bool IsOffline => Connection is ConnectionState.Lost or ConnectionState.NotConnected or ConnectionState.NotSeen;

    public bool IsStale => Runtime?.IsStale == true || Usage?.IsStale == true;

    /// <summary>The values stay usable but must not read as live; the footer explains why.</summary>
    public bool ShowStaleNotice => Runtime is { } runtime && (runtime.IsStale || IsOffline);

    public double NumbersOpacity => ShowStaleNotice ? 0.55 : 1d;

    public string UpdatedText => Runtime?.UpdatedText ?? Loc.T("Member.0282");

    private bool IsHistorical => Runtime?.IsHistorical == true;

    public string? HistoricalRuntimeText => IsHistorical && Runtime?.Snapshot.ObservedAt is { } observedAt
        ? Loc.F("Member.0283", MetricText.UpdatedAt(observedAt, stale: false))
        : null;

    public string FreshnessText => HistoricalRuntimeText
        ?? (ShowStaleNotice ? Loc.F("Member.0284", UpdatedText) : UpdatedText);

    /// <summary>
    /// What this route is configured to use, following the composer picker's own source rule: an explicit effective
    /// selection first, then the receiver's cached native default when the route inherits it (so a friend that
    /// inherits the native default does not show an empty card). Nothing is invented beyond those two sources.
    /// </summary>
    private static (string? Provider, string? ModelId, string? ReasoningEffort)? ResolveConfigured(RouteModelSettingsView? settings)
    {
        if (settings is null) return null;
        if (settings.Effective is { ModelId.Length: > 0 } effective)
            return (effective.Provider, effective.ModelId, effective.ReasoningEffort);
        if (settings.Effective?.Source == RouteModelSources.NativeDefault && settings.Catalog?.NativeDefault is { } cached)
            return (cached.Provider, cached.ModelId, cached.ReasoningEffort);
        return null;
    }

    /// <summary>The configured model of this route; null when the configuration has none (never invented).</summary>
    private string? ConfiguredModelName => configured is { ModelId.Length: > 0 } value
        ? ModelLabel.Of(value.Provider, value.ModelId)
        : null;

    /// <summary>The configured reasoning effort of this route; null when the configuration has none (never invented).</summary>
    private string? ConfiguredReasoningRaw => configured is { ReasoningEffort.Length: > 0 } value ? value.ReasoningEffort : null;

    /// <summary>Full model text in the receiver's wording ("配置为 X", "X（未确认）", "未提供").</summary>
    public string ModelToolTip => Runtime?.ChatModelText
        ?? (modelName is null ? Loc.T("Usage.0051") : Loc.F("Member.0663", modelName));

    public bool HasModel => modelName is not null;

    public bool ModelIsMissing => !HasModel;

    /// <summary>
    /// The full model name (2026-12-10 C04): the card wraps it on its own line instead of a middle ellipsis, so a
    /// long versioned id stays readable inside the hover card where a nested tooltip cannot be relied on.
    /// </summary>
    public string ModelText => modelName is null
        ? "—"
        : modelName + ModelSuffix;

    public string ModelSuffix { get; }

    public bool IsModelConfigured => Runtime?.Runtime.Model?.Basis == HarnessHub.Contracts.Telemetry.ModelBasis.Configured;

    /// <summary>
    /// The effort the receiver reported for this route's chat (ReceiverRuntime.reasoning, acp-participation §15.1),
    /// worded like the model line and the friend detail page: "high", "high（配置）", "high（未确认）", "不提供",
    /// "不适用", "默认" when the receiver runs without an explicit effort (the Harness's own native setting applies and its
    /// value is not reported; 2026-11-08 user: “接收端……不知道引用原生配置的 effort……显示为默认”), or "未提供" when
    /// there is no runtime report at all. A requested-but-unconfirmed model setting is never used here.
    /// </summary>
    public string ReasoningValue => Runtime?.Runtime is not { } runtime
        ? ConfiguredReasoningRaw is { } configuredEffort ? Loc.F("Usage.0029", configuredEffort) : Loc.T("Usage.0051")
        : runtime.Reasoning is not { } reasoning
        ? MissingReasoningValue
        : reasoning.Basis switch
        {
            HarnessHub.Contracts.Telemetry.ReasoningBasis.Unsupported => Loc.T("Usage.0026"),
            HarnessHub.Contracts.Telemetry.ReasoningBasis.NotApplicable => Loc.T("Usage.0020"),
            _ when string.IsNullOrWhiteSpace(reasoning.EffortRaw) => MissingReasoningValue,
            HarnessHub.Contracts.Telemetry.ReasoningBasis.Configured => reasoning.EffortRaw!,
            HarnessHub.Contracts.Telemetry.ReasoningBasis.Unknown => Loc.F("Usage.0029", reasoning.EffortRaw),
            _ => reasoning.EffortRaw!
        };

    private string MissingReasoningValue => IsHistorical ? Loc.T("Usage.0051") : Loc.T("Usage.0027");

    /// <summary>Badge next to the model: "思考级别 · high"; the label stays so a bare "high" is not a mystery.</summary>
    public string ReasoningBadgeText => Loc.F("Member.0285", ReasoningValue);

    /// <summary>No real effort value (missing / unsupported / not applicable): the badge uses the subtle colour.</summary>
    public bool ReasoningIsMissing => Runtime is null
        ? ConfiguredReasoningRaw is null
        : Runtime.Runtime.Reasoning is not { } reasoning
        || reasoning.Basis is HarnessHub.Contracts.Telemetry.ReasoningBasis.Unsupported or HarnessHub.Contracts.Telemetry.ReasoningBasis.NotApplicable
        || string.IsNullOrWhiteSpace(reasoning.EffortRaw);

    public string ReasoningToolTip => Runtime?.Runtime is null
        ? ConfiguredReasoningRaw is { } configuredEffort ? Loc.F("Member.0662", configuredEffort) : Loc.T("Member.0286")
        : Runtime.Runtime.Reasoning is not { } reasoning || string.IsNullOrWhiteSpace(reasoning.EffortRaw)
              && reasoning.Basis is not (HarnessHub.Contracts.Telemetry.ReasoningBasis.Unsupported or HarnessHub.Contracts.Telemetry.ReasoningBasis.NotApplicable)
            ? IsHistorical ? Loc.T("Member.0287") : Loc.T("Member.0288")
            : Runtime.ChatReasoningText;

    public string ReasoningAccessibleText => Loc.F("Member.0289", ReasoningValue);

    /// <summary>Big cache-hit number; kept as the receiver helper's text ("40.0%", "约 63.0%", "不提供").</summary>
    public string CacheHitText => Runtime?.ChatCacheHitText ?? "—";

    public string CacheHitLabel => Runtime?.CacheHitLabel ?? Loc.T("Member.0290");

    public bool CacheHitIsMissing => !HasCacheHitBar;

    /// <summary>Only a real ratio draws the bar; unknown / unsupported / zero input keeps a text empty state.</summary>
    public bool HasCacheHitBar => Runtime?.HasCacheHitBar == true;

    public double CacheHitBarRatio => Runtime?.CacheHitBarRatio ?? 0d;

    public string CacheHitNote => Runtime?.ChatCacheHitNote ?? Loc.T("Member.0291");

    public string CacheHitAccessibleText => Runtime?.ChatCacheHitAccessibleText ?? Loc.T("Member.0292");

    public string CacheHitBarTip => Runtime?.CacheHitBarTip ?? CacheHitNote;

    public string CacheHitBarAccessibleText => Runtime?.CacheHitBarAccessibleText ?? CacheHitNote;

    public string ContextValue
    {
        get
        {
            if (Runtime is not { HasContext: true }) return "—";
            var runtime = Runtime!;
            var percent = runtime.ContextPercentText;
            return string.IsNullOrEmpty(percent)
                ? runtime.ChatContextText
                : $"{runtime.ChatContextText} · {percent}";
        }
    }

    public bool ContextIsMissing => Runtime is not { HasContext: true };

    public string ContextToolTip => Runtime is { HasContext: true }
        ? Runtime!.ChatContextDetail
        : Loc.T("Member.0293");

    public string ContextAccessibleText => ContextIsMissing
        ? Loc.T("Member.0294")
        : Loc.F("Member.0189", ContextValue);

    public string SessionTokensValue
    {
        get
        {
            if (Runtime is null) return "—";
            var runtime = Runtime!;
            if (runtime.Runtime.SessionUsage is null) return Loc.T("Usage.0051");
            return runtime.IsSessionUsageUnsupported
                ? Loc.T("Usage.0026")
                : Loc.F("Usage.0091", runtime.SessionInputText, runtime.SessionOutputText);
        }
    }

    public bool SessionTokensIsMissing => Runtime?.Runtime.SessionUsage is null || Runtime?.IsSessionUsageUnsupported == true;

    public string SessionTokensToolTip => Runtime?.ChatSessionTokenNote ?? Loc.T("Member.0295");

    public string SessionCostValue => Runtime?.SessionCostText ?? "—";

    private string SessionLabel => Runtime?.SessionLabel ?? Loc.T("Member.0107");

    public string SessionCostLabel => Loc.F("Member.0296", SessionLabel);

    public bool SessionCostIsMissing => IsHistorical
        ? Runtime?.HasSessionCostEstimate != true
        : Runtime?.Runtime.CostEstimates?.Session is null;

    public string SessionCostToolTip => Runtime?.SessionCostNote ?? Loc.T("Member.0297");

    /// <summary>
    /// The plan entry actually in progress on a live route (2026-11-24). A last-known route or an
    /// all-done plan has no confirmed current step, so the block collapses instead of guessing.
    /// </summary>
    public WorkPlanEntryViewModel? CurrentStep { get; }

    public bool HasCurrentStep => CurrentStep is not null;

    /// <summary>Compact fraction for the hover current-step pill: "1/4".</summary>
    public string CurrentStepFraction => CurrentStep is { } step
        ? (step.Total > 0 ? $"{step.Index}/{step.Total}" : step.StepText)
        : string.Empty;

    /// <summary>"Step 3 of 8 · 进行中" using the plan's own index, total and status.</summary>
    public string CurrentStepMeta => CurrentStep is { } step ? $"{step.StepText} · {step.StatusLabel}" : string.Empty;

    public string CurrentStepTitle => CurrentStep?.Text ?? string.Empty;

    /// <summary>Up to 3 hover summary tiles (Cache Hit, Session Tokens, Session Cost); missing items are omitted.</summary>
    public IReadOnlyList<HoverMetricTile> SummaryMetrics { get; }

    public bool HasSummaryMetrics => SummaryMetrics.Count > 0;

    public bool HasHoverContext => Runtime?.Runtime.Context is { } context
        && (context.UsedTokens.Value is not null || context.WindowTokens.Value is not null || Context.HasAnyKnownBreakdown);

    public bool HasHoverQuota => HoverQuotaMeters.Count > 0;

    public IReadOnlyList<QuotaMeterViewModel> HoverQuotaMeters => Member.Quota?.Sources.FirstOrDefault()?.Meters ?? [];

    public bool HasHoverFooterWarning => !string.IsNullOrEmpty(HoverFooterWarningText);

    public string? HoverFooterWarningText
    {
        get
        {
            if (Member.Quota is { HasRefreshError: true } q) return q.RefreshFailedShortText;
            if (Member.Quota is { PreviewNote: { Length: > 0 } note }) return note;
            if (HistoricalRuntimeText is { Length: > 0 } hist) return hist;
            if (ShowStaleNotice) return FreshnessText;
            return null;
        }
    }

    public string? HoverFooterWarningTime
    {
        get
        {
            if (Member.Quota is { HasRefreshError: true } q) return q.RefreshFailedTimeText;
            if (Member.Quota is { PreviewNote: { Length: > 0 } }) return Member.Quota.UpdatedShortTimeText;
            return null;
        }
    }

    public string? HoverFooterWarningTip => Member.Quota is { HasRefreshError: true } q
        ? q.RefreshFailedDetailText
        : HoverFooterWarningText;

    private IReadOnlyList<HoverMetricTile> BuildSummaryMetrics()
    {
        var tiles = new List<HoverMetricTile>(3);
        if (HasCacheHitBar)
        {
            tiles.Add(new HoverMetricTile(
                Label: Runtime?.CacheHitDetailLabel ?? Loc.T("Member.Card.CacheHit"),
                Value: CacheHitText,
                IsPartial: false,
                ToolTip: CacheHitBarTip,
                AccessibleName: CacheHitAccessibleText,
                ShowLeftDivider: tiles.Count > 0));
        }

        if (FormatSessionTokensCompact(Runtime?.Runtime.SessionUsage) is { } tokensText)
        {
            tiles.Add(new HoverMetricTile(
                Label: Loc.T("Ui.0144"),
                Value: tokensText,
                IsPartial: false,
                ToolTip: SessionTokensToolTip,
                AccessibleName: $"{Loc.T("Ui.0144")} {tokensText}",
                ShowLeftDivider: tiles.Count > 0));
        }

        var sessionEstimate = Runtime?.Runtime.CostEstimates?.Session;
        if (ReceiverCostText.CompactEstimate(sessionEstimate, roundToCents: true) is { } costText)
        {
            tiles.Add(new HoverMetricTile(
                Label: Loc.T("Member.Card.SessionCost"),
                Value: costText,
                IsPartial: ReceiverCostText.IsPartial(sessionEstimate),
                ToolTip: SessionCostToolTip,
                AccessibleName: Runtime?.SessionCostLine ?? $"{Loc.T("Member.Card.SessionCost")} {costText}",
                ShowLeftDivider: tiles.Count > 0));
        }

        return tiles;
    }

    internal static string? FormatSessionTokensCompact(ReceiverRuntimeUsage? usage)
    {
        if (usage is null || usage.Coverage == "unsupported") return null;
        // Only display a compact session total when both input and output are confirmed; never mislabel one side as a total.
        if (!IsKnownCounter(usage.InputTokens) || !IsKnownCounter(usage.OutputTokens)) return null;
        long total = usage.InputTokens.Value!.Value + usage.OutputTokens.Value!.Value;
        var estimated = usage.InputTokens.Quality == HarnessHub.Contracts.Telemetry.MetricQuality.Estimated
            || usage.OutputTokens.Quality == HarnessHub.Contracts.Telemetry.MetricQuality.Estimated;
        var formatted = MetricText.Readable(total);
        return estimated ? Loc.F("Usage.0021", formatted) : formatted;
    }

    internal static bool IsKnownCounter(HarnessHub.Contracts.Telemetry.CounterValue? counter) =>
        counter is { Value: >= 0, Quality: HarnessHub.Contracts.Telemetry.MetricQuality.Reported or HarnessHub.Contracts.Telemetry.MetricQuality.Estimated };

    /// <summary>One merged screen-reader sentence for the whole card.</summary>
    public string AccessibleText
    {
        get
        {
            var parts = new List<string> { Name };
            if (HasStatusLine) parts.Add(StatusLine);
            parts.Add(HasModel ? Loc.F("Chat.0409", modelName) : Loc.T("Member.0298"));
            parts.Add(ReasoningAccessibleText);
            parts.Add(CacheHitAccessibleText);
            parts.Add(ContextAccessibleText);
            if (ContextCompactionText is { } compactions) parts.Add(compactions);
            parts.Add(SessionTokensIsMissing
                ? Loc.T("Member.0299")
                : $"{SessionLabel} Token {SessionTokensValue}");
            parts.Add(Runtime?.SessionCostLine ?? Loc.F("Member.0300", SessionCostLabel));
            if (HasCurrentStep) parts.Add(Loc.F("Member.0301", CurrentStepMeta, CurrentStepTitle));
            parts.Add(FreshnessText);
            return string.Join("，", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    public override string ToString() => AccessibleText;
}

public sealed record HoverMetricTile(
    string Label,
    string Value,
    bool IsPartial,
    string ToolTip,
    string AccessibleName,
    bool ShowLeftDivider);
