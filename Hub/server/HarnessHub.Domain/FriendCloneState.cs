namespace HarnessHub.Domain;

/// <summary>Provenance and launch state for a branch-scoped temporary friend.</summary>
public sealed class FriendCloneState
{
    private FriendCloneState()
    {
    }

    public Guid AgentId { get; private set; }
    public Guid TeamId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid SourceAgentId { get; private set; }
    public Guid SourceMembershipId { get; private set; }
    public Guid CloneMembershipId { get; private set; }
    public Guid CreatedByMembershipId { get; private set; }
    public string? CreatedByAgentId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string StartState { get; private set; } = "pending";
    public string? StartDetail { get; private set; }
    public string? LaunchHostKey { get; private set; }
    public string? LaunchWorkspace { get; private set; }
    public Guid CloneConnectorId { get; private set; }
    public Guid SourceConnectorId { get; private set; }
    public Guid? ClaimedByInstanceId { get; private set; }
    public DateTimeOffset? LaunchExpiresAt { get; private set; }

    public static FriendCloneState Create(
        Guid agentId,
        Guid teamId,
        Guid projectId,
        Guid branchId,
        Guid sourceAgentId,
        Guid sourceMembershipId,
        Guid cloneMembershipId,
        Guid createdByMembershipId,
        Guid? createdByAgentId,
        DateTimeOffset createdAt,
        string startState,
        string? launchHostKey,
        string? launchWorkspace,
        Guid cloneConnectorId,
        Guid sourceConnectorId,
        DateTimeOffset launchExpiresAt)
    {
        return new()
        {
            AgentId = agentId,
            TeamId = teamId,
            ProjectId = projectId,
            BranchId = branchId,
            SourceAgentId = sourceAgentId,
            SourceMembershipId = sourceMembershipId,
            CloneMembershipId = cloneMembershipId,
            CreatedByMembershipId = createdByMembershipId,
            CreatedByAgentId = createdByAgentId?.ToString(),
            CreatedAt = createdAt,
            StartState = startState,
            LaunchHostKey = launchHostKey,
            LaunchWorkspace = launchWorkspace,
            CloneConnectorId = cloneConnectorId,
            SourceConnectorId = sourceConnectorId,
            LaunchExpiresAt = launchExpiresAt
        };
    }

    public void SetStartState(string state, string? detail, DateTimeOffset at)
    {
        if (StartState == "ready" && state == "failed")
            LaunchExpiresAt = at.AddMinutes(10);
        StartState = state;
        StartDetail = detail;
    }

    public void RequestReconnect(DateTimeOffset at)
    {
        StartState = "pending";
        StartDetail = null;
        LaunchExpiresAt = at.AddMinutes(10);
    }

    public void Claim(Guid instanceId, DateTimeOffset at)
    {
        ClaimedByInstanceId = instanceId;
        StartState = "starting";
        StartDetail = null;
        LaunchExpiresAt = at.AddMinutes(10);
    }

    public void Retire(DateTimeOffset at)
    {
        StartState = "failed";
        StartDetail = "scope_ended";
        LaunchExpiresAt = at;
    }
}

/// <summary>Branch-visible name registration; ordinary members are checked from project_members.</summary>
public sealed class FriendCloneName
{
    private FriendCloneName()
    {
    }

    public Guid ProjectId { get; private set; }
    public Guid BranchId { get; private set; }
    public string NameKey { get; private set; } = string.Empty;
    public Guid AgentId { get; private set; }

    public void AssignTo(Guid agentId) => AgentId = agentId;

    public static FriendCloneName Create(Guid projectId, Guid branchId, string nameKey, Guid agentId) => new()
    {
        ProjectId = projectId,
        BranchId = branchId,
        NameKey = nameKey,
        AgentId = agentId
    };
}
