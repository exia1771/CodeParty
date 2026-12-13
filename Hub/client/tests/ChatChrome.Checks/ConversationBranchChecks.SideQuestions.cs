using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;

internal static partial class ConversationBranchChecks
{
    private static void CheckFirstQuestionRecovery(BranchHub hub, ChatWindow window)
    {
        window.Activate();
        var side = window.ViewModel.SelectedGroup;
        var chat = (ChatView)window.FindName("Chat");
        var history = (ChatHistoryHost)chat.FindName("MessageHistory");
        ChatSwitchCoverChecks.WaitReady(history);
        var picker = (ComboBox)chat.FindName("SideQuestionRecipientPicker");
        var label = (TextBlock)chat.FindName("SideQuestionRecipientName");
        var composer = (TextBox)chat.FindName("Composer");
        var send = (Button)chat.FindName("SendButton");
        var quote = side.PendingQuotes.Single();
        var a = hub.Agent("小岚");
        var b = hub.Agent("阿澈");
        var before = hub.Sends.Count;
        picker.SelectedValue = a;
        composer.Text = "恢复后改选好友";
        Drain();
        MessageItemViewModel? oldBubble = null;
        void Capture(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs change)
        {
            if (change.NewItems is [MessageItemViewModel item]) oldBubble = item;
        }
        side.Items.CollectionChanged += Capture;
        hub.NextSendFailure = new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "Synthetic rollback");
        Invoke(send);
        WaitFor(() => hub.Sends.Count == before + 1 && picker.IsVisible, "recipient choice after rollback");
        side.Items.CollectionChanged -= Capture;
        Assert(oldBubble is { IsRecoveredToComposer: true }, "failed first question did not return to composer");
        var rejected = hub.Sends[before];
        Assert(rejected.Mentions is [var first] && first == a && !side.Items.OfType<MessageItemViewModel>().Any()
            && composer.Text == "恢复后改选好友" && side.PendingQuotes.Single() == quote,
            "confirmed rollback left the old retry or lost the draft and quote");

