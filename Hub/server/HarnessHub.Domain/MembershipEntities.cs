namespace HarnessHub.Domain;

/// <summary>Explicit membership of one friend in one group (project); its session fields are the route's base session (branch-sessions.md §3).</summary>
public sealed class ProjectMember : IRouteSession
{
    private ProjectMember()
    {
    }

    public Guid ProjectId { get; private set; }

    public Guid AgentId { get; private set; }

    /// <summary>Stable membership generation; a re-invite creates a new value.</summary>
    public Guid MembershipId { get; private set; }

    /// <summary>Selected automatic-participation connector, or null when manual.</summary>
    public Guid? ParticipationConnectorId { get; private set; }

    public bool ReceiverRoutingAutomatic { get; private set; }

    public long ReceiverRoutingRevision { get; private set; }

    public long SessionGeneration { get; private set; }

    public Guid? SessionRequestId { get; private set; }

    public string? RequestedWorkspace { get; private set; }

    /// <summary>Initial directory on the invited receiver. Null uses its native default in a receiver-locked group.</summary>
    public string? InitialReceiverWorkspace { get; private set; }

    /// <summary>The base generation's branch override. RequestedWorkspace retains the inherited member workspace.</summary>
    public string? SessionWorkspaceOverride { get; private set; }

    public long HistoryAfterEventSeq { get; private set; }

    public string? WorkspaceReceiptJson { get; private set; }

    /// <summary>conversation-branches.md §5: branch of the requested generation; null means the project's active branch.</summary>
    public Guid? SessionBranchId { get; private set; }

    /// <summary>fresh or resume for a requested generation; null for generation 0 (and rows from before branches = fresh).</summary>
    public string? SessionMode { get; private set; }
    public string? PermissionMode { get; private set; }
    public long PermissionRevision { get; private set; }

    /// <summary>branch-sessions.md §6.3: set while the base session is closed (idle …); a new request reopens it.</summary>
    public DateTimeOffset? SessionClosedAt { get; private set; }

    public string? SessionCloseReason { get; private set; }

    /// <summary>branch-sessions.md §6.2: latest activity of the base session; the idle timer starts here.</summary>
    public DateTimeOffset? SessionActivityAt { get; private set; }

    /// <summary>receiver-route-model-settings.md §2: every set or clear increments it; 0 = never overridden.</summary>
    public long ModelRouteRevision { get; private set; }

    /// <summary>{model_id, reasoning_effort} of this conversation route; null inherits the friend-level selection.</summary>
    public string? ModelOverrideJson { get; private set; }

    /// <summary>Latest matching route receipt with the receiver instance that sent it.</summary>
    public string? ModelRouteReceiptJson { get; private set; }

    /// <summary>friend-clones: null = visible in every branch; a clone is visible only in this branch.</summary>
    public Guid? ScopeBranchId { get; private set; }

    /// <summary>Explicit complete extension selection, scoped to this membership and selected connector.</summary>
    public string? ExtensionSelectionJson { get; private set; }

    /// <summary>Approved external browser origins and subresource origins for this route.</summary>
    public string? BrowserSitesJson { get; private set; }

    public long BrowserSitesRevision { get; private set; }

    public DateTimeOffset JoinedAt { get; private set; }

    public string AddedByPrincipalId { get; private set; } = string.Empty;

    public static ProjectMember Create(
        Guid projectId,
        Guid agentId,
        DateTimeOffset joinedAt,
        string addedByPrincipalId,
        string? initialReceiverWorkspace = null)
    {
        return new ProjectMember
        {
            ProjectId = projectId,
            AgentId = agentId,
            MembershipId = Guid.NewGuid(),
            JoinedAt = joinedAt,
            AddedByPrincipalId = addedByPrincipalId,
            InitialReceiverWorkspace = initialReceiverWorkspace
        };
    }

    /// <summary>Migration-only backfill for rows created before membership generations.</summary>
    public void AssignMembershipId(Guid membershipId)
    {
        if (MembershipId != Guid.Empty)
        {
            throw new InvalidOperationException("The membership already has a generation.");
        }

        MembershipId = membershipId;
    }

    public void ConfigureReceiverRouting(bool automatic)
    {
        if (ReceiverRoutingAutomatic == automatic) return;
        ReceiverRoutingAutomatic = automatic;
        ReceiverRoutingRevision = checked(ReceiverRoutingRevision + 1);
    }

    public void BumpReceiverRoutingRevision() =>
        ReceiverRoutingRevision = checked(ReceiverRoutingRevision + 1);

