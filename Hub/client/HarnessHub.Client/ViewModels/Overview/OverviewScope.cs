using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.ViewModels.Overview;

/// <summary>What "全景" totals: current native sessions of all current friends or one friend.</summary>
public sealed class OverviewScope(string kind, Guid? id, string label) : ObservableObject
{
    private string label = label;
    public string Kind { get; } = kind;
    public Guid? Id { get; } = id;
    public string Label => label;
    internal void Rename(string value) => SetProperty(ref label, value, nameof(Label));

    public static OverviewScope WholeGroup { get; } = new(Contracts.Queries.UsageScopes.Project, null, "全部好友");

    public bool IsWholeGroup => Kind == Contracts.Queries.UsageScopes.Project;

    /// <summary>Screen readers and the closed combo box show the label.</summary>
    public override string ToString() => Label;
}
