using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Tracks per-(membership, connector[, branch]) workspace paths so switching receivers
/// never mixes directories across hosts or overwrites other group members' workspaces.
/// </summary>
internal static class MemberConnectorWorkspaces
{
    public static MemberConnectorWorkspace? Find(
        IDataSession session,
        ProjectMember member,
        Guid connectorId,
        Guid branchId,
        bool allowDefaultFallback = false)
    {
        var entries = session.Query<MemberConnectorWorkspace>()
            .Where(item => item.ProjectId == member.ProjectId &&
                item.MembershipId == member.MembershipId &&
                item.ConnectorId == connectorId)
            .ToList();
        var exact = branchId != Guid.Empty ? entries.FirstOrDefault(item => item.BranchKey == branchId) : null;
        if (exact is not null || !allowDefaultFallback) return exact;
        return entries.FirstOrDefault(item => item.BranchKey == Guid.Empty);
    }

    public static IReadOnlyDictionary<Guid, string> MapForBranch(
        IDataSession session,
        ProjectMember member,
        Guid branchId,
        bool allowDefaultFallback = false)
    {
        var entries = session.QueryNoTracking<MemberConnectorWorkspace>()
            .Where(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId)
            .ToList();
        var map = new Dictionary<Guid, string>();
        foreach (var group in entries.GroupBy(item => item.ConnectorId))
        {
            var match = branchId != Guid.Empty ? group.FirstOrDefault(item => item.BranchKey == branchId) : null;
            if (match is null && allowDefaultFallback)
                match = group.FirstOrDefault(item => item.BranchKey == Guid.Empty);
            if (match is not null) map[group.Key] = match.WorkspacePath;
        }
        return map;
    }

    public static void Upsert(
        IDataSession session,
        ProjectMember member,
        Guid connectorId,
        Guid? branchId,
        string workspacePath,
        DateTimeOffset now,
        bool setDefaultIfMissing = false)
    {
        var entries = session.Query<MemberConnectorWorkspace>()
            .Where(item => item.ProjectId == member.ProjectId &&
                item.MembershipId == member.MembershipId &&
                item.ConnectorId == connectorId)
            .ToList();
        UpsertKey(session, entries, member, connectorId, branchId ?? Guid.Empty, workspacePath, now);
        if (setDefaultIfMissing && branchId is { } explicitBranch && explicitBranch != Guid.Empty &&
            entries.All(item => item.BranchKey != Guid.Empty))
        {
            UpsertKey(session, entries, member, connectorId, Guid.Empty, workspacePath, now);
        }
    }

    private static void UpsertKey(
        IDataSession session,
        List<MemberConnectorWorkspace> existing,
        ProjectMember member,
        Guid connectorId,
        Guid branchKey,
        string workspacePath,
        DateTimeOffset now)
    {
        var row = existing.FirstOrDefault(item => item.BranchKey == branchKey);
        if (row is null)
        {
            row = MemberConnectorWorkspace.Create(
                member.ProjectId, member.MembershipId, connectorId, branchKey, workspacePath, now);
            session.Add(row);
            existing.Add(row);
            return;
        }
        row.SetWorkspace(workspacePath, now);
    }

    public static void RememberCurrent(
        IDataSession session,
        Project project,
        ProjectMember member,
        ConversationBranch? branch,
        DateTimeOffset now)
    {
        if (member.ParticipationConnectorId is not { } previousId) return;

        var rows = BranchSessions.OpenRows(session, member);
        if (branch is not null)
        {
            var activeRoute = BranchSessions.Find(session, member, project, branch.BranchId);
            var activePath = ResolveRememberedPath(session, project, member, previousId, branch.BranchId, activeRoute);
            if (!string.IsNullOrWhiteSpace(activePath))
                Upsert(session, member, previousId, branch.BranchId, activePath, now);
        }

        var baseBranchId = BranchSessions.BaseBranch(member, project);
        if (branch is null || branch.BranchId != baseBranchId)
        {
            var basePath = ResolveRememberedPath(session, project, member, previousId, baseBranchId, member);
            if (!string.IsNullOrWhiteSpace(basePath))
                Upsert(session, member, previousId, baseBranchId, basePath, now);
        }

        foreach (var row in rows)
        {
            if (branch is not null && row.BranchId == branch.BranchId) continue;
            var rowPath = ResolveRememberedPath(session, project, member, previousId, row.BranchId, row);
            if (!string.IsNullOrWhiteSpace(rowPath))
                Upsert(session, member, previousId, row.BranchId, rowPath, now);
        }
    }

