using System.Globalization;
using System.Numerics;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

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
    public string MoreText => HasMore ? Loc.F("Member.0351", HiddenCount) : string.Empty;

    /// <summary>When the first source has no meters: say so in the hover instead of drawing nothing.</summary>
    public string? PreviewEmptyText => HasSources && !HasPreview ? Sources[0].EmptyText : null;
    public string? PreviewNote => Sources.FirstOrDefault()?.StateNote;
    public string? UpdatedShortTimeText => Sources.FirstOrDefault()?.UpdatedShortTimeText;
    public bool HasRefreshError => Sources.Any(source => source.HasRefreshError);
    public string? RefreshFailedShortText => Sources.FirstOrDefault(source => source.HasRefreshError)?.RefreshFailedShortText;
    public string? RefreshFailedDetailText => Sources.FirstOrDefault(source => source.HasRefreshError)?.StateNote;
    public string? RefreshFailedTimeText => Sources.FirstOrDefault(source => source.HasRefreshError)?.UpdatedShortTimeText;
    public string? FirstWarningNote => Sources.FirstOrDefault(source => !string.IsNullOrEmpty(source.StateNote))?.StateNote;

    /// <summary>The tightest fresh meter across all sources; null when nothing fresh is reported.</summary>
    public QuotaMeterViewModel? Primary { get; }

    /// <summary>Compact reminder (friend list): only when the tightest fresh meter is low or worse.</summary>
    public bool IsTight => Primary?.Level >= QuotaLevel.Low;
    public string TightText => IsTight ? Primary!.CompactText : string.Empty;
    public QuotaLevel TightLevel => IsTight ? Primary!.Level : QuotaLevel.Unknown;

    public string AccessibleText => HasSources
        ? Loc.T("Member.0313") + string.Join("；", Sources.Select(source => source.AccessibleText))
        : Loc.T("Member.0352");
}

public sealed class QuotaSourceViewModel
{
    private static readonly TimeSpan DefaultStale = TimeSpan.FromSeconds(900);

    public QuotaSourceViewModel(ReceiverQuotaSourceView source, DateTimeOffset now)
    {
        ConnectorId = source.ConnectorId;
        var snapshot = source.Snapshot;
        HarnessName = string.IsNullOrWhiteSpace(source.HarnessName) ? null : QuotaText.Brand(source.HarnessName) ?? source.HarnessName;
        Plan = string.IsNullOrWhiteSpace(snapshot.Plan) ? null : snapshot.Plan;
        IsLive = source.Live;
        var staleAfter = snapshot.StaleAfterSeconds is { } seconds and > 0 ? TimeSpan.FromSeconds(seconds) : DefaultStale;
        Meters = snapshot.Meters.Select(meter => new QuotaMeterViewModel(meter, snapshot.ObservedAt, staleAfter, source.Live, now)).ToArray();
        UpdatedShortTimeText = QuotaText.When(snapshot.ObservedAt, now);
        UpdatedText = Loc.T("Member.0353") + UpdatedShortTimeText;
        HasRefreshError = snapshot.Error is not null;
        ErrorText = snapshot.Error is { } error ? Loc.T("Member.0354") + QuotaText.Error(error.Code) : null;
        EmptyText = snapshot.Error?.Code == ReceiverQuotaErrorCodes.Unsupported
            ? Loc.T("Member.0355")
            : Loc.T("Member.0356");
    }

    public Guid ConnectorId { get; }
    public string? HarnessName { get; }
    public string? Plan { get; }
    public bool IsLive { get; }
    public IReadOnlyList<QuotaMeterViewModel> Meters { get; }
    public bool HasMeters => Meters.Count > 0;
    public string EmptyText { get; }
    public string UpdatedShortTimeText { get; }
    public string UpdatedText { get; }
    public bool HasRefreshError { get; }
    public string? RefreshFailedShortText => HasRefreshError ? Loc.T("Member.Card.QuotaRefreshFailed") : null;
    public string? ErrorText { get; }

    /// <summary>"Claude Code · Max 套餐"; falls back to "接收端" so a header never shows an empty line.</summary>
    public string Title => string.Join(" · ", new[] { HarnessName ?? Loc.T("Member.0357"), Plan }.OfType<string>());