        picker.SelectedValue = b;
        Drain();
        Assert(oldBubble?.RetryCommand?.CanExecute(null) == false, "old recipient still available for retry");
        oldBubble!.RetryCommand!.Execute(null);
        Drain();
        Assert(hub.Sends.Count == before + 1 && side.SideQuestionRecipientId == b, "stale retry changed the recipient");
        hub.NextSendFailure = new DesktopTransportException(DesktopTransportError.Timeout, usesProxy: false, retryable: true);
        Invoke(send);
        WaitFor(() => hub.Sends.Count == before + 2 && side.Items.OfType<MessageItemViewModel>().Any(item => item.IsFailed),
            "first question with unconfirmed outcome");
        var unknown = hub.Sends[before + 1];
        Assert(unknown.Mentions is [var chosen] && chosen == b && unknown.ClientMessageId != rejected.ClientMessageId
            && hub.SendKeys[before] != hub.SendKeys[before + 1] && unknown.Body == rejected.Body,
            "changing recipient after rollback must issue a new send with the original quote");
        side.SideQuestionRecipientId = a;
        Drain();
        Assert(!picker.IsVisible && label.IsVisible && label.Text == "阿澈" && side.SideQuestionRecipientId == b
            && !side.HasPendingQuotes && side.Draft.Length == 0, "unknown send did not keep the original recipient visible");
        var failed = side.Items.OfType<MessageItemViewModel>().Single(item => item.IsFailed);
        var list = history.ActiveList!;
        list.ScrollIntoView(failed);
        WaitFor(() => Descendants<Button>(list).Any(button => button.IsVisible && button.Command == ChatView.RetryMessageCommand
            && button.CommandParameter == failed), "retry button in failed bubble");
        Invoke(Descendants<Button>(list).Single(button => button.IsVisible && button.Command == ChatView.RetryMessageCommand
            && button.CommandParameter == failed));
        WaitFor(() => hub.Sends.Count == before + 3 && failed.IsStored
            && side.Branches?.ViewedBranch?.SideQuestionRecipientAgentId == b, "retry confirmed on selected recipient");
        var retry = hub.Sends[before + 2];
        Assert(retry.Mentions is [var target] && target == b && retry.ClientMessageId == unknown.ClientMessageId
            && retry.BranchId == unknown.BranchId && retry.Body == unknown.Body && hub.SendKeys[before + 2] == hub.SendKeys[before + 1]
            && label.Text == "阿澈" && hub.Messages[side.PinnedBranchId!.Value].Count == 1,
            "retry changed recipient or message identity");
        Console.WriteLine("PASS: rolled back A restored question and quote, new B send and unconfirmed retry retained B and the same request IDs");
    }

    internal static void CheckSideQuestions(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub(primaryLatest: false);
        hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, null);
        hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 2, "2"),
            new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "main-b2", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2) });
        var directory = Directory.CreateTempSubdirectory("HarnessHub-side-question-");
        var model = new MainWindowViewModel(new WindowInfo(), WrapBranchQueries(hub, "旁问检查", 0),
            hub.Commands, hub.Admin, hub.Events, new AvatarStore(directory.FullName));
        var main = new MainWindow(model) { Width = 1280, Height = 820, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            main.Show();
            // View B2 while B1 is primary. Using the primary ID as the source would be wrong.
            WaitFor(() => !model.IsLoading && model.SelectedGroup is { IsHistoryLoading: false, Branches.IsListLoaded: true } ready
                && ready.Branches.ViewedBranchId == hub.B2 && ready.Items.OfType<MessageItemViewModel>().Any(), "B2 history");
            var group = model.SelectedGroup!;
            var branches = group.Branches!;
            var chat = (ChatView)main.FindName("ChatView");
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var source = group.Items.OfType<MessageItemViewModel>().Last();
            var sourceId = source.MessageId!.Value;
            group.Draft = "主窗口保留的草稿";

            FrameworkElement Realize(object item)
            {
                var list = history.ActiveList!;
                list.ScrollIntoView(item);
                WaitFor(() => list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement { IsVisible: true }, "source row");
                return (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(item);
            }

            static void Choose(MenuItem item)
            {
                Assert(item.IsVisible && item.IsEnabled, "side question menu item unavailable");
                ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }

            static void ClickToggle(ToggleButton button)
            {
                Assert(button.IsVisible && button.IsEnabled, "side question tab or list unavailable");
                button.IsChecked = true;
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Drain();
            }

            ChatWindow CreateFromMenu(bool throughBubble)
            {
                var row = Realize(source);
                var owner = throughBubble ? Descendants<Border>(row).Single(border => border.Name == "Bubble") : row;
                var menu = owner.ContextMenu ?? throw new InvalidOperationException("message menu missing");
                menu.PlacementTarget = owner;
                menu.IsOpen = true;
                Drain();
                var create = menu.Items.OfType<MenuItem>().Single(item => item.Command == group.StartSideQuestionCommand);
                Assert(ReferenceEquals(create.CommandParameter, source), "side question command did not target this message");
                var count = hub.CreateCalls.Count;
                Choose(create);
                WaitFor(() => hub.CreateCalls.Count == count + 1 && !branches.IsBusy &&
                    main.FindOpenBranchWindow(hub.ProjectId, hub.Created) is { IsLoaded: true } && main.OpenChatWindows.Count == count + 1,
                    "new side question window");
                var id = hub.Created;
                var command = hub.CreateCalls.Last();
                var created = hub.Branches.Single(item => item.BranchId == id);
                Assert(created.SideQuestionSourceBranchId == hub.B2 && created.SideQuestionSourceMessageId == sourceId,
                    "created side question did not round-trip its source");
                Assert(command.CreateOnly && command.ExpectedActiveBranchId == hub.B1 && command.ExpectedBranchRevision == hub.Revision
                    && command.SideQuestionSourceBranchId == hub.B2 && command.SideQuestionSourceMessageId == sourceId,
                    "incorrect side question source, create mode or branch fence");
                var pop = main.FindOpenBranchWindow(hub.ProjectId, id)!;
                var side = pop.ViewModel.SelectedGroup;
                WaitFor(() => !side.IsHistoryLoading && side.Branches is { IsListLoaded: true, IsPinned: true }
                    && side.PendingQuotes.Count == 1, "side question branch and initial quote");
                Assert(side.PinnedBranchId == id && side.Branches!.ViewedBranchId == id && !Bodies(side).Any()
                    && side.PendingQuotes.Single().SourceMessageId == sourceId && side.PendingQuotes.Single().RawBody == source.Body
                    && side.ReplyTarget is null && side.Draft.Length == 0, "side question inherited history, draft or reply state");
                return pop;
            }

            WaitFor(() => group.Thinking.IsVisible, "source turn still running");
            var first = CreateFromMenu(throughBubble: true);
            var firstGroup = first.ViewModel.SelectedGroup;
            var firstId = firstGroup.PinnedBranchId!.Value;
            var firstChat = (ChatView)first.FindName("Chat");
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)firstChat.FindName("MessageHistory"));
            var tabs = (Panel)firstChat.FindName("PresentationTabs");
            Assert(tabs.Children.OfType<ToggleButton>().Where(tab => tab.IsVisible).Select(tab => tab.Name)
                .SequenceEqual(new[] { "BubbleTab", "ListTab" }), "side question window must use the two chat tabs");
            var recipient = hub.Agent("阿澈");
            void ChooseRecipient(ChatView view)
            {
                var picker = (ComboBox)view.FindName("SideQuestionRecipientPicker");
                var send = (Button)view.FindName("SendButton");
                WaitFor(() => picker.IsVisible && picker.Items.Count == 5, "member choices on own message");
                Assert(!send.IsEnabled && picker.SelectedIndex == -1, "unaddressed question could be sent");
                picker.IsDropDownOpen = true;
                Drain();
                picker.SelectedValue = recipient;
                picker.IsDropDownOpen = false;
                Drain();
                Assert(send.IsEnabled && (Guid?)picker.SelectedValue == recipient, "choosing a recipient did not enable send");
            }
            ChooseRecipient(firstChat);
            Save(first, screenshots, "side-question-first.png");

            FlatThreadBarViewModel Bar() => group.ChatItems.OfType<FlatThreadBarViewModel>().Single(bar => bar.Root == source);
            Button BarButton(string name) => Descendants<Button>(Realize(Bar())).Single(button => button.Name == name);
            void Reuse(ChatWindow expected, Action open)
            {
                var count = main.OpenChatWindows.Count;
                expected.WindowState = WindowState.Minimized;
                main.Activate();
                Drain();
                open();
                WaitFor(() => expected.WindowState != WindowState.Minimized, "restore existing side question window");
                Assert(main.OpenChatWindows.Count == count && ReferenceEquals(expected,
                    main.FindOpenBranchWindow(hub.ProjectId, expected.ViewModel.SelectedGroup.PinnedBranchId!.Value)),
                    "side question opened another window for the same branch");
            }

            Reuse(first, () => Invoke(BarButton("SideQuestionButton")));
            Assert(firstGroup.PendingQuotes.Count == 1, "reopening added another source quote");
            var composer = (TextBox)firstChat.FindName("Composer");
            void Send(string draft, int count)
            {
                composer.Text = draft;
                Drain();
                Invoke((Button)firstChat.FindName("SendButton"));
                WaitFor(() => hub.Sends.Count == count && firstGroup.Draft.Length == 0 && !firstGroup.HasPendingQuotes
                    && firstGroup.Items.OfType<MessageItemViewModel>().Count(m => m.IsStored) == count, "side question send");
                Assert(hub.Sends.Last().BranchId == firstId && hub.Sends.Last().Mentions!.SequenceEqual([recipient]),
                    "side question send escaped its branch or lost the chosen friend");
            }
            Send("第一条问题", 1);
            Assert(group.Thinking.IsVisible && !firstGroup.Thinking.IsVisible, "working status crossed branches");
            Send("继续追问", 2);
            Assert(group.Thinking.IsVisible, "side question interrupted the source turn");
            Assert(hub.Sends[0].Body.Contains(source.Body, StringComparison.Ordinal) && hub.Sends[1].Body == "继续追问",
                "source quote missing on first send or repeated on follow-up");
            ClickToggle((ToggleButton)firstChat.FindName("ListTab"));
            var timeline = (ChatListView)firstChat.FindName("ListSurface");
            WaitFor(() => timeline.IsVisible && timeline.VisibleRows.OfType<MessageItemViewModel>().Count() == 2, "side question timeline");
            Assert(timeline.VisibleRows.OfType<MessageItemViewModel>().Select(row => row.MessageId)
                .SequenceEqual(hub.Messages[firstId].Select(message => (Guid?)message.MessageId)), "timeline mixed source and side messages");
            ClickToggle((ToggleButton)firstChat.FindName("BubbleTab"));
            firstGroup.Draft = "第一旁问保留的草稿";
            main.Activate();
            var second = CreateFromMenu(throughBubble: false);
            var secondId = second.ViewModel.SelectedGroup.PinnedBranchId!.Value;
            Assert(firstId != secondId && !ReferenceEquals(firstGroup, second.ViewModel.SelectedGroup), "two side questions shared a branch");
            Pump(branches.RefreshAsync());

            void OpenFromList(ButtonBase trigger, Guid target)
            {
                if (trigger is ToggleButton toggle) ClickToggle(toggle);
                else Invoke((Button)trigger);
                WaitFor(() => trigger.ContextMenu is { IsOpen: true }, "side question choices");
                var choices = trigger.ContextMenu!.Items.OfType<MenuItem>()
                    .Where(item => item.CommandParameter is ConversationBranchItemViewModel).ToArray();
                Guid Id(MenuItem item) => ((ConversationBranchItemViewModel)item.CommandParameter).BranchId;
                Assert(choices.Length == 2 && choices.Select(Id).ToHashSet().SetEquals([firstId, secondId]),
                    "side question list included a normal branch or lost a child");
                Choose(choices.Single(item => Id(item) == target));
            }
            Reuse(first, () => OpenFromList(BarButton("SideQuestionButton"), firstId));
            var header = (ToggleButton)chat.FindName("SideQuestionsButton");
            Reuse(second, () => OpenFromList(header, secondId));
            ClickToggle(header);
            Assert(header.ContextMenu is { IsOpen: true }, "header did not open");
            header.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            Assert(header.ContextMenu is not { IsOpen: true } && header.IsChecked == false, "header did not close");
            second.Close();
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, secondId) is null, "close empty branch");
            OpenFromList(header, secondId);
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, secondId) is { IsLoaded: true }, "reopen empty branch");
            second = main.FindOpenBranchWindow(hub.ProjectId, secondId)!;
            Assert(firstGroup.Draft == "第一旁问保留的草稿" && !firstGroup.HasPendingQuotes
                && second.ViewModel.SelectedGroup.PendingQuotes.Count == 1, "branch drafts or source quotes crossed windows");
            Assert(hub.CreateCalls.Count == 2 && hub.SwitchCalls.Count == 0 && hub.Active == hub.B1
                && ReferenceEquals(model.SelectedGroup, group) && branches.ViewedBranchId == hub.B2
                && group.Draft == "主窗口保留的草稿" && !group.HasPendingQuotes && Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(m => m.Body)),
                "side question actions changed primary branch, source conversation, draft or history");
            // A reply and the existing side questions share the divider. Only the count
            // toggles replies, without opening another branch or changing the side list.
            main.Activate();
            var author = group.Members.Single(member => member.Name == "小岚");
            var reply = new MessageItemViewModel(author, "源分支回复", DateTimeOffset.UtcNow)
                { MessageId = Guid.NewGuid(), ParentMessageId = sourceId, ReplyToMessageId = sourceId };
            hub.Messages[hub.B2].Add(hub.Messages[hub.B2][0] with
            {
                MessageId = reply.MessageId.Value, ThreadId = sourceId, ParentMessageId = sourceId,
                ReplyToMessageId = sourceId, AuthorAgentId = author.AgentId,
                AuthorName = author.Name, Body = reply.Body, CreatedAt = reply.CreatedAt
            });
            group.DefaultTurnAnchorResolver.SetMessageAttribution(hub.B2, reply.MessageId!.Value, author.MembershipId!.Value,
                author.AgentId!.Value, "main-b2", sourceId, sourceId);
            var thread = new ThreadViewModel(source, group.Name, new ProjectMessageChannel(hub.Gateway, hub.ProjectId), _ => [])
                { IsLoading = false };
            thread.Append(reply);
            source.ReplyCount = 1;
            group.Thread = thread;
            source.IsThreadFolded = true;
            group.RefreshChatStream();
            WaitFor(() => !Bar().IsExpanded && !group.ChatItems.Contains(reply), "folded source reply");
            Invoke(BarButton("FlatThreadCountButton"));
            WaitFor(() => Bar().IsExpanded && group.ChatItems.Contains(reply), "expand via reply count");
            Invoke(BarButton("FlatThreadCountButton"));
            WaitFor(() => !Bar().IsExpanded && !group.ChatItems.Contains(reply), "collapse via reply count");
            Assert(BarButton("SideQuestionButton").IsVisible && main.OpenChatWindows.Count == 2 && hub.CreateCalls.Count == 2,
                "reply toggle lost side questions or opened a new window");
            Save(main, screenshots, "side-question-divider.png");
            var body = Descendants<SelectableMessage>(Realize(source)).Single(element => element.Name == "BodyText");
            var start = body.Document.ContentStart.GetNextInsertionPosition(System.Windows.Documents.LogicalDirection.Forward)!;
            body.Selection.Select(start, start.GetPositionAtOffset(2)!);
            var selection = body.Selection.Text;
            Assert(selection.Length == 2 && source.Body.StartsWith(selection, StringComparison.Ordinal), "partial source selection");
            ReplyQuoteChecks.InvokePopupControlService(body);
            Drain();
            var menu = body.ContextMenu!;
            Choose(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "旁问")));
            WaitFor(() => hub.CreateCalls.Count == 3 && main.FindOpenBranchWindow(hub.ProjectId, hub.Created) is { IsLoaded: true }, "selected passage");
            var third = main.FindOpenBranchWindow(hub.ProjectId, hub.Created)!;
            var thirdGroup = third.ViewModel.SelectedGroup;
            WaitFor(() => thirdGroup.Branches?.IsListLoaded == true && !thirdGroup.IsHistoryLoading, "third window");
            Assert(thirdGroup.PendingQuotes.Single().RawBody == selection, "side question took more than the selection");
            var thirdChat = (ChatView)third.FindName("Chat");
            ChooseRecipient(thirdChat);
            ((TextBox)thirdChat.FindName("Composer")).Text = "只问选区";
            Drain();
            Invoke((Button)thirdChat.FindName("SendButton"));
            WaitFor(() => hub.Sends.Count == 3, "selected passage send");
            Assert(hub.Sends.Last().Body.Contains(selection, StringComparison.Ordinal)
                && !hub.Sends.Last().Body.Contains(source.Body, StringComparison.Ordinal)
                && hub.Sends.Last().BranchId == hub.Created && hub.Sends.Last().ParentMessageId is null
                && hub.Sends.Last().ContextBranchIds is null, "selection leaked other content or used a cross-branch parent");
            main.Activate();
            Assert(group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(item => item.HistoryEntries.Any(entry => entry.Message == reply)), "missing source history");
            var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>()
                .First(item => item.HistoryEntries.Any(entry => entry.Message == reply));
            Assert(bubble.SelectMessageById(reply.MessageId.Value), "choose the original in activity history");
            var bubbleView = Descendants<FriendActivityBubbleView>(Realize(bubble)).Single(view => view.DataContext == bubble);
            var surface = (Border)bubbleView.FindName("BubbleSurface");
            var activityMenu = surface.ContextMenu!;
            activityMenu.PlacementTarget = surface;
            activityMenu.IsOpen = true;
            Drain();
            Assert(activityMenu.IsOpen && activityMenu.Items.OfType<MenuItem>().Any(item => item.Command == group.StartSideQuestionCommand),
                $"menu open={activityMenu.IsOpen}, count={activityMenu.Items.Count}, eligible={group.StartSideQuestionCommand.CanExecute(reply)}, selected={bubble.CurrentMessage == reply}, hosted={group.ChatItems.Contains(bubble)}, visible={surface.IsVisible}");
            Choose(activityMenu.Items.OfType<MenuItem>().Single(item => item.Command == group.StartSideQuestionCommand));
            WaitFor(() => hub.CreateCalls.Count == 4 && main.FindOpenBranchWindow(hub.ProjectId, hub.Created) is { IsLoaded: true }, "activity side question");
            var activitySide = main.FindOpenBranchWindow(hub.ProjectId, hub.Created)!.ViewModel.SelectedGroup;
            Assert(activitySide.PendingQuotes.Single().SourceMessageId == reply.MessageId
                && hub.CreateCalls.Last().SideQuestionSourceMessageId == reply.MessageId
                && group.ChatItems[group.ChatItems.IndexOf(bubble) + 1] is FlatThreadBarViewModel { HasReplies: false, HasSideQuestions: true } hosted
                && hosted.Root == reply && !group.ChatItems.Contains(reply), "side-only divider must stay with the folded original");
            Assert(Bar().HasReplies && Bar().HasSideQuestions, "side question on a child replaced the root's divider");
            void CheckTarget(ChatWindow pop, Guid id, Guid friendId, int expected)
            {
                var view = (ChatView)pop.FindName("Chat");
                var target = pop.ViewModel.SelectedGroup;
                var recipientName = (TextBlock)view.FindName("SideQuestionRecipientName");
                WaitFor(() => !target.IsHistoryLoading && recipientName.IsVisible && target.SideQuestionRecipientId == friendId,
                    "side question recipient after open");
                Assert(recipientName.Text == group.Members.Single(member => member.AgentId == friendId).Name
                    && !((ToggleButton)view.FindName("BranchNotifyButton")).IsVisible, "wrong recipient or broadcast available");
                ((TextBox)view.FindName("Composer")).Text = "普通追问";
                Drain();
                Invoke((Button)view.FindName("SendButton"));
                WaitFor(() => hub.Sends.Count == expected && target.Draft.Length == 0, "send plain side question");
                Assert(hub.Sends.Last().BranchId == id && hub.Sends.Last().Mentions!.SequenceEqual([friendId]),
                    "recipient changed or branch changed");
            }
            var activityId = hub.Created;
            var activityWindow = main.FindOpenBranchWindow(hub.ProjectId, activityId)!;
            CheckTarget(activityWindow, activityId, author.AgentId.Value, 4);
            CheckTarget(activityWindow, activityId, author.AgentId.Value, 5);
            activityWindow.Close();
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, activityId) is null, "close addressed side question");
            main.Activate();
            Invoke(Descendants<Button>(Realize(group.ChatItems.OfType<FlatThreadBarViewModel>().Single(row => row.Root == reply))).Single(button => button.Name == "SideQuestionButton"));
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, activityId) is { IsLoaded: true }, "reopen via divider");
            CheckTarget(main.FindOpenBranchWindow(hub.ProjectId, activityId)!, activityId, author.AgentId.Value, 6);
            first.Close();
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, firstId) is null, "close chosen recipient");
            branches.OpenWindowCommand.Execute(Row(branches, firstId));
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, firstId) is { IsLoaded: true }, "reopen chosen recipient");
            CheckTarget(main.FindOpenBranchWindow(hub.ProjectId, firstId)!, firstId, recipient, 7);
            CheckFirstQuestionRecovery(hub, second);
            Console.WriteLine("PASS: side question while main working, selection, source author and chosen recipient, follow-up, reply toggle, window reuse/reopen, drafts and timeline");
        }
        finally
        {
            foreach (var pop in main.OpenChatWindows.ToArray()) pop.Close();
            main.Close();
            model.Shutdown();
            try { directory.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
