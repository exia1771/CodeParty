using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Desired native context and receiver receipt; no filesystem or native session implementation.</summary>
internal static class WorkspaceBindings
{
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
    };

    private static readonly HashSet<string> PublicWrites = new(StringComparer.Ordinal)
    {
        CommandOperations.MessagesSend, CommandOperations.TasksCreate, CommandOperations.TasksDelegate,
        CommandOperations.TasksClaim, CommandOperations.TasksComplete, CommandOperations.TasksCancel,
        CommandOperations.TasksRetry, CommandOperations.TasksWait, CommandOperations.TasksAnswer,
        CommandOperations.HandoffsPropose, CommandOperations.HandoffsResolve, CommandOperations.ArtifactsSubmit,
        CommandOperations.TasksAdoptResult, CommandOperations.ReviewsRequest, CommandOperations.ReviewsSubmit,
        CommandOperations.InteractionsCreate, CommandOperations.InteractionsWithdraw,
        CommandOperations.ProposalsCreate, CommandOperations.ProposalsRevise, CommandOperations.ProposalsWithdraw,
        CommandOperations.ExecutionsRequest, CommandOperations.ExecutionsWithdraw
    };

    public static string? DesiredPath(IRouteSession member, Project project)
    {
        if (member.SessionRequestId is not null) return member.RequestedWorkspace;
        if (project.ReceiversLocked) return (member as ProjectMember)?.InitialReceiverWorkspace;
        // Repository can be a remote location description. Only an absolute
        // local path is an initial cwd intent; otherwise use the receiver default.
        return project.Repository is { } repository && IsAbsolutePath(repository) ? repository : null;
    }

    public static string? BranchOverridePath(
        IDataSession session,
        ProjectMember member,
        Project project,
        Guid branchId)
    {
        var branchWorkspace = BranchWorkspace(session, branchId);
        if (!member.ReceiverRoutingAutomatic && !project.ReceiversLocked && !project.IsTaskConversation &&
            member.ParticipationConnectorId is { } connectorId &&
            MemberConnectorWorkspaces.Find(session, member, connectorId, branchId, allowDefaultFallback: false) is { } mapped)
        {
            return mapped.WorkspacePath;
        }
        if (branchWorkspace is not null)
        {
            return branchWorkspace;
        }
        if (!member.ReceiverRoutingAutomatic && !project.ReceiversLocked && !project.IsTaskConversation &&
            !project.IsDirect &&
            member.ParticipationConnectorId is { } legacyConnectorId &&
            MemberConnectorWorkspaces.Find(session, member, legacyConnectorId, branchId, allowDefaultFallback: true) is { } fallback)
        {
            return fallback.WorkspacePath;
        }
        return null;
    }

    public static string? DesiredMemberPath(
        IDataSession session,
        ProjectMember member,
        Project project,
        Guid branchId,
        IRouteSession? route = null) =>
        BranchOverridePath(session, member, project, branchId) ?? DesiredPath(route ?? member, project);

    public static bool IsAbsolutePath(string path) => IsWindowsPath(path) || IsPosixPath(path);

    public static bool IsWindowsPath(string path) =>
        path.StartsWith("\\\\", StringComparison.Ordinal) ||
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    public static bool IsPosixPath(string path) =>
        path.StartsWith('/') && !IsWindowsPath(path);

    public static bool MatchesPathKind(string path, string? pathKind) => pathKind switch
    {
        "windows" => IsWindowsPath(path),
        "posix" => IsPosixPath(path),
        _ => true
    };

    public static bool MatchesEndpointRoots(string path, Connector connector, ReceiverEndpoint? endpoint)
    {
        var pathKind = endpoint?.PathKind ?? (IsWindowsPath(path) ? "windows" : "posix");
        if (endpoint is not null && endpoint.BrowseRoots.Count > 0)
        {
            if (IsInsideAnyRoot(endpoint.BrowseRoots, path, pathKind)) return true;
            return endpoint.DefaultWorkspace is { } def && PathEquals(def, path, pathKind);
        }
        if (connector.LocalWorkspaceRoot is { } root && !string.IsNullOrWhiteSpace(root))
            return IsInsideAnyRoot([root], path, pathKind);
        return true;
    }

    internal static string NormalizePathKey(string path, string kind)
    {
        var value = path.Trim();
        if (kind == "windows")
        {
            var slashed = value.Replace('\\', '/');
            string normalized;
            if (slashed == "/" || slashed.All(c => c == '/'))
                normalized = "/";
            else if (slashed.Length >= 3 && char.IsAsciiLetter(slashed[0]) && slashed[1] == ':' && slashed[2..].All(c => c == '/'))
                normalized = $"{slashed[0]}:/";
            else
                normalized = slashed.TrimEnd('/');
            return normalized.ToLowerInvariant();
        }
        if (value == "/" || value.All(c => c == '/'))
            return "/";
        return value.TrimEnd('/');
    }

    internal static bool PathEquals(string left, string? right, string kind) =>
        right is not null && string.Equals(NormalizePathKey(left, kind), NormalizePathKey(right, kind), StringComparison.Ordinal);

    internal static bool IsInsideAnyRoot(IReadOnlyList<string> roots, string candidate, string kind)
    {
        if (roots.Count == 0) return false;
        var candidateKey = NormalizePathKey(candidate, kind);
        foreach (var root in roots)
        {
            var rootKey = NormalizePathKey(root, kind);
            if (string.Equals(candidateKey, rootKey, StringComparison.Ordinal)) return true;
            if (rootKey == "/" || (kind == "windows" && rootKey.Length == 3 && char.IsAsciiLetter(rootKey[0]) && rootKey[1] == ':' && rootKey[2] == '/'))
            {
                if (candidateKey.StartsWith(rootKey, StringComparison.Ordinal)) return true;
            }
            else if (candidateKey.StartsWith(rootKey + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static string? BranchWorkspace(IDataSession session, Guid branchId) =>
        session.Query<ConversationBranch>().SingleOrDefault(branch => branch.BranchId == branchId)?.WorkspacePath;

    public static void ValidateRequestedPath(string? path, string field)
    {
        if (path is null) return;
        if (path.Any(char.IsControl)) throw Fail.Validation("The workspace path contains control characters.", field);
        if (path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("git://", StringComparison.OrdinalIgnoreCase)) return;
        if (path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => string.Equals(part.TrimEnd(' ', '.'), ".harness", StringComparison.OrdinalIgnoreCase)))
            throw Fail.Validation("A private Harness state directory cannot be selected as a workspace.", field);
    }

    public static ReceiverWorkspaceReport? Receipt(IRouteSession member)
    {
        if (member.WorkspaceReceiptJson is null) return null;
        try { return JsonSerializer.Deserialize<ReceiverWorkspaceReport>(member.WorkspaceReceiptJson, StoredOptions); }
        catch (JsonException) { return null; }
    }

    public static ReceiverWorkspaceView ToView(ProjectMember member, Project project) =>
        ToView(null, member, member, project);

    public static ReceiverWorkspaceView ToView(IDataSession session, ProjectMember member, Project project) =>
        ToView(session, member, member, project);

    /// <summary>branch-sessions.md §8: the intent of one route session (the base session or a branch session row).</summary>
    public static ReceiverWorkspaceView ToView(ProjectMember member, IRouteSession route, Project project) =>
        ToView(null, member, route, project);

    public static ReceiverWorkspaceView ToView(IDataSession? session, ProjectMember member, IRouteSession route, Project project)
    {
        var receipt = Receipt(route);
        var branchId = BranchSessions.BranchOf(route, project);
        var matches = BranchSessions.HasCurrentBinding(route) && receipt?.Generation == route.SessionGeneration &&
            receipt.RequestId == route.SessionRequestId &&
            (member.ScopeBranchId is null || receipt.BranchId is null || receipt.BranchId == branchId);
        var requestedPath = route.SessionRequestId is not null
            ? ((route as ProjectMember)?.SessionWorkspaceOverride ?? DesiredPath(route, project))
            : session is not null
                ? DesiredMemberPath(session, member, project, branchId, route)
                : ((route as ProjectMember)?.SessionWorkspaceOverride ?? DesiredPath(route, project));
        return new ReceiverWorkspaceView
        {
            Extensions = ReceiverExtensionsRules.Selection(member),
            Generation = route.SessionGeneration,
            RequestId = route.SessionRequestId,
            RequestedPath = requestedPath,
            PermissionMode = route.PermissionMode ?? ReceiverPermissionModes.WorkspaceWrite,
            PermissionRevision = route.PermissionRevision,
            PermissionChange = route.PermissionRevision == 0 ? null
                : receipt?.PermissionChange is { } change && change.Revision == route.PermissionRevision
                    ? change : new ReceiverPermissionChange { Revision = route.PermissionRevision, State = "pending", PermissionMode = receipt?.PermissionMode },
            PermissionModeExplicit = route.PermissionMode is not null ? true : null,
            HistoryAfterEventSeq = route.HistoryAfterEventSeq,
            State = matches ? receipt!.State : "pending",
            Applied = matches ? receipt : null,
            BranchId = branchId,
            SessionMode = route.SessionGeneration == 0 ? null : route.SessionMode ?? BranchSessionModes.Fresh
        };
    }

    public static void RequireFolderUnlocked(CommandContext context, Guid projectId)
    {
        if (context.Session.Query<Message>().Any(message => message.ProjectId == projectId))
            throw new BusinessException(BusinessErrorCodes.FolderLocked, "已有聊天记录，文件夹已锁定");
    }

    public static void RequireCanRequest(CommandContext context, ProjectMember member, bool allowOffline = false)
    {
        var currentBinding = BranchSessions.HasCurrentBinding(member);
        if (currentBinding && member.SessionRequestId is not null && Receipt(member) is null)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "A session request is already pending.");
        var activeRuns = (from run in context.Session.Query<Run>()
                          join task in context.Session.Query<TaskItem>() on run.TaskId equals task.Id
                          where task.ProjectId == member.ProjectId && run.AgentId == member.AgentId
                          select run.ExecutionState).ToList();
        if (activeRuns.Any(RunStateRules.IsActive))
            throw new BusinessException(BusinessErrorCodes.ActiveRunExists, "Finish or stop the active execution before starting a new session.");
        if (!currentBinding) return;

        var report = context.Session.Query<ReceiverReport>()
            .SingleOrDefault(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId &&
                                    item.ConnectorId == member.ParticipationConnectorId);
        if (report is null) return; // The receiver will apply this persisted intent when it first connects.
        var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == report.ConnectorId);
        var offline = report.StoppedAt is not null || lease?.IsHeldBy(report.ReceiverInstanceId, context.Now) != true;
        // An empty conversation may persist a new folder while disconnected.
        // Active runs and outstanding requests were checked above; stale report activity is not current work.
        if (allowOffline && offline) return;
        ReceiverReportCommand? state;
        try { state = JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredOptions); }
        catch (JsonException) { state = null; }
        if (state is null || !state.Capabilities.TryGetValue(ReceiverCapabilityKeys.WorkspaceSessions, out var capability) ||
            capability is null || capability.State != ReceiverCapabilityStates.Supported)
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The selected receiver does not support workspace sessions.");

        if (offline)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The receiver must be connected before starting a new session.");
        var workspace = Receipt(member);
        var recoveringFailure = workspace is { State: "failed" } && workspace.Generation == member.SessionGeneration && workspace.RequestId == member.SessionRequestId;
        if (state.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser ||
            (state.Activity == ReceiverActivities.Queued && !recoveringFailure) ||
            state.Queue.InFlight > 0 || (state.Queue.Queued > 0 && !recoveringFailure) || state.Queue.WaitingUser > 0)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The receiver is busy; wait for the current turn to finish.");
    }

    /// <summary>
    /// A per-member generation bound to the active branch (conversation-branches.md §5.5). A fresh session replaces
    /// the route's native session of that branch, so its work panel goes with it; a resume keeps it.
    /// </summary>
    public static void Request(
        CommandContext context,
        ProjectMember member,
        string? path,
        string mode = BranchSessionModes.Fresh,
        string? permissionMode = null,
        string? branchWorkspace = null,
        bool explicitBranchWorkspace = false,
        bool preserveHistoryCutoff = false)
    {
        var project = context.Session.Query<Project>().Single(item => item.Id == member.ProjectId);
        var cutoff = preserveHistoryCutoff ? member.HistoryAfterEventSeq
            : context.Session.Query<EventRecord>().Where(item => item.ProjectId == member.ProjectId)
                .Select(item => (long?)item.Seq).Max() ?? 0;
        // CB-C2: changing/retrying the base session never moves it into another
        // branch's independent session. Legacy receivers still follow primary.
        var branchId = member.ScopeBranchId ?? (BranchSessions.Supports(context.Session, member)
            ? BranchSessions.BaseBranch(member, project) : project.ActiveBranchId);
        if (!BranchSessions.HasCurrentBinding(member)) mode = BranchSessionModes.Fresh;
        if (!context.Session.Query<ConversationBranch>().Any(branch => branch.ProjectId == project.Id &&
            branch.BranchId == branchId && branch.DeletedAt == null))
            throw Fail.NotFound("Branch");
        var resolvedBranchWorkspace = explicitBranchWorkspace
            ? branchWorkspace
            : branchWorkspace ?? DesiredMemberPath(context.Session, member, project, branchId);
        member.RequestSession(Guid.NewGuid(), path, cutoff, branchId, mode,
            permissionMode ?? BranchPermissionPolicies.SessionMode(context.Session, branchId, member),
            preservePermissionMode: permissionMode is not null || BranchPermissionPolicies.PreserveSessionMode(context.Session, branchId, member),
            branchWorkspace: resolvedBranchWorkspace);
        var report = context.Session.Query<ReceiverReport>()
            .SingleOrDefault(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId);
        report?.ClearRuntime();
        // receiver-work.md §5: the replaced native session's work panel is gone with it.
        if (mode == BranchSessionModes.Fresh)
        {
            ReceiverWorkRules.Clear(context.Session, member.ProjectId, member.MembershipId, branchId);
            // session-tasks.md §4: the current task ends with the native session; its history stays.
            SessionTasks.Interrupt(context.Session, member.ProjectId, member.MembershipId, branchId, context.Now);
        }
        EmitRequested(context, member);
    }

    public static void EmitRequested(CommandContext context, ProjectMember member) =>
        context.Emit("receiver.session_requested", member.AgentId, null, new
        {
            membership_id = member.MembershipId,
            generation = member.SessionGeneration,
            branch_id = member.SessionBranchId,
            session_mode = member.SessionMode
        });

    public static void ValidateReceipt(IRouteSession member, ReceiverWorkspaceReport? receipt, Guid activeBranchId)
    {
        if (receipt is null)
        {
            // A closed base may never have received this generation's receipt.
            // Reports can still describe its other open sessions; no native
            // success/failure is invented, and output channels stay closed.
            if (member.SessionGeneration > 0 && BranchSessions.IsOpen(member)) throw Stale();
            return;
        }
        if (!BranchSessions.HasCurrentBinding(member) || receipt.Generation != member.SessionGeneration ||
            receipt.RequestId != member.SessionRequestId) throw Stale();
        if (receipt.State is not ("ready" or "failed")) throw Fail.Validation("workspace.state must be ready or failed.", "workspace.state");
        ValidatePermissionReceipt(member, receipt);
        if (receipt.State == "failed" && (receipt.ActualPath is not null || receipt.HostName is not null ||
            receipt.PathKind is not null || receipt.WslDistro is not null || receipt.Worktree is not null))
            throw Fail.Validation("A failed workspace carries only its error code, without directory metadata.", "workspace");
        if (receipt.State == "ready")
        {
            if (string.IsNullOrWhiteSpace(receipt.ActualPath) || receipt.ActualPath.Length > 2000 || receipt.ActualPath.Any(char.IsControl))
                throw Fail.Validation("A ready workspace requires a valid actual_path.", "workspace.actual_path");
            if (receipt.PathKind is not ("windows" or "wsl" or "posix")) throw Fail.Validation("workspace.path_kind is invalid.", "workspace.path_kind");
            var absolute = receipt.PathKind == "windows"
                ? (receipt.ActualPath.Length >= 3 && char.IsLetter(receipt.ActualPath[0]) && receipt.ActualPath[1] == ':' && receipt.ActualPath[2] is '\\' or '/') || receipt.ActualPath.StartsWith("\\\\", StringComparison.Ordinal)
                : receipt.ActualPath.StartsWith("/", StringComparison.Ordinal);
            if (!absolute) throw Fail.Validation("workspace.actual_path must be absolute.", "workspace.actual_path");
            ValidateRequestedPath(receipt.ActualPath, "workspace.actual_path");
            ValidateWorktree(receipt.Worktree, "workspace.worktree");
            if (string.IsNullOrWhiteSpace(receipt.HostName) || receipt.HostName.Length > 255 || receipt.HostName.Any(char.IsControl))
                throw Fail.Validation("A ready workspace requires host_name.", "workspace.host_name");
            if (receipt.ErrorCode is not null) throw Fail.Validation("A ready workspace cannot carry an error.", "workspace.error_code");
        }
        else if (receipt.ErrorCode is not ("directory_unavailable" or "invalid_path" or "state_conflict" or "native_start_failed" or "busy" or "unsupported"))
            throw Fail.Validation("A failed workspace requires a known error_code.", "workspace.error_code");
        if (receipt.WslDistro is not null && (receipt.PathKind != "wsl" || receipt.WslDistro.Length is 0 or > 128 ||
            receipt.WslDistro is "." or ".." || receipt.WslDistro.Any(c => char.IsControl(c) || c is '\\' or '/' or ':')))
            throw Fail.Validation("workspace.wsl_distro is invalid.", "workspace.wsl_distro");
        ValidateBranchReceipt(member, receipt, activeBranchId);
    }

    private static void ValidatePermissionReceipt(IRouteSession route, ReceiverWorkspaceReport receipt)
    {
        if (receipt.PermissionMode is not null && (receipt.State != "ready" ||
            receipt.PermissionMode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess)))
            throw Fail.Validation("workspace.permission_mode must be a known actual mode on a ready receipt.", "workspace.permission_mode");
        if (route.PermissionRevision == 0)
        {
            if (receipt.PermissionChange is not null ||
                receipt.PermissionMode is not null && receipt.PermissionMode != (route.PermissionMode ?? ReceiverPermissionModes.WorkspaceWrite) ||
                receipt.State == "ready" && route.PermissionMode is not null && receipt.PermissionMode is null)
                throw Fail.Validation("workspace.permission_mode must confirm the requested mode on a ready receipt.", "workspace.permission_mode");
            return;
        }
        if (receipt.PermissionChange is not { } change) return; // An in-flight heartbeat may precede the independent permission intent.
        if (receipt.State != "ready" || change.Revision <= 0 || change.Revision > route.PermissionRevision ||
            change.State is not ("applied" or "deferred" or "applying" or "failed") || change.PermissionMode != receipt.PermissionMode ||
            change.State == "applied" && (change.PermissionMode is null || change.Revision == route.PermissionRevision && change.PermissionMode != route.PermissionMode) ||
            change.State == "failed" && change.ErrorCode is not ("unsupported" or "native_rejected" or "native_unconfirmed" or "unconfirmed" or "unavailable") ||
            change.State != "failed" && change.ErrorCode is not null)
            throw Fail.Validation("workspace.permission_change must describe an observed revision and its actual native mode.", "workspace.permission_change");
    }

    /// <summary>Old heartbeats may refresh activity but cannot roll a newer native permission observation backwards.</summary>
    public static ReceiverWorkspaceReport MergePermissionReceipt(IRouteSession route, ReceiverWorkspaceReport incoming)
    {
        var previous = Receipt(route);
        if (route.PermissionRevision == 0 || incoming.State != "ready" || previous?.State != "ready" ||
            previous.Generation != incoming.Generation || previous.RequestId != incoming.RequestId) return incoming;
        var prior = previous.PermissionChange;
        var current = incoming.PermissionChange;
        if (current is null || prior is not null && (current.Revision < prior.Revision ||
            current.Revision == prior.Revision && prior.State == "applied" && current.State is ("deferred" or "applying")))
            return incoming with { PermissionMode = previous.PermissionMode, PermissionChange = prior };
        return incoming;
    }

    internal static void ValidateWorktree(ReceiverWorktreeView? worktree, string field)
    {
        if (worktree is null) return;
        if (string.IsNullOrWhiteSpace(worktree.Path))
            throw Fail.Validation("A worktree path is required.", field + ".path");
        ValidateRequestedPath(worktree.Path, field + ".path");
        var absolute = worktree.Path.StartsWith("/", StringComparison.Ordinal) ||
            worktree.Path.StartsWith("\\\\", StringComparison.Ordinal) ||
            worktree.Path.Length >= 3 && char.IsLetter(worktree.Path[0]) && worktree.Path[1] == ':' && worktree.Path[2] is '\\' or '/';
        if (worktree.Path.Length > 2000 || !absolute)
            throw Fail.Validation("A worktree path must be absolute and at most 2000 characters.", field + ".path");
        if (worktree.Branch is { Length: > 255 } || worktree.Branch?.Any(char.IsControl) == true ||
            worktree.Head is not null &&
            (worktree.Head.Length is not (40 or 64) || !worktree.Head.All(Uri.IsHexDigit)))
            throw Fail.Validation("The worktree contains invalid Git metadata.", field);
    }

    private static readonly HashSet<string> ResumeErrors = new(StringComparer.Ordinal)
    {
        BranchResumeErrorCodes.NoNativeSession, BranchResumeErrorCodes.NotFound, BranchResumeErrorCodes.Unsupported,
        BranchResumeErrorCodes.WorkspaceChanged, BranchResumeErrorCodes.NativeRejected
    };

    /// <summary>conversation-branches.md §5.4: honest native-history receipts; receivers without branch support omit all four fields.</summary>
    private static void ValidateBranchReceipt(IRouteSession member, ReceiverWorkspaceReport receipt, Guid activeBranchId)
    {
        if (receipt.BranchId is null)
        {
            if (receipt.NativeHistory is not null || receipt.ResumeErrorCode is not null || receipt.TranscriptSeeded is not null)
                throw Fail.Validation("native_history, resume_error_code and transcript_seeded require branch_id.", "workspace.branch_id");
            return;
        }
        if (receipt.BranchId != BranchSessions.BranchOf(member, activeBranchId)) throw Stale();
        if (receipt.State == "failed")
        {
            if (receipt.NativeHistory is not null || receipt.ResumeErrorCode is not null || receipt.TranscriptSeeded is not null)
                throw Fail.Validation("A failed workspace carries no native history fields.", "workspace.native_history");
            return;
        }
        var history = receipt.NativeHistory;
        if (history is not (BranchNativeHistories.New or BranchNativeHistories.Resumed or BranchNativeHistories.NotResumed))
            throw Fail.Validation("A ready workspace with branch_id requires native_history new, resumed or not_resumed.", "workspace.native_history");
        if ((history == BranchNativeHistories.NotResumed) != (receipt.ResumeErrorCode is not null) ||
            (receipt.ResumeErrorCode is { } code && !ResumeErrors.Contains(code)))
            throw Fail.Validation("resume_error_code is required with, and only with, not_resumed.", "workspace.resume_error_code");
        if (receipt.TranscriptSeeded is not null && history != BranchNativeHistories.NotResumed)
            throw Fail.Validation("transcript_seeded is only valid with not_resumed.", "workspace.transcript_seeded");

        // The same generation may later admit that its session could not be continued (receiver restart, lost
        // native connection): any mode, generation 0 included, may move to not_resumed, never back (§5.4, §10.8).
        var stored = Receipt(member);
        var answered = stored is { State: "ready" } && stored.Generation == receipt.Generation && stored.RequestId == receipt.RequestId &&
            (member is not ProjectMember { ScopeBranchId: not null } || stored.BranchId == receipt.BranchId);
        var previous = answered ? stored!.NativeHistory : null;
        if (answered && history == BranchNativeHistories.NotResumed) return;
        if (previous is not null)
        {
            if (previous == history) return;
            throw Fail.Validation("A confirmed native history can only be corrected to not_resumed.", "workspace.native_history");
        }
        var allowed = member.SessionGeneration == 0
            ? history is BranchNativeHistories.New or BranchNativeHistories.Resumed or BranchNativeHistories.NotResumed
            : (member.SessionMode ?? BranchSessionModes.Fresh) == BranchSessionModes.Resume
                ? history is BranchNativeHistories.Resumed or BranchNativeHistories.NotResumed
                : history == BranchNativeHistories.New;
        if (!allowed) throw Fail.Validation("native_history does not match the requested session mode.", "workspace.native_history");
    }

    public static void FenceOutput(CommandContext context, string operation, string key)
    {
        if (context.Principal.IsAdmin || context.ProjectId is null || !PublicWrites.Contains(operation)) return;
        var member = context.Session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == context.ProjectId &&
            item.AgentId == context.Principal.AgentId && item.ParticipationConnectorId == context.Principal.ConnectorId);
        if (member is null) return;
        if (member.ScopeBranchId is { } scope) context.Branch = scope;
        // Generation 0 with no branch session (no session was ever requested) keeps the pre-session behaviour:
        // unfenced, written into the primary branch.
        var unfenced = member.SessionGeneration == 0 && !context.Session.Query<BranchSession>()
            .Any(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId);
        // A model action is tied to its source event. An old native session cannot invent a current generation.
        var parts = key.Split(':');
        var eventId = Guid.Empty;
        var actionKey = parts.Length == 3 && parts[0] == "act" && parts[1].Length == 33 && parts[1][0] == 'e' &&
            Guid.TryParseExact(parts[1][1..], "N", out eventId) && ActionOutputs.OutputIndex(key, $"act:{parts[1]}:") is not null;
        if (!actionKey)
        {
            if (unfenced) return;
            throw Stale();
        }
        var source = context.Session.Query<EventRecord>().SingleOrDefault(item => item.ProjectId == context.ProjectId && item.EventId == eventId);
        var delivery = source is null ? null : context.Session.Query<InboxEntry>().Where(item => item.EventSeq == source.Seq &&
                item.RecipientAgentId == member.AgentId &&
                ((item.MembershipId == null && item.ConnectorId == null) ||
                 (item.MembershipId == member.MembershipId && item.ConnectorId == member.ParticipationConnectorId)))
            .Select(item => new { item.BranchId }).FirstOrDefault();
        if (source is null || delivery is null)
        {
            if (unfenced) return;
            throw Stale();
        }

        // branch-sessions.md §4.3: the output belongs to its source event's branch and is fenced by that branch's session.
        var project = context.Session.Query<Project>().Single(item => item.Id == member.ProjectId);
        var branchId = delivery.BranchId ?? BranchSessions.BaseBranch(member, project);
        if (member.ScopeBranchId is { } scopedBranch && scopedBranch != branchId) throw Stale();
        var route = BranchSessions.Find(context.Session, member, project, branchId);
        if (route is null || !BranchSessions.IsOpen(route))
        {
            if (unfenced) return;
            throw Stale();
        }
        if (route.SessionGeneration == 0)
        {
            context.Branch = branchId;
            return;
        }
        var receipt = Receipt(route);
        if (receipt?.Generation != route.SessionGeneration || receipt.RequestId != route.SessionRequestId || receipt.State != "ready") throw Stale();
        if (source.Seq <= route.HistoryAfterEventSeq) throw Stale();
        context.Branch = branchId;
    }

    private static BusinessException Stale() => new(BusinessErrorCodes.ParticipationStale, "The native session generation is no longer current or not ready.");
}
