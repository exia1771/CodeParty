using System.Globalization;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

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

    internal string SessionLabel => IsHistorical ? "上次会话" : "本次会话";

    private string? Name => Runtime.Model is { } model && (model.DisplayName ?? model.Id) is { } name
        ? HarnessHub.Client.Presentation.ModelLabel.Of(model.Provider, name)
        : null;

    /// <summary>"配置为 DeepSeek V4", "DeepSeek V4", "DeepSeek V4（未确认）" or "未提供".</summary>
    public string ChatModelText => Runtime.Model is not { } model || Name is not { } name
        ? "未提供"
        : model.Basis switch
        {
            ModelBasis.Configured => $"配置为 {name}",
            ModelBasis.Unknown => $"{name}（未确认）",
            _ => name
        };

    /// <summary>The effort value alone: "配置为 high", "high", "不提供", "未提供".</summary>
    public string ChatReasoningValue => Runtime.Reasoning is not { } reasoning
        ? "未提供"
        : reasoning.Basis switch
        {
            ReasoningBasis.Unsupported => "不提供",
            ReasoningBasis.NotApplicable => "不适用",
            _ when reasoning.EffortRaw is null => "未提供",
            ReasoningBasis.Configured => $"配置为 {reasoning.EffortRaw}",
            ReasoningBasis.Unknown => $"{reasoning.EffortRaw}（未确认）",
            _ => reasoning.EffortRaw
        };

    /// <summary>"思考级别：配置为 high".</summary>
    public string ChatReasoningText => $"思考级别：{ChatReasoningValue}";

    public bool HasContext => Runtime.Context is not null;

    /// <summary>"约 41k / 131k" when reported, "未提供" when the receiver sent no context.</summary>
    public string ChatContextText => HasContext ? ContextText : "未提供";

    public string ChatContextDetail => HasContext ? ContextDetail : "接收端没有上报上下文占用";

    /// <summary>Wall-clock time of the latest turn, from sending it to the Harness to its end — not thinking time.</summary>
    public string TurnDurationValue => Runtime.Turn is { } turn ? Duration(turn.DurationMs) : "未提供";

    public string TurnText => $"回应用时 {TurnDurationValue}";

    public bool HasOutputThroughput => Runtime.OutputThroughput is not null;

    public bool HasThroughputValue => ThroughputRate.Value.HasValue;

    private ReceiverOutputThroughput? Throughput => Runtime.OutputThroughput;

    /// <summary>The timing basis in UI wording; never calls a wall-clock sample pure generation.</summary>
    public string ThroughputBasisText => Throughput?.TimingBasis switch
    {
        ReceiverTimingBases.TurnWall => "整轮平均",
        ReceiverTimingBases.TurnElapsed => "本轮采样平均",
        ReceiverTimingBases.ApiElapsed => "API 平均",
        ReceiverTimingBases.Decode => "纯解码",
        _ => "口径未知"
    };

    public string ThroughputScopeText => Throughput?.Scope switch
    {
        ReceiverThroughputScopes.Turn => Throughput.TimingBasis == ReceiverTimingBases.TurnElapsed
            ? "本轮截至最近用量快照" : "最近完成的一轮",
        ReceiverThroughputScopes.Call => "最近一次模型调用",
        ReceiverThroughputScopes.Session => "本次会话累计",
        _ => "范围未知"
    };

    public string ThroughputTokenBasisText => Throughput?.TokenBasis switch
    {
        ReceiverTokenBases.VisibleOutput => "可见回复输出",
        ReceiverTokenBases.OutputWithReasoning => "输出含推理",
        ReceiverTokenBases.MainLoopOutput => "主循环输出（含推理，不含子代理）",
        ReceiverTokenBases.ModelOutputTotal => "模型输出总量",
        _ => "口径未知"
    };

    /// <summary>
    /// "300 tok/s", "约 300 tok/s", "未提供", "不提供" or "无法计算". Only a present numerator and a
    /// positive denominator with a known token basis produce a number; unknown is never 0.
    /// </summary>
    public string ThroughputValueText
    {
        get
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
            return (estimated ? "约 " : string.Empty) + text + " tok/s";
        }
    }

    private (decimal? Value, bool Estimated, string UnavailableText) ThroughputRate
    {
        get
        {
            if (Throughput is not { } sample)
            {
                return (null, false, "未提供");
            }

            if (sample.OutputTokens.Quality == MetricQuality.Unsupported ||
                sample.ElapsedMs.Quality == MetricQuality.Unsupported)
            {
                return (null, false, "不提供");
            }

            if (sample.OutputTokens.Value is not { } tokens ||
                sample.ElapsedMs.Value is not { } elapsed ||
                elapsed <= 0)
            {
                return (null, false, "无法计算");
            }

            if (sample.TokenBasis == ReceiverTokenBases.Unknown)
            {
                return (null, false, "口径未知");
            }

            var estimated = sample.OutputTokens.Quality == MetricQuality.Estimated ||
                            sample.ElapsedMs.Quality == MetricQuality.Estimated;
            return (tokens * 1000m / elapsed, estimated, string.Empty);
        }
    }

    public string ThroughputLine => Throughput is null
        ? "输出吞吐 未提供"
        : $"输出吞吐 {ThroughputValueText} · {ThroughputBasisText}";

    /// <summary>The same sample's tokens / elapsed and its exact scope and token basis.</summary>
    public string ThroughputDetail
    {
        get
        {
            if (Throughput is not { } sample)
            {
                return "接收端没有上报输出吞吐样本；这不是 0。";
            }

            if (sample.OutputTokens.Quality == MetricQuality.Unsupported ||
                sample.ElapsedMs.Quality == MetricQuality.Unsupported)
            {
                return "原生端不提供可计算吞吐的 Token 或计时，所以不显示速度，也不算作 0。";
            }

            if (sample.OutputTokens.Value is not { } tokens ||
                sample.ElapsedMs.Value is not { } elapsed ||
                elapsed <= 0)
            {
                return sample.TokenBasis == ReceiverTokenBases.Unknown
                    ? "Token 口径未知，不能计算速度。"
                    : "缺少 Token 数或正耗时，不能计算速度。";
            }

            if (sample.TokenBasis == ReceiverTokenBases.Unknown)
            {
                return "Token 口径未知，不能计算速度。";
            }

            return $"{MetricText.TokensFull(sample.OutputTokens)} 输出 Token / {Duration(elapsed)}；"
                + $"{ThroughputScopeText}，{ThroughputTokenBasisText}。{ThroughputBasisNote}";
        }
    }

    public string ThroughputBasisNote => Throughput?.TimingBasis switch
    {
        ReceiverTimingBases.TurnWall => "整轮墙钟可能含工具、审批与等待，不是纯生成速度。",
        ReceiverTimingBases.TurnElapsed => "命令完成后刷新，截止最近 Token 用量上报；用量更新可能滞后，可能含工具、审批与等待，不是该命令的速度，也不是纯生成速度。",
        ReceiverTimingBases.ApiElapsed => "API 平均可能含首字等待、重试与请求开销，不是纯解码速度。",
        ReceiverTimingBases.Decode => "纯解码速度，耗时来自接收端声明的原生计时。",
        _ => "计时口径未知。"
    };

    public string ThroughputAccessibleText => $"{ThroughputLine}。{ThroughputDetail}";

    /// <summary>How the latest turn ended; not whether any work finished (§4.2 B).</summary>
    public string TurnOutcomeText => Runtime.Turn?.Outcome switch
    {
        null => "未提供",
        ReceiverTurnOutcomes.Completed => "正常结束",
        ReceiverTurnOutcomes.MaxTokens => "达到输出上限",
        ReceiverTurnOutcomes.Cancelled => "已取消",
        ReceiverTurnOutcomes.Blocked => "受阻",
        ReceiverTurnOutcomes.Error => "出错",
        _ => "未确认"
    };

    /// <summary>Context composition estimate (§4.2 A); null when the receiver sent none.</summary>
    public bool HasBreakdown => Runtime.Context?.Breakdown is not null;

    public string BreakdownText => Runtime.Context?.Breakdown is not { } breakdown
        ? "未提供"
        : $"系统 {MetricText.Tokens(breakdown.SystemTokens)} · 工具 {MetricText.Tokens(breakdown.ToolsTokens)} · 消息 {MetricText.Tokens(breakdown.MessageTokens)}";

    public string BreakdownDetail => Runtime.Context?.Breakdown is { } breakdown
        ? $"构成是启发式估计，三项不必等于已用 {MetricText.TokensFull(Runtime.Context!.UsedTokens)}，也不是账单。"
        : "接收端没有上报上下文构成。";

    public bool HasTools => Runtime.Tools is not null;

    /// <summary>Per-turn tool counts (§4.2 D); unknown never reads as zero.</summary>
    public string ToolsCountLine => Runtime.Tools is not { } tools
        ? "未提供"
        : $"调用 {MetricText.Tokens(tools.Calls)} 次 · 失败 {MetricText.Tokens(tools.Failed)} 次 · 合计 {DurationValue(tools.TotalMs)}";

    public string ToolsActiveText => Runtime.Tools?.Active is { } active
        ? $"正在运行：{KindText(active.Kind)}"
        : Runtime.Tools is null ? "未提供" : "当前没有工具在跑";

    public string ToolsActiveDetail => Runtime.Tools?.Active is { } active
        ? $"开始于 {active.Since.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}"
        : string.Empty;

    public string ToolsLastText => Runtime.Tools?.Last is { } last
        ? last.DurationMs is { } duration
            ? $"最近：{KindText(last.Kind)} · {StatusText(last.Status)} · {Duration(duration)}"
            : $"最近：{KindText(last.Kind)} · {StatusText(last.Status)}"
        : Runtime.Tools is null ? "未提供" : "这一轮还没有工具";

    public string ToolsNote => Runtime.Tools is null
        ? "接收端没有上报这一轮的工具活动。"
        : "只报次数、粗分类、状态与耗时；不含工具名、参数、命令或结果。";

    public bool IsUsageUnsupported => Runtime.Usage?.Coverage == "unsupported";

    /// <summary>Token use of the latest turn in one line; the native side not giving any is not the same as not reported.</summary>
    public string ChatTokenLine => Runtime.Usage is null
        ? "Token 未提供"
        : IsUsageUnsupported ? "Token 不提供" : $"输入 {InputText} · 输出 {OutputText}";

    public string ChatTokenNote => Runtime.Usage is null
        ? "接收端没有上报这一轮的 Token。"
        : IsUsageUnsupported
            ? "原生端不提供每轮的 Token 用量，所以不显示，也不算作 0。"
            : "这一轮聊天的用量，接收端自述；不计入执行记录的用量合计。";

    public string ChatInputText => Runtime.Usage is null ? "未提供" : InputFullText;

    public string ChatOutputText => Runtime.Usage is null ? "未提供" : OutputFullText;

    public string ChatCachedInputText => Runtime.Usage is { } usage
        ? MetricText.TokensFull(usage.CachedInputTokens)
        : "未提供";

    public string ChatCacheWriteInputText => CacheWriteText(Runtime.Usage);

    public bool IsSessionUsageUnsupported => Runtime.SessionUsage?.Coverage == "unsupported";

    /// <summary>Session input count with its quality wording; a null block reads "未提供", never 0.</summary>
    public string SessionInputText => Runtime.SessionUsage is { } session
        ? MetricText.TokensFull(session.InputTokens)
        : "未提供";

    public string SessionOutputText => Runtime.SessionUsage is { } session
        ? MetricText.TokensFull(session.OutputTokens)
        : "未提供";

    public string SessionCachedInputText => Runtime.SessionUsage is { } session
        ? MetricText.TokensFull(session.CachedInputTokens)
        : "未提供";

    public string SessionCacheWriteInputText => CacheWriteText(Runtime.SessionUsage);

    public string ChatCacheTokenLine => $"这一轮缓存读取 {ChatCachedInputText} · 写入 {ChatCacheWriteInputText}";

    public string SessionCacheTokenLine => $"本次会话缓存读取 {SessionCachedInputText} · 写入 {SessionCacheWriteInputText}";

    public string ChatCostText => ReceiverCostText.Estimate(Runtime.CostEstimates?.LatestTurn);

    internal bool HasSessionCostEstimate => Runtime.CostEstimates?.Session is { Quality: "estimated", Amounts.Count: > 0 };

    public string SessionCostText => IsHistorical && !HasSessionCostEstimate
        ? "未提供"
        : ReceiverCostText.Estimate(Runtime.CostEstimates?.Session);

    public string ChatCostLine => $"这一轮费用 {ChatCostText}";

    public string SessionCostLine => $"{SessionLabel}费用 {SessionCostText}";

    public string ChatCostNote => EstimateNote(Runtime.CostEstimates?.LatestTurn, isSession: false);

    public string SessionCostNote => IsHistorical && !HasSessionCostEstimate
        ? "上次会话未提供可用的费用估算。"
        : EstimateNote(Runtime.CostEstimates?.Session, isSession: true);

    public string? ChatCostPriceSource => Runtime.CostEstimates?.LatestTurn is { ModelId: { } model, PricingVersion: not null }
        ? $"按 {model} 当时保存的价格估算"
        : null;

    public string? ChatCostPriceDetail => Runtime.CostEstimates?.LatestTurn?.PricingVersion is { } version
        ? $"价格版本 {version}"
        : null;

    public string CostUpdatedText => IsStale ? $"{UpdatedText}，以下是最后一次估算" : UpdatedText;

    public string ChatCostAccessibleText => $"{ChatCostLine}。{ChatCostNote} {SessionCostLine}。{SessionCostNote} {CostUpdatedText}";

    /// <summary>Cached input over input, one decimal; partial hits never round up to 100%.</summary>
    public string ChatCacheHitText => CacheHitPercent is { } hit
        ? (hit.Approximate ? "约 " : string.Empty) + hit.Percent.ToString("0.0", CultureInfo.InvariantCulture) + "%"
        : Runtime.SessionUsage is null
            ? "未提供"
            : IsSessionUsageUnsupported ? "不提供" : "无法计算";

    public string CacheHitLabel => UsesTurnCacheHit ? "这一轮缓存命中" : $"{SessionLabel}缓存命中";

    public string CacheHitDetailLabel => UsesTurnCacheHit ? "缓存命中（这一轮）" : "缓存命中";

    public string ChatCacheHitAccessibleText => $"{CacheHitLabel} {ChatCacheHitText}";

    public string ChatCacheHitNote => CacheHitPercent is not null
        ? (UsesTurnCacheHit ? "会话累计不可用，显示这一轮的缓存命中。" : string.Empty)
          + "缓存读取 / 输入，保留 1 位小数；部分命中不会四舍五入成 100%。"
        : Runtime.SessionUsage is null
            ? "没有会话累计的 Token，算不出缓存命中。"
            : IsSessionUsageUnsupported ? "会话累计的 Token 不提供，算不出缓存命中。" : "输入未知或为 0，不显示缓存命中比例。";

    /// <summary>
    /// Prefer the native session ratio; when it is unavailable, show the latest turn with its explicit scope.
    /// Unknown, unsupported and zero input keep the bar out; a real 0% / 100% draws the track / fill.
    /// </summary>
    public bool HasCacheHitBar => CacheHitPercent is not null;

    /// <summary>0–1 for the bar; the same cached / input value behind <see cref="ChatCacheHitText"/>.</summary>
    public double CacheHitBarRatio => CacheHitPercent is { } hit ? (double)hit.Percent / 100d : 0d;

    public string CacheHitBarTip => CacheHitPercent is { } hit
        ? (UsesTurnCacheHit
              ? $"这一轮：缓存读取 {ChatCachedInputText} / 输入 {ChatInputText}，命中 {ChatCacheHitText}。会话累计不可用。"
              : $"{(IsHistorical ? "上次原生会话" : "本次原生会话")}：缓存读取 {SessionCachedInputText} / 输入 {SessionInputText}，命中 {ChatCacheHitText}。")
          + (hit.Approximate ? "计数为估算值。" : string.Empty)
          + (UsesTurnCacheHit
              ? "填充是命中，空轨是未命中；这是最近一轮，不是本次会话累计或上下文占用。"
              : "填充是命中，空轨是未命中；不是最近一轮，也不是上下文占用。")
        : ChatCacheHitNote;

    public string CacheHitBarAccessibleText => $"{CacheHitLabel}率 {ChatCacheHitText}。{CacheHitBarTip}";

    /// <summary>
    /// Session totals in one line for the chat tooltip: "本次会话 输入 39.4M · 输出 101.7k". The cache-hit ratio has its own
    /// compact bar and text right below (2026-11-08), so it is not repeated here.
    /// </summary>
    public string ChatSessionTokenLine => Runtime.SessionUsage is null
        ? "本次会话 Token 未提供"
        : IsSessionUsageUnsupported
            ? "本次会话 Token 不提供"
            : $"本次会话 输入 {SessionInputText} · 输出 {SessionOutputText}";

    public string ChatSessionTokenNote => Runtime.SessionUsage is null
        ? $"接收端没有上报{SessionLabel}的 Token；这不是 0。"
        : IsSessionUsageUnsupported
            ? "原生端不提供会话累计的 Token 用量，所以不显示，也不算作 0。"
            : "这条路由的原生会话累计，接收端自述；和“这一轮”不能相加，也不计入执行记录的用量合计。";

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
                parts.Add($"上下文 {ContextText}");
            }

            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    public string ChatAccessibleText => string.Join("，", "聊天（最近一轮）", $"模型 {ChatModelText}", ChatReasoningText,
        $"上下文 {ChatContextText}", TurnText, $"这一轮{TurnOutcomeText}", ChatTokenLine, ChatSessionTokenLine,
        ThroughputLine, ChatCacheTokenLine, SessionCacheTokenLine, CacheHitBarAccessibleText, ChatCostAccessibleText,
        $"工具 {ToolsCountLine}", ToolsLastText, UpdatedText);

    public override string ToString() => ChatAccessibleText;

    private bool UsesTurnCacheHit => CacheHit(Runtime.SessionUsage) is null && CacheHit(Runtime.Usage) is not null;

    /// <summary>Keep session and latest-turn counters separate; never combine their scopes.</summary>
    private (decimal Percent, bool Approximate)? CacheHitPercent => CacheHit(Runtime.SessionUsage) ?? CacheHit(Runtime.Usage);

    private static string CacheWriteText(ReceiverRuntimeUsage? usage) => usage?.CacheWriteInputTokens is { } counter
        ? MetricText.TokensFull(counter)
        : usage?.Coverage == "unsupported" ? "不提供" : "未提供";

    private static string EstimateNote(ReceiverCostEstimate? estimate, bool isSession)
    {
        var scopeNote = isSession
            ? "各回合按当时模型和价格累计；改价不重算历史，不同币种分别显示。"
            : "按接收端配置的每百万 Token 单价估算，缓存不重复计费。";
        var qualityNote = estimate switch
        {
            null => "接收端未提供费用；这里的 0 表示未知。",
            { Quality: "unknown" } => "缺少可用价格或计数；这里的 0 表示未知。",
            { Completeness: "partial" } => "仅包含可估算部分，仍有未计入的用量或费用。",
            _ => "这是估算费用，不是实际账单。"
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
        ReceiverToolKinds.Shell => "命令",
        ReceiverToolKinds.FileRead => "读文件",
        ReceiverToolKinds.FileWrite => "写文件",
        ReceiverToolKinds.Search => "搜索",
        ReceiverToolKinds.Network => "网络",
        ReceiverToolKinds.Hub => "Hub",
        ReceiverToolKinds.Delegate => "委派",
        ReceiverToolKinds.Other => "其他",
        _ => "未知工具"
    };

    private static string StatusText(string status) => status switch
    {
        ReceiverToolStatuses.Completed => "完成",
        ReceiverToolStatuses.Failed => "失败",
        ReceiverToolStatuses.Cancelled => "已取消",
        _ => "状态未知"
    };

    private static string DurationValue(CounterValue counter) => counter.Value is { } milliseconds
        ? (counter.Quality == MetricQuality.Estimated ? "约 " : string.Empty) + Duration(milliseconds)
        : MetricText.Tokens(counter);

    private static string Duration(long milliseconds)
    {
        if (milliseconds < 1000)
        {
            return "不到 1 秒";
        }

        var seconds = (long)Math.Round(milliseconds / 1000d);
        return seconds < 60
            ? $"{seconds.ToString(CultureInfo.InvariantCulture)} 秒"
            : $"{(seconds / 60).ToString(CultureInfo.InvariantCulture)} 分 {(seconds % 60).ToString(CultureInfo.InvariantCulture)} 秒";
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
            Source = "接收端自述"
        };
    }
}
