using System.Text.Json;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task SetForegroundBranchesAsync(Guid projectId, IReadOnlyList<Guid> branchIds, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        if (branchIds is null || branchIds.Count > BranchSessionLimits.MaxForegroundBranches)
            throw Fail.Validation($"At most {BranchSessionLimits.MaxForegroundBranches} foreground branches.", "branch_ids");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        var entered = BranchPresence.Set(projectId, branchIds, clock.UtcNow);
        if (entered.Length == 0 || !inboxNotifier.HasPrewarmSubscribers) return;

        // The stream rechecks the route and visibility before sending. Do no workspace or session work here.
        var routes = session.QueryNoTracking<ProjectMember>()
            .Where(member => member.ProjectId == projectId && member.ScopeBranchId == null && member.ParticipationConnectorId != null)
            .Select(member => new { member.ParticipationConnectorId, member.MembershipId, member.ReceiverRoutingRevision }).ToArray();
        foreach (var route in routes)
            inboxNotifier.NotifyPrewarm(route.ParticipationConnectorId!.Value, projectId, route.MembershipId, route.ReceiverRoutingRevision, entered);
    }

    public async Task<BranchSessionListView> GetBranchSessionsAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        var project = session.QueryNoTracking<Project>().Single(item => item.Id == projectId);
        return BranchSessionProjections.List(session, project, clock.UtcNow, includeDesktopDetails: true);
    }

    /// <summary>
    /// §6.4 then §6.3 for every open session of a branch-capable route (base sessions of routes without the capability never
    /// close): pending cards of a background session expire after 10 minutes, then a background session idle for the
    /// group's threshold closes.
    /// </summary>
    public async Task<BranchSessionSweepResult> SweepBranchSessionsAsync(CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        var closed = 0;
        var expired = 0;
        await executor.ExecuteSystemAsync(context =>
        {
            var now = context.Now;
            foreach (var (project, member, route, branchId) in OpenSessions(context))
            {
                if (BranchPresence.IsForeground(project.Id, branchId)) continue;
                var backgroundSince = BranchPresence.BackgroundSince(project.Id, branchId);

                // §6.4: pending approvals / questions of this session expire after 10 minutes in the background.
                var pending = (from card in context.Session.Query<Interaction>()
                               join message in context.Session.Query<Message>() on card.MessageId equals message.Id
                               where card.ProjectId == project.Id && card.MembershipId == member.MembershipId &&
                                   card.RequesterConnectorId == member.ParticipationConnectorId && card.State == "pending" &&
                                   message.BranchId == branchId
                               select card).ToList();
                var stillPending = false;
                var rejectedNow = false;
                foreach (var card in pending)
                {
                    var since = Max(card.CreatedAt, backgroundSince) ?? card.CreatedAt;
                    if (now - since < BranchSessionLimits.BackgroundInteractionTimeout) { stillPending = true; continue; }
                    card.Close(InteractionCloseReasons.Expired, "background_timeout", now);
                    context.EmitFor(project.Id, "interaction.closed", card.Id, card.Version,
                        new { interaction_id = card.Id, state = card.State, close_reason = card.CloseReason, close_detail = card.CloseDetail },
                        card.RequesterAgentId);
                    route.TouchSession(now); // §6.4: the idle timer starts after the auto-rejection.
                    rejectedNow = true;
                    expired++;
                }
                if (stillPending || rejectedNow) continue;
                var state = BranchSessionProjections.Read(context.Session, project, member, route, now);
                var deadline = BranchSessionProjections.IdleDeadline(context.Session, project, member, route, state, now);
                if (deadline is null || now < deadline) continue;
                BranchSessions.Close(context, member, route, branchId, RouteSessionCloseReasons.Idle);
                closed++;
            }
            return Task.CompletedTask;
        }, cancellationToken);
        return new BranchSessionSweepResult { ClosedSessions = closed, ExpiredInteractions = expired };
    }

    public async Task<BranchSessionSweepResult> CloseBranchSessionsForRestartAsync(CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        var closed = 0;
        await executor.ExecuteSystemAsync(context =>
        {
            foreach (var (_, member, route, branchId) in OpenSessions(context))
            {
                BranchSessions.Close(context, member, route, branchId, RouteSessionCloseReasons.HubRestart);
                closed++;
            }
            return Task.CompletedTask;
        }, cancellationToken);
        return new BranchSessionSweepResult { ClosedSessions = closed, ExpiredInteractions = 0 };
    }

    /// <summary>Open sessions that may close: every branch session row, and base sessions of branch-capable routes that ever started.</summary>
    private static List<(Project Project, ProjectMember Member, IRouteSession Route, Guid BranchId)> OpenSessions(CommandContext context)
    {
        var result = new List<(Project, ProjectMember, IRouteSession, Guid)>();
        var members = (from member in context.Session.Query<ProjectMember>()
                       join project in context.Session.Query<Project>() on member.ProjectId equals project.Id
                       where member.ParticipationConnectorId != null && project.ArchivedAt == null
                       select new { Member = member, Project = project }).ToList();
        var rows = context.Session.Query<BranchSession>().Where(item => item.SessionClosedAt == null).ToList()
            .ToLookup(item => (item.ProjectId, item.MembershipId));
        foreach (var item in members)
        {
            if (item.Member.SessionGeneration > 0 && BranchSessions.IsOpen(item.Member) && BranchSessions.Supports(context.Session, item.Member))
                result.Add((item.Project, item.Member, item.Member, BranchSessions.BaseBranch(item.Member, item.Project)));
            foreach (var row in rows[(item.Project.Id, item.Member.MembershipId)])
                result.Add((item.Project, item.Member, row, row.BranchId));
        }
        return result;
    }

    private static DateTimeOffset? Max(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;
}
