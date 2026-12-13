using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Commands;

/// <summary>Transaction-scoped context handed to one command body.</summary>
public sealed class CommandContext
{
    private readonly List<EventRecord> events = new();
    private readonly List<(EventRecord Event, Guid Recipient, Guid? MembershipId, Guid? ConnectorId)> inbox = new();
    private readonly HashSet<(Guid ConnectorId, Guid ProjectId)> inboxWakes = new();
    private readonly Dictionary<(Guid ProjectId, Guid AgentId), ProjectMember?> selectedRecipients = new();
    private readonly Dictionary<EventRecord, Guid> eventBranches = new(ReferenceEqualityComparer.Instance);

    internal CommandContext(
        IDataSession session,
        ExecutionPrincipal principal,
        Guid? projectId,
        DateTimeOffset now,
        Guid commandId,
        string requestId)
    {
        Session = session;
        Principal = principal;
        ProjectId = projectId;
        Now = now;
        CommandId = commandId;
        RequestId = requestId;
    }

    public IDataSession Session { get; }

    public ExecutionPrincipal Principal { get; }

    public Guid? ProjectId { get; }

    public DateTimeOffset Now { get; }

    public Guid CommandId { get; }

    public string RequestId { get; }

    public IReadOnlyList<EventRecord> Events => events;
    internal IReadOnlyCollection<(Guid ConnectorId, Guid ProjectId)> InboxWakes => inboxWakes;

    /// <summary>
    /// branch-sessions.md §4: the branch this command writes into. Set from a harness output's source event (output
    /// fence) or by the command (desktop target / a harness's explicit open branch); null = the primary branch.
    /// </summary>
    public Guid? Branch { get; internal set; }

