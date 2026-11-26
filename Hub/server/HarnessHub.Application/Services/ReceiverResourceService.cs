using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Short-lived, desktop initiated read requests. File data never enters persistent events or chat.</summary>
public sealed class ReceiverResourceService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock) : IReceiverResourceService
{
    public const int MaxFileBytes = 1024 * 1024;
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(20);
    private readonly object gate = new();
    private readonly Dictionary<Guid, Pending> pending = [];

    private sealed record Pending(Guid ProjectId, ReceiverResourceQuery Query, ReceiverResourceRequest Request)
    {
        public TaskCompletionSource<ReceiverResourceResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid? ReceiptTokenId { get; set; }
    }

    public async Task<ReceiverResourceResult> BrowseAsync(Guid projectId, ReceiverResourceQuery query,
        CancellationToken cancellationToken = default)
    {
        var principal = accessor.Current;
        if (!principal.IsAdmin) throw Fail.Forbidden("Only the desktop user may request workspace resources.");
        if (query is null || query.Operation is not ("list" or "read") || !ValidPath(query.RelativePath) ||
            query.Operation == "read" && query.RelativePath.Length == 0)
            throw Fail.Validation("A canonical relative resource path and list/read operation are required.");
        var root = await RequireRouteAsync(projectId, query, cancellationToken);
        var request = new ReceiverResourceRequest
        {
            RequestId = Guid.NewGuid(), MembershipId = query.MembershipId, ReceiverInstanceId = query.ReceiverInstanceId,
            Generation = query.Generation, WorkspaceRequestId = query.WorkspaceRequestId, ActualPath = root,
            Operation = query.Operation, RelativePath = query.RelativePath, ExpiresAt = clock.UtcNow + RequestLifetime
        };
        var item = new Pending(projectId, query, request);
        lock (gate)
        {
            RemoveExpired();
            if (pending.Count >= 128 || pending.Values.Count(row => row.ProjectId == projectId && row.Query.MembershipId == query.MembershipId) >= 8)
                throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Too many workspace resource requests are pending.");
            pending.Add(request.RequestId, item);
        }
        try
        {
            ReceiverResourceResult result;
            try { result = await item.Completion.Task.WaitAsync(RequestLifetime, cancellationToken); }
            catch (TimeoutException) { return Failure(request.RequestId, "unavailable"); }
            // A response received just before a membership, lease or workspace switch
            // must not be displayed after that switch has committed.
            if (clock.UtcNow >= request.ExpiresAt) return Failure(request.RequestId, "unavailable");
            if (await RequireRouteAsync(projectId, query, cancellationToken, receiptTokenId: item.ReceiptTokenId) != root) throw Stale();
            return result;
        }
        finally { lock (gate) pending.Remove(request.RequestId); }
    }

    public async Task<ReceiverResourceSyncResult> SyncAsync(Guid projectId, ReceiverResourceSync command,
        CancellationToken cancellationToken = default)
    {
        if (command is null || command.MembershipId == Guid.Empty || command.ReceiverInstanceId == Guid.Empty || command.Generation < 0)
            throw Fail.Validation("Workspace resources require the current receiver route identity.");
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.IsAdmin || principal.ConnectorId is not { } connectorId || principal.AgentId is null)
            throw Fail.Forbidden("Only the selected receiver may synchronize workspace resources.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        var query = new ReceiverResourceQuery
        {
            MembershipId = command.MembershipId, ConnectorId = connectorId, ReceiverInstanceId = command.ReceiverInstanceId,
            Generation = command.Generation, WorkspaceRequestId = command.WorkspaceRequestId, Operation = "list"
        };
        var root = await RequireRouteAsync(projectId, query, cancellationToken, principal.AgentId);
        lock (gate)
        {
            RemoveExpired();
            if (command.Receipt is { } receipt && pending.TryGetValue(receipt.RequestId, out var completed))
            {
                if (!Matches(completed, projectId, query, root)) throw Stale();
                ValidateReceipt(completed.Request, receipt);
                // Repeated identical delivery is harmless. It never reassigns a request.
                if (!completed.Completion.Task.IsCompleted)
                {
                    completed.ReceiptTokenId = principal.TokenId;
                    completed.Completion.TrySetResult(receipt);
                }
            }
            var next = pending.Values.FirstOrDefault(row => !row.Completion.Task.IsCompleted && Matches(row, projectId, query, root));
            return new ReceiverResourceSyncResult { Request = next?.Request };
        }
    }

