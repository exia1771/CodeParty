using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Collaboration;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>Read-only presentation of historical delegation records.</summary>
public abstract class DecisionCardViewModel : ChatItemViewModel
{
    protected DecisionCardViewModel(Guid messageId, MemberViewModel? author, string fallbackTitle, DateTimeOffset createdAt)
    {
        MessageId = messageId;
        Author = author;
        FallbackTitle = fallbackTitle;
        CreatedAt = createdAt;
        TrackCardDefault();
    }

    public Guid MessageId { get; }
    public MemberViewModel? Author { get; }
    public string FallbackTitle { get; }
    public DateTimeOffset CreatedAt { get; }
    public string AuthorName => Author?.Name ?? "好友";
    public string TimeText => CreatedAt.ToLocalTime().ToString("HH:mm");
    public abstract bool IsLoaded { get; }
    public abstract bool IsPending { get; }
    public bool CanDecide => false;
    protected override bool CardExpandedByDefault => !IsLoaded;
    public override bool CanReply => false;
}

/// <summary>
/// A historical proposal, retained for reading without decision operations.
/// </summary>
public sealed class ProposalCardViewModel : DecisionCardViewModel
{
    private readonly Func<Guid, MemberViewModel?> findMember;
    private ProposalView? view;

    public ProposalCardViewModel(
        Guid proposalId,
        Guid messageId,
        MemberViewModel? proposer,
        string fallbackTitle,
        DateTimeOffset createdAt,
        Func<Guid, MemberViewModel?> findMember,
        Func<bool>? requiresExecutionApproval = null,
        Func<ProposalCardViewModel, DecideProposalCommand, Task>? decide = null)
        : base(messageId, proposer, fallbackTitle, createdAt)
    {
        ProposalId = proposalId;
        this.findMember = findMember;
    }

    public Guid ProposalId { get; }

    public override bool IsLoaded => view is not null;

    public override bool IsPending => false;

    public bool IsConfirmed => view?.State == ProposalStates.Confirmed;

    public bool IsClosed => view?.State is ProposalStates.Declined or ProposalStates.Withdrawn;

    public int Version => view?.Version ?? 0;

    public string Title => view?.Title ?? FallbackTitle;

    public string? Description => view?.Description;

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public IReadOnlyList<string> Acceptance => view?.Acceptance ?? [];

    public bool HasAcceptance => Acceptance.Count > 0;

    public Guid? TaskId => view?.TaskId;

    public string ExecutorName => view?.SuggestedExecutorAgentId is { } id
        ? findMember(id)?.Name ?? view.SuggestedExecutorName ?? "已离开的好友"
        : string.Empty;

    /// <summary>Who would do it, said as this proposal's fact rather than a standing role.</summary>
    public string ExecutorText => view?.SuggestedExecutorAgentId switch
    {
        null when view is null => string.Empty,
        null => "未指定由谁来做",
        { } id when id == view.ProposerAgentId => $"{AuthorName} 自己来做",
        _ => $"建议交给 {ExecutorName} 来做"
    };

    public string RevisionText => view is { Revision: > 1 } ? $"第 {view.Revision} 版" : "初版";

    public string StatusGlyph => view?.State switch
    {
        ProposalStates.Pending => "",
        ProposalStates.Confirmed => "",
        ProposalStates.Declined or ProposalStates.Withdrawn => "",
        _ => ""
    };

    /// <summary>What is true now, in words.</summary>
    public string StatusText => view switch
    {
        null => "正在读取…",
        { State: ProposalStates.Pending } => $"历史提案 · {RevisionText}（旧功能，已停用）",
        { State: ProposalStates.Confirmed, ExecutionApprovalId: not null } => $"你当时已同意（{RevisionText}），并允许 {ExecutorName} 开始执行{DecisionNoteText}",
        { State: ProposalStates.Confirmed } => $"你当时已同意（{RevisionText}）{DecisionNoteText}",
        { State: ProposalStates.Declined } => $"你没有同意{DecisionNoteText}",
        { State: ProposalStates.Withdrawn } => view.DecisionNote is { Length: > 0 } reason ? $"{AuthorName} 撤回了提案：{reason}" : $"{AuthorName} 撤回了提案",
        _ => "已关闭"
    };

    public override string AccessibleText => $"{AuthorName} 的历史提案（旧功能），{TimeText}：{Title}。{ExecutorText}。{StatusText}";

    private string DecisionNoteText => view?.DecisionNote is { Length: > 0 } note ? $"：“{note}”" : string.Empty;

    /// <summary>Applies the service's latest view; an older read never replaces a newer one.</summary>
    public void Apply(ProposalView latest)
    {
        if (view is { } current && current.Version > latest.Version)
        {
            return;
        }

        view = latest;

        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>The group's policy or a member's name changed; recompute what depends on them.</summary>
    public void RefreshContext()
    {
        OnPropertyChanged(nameof(ExecutorText));
        OnPropertyChanged(nameof(ExecutorName));
    }
}

/// <summary>Legacy: a friend asking to start a task in a group that wanted the user's go-ahead first (read-only history).</summary>
public sealed class ExecutionApprovalCardViewModel : DecisionCardViewModel
{
    private ExecutionApprovalView? view;

    public ExecutionApprovalCardViewModel(
        Guid approvalId,
        Guid messageId,
        MemberViewModel? requester,
        string fallbackTitle,
        DateTimeOffset createdAt,
        Func<ExecutionApprovalCardViewModel, DecideExecutionCommand, Task>? decide = null)
        : base(messageId, requester, fallbackTitle, createdAt)
    {
        ApprovalId = approvalId;
    }

    public Guid ApprovalId { get; }

    public override bool IsLoaded => view is not null;

    public override bool IsPending => false;

    public bool IsApproved => view?.State == ExecutionApprovalStates.Approved;

    public bool IsClosed => view?.State is ExecutionApprovalStates.Rejected or ExecutionApprovalStates.Withdrawn or ExecutionApprovalStates.Closed;

    public string TaskTitle => view?.TaskTitle ?? FallbackTitle;

    public string? RequestNote => view?.Note;

    public bool HasRequestNote => !string.IsNullOrWhiteSpace(RequestNote);

    public string ExecutorName => view?.ExecutorName ?? AuthorName;

    public string StatusGlyph => view?.State switch
    {
        ExecutionApprovalStates.Pending => "",
        ExecutionApprovalStates.Approved => "",
        _ => ""
    };

    public string StatusText => view switch
    {
        null => "正在读取…",
        { State: ExecutionApprovalStates.Pending } => "历史执行申请（旧功能，已停用）",
        { State: ExecutionApprovalStates.Approved } => $"当时已批准 {ExecutorName} 开始执行{DecisionNoteText}",
        { State: ExecutionApprovalStates.Rejected } => $"你没有批准{DecisionNoteText}",
        { State: ExecutionApprovalStates.Withdrawn } => $"{ExecutorName} 撤回了申请{DecisionNoteText}",
        { State: ExecutionApprovalStates.Closed } => "任务已经结束，不再需要批准",
        _ => "已关闭"
    };

    public override string AccessibleText => $"{ExecutorName} 的历史执行申请（旧功能），{TimeText}：{TaskTitle}。{StatusText}";

    private string DecisionNoteText => view?.DecisionNote is { Length: > 0 } note ? $"：“{note}”" : string.Empty;

    public void Apply(ExecutionApprovalView latest)
    {
        if (view is { } current && current.Version > latest.Version)
        {
            return;
        }

        view = latest;
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

}
