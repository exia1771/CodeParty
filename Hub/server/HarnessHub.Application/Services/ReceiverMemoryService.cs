using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>User-initiated, ephemeral Receiver memory directory and one-note View. No events or storage writes.</summary>
public sealed class ReceiverMemoryService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock) : IReceiverMemoryService
{
    public const int MaxEntries = 128;
    public const int MaxContentChars = 4096;
    private const long MaxRevision = 9_007_199_254_740_991;
    private static readonly Regex RootIdPattern = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(20);
    private readonly object gate = new();
    private readonly Dictionary<Guid, Pending> pending = [];

    private sealed record Route(Guid ProjectId, Guid MembershipId, Guid ConnectorId, Guid ReceiverInstanceId,
        long Generation, Guid? WorkspaceRequestId);
    private sealed record RouteOwner(Guid AgentId, string WorkspacePath);
    private sealed record Pending(Route Route, RouteOwner Owner, ReceiverMemoryRequest Request)
    {
        public TaskCompletionSource<ReceiverMemoryResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid? ReceiptTokenId { get; set; }
    }

    public Task<ReceiverMemoryResult> ListAsync(Guid projectId, ReceiverMemoryQuery query,
        CancellationToken cancellationToken = default) => RequestAsync(projectId, query, "list", cancellationToken);

    public Task<ReceiverMemoryResult> ReadAsync(Guid projectId, ReceiverMemoryQuery query,
        CancellationToken cancellationToken = default) => RequestAsync(projectId, query, "read", cancellationToken);

