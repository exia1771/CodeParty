using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;

namespace HarnessHub.Application.Attachments;

/// <summary>One messages.send attachment after validation: bytes read, kind decided, name cleaned.</summary>
public sealed record AttachmentDescription(
    string Kind,
    string Name,
    string MediaType,
    string Extension,
    int? Width,
    int? Height);

public sealed record PreparedAttachment(AttachmentDescription Description, byte[] Bytes, string Sha256);

/// <summary>
/// Turns the attachments of a messages.send command into bytes the store can keep
/// (docs/contracts/acp-participation.md §16). Paths are confined to the group's folder; the kind
/// and media type of an image come from its bytes, never from the caller. Error messages carry
/// counts and limits only — no names, paths or content.
/// </summary>
public static class AttachmentIntake
{
    private const string Field = "attachments";
    private static readonly Regex MediaTypeShape = new(
        "^[a-z0-9][a-z0-9!#$&^_.+-]*/[a-z0-9][a-z0-9!#$&^_.+-]*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex ExtensionShape = new("^[a-z0-9]{1,10}$", RegexOptions.CultureInvariant);

    public static IReadOnlyList<PreparedAttachment> Prepare(
        IReadOnlyList<MessageAttachmentInput>? inputs,
        string? repository)
    {
        if (inputs is null || inputs.Count == 0)
        {
            return Array.Empty<PreparedAttachment>();
        }

        if (inputs.Count > BusinessLimits.MaxAttachmentsPerMessage)
        {
            throw Fail.Validation(
                $"attachments may hold at most {BusinessLimits.MaxAttachmentsPerMessage} items.",
                Field);
        }

        var prepared = new PreparedAttachment[inputs.Count];
        string? repositoryRoot = null;
        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index] ?? throw Fail.Validation("attachments items must be objects.", Item(index));
            var hasPath = !string.IsNullOrWhiteSpace(input.Path);
            var hasData = !string.IsNullOrWhiteSpace(input.DataBase64);
            if (hasPath == hasData)
            {
                throw Fail.Validation("Give exactly one of path or data_base64.", Item(index));
            }

            byte[] bytes;
            string? fileName = null;
            if (hasData)
            {
                bytes = DecodeInline(input.DataBase64!, index);
            }
            else
            {
                repositoryRoot ??= ResolveRepository(repository, index);
                var fullPath = ResolveInsideRepository(input.Path!, repositoryRoot, index);
                if (fullPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                    .Any(segment => string.Equals(segment.TrimEnd(' ', '.'), ".harness", StringComparison.OrdinalIgnoreCase)))
                {
                    throw Fail.Validation("Private Harness state cannot be sent as a path attachment.", Item(index, "path"));
                }
                bytes = ReadRegularFile(fullPath, repositoryRoot, index);
                fileName = Path.GetFileName(fullPath);
            }

            prepared[index] = new PreparedAttachment(
                Describe(bytes, input.Name, input.MediaType, input.Kind, index, fileName),
                bytes,
                Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }

        return prepared;
    }

    internal static AttachmentDescription Describe(ReadOnlySpan<byte> bytes, string? nameHint,
        string? mediaTypeHint, string? kindHint, int index, string? fileName = null)
    {
        var image = ImageSniffer.Inspect(bytes);
        var requestedKind = kindHint?.Trim().ToLowerInvariant();
        if (requestedKind is not (null or "" or "file" or "image"))
            throw Fail.Validation("kind must be image or file.", Item(index, "kind"));
        if (requestedKind == "image" && image is null)
            throw Fail.Validation("kind is image but the bytes are not a PNG, JPEG, GIF, WebP or BMP image.", Item(index, "kind"));

        var name = CleanName(nameHint, index) ?? Default(fileName);
        if (image is not null)
            return new AttachmentDescription("image", name ?? $"image.{image.Extension}", image.MediaType,
                image.Extension, image.Width, image.Height);

        var extension = ExtensionOf(name ?? fileName);
        return new AttachmentDescription("file", name ?? $"attachment.{extension}", MediaTypeHint(mediaTypeHint),
            extension, null, null);
    }

    private static string Item(int index, string? property = null) =>
        property is null ? $"{Field}[{index}]" : $"{Field}[{index}].{property}";

