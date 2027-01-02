using HarnessHub.Contracts.Desktop;

namespace HarnessHub.Remote;

public sealed partial class RemoteServiceFactory
{
    public async Task<DeviceList> GetLinkedDevicesAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, LinkedDevices.Path + "?chat_send=1", null, cancellationToken);
        return await ReadJsonAsync<DeviceList>(response, cancellationToken);
    }

    public async Task<DeviceInvitation> InviteDeviceAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, LinkedDevices.Path + "/invitations", null, cancellationToken);
        return await ReadJsonAsync<DeviceInvitation>(response, cancellationToken);
    }

    public async Task ApproveDeviceAsync(PendingDevice pending, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post,
            $"{LinkedDevices.Path}/invitations/{pending.InvitationId:D}/approve/{pending.ClientId:D}", null, cancellationToken);
    }

    public async Task CancelInvitationAsync(Guid invitationId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete,
            $"{LinkedDevices.Path}/invitations/{invitationId:D}", null, cancellationToken);
    }

    public async Task SetDeviceChatSendAsync(Guid clientId, bool enabled, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post,
            $"{LinkedDevices.Path}/{clientId:D}/chat-send/{(enabled ? "true" : "false")}", null, cancellationToken);
    }

    public async Task RevokeDeviceAsync(Guid clientId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete,
            $"{LinkedDevices.Path}/{clientId:D}", null, cancellationToken);
    }
}
