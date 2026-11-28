using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Client.Localization;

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
    public string AuthorName => Author?.Name ?? Loc.T("Ui.0046");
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
        ? findMember(id)?.Name ?? view.SuggestedExecutorName ?? Loc.T("Ui.0045")
        : string.Empty;

    /// <summary>Who would do it, said as this proposal's fact rather than a standing role.</summary>
    public string ExecutorText => view?.SuggestedExecutorAgentId switch
    {
        null when view is null => string.Empty,
        null => Loc.T("Decision.0001"),
        { } id when id == view.ProposerAgentId => Loc.F("Decision.0002", AuthorName),
        _ => Loc.F("Decision.0003", ExecutorName)
    };

    public string RevisionText => view is { Revision: > 1 } ? Loc.F("Decision.0004", view.Revision) : Loc.T("Decision.0005");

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
        null => Loc.T("Common.Loading"),
        { State: ProposalStates.Pending } => Loc.F("Decision.0006", RevisionText),
        { State: ProposalStates.Confirmed, ExecutionApprovalId: not null } => Loc.F("Decision.0007", RevisionText, ExecutorName, DecisionNoteText),
        { State: ProposalStates.Confirmed } => Loc.F("Decision.0008", RevisionText, DecisionNoteText),
        { State: ProposalStates.Declined } => Loc.F("Decision.0009", DecisionNoteText),
        { State: ProposalStates.Withdrawn } => view.DecisionNote is { Length: > 0 } reason ? Loc.F("Decision.0010", AuthorName, reason) : Loc.F("Decision.0011", AuthorName),
        _ => Loc.T("Decision.0012")
    };

    public override string AccessibleText => Loc.F("Decision.0013", AuthorName, TimeText, Title, ExecutorText, StatusText);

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
        null => Loc.T("Common.Loading"),
        { State: ExecutionApprovalStates.Pending } => Loc.T("Decision.0014"),
        { State: ExecutionApprovalStates.Approved } => Loc.F("Decision.0015", ExecutorName, DecisionNoteText),
        { State: ExecutionApprovalStates.Rejected } => Loc.F("Decision.0016", DecisionNoteText),
        { State: ExecutionApprovalStates.Withdrawn } => Loc.F("Decision.0017", ExecutorName, DecisionNoteText),
        { State: ExecutionApprovalStates.Closed } => Loc.T("Decision.0018"),
        _ => Loc.T("Decision.0012")
    };

    public override string AccessibleText => Loc.F("Decision.0019", ExecutorName, TimeText, TaskTitle, StatusText);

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
