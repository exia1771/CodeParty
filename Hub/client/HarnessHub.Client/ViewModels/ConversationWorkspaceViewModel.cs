using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Resources;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>The requested and confirmed native context for each friend in a conversation.</summary>
public sealed class ConversationWorkspaceViewModel(ServiceGateway gateway, Guid projectId) : ObservableObject
{
    internal ServiceGateway Gateway => gateway;
    public ConversationExtensionsViewModel Extensions { get; } = new(gateway, projectId);
    private WorkspaceMemberViewModel? selectedMember;
    private GroupViewModel? conversation;
    private bool isBusy;
    private bool busyIsRetryResume;
    private string? cloneReconnectFeedback;
    private string? error;
    private (Guid Member, bool Change, bool Resume, string? Path, Guid? Branch, long? Generation, string Key)? attempt;
    private (Guid? Branch, string Path, int Version, string Key)? folderAttempt;
    private ConversationBranchesViewModel? folderSessions;
    private Guid? folderScopeId;
    public RemoteResourceSource? RemoteResources { get; private set; }
    private bool resourcesSuspended;

    public ObservableCollection<WorkspaceMemberViewModel> Members { get; } = [];

    public bool HasMembers => Members.Count > 0;

    public bool HasMemberChoices => Members.Count > 1;

    public WorkspaceMemberViewModel? SelectedMember
    {
        get => selectedMember;
        set
        {
            if (selectedMember == value)
            {
                return;
            }

            if (selectedMember is not null)
            {
                selectedMember.PropertyChanged -= OnMemberChanged;
            }

            SetProperty(ref selectedMember, value);
            if (value is not null)
            {
                value.PropertyChanged += OnMemberChanged;
            }

            Error = null;
            feedbackBranch = null;
            cloneReconnectFeedback = null;
            RefreshSelection();
        }
    }

    internal void AttachConversation(GroupViewModel value)
    {
        if (conversation is not null) conversation.PropertyChanged -= OnConversationChanged;
        conversation = value;
        value.PropertyChanged += OnConversationChanged;
        Extensions.IsReadOnly = () => !value.CanSend;
        Extensions.ViewedBranchId = () => ViewedMemberBranchId;
        TrackFolderSessions();
        RaiseFolderState();
    }

    internal void DetachConversation()
    {
        if (conversation is not null) conversation.PropertyChanged -= OnConversationChanged;
        conversation = null;
        TrackFolderSessions();
        WatchBranchFeedback(null);
        CloseRemoteResources();
    }

