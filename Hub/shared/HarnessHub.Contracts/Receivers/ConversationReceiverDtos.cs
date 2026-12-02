using System.Text.Json.Serialization;
using HarnessHub.Contracts.Admin;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Desired receiver for this friend's membership in the chat. Explicit paths apply to this member's selected receiver.</summary>
public sealed record SetConversationReceiverCommand
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("expected_revision")] public required long ExpectedRevision { get; init; }
    [JsonPropertyName("automatic")] public required bool Automatic { get; init; }
    [JsonPropertyName("connector_id")] public Guid? ConnectorId { get; init; }
    [JsonPropertyName("branch_id")] public Guid? BranchId { get; init; }

    [JsonPropertyName("workspace_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspacePath { get; init; }

    [JsonPropertyName("use_default_workspace")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UseDefaultWorkspace { get; init; }
}

/// <summary>Desktop-only receiver choices and the result of matching the current folder.</summary>
public sealed record ConversationReceiverView
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("revision")] public required long Revision { get; init; }
    [JsonPropertyName("automatic")] public required bool Automatic { get; init; }
    [JsonPropertyName("connector_id")] public Guid? ConnectorId { get; init; }
    [JsonPropertyName("connectors")] public required IReadOnlyList<ConnectorView> Connectors { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }

    [JsonPropertyName("branch_workspace_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchWorkspacePath { get; init; }

    [JsonPropertyName("connector_workspaces")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<Guid, string>? ConnectorWorkspaces { get; init; }
}
