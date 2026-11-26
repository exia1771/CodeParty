using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;

namespace HarnessHub.Transports;

/// <summary>Legacy delegation data remains readable; external clients cannot resume the retired workflow.</summary>
internal static class DelegationRetirement
{
    internal static void RequireSupportedOperation(string operation)
    {
        if (operation.StartsWith("tasks.", StringComparison.Ordinal) ||
            operation.StartsWith("proposals.", StringComparison.Ordinal) ||
            operation.StartsWith("executions.", StringComparison.Ordinal) ||
            operation.StartsWith("handoffs.", StringComparison.Ordinal) ||
            operation.StartsWith("artifacts.", StringComparison.Ordinal) ||
            operation.StartsWith("reviews.", StringComparison.Ordinal))
            throw Unsupported();
    }

    internal static void RequireSupportedInteraction(CreateInteractionCommand command)
    {
        if (command.Kind == InteractionKinds.TaskAcceptance)
            throw Unsupported();
    }

    private static BusinessException Unsupported() =>
        new(BusinessErrorCodes.UnsupportedCapability, "Delegation workflows are no longer supported.");
}
