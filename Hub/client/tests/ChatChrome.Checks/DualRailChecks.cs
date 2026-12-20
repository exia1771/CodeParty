using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class DualRailChecks
{
    public static void Run(string? screenshots)
    {
        CheckBudgets();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var data = Path.Combine(Path.GetTempPath(), "HarnessHub-dual-rail-" + Guid.NewGuid().ToString("N"));
        var model = NewModel(data);
        model.IsRailExpanded = true;
        var window = new MainWindow(model)
        {
            Width = 2560, Height = 840, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic dual rail check"
        };
        try
        {
            window.Show();
            Drain();
            var track = (FrameworkElement)window.FindName("Rail");
            var details = (FrameworkElement)window.FindName("RailDetailsHost");
            var column = (ColumnDefinition)window.FindName("RailDetailColumn");
            var chatColumn = (ColumnDefinition)window.FindName("ChatColumn");
            Assert(Math.Abs(track.ActualWidth - 72) <= 1 && column.ActualWidth >= 260 && details.IsVisible,
                "wide mode must keep a separate 72-DIP track and a docked detail list");
            Assert(chatColumn.ActualWidth >= ShellLayout.ChatWidthBudget(((FrameworkElement)window.FindName("Root")).ActualWidth) - 1,
                "wide layout did not reserve the preferred reading column and its gutters");
            Save(window, screenshots, "dual-rail-wide.png");
            CheckMenuSizes(window, model, details, screenshots);

            model.IsRailExpanded = false;
            Drain();
            Assert(!details.IsVisible && column.ActualWidth < 1 && Math.Abs(track.ActualWidth - 72) <= 1,
                "collapsing details changed or hid the permanent track");

            window.Width = 880;
            Drain();
            var originalChatWidth = chatColumn.ActualWidth;
            model.IsRailExpanded = true;
            Drain();
            Assert(details.IsVisible && column.ActualWidth < 1 && ((UIElement)window.FindName("RailScrim")).IsVisible,
                "narrow mode must float only the detail list");
            Assert(Math.Abs(chatColumn.ActualWidth - originalChatWidth) <= 1 && Math.Abs(track.ActualWidth - 72) <= 1,
                "opening the floating list reflowed the chat or moved the track");
            Save(window, screenshots, "dual-rail-overlay.png");
            model.IsRailExpanded = false;
            Drain();

            window.Width = 2560;
            Drain();
            model.Settings.IsReducedMotion = false;
            Drain();
            var beforeAnimation = column.ActualWidth;
            model.IsRailExpanded = true;
            if (!Motion.IsReduced)
                Assert(column.ActualWidth == beforeAnimation && model.IsRailTransitioning,
                    "the opening animation must start at the current docked width");
            for (var click = 0; click < 10; click++)
            {
                model.IsRailExpanded = !model.IsRailExpanded;
                Drain();
            }
            model.IsRailExpanded = false;
            WaitFor(() => !model.IsRailTransitioning && !details.IsVisible);
            Assert(column.ActualWidth < 1 && !((UIElement)window.FindName("RailScrim")).IsVisible,
                "rapid reversal left the detail column or scrim open");
            CheckStableReadingWidth(window, model);
            CheckRenameEscape(window, model);
            MeasureTransitions(window, model, column);
            CheckHistoryReflow(window, model);
            window.Width = 2560;
            model.IsRailExpanded = true;
            model.Settings.IsReducedMotion = true;
            Drain();
            Assert(!model.IsRailTransitioning && details.IsVisible && column.ActualWidth >= 260,
                "reduced motion did not settle immediately at the requested state");

            window.Width = ShellLayout.WindowMinWidth;
            Drain();
            Assert(chatColumn.ActualWidth >= ShellLayout.ChatMinWidth - 1 && Math.Abs(track.ActualWidth - 72) <= 1,
                "minimum window lost the track or usable chat width");
            Save(window, screenshots, "dual-rail-minimum.png");
        }
        finally
        {
            window.Close();
            model.Shutdown();
            Motion.SetUserReduced(false);
        }
        Console.WriteLine("PASS: synchronized rail/chat width budgets, permanent track, narrow overlay, reversal, history reflow anchor and reduced motion (synthetic WPF)");
    }

    private static void CheckMenuSizes(MainWindow window, MainWindowViewModel model, FrameworkElement details, string? output)
    {
        var group = model.SelectedRailEntry!.Conversation!;
        var task = new GroupViewModel("旧任务", "", [Colors.Teal, Colors.SteelBlue], [], new SyntheticChannel())
            { ProjectId = Guid.NewGuid(), IsTaskConversation = true };
        var project = group.ProjectId ?? Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var branches = Enumerable.Range(1, 24).Select(index => new ConversationBranchView
        {
            BranchId = Guid.NewGuid(), ProjectId = project, Ordinal = index, Title = $"分支 {index}",
            IsActive = index == 1, MessageCount = 0, CreatedAt = now, LastActiveAt = now.AddMinutes(-index), Version = 1
        }).ToArray();
        void Populate(int count)
        {
            group.ApplyRailBranches(new ConversationBranchesView
            {
                ProjectId = project, ActiveBranchId = branches[0].BranchId, BranchRevision = 1, Branches = branches.Take(count).ToArray()
            }, now);
            Drain();
        }

        var width = window.Width;
        window.Width = 1520;
        model.Groups.Add(task);
        Populate(branches.Length);
        var normalCount = group.RailBranchesShown.Count;
        foreach (var size in new[] { 72d, 13d })
        {
            model.Settings.MenuFont.Size = size;
            Drain();
            var shown = group.RailBranchesShown.Count;
            var entry = Descendants<Grid>(window).First(grid => grid.Name == "EntryRoot");
            var caption = Descendants<TextBlock>(entry).Single(text => text.Name == "EntryName");
            var bounds = caption.TransformToAncestor(entry).TransformBounds(new Rect(caption.RenderSize));
            Assert(caption.ActualWidth >= size && bounds.Left >= 0 && bounds.Right <= entry.ActualWidth + 1,
                "the fixed avatar track cropped the selected menu font");
            var branchRow = Descendants<Grid>(details).First(grid => grid.Name == "BranchRow");
            var title = Descendants<TextBlock>(branchRow).Single(text => text.Name == "BranchTitle");
            var taskButton = Descendants<Button>(details).Single(button => button.DataContext == task);
            var taskTitle = Descendants<TextBlock>(taskButton).Single(text => text.Text == task.Name);
            Assert(Math.Abs(title.FontSize - size * 1.12) < .01 && title.FontWeight == FontWeights.Bold
                && taskTitle.FontSize == size, "branch title did not scale and use bold weight");
            Console.WriteLine($"Menu {size}px: branch {branchRow.ActualHeight}, task {taskButton.ActualHeight}, shown {shown}");
            foreach (var (text, row) in new[] { (title, (FrameworkElement)branchRow), (taskTitle, taskButton) })
            {
                var natural = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight };
                natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert(text.ActualHeight + 1 >= natural.DesiredSize.Height
                    && row.ActualHeight + 1 >= natural.DesiredSize.Height && text.ActualWidth <= row.ActualWidth,
                    $"menu text clipped at {size}px: natural={natural.DesiredSize}, text={text.RenderSize}, row={row.RenderSize}");
            }
            if (size == 72)
            {
                Assert(shown > 0 && shown < normalCount, "large menu text kept the default branch capacity");
                Populate(2);
                Save(window, output, "rail-menu-72.png");
                Populate(branches.Length);
            }
            else
            {
                Assert(shown == normalCount && Math.Abs(branchRow.ActualHeight - 52) <= 2
                    && Math.Abs(taskButton.ActualHeight - 34) <= 1,
                    "restoring menu size did not recover row heights or branch capacity");
                Populate(2);
                Save(window, output, "rail-menu-13.png");
            }
        }
        Populate(0);
        model.Groups.Remove(task);
        window.Width = width;
        Drain();
    }

    private static void CheckBudgets()
    {
        foreach (var width in Enumerable.Range(0, 111).Select(index => 560d + index * 24))
        foreach (var expanded in new[] { false, true })
        foreach (var preferred in new[] { false, true })
        foreach (var detail in new[] { 260d, 340d, 480d })
        foreach (var right in new[] { 300d, 520d, 1000d })
        {
            var plan = ShellLayout.Plan(width, expanded, detail, preferred, right);
            Assert(plan.RailWidth >= 72 && width - plan.RailWidth - plan.RightWidth >= 420 - 0.01,
                $"chat budget failed at width={width}, expanded={expanded}, right={preferred}");
            Assert(width - plan.RailWidth - plan.RightWidth >= ShellLayout.ChatWidthBudget(width) - 0.01,
                $"optional panes consumed the preferred reading-column budget at width={width}, expanded={expanded}, right={preferred}");
            Assert(plan.RailDocked ? plan.RailDetailWidth is >= 260 and <= 480 : plan.RailDetailWidth == 0,
                "detail width does not describe the independent detail column");
            Assert(!plan.RailOverlay || (expanded && plan.RailWidth == 72), "overlay consumed docked width");
            Assert(!plan.RightDocked || (plan.RightWidth >= 300 && plan.RightWidth <= width / 2),
                "right panel escaped its width budget");
        }
        Assert(ShellLayout.Plan(1400, true, 340, true, 340).RailDocked
                && ShellLayout.Plan(1400, true, 340, false, 340).RailDocked,
            "floating right tiles must not prevent docking details or alter rail budget");
    }

    private static void CheckStableReadingWidth(MainWindow window, MainWindowViewModel model)
    {
        model.Settings.IsReducedMotion = true;
        window.Width = 2560;
        var chat = (ChatView)window.FindName("ChatView");
        var message = new MessageItemViewModel(model.SelectedGroup!.Members[0],
            string.Concat(Enumerable.Repeat("Synthetic text must keep its wrapping while sidebars move. ", 12)), DateTimeOffset.Now);
        model.SelectedGroup.Append(message);
        Drain();
        var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
        var displayItem = list.Items.Contains(message)
            ? (object)message
            : list.Items.OfType<FriendActivityBubbleViewModel>().Single(b => ReferenceEquals(b.CurrentMessage, message));
        list.ScrollIntoView(displayItem);
        Drain();
        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(displayItem);
        var body = Descendants<SelectableMessage>(row).First(element => element.Name == "BodyText");
        var height = body.ActualHeight;
        var bodyWidth = body.ActualWidth;
        var root = (FrameworkElement)window.FindName("Root");
        var expected = ShellLayout.PreferredColumnWidth(root.ActualWidth - ShellLayout.RailCollapsedWidth);
        Assert(Math.Abs(expected - ShellLayout.ChatColumnMaxWidth) < 1,
            $"Phase 1 wide reading target should cap at {ShellLayout.ChatColumnMaxWidth} DIP, got {expected}");
        foreach (var right in new[] { false, true })
        foreach (var left in new[] { false, true })
        {
            model.IsRightPanelPreferred = right;
            model.IsRailExpanded = left;
            Drain();
            Assert(Math.Abs(chat.ChatColumnWidth - expected) < 1 && Math.Abs(body.ActualHeight - height) < 1
                && Math.Abs(body.ActualWidth - bodyWidth) < 1,
                "sidebar toggles rewrapped a message despite enough room for the preferred reading width");
        }
        model.IsRailExpanded = false;
        model.IsRightPanelPreferred = true;
        window.Width = 2560;
        Drain();
        model.Settings.IsReducedMotion = false;
    }

    private static void CheckRenameEscape(MainWindow window, MainWindowViewModel model)
    {
        model.Settings.IsReducedMotion = true;
        window.Width = 880;
        model.IsRailExpanded = true;
        Drain();
        var host = (Border)window.FindName("RailDetailsHost");
        var previous = host.Child;
        var item = new ConversationBranchItemViewModel(new ConversationBranchView
        {
            BranchId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), Ordinal = 1, Title = "Synthetic rename",
            IsActive = true, MessageCount = 0, CreatedAt = DateTimeOffset.Now, LastActiveAt = DateTimeOffset.Now, Version = 1
        });
        typeof(ConversationBranchItemViewModel).GetMethod("BeginEdit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(item, null);
        var editor = new TextBox { DataContext = item };
        try
        {
            host.Child = editor;
            Drain();
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            editor.RaiseEvent(escape);
            Assert(!escape.Handled && model.IsRailExpanded && item.IsEditing,
                "the window consumed the inline editor's Escape and closed its overlay before cancellation");
        }
        finally
        {
            host.Child = previous;
            model.IsRailExpanded = false;
            window.Width = 2560;
            model.Settings.IsReducedMotion = false;
            Drain();
        }
    }

    private static void CheckHistoryReflow(MainWindow window, MainWindowViewModel model)
    {
        window.Width = 2560;
        model.IsRailExpanded = false;
        WaitFor(() => !model.IsRailTransitioning);
        var group = model.SelectedGroup!;
        for (var index = 0; index < 40; index++)
            group.Append(new MessageItemViewModel(group.Members[0],
                $"Synthetic history {index}: " + string.Concat(Enumerable.Repeat("A long paragraph wraps as the adjacent detail pane moves. ", 8)),
                DateTimeOffset.Now.AddSeconds(index)));
        Drain();
        var chat = (ChatView)window.FindName("ChatView");
        var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
        var viewer = Descendants<ScrollViewer>(list).First();
        viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 2);
        Drain();
        var anchor = list.Items.Cast<object>().Select(item =>
            (Item: item, Row: list.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement))
            .Where(pair => pair.Row is { IsVisible: true })
            .Select(pair => (pair.Item, Bottom: pair.Row!.TranslatePoint(new Point(0, pair.Row.ActualHeight), viewer).Y))
            .Where(pair => pair.Bottom > 0).OrderBy(pair => pair.Bottom).First();
        model.IsRailExpanded = true;
        WaitFor(() => !model.IsRailTransitioning);
        Drain();
        var row = list.ItemContainerGenerator.ContainerFromItem(anchor.Item) as FrameworkElement;
        Assert(row is not null && Math.Abs(row.TranslatePoint(new Point(0, row.ActualHeight), viewer).Y - anchor.Bottom) <= 2,
            "animated chat rewrapping moved the history reader's visible message anchor");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void MeasureTransitions(MainWindow window, MainWindowViewModel model, ColumnDefinition column)
    {
        if (Motion.IsReduced)
        {
            Console.WriteLine("SKIP: frame timing, Windows has disabled client-area animation");
            return;
        }
        while (model.RailEntries.Count < 30)
            model.Groups.Add(new GroupViewModel($"Synthetic load {model.Groups.Count}", "", [Colors.CadetBlue, Colors.SteelBlue], [], new SyntheticChannel())
                { ProjectId = Guid.NewGuid() });
        var thinkers = model.SelectedGroup!.Members.Take(3).ToArray();
        foreach (var member in thinkers)
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActivitySince = DateTimeOffset.UtcNow.AddSeconds(-10), ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
        model.SelectedGroup.Thinking.Update(thinkers);
        Assert(model.SelectedGroup.Activity.Rows.Count == 3, "animation workload must include three active friends");
        foreach (var width in new[] { 1320d, 1800d, 2560d })
        {
            window.Width = width;
            Drain();
            var intervals = new List<double>();
            long previous = 0;
            var chat = (FrameworkElement)window.FindName("ChatView");
            var root = (FrameworkElement)window.FindName("Root");
            var sawIntermediateWidth = false;
            var detachedChat = false;
            var overBudget = false;
            var expectsWidthMotion = ShellLayout.Plan(width, true, 340, model.IsRightPanelPreferred,
                ((ColumnDefinition)window.FindName("OverviewColumn")).ActualWidth).RailDocked;
            EventHandler rendered = (_, _) =>
            {
                if (!model.IsRailTransitioning) return;
                var now = Stopwatch.GetTimestamp();
                if (previous != 0) intervals.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
                previous = now;
                window.UpdateLayout();
                if (column.ActualWidth > 1 && column.ActualWidth < 339) sawIntermediateWidth = true;
                var left = chat.TranslatePoint(new Point(), root).X;
                if (Math.Abs(left - (72 + column.ActualWidth)) > 1.5) detachedChat = true;
                var right = (ColumnDefinition)window.FindName("OverviewColumn");
                if (72 + column.ActualWidth + right.ActualWidth + ShellLayout.ChatWidthBudget(root.ActualWidth) > root.ActualWidth + 1.5)
                    overBudget = true;
            };
            CompositionTarget.Rendering += rendered;
            try
            {
                for (var toggle = 0; toggle < 20; toggle++)
                {
                    previous = 0;
                    model.IsRailExpanded = !model.IsRailExpanded;
                    WaitFor(() => !model.IsRailTransitioning);
                }
            }
            finally { CompositionTarget.Rendering -= rendered; }
            Assert(!detachedChat, "the chat did not move with the animated detail edge");
            Assert(!overBudget, "the animated left/right panes exceeded the available window budget");
            Assert(!expectsWidthMotion || sawIntermediateWidth || intervals.Count == 0,
                "the docked detail/chat width jumped directly to its final layout");
            if (intervals.Count == 0)
                Console.WriteLine($"FRAME width={width}: no rendering samples; timing unavailable");
            else
            {
                intervals.Sort();
                var p95 = intervals[(int)Math.Floor((intervals.Count - 1) * 0.95)];
                Console.WriteLine($"FRAME width={width}, entries={model.RailEntries.Count}, toggles=20, samples={intervals.Count}, p95_ms={p95:F2}, max_ms={intervals[^1]:F2}");
            }
        }
    }

    private static MainWindowViewModel NewModel(string data)
    {
        var model = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(data));
        SyntheticShellData.AttachTo(model);
        model.Settings.IsMaterialEnabled = false;
        model.Settings.IsReducedMotion = true;
        model.Settings.Theme = ThemeChoice.Light;
        return model;
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("HarnessHub synthetic dual rail", "1.0");
    }

    private sealed class SyntheticChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    private static void Drain() => Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (!condition() && DateTime.UtcNow < deadline) { Thread.Sleep(10); Drain(); }
        Assert(condition(), "timed out waiting for the rail to settle");
        Drain();
    }

    private static void Save(Window window, string? output, string name)
    {
        if (output is null) return;
        Directory.CreateDirectory(output);
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        using var stream = File.Create(Path.Combine(output, name));
        new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } }.Save(stream);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
