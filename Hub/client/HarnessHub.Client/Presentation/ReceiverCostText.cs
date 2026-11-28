using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Presentation;

/// <summary>Displays receiver-computed amounts without rounding, conversion or narrower numeric parsing.</summary>
public static class ReceiverCostText
{
    public static string Estimate(ReceiverCostEstimate? estimate)
    {
        if (estimate is not { Quality: "estimated", Amounts.Count: > 0 }) return Loc.T("Member.0001");
        var amounts = estimate.Amounts.Select(amount => CostValue(amount.Currency, amount.Amount));
        return Loc.F("Member.0002", string.Join(" · ", amounts)) + (estimate.Completeness == "partial" ? Loc.T("Member.0003") : string.Empty);
    }

    public static string CostValue(string currency, string amount) => $"{currency} {TrimAmount(amount)}";

    public static string TrimAmount(string amount)
    {
        if (string.IsNullOrWhiteSpace(amount)) return "0";
        var trimmed = amount.Contains('.') ? amount.TrimEnd('0').TrimEnd('.') : amount;
        return string.IsNullOrEmpty(trimmed) || trimmed == "-" ? "0" : trimmed;
    }
}
