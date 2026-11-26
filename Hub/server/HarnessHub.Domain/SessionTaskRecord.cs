namespace HarnessHub.Domain;

/// <summary>
/// One task of one session (docs/contracts/session-tasks.md §5): the "one thing" a harness was doing in
/// (project, membership, branch), declared by the harness or inferred from its plan. At most one row per
/// route and branch is active. Rows outlive the native session and the work snapshot that fed them.
/// </summary>
public sealed class SessionTaskRecord
{
    public const string ActiveStatus = "active";

    private SessionTaskRecord() { }

    public long Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid AgentId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid TaskId { get; private set; }
    /// <summary>Native session the task was observed in; empty until a work snapshot arrives.</summary>
    public string SessionKey { get; private set; } = string.Empty;
    public string Origin { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public string Title { get; private set; } = string.Empty;
    public string? Summary { get; private set; }
    public string ScopeJson { get; private set; } = "[]";
    /// <summary>The last plan snapshot (plan + trimmed steps, no thought text); null before any plan.</summary>
    public string? PlanJson { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset? EndedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsActive => Status == ActiveStatus;

    public static SessionTaskRecord Start(Guid projectId, Guid agentId, Guid membershipId, Guid branchId, string sessionKey,
        string origin, string title, DateTimeOffset now) => new()
    {
        ProjectId = projectId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId, TaskId = Guid.NewGuid(),
        SessionKey = sessionKey, Origin = origin, Status = ActiveStatus, Title = title, StartedAt = now, UpdatedAt = now
    };

    public void Rename(string title, DateTimeOffset now)
    {
        Title = title;
        UpdatedAt = now;
    }

    public void Describe(string? summary, string? scopeJson, DateTimeOffset now)
    {
        if (summary is not null) Summary = summary;
        if (scopeJson is not null) ScopeJson = scopeJson;
        UpdatedAt = now;
    }

    /// <summary>The harness claimed a task the Hub had inferred.</summary>
    public void MarkDeclared(string origin, DateTimeOffset now)
    {
        Origin = origin;
        UpdatedAt = now;
    }

    public void AttachPlan(string planJson, string sessionKey, DateTimeOffset now)
    {
        PlanJson = planJson;
        if (SessionKey.Length == 0) SessionKey = sessionKey;
        UpdatedAt = now;
    }

    public void AdoptSession(string sessionKey)
    {
        if (SessionKey.Length == 0) SessionKey = sessionKey;
    }

    public void End(string status, DateTimeOffset now)
    {
        Status = status;
        EndedAt = now;
        UpdatedAt = now;
    }
}
