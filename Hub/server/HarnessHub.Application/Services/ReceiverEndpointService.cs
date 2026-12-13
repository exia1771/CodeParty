using System.Collections.Concurrent;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed class ReceiverEndpointService(IDataSessionFactory sessions, IPrincipalAccessor accessor, IClock clock) : IReceiverEndpointService
{
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(12);
    private const int MaxWaitMs = 8000;
    private const int MaxDirectories = 500;
    private readonly ConcurrentDictionary<Guid, PendingDirectory> requests = new();
    private readonly ConcurrentDictionary<Guid, PendingVerify> verifyRequests = new();
    private readonly ConcurrentDictionary<Guid, EndpointCapabilities> capabilities = new();
    private readonly ConcurrentDictionary<EndpointIdentity, TaskCompletionSource> waiters = new();

    private readonly record struct EndpointIdentity(Guid ConnectorId, Guid InstallationId, Guid InstanceId);
    private sealed record EndpointCapabilities(Guid InstallationId, Guid InstanceId, bool SupportsDirectoryVerify, bool SupportsAbsoluteBrowse);

    private sealed record PendingDirectory(Guid InstallationId, Guid InstanceId, ReceiverDirectoryRequest Request)
    {
        public TaskCompletionSource<ReceiverDirectoryView> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record PendingVerify(
        Guid InstallationId,
        Guid InstanceId,
        ReceiverDirectoryVerifyRequest Request,
        IReadOnlyList<string>? ExpectedBrowseRoots)
    {
        public TaskCompletionSource<ReceiverDirectoryVerifyView> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<ReceiverEndpointSyncResult> SyncAsync(ReceiverEndpointSync command, CancellationToken cancellationToken = default)
    {
        var principal = accessor.Current;
        if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId is not { } connectorId || principal.TokenId is not { } tokenId)
            throw Fail.Forbidden("Receiver endpoint synchronization requires an access token.");
        if (command is null || command.InstallationId == Guid.Empty || command.ReceiverInstanceId == Guid.Empty || command.Profile is null)
            throw Fail.Validation("Receiver installation, instance and profile are required.");

        var profile = ValidateProfile(command.Profile);
        var identity = new EndpointIdentity(connectorId, command.InstallationId, command.ReceiverInstanceId);
        // Repeated directory polls usually carry an unchanged profile and need only a snapshot.
        bool needsRegistration;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            RequireSyncIdentity(session, identity, tokenId);
            var endpoint = session.QueryNoTracking<ReceiverEndpoint>().SingleOrDefault(item => item.ConnectorId == connectorId);
            needsRegistration = endpoint?.MatchesRegistration(command.InstallationId, command.ReceiverInstanceId,
                profile.DisplayName, profile.DefaultWorkspace, profile.PathKind, profile.DeviceFingerprint, profile.BrowseRoots) != true;
        }

        if (needsRegistration)
        {
            await using var session = await sessions.BeginWriteAsync(cancellationToken);
            // A previous authenticated request cannot change a stale instance's profile after takeover.
            RequireSyncIdentity(session, identity, tokenId);

            var endpoint = session.Query<ReceiverEndpoint>().SingleOrDefault(item => item.ConnectorId == connectorId);
            if (endpoint is null)
            {
                endpoint = ReceiverEndpoint.Create(connectorId);
                session.Add(endpoint);
            }
            if (endpoint.Register(command.InstallationId, command.ReceiverInstanceId, profile.DisplayName,
                profile.DefaultWorkspace, profile.PathKind, profile.DeviceFingerprint, profile.BrowseRoots))
                await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
        }

        capabilities[connectorId] = new EndpointCapabilities(command.InstallationId, command.ReceiverInstanceId,
            profile.SupportsDirectoryVerify, profile.SupportsAbsoluteBrowse);

        if (command.WaitMs <= 0 || command.Receipt is not null || command.VerifyReceipt is not null)
            return CollectRequests(identity, command, profile);

        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!waiters.TryAdd(identity, wake)) return CollectRequests(identity, command, profile);
        try
        {
            // Register first, then check: a request arriving between these operations both signals
            // the waiter and remains in the dictionary until its desktop caller finishes.
            var result = CollectRequests(identity, command, profile);
            if (result.Request is not null || result.VerifyRequest is not null) return result;
            try
            {
                await wake.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(command.WaitMs, MaxWaitMs)), cancellationToken);
            }
            catch (TimeoutException)
            {
                return result;
            }

            await using (var session = await sessions.BeginReadAsync(cancellationToken))
                RequireSyncIdentity(session, identity, tokenId);
            return CollectRequests(identity, command, profile);
        }
        finally
        {
            waiters.TryRemove(identity, out _);
        }
    }

    private void RequireSyncIdentity(IDataSession session, EndpointIdentity identity, Guid tokenId)
    {
        var at = clock.UtcNow;
        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(item => item.Id == identity.ConnectorId);
        var token = session.QueryNoTracking<AccessToken>().SingleOrDefault(item => item.Id == tokenId && item.ConnectorId == identity.ConnectorId);
        if (connector is not { IsActive: true } || token?.IsUsable(at) != true)
            throw Fail.Forbidden("Receiver access is no longer active.");
        ReceiverEndpointProfiles.RequireInstallation(session, identity.ConnectorId, identity.InstallationId);
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == identity.ConnectorId);
        if (lease is null || lease.InstallationId != identity.InstallationId || !lease.IsHeldBy(identity.InstanceId, at))
            throw new BusinessException(BusinessErrorCodes.ParticipationConflict, "接收端还没有有效的租约，请重新连接。");
    }

    private void Wake(Guid connectorId, Guid installationId, Guid instanceId)
    {
        if (waiters.TryGetValue(new EndpointIdentity(connectorId, installationId, instanceId), out var wake))
            wake.TrySetResult();
    }

    private ReceiverEndpointSyncResult CollectRequests(EndpointIdentity identity, ReceiverEndpointSync command, ReceiverEndpointProfile profile)
    {
        var connectorId = identity.ConnectorId;

        ReceiverDirectoryRequest? nextBrowse = null;
        if (requests.TryGetValue(connectorId, out var pending) && !pending.Reply.Task.IsCompleted &&
            pending.InstallationId == command.InstallationId && pending.InstanceId == command.ReceiverInstanceId &&
            pending.Request.ExpiresAt > clock.UtcNow)
        {
            if (pending.Request.AbsolutePath is not null && !profile.SupportsAbsoluteBrowse)
            {
                pending.Reply.TrySetResult(Failed("browse_unsupported"));
            }
            else if (pending.Request.AbsolutePath is null && !ContainsRoot(profile.BrowseRoots, pending.Request.Root, profile.PathKind))
            {
                pending.Reply.TrySetResult(Failed("root_changed"));
            }
            else if (command.Receipt is { } receipt && receipt.RequestId == pending.Request.RequestId)
            {
                pending.Reply.TrySetResult(ValidateReceipt(pending.Request, receipt, profile.PathKind));
            }
            else
            {
                nextBrowse = pending.Request;
            }
        }

        ReceiverDirectoryVerifyRequest? nextVerify = null;
        if (verifyRequests.TryGetValue(connectorId, out var pendingVerify) && !pendingVerify.Reply.Task.IsCompleted &&
            pendingVerify.Request.ExpiresAt > clock.UtcNow)
        {
            if (pendingVerify.InstallationId != command.InstallationId || pendingVerify.InstanceId != command.ReceiverInstanceId)
            {
                pendingVerify.Reply.TrySetResult(FailedVerify("instance_changed", profile.BrowseRoots, command.ReceiverInstanceId));
            }
            else if (!profile.SupportsDirectoryVerify)
            {
                pendingVerify.Reply.TrySetResult(FailedVerify("unsupported", profile.BrowseRoots, command.ReceiverInstanceId));
            }
            else if (pendingVerify.ExpectedBrowseRoots is { } expected &&
                     !RootsMatch(profile.BrowseRoots, expected, profile.PathKind))
            {
                pendingVerify.Reply.TrySetResult(FailedVerify("root_changed", profile.BrowseRoots, command.ReceiverInstanceId));
            }
            else if (command.VerifyReceipt is { } verifyReceipt && verifyReceipt.RequestId == pendingVerify.Request.RequestId)
            {
                pendingVerify.Reply.TrySetResult(ValidateVerifyReceipt(verifyReceipt, profile, command.ReceiverInstanceId));
            }
            else
            {
                nextVerify = pendingVerify.Request;
            }
        }

        return new ReceiverEndpointSyncResult { Request = nextBrowse, VerifyRequest = nextVerify };
    }

    public async Task<ReceiverDirectoryView> BrowseAsync(Guid connectorId, ReceiverDirectoryQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop administrator can browse a receiver.");
        if (query is null || !ValidRelativePath(query.RelativePath))
            throw Fail.Validation("relative_path must stay inside the advertised directory.", "relative_path");
        var absolutePath = query.AbsolutePath;
        if (absolutePath is not null && (!IsValidAbsoluteDirectoryPath(absolutePath) ||
            !string.IsNullOrEmpty(query.Root) || query.RelativePath.Length != 0))
            return Failed("invalid_path");
        if (absolutePath is not null && HasPrivateHarnessSegment(absolutePath, absolutePath.StartsWith('/') && !absolutePath.StartsWith("//") ? "posix" : "windows"))
            return Failed("private_directory");

        PendingDirectory pending;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            var now = clock.UtcNow;
            var connector = session.QueryNoTracking<Connector>().SingleOrDefault(item => item.Id == connectorId && item.RevokedAt == null)
                ?? throw Fail.NotFound("Receiver");
            var endpoint = ReceiverEndpointProfiles.Find(session, connector.Id);
            if (endpoint is not { InstallationId: { } installationId, ReceiverInstanceId: { } instanceId, PathKind: { } pathKind })
                return Failed("browse_unavailable");
            var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
            if (!ReceiverEndpointProfiles.IsReady(endpoint, lease, now) || !ReceiverEndpointProfiles.CanInvite(session, connector, now))
                return Failed("receiver_offline");
            var root = string.Empty;
            if (absolutePath is not null)
            {
                if (!capabilities.TryGetValue(connectorId, out var cap) || cap.InstallationId != installationId ||
                    cap.InstanceId != instanceId || !cap.SupportsAbsoluteBrowse)
                    return Failed("browse_unsupported");
            }
            else
            {
                root = endpoint.BrowseRoots.FirstOrDefault(value => PathEquals(value, query.Root, pathKind))
                    ?? throw Fail.Validation("root must be advertised by the selected receiver.", "root");
            }
            pending = new PendingDirectory(installationId, instanceId, new ReceiverDirectoryRequest
            {
                RequestId = Guid.NewGuid(), Root = root, RelativePath = query.RelativePath,
                AbsolutePath = absolutePath, ExpiresAt = now + RequestLifetime
            });
        }

        if (!requests.TryAdd(connectorId, pending)) return Failed("browse_busy");
        Wake(connectorId, pending.InstallationId, pending.InstanceId);
        try { return await pending.Reply.Task.WaitAsync(RequestLifetime, cancellationToken); }
        catch (TimeoutException) { return Failed("browse_timeout"); }
        finally { requests.TryRemove(connectorId, out _); }
    }

    public async Task<ReceiverDirectoryVerifyView> VerifyAsync(Guid connectorId, ReceiverDirectoryVerifyQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop administrator can verify a receiver directory.");
        var candidate = query?.Path?.Trim();
        if (string.IsNullOrEmpty(candidate) || candidate.Length > 500 || candidate.Any(char.IsControl) ||
            candidate.StartsWith("\\\\?\\", StringComparison.Ordinal) || candidate.StartsWith("\\\\.\\", StringComparison.Ordinal))
            return FailedVerify("invalid_path");
        if (HasPrivateHarnessSegment(candidate))
            return FailedVerify("private_directory");
        if (!WorkspaceBindings.IsAbsolutePath(candidate))
            return FailedVerify("invalid_path");

        PendingVerify pending;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            var now = clock.UtcNow;
            var connector = session.QueryNoTracking<Connector>().SingleOrDefault(item => item.Id == connectorId && item.RevokedAt == null)
                ?? throw Fail.NotFound("Receiver");
            var endpoint = ReceiverEndpointProfiles.Find(session, connector.Id);
            if (endpoint is not { InstallationId: { } installationId, ReceiverInstanceId: { } instanceId, PathKind: { } pathKind })
                return FailedVerify("verify_unavailable");
            var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
            if (!ReceiverEndpointProfiles.IsReady(endpoint, lease, now) || !ReceiverEndpointProfiles.CanInvite(session, connector, now))
                return FailedVerify("receiver_offline", endpoint.BrowseRoots);
            if (query?.ExpectedReceiverInstanceId is { } expectedInstance && expectedInstance != instanceId)
                return FailedVerify("instance_changed", endpoint.BrowseRoots, instanceId);
            if (query?.ExpectedBrowseRoots is { } expected && !RootsMatch(endpoint.BrowseRoots, expected, pathKind))
                return FailedVerify("root_changed", endpoint.BrowseRoots, instanceId);
            if (capabilities.TryGetValue(connectorId, out var cap) &&
                cap.InstallationId == installationId && cap.InstanceId == instanceId && !cap.SupportsDirectoryVerify)
                return FailedVerify("unsupported", endpoint.BrowseRoots, instanceId);

            pending = new PendingVerify(
                installationId,
                instanceId,
                new ReceiverDirectoryVerifyRequest
                {
                    RequestId = Guid.NewGuid(),
                    Path = candidate,
                    ExpiresAt = now + RequestLifetime
                },
                query?.ExpectedBrowseRoots?.ToArray());
        }

        if (!verifyRequests.TryAdd(connectorId, pending)) return FailedVerify("verify_busy");
        Wake(connectorId, pending.InstallationId, pending.InstanceId);
        try { return await pending.Reply.Task.WaitAsync(RequestLifetime, cancellationToken); }
        catch (TimeoutException) { return FailedVerify("verify_timeout"); }
        finally { verifyRequests.TryRemove(connectorId, out _); }
    }

    private static ReceiverEndpointProfile ValidateProfile(ReceiverEndpointProfile profile)
    {
        var name = CommandValidation.Text(profile.DisplayName, "display_name", 1, 120).Trim();
        if (name.Length == 0 || name.Any(char.IsControl)) throw Fail.Validation("Invalid receiver display name.", "display_name");
        if (profile.PathKind is not ("windows" or "posix")) throw Fail.Validation("path_kind must be windows or posix.", "path_kind");
        var defaultWorkspace = ValidatePath(profile.DefaultWorkspace, profile.PathKind, "default_workspace");
        if (profile.BrowseRoots is null || profile.BrowseRoots.Count > 16) throw Fail.Validation("A receiver can advertise at most 16 browse roots.", "browse_roots");
        var roots = profile.BrowseRoots.Select(root => ValidatePath(root, profile.PathKind, "browse_roots"))
            .Distinct(profile.PathKind == "windows" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        var device = profile.DeviceFingerprint;
        if (device is not null && (profile.PathKind != "windows" || device.Length != 64 || device.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))
            throw Fail.Validation("device_fingerprint must be a lowercase SHA-256 for windows paths.", "device_fingerprint");
        return profile with { DisplayName = name, DefaultWorkspace = defaultWorkspace, BrowseRoots = roots };
    }

    private static string ValidatePath(string path, string pathKind, string field)
    {
        var value = CommandValidation.Text(path, field, 1, 500);
        WorkspaceBindings.ValidateRequestedPath(value, field);
        var windows = value.Length > 2 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/'
            || value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal);
        if (pathKind == "windows" ? !windows : !value.StartsWith('/') || windows)
            throw Fail.Validation("Path must match the receiver's path kind.", field);
        if (pathKind == "windows" && (value.StartsWith("\\\\?\\", StringComparison.Ordinal) || value.StartsWith("\\\\.\\", StringComparison.Ordinal)))
            throw Fail.Validation("Device paths cannot be browse roots.", field);
        return value;
    }

    private static bool IsValidAbsoluteDirectoryPath(string value) =>
        value.Length is > 0 and <= 500 && !value.Any(char.IsControl) && WorkspaceBindings.IsAbsolutePath(value) &&
        !value.Replace('/', '\\').StartsWith("\\\\?\\", StringComparison.Ordinal) &&
        !value.Replace('/', '\\').StartsWith("\\\\.\\", StringComparison.Ordinal);

    private static bool IsWindowsAbsolutePath(string value) =>
        value.Length > 2 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/'
        || value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal);

    private static bool HasPrivateHarnessSegment(string path, string? kind = null) =>
        path.Split(kind == "posix" ? ['/'] : ['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.TrimEnd(' ', '.').Equals(".harness", StringComparison.OrdinalIgnoreCase));

    private static bool ValidSegment(string? value) => value is { Length: > 0 and <= 255 } &&
        value is not ("." or "..") && !value.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals(".harness", StringComparison.OrdinalIgnoreCase) && value[^1] is not ('.' or ' ') &&
        !value.Any(c => char.IsControl(c) || c is '\\' or '/' or ':');

    private static bool ValidRelativePath(string? value) => value is { Length: <= 500 } &&
        (value.Length == 0 || value.Split('/').All(ValidSegment));

    private static bool ValidAbsoluteEntryName(string? name, string kind) =>
        name is { Length: > 0 and <= 255 } && name is not ("." or "..") &&
        !HasPrivateHarnessSegment(name, kind) && !name.Any(c => char.IsControl(c) || c == '/') &&
        (kind != "windows" || name[^1] is not ('.' or ' ') && !name.Any(c => c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*'));

    private static string NormalizePathKey(string value, string kind)
    {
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

    private static bool PathEquals(string left, string? right, string kind) =>
        right is not null && string.Equals(NormalizePathKey(left, kind), NormalizePathKey(right, kind), StringComparison.Ordinal);

    private static bool ContainsRoot(IReadOnlyList<string> roots, string path, string kind) => roots.Any(root => PathEquals(root, path, kind));

    private static bool IsInsideAnyRoot(IReadOnlyList<string> roots, string candidate, string kind)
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

    private static bool RootsMatch(IReadOnlyList<string> current, IReadOnlyList<string> expected, string kind)
    {
        if (current.Count != expected.Count) return false;
        var currentSet = current.Select(item => NormalizePathKey(item, kind)).ToHashSet(StringComparer.Ordinal);
        var expectedSet = expected.Select(item => NormalizePathKey(item, kind)).ToHashSet(StringComparer.Ordinal);
        return currentSet.SetEquals(expectedSet);
    }

    private static ReceiverDirectoryView ValidateReceipt(ReceiverDirectoryRequest request, ReceiverDirectoryReceipt receipt, string pathKind)
    {
        if (receipt.State == "failed")
            return Failed(receipt.ErrorCode is "unavailable" or "invalid_path" or "offline" or "not_found" or "not_directory"
                or "permission_denied" or "unsupported_path_kind" or "private_directory" or "directory_unavailable" or "stale"
                ? receipt.ErrorCode : "browse_failed");
        if (receipt.State != "ready" || receipt.Entries is null || receipt.Entries.Count > MaxDirectories) return Failed("invalid_receipt");
        var names = new HashSet<string>(pathKind == "windows" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (request.AbsolutePath is not null)
        {
            var canonical = receipt.CanonicalPath;
            if (canonical is null || !IsValidAbsoluteDirectoryPath(canonical) || HasPrivateHarnessSegment(canonical, pathKind) ||
                (pathKind == "windows" ? !IsWindowsAbsolutePath(canonical) : !canonical.StartsWith('/') || IsWindowsAbsolutePath(canonical)) ||
                receipt.Entries.Any(entry => entry is null || !ValidAbsoluteEntryName(entry.Name, pathKind) ||
                    !names.Add(entry.Name) || entry.RelativePath != entry.Name))
                return Failed("invalid_receipt");
            return new ReceiverDirectoryView { State = "ready", Entries = receipt.Entries.ToArray(), Truncated = receipt.Truncated, CanonicalPath = canonical };
        }

        var prefix = request.RelativePath.Length == 0 ? "" : request.RelativePath + "/";
        if (receipt.Entries.Any(entry => entry is null || !ValidSegment(entry.Name) ||
            !names.Add(entry.Name) || entry.RelativePath != prefix + entry.Name || !ValidRelativePath(entry.RelativePath)))
            return Failed("invalid_receipt");
        return new ReceiverDirectoryView { State = "ready", Entries = receipt.Entries.ToArray(), Truncated = receipt.Truncated };
    }

    private static ReceiverDirectoryVerifyView ValidateVerifyReceipt(ReceiverDirectoryVerifyReceipt receipt, ReceiverEndpointProfile profile, Guid instanceId)
    {
        if (receipt.State == "failed")
        {
            var code = receipt.ErrorCode is "not_found" or "not_directory" or "permission_denied"
                or "unsupported_path_kind" or "private_directory" or "invalid_path"
                or "directory_unavailable" or "stale" or "offline" or "unsupported"
                ? receipt.ErrorCode
                : "verify_failed";
            return FailedVerify(code, profile.BrowseRoots, instanceId);
        }
        if (receipt.State != "ready" || string.IsNullOrWhiteSpace(receipt.CanonicalPath))
            return FailedVerify("invalid_receipt", profile.BrowseRoots, instanceId);
        string canonical;
        try
        {
            canonical = ValidatePath(receipt.CanonicalPath.Trim(), profile.PathKind, "canonical_path");
        }
        catch (BusinessException)
        {
            return FailedVerify("invalid_receipt", profile.BrowseRoots, instanceId);
        }
        return new ReceiverDirectoryVerifyView
        {
            State = "ready",
            CanonicalPath = canonical,
            PathKind = profile.PathKind,
            InBrowseRoots = IsInsideAnyRoot(profile.BrowseRoots, canonical, profile.PathKind),
            BrowseRoots = profile.BrowseRoots.ToArray(),
            ReceiverInstanceId = instanceId
        };
    }

    private static ReceiverDirectoryView Failed(string code) => new() { State = "failed", ErrorCode = code };

    private static ReceiverDirectoryVerifyView FailedVerify(string code, IReadOnlyList<string>? roots = null, Guid? instanceId = null) => new()
    {
        State = "failed",
        ErrorCode = code,
        BrowseRoots = roots?.ToArray() ?? Array.Empty<string>(),
        ReceiverInstanceId = instanceId
    };
}
