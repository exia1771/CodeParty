using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Attachments;

public sealed class AttachmentUploadService(
    IDataSessionFactory sessions,
    IPrincipalAccessor principals,
    IAttachmentUploadStore store,
    IClock clock,
    CommandService commands)
{
    public const int TtlSeconds = 3600;
    public const int MaxTotalBytes = BusinessLimits.MaxAttachmentsPerMessage * BusinessLimits.MaxAttachmentBytes;
    private const int CopyBufferSize = 64 * 1024;
    private const string Ready = "ready";
    private const string Pending = "pending";
    private readonly SemaphoreSlim uploadStreams = new(4);

    public async Task<AttachmentUploadView> BeginAsync(Guid projectId, BeginAttachmentUploadRequest input, CancellationToken token)
    {
        var principal = RequirePermission(projectId);
        var request = Normalize(input);
        var membership = await RequireMembershipAsync(projectId, principal, request.MembershipId, token);
        var key = JsonSerializer.SerializeToUtf8Bytes(
            new { projectId, principal.PrincipalId, principal.ConnectorId, membership, request.ClientMessageId }, HarnessJson.Options);
        var uploadId = new Guid(SHA256.HashData(key).AsSpan(0, 16));
        using var slot = await store.LockAsync(uploadId, token);
        var manifest = slot.ReadManifest();
        if (manifest is null)
        {
            var branch = await ResolveBranchAsync(projectId, principal, request, token);
            manifest = new AttachmentUploadManifest(projectId, principal.PrincipalId, principal.ConnectorId, membership, branch,
                request, clock.UtcNow.AddSeconds(TtlSeconds), AttachmentUploadStatus.Pending);
            slot.WriteManifest(manifest);
        }
        else
        {
            RequireOwner(manifest, projectId, principal);
            if (manifest.MembershipId != membership || manifest.Request.MembershipId != request.MembershipId ||
                manifest.Request.BranchId != request.BranchId || manifest.Request.ExpectedBranchId != request.ExpectedBranchId ||
                manifest.Request.SideQuestion != request.SideQuestion ||
                manifest.Request.StartNewBranch != request.StartNewBranch ||
                manifest.Request.ClientMessageId != request.ClientMessageId || !manifest.Request.Items.SequenceEqual(request.Items))
                throw Fail.IdempotencyConflict();
            EnsureAvailable(slot, manifest);
        }

        var items = new AttachmentUploadItemView[request.Items.Count];
        for (var index = 0; index < items.Length; index++)
            items[index] = manifest.Status == AttachmentUploadStatus.Committed
                ? ItemView(index, request.Items[index].ByteSize, ready: true)
                : await InspectItemAsync(slot, index, request.Items[index], rejectBadDigest: false, token);

        return new AttachmentUploadView { UploadId = uploadId, ExpiresAt = manifest.ExpiresAt, Items = items };
    }

    public async Task<AttachmentUploadItemView> PutAsync(Guid projectId, Guid uploadId, int index, Stream body,
        long length, long offset, long? total, CancellationToken token)
    {
        var principal = RequirePermission(projectId);
        using var slot = await store.LockAsync(uploadId, token);
        var manifest = await RequireManifestAsync(slot, projectId, principal, token);
        EnsureAvailable(slot, manifest);
        if (index < 0 || index >= manifest.Request.Items.Count)
            throw Fail.NotFound("Attachment upload item");
        var item = manifest.Request.Items[index];
        if (length <= 0 || offset < 0 || total is not null && total != item.ByteSize)
            throw Fail.Validation("The upload range must describe bytes of one registered attachment.", "content_range");
        if (offset > item.ByteSize || length > item.ByteSize - offset)
            throw TooLarge("The upload exceeds the registered attachment length.", item.ByteSize);
        if (total is null && length != item.ByteSize)
            throw Fail.Validation("A partial upload requires Content-Range.", "content_range");
        if (manifest.Status == AttachmentUploadStatus.Committed)
            return ItemView(index, item.ByteSize, ready: true);

        var state = await InspectItemAsync(slot, index, item, rejectBadDigest: false, token);
        if (state.State == Ready) return state;
        if (offset != state.ReceivedBytes)
            throw new BusinessException(BusinessErrorCodes.AttachmentUploadOffset, "Resume at the server's received byte offset.",
                new Dictionary<string, object?> { ["index"] = index, ["received_bytes"] = state.ReceivedBytes });

        await uploadStreams.WaitAsync(token);
        try
        {
            using var partial = slot.OpenPartial(index);
            partial.Position = offset;
            await CopyRangeAsync(body, partial, length, token);
            await partial.FlushAsync(token);
        }
        finally
        {
            uploadStreams.Release();
        }
        return await InspectItemAsync(slot, index, item, rejectBadDigest: true, token);
    }

    public async Task<CommandResult<SendMessageResult>> CommitAsync(Guid projectId, Guid uploadId,
        AttachmentUploadCommitRequest request, CommandOptions options, CancellationToken token)
    {
        var principal = RequirePermission(projectId);
        var command = request.Message ?? throw Fail.Validation("A message is required.", "message");
        var clientId = CommandValidation.VisibleAscii(command.ClientMessageId, "client_message_id", BusinessLimits.MaxClientMessageIdLength);
        if (options.IdempotencyKey != (principal.IsAdmin ? $"msg-{clientId}" : clientId))
            throw Fail.Validation("The commit must use the original message idempotency key.", "idempotency_key");
        if (command.Attachments is not null)
            throw Fail.Validation("The commit uses only the registered upload items.", "attachments");
        if (request.Items is null || request.Items.Count is 0 or > BusinessLimits.MaxAttachmentsPerMessage)
            throw Fail.Validation("A commit must list the uploaded items.", "items");
        for (var index = 0; index < request.Items.Count; index++)
        {
            if (request.Items[index] is not { } item || item.Index != index || !IsLowerHexDigest(item.Sha256))
                throw Fail.Validation("List each item in registration order with its SHA-256 digest.", $"items[{index}]");
        }

        using var slot = await store.LockAsync(uploadId, token);
        var manifest = await RequireManifestAsync(slot, projectId, principal, token);
        if (manifest.Request.ClientMessageId != clientId || manifest.Request.MembershipId != command.MembershipId ||
            manifest.Request.BranchId != command.BranchId || manifest.Request.ExpectedBranchId != command.ExpectedBranchId ||
            manifest.Request.SideQuestion != command.SideQuestion ||
            manifest.Request.StartNewBranch != command.StartNewBranch ||
            !manifest.Request.Items.Select(item => item.Sha256).SequenceEqual(request.Items.Select(item => item.Sha256), StringComparer.Ordinal))
            throw Fail.IdempotencyConflict();

        var result = await commands.SendStagedMessageAsync(projectId, uploadId, request, options, () =>
        {
            // The command receipt is checked before this callback, so an acknowledged or ambiguous
            // commit can be replayed after its temporary bytes were removed.
            EnsureAvailable(slot, manifest);
            for (var index = 0; index < manifest.Request.Items.Count; index++)
            {
                if (!slot.IsReady(index))
                    throw new BusinessException(BusinessErrorCodes.AttachmentUploadIncomplete, "Upload every attachment before committing.",
                        new Dictionary<string, object?> { ["index"] = index, ["received_bytes"] = slot.ReceivedBytes(index) });
            }
            return new CommandService.PreparedStagedAttachments(manifest.BranchId, manifest.Request.Items, slot.OpenReady);
        }, token);

        try
        {
            if (manifest.Status != AttachmentUploadStatus.Committed)
                slot.WriteManifest(manifest with { Status = AttachmentUploadStatus.Committed });
            slot.DiscardBytes(manifest.Request.Items.Count);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The message is durable. The sweep can finish cleaning this upload.
        }
        return result;
    }

    public async Task CancelAsync(Guid projectId, Guid uploadId, CancellationToken token)
    {
        var principal = RequirePermission(projectId);
        using var slot = await store.LockAsync(uploadId, token);
        var manifest = await RequireManifestAsync(slot, projectId, principal, token);
        if (manifest.Status == AttachmentUploadStatus.Committed)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "A committed attachment upload cannot be cancelled.");
        Expire(slot, manifest);
    }

    public async Task SweepAsync(CancellationToken token)
    {
        foreach (var uploadId in store.ListUploads())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var slot = await store.LockAsync(uploadId, token);
                if (slot.ReadManifest() is { } manifest)
                {
                    if (manifest.Status == AttachmentUploadStatus.Pending && manifest.ExpiresAt <= clock.UtcNow)
                        Expire(slot, manifest);
                    else if (manifest.Status != AttachmentUploadStatus.Pending)
                        slot.DiscardBytes(manifest.Request.Items.Count);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or BusinessException)
            {
                // An unreadable or unavailable slot must not block the next slot's cleanup.
            }
        }
    }

    private async Task<AttachmentUploadManifest> RequireManifestAsync(IAttachmentUploadSlot slot, Guid projectId,
        ExecutionPrincipal principal, CancellationToken token)
    {
        var manifest = slot.ReadManifest() ?? throw Fail.NotFound("Attachment upload");
        RequireOwner(manifest, projectId, principal);
        var membership = await RequireMembershipAsync(projectId, principal, manifest.Request.MembershipId, token);
        if (membership != manifest.MembershipId) throw Fail.NotFound("Attachment upload");
        return manifest;
    }

    private ExecutionPrincipal RequirePermission(Guid projectId)
    {
        var principal = principals.Current;
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        if (!principal.HasPermission(PermissionNames.MessagesSend)) throw Fail.Forbidden("The authenticated member lacks messages.send.");
        return principal;
    }

    private static void RequireOwner(AttachmentUploadManifest manifest, Guid projectId, ExecutionPrincipal principal)
    {
        if (manifest.ProjectId != projectId || manifest.PrincipalId != principal.PrincipalId || manifest.ConnectorId != principal.ConnectorId)
            throw Fail.NotFound("Attachment upload");
    }

    private async Task<Guid?> RequireMembershipAsync(Guid projectId, ExecutionPrincipal principal, Guid? requested, CancellationToken token)
    {
        await using var session = await sessions.BeginReadAsync(token);
        _ = LoadProject(session, projectId);
        if (principal.IsAdmin)
        {
            if (requested is not null) throw Fail.Validation("The desktop does not specify a membership.", "membership_id");
            return null;
        }
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(row => row.ProjectId == projectId && row.AgentId == principal.AgentId)
            ?? throw Fail.Forbidden("The connector's agent is not a member of this project.");
        if (requested != member.MembershipId && (requested is not null || member.ParticipationConnectorId is not null))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The membership generation is no longer current.");
        if (member.ParticipationConnectorId is { } selected && selected != principal.ConnectorId)
            throw Fail.Forbidden("Only the selected participation connector may publish this result.");
        return member.MembershipId;
    }

    private async Task<Guid> ResolveBranchAsync(Guid projectId, ExecutionPrincipal principal, BeginAttachmentUploadRequest request,
        CancellationToken token)
    {
        await using var session = await sessions.BeginReadAsync(token);
        var project = LoadProject(session, projectId);
        if (request.StartNewBranch == true)
        {
            ConversationBranches.ValidateNewBranchStart(principal.IsAdmin, request.BranchId, request.ExpectedBranchId, request.SideQuestion);
            // A draft has no persistent branch until its message commits.
            return Guid.Empty;
        }
        if (request.SideQuestion is { } sideQuestion)
        {
            if (!principal.IsAdmin)
                throw new BusinessException(BusinessErrorCodes.Forbidden,
                    "Only the desktop user can start a side question.",
                    new Dictionary<string, object?> { ["field"] = "side_question" });
            if (request.BranchId is not null)
                throw Fail.Validation("Starting a side question must not specify branch_id.", "branch_id");
            if (request.ExpectedBranchId is not null)
                throw Fail.Validation("Starting a side question must not specify expected_branch_id.", "expected_branch_id");
            _ = ConversationBranches.ValidateSideQuestionStart(session, project, sideQuestion, checkExistence: true);
            return sideQuestion.SourceBranchId;
        }
        var context = new CommandContext(session, principal, projectId, clock.UtcNow, Guid.NewGuid(), "attachment-upload");
        if (principal.IsAdmin)
            context.Branch = request.BranchId;
        else
            WorkspaceBindings.FenceOutput(context, CommandOperations.MessagesSend, request.ClientMessageId);
        var target = ConversationBranches.Target(context, project);
        if (request.BranchId is { } branch && branch != target || request.ExpectedBranchId is { } expected && expected != target ||
            !session.QueryNoTracking<ConversationBranch>().Any(row => row.ProjectId == projectId && row.BranchId == target && row.DeletedAt == null))
            throw ConversationBranches.Conflict(project, "The attachment upload targets a different or deleted branch.");
        return target;
    }

    private static Project LoadProject(IDataSession session, Guid projectId) =>
        session.QueryNoTracking<Project>().SingleOrDefault(row => row.Id == projectId && row.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");

    private void EnsureAvailable(IAttachmentUploadSlot slot, AttachmentUploadManifest manifest)
    {
        if (manifest.Status == AttachmentUploadStatus.Committed) return;
        if (manifest.Status == AttachmentUploadStatus.Pending && manifest.ExpiresAt > clock.UtcNow) return;
        Expire(slot, manifest);
        throw new BusinessException(BusinessErrorCodes.AttachmentUploadExpired, "The attachment upload expired or was cancelled.");
    }

    private static void Expire(IAttachmentUploadSlot slot, AttachmentUploadManifest manifest)
    {
        if (manifest.Status != AttachmentUploadStatus.Expired)
            slot.WriteManifest(manifest with { Status = AttachmentUploadStatus.Expired });
        slot.DiscardBytes(manifest.Request.Items.Count);
    }

    private static BeginAttachmentUploadRequest Normalize(BeginAttachmentUploadRequest request)
    {
        var clientId = CommandValidation.VisibleAscii(request.ClientMessageId, "client_message_id", BusinessLimits.MaxClientMessageIdLength);
        if (request.Items is null || request.Items.Count < 1)
            throw Fail.Validation("Register at least one attachment.", "items");
        if (request.Items.Count > BusinessLimits.MaxAttachmentsPerMessage)
            throw Fail.Validation($"Register at most {BusinessLimits.MaxAttachmentsPerMessage} attachments.", "items");
        var items = new AttachmentUploadItemRequest[request.Items.Count];
        long total = 0;
        for (var index = 0; index < items.Length; index++)
        {
            var item = request.Items[index] ?? throw Fail.Validation("An item must be an object.", $"items[{index}]");
            var name = AttachmentIntake.CleanName(item.Name, index) ?? throw Fail.Validation("A file name is required.", $"items[{index}].name");
            var kind = item.Kind?.Trim().ToLowerInvariant();
            if (kind is not (null or "file" or "image"))
                throw Fail.Validation("kind must be image or file.", $"items[{index}].kind");
            if (!IsLowerHexDigest(item.Sha256))
                throw Fail.Validation("sha256 must be a lowercase SHA-256 digest.", $"items[{index}].sha256");
            if (item.ByteSize < 1) throw Fail.Validation("An attachment cannot be empty.", $"items[{index}].byte_size");
            if (item.ByteSize > BusinessLimits.MaxAttachmentBytes)
                throw TooLarge("The attachment exceeds the per-file limit.", BusinessLimits.MaxAttachmentBytes);
            total += item.ByteSize;
            items[index] = item with { Name = name, Kind = kind, MediaType = AttachmentIntake.MediaTypeHint(item.MediaType) };
        }
        if (total > MaxTotalBytes) throw TooLarge("The attachment batch exceeds the total limit.", MaxTotalBytes);
        return request with { ClientMessageId = clientId, Items = items };
    }

    private static bool IsLowerHexDigest(string? digest) => digest is { Length: 64 } &&
        digest.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static async Task<AttachmentUploadItemView> InspectItemAsync(IAttachmentUploadSlot slot, int index,
        AttachmentUploadItemRequest item, bool rejectBadDigest, CancellationToken token)
    {
        var received = slot.ReceivedBytes(index);
        if (slot.IsReady(index)) return ItemView(index, received, ready: true);
        if (received < item.ByteSize) return ItemView(index, received, ready: false);
        string digest;
        using (var file = slot.OpenPartial(index))
            digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
        if (received == item.ByteSize && digest == item.Sha256)
        {
            slot.MarkReady(index);
            return ItemView(index, received, ready: true);
        }
        slot.DiscardPartial(index);
        if (rejectBadDigest)
            throw new BusinessException(BusinessErrorCodes.AttachmentContentMismatch, "The uploaded bytes do not match the registered SHA-256 digest.",
                new Dictionary<string, object?> { ["index"] = index, ["received_bytes"] = 0 });
        return ItemView(index, 0, ready: false);
    }

    private static AttachmentUploadItemView ItemView(int index, long bytes, bool ready) =>
        new() { Index = index, ReceivedBytes = bytes, State = ready ? Ready : Pending };

    private static async Task CopyRangeAsync(Stream source, Stream destination, long remaining, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            while (remaining > 0)
            {
                var received = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, CopyBufferSize)), token);
                if (received == 0) throw Fail.Validation("The upload body ended before its declared length.", "content_length");
                await destination.WriteAsync(buffer.AsMemory(0, received), token);
                remaining -= received;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static BusinessException TooLarge(string message, long limit) =>
        new(BusinessErrorCodes.PayloadTooLarge, message, new Dictionary<string, object?> { ["limit_bytes"] = limit });
}
