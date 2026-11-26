using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Preview;

/// <summary>
/// View-owned, transient observation of the currently shown conversation branch. It never adds frames or
/// source to message history; the chat view enables polling only while visible and capability-negotiated.
/// </summary>
public sealed class LiveWebDraftsViewModel : ObservableObject
{
    public const int MaxVisibleCards = 2;
    private const int MaxFrameBytes = 768 * 1024;
    private const int MaxSourceCharacters = 64 * 1024;
    private readonly ObservableCollection<LiveWebDraftCardViewModel> cards = [];
    private Scope? scope;
    private int additionalDraftCount;
    private bool isExpanded = true;

    private sealed class Scope
    {
        private readonly CancellationTokenSource cancellation = new();
        public Scope(IBrowserPreviewSource source, Guid project, Guid branch)
        {
            Source = source;
            Project = project;
            Branch = branch;
            Generation = source.Generation;
            Token = cancellation.Token;
        }
        public IBrowserPreviewSource Source { get; }
        public Guid Project { get; }
        public Guid Branch { get; }
        public long Generation { get; }
        public CancellationToken Token { get; }
        public bool Refreshing { get; set; }
        public void Cancel() { cancellation.Cancel(); cancellation.Dispose(); }
    }

    private sealed record DecodedFrame(BitmapSource? Image, bool Failed);

    public LiveWebDraftsViewModel()
    {
        Cards = new ReadOnlyObservableCollection<LiveWebDraftCardViewModel>(cards);
        ToggleExpandedCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
    }