    private static string? ResolveRememberedPath(
        IDataSession session,
        Project project,
        ProjectMember member,
        Guid connectorId,
        Guid branchId,
        IRouteSession? route)
    {
        var routeMatchesBranch = route is not null && (route is BranchSession bs
            ? bs.BranchId == branchId
            : (route.SessionBranchId ?? project.ActiveBranchId) == branchId);
        if (routeMatchesBranch && route is not null)
        {
            var receipt = WorkspaceBindings.Receipt(route);
            if (receipt is { State: "ready", ActualPath: { } actual } &&
                !string.IsNullOrWhiteSpace(actual) &&
                receipt.Generation == route.SessionGeneration &&
                receipt.RequestId == route.SessionRequestId)
            {
                return actual;
            }
        }

        if (Find(session, member, connectorId, branchId, allowDefaultFallback: false) is { } existing &&
            !string.IsNullOrWhiteSpace(existing.WorkspacePath))
        {
            return existing.WorkspacePath;
        }

        return null;
    }

    public static string? ResolveForConnectorSelection(
        IDataSession session,
        Project project,
        ProjectMember member,
        ConversationBranch branch,
        Connector? previousConnector,
        Connector next,
        string? requestedWorkspacePath,
        bool? useDefaultWorkspace)
    {
        var endpoint = ReceiverEndpointProfiles.Find(session, next.Id);
        var prevEndpoint = previousConnector is null ? null : ReceiverEndpointProfiles.Find(session, previousConnector.Id);

        var explicitPath = CommandValidation.OptionalText(requestedWorkspacePath, "workspace_path", 500);
        explicitPath = string.IsNullOrWhiteSpace(explicitPath) ? null : explicitPath.Trim();
        if (explicitPath is not null)
        {
            WorkspaceBindings.ValidateRequestedPath(explicitPath, "workspace_path");
            if (!WorkspaceBindings.IsAbsolutePath(explicitPath))
                throw Fail.Validation("The workspace path must be absolute.", "workspace_path");
            RequireEndpointCompatible(member, next.Id, endpoint, explicitPath, "workspace_path");
            if (useDefaultWorkspace == true)
            {
                var defaultForCheck = NormalizeEndpointDefault(endpoint);
                var kind = endpoint?.PathKind ?? (WorkspaceBindings.IsWindowsPath(explicitPath) ? "windows" : "posix");
                if (defaultForCheck is null || !WorkspaceBindings.PathEquals(explicitPath, defaultForCheck, kind))
                    throw Fail.Validation("workspace_path conflicts with use_default_workspace.", "workspace_path");
                return defaultForCheck;
            }
            return explicitPath;
        }

        if (useDefaultWorkspace == true)
        {
            var defaultPath = NormalizeEndpointDefault(endpoint);
            if (defaultPath is null)
                throw WorkspaceSelectionRequired(member, next.Id, branch.BranchId, "workspace_required",
                    "目标接收端未登记可用默认工作目录，请手动选择工作目录。");
            return defaultPath;
        }

        var mapped = Find(session, member, next.Id, branch.BranchId, allowDefaultFallback: false)?.WorkspacePath;
        if (mapped is not null && WorkspaceBindings.MatchesPathKind(mapped, endpoint?.PathKind))
            return mapped;

        if (project.IsDirect)
        {
            // Stay on same connector: keep this branch's current path if present, otherwise use endpoint default.
            if (previousConnector?.Id == next.Id)
            {
                var routeForBranch = BranchSessions.Find(session, member, project, branch.BranchId);
                var routePath = routeForBranch is BranchSession
                    ? routeForBranch.RequestedWorkspace
                    : (member.SessionBranchId == branch.BranchId || (member.SessionBranchId is null && branch.BranchId == project.ActiveBranchId))
                        ? (member.SessionWorkspaceOverride ?? member.RequestedWorkspace)
                        : null;
                var current = branch.WorkspacePath
                    ?? (routePath is { } req && WorkspaceBindings.IsAbsolutePath(req) ? req : null)
                    ?? NormalizeEndpointDefault(endpoint);
                if (current is not null && WorkspaceBindings.MatchesPathKind(current, endpoint?.PathKind))
                    return current;
            }

            if (endpoint is not null)
            {
                return NormalizeEndpointDefault(endpoint) ?? throw WorkspaceSelectionRequired(
                    member, next.Id, branch.BranchId, "workspace_required",
                    "目标接收端未登记可用默认工作目录，请先为该对话选择工作目录。");
            }

            // Legacy connector without endpoint profile: reuse branch path only if no conflicting root forbids it.
            var legacyPath = branch.WorkspacePath
                ?? (project.Repository is { } repo && WorkspaceBindings.IsAbsolutePath(repo) ? repo : null);
            if (legacyPath is not null && WorkspaceBindings.MatchesEndpointRoots(legacyPath, next, null))
                return legacyPath;
            return next.LocalWorkspaceRoot;
        }

        // Non-locked group conversation: keep shared group/branch directory when verified compatible;
        // otherwise require explicit per-member selection without modifying other members' paths.
        var sharedPath = branch.WorkspacePath
            ?? (project.Repository is { } repoPath && WorkspaceBindings.IsAbsolutePath(repoPath) ? repoPath : null);
        if (sharedPath is null)
        {
            if (previousConnector?.Id != next.Id && endpoint is not null)
            {
                return NormalizeEndpointDefault(endpoint) ?? throw WorkspaceSelectionRequired(
                    member, next.Id, branch.BranchId, "workspace_selection_required",
                    "无法确定目标接收端在该群聊使用的目录，请为该成员选择工作目录。");
            }
            return null;
        }

        if (!WorkspaceBindings.MatchesPathKind(sharedPath, endpoint?.PathKind))
        {
            throw WorkspaceSelectionRequired(member, next.Id, branch.BranchId, "workspace_selection_required",
                "目标接收端的系统路径格式与当前群聊目录不一致，请为该成员选择或确认工作目录。");
        }

        if (!WorkspaceBindings.MatchesEndpointRoots(sharedPath, next, endpoint))
        {
            throw WorkspaceSelectionRequired(member, next.Id, branch.BranchId, "workspace_selection_required",
                "当前群聊目录不在目标接收端的可访问目录范围内，请为该成员选择或确认工作目录。");
        }

        if (prevEndpoint?.DeviceFingerprint is { } prevHost &&
            endpoint?.DeviceFingerprint is { } nextHost &&
            !string.Equals(prevHost, nextHost, StringComparison.OrdinalIgnoreCase))
        {
            throw WorkspaceSelectionRequired(member, next.Id, branch.BranchId, "workspace_selection_required",
                "目标接收端与当前成员可能不在同一台设备，请为该成员选择或确认工作目录。");
        }

        return sharedPath;
    }

