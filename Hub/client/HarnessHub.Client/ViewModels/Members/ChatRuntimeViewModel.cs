using System.Globalization;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// A friend's chat-level runtime: what the receiver said about the model behind its latest chat turn
/// (acp-participation §15.1). Display data only — not a legacy task run, never added to usage totals. Missing
/// parts read "未提供", parts the native side does not give read "不提供", configured values read "配置为".
/// </summary>
public sealed class ChatRuntimeViewModel : RuntimeStateViewModel
{
    public ChatRuntimeViewModel(ReceiverRuntime runtime, bool isLive)
        : base(ToSnapshot(runtime, isLive))
    {
        Runtime = runtime;
    }

    internal ChatRuntimeViewModel(ReceiverHistoricalRuntime historical)
        : this(historical.Runtime with { ObservedAt = historical.ObservedAt }, isLive: false)
    {
        IsHistorical = true;
    }

    public ReceiverRuntime Runtime { get; }

    internal bool IsHistorical { get; }

    internal string SessionLabel => IsHistorical ? Loc.T("Member.0106") : Loc.T("Member.0107");

    internal string? RawModelName => Name;

    private string? Name => Runtime.Model is { } model && (model.DisplayName ?? model.Id) is { } name
        ? HarnessHub.Client.Presentation.ModelLabel.Of(model.Provider, name)
        : null;

    /// <summary>"配置为 DeepSeek V4", "DeepSeek V4", "DeepSeek V4（未确认）" or "未提供".</summary>
    public string ChatModelText => Runtime.Model is not { } model || Name is not { } name
        ? Loc.T("Usage.0051")
        : model.Basis switch
        {
            ModelBasis.Configured => Loc.F("Member.0108", name),
            ModelBasis.Unknown => Loc.F("Usage.0029", name),
            _ => name
        };

    /// <summary>The effort value alone: "配置为 high", "high", "不提供", "未提供".</summary>
    public string ChatReasoningValue => Runtime.Reasoning is not { } reasoning
        ? Loc.T("Usage.0051")
        : reasoning.Basis switch
        {
            ReasoningBasis.Unsupported => Loc.T("Usage.0026"),
            ReasoningBasis.NotApplicable => Loc.T("Usage.0020"),
            _ when reasoning.EffortRaw is null => Loc.T("Usage.0051"),
            ReasoningBasis.Configured => Loc.F("Member.0108", reasoning.EffortRaw),
            ReasoningBasis.Unknown => Loc.F("Usage.0029", reasoning.EffortRaw),
            _ => reasoning.EffortRaw
        };

    /// <summary>"思考级别：配置为 high".</summary>
    public string ChatReasoningText => Loc.F("Chat.0412", ChatReasoningValue);

    public bool HasContext => Runtime.Context is not null;

    /// <summary>"约 41k / 131k" when reported, "未提供" when the receiver sent no context.</summary>
    public string ChatContextText => HasContext ? ContextText : Loc.T("Usage.0051");

    public string ChatContextDetail => HasContext ? ContextDetail : Loc.T("Member.0109");

    /// <summary>Wall-clock time of the latest turn, from sending it to the Harness to its end — not thinking time.</summary>
    public string TurnDurationValue => Runtime.Turn is { } turn ? Duration(turn.DurationMs) : Loc.T("Usage.0051");

    public string TurnText => Loc.F("Member.0110", TurnDurationValue);

    public bool HasOutputThroughput => Runtime.OutputThroughput is not null;

    public bool HasThroughputValue => ThroughputRate.Value.HasValue;

    private ReceiverOutputThroughput? Throughput => Runtime.OutputThroughput;

    /// <summary>The timing basis in UI wording; never calls a wall-clock sample pure generation.</summary>
    public string ThroughputBasisText => Throughput?.TimingBasis switch
    {
        ReceiverTimingBases.TurnWall => Loc.T("Member.0111"),
        ReceiverTimingBases.TurnElapsed => Loc.T("Member.0112"),
        ReceiverTimingBases.ApiElapsed => Loc.T("Member.0113"),
        ReceiverTimingBases.Decode => Loc.T("Member.0114"),
        _ => Loc.T("Member.0115")
    };

    public string ThroughputScopeText => Throughput?.Scope switch
    {
        ReceiverThroughputScopes.Turn => Throughput.TimingBasis == ReceiverTimingBases.TurnElapsed
            ? Loc.T("Member.0116") : Loc.T("Member.0117"),
        ReceiverThroughputScopes.Call => Loc.T("Member.0118"),
        ReceiverThroughputScopes.Session => Loc.T("Member.0119"),
        _ => Loc.T("Member.0120")
    };

