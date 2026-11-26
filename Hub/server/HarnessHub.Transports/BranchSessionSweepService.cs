using HarnessHub.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports;

/// <summary>
/// branch-sessions.md §6.3 / §6.4 / BS-7: closes every branch-capable session once at start (hub_restart), then every
/// 30 seconds expires background cards and closes idle background sessions. Runs as the local administrator (the
/// in-process default principal); failures are logged without content and retried on the next tick.
/// </summary>
internal sealed class BranchSessionSweepService(IAdminService admin, ILogger<BranchSessionSweepService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await admin.CloseBranchSessionsForRestartAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception exception) { logger.LogWarning("Branch session restart close failed: {Type}", exception.GetType().Name); }

        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await admin.SweepBranchSessionsAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception) { logger.LogWarning("Branch session sweep failed: {Type}", exception.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
