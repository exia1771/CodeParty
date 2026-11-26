using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>Only a receipt for this exact reported native execution can end its activity display.</summary>
public static class ReceiverTurnFacts
{
    public static bool IsPauseCurrent(ReceiverStatusView? report, ReceiverTurnStopView? stop = null)
    {
        stop ??= report?.TurnStop;
        if (report is null || stop is not { State: "interrupted", ResumeMessageId: null } || stop.ReceiverInstanceId != report.ReceiverInstanceId ||
            report.Workspace is { } workspace && stop.Generation != workspace.Generation) return false;
        if (report.ActiveTurn is { } active) return active.ExecutionId == stop.ExecutionId && active.ActionId == stop.ActionId;
        return report.Activity == ReceiverActivities.Idle && (report.LastOutcome?.ActionId is null || report.LastOutcome.ActionId == stop.ActionId);
    }

    public static bool IsPauseCurrent(MemberView member, ReceiverTurnStopView? stop = null)
    {
        stop ??= member.Receiver?.TurnStop;
        return stop is not null && IsPauseCurrent(member.Receiver, stop) && stop.MembershipId == member.MembershipId &&
            stop.ConnectorId == member.ParticipationConnectorId && (member.Workspace is null || stop.Generation == member.Workspace.Generation);
    }

    public static bool IsConfirmedEnded(ReceiverStatusView? report) => report?.ActiveTurn is { } active && report.TurnStop is { } stop &&
        stop.State is "interrupted" or "already_finished" && stop.ExecutionId == active.ExecutionId && stop.ActionId == active.ActionId &&
        stop.ReceiverInstanceId == report.ReceiverInstanceId && (report.Workspace is null || stop.Generation == report.Workspace.Generation);

    public static bool IsConfirmedEnded(MemberView member) => IsConfirmedEnded(member.Receiver) && member.Receiver!.TurnStop is { } stop &&
        stop.MembershipId == member.MembershipId && stop.ConnectorId == member.ParticipationConnectorId &&
        (member.Workspace is null || stop.Generation == member.Workspace.Generation);
}
