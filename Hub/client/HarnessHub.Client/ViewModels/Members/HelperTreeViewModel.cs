using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// A run's helpers as an indented, virtualizable list. Only the first level is shown at first; deeper
/// helpers appear when their parent is expanded (a run may report up to 128 nodes, never laid out at
/// once). Which helpers are expanded is kept by span id so a telemetry refresh does not fold them back.
/// </summary>
public sealed class HelperTreeViewModel
{
    private readonly IReadOnlyList<SubAgentViewModel> roots;
    private readonly HashSet<Guid> expanded;

    public HelperTreeViewModel(IReadOnlyList<SubAgentViewModel> roots, HashSet<Guid> expanded)
    {
        this.roots = roots;
        this.expanded = expanded;
        ToggleCommand = new RelayCommand(parameter =>
        {
            if (parameter is HelperRow { HasChildren: true } row)
            {
                Toggle(row);
            }
        });
        ExpandAllCommand = new RelayCommand(() => SetAll(expand: true), () => HasNested);
        CollapseAllCommand = new RelayCommand(() => SetAll(expand: false), () => HasNested);
        TotalCount = Count(roots);
        Rebuild();
    }

    public ObservableCollection<HelperRow> Rows { get; } = [];

    /// <summary>Every helper in the tree, at any depth.</summary>
    public int TotalCount { get; }

    /// <summary>Some helper has helpers of its own, so expand / collapse all is useful.</summary>
    public bool HasNested => roots.Any(root => root.Children.Count > 0);

    public string CountText => TotalCount == roots.Count ? Loc.F("Usage.0047", TotalCount) : Loc.F("Member.0272", roots.Count, TotalCount);

    public ICommand ToggleCommand { get; }

    public ICommand ExpandAllCommand { get; }

    public ICommand CollapseAllCommand { get; }

    private void Toggle(HelperRow row)
    {
        var index = Rows.IndexOf(row);
        if (index < 0)
        {
            return;
        }

        // Demo helpers have no span id: they still expand, they just do not survive a rebuild.
        var id = row.Helper.SpanId;
        if (row.IsExpanded)
        {
            if (id is { } collapsedId)
            {
                expanded.Remove(collapsedId);
            }

            row.IsExpanded = false;
            // Remove everything below this row that is deeper than it.
            while (index + 1 < Rows.Count && Rows[index + 1].Depth > row.Depth)
            {
                Rows.RemoveAt(index + 1);
            }
        }
        else
        {
            if (id is { } expandedId)
            {
                expanded.Add(expandedId);
            }

            row.IsExpanded = true;
            var insertAt = index + 1;
            foreach (var child in Flatten(row.Helper.Children, row.Depth + 1, row.Helper.Name))
            {
                Rows.Insert(insertAt++, child);
            }
        }
    }

    private void SetAll(bool expand)
    {
        Collect(roots, expand);
        Rebuild();
    }

    private void Collect(IEnumerable<SubAgentViewModel> helpers, bool expand)
    {
        foreach (var helper in helpers)
        {
            if (helper.SpanId is { } id && helper.Children.Count > 0)
            {
                if (expand)
                {
                    expanded.Add(id);
                }
                else
                {
                    expanded.Remove(id);
                }
            }

            Collect(helper.Children, expand);
        }
    }

    private void Rebuild()
    {
        Rows.Clear();
        foreach (var row in Flatten(roots, 0, parentName: null))
        {
            Rows.Add(row);
        }
    }

    /// <summary>Visible rows under these helpers: each helper, then its children only if it is expanded.</summary>
    private IEnumerable<HelperRow> Flatten(IEnumerable<SubAgentViewModel> helpers, int depth, string? parentName)
    {
        foreach (var helper in helpers)
        {
            var isExpanded = helper.SpanId is { } id && expanded.Contains(id) && helper.Children.Count > 0;
            yield return new HelperRow(helper, depth, parentName) { IsExpanded = isExpanded };
            if (isExpanded)
            {
                foreach (var child in Flatten(helper.Children, depth + 1, helper.Name))
                {
                    yield return child;
                }
            }
        }
    }

    private static int Count(IEnumerable<SubAgentViewModel> helpers) => helpers.Sum(helper => 1 + Count(helper.Children));
}

/// <summary>One visible helper line in the flattened tree.</summary>
public sealed class HelperRow(SubAgentViewModel helper, int depth, string? parentName) : ObservableObject
{
    private bool isExpanded;

    public SubAgentViewModel Helper { get; } = helper;

    public int Depth { get; } = depth;

    /// <summary>The helper this one works for; null on the first level (they work for the friend).</summary>
    public string? ParentName { get; } = parentName;

    public bool IsTopLevel => ParentName is null;

    public Thickness Indent => new(Depth * 18, 0, 0, 0);

    public bool HasChildren => Helper.Children.Count > 0;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (SetProperty(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(ToggleText));
                OnPropertyChanged(nameof(AccessibleName));
            }
        }
    }

    public string ToggleText => IsExpanded ? Loc.F("Member.0273", Helper.Children.Count) : Loc.F("Member.0274", Helper.Children.Count);

    /// <summary>Read by screen readers for the list item; follows the expanded state.</summary>
    public string AccessibleName => ToString();

    /// <summary>Read by screen readers for the list item.</summary>
    public override string ToString()
    {
        var level = ParentName is null ? string.Empty : Loc.F("Member.0275", ParentName);
        var children = HasChildren ? (IsExpanded ? Loc.F("Member.0276", Helper.Children.Count) : Loc.F("Member.0277", Helper.Children.Count)) : string.Empty;
        return $"{Helper.Name}{level}，{Helper.ActivityText}，{Helper.ModelSummary}{children}";
    }
}
