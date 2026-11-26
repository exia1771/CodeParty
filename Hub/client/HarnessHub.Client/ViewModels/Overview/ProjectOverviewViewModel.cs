using System.Globalization;
using System.Numerics;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.ViewModels.Overview;

/// <summary>Display-only sums of this group's current native sessions, never the task or lifetime ledger.</summary>
public sealed class ProjectOverviewViewModel
{
    private static readonly BigInteger AmountScale = BigInteger.Pow(10, 12);
    private BigInteger barInput, barOutput, barRead, barWrite;
    private bool hasBarRead, hasBarWrite, barOtherComplete = true;

    private ProjectOverviewViewModel(string scopeText, IReadOnlyList<MemberViewModel> members, Guid? agentId)
    {
        ScopeText = scopeText;
        Members = members;
        var selected = members.Where(member => member.AgentId is not null && (agentId is null || member.AgentId == agentId))
            .DistinctBy(member => member.AgentId).ToArray();
        var runtimes = selected.Select(member => member.Receiver.Runtime).ToArray();
        HasTokenInformation = runtimes.Any(runtime => HasTokens(runtime?.SessionUsage));
        IsAllFriends = agentId is null;
        var contexts = selected.Select(member => new SessionContextViewModel(member)).ToArray();
        ContextSessions = IsAllFriends ? contexts.Where(context => context.HasWindowUsage).ToArray() : contexts;
        UnknownHarnesses = selected.Select(MissingInfo).Where(item => item is not null).Select(item => item!).ToArray();
        foreach (var runtime in runtimes) AddBarUsage(runtime?.SessionUsage);
        Input = Sum(runtimes.Select(runtime => runtime?.SessionUsage?.InputTokens));
        Output = Sum(runtimes.Select(runtime => runtime?.SessionUsage?.OutputTokens));
        CacheRead = Sum(runtimes.Select(runtime => runtime?.SessionUsage?.CachedInputTokens));
        CacheWrite = Sum(runtimes.Select(runtime => runtime?.SessionUsage?.CacheWriteInputTokens));
        Total = Combine(Input, Output);
        IsStale = selected.Any(member => member.Receiver.Runtime is not null && !member.Receiver.IsLive);
        ObservedAt = runtimes.Where(runtime => runtime is not null).Select(runtime => (DateTimeOffset?)runtime!.ObservedAt).Min();
        BuildCosts(runtimes.Select(runtime => runtime?.CostEstimates?.Session).ToArray());
    }

    /// <summary>Existing demo constructor. Sample ledger totals stay explicitly sample data; no cache is invented.</summary>
    public ProjectOverviewViewModel(UsageSummaryView usage, string scopeText, IReadOnlyList<MemberViewModel> members,
        Func<MemberViewModel, RunViewModel, bool>? runFilter = null)
    {
        ScopeText = scopeText;
        Members = members;
        IsDemo = true;
        CostStateText = "演示 · 费用未知";
        Input = FromSummary(usage.InputTokens);
        Output = FromSummary(usage.OutputTokens);
        CacheRead = OverviewMetric.Unknown;
        CacheWrite = OverviewMetric.Unknown;
        Total = Combine(Input, Output);
        barInput = Input.Value.GetValueOrDefault();
        barOutput = Output.Value.GetValueOrDefault();
        HasTokenInformation = Input.Value is not null || Output.Value is not null;
        ObservedAt = usage.AsOf;
        BuildCosts([new ReceiverCostEstimate
        {
            Amounts = usage.CostByCurrency.Where(cost => cost.Amount is not null)
                .Select(cost => new ReceiverCostAmount { Currency = cost.Currency, Amount = cost.Amount! }).ToArray(),
            Quality = usage.CostByCurrency.Count == 0 ? "unknown" : "estimated",
            Completeness = usage.CostByCurrency.Any(cost => cost.Completeness != "complete") ? "partial" : "complete",
            Source = "receiver.configured_prices"
        }]);
    }

    public static ProjectOverviewViewModel FromSessions(string scopeText, IReadOnlyList<MemberViewModel> members, Guid? agentId = null) => new(scopeText, members, agentId);

