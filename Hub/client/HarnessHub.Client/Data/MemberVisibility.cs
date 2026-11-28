using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

/// <summary>Clones are temporary participants, not team friends. Only their own branch may show them.</summary>
internal static class MemberVisibility
{
    public static bool IsOrdinary(MemberView member) =>
        member.ScopeBranchId is null && member.SourceAgentId is null;

    public static bool InBranch(MemberView member, Guid? branchId) =>
        IsOrdinary(member) || (branchId is not null && member.ScopeBranchId == branchId);
}
