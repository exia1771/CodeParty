using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>One execution of a member. Runs of the same member are kept apart, never merged.</summary>
public sealed class RunViewModel : RuntimeStateViewModel
{
    public RunViewModel(string taskTitle, RuntimeSnapshot snapshot, IReadOnlyList<SubAgentViewModel> subAgents)
        : base(snapshot)
    {
        TaskTitle = taskTitle;
        SubAgents = subAgents;
    }

    private UsageSummaryView? total;

    /// <summary>Service identity; null for demo runs.</summary>
    public Guid? RunId { get; init; }

    /// <summary>The (legacy) task this run carries out; null for demo runs.</summary>
    public Guid? TaskId { get; init; }

    /// <summary>Service execution state (accepted / running / cancel_requested / unknown …); null for demo runs.</summary>
    public string? ExecutionState { get; init; }

    /// <summary>Execution facts a runtime report cannot override, e.g. a cancel that is not confirmed yet.</summary>
    public string? ExecutionNote => ExecutionState switch
    {
        "cancel_requested" => "已请求取消，等接入方确认停止",
        "accepted" => "已领取，接入方还没确认开始",
        "unknown" => "执行状态未知：接入方失联，可能仍在运行",
        _ => null
    };

    /// <summary>
    /// The whole run including its helpers, aggregated by the service (each node counted once).
    /// Null until read; shown only when there are helpers, since otherwise it equals the run itself.
    /// </summary>
    public UsageSummaryView? Total
    {
        get => total;
        set
        {
            if (SetProperty(ref total, value))
            {
                OnPropertyChanged(nameof(HasTotal));
                OnPropertyChanged(nameof(TotalLine));
                OnPropertyChanged(nameof(TotalNote));
            }
        }
    }

    public bool HasTotal => Total is not null && (HasSubAgents || Snapshot.ChildrenVisibility != Contracts.Telemetry.ChildrenVisibility.Complete);

    /// <summary>"输入 60k · 输出 4.3k · 约 USD 0.16" for the run tree; currencies stay separate.</summary>
    public string? TotalLine => Total is not { } usage
        ? null
        : string.Join(" · ", new[] { $"输入 {MetricText.Summary(usage.InputTokens)}", $"输出 {MetricText.Summary(usage.OutputTokens)}" }
            .Concat(usage.CostByCurrency.Count == 0 ? ["费用未提供"] : usage.CostByCurrency.Select(MetricText.Summary)));

    public string? TotalNote => Total is not { } usage
        ? null
        : IsAnyPartial(usage)
            ? "已知小计 · 有帮手尚未上报，实际可能更多"
            : IsAllComplete(usage) ? "帮手都已上报（接入方报告，不代表平台核实账单）" : null;

    private static bool IsAnyPartial(UsageSummaryView usage) =>
        MetricText.IsPartial(usage.InputTokens.Completeness) || MetricText.IsPartial(usage.OutputTokens.Completeness)
        || MetricText.IsPartial(usage.TotalTokens.Completeness) || usage.CostByCurrency.Any(cost => MetricText.IsPartial(cost.Completeness));

    private static bool IsAllComplete(UsageSummaryView usage) =>
        usage.TotalTokens.Completeness == "complete" && usage.CostByCurrency.All(cost => cost.Completeness == "complete");

    public string TaskTitle { get; }

    public override string ToString() => $"{TaskTitle}，{ModelSummary}";

    public IReadOnlyList<SubAgentViewModel> SubAgents { get; }

    public bool HasSubAgents => SubAgents.Count > 0;

    /// <summary>Helpers that are expanded in the detail; carried over when the run is rebuilt on refresh.</summary>
    public HashSet<Guid> ExpandedHelpers { get; set; } = [];

    private HelperTreeViewModel? helperTree;

    /// <summary>The helpers as a collapsible, virtualized list (built when the detail first shows them).</summary>
    public HelperTreeViewModel HelperTree => helperTree ??= new HelperTreeViewModel(SubAgents, ExpandedHelpers);

    public string SubAgentSummary => MetricText.ChildrenSummary(Snapshot.ChildrenVisibility, SubAgents.Count, Snapshot.Usage.Coverage);

    /// <summary>Compact line for the member card, e.g. "输入 48k · 输出 3.4k · 约 USD 0.14 · 2 个帮手".</summary>
    public string CompactUsageLine
    {
        get
        {
            var helpers = Snapshot.ChildrenVisibility switch
            {
                Contracts.Telemetry.ChildrenVisibility.Unknown => "子 Agent 明细未提供",
                Contracts.Telemetry.ChildrenVisibility.Partial => SubAgents.Count > 0 ? $"已知 {SubAgents.Count} 个帮手" : "帮手明细未上报",
                _ => SubAgents.Count > 0 ? $"{SubAgents.Count} 个帮手" : null
            };
            var cost = Snapshot.CostCompleteness == CostCompleteness.Partial ? $"已知小计 {CostText}" : CostText;
            var line = $"{UsageLine} · {cost}";
            return helpers is null ? line : $"{line} · {helpers}";
        }
    }
}
