using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;

namespace HarnessHub.Application.Decisions;

/// <summary>Tenant-local management and explicitly requested decision calls. No task execution or receiver dependency.</summary>
public sealed partial class DecisionService
{
    private readonly IDataSessionFactory sessions;
    private readonly CommandExecutor executor;
    private readonly IPrincipalAccessor accessor;
    private readonly IClock clock;
    private readonly IDecisionSecretProtector secretProtector;
    private readonly IReadOnlyDictionary<string, IDecisionProvider> providers;
    private readonly DecisionCallLimiter limiter = new();

    public DecisionService(IDataSessionFactory sessions, CommandExecutor executor, IPrincipalAccessor accessor,
        IClock clock, IEnumerable<IDecisionProvider> providers, IDecisionSecretProtector secretProtector)
    {
        this.sessions = sessions;
        this.executor = executor;
        this.accessor = accessor;
        this.clock = clock;
        this.secretProtector = secretProtector;
        this.providers = providers.ToDictionary(provider => provider.Descriptor.TypeKey, StringComparer.Ordinal);
    }

    private void RequireAdministrator()
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Decision configuration is available only to the desktop administrator.");
    }

    private Task<CommandResult<T>> WriteAsync<T>(string operation, Guid? projectId, CommandOptions options,
        object payload, Func<CommandContext, T> action, CancellationToken cancellationToken)
        => executor.ExecuteAdminAsync(operation, projectId, options, payload, context =>
        {
            context.RequireAdmin();
            return Task.FromResult(action(context));
        }, cancellationToken: cancellationToken, authorize: context =>
        {
            context.RequireAdmin();
            return Task.CompletedTask;
        });

    private static DecisionTenantSettings? ReadSettings(IDataSession session)
        => session.QueryNoTracking<DecisionTenantSettings>().SingleOrDefault();

    private static DecisionTenantSettings WriteSettings(IDataSession session)
    {
        var state = session.Query<DecisionTenantSettings>().SingleOrDefault();
        if (state is not null) return state;
        state = DecisionTenantSettings.Create();
        session.Add(state);
        return state;
    }

    private static void RequireVersion(int expected, int actual)
    {
        if (expected < 0 || expected != actual || actual == int.MaxValue)
            throw Fail.VersionConflict(expected, actual, "decision_settings");
    }

    private static string RequiredText(string? text, string field, int max, bool allowMultiline = false)
    {
        var normalized = text?.Trim();
        if (string.IsNullOrEmpty(normalized) || normalized.Length > max ||
            normalized.Any(character => char.IsControl(character) &&
                (!allowMultiline || character is not ('\r' or '\n' or '\t'))))
            throw Fail.Validation($"The field must contain 1–{max} characters.", field);
        return normalized;
    }

    private static T StoredJson<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw ProviderFailure(BusinessErrorCodes.DecisionProviderConfigError);
        }
    }

    private IDecisionProvider ResolveProvider(string typeKey)
        => providers.TryGetValue(typeKey, out var provider) ? provider
            : throw ProviderFailure(BusinessErrorCodes.DecisionUnsupportedCapability);

    /// <summary>Never pass provider exception text, response bodies, credentials or input to the transport error envelope.</summary>
    private static BusinessException ProviderFailure(string code, bool retryable = false, int? retryAfterSeconds = null)
    {
        var message = code switch
        {
            BusinessErrorCodes.DecisionNotConfigured => "No Decision provider is active.",
            BusinessErrorCodes.DecisionUnsupportedCapability => "The active Decision provider does not support this capability.",
            BusinessErrorCodes.DecisionInvalidRequest => "The Decision provider rejected the request.",
            BusinessErrorCodes.DecisionContentBlocked => "The Decision provider blocked this content.",
            BusinessErrorCodes.DecisionProviderAuthFailed => "The Decision provider rejected its credential or permission.",
            BusinessErrorCodes.DecisionProviderConfigError => "The Decision provider configuration or protected credential is unavailable.",
            BusinessErrorCodes.DecisionRateLimited => "Decision calls are rate limited. Try again later.",
            BusinessErrorCodes.DecisionProviderUnavailable => "The Decision provider is temporarily unavailable.",
            BusinessErrorCodes.DecisionProviderTimeout => "The Decision provider request timed out.",
            BusinessErrorCodes.DecisionProxyError => "The Decision outbound proxy is unavailable or invalid.",
            BusinessErrorCodes.DecisionProviderProtocolError => "The Decision provider returned an invalid response.",
            _ => null
        };
        if (message is null)
        {
            code = BusinessErrorCodes.DecisionProviderProtocolError;
            message = "The Decision provider returned an invalid response.";
            retryable = false;
        }
        var details = retryAfterSeconds is > 0
            ? new Dictionary<string, object?> { ["retry_after_seconds"] = retryAfterSeconds.Value }
            : null;
        return new BusinessException(code, message, details, retryable);
    }

    private static BusinessException ProviderFailure(DecisionProviderException exception)
        => ProviderFailure(exception.Code, exception.Retryable, exception.RetryAfterSeconds);

    private sealed record Invocation(IDecisionProvider Provider, DecisionProviderConfiguration Configuration);
}