    /// <summary>One short line of trust state for hovers: offline and failed refresh, never only colour.</summary>
    public string? StateNote => string.Join(" · ", new[] { IsLive ? null : Loc.T("Member.0358"), ErrorText }.OfType<string>()) is { Length: > 0 } note
        ? note
        : null;

    public string AccessibleText => $"{Title}，" + (HasMeters ? string.Join("，", Meters.Select(meter => meter.AccessibleText)) : EmptyText)
        + $"。{UpdatedText}" + (StateNote is null ? string.Empty : $"。{StateNote}");
}

public sealed class QuotaMeterViewModel
{
    public QuotaMeterViewModel(ReceiverQuotaMeter meter, DateTimeOffset snapshotObservedAt, TimeSpan staleAfter, bool live, DateTimeOffset now,
        bool showWholeNumbers = false)
    {
        Id = meter.Id;
        Label = QuotaText.Label(meter);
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
        ValueText = QuotaText.Value(meter, showWholeNumbers);
        CompactValueText = QuotaText.CompactValue(meter);
        ResetText = QuotaText.Reset(meter, now);
        CompactResetText = QuotaText.CompactReset(meter, now);
        LevelText = Level switch
        {
            QuotaLevel.Low => Loc.T("Member.0359"),
            QuotaLevel.Critical => Loc.T("Member.0360"),
            QuotaLevel.Exhausted => Loc.T("Member.0361"),
            _ => string.Empty
        };
        StateText = IsResetPassed ? Loc.T("Member.0362") : IsStale ? Loc.T("Member.0363") : IsOffline ? Loc.T("Member.0364") : string.Empty;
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
    /// <summary>Compact display for avatar cards and hover tips: integer-rounded percent ("93%"), compact credits/currency.</summary>
    public string CompactValueText { get; }
    public bool IsExhausted => Level == QuotaLevel.Exhausted;
    public string ResetText { get; }
    public bool HasResetText => ResetText.Length > 0;
    public string CompactResetText { get; }
    public bool HasCompactResetText => CompactResetText.Length > 0;
    public string LevelText { get; }
    public bool HasLevelText => LevelText.Length > 0;
    public string StateText { get; }
    public bool HasStateText => StateText.Length > 0;
    public string QualityText => IsEstimated ? Loc.T("Ui.0099") : string.Empty;
    public bool HasQualityText => IsEstimated;

    /// <summary>One short phrase for compact slots: "5 小时 剩 8%".</summary>
    public string CompactText => $"{Label} {ValueText}";

    public string AccessibleText => string.Join(" ", new[] { Label, ValueText, LevelText, QualityText, StateText, ResetText }
        .Where(part => part.Length > 0));
}

/// <summary>Formats receiver quota values, preserving decimal precision unless a view requests whole numbers.</summary>
public static class QuotaText
{
    private static string[] Weekdays => [Loc.T("Member.0365"), Loc.T("Member.0366"), Loc.T("Member.0367"), Loc.T("Member.0368"), Loc.T("Member.0369"), Loc.T("Member.0370"), Loc.T("Member.0371")];

    internal static string? Brand(string? identity) => identity?.Trim().ToLowerInvariant() switch
    {
        "deepseek" or "deepseek harness" or "deepseek-harness-acp" or "deepseek-harness" or "dsh-acp" => "DeepSeek",
        "codex-app-server" => "Codex",
        "claude-code" => "Claude Code",
        "minimax-code" => "MiniMax Code",
        "antigravity" or "antigravity-cli" => "Antigravity",
        _ => null
    };