    public ReadOnlyObservableCollection<LiveWebDraftCardViewModel> Cards { get; }
    public bool HasCards => cards.Count > 0;
    public bool HasAdditionalDrafts => additionalDraftCount > 0;
    public string AdditionalDraftsText => $"另有 {additionalDraftCount} 个草稿，最多同时展示 {MaxVisibleCards} 个";
    public string HeaderText => $"网页编辑中 · {cards.Count + additionalDraftCount}";
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (SetProperty(ref isExpanded, value)) OnPropertyChanged(nameof(ToggleExpandedText));
        }
    }
    public string ToggleExpandedText => IsExpanded ? "收起" : "展开";
    public ICommand ToggleExpandedCommand { get; }

    /// <returns>True when a new scope was installed, so the view can immediately refresh it.</returns>
    internal bool SetScope(IBrowserPreviewSource source, Guid projectId, Guid branchId)
    {
        if (projectId == Guid.Empty || branchId == Guid.Empty) { ClearScope(); return false; }
        if (scope is { } current && ReferenceEquals(current.Source.ScopeIdentity, source.ScopeIdentity)
            && current.Generation == source.Generation && current.Project == projectId && current.Branch == branchId)
            return false;
        ClearScope();
        scope = new Scope(source, projectId, branchId);
        return true;
    }

    internal void ClearScope()
    {
        if (scope is null && cards.Count == 0 && additionalDraftCount == 0 && IsExpanded) return;
        var old = scope;
        scope = null;
        old?.Cancel();
        ClearCards();
        IsExpanded = true;
    }

    private bool IsCurrent(Scope expected)
    {
        if (!ReferenceEquals(scope, expected) || expected.Token.IsCancellationRequested) return false;
        if (expected.Source.Generation == expected.Generation) return true;
        ClearScope(); // Never retain another connection generation's frame or source.
        return false;
    }

    internal async Task RefreshAsync()
    {
        if (scope is not { } current || !IsCurrent(current) || current.Refreshing) return;
        current.Refreshing = true;
        try
        {
            IReadOnlyList<BrowserPreviewView> rows;
            try
            {
                rows = await current.Source.ListAsync(current.Project, current.Branch, current.Token);
            }
            catch (Exception)
            {
                // A failed authoritative list cannot establish that old previews remain visible/authorized.
                if (IsCurrent(current)) ClearCards();
                return;
            }
            if (!IsCurrent(current)) return;
            var eligible = rows.Where(row => row.Kind == "web-draft" && row.BranchId == current.Branch
                    && row.PreviewId != Guid.Empty && row.Sequence > 0)
                .GroupBy(row => row.PreviewId).Select(group => group.OrderByDescending(row => row.Sequence).First())
                .ToDictionary(row => row.PreviewId);
            UpdateCards(eligible);

            // At most two reads per tick, and only for a newly reported sequence. Stable card instances
            // preserve each user's interface/source selection and avoid reordering when friends alternate edits.
            foreach (var card in cards.ToArray())
            {
                if (!IsCurrent(current)) return;
                if (card.Metadata.Sequence <= card.ReadSequence) continue;
                BrowserPreviewFrameView? frame;
                try
                {
                    frame = await current.Source.ReadAsync(current.Project, current.Branch, card.PreviewId,
                        card.ReadSequence, current.Token);
                }
                catch (Exception)
                {
                    if (!IsCurrent(current)) return;
                    card.MarkReadUnavailable();
                    continue;
                }
                if (!IsCurrent(current)) return;
                if (frame is null)
                {
                    // A close/expiry can race the list and its payload read.
                    RemoveCard(card);
                    continue;
                }
                if (frame.Preview.Kind != "web-draft" || frame.Preview.BranchId != current.Branch
                    || frame.Preview.PreviewId != card.PreviewId || !card.SameOwner(frame.Preview))
                {
                    RemoveCard(card);
                    continue;
                }
                if (frame.Preview.Sequence <= card.ReadSequence) continue;

                var decoded = frame.FrameBase64 is { Length: > 0 }
                    ? await Task.Run(() => Decode(frame), current.Token)
                    : new DecodedFrame(null, frame.Preview.Width != 0 || frame.Preview.Height != 0);
                if (!IsCurrent(current)) return;
                var sourceText = frame.SourceText;
                var truncated = frame.SourceTruncated;
                if (sourceText is { Length: > MaxSourceCharacters })
                {
                    var count = MaxSourceCharacters;
                    if (char.IsHighSurrogate(sourceText[count - 1])) count--;
                    sourceText = sourceText[..count];
                    truncated = true;
                }
                card.ApplySnapshot(frame.Preview, decoded.Image, sourceText, truncated, decoded.Failed);
            }
        }
        catch (Exception)
        {
            if (IsCurrent(current)) ClearCards();
        }
        finally { current.Refreshing = false; }
    }

    private void UpdateCards(Dictionary<Guid, BrowserPreviewView> eligible)
    {
        var hadCards = HasCards;
        foreach (var card in cards.ToArray())
        {
            if (!eligible.TryGetValue(card.PreviewId, out var row) || !card.SameOwner(row))
            {
                RemoveCard(card);
                continue;
            }
            card.UpdateMetadata(row);
        }
        var displayed = cards.Select(card => card.PreviewId).ToHashSet();
        foreach (var row in eligible.Values.Where(row => !displayed.Contains(row.PreviewId))
            .OrderByDescending(row => row.UpdatedAt).ThenBy(row => row.PreviewId).Take(MaxVisibleCards - cards.Count))
            cards.Add(new LiveWebDraftCardViewModel(row));
        additionalDraftCount = Math.Max(0, eligible.Count - cards.Count);
        if (!hadCards && HasCards) IsExpanded = true;
        RaiseSummary();
    }

    private void RemoveCard(LiveWebDraftCardViewModel card)
    {
        card.ReleasePayload();
        cards.Remove(card);
        RaiseSummary();
    }

    private void ClearCards()
    {
        foreach (var card in cards) card.ReleasePayload();
        cards.Clear();
        additionalDraftCount = 0;
        RaiseSummary();
    }

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(HasCards));
        OnPropertyChanged(nameof(HasAdditionalDrafts));
        OnPropertyChanged(nameof(AdditionalDraftsText));
        OnPropertyChanged(nameof(HeaderText));
    }

    private static DecodedFrame Decode(BrowserPreviewFrameView frame)
    {
        if (frame.FrameType is not ("image/png" or "image/jpeg")
            || frame.Preview.Width is < 1 or > 1920 || frame.Preview.Height is < 1 or > 1080
            || frame.FrameBase64 is not { Length: > 0 } encoded || encoded.Length > ((MaxFrameBytes + 2) / 3) * 4)
            return new(null, true);
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            if (bytes.Length > MaxFrameBytes) return new(null, true);
            using var stream = new MemoryStream(bytes, writable: false);
            var image = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (image.PixelWidth != frame.Preview.Width || image.PixelHeight != frame.Preview.Height) return new(null, true);
            image.Freeze();
            return new(image, false);
        }
        catch (Exception) // An unreadable frame does not hide an independently supplied source snapshot.
        {
            return new(null, true);
        }
    }
}

/// <summary>One editable webpage snapshot: decoded image and plain selectable source, never live HTML execution.</summary>
public sealed class LiveWebDraftCardViewModel : ObservableObject
{
    private BitmapSource? frameImage;
    private string? sourceText;
    private bool sourceTruncated;
    private bool frameFailed;
    private bool readUnavailable;
    private bool showSource;

