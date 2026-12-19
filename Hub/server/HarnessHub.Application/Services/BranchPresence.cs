using System.Collections.Concurrent;

namespace HarnessHub.Application.Services;

/// <summary>
/// branch-sessions.md §6.1 / BS-7: which branches desktop windows currently show, and since when each other branch has
/// been in the background. Memory only, for the lifetime of the host process (a restart closes every session anyway).
/// </summary>
internal static class BranchPresence
{
    private sealed class State
    {
        public HashSet<Guid> Foreground { get; } = [];
        public Dictionary<Guid, DateTimeOffset> BackgroundSince { get; } = [];
    }

    private static readonly ConcurrentDictionary<Guid, State> Projects = new();

    public static Guid[] Set(Guid projectId, IEnumerable<Guid> branchIds, DateTimeOffset now)
    {
        var state = Projects.GetOrAdd(projectId, _ => new State());
        lock (state)
        {
            var next = branchIds.ToHashSet();
            var entered = next.Except(state.Foreground).ToArray();
            foreach (var left in state.Foreground.Where(branch => !next.Contains(branch)).ToList())
                state.BackgroundSince[left] = now;
            foreach (var shown in next) state.BackgroundSince.Remove(shown);
            state.Foreground.Clear();
            state.Foreground.UnionWith(next);
            return entered;
        }
    }

    public static bool IsForeground(Guid projectId, Guid branchId)
    {
        if (!Projects.TryGetValue(projectId, out var state)) return false;
        lock (state) return state.Foreground.Contains(branchId);
    }

    /// <summary>When the branch last left the foreground in this process; null when it was never shown.</summary>
    public static DateTimeOffset? BackgroundSince(Guid projectId, Guid branchId)
    {
        if (!Projects.TryGetValue(projectId, out var state)) return null;
        lock (state) return state.BackgroundSince.TryGetValue(branchId, out var since) ? since : null;
    }
}
