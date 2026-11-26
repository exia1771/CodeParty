using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.ViewModels.Chat;

public enum ComposerAttachmentState
{
    Reading,
    Ready,
    Failed
}

/// <summary>The same local bytes are used for delivery, a retry, or restoration to the composer.</summary>
public sealed class OutgoingAttachment
{
    private readonly ComposerAttachmentPayload? snapshot;
    private readonly byte[]? bytes;

    public OutgoingAttachment(string name, string mediaType, bool isImage, byte[] bytes)
    {
        Name = name;
        MediaType = mediaType;
        IsImage = isImage;
        this.bytes = bytes;
        ByteSize = bytes.LongLength;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal OutgoingAttachment(ComposerAttachmentPayload snapshot)
    {
        Name = snapshot.Name;
        MediaType = snapshot.MediaType;
        IsImage = snapshot.IsImage;
        ByteSize = snapshot.ByteSize;
        Sha256 = snapshot.Sha256;
        this.snapshot = snapshot;
    }

    public string Name { get; }
    public string MediaType { get; }
    public bool IsImage { get; }
    public long ByteSize { get; }
    internal string Sha256 { get; }

    internal Stream OpenRead()
    {
        if (snapshot is null) return new MemoryStream(bytes!, writable: false);
        FileStream? stream = null;
        try
        {
            stream = new FileStream(snapshot.SnapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length == ByteSize) return stream;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

        stream?.Dispose();
        throw InvalidSnapshot();
    }

    internal string EncodeInline()
    {
        using var stream = OpenRead();
        var content = new byte[checked((int)ByteSize)];
        stream.ReadExactly(content);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(content)), Sha256, StringComparison.Ordinal))
            throw InvalidSnapshot();
        return Convert.ToBase64String(content);
    }

    internal Task<ComposerAttachmentPayload> RestoreAsync() => snapshot is { } saved
        ? Task.FromResult(saved with { Path = saved.SnapshotPath })
        : ComposerAttachmentReader.RestageAsync(bytes!, Name, ComposerAttachmentReader.MaxThumbnailDpi);

    private static ComposerAttachmentException InvalidSnapshot() => new("附件快照已变化或无法读取，请移除后重新添加");
}

/// <summary>
/// One picture or file waiting in the composer. Pictures show a thumbnail inside the input box; other
/// files show as a link-style chip. Reading happens off the Dispatcher; a chip that cannot be sent stays
/// visible with its reason until the user removes it, so nothing is dropped silently.
/// </summary>
public sealed class ComposerAttachmentViewModel : ObservableObject
{
    private ComposerAttachmentState state = ComposerAttachmentState.Reading;
    private ComposerAttachmentPayload? payload;
    private string? error;

    internal ComposerAttachmentViewModel(string name, bool looksLikeImage, Action<ComposerAttachmentViewModel> remove)
    {
        Name = name;
        IsImage = looksLikeImage;
        RemoveCommand = new RelayCommand(() => remove(this));
        OpenCommand = new RelayCommand(() => WorkspaceIndex.OpenWithDefaultApp(payload!.Path), () => payload is not null);
        RevealCommand = new RelayCommand(() => WorkspaceIndex.RevealInExplorer(payload!.Path), () => payload is not null);
    }

    public string Name { get; private set; }

    /// <summary>Picture chip (thumbnail) or file chip (link look). Decided by the bytes once read.</summary>
    public bool IsImage { get; private set; }

    public bool IsFile => !IsImage;

    public ComposerAttachmentState State
    {
        get => state;
        private set
        {
            if (SetProperty(ref state, value))
            {
                OnPropertyChanged(nameof(IsReading));
                OnPropertyChanged(nameof(IsReady));
                OnPropertyChanged(nameof(IsFailed));
                OnPropertyChanged(nameof(AccessibleName));
                OnPropertyChanged(nameof(Tooltip));
                OnPropertyChanged(nameof(DetailText));
            }
        }
    }

    public bool IsReading => State == ComposerAttachmentState.Reading;

    public bool IsReady => State == ComposerAttachmentState.Ready;

    public bool IsFailed => State == ComposerAttachmentState.Failed;

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public ImageSource? Thumbnail => payload?.Thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    public long ByteSize => payload?.ByteSize ?? 0;

    public string? FullPath => payload?.Path;

    public string DetailText => State switch
    {
        ComposerAttachmentState.Reading => "读取中…",
        ComposerAttachmentState.Failed => Error ?? "无法添加",
        _ => payload is { Width: { } w, Height: { } h } ? $"{w} × {h} · {ComposerAttachmentReader.FormatSize(ByteSize)}" : ComposerAttachmentReader.FormatSize(ByteSize)
    };

    public string Tooltip => State switch
    {
        ComposerAttachmentState.Failed => $"{Name}\n不能发送：{Error}\n按 Delete 或点 × 移除",
        ComposerAttachmentState.Reading => $"{Name}\n读取中…",
        _ => $"{Name} · {DetailText}\n点击用默认程序打开；Delete 移除"
    };

