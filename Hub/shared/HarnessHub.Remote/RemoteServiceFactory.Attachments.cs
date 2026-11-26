using System.Net.Http.Headers;
using System.Net.Http.Json;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Remote;

public sealed partial class RemoteServiceFactory
{
    public async Task<AttachmentUploadView> BeginAttachmentUploadAsync(Guid projectId, BeginAttachmentUploadRequest upload,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(upload, options: HarnessJson.Options);
        using var response = await SendAsync(HttpMethod.Post, AttachmentUploadPath(projectId), content, cancellationToken);
        return (await ReadJsonAsync<AttachmentUploadResponse<AttachmentUploadView>>(response, cancellationToken)).Data;
    }

    public async Task<AttachmentUploadItemView> UploadAttachmentAsync(Guid projectId, Guid uploadId, int index,
        Stream source, string mediaType, long offset, long total, CancellationToken cancellationToken = default)
    {
        using var content = new StreamContent(source);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        content.Headers.ContentLength = total - offset;
        if (offset > 0) content.Headers.ContentRange = new ContentRangeHeaderValue(offset, total - 1, total);
        using var response = await SendAsync(HttpMethod.Put, $"{AttachmentUploadPath(projectId)}/{uploadId:D}/items/{index}",
            content, cancellationToken);
        return (await ReadJsonAsync<AttachmentUploadResponse<AttachmentUploadItemView>>(response, cancellationToken)).Data;
    }

    public async Task<CommandResult<SendMessageResult>> CommitAttachmentUploadAsync(Guid projectId, Guid uploadId,
        AttachmentUploadCommitRequest commit, CommandOptions options, CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(commit, options: HarnessJson.Options);
        using var response = await SendAsync(HttpMethod.Post, $"{AttachmentUploadPath(projectId)}/{uploadId:D}/commit",
            content, cancellationToken, idempotencyKey: options.IdempotencyKey);
        return await ReadJsonAsync<CommandResult<SendMessageResult>>(response, cancellationToken);
    }

    public async Task CancelAttachmentUploadAsync(Guid projectId, Guid uploadId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"{AttachmentUploadPath(projectId)}/{uploadId:D}",
            null, cancellationToken);
    }

    private static string AttachmentUploadPath(Guid projectId) =>
        $"{DesktopProtocol.Path}/projects/{projectId:D}/attachment-uploads";

    private sealed record AttachmentUploadResponse<T> where T : class
    {
        public required string RequestId { get; init; }
        public required T Data { get; init; }
    }
}
