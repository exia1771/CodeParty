using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>A picked picture that cannot become an avatar; the message is shown to the user as is.</summary>
public sealed class AvatarImportException(string message) : Exception(message);

/// <summary>A normalized avatar ready to be saved as a friend's <c>avatar_ref</c>.</summary>
/// <param name="AvatarRef">Stable reference, e.g. <c>avatar:0123…ef.png</c>; never a local path.</param>
/// <param name="Created">True when this import wrote the file, so it may delete it again if the ref is never saved.</param>
public sealed record ImportedAvatar(string AvatarRef, ImageSource Image, bool Created);

/// <summary>
/// Local avatar pictures under <c>&lt;data&gt;/avatars/</c> of the current instance (so
/// HARNESSHUB_DATA_DIR isolates them too). Imports are copied and normalized, so the user's
/// original file can move or disappear. Files are named by content hash and never rewritten:
/// a saved reference always points at the same picture, and replacing an avatar never touches
/// the old file. All decoding and file IO runs off the Dispatcher; images come back frozen.
/// </summary>
public sealed partial class AvatarStore
{
    /// <summary>Larger files are refused before reading: avatars do not need camera originals.</summary>
    public const long MaxFileBytes = 10 * 1024 * 1024;

    /// <summary>Stored edge length; covers the largest avatar (90 px) at 200% DPI with room to spare.</summary>
    public const int NormalizedSize = 256;

    /// <summary>Guards the decoder against absurd dimensions that a small, highly compressed file can claim.</summary>
    private const long MaxSourcePixels = 50_000_000;

    private const string RefPrefix = "avatar:";

    private readonly string directory;

    // Content-addressed files never change, so a loaded picture can be reused by every member with that ref.
    private readonly ConcurrentDictionary<string, Task<ImageSource?>> cache = new(StringComparer.Ordinal);

    // Discards run in order and imports wait for them, so re-picking a just-discarded picture never
    // finds a file that is about to disappear. Touched from the UI thread only.
    private Task pendingDeletes = Task.CompletedTask;

    // The service holds the avatars; this store is then only a content-hash cache of them. Null: local only (checks).
    private readonly IRemoteFiles? remote;

    /// <summary>Local-only store under <c>&lt;dataDirectory&gt;/avatars</c> (in-memory checks).</summary>
    public AvatarStore(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        directory = Path.Combine(dataDirectory, "avatars");
    }

    /// <summary>
    /// The desktop client: pictures come from the service (<c>avatar:</c> refs are content hashes, so a cached
    /// file is valid for any server) and imports are uploaded before their ref is used. The cache lives in the
    /// client's own directory, never in the service's data directory.
    /// </summary>
    public AvatarStore(string clientDirectory, IRemoteFiles remote)
    {
        DataDirectory = clientDirectory;
        directory = ClientDataPaths.AvatarCache(clientDirectory);
        this.remote = remote;
    }

    /// <summary>The client's local directory; other local desktop preferences live there too.</summary>
    public string DataDirectory { get; }

    [GeneratedRegex("^avatar:([0-9a-f]{32})\\.png$", RegexOptions.CultureInvariant)]
    private static partial Regex RefPattern();

    /// <summary>The picture already loaded for this ref, so a refresh can show it without a flash of initials.</summary>
    public bool TryGetLoaded(string avatarRef, out ImageSource? image)
    {
        if (cache.TryGetValue(avatarRef, out var task) && task.IsCompletedSuccessfully)
        {
            image = task.Result;
            return true;
        }

        image = null;
        return false;
    }

    /// <summary>Resolves a ref to a frozen image; null when the ref is not ours, the file is gone or unreadable.</summary>
    public Task<ImageSource?> LoadAsync(string avatarRef)
    {
        var task = cache.GetOrAdd(avatarRef, key => Task.Run(() => ReadAsync(key)));
        return task.IsCompletedSuccessfully ? task : ForgetFailureAsync(avatarRef, task);
    }

