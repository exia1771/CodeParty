using System.Text.Json.Serialization;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;

namespace HarnessHub.Contracts.Attachments;

public static class AttachmentUploadProtocol
{
    public const string Header = "X-HarnessHub-Attachment-Staging";
    public const string Version = "1";
}

public sealed record BeginAttachmentUploadRequest
{
    [JsonPropertyName("client_message_id")]
    public required string ClientMessageId { get; init; }

    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("expected_branch_id")]
    public Guid? ExpectedBranchId { get; init; }

    [JsonPropertyName("side_question")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StartSideQuestionInput? SideQuestion { get; init; }

    /// <summary>Desktop-only. Create a normal branch with its first message in the send transaction.</summary>
    [JsonPropertyName("start_new_branch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StartNewBranch { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<AttachmentUploadItemRequest> Items { get; init; }
}

public sealed record AttachmentUploadItemRequest
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("media_type")]
    public string? MediaType { get; init; }

    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    [JsonPropertyName("byte_size")]
    public required long ByteSize { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

public sealed record AttachmentUploadView
{
    [JsonPropertyName("upload_id")]
    public required Guid UploadId { get; init; }

    [JsonPropertyName("expires_at")]
    public required DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<AttachmentUploadItemView> Items { get; init; }
}

public sealed record AttachmentUploadItemView
{
    [JsonPropertyName("index")]
    public required int Index { get; init; }

    [JsonPropertyName("received_bytes")]
    public required long ReceivedBytes { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }
}

public sealed record AttachmentUploadCommitRequest
{
    [JsonPropertyName("message")]
    public required SendMessageCommand Message { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<AttachmentUploadCommitItem> Items { get; init; }
}

public sealed record AttachmentUploadCommitItem
{
    [JsonPropertyName("index")]
    public required int Index { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}
