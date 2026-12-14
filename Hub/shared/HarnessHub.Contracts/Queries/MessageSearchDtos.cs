using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Queries;

/// <summary>Lightweight public-body hit, newest creation record first. No thought or attachment-name search.</summary>
public sealed record MessageSearchHitView
{
    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("thread_id")]
    public required Guid ThreadId { get; init; }

    [JsonPropertyName("parent_message_id")]
    public Guid? ParentMessageId { get; init; }

    /// <summary>True for a reply, or a root with at least one public reply at query time.</summary>
    [JsonPropertyName("has_thread")]
    public bool HasThread { get; init; }

    /// <summary>Total public replies under ThreadId, for both root and reply hits.</summary>
    [JsonPropertyName("thread_reply_count")]
    public int ThreadReplyCount { get; init; }

    [JsonPropertyName("author_agent_id")]
    public Guid? AuthorAgentId { get; init; }

    [JsonPropertyName("author_name")]
    public string? AuthorName { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>conversation-branches.md §6: search covers every branch; jump in the timeline only when this is the active branch.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("branch_title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchTitle { get; init; }

    /// <summary>Plain source excerpt, not markup to execute. At most 320 UTF-16 code units.</summary>
    [JsonPropertyName("excerpt")]
    public required string Excerpt { get; init; }

    /// <summary>UTF-16 offset within Excerpt, on a Unicode scalar boundary.</summary>
    [JsonPropertyName("match_start")]
    public required int MatchStart { get; init; }

    [JsonPropertyName("match_length")]
    public required int MatchLength { get; init; }
}

/// <summary>
/// Read-only creation-order history, independent of the live conversation. Initial window
/// includes a target and at most 20 neighbours on each side; subsequent pages are at most 50.
/// A thread pins Root separately and Items contains only that thread's replies.
/// </summary>
public sealed record MessageContextView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("target_message_id")]
    public required Guid TargetMessageId { get; init; }

    [JsonPropertyName("is_thread")]
    public required bool IsThread { get; init; }

    [JsonPropertyName("root")]
    public MessageView? Root { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<MessageView> Items { get; init; }

    [JsonPropertyName("older_cursor")]
    public string? OlderCursor { get; init; }

    [JsonPropertyName("newer_cursor")]
    public string? NewerCursor { get; init; }
}
