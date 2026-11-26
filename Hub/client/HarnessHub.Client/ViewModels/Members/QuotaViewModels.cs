using System.Globalization;
using System.Numerics;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>Display severity of one meter (receiver-quotas.md §2.4). Unknown means "not judged", never "fine".</summary>
public enum QuotaLevel
{
    Unknown,
    Normal,
    Low,
    Critical,
    Exhausted
}

/// <summary>
/// A friend's remaining quota as the desktop shows it: every connector source, the meters of each, and the single
/// "tightest" meter for compact slots. Built from <see cref="AgentQuotaView"/> at a given time so staleness and reset
/// countdowns are deterministic; nothing is invented when a receiver did not report.
/// </summary>
public sealed class FriendQuotaViewModel
{
    public const int PreviewLimit = 3;

    private FriendQuotaViewModel(IReadOnlyList<QuotaSourceViewModel> sources)
    {
        Sources = sources;
        var first = sources.FirstOrDefault();
        PreviewMeters = first?.Meters.Take(PreviewLimit).ToArray() ?? [];
        var total = sources.Sum(source => source.Meters.Count);
        HiddenCount = total - PreviewMeters.Count;
        Primary = sources.SelectMany(source => source.Meters)
            .Where(meter => !meter.IsStale)
            .Select((meter, index) => (meter, index))
            .OrderByDescending(item => item.meter.Level)
            .ThenBy(item => double.IsNaN(item.meter.Ratio) ? double.MaxValue : item.meter.Ratio)
            .ThenBy(item => item.index)
            .Select(item => item.meter)
            .FirstOrDefault();
    }

    public static FriendQuotaViewModel From(AgentQuotaView view, Guid? preferredConnectorId, DateTimeOffset now)
    {
        // The member's current connector first, then the Hub's newest-first order (receiver-quotas.md §4).
        var ordered = view.Sources
            .Select((source, index) => (source, index))
            .OrderBy(item => item.source.ConnectorId == preferredConnectorId ? 0 : 1)
            .ThenBy(item => item.index)
            .Select(item => new QuotaSourceViewModel(item.source, now))
            .ToArray();
        return new FriendQuotaViewModel(ordered);
    }

    public IReadOnlyList<QuotaSourceViewModel> Sources { get; }
    public bool HasSources => Sources.Count > 0;
    public bool HasMultipleSources => Sources.Count > 1;

    /// <summary>Hover slots: the first source's leading meters, in the receiver's own priority order.</summary>
    public IReadOnlyList<QuotaMeterViewModel> PreviewMeters { get; }
    public bool HasPreview => PreviewMeters.Count > 0;
    public int HiddenCount { get; }
    public bool HasMore => HiddenCount > 0;
    public string MoreText => HasMore ? $"另有 {HiddenCount} 项，点头像查看" : string.Empty;

    /// <summary>When the first source has no meters: say so in the hover instead of drawing nothing.</summary>
    public string? PreviewEmptyText => HasSources && !HasPreview ? Sources[0].EmptyText : null;
    public string? PreviewNote => Sources.FirstOrDefault()?.StateNote;

    /// <summary>The tightest fresh meter across all sources; null when nothing fresh is reported.</summary>
    public QuotaMeterViewModel? Primary { get; }

    /// <summary>Compact reminder (friend list): only when the tightest fresh meter is low or worse.</summary>
    public bool IsTight => Primary?.Level >= QuotaLevel.Low;
    public string TightText => IsTight ? Primary!.CompactText : string.Empty;
    public QuotaLevel TightLevel => IsTight ? Primary!.Level : QuotaLevel.Unknown;

    public string AccessibleText => HasSources
        ? "剩余额度：" + string.Join("；", Sources.Select(source => source.AccessibleText))
        : "没有上报剩余额度";
}

public sealed class QuotaSourceViewModel
{
    private static readonly TimeSpan DefaultStale = TimeSpan.FromSeconds(900);

    public QuotaSourceViewModel(ReceiverQuotaSourceView source, DateTimeOffset now)
    {
        ConnectorId = source.ConnectorId;
        var snapshot = source.Snapshot;
        HarnessName = string.IsNullOrWhiteSpace(source.HarnessName) ? null : source.HarnessName;
        Plan = string.IsNullOrWhiteSpace(snapshot.Plan) ? null : snapshot.Plan;
        IsLive = source.Live;
        var staleAfter = snapshot.StaleAfterSeconds is { } seconds and > 0 ? TimeSpan.FromSeconds(seconds) : DefaultStale;
        Meters = snapshot.Meters.Select(meter => new QuotaMeterViewModel(meter, snapshot.ObservedAt, staleAfter, source.Live, now)).ToArray();
        UpdatedText = "更新于 " + QuotaText.When(snapshot.ObservedAt, now);
        ErrorText = snapshot.Error is { } error ? "最近一次刷新失败：" + QuotaText.Error(error.Code) : null;
        EmptyText = snapshot.Error?.Code == ReceiverQuotaErrorCodes.Unsupported
            ? "这个账号拿不到额度信息"
            : "未提供额度（这个账号可能没有额度限制）";
    }

