using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class QueryService
{
    private IReadOnlyList<ReceiverTurnTargetView> BuildActiveReceiverTurns(
        IDataSession session,
        Project project,
        IReadOnlyList<MemberView>? projectMembers = null,
        IReadOnlyDictionary<Guid, Project>? visibleProjects = null)
    {
        var projects = project.IsDirect || project.IsTaskConversation
            ? new Dictionary<Guid, Project> { [project.Id] = project }
            : visibleProjects ?? VisibleTaskProjects(session, project.Id);
        var targets = new List<ReceiverTurnTargetView>();
        foreach (var routeProject in projects.Values)
        {
            var members = routeProject.Id == project.Id && projectMembers is not null
                ? projectMembers
                : BuildMembers(session, routeProject, routeProject.Id).Members;
            foreach (var member in members)
            {
                if (member.Receiver is not { Status: "live", ActiveTurn: { } active, ReceiverInstanceId: { } instance } receiver ||
                    member.ParticipationConnectorId is not { } connectorId) continue;
                var canStop = accessor.Current.IsAdmin && receiver.Capabilities?.TryGetValue(ReceiverCapabilityKeys.TurnControls, out var capability) == true &&
                    capability.State == ReceiverCapabilityStates.Supported;
                targets.Add(new ReceiverTurnTargetView
                {
                    ProjectId = routeProject.Id, ProjectName = routeProject.Name, RootTaskId = routeProject.RootTaskId,
                    AgentId = member.AgentId, AgentName = member.Name, MembershipId = member.MembershipId,
                    ConnectorId = connectorId, ReceiverInstanceId = instance, Generation = member.Workspace?.Generation ?? 0,
                    ActiveTurn = active, TurnStop = receiver.TurnStop is { } stop && stop.ExecutionId == active.ExecutionId && stop.ActionId == active.ActionId
                        ? stop : null, CanStop = canStop
                });
            }
        }
        return targets.OrderBy(target => target.ActiveTurn.StartedAt).ThenBy(target => target.ProjectId).ThenBy(target => target.AgentId).ToArray();
    }
}