    public string AccessibleName => (IsImage ? "待发送图片 " : "待发送文件 ") + Name + State switch
    {
        ComposerAttachmentState.Reading => "，读取中",
        ComposerAttachmentState.Failed => $"，不能发送：{Error}。按 Delete 移除",
        _ => $"，{DetailText}。按 Enter 打开，Delete 移除"
    };

    public ICommand RemoveCommand { get; }

    public ICommand OpenCommand { get; }

    public ICommand RevealCommand { get; }

    internal ComposerAttachmentPayload? Payload => payload;

    internal void Complete(ComposerAttachmentPayload read)
    {
        payload = read;
        Name = read.Name;
        IsImage = read.IsImage;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(IsImage));
        OnPropertyChanged(nameof(IsFile));
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(ByteSize));
        OnPropertyChanged(nameof(FullPath));
        State = ComposerAttachmentState.Ready;
        CommandManager.InvalidateRequerySuggested();
    }

    internal void Fail(string reason)
    {
        Error = reason;
        State = ComposerAttachmentState.Failed;
    }

    /// <summary>The local bubble previews the same bytes that will be sent.</summary>
    internal MessageAttachmentViewModel ToMessageAttachment() => new(
        IsImage ? "image" : "file", Name, payload!.MediaType, ByteSize, payload.Width, payload.Height, payload.SnapshotPath, null)
    {
        Preview = payload.Thumbnail
    };

    internal OutgoingAttachment ToOutgoing() => new(payload!);
}

/// <summary>
/// The pictures and files waiting in one conversation's composer (kept per conversation, like its draft).
/// Paste, drop and the attach button all come here; the effective count comes from the service's
/// <c>Meta.Limits.AttachmentsPerMessage</c> (legacy services: 4, this build's hard ceiling: 12), and
/// each item is ≤ 10 MB.
/// </summary>
public sealed class ComposerAttachmentsViewModel : ObservableObject
{
    private string? notice;
    private int maxCount = ComposerAttachmentReader.LegacyMaxCount;

    public ComposerAttachmentsViewModel()
    {
        Items.CollectionChanged += OnItemsChanged;
    }

    public ObservableCollection<ComposerAttachmentViewModel> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    /// <summary>
    /// Effective attachment count for this conversation: the service's published limit clamped to this
    /// build's <see cref="ComposerAttachmentReader.MaxCount"/>. Unconfigured composers keep the legacy 4
    /// until <see cref="ApplyLimit"/> receives the handshake value.
    /// </summary>
    public int MaxCount => maxCount;

    /// <summary>Drop/paste hint bound by the view; follows <see cref="MaxCount"/>.</summary>
    public string DropLimitText =>
        $"一条消息最多 {MaxCount} 个附件，每个不超过 {ComposerAttachmentReader.FormatSize(ComposerAttachmentReader.MaxBytes)}";

    public bool IsReading => Items.Any(item => item.IsReading);

    public bool HasFailures => Items.Any(item => item.IsFailed);

    public bool HasReady => Items.Any(item => item.IsReady);

    /// <summary>Send waits for reading to finish and for unsendable chips to be removed.</summary>
    public bool IsSendable => !IsReading && !HasFailures && Items.Count <= MaxCount;

