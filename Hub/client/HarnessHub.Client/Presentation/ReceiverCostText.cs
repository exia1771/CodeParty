using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Presentation;

/// <summary>Displays receiver-computed amounts without rounding, conversion or narrower numeric parsing.</summary>
public static class ReceiverCostText
{
    public static string Estimate(ReceiverCostEstimate? estimate)
    {
        if (estimate is not { Quality: "estimated", Amounts.Count: > 0 }) return "0（未知）";
        var amounts = estimate.Amounts.Select(amount => CostValue(amount.Currency, amount.Amount));
        return $"估算 {string.Join(" · ", amounts)}" + (estimate.Completeness == "partial" ? "（部分）" : string.Empty);
    }

    public static string CostValue(string currency, string amount) => $"{currency} {TrimAmount(amount)}";

    public static string TrimAmount(string amount)
    {
        if (string.IsNullOrWhiteSpace(amount)) return "0";
        var trimmed = amount.Contains('.') ? amount.TrimEnd('0').TrimEnd('.') : amount;
        return string.IsNullOrEmpty(trimmed) || trimmed == "-" ? "0" : trimmed;
    }
}
