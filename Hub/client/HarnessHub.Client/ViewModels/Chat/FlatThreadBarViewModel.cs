using System.Collections.ObjectModel;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Compact flat-thread summary bar shown beneath a root message in Phase 1 chat mode.
/// Displays overlapping participant avatars, truthful exact/partial reply count, and an expand/collapse trigger.
/// </summary>
public sealed class FlatThreadBarViewModel : ChatItemViewModel
{
    private readonly ObservableCollection<MemberViewModel> participants = [];
    private int loadedCount;
    private int? totalCount;
    internal bool LocallyExpanded { get; set; }
    private bool includesUser;
    private (int Loaded, int? Total, int New, bool Expanded, bool Loading, string? Error) lastState;

    public FlatThreadBarViewModel(MessageItemViewModel root)
    {
        Root = root;
        ObserveLanguage<FlatThreadBarViewModel>(static self => self.OnPropertyChanged(string.Empty));
    }

    public MessageItemViewModel Root { get; }
    public ObservableCollection<MemberViewModel> Participants => participants;
    public bool IncludesUser => includesUser;
    public int PreviewCount => ChatStreamProjection.DefaultCollapsedPreviewCount;
    public bool HasSideQuestions { get; private set; }
    public bool HasReplies { get; private set; }
    public string ReplyLabel => PreviewSuffixText ?? CountText;
    public bool HasPreviewSummary => PreviewSuffixText is not null;
    public string? PreviewSuffixText => !IsExpanded && PreviewCount > 0 && totalCount is { } total && PreviewCount < total
        ? Loc.F("Chat.Thread.RepliesShowingRecent", total, PreviewCount) : null;
    public bool IsExpanded => Root.InlineThread is null ? LocallyExpanded : Root.IsThreadExpanded;
    public bool IsLoading => Root.InlineThread?.IsLoading == true;
    public string? Error => Root.InlineThread?.Error;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public string CountText
    {
        get
        {
            if (totalCount is > 0 and var total)
                return Loc.F("Chat.0318", total);
            if (loadedCount > 0)
                return Loc.F("Chat.Thread.RepliesPartial", loadedCount);
            if (Root.NewReplyCount > 0)
                return Loc.F("Chat.Thread.RepliesNewPartial", Root.NewReplyCount);
            return Root.ThreadSummary ?? Loc.T("Chat.0063");
        }
    }

    public string ToggleLabel => IsExpanded
        ? Loc.T("Chat.Thread.Collapse")
        : Loc.T("Chat.Thread.ExpandAll");

    public override string AccessibleText =>
        HasReplies ? $"{ReplyLabel}，{ToggleLabel}" : Loc.T("Chat.SideQuestion");

    internal void Refresh(IReadOnlyList<MessageItemViewModel> replies, int movedOut, bool hasReplies, bool hasSideQuestions)
    {
        loadedCount = replies.Count;
        var native = Root.InlineThread?.Replies.OfType<MessageItemViewModel>().Count() ?? 0;
        var extra = replies.Count - (native - movedOut);
        totalCount = Root.ReplyCount is { } total ? Math.Max(loadedCount, total - movedOut + extra)
            : Root.HasThread || native > 0 ? null : loadedCount;
        var seen = new HashSet<Guid>();
        var nextMembers = new List<MemberViewModel>(3);
        var sawUser = replies.Any(reply => reply.IsMine);
        foreach (var reply in replies)
        {
            if (reply.Author is not { } author) continue;
            var key = author.AgentId ?? author.MembershipId ?? Guid.Empty;
            if (key != Guid.Empty && !seen.Add(key)) continue;
            if (key == Guid.Empty && nextMembers.Contains(author)) continue;
            nextMembers.Add(author);
            if (nextMembers.Count == 3) break;
        }

        var actionsChanged = hasReplies != HasReplies || hasSideQuestions != HasSideQuestions;
        HasReplies = hasReplies;
        HasSideQuestions = hasSideQuestions;
        var changed = includesUser != sawUser
            || participants.Count != nextMembers.Count
            || participants.Where((m, i) => !ReferenceEquals(m, nextMembers[i])).Any();
        if (changed)
        {
            includesUser = sawUser;
            participants.Clear();
            foreach (var member in nextMembers) participants.Add(member);
        }

        var state = (loadedCount, totalCount, Root.NewReplyCount, IsExpanded, IsLoading, Error);
        if (!changed && !actionsChanged && state == lastState) return;
        lastState = state;
        OnPropertyChanged(string.Empty);
    }
}
