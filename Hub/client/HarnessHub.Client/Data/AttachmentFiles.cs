using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Data.Connection;

namespace HarnessHub.Client.Data;

/// <summary>
/// Message attachments (acp-participation §16). The service stores them; the client maps a
/// <c>storage_ref</c> (<c>attachments/&lt;sha256&gt;.&lt;ext&gt;</c>) to a file in its own cache, fetches the
/// bytes from the service on first use (checked against the hash, so a cached file is valid for any server)
/// and decodes image previews off the Dispatcher. It never fetches anything from a Harness or follows a
/// path a message merely mentions, and never reads the service's data directory.
/// Normal pictures keep their source pixels; only genuinely oversized images get a bounded preview.
/// </summary>
public sealed partial class AttachmentFiles
{
    /// <summary>Decode full pixels up to this area; beyond it a preview is generated.</summary>
    public const int MaxSourcePixels = 16_000_000;

    /// <summary>No source side is decoded beyond this; very long panoramas stay bounded.</summary>
    public const int MaxSourceSide = 8192;

    /// <summary>Estimated decoded bytes kept across message images; older specs are evicted first.</summary>
    public const long CacheBudgetBytes = 64L * 1024 * 1024;

    private static readonly BoundedImageCache LocalCache = new(CacheBudgetBytes);

    /// <summary>Matches the service's inline attachment limit; a larger answer is not one of ours.</summary>
    private const int MaxBytes = 10 * 1024 * 1024;

    private readonly string directory;
    private readonly IRemoteFiles? remote;
    private readonly BoundedImageCache cache;
    private readonly ConcurrentDictionary<string, Task<string?>> downloads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files already under <c>&lt;dataDirectory&gt;/attachments</c>, nothing fetched (in-memory checks).</summary>
    public AttachmentFiles(string dataDirectory) : this(dataDirectory, CacheBudgetBytes)
    {
    }

    /// <summary>Test seam: a tiny budget exercises eviction without decoding real large images.</summary>
    internal AttachmentFiles(string dataDirectory, long cacheBudget)
    {
        directory = Path.Combine(dataDirectory, "attachments");
        cache = new BoundedImageCache(cacheBudget);
    }

    /// <summary>
    /// The desktop client: a cache in the client's directory, filled from the service (fetched files are
    /// checked against their hash, then decoded through the same bounded image cache).
    /// </summary>
    public AttachmentFiles(string clientDirectory, IRemoteFiles remote)
    {
        directory = ClientDataPaths.AttachmentCache(clientDirectory);
        cache = new BoundedImageCache(CacheBudgetBytes);
        this.remote = remote;
    }

    internal int CachedImageCount => cache.Count;

    internal long CachedImageBytes => cache.Bytes;

    [GeneratedRegex("^attachments/([0-9a-f]{64})\\.([a-z0-9]{1,10})$", RegexOptions.CultureInvariant)]
    private static partial Regex RefPattern();