    /// <summary>Why something was not added, or why sending waits; announced to screen readers.</summary>
    public string? Notice
    {
        get => notice;
        set
        {
            if (SetProperty(ref notice, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    /// <summary>Raised after an item is removed with its index, so the view can move keyboard focus to a neighbour.</summary>
    public event Action<int>? Removed;

    /// <summary>
    /// Applies the connected service's attachment count. A missing/zero value means a service from before
    /// the handshake field existed, so the composer keeps the legacy 4; values above this build's ceiling
    /// are clamped to 12. Called again when the connection generation changes.
    /// </summary>
    public void ApplyLimit(int serviceLimit)
    {
        var effective = serviceLimit <= 0
            ? ComposerAttachmentReader.LegacyMaxCount
            : Math.Min(serviceLimit, ComposerAttachmentReader.MaxCount);
        if (effective == maxCount) return;
        maxCount = effective;
        OnPropertyChanged(nameof(MaxCount));
        OnPropertyChanged(nameof(DropLimitText));
        OnPropertyChanged(nameof(IsSendable));
        if (Items.Count > maxCount)
        {
            Notice = $"已保留全部附件。{DropLimitText}，请移除部分附件或分批发送。";
        }
        else if (!HasFailures && IsAttachmentLimitNotice(Notice))
        {
            // A reconnect can raise the limit again. Both the "not added" and the "kept everything"
            // notices describe the old limit, so neither may survive once every chip is within it.
            Notice = null;
        }

        CommandManager.InvalidateRequerySuggested();
    }

    private static bool IsAttachmentLimitNotice(string? text) =>
        text is not null
        && (text.StartsWith("一条消息最多", StringComparison.Ordinal)
            || text.StartsWith("已保留全部附件", StringComparison.Ordinal));

    /// <summary>
    /// Adds files (paths from a drop, paste or picker). Folders and over-limit items are explained, not dropped silently.
    /// A composer belongs to the conversation, and every window showing that conversation shares it, so a chip is decoded once
    /// at the highest supported DPI (<see cref="ComposerAttachmentReader.MaxThumbnailDpi"/>) rather than at the DPI of whichever
    /// window added it — otherwise a 100% window would leave a 200% window stretching a half-size thumbnail (2026-11-08 review).
    /// </summary>
    public IReadOnlyList<ComposerAttachmentViewModel> AddFiles(IEnumerable<string> paths)
    {
        var added = new List<ComposerAttachmentViewModel>();
        foreach (var path in paths)
        {
            if (!HasRoom())
            {
                break;
            }

            var item = new ComposerAttachmentViewModel(System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path,
                LooksLikeImage(path), Remove);
            Items.Add(item);
            added.Add(item);
            _ = LoadAsync(item, ComposerAttachmentReader.ReadFileAsync(path, ComposerAttachmentReader.MaxThumbnailDpi));
        }

        return added;
    }

    /// <summary>A picture that only exists as encoded bytes (clipboard PNG, dragged image data).</summary>
    public ComposerAttachmentViewModel? AddImageBytes(byte[] bytes, string name)
    {
        if (!HasRoom()) return null;
        var item = new ComposerAttachmentViewModel(name, true, Remove);
        Items.Add(item);
        _ = LoadAsync(item, ComposerAttachmentReader.StageImageAsync(bytes, name, ComposerAttachmentReader.MaxThumbnailDpi));
        return item;
    }

    /// <summary>A bitmap from the clipboard (screenshots); it must already be frozen.</summary>
    public ComposerAttachmentViewModel? AddBitmap(System.Windows.Media.Imaging.BitmapSource frozen, string name)
    {
        if (!HasRoom()) return null;
        var item = new ComposerAttachmentViewModel(name, true, Remove);
        Items.Add(item);
        _ = LoadAsync(item, ComposerAttachmentReader.StageBitmapAsync(frozen, name, ComposerAttachmentReader.MaxThumbnailDpi));
        return item;
    }

    public void Remove(ComposerAttachmentViewModel item)
    {
        var index = Items.IndexOf(item);
        if (index < 0) return;
        Items.RemoveAt(index);
        if (Items.Count <= MaxCount && Notice is not null && !HasFailures)
        {
            Notice = null;
        }

        Removed?.Invoke(index);
    }

    /// <summary>Puts attachments of a message that could not be sent back using their existing snapshots.</summary>
    internal void Restore(IReadOnlyList<OutgoingAttachment> outgoing)
    {
        foreach (var attachment in outgoing)
        {
            var item = new ComposerAttachmentViewModel(attachment.Name, attachment.IsImage, Remove);
            Items.Add(item);
            _ = LoadAsync(item, attachment.RestoreAsync());
        }
        if (Items.Count > MaxCount)
            Notice = $"已保留全部附件。{DropLimitText}，请移除部分附件或分批发送。";
    }

    /// <summary>Hands the ready items to a new message and empties the composer; null when nothing can go yet.</summary>
    internal (IReadOnlyList<OutgoingAttachment> Outgoing, IReadOnlyList<MessageAttachmentViewModel> Shown)? Take()
    {
        if (!IsSendable)
        {
            return null;
        }

        var ready = Items.Where(item => item.IsReady).ToArray();
        Items.Clear();
        Notice = null;
        return (ready.Select(item => item.ToOutgoing()).ToArray(), ready.Select(item => item.ToMessageAttachment()).ToArray());
    }

    /// <summary>Explains why Send is not available yet while attachments are involved.</summary>
    internal void ExplainBlockedSend()
    {
        if (Items.Count > MaxCount) Notice = $"已保留全部附件。{DropLimitText}，请移除部分附件或分批发送。";
        else if (IsReading) Notice = "附件还在读取，稍等再发送";
        else if (HasFailures) Notice = "有附件不能发送，请先移除标红的那一项";
    }

    private bool HasRoom()
    {
        if (Items.Count < MaxCount) return true;
        Notice = $"{DropLimitText}，其余没有添加";
        return false;
    }

    private async Task LoadAsync(ComposerAttachmentViewModel item, Task<ComposerAttachmentPayload> reading)
    {
        try
        {
            item.Complete(await reading.ConfigureAwait(true));
        }
        catch (ComposerAttachmentException exception)
        {
            item.Fail(exception.Message);
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            item.Fail("无法读取");
        }

        RaiseState();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        OnPropertyChanged(nameof(HasItems));
        RaiseState();
    }

    private void RaiseState()
    {
        OnPropertyChanged(nameof(IsReading));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(HasReady));
        OnPropertyChanged(nameof(IsSendable));
        if (IsSendable && Notice is { } text && !text.StartsWith("一条消息最多", StringComparison.Ordinal)) Notice = null;
        CommandManager.InvalidateRequerySuggested();
    }

    private static bool LooksLikeImage(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";
}