    private void OnConversationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GroupViewModel.ViewedFolderLockReason) or nameof(GroupViewModel.CanManageConversation))
            RaiseFolderState();
        if (args.PropertyName is nameof(GroupViewModel.Branches)) TrackFolderSessions();
        if (args.PropertyName is nameof(GroupViewModel.ViewedWorkspacePath))
        {
            var scopeId = conversation?.Branches?.ViewedBranchId;
            if (scopeId != folderScopeId)
            {
                folderScopeId = scopeId;
                Error = null;
            }
            RefreshFolderSelection();
        }
    }

    private void TrackFolderSessions()
    {
        if (folderSessions is not null) folderSessions.SessionStateChanged -= RefreshFolderSelection;
        folderSessions = conversation?.Branches;
        if (folderSessions is not null) folderSessions.SessionStateChanged += RefreshFolderSelection;
    }

    private void RaiseFolderState()
    {
        OnPropertyChanged(nameof(CanChangeFolder));
        OnPropertyChanged(nameof(FolderLockReason));
        OnPropertyChanged(nameof(IsFolderLocked));
        OnPropertyChanged(nameof(ChangeFolderHint));
    }

    /// <summary>
    /// 2026-11-08 用户：“新会话没有任何记录可以任意更改，如果有了记录就锁定”. Without any chat record the folder can be
    /// changed freely (receiver readiness is no longer pre-checked here: the service still refuses when a connected
    /// friend is busy and the reason is shown inline); once the conversation has a record it is locked.
    /// </summary>
    public bool CanChangeFolder => conversation is { CanManageConversation: true } && !IsFolderLocked && !IsBusy;

    /// <summary>Why the folder is read-only (shown as text, not only as a greyed button); null when it can change.</summary>
    public string? FolderLockReason => conversation?.ViewedFolderLockReason;

    public bool IsFolderLocked => FolderLockReason is not null;

    public string ChangeFolderHint => FolderLockReason ?? (conversation?.ViewedWorkspaceBranch is not null
        ? Loc.T("Work.0001")
        : conversation is { IsDirect: true }
        ? Loc.T("Work.0002")
        : Loc.T("Work.0003"));

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                OnPropertyChanged(nameof(CanChangeFolder));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(FeedbackText));
                OnPropertyChanged(nameof(ActionableFeedbackText));
            }
        }
    }

    internal ReceiverWorkspaceView? FolderWorkspace => ResolveMemberWorkspace(SelectedMember);

    private ReceiverWorkspaceView? ResolveMemberWorkspace(WorkspaceMemberViewModel? member)
    {
        if (member is null) return null;
        if (conversation?.ViewedWorkspaceBranch is not { } branch)
            return member.Workspace;
        var baseWorkspace = member.Workspace?.BranchId == branch.BranchId ? member.Workspace : null;
        var openWorkspace = conversation.Branches?.ViewedOpenWorkspace(member.MembershipId);
        var workspace = openWorkspace?.Generation > baseWorkspace?.Generation ? openWorkspace : baseWorkspace ?? openWorkspace;
        if (workspace is null) return null;
        if (!conversation.ReceiversLocked && workspace.BranchId == branch.BranchId)
            return workspace;
        return branch.WorkspacePath is not { } path || string.Equals(path, workspace.RequestedPath, StringComparison.Ordinal)
            ? workspace : null;
    }

    internal ReceiverWorkspaceReport? FolderReport => WorkspaceMemberViewModel.Confirmed(FolderWorkspace);

    public string? LocalFolder => FolderWorkspace?.State == "ready" ? ReceiverWorkspacePaths.LocalPath(FolderReport) : null;

    public string StatusText => SelectedMember?.StatusText ?? Loc.T("Work.0004");

    public string? FolderWorkspaceStatusText => SummarizeFolderWorkspace().Text;

    public string FolderWorkspaceStatusTone => SummarizeFolderWorkspace().Tone;

    public string? FolderWorkspaceStatusDetail => SummarizeFolderWorkspace().Detail;

    private (string? Text, string Tone, string? Detail) SummarizeFolderWorkspace()
    {
        if (Members.Count == 0) return (null, "idle", null);
        var failed = new List<string>();
        var mismatched = new List<string>();
        var pending = new List<(string Name, string Detail)>();

        var branchRequestedPath = conversation?.ViewedWorkspaceBranch?.WorkspacePath;
        foreach (var member in Members)
        {
            var workspace = ResolveMemberWorkspace(member);
            if (workspace is null)
            {
                if (!string.IsNullOrWhiteSpace(branchRequestedPath))
                {
                    pending.Add((member.Name, Loc.F("Work.0005", member.Name, branchRequestedPath)));
                }
                continue;
            }
            var confirmed = WorkspaceMemberViewModel.Confirmed(workspace);
            if (workspace.State == "failed")
            {
                failed.Add($"{member.Name}：{WorkspaceMemberViewModel.FailureText(confirmed?.ErrorCode)}");
            }
            else if (workspace.State == "ready" && confirmed is { State: "ready" })
            {
                if (!string.IsNullOrWhiteSpace(workspace.RequestedPath)
                    && !string.IsNullOrWhiteSpace(confirmed.ActualPath)
                    && !WorkspacePathsEquivalent(workspace.RequestedPath, confirmed.ActualPath))
                {
                    mismatched.Add(Loc.F("Work.0006", member.Name, confirmed.ActualPath, workspace.RequestedPath));
                }
            }
            else if (workspace.State == "pending"
                || (!string.IsNullOrWhiteSpace(workspace.RequestedPath) && confirmed?.State != "ready"))
            {
                var target = string.IsNullOrWhiteSpace(workspace.RequestedPath) ? Loc.T("Work.0007") : workspace.RequestedPath;
                pending.Add((member.Name, Loc.F("Work.0005", member.Name, target)));
            }
        }

        if (failed.Count > 0)
        {
            var summary = failed.Count == 1 ? Loc.F("Work.0008", failed[0]) : Loc.F("Work.0009", failed.Count);
            return (summary, "fail", string.Join("\n", failed));
        }

        if (mismatched.Count > 0)
        {
            var summary = mismatched.Count == 1 ? Loc.F("Work.0010", mismatched[0]) : Loc.F("Work.0011", mismatched.Count);
            return (summary, "fail", string.Join("\n", mismatched));
        }

        if (pending.Count > 0)
        {
            var summary = pending.Count == 1
                ? Loc.F("Work.0012", pending[0].Name)
                : Loc.F("Work.0013", pending.Count);
            return (summary, "pending", string.Join("\n", pending.Select(item => item.Detail)));
        }

        return (null, "idle", null);
    }

    internal static bool WorkspacePathsEquivalent(string requested, string actual)
    {
        var left = NormalizeWorkspacePathForCompare(requested, out var leftDriveStyle);
        var right = NormalizeWorkspacePathForCompare(actual, out var rightDriveStyle);
        var comparison = leftDriveStyle && rightDriveStyle ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }

    private static string NormalizeWorkspacePathForCompare(string raw, out bool driveStyle)
    {
        var trimmed = raw.Trim();
        // Windows drive path (e.g. D:\Develop\CodeParty) -> canonical /mnt/d/Develop/CodeParty form for cross-WSL comparison.
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'
            && (trimmed.Length == 2 || trimmed[2] is '\\' or '/'))
        {
            driveStyle = true;
            var drive = char.ToLowerInvariant(trimmed[0]);
            var rest = trimmed.Length > 2 ? trimmed[2..].Replace('\\', '/').TrimEnd('/') : string.Empty;
            return $"/mnt/{drive}{rest}";
        }

        // WSL mount path (/mnt/d/...)
        if (trimmed.Length >= 6 && trimmed.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase)
            && char.IsLetter(trimmed[5]) && (trimmed.Length == 6 || trimmed[6] == '/'))
        {
            driveStyle = true;
            var drive = char.ToLowerInvariant(trimmed[5]);
            var rest = trimmed.Length > 6 ? trimmed[6..].TrimEnd('/') : string.Empty;
            return $"/mnt/{drive}{rest}";
        }

        // Ordinary POSIX path: preserve backslashes (valid POSIX filename char) and case sensitivity.
        driveStyle = false;
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    public string? BrowseNotice => RemoteResources is { } source
        ? source.Unavailable ?? Loc.T("Work.0014")
        : FolderReport is { State: "ready" } && LocalFolder is null ? Loc.T("Work.0015") : null;

    public void CloseRemoteResources() => RemoteResources?.Dispose();
    public void SuspendRemoteResources() { resourcesSuspended = true; RemoteResources?.Suspend(); }
    public void ResumeRemoteResources() { resourcesSuspended = false; RemoteResources?.Resume(); }

    public string ActionHint => conversation is { IsDirect: false } && Members.Count > 1 && Members.Any(member => !member.CanRequest)
        ? Loc.T("Work.0016")
        : SelectedMember?.ActionHint ?? Loc.T("Work.0017");

    public ICommand RestartCommand => restartCommand ??= new RelayCommand(() => _ = RequestAsync(change: false), CanRequest);
    private ICommand? restartCommand;

    public ICommand RetryResumeCommand => retryResumeCommand ??= new RelayCommand(() => _ = RequestAsync(change: false, resumeBranchSession: true), CanRetryResume);
    private ICommand? retryResumeCommand;

    /// <summary>
    /// Saves the viewed empty branch's folder; older services keep the project or direct-chat route entry point.
    /// </summary>
    public async Task ChangeFolderAsync(string folder)
    {
        if (!CanChangeFolder || string.IsNullOrWhiteSpace(folder) || conversation is not { } group) return;
        var branches = group.Branches;
        var branch = group.ViewedWorkspaceBranch;
        if (branch is null && group.IsDirect)
        {
            if (!string.Equals(folder, LocalFolder, StringComparison.OrdinalIgnoreCase))
                await RequestAsync(change: true, folder, serviceDecides: true);
            return;
        }

        var currentFolder = branch is null ? group.Repository : branch.WorkspacePath;
        if (string.Equals(folder, currentFolder, StringComparison.OrdinalIgnoreCase)) return;
        var version = branch?.Version ?? group.ProjectVersion;
        if (folderAttempt is not { } previous || previous.Branch != branch?.BranchId || previous.Path != folder || previous.Version != version)
            folderAttempt = (branch?.BranchId, folder, version, $"conversation-folder-{Guid.NewGuid():N}");
        var currentAttempt = folderAttempt.Value;
        IsBusy = true;
        Error = null;
        try
        {
            if (branch is not null)
            {
                var response = await gateway.AdminAsync(admin => admin.UpdateConversationBranchSettingsAsync(projectId, branch.BranchId,
                    new UpdateConversationBranchSettingsCommand { ExpectedVersion = currentAttempt.Version, WorkspacePath = folder },
                    new CommandOptions { IdempotencyKey = currentAttempt.Key }));
                branch.Apply(response.Data with { IsActive = branch.IsActive });
                folderAttempt = null;
                return;
            }

            // A group has one folder: changing it requests fresh sessions for every
            // selected participation connector in the same server transaction.
            var result = await gateway.AdminAsync(admin => admin.UpdateProjectAsync(projectId,
                new UpdateProjectCommand { ExpectedVersion = currentAttempt.Version, Repository = folder },
                new CommandOptions { IdempotencyKey = currentAttempt.Key }));
            var project = result.Data;
            group.ApplyDetails(project.Name, project.Repository, project.DefaultBranch, project.Version,
                project.ExecutionApproval, project.ReviewPolicy, project.NotifyUnmentionedMembers, project.AllowHarnessAcceptanceRequests,
                project.AvatarRef);
            group.SetServiceMessageCount(project.MessageCount);
            folderAttempt = null;
            var members = await gateway.QueryAsync((queries, token) => queries.GetMembersAsync(projectId, token), CancellationToken.None);
            ApplyMembers(members.Members);
        }
        catch (Exception exception)
        {
            if (branch is null || ReferenceEquals(group.ViewedWorkspaceBranch, branch)) Error = UiError.From(exception).Message;
            if (branch is not null && exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy })
            {
                folderAttempt = null;
                if (branches is not null) _ = branches.RefreshAsync();
            }
        }
        finally { IsBusy = false; }
    }

    private Guid? ViewedMemberBranchId => conversation?.Branches is { IsSupported: true } branches
        ? branches.ViewedBranchId : null;

    internal void PruneToViewedBranch()
    {
        var branchId = ViewedMemberBranchId;
        Extensions.PruneToViewedBranch();
        var stale = Members.Where(item => !MemberVisibility.InBranch(item.Member, branchId)).ToList();
        if (stale.Count == 0) return;
        var keep = SelectedMember?.MembershipId;
        foreach (var item in stale) Members.Remove(item);
        SelectedMember = Members.FirstOrDefault(item => item.MembershipId == keep) ?? Members.FirstOrDefault();
        OnPropertyChanged(nameof(HasMembers));
        OnPropertyChanged(nameof(HasMemberChoices));
    }

    public void ApplyMembers(IReadOnlyList<MemberView> members)
    {
        // Some refresh paths use the complete project member snapshot. A clone
        // from another branch must never be offered as this branch's receiver.
        var branchId = ViewedMemberBranchId;
        members = members.Where(member => MemberVisibility.InBranch(member, branchId)).ToArray();
        Extensions.WorkspaceChanged = (membership, workspace) => Members.FirstOrDefault(item => item.MembershipId == membership)?.ApplyWorkspace(workspace);
        Extensions.UpdateMembers(members);
        var eligible = members.Where(member => !member.Archived && member.ParticipationConnectorId is not null && member.MembershipId != Guid.Empty).ToList();
        var keep = SelectedMember?.MembershipId;
        foreach (var stale in Members.Where(item => eligible.All(member => member.MembershipId != item.MembershipId)).ToList())
        {
            Members.Remove(stale);
        }

        foreach (var member in eligible)
        {
            var item = Members.FirstOrDefault(item => item.MembershipId == member.MembershipId);
            if (item is null)
            {
                Members.Add(new WorkspaceMemberViewModel(member));
            }
            else
            {
                item.Update(member);
            }
        }

        SelectedMember = Members.FirstOrDefault(item => item.MembershipId == keep) ?? Members.FirstOrDefault();
        OnPropertyChanged(nameof(HasMembers));
        OnPropertyChanged(nameof(HasMemberChoices));
        RefreshSelection();
        RefreshWorktrees();
    }

    /// <summary>
    /// 改动文件按文件级 worktree 分组（2026-11-10 第二轮，receiver-work-file-worktrees.md）：分组键里带上好友所在电脑
    /// （<c>workspace.applied.host_name</c>），不同电脑的同名路径不混组。好友工作区本身不当作文件的 worktree。
    /// </summary>
    private void RefreshWorktrees()
    {
        if (conversation is null) return;
        var hosts = Members
            .Where(item => item.Workspace?.Applied?.HostName is { Length: > 0 })
            .ToDictionary(item => item.AgentId, item => item.Workspace!.Applied!.HostName!);
        conversation.Work.HostOf = hosts.Count == 0 ? null : agentId => hosts.GetValueOrDefault(agentId);
    }

    private bool CanRequest() => conversation?.IsTaskConversation != true && !IsBusy && SelectedMember is { } member && ResolveRestart(member).Blocked is null;

    private bool CanRetryResume() => conversation?.IsTaskConversation != true && !IsBusy && SelectedMember is { } member && ResolveRetryResume(member).Blocked is null;

    /// <summary>
    /// Which native session “重开原生会话” replaces for a friend: the session of the branch this window shows
    /// (branch-sessions.md §5.1), never silently the friend's base session. Without branch support (old service) it is the
    /// base session as before. On an extra branch the request carries that session's own generation and request id.
    /// </summary>
    internal RestartTarget ResolveRestart(WorkspaceMemberViewModel member)
    {
        if (conversation?.Branches is not { IsSupported: true, ViewedBranchId: { } viewed } branches)
            return new(null, null, null, true, member.CanRequest ? null : BaseBlocked(member), member.StatusText);
        var row = branches.Members.FirstOrDefault(item => item.MembershipId == member.MembershipId);
        if (row is null || row.Phase == BranchMemberPhase.Unknown)
            return new(viewed, null, null, false, Loc.T("Work.0018"), Loc.T("Work.0019"));
        if (row.IsBase && row.BranchId == viewed)
        {
            // The friend's base session lives in this branch: the member row is the same session, fence it by its identity.
            if (member.Workspace is not { } workspace || workspace.BranchId is { } bound && bound != viewed)
                return new(viewed, null, null, true, Loc.T("Work.0020"), member.StatusText);
            return new(viewed, workspace.Generation, workspace.RequestId is { } id && id != Guid.Empty ? id : null, true,
                member.CanRequest ? null : BaseBlocked(member), member.StatusText);
        }

        return new(viewed, row.Generation, row.RequestId is { } request && request != Guid.Empty ? request : null, false,
            row.RestartBlockedReason, row.StateText);
    }

    /// <summary>
    /// Which native session “重试恢复” resumes for a friend in the shown branch.
    /// In Failed state it stays clickable whenever the receiver is online and not actively running a turn.
    /// </summary>
    internal RestartTarget ResolveRetryResume(WorkspaceMemberViewModel member)
    {
        // A clone has exactly one session, bound to its own branch. Its receiver
        // can be absent entirely, so use the member workspace for the request fence.
        if (member.IsOfflineClone)
        {
            if (!gateway.SupportsFriendCloneReconnect)
                return new(null, null, null, true, Loc.T("Work.CloneReconnectUnavailable"), member.StatusText);
            if (ViewedMemberBranchId is not { } scope || member.Member.ScopeBranchId != scope
                || member.Workspace is not { } clone || clone.BranchId is { } boundBranch && boundBranch != scope)
                return new(null, null, null, true, Loc.T("Work.0020"), member.StatusText);
            return new(scope, clone.Generation, clone.RequestId == Guid.Empty ? null : clone.RequestId, true, null, member.StatusText);
        }
        if (conversation?.Branches is not { IsSupported: true, ViewedBranchId: { } viewed } branches)
            return new(null, null, null, true, member.CanRequest ? null : BaseBlocked(member), member.StatusText);
        var row = branches.Members.FirstOrDefault(item => item.MembershipId == member.MembershipId);
        if (row is null || row.Phase == BranchMemberPhase.Unknown)
        {
            if (member.Workspace is { State: "failed" } failedWorkspace
                && (failedWorkspace.BranchId is null || failedWorkspace.BranchId == viewed)
                && member.CanRetryFailure)
            {
                return new(viewed, failedWorkspace.Generation,
                    failedWorkspace.RequestId is { } rid && rid != Guid.Empty ? rid : null,
                    true, null, member.StatusText);
            }
            return new(viewed, null, null, false, Loc.T("Work.0018"), Loc.T("Work.0019"));
        }
        if (row.IsBase && row.BranchId == viewed)
        {
            if (row.Phase == BranchMemberPhase.Failed)
            {
                return new(viewed, row.Generation, row.RequestId is { } fid && fid != Guid.Empty ? fid : null, true,
                    row.RetryResumeBlockedReason, row.StateText);
            }
            if (member.Workspace is not { } workspace || workspace.BranchId is { } bound && bound != viewed)
                return new(viewed, null, null, true, Loc.T("Work.0020"), member.StatusText);
            return new(viewed, workspace.Generation, workspace.RequestId is { } id && id != Guid.Empty ? id : null, true,
                member.CanRequest ? null : BaseBlocked(member), member.StatusText);
        }

        return new(viewed, row.Generation, row.RequestId is { } request && request != Guid.Empty ? request : null, false,
            row.RetryResumeBlockedReason, row.StateText);
    }

    private static string BaseBlocked(WorkspaceMemberViewModel member) =>
        member.Workspace?.State == "pending" ? Loc.T("Work.0021") : member.ActionHint;

    /// <summary>What the friend's restarted or retried session is doing, for the line under the avatars.</summary>
    private string? RetryFeedback => IsBusy && busyIsRetryResume
        ? Loc.F("Work.0022", SelectedMember?.Name ?? Loc.T("Ui.0046"))
        : cloneReconnectFeedback;

    public string FeedbackText => Error ?? RetryFeedback ?? (SelectedMember is { } member && feedbackBranch is { } branch
        && conversation?.Branches?.Members.FirstOrDefault(item => item.MembershipId == member.MembershipId) is { } row && row.BranchId == branch
            ? row.StateText
            : StatusText);

    /// <summary>
    /// Transient session-operation progress or actionable failure shown in composer/overflow notices once a restart
    /// or retry is triggered. Steady-state readiness collapses instead of sticking above the composer, while
    /// <see cref="FeedbackText"/> and <see cref="StatusText"/> preserve true member/session state.
    /// </summary>
    public string? ActionableFeedbackText
    {
        get
        {
            if (Error is not null) return null;
            if (RetryFeedback is { } progress) return progress;

            if (SelectedMember is not { } member) return null;

            if (feedbackBranch is { } branch
                && conversation?.Branches?.Members.FirstOrDefault(item => item.MembershipId == member.MembershipId) is { } row
                && row.BranchId == branch)
            {
                return row.Phase is Branches.BranchMemberPhase.Pending or Branches.BranchMemberPhase.Failed
                    ? row.StateText
                    : null;
            }

            return member.Workspace?.State is "pending" or "failed"
                ? member.StatusText
                : null;
        }
    }

    private Guid? feedbackBranch;
    private ConversationBranchesViewModel? feedbackSource;

    private void WatchBranchFeedback(Guid? branch)
    {
        feedbackBranch = branch;
        var source = branch is null ? null : conversation?.Branches;
        if (!ReferenceEquals(source, feedbackSource))
        {
            if (feedbackSource is not null) feedbackSource.SessionStateChanged -= OnBranchSessionsChanged;
            feedbackSource = source;
            if (source is not null) source.SessionStateChanged += OnBranchSessionsChanged;
        }
        OnPropertyChanged(nameof(FeedbackText));
        OnPropertyChanged(nameof(ActionableFeedbackText));
    }

    private void OnBranchSessionsChanged()
    {
        OnPropertyChanged(nameof(FeedbackText));
        OnPropertyChanged(nameof(ActionableFeedbackText));
    }

    private async Task RequestAsync(bool change, string? path = null, bool serviceDecides = false, bool resumeBranchSession = false)
    {
        // A direct chat's folder change leaves readiness to the service: with no chat record it accepts an offline receiver.
        var allowed = serviceDecides ? conversation?.IsTaskConversation != true && !IsBusy
            : resumeBranchSession ? CanRetryResume() : CanRequest();
        if (!allowed || SelectedMember is not { } member)
        {
            return;
        }

        // A folder belongs to the whole conversation (BS-10: every branch session shares the member's directory), so a change
        // always goes through the base session; restart and retry-resume target the viewed branch.
        var target = change
            ? new RestartTarget(null, null, null, true, null, member.StatusText)
            : resumeBranchSession ? ResolveRetryResume(member) : ResolveRestart(member);
        if (target.Blocked is { } blocked)
        {
            Error = blocked;
            return;
        }

        if (attempt is not { } previous || previous.Member != member.MembershipId || previous.Change != change
            || previous.Resume != resumeBranchSession || previous.Path != path
            || previous.Branch != target.BranchId || previous.Generation != target.ExpectedGeneration)
        {
            attempt = (member.MembershipId, change, resumeBranchSession, path, target.BranchId, target.ExpectedGeneration, $"workspace-session-{Guid.NewGuid():N}");
        }

        var currentAttempt = attempt.Value;
        var reconnectClone = resumeBranchSession && member.IsOfflineClone;
        cloneReconnectFeedback = null;
        busyIsRetryResume = resumeBranchSession;
        IsBusy = true;
        Error = null;
        OnPropertyChanged(nameof(FeedbackText));
        OnPropertyChanged(nameof(ActionableFeedbackText));
        var branchRow = target.BranchId is not null
            ? conversation?.Branches?.Members.FirstOrDefault(item => item.MembershipId == member.MembershipId)
            : null;
        if (branchRow is not null) branchRow.Error = null;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestReceiverSessionAsync(projectId,
                new RequestReceiverSessionCommand
                {
                    MembershipId = member.MembershipId,
                    ChangeWorkspace = change,
                    RequestedPath = path,
                    BranchId = target.BranchId,
                    ExpectedGeneration = target.ExpectedGeneration,
                    ExpectedRequestId = target.ExpectedRequestId,
                    ResumeBranchSession = resumeBranchSession ? true : null
                }, new CommandOptions { IdempotencyKey = currentAttempt.Key }));
            // An extra branch's receipt must never replace the member's base workspace.
            if (target.IsBase) member.ApplyWorkspace(result.Data);
            branchRow?.ApplyWorkspace(result.Data, DateTimeOffset.UtcNow);
            if (reconnectClone && member == SelectedMember && member.IsOfflineClone)
                cloneReconnectFeedback = Loc.F("Work.CloneReconnectRequested", member.Name);
            attempt = null;
            WatchBranchFeedback(target.IsBase ? null : target.BranchId);
            if (!target.IsBase && conversation?.Branches is { } branches) _ = branches.RefreshSessionsAsync();
            else if (resumeBranchSession && conversation?.Branches is { } baseBranches) _ = baseBranches.RefreshSessionsAsync();
        }
        catch (Exception exception)
        {
            if (exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy }) attempt = null;
            var message = exception switch
            {
                HarnessHubBusinessException { Code: BusinessErrorCodes.ParticipationStale } => Loc.T("Work.0023"),
                // The localized session refusal distinguishes background work from a busy turn or pending card.
                HarnessHubBusinessException { Code: BusinessErrorCodes.ResourceBusy, Message.Length: > 0 } busy => busy.Message,
                _ => UiError.From(exception).Message
            };
            if (SelectedMember == member)
            {
                Error = message;
            }
            if (branchRow is not null) branchRow.Error = message;
            if (conversation?.Branches is { } stale) _ = stale.RefreshSessionsAsync();
        }
        finally
        {
            busyIsRetryResume = false;
            IsBusy = false;
            OnPropertyChanged(nameof(FeedbackText));
            OnPropertyChanged(nameof(ActionableFeedbackText));
        }
    }

    private void OnMemberChanged(object? sender, PropertyChangedEventArgs args)
    {
        // A failed process launch can leave the native workspace pending indefinitely.
        if (cloneReconnectFeedback is not null)
            cloneReconnectFeedback = SelectedMember switch
            {
                { IsOfflineClone: true, Member.CloneStartState: FriendCloneStartStates.Pending or FriendCloneStartStates.Starting } clone
                    => Loc.F("Work.CloneReconnectRequested", clone.Name),
                { IsOfflineClone: true, Member.CloneStartState: FriendCloneStartStates.Failed } clone
                    => $"{Loc.T("Member.0305")} {clone.Member.CloneStartDetail}".TrimEnd(),
                _ => null
            };
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        RefreshFolderSelection();
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(FeedbackText));
        OnPropertyChanged(nameof(ActionableFeedbackText));
        OnPropertyChanged(nameof(ActionHint));
        OnPropertyChanged(nameof(CanChangeFolder));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RefreshFolderSelection()
    {
        RefreshRemoteResources();
        OnPropertyChanged(nameof(LocalFolder));
        OnPropertyChanged(nameof(BrowseNotice));
        OnPropertyChanged(nameof(RemoteResources));
        OnPropertyChanged(nameof(FolderWorkspaceStatusText));
        OnPropertyChanged(nameof(FolderWorkspaceStatusTone));
        OnPropertyChanged(nameof(FolderWorkspaceStatusDetail));
    }

    private void RefreshRemoteResources()
    {
        var member = SelectedMember;
        var workspace = FolderWorkspace;
        var report = WorkspaceMemberViewModel.Confirmed(workspace);
        // The remote resource endpoint is fenced to the base session's workspace.
        var query = ReferenceEquals(workspace, member?.Workspace) ? member?.ResourceTarget : null;
        var key = LocalFolder is null && workspace?.State == "ready" && report is { State: "ready", ActualPath: { Length: > 0 } }
            && query is not null ? $"{query.MembershipId}:{query.ConnectorId}:{query.ReceiverInstanceId}:{query.Generation}:{query.WorkspaceRequestId}:{report.ActualPath}" : null;
        if (key == RemoteResources?.Key) return;
        RemoteResources?.Dispose();
        RemoteResources = key is not null ? new RemoteResourceSource(gateway, projectId, key, report!.ActualPath!, query!, () => member!.ResourceUnavailable) : null;
        if (resourcesSuspended) RemoteResources?.Suspend();
    }
}