    public Guid ConnectorId { get; }
    public string? HarnessName { get; }
    public string? Plan { get; }
    public bool IsLive { get; }
    public IReadOnlyList<QuotaMeterViewModel> Meters { get; }
    public bool HasMeters => Meters.Count > 0;
    public string EmptyText { get; }
    public string UpdatedText { get; }
    public string? ErrorText { get; }

    /// <summary>"Claude Code · Max 套餐"; falls back to "接收端" so a header never shows an empty line.</summary>
    public string Title => string.Join(" · ", new[] { HarnessName ?? "接收端", Plan }.OfType<string>());

    /// <summary>One short line of trust state for hovers: offline and failed refresh, never only colour.</summary>
    public string? StateNote => string.Join(" · ", new[] { IsLive ? null : "接收端离线，显示离线前的数据", ErrorText }.OfType<string>()) is { Length: > 0 } note
        ? note
        : null;

    public string AccessibleText => $"{Title}，" + (HasMeters ? string.Join("，", Meters.Select(meter => meter.AccessibleText)) : EmptyText)
        + $"。{UpdatedText}" + (StateNote is null ? string.Empty : $"。{StateNote}");
}

public sealed class QuotaMeterViewModel
{
    public QuotaMeterViewModel(ReceiverQuotaMeter meter, DateTimeOffset snapshotObservedAt, TimeSpan staleAfter, bool live, DateTimeOffset now)
    {
        Id = meter.Id;
        Label = meter.Label;
        var remaining = QuotaText.Parse(meter.Remaining);
        var limit = meter.Unit == ReceiverQuotaUnits.Percent ? 100d : QuotaText.Parse(meter.Limit);
        Ratio = remaining is { } r && limit is { } l && l > 0 ? r / l : double.NaN;
        Level = meter.Level switch
        {
            ReceiverQuotaLevels.Normal => QuotaLevel.Normal,
            ReceiverQuotaLevels.Low => QuotaLevel.Low,
            ReceiverQuotaLevels.Critical => QuotaLevel.Critical,
            ReceiverQuotaLevels.Exhausted => QuotaLevel.Exhausted,
            _ when remaining is <= 0 => QuotaLevel.Exhausted,
            _ when double.IsNaN(Ratio) => QuotaLevel.Unknown,
            _ when Ratio < 0.10 => QuotaLevel.Critical,
            _ when Ratio < 0.25 => QuotaLevel.Low,
            _ => QuotaLevel.Normal
        };
        IsEstimated = meter.Quality == ReceiverQuotaQualities.Estimated;
        var observed = meter.ObservedAt ?? snapshotObservedAt;
        IsResetPassed = meter.ResetsAt is { } reset && reset <= now;
        IsStale = IsResetPassed || now - observed > staleAfter;
        IsOffline = !live;
        ValueText = QuotaText.Value(meter);
        ResetText = QuotaText.Reset(meter, now);
        LevelText = Level switch
        {
            QuotaLevel.Low => "紧张",
            QuotaLevel.Critical => "告急",
            QuotaLevel.Exhausted => "已用尽",
            _ => string.Empty
        };
        StateText = IsResetPassed ? "已到重置时间" : IsStale ? "过期" : IsOffline ? "离线前" : string.Empty;
    }

    public string Id { get; }
    public string Label { get; }

    /// <summary>Remaining share 0–1 (may exceed 1 for bonus credits; the bar clamps); NaN when unknown.</summary>
    public double Ratio { get; }

    /// <summary>
    /// A bar only when the total is known (2026-11-07 user: “只有当前数量的，不知道总数的，不用显示底下的条子，看上去好别扭”);
    /// a balance or credit count without a limit shows just its value and chips.
    /// </summary>
    public bool HasRatio => !double.IsNaN(Ratio);
    public QuotaLevel Level { get; }
    public bool IsEstimated { get; }
    public bool IsStale { get; }
    public bool IsResetPassed { get; }
    public bool IsOffline { get; }

