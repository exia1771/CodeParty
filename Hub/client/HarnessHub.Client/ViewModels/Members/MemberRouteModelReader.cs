using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Read-only route model configuration for the member hover cards (receiver-route-model-settings.md §4): one
/// GetRouteModelSettingsAsync read per (membership, branch, connector), so a card can show what this conversation
/// is configured to use before the receiver reported any runtime. It never drafts or saves — the composer picker
/// owns that — and a failed or superseded read leaves the card in its "未提供" state instead of another route's values.
/// </summary>
internal sealed class MemberRouteModelReader
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly Dispatcher dispatcher;
    private readonly CancellationToken lifetime;
    private readonly object gate = new();
    private readonly Dictionary<Guid, (Guid? Branch, Guid? Connector, long Serial)> routes = [];
    private long serial;

    public MemberRouteModelReader(ServiceGateway gateway, Guid projectId, Dispatcher dispatcher, CancellationToken lifetime)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.dispatcher = dispatcher;
        this.lifetime = lifetime;
    }

    /// <summary>
    /// Reads every route that is not known yet for the shown branch. A route whose branch or connector changed is
    /// cleared first, so a card never keeps another route's configuration. <paramref name="force"/> re-reads known
    /// routes too (receiver catalog / receipt events).
    /// </summary>
    public void Refresh(IReadOnlyList<MemberViewModel> members, Guid? branch, bool force = false)
    {
        if (lifetime.IsCancellationRequested) return;
        var seen = new HashSet<Guid>();
        foreach (var member in members)
        {
            if (member.MembershipId is not { } membership) continue;
            seen.Add(membership);
            var connector = member.ParticipationConnectorId;
            bool clear;
            long read;
            lock (gate)
            {
                var known = routes.TryGetValue(membership, out var entry);
                clear = known && (entry.Branch != branch || entry.Connector != connector);
                if (known && !clear && !force) continue;
                read = ++serial;
                routes[membership] = (branch, connector, read);
            }

            // A route that moved to another branch or connector must not keep showing the previous configuration.
            if (clear) Apply(member, null);
            _ = ReadAsync(member, membership, branch, read);
        }

        lock (gate)
        {
            foreach (var stale in routes.Keys.Where(id => !seen.Contains(id)).ToArray()) routes.Remove(stale);
        }
    }

    private async Task ReadAsync(MemberViewModel member, Guid membership, Guid? branch, long read)
    {
        RouteModelSettingsView view;
        try
        {
            view = await gateway.AdminAsync(admin => admin.GetRouteModelSettingsAsync(projectId, membership, branch, lifetime));
        }
        catch (Exception)
        {
            // The card keeps its empty state; the composer picker reports its own read failures.
            return;
        }

        if (lifetime.IsCancellationRequested || !IsCurrent(membership, read)) return;
        Apply(member, view);
    }

    private bool IsCurrent(Guid membership, long read)
    {
        lock (gate) return routes.TryGetValue(membership, out var known) && known.Serial == read;
    }

    private void Apply(MemberViewModel member, RouteModelSettingsView? view)
    {
        if (dispatcher.CheckAccess())
        {
            member.UpdateRouteModelSettings(view);
            return;
        }

        dispatcher.BeginInvoke(new Action(() =>
        {
            if (!lifetime.IsCancellationRequested) member.UpdateRouteModelSettings(view);
        }));
    }
}
