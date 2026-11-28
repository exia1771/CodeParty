using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Xml.Linq;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Admin;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>Cached or freshly fetched European Central Bank reference exchange rate snapshot (EUR base).</summary>
public sealed record ExchangeRateSnapshot(
    DateOnly RateDate,
    string Source,
    IReadOnlyDictionary<string, decimal> RatesPerEur,
    DateTimeOffset FetchedAtUtc,
    bool FromCache = false)
{
    public bool TryGetRatePerEur(string currency, out decimal rate)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            rate = 0m;
            return false;
        }
        var code = currency.Trim().ToUpperInvariant();
        if (code == "EUR")
        {
            rate = 1m;
            return true;
        }
        return RatesPerEur.TryGetValue(code, out rate) && rate > 0m;
    }

    public string FormatRateSummary(IReadOnlyList<string> currencies)
    {
        var parts = new List<string>();
        foreach (var raw in currencies)
        {
            var code = raw.Trim().ToUpperInvariant();
            if (code == "EUR") continue;
            if (TryGetRatePerEur(code, out var r))
                parts.Add($"1 EUR = {r.ToString("0.####", CultureInfo.InvariantCulture)} {code}");
        }
        var cacheNote = FromCache ? Loc.T("Ui.0092") : string.Empty;
        var ratesPart = parts.Count > 0 ? $" · {string.Join(" / ", parts)}" : string.Empty;
        return Loc.F("Ui.0093", Source, RateDate, cacheNote, ratesPart);
    }
}

/// <summary>Result of converting one or more original-currency cost entries into a unified display currency.</summary>
public sealed record CurrencyConversionResult(
    decimal? Amount,
    string TargetCurrency,
    bool IsExplicitZero,
    bool IsPartial,
    bool IsMissingRate,
    IReadOnlyList<string> MissingRateCurrencies,
    bool UsedExchangeRate,
    ExchangeRateSnapshot? Snapshot,
    string NumberText,
    string DisplayWithCurrencyText,
    string TooltipText);

public interface IExchangeRateProvider
{
    ExchangeRateSnapshot? TryReadCached();
    Task<ExchangeRateSnapshot?> GetLatestAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Fetches and caches European Central Bank daily reference rates XML.
/// Original ledger currencies remain untouched; conversion happens strictly at presentation time using decimal arithmetic.
/// </summary>
public sealed class EcbExchangeRateProvider : IExchangeRateProvider
{
    public const string OfficialDailyXmlUrl = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml";
    public static string SourceName => Loc.T("Ui.0094");
    public const string CacheFileName = "ecb-exchange-rates.json";

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(6);
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    public static EcbExchangeRateProvider Shared { get; } = new();

    private readonly Func<string> cachePathResolver;
    private readonly Func<CancellationToken, Task<string>> xmlFetcher;
    private readonly SemaphoreSlim fetchGate = new(1, 1);
    private ExchangeRateSnapshot? memorySnapshot;

    public EcbExchangeRateProvider(
        Func<string>? cachePathResolver = null,
        Func<CancellationToken, Task<string>>? xmlFetcher = null)
    {
        this.cachePathResolver = cachePathResolver ?? DefaultCachePath;
        this.xmlFetcher = xmlFetcher ?? FetchOfficialXmlAsync;
    }

    public ExchangeRateSnapshot? TryReadCached()
    {
        if (memorySnapshot is not null) return memorySnapshot;
        var loaded = ReadCacheFile(cachePathResolver());
        if (loaded is not null) memorySnapshot = loaded;
        return loaded;
    }

    public async Task<ExchangeRateSnapshot?> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        var cached = TryReadCached();
        if (cached is not null && DateTimeOffset.UtcNow - cached.FetchedAtUtc < RefreshInterval)
            return cached;

        await fetchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cached = TryReadCached();
            if (cached is not null && DateTimeOffset.UtcNow - cached.FetchedAtUtc < RefreshInterval)
                return cached;

            var xml = await xmlFetcher(cancellationToken).ConfigureAwait(false);
            var fresh = ParseXml(xml, DateTimeOffset.UtcNow);
            if (fresh is not null)
            {
                memorySnapshot = fresh;
                WriteCacheFile(cachePathResolver(), fresh);
                return fresh;
            }
        }
        catch
        {
            // Network or XML errors gracefully fall back to the most recent cached snapshot (or null when offline).
        }
        finally
        {
            fetchGate.Release();
        }

