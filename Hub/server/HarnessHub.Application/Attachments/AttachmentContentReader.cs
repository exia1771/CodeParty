using System.Security.Cryptography;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Application.Attachments;

/// <summary>Bounded, integrity-checked original bytes, after the caller authorizes the owning message.</summary>
public static class AttachmentContentReader
{
    public static async Task<byte[]> ReadAsync(
        IAttachmentStore store, MessageAttachmentView attachment, CancellationToken cancellationToken)
    {
        await using var stream = store.OpenRead(attachment.StorageRef);
        if (stream.Length <= 0 || stream.Length != attachment.ByteSize)
            throw Fail.Validation("Stored attachment length does not match its metadata.");

        var bytes = new byte[checked((int)stream.Length)];
        try
        {
            await stream.ReadExactlyAsync(bytes, cancellationToken);
        }
        catch (EndOfStreamException)
        {
            throw Fail.Validation("Stored attachment length changed during reading.");
        }
        // OpenRead validates the exact content-addressed reference syntax before this slice.
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)),
                attachment.StorageRef.Substring("attachments/".Length, 64), StringComparison.Ordinal))
            throw Fail.Validation("Stored attachment content does not match its reference.");
        return bytes;
    }
}
