using System.Numerics;
using System.Globalization;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Overview;

/// <summary>One current native session. Context windows of different friends are never added together.</summary>
public sealed class SessionContextViewModel : HarnessHub.Client.Behaviors.IStableItem
{
    private readonly ChatRuntimeViewModel? runtime;
    private readonly ReceiverRuntimeContext? context;

    public SessionContextViewModel(MemberViewModel member)
        : this(member, member.Receiver.Runtime is { } report ? new ChatRuntimeViewModel(report, member.Receiver.IsLive) : null) { }

    public SessionContextViewModel(MemberViewModel member, ChatRuntimeViewModel? runtimeOverride)
    {
        AgentId = member.AgentId;
        Name = member.Name;
        runtime = runtimeOverride;
        context = runtime?.Runtime.Context;
        var parts = new[] { context?.Breakdown?.SystemTokens, context?.Breakdown?.ToolsTokens, context?.Breakdown?.MessageTokens };
        // A complete composition has its own denominator, independent of used/window. Unknown parts
        // must not silently become zero or turn a partial composition into a complete-looking bar.
        if (parts.All(Known))
        {
            var sum = parts.Aggregate(BigInteger.Zero, (total, part) => total + part!.Value!.Value);
            if (sum > 0)
            {
                SystemShare = (double)parts[0]!.Value!.Value / (double)sum;
                ToolsShare = (double)parts[1]!.Value!.Value / (double)sum;
                MessageShare = (double)parts[2]!.Value!.Value / (double)sum;
            }
        }
    }

    public string Name { get; }
    public Guid? AgentId { get; }
    /// <summary>One row per friend: a new report updates that row in place instead of rebuilding the bars.</summary>
    string HarnessHub.Client.Behaviors.IStableItem.StableKey => AgentId?.ToString("N") ?? Name;
    public bool HasContext => context is not null;
    public bool HasWindowUsage => !double.IsNaN(UsedShare);
    public bool HasComposition => HasWindowUsage && !double.IsNaN(SystemShare);
    public bool HasCompositionData => context?.Breakdown is { } parts
        && Known(parts.SystemTokens) && Known(parts.ToolsTokens) && Known(parts.MessageTokens);
    private bool UsesCodexContext => runtime is not null && MetricText.UsesCodexContextBaseline(runtime.Snapshot.Context);
    private string EstimatePrefix => UsesCodexContext ? Loc.T("Usage.0252") : string.Empty;
    public string WindowText => context is null ? "--" : EstimatePrefix + Format(context.UsedTokens.Value) + " / " + Format(context.WindowTokens.Value);
    public string PercentText => runtime?.ContextRatio is { } ratio
        ? EstimatePrefix + (ratio is > 0 and < 0.01 ? "<1%" : $"{Math.Round(ratio * 100)}%") : "--";
    public string UsedValue => EstimatePrefix + Format(context?.UsedTokens.Value, true);
    public string WindowValue => Format(context?.WindowTokens.Value, true);
    public string RemainingValue => runtime is not null && MetricText.ContextRemaining(runtime.Snapshot.Context) is { } remaining
        ? EstimatePrefix + Format(remaining, true) : "--";
    public double UsedShare => runtime?.ContextRatio is { } ratio ? Math.Clamp(ratio, 0, 1) : double.NaN;
    public bool IsStale => runtime?.IsStale == true;
    public string UpdatedText => runtime?.UpdatedText ?? Loc.T("Work.0084");
    public double SystemShare { get; } = double.NaN;
    public double ToolsShare { get; } = double.NaN;
    public double MessageShare { get; } = double.NaN;
    public string SystemText => PartText(Loc.T("Ui.0142"), context?.Breakdown?.SystemTokens);
    public string ToolsText => PartText(Loc.T("Ui.0010"), context?.Breakdown?.ToolsTokens);
    public string MessageText => PartText(Loc.T("Ui.0011"), context?.Breakdown?.MessageTokens);
    /// <summary>Value only, for the right-aligned column of the composition popup.</summary>
    public string SystemAmount => Amount(context?.Breakdown?.SystemTokens);
    public string ToolsAmount => Amount(context?.Breakdown?.ToolsTokens);
    public string MessageAmount => Amount(context?.Breakdown?.MessageTokens);
    public string SystemValue => Format(context?.Breakdown?.SystemTokens.Value, true);
    public string ToolsValue => Format(context?.Breakdown?.ToolsTokens.Value, true);
    public string MessageValue => Format(context?.Breakdown?.MessageTokens.Value, true);
    public string UsedDetail => Loc.T("Work.0085") + WindowText + "，" + PercentText + "。" + (runtime?.ChatContextDetail ?? Loc.T("Work.0086"));
    public string TrackDetail => double.IsNaN(UsedShare) ? WindowNote ?? Loc.T("Work.0087") : Loc.T("Work.0088");
    public string SystemDetail => SystemText + Loc.T("Work.0089");
    public string ToolsDetail => ToolsText + Loc.T("Work.0090");
    public string MessageDetail => MessageText + Loc.T("Work.0091");
    public string? WindowNote => runtime?.IsContextOverWindow == true ? Loc.T("Work.0092")
        : double.IsNaN(UsedShare) ? context is null ? Loc.T("Work.0093") : runtime!.ContextDetail : null;
    public string CompositionNote => context?.Breakdown is null ? Loc.T("Work.0094")
        : double.IsNaN(SystemShare) ? Loc.T("Work.0095")
        : Loc.T("Work.0096");
    /// <summary>The avatar card legend shows amounts whenever any breakdown was reported.</summary>
    public bool HasBreakdown => context?.Breakdown is not null;
    public bool HasSystemTokens => Known(context?.Breakdown?.SystemTokens);
    public bool HasToolsTokens => Known(context?.Breakdown?.ToolsTokens);
    public bool HasMessageTokens => Known(context?.Breakdown?.MessageTokens);
    public bool HasAnyKnownBreakdown => HasSystemTokens || HasToolsTokens || HasMessageTokens;
    /// <summary>Why the composition is missing or partial; null when all three parts are known.</summary>
    public string? CompositionGapText => context?.Breakdown is null ? Loc.T("Work.0094")
        : double.IsNaN(SystemShare) ? Loc.T("Work.0095")
        : null;
    public string DetailText => $"{Name}，{(runtime?.IsHistorical == true ? Loc.T("Member.0176") : Loc.T("Work.0097"))}。{runtime?.ChatContextDetail ?? Loc.T("Member.0109")}。"
        + $"{runtime?.ContextPercentText}。{WindowNote}。{SystemText}，{ToolsText}，{MessageText}。"
        + Loc.T("Work.0098")
        + $"{CompositionNote}。{UpdatedText}。";

    private static bool Known(CounterValue? value) => value is { Value: >= 0, Quality: MetricQuality.Reported or MetricQuality.Estimated };
    private static string PartText(string label, CounterValue? value) => label + " " + (value is null ? Loc.T("Usage.0051") : MetricText.Tokens(value));
    private static string Amount(CounterValue? value) => value is null ? Loc.T("Usage.0051") : MetricText.Tokens(value);
    private static string Format(long? value, bool full = false) => value is { } count
        ? full ? MetricText.Readable(count) : MetricText.Abbreviate(count) : "--";
}
