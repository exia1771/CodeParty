using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Transports.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HarnessHub.Transports;

internal static partial class DesktopFiles
{
    private const int MaxAvatarBytes = 10 * 1024 * 1024;
    [GeneratedRegex("^avatar:([0-9a-f]{32})\\.png$", RegexOptions.CultureInvariant)]
    private static partial Regex AvatarPattern();
    [GeneratedRegex("^attachments/([0-9a-f]{64}\\.[a-z0-9]{1,10})$", RegexOptions.CultureInvariant)]
    private static partial Regex AttachmentPattern();

    internal static async Task<IResult> DownloadAsync(HttpContext context, string reference, Guid? projectId)
    {
        var root = context.RequestServices.GetRequiredService<HarnessHubServerOptions>().ResolveDataDirectory();
        var avatar = AvatarPattern().Match(reference);
        string path;
        string mediaType;
        if (avatar.Success && projectId is null)
        {
            path = Path.Combine(root, "avatars", avatar.Groups[1].Value + ".png");
            mediaType = "image/png";
        }
        else if (AttachmentPattern().Match(reference) is { Success: true } attachment)
        {
            await using var session = await context.RequestServices.GetRequiredService<IDataSessionFactory>()
                .BeginReadAsync(context.RequestAborted);
            var rows = session.QueryNoTracking<MessageAttachment>().Where(item => item.StorageRef == reference);
            if (projectId is { } id) rows = rows.Where(item => item.ProjectId == id);
            var row = rows.FirstOrDefault() ?? throw Fail.NotFound("Attachment");
            path = Path.Combine(root, "attachments", attachment.Groups[1].Value);
            mediaType = row.MediaType;
        }
        else throw Fail.Validation("The file reference is invalid.", "storage_ref");
        // Never follow filesystem links to expose content outside the server store.
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            info.Directory is not { } directory || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw Fail.NotFound("File");
        if (info.Length > MaxAvatarBytes) throw RequestBodyLimit.Exceeded(MaxAvatarBytes);
        return Results.File(path, mediaType, enableRangeProcessing: false);
    }

    internal static async Task<IResult> UploadAvatarAsync(HttpContext context, string reference)
    {
        var match = AvatarPattern().Match(reference);
        if (!match.Success) throw Fail.Validation("The avatar reference is invalid.", "avatar_ref");
        RequestBodyLimit.Apply(context, MaxAvatarBytes);
        await using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        var bytes = buffer.ToArray();
        ValidatePng(bytes);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes))[..32] != match.Groups[1].Value)
            throw Fail.Validation("The avatar content does not match its reference.", "avatar_ref");
        var root = context.RequestServices.GetRequiredService<HarnessHubServerOptions>().ResolveDataDirectory();
        var directory = Path.Combine(root, "avatars");
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw Fail.Validation("The avatar store must not be a filesystem link.");
        var path = Path.Combine(directory, match.Groups[1].Value + ".png");
        // Atomic publication prevents a parallel reader or import observing a truncated PNG.
        var temporary = Path.Combine(directory, ".upload-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, context.RequestAborted);
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(temporary); }
        return Results.Json(new DesktopAvatarResult(reference), HarnessJson.Options);
    }

    private static void ValidatePng(byte[] bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < 45 || !bytes.AsSpan(0, 8).SequenceEqual(signature) ||
            !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) || BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8, 4)) != 13)
            throw Fail.Validation("A normalized PNG avatar is required.", "avatar");
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        if (width is < 1 or > 256 || height is < 1 or > 256)
            throw Fail.Validation("An avatar may be at most 256 by 256 pixels.", "avatar");
        var channels = bytes[25] switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        var depth = bytes[24];
        if (channels == 0 || depth is not (1 or 2 or 4 or 8 or 16) ||
            bytes[25] is 2 or 4 or 6 && depth is not (8 or 16) || bytes[25] == 3 && depth == 16 ||
            bytes[26] != 0 || bytes[27] != 0 || bytes[28] != 0)
            throw Fail.Validation("A non-interlaced PNG avatar with supported pixel format is required.", "avatar");
        var offset = 8;
        var hasData = false;
        var hasPalette = false;
        var endedData = false;
        using var compressed = new MemoryStream();
        while (offset <= bytes.Length - 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            if (length > bytes.Length - offset - 12) throw Fail.Validation("The PNG avatar is truncated.", "avatar");
            var kind = bytes.AsSpan(offset + 4, 4);
            var payload = bytes.AsSpan(offset + 8, (int)length);
            if (Crc32(bytes.AsSpan(offset + 4, (int)length + 4)) !=
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 8 + (int)length, 4)))
                throw Fail.Validation("The PNG avatar checksum is invalid.", "avatar");
            if (offset != 8 && kind.SequenceEqual("IHDR"u8))
                throw Fail.Validation("The PNG avatar contains multiple image headers.", "avatar");
            if (kind.SequenceEqual("PLTE"u8))
            {
                if (hasData || hasPalette || length is < 3 or > 768 || length % 3 != 0)
                    throw Fail.Validation("The PNG avatar palette is invalid.", "avatar");
                hasPalette = true;
            }
            if (kind.SequenceEqual("IDAT"u8))
            {
                if (endedData) throw Fail.Validation("The PNG avatar image data is out of order.", "avatar");
                hasData = true;
                compressed.Write(payload);
            }
            else if (hasData) endedData = true;
            if (kind.SequenceEqual("IEND"u8))
            {
                if (length != 0 || !hasData || bytes[25] == 3 && !hasPalette || offset + 12 != bytes.Length)
                    throw Fail.Validation("The PNG avatar is malformed.", "avatar");
                // Bound inflation to the declared scanlines; no platform image decoder is
                // loaded into the service and compressed payloads cannot inflate without limit.
                var rowBytes = (width * channels * depth + 7) / 8;
                compressed.Position = 0;
                try
                {
                    using var inflater = new ZLibStream(compressed, CompressionMode.Decompress, leaveOpen: true);
                    var row = new byte[rowBytes];
                    for (var y = 0; y < height; y++)
                    {
                        if (inflater.ReadByte() is < 0 or > 4) throw new InvalidDataException();
                        inflater.ReadExactly(row);
                    }
                    if (inflater.ReadByte() != -1) throw new InvalidDataException();
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException)
                { throw Fail.Validation("The PNG avatar image data is invalid.", "avatar"); }
                return;
            }
            offset += checked((int)length + 12);
        }
        throw Fail.Validation("The PNG avatar is incomplete.", "avatar");
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0U : 0xedb88320U);
        }
        return ~crc;
    }
}
