using System.Globalization;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Interactions;

namespace HarnessHub.Application.Commands;

/// <summary>
/// Which connector writes count as public outputs of an action, and the object each one wrote
/// (docs/contracts/acp-participation.md §8.2). Bookkeeping such as inbox acks, receipts,
/// deliveries, receiver reports, telemetry and run reports is deliberately absent.
/// </summary>
internal static class ActionOutputs
{
    private static readonly IReadOnlySet<string> Withdrawals = new HashSet<string>(StringComparer.Ordinal)
    {
        CommandOperations.InteractionsWithdraw,
        CommandOperations.ProposalsWithdraw,
        CommandOperations.ExecutionsWithdraw
    };

    public static (string Kind, Guid Id)? Describe(string operation, object? data) => (operation, data) switch
    {
        (CommandOperations.MessagesSend, SendMessageResult result) => ("message", result.MessageId),
        (CommandOperations.TasksCreate or CommandOperations.TasksDelegate, CreateTaskResult result) => ("task", result.TaskId),
        (CommandOperations.TasksClaim, ClaimTaskResult result) => ("task", result.TaskId),
        (CommandOperations.TasksComplete or CommandOperations.TasksCancel or CommandOperations.TasksRetry, TaskStateResult result) =>
            ("task", result.TaskId),
        (CommandOperations.TasksWait or CommandOperations.TasksAnswer, TaskWaitResult result) => ("task_wait", result.WaitId),
        (CommandOperations.HandoffsPropose or CommandOperations.HandoffsResolve, HandoffResult result) => ("handoff", result.HandoffId),
        (CommandOperations.ArtifactsSubmit or CommandOperations.TasksAdoptResult, ArtifactResult result) => ("artifact", result.ArtifactId),
        (CommandOperations.ReviewsRequest or CommandOperations.ReviewsSubmit, ReviewResult result) => ("review", result.ReviewId),
        (CommandOperations.InteractionsCreate or CommandOperations.InteractionsWithdraw, InteractionView result) =>
            ("interaction", result.InteractionId),
        (CommandOperations.ProposalsCreate or CommandOperations.ProposalsRevise or CommandOperations.ProposalsWithdraw, ProposalView result) =>
            ("proposal", result.ProposalId),
        (CommandOperations.ExecutionsRequest or CommandOperations.ExecutionsWithdraw, ExecutionApprovalView result) =>
            ("execution_approval", result.ApprovalId),
        _ => null
    };

    public static bool CountsAsReply(string operation) => !Withdrawals.Contains(operation);

    /// <summary>Largest n of "act:{action_id}:{n}".</summary>
    public const int MaxOutputIndex = 50;

    /// <summary>Numeric n of the canonical "act:{action_id}:{n}" (1–50, no leading zeros); anything else is not an output key.</summary>
    public static int? OutputIndex(string key, string prefix)
    {
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var suffix = key[prefix.Length..];
        return int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
               n is >= 1 and <= MaxOutputIndex &&
               string.Equals(n.ToString(CultureInfo.InvariantCulture), suffix, StringComparison.Ordinal)
            ? n
            : null;
    }
}
