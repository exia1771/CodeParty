using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Presentation;

/// <summary>Displays receiver-computed amounts without rounding, conversion or narrower numeric parsing.</summary>
public static class ReceiverCostText
{
    public static bool HasEstimate(ReceiverCostEstimate? estimate) =>
        estimate is { Quality: "estimated", Amounts.Count: > 0 };

    public static bool IsPartial(ReceiverCostEstimate? estimate) =>
        HasEstimate(estimate) && string.Equals(estimate!.Completeness, "partial", StringComparison.OrdinalIgnoreCase);

    public static string Estimate(ReceiverCostEstimate? estimate)
    {
        if (!HasEstimate(estimate)) return Loc.T("Member.0001");
        var amounts = estimate!.Amounts.Select(amount => CostValue(amount.Currency, amount.Amount));
        return Loc.F("Member.0002", string.Join(" · ", amounts)) + (estimate.Completeness == "partial" ? Loc.T("Member.0003") : string.Empty);
    }

    /// <summary>Compact display for avatar cards and hover strips; returns null when missing/unknown, never rounds or converts currencies.</summary>
    public static string? CompactEstimate(ReceiverCostEstimate? estimate)
    {
        if (!HasEstimate(estimate)) return null;
        return string.Join(" · ", estimate!.Amounts.Select(amount => CompactValue(amount.Currency, amount.Amount)));
    }

    public static string CompactValue(string currency, string amount) =>
        string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase)
            ? "$" + TrimAmount(amount)
            : $"{currency} {TrimAmount(amount)}";

    public static string CostValue(string currency, string amount) => $"{currency} {TrimAmount(amount)}";

    public static string TrimAmount(string amount)
    {
        if (string.IsNullOrWhiteSpace(amount)) return "0";
        var trimmed = amount.Contains('.') ? amount.TrimEnd('0').TrimEnd('.') : amount;
        return string.IsNullOrEmpty(trimmed) || trimmed == "-" ? "0" : trimmed;
    }
}
