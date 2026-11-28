using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Mapping;
using HarnessHub.Application.Roles;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Membership;

/// <summary>
/// Project membership is the business source of group visibility and social actions.
/// Connector allowlists remain an independent credential scope; effective reads use both.
/// </summary>
internal static class ProjectMembership
{
    public static bool IsMember(IDataSession session, Guid projectId, Guid? agentId)
    {
        return agentId is not null &&
               session.QueryNoTracking<ProjectMember>()
                   .Any(member => member.ProjectId == projectId && member.AgentId == agentId.Value);
    }

    /// <summary>A current, non-archived group member visible in the target branch; used to filter chat notification recipients.</summary>
    public static bool IsActiveMember(IDataSession session, Guid projectId, Guid agentId, Guid? branchId = null)
    {
        var member = session.QueryNoTracking<ProjectMember>()
            .SingleOrDefault(item => item.ProjectId == projectId && item.AgentId == agentId);
        if (member is null)
        {
            return false;
        }

        if (branchId is { } scopedBranch && member.ScopeBranchId is { } cloneBranch && cloneBranch != scopedBranch)
        {
            return false;
        }

        var agent = session.QueryNoTracking<Agent>()
            .SingleOrDefault(item => item.Id == agentId);
        return agent is not null && !agent.Archived;
    }

    public static void RequireActorMember(CommandContext context, Guid projectId)
    {
        if (context.Principal.IsAdmin)
        {
            return;
        }

        if (context.Principal.AgentId is null ||
            !IsMember(context.Session, projectId, context.Principal.AgentId))
        {
            throw Fail.Forbidden("The connector's agent is not a member of this project.");
        }
    }

    public static void EnsureTargetMember(
        IDataSession session,
        Guid projectId,
        Guid agentId,
        string field,
        bool allowArchived = false,
        Guid? branchId = null)
    {
        var member = session.QueryNoTracking<ProjectMember>()
            .SingleOrDefault(item => item.ProjectId == projectId && item.AgentId == agentId);
        if (member is null)
        {
            throw Fail.Validation("The target agent is not a member of this project.", field);
        }

        if (branchId is { } scopedBranch && member.ScopeBranchId is { } cloneBranch && cloneBranch != scopedBranch)
        {
            throw Fail.NotFound("Member");
        }

        if (!allowArchived)
        {
            var agent = session.QueryNoTracking<Agent>().SingleOrDefault(item => item.Id == agentId);
            if (agent is null || agent.Archived)
            {
                throw Fail.Validation("The target agent is archived or missing.", field);
            }
        }
    }

    public static MembersResult ReadMembers(
        IDataSession session,
        Project project,
        Guid projectId,
        IEnumerable<ProjectMember>? pendingMembers = null)
    {
        var memberships = session.QueryNoTracking<ProjectMember>()
            .Where(member => member.ProjectId == projectId)
            .ToList();
        if (pendingMembers is not null)
        {
            var existing = memberships.Select(member => member.AgentId).ToHashSet();
            memberships.AddRange(pendingMembers.Where(member => existing.Add(member.AgentId)));
        }
        if (memberships.Count == 0)
        {
            return new MembersResult { Members = Array.Empty<MemberView>() };
        }

        var agentIds = memberships.Select(member => member.AgentId).ToArray();
        var agents = session.QueryNoTracking<Agent>()
            .Where(agent => agentIds.Contains(agent.Id) && agent.TeamId == project.TeamId)
            .ToDictionary(agent => agent.Id);

        var receipts = session.QueryNoTracking<ParticipationReceipt>()
            .Where(receipt => receipt.ProjectId == projectId && agentIds.Contains(receipt.AgentId))
            .OrderByDescending(receipt => receipt.UpdatedAt)
            .ToList()
            .GroupBy(receipt => receipt.AgentId)
            .ToDictionary(group => group.Key, group => group.First());

        var activeCounts = (
            from run in session.QueryNoTracking<Run>()
            join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
            where task.ProjectId == projectId &&
                  (run.ExecutionState == RunState.Accepted ||
                   run.ExecutionState == RunState.Running ||
                   run.ExecutionState == RunState.CancelRequested ||
                   run.ExecutionState == RunState.Unknown)
            group run by run.AgentId
            into grouped
            select new { AgentId = grouped.Key, Count = grouped.Count() })
            .ToDictionary(item => item.AgentId, item => item.Count);

        var presence = ConnectorPresence.Load(session, agents.Keys);
        var roleNames = TeamRoleRules.DisplayNames(session, project.TeamId);

        return new MembersResult
        {
            Members = memberships
                .Where(member => agents.ContainsKey(member.AgentId))
                .Select(member =>
                {
                    var agent = agents[member.AgentId];
                    var connection = presence.GetValueOrDefault(agent.Id, ConnectorPresence.None);
                    return Projections.ToView(
                        agent,
                        activeCounts.GetValueOrDefault(agent.Id),
                        member.JoinedAt,
                        member.AddedByPrincipalId,
                        member.MembershipId,
                        member.ParticipationConnectorId,
                        receipts.GetValueOrDefault(member.AgentId)?.State,
                        receipts.GetValueOrDefault(member.AgentId)?.ContextVersion,
                        receipts.GetValueOrDefault(member.AgentId)?.UpdatedAt,
                        connection.ActiveCount,
                        connection.LastSeenAt,
                        roleNames.GetValueOrDefault(agent.Role));
                })
                .OrderBy(member => member.Name, StringComparer.Ordinal)
                .ToArray()
        };
    }
}
