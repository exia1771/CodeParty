namespace HarnessHub.Client.Presentation;

/// <summary>
/// How a model reads everywhere in the UI (receiver-model-settings.md §Provider): "provider · model" when the harness
/// reported a provider, the model alone otherwise. Nothing is shown for a missing provider.
/// </summary>
public static class ModelLabel
{
    // Keep the original ID for submission, search and the secondary line of the picker.
    internal static string PickerTitle(string id)
    {
        var parts = id.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return id;
        var family = parts[0].ToLowerInvariant() switch
        {
            "gpt" => "GPT", "gemini" => "Gemini", "deepseek" => "DeepSeek",
            "minimax" => "MiniMax", "claude" => "Claude", "codex" => "Codex",
            _ => null
        };
        if (family is null) return id;
        parts[0] = family;
        for (var i = 1; i < parts.Length; i++)
            parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];
        return family == "GPT" && char.IsDigit(parts[1][0])
            ? "GPT-" + string.Join(' ', parts.Skip(1))
            : string.Join(' ', parts);
    }

    public static string Of(string? provider, string model) =>
        string.IsNullOrWhiteSpace(provider) ? model : $"{provider} · {model}";
}