    private static byte[] DecodeInline(string text, int index)
    {
        var trimmed = text.Trim();
        // A base64 string this long cannot decode to the allowed size; refuse before decoding.
        var longestAccepted = ((BusinessLimits.MaxInlineAttachmentBytes + 2) / 3) * 4 + 4;
        if (trimmed.Length > longestAccepted)
        {
            throw TooLarge(index, "data_base64", BusinessLimits.MaxInlineAttachmentBytes);
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(trimmed);
        }
        catch (FormatException)
        {
            throw Fail.Validation("data_base64 is not valid base64.", Item(index, "data_base64"));
        }

        if (bytes.Length == 0)
        {
            throw Fail.Validation("data_base64 decodes to nothing.", Item(index, "data_base64"));
        }

        if (bytes.Length > BusinessLimits.MaxInlineAttachmentBytes)
        {
            throw TooLarge(index, "data_base64", BusinessLimits.MaxInlineAttachmentBytes);
        }

        return bytes;
    }

    private static BusinessException TooLarge(int index, string property, int limit) =>
        new(
            BusinessErrorCodes.PayloadTooLarge,
            $"The attachment exceeds {limit} bytes.",
            new Dictionary<string, object?> { ["field"] = Item(index, property), ["limit_bytes"] = limit });

    private static string ResolveRepository(string? repository, int index)
    {
        if (string.IsNullOrWhiteSpace(repository))
        {
            throw PathSourceError("This group has no server-side folder; use a Receiver local upload tool or data_base64.", index, "group_folder_missing");
        }

        var normalized = NormalizeSeparators(repository);
        if (!Path.IsPathFullyQualified(normalized))
        {
            throw PathSourceError("The group's folder is not an absolute path on the Hub server. path is read by the server, not the Harness computer; use a Receiver local upload tool or data_base64.", index, "group_folder_not_absolute_on_server");
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Fail.Validation("The group's folder is not a usable path; send the file as data_base64.", Item(index, "path"));
        }
    }

    private static string ResolveInsideRepository(string rawPath, string repositoryRoot, int index)
    {
        if (!OperatingSystem.IsWindows() && rawPath.Trim() is { Length: >= 3 } candidate &&
            char.IsAsciiLetter(candidate[0]) && candidate[1] == ':' && candidate[2] is '/' or '\\')
            throw PathSourceError("A Windows path cannot be read by this Hub server. Use a Receiver local upload tool or data_base64.", index, "path_filesystem_mismatch");
        var normalized = NormalizeSeparators(rawPath);
        if (normalized.Length == 0 || normalized.IndexOf('\0') >= 0)
        {
            throw Fail.Validation("path must not be empty.", Item(index, "path"));
        }

        string fullPath;
        try
        {
            fullPath = Path.IsPathFullyQualified(normalized)
                ? Path.GetFullPath(normalized)
                : Path.GetFullPath(normalized, repositoryRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Fail.Validation("path is not a usable file path.", Item(index, "path"));
        }

        var relative = Path.GetRelativePath(repositoryRoot, fullPath);
        if (relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
        {
            throw Fail.Validation("path must be inside the group's folder.", Item(index, "path"));
        }

        return fullPath;
    }

    private static BusinessException PathSourceError(string message, int index, string reason) =>
        new(BusinessErrorCodes.ValidationError, message,
            new Dictionary<string, object?> { ["field"] = Item(index, "path"), ["reader"] = "hub_server", ["reason"] = reason });

    /// <summary>On Windows only, WSL "/mnt/x/…" becomes "X:\…"; Unix paths stay native on Unix.</summary>
    internal static string NormalizeSeparators(string raw)
    {
        var path = raw.Trim();
        if (OperatingSystem.IsWindows() && path.Length >= 6 &&
            path.StartsWith("/mnt/", StringComparison.Ordinal) &&
            char.IsAsciiLetter(path[5]) &&
            (path.Length == 6 || path[6] == '/'))
        {
            var rest = path.Length > 7 ? path[7..] : string.Empty;
            path = $"{char.ToUpperInvariant(path[5])}:\\{rest}";
        }

        return path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
    }

    private static byte[] ReadRegularFile(string fullPath, string repositoryRoot, int index)
    {
        var missing = Fail.NotFound("Attachment file");
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw missing;
            }

            // A junction or symlink under the folder could point anywhere; treat it like a missing file.
            for (var directory = info.Directory;
                 directory is not null && !SamePath(directory.FullName, repositoryRoot);
                 directory = directory.Parent)
            {
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw missing;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw missing;
        }

        if (info.Length > BusinessLimits.MaxAttachmentBytes)
        {
            throw TooLarge(index, "path", BusinessLimits.MaxAttachmentBytes);
        }

        if (info.Length == 0)
        {
            throw Fail.Validation("The attachment file is empty.", Item(index, "path"));
        }

        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            if (bytes.Length == 0)
            {
                throw Fail.Validation("The attachment file is empty.", Item(index, "path"));
            }

            if (bytes.Length > BusinessLimits.MaxAttachmentBytes)
            {
                throw TooLarge(index, "path", BusinessLimits.MaxAttachmentBytes);
            }

            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw missing;
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(left),
            Path.TrimEndingDirectorySeparator(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string? CleanName(string? raw, int index)
    {
        var cleaned = Default(raw);
        if (cleaned is null)
        {
            return null;
        }

        if (cleaned.Length > BusinessLimits.MaxAttachmentNameLength)
        {
            throw Fail.Validation(
                $"name must be at most {BusinessLimits.MaxAttachmentNameLength} characters.",
                Item(index, "name"));
        }

        return cleaned;
    }

    /// <summary>Control characters go, only the last path segment stays; null when nothing is left.</summary>
    private static string? Default(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var chars = raw.Where(c => !char.IsControl(c)).ToArray();
        var segment = new string(chars)
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(part => part.Length > 0);
        return string.IsNullOrWhiteSpace(segment) ? null : segment;
    }

    internal static string MediaTypeHint(string? hint)
    {
        var candidate = hint?.Trim().ToLowerInvariant();
        return candidate is { Length: > 0 and <= 100 } && MediaTypeShape.IsMatch(candidate)
            ? candidate
            : "application/octet-stream";
    }

    private static string ExtensionOf(string? name)
    {
        if (name is null)
        {
            return "bin";
        }

        var extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ExtensionShape.IsMatch(extension) ? extension : "bin";
    }
}

/// <summary>Image detection by magic bytes with best-effort pixel size; never throws on a bad header.</summary>
public static class ImageSniffer
{
    public sealed record ImageInfo(string MediaType, string Extension, int? Width, int? Height);

    public static ImageInfo? Inspect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            var (width, height) = PngSize(bytes);
            return new ImageInfo("image/png", "png", width, height);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            var (width, height) = JpegSize(bytes);
            return new ImageInfo("image/jpeg", "jpg", width, height);
        }

        if (bytes.Length >= 6 &&
            bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8' &&
            (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
        {
            var (width, height) = GifSize(bytes);
            return new ImageInfo("image/gif", "gif", width, height);
        }

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return new ImageInfo("image/webp", "webp", null, null);
        }

        if (bytes.Length >= 26 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            // "BM" alone also starts ordinary text; require a known DIB header size.
            var dibHeader = ReadLittle32(bytes, 14);
            if (dibHeader is 12 or 40 or 52 or 56 or 108 or 124)
            {
                return new ImageInfo("image/bmp", "bmp", null, null);
            }
        }

        return null;
    }

    private static (int? Width, int? Height) PngSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 24 ||
            bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return (null, null);
        }

        var width = ReadBig32(bytes, 16);
        var height = ReadBig32(bytes, 20);
        return Plausible(width, height);
    }