    public static bool IsBranchWorkspaceReady(
        IDataSession session,
        Project project,
        ProjectMember member,
        ConversationBranch branch) =>
        ValidateBranchDeliveryCore(session, project, member, branch, throwOnConflict: false);

    public static void RequireBranchDeliveryReady(
        IDataSession session,
        Project project,
        ProjectMember member,
        ConversationBranch branch) =>
        ValidateBranchDeliveryCore(session, project, member, branch, throwOnConflict: true);

    private static bool ValidateBranchDeliveryCore(
        IDataSession session,
        Project project,
        ProjectMember member,
        ConversationBranch branch,
        bool throwOnConflict)
    {
        if (member.ReceiverRoutingAutomatic ||
            project.ReceiversLocked ||
            project.IsTaskConversation ||
            member.ScopeBranchId is not null ||
            member.ParticipationConnectorId is not { } connectorId)
        {
            return true;
        }

        var connector = session.Query<Connector>()
            .SingleOrDefault(item => item.Id == connectorId && item.RevokedAt == null);
        if (connector is null) return true;

        var endpoint = ReceiverEndpointProfiles.Find(session, connectorId);

        var exactMapping = Find(session, member, connectorId, branch.BranchId, allowDefaultFallback: false);
        if (exactMapping is not null)
        {
            if (WorkspaceBindings.IsAbsolutePath(exactMapping.WorkspacePath) &&
                WorkspaceBindings.MatchesPathKind(exactMapping.WorkspacePath, endpoint?.PathKind))
                return true;
            if (!throwOnConflict) return false;
            throw WorkspaceSelectionRequired(member, connectorId, branch.BranchId, "workspace_selection_required",
                "当前接收端与该分支已保存的工作目录不兼容，请为该成员重新选择工作目录。");
        }

        var route = BranchSessions.Find(session, member, project, branch.BranchId);
        if (IsRouteConfirmedReady(project, member, route, connectorId, branch.BranchId, connector, endpoint))
            return true;

        var entries = session.QueryNoTracking<MemberConnectorWorkspace>()
            .Where(item => item.ProjectId == project.Id && item.MembershipId == member.MembershipId)
            .ToList();
        var otherConnectors = CollectOtherConnectorIds(session, project, member, connectorId, entries);
        var switchedConnector = otherConnectors.Count > 0 ||
            string.Equals(member.SessionCloseReason, RouteSessionCloseReasons.ConnectorChanged, StringComparison.Ordinal) ||
            session.QueryNoTracking<BranchSession>().Any(item =>
                item.ProjectId == project.Id &&
                item.MembershipId == member.MembershipId &&
                item.SessionCloseReason == RouteSessionCloseReasons.ConnectorChanged);
        var hasOtherBranchMapping = entries.Any(item => item.ConnectorId == connectorId && item.BranchKey != branch.BranchId);

        if (!switchedConnector && !hasOtherBranchMapping)
        {
            if (endpoint is not null &&
                branch.WorkspacePath is { } explicitBranchPath &&
                WorkspaceBindings.IsAbsolutePath(explicitBranchPath) &&
                !WorkspaceBindings.MatchesPathKind(explicitBranchPath, endpoint.PathKind))
            {
                if (!throwOnConflict) return false;
                throw WorkspaceSelectionRequired(member, connectorId, branch.BranchId, "workspace_selection_required",
                    "目标接收端的系统路径格式与当前分支目录不一致，请为该成员选择或确认工作目录。");
            }
            return true;
        }

        var candidatePath = project.IsDirect
            ? (string.IsNullOrWhiteSpace(branch.WorkspacePath) ? null : branch.WorkspacePath)
            : (!string.IsNullOrWhiteSpace(branch.WorkspacePath)
                ? branch.WorkspacePath
                : (project.Repository is { } repo && WorkspaceBindings.IsAbsolutePath(repo) ? repo : null));

        var referenceIds = new HashSet<Guid>(otherConnectors);
        if (!project.IsDirect)
            CollectGroupBranchReferenceConnectors(session, project, member, branch.BranchId, connectorId, referenceIds);
        referenceIds.Remove(connectorId);

        var referenceEndpoints = referenceIds
            .Select(id => ReceiverEndpointProfiles.Find(session, id))
            .ToList();

        if (endpoint is null && referenceEndpoints.All(ep => ep is null))
        {
            if (candidatePath is null || IsLegacyPathCompatible(candidatePath, connector))
                return true;
            if (!throwOnConflict) return false;
            throw WorkspaceSelectionRequired(member, connectorId, branch.BranchId, "workspace_selection_required",
                "当前接收端与该分支工作目录不兼容，请为该成员选择或确认工作目录。");
        }

        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            if (!throwOnConflict) return false;
            throw WorkspaceSelectionRequired(member, connectorId, branch.BranchId, "workspace_selection_required",
                "切换接收端或跨分支工作区后，当前分支尚未配置工作目录，请为该成员选择工作目录。");
        }