    /// <summary>"剩 37%" / "CNY 12.5" / "1,200 / 2,000 积分" / "未知" — never a fabricated 0.</summary>
    public string ValueText { get; }
    public string ResetText { get; }
    public bool HasResetText => ResetText.Length > 0;
    public string LevelText { get; }
    public bool HasLevelText => LevelText.Length > 0;
    public string StateText { get; }
    public bool HasStateText => StateText.Length > 0;
    public string QualityText => IsEstimated ? "估算" : string.Empty;
    public bool HasQualityText => IsEstimated;

    /// <summary>One short phrase for compact slots: "5 小时 剩 8%".</summary>
    public string CompactText => $"{Label} {ValueText}";

    public string AccessibleText => string.Join(" ", new[] { Label, ValueText, LevelText, QualityText, StateText, ResetText }
        .Where(part => part.Length > 0));
}

/// <summary>Formatting for receiver quota values; decimal strings are shown as sent (trailing zeros trimmed), never rounded to 0.</summary>
public static class QuotaText
{
    private static readonly string[] Weekdays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    public static double? Parse(string? value) =>
        value is not null && double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    public static string Value(ReceiverQuotaMeter meter)
    {
        if (meter.Remaining is null) return "未知";
        var remaining = meter.Remaining;
        var limit = meter.Limit;
        return meter.Unit switch
        {
            ReceiverQuotaUnits.Percent => $"剩 {Number(remaining, grouped: false)}%",
            ReceiverQuotaUnits.Currency => $"{meter.Currency} {Number(remaining, grouped: false)}" + (limit is null ? string.Empty : $" / {Number(limit, grouped: false)}"),
            ReceiverQuotaUnits.Tokens => $"剩 {Tokens(remaining)}" + (limit is null ? string.Empty : $" / {Tokens(limit)}") + " Token",
            ReceiverQuotaUnits.Requests => $"剩 {Number(remaining)}" + (limit is null ? string.Empty : $" / {Number(limit)}") + " 次",
            ReceiverQuotaUnits.Credits => Number(remaining) + (limit is null ? string.Empty : $" / {Number(limit)}") + " " + (string.IsNullOrWhiteSpace(meter.UnitLabel) ? "积分" : meter.UnitLabel),
            _ => Number(remaining) + (limit is null ? string.Empty : $" / {Number(limit)}")
        };
    }

    public static string Reset(ReceiverQuotaMeter meter, DateTimeOffset now)
    {
        if (meter.ResetsAt is not { } reset)
            return meter.WindowSeconds is { } window and > 0 && meter.Kind == ReceiverQuotaKinds.Window ? $"{Duration(TimeSpan.FromSeconds(window))}滚动窗口" : string.Empty;
        if (reset <= now) return "已到重置时间，等待刷新";
        var left = reset - now;
        if (left < TimeSpan.FromHours(24)) return $"{Duration(left)}后重置";
        var local = reset.ToLocalTime();
        return $"{local.ToString("MM-dd", CultureInfo.InvariantCulture)} {Weekdays[(int)local.DayOfWeek]} {local.ToString("HH:mm", CultureInfo.InvariantCulture)} 重置";
    }

    public static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string Error(string code) => code switch
    {
        ReceiverQuotaErrorCodes.Unauthorized => "未授权",
        ReceiverQuotaErrorCodes.RateLimited => "被限流",
        ReceiverQuotaErrorCodes.Unsupported => "不支持",
        _ => "暂时取不到"
    };

    /// <summary>"1 小时 5 分" / "45 分" / "不到 1 分"; whole hours only above a day.</summary>
    private static string Duration(TimeSpan span)
    {
        if (span.TotalDays >= 1 && span.Hours == 0 && span.Minutes == 0) return $"{(int)span.TotalDays} 天";
        if (span.TotalHours >= 1)
            return span.Minutes == 0 ? $"{(int)span.TotalHours} 小时" : $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
        return span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} 分" : "不到 1 分";
    }

    /// <summary>Trims trailing fractional zeros and groups the integer part; exact for any receiver-legal length.</summary>
    private static string Number(string value, bool grouped = true)
    {
        var text = value.Contains('.') ? value.TrimEnd('0').TrimEnd('.') : value;
        if (text is "-0" or "") text = "0";
        if (!grouped) return text;
        var negative = text.StartsWith('-');
        var body = negative ? text[1..] : text;
        var dot = body.IndexOf('.');
        var whole = dot < 0 ? body : body[..dot];
        var fraction = dot < 0 ? string.Empty : body[dot..];
        if (!BigInteger.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out var integer)) return text;
        return (negative ? "-" : string.Empty) + integer.ToString("#,0", CultureInfo.InvariantCulture) + fraction;
    }

    private static string Tokens(string value) =>
        BigInteger.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var count)
            ? MetricText.Readable(count)
            : Number(value);
}