    private static (int? Width, int? Height) GifSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 10)
        {
            return (null, null);
        }

        return Plausible(bytes[6] | (bytes[7] << 8), bytes[8] | (bytes[9] << 8));
    }

    private static (int? Width, int? Height) JpegSize(ReadOnlySpan<byte> bytes)
    {
        var position = 2;
        while (position + 4 <= bytes.Length)
        {
            if (bytes[position] != 0xFF)
            {
                return (null, null);
            }

            var marker = bytes[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                position += 2;
                continue;
            }

            if (marker == 0xD9 || marker == 0xDA)
            {
                return (null, null);
            }

            var length = (bytes[position + 2] << 8) | bytes[position + 3];
            if (length < 2)
            {
                return (null, null);
            }

            var isStartOfFrame = marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;
            if (isStartOfFrame)
            {
                if (position + 9 > bytes.Length)
                {
                    return (null, null);
                }

                var height = (bytes[position + 5] << 8) | bytes[position + 6];
                var width = (bytes[position + 7] << 8) | bytes[position + 8];
                return Plausible(width, height);
            }

            position += 2 + length;
        }

        return (null, null);
    }

    private static (int? Width, int? Height) Plausible(long width, long height) =>
        width is > 0 and <= 65_535 && height is > 0 and <= 65_535
            ? ((int)width, (int)height)
            : (null, null);

    private static long ReadBig32(ReadOnlySpan<byte> bytes, int offset) =>
        ((long)bytes[offset] << 24) | ((long)bytes[offset + 1] << 16) | ((long)bytes[offset + 2] << 8) | bytes[offset + 3];

    private static long ReadLittle32(ReadOnlySpan<byte> bytes, int offset) =>
        bytes[offset] | ((long)bytes[offset + 1] << 8) | ((long)bytes[offset + 2] << 16) | ((long)bytes[offset + 3] << 24);
}
