namespace HarnessHub.Client.ViewModels.Members;

/// <summary>A helper the member's harness spawned internally; it is not a group member.</summary>
public sealed class SubAgentViewModel : RuntimeStateViewModel
{
    public SubAgentViewModel(string name, RuntimeSnapshot snapshot, IReadOnlyList<SubAgentViewModel>? children = null)
        : base(snapshot)
    {
        Name = name;
        Children = children ?? [];
    }

    public string Name { get; }

    /// <summary>Service span id; keeps expansion across refreshes. Null for demo helpers.</summary>
    public Guid? SpanId { get; init; }

    /// <summary>The reported context exceeds the reported window (the service's over_limit).</summary>
    public bool IsOverLimit { get; init; }

    public IReadOnlyList<SubAgentViewModel> Children { get; }

    /// <summary>Only when this helper's own helpers are not fully reported; a complete leaf says nothing.</summary>
    public string? SubAgentSummaryText => Snapshot.ChildrenVisibility == Contracts.Telemetry.ChildrenVisibility.Complete
        ? null
        : Presentation.MetricText.ChildrenSummary(Snapshot.ChildrenVisibility, Children.Count, Snapshot.Usage.Coverage);
}
