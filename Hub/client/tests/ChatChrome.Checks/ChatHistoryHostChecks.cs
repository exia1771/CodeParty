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
        CheckDeferredSelectionResetRace();
        var groups = new ObservableCollection<GroupViewModel>(Enumerable.Range(0, 4).Select(CreateGroup));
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
            Drain(host);
            var first = host.ActiveList ?? throw new InvalidOperationException("Initial history missing");
            Assert(first.Opacity == 1, "prepared history stayed hidden");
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

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => throw new NotSupportedException("Read-only history fixture");
    }
}
