using System.Text.RegularExpressions;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    private static readonly Regex ReceiverAmountFormat = new(@"\A(?:0|[1-9][0-9]{0,17})(?:\.[0-9]{1,12})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReceiverCurrencyFormat = new(@"\A[A-Z]{3}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReceiverPriceVersionFormat = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    private static void ValidateCostEstimates(ReceiverCostEstimates? costs)
    {
        if (costs is null) return;
        Require(costs.LatestTurn is not null || costs.Session is not null,
            "A cost estimate must include at least one scope.", "runtime.cost_estimates");
        ValidateCostEstimate("runtime.cost_estimates.latest_turn", costs.LatestTurn);
        ValidateCostEstimate("runtime.cost_estimates.session", costs.Session);
    }

    internal static void ValidateCostEstimate(string path, ReceiverCostEstimate? estimate)
    {
        if (estimate is null) return;
        Require(estimate.Source == "receiver.configured_prices", "Cost estimate source must be receiver.configured_prices.", path + ".source");
        Require(estimate.Amounts is not null && estimate.Amounts.Count <= 32,
            "Cost amounts must be an array of at most 32 currencies.", path + ".amounts");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var amount in estimate.Amounts!)
        {
            Require(amount is not null, "A cost amount must not be null.", path + ".amounts");
            Require(amount!.Currency is not null && ReceiverCurrencyFormat.IsMatch(amount.Currency),
                "Currency must have three uppercase ASCII letters.", path + ".amounts.currency");
            Require(seen.Add(amount.Currency!), "Cost currencies must be unique.", path + ".amounts.currency");
            // Validate as text rather than decimal: the wire range has up to 30 significant digits.
            Require(amount.Amount is not null && amount.Amount.Length <= 31 && ReceiverAmountFormat.IsMatch(amount.Amount),
                "Cost amount must be a non-negative decimal string with at most 18 integer and 12 fractional digits.", path + ".amounts.amount");
        }

        Require(estimate.Amounts.Count == 0
                ? estimate.Quality == "unknown" && estimate.Completeness == "unknown"
                : estimate.Quality == "estimated" && estimate.Completeness is "complete" or "partial",
            "Cost quality and completeness must agree with the available amounts.", path + ".quality");
        Require((estimate.ModelId is null) == (estimate.PricingVersion is null),
            "Model and price version must be provided together.", path + ".pricing_version");
        if (estimate.ModelId is { } model)
        {
            Require(!string.IsNullOrWhiteSpace(model) && model.Length <= 512 && !model.Any(char.IsControl),
                "Cost model ID must be non-empty, at most 512 characters and contain no control characters.", path + ".model_id");
            Require(ReceiverPriceVersionFormat.IsMatch(estimate.PricingVersion!),
                "Price version must be a SHA-256 lowercase hex string.", path + ".pricing_version");
        }
    }
}
