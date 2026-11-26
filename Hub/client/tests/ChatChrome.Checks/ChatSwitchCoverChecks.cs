using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;

internal static class ChatSwitchCoverChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Pump(CheckAsync(output));
    }

    public static void WaitReady(ChatHistoryHost history)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Pump(Until(() => !history.IsPreparing));
    }

    private static async Task CheckAsync(string? output)
    {
        var a = Group("固定会话 A");
        var b = Group("固定会话 B");
        var c = Group("固定会话 C");
        var fixture = new ChatFixture(a);
        var view = new ChatView { DataContext = fixture };
        var window = new Window
        {
            Content = view, Width = 760, Height = 600, ShowActivated = false, ShowInTaskbar = false,
            Background = Brushes.Magenta, Title = "Synthetic conversation loading cover"
        };
        window.Show();
        var history = (ChatHistoryHost)view.FindName("MessageHistory");
        var cover = (Border)view.FindName("ConversationLoadingCover");
        var reading = (Grid)view.FindName("ReadingArea");
        var wrongFrames = 0;
        var finalTargetReadyFrames = new HashSet<TimeSpan>();
        EventHandler rendered = (_, args) =>
        {
            if (history.IsPreparing)
            {
                if (!cover.IsVisible || cover.Opacity != 1 || cover.Background is not SolidColorBrush { Color.A: 255 }) wrongFrames++;
                if (ReferenceEquals(fixture.SelectedGroup, c) && !c.IsHistoryLoading && args is RenderingEventArgs frame
                    && history.ActiveList is { IsMeasureValid: true, IsArrangeValid: true } readyList
                    && ReferenceEquals(readyList.ItemsSource, c.TimelineItems) && HasFinalPosition(readyList))
                    finalTargetReadyFrames.Add(frame.RenderingTime);
            }
            else if (history.ActiveList is { } list && (!ReferenceEquals(list.ItemsSource, fixture.SelectedGroup.TimelineItems)
                || !HasFinalPosition(list) || ReferenceEquals(fixture.SelectedGroup, c) && finalTargetReadyFrames.Count == 0)) wrongFrames++;
        };
        try
        {
            await Until(() => !history.IsPreparing);
            CompositionTarget.Rendering += rendered;
            var original = history.ActiveList;
            history.PrepareFor(b); // The selection request precedes the owner's binding update.
            Assert(history.IsPreparing && ReferenceEquals(history.ActiveList, original), "selection request did not cover the old list synchronously");
            await Task.Delay(50);
            Assert(history.IsPreparing, "old ready list released the cover before target bindings arrived");
            Assert(cover.IsVisible && cover.ActualWidth == reading.ActualWidth && cover.ActualHeight == reading.ActualHeight,
                "loading cover does not fill the reading region");
            Assert(Panel.GetZIndex(cover) > 3, "loading cover does not shield message actions and old status bars");
            Assert(cover.InputHitTest(new Point(cover.ActualWidth / 2, cover.ActualHeight / 2)) is not null,
                "loading cover allows pointer input to the old conversation");

            var bOwner = new object();
            SetLoading(b, bOwner, true);
            fixture.SelectedGroup = b;
            await Task.Delay(80);
            Assert(history.IsPreparing && cover.IsVisible, "layout readiness released a still-loading history");
            if (output is not null)
            {
                Directory.CreateDirectory(output);
                view.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(view);
                var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(output, "switch-loading.png")); png.Save(stream);
            }

            var cOwner = new object();
            SetLoading(c, cOwner, true);
            fixture.SelectedGroup = c;
            SetLoading(b, bOwner, false); // Late completion of the abandoned request.
            await Task.Delay(80);
            Assert(history.IsPreparing && ReferenceEquals(history.SelectedGroup, c), "late previous loading completion uncovered the new target");
            SetLoading(c, cOwner, false);
            await Until(() => !history.IsPreparing);
            Assert(ReferenceEquals(history.ActiveList?.ItemsSource, c.TimelineItems), "cover released over another conversation");
            Assert(finalTargetReadyFrames.Count >= 1, "cover released without composing the correctly bound target at its final offset under the opaque cover");

            fixture.SelectedGroup = a;
            Assert(history.IsPreparing, "cached switches skipped their covered render barrier");
            await Until(() => !history.IsPreparing);
            Assert(ReferenceEquals(history.ActiveList, original), "covered switching discarded the native list cache");
            var pendingBody = FindBody(history.ActiveList!) ?? throw new InvalidOperationException("Visible synthetic body missing");
            typeof(RichText).GetMethod("SetPreparing", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [pendingBody, true]);
            pendingBody.Height = 0;
            history.PrepareFor(a);
            await Task.Delay(80);
            Assert(history.IsPreparing, "zero-height first-chunk body released the cover while its row was visible");
            typeof(RichText).GetMethod("SetPreparing", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [pendingBody, false]);
            pendingBody.Height = double.NaN;
            await Until(() => !history.IsPreparing);
            fixture.SelectedGroup = Group("固定空会话", empty: true);
            await Until(() => !history.IsPreparing);
            Assert(history.ActiveList?.Items.Count == 0, "empty history remained covered forever");
            history.PrepareFor(a);
            foreach (var palette in new[] { "Dark", "HighContrast", "Light" })
            {
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
                });
                await Task.Delay(25);
                Assert(cover.Background is SolidColorBrush { Color.A: 255 }, palette + " loading cover became translucent");
            }
            fixture.SelectedGroup = a;
            await Until(() => !history.IsPreparing);
            Assert(wrongFrames == 0, "a rendered frame exposed a wrong history or a translucent loading cover");
            Console.WriteLine("PASS: synchronous opaque switch cover, target identity and initial-load gate, stale completion, warm cache, empty history and rendered-frame isolation");
        }
        finally
        {
            CompositionTarget.Rendering -= rendered;
            window.Close();
            Assert(!history.IsPreparing, "unloaded history retained the loading cover or render callback");
        }
    }

    private static GroupViewModel Group(string name, bool empty = false)
    {
        var group = new GroupViewModel(name, "固定合成测试", [Colors.Teal, Colors.SteelBlue], [], new Channel());
        if (!empty) group.Append(new MessageItemViewModel(null, "只属于" + name + "的固定合成消息", DateTimeOffset.Now));
        return group;
    }

    private static void SetLoading(GroupViewModel group, object owner, bool value) =>
        typeof(GroupViewModel).GetMethod(value ? "BeginHistoryLoad" : "EndHistoryLoad", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(group, [owner]);

    private static bool HasFinalPosition(ListBox list)
    {
        if (list.Items.Count == 0) return true;
        if (list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1) is not FrameworkElement last
            || !ReferenceEquals(last.DataContext, list.Items[^1])) return false;
        ScrollViewer? FindViewer(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is ScrollViewer viewer) return viewer;
                if (FindViewer(child) is { } found) return found;
            }
            return null;
        }
        return FindViewer(list) is { } scroll && scroll.ScrollableHeight - scroll.VerticalOffset <= 1;
    }

    private static SelectableMessage? FindBody(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is SelectableMessage body) return body;
            if (FindBody(child) is { } nested) return nested;
        }
        return null;
    }

    private static async Task Until(Func<bool> ready)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
        Assert(ready(), "conversation cover did not finish preparing");
    }

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
