using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Presentation;

internal static class ModelSelection
{
    // Both receivers and route overrides distinguish no effort (null) from the provider default ("").
    public static bool Allowed(ReceiverModelOption model, string? effort) =>
        model.ReasoningEfforts.Count == 0 ? effort is null
            : effort is not null && model.ReasoningEfforts.Contains(effort, StringComparer.Ordinal);
}