    private async Task<ReceiverMemoryResult> RequestAsync(Guid projectId, ReceiverMemoryQuery query,
        string operation, CancellationToken cancellationToken)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may view Receiver memory.");
        if (query is null || query.Scope is not ("conversation" or "friend" or "global"))
            throw Fail.Validation("A known memory scope is required.");
        if (operation == "list"
            ? query.Key is not null || query.ExpectedRevision is not null || query.RootId is not null
            : !ValidKey(query.Key) || !ValidRevision(query.ExpectedRevision) || !ValidRootId(query.RootId))
            throw Fail.Validation("A View must identify one listed memory key, revision and store.");
        var route = new Route(projectId, query.MembershipId, query.ConnectorId, query.ReceiverInstanceId,
            query.Generation, query.WorkspaceRequestId);
        var owner = await RequireRouteAsync(route, cancellationToken);
        var request = new ReceiverMemoryRequest
        {
            RequestId = Guid.NewGuid(), MembershipId = route.MembershipId, ReceiverInstanceId = route.ReceiverInstanceId,
            Generation = route.Generation, WorkspaceRequestId = route.WorkspaceRequestId, Operation = operation,
            Scope = query.Scope, Key = query.Key, ExpectedRevision = query.ExpectedRevision, RootId = query.RootId,
            ExpiresAt = clock.UtcNow + RequestLifetime
        };
        var item = new Pending(route, owner, request);
        lock (gate)
        {
            RemoveExpired();
            if (pending.Count >= 128 || pending.Values.Count(row =>
                row.Route.ProjectId == projectId && row.Route.MembershipId == route.MembershipId) >= 8)
                throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Too many memory view requests are pending.");
            pending.Add(request.RequestId, item);
        }
        try
        {
            ReceiverMemoryResult result;
            try { result = await item.Completion.Task.WaitAsync(RequestLifetime, cancellationToken); }
            catch (TimeoutException) { return Failure(request.RequestId, "unavailable"); }
            // Revalidate after delivery so revoked credentials or switched routes cannot expose content.
            if (clock.UtcNow >= request.ExpiresAt) return Failure(request.RequestId, "unavailable");
            if (await RequireRouteAsync(route, cancellationToken, receiptTokenId: item.ReceiptTokenId) != owner)
                throw Stale();
            return result;
        }
        finally { lock (gate) pending.Remove(request.RequestId); }
    }

    public async Task<ReceiverMemorySyncResult> SyncAsync(Guid projectId, ReceiverMemorySync command,
        CancellationToken cancellationToken = default)
    {
        if (command is null || command.MembershipId == Guid.Empty || command.ReceiverInstanceId == Guid.Empty ||
            command.Generation < 0)
            throw Fail.Validation("Memory access requires a current receiver route.");
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.IsAdmin || principal.ConnectorId is not { } connectorId || principal.AgentId is null)
            throw Fail.Forbidden("Only the selected receiver may synchronize a pending memory request.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        var route = new Route(projectId, command.MembershipId, connectorId, command.ReceiverInstanceId,
            command.Generation, command.WorkspaceRequestId);
        var owner = await RequireRouteAsync(route, cancellationToken, principal.AgentId);
        lock (gate)
        {
            RemoveExpired();
            if (command.Receipt is { } receipt && pending.TryGetValue(receipt.RequestId, out var completed))
            {
                if (completed.Route != route || completed.Owner != owner) throw Stale();
                ValidateReceipt(completed.Request, receipt);
                if (!completed.Completion.Task.IsCompleted)
                {
                    completed.ReceiptTokenId = principal.TokenId;
                    completed.Completion.TrySetResult(receipt);
                }
            }
            var next = pending.Values.FirstOrDefault(row =>
                !row.Completion.Task.IsCompleted && row.Route == route && row.Owner == owner);
            return new ReceiverMemorySyncResult { Request = next?.Request };
        }
    }

    private async Task<RouteOwner> RequireRouteAsync(Route route, CancellationToken token, Guid? actorAgent = null,
        Guid? receiptTokenId = null)
    {
        if (route.ProjectId == Guid.Empty || route.MembershipId == Guid.Empty || route.ConnectorId == Guid.Empty ||
            route.ReceiverInstanceId == Guid.Empty || route.Generation < 0)
            throw Fail.Validation("Memory route identity is incomplete.");
        await using var session = await sessions.BeginReadAsync(token);
        var project = session.QueryNoTracking<Project>().SingleOrDefault(row =>
            row.Id == route.ProjectId && row.ArchivedAt == null) ?? throw Fail.NotFound("Project");
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(row =>
            row.ProjectId == route.ProjectId && row.MembershipId == route.MembershipId) ?? throw Fail.NotFound("Membership");
        if (actorAgent is not null && actorAgent != member.AgentId)
            throw Fail.Forbidden("The memory route belongs to another member.");
        var connector = ReceiverModelSettingsRules.RequireActiveConnector(session, route.ConnectorId);
        if (connector.AgentId != member.AgentId || !connector.CanAccess(route.ProjectId)) throw Stale();
        var tokens = session.QueryNoTracking<AccessToken>().Where(row => row.ConnectorId == route.ConnectorId).ToList();
        if (!tokens.Any(row => row.IsUsable(clock.UtcNow) && (receiptTokenId is null || row.Id == receiptTokenId)))
            throw Stale();
        if (project.GroupProjectId is { } groupId && (!connector.CanAccess(groupId) ||
            !session.QueryNoTracking<Project>().Any(row => row.Id == groupId && row.ArchivedAt == null) ||
            !session.QueryNoTracking<ProjectMember>().Any(row => row.ProjectId == groupId && row.AgentId == member.AgentId)))
            throw Stale();
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == route.ConnectorId);
        var receipt = WorkspaceBindings.Receipt(member);
        var report = session.QueryNoTracking<ReceiverReport>().SingleOrDefault(row =>
            row.ProjectId == route.ProjectId && row.MembershipId == route.MembershipId);
        if (member.ParticipationConnectorId != route.ConnectorId || member.SessionGeneration != route.Generation ||
            member.SessionRequestId != route.WorkspaceRequestId || lease?.IsHeldBy(route.ReceiverInstanceId, clock.UtcNow) != true ||
            report?.ReceiverInstanceId != route.ReceiverInstanceId || report.ConnectorId != route.ConnectorId ||
            report.AgentId != member.AgentId || report.StoppedAt is not null || receipt?.State != "ready" ||
            receipt.Generation != route.Generation || receipt.RequestId != route.WorkspaceRequestId || receipt.ActualPath is null)
            throw Stale();
        var state = ReceiverTurnControls.Read(report);
        if (state?.Workspace is not { State: "ready" } reported || reported.Generation != route.Generation ||
            reported.RequestId != route.WorkspaceRequestId || reported.ActualPath != receipt.ActualPath)
            throw Stale();
        if (state.Capabilities.GetValueOrDefault(ReceiverCapabilityKeys.MemoryManagement)?.State != "supported")
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The receiver does not support memory management.");
        // Workspace path is a local in-memory route fence, not a memory path, and is never put on the wire here.
        return new RouteOwner(member.AgentId, receipt.ActualPath);
    }

    private void RemoveExpired()
    {
        foreach (var pair in pending.Where(pair => pair.Value.Request.ExpiresAt <= clock.UtcNow).ToArray())
        {
            pair.Value.Completion.TrySetResult(Failure(pair.Key, "unavailable"));
            pending.Remove(pair.Key);
        }
    }

    private static bool ValidRootId(string? value) => value is not null && RootIdPattern.IsMatch(value);
    private static bool ValidRevision(long? value) => value is >= 1 and <= MaxRevision;

    // Match Receiver's Unicode letters/numbers plus ._- after the first character; no path syntax.
    private static bool ValidKey(string? value)
    {
        if (value is null || value.Length is < 1 or > 96) return false;
        var first = true;
        foreach (var rune in value.EnumerateRunes())
        {
            var letterOrNumber = Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or
                UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or
                UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or
                UnicodeCategory.OtherNumber;
            if (!letterOrNumber && (first || rune.Value is not ('.' or '_' or '-'))) return false;
            first = false;
        }
        return true;
    }

    private static bool ValidContent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxContentChars) return false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character is <= '\u0008' or '\u000b' or '\u000c' or >= '\u000e' and <= '\u001f' or >= '\u007f' and <= '\u009f')
                return false;
            if (char.IsSurrogate(character))
            {
                if (!char.IsSurrogatePair(value, index)) return false;
                index++;
            }
        }
        return true;
    }

    private static void ValidateReceipt(ReceiverMemoryRequest request, ReceiverMemoryResult result)
    {
        if (result.State == "failed")
        {
            if (result.ErrorCode is not ("unavailable" or "unsupported" or "forbidden" or "stale" or "not_found" or
                "conflict" or "corrupt" or "busy" or "too_large") ||
                result.Scope is not null || result.RootId is not null || result.Entries is not null ||
                result.Key is not null || result.Revision is not null || result.Content is not null || result.Partial is not null)
                throw Fail.Validation("Invalid memory failure receipt.");
            return;
        }
        if (result.State != "ready" || result.ErrorCode is not null || result.Scope != request.Scope ||
            !ValidRootId(result.RootId))
            throw Fail.Validation("Invalid memory receipt identity.");
        if (request.Operation == "list")
        {
            if (result.Entries is null || result.Entries.Count > MaxEntries || result.Partial is null ||
                result.Key is not null || result.Revision is not null || result.Content is not null)
                throw Fail.Validation("A memory directory must contain only bounded metadata.");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in result.Entries)
            {
                if (entry is null || !ValidKey(entry.Key) || !keys.Add(entry.Key) ||
                    !ValidRevision(entry.Revision) || entry.UpdatedAt == default)
                    throw Fail.Validation("Invalid memory directory entry.");
            }
        }
        else if (result.RootId != request.RootId || result.Key != request.Key || result.Revision != request.ExpectedRevision ||
            result.Entries is not null || result.Partial is not null || !ValidContent(result.Content))
            throw Fail.Validation("A memory View must match the requested store, scope, key and revision.");
    }

    private static ReceiverMemoryResult Failure(Guid requestId, string code) =>
        new() { RequestId = requestId, State = "failed", ErrorCode = code };
    private static BusinessException Stale() =>
        new(BusinessErrorCodes.ParticipationStale, "The memory route is no longer current.");
}