    public string ThroughputTokenBasisText => Throughput?.TokenBasis switch
    {
        ReceiverTokenBases.VisibleOutput => Loc.T("Member.0121"),
        ReceiverTokenBases.OutputWithReasoning => Loc.T("Member.0122"),
        ReceiverTokenBases.MainLoopOutput => Loc.T("Member.0123"),
        ReceiverTokenBases.ModelOutputTotal => Loc.T("Member.0124"),
        _ => Loc.T("Member.0115")
    };

    /// <summary>
    /// "300 tok/s", "约 300 tok/s", "未提供", "不提供" or "无法计算". Only a present numerator and a
    /// positive denominator with a known token basis produce a number; unknown is never 0.
    /// </summary>
    public string ThroughputValueText => FormatThroughputValue(Loc.T("Usage.0252"));

    /// <summary>Compact pill display for output throughput: uses "≈" for estimated samples and no prefix for exact samples.</summary>
    public string PillThroughputValueText => FormatThroughputValue("≈");

    private string FormatThroughputValue(string approximatePrefix)
    {
        var (value, estimated, unavailableText) = ThroughputRate;
        if (value is not { } rate)
        {
            return unavailableText;
        }

        var text = rate == 0m
            ? "0"
            : rate >= 100m
                ? rate.ToString("0", CultureInfo.InvariantCulture)
                : rate >= 10m
                    ? rate.ToString("0.0", CultureInfo.InvariantCulture)
                    : rate.ToString("0.00", CultureInfo.InvariantCulture);
        return (estimated ? approximatePrefix : string.Empty) + text + " tok/s";
    }

    private (decimal? Value, bool Estimated, string UnavailableText) ThroughputRate
    {
        get
        {
            if (Throughput is not { } sample)
            {
                return (null, false, Loc.T("Usage.0051"));
            }

            if (sample.OutputTokens.Quality == MetricQuality.Unsupported ||
                sample.ElapsedMs.Quality == MetricQuality.Unsupported)
            {
                return (null, false, Loc.T("Usage.0026"));
            }

            if (sample.OutputTokens.Value is not { } tokens ||
                sample.ElapsedMs.Value is not { } elapsed ||
                elapsed <= 0)
            {
                return (null, false, Loc.T("Member.0125"));
            }

            if (sample.TokenBasis == ReceiverTokenBases.Unknown)
            {
                return (null, false, Loc.T("Member.0115"));
            }

            var estimated = sample.OutputTokens.Quality == MetricQuality.Estimated ||
                            sample.ElapsedMs.Quality == MetricQuality.Estimated;
            return (tokens * 1000m / elapsed, estimated, string.Empty);
        }
    }

    public string ThroughputLine => Throughput is null
        ? Loc.T("Member.0126")
        : Loc.F("Member.0127", ThroughputValueText, ThroughputBasisText);

    /// <summary>The same sample's tokens / elapsed and its exact scope and token basis.</summary>
    public string ThroughputDetail
    {
        get
        {
            if (Throughput is not { } sample)
            {
                return Loc.T("Member.0128");
            }

            if (sample.OutputTokens.Quality == MetricQuality.Unsupported ||
                sample.ElapsedMs.Quality == MetricQuality.Unsupported)
            {
                return Loc.T("Member.0129");
            }

            if (sample.OutputTokens.Value is not { } tokens ||
                sample.ElapsedMs.Value is not { } elapsed ||
                elapsed <= 0)
            {
                return sample.TokenBasis == ReceiverTokenBases.Unknown
                    ? Loc.T("Member.0130")
                    : Loc.T("Member.0131");
            }

            if (sample.TokenBasis == ReceiverTokenBases.Unknown)
            {
                return Loc.T("Member.0130");
            }

            return Loc.F("Member.0132", MetricText.TokensFull(sample.OutputTokens), Duration(elapsed))
                + $"{ThroughputScopeText}，{ThroughputTokenBasisText}。{ThroughputBasisNote}";
        }
    }

