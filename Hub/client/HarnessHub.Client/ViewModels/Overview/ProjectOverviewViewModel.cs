using System.Globalization;
using System.Numerics;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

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
        CostStateText = Loc.T("Work.0059");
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
    public string TotalDetail => Loc.T("Work.0060") + Total.FullText;
    /// <summary>Whether the usage bar may draw an input/output split.</summary>
    public bool HasProportion => !double.IsNaN(InputShare);
    /// <summary>Why the bar is empty or what it leaves out; null when the bar tells the whole story.</summary>
    public string? BarNote => HasProportion
        ? CacheNote
        : Input.Value is null && Output.Value is null
            ? Input.IsUnsupported && Output.IsUnsupported ? Loc.T("Work.0061")
                : ObservedAt is null ? Loc.T("Work.0062") : Loc.T("Work.0063")
            : Input.Partial || Output.Partial || Input.Value is null || Output.Value is null
                ? Loc.T("Work.0064")
                : Loc.T("Work.0065");
    private string? CacheNote
    {
        get
        {
            var missing = new[] { (CacheReadShare, Loc.T("Usage.0004")), (CacheWriteShare, Loc.T("Usage.0005")) }
                .Where(pair => double.IsNaN(pair.Item1)).Select(pair => pair.Item2).ToArray();
            return missing.Length == 0 ? null : string.Join("、", missing) + Loc.T("Work.0066");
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
    public string CostStateText { get; private set; } = Loc.T("Work.0067");
    public string CostFullText { get; private set; } = "--";
    public string UpdatedText => ObservedAt is { } at
        ? (IsStale ? Loc.T("Work.0068") : Loc.T("Member.0353")) + at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
        : Loc.T("Work.0069");
    public string DetailText => Loc.F("Work.0074", (IsDemo ? Loc.T("Work.0070") : Loc.T("Work.0071")), ScopeText, (IsDemo ? Loc.T("Work.0072") : Loc.T("Work.0073")), Input.FullText, Output.FullText, CacheRead.FullText, CacheWrite.FullText, CostFullText, UpdatedText) + (IsStale ? Loc.T("Work.0075") : string.Empty);
    public string AccessibleText => DetailText;
    public string InputDetail => Loc.T("Work.0076") + Input.FullText;
    public string OutputDetail => Loc.T("Work.0077") + Output.FullText;
    public string CacheReadDetail => Loc.T("Work.0078") + CacheRead.FullText;
    public string CacheWriteDetail => Loc.T("Work.0079") + CacheWrite.FullText;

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
        CostStateText = (IsDemo ? Loc.T("Work.0080") : string.Empty) + (partial ? Loc.T("Work.0081") : Loc.T("Work.0082")) + (IsStale ? Loc.T("Work.0083") : string.Empty);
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
            return input.IsUnsupported && output.IsUnsupported ? input : OverviewMetric.Unknown;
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
                ? new(null, false, false, Loc.T("Usage.0026"), IsUnsupported: true) : OverviewMetric.Unknown;
        return new(known.Aggregate(BigInteger.Zero, (total, counter) => total + counter.Value!.Value),
            known.Any(counter => counter.Quality == MetricQuality.Estimated), known.Length < list.Length, null);
    }
}

public sealed record MissingHarnessInfo(Guid AgentId, string Name, string Missing);

public sealed record OverviewMetric(BigInteger? Value, bool Estimated, bool Partial, string? MissingText, bool IsUnsupported = false, string? MissingTextKey = null)
{
    private readonly string? missingText = MissingText;

    public string? MissingText
    {
        get => MissingTextKey is not null ? Loc.T(MissingTextKey) : missingText;
        init => missingText = value;
    }

    public static OverviewMetric Unknown { get; } = new(null, false, false, null, IsUnsupported: false, MissingTextKey: "Member.0001");
    public string FullText => Value is { } value ? MetricText.Readable(value) : "--";
    public string Text => Value is { } value ? Short(value) : "--";
    private static string Short(BigInteger value) => value < 1000 ? value.ToString(CultureInfo.InvariantCulture)
        : value < 1_000_000 ? ((double)value / 1000d).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : ((double)value / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M";
}
