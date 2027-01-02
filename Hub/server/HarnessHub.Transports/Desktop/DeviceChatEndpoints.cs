using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Transports.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HarnessHub.Transports;

public sealed record LinkedDeviceChat(Guid ClientId, bool ChatSend);

internal static class DeviceChatEndpoints
{
    // Keep device writes separate from desktop command RPC. Do not bind a full
    // SendMessageCommand: future command features must remain opt-in here.
    private sealed record TextRequest(Guid ProjectId, Guid BranchId, string Body,
        Guid ClientMessageId, Guid IdempotencyKey,
        IReadOnlyList<Guid>? Mentions = null, Guid? ParentMessageId = null);

    public static void MapDeviceChat(this RouteGroupBuilder desktop)
    {
        desktop.MapGet("/device-chat", (HttpContext context) =>
            context.Features.Get<LinkedDeviceChat>() is { } device
                ? Results.Json(new { device.ChatSend, SupportsTargets = true }, HarnessJson.Options)
                : Results.StatusCode(403)).WithMetadata(new LinkedDeviceRead());

        desktop.MapPost("/device-chat", (HttpContext context, ICommandService commands) =>
            ApiResults.RunAsync(context, async () =>
            {
                if (context.Features.Get<LinkedDeviceChat>() is not { ChatSend: true } device)
                    return Results.StatusCode(403);
                RequestBodyLimit.Apply(context, 128 * 1024);
                var request = await JsonSerializer.DeserializeAsync<TextRequest>(
                    context.Request.Body, HarnessJson.Options, context.RequestAborted);
                if (request is null || request.ProjectId == Guid.Empty || request.BranchId == Guid.Empty ||
                    request.ClientMessageId == Guid.Empty || request.IdempotencyKey == Guid.Empty ||
                    request.ParentMessageId == Guid.Empty || string.IsNullOrWhiteSpace(request.Body))
                    throw new JsonException();

                var command = new SendMessageCommand
                {
                    Body = request.Body,
                    Mentions = request.Mentions,
                    ParentMessageId = request.ParentMessageId,
                    BranchId = request.BranchId,
                    ExpectedBranchId = request.BranchId,
                    ClientMessageId = request.ClientMessageId.ToString("D")
                };
                var options = new CommandOptions
                {
                    IdempotencyKey = $"device:{device.ClientId:N}:{request.IdempotencyKey:N}"
                };
                var result = await commands.SendMessageAsync(request.ProjectId, command, options, context.RequestAborted);
                return Results.Json(new { result.Data.MessageId, command.ClientMessageId }, HarnessJson.Options);
            })).WithMetadata(new LinkedDeviceRead());
    }
}