    /// <summary>A download that failed (offline, token refused) is not remembered, so the next load tries again.</summary>
    private async Task<ImageSource?> ForgetFailureAsync(string avatarRef, Task<ImageSource?> task)
    {
        try
        {
            return await task;
        }
        catch (Exception)
        {
            cache.TryRemove(new KeyValuePair<string, Task<ImageSource?>>(avatarRef, task));
            return null;
        }
    }

    /// <summary>
    /// Copies a PNG / JPEG into the store as a centered square PNG. Throws <see cref="AvatarImportException"/>
    /// with a user-facing message when the file is too large, not a supported picture or cannot be decoded.
    /// </summary>
    public Task<ImportedAvatar> ImportAsync(string sourcePath)
    {
        var deletes = pendingDeletes;
        return Task.Run(async () =>
        {
            await deletes;
            return await ImportAsyncCore(sourcePath);
        });
    }

    private async Task<ImportedAvatar> ImportAsyncCore(string sourcePath)
    {
        var bytes = ReadSource(sourcePath);
        var normalized = Normalize(bytes);
        var png = EncodePng(normalized);
        var avatarRef = $"{RefPrefix}{Convert.ToHexStringLower(SHA256.HashData(png))[..32]}.png";
        if (remote is not null)
        {
            // Upload first: a ref is only offered for saving once the service has the picture (another
            // client or process reads it from there). Re-uploading the same hash is harmless.
            try
            {
                await remote.UploadAvatarAsync(avatarRef, png, CancellationToken.None);
            }
            catch (Exception exception) when (exception is not AvatarImportException)
            {
                throw new AvatarImportException(Loc.T("Ui.0022"));
            }
        }

        bool created;
        try
        {
            created = WriteOnce(PathOf(avatarRef)!, png);
        }
        catch (AvatarImportException) when (remote is not null)
        {
            // Already on the service; the local cache copy is optional.
            created = false;
        }

        var image = Decode(png);
        cache[avatarRef] = Task.FromResult<ImageSource?>(image);
        return new ImportedAvatar(avatarRef, image, created);
    }

    /// <summary>
    /// Removes a file an import created when its ref was never sent to the service (the dialog was
    /// cancelled or another picture was chosen). Anything that may be referenced stays.
    /// </summary>
    public void DiscardUnsaved(ImportedAvatar avatar)
    {
        if (!avatar.Created || PathOf(avatar.AvatarRef) is not { } path)
        {
            return;
        }

        cache.TryRemove(avatar.AvatarRef, out _);
        pendingDeletes = pendingDeletes.ContinueWith(_ =>
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best effort: an orphaned small PNG is harmless.
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private string? PathOf(string avatarRef)
    {
        var match = RefPattern().Match(avatarRef);
        return match.Success ? Path.Combine(directory, match.Groups[1].Value + ".png") : null;
    }

    /// <summary>
    /// The cached file, or (with a service) the downloaded picture after checking that its bytes match the
    /// ref's hash. Throws when the download itself fails, so <see cref="LoadAsync"/> does not remember it.
    /// </summary>
    private async Task<ImageSource?> ReadAsync(string avatarRef)
    {
        if (PathOf(avatarRef) is not { } path)
        {
            return null;
        }

        try
        {
            // Read into memory first so the file is never held open by the image.
            if (File.Exists(path))
            {
                return Decode(File.ReadAllBytes(path));
            }
        }
        catch (Exception exception) when (IsDecodeOrIoFailure(exception))
        {
            // A damaged cache file: fetch it again below.
        }

        if (remote is null)
        {
            return null;
        }

        var bytes = await remote.DownloadAvatarAsync(avatarRef, CancellationToken.None);
        if (bytes.Length == 0 || bytes.Length > MaxFileBytes ||
            !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes))[..32], RefPattern().Match(avatarRef).Groups[1].Value, StringComparison.Ordinal))
        {
            // Not the picture this ref names; never cached or shown.
            return null;
        }

