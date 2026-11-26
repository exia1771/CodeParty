using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using System.Text.RegularExpressions;

namespace HarnessHub.Infrastructure.Storage;

/// <summary>
/// Stores attachment bytes as &lt;data&gt;/attachments/&lt;sha256&gt;.&lt;ext&gt;. Writes go to a temp
/// file first and are moved into place, so a crash never leaves a half-written attachment; an
/// existing target wins because identical content is identical by construction.
/// </summary>
public sealed partial class FileAttachmentStore : IAttachmentStore
{
    public const string Folder = "attachments";

    private readonly string root;

    public FileAttachmentStore(HarnessHubServerOptions options)
    {
        root = Path.Combine(options.ResolveDataDirectory(), Folder);
    }

    [GeneratedRegex("^attachments/([0-9a-f]{64}\\.[a-z0-9]{1,10})$", RegexOptions.CultureInvariant)]
    private static partial Regex StorageReference();

    public Stream OpenRead(string storageReference)
    {
        var reference = StorageReference().Match(storageReference);
        if (!reference.Success) throw Fail.NotFound("Attachment");
        try
        {
            var info = new FileInfo(Path.Combine(root, reference.Groups[1].Value));
            if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                info.Directory is not { } directory || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw Fail.NotFound("Attachment");

            var file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length > BusinessLimits.MaxAttachmentBytes)
            {
                file.Dispose();
                throw new BusinessException(BusinessErrorCodes.PayloadTooLarge,
                    "The stored attachment exceeds the attachment size limit.",
                    new Dictionary<string, object?> { ["limit_bytes"] = BusinessLimits.MaxAttachmentBytes });
            }
            return file;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Fail.NotFound("Attachment");
        }
    }

    public string Store(ReadOnlyMemory<byte> bytes, string sha256Hex, string extension)
    {
        if (sha256Hex.Length != 64 || !sha256Hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            throw new ArgumentException("sha256Hex must be 64 lowercase hex digits.", nameof(sha256Hex));
        }

        if (extension.Length is 0 or > 10 || !extension.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'z'))
        {
            throw new ArgumentException("extension must be 1-10 lowercase letters or digits.", nameof(extension));
        }

        var fileName = $"{sha256Hex}.{extension}";
        var target = Path.Combine(root, fileName);
        if (!File.Exists(target))
        {
            Directory.CreateDirectory(root);
            var temp = Path.Combine(root, $"{fileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes.Span);
                    stream.Flush(flushToDisk: true);
                }

                try
                {
                    File.Move(temp, target, overwrite: false);
                }
                catch (IOException) when (File.Exists(target))
                {
                    // Another writer stored the same content first; theirs is byte-identical.
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try
                    {
                        File.Delete(temp);
                    }
                    catch (IOException)
                    {
                        // A stray temp file is harmless; the next write uses a fresh name.
                    }
                }
            }
        }

        return $"{Folder}/{fileName}";
    }
}
