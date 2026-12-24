using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Queries;

internal static class ChatHistoryHostChecks
{
    // Invoked by the integration check runner after its shared WPF Application is initialized.
    public static void Run()
    {
        CheckSendingReceiverGrouping();
        CheckHiddenCacheCleanupAndArrivals();
        CheckDeferredSelectionResetRace();
        var groups = new ObservableCollection<GroupViewModel>(Enumerable.Range(0, 4).Select(CreateGroup));
        var command = new RelayCommand(() => { });
        var openMemberCommand = new RelayCommand(() => { });
        var host = new ChatHistoryHost
        {
            AvailableGroups = groups,
            SelectedGroup = groups[0],
            PopOutCommand = command,
            OpenMemberCommand = openMemberCommand,
            HistoryTemplate = (DataTemplate)XamlReader.Parse("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <ListBox Style="{DynamicResource ChatList}" ItemsSource="{Binding SelectedGroup.TimelineItems}" />
                </DataTemplate>
                """),
        };
        host.Resources[new DataTemplateKey(typeof(MessageItemViewModel))] = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:controls="clr-namespace:HarnessHub.Client.Controls;assembly=HarnessHub.Client">
                <controls:SelectableMessage Text="{Binding Body}" />
            </DataTemplate>
            """);
        var window = new Window { Content = host, Width = 520, Height = 340, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            Drain(host);
            var first = host.ActiveList ?? throw new InvalidOperationException("Initial history missing");
            Assert(first.Opacity == 1, "prepared history stayed hidden");
            var openProp = first.DataContext?.GetType().GetProperty("OpenMemberCommand");
            Assert(ReferenceEquals(openProp?.GetValue(first.DataContext), openMemberCommand),
                "history host did not forward host OpenMemberCommand to ListBox context");
            host.OpenMemberCommand = null;
            Drain(host);
            Assert(ReferenceEquals(openProp?.GetValue(first.DataContext), groups[0].OpenMemberCommand),
                "history host did not fall back to SelectedGroup.OpenMemberCommand when host command is null");
            host.OpenMemberCommand = openMemberCommand;
            Drain(host);
            Assert(ReferenceEquals(openProp?.GetValue(first.DataContext), openMemberCommand),
                "history host did not propagate updated OpenMemberCommand to cached ListBox");
            var message = Find<SelectableMessage>(first) ?? throw new InvalidOperationException("Native message missing");
            var document = message.Document;
            host.SelectedGroup = groups[1];
            Drain(host);
            Assert(!ReferenceEquals(host.ActiveList, first), "different groups shared a history list");
            Assert(ReferenceEquals(first.ItemsSource, groups[0].TimelineItems), "inactive history rebound to the newly selected group");
            host.SelectedGroup = groups[0];
            Drain(host);
            Assert(ReferenceEquals(host.ActiveList, first), "cached history list was recreated");
            Assert(ReferenceEquals(Find<SelectableMessage>(first), message), "cached native message was recreated");
            Assert(ReferenceEquals(message.Document, document), "cached native document was recreated");

            first.SetValue(ChatScroll.UnseenCountProperty, 2);
            Drain(host);
            Assert(host.ActiveUnseenCount == 2, "active unseen count was not projected");
            host.SelectedGroup = groups[1];
            Drain(host);
            first.SetValue(ChatScroll.UnseenCountProperty, 7);
            Drain(host);
            Assert(host.ActiveUnseenCount == 0, "inactive history changed the active unseen count");

            host.SelectedGroup = groups[2];
            Drain(host);
            host.SelectedGroup = groups[3];
            Drain(host);
            Assert(host.CachedListCount == ChatHistoryHost.CacheCapacity, "history cache exceeded its capacity");
            Assert(first.ItemsSource is null, "evicted history retained its conversation source");
            groups.Remove(groups[3]);
            Drain(host);
            Assert(host.ActiveList is null && host.CachedListCount == 2, "removed conversation retained its cached native tree");

            host.SelectedGroup = groups[1];
            Drain(host);
            var beforeOwnerChange = host.ActiveList;
            host.DataContext = new object();
            Drain(host);
            Assert(!ReferenceEquals(host.ActiveList, beforeOwnerChange) && host.CachedListCount == 1,
                "changing history owner retained the previous owner's cache");
            window.Content = null;
            Drain(host);
            Assert(host.ActiveList is null && host.CachedListCount == 0, "unloaded history host retained cached trees");
            Console.WriteLine("PASS: native history/document reuse, fixed per-group binding, active unread projection, bounded LRU, removal and owner/unload cleanup");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckHiddenCacheCleanupAndArrivals()
    {
        var groups = new ObservableCollection<GroupViewModel>(
            Enumerable.Range(40, 5).Select(index => CreateScrollableGroup(index, 28)));
        var command = new RelayCommand(() => { });
        var host = new ChatHistoryHost
        {
            AvailableGroups = groups,
            SelectedGroup = groups[0],
            PopOutCommand = command,
            HistoryTemplate = (DataTemplate)XamlReader.Parse("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                              xmlns:behaviors="clr-namespace:HarnessHub.Client.Behaviors;assembly=HarnessHub.Client">
                    <ListBox Style="{DynamicResource ChatList}" behaviors:ChatScroll.IsEnabled="True"
                             ItemsSource="{Binding SelectedGroup.TimelineItems}" />
                </DataTemplate>
                """),
        };
        host.Resources[new DataTemplateKey(typeof(MessageItemViewModel))] = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:controls="clr-namespace:HarnessHub.Client.Controls;assembly=HarnessHub.Client">
                <controls:SelectableMessage Text="{Binding Body}" />
            </DataTemplate>
            """);
        var window = new Window { Content = host, Width = 520, Height = 340, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, groups[0].TimelineItems), "initial hidden-cache group");
            var first = host.ActiveList!;
            Assert(first.Visibility == Visibility.Visible && ChatItemMotion.IsAttached(first),
                "active history was not visible and motion-attached");

            host.SelectedGroup = groups[1];
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, groups[1].TimelineItems), "second group with cached first");
            var second = host.ActiveList!;
            Assert(first.Visibility == Visibility.Hidden && second.Visibility == Visibility.Visible,
                "hidden cache kept the old history visible or hid the active history");
            Assert(ChatItemMotion.IsAttached(first) && ChatItemMotion.IsAttached(second),
                "cached hidden history did not stay attached to its motion coordinator");
            Assert(ReferenceEquals(first.ItemsSource, groups[0].TimelineItems),
                "hidden history rebound its source while inactive");

            // At-bottom arrival while hidden: return must land on the new message and have no unseen.
            ChatScroll.ScrollToEnd(first);
            Drain(host);
            const string bottomArrival = "arrived while hidden at bottom 40";
            groups[0].Append(new MessageItemViewModel(null, bottomArrival, DateTimeOffset.UtcNow));
            Drain(host);
            Assert(ChatScroll.GetUnseenCount(first) == 0, "hidden at-bottom arrival incremented unseen");
            host.SelectedGroup = groups[0];
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, groups[0].TimelineItems), "return to bottom-arrival group");
            Drain(host);
            first = host.ActiveList!;
            var firstViewer = Find<ScrollViewer>(first)!;
            Assert(firstViewer.ScrollableHeight - firstViewer.VerticalOffset <= 1.5,
                "returned history did not follow the hidden at-bottom arrival");
            Assert(FindAll<SelectableMessage>(first).Any(message => message.Text == bottomArrival),
                "returned history did not show the hidden at-bottom arrival");
            Assert(ChatScroll.GetUnseenCount(first) == 0, "returned at-bottom history retained unseen");
            WaitUntil(host, () => !ChatScroll.IsFollowPending(first), "at-bottom follow settle");