/// <summary>Small bounded in-memory admission guard, shared by both tools and administrator test calls in a tenant.</summary>
internal sealed class DecisionCallLimiter
{
    private const int PerAgentPerMinute = 40;
    private const int TenantPerMinute = 240;
    private const int PerAgentConcurrent = 4;
    private const int TenantConcurrent = 16;
    private readonly object gate = new();
    private readonly Queue<DateTimeOffset> tenantCalls = new();
    private readonly Dictionary<Guid, AgentCalls> agents = new();
    private int tenantActive;

    private sealed class AgentCalls
    {
        public Queue<DateTimeOffset> Calls { get; } = new();
        public int Active { get; set; }
    }

    public IDisposable Acquire(Guid agentId, DateTimeOffset now)
    {
        lock (gate)
        {
            var cutoff = now.AddMinutes(-1);
            Trim(tenantCalls, cutoff);
            foreach (var pair in agents.ToArray())
            {
                Trim(pair.Value.Calls, cutoff);
                if (pair.Value.Calls.Count == 0 && pair.Value.Active == 0) agents.Remove(pair.Key);
            }
            if (!agents.TryGetValue(agentId, out var agent))
                agents.Add(agentId, agent = new AgentCalls());
            if (tenantCalls.Count >= TenantPerMinute || agent.Calls.Count >= PerAgentPerMinute ||
                tenantActive >= TenantConcurrent || agent.Active >= PerAgentConcurrent)
            {
                var retry = 1;
                if (tenantCalls.Count >= TenantPerMinute && tenantCalls.TryPeek(out var tenantOldest))
                    retry = Math.Max(retry, (int)Math.Ceiling((tenantOldest.AddMinutes(1) - now).TotalSeconds));
                if (agent.Calls.Count >= PerAgentPerMinute && agent.Calls.TryPeek(out var agentOldest))
                    retry = Math.Max(retry, (int)Math.Ceiling((agentOldest.AddMinutes(1) - now).TotalSeconds));
                throw new BusinessException(BusinessErrorCodes.DecisionRateLimited, "Decision call limit reached.",
                    new Dictionary<string, object?> { ["retry_after_seconds"] = retry }, retryable: true);
            }
            tenantCalls.Enqueue(now);
            agent.Calls.Enqueue(now);
            tenantActive++;
            agent.Active++;
            return new Lease(this, agentId);
        }
    }

    private static void Trim(Queue<DateTimeOffset> queue, DateTimeOffset cutoff)
    {
        while (queue.TryPeek(out var value) && value <= cutoff) queue.Dequeue();
    }

    private void Release(Guid agentId)
    {
        lock (gate)
        {
            tenantActive--;
            if (agents.TryGetValue(agentId, out var agent)) agent.Active--;
        }
    }

    private sealed class Lease(DecisionCallLimiter owner, Guid agentId) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(agentId);
        }
    }
}