        if (!IsPathCompatibleWithEndpoint(candidatePath, connector, endpoint))
        {
            if (!throwOnConflict) return false;
            throw WorkspaceSelectionRequired(member, connectorId, branch.BranchId, "workspace_selection_required",
                "当前分支工作目录与目标接收端不兼容，请为该成员选择或确认工作目录。");
        }

        if (switchedConnector || referenceEndpoints.Count > 0)
        {
            var targetFingerprint = endpoint?.DeviceFingerprint;
            if (string.IsNullOrWhiteSpace(targetFingerprint) ||
                (switchedConnector && referenceEndpoints.Count == 0) ||
                referenceEndpoints.Any(refEp =>
                    refEp is null ||
                    string.IsNullOrWhiteSpace(refEp.DeviceFingerprint) ||
                    !string.Equals(refEp.DeviceFingerprint, targetFingerprint, StringComparison.OrdinalIgnoreCase)))
            {
                if (!throwOnConflict) return false;
                throw WorkspaceSelectionRequired(member, connectorId, branch.BranchId, "workspace_selection_required",
                    "无法确认当前分支目录与目标接收端位于同一台设备，请为该成员选择或确认工作目录。");
            }
        }

        return true;
    }

    private static bool IsRouteConfirmedReady(
        Project project,
        ProjectMember member,
        IRouteSession? route,
        Guid connectorId,
        Guid branchId,
        Connector connector,
        ReceiverEndpoint? endpoint)
    {
        if (route is null || route.SessionClosedAt is not null || route.SessionGeneration <= 0)
            return false;

        var routeMatches = route is BranchSession bs
            ? bs.BranchId == branchId && bs.ConnectorId == connectorId
            : (route.SessionBranchId ?? project.ActiveBranchId) == branchId && member.ParticipationConnectorId == connectorId;
        if (!routeMatches) return false;

        var receipt = WorkspaceBindings.Receipt(route);
        if (receipt is not { State: "ready" } ||
            receipt.Generation != route.SessionGeneration ||
            receipt.RequestId != route.SessionRequestId)
        {
            return false;
        }

        var activePath = !string.IsNullOrWhiteSpace(receipt.ActualPath)
            ? receipt.ActualPath
            : ((route as ProjectMember)?.SessionWorkspaceOverride ?? route.RequestedWorkspace);
        return string.IsNullOrWhiteSpace(activePath) ||
            (WorkspaceBindings.IsAbsolutePath(activePath) &&
             WorkspaceBindings.MatchesPathKind(activePath, endpoint?.PathKind));
    }

    private static HashSet<Guid> CollectOtherConnectorIds(
        IDataSession session,
        Project project,
        ProjectMember member,
        Guid currentConnectorId,
        IReadOnlyList<MemberConnectorWorkspace> memberEntries)
    {
        var ids = new HashSet<Guid>();
        foreach (var entry in memberEntries)
        {
            if (entry.ConnectorId != currentConnectorId)
                ids.Add(entry.ConnectorId);
        }

        foreach (var reportConnectorId in session.QueryNoTracking<ReceiverReport>()
                     .Where(item => item.ProjectId == project.Id && item.MembershipId == member.MembershipId &&
                                    item.ConnectorId != currentConnectorId)
                     .Select(item => item.ConnectorId))
        {
            ids.Add(reportConnectorId);
        }

        foreach (var branchConnectorId in session.QueryNoTracking<BranchSession>()
                     .Where(item => item.ProjectId == project.Id && item.MembershipId == member.MembershipId &&
                                    item.ConnectorId != currentConnectorId)
                     .Select(item => item.ConnectorId))
        {
            ids.Add(branchConnectorId);
        }

        foreach (var payloadJson in session.QueryNoTracking<EventRecord>()
                     .Where(item => item.ProjectId == project.Id && item.Type == "membership.receiver_changed")
                     .Select(item => item.PayloadJson)
                     .ToList())
        {
            TryAddEventConnectors(payloadJson, member.MembershipId, currentConnectorId, ids);
        }

        return ids;
    }

    private static void CollectGroupBranchReferenceConnectors(
        IDataSession session,
        Project project,
        ProjectMember member,
        Guid branchId,
        Guid currentConnectorId,
        HashSet<Guid> referenceIds)
    {
        foreach (var mappedConnectorId in session.QueryNoTracking<MemberConnectorWorkspace>()
                     .Where(item => item.ProjectId == project.Id &&
                                    item.MembershipId != member.MembershipId &&
                                    item.BranchKey == branchId &&
                                    item.ConnectorId != currentConnectorId)
                     .Select(item => item.ConnectorId))
        {
            referenceIds.Add(mappedConnectorId);
        }

        foreach (var branchConnectorId in session.QueryNoTracking<BranchSession>()
                     .Where(item => item.ProjectId == project.Id &&
                                    item.MembershipId != member.MembershipId &&
                                    item.BranchId == branchId &&
                                    item.ConnectorId != currentConnectorId &&
                                    item.SessionGeneration > 0)
                     .Select(item => item.ConnectorId))
        {
            referenceIds.Add(branchConnectorId);
        }

        foreach (var otherMember in session.QueryNoTracking<ProjectMember>()
                     .Where(item => item.ProjectId == project.Id &&
                                    item.MembershipId != member.MembershipId &&
                                    item.ParticipationConnectorId != null &&
                                    item.ParticipationConnectorId != currentConnectorId &&
                                    item.SessionGeneration > 0)
                     .ToList())
        {
            if (BranchSessions.BaseBranch(otherMember, project) == branchId &&
                otherMember.ParticipationConnectorId is { } otherConnectorId)
            {
                referenceIds.Add(otherConnectorId);
            }
        }
    }

    private static void TryAddEventConnectors(
        string payloadJson,
        Guid membershipId,
        Guid currentConnectorId,
        HashSet<Guid> ids)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!document.RootElement.TryGetProperty("membership_id", out var memberProp) ||
                memberProp.ValueKind != JsonValueKind.String ||
                !memberProp.TryGetGuid(out var eventMembershipId) ||
                eventMembershipId != membershipId)
            {
                return;
            }

            if (document.RootElement.TryGetProperty("connector_id", out var connProp) &&
                connProp.ValueKind == JsonValueKind.String &&
                connProp.TryGetGuid(out var connId) &&
                connId != Guid.Empty &&
                connId != currentConnectorId)
            {
                ids.Add(connId);
            }

            if (document.RootElement.TryGetProperty("previous_connector_id", out var prevProp) &&
                prevProp.ValueKind == JsonValueKind.String &&
                prevProp.TryGetGuid(out var prevId) &&
                prevId != Guid.Empty &&
                prevId != currentConnectorId)
            {
                ids.Add(prevId);
            }
        }
        catch (JsonException)
        {
        }
    }

    private static bool IsPathCompatibleWithEndpoint(string path, Connector connector, ReceiverEndpoint? endpoint) =>
        WorkspaceBindings.IsAbsolutePath(path) &&
        WorkspaceBindings.MatchesPathKind(path, endpoint?.PathKind) &&
        WorkspaceBindings.MatchesEndpointRoots(path, connector, endpoint);

    private static bool IsLegacyPathCompatible(string path, Connector connector)
    {
        if (!WorkspaceBindings.IsAbsolutePath(path)) return false;
        if (connector.LocalWorkspaceRoot is { } root && !string.IsNullOrWhiteSpace(root) &&
            WorkspaceBindings.IsWindowsPath(root) != WorkspaceBindings.IsWindowsPath(path))
        {
            return false;
        }
        return WorkspaceBindings.MatchesEndpointRoots(path, connector, null);
    }

    private static string? NormalizeEndpointDefault(ReceiverEndpoint? endpoint) =>
        endpoint?.DefaultWorkspace is { } path && !string.IsNullOrWhiteSpace(path) &&
        WorkspaceBindings.IsAbsolutePath(path) && WorkspaceBindings.MatchesPathKind(path, endpoint.PathKind)
            ? path.Trim()
            : null;

    private static void RequireEndpointCompatible(
        ProjectMember member,
        Guid connectorId,
        ReceiverEndpoint? endpoint,
        string path,
        string field)
    {
        if (endpoint is null) return;
        if (!WorkspaceBindings.MatchesPathKind(path, endpoint.PathKind))
            throw Fail.Validation("The workspace path does not match the receiver path kind.", field);
    }

    private static BusinessException WorkspaceSelectionRequired(
        ProjectMember member,
        Guid connectorId,
        Guid branchId,
        string reason,
        string message) =>
        new(BusinessErrorCodes.ParticipationConflict, message, new Dictionary<string, object?>
        {
            ["membership_id"] = member.MembershipId,
            ["connector_id"] = connectorId,
            ["branch_id"] = branchId,
            ["reason"] = reason
        });
}
