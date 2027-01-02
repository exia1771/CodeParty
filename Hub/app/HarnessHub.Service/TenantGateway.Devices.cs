using System.Text.Json;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Service;

internal sealed partial class TenantGateway
{
    private static void MapDevices(WebApplication host)
    {
        var group = host.MapGroup(LinkedDevices.Path);
        static TenantRecord Owner(HttpContext context, TenantRegistry registry)
        {
            RequireVersion(context);
            return registry.AuthenticateDesktop(Bearer(context), ClientId(context))
                ?? throw new GatewayFailure(401, "DESKTOP_UNAUTHORIZED", "The original desktop credential is required.");
        }

        group.MapGet("", async (HttpContext context, TenantRegistry registry, LinkedDeviceRegistry devices) =>
        {
            var list = await devices.ListAsync(Owner(context, registry));
            if (context.Request.Query["chat_send"] == "1")
                return Results.Json(list, HarnessJson.Options);
            // Older desktops use strict JSON and cannot parse additional members.
            return Results.Json(new
            {
                list.Scope,
                Devices = list.Devices.Select(d => new { d.ClientId, d.Name, d.ApprovedAt }),
                list.Pending
            }, HarnessJson.Options);
        });
        group.MapPost("/{deviceId:guid}/chat-send/{enabled:bool}", async (Guid deviceId, bool enabled,
            HttpContext context, TenantRegistry registry, LinkedDeviceRegistry devices) =>
        {
            await devices.SetChatSendAsync(Owner(context, registry), deviceId, enabled);
            return Results.NoContent();
        });
        group.MapPost("/invitations", async (HttpContext context, TenantRegistry registry, LinkedDeviceRegistry devices) =>
            Results.Json(await devices.CreateAsync(Owner(context, registry)), HarnessJson.Options));
        group.MapPost("/claim", async (HttpContext context, LinkedDeviceRegistry devices) =>
        {
            RequireVersion(context);
            var token = Bearer(context);
            if (context.Request.ContentLength is not (>= 1 and <= 4096))
                throw new GatewayFailure(413, "PAYLOAD_TOO_LARGE", "A device claim of at most 4 KiB is required.");
            var request = await JsonSerializer.DeserializeAsync<DeviceClaim>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                ?? throw new GatewayFailure(422, "VALIDATION_ERROR", "A device name is required.");
            return Results.Json(await devices.ClaimAsync(token, request), HarnessJson.Options);
        });
        group.MapPost("/invitations/{invitationId:guid}/approve/{deviceId:guid}", async (Guid invitationId, Guid deviceId,
            HttpContext context, TenantRegistry registry, LinkedDeviceRegistry devices) =>
        {
            await devices.CompleteAsync(Owner(context, registry), invitationId, deviceId);
            return Results.NoContent();
        });
        group.MapDelete("/invitations/{invitationId:guid}", async (Guid invitationId,
            HttpContext context, TenantRegistry registry, LinkedDeviceRegistry devices) =>
        {
            await devices.CompleteAsync(Owner(context, registry), invitationId, null);
            return Results.NoContent();
        });
        group.MapDelete("/{deviceId:guid}", async (Guid deviceId, HttpContext context, TenantRegistry registry, LinkedDeviceRegistry devices) =>
        {
            await devices.RevokeAsync(Owner(context, registry), deviceId);
            return Results.NoContent();
        });
    }
}
