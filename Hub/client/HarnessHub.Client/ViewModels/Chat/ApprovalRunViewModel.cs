using System.Collections.ObjectModel;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>A presentation group; the original cards retain their identities, state and commands.</summary>
public sealed class ApprovalRunViewModel : ChatItemViewModel
{
    public ObservableCollection<InteractionCardViewModel> Cards { get; } = [];
    public IEnumerable<InteractionCardViewModel> VisibleCards => IsCardExpanded ? Cards : [];
    protected override bool CardExpandedByDefault => false;
    public string Title => Loc.F("Chat.0104", string.Join("、", Cards.Select(card => card.RequesterName).Distinct()), Cards.Count);
    public string TimeText => Cards.Count == 0 ? string.Empty : $"{Cards[0].TimeText}–{Cards[^1].TimeText}";
    public IEnumerable<MemberViewModel> Participants => Cards.Select(card => card.Requester).OfType<MemberViewModel>()
        .DistinctBy(member => member.AgentId?.ToString() ?? member.Name).Take(3);
    public string Summary => Loc.F("Chat.0105", Cards.Count(card => card.IsApproved), Cards.Count(card => card.IsRejected), Cards.Count(card => card.IsClosed));

    /// <summary>Real pending count for the list filter; zero once every card is settled.</summary>
    public int PendingCount => Cards.Count(card => card.IsPending);

    public bool IsPending => PendingCount > 0;

    public string PendingBadgeText => Loc.F("Chat.List.PendingCount", PendingCount);
    public override string AccessibleText => Loc.F("Chat.0106", Title, TimeText, Summary, CardToggleText);

    public ApprovalRunViewModel()
    {
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IsCardExpanded)) OnPropertyChanged(nameof(VisibleCards));
        };
    }

    internal void Reset(IReadOnlyList<InteractionCardViewModel> cards)
    {
        if (!Cards.SequenceEqual(cards))
        {
            for (var index = 0; index < cards.Count; index++)
            {
                if (index < Cards.Count && ReferenceEquals(Cards[index], cards[index])) continue;
                var existing = Cards.IndexOf(cards[index]);
                if (existing >= index) Cards.Move(existing, index);
                else Cards.Insert(index, cards[index]);
            }
            while (Cards.Count > cards.Count) Cards.RemoveAt(Cards.Count - 1);
        }
        OnPropertyChanged(string.Empty);
    }

    public void Expand()
    {
        if (!IsCardExpanded) ToggleCard();
    }
}
