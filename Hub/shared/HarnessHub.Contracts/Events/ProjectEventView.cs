using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Events;

/// <summary>One persisted project event, addressed by the global database sequence.</summary>
public sealed record ProjectEventView
{
    [JsonPropertyName("seq")]
    public required long Seq { get; init; }

    [JsonPropertyName("event_id")]
    public required Guid EventId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("entity_id")]
    public required Guid EntityId { get; init; }

    [JsonPropertyName("entity_version")]
    public int? EntityVersion { get; init; }

    [JsonPropertyName("payload")]
    public required JsonElement Payload { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// Replays persisted events after a cursor. The database is the sole source of truth;
/// implementations may add an in-memory wake-up signal but must never skip polling.
/// </summary>
public interface IEventStreamService
{
    IAsyncEnumerable<ProjectEventView> ReadAsync(
        Guid projectId,
        long after,
        CancellationToken cancellationToken = default);
}
