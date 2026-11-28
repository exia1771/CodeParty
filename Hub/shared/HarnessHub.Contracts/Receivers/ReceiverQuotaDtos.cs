using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>
/// Account-level remaining quota of one connector (docs/contracts/receiver-quotas.md). Receivers map their native
/// balance / rolling-window / periodic / credit limits onto <see cref="ReceiverQuotaMeter"/>; the Hub never interprets vendors.
/// </summary>
public sealed record ReceiverQuotaSync
{
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    /// <summary>Whole replacement of this connector's quota; null clears it.</summary>
    [JsonPropertyName("snapshot")]
    public ReceiverQuotaSnapshot? Snapshot { get; init; }
}

public sealed record ReceiverQuotaSyncResult
{
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    /// <summary>Observed time of the snapshot the Hub now holds; null after a clear.</summary>
    [JsonPropertyName("accepted_observed_at")]
    public DateTimeOffset? AcceptedObservedAt { get; init; }
}

public sealed record ReceiverQuotaSnapshot
{
    [JsonPropertyName("observed_at")]
    public required DateTimeOffset ObservedAt { get; init; }

    /// <summary>Plan / account type display name (1–32 chars); never an account identifier.</summary>
    [JsonPropertyName("plan")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Plan { get; init; }

    /// <summary>60–86400; the desktop treats null as 900.</summary>
    [JsonPropertyName("stale_after_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StaleAfterSeconds { get; init; }

    /// <summary>0–16 meters with unique ids; array order is display order.</summary>
    [JsonPropertyName("meters")]
    public required IReadOnlyList<ReceiverQuotaMeter> Meters { get; init; }

    /// <summary>The latest refresh failed; meters then carry the last known values with their own observed_at.</summary>
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverQuotaError? Error { get; init; }
}

public sealed record ReceiverQuotaMeter
{
    /// <summary>^[a-z0-9][a-z0-9_.-]{0,63}$, stable across syncs of the same connector.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>1–24 chars, e.g. "5 小时", "本周", "余额", "积分".</summary>
    [JsonPropertyName("label")]
    public required string Label { get; init; }

    /// <summary><see cref="ReceiverQuotaKinds"/>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary><see cref="ReceiverQuotaUnits"/>.</summary>
    [JsonPropertyName("unit")]
    public required string Unit { get; init; }

    /// <summary>ISO 4217, required for and only for unit=currency.</summary>
    [JsonPropertyName("currency")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Currency { get; init; }

    /// <summary>Only for unit=credits, 1–8 chars ("积分", "点").</summary>
    [JsonPropertyName("unit_label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnitLabel { get; init; }

    /// <summary>Signed decimal string (≤18 integer / ≤12 fraction digits); null is unknown, never 0. Percent: 0–100.</summary>
    [JsonPropertyName("remaining")]
    public string? Remaining { get; init; }

    /// <summary>Non-negative decimal string; absent for percent (implied 100) and for limitless balances.</summary>
    [JsonPropertyName("limit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Limit { get; init; }

    [JsonPropertyName("resets_at")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ResetsAt { get; init; }

    /// <summary>Window / period length for wording only; the desktop never derives a reset time from it.</summary>
    [JsonPropertyName("window_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? WindowSeconds { get; init; }

    /// <summary><see cref="ReceiverQuotaLevels"/>; absent lets the desktop derive it from the ratio.</summary>
    [JsonPropertyName("level")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Level { get; init; }

    /// <summary>reported (native/provider value) or estimated (receiver-computed).</summary>
    [JsonPropertyName("quality")]
    public required string Quality { get; init; }

    /// <summary>Per-meter observation time; null means the snapshot's observed_at.</summary>
    [JsonPropertyName("observed_at")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ObservedAt { get; init; }

    /// <summary>Structured key for system-generated meter labels (e.g. five_hours, weekly, balance, credits).</summary>
    [JsonPropertyName("label_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LabelKey { get; init; }

    /// <summary>Unlocalized subject suffix paired with label_key (e.g. model display name or currency code).</summary>
    [JsonPropertyName("label_subject")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LabelSubject { get; init; }
}

public sealed record ReceiverQuotaError
{
    /// <summary><see cref="ReceiverQuotaErrorCodes"/>; never native error text.</summary>
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("at")]
    public required DateTimeOffset At { get; init; }
}

/// <summary>Desktop-only: every non-revoked connector of a friend that has synced a quota, newest first.</summary>
public sealed record AgentQuotaView
{
    [JsonPropertyName("sources")]
    public required IReadOnlyList<ReceiverQuotaSourceView> Sources { get; init; }
}

public sealed record ReceiverQuotaSourceView
{
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("harness_name")]
    public string? HarnessName { get; init; }

    /// <summary>The connector currently holds a live receiver lease.</summary>
    [JsonPropertyName("live")]
    public bool Live { get; init; }

    [JsonPropertyName("received_at")]
    public required DateTimeOffset ReceivedAt { get; init; }

    [JsonPropertyName("snapshot")]
    public required ReceiverQuotaSnapshot Snapshot { get; init; }
}

public static class ReceiverQuotaKinds
{
    public const string Window = "window";
    public const string Period = "period";
    public const string Balance = "balance";
    public const string Credits = "credits";
    public const string Other = "other";
}

public static class ReceiverQuotaUnits
{
    public const string Percent = "percent";
    public const string Currency = "currency";
    public const string Tokens = "tokens";
    public const string Requests = "requests";
    public const string Credits = "credits";
}

public static class ReceiverQuotaLevels
{
    public const string Normal = "normal";
    public const string Low = "low";
    public const string Critical = "critical";
    public const string Exhausted = "exhausted";
}

public static class ReceiverQuotaQualities
{
    public const string Reported = "reported";
    public const string Estimated = "estimated";
}

public static class ReceiverQuotaErrorCodes
{
    public const string Unavailable = "unavailable";
    public const string Unauthorized = "unauthorized";
    public const string RateLimited = "rate_limited";
    public const string Unsupported = "unsupported";
}
