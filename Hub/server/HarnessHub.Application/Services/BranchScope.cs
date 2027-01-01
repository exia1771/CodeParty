using HarnessHub.Application.Abstractions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>A clone keeps its home branch. Only a side question from that branch addressed to that
/// exact agent may use a separate session. Source links hidden in the UI do not change this binding.</summary>
internal static class BranchScope
{
    public static bool Includes(ConversationBranch branch, Guid? scope, Guid agentId) =>
        branch.DeletedAt is null && (scope is null || scope == branch.BranchId ||
            scope == branch.SideQuestionSourceBranchId && agentId == branch.SideQuestionRecipientAgentId);

    public static bool Includes(IDataSession session, ProjectMember member, Guid branchId, Project? project = null)
    {
        if (member.ScopeBranchId is null || member.ScopeBranchId == branchId) return true;
        // Atomic start: EF attaches the new branch to its tracked project before the first flush.
        var branch = project?.Branches.FirstOrDefault(item => item.BranchId == branchId)
            ?? session.QueryNoTracking<ConversationBranch>().SingleOrDefault(item =>
                item.ProjectId == member.ProjectId && item.BranchId == branchId);
        return branch is not null && branch.ProjectId == member.ProjectId &&
            Includes(branch, member.ScopeBranchId, member.AgentId);
    }

    public static IQueryable<ProjectMember> Members(IQueryable<ProjectMember> members, ConversationBranch branch) =>
        members.Where(member => member.ProjectId == branch.ProjectId &&
            (member.ScopeBranchId == null || member.ScopeBranchId == branch.BranchId ||
             member.ScopeBranchId == branch.SideQuestionSourceBranchId && member.AgentId == branch.SideQuestionRecipientAgentId));

    // Ignore superseded extra rows left by old versions that moved clones with the primary branch.
    // Let the caller's rows decide tracking: no-tracking joins would also detach writable session receipts.
    public static IQueryable<BranchSession> Sessions(IDataSession session, IQueryable<BranchSession> rows) =>
        from row in rows
        join member in session.Query<ProjectMember>() on row.MembershipId equals member.MembershipId
        where member.ProjectId == row.ProjectId && member.AgentId == row.AgentId &&
            (member.ScopeBranchId == null || session.Query<ConversationBranch>().Any(branch =>
                branch.ProjectId == row.ProjectId && branch.BranchId == row.BranchId && branch.DeletedAt == null &&
                branch.SideQuestionSourceBranchId == member.ScopeBranchId && branch.SideQuestionRecipientAgentId == member.AgentId))
        select row;
}
