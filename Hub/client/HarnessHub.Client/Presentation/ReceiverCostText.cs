using System.Globalization;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Presentation;

/// <summary>Formats receiver-computed amounts for the desktop client.</summary>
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

    /// <summary>Returns null when no estimate is available, keeping each reported currency separate.</summary>
    public static string? CompactEstimate(ReceiverCostEstimate? estimate, bool roundToCents = false)
    {
        if (!HasEstimate(estimate)) return null;
        return string.Join(" · ", estimate!.Amounts.Select(amount => CompactValue(amount.Currency, amount.Amount, roundToCents)));
    }

    public static string CompactValue(string currency, string amount, bool roundToCents = false)
    {
        var value = roundToCents ? RoundToCents(amount) : TrimAmount(amount);
        return string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase) ? "$" + value : $"{currency} {value}";
    }

    private static string RoundToCents(string amount)
    {
        // The third decimal digit determines cent rounding. Truncate before parsing to preserve all 18 allowed integer digits.
        var separator = amount.IndexOf('.');
        var length = separator < 0 ? amount.Length : Math.Min(amount.Length, separator + 4);
        return decimal.TryParse(amount.AsSpan(0, length), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture)
            : TrimAmount(amount);
    }

    public static string CostValue(string currency, string amount) => $"{currency} {TrimAmount(amount)}";

    public static string TrimAmount(string amount)
    {
        if (string.IsNullOrWhiteSpace(amount)) return "0";
        var trimmed = amount.Contains('.') ? amount.TrimEnd('0').TrimEnd('.') : amount;
        return string.IsNullOrEmpty(trimmed) || trimmed == "-" ? "0" : trimmed;
    }
}