    public void SelectParticipationConnector(Guid? connectorId)
    {
        if (ParticipationConnectorId != connectorId)
        {
            ReceiverRoutingRevision = checked(ReceiverRoutingRevision + 1);
            SessionGeneration = 0;
            SessionRequestId = null;
            RequestedWorkspace = null;
            SessionWorkspaceOverride = null;
            HistoryAfterEventSeq = 0;
            WorkspaceReceiptJson = null;
            ExtensionSelectionJson = null;
            SessionBranchId = null;
            SessionMode = null;
            PermissionMode = null;
            PermissionRevision = 0;
            SessionClosedAt = null;
            SessionCloseReason = null;
            // A different receiver never inherits the previous one's conversation-only model choice.
            if (ModelRouteRevision > 0) ModelRouteRevision = checked(ModelRouteRevision + 1);
            ModelOverrideJson = null;
            ModelRouteReceiptJson = null;
        }
        ParticipationConnectorId = connectorId;
    }

    public void RequestSession(Guid requestId, string? path, long historyAfterEventSeq, Guid? branchId = null, string mode = "fresh", string? permissionMode = null, bool preservePermissionMode = true, string? branchWorkspace = null)
    {
        SessionGeneration = checked(SessionGeneration + 1);
        SessionRequestId = requestId;
        RequestedWorkspace = path;
        SessionWorkspaceOverride = branchWorkspace;
        HistoryAfterEventSeq = historyAfterEventSeq;
        WorkspaceReceiptJson = null;
        PermissionMode = permissionMode ?? (preservePermissionMode && SessionBranchId == branchId ? PermissionMode : null);
        PermissionRevision = 0;
        SessionBranchId = branchId;
        SessionMode = mode;
        SessionClosedAt = null;
        SessionCloseReason = null;
        // The new native session must confirm the route's model again; the override itself stays.
        ModelRouteReceiptJson = null;
    }

    public void CloseSession(string reason, DateTimeOffset now)
    {
        if (SessionClosedAt is not null) return;
        SessionClosedAt = now;
        SessionCloseReason = reason;
    }

    public void RequestPermissionMode(string permissionMode)
    {
        PermissionRevision = checked(PermissionRevision + 1);
        PermissionMode = permissionMode;
    }

    public void TouchSession(DateTimeOffset now)
    {
        if (SessionActivityAt is null || now > SessionActivityAt) SessionActivityAt = now;
    }

    /// <summary>branch-sessions.md §4.2: pins the base session to its current branch before the primary branch moves.</summary>
    public void PinSessionBranch(Guid branchId) => SessionBranchId ??= branchId;

    public void RequestRouteModel(string? overrideJson)
    {
        ModelRouteRevision = checked(ModelRouteRevision + 1);
        ModelOverrideJson = overrideJson;
        ModelRouteReceiptJson = null;
    }

    public void AcknowledgeRouteModel(string receiptJson) => ModelRouteReceiptJson = receiptJson;

    public void RecordWorkspace(string receiptJson) => WorkspaceReceiptJson = receiptJson;

    public void ScopeToBranch(Guid branchId) => ScopeBranchId = branchId;

    public void SelectExtensions(string selectionJson) => ExtensionSelectionJson = selectionJson;

    public void ConfigureBrowserSites(string? browserSitesJson)
    {
        BrowserSitesJson = browserSitesJson;
        BrowserSitesRevision = checked(BrowserSitesRevision + 1);
    }
}

public sealed class ParticipationReceipt
{
    private ParticipationReceipt()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    public Guid AgentId { get; private set; }

    public Guid MembershipId { get; private set; }

    public Guid ConnectorId { get; private set; }

    public string ContextVersion { get; private set; } = string.Empty;

    public string State { get; private set; } = string.Empty;

    public string? Detail { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ParticipationReceipt Create(
        Guid id,
        Guid projectId,
        Guid agentId,
        Guid membershipId,
        Guid connectorId,
        string contextVersion,
        string state,
        string? detail,
        DateTimeOffset at)
    {
        return new ParticipationReceipt
        {
            Id = id,
            ProjectId = projectId,
            AgentId = agentId,
            MembershipId = membershipId,
            ConnectorId = connectorId,
            ContextVersion = contextVersion,
            State = state,
            Detail = detail,
            UpdatedAt = at
        };
    }

    public void Update(string contextVersion, string state, string? detail, DateTimeOffset at)
    {
        ContextVersion = contextVersion;
        State = state;
        Detail = detail;
        UpdatedAt = at;
    }
}
