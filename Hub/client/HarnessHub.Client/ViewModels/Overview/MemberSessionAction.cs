using HarnessHub.Client.ViewModels.Members;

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

    private MemberSessionAction(ConversationWorkspaceViewModel? workspace, WorkspaceMemberViewModel? target, bool canRestart,
        string statusText, string? reason)
    {
        this.workspace = workspace;
        this.target = target;
        CanRestart = canRestart;
        StatusText = statusText;
        Reason = reason;
    }

    public const string Title = "重开原生会话（仅此好友·当前分支）";

    public bool CanRestart { get; }

    /// <summary>The friend's honest native-session state, e.g. 会话已就绪 / 正在准备新会话.</summary>
    public string StatusText { get; }

    /// <summary>Why the action is unavailable, or what it will do when it is available.</summary>
    public string? Reason { get; }

    public static MemberSessionAction For(GroupViewModel? group, MemberViewModel member)
    {
        if (group is null || member.AgentId is null)
            return Unavailable("演示好友没有原生会话", "演示数据不能重开原生会话。");
        if (group.IsTaskConversation)
            return Unavailable("历史任务会话", "历史任务会话（旧功能）的上下文不能在这里重开。");
        if (group.WorkspaceSessions is not { } sessions)
            return Unavailable("还没有连接接入端", "接入端连接后才能重开原生会话。");
        var entry = sessions.Members.FirstOrDefault(item => member.MembershipId is { } id && item.MembershipId == id);
        if (entry is null)
            return Unavailable("没有自动参与的接入端", "这个好友没有开启自动参与，没有可以重开的原生会话。");
        // 2026-11-08: the target is the session of the branch this window shows (an extra branch has its own session);
        // the base session is only used when the friend's base session is in this branch or branches are unsupported.
        var target = sessions.ResolveRestart(entry);
        if (sessions.IsBusy)
            return new(sessions, entry, false, target.StatusText, "正在提交上一项会话请求，请稍候。");
        if (target.Blocked is { } blocked)
            return new(sessions, entry, false, target.StatusText, blocked);
        return new(sessions, entry, true, target.StatusText, "聊天记录与分支不变；只为这位好友在当前分支开始新的原生会话。");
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

    private static MemberSessionAction Unavailable(string status, string reason) => new(null, null, false, status, reason);
}