/// <summary>
/// The native session a restart replaces. A null <see cref="BranchId"/> is the base session without branch support;
/// <see cref="Blocked"/> says why nothing can be sent now; <see cref="StatusText"/> is that session's honest state.
/// </summary>
internal readonly record struct RestartTarget(Guid? BranchId, long? ExpectedGeneration, Guid? ExpectedRequestId, bool IsBase,
    string? Blocked, string StatusText);

public sealed class WorkspaceMemberViewModel : ObservableObject
{
    private MemberView member;

    public WorkspaceMemberViewModel(MemberView member) => this.member = member;

    internal MemberView Member => member;
    internal bool IsOfflineClone => member.ScopeBranchId is not null
        && (member.Receiver is not { Status: ReceiverStatuses.Live, ExpiresAt: { } expires } || expires <= DateTimeOffset.UtcNow);
    public Guid MembershipId => member.MembershipId;
    public Guid AgentId => member.AgentId;
    public string Name => member.Name;
    public ReceiverWorkspaceView? Workspace => member.Workspace;
    public ReceiverResourceQuery? ResourceTarget => member is { ParticipationConnectorId: { } connector, Receiver.ReceiverInstanceId: { } instance }
        && Workspace is { } workspace ? new ReceiverResourceQuery { MembershipId = MembershipId, ConnectorId = connector,
            ReceiverInstanceId = instance, Generation = workspace.Generation, WorkspaceRequestId = workspace.RequestId, Operation = "list" } : null;
    public string? ResourceUnavailable => member.Receiver is not { Status: ReceiverStatuses.Live } receiver || receiver.ExpiresAt is null || receiver.ExpiresAt <= DateTimeOffset.UtcNow
        ? Loc.T("Work.0024")
        : receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.WorkspaceResources)?.State != ReceiverCapabilityStates.Supported
            ? Loc.T("Work.0025") : null;

    public ReceiverWorkspaceReport? ConfirmedReport => Confirmed(Workspace);

    internal static ReceiverWorkspaceReport? Confirmed(ReceiverWorkspaceView? workspace) =>
        workspace?.Applied is { } applied && applied.Generation == workspace.Generation && applied.RequestId == workspace.RequestId
        ? applied
        : null;

    public string? LocalFolder => Workspace?.State == "ready" ? ReceiverWorkspacePaths.LocalPath(ConfirmedReport) : null;

    private bool QueueEmpty => member.Receiver?.Queue is { InFlight: 0, Queued: 0, WaitingUser: 0 };

    private bool RecoverableFailure => Workspace?.State == "failed"
        && member.Receiver is
        {
            ActiveTurn: null,
            Activity: ReceiverActivities.Blocked or ReceiverActivities.Idle or ReceiverActivities.Queued,
            Queue: null or { InFlight: 0, WaitingUser: 0 },
            WaitingInteractionIds: not { Count: > 0 }
        };

    internal bool CanRetryFailure => Workspace?.State == "failed"
        && member.ActiveRunCount == 0
        && member.Receiver is { Status: ReceiverStatuses.Live } receiver
        && receiver.ExpiresAt > DateTimeOffset.UtcNow
        && receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.WorkspaceSessions)?.State == ReceiverCapabilityStates.Supported
        && receiver.ActiveTurn is null
        && receiver.Activity is not (ReceiverActivities.Responding or ReceiverActivities.WaitingUser)
        && receiver.Queue is null or { InFlight: 0, WaitingUser: 0 }
        && receiver.WaitingInteractionIds is not { Count: > 0 };

    public bool CanRequest => member.Receiver is { Status: ReceiverStatuses.Live } receiver
        && receiver.ExpiresAt > DateTimeOffset.UtcNow
        && (receiver.Session != ReceiverSessionStates.Starting || RecoverableFailure)
        && ((receiver.Activity == ReceiverActivities.Idle && QueueEmpty) || RecoverableFailure)
        && receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.WorkspaceSessions)?.State == ReceiverCapabilityStates.Supported
        && Workspace?.State != "pending";

    public string StatusText => Workspace?.State switch
    {
        "pending" => Loc.T("Work.0026"),
        "ready" when ConfirmedReport is { State: "ready" } applied =>
            !string.IsNullOrWhiteSpace(Workspace.RequestedPath)
            && !string.IsNullOrWhiteSpace(applied.ActualPath)
            && !ConversationWorkspaceViewModel.WorkspacePathsEquivalent(Workspace.RequestedPath, applied.ActualPath)
                ? Loc.F("Work.0027", applied.ActualPath)
                : member.Receiver?.Status == ReceiverStatuses.Live
                    ? Loc.T("Work.0028")
                    : Loc.T("Work.0029"),
        "failed" => FailureText(ConfirmedReport?.ErrorCode),
        _ => Loc.T("Work.0030")
    };

    public string ActionHint => member.Receiver is not { Status: ReceiverStatuses.Live } receiver || receiver.ExpiresAt <= DateTimeOffset.UtcNow
        ? Loc.T("Work.0031")
        : receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.WorkspaceSessions)?.State != ReceiverCapabilityStates.Supported
            ? Loc.T("Work.0032")
            : RecoverableFailure
                ? Loc.T("Work.0033")
                : !QueueEmpty || receiver.Activity != ReceiverActivities.Idle
                    ? Loc.T("Work.0034")
                    : Loc.T("Work.0035");

    public void Update(MemberView value)
    {
        if (Workspace is { } current && value.Workspace is { } incoming && incoming.Generation < current.Generation)
        {
            value = value with { Workspace = current };
        }

        member = value;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Workspace));
    }

    public void ApplyWorkspace(ReceiverWorkspaceView workspace)
    {
        if (Workspace is { Generation: var generation } && workspace.Generation < generation)
        {
            return;
        }

        member = member with { Workspace = workspace };
        OnPropertyChanged(nameof(Workspace));
    }

    internal static string FailureText(string? code) => code switch
    {
        "directory_unavailable" => Loc.T("Work.0036"),
        "invalid_path" => Loc.T("Work.0037"),
        "state_conflict" => Loc.T("Work.0038"),
        "native_start_failed" => Loc.T("Work.0039"),
        "busy" => Loc.T("Work.0040"),
        "unsupported" => Loc.T("Work.0041"),
        _ => Loc.T("Work.0042")
    };
}