    internal LiveWebDraftCardViewModel(BrowserPreviewView metadata) => Metadata = metadata;
    internal BrowserPreviewView Metadata { get; private set; }
    internal long ReadSequence { get; private set; }
    public Guid PreviewId => Metadata.PreviewId;
    public string AgentTitle => $"{Metadata.AgentName} · {Metadata.Title}";
    public string Entry => Metadata.Entry;
    public string HeaderTooltip => $"{AgentTitle}\n{Entry}";
    public string UpdatedText => $"更新于 {Metadata.UpdatedAt.ToLocalTime():HH:mm:ss}";
    public string StatusText => readUnavailable ? "暂时无法读取草稿"
        : Metadata.Sequence > ReadSequence ? "正在同步最新草稿"
        : frameFailed ? "编辑中 · 界面读取失败"
        : frameImage is null ? "编辑中 · 等待渲染" : "编辑中";
    public string AccessibleName => $"{AgentTitle}，{StatusText}，{UpdatedText}";
    public string ToggleGroup => $"web-draft-{PreviewId:N}";
    public BitmapSource? FrameImage => frameImage;
    public string SourceText => sourceText ?? string.Empty;
    public bool SourceTruncated => sourceTruncated;
    public bool IsFrameView
    {
        get => !showSource;
        set { if (value) IsSourceView = false; }
    }
    public bool IsSourceView
    {
        get => showSource;
        set
        {
            if (SetProperty(ref showSource, value)) RaiseView();
        }
    }
    public bool ShowFrame => !showSource && frameImage is not null;
    public bool ShowFramePlaceholder => !showSource && frameImage is null;
    public bool ShowSource => showSource && !string.IsNullOrEmpty(sourceText);
    public bool ShowSourcePlaceholder => showSource && string.IsNullOrEmpty(sourceText);
    public bool ShowTruncatedNotice => showSource && sourceTruncated;
    public string FramePlaceholder => readUnavailable ? "暂时无法读取网页草稿，等待好友的下一次更新。"
        : frameFailed ? "这一版本的界面帧不可读，可以切换到源码查看。"
        : Metadata.Width > 0 && Metadata.Sequence > ReadSequence ? "正在同步最新界面…"
        : sourceText is not null ? "源码已同步，等待好友渲染界面。" : "等待好友上报渲染界面…";
    public string SourcePlaceholder => readUnavailable ? "暂时无法读取源码。"
        : Metadata.Sequence > ReadSequence ? "正在同步源码…"
        : sourceText is null ? "好友暂未上报源码。" : "当前源码为空。";

    internal bool SameOwner(BrowserPreviewView view) => view.MembershipId == Metadata.MembershipId
        && view.AgentId == Metadata.AgentId;

    internal void UpdateMetadata(BrowserPreviewView view)
    {
        if (view.Sequence < Metadata.Sequence) return;
        if (view == Metadata) return;
        Metadata = view;
        // Source-only updates must not display a previous revision's image as the current one.
        if (view.Width == 0 || view.Height == 0) frameImage = null;
        RaiseSnapshot();
    }

    internal void ApplySnapshot(BrowserPreviewView view, BitmapSource? image, string? source, bool truncated, bool failed)
    {
        if (view.Sequence <= ReadSequence || view.Sequence < Metadata.Sequence) return;
        Metadata = view;
        ReadSequence = view.Sequence;
        frameImage = image;
        sourceText = source;
        sourceTruncated = truncated;
        frameFailed = failed;
        readUnavailable = false;
        RaiseSnapshot();
    }

    internal void MarkReadUnavailable()
    {
        readUnavailable = true;
        ReleasePayload();
    }

    internal void ReleasePayload()
    {
        frameImage = null;
        sourceText = null;
        sourceTruncated = false;
        frameFailed = false;
        RaiseSnapshot();
    }

    private void RaiseSnapshot()
    {
        foreach (var name in new[] { nameof(AgentTitle), nameof(Entry), nameof(HeaderTooltip), nameof(UpdatedText),
            nameof(StatusText), nameof(AccessibleName), nameof(FrameImage), nameof(SourceText), nameof(SourceTruncated),
            nameof(FramePlaceholder), nameof(SourcePlaceholder) }) OnPropertyChanged(name);
        RaiseView();
    }

    private void RaiseView()
    {
        foreach (var name in new[] { nameof(IsFrameView), nameof(IsSourceView), nameof(ShowFrame), nameof(ShowFramePlaceholder),
            nameof(ShowSource), nameof(ShowSourcePlaceholder), nameof(ShowTruncatedNotice) }) OnPropertyChanged(name);
    }
}
