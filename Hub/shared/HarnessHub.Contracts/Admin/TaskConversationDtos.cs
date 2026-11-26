using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Admin;

public sealed record OpenTaskConversationCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("workspace_path")]
    public required string WorkspacePath { get; init; }

    /// <summary>Explicit consent to import this task's public messages only; never group history or thoughts.</summary>
    [JsonPropertyName("include_history")]
    public bool IncludeHistory { get; init; }
}

public sealed record TaskConversationCommand
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }
}

public sealed record TaskDirectoryUnavailableCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }
}
