using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Tracks the project-wide folder lock for group settings and the viewed branch's lock for the overview.
/// </summary>
public sealed partial class GroupViewModel
{
    private ConversationBranchesViewModel? folderLockBranches;
    private Guid? timelineFolderBranchId;
    private (Guid? BranchId, string? Path) lastViewedWorkspace;
    private static string FolderHistoryLock => Loc.T("Conn.0049");
    private static string FolderHistoryLoading => Loc.T("Shell.0022");

    /// <summary>
    /// ProjectView.message_count from the service (all branches' public messages and cards); null from older services,
    /// which do not report it. The service also enforces the lock (folder_locked) since 2026-11-08.
    /// </summary>
    public int? ServiceMessageCount { get; private set; }

    public void SetServiceMessageCount(int? count)
    {
        if (ServiceMessageCount == count) return;
        ServiceMessageCount = count;
        RaiseFolderLock();
    }

    /// <summary>
    /// True once any chat record is known for this conversation, in any branch: the service's count when it reports one
    /// (also covers conversations not opened yet), plus anything newer seen locally since that count was read.
    /// </summary>
    public bool HasChatHistory =>
        ServiceMessageCount > 0
        || latestElsewhere is not null
        || Items.Any(IsFolderHistoryItem)
        || branches is { IsListLoaded: true } list && list.Branches.Any(branch => branch.MessageCount > 0);

    /// <summary>Why the folder cannot change; null when it can (task conversations and demo groups have their own reasons).</summary>
    public string? FolderLockReason => IsTaskConversation
        ? Loc.T("Shell.0023")
        : HasChatHistory
            ? FolderHistoryLock
            : IsHistoryLoading && ServiceMessageCount is null
                ? FolderHistoryLoading
                : null;

    public bool IsFolderLocked => FolderLockReason is not null;

    internal ConversationBranchItemViewModel? ViewedWorkspaceBranch =>
        !IsTaskConversation && branches?.ViewedBranch is { WorkspaceFolderLocked: not null } branch ? branch : null;

    internal string? ViewedWorkspacePath => ViewedWorkspaceBranch?.WorkspacePath;

    internal string? ViewedFolderLockReason
    {
        get
        {
            if (IsTaskConversation || !CanManageConversation) return FolderLockReason ?? ReadOnlyReason;
            if (ViewedWorkspaceBranch is not { } branch)
                return branches is { IsSupported: true, ViewedBranch: null } ? FolderHistoryLoading : FolderLockReason;
            return branch.WorkspaceFolderLocked == true || branch.MessageCount > 0
                || (timelineFolderBranchId == branch.BranchId && Items.Any(IsFolderHistoryItem))
                || Items.OfType<MessageItemViewModel>().Any(message => message.ExpectedBranchId == branch.BranchId)
                ? FolderHistoryLock : null;
        }
    }

    private static bool IsFolderHistoryItem(ChatItemViewModel item) =>
        item is MessageItemViewModel or InteractionCardViewModel or TaskCardViewModel or DecisionCardViewModel;

    /// <summary>Raised from every input of <see cref="HasChatHistory"/>.</summary>
    private void RaiseFolderLock()
    {
        OnPropertyChanged(nameof(HasChatHistory));
        OnPropertyChanged(nameof(FolderLockReason));
        OnPropertyChanged(nameof(IsFolderLocked));
        OnPropertyChanged(nameof(ViewedFolderLockReason));
    }

    /// <summary>Follows the branch list (rows added / removed and each row's message count).</summary>
    private void TrackFolderLockBranches(ConversationBranchesViewModel? value)
    {
        if (folderLockBranches is not null)
        {
            folderLockBranches.Branches.CollectionChanged -= OnFolderLockBranchesChanged;
            foreach (var row in folderLockBranches.Branches) row.PropertyChanged -= OnFolderLockBranchRowChanged;
        }
        folderLockBranches = value;
        if (value is not null)
        {
            value.Branches.CollectionChanged += OnFolderLockBranchesChanged;
            foreach (var row in value.Branches) row.PropertyChanged += OnFolderLockBranchRowChanged;
        }
        RaiseFolderLock();
        RaiseViewedWorkspacePath();
    }

    private void OnFolderLockBranchesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset && folderLockBranches is { } list)
        {
            // A reset gives no old items: detach and re-attach everything that is still there.
            foreach (var row in list.Branches)
            {
                row.PropertyChanged -= OnFolderLockBranchRowChanged;
                row.PropertyChanged += OnFolderLockBranchRowChanged;
            }
        }
        if (args.OldItems is not null)
            foreach (var row in args.OldItems.OfType<ConversationBranchItemViewModel>()) row.PropertyChanged -= OnFolderLockBranchRowChanged;
        if (args.NewItems is not null)
            foreach (var row in args.NewItems.OfType<ConversationBranchItemViewModel>()) row.PropertyChanged += OnFolderLockBranchRowChanged;
        RaiseFolderLock();
        RaiseViewedWorkspacePath();
    }

    private void OnFolderLockBranchRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(ConversationBranchItemViewModel.MessageCount)
            or nameof(ConversationBranchItemViewModel.WorkspaceFolderLocked)) RaiseFolderLock();
        if (ReferenceEquals(sender, branches?.ViewedBranch) && args.PropertyName is (null or "" or nameof(ConversationBranchItemViewModel.WorkspacePath)
            or nameof(ConversationBranchItemViewModel.WorkspaceFolderLocked))) RaiseViewedWorkspacePath();
    }

    private void RaiseViewedWorkspacePath()
    {
        var viewedWorkspace = (branches?.ViewedBranchId, ViewedWorkspacePath);
        if (viewedWorkspace == lastViewedWorkspace) return;
        lastViewedWorkspace = viewedWorkspace;
        OnPropertyChanged(nameof(ViewedWorkspacePath));
        RefreshResourceFolder();
    }
}
