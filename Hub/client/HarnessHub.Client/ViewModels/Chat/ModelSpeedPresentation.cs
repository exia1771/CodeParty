using HarnessHub.Contracts.Receivers;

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
        _ => "接收端默认"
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
        if (billing == "api") return speed + "\nAPI 费率按模型和档位计算。";
        if (billing != "chatgpt") return speed + "\n接收端未报告计费类型。";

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
                => "2.5x usage\n积分及按量计费 2x。",
            (ModelServiceTiers.Ultrafast, "gpt-6.2-astra" or "gpt-6.2-sol")
                => "6x usage\n符合条件的积分及按量计费在太平洋时间 2027-02-28 结束前为 3x，自 2027-03-01 起为 6x。",
            (ModelServiceTiers.Ultrafast, "gpt-6-astra" or "gpt-6.1-sol") => "8x usage\n积分及按量计费 6x。",
            _ => "more usage"
        };
        return $"{speed}, {usage}";
    }
}