        return cached;
    }

    public static ExchangeRateSnapshot? ParseXml(string xml, DateTimeOffset fetchedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var timeCube = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Cube" && e.Attribute("time") is not null);
            if (timeCube?.Attribute("time")?.Value is not { } timeText
                || !DateOnly.TryParseExact(timeText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var rateDate))
            {
                return null;
            }

            var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                ["EUR"] = 1m
            };

            foreach (var entry in timeCube.Elements().Where(e => e.Name.LocalName == "Cube"))
            {
                var currency = entry.Attribute("currency")?.Value?.Trim().ToUpperInvariant();
                var rateText = entry.Attribute("rate")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(currency)
                    && decimal.TryParse(rateText, NumberStyles.Number, CultureInfo.InvariantCulture, out var rate)
                    && rate > 0m)
                {
                    rates[currency] = rate;
                }
            }

            return rates.Count > 1
                ? new ExchangeRateSnapshot(rateDate, SourceName, rates, fetchedAtUtc, FromCache: false)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> FetchOfficialXmlAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, OfficialDailyXmlUrl);
        request.Headers.UserAgent.ParseAdd("HarnessHub-Client/1.0");
        using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string DefaultCachePath() =>
        Path.Combine(ClientDataPaths.ResolveDirectory(), "cache", CacheFileName);

    private static ExchangeRateSnapshot? ReadCacheFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize<CachedRatesDto>(json);
            if (dto is null || string.IsNullOrWhiteSpace(dto.RateDate) || dto.RatesPerEur is null || dto.RatesPerEur.Count == 0)
                return null;
            if (!DateOnly.TryParseExact(dto.RateDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return null;

            var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["EUR"] = 1m };
            foreach (var (code, raw) in dto.RatesPerEur)
            {
                if (!string.IsNullOrWhiteSpace(code) && raw > 0m)
                    rates[code.Trim().ToUpperInvariant()] = raw;
            }
            return new ExchangeRateSnapshot(
                date,
                string.IsNullOrWhiteSpace(dto.Source) ? SourceName : dto.Source,
                rates,
                dto.FetchedAtUtc,
                FromCache: true);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteCacheFile(string path, ExchangeRateSnapshot snapshot)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = new CachedRatesDto(
                snapshot.RateDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                snapshot.Source,
                snapshot.FetchedAtUtc,
                new Dictionary<string, decimal>(snapshot.RatesPerEur, StringComparer.OrdinalIgnoreCase));
            var json = JsonSerializer.Serialize(dto);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Cache persistence is best-effort; UI still uses the in-memory snapshot.
        }
    }

    private sealed record CachedRatesDto(
        string RateDate,
        string Source,
        DateTimeOffset FetchedAtUtc,
        Dictionary<string, decimal> RatesPerEur);
}

/// <summary>Converts original-currency cost summaries into a unified display currency via an ECB EUR-base snapshot.</summary>
public static class ExchangeRateConverter
{
    public static readonly IReadOnlyList<string> SupportedDisplayCurrencies = ["CNY", "USD", "EUR"];

