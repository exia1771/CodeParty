using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Preview;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static class LiveWebDraftChecks
{
    private const int Width = 360;
    private const int Height = 200;

    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckDraftCards(screenshots);
        CheckChatScope(screenshots);
        CheckBrowserWindowFilter();
        Console.WriteLine("PASS: live in-chat web draft frames, plain selectable source, source-only placeholder, bounded stable cards, sequence deduplication, branch/generation/visibility cleanup, legacy capability gate and independent Browser Use filtering");
    }

    private static void CheckDraftCards(string? screenshots)
    {
        var source = new SyntheticSource();
        var project = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var otherBranch = Guid.NewGuid();
        var row = Row(branch, "web-draft", "合成网页", 1);
        var browser = Row(branch, "browser", "独立浏览器", 1);
        var foreign = Row(otherBranch, "web-draft", "异分支草稿", 1);
        var png = ImagePng();
        const string firstSource = "<html><main>synthetic first snapshot</main></html>";
        source.Set([row, browser, foreign], Frame(row, png, firstSource), Frame(browser, png), Frame(foreign, png, "foreign"));
        var model = new LiveWebDraftsViewModel();
        Assert(model.SetScope(source, project, branch), "initial draft scope missing");
        Pump(model.RefreshAsync());
        var card = model.Cards.Single();
        Assert(card.PreviewId == row.PreviewId && card.FrameImage is { PixelWidth: Width, PixelHeight: Height }
            && card.IsFrameView && card.StatusText == "编辑中" && source.Reads.Count == 1,
            "default card did not show the actual draft image or read an unrelated preview");

        var view = new LiveWebDraftsView { DataContext = model, Width = 460, MaxHeight = 300 };
        var window = new Window { Content = view, Width = 500, Height = 360, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            Assert(Descendants<Image>(view).Single(image => image.Name == "DraftFrameImage").IsVisible,
                "default interface bitmap was not realized in WPF");
            Save(view, screenshots, "live-web-draft-interface.png");

            var sourceMode = Descendants<RadioButton>(view).Single(button => button.Name == "DraftSourceMode");
            sourceMode.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            sourceMode.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateSource();
            Drain();
            var sourceBox = Descendants<TextBox>(view).Single(box => box.Name == "DraftSourceBox");
            Assert(card.IsSourceView && sourceBox.IsVisible && sourceBox.IsReadOnly && sourceBox.Text == firstSource
                && sourceBox.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto && sourceBox.VerticalScrollBarVisibility == ScrollBarVisibility.Auto,
                "source toggle did not expose selectable, scrollable plain source");
            sourceBox.Select(0, 6);
            Assert(sourceBox.SelectedText == "<html>", "source text cannot be selected");

            var second = row with { Sequence = 2, UpdatedAt = row.UpdatedAt.AddSeconds(1) };
            const string secondSource = "<html><script>/* synthetic text only */</script><main>revision two</main>";
            source.Set([second, browser], Frame(second, png, secondSource, truncated: true), Frame(browser, png));
            Pump(model.RefreshAsync());
            Drain();
            Assert(ReferenceEquals(card, model.Cards.Single()) && card.IsSourceView && sourceBox.Text == secondSource
                && Descendants<TextBlock>(view).Single(text => text.Name == "DraftTruncatedNotice").IsVisible,
                "updating a frame reset the source tab or lost the truncation notice");
            var reads = source.Reads.Count;
            Pump(model.RefreshAsync());
            Assert(source.Reads.Count == reads, "an unchanged sequence fetched the same draft payload again");
            Save(view, screenshots, "live-web-draft-source.png");

            var third = second with { Sequence = 3, Width = 0, Height = 0, UpdatedAt = second.UpdatedAt.AddSeconds(1) };
            source.Set([third], Frame(third, null, "<html>source-only draft</html>"));
            Pump(model.RefreshAsync());
            Assert(card.IsSourceView && card.FrameImage is null && card.SourceText.Contains("source-only", StringComparison.Ordinal)
                && card.StatusText.Contains("等待渲染", StringComparison.Ordinal) && !card.SourceTruncated,
                "source-only update retained the previous revision's frame or lost the selected source tab");
            var frameMode = Descendants<RadioButton>(view).Single(button => button.Name == "DraftFrameMode");
            frameMode.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            frameMode.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateSource();
            Drain();
            Assert(card.IsFrameView && Descendants<TextBlock>(view).Single(text => text.Name == "DraftFramePlaceholder").IsVisible,
                "source-only revision did not make the missing interface explicit");

            var secondCard = Row(branch, "web-draft", "另一个草稿", 1, sourceOnly: true);
            var thirdCard = Row(branch, "web-draft", "超出可见限额", 1, sourceOnly: true);
            source.Set([third, secondCard, thirdCard], Frame(third, null, "current"), Frame(secondCard, null, "two"), Frame(thirdCard, null, "three"));
            Pump(model.RefreshAsync());
            Assert(model.Cards.Count == LiveWebDraftsViewModel.MaxVisibleCards && model.HasAdditionalDrafts && ReferenceEquals(card, model.Cards[0]),
                "visible cards were not bounded/stable when more friends reported drafts");

            // Race a deliberately late payload against a branch switch; even an uncooperative source is fenced.
            var fourth = third with { Sequence = 4 };
            source.Set([fourth], Frame(fourth, null, "late old branch"));
            var held = source.HoldNextRead();
            var oldRefresh = model.RefreshAsync();
            WaitFor(() => held.Started.Task.IsCompleted, "held old-branch source read");
            Assert(model.SetScope(source, project, otherBranch) && model.Cards.Count == 0 && card.SourceText.Length == 0,
                "branch switch did not synchronously release old draft payloads");
            source.Set([foreign], Frame(foreign, png, "new branch"));
            Pump(model.RefreshAsync());
            held.Completion.SetResult(Frame(fourth, null, "late old branch"));
            Pump(oldRefresh);
            Assert(model.Cards.Single().PreviewId == foreign.PreviewId && model.Cards.Single().SourceText == "new branch",
                "late source payload from the old branch entered the new card area");

            var last = model.Cards.Single();
            source.Set([]);
            Pump(model.RefreshAsync());
            Assert(!model.HasCards && last.FrameImage is null && string.IsNullOrEmpty(last.SourceText),
                "closed/expired draft remained visible or retained payload data");
            source.Set([foreign], Frame(foreign, png, "new generation guard"));
            Pump(model.RefreshAsync());
            source.Generation++;
            Pump(model.RefreshAsync());
            Assert(!model.HasCards, "connection generation change did not clear old cards");
        }
        finally { model.ClearScope(); window.Close(); Drain(); }
    }

    private static void CheckChatScope(string? screenshots)
    {
        var source = new SyntheticSource();
        var project = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var nextBranch = Guid.NewGuid();
        var first = Row(branch, "web-draft", "群聊内正在编辑", 1);
        var next = Row(nextBranch, "web-draft", "切换后网页", 1);
        var png = ImagePng();
        source.Set([first], Frame(first, png, "first"));
        var gateway = Gateway(source, supported: true);
        var oldGateway = Gateway(source, supported: false);
        var group = Group(project);
        var groupNext = Group(project);
        var legacy = Group(Guid.NewGuid());
        using var branches = new ConversationBranchesViewModel(gateway, project, group, branch);
        using var nextBranches = new ConversationBranchesViewModel(gateway, project, groupNext, nextBranch);
        using var oldBranches = new ConversationBranchesViewModel(oldGateway, legacy.ProjectId!.Value, legacy, branch);
        group.SetBranches(branches);
        groupNext.SetBranches(nextBranches);
        legacy.SetBranches(oldBranches);
        var originalItemCount = group.Items.Count;
        var originalTimelineCount = group.TimelineItems.Count;
        var fixture = new ChatFixture(group);
        var chat = new ChatView { DataContext = fixture };
        var host = new Window { Content = chat, Width = 1000, Height = 740, ShowActivated = false, ShowInTaskbar = false };
        host.Show();
        try
        {
            WaitFor(() => chat.WebDrafts.Cards.SingleOrDefault()?.FrameImage is not null, "loaded visible chat poll");
            var panel = (LiveWebDraftsView)chat.FindName("WebDraftCardsPanel");
            var reading = (FrameworkElement)chat.FindName("ReadingArea");
            Assert(panel.IsVisible && panel.ActualHeight <= Math.Min(280, reading.ActualHeight * 0.45) + 1
                && Grid.GetRow(panel) == 1 && group.Items.Count == originalItemCount && group.TimelineItems.Count == originalTimelineCount,
                "chat draft area exceeded its height, escaped the reading column or mutated persistent history");
            var latestCard = chat.WebDrafts.Cards.Single();
            Save(chat, screenshots, "live-web-draft-chat.png");
            chat.Visibility = Visibility.Collapsed;
            Drain();
            Assert(!chat.WebDrafts.HasCards && latestCard.FrameImage is null && latestCard.SourceText.Length == 0,
                "hidden chat retained a draft payload");
            Delay(100); // Let any already-dispatched cancellation settle before measuring the stopped timer.
            var readsBefore = source.ListCount;
            Delay(1700);
            Assert(source.ListCount == readsBefore, "hidden chat continued polling live drafts");
            chat.Visibility = Visibility.Visible;
            WaitFor(() => chat.WebDrafts.HasCards, "visible chat resumes polling");
            latestCard = chat.WebDrafts.Cards.Single();
            source.Set([next], Frame(next, png, "next"));
            fixture.SelectedGroup = groupNext;
            Drain();
            Assert(latestCard.FrameImage is null && latestCard.SourceText.Length == 0, "changed conversation retained old card payload");
            WaitFor(() => chat.WebDrafts.Cards.SingleOrDefault()?.PreviewId == next.PreviewId, "new branch draft poll");
            fixture.SelectedGroup = legacy;
            Drain();
            Delay(100);
            readsBefore = source.ListCount;
            Delay(1700);
            Assert(!chat.WebDrafts.HasCards && source.ListCount == readsBefore && !panel.IsVisible,
                "unsupported legacy capability created a card or issued a draft RPC");
        }
        finally { host.Close(); Drain(); }
    }

    private static void CheckBrowserWindowFilter()
    {
        var source = new SyntheticSource();
        var branch = Guid.NewGuid();
        var draft = Row(branch, "web-draft", "只进聊天的草稿", 1);
        var browser = Row(branch, "browser", "真实浏览器", 1);
        var png = ImagePng();
        source.Set([draft, browser], Frame(draft, png, "draft source"), Frame(browser, png));
        var window = BrowserPreviewWindow.OpenWithSource(source, Guid.NewGuid(), branch, "合成会话", autoPoll: false);
        try
        {
            WaitFor(() => window.HasFrameForTest, "standalone browser frame");
            var picker = (ComboBox)window.FindName("PreviewPicker");
            Assert(picker.Items.Count == 1 && source.Reads.All(read => read.Id == browser.PreviewId),
                "standalone Browser Use offered a web-draft item");
            source.Set([draft], Frame(draft, png, "draft source"));
            Pump(window.RefreshNowForTestAsync());
            WaitFor(() => picker.Items.Count == 0 && !window.HasFrameForTest, "browser closed while only draft remains");
            Assert(source.Reads.All(read => read.Id == browser.PreviewId), "standalone observer read a draft source/frame");
        }
        finally { window.Close(); Drain(); }
    }

    private static GroupViewModel Group(Guid project) => new("合成网页群", "", [Colors.CadetBlue, Colors.SteelBlue], [], new NoSends())
    { ProjectId = project };

    private sealed class NoSends : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    private static ServiceGateway Gateway(SyntheticSource source, bool supported)
    {
        var queries = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var events = SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.ListBrowserPreviewsAsync) => source.ListAsync((Guid)args![0]!, (Guid)args[1]!, (CancellationToken)args[2]!),
            nameof(IAdminService.ReadBrowserPreviewAsync) => source.ReadAsync((Guid)args![0]!, (Guid)args[1]!, (Guid)args[2]!, (long)args[3]!, (CancellationToken)args[4]!),
            _ => throw new NotSupportedException(method.Name)
        });
        return new ServiceGateway(queries, commands, admin, events, entries: new MetaEntriesView
        { Http = true, Mcp = true, A2a = false, EventStream = true, ReceiverBrowserPreviews = true, ReceiverWebDrafts = supported });
    }

    private static BrowserPreviewView Row(Guid branch, string kind, string title, long sequence, bool sourceOnly = false) => new()
    {
        Kind = kind, PreviewId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), AgentId = Guid.NewGuid(), AgentName = "合成好友",
        BranchId = branch, Sequence = sequence, Title = title, Entry = "index.html", Action = "snapshot",
        Width = sourceOnly ? 0 : Width, Height = sourceOnly ? 0 : Height, UpdatedAt = DateTimeOffset.UtcNow
    };

    private static BrowserPreviewFrameView Frame(BrowserPreviewView row, string? png, string? source = null, bool truncated = false) =>
        new(row, png is null ? null : "image/png", png) { SourceText = source, SourceTruncated = truncated };

    private static string ImagePng()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.WhiteSmoke, null, new Rect(0, 0, Width, Height));
            dc.DrawRectangle(Brushes.DarkSlateGray, null, new Rect(0, 0, Width, 34));
            dc.DrawRoundedRectangle(Brushes.MediumSeaGreen, null, new Rect(20, 52, 135, 15), 4, 4);
            for (var i = 0; i < 3; i++)
            {
                dc.DrawRoundedRectangle(Brushes.White, new Pen(Brushes.LightGray, 1), new Rect(20 + i * 110, 85, 100, 92), 6, 6);
                dc.DrawRoundedRectangle(Brushes.LightSeaGreen, null, new Rect(31 + i * 110, 98, 78, 28), 4, 4);
                dc.DrawRectangle(Brushes.LightGray, null, new Rect(31 + i * 110, 136, 65, 5));
            }
        }
        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return Convert.ToBase64String(stream.ToArray());
    }

    private sealed class SyntheticSource : IBrowserPreviewSource
    {
        private readonly object gate = new();
        private IReadOnlyList<BrowserPreviewView> rows = [];
        private Dictionary<Guid, BrowserPreviewFrameView> frames = [];
        private HeldRead? held;
        private int listCount;
        public object ScopeIdentity { get; } = new();
        public long Generation { get; set; }
        public int ListCount => Volatile.Read(ref listCount);
        public ConcurrentQueue<(Guid Branch, Guid Id, long After)> Reads { get; } = new();

        public void Set(IReadOnlyList<BrowserPreviewView> next, params BrowserPreviewFrameView[] payloads)
        {
            lock (gate) { rows = next; frames = payloads.ToDictionary(frame => frame.Preview.PreviewId); }
        }
        public HeldRead HoldNextRead() { lock (gate) return held = new HeldRead(); }
        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listCount);
            lock (gate) return Task.FromResult(rows);
        }
        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken)
        {
            Reads.Enqueue((branchId, previewId, afterSequence));
            lock (gate)
            {
                if (held is { } pending) { held = null; pending.Started.SetResult(); return pending.Completion.Task; }
                return Task.FromResult(frames.GetValueOrDefault(previewId) is { } frame && frame.Preview.Sequence > afterSequence ? frame : null);
            }
        }
    }

    private sealed class HeldRead
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<BrowserPreviewFrameView?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Save(FrameworkElement element, string? screenshots, string name)
    {
        if (screenshots is null || element.ActualWidth < 1 || element.ActualHeight < 1) return;
        Directory.CreateDirectory(screenshots);
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(screenshots, name));
        encoder.Save(file);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
    private static void WaitFor(Func<bool> condition, string label)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
        Drain();
        Assert(condition(), "Timed out waiting for " + label);
    }
    private static void Pump(Task task)
    {
        WaitFor(() => task.IsCompleted, "draft async read");
        task.GetAwaiter().GetResult();
        Drain();
    }
    private static void Delay(int milliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
