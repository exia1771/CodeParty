using System.IO;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>A picture or file copied into a local snapshot, plus what the composer chip shows.</summary>
/// <param name="Path">Where it can be opened from: the user's own file, or the staged copy of a pasted picture.</param>
public sealed record ComposerAttachmentPayload(
    string Name,
    string Path,
    bool IsImage,
    string MediaType,
    long ByteSize,
    string Sha256,
    int? Width,
    int? Height,
    ImageSource? Thumbnail)
{
    internal string SnapshotPath { get; init; } = Path;
}

/// <summary>Something the composer cannot attach; the message is shown on the chip as is.</summary>
public sealed class ComposerAttachmentException(string message) : Exception(message);

/// <summary>
/// Reads what the user pastes or drops into a composer, off the Dispatcher. Limits mirror the service's
/// messages.send rules (acp-participation §16: at most the service's published attachment count, up to 12;
/// each ≤ 10 MiB inline, non-empty, name ≤ 200); the service still decides. Images are recognised by their bytes, exactly like the service, so a
/// renamed picture is still a picture and a ".png" that is not one goes as a file. The sender uses the
/// staged copy even when the original file changes or disappears.
/// </summary>
public static class ComposerAttachmentReader
{
    public const long MaxBytes = 10 * 1024 * 1024;

    /// <summary>Highest attachment count this desktop build understands, even if a newer service allows more.</summary>
    public const int MaxCount = 12;

    /// <summary>A service without <c>Meta.Limits.AttachmentsPerMessage</c> predates the 12-item limit.</summary>
    public const int LegacyMaxCount = 4;

    public const int MaxNameLength = 200;

    /// <summary>
    /// The composer chip's picture box in DIPs (Themes/Controls.xaml draws the image at 62×62). The thumbnail is decoded to
    /// cover this box at the window's DPI, so a panorama's short edge is not shrunk to a few pixels and then stretched back.
    /// </summary>
    public const double ThumbnailBoxDip = 62;

    /// <summary>
    /// Highest DPI scale the chip decode covers. Callers pass the window's own scale (1.0–2.0) per request; 2.0 is the
    /// non-degrading fallback for no-visual callers (restored unsent attachments, tests). No global state: a 100% window can
    /// never lower the decode of a 200% window on another screen.
    /// </summary>
    public const double MaxThumbnailDpi = 2.0;

    /// <summary>Decoded thumbnails stay under this budget; the visible crop is tiny, so a huge panorama must not decode huge.</summary>
    private const long MaxThumbnailPixels = 2_000_000;

    /// <summary>Guards the decoder against absurd dimensions a small, highly compressed file can claim.</summary>
    private const long MaxSourcePixels = 80_000_000;