    public string ScopeText { get; }
    public IReadOnlyList<MemberViewModel> Members { get; }
    public IReadOnlyList<SessionContextViewModel> ContextSessions { get; } = [];
    public bool IsAllFriends { get; }
    public IReadOnlyList<MissingHarnessInfo> UnknownHarnesses { get; } = [];
    public bool HasUnknownArea => IsAllFriends && UnknownHarnesses.Count > 0;
    public bool IsZeroUsage => Input.Value == 0 && Output.Value == 0 && !Input.Partial && !Output.Partial;
    public bool HasTokenInformation { get; }
    public double UnknownShare => HasUnknownArea ? barInput + barOutput > 0 ? 0.1 : 1 : 0;
    public string UnknownCountText => UnknownHarnesses.Count.ToString(CultureInfo.InvariantCulture);
    public System.Windows.GridLength KnownColumnWidth => new(1 - UnknownShare, System.Windows.GridUnitType.Star);
    public System.Windows.GridLength UnknownColumnWidth => new(UnknownShare, System.Windows.GridUnitType.Star);
    public string BarCacheReadText => hasBarRead ? MetricText.Readable(barRead) : "--";
    public string BarCacheWriteText => hasBarWrite ? MetricText.Readable(barWrite) : "--";
    public OverviewMetric Input { get; }
    public OverviewMetric Output { get; }
    public OverviewMetric CacheRead { get; }
    public OverviewMetric CacheWrite { get; }
    /// <summary>Input + output (cache is inside input). Partial when either side is partial or missing.</summary>
    public OverviewMetric Total { get; }
    public bool IsDemo { get; }
    public bool IsStale { get; }
    public DateTimeOffset? ObservedAt { get; }
    public string InputTokensText => Input.Text;
    public string OutputTokensText => Output.Text;
    public string CacheReadTokensText => CacheRead.Text;
    public string CacheWriteTokensText => CacheWrite.Text;
    public string TotalTokensText => Total.Text;
    public string OtherInputText => barOtherComplete && barInput > 0
        ? MetricText.Readable(barInput - barRead - barWrite) : "--";
    public string CostDisplayText => HasCost ? string.Join("\n", CostLines) : "--";
    public string TotalDetail => "输入 + 输出合计（缓存已含在输入里）：" + Total.FullText;
    /// <summary>Whether the usage bar may draw an input/output split.</summary>
    public bool HasProportion => !double.IsNaN(InputShare);
    /// <summary>Why the bar is empty or what it leaves out; null when the bar tells the whole story.</summary>
    public string? BarNote => HasProportion
        ? CacheNote
        : Input.Value is null && Output.Value is null
            ? Input.MissingText == "不提供" && Output.MissingText == "不提供" ? "接入端不提供 Token 计数，不画比例"
                : ObservedAt is null ? "尚未收到会话用量，不画比例" : "用量暂时未知，不画比例"
            : Input.Partial || Output.Partial || Input.Value is null || Output.Value is null
                ? "只有部分用量已上报，不画比例；数字是已知小计"
                : "本次会话还没有用量";
    private string? CacheNote
    {
        get
        {
            var missing = new[] { (CacheReadShare, "缓存读"), (CacheWriteShare, "缓存写") }
                .Where(pair => double.IsNaN(pair.Item1)).Select(pair => pair.Item2).ToArray();
            return missing.Length == 0 ? null : string.Join("、", missing) + "未完整上报，条中没有单独画出";
        }
    }
    /// <summary>estimated / partial / unknown, for the cost state icon and colour.</summary>
    public string CostState { get; private set; } = "unknown";
    public bool HasCost { get; private set; }
    public BigInteger? TotalTokens => Input.Value is { } input && Output.Value is { } output ? input + output : null;
    public double InputShare => (IsAllFriends || !Input.Partial && !Output.Partial) && barInput + barOutput > 0
        ? (double)barInput / (double)(barInput + barOutput) : double.NaN;
    // Cache ratios require the same fully known input denominator. Missing cache data stays a track.
    public double CacheReadShare => hasBarRead && barInput > 0 ? (double)barRead / (double)barInput : double.NaN;
    public double CacheWriteShare => hasBarWrite && barInput > 0 ? (double)barWrite / (double)barInput : double.NaN;
    public IReadOnlyList<string> CostLines { get; private set; } = ["--"];
    public string CostStateText { get; private set; } = "费用未知";
    public string CostFullText { get; private set; } = "--";
    public string UpdatedText => ObservedAt is { } at
        ? (IsStale ? "上次更新于 " : "更新于 ") + at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
        : "尚未收到会话用量";
    public string DetailText => $"{(IsDemo ? "演示数据；" : "接收端自述；")}{ScopeText}，{(IsDemo ? "演示用量" : "本次原生会话累计")}。输入 {Input.FullText}，输出 {Output.FullText}，缓存读取 {CacheRead.FullText}，缓存写入 {CacheWrite.FullText}。缓存已包含于输入，不重复加到总量。费用 {CostFullText}；按各回合当时模型和接收端配置价格累计，不同币种不换汇。缺少的计数或价格未计入已知小计。{UpdatedText}。" + (IsStale ? "包含过期的最后已知数据。" : string.Empty);
    public string AccessibleText => DetailText;
    public string InputDetail => "输入总计（包含缓存读取和写入）：" + Input.FullText;
    public string OutputDetail => "输出（已含推理输出）：" + Output.FullText;
    public string CacheReadDetail => "缓存读取，是输入的子集：" + CacheRead.FullText;
    public string CacheWriteDetail => "缓存写入，是输入的子集：" + CacheWrite.FullText;

    private static bool Known(CounterValue? counter) => counter is { Value: >= 0, Quality: MetricQuality.Reported or MetricQuality.Estimated };

