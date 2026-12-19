using System.Text;
using System.Text.Json;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HarnessHub.Transports.Http;

internal static class ServerSentEvents
{
    public static async Task StreamWorkspacesAsync(HttpContext context, Guid instanceId, bool includeInboxWake, bool includeNativePrewarm, IReceiverWorkspaceService stream)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
            context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        await using var enumerator = stream.ReadAsync(instanceId, includeInboxWake, includeNativePrewarm, lifetime.Token).GetAsyncEnumerator(lifetime.Token);
        Task<bool>? moveNext = null;
        try
        {
            // Authenticate and validate the lease before starting HTTP 200.
            if (!await enumerator.MoveNextAsync()) return;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await context.Response.StartAsync(lifetime.Token);
            var jsonOptions = ApiResults.ApiJsonOptions(context);
            while (!lifetime.IsCancellationRequested)
            {
                var (eventName, data) = enumerator.Current switch
                {
                    ReceiverWorkspaceEvent.Intents intents => ("workspace_intents", JsonSerializer.Serialize(intents.View, jsonOptions)),
                    ReceiverWorkspaceEvent.NativePrewarm hint => ("native_prewarm", JsonSerializer.Serialize(new
                    {
                        project_id = hint.ProjectId, membership_id = hint.MembershipId, branch_id = hint.BranchId
                    }, jsonOptions)),
                    ReceiverWorkspaceEvent.InboxWake wake => ("inbox_wake", JsonSerializer.Serialize(new { project_id = wake.ProjectId }, jsonOptions)),
                    _ => throw new InvalidOperationException("Unknown receiver workspace event.")
                };
                await WriteAsync(context.Response.BodyWriter, $"event: {eventName}\ndata: {data}\n\n", lifetime.Token);
                moveNext = enumerator.MoveNextAsync().AsTask();
                while (!moveNext.IsCompleted)
                {
                    var winner = await Task.WhenAny(moveNext, Task.Delay(TimeSpan.FromSeconds(15), lifetime.Token));
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (winner == moveNext) break;
                    await WriteAsync(context.Response.BodyWriter, ": heartbeat\n\n", lifetime.Token);
                }
                if (!await moveNext) break;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (BusinessException) when (context.Response.HasStarted) { }
        finally
        {
            lifetime.Cancel();
            // Stop the pending MoveNext before disposing its async iterator on a disconnect.
            if (moveNext is { IsCompleted: false })
            {
                try { await moveNext; }
                catch (OperationCanceledException) { }
                catch (BusinessException) { }
            }
        }
    }

    public static async Task StreamAsync(
        HttpContext context,
        Guid projectId,
        long after,
        IEventStreamService stream)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
            context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.StartAsync(lifetime.Token);

        var writer = context.Response.BodyWriter;
        await WriteAsync(writer, ": connected\n\n", lifetime.Token);
        await using var enumerator = stream
            .ReadAsync(projectId, after, lifetime.Token)
            .GetAsyncEnumerator(lifetime.Token);

        Task<bool>? moveNext = null;
        try
        {
            moveNext = enumerator.MoveNextAsync().AsTask();
            while (!lifetime.IsCancellationRequested)
            {
                using var heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var heartbeat = Task.Delay(TimeSpan.FromSeconds(15), heartbeatCancellation.Token);
                var winner = await Task.WhenAny(moveNext, heartbeat);
                // WhenAny can select the cancelled delay during host shutdown.
                // A cancelled timer is not a heartbeat.
                lifetime.Token.ThrowIfCancellationRequested();

                if (winner == heartbeat)
                {
                    await WriteAsync(writer, ": heartbeat\n\n", lifetime.Token);
                    continue;
                }
                heartbeatCancellation.Cancel();

                if (!await moveNext)
                {
                    break;
                }

                var projectEvent = enumerator.Current;
                var data = JsonSerializer.Serialize(projectEvent, HarnessJson.Options);
                var frame = $"id: {projectEvent.Seq}\nevent: {projectEvent.Type}\ndata: {data}\n\n";
                await WriteAsync(writer, frame, lifetime.Token);
                moveNext = enumerator.MoveNextAsync().AsTask();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // Client disconnected or the host is shutting down.
        }
        catch (BusinessException)
        {
            // The stream already started; close it and let the client resume from the last id.
        }
        finally
        {
            lifetime.Cancel();
            if (moveNext is { IsCompleted: false })
            {
                try { await moveNext; }
                catch (OperationCanceledException) { }
                catch (BusinessException) { }
            }
        }
    }

    private static async Task WriteAsync(
        System.IO.Pipelines.PipeWriter writer,
        string text,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await writer.WriteAsync(bytes, cancellationToken);
        await writer.FlushAsync(cancellationToken);
    }
}
