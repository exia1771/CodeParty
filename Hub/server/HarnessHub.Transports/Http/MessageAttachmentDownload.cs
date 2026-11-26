using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HarnessHub.Transports.Http;

internal static class MessageAttachmentDownload
{
    internal static async Task<IResult> ReadAsync(IQueryService queries, Guid projectId, Guid messageId, Guid attachmentId, HttpContext context)
    {
        // This includes project allowlist, membership, archive and branch visibility checks.
        var message = await queries.GetMessageAsync(projectId, messageId, context.RequestAborted);
        var attachment = message.Attachments.SingleOrDefault(item => item.AttachmentId == attachmentId)
            ?? throw Fail.NotFound("Attachment");
        if (attachment.ByteSize > BusinessLimits.MaxAttachmentBytes)
            throw RequestBodyLimit.Exceeded(BusinessLimits.MaxAttachmentBytes);
        var file = context.RequestServices.GetRequiredService<IAttachmentStore>().OpenRead(attachment.StorageRef);
        // The seekable stream supplies Content-Length and is disposed by the response result.
        return Results.File(file, attachment.MediaType, fileDownloadName: attachment.Name, enableRangeProcessing: false);
    }
}