    private async Task<string> RequireRouteAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken token, Guid? actorAgent = null,
        Guid? receiptTokenId = null)
    {
        if (query.MembershipId == Guid.Empty || query.ConnectorId == Guid.Empty || query.ReceiverInstanceId == Guid.Empty || query.Generation < 0)
            throw Fail.Validation("Workspace resource identity is incomplete.");
        await using var session = await sessions.BeginReadAsync(token);
        var project = session.QueryNoTracking<Project>().SingleOrDefault(row => row.Id == projectId && row.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(row => row.ProjectId == projectId && row.MembershipId == query.MembershipId)
            ?? throw Fail.NotFound("Membership");
        if (actorAgent is not null && actorAgent != member.AgentId) throw Fail.Forbidden("The resource route belongs to another member.");
        var connector = ReceiverModelSettingsRules.RequireActiveConnector(session, query.ConnectorId);
        if (connector.AgentId != member.AgentId || !connector.CanAccess(projectId)) throw Stale();
        var tokens = session.QueryNoTracking<AccessToken>().Where(row => row.ConnectorId == query.ConnectorId).ToList();
        if (!tokens.Any(row => row.IsUsable(clock.UtcNow) && (receiptTokenId is null || row.Id == receiptTokenId))) throw Stale();
        if (project.GroupProjectId is { } groupId && (!connector.CanAccess(groupId) ||
            !session.QueryNoTracking<Project>().Any(row => row.Id == groupId && row.ArchivedAt == null) ||
            !session.QueryNoTracking<ProjectMember>().Any(row => row.ProjectId == groupId && row.AgentId == member.AgentId))) throw Stale();
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == query.ConnectorId);
        var receipt = WorkspaceBindings.Receipt(member);
        var report = session.QueryNoTracking<ReceiverReport>().SingleOrDefault(row => row.ProjectId == projectId && row.MembershipId == query.MembershipId);
        if (member.ParticipationConnectorId != query.ConnectorId || member.SessionGeneration != query.Generation ||
            member.SessionRequestId != query.WorkspaceRequestId || lease?.IsHeldBy(query.ReceiverInstanceId, clock.UtcNow) != true ||
            report?.ReceiverInstanceId != query.ReceiverInstanceId || report.ConnectorId != query.ConnectorId || report.StoppedAt is not null ||
            receipt?.State != "ready" || receipt.Generation != query.Generation || receipt.RequestId != query.WorkspaceRequestId || receipt.ActualPath is null)
            throw Stale();
        var state = ReceiverTurnControls.Read(report);
        if (state?.Workspace is not { State: "ready" } reported || reported.Generation != query.Generation ||
            reported.RequestId != query.WorkspaceRequestId || reported.ActualPath != receipt.ActualPath) throw Stale();
        if (state.Capabilities.GetValueOrDefault(ReceiverCapabilityKeys.WorkspaceResources)?.State != "supported")
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The receiver does not support workspace resource reads.");
        return receipt.ActualPath;
    }

    private static bool Matches(Pending item, Guid projectId, ReceiverResourceQuery query, string root) =>
        item.ProjectId == projectId && item.Query.MembershipId == query.MembershipId && item.Query.ConnectorId == query.ConnectorId &&
        item.Query.ReceiverInstanceId == query.ReceiverInstanceId && item.Query.Generation == query.Generation &&
        item.Query.WorkspaceRequestId == query.WorkspaceRequestId && item.Request.ActualPath == root;

    private void RemoveExpired()
    {
        foreach (var pair in pending.Where(pair => pair.Value.Request.ExpiresAt <= clock.UtcNow).ToArray())
        {
            pair.Value.Completion.TrySetResult(Failure(pair.Key, "unavailable"));
            pending.Remove(pair.Key);
        }
    }

    internal static bool ValidPath(string? value) => value is not null && value.Length <= 2000 &&
        !value.Any(c => char.IsControl(c) || c is '\\' or ':') && !value.StartsWith('/') &&
        (value.Length == 0 || value.Split('/').All(part => part.Length > 0 && part is not ("." or "..") &&
            !part.EndsWith('.') && !part.EndsWith(' ') && !part.Equals(".harness", StringComparison.OrdinalIgnoreCase) && !part.Equals(".git", StringComparison.OrdinalIgnoreCase)));

    private static void ValidateReceipt(ReceiverResourceRequest request, ReceiverResourceResult result)
    {
        if (result.State == "failed")
        {
            if (result.ErrorCode is not ("unavailable" or "invalid_path" or "forbidden" or "too_large" or "stale" or "unsupported") ||
                result.Entries is not null || result.ContentBase64 is not null || result.Truncated) throw Fail.Validation("Invalid resource failure receipt.");
            return;
        }
        if (result.State != "ready" || result.ErrorCode is not null) throw Fail.Validation("Invalid resource receipt state.");
        if (request.Operation == "list")
        {
            if (result.ContentBase64 is not null || result.Entries is null || result.Entries.Count > 500) throw Fail.Validation("Invalid resource directory result.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in result.Entries)
            {
                if (entry is null || !ValidPath(entry.Name) || entry.Name.Length == 0 || entry.Name.Contains('/') || !names.Add(entry.Name) ||
                    entry.RelativePath != (request.RelativePath.Length == 0 ? entry.Name : request.RelativePath + "/" + entry.Name) ||
                    (entry.IsDirectory ? entry.SizeBytes is not null : entry.SizeBytes is null or < 0))
                    throw Fail.Validation("Invalid resource directory entry.");
            }
        }
        else
        {
            if (result.Entries is not null || result.Truncated || result.ContentBase64 is null || result.ContentBase64.Length > ((MaxFileBytes + 2) / 3) * 4)
                throw Fail.Validation("Invalid resource file result.");
            var bytes = new byte[MaxFileBytes];
            if (!Convert.TryFromBase64String(result.ContentBase64, bytes, out _)) throw Fail.Validation("Invalid bounded resource file encoding.");
        }
    }

    private static ReceiverResourceResult Failure(Guid requestId, string code) => new() { RequestId = requestId, State = "failed", ErrorCode = code };
    private static BusinessException Stale() => new(BusinessErrorCodes.ParticipationStale, "The workspace resource route is no longer current.");
}