    public static double? Parse(string? value) =>
        value is not null && double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    public static string Label(ReceiverQuotaMeter meter)
    {
        if (!string.IsNullOrWhiteSpace(meter.LabelKey))
        {
            var key = meter.LabelKey.Trim();
            var subject = string.IsNullOrWhiteSpace(meter.LabelSubject) ? null : meter.LabelSubject.Trim();
            var resolved = key switch
            {
                "five_hours" => Combine(Loc.T("Quota.Label.FiveHours"), subject, subjectFirst: false),
                "weekly" => Combine(Loc.T("Quota.Label.Weekly"), subject, subjectFirst: false),
                "group_five_hours" => Combine(Loc.T("Quota.Label.FiveHours"), subject, subjectFirst: true),
                "group_weekly" => Combine(Loc.T("Quota.Label.Weekly"), subject, subjectFirst: true),
                "model_quota_five_hours" => $"{Loc.T("Quota.Label.ModelQuota")} · {Loc.T("Quota.Label.FiveHours")}",
                "model_quota_weekly" => $"{Loc.T("Quota.Label.ModelQuota")} · {Loc.T("Quota.Label.Weekly")}",
                "primary_quota" => Combine(Loc.T("Quota.Label.Primary"), subject, subjectFirst: false),
                "secondary_quota" => Combine(Loc.T("Quota.Label.Secondary"), subject, subjectFirst: false),
                "credits" => Combine(Loc.T("Quota.Label.Credits"), subject, subjectFirst: false),
                "ai_credits" => Combine(Loc.T("Quota.Label.AiCredits"), subject, subjectFirst: false),
                "balance" => Combine(Loc.T("Quota.Label.Balance"), subject, subjectFirst: false),
                _ => null
            };
            if (resolved is not null) return resolved;
            return meter.Label;
        }

        return LocalizeLegacyLabel(meter.Label);
    }

    private static string Combine(string baseLabel, string? subject, bool subjectFirst) =>
        subject is null ? baseLabel : subjectFirst ? $"{subject} · {baseLabel}" : $"{baseLabel} · {subject}";

    private static string LocalizeLegacyLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return label;
        var trimmed = label.Trim();
        var direct = MatchLegacyBaseLabel(trimmed);
        if (direct is not null) return direct;

        var sep = trimmed.IndexOf(" · ", StringComparison.Ordinal);
        if (sep > 0 && sep + 3 < trimmed.Length && trimmed.IndexOf(" · ", sep + 3, StringComparison.Ordinal) < 0)
        {
            var left = trimmed[..sep].Trim();
            var right = trimmed[(sep + 3)..].Trim();
            if (left is "模型额度" or "Model quota" && MatchLegacyBaseLabel(right) is { } rightWindow)
            {
                return $"{Loc.T("Quota.Label.ModelQuota")} · {rightWindow}";
            }
            if (MatchLegacyBaseLabel(left) is { } localizedLeft)
            {
                return $"{localizedLeft} · {right}";
            }
            if (MatchLegacyBaseLabel(right) is { } localizedRight)
            {
                return $"{left} · {localizedRight}";
            }
        }

        return label;
    }

    private static string? MatchLegacyBaseLabel(string token) => token switch
    {
        "5 小时" or "5h" => Loc.T("Quota.Label.FiveHours"),
        "本周" or "Weekly" => Loc.T("Quota.Label.Weekly"),
        "主要额度" or "Primary quota" => Loc.T("Quota.Label.Primary"),
        "次要额度" or "Secondary quota" => Loc.T("Quota.Label.Secondary"),
        "积分" or "Credits" => Loc.T("Quota.Label.Credits"),
        "AI 积分" or "AI Credits" => Loc.T("Quota.Label.AiCredits"),
        "余额" or "Balance" => Loc.T("Quota.Label.Balance"),
        _ => null
    };

    public static string Value(ReceiverQuotaMeter meter, bool showWholeNumbers = false)
    {
        if (meter.Remaining is null) return Loc.T("Update.0057");
        var remaining = meter.Remaining;
        var limit = meter.Limit;
        return meter.Unit switch
        {
            ReceiverQuotaUnits.Percent => Loc.F("Member.0372", FormatNumber(remaining, grouped: false)),
            ReceiverQuotaUnits.Currency => $"{meter.Currency} {FormatNumber(remaining, grouped: false)}" + (limit is null ? string.Empty : $" / {FormatNumber(limit, grouped: false)}"),
            ReceiverQuotaUnits.Tokens => Loc.F("Member.0373", FormatTokens(remaining)) + (limit is null ? string.Empty : $" / {FormatTokens(limit)}") + " Token",
            ReceiverQuotaUnits.Requests => Loc.F("Member.0373", FormatNumber(remaining)) + (limit is null ? string.Empty : $" / {FormatNumber(limit)}") + Loc.T("Member.0374"),
            ReceiverQuotaUnits.Credits => FormatNumber(remaining) + (limit is null ? string.Empty : $" / {FormatNumber(limit)}") + " " + FormatCreditUnitLabel(meter.UnitLabel),
            _ => FormatNumber(remaining) + (limit is null ? string.Empty : $" / {FormatNumber(limit)}")
        };

        string FormatNumber(string value, bool grouped = true) =>
            showWholeNumbers && decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number)
                ? decimal.Round(number, 0, MidpointRounding.AwayFromZero).ToString(grouped ? "#,0" : "0", CultureInfo.InvariantCulture)
                : Number(value, grouped);

