using HarnessHub.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace HarnessHub.Transports;

/// <summary>Host lifecycle hooks for storage initialization. Kept in Transports so the host
/// does not need a direct reference to Application or Infrastructure.</summary>
public static class HarnessHubServerRuntimeExtensions
{
    public static Task InitializeHarnessHubStorageAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        return services.GetRequiredService<IStorageInitializer>().InitializeAsync(cancellationToken);
    }
}
