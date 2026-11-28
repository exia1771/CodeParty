using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;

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
        "cancel_requested" => Loc.T("Member.0460"),
        "accepted" => Loc.T("Member.0461"),
        "unknown" => Loc.T("Member.0462"),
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
        : string.Join(" · ", new[] { Loc.F("Member.0463", MetricText.Summary(usage.InputTokens)), Loc.F("Member.0464", MetricText.Summary(usage.OutputTokens)) }
            .Concat(usage.CostByCurrency.Count == 0 ? [Loc.T("Member.0465")] : usage.CostByCurrency.Select(MetricText.Summary)));

    public string? TotalNote => Total is not { } usage
        ? null
        : IsAnyPartial(usage)
            ? Loc.T("Member.0466")
            : IsAllComplete(usage) ? Loc.T("Member.0467") : null;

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
                Contracts.Telemetry.ChildrenVisibility.Unknown => Loc.T("Member.0468"),
                Contracts.Telemetry.ChildrenVisibility.Partial => SubAgents.Count > 0 ? Loc.F("Member.0469", SubAgents.Count) : Loc.T("Member.0470"),
                _ => SubAgents.Count > 0 ? Loc.F("Usage.0047", SubAgents.Count) : null
            };
            var cost = Snapshot.CostCompleteness == CostCompleteness.Partial ? Loc.F("Member.0471", CostText) : CostText;
            var line = $"{UsageLine} · {cost}";
            return helpers is null ? line : $"{line} · {helpers}";
        }
    }
}