            // Scrolled-up arrival while hidden: the hidden list tracks unseen, and returning still
            // follows to the newest content and clears the stale unread projection.
            firstViewer = Find<ScrollViewer>(first)!;
            var bottomOffset = firstViewer.VerticalOffset;
            firstViewer.ScrollToVerticalOffset(Math.Max(0, bottomOffset - 240));
            Drain(host);
            Assert(firstViewer.VerticalOffset < bottomOffset - 50,
                "synthetic history could not scroll away from the bottom before leaving");
            Assert(!ChatScroll.FollowsEnd(first), "scrolled-up history still reported following end");
            host.SelectedGroup = groups[1];
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, groups[1].TimelineItems), "leave scrolled-up group");
            const string scrolledArrival = "arrived while hidden scrolled up 40";
            groups[0].Append(new MessageItemViewModel(null, scrolledArrival, DateTimeOffset.UtcNow));
            Drain(host);
            Assert(ChatScroll.GetUnseenCount(first) > 0, "hidden scrolled-up arrival did not update unseen");
            host.SelectedGroup = groups[0];
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, groups[0].TimelineItems), "return to scrolled-arrival group");
            Drain(host);
            first = host.ActiveList!;
            firstViewer = Find<ScrollViewer>(first)!;
            Assert(firstViewer.ScrollableHeight - firstViewer.VerticalOffset <= 1.5,
                "returned scrolled-up history did not follow to the newest content");
            Assert(FindAll<SelectableMessage>(first).Any(message => message.Text == scrolledArrival),
                "returned history did not show the scrolled-up hidden arrival");
            Assert(ChatScroll.GetUnseenCount(first) == 0, "returned history kept the stale unseen count");

            // LRU eviction releases listeners, bindings, native source and visual placement.
            host.SelectedGroup = groups[2];
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, groups[2].TimelineItems), "third cached group");
            host.SelectedGroup = groups[3];
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, groups[3].TimelineItems), "evicting cached group");
            Assert(host.CachedListCount == ChatHistoryHost.CacheCapacity && FindAll<ListBox>(host).Count() == host.CachedListCount,
                "evicted history stayed in the host visual tree");
            Assert(second.ItemsSource is null && second.DataContext is null && !second.IsLoaded && !ChatItemMotion.IsAttached(second),
                "evicted history retained listeners, source, owner or visual state");
            Assert(FindAll<ListBox>(host).Count(list => list.Visibility == Visibility.Visible) == 1
                && host.ActiveList?.Visibility == Visibility.Visible,
                "visual cache did not keep exactly the active history visible");

            // High-frequency repeated switching must converge on the final selection every time.
            var final = groups[4];
            for (var repeat = 0; repeat < 30; repeat++)
            {
                for (var step = 0; step < groups.Count; step++)
                {
                    host.SelectedGroup = groups[(repeat + step * 3) % groups.Count];
                    if (step % 3 == 0) host.Dispatcher.Invoke(() => { }, DispatcherPriority.Input);
                }
            }
            host.SelectedGroup = final;
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is { IsLoaded: true } active
                && ReferenceEquals(active.ItemsSource, final.TimelineItems), "rapid final group");
            Drain(host);
            var finalList = host.ActiveList!;
            var expectedBody = final.TimelineItems.OfType<MessageItemViewModel>().Last().Body;
            var finalViewer = Find<ScrollViewer>(finalList)!;
            Assert(finalList.Visibility == Visibility.Visible
                && FindAll<ListBox>(host).All(list => ReferenceEquals(list, finalList) || list.Visibility == Visibility.Hidden),
                "rapid switching exposed a stale history");
            Assert(FindAll<SelectableMessage>(finalList).Any(message => message.Text == expectedBody)
                && finalViewer.ScrollableHeight - finalViewer.VerticalOffset <= 1.5,
                "rapid switching did not converge on the final conversation content and bottom");
            Assert(host.CachedListCount == ChatHistoryHost.CacheCapacity
                && FindAll<ListBox>(host).Count() == host.CachedListCount,
                "rapid switching leaked or overran cached histories");
            Console.WriteLine("PASS: hidden cache listeners, arrival follow/unseen, LRU release and rapid-switch convergence");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Selecting B covers synchronously but attaches at DataBind. A delayed Reset from the still
    /// active A list must not call PrepareFor(A) in that window and pin the cover forever. Also
    /// exercise ABA, an old list's unread projection, a stale Reset after B attached, and unload.
    /// </summary>
    private static void CheckDeferredSelectionResetRace()
    {
        var groups = new ObservableCollection<GroupViewModel>([CreateGroup(10), CreateGroup(11)]);
        var command = new RelayCommand(() => { });
        var host = new ChatHistoryHost
        {
            AvailableGroups = groups,
            SelectedGroup = groups[0],
            PopOutCommand = command,
            HistoryTemplate = (DataTemplate)XamlReader.Parse("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <ListBox Style="{DynamicResource ChatList}" ItemsSource="{Binding SelectedGroup.TimelineItems}" />
                </DataTemplate>
                """),
        };
        host.Resources[new DataTemplateKey(typeof(MessageItemViewModel))] = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:controls="clr-namespace:HarnessHub.Client.Controls;assembly=HarnessHub.Client">
                <controls:SelectableMessage Text="{Binding Body}" />
            </DataTemplate>
            """);
        var window = new Window { Content = host, Width = 520, Height = 340, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            WaitUntil(host, () => !host.IsPreparing && host.ActiveList is not null, "initial A history");
            var first = host.ActiveList!;
            first.SetValue(ChatScroll.UnseenCountProperty, 3);
            Drain(host);
            Assert(host.ActiveUnseenCount == 3, "initial unread projection missing");

            // A is still ActiveList while B's attach waits at DataBind. A delayed Reset must not
            // replace the requested B generation.
            host.SelectedGroup = groups[1];
            groups[0].ResetTimeline();
            groups[0].Append(new MessageItemViewModel(null, "A reset while B was pending", DateTimeOffset.UtcNow));
            Assert(host.IsPreparing, "selection did not cover before the queued attach");

            WaitUntil(host, () => !host.IsPreparing, "B first visible after A reset");
            Assert(ReferenceEquals(host.ActiveList?.ItemsSource, groups[1].TimelineItems)
                && Find<SelectableMessage>(host.ActiveList!)?.Text == ((MessageItemViewModel)groups[1].Items[^1]).Body,
                "stale A Reset pinned the cover or exposed the wrong history");
            Assert(host.ActiveUnseenCount == 0, "outgoing list's unread count stayed projected after B attached");

            // A Reset completing after B is attached is still not the shown conversation.
            groups[0].ResetTimeline();
            groups[0].Append(new MessageItemViewModel(null, "A reset after B attached", DateTimeOffset.UtcNow));
            Drain(host);
            Assert(!host.IsPreparing && ReferenceEquals(host.ActiveList?.ItemsSource, groups[1].TimelineItems),
                "late A Reset replaced the attached B history");

            // ABA: both directions queue a Reset before the dispatcher runs the attach.
            host.SelectedGroup = groups[0];
            groups[1].ResetTimeline();
            const string abaBody = "B after ABA reset";
            groups[1].Append(new MessageItemViewModel(null, abaBody, DateTimeOffset.UtcNow));
            host.SelectedGroup = groups[1];
            groups[0].ResetTimeline();
            WaitUntil(host, () => !host.IsPreparing, "ABA final B history");
            Assert(ReferenceEquals(host.ActiveList?.ItemsSource, groups[1].TimelineItems)
                && Find<SelectableMessage>(host.ActiveList!)?.Text == abaBody,
                "ABA selection exposed a stale branch of the history");

            // Unloading while an attach is queued must release the cover and cached trees.
            host.SelectedGroup = groups[0];
            groups[1].ResetTimeline();
            window.Content = null;
            Drain(host);
            Assert(!host.IsPreparing && host.ActiveList is null && host.CachedListCount == 0,
                "unload during a queued attach retained the cover or native history");
            Console.WriteLine("PASS: deferred selection reset race, stale unread, ABA and unload converge on the requested history");
        }
        finally { window.Close(); }
    }

    private static void WaitUntil(ChatHistoryHost host, Func<bool> condition, string what)
    {
        var until = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (Environment.TickCount64 > until) throw new InvalidOperationException("Timed out waiting for " + what);
            Drain(host);
            Thread.Sleep(10);
        }
        Drain(host);
    }

    private static void CheckSendingReceiverGrouping()
    {
        var stored = new MessageView
        {
            MessageId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), ThreadId = Guid.NewGuid(),
            AuthorAgentId = Guid.NewGuid(), AuthorPrincipalId = Guid.NewGuid().ToString("D"),
            AuthorName = "Synthetic friend", AuthorConnectorName = "Office receiver",
            Kind = "text", Body = "Synthetic message", CreatedAt = DateTimeOffset.UtcNow, Mentions = []
        };
        var first = ContractMapping.ToMessage(stored, _ => null);
        var second = ContractMapping.ToMessage(stored with { AuthorConnectorName = "Home receiver" }, _ => first.Author);
        var continuous = ContractMapping.ToMessage(stored, _ => first.Author);
        var legacy = ContractMapping.ToMessage(stored with { AuthorConnectorName = null }, _ => first.Author);
        Assert(first.AuthorConnectorName == "Office receiver" && first.AccessibleText.Contains("Office receiver", StringComparison.Ordinal),
            "the chat did not receive or announce its persisted sender label");
        Assert(GroupViewModel.StartsGroup(first, second) && !GroupViewModel.StartsGroup(first, continuous),
            "messages from different receivers shared one misleading avatar header");
        Assert(legacy.AuthorConnectorName is null && GroupViewModel.StartsGroup(first, legacy),
            "a legacy message inherited from the preceding receiver header");
        Console.WriteLine("PASS: sent receiver labels survive message projection and split grouped headers");
    }

    private static GroupViewModel CreateGroup(int index)
    {
        var group = new GroupViewModel($"synthetic history {index}", "cache regression", [Colors.SlateBlue], [], new Channel());
        group.Append(new MessageItemViewModel(null, $"synthetic native message {index}", DateTimeOffset.UtcNow));
        return group;
    }

    private static GroupViewModel CreateScrollableGroup(int index, int count)
    {
        var group = new GroupViewModel($"synthetic scroll history {index}", "hidden cache regression", [Colors.SlateBlue], [], new Channel());
        for (var item = 0; item < count; item++)
            group.Append(new MessageItemViewModel(null, $"synthetic hidden cache message {index} #{item}", DateTimeOffset.UtcNow.AddSeconds(item)));
        return group;
    }

    private static void Drain(FrameworkElement element)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            element.UpdateLayout();
            element.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
    }

    private static T? Find<T>(DependencyObject element) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            if (child is T match) return match;
            if (Find<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static List<T> FindAll<T>(DependencyObject element) where T : DependencyObject
    {
        var matches = new List<T>();
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            if (child is T match) matches.Add(match);
            matches.AddRange(FindAll<T>(child));
        }
        return matches;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => throw new NotSupportedException("Read-only history fixture");
    }
}