    public static string StagingDirectory { get; set; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HarnessHub", "composer");

    public static Task<ComposerAttachmentPayload> ReadFileAsync(string path, double dpiScale = MaxThumbnailDpi) =>
        Task.Run(() => ReadFile(path, dpiScale));

    /// <summary>A picture that only exists on the clipboard (or a dragged bitmap): encoded bytes, staged to disk.</summary>
    public static Task<ComposerAttachmentPayload> StageImageAsync(byte[] bytes, string name, double dpiScale = MaxThumbnailDpi) =>
        Task.Run(() =>
        {
            Check(bytes.LongLength);
            return Stage(name, null, dpiScale, stream => stream.Write(bytes), pastedImage: true);
        });

    /// <summary>A frozen bitmap (e.g. a screenshot copied as DIB), encoded to PNG off the Dispatcher.</summary>
    public static Task<ComposerAttachmentPayload> StageBitmapAsync(BitmapSource frozen, string name, double dpiScale = MaxThumbnailDpi) =>
        Task.Run(() =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(NormalizeClipboardBitmap(frozen)));
            return Stage(name, null, dpiScale, encoder.Save, pastedImage: true);
        });

    // Some screenshot tools supply BGRX through CF_BITMAP. WPF can expose the unused zero
    // byte as alpha, so encoding directly makes the entire screenshot transparent. Read raw
    // pixels before any premultiplied conversion can discard the colors. Never rewrite PNGs.
    private static BitmapSource NormalizeClipboardBitmap(BitmapSource source)
    {
        if (source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32) return source;
        int width = source.PixelWidth, height = source.PixelHeight;
        if ((long)width * height > MaxSourcePixels) return source;

        // Avoid a full-size pixel buffer for ordinary opaque screenshots.
        var first = new int[1];
        source.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), first, 4, 0);
        if ((first[0] >>> 24) != 0) return source;

        var pixels = new int[width * height];
        source.CopyPixels(pixels, width * 4, 0);
        var hasColor = false;
        foreach (var pixel in pixels)
        {
            if ((pixel >>> 24) != 0) return source;
            hasColor |= pixel != 0;
        }

        return hasColor
            ? BitmapSource.Create(width, height, source.DpiX, source.DpiY, PixelFormats.Bgr32, null, pixels, width * 4)
            : source;
    }

    /// <summary>Bytes of an unsent attachment going back into the composer; picture or file is decided by the bytes again.</summary>
    public static Task<ComposerAttachmentPayload> RestageAsync(byte[] bytes, string name, double dpiScale = MaxThumbnailDpi) =>
        Task.Run(() =>
        {
            Check(bytes.LongLength);
            return Stage(name, null, dpiScale, stream => stream.Write(bytes));
        });

    public static string PastedName() => Loc.F("Ui.0032", DateTime.Now);

    private static ComposerAttachmentPayload ReadFile(string path, double dpi)
    {
        try
        {
            if (Directory.Exists(path))
            {
                throw new ComposerAttachmentException(Loc.T("Ui.0033"));
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new ComposerAttachmentException(Loc.T("Ui.0034"));
            }

            Check(info.Length);
            using var file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            Check(file.Length);
            return Stage(info.Name, info.FullName, dpi, destination => file.CopyTo(destination));
        }
        catch (UnauthorizedAccessException)
        {
            throw new ComposerAttachmentException(Loc.T("Ui.0035"));
        }
        catch (IOException)
        {
            throw new ComposerAttachmentException(Loc.T("Ui.0036"));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new ComposerAttachmentException(Loc.T("Ui.0037"));
        }
    }

    private static void Check(long length)
    {
        if (length == 0)
        {
            throw new ComposerAttachmentException(Loc.T("Ui.0038"));
        }

        if (length > MaxBytes)
        {
            throw new ComposerAttachmentException(Loc.F("Ui.0039", FormatSize(length)));
        }
    }

    /// <summary>Thumbnail plus real pixel size; a picture this machine cannot decode still goes as an image.</summary>
    private static (ImageSource? Thumbnail, int? Width, int? Height) Decode(Stream stream, double dpi)
    {
        try
        {
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            int width = frame.PixelWidth, height = frame.PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height > MaxSourcePixels)
            {
                return (null, null, null);
            }

            var (targetWidth, targetHeight) = ThumbnailSize(width, height, dpi);
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            // Pin the short edge: UniformToFill crops the long edge, and WPF truncates the derived dimension, so scaling by
            // the long edge would leave the short edge a pixel under the chip (124 → 123 at 200%).
            if (targetWidth >= targetHeight) image.DecodePixelHeight = targetHeight;
            else image.DecodePixelWidth = targetWidth;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return (image, width, height);
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or ArgumentException or InvalidOperationException or FileFormatException or OverflowException)
        {
            return (null, null, null);
        }
    }

    /// <summary>
    /// Target size for the 62-DIP chip, which draws the picture with UniformToFill: a panorama is cropped horizontally, so its
    /// short edge must cover the box; otherwise a 1419×68 picture decodes to 160×8 and is stretched ~8× (the blur reported
    /// on 2026-11-08). Scale by the window DPI, never enlarge past the source's real pixels, then cap the decoded area.
    /// </summary>
    private static (int Width, int Height) ThumbnailSize(int width, int height, double dpi)
    {
        var box = ThumbnailBoxDip * Math.Clamp(dpi, 1.0, 2.0);
        var cover = Math.Max(box / width, box / height);
        var scale = Math.Min(1.0, cover);
        var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(height * scale));
        var pixels = (long)targetWidth * targetHeight;
        if (pixels > MaxThumbnailPixels)
        {
            var shrink = Math.Sqrt((double)MaxThumbnailPixels / pixels);
            targetWidth = Math.Max(1, (int)Math.Floor(targetWidth * shrink));
            targetHeight = Math.Max(1, (int)Math.Floor(targetHeight * shrink));
            // Clamping the short edge to 1 can push the long edge back over budget (e.g. 3,000,000×1); cap the long edge.
            if ((long)targetWidth * targetHeight > MaxThumbnailPixels)
            {
                if (targetWidth >= targetHeight)
                    targetWidth = (int)Math.Max(1, Math.Min(targetWidth, MaxThumbnailPixels / targetHeight));
                else
                    targetHeight = (int)Math.Max(1, Math.Min(targetHeight, MaxThumbnailPixels / targetWidth));
            }
        }

        return (targetWidth, targetHeight);
    }

    private static int staleSwept;

    private static ComposerAttachmentPayload Stage(string name, string? originalPath, double dpi, Action<Stream> write,
        bool pastedImage = false)
    {
        var directory = StagingDirectory;
        var id = Guid.NewGuid().ToString("N");
        var temporary = System.IO.Path.Combine(directory, id + ".tmp");
        try
        {
            Directory.CreateDirectory(directory);
            if (Interlocked.Exchange(ref staleSwept, 1) == 0) SweepStale(directory);
            string snapshotPath;
            ComposerAttachmentPayload payload;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                write(stream);
                var length = stream.Length;
                Check(length);
                stream.Position = 0;
                var digest = Convert.ToHexStringLower(SHA256.HashData(stream));
                stream.Position = 0;
                Span<byte> header = stackalloc byte[26];
                var sniffed = Sniff(header[..stream.ReadAtLeast(header, header.Length, false)]);
                if (pastedImage && sniffed is null)
                    throw new ComposerAttachmentException(Loc.T("Ui.0040"));

                var extension = sniffed?.Extension ?? FileExtension(name);
                var displayName = CleanName(pastedImage ? System.IO.Path.ChangeExtension(name, extension) : name);
                snapshotPath = System.IO.Path.Combine(directory, id + "." + extension);
                stream.Position = 0;
                var (thumbnail, width, height) = sniffed is null ? (null, null, null) : Decode(stream, dpi);
                payload = new ComposerAttachmentPayload(displayName, originalPath ?? snapshotPath, sniffed is not null,
                    sniffed?.MediaType ?? MediaTypeOf(displayName), length, digest, width, height, thumbnail)
                {
                    SnapshotPath = snapshotPath
                };
            }

            File.Move(temporary, snapshotPath);
            return payload;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ComposerAttachmentException(Loc.T("Ui.0041"));
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string FileExtension(string name) =>
        System.IO.Path.GetExtension(name).TrimStart('.') is { Length: > 0 and <= 16 } extension
        && extension.All(char.IsAsciiLetterOrDigit) ? extension : "bin";

    /// <summary>Keep previews and retries available to this run; clear old snapshot files on a later launch.</summary>
    private static void SweepStale(string directory)
    {
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            try
            {
                if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7)) file.Delete();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // In use or protected: try again next run.
            }
        }
    }

    /// <summary>Same signatures the service accepts as images: PNG, JPEG, GIF, WebP, BMP.</summary>
    internal static (string MediaType, string Extension)? Sniff(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A) return ("image/png", "png");
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ("image/jpeg", "jpg");
        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8'
            && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a') return ("image/gif", "gif");
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') return ("image/webp", "webp");
        if (bytes.Length >= 26 && bytes[0] == 'B' && bytes[1] == 'M') return ("image/bmp", "bmp");
        return null;
    }

    /// <summary>File names stay readable but within the service's 200-character limit, keeping the extension.</summary>
    internal static string CleanName(string name)
    {
        var cleaned = new string(name.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "attachment";
        if (cleaned.Length <= MaxNameLength) return cleaned;
        var extension = System.IO.Path.GetExtension(cleaned);
        if (extension.Length > 16) extension = string.Empty;
        return cleaned[..(MaxNameLength - extension.Length)] + extension;
    }

    /// <summary>A hint only; the service keeps a safe generic type for anything it does not know.</summary>
    internal static string MediaTypeOf(string name) => System.IO.Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html",
        ".hhweb" => WebArtifactPackage.MediaType,
        ".txt" or ".log" or ".md" => "text/plain",
        ".json" => "application/json",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".csv" => "text/csv",
        _ => "application/octet-stream"
    };

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB"
    };
}
