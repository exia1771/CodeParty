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
    private int previewCount;
    private bool includesUser;

    public FlatThreadBarViewModel(MessageItemViewModel root)
    {
        Root = root;
        ObserveLanguage<FlatThreadBarViewModel>(static self => self.OnPropertyChanged(string.Empty));
    }

    public MessageItemViewModel Root { get; }
    public ObservableCollection<MemberViewModel> Participants => participants;
    public bool IncludesUser => includesUser;
    public int PreviewCount => previewCount;
    public bool IsExpanded => Root.IsThreadExpanded;
    public bool IsLoading => Root.InlineThread?.IsLoading == true;
    public string? Error => Root.InlineThread?.Error;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public string CountText
    {
        get
        {
            if (Root.ReplyCount is > 0 and var total)
                return Loc.F("Chat.0318", total);
            var loaded = Root.InlineThread?.Replies.OfType<MessageItemViewModel>().Count() ?? 0;
            if (loaded > 0)
                return Loc.F("Chat.Thread.RepliesPartial", loaded);
            if (Root.NewReplyCount > 0)
                return Loc.F("Chat.Thread.RepliesNewPartial", Root.NewReplyCount);
            return Root.ThreadSummary ?? Loc.T("Chat.0063");
        }
    }

    public string? PreviewSuffixText
    {
        get
        {
            if (IsExpanded || previewCount <= 0) return null;
            if (Root.ReplyCount is > 0 and var total && previewCount < total)
                return Loc.F("Chat.Thread.RepliesShowingRecent", total, previewCount);
            return null;
        }
    }

    public bool HasPreviewSummary => PreviewSuffixText is not null;

    public string ToggleLabel => IsExpanded
        ? Loc.T("Chat.Thread.Collapse")
        : Loc.T("Chat.Thread.ExpandAll");

    public override string AccessibleText =>
        $"{(PreviewSuffixText ?? CountText)}，{ToggleLabel}";

    internal void Refresh(int shownPreviewCount)
    {
        previewCount = shownPreviewCount;
        var seen = new HashSet<Guid>();
        var nextMembers = new List<MemberViewModel>(3);
        var sawUser = false;

        if (Root.InlineThread is { } thread)
        {
            foreach (var reply in thread.Replies.OfType<MessageItemViewModel>())
            {
                if (reply.Author is null)
                {
                    sawUser = true;
                    continue;
                }
                var key = reply.Author.AgentId ?? reply.Author.MembershipId ?? Guid.Empty;
                if (key != Guid.Empty && !seen.Add(key)) continue;
                if (key == Guid.Empty && nextMembers.Any(m => ReferenceEquals(m, reply.Author))) continue;
                nextMembers.Add(reply.Author);
                if (nextMembers.Count >= 3) break;
            }
        }

        var changed = includesUser != sawUser
            || participants.Count != nextMembers.Count
            || participants.Where((m, i) => !ReferenceEquals(m, nextMembers[i])).Any();
        if (changed)
        {
            includesUser = sawUser;
            participants.Clear();
            foreach (var member in nextMembers) participants.Add(member);
        }

        OnPropertyChanged(string.Empty);
    }
}
