namespace HarnessHub.Domain;

/// <summary>Durable member policy for one branch; absence means follow that branch's default.</summary>
public sealed class BranchPermissionOverride
{
    private BranchPermissionOverride() { }
    public Guid ProjectId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid MembershipId { get; private set; }
    public string PermissionMode { get; private set; } = string.Empty;

    public static BranchPermissionOverride Create(Guid projectId, Guid branchId, Guid membershipId, string mode) => new()
        { ProjectId = projectId, BranchId = branchId, MembershipId = membershipId, PermissionMode = mode };

    public void SetMode(string mode) => PermissionMode = mode;
}