    public string ThroughputBasisNote => Throughput?.TimingBasis switch
    {
        ReceiverTimingBases.TurnWall => Loc.T("Member.0133"),
        ReceiverTimingBases.TurnElapsed => Loc.T("Member.0134"),
        ReceiverTimingBases.ApiElapsed => Loc.T("Member.0135"),
        ReceiverTimingBases.Decode => Loc.T("Member.0136"),
        _ => Loc.T("Member.0137")
    };

    public string ThroughputAccessibleText => $"{ThroughputLine}。{ThroughputDetail}";

    /// <summary>How the latest turn ended; not whether any work finished (§4.2 B).</summary>
    public string TurnOutcomeText => Runtime.Turn?.Outcome switch
    {
        null => Loc.T("Usage.0051"),
        ReceiverTurnOutcomes.Completed => Loc.T("Member.0138"),
        ReceiverTurnOutcomes.MaxTokens => Loc.T("Member.0139"),
        ReceiverTurnOutcomes.Cancelled => Loc.T("Ui.0064"),
        ReceiverTurnOutcomes.Blocked => Loc.T("Ui.0059"),
        ReceiverTurnOutcomes.Error => Loc.T("Member.0140"),
        _ => Loc.T("Chat.0400")
    };

    /// <summary>Context composition estimate (§4.2 A); null when the receiver sent none.</summary>
    public bool HasBreakdown => Runtime.Context?.Breakdown is not null;

    public string BreakdownText => Runtime.Context?.Breakdown is not { } breakdown
        ? Loc.T("Usage.0051")
        : Loc.F("Member.0141", MetricText.Tokens(breakdown.SystemTokens), MetricText.Tokens(breakdown.ToolsTokens), MetricText.Tokens(breakdown.MessageTokens));

    public string BreakdownDetail => Runtime.Context?.Breakdown is { } breakdown
        ? Loc.F("Member.0142", MetricText.TokensFull(Runtime.Context!.UsedTokens))
        : Loc.T("Member.0143");

    public bool HasTools => Runtime.Tools is not null;

    /// <summary>Per-turn tool counts (§4.2 D); unknown never reads as zero.</summary>
    public string ToolsCountLine => Runtime.Tools is not { } tools
        ? Loc.T("Usage.0051")
        : Loc.F("Member.0144", MetricText.Tokens(tools.Calls), MetricText.Tokens(tools.Failed), DurationValue(tools.TotalMs));

    public string ToolsActiveText => Runtime.Tools?.Active is { } active
        ? Loc.F("Member.0145", KindText(active.Kind))
        : Runtime.Tools is null ? Loc.T("Usage.0051") : Loc.T("Member.0146");

