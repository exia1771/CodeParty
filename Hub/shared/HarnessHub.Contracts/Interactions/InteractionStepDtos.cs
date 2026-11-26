using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Interactions;

/// <summary>One question in the display order of a multi-step chat card.</summary>
public sealed record InteractionStep
{
    [JsonPropertyName("step_id")]
    public required string StepId { get; init; }

    /// <summary>text, single_choice, multi_choice, ordered_multi_choice, or confirm.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("body_format")]
    public string? BodyFormat { get; init; }

    [JsonPropertyName("options")]
    public IReadOnlyList<InteractionOption>? Options { get; init; }

    [JsonPropertyName("min_selections")]
    public int? MinSelections { get; init; }

    [JsonPropertyName("max_selections")]
    public int? MaxSelections { get; init; }

    [JsonPropertyName("allow_text")]
    public bool? AllowText { get; init; }

    [JsonPropertyName("required")]
    public bool Required { get; init; } = true;
}

public sealed record InteractionStepAnswer
{
    [JsonPropertyName("step_id")]
    public required string StepId { get; init; }

    /// <summary>Preserves the selection sequence for ordered_multi_choice.</summary>
    [JsonPropertyName("option_ids")]
    public IReadOnlyList<string>? OptionIds { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    /// <summary>confirm or decline for a confirmation step.</summary>
    [JsonPropertyName("decision")]
    public string? Decision { get; init; }
}
