namespace HarnessHub.Contracts.Desktop;

public static class LinkedDevices
{
    public const string Path = DesktopProtocol.Path + "/devices";
    public const string TokenPrefix = "hhd";
    public const string InvitationPrefix = "hhi";
    public const string Scope = "chat_read";
}

public sealed record DeviceInvitation(Guid InvitationId, string InvitationToken, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(DeviceInvitation);
}

public sealed record DeviceClaim(string Name);
public sealed record DeviceClaimResult(Guid TenantId, Guid ClientId, string AccessToken, string Code, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(DeviceClaimResult);
}

public sealed record PendingDevice(Guid InvitationId, Guid ClientId, string Name, string Code, DateTimeOffset ExpiresAt);
public sealed record LinkedDevice(Guid ClientId, string Name, DateTimeOffset ApprovedAt, bool ChatSend = false);
public sealed record DeviceList(string Scope, IReadOnlyList<LinkedDevice> Devices, PendingDevice? Pending, bool SupportsChatSend = false);