    public static CurrencyConversionResult ConvertCosts(
        IReadOnlyList<UsageDashboardCostSummary> costs,
        bool isExplicitZero,
        string scopeCompleteness,
        string targetCurrency,
        ExchangeRateSnapshot? snapshot)
    {
        var target = string.IsNullOrWhiteSpace(targetCurrency) ? "CNY" : targetCurrency.Trim().ToUpperInvariant();

        if (costs.Count == 0)
        {
            if (isExplicitZero)
            {
                return new CurrencyConversionResult(
                    Amount: 0m,
                    TargetCurrency: target,
                    IsExplicitZero: true,
                    IsPartial: false,
                    IsMissingRate: false,
                    MissingRateCurrencies: [],
                    UsedExchangeRate: false,
                    Snapshot: snapshot,
                    NumberText: "0",
                    DisplayWithCurrencyText: $"{target} 0",
                    TooltipText: Loc.F("Ui.0095", target));
            }

            return new CurrencyConversionResult(
                Amount: null,
                TargetCurrency: target,
                IsExplicitZero: false,
                IsPartial: false,
                IsMissingRate: false,
                MissingRateCurrencies: [],
                UsedExchangeRate: false,
                Snapshot: snapshot,
                NumberText: "—",
                DisplayWithCurrencyText: "—",
                TooltipText: Loc.T("Ui.0096"));
        }

        decimal totalTarget = 0m;
        var convertedCount = 0;
        var usedRate = false;
        var anyOriginalPartial = scopeCompleteness == "partial";
        var missingRates = new List<string>();
        var originalLines = new List<string>(costs.Count);
        var rateDetailLines = new List<string>();

        foreach (var cost in costs.OrderBy(c => c.Currency, StringComparer.Ordinal))
        {
            if (cost.Completeness == "partial") anyOriginalPartial = true;
            var orig = cost.Currency.Trim().ToUpperInvariant();
            var formattedOrig = ReceiverCostText.CostValue(orig, cost.Amount);
            var qTag = cost.Completeness == "partial" ? Loc.T("Ui.0097") : cost.Quality == "reported" ? Loc.T("Ui.0098") : Loc.T("Ui.0099");

            if (!decimal.TryParse(cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var rawAmount))
            {
                missingRates.Add(orig);
                originalLines.Add(Loc.F("Ui.0100", formattedOrig));
                continue;
            }

            if (string.Equals(orig, target, StringComparison.OrdinalIgnoreCase))
            {
                totalTarget += rawAmount;
                convertedCount++;
                originalLines.Add(Loc.F("Ui.0101", formattedOrig, qTag));
                continue;
            }

            if (snapshot is not null
                && snapshot.TryGetRatePerEur(orig, out var origPerEur)
                && snapshot.TryGetRatePerEur(target, out var targetPerEur))
            {
                // Exact decimal cross-rate via EUR base: original / origPerEur * targetPerEur.
                var converted = rawAmount / origPerEur * targetPerEur;
                totalTarget += converted;
                convertedCount++;
                usedRate = true;
                var crossRate = targetPerEur / origPerEur;
                originalLines.Add(Loc.F("Ui.0102", formattedOrig, qTag, target, FormatAmount(converted)));
                rateDetailLines.Add($"1 {orig} = {crossRate.ToString("0.####", CultureInfo.InvariantCulture)} {target}");
            }
            else
            {
                if (!missingRates.Contains(orig, StringComparer.OrdinalIgnoreCase))
                    missingRates.Add(orig);
                originalLines.Add(Loc.F("Ui.0103", formattedOrig, qTag, orig, target));
            }
        }

        var hasMissingRate = missingRates.Count > 0;
        var tipLines = new List<string>();

        if (convertedCount == 0)
        {
            tipLines.Add(Loc.F("Ui.0104", target, string.Join("、", missingRates)));
            tipLines.AddRange(originalLines);
            tipLines.Add(snapshot is not null
                ? Loc.F("Ui.0105", snapshot.RateDate, snapshot.Source)
                : Loc.T("Ui.0106"));
            return new CurrencyConversionResult(
                Amount: null,
                TargetCurrency: target,
                IsExplicitZero: false,
                IsPartial: anyOriginalPartial,
                IsMissingRate: true,
                MissingRateCurrencies: missingRates,
                UsedExchangeRate: false,
                Snapshot: snapshot,
                NumberText: "—",
                DisplayWithCurrencyText: "—",
                TooltipText: string.Join(Environment.NewLine, tipLines));
        }

        var numText = FormatAmount(totalTarget);
        var isPartial = anyOriginalPartial || hasMissingRate;
        var headerSuffix = hasMissingRate
            ? Loc.F("Ui.0107", string.Join("、", missingRates))
            : anyOriginalPartial ? Loc.T("Ui.0108") : string.Empty;
        tipLines.Add(Loc.F("Ui.0109", target, numText, headerSuffix));
        tipLines.AddRange(originalLines);
        if (usedRate && snapshot is not null)
        {
            var cacheNote = snapshot.FromCache ? Loc.T("Ui.0092") : string.Empty;
            var ratesStr = rateDetailLines.Count > 0 ? $" · {string.Join("，", rateDetailLines)}" : string.Empty;
            tipLines.Add(Loc.F("Ui.0110", snapshot.RateDate, snapshot.Source, cacheNote, ratesStr));
        }
        else if (hasMissingRate)
        {
            tipLines.Add(snapshot is not null
                ? Loc.F("Ui.0105", snapshot.RateDate, snapshot.Source)
                : Loc.T("Ui.0106"));
        }

        return new CurrencyConversionResult(
            Amount: totalTarget,
            TargetCurrency: target,
            IsExplicitZero: false,
            IsPartial: isPartial,
            IsMissingRate: hasMissingRate,
            MissingRateCurrencies: missingRates,
            UsedExchangeRate: usedRate,
            Snapshot: snapshot,
            NumberText: numText,
            DisplayWithCurrencyText: $"{target} {numText}",
            TooltipText: string.Join(Environment.NewLine, tipLines));
    }

    public static string FormatAmount(decimal amount)
    {
        if (amount == 0m) return "0";
        var abs = Math.Abs(amount);
        var formatted = abs >= 100m
            ? Math.Round(amount, 1, MidpointRounding.AwayFromZero).ToString("0.#", CultureInfo.InvariantCulture)
            : abs >= 0.01m
                ? Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture)
                : Math.Round(amount, 4, MidpointRounding.AwayFromZero).ToString("0.####", CultureInfo.InvariantCulture);
        return formatted is "0" or "-0"
            ? amount.ToString("0.############################", CultureInfo.InvariantCulture)
            : formatted;
    }
}
