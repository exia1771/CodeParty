using HarnessHub.Application.Localization;
using HarnessHub.Contracts.Errors;

namespace HarnessHub.Application.Errors;

/// <summary>
/// Business failure carrying a stable code; transports map it to HTTP / MCP shapes. The shared base
/// type lets the desktop client read the code without referencing this assembly.
/// </summary>
public sealed class BusinessException : HarnessHubBusinessException
{
    public BusinessException(
        string code,
        string message,
        IReadOnlyDictionary<string, object?>? details = null,
        bool? retryable = null,
        Exception? innerException = null)
        : base(code, ServerText.LocalizeError(message), details, retryable, innerException)
    {
    }
}

public static class Fail
{
    public static BusinessException NotFound(string entity) =>
        new(BusinessErrorCodes.NotFound, ServerText.NotFound(entity));

    public static BusinessException Forbidden(string message) =>
        new(BusinessErrorCodes.Forbidden, message);

    public static BusinessException Validation(string message, string? field = null) =>
        new(
            BusinessErrorCodes.ValidationError,
            message,
            field is null ? null : new Dictionary<string, object?> { ["field"] = field });

    public static BusinessException InvalidTransition(string message) =>
        new(BusinessErrorCodes.InvalidTransition, message);

    public static BusinessException VersionConflict(int expected, int actual, string state) =>
        new(
            BusinessErrorCodes.VersionConflict,
            "The object changed since the caller read it.",
            new Dictionary<string, object?>
            {
                ["expected_version"] = expected,
                ["latest_version"] = actual,
                ["state"] = state
            });

    public static BusinessException IdempotencyConflict() =>
        new(BusinessErrorCodes.IdempotencyConflict, "The idempotency key was already used with a different request.");

    public static BusinessException TaskNotClaimable(string reason) =>
        new(BusinessErrorCodes.TaskNotClaimable, reason);

    public static BusinessException ProposalRequired() =>
        new(
            BusinessErrorCodes.ProposalRequired,
            "A new root task must come from a confirmed proposal; tasks.create only creates a child task under an existing task.");
}
