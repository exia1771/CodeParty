using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Commands;

/// <summary>Per-call options supplied by the caller. The idempotency key is mandatory.</summary>
public sealed record CommandOptions
{
    [JsonPropertyName("idempotency_key")]
    public required string IdempotencyKey { get; init; }
}

public sealed record CommandResult<T>
{
    [JsonPropertyName("request_id")]
    public required string RequestId { get; init; }

    [JsonPropertyName("command_id")]
    public required Guid CommandId { get; init; }

    [JsonPropertyName("data")]
    public required T Data { get; init; }

    /// <summary>Highest project event sequence produced by this command, or 0.</summary>
    [JsonPropertyName("event_cursor")]
    public long EventCursor { get; init; }
}

public sealed record CommandErrorBody
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("details")]
    public IReadOnlyDictionary<string, object?>? Details { get; init; }

    [JsonPropertyName("retryable")]
    public bool Retryable { get; init; }
}

public sealed record CommandErrorResponse
{
    [JsonPropertyName("request_id")]
    public required string RequestId { get; init; }

    [JsonPropertyName("error")]
    public required CommandErrorBody Error { get; init; }
}
