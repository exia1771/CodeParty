namespace HarnessHub.Contracts.Errors;

/// <summary>
/// Business failure raised by the in-process services. Desktop callers catch this type and read
/// <see cref="Code"/> (see <see cref="BusinessErrorCodes"/>) instead of parsing messages; HTTP / MCP
/// map the same values to <c>CommandErrorBody</c>.
/// </summary>
public class HarnessHubBusinessException : Exception
{
    public HarnessHubBusinessException(
        string code,
        string message,
        IReadOnlyDictionary<string, object?>? details = null,
        bool? retryable = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Details = details;
        Retryable = retryable ?? BusinessErrorStatus.IsRetryable(code);
    }

    public string Code { get; }

    public IReadOnlyDictionary<string, object?>? Details { get; }

    public bool Retryable { get; }
}
