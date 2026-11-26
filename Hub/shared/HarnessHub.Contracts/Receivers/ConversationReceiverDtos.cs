using System.Text.Json.Serialization;
using HarnessHub.Contracts.Admin;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Desired receiver for this friend's membership in the chat. The branch supplies the current folder.</summary>
public sealed record SetConversationReceiverCommand
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("expected_revision")] public required long ExpectedRevision { get; init; }
    [JsonPropertyName("automatic")] public required bool Automatic { get; init; }
    [JsonPropertyName("connector_id")] public Guid? ConnectorId { get; init; }
    [JsonPropertyName("branch_id")] public Guid? BranchId { get; init; }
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
}
