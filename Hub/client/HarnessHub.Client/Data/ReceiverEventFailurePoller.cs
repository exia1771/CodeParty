using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>Desktop-only retry records, bound to the viewed branch and current connection generation.</summary>
public sealed class ReceiverEventFailurePoller : IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly GroupViewModel group;
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private bool paused = true, busy;
    private int generation;
    private int failures;
    private int skip;
    private Guid? ShownBranch => group.PinnedBranchId ?? group.Branches?.ViewedBranchId;
    public ReceiverEventFailurePoller(ServiceGateway gateway, Guid projectId, GroupViewModel group, Dispatcher dispatcher)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.group = group;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => _ = RefreshAsync();
    }
    public void Restart()
    {
        generation++;
        failures = skip = 0;
        group.ReceiverFailures.Clear();
        if (!paused) _ = RefreshAsync();
    }
    public void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        generation++;
        if (paused) timer.Stop();
        else { timer.Start(); _ = RefreshAsync(); }
    }
    private async Task RefreshAsync()
    {
        if (paused || busy || lifetime.IsCancellationRequested) return;
        if (skip > 0) { skip--; return; }
        busy = true;
        var version = generation;
        var branch = ShownBranch;
        var connection = gateway.Generation;
        try
        {
            var list = await gateway.AdminAsync(admin => admin.GetReceiverEventFailuresAsync(projectId, branch, lifetime.Token));
            if (version != generation || lifetime.IsCancellationRequested || branch != ShownBranch || connection != gateway.Generation) return;
            failures = skip = 0;
            group.ReceiverFailures.Apply(list.Where(item => branch is null || item.BranchId == branch).ToArray(), RetryAsync);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // Older services and transient errors retain the last known records; no fabricated retry state.
            if (version == generation)
            {
                skip = failures = Math.Min(failures + 1, 20);
                group.ReceiverFailures.NoteUnavailable();
            }
        }
        finally
        {
            busy = false;
            if (version != generation && !paused && !lifetime.IsCancellationRequested) _ = RefreshAsync();
        }
    }
    private async Task RetryAsync(ReceiverEventFailureRow row)
    {
        var view = row.View;
        if (paused || lifetime.IsCancellationRequested || ShownBranch is { } shown && view.BranchId != shown
            || view.ExpectedReceiverInstanceId is not { } instance) return;
        var version = generation;
        var connection = gateway.Generation;
        var command = new RetryReceiverEventCommand
        {
            FailureId = view.FailureId, ExpectedConnectorId = view.ExpectedConnectorId,
            ExpectedReceiverInstanceId = instance, ExpectedGeneration = view.ExpectedGeneration
        };
        var result = await gateway.AdminAsync(admin => admin.RetryReceiverEventAsync(projectId, command,
            new CommandOptions { IdempotencyKey = row.RetryKey }));
        if (version == generation && connection == gateway.Generation && !lifetime.IsCancellationRequested) row.Apply(result.Data);
    }
    public void Dispose()
    {
        lifetime.Cancel();
        generation++;
        timer.Stop();
        group.ReceiverFailures.Clear();
    }
}
