using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Mvvm;

internal static class CardExpansionChecks
{
    public static void Run()
    {
        var cards = new ObservableCollection<Card>(Enumerable.Range(0, 30).Select(index => new Card($"合成审批 {index}")));
        var list = new ListBox
        {
            Style = (Style)Application.Current.FindResource("ChatList"),
            ItemsSource = cards,
            ItemTemplate = (DataTemplate)XamlReader.Parse("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <StackPanel Margin="0,5">
                        <Button Style="{StaticResource CardHeaderToggle}" Content="{Binding Label}"
                                Height="54" Command="{Binding ToggleCommand}" />
                        <Border Height="650" Background="AliceBlue" Visibility="{Binding IsExpanded, Converter={StaticResource VisibleWhen}}">
                            <TextBox Text="固定合成审批详情" AcceptsReturn="True" />
                        </Border>
                    </StackPanel>
                </DataTemplate>
                """)
        };
        ChatScroll.SetIsEnabled(list, true);
        var window = new Window { Content = list, Width = 520, Height = 430, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain(list);
            var viewer = Find<ScrollViewer>(list)!;
            CheckExpansion(list, viewer, cards[^1], mouseFocus: true);
            var beforeAppend = viewer.VerticalOffset;
            cards.Add(new Card("展开后到达的新消息"));
            Drain(list);
            Assert(Math.Abs(viewer.VerticalOffset - beforeAppend) < 1 && ChatScroll.GetUnseenCount(list) == 1,
                "new messages followed the expanded card instead of preserving its reader");

            viewer.ScrollToVerticalOffset(500);
            Drain(list);
            var historyCard = cards.First(card => list.ItemContainerGenerator.ContainerFromItem(card) is FrameworkElement container
                && container.TranslatePoint(default, viewer).Y > 30 && container.TranslatePoint(default, viewer).Y < 200);
            CheckExpansion(list, viewer, historyCard, mouseFocus: false);
            var header = Find<Button>((DependencyObject)list.ItemContainerGenerator.ContainerFromItem(historyCard))!;
            var beforeCollapse = header.TranslatePoint(default, viewer).Y;
            Invoke(header);
            Drain(list);
            Assert(!historyCard.IsExpanded && Math.Abs(header.TranslatePoint(default, viewer).Y - beforeCollapse) < 1,
                "collapsing a history card moved its header");

            ChatScroll.ScrollToEnd(list);
            Drain(list);
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset < 1, "explicit return to latest stopped working after card expansion");
            cards.Add(new Card("恢复贴底后的新消息"));
            Drain(list);
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset < 1, "card expansion permanently disabled ordinary end-follow");

            // Collapsing the only expanded card makes every message visible during the viewport hold.
            var shortChat = new ObservableCollection<Card> { new("合成单卡") };
            list.ItemsSource = shortChat;
            Drain(list);
            CheckExpansion(list, viewer, shortChat[0], mouseFocus: false);
            shortChat.Add(new Card("合成尾条"));
            Drain(list);
            Assert(ChatScroll.GetUnseenCount(list) == 1 && viewer.ScrollableHeight > 200,
                "expanded card did not keep the incoming row offscreen");
            Invoke(Find<Button>((DependencyObject)list.ItemContainerGenerator.ContainerFromItem(shortChat[0]))!);
            Drain(list);
            Assert(viewer.ScrollableHeight == 0 && ChatScroll.GetUnseenCount(list) == 0 && !ChatScroll.GetCanScrollToEnd(list),
                $"collapsed to bottom but retained new messages: height={viewer.ScrollableHeight}, unseen={ChatScroll.GetUnseenCount(list)}");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: card expansion keeps its header fixed in the first three rendered frames at bottom/history, collapse stays put, unread arrivals and explicit end-follow resume");
    }

    private static void CheckExpansion(ListBox list, ScrollViewer viewer, Card card, bool mouseFocus)
    {
        var header = Find<Button>((DependencyObject)list.ItemContainerGenerator.ContainerFromItem(card))!;
        Assert(ChatScroll.GetPreserveViewportOnClick(header), "real card header style is missing viewport preservation");
        var top = header.TranslatePoint(default, viewer).Y;
        var frame = new DispatcherFrame();
        var drift = new List<double>();
        EventHandler render = (_, _) =>
        {
            if (!card.IsExpanded) { list.InvalidateVisual(); return; }
            drift.Add(header.TranslatePoint(default, viewer).Y - top);
            if (drift.Count == 3) frame.Continue = false;
            else list.InvalidateVisual();
        };
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => frame.Continue = false;
        CompositionTarget.Rendering += render;
        try
        {
            if (mouseFocus)
            {
                header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                header.Focus();
            }
            Invoke(header);
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        finally { timer.Stop(); CompositionTarget.Rendering -= render; }
        Assert(card.IsExpanded && drift.Count == 3, "card did not expand/render");
        Assert(drift.All(value => Math.Abs(value) < 1), $"card expansion moved the viewport: {string.Join(", ", drift.Select(value => value.ToString("F2")))}");
        Drain(list);
        Assert(Math.Abs(header.TranslatePoint(default, viewer).Y - top) < 1, "card moved after the first render frames");
    }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static void Drain(FrameworkElement element)
    {
        for (var index = 0; index < 3; index++) { element.UpdateLayout(); element.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); }
    }
    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            if (Find<T>(child) is { } nested) return nested;
        }
        return null;
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    public sealed class Card : ObservableObject
    {
        private bool isExpanded;
        public Card(string label) { Label = label; ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded); }
        public string Label { get; }
        public bool IsExpanded { get => isExpanded; set => SetProperty(ref isExpanded, value); }
        public ICommand ToggleCommand { get; }
    }
}