    private void AddBarUsage(ReceiverRuntimeUsage? usage)
    {
        if (Known(usage?.OutputTokens)) barOutput += usage!.OutputTokens.Value!.Value;
        if (!Known(usage?.InputTokens)) return;
        var input = usage!.InputTokens.Value!.Value;
        barInput += input;
        var readKnown = Known(usage.CachedInputTokens) && usage.CachedInputTokens.Value <= input;
        var read = readKnown ? usage.CachedInputTokens.Value!.Value : 0;
        var writeKnown = Known(usage.CacheWriteInputTokens) && usage.CacheWriteInputTokens!.Value <= input - read;
        var write = writeKnown ? usage.CacheWriteInputTokens!.Value!.Value : 0;
        hasBarRead |= readKnown;
        hasBarWrite |= writeKnown;
        barRead += read;
        barWrite += write;
        barOtherComplete &= readKnown && writeKnown;
    }

    private static MissingHarnessInfo? MissingInfo(MemberViewModel member)
    {
        return HasTokens(member.Receiver.Runtime?.SessionUsage) ? null : new(member.AgentId!.Value, member.Name, "Token");
    }

    private static bool HasTokens(ReceiverRuntimeUsage? usage) => Known(usage?.InputTokens) || Known(usage?.OutputTokens)
        || Known(usage?.CachedInputTokens) || Known(usage?.CacheWriteInputTokens) || Known(usage?.ReasoningOutputTokens);

    private void BuildCosts(IReadOnlyList<ReceiverCostEstimate?> estimates)
    {
        var sums = new SortedDictionary<string, BigInteger>(StringComparer.Ordinal);
        var partial = estimates.Count == 0;
        foreach (var estimate in estimates)
        {
            if (estimate is not { Quality: "estimated", Amounts.Count: > 0 }) { partial = true; continue; }
            partial |= estimate.Completeness != "complete";
            foreach (var item in estimate.Amounts)
            {
                var parts = item.Amount.Split('.');
                var units = BigInteger.Parse(parts[0], CultureInfo.InvariantCulture) * AmountScale
                    + (parts.Length == 2 ? BigInteger.Parse(parts[1].PadRight(12, '0'), CultureInfo.InvariantCulture) : BigInteger.Zero);
                sums[item.Currency] = sums.GetValueOrDefault(item.Currency) + units;
            }
        }
        if (sums.Count == 0) return;
        HasCost = true;
        CostState = partial ? "partial" : "estimated";
        CostLines = sums.Select(pair => pair.Key + " " + Amount(pair.Value)).ToArray();
        CostStateText = (IsDemo ? "演示 · " : string.Empty) + (partial ? "部分估算" : "估算费用") + (IsStale ? " · 上次" : string.Empty);
        CostFullText = string.Join(" · ", CostLines);
    }

    private static string Amount(BigInteger value)
    {
        var whole = BigInteger.DivRem(value, AmountScale, out var fraction);
        return whole.ToString(CultureInfo.InvariantCulture) + (fraction.IsZero ? string.Empty : "." + fraction.ToString("D12", CultureInfo.InvariantCulture).TrimEnd('0'));
    }

    private static OverviewMetric Combine(OverviewMetric input, OverviewMetric output)
    {
        if (input.Value is null && output.Value is null)
            return input.MissingText == "不提供" && output.MissingText == "不提供" ? input : OverviewMetric.Unknown;
        return new(input.Value.GetValueOrDefault() + output.Value.GetValueOrDefault(), input.Estimated || output.Estimated,
            input.Partial || output.Partial || input.Value is null || output.Value is null, null);
    }

    private static OverviewMetric FromSummary(UsageMetricSummary summary) => summary.Value is { } value
        ? new(new BigInteger(value), summary.Quality == "estimated", summary.Completeness != "complete", null)
        : OverviewMetric.Unknown;

    private static OverviewMetric Sum(IEnumerable<CounterValue?> values)
    {
        var list = values.ToArray();
        var known = list.Where(counter => counter is { Value: >= 0, Quality: MetricQuality.Reported or MetricQuality.Estimated }).Select(counter => counter!).ToArray();
        if (known.Length == 0)
            return list.Length > 0 && list.All(counter => counter?.Quality == MetricQuality.Unsupported)
                ? new(null, false, false, "不提供") : OverviewMetric.Unknown;
        return new(known.Aggregate(BigInteger.Zero, (total, counter) => total + counter.Value!.Value),
            known.Any(counter => counter.Quality == MetricQuality.Estimated), known.Length < list.Length, null);
    }
}

public sealed record MissingHarnessInfo(Guid AgentId, string Name, string Missing);

public sealed record OverviewMetric(BigInteger? Value, bool Estimated, bool Partial, string? MissingText)
{
    public static OverviewMetric Unknown { get; } = new(null, false, false, "0（未知）");
    public string FullText => Value is { } value ? MetricText.Readable(value) : "--";
    public string Text => Value is { } value ? Short(value) : "--";
    private static string Short(BigInteger value) => value < 1000 ? value.ToString(CultureInfo.InvariantCulture)
        : value < 1_000_000 ? ((double)value / 1000d).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : ((double)value / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M";
}
