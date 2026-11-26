namespace HarnessHub.Client.Presentation;

/// <summary>
/// How a model reads everywhere in the UI (receiver-model-settings.md §Provider): "provider · model" when the harness
/// reported a provider, the model alone otherwise. Nothing is shown for a missing provider.
/// </summary>
public static class ModelLabel
{
    public static string Of(string? provider, string model) =>
        string.IsNullOrWhiteSpace(provider) ? model : $"{provider} · {model}";
}
