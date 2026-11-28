using HarnessHub.Client.Localization;
namespace HarnessHub.Client.ViewModels.Branches;

/// <summary>An @branch chip in the composer (conversation-branches.md §7.1): sent as one of context_branch_ids, never as text.</summary>
public sealed class BranchReferenceViewModel(Guid branchId, string title)
{
    public Guid BranchId { get; } = branchId;

    public string Title { get; } = title;

    public string AccessibleName => Loc.F("Branch.0067", Title);

    public string ToolTip => Loc.F("Branch.0068", Title);
}
