using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Latest native turn and session totals are separate scopes and must never be added.</summary>
public sealed record ReceiverCostEstimates
{
    [JsonPropertyName("latest_turn")]
    public ReceiverCostEstimate? LatestTurn { get; init; }

    [JsonPropertyName("session")]
    public ReceiverCostEstimate? Session { get; init; }
}

/// <summary>Immutable configured-price estimate, not a provider bill or a task usage contribution.</summary>
public sealed record ReceiverCostEstimate
{
    [JsonPropertyName("amounts")]
    public required IReadOnlyList<ReceiverCostAmount> Amounts { get; init; }

    [JsonPropertyName("quality")]
    public required string Quality { get; init; }

    [JsonPropertyName("completeness")]
    public required string Completeness { get; init; }

    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }

    [JsonPropertyName("pricing_version")]
    public string? PricingVersion { get; init; }
}

public sealed record ReceiverCostAmount
{
    [JsonPropertyName("currency")]
    public required string Currency { get; init; }

    /// <summary>Non-negative decimal string: at most 18 integer and 12 fractional digits.</summary>
    [JsonPropertyName("amount")]
    public required string Amount { get; init; }
}