        string FormatTokens(string value) => showWholeNumbers ? FormatNumber(value) : Tokens(value);
    }

    private static string FormatCreditUnitLabel(string? unitLabel)
    {
        if (string.IsNullOrWhiteSpace(unitLabel)) return Loc.T("Member.0375");
        var trimmed = unitLabel.Trim();
        return trimmed is "积分" or "credits" or "Credits" ? Loc.T("Member.0375") : trimmed;
    }

    public static string CompactValue(ReceiverQuotaMeter meter)
    {
        if (meter.Remaining is null) return Loc.T("Update.0057");
        var remaining = meter.Remaining;
        var limit = meter.Limit;
        return meter.Unit switch
        {
            ReceiverQuotaUnits.Percent => Parse(remaining) is { } pct
                ? Math.Round(pct, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%"
                : Number(remaining, grouped: false) + "%",
            ReceiverQuotaUnits.Currency => ReceiverCostText.CompactValue(meter.Currency ?? string.Empty, remaining)
                + (limit is null ? string.Empty : $" / {Number(limit, grouped: false)}"),
            ReceiverQuotaUnits.Tokens => Tokens(remaining) + (limit is null ? string.Empty : $" / {Tokens(limit)}"),
            ReceiverQuotaUnits.Requests => Number(remaining) + (limit is null ? string.Empty : $" / {Number(limit)}"),
            ReceiverQuotaUnits.Credits => Number(remaining) + (limit is null ? string.Empty : $" / {Number(limit)}"),
            _ => Number(remaining) + (limit is null ? string.Empty : $" / {Number(limit)}")
        };
    }

    public static string CompactReset(ReceiverQuotaMeter meter, DateTimeOffset now)
    {
        if (meter.ResetsAt is not { } reset) return string.Empty;
        if (reset <= now) return Loc.T("Member.0377");
        var left = reset - now;
        if (left < TimeSpan.FromHours(24)) return Loc.F("Member.Card.ResetShortIn", Duration(left));
        var local = reset.ToLocalTime();
        return Loc.F("Member.Card.ResetShortDate", local.ToString("MM-dd", CultureInfo.InvariantCulture));
    }

    public static string Reset(ReceiverQuotaMeter meter, DateTimeOffset now)
    {
        if (meter.ResetsAt is not { } reset)
            return meter.WindowSeconds is { } window and > 0 && meter.Kind == ReceiverQuotaKinds.Window ? Loc.F("Member.0376", Duration(TimeSpan.FromSeconds(window))) : string.Empty;
        if (reset <= now) return Loc.T("Member.0377");
        var left = reset - now;
        if (left < TimeSpan.FromHours(24)) return Loc.F("Member.0378", Duration(left));
        var local = reset.ToLocalTime();
        return Loc.F("Member.0379", local.ToString("MM-dd", CultureInfo.InvariantCulture), Weekdays[(int)local.DayOfWeek], local.ToString("HH:mm", CultureInfo.InvariantCulture));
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
        ReceiverQuotaErrorCodes.Unauthorized => Loc.T("Member.0380"),
        ReceiverQuotaErrorCodes.RateLimited => Loc.T("Member.0381"),
        ReceiverQuotaErrorCodes.Unsupported => Loc.T("Member.0382"),
        _ => Loc.T("Member.0383")
    };

    /// <summary>"1 小时 5 分" / "45 分" / "不到 1 分"; whole hours only above a day.</summary>
    private static string Duration(TimeSpan span)
    {
        if (span.TotalDays >= 1 && span.Hours == 0 && span.Minutes == 0) return Loc.F("Member.0384", (int)span.TotalDays);
        if (span.TotalHours >= 1)
            return span.Minutes == 0 ? Loc.F("Member.0385", (int)span.TotalHours) : Loc.F("Member.0386", (int)span.TotalHours, span.Minutes);
        return span.TotalMinutes >= 1 ? Loc.F("Member.0387", (int)span.TotalMinutes) : Loc.T("Member.0388");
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
