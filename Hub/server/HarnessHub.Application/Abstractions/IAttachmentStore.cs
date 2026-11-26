namespace HarnessHub.Application.Abstractions;

/// <summary>
/// Content-addressed byte storage for message attachments (acp-participation §16). The same bytes
/// always land at the same reference, so a retried or replayed command never duplicates a file.
/// </summary>
public interface IAttachmentStore
{
    /// <summary>
    /// Writes <paramref name="bytes"/> as attachments/&lt;sha256&gt;.&lt;extension&gt; under the data
    /// directory, keeping an existing file untouched, and returns that storage reference.
    /// </summary>
    string Store(ReadOnlyMemory<byte> bytes, string sha256Hex, string extension);

    /// <summary>
    /// Opens an existing content-addressed file, rejecting links and invalid references.
    /// Caller must first authorize the owning message and attachment; this is not a public path API.
    /// The caller owns the returned stream.
    /// </summary>
    Stream OpenRead(string storageReference);
}
