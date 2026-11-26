using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>A transient frame or draft snapshot of the Receiver's own isolated project browser. Not a chat attachment.</summary>
public sealed record BrowserPreviewReport
{
    public required Guid MembershipId { get; init; }
    public required Guid ReceiverInstanceId { get; init; }
    public required long Generation { get; init; }
    public Guid? WorkspaceRequestId { get; init; }
    public Guid? BranchId { get; init; }
    public required Guid PreviewId { get; init; }
    /// <summary>browser (legacy default) or web-draft; invariant for a preview ID.</summary>
    public string Kind { get; init; } = "browser";
    public required string State { get; init; }
    public required long Sequence { get; init; }
    public required string Title { get; init; }
    public required string Entry { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? FrameType { get; init; }
    public string? FrameBase64 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceTruncated { get; init; }
    public required string Action { get; init; }
}

public sealed record BrowserPreviewReportResult(bool Accepted, long Sequence);

/// <summary>Desktop-only metadata. Never includes arbitrary URLs, form values or browser credentials.</summary>
public sealed record BrowserPreviewView
{
    public required Guid PreviewId { get; init; }
    public string Kind { get; init; } = "browser";
    public required Guid MembershipId { get; init; }
    public required Guid AgentId { get; init; }
    public required string AgentName { get; init; }
    public required Guid BranchId { get; init; }
    public required long Sequence { get; init; }
    public required string Title { get; init; }
    public required string Entry { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string Action { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>Payload of a newer snapshot, visible only to the authenticated desktop.</summary>
public sealed record BrowserPreviewFrameView(BrowserPreviewView Preview, string? FrameType, string? FrameBase64)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceTruncated { get; init; }
}