    /// <summary>
    /// branch-sessions.md §4.2 / §4.4, right after the event is emitted (before anything is saved): tags its inbox
    /// entries with the branch and, for each automatic-participation recipient, opens that branch's session
    /// (<paramref name="activate"/>) or keeps the entry only where the route can run that branch. A route whose receiver
    /// cannot run several branches gets no entry outside its base branch. Manual members keep every entry.
    /// </summary>
    public void DeliverInBranch(EventRecord record, Project project, Guid branchId, bool activate = true)
    {
        if (!events.Contains(record)) throw new InvalidOperationException("Only an event of this command can be delivered.");
        eventBranches[record] = branchId;
        foreach (var target in inbox.Where(item => ReferenceEquals(item.Event, record)).ToList())
        {
            var member = Session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == project.Id && item.AgentId == target.Recipient);
            if (target.ConnectorId is null) selectedRecipients[(project.Id, target.Recipient)] = member;
            if (member?.ParticipationConnectorId is null) continue;
            var deliverable = activate
                ? Services.BranchSessions.Activate(this, member, project, branchId) is not null
                : Services.BranchSessions.CanDeliver(Session, member, project, branchId);
            if (!deliverable) inbox.Remove(target);
        }
    }

    internal bool HasDelivery(EventRecord record, Guid recipient) =>
        inbox.Any(item => ReferenceEquals(item.Event, record) && item.Recipient == recipient);

    /// <summary>Task work needs more than chat / review; a restricted participant cannot inherit it from ownership.</summary>
    public bool HasTaskParticipation =>
        Principal.IsAdmin ||
        Principal.Permissions.Any(permission => permission is
            "runs.execute" or "tasks.create" or "tasks.delegate" or "tasks.control" or "tasks.finalize");

    public void RequirePermission(string permission)
    {
        if (!Principal.HasPermission(permission))
        {
            throw Fail.Forbidden($"The authenticated member lacks {permission}.");
        }
    }

    public void RequireAdmin()
    {
        if (!Principal.IsAdmin)
        {
            throw Fail.Forbidden("This action is only available to the local administrator.");
        }
    }

    public void RequireOwnerOrAdmin(TaskItem task)
    {
        if (Principal.IsAdmin)
        {
            return;
        }

        if (task.OwnerAgentId is null || task.OwnerAgentId != Principal.AgentId)
        {
            throw Fail.Forbidden("Only the task owner or the local administrator may perform this action.");
        }

        if (!HasTaskParticipation)
        {
            throw Fail.Forbidden(
                "The task owner no longer has execution or task-coordination permission for this action.");
        }
    }

    public void RequireTaskOwnerOrPermission(TaskItem task, string permission, string message)
    {
        if (Principal.IsAdmin)
        {
            return;
        }

        var isOwner = task.OwnerAgentId is not null && task.OwnerAgentId == Principal.AgentId;
        if ((isOwner && HasTaskParticipation) || Principal.HasPermission(permission))
        {
            return;
        }

        throw Fail.Forbidden(message);
    }

    public EventRecord Emit(
        string type,
        Guid entityId,
        int? entityVersion,
        object payload,
        params Guid[] notify)
    {
        if (ProjectId is null)
        {
            throw new InvalidOperationException("Project-scoped events require a project id.");
        }

        return EmitFor(ProjectId.Value, type, entityId, entityVersion, payload, notify);
    }

    /// <summary>Emits an event for a project created inside this same transaction.</summary>
    public EventRecord EmitFor(
        Guid projectId,
        string type,
        Guid entityId,
        int? entityVersion,
        object payload,
        params Guid[] notify)
    {
        var record = EventRecord.Create(
            Guid.NewGuid(),
            projectId,
            type,
            entityId,
            entityVersion,
            JsonSerializer.Serialize(payload, HarnessJson.Options),
            CommandId,
            Now);

        Session.Add(record);
        events.Add(record);
        foreach (var recipient in notify.Distinct())
        {
            if (recipient != Guid.Empty)
            {
                inbox.Add((record, recipient, null, null));
            }
        }

        return record;
    }

    /// <summary>Persists an opt-in delivery against the route that was selected at send time.</summary>
    public void NotifyAmbient(EventRecord record, Guid recipient, Guid membershipId, Guid connectorId)
    {
        if (!events.Contains(record) || recipient == Guid.Empty || membershipId == Guid.Empty || connectorId == Guid.Empty)
            throw new InvalidOperationException("An ambient delivery requires a current event and complete route.");
        inbox.Add((record, recipient, membershipId, connectorId));
    }

    internal async Task<long> FlushEventsAsync(CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return 0;
        }

        await Session.SaveChangesAsync(cancellationToken);

        var pending = inbox.DistinctBy(item => (item.Recipient, item.Event.Seq)).ToArray();
        var unresolved = pending.Where(item => item.ConnectorId is null &&
            !selectedRecipients.ContainsKey((item.Event.ProjectId, item.Recipient))).ToArray();
        if (unresolved.Length > 0)
        {
            var projects = unresolved.Select(item => item.Event.ProjectId).Distinct().ToArray();
            var agents = unresolved.Select(item => item.Recipient).Distinct().ToArray();
            foreach (var member in Session.QueryNoTracking<ProjectMember>()
                .Where(member => projects.Contains(member.ProjectId) && agents.Contains(member.AgentId)))
                selectedRecipients.TryAdd((member.ProjectId, member.AgentId), member);
        }
        foreach (var (eventRecord, recipient, membershipId, connectorId) in pending)
        {
            Session.Add(InboxEntry.Create(Guid.NewGuid(), recipient, eventRecord.Seq, membershipId, connectorId,
                eventBranches.TryGetValue(eventRecord, out var branchId) ? branchId : null));
            if ((connectorId ?? selectedRecipients.GetValueOrDefault((eventRecord.ProjectId, recipient))?.ParticipationConnectorId) is { } receiver)
                inboxWakes.Add((receiver, eventRecord.ProjectId));
        }

        if (pending.Length > 0)
        {
            await Session.SaveChangesAsync(cancellationToken);
        }

        return events.Max(item => item.Seq);
    }
}
