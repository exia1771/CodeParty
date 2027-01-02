using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Service;

/// <summary>One short-lived invitation per tenant. Only approved, hashed credentials survive restart.</summary>
internal sealed class LinkedDeviceRegistry(TenantRegistry tenants, TimeProvider clock)
{
    private const int MaxDevices = 16;
    private sealed record StoredDevice(LinkedDevice Device, string TokenHash);
    private sealed record DeviceFile(Guid TenantId, IReadOnlyList<StoredDevice> Devices);
    private sealed record Active(StoredDevice Entry, CancellationTokenSource Revoked);
    private sealed record Invitation(Guid Id, string Hash, DateTimeOffset ExpiresAt,
        PendingDevice? Pending = null, string? DeviceHash = null);

    private sealed class State
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly ConcurrentDictionary<Guid, Active> Devices = new();
        public Invitation? Invitation;
        public DateTimeOffset NextIssue;
    }

    private readonly ConcurrentDictionary<Guid, State> states = new();
    private string FileFor(TenantRecord tenant) => Path.Combine(tenants.DirectoryFor(tenant), "linked-devices.json");

    private State Get(TenantRecord tenant) => states.GetOrAdd(tenant.TenantId, _ =>
    {
        var state = new State();
        var path = FileFor(tenant);
        if (!File.Exists(path)) return state;
        if (new FileInfo(path).Length > 64 * 1024) throw new InvalidDataException();
        var file = JsonSerializer.Deserialize<DeviceFile>(File.ReadAllText(path), HarnessJson.Options);
        if (file is null || file.TenantId != tenant.TenantId || file.Devices.Count > MaxDevices)
            throw new InvalidDataException();
        foreach (var item in file.Devices)
        {
            if (item.Device.ClientId == Guid.Empty || item.Device.ClientId == tenant.ClientId ||
                item.TokenHash.Length != 64 || !item.TokenHash.All(char.IsAsciiHexDigit) ||
                !state.Devices.TryAdd(item.Device.ClientId, new Active(item, new())))
                throw new InvalidDataException();
        }
        return state;
    });

    private Task SaveAsync(TenantRecord tenant, IEnumerable<StoredDevice> devices) =>
        DesktopTokenFile.WriteProtectedAsync(FileFor(tenant),
            JsonSerializer.Serialize(new DeviceFile(tenant.TenantId, devices.ToArray()), HarnessJson.Options));

    private static string Token(string prefix, Guid tenantId) =>
        $"{prefix}.{tenantId:N}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}";

    private static GatewayFailure InvalidInvite() => new(404, "NOT_FOUND", "This device invitation is unavailable.");
    private static GatewayFailure Full() => new(409, "DEVICE_LIMIT", "Remove an existing device before pairing another.");

    public async Task<DeviceInvitation> CreateAsync(TenantRecord tenant)
    {
        var state = Get(tenant);
        await state.Gate.WaitAsync();
        try
        {
            var now = clock.GetUtcNow();
            if (state.Devices.Count >= MaxDevices) throw Full();
            if (now < state.NextIssue) throw new GatewayFailure(429, "RATE_LIMITED", "Try again shortly.");
            state.NextIssue = now.AddSeconds(2);
            var token = Token(LinkedDevices.InvitationPrefix, tenant.TenantId);
            var invite = state.Invitation = new Invitation(Guid.NewGuid(), TenantCredential.Hash(token), now.AddSeconds(90));
            return new DeviceInvitation(invite.Id, token, invite.ExpiresAt);
        }
        finally { state.Gate.Release(); }
    }

    // The claimant receives its own random credential exactly once. It is inert until the owner
    // approves the matching client ID. A lost claim response requires a fresh invitation.
    public async Task<DeviceClaimResult> ClaimAsync(string token, DeviceClaim claim)
    {
        var name = claim.Name.Trim();
        if (name.Length is < 1 or > 64 || name.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new GatewayFailure(422, "VALIDATION_ERROR", "Invalid device name.");
        if (!TenantCredential.TryRead(token, LinkedDevices.InvitationPrefix, out var id) ||
            tenants.Find(id) is not { } tenant) throw InvalidInvite();
        var state = Get(tenant);
        await state.Gate.WaitAsync();
        try
        {
            if (state.Invitation is not { Pending: null } invite || clock.GetUtcNow() >= invite.ExpiresAt ||
                !TenantCredential.Matches(token, invite.Hash)) throw InvalidInvite();
            var deviceToken = Token(LinkedDevices.TokenPrefix, id);
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var request = new PendingDevice(invite.Id, Guid.NewGuid(), name, code, invite.ExpiresAt);
            state.Invitation = invite with { Pending = request, DeviceHash = TenantCredential.Hash(deviceToken) };
            return new DeviceClaimResult(id, request.ClientId, deviceToken, code, invite.ExpiresAt);
        }
        finally { state.Gate.Release(); }
    }

    public async Task<DeviceList> ListAsync(TenantRecord tenant)
    {
        var state = Get(tenant);
        await state.Gate.WaitAsync();
        try
        {
            if (state.Invitation?.ExpiresAt <= clock.GetUtcNow()) state.Invitation = null;
            return new DeviceList(LinkedDevices.Scope,
                state.Devices.Values.Select(d => d.Entry.Device).OrderByDescending(d => d.ApprovedAt).ToArray(),
                state.Invitation?.Pending, SupportsChatSend: true);
        }
        finally { state.Gate.Release(); }
    }

    public async Task CompleteAsync(TenantRecord tenant, Guid invitationId, Guid? approveClient)
    {
        var state = Get(tenant);
        await state.Gate.WaitAsync();
        try
        {
            var now = clock.GetUtcNow();
            if (state.Invitation is not { } invite || invite.Id != invitationId || now >= invite.ExpiresAt)
                throw InvalidInvite();
            if (approveClient is not null)
            {
                if (invite.Pending is not { } pending || pending.ClientId != approveClient || invite.DeviceHash is null)
                    throw InvalidInvite();
                if (state.Devices.Count >= MaxDevices) throw Full();
                var entry = new StoredDevice(new LinkedDevice(pending.ClientId, pending.Name, now), invite.DeviceHash);
                await SaveAsync(tenant, state.Devices.Values.Select(d => d.Entry).Append(entry));
                state.Devices[pending.ClientId] = new Active(entry, new());
            }
            state.Invitation = null;
        }
        finally { state.Gate.Release(); }
    }

    public async Task SetChatSendAsync(TenantRecord tenant, Guid clientId, bool enabled)
    {
        var state = Get(tenant);
        await state.Gate.WaitAsync();
        try
        {
            if (!state.Devices.TryGetValue(clientId, out var old))
                throw new GatewayFailure(404, "NOT_FOUND", "Device not found.");
            if (old.Entry.Device.ChatSend == enabled) return;
            var entry = old.Entry with { Device = old.Entry.Device with { ChatSend = enabled } };
            await SaveAsync(tenant, state.Devices.Values.Select(d =>
                d.Entry.Device.ClientId == clientId ? entry : d.Entry));
            // Replace the authorization snapshot and interrupt requests using the old one.
            state.Devices[clientId] = new Active(entry, new());
            await old.Revoked.CancelAsync();
        }
        finally { state.Gate.Release(); }
    }

    public async Task RevokeAsync(TenantRecord tenant, Guid clientId)
    {
        var state = Get(tenant);
        await state.Gate.WaitAsync();
        try
        {
            if (!state.Devices.ContainsKey(clientId)) throw new GatewayFailure(404, "NOT_FOUND", "Device not found.");
            await SaveAsync(tenant, state.Devices.Values.Select(d => d.Entry).Where(d => d.Device.ClientId != clientId));
            if (state.Devices.TryRemove(clientId, out var removed)) await removed.Revoked.CancelAsync();
        }
        finally { state.Gate.Release(); }
    }

    public TenantRecord? Authenticate(string token, Guid clientId, out CancellationToken revoked, out bool chatSend)
    {
        revoked = default;
        chatSend = false;
        if (!TenantCredential.TryRead(token, LinkedDevices.TokenPrefix, out var id) ||
            tenants.Find(id) is not { } tenant || !Get(tenant).Devices.TryGetValue(clientId, out var device) ||
            !TenantCredential.Matches(token, device.Entry.TokenHash)) return null;
        revoked = device.Revoked.Token;
        chatSend = device.Entry.Device.ChatSend;
        return tenant;
    }
}
