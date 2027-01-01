using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

internal static class StagedAttachmentUploader
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

    public static async Task<CommandResult<SendMessageResult>?> SendAsync(RemoteServiceFactory remote, MetaLimits? limits,
        Guid projectId, SendMessageCommand command, CommandOptions options, MessageItemViewModel message)
    {
        var files = message.Outgoing;
        var commit = new AttachmentUploadCommitRequest
        {
            Message = command,
            Items = files.Select((file, index) => new AttachmentUploadCommitItem { Index = index, Sha256 = file.Sha256 }).ToArray()
        };
        if (message.AttachmentCommitStarted && message.AttachmentUploadId is { } pendingCommitId)
        {
            // A response may have been lost after commit. Replay it directly even if the staged bytes were cleaned up.
            message.SetAttachmentUploadStatus(Loc.T("Ui.0112"), null);
            try { return await CommitAsync(remote, projectId, pendingCommitId, commit, options, message); }
            finally { message.SetAttachmentUploadStatus(null, null); }
        }

        if (limits?.StagedAttachmentsPerMessage is > 0 and var maxItems && files.Count > maxItems
            || limits?.StagedAttachmentBytes is > 0 and var maxBytes && files.Any(file => file.ByteSize > maxBytes)
            || limits?.StagedTotalBytes is > 0 and var maxTotal && files.Sum(file => file.ByteSize) > maxTotal)
            throw new ComposerAttachmentException(Loc.T("Ui.0113"));

        var begin = new BeginAttachmentUploadRequest
        {
            ClientMessageId = command.ClientMessageId,
            SideQuestion = command.SideQuestion,
            StartNewBranch = command.StartNewBranch,
            BranchId = command.BranchId,
            ExpectedBranchId = command.ExpectedBranchId,
            Items = files.Select(file => new AttachmentUploadItemRequest
            {
                Name = file.Name,
                MediaType = file.MediaType,
                Kind = file.IsImage ? "image" : "file",
                ByteSize = file.ByteSize,
                Sha256 = file.Sha256
            }).ToArray()
        };

        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        message.SetAttachmentUploadStatus(Loc.F("Ui.0114", files.Count), cancellation);
        try
        {
            async Task<AttachmentUploadItemView[]> ReadUploadAsync()
            {
                var upload = await BeginAsync(remote, projectId, begin, token);
                if (upload.UploadId == Guid.Empty || message.AttachmentUploadId is { } known && upload.UploadId != known)
                    throw InvalidUploadResponse();
                message.AttachmentUploadId = upload.UploadId;
                var items = upload.Items.OrderBy(item => item.Index).ToArray();
                if (items.Length != files.Count) throw InvalidUploadResponse();
                for (var index = 0; index < items.Length; index++)
                    ValidateItem(items[index], index, files[index].ByteSize);
                return items;
            }

            var staged = await ReadUploadAsync();
            var uploadId = message.AttachmentUploadId!.Value;
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                for (var attempt = 1; staged[index].State != "ready"; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    var offset = staged[index].ReceivedBytes;
                    try
                    {
                        await using var stream = await Task.Run(file.OpenRead, token);
                        stream.Position = offset;
                        var item = await remote.UploadAttachmentAsync(projectId, uploadId, index, stream,
                            file.MediaType, offset, file.ByteSize, token);
                        ValidateItem(item, index, file.ByteSize);
                        if (item.State != "ready") throw InvalidUploadResponse();
                        staged[index] = item;
                    }
                    catch (HarnessHubBusinessException exception) when (attempt < MaxAttempts &&
                        (exception.Retryable || exception.Details?.ContainsKey("received_bytes") == true))
                    {
                        await Task.Delay(RetryDelay, token);
                        staged = await ReadUploadAsync();
                    }
                }
                message.SetAttachmentUploadStatus(Loc.F("Ui.0115", staged.Count(item => item.State == "ready"), files.Count), cancellation);
            }

            token.ThrowIfCancellationRequested();
            message.AttachmentCommitStarted = true;
            message.SetAttachmentUploadStatus(Loc.T("Ui.0116"), null);
            return await CommitAsync(remote, projectId, uploadId, commit, options, message);
        }
        catch (Exception exception) when (token.IsCancellationRequested && !message.AttachmentCommitStarted &&
            exception is OperationCanceledException or HarnessHubBusinessException)
        {
            message.SetAttachmentUploadStatus(Loc.T("Ui.0117"), null);
            if (message.AttachmentUploadId is { } uploadId)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await remote.CancelAttachmentUploadAsync(projectId, uploadId, timeout.Token); }
                catch (Exception failure) when (failure is OperationCanceledException or ObjectDisposedException or HarnessHubBusinessException)
                {
                    // The uploader has never issued commit. A stage that could not be deleted expires on the server.
                }
            }
            return null;
        }
        finally
        {
            message.SetAttachmentUploadStatus(null, null);
        }
    }

    private static async Task<CommandResult<SendMessageResult>> CommitAsync(RemoteServiceFactory remote, Guid projectId,
        Guid uploadId, AttachmentUploadCommitRequest commit, CommandOptions options, MessageItemViewModel message)
    {
        message.AttachmentCommitUnconfirmed = true;
        try
        {
            var result = await remote.CommitAttachmentUploadAsync(projectId, uploadId, commit, options);
            message.AttachmentCommitUnconfirmed = false;
            return result;
        }
        catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.BranchConflict
            or BusinessErrorCodes.AttachmentUploadExpired or BusinessErrorCodes.AttachmentUploadIncomplete
            or BusinessErrorCodes.AttachmentContentMismatch)
        {
            // These errors are decided after the server's receipt lookup. A previously accepted commit
            // with this identity would have replayed its receipt, even if the branch or upload has expired.
            message.AttachmentCommitUnconfirmed = false;
            throw;
        }
    }

    private static async Task<AttachmentUploadView> BeginAsync(RemoteServiceFactory remote, Guid projectId,
        BeginAttachmentUploadRequest request, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await remote.BeginAttachmentUploadAsync(projectId, request, token); }
            catch (HarnessHubBusinessException exception) when (exception.Retryable && attempt < MaxAttempts)
            {
                await Task.Delay(RetryDelay, token);
            }
        }
    }

    private static void ValidateItem(AttachmentUploadItemView item, int index, long length)
    {
        if (item.Index != index || item.ReceivedBytes < 0 || item.ReceivedBytes > length
            || item.State is not ("ready" or "pending") || (item.State == "ready") != (item.ReceivedBytes == length))
            throw InvalidUploadResponse();
    }

    private static ComposerAttachmentException InvalidUploadResponse() => new(Loc.T("Ui.0118"));
}
