namespace HarnessHub.Application.Commands;

/// <summary>
/// Receiver operation names served by this build that the shared CommandOperations list does not
/// carry yet (docs/contracts/acp-participation.md §15.2).
/// </summary>
public static class ReceiverOperations
{
    /// <summary>HTTP generic command entry only; never MCP.</summary>
    public const string Thoughts = "receivers.thoughts";

    /// <summary>receivers.thoughts keys stay out of the act: output and rcv: report key spaces.</summary>
    public const string ThoughtsKeyPrefix = "thk:";
}
