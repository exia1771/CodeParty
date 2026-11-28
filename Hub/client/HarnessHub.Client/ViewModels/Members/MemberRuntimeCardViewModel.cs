using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.ViewModels.Overview.Work;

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
    private const int ModelMaxLength = 22;

    private readonly string? modelName;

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

        // Keep the chat-model spelling exactly as the receiver helper produced it; only split the basis suffix
        // so a configured model can read "name（配置）" instead of repeating "配置为 name".
        var modelText = Runtime?.ChatModelText;
        var modelBasis = Runtime?.Runtime.Model?.Basis;
        if (modelText is null or "未提供")
        {
            modelName = null;
        }
        else if (modelText.StartsWith("配置为 ", StringComparison.Ordinal))
        {
            modelName = modelText["配置为 ".Length..];
        }
        else if (modelBasis == HarnessHub.Contracts.Telemetry.ModelBasis.Unknown && modelText.EndsWith("（未确认）", StringComparison.Ordinal))
        {
            modelName = modelText[..^"（未确认）".Length];
        }
        else
        {
            modelName = modelText;
        }

        ModelSuffix = modelBasis switch
        {
            HarnessHub.Contracts.Telemetry.ModelBasis.Configured => "（配置）",
            HarnessHub.Contracts.Telemetry.ModelBasis.Unknown when modelName is not null => "（未确认）",
            _ => string.Empty
        };

        CurrentStep = plan?.Current is { IsActive: true } step ? step : null;
    }

    public MemberViewModel Member { get; }

    public SessionContextViewModel Context { get; }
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

    public ConnectionState? Connection => Member.ConnectionDot;

    public string StatusLine => FormatStatusLine(Member.ConnectionText, Member.VisibleStatusText);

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
    public string QualityText => IsDemo ? "演示" : ShowStaleNotice && !IsHistorical ? "上次" : string.Empty;

    public bool HasQuality => QualityText.Length > 0;

    public bool IsDemo => Usage?.IsDemo == true || Connection == ConnectionState.Demo;

    /// <summary>Lost / disconnected / never seen: keep the header and the last values, but mark them as not live.</summary>
    public bool IsOffline => Connection is ConnectionState.Lost or ConnectionState.NotConnected or ConnectionState.NotSeen;

    public bool IsStale => Runtime?.IsStale == true || Usage?.IsStale == true;

    /// <summary>The values stay usable but must not read as live; the footer explains why.</summary>
    public bool ShowStaleNotice => Runtime is { } runtime && (runtime.IsStale || IsOffline);

    public double NumbersOpacity => ShowStaleNotice ? 0.55 : 1d;

    public string UpdatedText => Runtime?.UpdatedText ?? "尚未上报";

    private bool IsHistorical => Runtime?.IsHistorical == true;

    public string? HistoricalRuntimeText => IsHistorical && Runtime?.Snapshot.ObservedAt is { } observedAt
        ? $"上次会话 · {MetricText.UpdatedAt(observedAt, stale: false)}"
        : null;

    public string FreshnessText => HistoricalRuntimeText
        ?? (ShowStaleNotice ? $"数据可能已过期 · {UpdatedText}" : UpdatedText);

    /// <summary>Full model text in the receiver's wording ("配置为 X", "X（未确认）", "未提供").</summary>
    public string ModelToolTip => Runtime?.ChatModelText ?? "未提供";

    public bool HasModel => modelName is not null;

    public bool ModelIsMissing => !HasModel;

    /// <summary>
    /// Single-line model name with a middle ellipsis so a long versioned id keeps both its family prefix and its
    /// date suffix (claude-opus-…-20261101); the full name stays in the tooltip.
    /// </summary>
    public string ModelText => modelName is null
        ? "—"
        : MiddleEllipsis(modelName, ModelMaxLength) + ModelSuffix;

    public string ModelSuffix { get; }

    public bool IsModelConfigured => ModelSuffix == "（配置）";

    /// <summary>
    /// The effort the receiver reported for this route's chat (ReceiverRuntime.reasoning, acp-participation §15.1),
    /// worded like the model line and the friend detail page: "high", "high（配置）", "high（未确认）", "不提供",
    /// "不适用", "默认" when the receiver runs without an explicit effort (the Harness's own native setting applies and its
    /// value is not reported; 2026-11-08 user: “接收端……不知道引用原生配置的 effort……显示为默认”), or "未提供" when
    /// there is no runtime report at all. A requested-but-unconfirmed model setting is never used here.
    /// </summary>
    public string ReasoningValue => Runtime?.Runtime is not { } runtime
        ? "未提供"
        : runtime.Reasoning is not { } reasoning
        ? MissingReasoningValue
        : reasoning.Basis switch
        {
            HarnessHub.Contracts.Telemetry.ReasoningBasis.Unsupported => "不提供",
            HarnessHub.Contracts.Telemetry.ReasoningBasis.NotApplicable => "不适用",
            _ when string.IsNullOrWhiteSpace(reasoning.EffortRaw) => MissingReasoningValue,
            HarnessHub.Contracts.Telemetry.ReasoningBasis.Configured => $"{reasoning.EffortRaw}（配置）",
            HarnessHub.Contracts.Telemetry.ReasoningBasis.Unknown => $"{reasoning.EffortRaw}（未确认）",
            _ => reasoning.EffortRaw!
        };

    private string MissingReasoningValue => IsHistorical ? "未提供" : "默认";

    /// <summary>Badge next to the model: "思考级别 · high"; the label stays so a bare "high" is not a mystery.</summary>
    public string ReasoningBadgeText => $"思考级别 · {ReasoningValue}";

    /// <summary>No real effort value (missing / unsupported / not applicable): the badge uses the subtle colour.</summary>
    public bool ReasoningIsMissing => Runtime?.Runtime.Reasoning is not { } reasoning
        || reasoning.Basis is HarnessHub.Contracts.Telemetry.ReasoningBasis.Unsupported or HarnessHub.Contracts.Telemetry.ReasoningBasis.NotApplicable
        || string.IsNullOrWhiteSpace(reasoning.EffortRaw);

    public string ReasoningToolTip => Runtime?.Runtime is null
        ? "思考级别：接收端没有上报运行信息。"
        : Runtime.Runtime.Reasoning is not { } reasoning || string.IsNullOrWhiteSpace(reasoning.EffortRaw)
              && reasoning.Basis is not (HarnessHub.Contracts.Telemetry.ReasoningBasis.Unsupported or HarnessHub.Contracts.Telemetry.ReasoningBasis.NotApplicable)
            ? IsHistorical ? "上次会话未上报思考级别。" : "思考级别：接收端没有单独指定，使用 Harness 原生配置的默认级别（具体值未上报）。"
            : Runtime.ChatReasoningText;

    public string ReasoningAccessibleText => $"思考级别 {ReasoningValue}";

    /// <summary>Big cache-hit number; kept as the receiver helper's text ("40.0%", "约 63.0%", "不提供").</summary>
    public string CacheHitText => Runtime?.ChatCacheHitText ?? "—";

    public string CacheHitLabel => Runtime?.CacheHitLabel ?? "本次会话缓存命中";

    public bool CacheHitIsMissing => !HasCacheHitBar;

    /// <summary>Only a real ratio draws the bar; unknown / unsupported / zero input keeps a text empty state.</summary>
    public bool HasCacheHitBar => Runtime?.HasCacheHitBar == true;

    public double CacheHitBarRatio => Runtime?.CacheHitBarRatio ?? 0d;

    public string CacheHitNote => Runtime?.ChatCacheHitNote ?? "接收端没有上报会话累计的 Token，算不出缓存命中。";

    public string CacheHitAccessibleText => Runtime?.ChatCacheHitAccessibleText ?? "缓存命中未提供";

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
        : "接收端没有上报上下文占用。";

    public string ContextAccessibleText => ContextIsMissing
        ? "上下文未提供"
        : $"上下文 {ContextValue}";

    public string SessionTokensValue
    {
        get
        {
            if (Runtime is null) return "—";
            var runtime = Runtime!;
            if (runtime.Runtime.SessionUsage is null) return "未提供";
            return runtime.IsSessionUsageUnsupported
                ? "不提供"
                : $"输入 {runtime.SessionInputText} · 输出 {runtime.SessionOutputText}";
        }
    }

    public bool SessionTokensIsMissing => Runtime?.Runtime.SessionUsage is null || Runtime?.IsSessionUsageUnsupported == true;

    public string SessionTokensToolTip => Runtime?.ChatSessionTokenNote ?? "接收端没有上报本次会话的 Token；这不是 0。";

    public string SessionCostValue => Runtime?.SessionCostText ?? "—";

    private string SessionLabel => Runtime?.SessionLabel ?? "本次会话";

    public string SessionCostLabel => $"{SessionLabel}费用";

    public bool SessionCostIsMissing => IsHistorical
        ? Runtime?.HasSessionCostEstimate != true
        : Runtime?.Runtime.CostEstimates?.Session is null;

    public string SessionCostToolTip => Runtime?.SessionCostNote ?? "接收端没有上报本次会话费用。";

    /// <summary>
    /// The plan entry actually in progress on a live route (2026-11-24). A last-known route or an
    /// all-done plan has no confirmed current step, so the block collapses instead of guessing.
    /// </summary>
    public WorkPlanEntryViewModel? CurrentStep { get; }

    public bool HasCurrentStep => CurrentStep is not null;

    /// <summary>"Step 3 of 8 · 进行中" using the plan's own index, total and status.</summary>
    public string CurrentStepMeta => CurrentStep is { } step ? $"{step.StepText} · {step.StatusLabel}" : string.Empty;

    public string CurrentStepTitle => CurrentStep?.Text ?? string.Empty;

    /// <summary>One merged screen-reader sentence for the whole card.</summary>
    public string AccessibleText
    {
        get
        {
            var parts = new List<string> { Name };
            if (HasStatusLine) parts.Add(StatusLine);
            parts.Add(HasModel ? $"模型 {modelName}" : "模型未提供");
            parts.Add(ReasoningAccessibleText);
            parts.Add(CacheHitAccessibleText);
            parts.Add(ContextAccessibleText);
            parts.Add(SessionTokensValue is "—" or "未提供" or "不提供"
                ? "会话 Token 未提供"
                : $"{SessionLabel} Token {SessionTokensValue}");
            parts.Add(Runtime?.SessionCostLine ?? $"{SessionCostLabel}未提供");
            if (HasCurrentStep) parts.Add($"当前 {CurrentStepMeta}，{CurrentStepTitle}");
            parts.Add(FreshnessText);
            return string.Join("，", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    public override string ToString() => AccessibleText;

    /// <summary>Shorten by replacing the middle with "…" while keeping the family prefix and the version suffix.</summary>
    private static string MiddleEllipsis(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        var head = Math.Max(1, (maxLength - 1) / 2 + 2);
        var tail = Math.Max(1, maxLength - 1 - head);
        return text[..head] + "…" + text[^tail..];
    }
}
