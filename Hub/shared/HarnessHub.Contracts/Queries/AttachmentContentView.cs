using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Queries;

/// <summary>Explicit MCP attachment output; the default messages_get still returns MessageView.</summary>
public sealed record MessageAttachmentContentView
{
    [JsonPropertyName("message")]
    public required MessageView Message { get; init; }
    [JsonPropertyName("attachment_output")]
    public required string AttachmentOutput { get; init; }
    [JsonPropertyName("attachment_results")]
    public required IReadOnlyList<AttachmentContentItemView> AttachmentResults { get; init; }
    [JsonPropertyName("returned_bytes")]
    public long ReturnedBytes { get; init; }
}

public sealed record AttachmentContentItemView
{
    [JsonPropertyName("attachment_id")]
    public required Guid AttachmentId { get; init; }
    /// <summary>returned or error. A partial failure retains all successful content.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
    /// <summary>Zero-based index into the complete MCP content array; element 0 is JSON metadata.</summary>
    [JsonPropertyName("content_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ContentIndex { get; init; }
    [JsonPropertyName("data_base64")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataBase64 { get; init; }
}
