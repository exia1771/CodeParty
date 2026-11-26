using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

/// <summary>
/// Historical proposal and execution-approval cards (docs/contracts/free-collaboration.md). Like interaction
/// cards they sit in the timeline under their own message, are re-read on their events, and show
/// only what the service returns.
/// </summary>
public sealed partial class ProjectConnection
{
    private readonly Dictionary<Guid, ProposalCardViewModel> proposalCards = [];
    private readonly Dictionary<Guid, ExecutionApprovalCardViewModel> approvalCards = [];

    private ChatItemViewModel? DecisionCardFor(MessageView message)
    {
        var author = message.AuthorAgentId is { } agentId ? FindMember(agentId) : null;
        var title = message.Body.Split('\n')[0];
        if (message.Kind == "proposal" && message.ProposalId is { } proposalId)
        {
            if (!proposalCards.TryGetValue(proposalId, out var card))
            {
                card = new ProposalCardViewModel(
                    proposalId,
                    message.MessageId,
                    author,
                    title,
                    message.CreatedAt,
                    FindMember);
                proposalCards[proposalId] = card;
            }

            return card;
        }

        if (message.Kind == "execution_approval" && message.ExecutionApprovalId is { } approvalId)
        {
            if (!approvalCards.TryGetValue(approvalId, out var card))
            {
                card = new ExecutionApprovalCardViewModel(
                    approvalId,
                    message.MessageId,
                    author,
                    title,
                    message.CreatedAt);
                approvalCards[approvalId] = card;
            }

            return card;
        }

        return null;
    }

    private void LoadUnloadedDecisionCards() =>
        ReloadDecisionCards(
            proposalCards.Values.Where(card => !card.IsLoaded).Select(card => card.ProposalId),
            approvalCards.Values.Where(card => !card.IsLoaded).Select(card => card.ApprovalId));

    /// <summary>Back from the background: events were skipped, so re-read every card that can still change.</summary>
    private void ReloadOpenDecisionCards() =>
        ReloadDecisionCards(
            proposalCards.Values.Where(card => !card.IsLoaded || card.IsPending).Select(card => card.ProposalId),
            approvalCards.Values.Where(card => !card.IsLoaded || card.IsPending).Select(card => card.ApprovalId));

    private void ReloadDecisionCards(IEnumerable<Guid> proposalIds, IEnumerable<Guid> approvalIds)
    {
        var proposals = proposalIds.Where(proposalCards.ContainsKey).ToList();
        var approvals = approvalIds.Where(approvalCards.ContainsKey).ToList();
        if (proposals.Count > 0)
        {
            _ = LoadProposalsAsync(proposals);
        }

        if (approvals.Count > 0)
        {
            _ = LoadApprovalsAsync(approvals);
        }
    }

    /// <summary>Reads cards one by one off the UI thread; a card that fails to load keeps its message title.</summary>
    private async Task LoadProposalsAsync(IReadOnlyCollection<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (suspended || inBackground || Lifetime.IsCancellationRequested) return;
            try
            {
                var view = await gateway.QueryAsync((queries, token) => queries.GetProposalAsync(projectId, id, token), Lifetime);
                if (!Lifetime.IsCancellationRequested && proposalCards.TryGetValue(id, out var card))
                {
                    card.Apply(view);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                reportStatus(UiError.From(exception));
            }
        }
    }

    private async Task LoadApprovalsAsync(IReadOnlyCollection<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (suspended || inBackground || Lifetime.IsCancellationRequested) return;
            try
            {
                var view = await gateway.QueryAsync((queries, token) => queries.GetExecutionApprovalAsync(projectId, id, token), Lifetime);
                if (!Lifetime.IsCancellationRequested && approvalCards.TryGetValue(id, out var card))
                {
                    card.Apply(view);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                reportStatus(UiError.From(exception));
            }
        }
    }

    /// <summary>The local user's decision; on a conflict the card is re-read and the user decides again.</summary>
}
