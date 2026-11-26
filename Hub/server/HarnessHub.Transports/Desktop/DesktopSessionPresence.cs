using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports;

/// <summary>
/// Foreground belongs to a renewable desktop connection, rather than the service process.
/// Expiry also handles crashed clients that cannot send a final disconnect request.
/// </summary>
internal sealed class DesktopSessionPresence(
    IAdminService admin,
    IClock clock,
    ILogger<DesktopSessionPresence> logger) : BackgroundService
{
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<Guid, SessionState> sessions = [];
    private readonly HashSet<Guid> dirtyProjects = [];

    private sealed class SessionState(DateTimeOffset touchedAt)
    {
        internal DateTimeOffset TouchedAt { get; set; } = touchedAt;
        internal Dictionary<Guid, HashSet<Guid>> Projects { get; } = [];
    }

    public async Task TouchAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        RequireSession(sessionId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = clock.UtcNow;
            ExpireLocked(now);
            if (sessions.TryGetValue(sessionId, out var state)) state.TouchedAt = now;
            else sessions[sessionId] = new SessionState(now);
        }
        finally { gate.Release(); }
    }

    public async Task ReportAsync(Guid sessionId, Guid projectId, IReadOnlyList<Guid> branches,
        CancellationToken cancellationToken = default)
    {
        RequireSession(sessionId);
        if (branches is null || branches.Count > BranchSessionLimits.MaxForegroundBranches)
            throw Fail.Validation($"At most {BranchSessionLimits.MaxForegroundBranches} foreground branches.", "branch_ids");
        var next = branches.ToHashSet();
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = clock.UtcNow;
            ExpireLocked(now);
            if (!dirtyProjects.Contains(projectId) && sessions.TryGetValue(sessionId, out var unchanged) &&
                unchanged.Projects.TryGetValue(projectId, out var previous) && previous.SetEquals(next))
            {
                unchanged.TouchedAt = now;
                return;
            }
            var union = UnionLocked(projectId, sessionId, next);
            if (union.Count > BranchSessionLimits.MaxForegroundBranches)
                throw Fail.Validation($"At most {BranchSessionLimits.MaxForegroundBranches} foreground branches across desktop clients.", "branch_ids");

            // Keep both the business validation and the remembered desktop state atomic
            // with respect to other desktop reports. A failed report cannot claim presence.
            await admin.SetForegroundBranchesAsync(projectId, union.ToArray(), cancellationToken);
            if (!sessions.TryGetValue(sessionId, out var state)) sessions[sessionId] = state = new SessionState(now);
            state.TouchedAt = now;
            if (next.Count == 0) state.Projects.Remove(projectId);
            else state.Projects[projectId] = next;
            dirtyProjects.Remove(projectId);
        }
        finally { gate.Release(); }
    }

    public async Task ReleaseAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        RequireSession(sessionId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            RemoveLocked(sessionId);
            await ApplyDirtyLockedAsync(cancellationToken);
        }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await gate.WaitAsync(stoppingToken);
                try
                {
                    ExpireLocked(clock.UtcNow);
                    await ApplyDirtyLockedAsync(stoppingToken);
                }
                finally { gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void ExpireLocked(DateTimeOffset now)
    {
        foreach (var id in sessions.Where(pair => now - pair.Value.TouchedAt >= Lease).Select(pair => pair.Key).ToArray())
            RemoveLocked(id);
    }

    private void RemoveLocked(Guid sessionId)
    {
        if (sessions.Remove(sessionId, out var state)) dirtyProjects.UnionWith(state.Projects.Keys);
    }

    private HashSet<Guid> UnionLocked(Guid projectId, Guid? replacingSession = null, HashSet<Guid>? replacement = null)
    {
        var result = new HashSet<Guid>();
        foreach (var (id, state) in sessions)
        {
            if (id == replacingSession) continue;
            if (state.Projects.TryGetValue(projectId, out var branches)) result.UnionWith(branches);
        }
        if (replacement is not null) result.UnionWith(replacement);
        return result;
    }

    private async Task ApplyDirtyLockedAsync(CancellationToken cancellationToken)
    {
        foreach (var projectId in dirtyProjects.ToArray())
        {
            try
            {
                await admin.SetForegroundBranchesAsync(projectId, UnionLocked(projectId).ToArray(), cancellationToken);
                dirtyProjects.Remove(projectId);
            }
            catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
            {
                // An archived/deleted project no longer participates in idle session sweeps.
                dirtyProjects.Remove(projectId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                // Retain the dirty project and retry on the next tick; never log content.
                logger.LogWarning("Desktop foreground cleanup failed: {Type}", exception.GetType().Name);
            }
        }
    }

    private static void RequireSession(Guid sessionId)
    {
        if (sessionId == Guid.Empty) throw Fail.Validation("A desktop session identifier is required.", "desktop_session");
    }
}
