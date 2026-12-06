using System.Text.Json.Serialization;
using HarnessHub.Contracts.Interactions;

namespace HarnessHub.Contracts.Desktop;

/// <summary>Opt-in desktop read receipts. Ordinary business JSON remains unchanged for strict older clients.</summary>
public static class DesktopMessageReceipts
{
    public const string Header = "X-HarnessHub-Message-Receipts";
    public const string Version = "1";
    public const string VersionProperty = "desktop_receipt_version";
    public const string HistoryCardsHeader = "X-HarnessHub-History-Cards";
    public const string EventCursorHeader = "X-HarnessHub-Message-Cursor";
}

public sealed record DesktopMessageReadResult<T>
{
    [JsonPropertyName(DesktopMessageReceipts.VersionProperty)]
    public required string Version { get; init; }

    [JsonPropertyName("data")]
    public required T Data { get; init; }

    [JsonPropertyName("client_message_ids")]
    public required IReadOnlyDictionary<Guid, string> ClientMessageIds { get; init; }

    [JsonPropertyName("history_cards")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<Guid, InteractionView>? HistoryCards { get; init; }

    [JsonPropertyName("event_cursor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? EventCursor { get; init; }
}
