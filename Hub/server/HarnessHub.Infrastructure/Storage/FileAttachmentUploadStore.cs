using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Infrastructure.Storage;

/// <summary>Durable upload manifests and bounded per-item files in this tenant's data directory.</summary>
public sealed class FileAttachmentUploadStore(HarnessHubServerOptions options) : IAttachmentUploadStore
{
    private const int BufferSize = 64 * 1024;
    private readonly string root = Path.Combine(options.ResolveDataDirectory(), "attachment-uploads");
    // A worker owns one tenant data directory. Bounded lock stripes cover restart recovery without
    // retaining one semaphore per manifest.
    private readonly SemaphoreSlim[] locks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();

    public async ValueTask<IAttachmentUploadSlot> LockAsync(Guid uploadId, CancellationToken cancellationToken)
    {
        var gate = locks[(uint)uploadId.GetHashCode() % locks.Length];
        await gate.WaitAsync(cancellationToken);
        return new Slot(root, uploadId, gate);
    }

    public IEnumerable<Guid> ListUploads()
    {
        if (!IsSafeDirectory(root)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(root, "*",
            new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (Guid.TryParseExact(Path.GetFileName(directory), "N", out var id))
                yield return id;
        }
    }

    private static bool IsSafeDirectory(string path) =>
        CheckType(path, FileAttributes.Directory);

    private static bool IsSafeFile(string path) => CheckType(path, 0);

    private static bool CheckType(string path, FileAttributes type)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != type)
                throw Fail.NotFound("Attachment upload");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private sealed class Slot(string root, Guid uploadId, SemaphoreSlim gate) : IAttachmentUploadSlot
    {
        private readonly string directory = Path.Combine(root, uploadId.ToString("N"));
        private bool disposed;

        private bool DirectoryExists() => IsSafeDirectory(root) && IsSafeDirectory(directory);
        private string ManifestPath => Path.Combine(directory, "manifest.json");
        private string ItemPath(int index, bool ready) =>
            Path.Combine(directory, FormattableString.Invariant($"{index}.{(ready ? "ready" : "part")}"));

        public AttachmentUploadManifest? ReadManifest()
        {
            if (!DirectoryExists() || !IsSafeFile(ManifestPath)) return null;
            using var input = File.OpenRead(ManifestPath);
            if (input.Length > BufferSize) throw new IOException("The attachment upload manifest is too large.");
            return JsonSerializer.Deserialize<AttachmentUploadManifest>(input, HarnessJson.Options)
                ?? throw new IOException("The attachment upload manifest could not be read.");
        }

        public void WriteManifest(AttachmentUploadManifest manifest)
        {
            if (!IsSafeDirectory(root)) Directory.CreateDirectory(root);
            if (!DirectoryExists()) Directory.CreateDirectory(directory);
            if (!DirectoryExists()) throw Fail.NotFound("Attachment upload");
            _ = IsSafeFile(ManifestPath);
            var temporary = Path.Combine(directory, "manifest-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, manifest, HarnessJson.Options);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporary, ManifestPath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        public long ReceivedBytes(int index)
        {
            if (!DirectoryExists()) return 0;
            var ready = ItemPath(index, ready: true);
            if (IsSafeFile(ready)) return new FileInfo(ready).Length;
            var partial = ItemPath(index, ready: false);
            return IsSafeFile(partial) ? new FileInfo(partial).Length : 0;
        }

        public bool IsReady(int index) => DirectoryExists() && IsSafeFile(ItemPath(index, ready: true));

        public Stream OpenPartial(int index) => OpenItem(index, ready: false);

        public Stream OpenReady(int index) => OpenItem(index, ready: true);

        private FileStream OpenItem(int index, bool ready)
        {
            if (!DirectoryExists()) throw Fail.NotFound("Attachment upload");
            var path = ItemPath(index, ready);
            if (!IsSafeFile(path) && ready) throw Fail.NotFound("Attachment upload item");
            return new FileStream(path, ready ? FileMode.Open : FileMode.OpenOrCreate,
                ready ? FileAccess.Read : FileAccess.ReadWrite, ready ? FileShare.Read : FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        public void MarkReady(int index)
        {
            if (!DirectoryExists()) throw Fail.NotFound("Attachment upload");
            var partial = ItemPath(index, ready: false);
            var ready = ItemPath(index, ready: true);
            if (!IsSafeFile(partial)) throw Fail.NotFound("Attachment upload item");
            _ = IsSafeFile(ready);
            File.Move(partial, ready);
        }

        public void DiscardPartial(int index) => DiscardItem(index, ready: false);

        public void DiscardBytes(int count)
        {
            for (var index = 0; index < count; index++)
            {
                DiscardItem(index, ready: false);
                DiscardItem(index, ready: true);
            }
        }

        private void DiscardItem(int index, bool ready)
        {
            if (!DirectoryExists()) return;
            var path = ItemPath(index, ready);
            if (IsSafeFile(path)) File.Delete(path);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            gate.Release();
        }
    }
}
