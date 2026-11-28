using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

internal static class ModelSpeedPresentation
{
    private static readonly IReadOnlyList<string> FastModes = [ModelServiceTiers.Standard, ModelServiceTiers.Fast];
    private static readonly IReadOnlyList<string> UltrafastModes = [ModelServiceTiers.Standard, ModelServiceTiers.Ultrafast];
    private static readonly IReadOnlyList<string> AllModes = [ModelServiceTiers.Standard, ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast];

    internal static IReadOnlyList<string> AvailableModes(ReceiverModelOption? model) => model?.ServiceTiers is { } advertised
        ? (advertised.Contains(ModelServiceTiers.Fast), advertised.Contains(ModelServiceTiers.Ultrafast)) switch
        {
            (true, true) => AllModes,
            (true, false) => FastModes,
            (false, true) => UltrafastModes,
            _ => []
        }
        : [];

    internal static string Name(string? mode) => mode switch
    {
        ModelServiceTiers.Standard => "Standard",
        ModelServiceTiers.Fast => "Fast",
        ModelServiceTiers.Ultrafast => "Ultrafast",
        _ => Loc.T("Chat.0414")
    };

    internal static string Icon(string? mode) => mode switch
    {
        ModelServiceTiers.Fast => "LightningFast",
        ModelServiceTiers.Ultrafast => "LightningUltrafast",
        _ => "Lightning"
    };

    internal static string Describe(ReceiverModelOption model, string? billing, string mode)
    {
        var speed = mode switch
        {
            ModelServiceTiers.Fast => "Faster responses",
            ModelServiceTiers.Ultrafast => "Fastest available responses",
            _ => "Default speed"
        };
        if (billing == "api") return speed + Loc.T("Chat.0415");
        if (billing != "chatgpt") return speed + Loc.T("Chat.0416");

        // The speed guide publishes token generation multipliers for specific models only.
        // Usage is relative to Standard for the same model.
        speed = (mode, model.ModelId) switch
        {
            (ModelServiceTiers.Fast, "gpt-6.2-astra" or "gpt-5.6") => "≈1.5x speed",
            (ModelServiceTiers.Ultrafast, "gpt-6.2-astra" or "gpt-6.2-sol") => "Up to 4.5x speed",
            (ModelServiceTiers.Ultrafast, "gpt-6-astra") => "Up to 8x speed",
            _ => speed
        };
        var usage = (mode, model.ModelId) switch
        {
            (ModelServiceTiers.Standard, _) => "1x usage",
            (ModelServiceTiers.Fast, "gpt-6.2-astra" or "gpt-6.2-sol") => "2x usage",
            (ModelServiceTiers.Fast, "gpt-6.1-sol" or "gpt-6.1-terra" or "gpt-6-astra" or "gpt-6-sol" or "gpt-6-luna")
                => Loc.T("Chat.0417"),
            (ModelServiceTiers.Ultrafast, "gpt-6.2-astra" or "gpt-6.2-sol")
                => Loc.T("Chat.0418"),
            (ModelServiceTiers.Ultrafast, "gpt-6-astra" or "gpt-6.1-sol") => Loc.T("Chat.0419"),
            _ => "more usage"
        };
        return $"{speed}, {usage}";
    }
}
