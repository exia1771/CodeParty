using System.Numerics;
using System.Globalization;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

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
    private string EstimatePrefix => UsesCodexContext ? "约 " : string.Empty;
    public string WindowText => context is null ? "--" : EstimatePrefix + Format(context.UsedTokens.Value) + " / " + Format(context.WindowTokens.Value);
    public string PercentText => runtime?.ContextRatio is { } ratio
        ? EstimatePrefix + (ratio is > 0 and < 0.01 ? "<1%" : $"{Math.Round(ratio * 100)}%") : "--";
    public string UsedValue => EstimatePrefix + Format(context?.UsedTokens.Value, true);
    public string WindowValue => Format(context?.WindowTokens.Value, true);
    public string RemainingValue => runtime is not null && MetricText.ContextRemaining(runtime.Snapshot.Context) is { } remaining
        ? EstimatePrefix + Format(remaining, true) : "--";
    public double UsedShare => runtime?.ContextRatio is { } ratio ? Math.Clamp(ratio, 0, 1) : double.NaN;
    public bool IsStale => runtime?.IsStale == true;
    public string UpdatedText => runtime?.UpdatedText ?? "尚未收到上下文上报";
    public double SystemShare { get; } = double.NaN;
    public double ToolsShare { get; } = double.NaN;
    public double MessageShare { get; } = double.NaN;
    public string SystemText => PartText("系统", context?.Breakdown?.SystemTokens);
    public string ToolsText => PartText("工具", context?.Breakdown?.ToolsTokens);
    public string MessageText => PartText("消息", context?.Breakdown?.MessageTokens);
    /// <summary>Value only, for the right-aligned column of the composition popup.</summary>
    public string SystemAmount => Amount(context?.Breakdown?.SystemTokens);
    public string ToolsAmount => Amount(context?.Breakdown?.ToolsTokens);
    public string MessageAmount => Amount(context?.Breakdown?.MessageTokens);
    public string SystemValue => Format(context?.Breakdown?.SystemTokens.Value, true);
    public string ToolsValue => Format(context?.Breakdown?.ToolsTokens.Value, true);
    public string MessageValue => Format(context?.Breakdown?.MessageTokens.Value, true);
    public string UsedDetail => "已用上下文：" + WindowText + "，" + PercentText + "。" + (runtime?.ChatContextDetail ?? "未上报");
    public string TrackDetail => double.IsNaN(UsedShare) ? WindowNote ?? "窗口占用未知" : "窗口中尚未占用的部分（按接收端上报或估算）";
    public string SystemDetail => SystemText + "。系统提示与指令的估算；按三项合计计算构成比例。";
    public string ToolsDetail => ToolsText + "。工具定义等内容的估算；按三项合计计算构成比例。";
    public string MessageDetail => MessageText + "。会话消息等内容的估算；按三项合计计算构成比例。";
    public string? WindowNote => runtime?.IsContextOverWindow == true ? "上下文已超过报告的窗口"
        : double.IsNaN(UsedShare) ? context is null ? "接收端未上报上下文" : runtime!.ContextDetail : null;
    public string CompositionNote => context?.Breakdown is null ? "接收端未上报构成"
        : double.IsNaN(SystemShare) ? "构成未完整上报或合计为 0，不画比例"
        : "构成估算 · 三项内占比";
    public string DetailText => $"{Name}，{(runtime?.IsHistorical == true ? "上次原生会话" : "当前原生会话")}。{runtime?.ChatContextDetail ?? "接收端没有上报上下文占用"}。"
        + $"{runtime?.ContextPercentText}。{WindowNote}。{SystemText}，{ToolsText}，{MessageText}。"
        + "构成条按系统、工具、消息三项合计显示比例；三项不必等于已用，不表示窗口占用或账单。"
        + $"{CompositionNote}。{UpdatedText}。";

    private static bool Known(CounterValue? value) => value is { Value: >= 0, Quality: MetricQuality.Reported or MetricQuality.Estimated };
    private static string PartText(string label, CounterValue? value) => label + " " + (value is null ? "未提供" : MetricText.Tokens(value));
    private static string Amount(CounterValue? value) => value is null ? "未提供" : MetricText.Tokens(value);
    private static string Format(long? value, bool full = false) => value is { } count
        ? full ? MetricText.Readable(count) : MetricText.Abbreviate(count) : "--";
}
