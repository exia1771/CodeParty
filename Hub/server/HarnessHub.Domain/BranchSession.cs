namespace HarnessHub.Domain;

/// <summary>
/// One native-session route of a member in one conversation branch (docs/contracts/branch-sessions.md §3).
/// The member row itself is the route's base session (bound to <see cref="SessionBranchId"/> ?? the project's
/// primary branch); <see cref="BranchSession"/> rows hold the route's sessions in other branches. Both expose the
/// same generation / request / cutoff / receipt fields so the workspace rules apply to either.
/// </summary>
public interface IRouteSession
{
    Guid ProjectId { get; }
    Guid AgentId { get; }
    Guid MembershipId { get; }
    long SessionGeneration { get; }
    Guid? SessionRequestId { get; }
    string? RequestedWorkspace { get; }
    long HistoryAfterEventSeq { get; }
    string? WorkspaceReceiptJson { get; }
    /// <summary>Bound branch; null on the base session means the project's primary branch.</summary>
    Guid? SessionBranchId { get; }
    string? SessionMode { get; }
    string? PermissionMode { get; }
    long PermissionRevision { get; }
    /// <summary>Set while the session is closed (idle, capability lost, …); a new request reopens it.</summary>
    DateTimeOffset? SessionClosedAt { get; }
    string? SessionCloseReason { get; }
    /// <summary>Latest message / turn / approval activity; the idle timer starts here.</summary>
    DateTimeOffset? SessionActivityAt { get; }
    string? BrowserSitesJson { get; }
    long BrowserSitesRevision { get; }

    void RequestSession(Guid requestId, string? path, long historyAfterEventSeq, Guid? branchId = null, string mode = "fresh", string? permissionMode = null, bool preservePermissionMode = true, string? branchWorkspace = null);
    void RecordWorkspace(string receiptJson);
    void RequestPermissionMode(string permissionMode);
    void CloseSession(string reason, DateTimeOffset now);
    void TouchSession(DateTimeOffset now);
    void ConfigureBrowserSites(string? browserSitesJson);
}

public static class RouteSessionCloseReasons
{
    public const string Idle = "idle";
    public const string ConnectorChanged = "connector_changed";
    public const string CapabilityLost = "capability_lost";
    public const string BranchDeleted = "branch_deleted";
    public const string HubRestart = "hub_restart";
    public const string User = "user";
}

/// <summary>A member's session in a branch other than its base session's branch (branch-sessions.md §3).</summary>
public sealed class BranchSession : IRouteSession
{
    private BranchSession() { }

    public long Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid AgentId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid BranchId { get; private set; }
    /// <summary>Selected connector when the session was opened; a connector change closes every branch session.</summary>
    public Guid ConnectorId { get; private set; }
    public long SessionGeneration { get; private set; }
    public Guid? SessionRequestId { get; private set; }
    public string? RequestedWorkspace { get; private set; }
    public long HistoryAfterEventSeq { get; private set; }
    public string? WorkspaceReceiptJson { get; private set; }
    public string? SessionMode { get; private set; }
    public string? PermissionMode { get; private set; }
    public long PermissionRevision { get; private set; }
    public DateTimeOffset OpenedAt { get; private set; }
    public DateTimeOffset? SessionClosedAt { get; private set; }
    public string? SessionCloseReason { get; private set; }
    public DateTimeOffset? SessionActivityAt { get; private set; }
    /// <summary>The latest receivers.report branch_sessions[] element for this session (§7), with the reporting instance.</summary>
    public string? ReportJson { get; private set; }
    public Guid? ReportInstanceId { get; private set; }
    public DateTimeOffset? ReportedAt { get; private set; }
    /// <summary>Validated runtime block of the session's latest turn (acp-participation §15.1), like ReceiverReport.RuntimeJson.</summary>
    public string? RuntimeJson { get; private set; }

    public Guid? SessionBranchId => BranchId;

    public bool IsOpen => SessionClosedAt is null;

    public static BranchSession Create(Guid projectId, Guid agentId, Guid membershipId, Guid branchId, Guid connectorId, DateTimeOffset now) => new()
    {
        ProjectId = projectId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId, ConnectorId = connectorId,
        OpenedAt = now, SessionClosedAt = now, SessionCloseReason = null
    };

    /// <summary>Opens (or reopens) the session with a new generation; closed state and the old receipt are cleared.</summary>
    public void RequestSession(Guid requestId, string? path, long historyAfterEventSeq, Guid? branchId = null, string mode = "fresh", string? permissionMode = null, bool preservePermissionMode = true, string? branchWorkspace = null)
    {
        SessionGeneration = checked(SessionGeneration + 1);
        SessionRequestId = requestId;
        RequestedWorkspace = branchWorkspace ?? path;
        HistoryAfterEventSeq = historyAfterEventSeq;
        WorkspaceReceiptJson = null;
        SessionMode = mode;
        PermissionMode = permissionMode ?? (preservePermissionMode ? PermissionMode : null);
        PermissionRevision = 0;
        SessionClosedAt = null;
        SessionCloseReason = null;
        ReportJson = null;
        RuntimeJson = null;
        ReportInstanceId = null;
        ReportedAt = null;
    }

    public void Reconnect(Guid connectorId)
    {
        if (ConnectorId != connectorId) { PermissionMode = null; PermissionRevision = 0; }
        ConnectorId = connectorId;
    }

    public void ResetForConnectorChange(Guid? connectorId, string closeReason, DateTimeOffset now)
    {
        if (connectorId is { } next) ConnectorId = next;
        SessionGeneration = 0;
        SessionRequestId = null;
        RequestedWorkspace = null;
        HistoryAfterEventSeq = 0;
        WorkspaceReceiptJson = null;
        SessionMode = null;
        PermissionMode = null;
        PermissionRevision = 0;
        SessionClosedAt ??= now;
        SessionCloseReason ??= closeReason;
        ReportJson = null;
        RuntimeJson = null;
        ReportInstanceId = null;
        ReportedAt = null;
    }

    public void RecordWorkspace(string receiptJson) => WorkspaceReceiptJson = receiptJson;
    public void RequestPermissionMode(string permissionMode)
    {
        PermissionRevision = checked(PermissionRevision + 1);
        PermissionMode = permissionMode;
    }

    public void CloseSession(string reason, DateTimeOffset now)
    {
        if (SessionClosedAt is not null) return;
        SessionClosedAt = now;
        SessionCloseReason = reason;
        ReportJson = null;
        RuntimeJson = null;
        ReportInstanceId = null;
        ReportedAt = null;
    }

    public void TouchSession(DateTimeOffset now)
    {
        if (SessionActivityAt is null || now > SessionActivityAt) SessionActivityAt = now;
    }

    public void RecordReport(string reportJson, Guid receiverInstanceId, DateTimeOffset now)
    {
        ReportJson = reportJson;
        ReportInstanceId = receiverInstanceId;
        ReportedAt = now;
    }

    /// <summary>A missing or stale entry in the latest aggregate report has unknown live state.</summary>
    public void ClearReport(bool clearRuntime)
    {
        ReportJson = null;
        ReportInstanceId = null;
        ReportedAt = null;
        if (clearRuntime) RuntimeJson = null;
    }

    public void RecordRuntime(string runtimeJson) => RuntimeJson = runtimeJson;

    public string? BrowserSitesJson { get; private set; }
    public long BrowserSitesRevision { get; private set; }

    public void ConfigureBrowserSites(string? browserSitesJson)
    {
        BrowserSitesJson = browserSitesJson;
        BrowserSitesRevision = checked(BrowserSitesRevision + 1);
    }
}
