using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// User-controlled local Memory switches. Notes, keys, sources, bodies and
/// filesystem paths never cross this service; the Receiver keeps them locally.
/// </summary>
public sealed class ReceiverMemoryService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock) : IReceiverMemoryService
{
    private const long MaxRevision = 9_007_199_254_740_991;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromSeconds(20);
    private static readonly HashSet<string> FailureCodes = new(StringComparer.Ordinal)
    {
        "unavailable", "unsupported", "forbidden", "stale", "conflict", "corrupt", "busy"
    };

    private readonly object gate = new();
    private readonly Dictionary<Guid, ReceiverMemorySettingsState> latest = [];
    private readonly Dictionary<Guid, string> currentErrors = [];
    private readonly Dictionary<Guid, PendingUpdate> pending = [];
    private readonly Dictionary<Guid, List<Getter>> getters = [];

    private sealed record PendingUpdate(Guid RequestId, Guid ReceiverInstanceId, long ExpectedRevision,
        bool Enabled, ReceiverMemoryScopeSettings Scopes, DateTimeOffset ExpiresAt, bool Delivered,
        TaskCompletionSource<ReceiverMemorySettingsView> Completion);

    private sealed record Getter(TaskCompletionSource<ReceiverMemorySettingsView> Completion);

    public async Task<ReceiverMemorySettingsView> GetSettingsAsync(Guid connectorId, Guid receiverInstanceId,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may change Receiver memory switches.");
        await RequireReceiverAsync(connectorId, receiverInstanceId, requireCapability: true, cancellationToken);
        var waiter = new Getter(new TaskCompletionSource<ReceiverMemorySettingsView>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (gate)
        {
            if (currentErrors.TryGetValue(receiverInstanceId, out var error))
                return Failed(connectorId, receiverInstanceId, error);
            if (!getters.TryGetValue(receiverInstanceId, out var list)) getters[receiverInstanceId] = list = [];
            list.Add(waiter);
        }
        try
        {
            return await waiter.Completion.Task.WaitAsync(ReadTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return Failed(connectorId, receiverInstanceId, "unavailable");
        }
        finally
        {
            lock (gate)
            {
                if (getters.TryGetValue(receiverInstanceId, out var list))
                {
                    list.Remove(waiter);
                    if (list.Count == 0) getters.Remove(receiverInstanceId);
                }
            }
        }
    }

    public async Task<ReceiverMemorySettingsView> UpdateSettingsAsync(Guid connectorId, Guid receiverInstanceId,
        ReceiverMemorySettingsUpdate update, CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may change Receiver memory switches.");
        if (update is null || !ValidRevision(update.ExpectedRevision) || update.Scopes is null)
            throw Fail.Validation("A memory settings update needs an expected revision, master switch and three scopes.");
        await RequireReceiverAsync(connectorId, receiverInstanceId, requireCapability: true, cancellationToken);
        PendingUpdate item;
        lock (gate)
        {
            if (currentErrors.TryGetValue(receiverInstanceId, out var error))
                return Failed(connectorId, receiverInstanceId, error);
            if (pending.ContainsKey(receiverInstanceId))
                return Failed(connectorId, receiverInstanceId, "busy");
            if (!latest.TryGetValue(receiverInstanceId, out var state) || state.Revision != update.ExpectedRevision)
                return Failed(connectorId, receiverInstanceId, "conflict");
            item = new PendingUpdate(Guid.NewGuid(), receiverInstanceId, update.ExpectedRevision, update.Enabled,
                Copy(update.Scopes), clock.UtcNow + UpdateTimeout, false,
                new TaskCompletionSource<ReceiverMemorySettingsView>(TaskCreationOptions.RunContinuationsAsynchronously));
            pending.Add(receiverInstanceId, item);
        }
        try
        {
            return await item.Completion.Task.WaitAsync(UpdateTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return Failed(connectorId, receiverInstanceId, "unavailable");
        }
        finally
        {
            lock (gate)
            {
                if (pending.TryGetValue(receiverInstanceId, out var current) && current.RequestId == item.RequestId)
                    pending.Remove(receiverInstanceId);
            }
        }
    }

    public async Task<ReceiverMemorySettingsSyncResult> SyncSettingsAsync(ReceiverMemorySettingsSync command,
        CancellationToken cancellationToken = default)
    {
        if (command is null || command.ReceiverInstanceId == Guid.Empty)
            throw Fail.Validation("Memory settings synchronization requires the current receiver instance.");
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.IsAdmin || principal.ConnectorId is not { } connectorId || principal.AgentId is null)
            throw Fail.Forbidden("Only the selected receiver may synchronize memory switches.");
        await RequireReceiverAsync(connectorId, command.ReceiverInstanceId, requireCapability: false, cancellationToken);
        var instanceId = command.ReceiverInstanceId;
        lock (gate)
        {
            if (command.State is { } state)
            {
                ValidateState(state);
                // While a user change is pending, only its matching receipt may move
                // the confirmed revision. An unsolicited state update must not look
                // like the change was applied.
                if (!pending.ContainsKey(instanceId))
                {
                    if (!latest.TryGetValue(instanceId, out var known) || state.Revision > known.Revision
                        || state.Revision == known.Revision && SameSettings(state, known))
                        latest[instanceId] = Copy(state);
                    currentErrors.Remove(instanceId);
                    if (getters.Remove(instanceId, out var waiting))
                        foreach (var waiter in waiting) waiter.Completion.TrySetResult(Ready(connectorId, instanceId, state));
                }
            }
            else if (command.ErrorCode is { } error)
            {
                if (!FailureCodes.Contains(error)) throw Fail.Validation("Unknown memory settings error code.");
                currentErrors[instanceId] = error;
                if (getters.Remove(instanceId, out var waiting))
                    foreach (var waiter in waiting) waiter.Completion.TrySetResult(Failed(connectorId, instanceId, error));
            }

            if (command.Receipt is { } receipt)
            {
                if (!pending.TryGetValue(instanceId, out var current) || current.RequestId != receipt.RequestId)
                    throw Fail.Validation("The memory settings receipt does not match a pending request.");
                if (current.ExpiresAt <= clock.UtcNow)
                {
                    pending.Remove(instanceId);
                }
                else if (receipt.State == "failed")
                {
                    if (receipt.Settings is not null || receipt.ErrorCode is null || !FailureCodes.Contains(receipt.ErrorCode))
                        throw Fail.Validation("Invalid memory settings failure receipt.");
                    pending.Remove(instanceId);
                    current.Completion.TrySetResult(Failed(connectorId, instanceId, receipt.ErrorCode));
                }
                else
                {
                    if (receipt.State != "ready" || receipt.ErrorCode is not null || receipt.Settings is not { } saved)
                        throw Fail.Validation("A ready memory settings receipt must carry the saved switches.");
                    ValidateState(saved);
                    if (saved.Revision != current.ExpectedRevision + 1 || saved.Enabled != current.Enabled
                        || !SameScopes(saved.Scopes, current.Scopes))
                        throw Fail.Validation("The memory settings receipt does not match the requested change.");
                    latest[instanceId] = Copy(saved);
                    currentErrors.Remove(instanceId);
                    pending.Remove(instanceId);
                    current.Completion.TrySetResult(Ready(connectorId, instanceId, saved));
                }
            }

            if (pending.TryGetValue(instanceId, out var next) && !next.Delivered && next.ExpiresAt > clock.UtcNow)
            {
                pending[instanceId] = next with { Delivered = true };
                return new ReceiverMemorySettingsSyncResult
                {
                    Request = new ReceiverMemorySettingsRequest
                    {
                        RequestId = next.RequestId,
                        ReceiverInstanceId = next.ReceiverInstanceId,
                        Operation = "update",
                        ExpectedRevision = next.ExpectedRevision,
                        Enabled = next.Enabled,
                        Scopes = Copy(next.Scopes),
                        ExpiresAt = next.ExpiresAt
                    }
                };
            }
            if (next is not null && next.ExpiresAt <= clock.UtcNow) pending.Remove(instanceId);
            return new ReceiverMemorySettingsSyncResult();
        }
    }

    private async Task RequireReceiverAsync(Guid connectorId, Guid receiverInstanceId, bool requireCapability,
        CancellationToken cancellationToken)
    {
        if (connectorId == Guid.Empty || receiverInstanceId == Guid.Empty)
            throw Fail.Validation("Memory settings require a current receiver instance.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        ReceiverModelSettingsRules.RequireActiveConnector(session, connectorId);
        var tokens = session.QueryNoTracking<AccessToken>().Where(row => row.ConnectorId == connectorId).ToList();
        if (!tokens.Any(row => row.IsUsable(clock.UtcNow)))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The connector token is no longer usable.");
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == connectorId);
        if (lease?.IsHeldBy(receiverInstanceId, clock.UtcNow) != true)
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The receiver instance is no longer current.");
        if (!requireCapability) return;
        var reports = session.QueryNoTracking<ReceiverReport>().Where(row =>
            row.ConnectorId == connectorId && row.ReceiverInstanceId == receiverInstanceId && row.StoppedAt == null).ToList();
        var supported = reports.Any(report =>
        {
            var state = ReceiverTurnControls.Read(report);
            return state?.Capabilities.GetValueOrDefault(ReceiverCapabilityKeys.MemorySettings)?.State ==
                ReceiverCapabilityStates.Supported;
        });
        if (!supported)
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The receiver does not support memory settings.");
    }

    private static void ValidateState(ReceiverMemorySettingsState state)
    {
        if (state.Revision is < 0 or > MaxRevision || state.Scopes is null)
            throw Fail.Validation("Invalid memory settings state.");
    }

    private static ReceiverMemorySettingsView Ready(Guid connectorId, Guid receiverInstanceId, ReceiverMemorySettingsState state) =>
        new() { ConnectorId = connectorId, ReceiverInstanceId = receiverInstanceId, State = "ready", Settings = Copy(state) };

    private static ReceiverMemorySettingsView Failed(Guid connectorId, Guid receiverInstanceId, string code) =>
        new() { ConnectorId = connectorId, ReceiverInstanceId = receiverInstanceId, State = "failed", ErrorCode = code };

    private static bool ValidRevision(long value) => value is >= 0 and <= MaxRevision;

    private static ReceiverMemoryScopeSettings Copy(ReceiverMemoryScopeSettings value) =>
        new() { Conversation = value.Conversation, Friend = value.Friend, Global = value.Global };

    private static ReceiverMemorySettingsState Copy(ReceiverMemorySettingsState value) =>
        new() { Revision = value.Revision, Enabled = value.Enabled, Scopes = Copy(value.Scopes) };

    private static bool SameScopes(ReceiverMemoryScopeSettings left, ReceiverMemoryScopeSettings right) =>
        left.Conversation == right.Conversation && left.Friend == right.Friend && left.Global == right.Global;

    private static bool SameSettings(ReceiverMemorySettingsState left, ReceiverMemorySettingsState right) =>
        left.Enabled == right.Enabled && SameScopes(left.Scopes, right.Scopes);
}
