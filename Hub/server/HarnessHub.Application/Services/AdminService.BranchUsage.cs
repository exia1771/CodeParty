using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<BranchUsageView> GetBranchUsageAsync(Guid projectId, Guid branchId,
        CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var route = (from project in session.QueryNoTracking<Project>()
                     join branch in session.QueryNoTracking<ConversationBranch>() on project.Id equals branch.ProjectId
                     where project.Id == projectId && project.ArchivedAt == null &&
                           branch.BranchId == branchId && branch.DeletedAt == null
                     select new { project.TeamId, branch.HistoryClearedAfterSeq }).SingleOrDefault()
            ?? throw Fail.NotFound("Conversation branch");

        // Ledger identities are unique across all connectors. A roster change does not erase past turns.
        var rows = VisibleBranchTurns(session, route.TeamId, projectId, branchId, route.HistoryClearedAfterSeq)
            .Select(row => new { row.UsageJson, row.CostJson });
        var totals = new TotalsBuilder(LedgerSource);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            totals.AddTurn(row.UsageJson, row.CostJson);
        }
        return totals.ToBranch(projectId, branchId, route.HistoryClearedAfterSeq);
    }

    private static IQueryable<ReceiverUsageEntryState> VisibleBranchTurns(IDataSession session,
        Guid teamId, Guid projectId, Guid branchId, long historyClearedAfterSeq)
    {
        // CoveredByRun matters only when combining ledger and run telemetry. Here each native turn counts once.
        var scope = session.QueryNoTracking<ReceiverUsageEntryState>().Where(row =>
            row.TeamId == teamId && row.ProjectId == projectId && row.BranchId == branchId);
        if (historyClearedAfterSeq == 0) return scope;

        // ReceiverUsageService sets ActivitySourceConfirmed only after verifying Delivered() for
        // this branch, membership, agent and connector. Report and completion times cannot prove visibility.
        var events = session.QueryNoTracking<EventRecord>();
        return scope.Where(row => row.ActivitySourceConfirmed && events.Any(evt =>
            evt.ProjectId == projectId && evt.EventId == row.SourceEventId && evt.Seq > historyClearedAfterSeq));
    }
}
