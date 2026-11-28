using System.Net;
using System.Text.Json;
using HarnessHub.Application.Localization;
using HarnessHub.Contracts.Decisions;

namespace HarnessHub.Application.Decisions;

/// <summary>A registered provider owns its public descriptor, validation and protocol mapping only.</summary>
public interface IDecisionProvider
{
    DecisionProviderTypeView Descriptor { get; }
    /// <summary>Validate the supplied non-secret values. Missing required fields are checked by the service when enabled/tested.</summary>
    void ValidateValues(IReadOnlyDictionary<string, JsonElement> values);
    Task<DecisionEvaluationResult> EvaluateAsync(DecisionProviderConfiguration configuration, DecisionEvaluationRequest request, CancellationToken cancellationToken);
}

/// <summary>Internal call snapshot. Never serialized, logged, or exposed to credentials outside its provider.</summary>
public sealed class DecisionProviderConfiguration
{
    public required IReadOnlyDictionary<string, JsonElement> Values { get; init; }
    public required IReadOnlyDictionary<string, string> Secrets { get; init; }
    public required DecisionOutboundOptions Outbound { get; init; }
}

public sealed record DecisionOutboundOptions
{
    public required Guid ProviderId { get; init; }
    public required int CatalogVersion { get; init; }
    public required DecisionServerProxyView Proxy { get; init; }
    public required int TimeoutMs { get; init; }
}

/// <summary>Bounded response body and sanitized transport metadata; caller owns the request.</summary>
public sealed record DecisionHttpResponse(HttpStatusCode StatusCode, byte[] Body, TimeSpan? RetryAfter = null);

public interface IDecisionHttpTransport
{
    Task<DecisionHttpResponse> SendAsync(DecisionOutboundOptions options, HttpRequestMessage request, CancellationToken cancellationToken);
}

/// <summary>Persists encrypted data in the tenant database; the protector's long-term key is managed separately.</summary>
public interface IDecisionSecretProtector
{
    string Protect(Guid providerId, string fieldKey, string plaintext);
    string Unprotect(Guid providerId, string fieldKey, string ciphertext);
}

/// <summary>A provider/transport error containing only a stable code and safe, non-content-bearing message.</summary>
public sealed class DecisionProviderException : Exception
{
    public DecisionProviderException(string code, string message, bool retryable = false, int? retryAfterSeconds = null)
        : base(ServerText.LocalizeError(message))
    {
        Code = code;
        Retryable = retryable;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public string Code { get; }
    public bool Retryable { get; }
    public int? RetryAfterSeconds { get; }
}
