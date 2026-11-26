using System.Net.Http.Headers;
using System.Text.Json;
using HarnessHub.Application.Attachments;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports.Http;

internal static class AttachmentUploadEndpoints
{
    public static void MapAttachmentUploads(this RouteGroupBuilder group)
    {
        var uploads = group.MapGroup("/projects/{projectId:guid}/attachment-uploads");
        uploads.MapPost("", (Guid projectId, HttpContext context, AttachmentUploadService service) =>
            ApiResults.RunAsync(context, async () =>
            {
                var request = await ReadAsync<BeginAttachmentUploadRequest>(context, 64 * 1024);
                return ApiResults.Data(context, await service.BeginAsync(projectId, request, context.RequestAborted));
            }));
        uploads.MapPut("/{uploadId:guid}/items/{index:int}", (Guid projectId, Guid uploadId, int index,
            HttpContext context, AttachmentUploadService service) => ApiResults.RunAsync(context, async () =>
            {
                var length = context.Request.ContentLength
                    ?? throw Fail.Validation("Content-Length is required.", "content_length");
                RequestBodyLimit.Apply(context, BusinessLimits.MaxAttachmentBytes);
                var (offset, total) = ReadRange(context, length);
                return ApiResults.Data(context, await service.PutAsync(projectId, uploadId, index, context.Request.Body,
                    length, offset, total, context.RequestAborted));
            }));
        uploads.MapPost("/{uploadId:guid}/commit", (Guid projectId, Guid uploadId,
            HttpContext context, AttachmentUploadService service) => ApiResults.RunAsync(context, async () =>
            {
                // 32,000 UTF-16 characters may each be JSON-escaped.
                var request = await ReadAsync<AttachmentUploadCommitRequest>(context, 256 * 1024);
                var options = new CommandOptions { IdempotencyKey = context.Request.Headers["Idempotency-Key"].ToString() };
                var result = await service.CommitAsync(projectId, uploadId, request, options, context.RequestAborted);
                return ApiResults.Command(context, result);
            }));
        uploads.MapDelete("/{uploadId:guid}", (Guid projectId, Guid uploadId,
            HttpContext context, AttachmentUploadService service) => ApiResults.RunAsync(context, async () =>
            {
                await service.CancelAsync(projectId, uploadId, context.RequestAborted);
                return ApiResults.Data(context, new { });
            }));
    }

    private static async Task<T> ReadAsync<T>(HttpContext context, long limit) where T : class
    {
        RequestBodyLimit.Apply(context, limit);
        return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
            ?? throw Fail.Validation("An upload request body is required.");
    }

    private static (long Offset, long? Total) ReadRange(HttpContext context, long length)
    {
        if (!context.Request.Headers.TryGetValue("Content-Range", out var header)) return (0, null);
        if (!ContentRangeHeaderValue.TryParse(header.ToString(), out var range) ||
            !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
            range.From is not { } first || range.To is not { } last || range.Length is not { } total ||
            last >= total || last - first + 1 != length)
            throw Fail.Validation("Content-Range must match Content-Length and include the total file length.", "content_range");
        return (first, total);
    }
}

internal sealed class AttachmentUploadSweep(AttachmentUploadService uploads, ILogger<AttachmentUploadSweep> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ticks = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try { await uploads.SweepAsync(stoppingToken); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or BusinessException)
            {
                log.LogWarning("Attachment upload sweep could not reach the tenant storage ({ErrorType}).", error.GetType().Name);
            }
        } while (await ticks.WaitForNextTickAsync(stoppingToken));
    }
}
