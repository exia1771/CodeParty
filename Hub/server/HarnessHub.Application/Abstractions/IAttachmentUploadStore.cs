using HarnessHub.Contracts.Attachments;

namespace HarnessHub.Application.Abstractions;

public sealed record AttachmentUploadManifest(
    Guid ProjectId,
    string PrincipalId,
    Guid? ConnectorId,
    Guid? MembershipId,
    Guid BranchId,
    BeginAttachmentUploadRequest Request,
    DateTimeOffset ExpiresAt,
    AttachmentUploadStatus Status);

public enum AttachmentUploadStatus { Pending, Committed, Expired }

/// <summary>The storage for a single upload, accessed under its exclusive lease.</summary>
public interface IAttachmentUploadSlot : IDisposable
{
    AttachmentUploadManifest? ReadManifest();
    void WriteManifest(AttachmentUploadManifest manifest);
    long ReceivedBytes(int index);
    bool IsReady(int index);
    Stream OpenPartial(int index);
    Stream OpenReady(int index);
    void MarkReady(int index);
    void DiscardPartial(int index);
    void DiscardBytes(int count);
}

/// <summary>Tenant-private durable staging. Slot IDs are opaque and never file paths.</summary>
public interface IAttachmentUploadStore
{
    ValueTask<IAttachmentUploadSlot> LockAsync(Guid uploadId, CancellationToken cancellationToken);
    IEnumerable<Guid> ListUploads();
}