    public string ToolsActiveDetail => Runtime.Tools?.Active is { } active
        ? Loc.F("Member.0147", active.Since.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture))
        : string.Empty;

    public string ToolsLastText => Runtime.Tools?.Last is { } last
        ? last.DurationMs is { } duration
            ? Loc.F("Member.0148", KindText(last.Kind), StatusText(last.Status), Duration(duration))
            : Loc.F("Member.0149", KindText(last.Kind), StatusText(last.Status))
        : Runtime.Tools is null ? Loc.T("Usage.0051") : Loc.T("Member.0150");

    public string ToolsNote => Runtime.Tools is null
        ? Loc.T("Member.0151")
        : Loc.T("Member.0152");

    public bool IsUsageUnsupported => Runtime.Usage?.Coverage == "unsupported";

    /// <summary>Token use of the latest turn in one line; the native side not giving any is not the same as not reported.</summary>
    public string ChatTokenLine => Runtime.Usage is null
        ? Loc.T("Member.0153")
        : IsUsageUnsupported ? Loc.T("Member.0154") : Loc.F("Usage.0091", InputText, OutputText);

    public string ChatTokenNote => Runtime.Usage is null
        ? Loc.T("Member.0155")
        : IsUsageUnsupported
            ? Loc.T("Member.0156")
            : Loc.T("Member.0157");

    public string ChatInputText => Runtime.Usage is null ? Loc.T("Usage.0051") : InputFullText;

    public string ChatOutputText => Runtime.Usage is null ? Loc.T("Usage.0051") : OutputFullText;

    public string ChatCachedInputText => Runtime.Usage is { } usage
        ? MetricText.TokensFull(usage.CachedInputTokens)
        : Loc.T("Usage.0051");

    public string ChatCacheWriteInputText => CacheWriteText(Runtime.Usage);

    public bool IsSessionUsageUnsupported => Runtime.SessionUsage?.Coverage == "unsupported";

    /// <summary>Session input count with its quality wording; a null block reads "未提供", never 0.</summary>
    public string SessionInputText => Runtime.SessionUsage is { } session
        ? MetricText.TokensFull(session.InputTokens)
        : Loc.T("Usage.0051");

    public string SessionOutputText => Runtime.SessionUsage is { } session
        ? MetricText.TokensFull(session.OutputTokens)
        : Loc.T("Usage.0051");

    public string SessionCachedInputText => Runtime.SessionUsage is { } session
        ? MetricText.TokensFull(session.CachedInputTokens)
        : Loc.T("Usage.0051");

    public string SessionCacheWriteInputText => CacheWriteText(Runtime.SessionUsage);

    public string ChatCacheTokenLine => Loc.F("Member.0158", ChatCachedInputText, ChatCacheWriteInputText);

    public string SessionCacheTokenLine => Loc.F("Member.0159", SessionCachedInputText, SessionCacheWriteInputText);

    public string ChatCostText => ReceiverCostText.Estimate(Runtime.CostEstimates?.LatestTurn);

    internal bool HasSessionCostEstimate => Runtime.CostEstimates?.Session is { Quality: "estimated", Amounts.Count: > 0 };

    public string SessionCostText => IsHistorical && !HasSessionCostEstimate
        ? Loc.T("Usage.0051")
        : ReceiverCostText.Estimate(Runtime.CostEstimates?.Session);

    public string ChatCostLine => Loc.F("Member.0160", ChatCostText);

    public string SessionCostLine => Loc.F("Member.0161", SessionLabel, SessionCostText);

    public string ChatCostNote => EstimateNote(Runtime.CostEstimates?.LatestTurn, isSession: false);

    public string SessionCostNote => IsHistorical && !HasSessionCostEstimate
        ? Loc.T("Member.0162")
        : EstimateNote(Runtime.CostEstimates?.Session, isSession: true);

    public string? ChatCostPriceSource => Runtime.CostEstimates?.LatestTurn is { ModelId: { } model, PricingVersion: not null }
        ? Loc.F("Member.0163", model)
        : null;

    public string? ChatCostPriceDetail => Runtime.CostEstimates?.LatestTurn?.PricingVersion is { } version
        ? Loc.F("Member.0164", version)
        : null;

    public string CostUpdatedText => IsStale ? Loc.F("Member.0165", UpdatedText) : UpdatedText;

    public string ChatCostAccessibleText => $"{ChatCostLine}。{ChatCostNote} {SessionCostLine}。{SessionCostNote} {CostUpdatedText}";

    /// <summary>Cached input over input, one decimal; partial hits never round up to 100%.</summary>
    public string ChatCacheHitText => CacheHitPercent is { } hit
        ? (hit.Approximate ? Loc.T("Usage.0252") : string.Empty) + hit.Percent.ToString("0.0", CultureInfo.InvariantCulture) + "%"
        : Runtime.SessionUsage is null
            ? Loc.T("Usage.0051")
            : IsSessionUsageUnsupported ? Loc.T("Usage.0026") : Loc.T("Member.0125");

    public string CacheHitLabel => UsesTurnCacheHit ? Loc.T("Member.0166") : Loc.F("Member.0167", SessionLabel);

    public string CacheHitDetailLabel => UsesTurnCacheHit ? Loc.T("Member.0168") : Loc.T("Member.0169");

    public string ChatCacheHitAccessibleText => $"{CacheHitLabel} {ChatCacheHitText}";

    public string ChatCacheHitNote => CacheHitPercent is not null
        ? (UsesTurnCacheHit ? Loc.T("Member.0170") : string.Empty)
          + Loc.T("Member.0171")
        : Runtime.SessionUsage is null
            ? Loc.T("Member.0172")
            : IsSessionUsageUnsupported ? Loc.T("Member.0173") : Loc.T("Member.0174");

    /// <summary>
    /// Prefer the native session ratio; when it is unavailable, show the latest turn with its explicit scope.
    /// Unknown, unsupported and zero input keep the bar out; a real 0% / 100% draws the track / fill.
    /// </summary>
    public bool HasCacheHitBar => CacheHitPercent is not null;

    /// <summary>0–1 for the bar; the same cached / input value behind <see cref="ChatCacheHitText"/>.</summary>
    public double CacheHitBarRatio => CacheHitPercent is { } hit ? (double)hit.Percent / 100d : 0d;

    public string CacheHitBarTip => CacheHitPercent is { } hit
        ? (UsesTurnCacheHit
              ? Loc.F("Member.0175", ChatCachedInputText, ChatInputText, ChatCacheHitText)
              : Loc.F("Member.0178", (IsHistorical ? Loc.T("Member.0176") : Loc.T("Member.0177")), SessionCachedInputText, SessionInputText, ChatCacheHitText))
          + (hit.Approximate ? Loc.T("Member.0179") : string.Empty)
          + (UsesTurnCacheHit
              ? Loc.T("Member.0180")
              : Loc.T("Member.0181"))
        : ChatCacheHitNote;

    public string CacheHitBarAccessibleText => Loc.F("Member.0182", CacheHitLabel, ChatCacheHitText, CacheHitBarTip);

    /// <summary>
    /// Session totals in one line for the chat tooltip: "本次会话 输入 39.4M · 输出 101.7k". The cache-hit ratio has its own
    /// compact bar and text right below (2026-11-08), so it is not repeated here.
    /// </summary>
    public string ChatSessionTokenLine => Runtime.SessionUsage is null
        ? Loc.T("Member.0183")
        : IsSessionUsageUnsupported
            ? Loc.T("Member.0184")
            : Loc.F("Member.0185", SessionInputText, SessionOutputText);

    public string ChatSessionTokenNote => Runtime.SessionUsage is null
        ? Loc.F("Member.0186", SessionLabel)
        : IsSessionUsageUnsupported
            ? Loc.T("Member.0187")
            : Loc.T("Member.0188");

    /// <summary>One line under the name in chat, e.g. "DeepSeek V4（配置） · high（配置） · 上下文 约 41k / 131k"; null when nothing is known.</summary>
    public string? InlineText
    {
        get
        {
            var parts = new List<string>();
            if (Name is not null)
            {
                parts.Add(ModelLabel);
            }

            if (Runtime.Reasoning is { EffortRaw: not null })
            {
                parts.Add(ReasoningText);
            }

            if (Runtime.Context is { UsedTokens.Value: not null })
            {
                parts.Add(Loc.F("Member.0189", ContextText));
            }

            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    public string ChatAccessibleText => string.Join("，", Loc.T("Ui.0136"), Loc.F("Chat.0409", ChatModelText), ChatReasoningText,
        Loc.F("Member.0189", ChatContextText), TurnText, Loc.F("Member.0190", TurnOutcomeText), ChatTokenLine, ChatSessionTokenLine,
        ThroughputLine, ChatCacheTokenLine, SessionCacheTokenLine, CacheHitBarAccessibleText, ChatCostAccessibleText,
        Loc.F("Member.0191", ToolsCountLine), ToolsLastText, UpdatedText);

    public override string ToString() => ChatAccessibleText;

    private bool UsesTurnCacheHit => CacheHit(Runtime.SessionUsage) is null && CacheHit(Runtime.Usage) is not null;

    /// <summary>Keep session and latest-turn counters separate; never combine their scopes.</summary>
    private (decimal Percent, bool Approximate)? CacheHitPercent => CacheHit(Runtime.SessionUsage) ?? CacheHit(Runtime.Usage);

    private static string CacheWriteText(ReceiverRuntimeUsage? usage) => usage?.CacheWriteInputTokens is { } counter
        ? MetricText.TokensFull(counter)
        : usage?.Coverage == "unsupported" ? Loc.T("Usage.0026") : Loc.T("Usage.0051");

    private static string EstimateNote(ReceiverCostEstimate? estimate, bool isSession)
    {
        var scopeNote = isSession
            ? Loc.T("Member.0192")
            : Loc.T("Member.0193");
        var qualityNote = estimate switch
        {
            null => Loc.T("Member.0194"),
            { Quality: "unknown" } => Loc.T("Member.0195"),
            { Completeness: "partial" } => Loc.T("Member.0196"),
            _ => Loc.T("Member.0197")
        };
        return $"{qualityNote} {scopeNote}";
    }

    private static (decimal Percent, bool Approximate)? CacheHit(ReceiverRuntimeUsage? usage)
    {
        if (usage is null ||
            usage.Coverage != "self" ||
            usage.CachedInputTokens.Quality is not (MetricQuality.Reported or MetricQuality.Estimated) ||
            usage.InputTokens.Quality is not (MetricQuality.Reported or MetricQuality.Estimated) ||
            usage.CachedInputTokens.Value is not { } cached ||
            usage.InputTokens.Value is not { } input ||
            input <= 0 || cached < 0 ||
            cached > input)
        {
            return null;
        }

        var percent = Math.Round(cached * 100m / input, 1, MidpointRounding.AwayFromZero);
        if (percent >= 100m)
        {
            // Only a full hit reads 100%; a partial hit must not round up to it.
            percent = cached == input ? 100m : 99.9m;
        }

        var approximate = usage.CachedInputTokens.Quality == MetricQuality.Estimated ||
                          usage.InputTokens.Quality == MetricQuality.Estimated;
        return (percent, approximate);
    }

    /// <summary>Coarse tool kind in UI wording; the raw native name is never shown (§7).</summary>
    private static string KindText(string kind) => kind switch
    {
        ReceiverToolKinds.Shell => Loc.T("Settings.0171"),
        ReceiverToolKinds.FileRead => Loc.T("Member.0198"),
        ReceiverToolKinds.FileWrite => Loc.T("Member.0199"),
        ReceiverToolKinds.Search => Loc.T("Background.0048"),
        ReceiverToolKinds.Network => Loc.T("Member.0200"),
        ReceiverToolKinds.Hub => "Hub",
        ReceiverToolKinds.Delegate => Loc.T("Member.0201"),
        ReceiverToolKinds.Other => Loc.T("Member.0202"),
        _ => Loc.T("Member.0203")
    };

    private static string StatusText(string status) => status switch
    {
        ReceiverToolStatuses.Completed => Loc.T("Background.0028"),
        ReceiverToolStatuses.Failed => Loc.T("Ui.0061"),
        ReceiverToolStatuses.Cancelled => Loc.T("Ui.0064"),
        _ => Loc.T("Usage.0037")
    };

    private static string DurationValue(CounterValue counter) => counter.Value is { } milliseconds
        ? (counter.Quality == MetricQuality.Estimated ? Loc.T("Usage.0252") : string.Empty) + Duration(milliseconds)
        : MetricText.Tokens(counter);

    private static string Duration(long milliseconds)
    {
        if (milliseconds < 1000)
        {
            return Loc.T("Member.0204");
        }

        var seconds = (long)Math.Round(milliseconds / 1000d);
        return seconds < 60
            ? Loc.F("Chat.0500", seconds.ToString(CultureInfo.InvariantCulture))
            : Loc.F("Chat.0501", (seconds / 60).ToString(CultureInfo.InvariantCulture), (seconds % 60).ToString(CultureInfo.InvariantCulture));
    }

    private static RuntimeSnapshot ToSnapshot(ReceiverRuntime runtime, bool isLive)
    {
        var unknown = new CounterValue { Quality = MetricQuality.Unknown };
        var usage = runtime.Usage;
        return new RuntimeSnapshot
        {
            Model = runtime.Model ?? new RuntimeModel { Basis = ModelBasis.Unknown },
            ConfiguredModelName = null,
            Reasoning = runtime.Reasoning ?? new RuntimeReasoning { Basis = ReasoningBasis.Unknown },
            Activity = new RuntimeActivity { State = ActivityState.Unknown },
            Context = runtime.Context is { } context
                ? new RuntimeContext
                {
                    UsedTokens = context.UsedTokens,
                    WindowTokens = context.WindowTokens,
                    Basis = context.Basis,
                    CompactionCount = context.CompactionCount,
                    PublicSummary = context.PublicSummary
                }
                : new RuntimeContext
                {
                    UsedTokens = unknown,
                    WindowTokens = new WindowValue { Quality = MetricQuality.Unknown },
                    Basis = ContextBasis.Unknown
                },
            Usage = new RuntimeUsage
            {
                Coverage = UsageCoverage.Self,
                InputTokens = usage?.InputTokens ?? unknown,
                OutputTokens = usage?.OutputTokens ?? unknown,
                CachedInputTokens = usage?.CachedInputTokens ?? unknown,
                ReasoningOutputTokens = usage?.ReasoningOutputTokens ?? unknown
            },
            Cost = new RuntimeCost { Quality = MetricQuality.Unknown, Coverage = UsageCoverage.Self },
            ChildrenVisibility = ChildrenVisibility.Unknown,
            ObservedAt = runtime.ObservedAt,
            // A report that is no longer live keeps its last values, shown as "上次更新于".
            IsStale = !isLive,
            Source = Loc.T("Member.0205")
        };
    }
}
