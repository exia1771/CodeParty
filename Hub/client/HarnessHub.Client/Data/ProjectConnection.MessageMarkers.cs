using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

public sealed partial class ProjectConnection
{
    private long? messageMarkersUnavailableGeneration;

    private async Task<IReadOnlyList<MessageMarkerView>> ReadMessageMarkersAsync(
        IReadOnlyList<Guid> roots, CancellationToken cancellationToken)
    {
        var generation = gateway.Generation;
        if (messageMarkersUnavailableGeneration == generation) return [];
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        var token = source.Token;
        var branch = ShownBranchId;
        var version = activationVersion;
        var marks = new List<MessageMarkerView>();
        long? after = null;
        do
        {
            MessageMarkerPage page;
            try
            {
                page = await gateway.QueryAsync(
                    (queries, ct) => queries.GetMessageMarkersAsync(projectId, branch, roots, after, ct), token);
            }
            catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.UnsupportedCapability)
            {
                messageMarkersUnavailableGeneration = generation;
                return [];
            }
            VerifyNavigation(version, token);
            if (branch != ShownBranchId || page.NextSequence is { } next && next <= (after ?? 0))
                throw new OperationCanceledException(token);
            marks.AddRange(page.Items);
            after = page.NextSequence;
        } while (after is not null);
        return marks;
    }
}