        try
        {
            var image = Decode(bytes);
            try
            {
                WriteOnce(path, bytes);
            }
            catch (AvatarImportException)
            {
                // The cache is optional; the picture still shows.
            }

            return image;
        }
        catch (Exception exception) when (IsDecodeOrIoFailure(exception))
        {
            return null;
        }
    }

    private static byte[] ReadSource(string sourcePath)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(sourcePath);
            if (!info.Exists)
            {
                throw new AvatarImportException(Loc.T("Ui.0023"));
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new AvatarImportException(Loc.T("Ui.0024"));
        }

        if (info.Length > MaxFileBytes)
        {
            throw new AvatarImportException(Loc.T("Ui.0025"));
        }

        if (info.Length == 0)
        {
            throw new AvatarImportException(Loc.T("Ui.0026"));
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(sourcePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new AvatarImportException(Loc.T("Ui.0027"));
        }

        // The extension is not trusted; only PNG and JPEG signatures are accepted.
        var isPng = bytes.Length > 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var isJpeg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
        if (!isPng && !isJpeg)
        {
            throw new AvatarImportException(Loc.T("Ui.0028"));
        }

        return bytes;
    }

    /// <summary>Upright, center-cropped square no larger than <see cref="NormalizedSize"/>; never upscaled.</summary>
    private static BitmapSource Normalize(byte[] bytes)
    {
        try
        {
            // Header first: dimensions and orientation, without decoding the pixels.
            int width, height;
            ushort orientation;
            using (var probe = new MemoryStream(bytes, writable: false))
            {
                var frame = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
                width = frame.PixelWidth;
                height = frame.PixelHeight;
                orientation = OrientationOf(frame);
            }

            if (width <= 0 || height <= 0 || (long)width * height > MaxSourcePixels)
            {
                throw new AvatarImportException(Loc.T("Ui.0029"));
            }

            // Let the decoder scale down so the shorter side lands on the target size (JPEG does this cheaply).
            var shorter = Math.Min(width, height);
            var scale = shorter > NormalizedSize ? (double)NormalizedSize / shorter : 1d;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = new MemoryStream(bytes, writable: false);
            if (scale < 1d)
            {
                image.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * scale));
                image.DecodePixelHeight = Math.Max(1, (int)Math.Round(height * scale));
            }

            image.EndInit();
            image.Freeze();

            BitmapSource upright = Orient(image, orientation);
            var side = Math.Min(upright.PixelWidth, upright.PixelHeight);
            var cropped = new CroppedBitmap(upright, new Int32Rect((upright.PixelWidth - side) / 2, (upright.PixelHeight - side) / 2, side, side));
            var converted = new FormatConvertedBitmap(cropped, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            return converted;
        }
        catch (AvatarImportException)
        {
            throw;
        }
        catch (Exception exception) when (IsDecodeOrIoFailure(exception) || exception is OverflowException)
        {
            throw new AvatarImportException(Loc.T("Ui.0030"));
        }
    }

    /// <summary>EXIF orientation (1–8); phone photos are usually stored sideways and rotated by this tag.</summary>
    private static ushort OrientationOf(BitmapFrame frame)
    {
        try
        {
            return (frame.Metadata as BitmapMetadata)?.GetQuery("/app1/ifd/{ushort=274}") is ushort value ? value : (ushort)1;
        }
        catch (Exception exception) when (IsDecodeOrIoFailure(exception))
        {
            // PNG has no EXIF block; any metadata trouble just means "upright".
            return 1;
        }
    }

    /// <summary>WIC reports bad or unsupported data through several exception types, COM errors included.</summary>
    private static bool IsDecodeOrIoFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.ExternalException;

    private static BitmapSource Orient(BitmapSource source, ushort orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(270) } },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(90) } },
            8 => new RotateTransform(270),
            _ => null
        };
        if (transform is null)
        {
            return source;
        }

        var rotated = new TransformedBitmap(source, transform);
        rotated.Freeze();
        return rotated;
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapImage Decode(byte[] png)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png, writable: false);
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>Writes through a temp file and an atomic move; an existing file with this hash already holds the same bytes.</summary>
    private bool WriteOnce(string path, byte[] png)
    {
        try
        {
            if (File.Exists(path))
            {
                return false;
            }

            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temporary, png);
                File.Move(temporary, path, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Someone stored the same picture meanwhile; theirs is identical.
                return false;
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new AvatarImportException(Loc.T("Ui.0031"));
        }
    }
}
