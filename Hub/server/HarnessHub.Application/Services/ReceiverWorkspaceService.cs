using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Events;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>A lightweight read of desired sessions; a failed or obsolete native session must still discover its replacement.</summary>
public sealed class ReceiverWorkspaceService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock, IEventNotifier notifier, ReceiverInboxNotifier inboxNotifier,
    ReceiverModelCatalogRefresh modelCatalogRefresh) : IReceiverWorkspaceService
{
    public IAsyncEnumerable<ReceiverWorkspaceEvent> ReadAsync(Guid receiverInstanceId, bool includeInboxWake,
        CancellationToken cancellationToken = default) => ReadAsync(receiverInstanceId, includeInboxWake, false, cancellationToken);

    public async IAsyncEnumerable<ReceiverWorkspaceEvent> ReadAsync(Guid receiverInstanceId, bool includeInboxWake, bool includeNativePrewarm,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Subscribe before the first read: a commit during that read remains queued for the next pass.
        using var subscription = notifier.Subscribe(EventNotifier.ReceiverWorkspaceChannel);
        var principal = includeInboxWake || includeNativePrewarm ? await RequireReceiverAsync(receiverInstanceId, cancellationToken) : null;
        using var inbox = principal?.ConnectorId is { } connectorId ? inboxNotifier.Subscribe(connectorId, includeInboxWake, includeNativePrewarm) : null;
        var current = await GetAsync(receiverInstanceId, cancellationToken);
        var previous = JsonSerializer.Serialize(current, HarnessJson.Options);
        yield return new ReceiverWorkspaceEvent.Intents(current);

        Task<bool>? controlReady = null;
        Task<bool>? inboxReady = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            controlReady ??= subscription.Reader.WaitToReadAsync(cancellationToken).AsTask();
            inboxReady ??= inbox?.WaitToReadAsync(cancellationToken).AsTask();
            using var heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var heartbeat = Task.Delay(TimeSpan.FromSeconds(15), heartbeatCancellation.Token);
            var ready = inboxReady is null
                ? await Task.WhenAny(controlReady, heartbeat)
                : await Task.WhenAny(controlReady, inboxReady, heartbeat);
            heartbeatCancellation.Cancel();

            if (controlReady.IsCompleted)
            {
                if (!await controlReady) yield break;
                controlReady = null;
                while (subscription.Reader.TryRead(out _)) { }
                current = await GetAsync(receiverInstanceId, cancellationToken);
                var signature = JsonSerializer.Serialize(current, HarnessJson.Options);
                if (signature != previous)
                {
                    previous = signature;
                    yield return new ReceiverWorkspaceEvent.Intents(current);
                }
            }

            if (inboxReady?.IsCompleted == true)
            {
                if (!await inboxReady) yield break;
                inboxReady = null;
                var (projects, hints) = inbox!.Drain();
                if (projects.Length != 0)
                    foreach (var projectId in await ReadInboxWakeProjectsAsync(receiverInstanceId, projects, cancellationToken))
                        yield return new ReceiverWorkspaceEvent.InboxWake(projectId);
                if (hints.Length != 0)
                    foreach (var hint in await ReadPrewarmAsync(receiverInstanceId, hints, cancellationToken))
                        yield return hint;
            }

            if (ready == heartbeat)
            {
                // Heartbeats check security and the lease only; workspace state is read on notifications.
                principal = await RequireReceiverAsync(receiverInstanceId, cancellationToken);
                await using var session = await sessions.BeginReadAsync(cancellationToken);
                RequireLease(session, principal.ConnectorId!.Value, receiverInstanceId);
            }
        }
    }

    // Hints are advisory, including for closed or never-opened branches. Never reconcile or activate a route here.
    private async Task<List<ReceiverWorkspaceEvent.NativePrewarm>> ReadPrewarmAsync(Guid instanceId,
        ReceiverInboxNotifier.Prewarm[] hints, CancellationToken cancellationToken)
    {
        var principal = await RequireReceiverAsync(instanceId, cancellationToken);
        var connectorId = principal.ConnectorId!.Value;
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireLease(session, connectorId, instanceId);
        var result = new List<ReceiverWorkspaceEvent.NativePrewarm>();
        foreach (var group in hints.Where(h => principal.CanAccess(h.ProjectId)).GroupBy(h => h.ProjectId))
        {
            var projectId = group.Key;
            var project = session.QueryNoTracking<Project>().SingleOrDefault(p => p.Id == projectId && p.ArchivedAt == null);
            if (project is null || project.TaskArchivedAt != null) continue;
            if (project.GroupProjectId is { } parent && (!principal.CanAccess(parent) ||
                !session.QueryNoTracking<Project>().Any(p => p.Id == parent && p.ArchivedAt == null) ||
                !session.QueryNoTracking<ProjectMember>().Any(m => m.ProjectId == parent && m.AgentId == principal.AgentId)))
                continue;

            var members = session.QueryNoTracking<ProjectMember>()
                .Where(m => m.ProjectId == projectId && m.ScopeBranchId == null && m.ParticipationConnectorId != null).ToList();
            var member = members.SingleOrDefault(m => m.AgentId == principal.AgentId && m.ParticipationConnectorId == connectorId);
            if (member is null) continue;
            var ids = group.Where(h => h.MembershipId == member.MembershipId && h.Revision == member.ReceiverRoutingRevision)
                .Select(h => h.BranchId).ToArray();
            var branches = session.QueryNoTracking<ConversationBranch>()
                .Where(b => b.ProjectId == projectId && b.DeletedAt == null && ids.Contains(b.BranchId)).ToList();
            foreach (var branch in branches)
            {
                // Avoid starting every receiver when a group has no unambiguous target.
                var target = project.IsDirect ? project.DirectAgentId :
                    branch.IsSideQuestion ? branch.SideQuestionRecipientAgentId :
                    project.IsTaskConversation ? session.QueryNoTracking<TaskItem>().Where(t => t.Id == project.RootTaskId)
                        .Select(t => t.OwnerAgentId).SingleOrDefault() :
                    members.Count == 1 ? member.AgentId : (Guid?)null;
                if (target != member.AgentId || !BranchPresence.IsForeground(projectId, branch.BranchId)) continue;
                if (branch.BranchId != BranchSessions.BaseBranch(member, project) &&
                    (!session.QueryNoTracking<ReceiverReport>().Any(r => r.ProjectId == projectId && r.MembershipId == member.MembershipId &&
                        r.ConnectorId == connectorId && r.ReceiverInstanceId == instanceId && r.StoppedAt == null) ||
                     !BranchSessions.Supports(session, member))) continue;

                if (member.ReceiverRoutingAutomatic)
                {
                    var candidates = ConversationReceivers.Candidates(session, member.AgentId);
                    var online = ConversationReceivers.OnlineConnectors(session, candidates.Select(c => c.Id).ToArray(), clock.UtcNow);
                    if (ConversationReceivers.Resolve(project, branch, candidates, online).Connector?.Id != connectorId) continue;
                }
                else if (!MemberConnectorWorkspaces.IsBranchWorkspaceReady(session, project, member, branch)) continue;
                result.Add(new(projectId, member.MembershipId, branch.BranchId));
            }
        }
        return result;
    }

    private async Task<Guid[]> ReadInboxWakeProjectsAsync(Guid receiverInstanceId, Guid[] projects, CancellationToken cancellationToken)
    {
        var principal = await RequireReceiverAsync(receiverInstanceId, cancellationToken);
        var connectorId = principal.ConnectorId!.Value;
        var allowed = projects.Where(principal.CanAccess).ToArray();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireLease(session, connectorId, receiverInstanceId);
        return session.QueryNoTracking<ProjectMember>().Where(member =>
            member.AgentId == principal.AgentId && member.ParticipationConnectorId == connectorId && allowed.Contains(member.ProjectId))
            .Select(member => member.ProjectId).ToArray();
    }

    public async Task<ReceiverWorkspaceIntentsView> GetAsync(Guid receiverInstanceId, CancellationToken cancellationToken = default)
    {
        var principal = await RequireReceiverAsync(receiverInstanceId, cancellationToken);
        var connectorId = principal.ConnectorId!.Value;
        var agentId = principal.AgentId!.Value;

        await using (var readSession = await sessions.BeginReadAsync(cancellationToken))
        {
            RequireLease(readSession, connectorId, receiverInstanceId);
            var (view, needsWrite) = EvaluateWorkspaceIntents(
                readSession, connectorId, agentId, receiverInstanceId, principal.AllowedProjectIds, reconcileWrites: false);
            if (!needsWrite) return view!;
        }

        // Materializing an already authorized durable policy may restore an intent
        // cleared by connector replacement. Acquire the write transaction first, then
        // revalidate auth, lease, and control state under the write lock before persisting.
        await using var writeSession = await sessions.BeginWriteAsync(cancellationToken);
        principal = await RequireReceiverAsync(receiverInstanceId, cancellationToken);
        connectorId = principal.ConnectorId!.Value;
        agentId = principal.AgentId!.Value;
        RequireLease(writeSession, connectorId, receiverInstanceId);

        var (writeView, persistedChanges) = EvaluateWorkspaceIntents(
            writeSession, connectorId, agentId, receiverInstanceId, principal.AllowedProjectIds, reconcileWrites: true);
        if (persistedChanges)
        {
            await writeSession.SaveChangesAsync(cancellationToken);
            await writeSession.CommitAsync(cancellationToken);
        }

        return writeView!;
    }

    private (ReceiverWorkspaceIntentsView? View, bool NeedsOrAppliedWrite) EvaluateWorkspaceIntents(
        IDataSession session,
        Guid connectorId,
        Guid agentId,
        Guid receiverInstanceId,
        IReadOnlySet<Guid> allowedProjectIds,
        bool reconcileWrites)
    {
        var allowed = allowedProjectIds.ToArray();
        var members = reconcileWrites ? session.Query<ProjectMember>() : session.QueryNoTracking<ProjectMember>();
        var projects = reconcileWrites ? session.Query<Project>() : session.QueryNoTracking<Project>();
        var branchSessions = reconcileWrites ? session.Query<BranchSession>() : session.QueryNoTracking<BranchSession>();

        var routes = (from member in members
                      join project in projects on member.ProjectId equals project.Id
                      where member.AgentId == agentId && member.ParticipationConnectorId == connectorId &&
                          allowed.Contains(project.Id) && project.ArchivedAt == null
                      select new { Member = member, Project = project }).ToList();
        // Recheck task parents in this transaction; a child cannot outlive its parent membership or scope.
        var parentIds = routes.Where(row => row.Project.GroupProjectId != null).Select(row => row.Project.GroupProjectId!.Value).Distinct().ToArray();
        var liveParents = (from member in session.QueryNoTracking<ProjectMember>()
                           join project in session.QueryNoTracking<Project>() on member.ProjectId equals project.Id
                           where member.AgentId == agentId && parentIds.Contains(project.Id) && allowed.Contains(project.Id) && project.ArchivedAt == null
                           select project.Id).ToHashSet();
        var visible = routes.Where(row => row.Project.GroupProjectId is not { } parentId || liveParents.Contains(parentId)).ToList();
        // branch-sessions.md §8: each open session of a route is its own item; a closed one is left out (suspend).
        var membershipIds = visible.Select(row => row.Member.MembershipId).ToArray();
        var projectIds = visible.Select(row => row.Project.Id).ToArray();
        var liveBranches = session.QueryNoTracking<ConversationBranch>()
            .Where(branch => projectIds.Contains(branch.ProjectId) && branch.DeletedAt == null)
            .Select(branch => branch.BranchId).ToHashSet();
        var rows = branchSessions
            .Where(item => membershipIds.Contains(item.MembershipId) && item.ConnectorId == connectorId && item.SessionClosedAt == null)
            .ToList().ToLookup(item => (item.ProjectId, item.MembershipId));
        var items = new List<ReceiverWorkspaceIntentView>();
        var mutated = false;
        foreach (var row in visible.OrderBy(row => row.Project.Id).ThenBy(row => row.Member.MembershipId))
        {
            var baseBranchId = BranchSessions.BaseBranch(row.Member, row.Project);
            if (reconcileWrites)
            {
                mutated |= BranchPermissionPolicies.Reconcile(session, row.Member, baseBranchId);
            }
            else if (BranchPermissionPolicies.NeedsReconcile(session, row.Member, baseBranchId))
            {
                return (null, true);
            }

            if (BranchSessions.IsOpen(row.Member) && liveBranches.Contains(baseBranchId))
                items.Add(new ReceiverWorkspaceIntentView
                {
                    ProjectId = row.Project.Id, MembershipId = row.Member.MembershipId,
                    Workspace = WorkspaceBindings.ToView(session, row.Member, row.Project),
                    BrowserSites = BrowserSitePolicies.ToView(row.Project.Id, row.Member.MembershipId, baseBranchId, row.Member)
                });
            if (row.Member.ScopeBranchId is not null) continue;
            foreach (var branch in rows[(row.Project.Id, row.Member.MembershipId)].Where(branch => liveBranches.Contains(branch.BranchId)).OrderBy(item => item.BranchId))
            {
                if (reconcileWrites)
                {
                    mutated |= BranchPermissionPolicies.Reconcile(session, branch, branch.BranchId);
                }
                else if (BranchPermissionPolicies.NeedsReconcile(session, branch, branch.BranchId))
                {
                    return (null, true);
                }

                items.Add(new ReceiverWorkspaceIntentView
                {
                    ProjectId = row.Project.Id, MembershipId = row.Member.MembershipId,
                    Workspace = WorkspaceBindings.ToView(session, row.Member, branch, row.Project),
                    BrowserSites = BrowserSitePolicies.ToView(row.Project.Id, row.Member.MembershipId, branch.BranchId, branch)
                });
            }
        }
        var modelRevision = session.QueryNoTracking<ReceiverModelSettings>()
            .Where(setting => setting.ConnectorId == connectorId).Select(setting => (long?)setting.Revision).SingleOrDefault() ?? 0;
        var routeModelRevisions = session.QueryNoTracking<BranchRouteModelSetting>()
            .Where(setting => setting.ConnectorId == connectorId && membershipIds.Contains(setting.MembershipId))
            .OrderBy(setting => setting.MembershipId).ThenBy(setting => setting.BranchId)
            .Select(setting => new { setting.MembershipId, setting.BranchId, setting.Revision }).ToArray();
        // Send only a change hint within the receiver lease. The sync endpoint still vets intents and receipts.
        var modelVersion = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { modelRevision, routeModelRevisions })));
        var view = new ReceiverWorkspaceIntentsView
        {
            ConnectorId = connectorId,
            ReceiverInstanceId = receiverInstanceId,
            Workspaces = items,
            ModelSettingsVersion = modelVersion,
            ModelCatalogRefreshId = modelCatalogRefresh.RequestedId(connectorId, receiverInstanceId)
        };
        return (view, mutated);
    }

    private async Task<ExecutionPrincipal> RequireReceiverAsync(Guid receiverInstanceId, CancellationToken cancellationToken)
    {
        if (receiverInstanceId == Guid.Empty) throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.IsAdmin || principal.ConnectorId is null || principal.AgentId is null)
            throw Fail.Forbidden("Workspace intents are available only to the selected receiver connector.");
        return principal;
    }

    private void RequireLease(IDataSession session, Guid connectorId, Guid receiverInstanceId)
    {
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == connectorId);
        if (lease?.IsHeldBy(receiverInstanceId, clock.UtcNow) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Workspace intents require the current live receiver lease.");
    }
}
