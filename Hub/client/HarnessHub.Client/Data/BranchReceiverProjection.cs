using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>Display/control state of the shown session; route-wide capabilities and lease remain authoritative.</summary>
internal static class BranchReceiverProjection
{
    public const string UnknownActivity = "unknown";

    public static MemberView Member(MemberView member, BranchSessionListView? sessions, Guid? branchId, DateTimeOffset now)
    {
        if (branchId is null) return member;
        var session = sessions?.Items.FirstOrDefault(item => item.MembershipId == member.MembershipId && item.BranchId == branchId);
        var receiver = Receiver(member, session, now);
        if (receiver is null && member.Receiver is { } route)
        {
            // Keep the route lease and capabilities (for example @branch eligibility).
            // An absent session report says nothing about activity or usage in this branch.
            receiver = route with
            {
                Status = route.Status == ReceiverStatuses.Live && route.ExpiresAt <= now ? ReceiverStatuses.Expired : route.Status,
                Session = ReceiverSessionStates.None, Activity = UnknownActivity, ActivitySince = null, ReportedAt = null,
                Queue = null, ActiveTurn = null, TurnStop = null, WaitingInteractionIds = null,
                Workspace = null, Runtime = null, Error = null, LastOutcome = null, SteeredInput = null
            };
        }
        return member with { Workspace = session?.Workspace, Receiver = receiver, HistoricalRuntime = History(member, session, branchId.Value) };
    }

    private static ReceiverHistoricalRuntime? History(MemberView member, BranchSessionView? session, Guid branchId)
    {
        if (session is null)
            return member.Workspace is { } workspace && workspace.BranchId == branchId &&
                   member.HistoricalRuntime?.Generation == workspace.Generation
                ? member.HistoricalRuntime
                : null;

        if (!MatchesWorkspaceScope(member, session)
            || session.ConnectorId is not { } connectorId
            || connectorId != member.ParticipationConnectorId
            || session.HistoricalRuntime?.Generation != session.Workspace.Generation)
            return null;

        return session.HistoricalRuntime;
    }

    private static bool MatchesWorkspaceScope(MemberView member, BranchSessionView session) => session.IsBase
        ? member.Workspace is { } workspace && workspace.BranchId == session.BranchId &&
          workspace.Generation == session.Workspace.Generation && workspace.RequestId == session.Workspace.RequestId
        : member.Workspace?.BranchId != session.BranchId;

    public static ReceiverStatusView? Receiver(MemberView member, BranchSessionView? session, DateTimeOffset now)
    {
        var source = member.Receiver;
        if (session is not { State: "open" } || source is not { Status: ReceiverStatuses.Live, ExpiresAt: { } expires } || expires <= now)
            return null;
        // A member snapshot may arrive before the session list after a base
        // switch or reset. Do not display its former base session during that gap.
        if (!MatchesWorkspaceScope(member, session)) return null;
        // Old Hubs only expose activity on the member's base report. That fallback
        // is safe only for the matching base session, never for another branch.
        if (session.Activity is null)
        {
            var matchesBase = session.ConnectorId is null && session.IsBase
                && (session.Workspace.Generation == 0 || source.Workspace is { } receipt &&
                    receipt.Generation == session.Workspace.Generation && receipt.RequestId == session.Workspace.RequestId);
            return matchesBase ? source : null;
        }
        // The Hub returns a session's state only from the route's latest report (branch-sessions.md). A member snapshot read a
        // moment after the session list may carry a newer route report (a heartbeat between the two reads): that is no reason to
        // drop the session's state — doing so blanked its runtime and the 全景 card flashed until the list was re-read
        // (2026-11-07 user: “这里会时不时刷新，表现形式为消失再重新出现，会出现闪屏和抖动”). The list is re-read at once
        // (ConversationBranchesViewModel.ApplyMembers); identity, lease and presence stay fenced.
        if (session.ConnectorId != member.ParticipationConnectorId || session.ReceiverInstanceId is null || session.ReceiverInstanceId != source.ReceiverInstanceId ||
            session.ReportedAt is null || session.Queue is null || session.Session is null)
            return null;
        // For the base session, a fresher live snapshot from the exact same receiver and workspace generation already
        // carries this branch's authoritative report (e.g. cleared upstream error). Prefer it immediately instead of
        // regressing to the older session list while RefreshSessionsAsync catches up.
        if (session.IsBase
            && source.ReportedAt is { } sourceReportedAt
            && sourceReportedAt > session.ReportedAt
            && (session.Workspace.Generation == 0
                || (source.Workspace is { } sourceWorkspace
                    && sourceWorkspace.Generation == session.Workspace.Generation
                    && sourceWorkspace.RequestId == session.Workspace.RequestId))
            && !(source.Activity == ReceiverActivities.Queued
                && session.Error?.Code == BranchSessionView.ModelUnavailableErrorCode))
        {
            return source with { Workspace = source.Workspace ?? session.Workspace.Applied };
        }
        var scoped = source with
        {
            Session = session.Session, Activity = session.Activity, ActivitySince = session.ActivitySince,
            Queue = session.Queue, ActiveTurn = session.ActiveTurn, TurnStop = session.TurnStop,
            WaitingInteractionIds = session.WaitingInteractionIds, ReportedAt = session.ReportedAt,
            Workspace = session.Workspace.Applied,
            // Keep the scoped runtime, last outcome and desktop error from this session. Missing values stay unknown.
            Runtime = session.Runtime,
            Error = session.Error,
            LastOutcome = session.LastOutcome,
            SteeredInput = session.SteeredInput
        };
        return scoped;
    }
}
