using HarnessHub.Transports;

namespace HarnessHub.Service;

/// <summary>
/// Initialize after the Windows service lifetime has connected to SCM, before the sweep
/// worker and HTTP listener start. This avoids doing database migration before SCM startup.
/// </summary>
internal sealed class StorageStartupService(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        services.InitializeHarnessHubStorageAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
