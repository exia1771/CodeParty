using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Attachments;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using ModelContextProtocol.Protocol;

namespace HarnessHub.Transports.Mcp;

public sealed partial class HarnessHubMcpTools
{
    private static async Task<CallToolResult> ReadAttachmentsAsync(
        IQueryService queries, IAttachmentStore store, Guid projectId, Guid messageId,
        string output, Guid[]? ids, int singleBudget, int totalBudget,
        bool preserveMetadataShape, CancellationToken cancellationToken)
    {
        try
        {
            if (output is not ("metadata" or "image" or "base64" or "path"))
                throw Fail.Validation("Attachment output must be metadata, image, base64 or path.", preserveMetadataShape ? "attachment_output" : "output");
            if (singleBudget is < 1 or > BusinessLimits.MaxAttachmentBytes)
                throw Fail.Validation("max_attachment_bytes must be between 1 and 10485760.", "max_attachment_bytes");
            if (totalBudget is < 1 or > BusinessLimits.MaxMcpAttachmentTotalBytes)
                throw Fail.Validation("max_total_bytes must be between 1 and 10485760.", "max_total_bytes");
            if (ids is not null && (ids.Length > BusinessLimits.MaxAttachmentsPerMessage || ids.Distinct().Count() != ids.Length))
                throw Fail.Validation($"attachment_ids must contain at most {BusinessLimits.MaxAttachmentsPerMessage} unique IDs.", "attachment_ids");

            // Authorize once through the same application query as HTTP; validate every selected ID
            // before any disk read. A content-address collision does not authorize another message's ID.
            var message = await queries.GetMessageAsync(projectId, messageId, cancellationToken);
            var selected = ids is null ? message.Attachments : ids.Select(id =>
                message.Attachments.SingleOrDefault(item => item.AttachmentId == id)
                    ?? throw Fail.NotFound("Attachment")).ToArray();
            if (preserveMetadataShape && output == "metadata" && ids is null)
                return Success(message);

            List<ContentBlock> content = [new TextContentBlock { Text = string.Empty }];
            List<AttachmentContentItemView> results = [];
            long returnedBytes = 0;
            foreach (var attachment in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? reason = output switch
                {
                    "path" => "local_path_requires_receiver",
                    "image" when attachment.Kind != "image" => "not_image",
                    _ => null
                };
                if (reason is null && output != "metadata")
                {
                    if (attachment.ByteSize > singleBudget) reason = "attachment_budget_exceeded";
                    else if (attachment.ByteSize > totalBudget - returnedBytes) reason = "total_budget_exceeded";
                }

                byte[]? bytes = null;
                if (reason is null && output != "metadata")
                {
                    try
                    {
                        bytes = await AttachmentContentReader.ReadAsync(store, attachment, cancellationToken);
                        if (attachment.Kind == "image" && ImageSniffer.Inspect(bytes)?.MediaType != attachment.MediaType)
                            reason = "content_mismatch";
                    }
                    catch (BusinessException exception) when (exception.Code is
                        BusinessErrorCodes.NotFound or BusinessErrorCodes.PayloadTooLarge or BusinessErrorCodes.ValidationError)
                    {
                        reason = exception.Code switch
                        {
                            BusinessErrorCodes.NotFound => "not_found",
                            BusinessErrorCodes.PayloadTooLarge => "attachment_budget_exceeded",
                            _ => "content_mismatch"
                        };
                    }
                    catch (IOException)
                    {
                        reason = "not_found";
                    }
                }

                if (reason is not null)
                {
                    results.Add(new AttachmentContentItemView
                    {
                        AttachmentId = attachment.AttachmentId, Status = "error", Reason = reason
                    });
                    continue;
                }

                int? contentIndex = null;
                if (output == "image")
                {
                    contentIndex = content.Count;
                    content.Add(ImageContentBlock.FromBytes(bytes!, attachment.MediaType));
                }
                results.Add(new AttachmentContentItemView
                {
                    AttachmentId = attachment.AttachmentId, Status = "returned", ContentIndex = contentIndex,
                    DataBase64 = output == "base64" ? Convert.ToBase64String(bytes!) : null
                });
                returnedBytes += bytes?.Length ?? 0;
            }

            ((TextContentBlock)content[0]).Text = JsonSerializer.Serialize(new MessageAttachmentContentView
            {
                Message = message, AttachmentOutput = output, AttachmentResults = results, ReturnedBytes = returnedBytes
            }, HarnessJson.Options);
            return new CallToolResult { Content = content, IsError = results.Any(item => item.Status == "error") };
        }
        catch (BusinessException exception)
        {
            return Failure(exception.Code, exception.Message, exception.Details, exception.Retryable);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Failure(BusinessErrorCodes.InternalError, "Unexpected tool failure.");
        }
    }
}
