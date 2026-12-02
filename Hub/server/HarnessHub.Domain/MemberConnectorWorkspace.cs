namespace HarnessHub.Domain;

/// <summary>
/// Remembered workspace path for one membership and connector (optionally scoped to one branch;
/// <see cref="Guid.Empty"/> stores the membership's default directory for that connector).
/// </summary>
public sealed class MemberConnectorWorkspace
{
    private MemberConnectorWorkspace()
    {
    }

    public Guid ProjectId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid ConnectorId { get; private set; }
    public Guid BranchKey { get; private set; }
    public string WorkspacePath { get; private set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; private set; }

    public static MemberConnectorWorkspace Create(
        Guid projectId,
        Guid membershipId,
        Guid connectorId,
        Guid branchKey,
        string workspacePath,
        DateTimeOffset updatedAt) => new()
    {
        ProjectId = projectId,
        MembershipId = membershipId,
        ConnectorId = connectorId,
        BranchKey = branchKey,
        WorkspacePath = workspacePath,
        UpdatedAt = updatedAt
    };

    public void SetWorkspace(string workspacePath, DateTimeOffset updatedAt)
    {
        WorkspacePath = workspacePath;
        UpdatedAt = updatedAt;
    }
}
