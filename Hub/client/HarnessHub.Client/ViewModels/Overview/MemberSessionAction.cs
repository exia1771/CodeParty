using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Overview;

/// <summary>
/// "重开原生会话（仅此好友·当前分支）" for one friend, as offered from that friend's avatar (conversation-branches §5.5:
/// the conversation-level "新建会话" moved to the header's branch button; this only resets one friend's native session). It reuses the
/// conversation's workspace-session rules: select the friend, then run the existing restart command,
/// which owns availability, idempotency and error reporting. Nothing is attempted when it cannot run.
/// </summary>
public sealed class MemberSessionAction
{
    private readonly ConversationWorkspaceViewModel? workspace;
    private readonly WorkspaceMemberViewModel? target;

    private MemberSessionAction(ConversationWorkspaceViewModel? workspace, WorkspaceMemberViewModel? target,
        bool canRestart, bool canRetryResume, string statusText, string? reason, string? retryResumeReason)
    {
        this.workspace = workspace;
        this.target = target;
        CanRestart = canRestart;
        CanRetryResume = canRetryResume;
        StatusText = statusText;
        Reason = reason;
        RetryResumeReason = retryResumeReason;
    }

    public static string Title => Loc.T("Work.0043");

    public static string RetryResumeTitle => Loc.T("Work.0044");

    public bool CanRestart { get; }

    public bool CanRetryResume { get; }

    internal bool IsOfflineClone => target?.IsOfflineClone == true;

    /// <summary>The friend's honest native-session state, e.g. 会话已就绪 / 正在准备新会话.</summary>
    public string StatusText { get; }

    /// <summary>Why the action is unavailable, or what it will do when it is available.</summary>
    public string? Reason { get; }

    /// <summary>Why retry-resume is unavailable, or what it will do when clicked.</summary>
    public string? RetryResumeReason { get; }

    public static MemberSessionAction For(GroupViewModel? group, MemberViewModel member)
    {
        if (group is null || member.AgentId is null)
            return Unavailable(Loc.T("Work.0045"), Loc.T("Work.0046"), Loc.T("Work.0047"));
        if (group.IsTaskConversation)
            return Unavailable(Loc.T("Work.0048"), Loc.T("Work.0049"), Loc.T("Work.0050"));
        if (group.WorkspaceSessions is not { } sessions)
            return Unavailable(Loc.T("Work.0051"), Loc.T("Work.0052"), Loc.T("Work.0053"));
        var resolved = group.FindCurrentMember(member);
        if (resolved is null)
            return Unavailable(Loc.T("Work.0054"), Loc.T("Work.0055"), Loc.T("Work.0056"));
        var entry = sessions.Members.FirstOrDefault(item => resolved.MembershipId is { } id && item.MembershipId == id);
        if (entry is null)
            return Unavailable(Loc.T("Work.0054"), Loc.T("Work.0055"), Loc.T("Work.0056"));
        // 2026-11-08: the target is the session of the branch this window shows (an extra branch has its own session);
        // the base session is only used when the friend's base session is in this branch or branches are unsupported.
        var restartTarget = sessions.ResolveRestart(entry);
        var retryTarget = sessions.ResolveRetryResume(entry);
        if (sessions.IsBusy)
            return new(sessions, entry, false, false, restartTarget.StatusText, Loc.T("Branch.0018"), Loc.T("Branch.0018"));

        var canRestart = restartTarget.Blocked is null;
        var restartReason = restartTarget.Blocked ?? Loc.T("Work.0057");
        var canRetry = retryTarget.Blocked is null;
        var retryReason = retryTarget.Blocked ?? Loc.T(entry.IsOfflineClone ? "Work.CloneReconnect" : "Work.0058");
        return new(sessions, entry, canRestart, canRetry, restartTarget.StatusText, restartReason, retryReason);
    }

    /// <summary>Runs the shared restart for this friend; returns false when nothing was sent.</summary>
    public bool Restart()
    {
        if (!CanRestart || workspace is null || target is null) return false;
        workspace.SelectedMember = target;
        if (!workspace.RestartCommand.CanExecute(null)) return false;
        workspace.RestartCommand.Execute(null);
        return true;
    }

    /// <summary>Runs the shared retry-resume for this friend in the current branch; returns false when nothing was sent.</summary>
    public bool RetryResume()
    {
        if (!CanRetryResume || workspace is null || target is null) return false;
        workspace.SelectedMember = target;
        if (!workspace.RetryResumeCommand.CanExecute(null)) return false;
        workspace.RetryResumeCommand.Execute(null);
        return true;
    }

    private static MemberSessionAction Unavailable(string status, string reason, string retryReason) =>
        new(null, null, false, false, status, reason, retryReason);
}