    [GeneratedRegex("^([0-9a-f]{64})\\.([a-z0-9]{1,10})$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();

    /// <summary>The cache file for a stored ref (it may not be fetched yet), or null when the ref is not one the service writes.</summary>
    public string? Resolve(string? storageRef)
    {
        if (storageRef is null || RefPattern().Match(storageRef) is not { Success: true } match)
        {
            return null;
        }

        return Path.Combine(directory, $"{match.Groups[1].Value}.{match.Groups[2].Value}");
    }

    /// <summary>
    /// The file on disk, fetching it from the service first when it is not cached yet; null when it cannot be
    /// had (offline, gone, or the bytes do not match the hash). A failed fetch is tried again next time.
    /// </summary>
    public Task<string?> EnsureLocalAsync(string fullPath)
    {
        if (File.Exists(fullPath))
        {
            return Task.FromResult<string?>(fullPath);
        }

        if (remote is null || !IsCacheFile(fullPath, out _))
        {
            return Task.FromResult<string?>(null);
        }

        var task = downloads.GetOrAdd(fullPath, path => Task.Run(() => DownloadAsync(path)));
        return ForgetFailureAsync(fullPath, task);
    }

    private async Task<string?> ForgetFailureAsync(string fullPath, Task<string?> task)
    {
        string? result = null;
        try
        {
            result = await task;
            return result;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (result is null)
            {
                downloads.TryRemove(new KeyValuePair<string, Task<string?>>(fullPath, task));
            }
        }
    }

    private async Task<string?> DownloadAsync(string fullPath)
    {
        if (!IsCacheFile(fullPath, out var match))
        {
            return null;
        }

        var hash = match.Groups[1].Value;
        var storageRef = $"attachments/{hash}.{match.Groups[2].Value}";
        var bytes = await remote!.DownloadAttachmentAsync(null, storageRef, CancellationToken.None);
        if (bytes.Length == 0 || bytes.Length > MaxBytes ||
            !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), hash, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes);
                File.Move(temporary, fullPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(fullPath))
            {
                // Fetched twice at once; the content is identical.
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }

            return fullPath;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool IsCacheFile(string fullPath, out Match match)
    {
        match = FileNamePattern().Match(Path.GetFileName(fullPath));
        return match.Success &&
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(fullPath)), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A frozen image for one display budget. The cache key includes the target size so a narrow
    /// window's preview is not reused by a wide/high-DPI window forever. A file not fetched yet is
    /// downloaded first; a failed fetch (offline, gone, hash mismatch) is not cached, so a later
    /// call tries again once the service is reachable.
    /// </summary>
    public Task<ImageSource?> LoadImageAsync(string fullPath, int maxWidth, int maxHeight) =>
        remote is not null && !File.Exists(fullPath)
            ? LoadRemoteImageAsync(fullPath, maxWidth, maxHeight)
            : cache.GetOrAdd(fullPath, maxWidth, maxHeight, () => Task.Run(() => Decode(fullPath, maxWidth, maxHeight)));

    private async Task<ImageSource?> LoadRemoteImageAsync(string fullPath, int maxWidth, int maxHeight)
    {
        if (await EnsureLocalAsync(fullPath).ConfigureAwait(false) is null)
        {
            return null;
        }

        return await cache.GetOrAdd(fullPath, maxWidth, maxHeight, () => Task.Run(() => Decode(fullPath, maxWidth, maxHeight))).ConfigureAwait(false);
    }

    /// <summary>The same display decode for a local file outside the store (a picture the user just sent).</summary>
    public static Task<ImageSource?> LoadLocalImageAsync(string fullPath, int maxWidth, int maxHeight) =>
        LocalCache.GetOrAdd(fullPath, maxWidth, maxHeight, () => Task.Run(() => Decode(fullPath, maxWidth, maxHeight)));

    private static ImageSource? Decode(string path, int maxWidth, int maxHeight)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var pixelWidth = frame.PixelWidth;
            var pixelHeight = frame.PixelHeight;
            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                return null;
            }

            var width = pixelWidth;
            var height = pixelHeight;
            var scale = 1d;
            var pixels = (long)pixelWidth * pixelHeight;
            if (pixels > MaxSourcePixels)
            {
                scale = Math.Min(scale, Math.Sqrt((double)MaxSourcePixels / pixels));
            }

            var longest = Math.Max(pixelWidth, pixelHeight);
            if (longest > MaxSourceSide)
            {
                scale = Math.Min(scale, (double)MaxSourceSide / longest);
            }

            // A huge file also gets a display-bounded preview; normal pictures stay at source pixels.
            if (scale < 1d || pixels > MaxSourcePixels)
            {
                var displayScale = Math.Min((double)Math.Max(1, maxWidth) / pixelWidth, (double)Math.Max(1, maxHeight) / pixelHeight);
                if (displayScale < scale)
                {
                    scale = Math.Min(scale, displayScale);
                }
            }

            if (scale < 1d)
            {
                width = Math.Max(1, (int)Math.Round(pixelWidth * scale));
                height = Math.Max(1, (int)Math.Round(pixelHeight * scale));
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = stream;
            if (width != pixelWidth || height != pixelHeight)
            {
                // Both dimensions must be bounded: DecodePixelWidth alone still decodes a
                // 1×50000 panorama at full height. The pair keeps the source aspect ratio.
                image.DecodePixelWidth = width;
                image.DecodePixelHeight = height;
            }

            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Bounded task cache keyed by (path, display budget). Entries are added before the decode
    /// completes so concurrent readers share one decode; estimated decoded bytes evict the oldest
    /// completed entries once the budget is exceeded.
    /// </summary>
    private sealed class BoundedImageCache(long budget)
    {
        private readonly object gate = new();
        private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> order = new();
        private long bytes;

        public int Count { get { lock (gate) return entries.Count; } }
        public long Bytes { get { lock (gate) return bytes; } }

        public Task<ImageSource?> GetOrAdd(string path, int maxWidth, int maxHeight, Func<Task<ImageSource?>> factory)
        {
            var key = $"{path}|{Math.Max(1, maxWidth)}x{Math.Max(1, maxHeight)}";
            Entry entry;
            lock (gate)
            {
                if (entries.TryGetValue(key, out entry!))
                {
                    return entry.Task;
                }

                entry = new Entry(factory());
                entries[key] = entry;
                order.Enqueue(key);
            }

            _ = entry.Task.ContinueWith(task =>
            {
                if (task.Status != TaskStatus.RanToCompletion || task.Result is not BitmapSource image)
                {
                    return;
                }

                var estimate = (long)image.PixelWidth * image.PixelHeight * 4;
                lock (gate)
                {
                    if (!entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
                    {
                        return;
                    }

                    entry.Bytes = estimate;
                    bytes += estimate;
                    while (bytes > budget && order.Count > 0)
                    {
                        var oldest = order.Dequeue();
                        if (!entries.TryGetValue(oldest, out var stale))
                        {
                            continue;
                        }

                        if (ReferenceEquals(stale, entry))
                        {
                            // A later completion can make the current entry the oldest. Re-queue it
                            // and evict the other completed entries; if it is the only entry, keep it
                            // (one image may exceed the budget) instead of leaving an un-evictable key.
                            if (order.Count == 0)
                            {
                                order.Enqueue(oldest);
                                break;
                            }

                            order.Enqueue(oldest);
                            continue;
                        }

                        entries.Remove(oldest);
                        bytes -= stale.Bytes;
                    }
                }
            }, TaskScheduler.Default);

            return entry.Task;
        }

        private sealed class Entry(Task<ImageSource?> task)
        {
            public Task<ImageSource?> Task { get; } = task;
            public long Bytes { get; set; }
        }
    }
}
