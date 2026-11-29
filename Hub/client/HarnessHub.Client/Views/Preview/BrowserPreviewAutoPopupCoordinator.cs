using System.Windows;
using HarnessHub.Client.Data;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Preview;

/// <summary>
/// Tracks Browser Use <c>browser_open</c> previews per (scope, generation, project, branch)
/// so new previews auto-open the non-modal observer window once without stealing focus on frames/reconnects,
/// while respecting user dismissal and feature/branch boundaries.
/// </summary>
internal static class BrowserPreviewAutoPopupCoordinator
{
    private readonly record struct ScopeKey(object ScopeIdentity, long Generation, Guid ProjectId, Guid BranchId);

    private sealed class ScopeState
    {
        public HashSet<Guid> AutoHandled { get; } = [];
        public HashSet<Guid> Dismissed { get; } = [];
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<ScopeKey, ScopeState> Scopes = [];

    /// <summary>Optional test seam to intercept auto-popup openings.</summary>
    internal static Action<IBrowserPreviewSource, Guid, Guid, string, Guid, Window?>? OpenOverride { get; set; }

    public static void MarkDismissed(object scopeIdentity, long generation, Guid projectId, Guid branchId, IEnumerable<Guid> previewIds)
    {
        lock (Gate)
        {
            var state = GetOrAddLocked(new ScopeKey(scopeIdentity, generation, projectId, branchId));
            foreach (var id in previewIds)
            {
                if (id == Guid.Empty) continue;
                state.Dismissed.Add(id);
                state.AutoHandled.Add(id);
            }
        }
    }

    public static Guid? Observe(
        IBrowserPreviewSource source,
        Guid projectId,
        Guid branchId,
        string conversation,
        IReadOnlyList<BrowserPreviewView> rows,
        Window? owner)
    {
        var eligible = rows
            .Where(row => row.Kind == "browser" && row.BranchId == branchId)
            .OrderByDescending(row => row.UpdatedAt)
            .ToArray();
        if (eligible.Length == 0) return null;

        Guid? toOpen = null;
        lock (Gate)
        {
            var state = GetOrAddLocked(new ScopeKey(source.ScopeIdentity, source.Generation, projectId, branchId));
            foreach (var row in eligible)
            {
                if (state.Dismissed.Contains(row.PreviewId) || state.AutoHandled.Contains(row.PreviewId))
                    continue;
                state.AutoHandled.Add(row.PreviewId);
                toOpen ??= row.PreviewId;
            }
        }

        if (toOpen is not { } previewId) return null;

        if (OpenOverride is { } opener)
            opener(source, projectId, branchId, conversation, previewId, owner);
        else
            BrowserPreviewWindow.OpenAutoPopupWithSource(source, projectId, branchId, conversation, previewId, owner);

        return previewId;
    }

    internal static void ResetForTests()
    {
        lock (Gate) Scopes.Clear();
    }

    private static ScopeState GetOrAddLocked(ScopeKey key)
    {
        if (!Scopes.TryGetValue(key, out var state))
        {
            if (Scopes.Count >= 64) Scopes.Clear();
            state = new ScopeState();
            Scopes[key] = state;
        }
        return state;
    }
}
