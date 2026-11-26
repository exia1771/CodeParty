namespace HarnessHub.Application.Security;

public enum PrincipalKind
{
    UserAdmin,
    Connector,

    /// <summary>
    /// A receiver credential (receiver-discovery §3): no permissions, no projects, no connector.
    /// It may only announce; every other entry rejects it.
    /// </summary>
    ReceiverCredential
}

/// <summary>
/// Authenticated subject. Project access and permissions are resolved from persisted state,
/// never from request fields such as actor_id, role or agent_id.
/// </summary>
public sealed record ExecutionPrincipal(
    string PrincipalId,
    PrincipalKind Kind,
    Guid? TeamId,
    Guid? AgentId,
    Guid? ConnectorId,
    Guid? TokenId,
    IReadOnlySet<Guid> AllowedProjectIds,
    IReadOnlySet<string> Permissions)
{
    public bool IsAdmin => Kind == PrincipalKind.UserAdmin;

    public bool CanAccess(Guid projectId) => IsAdmin || AllowedProjectIds.Contains(projectId);

    public bool HasPermission(string permission) => IsAdmin || Permissions.Contains(permission);
}
