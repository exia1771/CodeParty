using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Overview;

/// <summary>What "全景" totals: current native sessions of all current friends or one friend.</summary>
public sealed class OverviewScope : ObservableObject
{
    private readonly string? labelKey;
    private string label;

    public OverviewScope(string kind, Guid? id, string label) : this(kind, id, label, null) { }

    private OverviewScope(string kind, Guid? id, string label, string? labelKey)
    {
        Kind = kind;
        Id = id;
        this.label = label;
        this.labelKey = labelKey;
        if (labelKey is not null)
        {
            ObserveLanguage(nameof(Label));
        }
    }

    public string Kind { get; }
    public Guid? Id { get; }
    public string Label => labelKey is not null ? Loc.T(labelKey) : label;
    internal void Rename(string value) => SetProperty(ref label, value, nameof(Label));

    public static OverviewScope WholeGroup { get; } = new(Contracts.Queries.UsageScopes.Project, null, string.Empty, "Usage.0054");

    public bool IsWholeGroup => Kind == Contracts.Queries.UsageScopes.Project;

    /// <summary>Screen readers and the closed combo box show the label.</summary>
    public override string ToString() => Label;
}
