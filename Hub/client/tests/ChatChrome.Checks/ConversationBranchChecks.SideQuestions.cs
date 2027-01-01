using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;

internal static partial class ConversationBranchChecks
{
    internal static void CheckSideQuestions(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub(primaryLatest: false);
        hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, null);
        hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 2, "2"),
            new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "main-b2", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2) });
        var original = hub.Messages[hub.B2][^1];
        var recipient = hub.Agent("阿澈");
        hub.ScopeClone("木木", recipient, hub.B2);
        hub.ScopeClone("青禾", recipient, hub.B1);
        hub.Messages[hub.B2][^1] = original with { AuthorAgentId = recipient, AuthorName = "阿澈" };
        var attempts = new List<(SendMessageCommand Command, string? Key, TaskCompletionSource<CommandResult<SendMessageResult>> Result)>();
        var commands = SearchChecksProxy.Make<ICommandService>((method, args) =>
        {
            if (method.Name != nameof(ICommandService.SendMessageAsync)) throw new NotSupportedException(method.Name);
            var command = (SendMessageCommand)args![1]!;
            var options = (CommandOptions)args[2]!;
            if (command.SideQuestion is null) return hub.Commands.SendMessageAsync(hub.ProjectId, command, options);
            var held = new TaskCompletionSource<CommandResult<SendMessageResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (attempts) attempts.Add((command, options.IdempotencyKey, held));
            return held.Task;
        });
        var directory = Directory.CreateTempSubdirectory("HarnessHub-side-question-");
        var previousDirectory = ComposerAttachmentReader.StagingDirectory;
        ComposerAttachmentReader.StagingDirectory = Path.Combine(directory.FullName, "staged");
        var model = new MainWindowViewModel(new WindowInfo(), WrapBranchQueries(hub, "旁问检查", 0),
            commands, hub.Admin, hub.Events, new AvatarStore(directory.FullName));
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
            var source = group.Items.OfType<MessageItemViewModel>().Single(item => item.MessageId == original.MessageId);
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

            var header = (Button)chat.FindName("SideQuestionsButton");
            var members = (Button)chat.FindName("MembersAndTasksButton");
            void CheckSideHeader(ChatWindow window)
            {
                var sideChat = (ChatView)window.FindName("Chat");
                Assert(sideChat.FindName("MembersAndTasksButton") is Button { Visibility: Visibility.Collapsed }
                    && sideChat.FindName("EditGroupButton") is null, "side question exposed members or group editing");
            }
            var ordinary = branches.OrdinaryBranches.Select(row => row.BranchId).ToArray();
            void CheckLists()
            {
                Assert(group.RailBranches.Select(row => row.BranchId).SequenceEqual(ordinary)
                    && group.RailBranchesShown.All(row => !row.IsSideQuestion)
                    && group.RailTipBranches.All(row => !row.IsSideQuestion)
                    && branches.QuickListBranches.All(row => !row.IsSideQuestion)
                    && branches.ReferenceCandidates.All(row => !row.IsSideQuestion),
                    "a side question escaped into ordinary navigation");
            }

            void CheckHidden()
            {
                Assert(!header.IsVisible && !branches.HasSideQuestions
                    && !group.ChatItems.OfType<FlatThreadBarViewModel>().Any(item => item.HasSideQuestions),
                    "a draft, failed or pending question exposed a return path");
                CheckLists();
            }

            ChatView FromAvatar(Button avatar, string name)
            {
                main.Activate();
                var menu = avatar.ContextMenu!;
                menu.PlacementTarget = avatar;
                menu.IsOpen = true;
                Drain();
                var action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "旁问"));
                Assert(action.Icon is HubIcon { Kind: "Chat", IsVisible: true }, "missing conversation icon in avatar menu");
                Choose(action);
                WaitFor(() => group.IsAsking && chat.ComposerQuestion.IsVisible, "inline side question");
                Assert(chat.QuestionName.Text == name && chat.Composer.Text.Length == 0
                    && main.OwnedWindows.Count == 0 && !chat.BranchNotifyButton.IsVisible,
                    "the inline recipient was wrong or a window appeared before send");
                return chat;
            }

            void Submit(ChatView window, int expected)
            {
                var send = (Button)window.FindName("SendButton");
                Invoke(send);
                WaitFor(() => { lock (attempts) return attempts.Count == expected && !send.IsEnabled; }, "held first send");
            }

            Guid Commit(int index)
            {
                var (command, _, held) = attempts[index];
                var id = Guid.NewGuid();
                var message = original with { MessageId = Guid.NewGuid(), BranchId = id, Body = command.Body };
                hub.Messages[id] = [message with { ThreadId = message.MessageId }];
                hub.Branches.Add(hub.Branches[0] with
                {
                    BranchId = id, Ordinal = 10 + index, IsActive = false, Title = command.Body, MessageCount = 1,
                    IsSideQuestion = true, SideQuestionSourceBranchId = command.SideQuestion!.SourceBranchId,
                    SideQuestionSourceMessageId = command.SideQuestion!.SourceMessageId,
                    SideQuestionRecipientAgentId = command.SideQuestion!.RecipientAgentId, LastActiveAt = DateTimeOffset.UtcNow
                });
                held.SetResult(new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = new SendMessageResult
                {
                    MessageId = message.MessageId, ThreadId = message.MessageId, CreatedAt = message.CreatedAt, BranchId = id,
                    Branch = index == 3 ? hub.Branches[^1] : null
                } });
                WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, id) is { IsLoaded: true } pop
                    && pop.ViewModel.SelectedGroup.Branches?.ViewedBranch?.BranchId == id
                    && !pop.ViewModel.SelectedGroup.IsHistoryLoading && branches.SideQuestions.Any(row => row.BranchId == id),
                    "committed question and source return path");
                return id;
            }

            var clone = new MemberViewModel("阿澈", "", default, default, default, "", [])
                { AgentId = Guid.NewGuid(), ScopeBranchId = hub.B2, SourceAgentId = recipient };
            var scoped = new ContextMenu();
            MemberMenu.Build(scoped, group, clone, null);
            Assert(scoped.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "旁问")) is { IsEnabled: false, ToolTip: not null },
                "a scoped friend could silently address a same-name original");
            Button Avatar() => Descendants<Button>(Realize(source)).Single(button => button.Name == "Avatar");
            WaitFor(() => group.Thinking.IsVisible, "source turn still running");
            var canceled = FromAvatar(Avatar(), "阿澈");
            ((TextBox)canceled.FindName("Composer")).Text = "取消";
            CheckHidden();
            Invoke(canceled.CancelQuestionButton);
            WaitFor(() => !group.IsAsking && chat.Composer.Text == "主窗口保留的草稿", "cancel draft");
            Invoke(FromAvatar(Avatar(), "阿澈").CancelQuestionButton);
            CheckHidden();
            Assert(attempts.Count == 0 && hub.CreateCalls.Count == 0, "opening a draft wrote to the service");

            var draft = FromAvatar(Avatar(), "阿澈");
            var composer = (TextBox)draft.FindName("Composer");
            var submit = (Button)draft.FindName("SendButton");
            main.Width = 760;
            Drain();
            var tray = ComposerAttachmentInput.GetPasteTarget(composer)!;
            var dropRoot = (Border)draft.FindName("DropRoot");
            var attach = (Button)draft.FindName("AttachFileButton");
            Assert(attach.IsVisible && attach.IsEnabled && ComposerAttachmentInput.GetDropTarget(dropRoot) == tray
                && tray != group.Composer && dropRoot.AllowDrop, "attachment input is not local to the side draft");
            var path = Path.Combine(directory.FullName, "fixture.txt");
            tray.AddFiles([path]);
            composer.Text = "第一条问题";
            WaitFor(() => tray.HasFailures && !submit.IsEnabled, "missing attachment should block the whole question");
            var strip = (ItemsControl)draft.FindName("ComposerAttachments");
            Invoke(Descendants<Button>(strip).Single(button => button.Name == "RemoveButton"));
            WaitFor(() => !tray.HasItems, "remove failed side attachment");
            File.WriteAllText(path, "Synthetic file");
            var image = System.Windows.Media.Imaging.BitmapSource.Create(2, 2, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, new byte[16], 8);
            Assert(ComposerAttachmentInput.PasteData(tray, new DataObject(DataFormats.Bitmap, image)) == 1
                && ComposerAttachmentInput.Add(tray, new DataObject(DataFormats.FileDrop, new[] { path })) == 1,
                "image paste or file drop failed");
            WaitFor(() => tray.Items.Count == 2 && tray.IsSendable && submit.IsEnabled, "side previews ready");
            composer.Clear();
            Assert(submit.IsEnabled, "an attachment-only question should be sendable");
            composer.Text = "第一条问题";
            Assert(strip.IsVisible && tray.Items[0].HasThumbnail && tray.Items[1].IsFile
                && !group.Composer.HasItems && composer.ActualHeight > 20, "side previews or narrow composer layout");
            File.WriteAllText(path, "Changed after staging");
            Save(main, screenshots, "side-question-attachments.png");
            main.Width = 1280;
            Drain();
            Submit(draft, 1);
            CheckHidden();
            var initial = attempts[0].Command;
            Assert(initial.SideQuestion!.RecipientAgentId == recipient && initial.SideQuestion!.SourceBranchId == hub.B2
                && initial.SideQuestion!.SourceMessageId == sourceId && initial.BranchId is null && initial.ParentMessageId is null
                && initial.ContextBranchIds is null && initial.Body == composer.Text
                && initial.Attachments is [{ Kind: "image" }, { Kind: "file", DataBase64: { } encoded }]
                && System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)) == "Synthetic file"
                && !attach.IsEnabled && !strip.IsEnabled && !ComposerAttachmentInput.GetCanAttach(dropRoot),
                "first send changed the question, source, recipient or target");
            attempts[0].Result.SetException(new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "Synthetic rollback"));
            WaitFor(() => submit.IsEnabled && !composer.IsReadOnly, "restore failed draft");
            Assert(attach.IsEnabled && tray.Items.Count == 2 && composer.Text == initial.Body && draft.ComposerNotice.IsVisible, "draft lost after failure");
            CheckHidden();
            Submit(draft, 2);
            attempts[1].Result.SetException(new DesktopTransportException(DesktopTransportError.Timeout, usesProxy: false, retryable: true));
            WaitFor(() => submit.IsEnabled && composer.IsReadOnly, "unconfirmed first send");
            CheckHidden();
            Submit(draft, 3);
            attempts[2].Result.SetResult(new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = new SendMessageResult
                { MessageId = Guid.NewGuid(), ThreadId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow } });
            WaitFor(() => submit.IsEnabled && composer.IsReadOnly, "missing branch in receipt");
            CheckHidden();
            Submit(draft, 4);
            Assert(attempts.All(item => item.Command with { Attachments = null } == initial with { Attachments = null }
                && item.Command.Attachments!.SequenceEqual(initial.Attachments!) && item.Key == $"msg-{initial.ClientMessageId}"),
                "retry changed the request identity");
            var firstId = Commit(3);
            var first = main.FindOpenBranchWindow(hub.ProjectId, firstId)!;
            CheckSideHeader(first);
            Assert(!group.IsAsking && group.Thinking.IsVisible && hub.CreateCalls.Count == 0
                && hub.SwitchCalls.Count == 0 && group.Draft == "主窗口保留的草稿" && !group.HasPendingQuotes
                && branches.ViewedBranchId == hub.B2 && branches.SideQuestions.Count == 1, "source or primary branch changed");
            FlatThreadBarViewModel Bar() => group.ChatItems.OfType<FlatThreadBarViewModel>().Single(bar => bar.Root == source);
            Button BarButton(string name) => Descendants<Button>(Realize(Bar())).Single(button => button.Name == name);
            Assert(header.IsVisible && header.Content is HubIcon { Kind: "Chat", IsVisible: true } && Equals(header.ToolTip, "旁问") && Bar().HasSideQuestions,
                "missing header icon, tooltip or divider");
            var offset = header.TranslatePoint(default, members);
            Assert(members.IsVisible && Math.Abs(offset.X - members.ActualWidth) < 1 && Math.Abs(offset.Y) < 1,
                "side questions must appear immediately to the right of members");
            CheckLists();
            main.Activate();
            Invoke(header);
            WaitFor(() => first.IsClosed && main.FindOpenBranchWindow(hub.ProjectId, firstId) is null, "toggle first question off");
            main.Activate();
            Invoke(header);
            Assert(header.ContextMenu is null, "header must open the question browser directly");
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, firstId) is { IsLoaded: true }, "reopen from header");
            first = main.FindOpenBranchWindow(hub.ProjectId, firstId)!;
            CheckSideHeader(first);
            Save(first, screenshots, "side-question-first.png");

            // The side-question divider is independent of the root's reply preview.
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
            WaitFor(() => !Bar().HasReplies && group.ChatItems.Contains(reply), "source reply in the flat timeline");
            main.Width = main.MinWidth;
            chat.Width = 420;
            void CheckNarrowDivider(string label, string screenshot)
            {
                Drain();
                var side = BarButton("SideQuestionButton");
                var count = Descendants<Button>(Realize(source)).Single(b => b.Name == "ReplyThreadEntry");
                double Right(Button button) => button.TranslatePoint(new Point(button.ActualWidth, 0), chat).X;
                Assert(Descendants<HubIcon>(side).Any(icon => icon is { Kind: "Chat", IsVisible: true })
                    && new ButtonAutomationPeer(side).GetName() == label
                    && count.IsVisible && Right(count) <= chat.ActualWidth && Right(side) <= chat.ActualWidth,
                    "narrow divider lost the side question or crowded the reply controls");
                Save(main, screenshots, screenshot);
            }
            CheckNarrowDivider("旁问", "side-question-narrow.png");
            var previous = AppLocalization.Current.Choice;
            try
            {
                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                CheckNarrowDivider("Side question", "side-question-narrow-en.png");
            }
            finally
            {
                AppLocalization.Current.Apply(previous);
                Drain();
            }
            Assert(BarButton("SideQuestionButton").IsVisible && group.ChatItems.Contains(reply)
                && main.OpenChatWindows.Count == 1 && hub.CreateCalls.Count == 0,
                "reply preview entry lost side questions or opened a new branch");
            chat.ClearValue(FrameworkElement.WidthProperty);
            main.Width = 1280;
            Drain();
            Save(main, screenshots, "side-question-divider.png");
            main.Activate();
            var replyAvatar = Descendants<Button>(Realize(reply)).Single(button => button.Name == "Avatar");
            var activityDraft = FromAvatar(replyAvatar, "小岚");
            var later = new MessageItemViewModel(null, "开窗后才到的消息", DateTimeOffset.UtcNow.AddSeconds(1))
                { MessageId = Guid.NewGuid() };
            group.Append(later);
            Assert(group.LatestPublicMessageId() == later.MessageId, "latest public context missed a new message");
            ((TextBox)activityDraft.FindName("Composer")).Text = "历史问题";
            Submit(activityDraft, 5);
            Assert(attempts[4].Command.SideQuestion!.SourceMessageId == reply.MessageId
                && attempts[4].Command.SideQuestion!.RecipientAgentId == author.AgentId
                && branches.SideQuestions.Count == 1 && source.HasThread, "wrong history anchor, recipient or pending divider");
            var activityId = Commit(4);
            Assert(group.ChatItems[group.ChatItems.IndexOf(reply) + 1] is FlatThreadBarViewModel { HasReplies: false, HasSideQuestions: true } hosted
                && hosted.Root == reply && group.ChatItems.Contains(reply), "side-only divider must stay with the original reply");
            Assert(source.HasThread && Bar().HasSideQuestions, "side question on a child replaced the root's divider");
            void CheckTarget(ChatWindow pop, Guid id, Guid friendId, int expected)
            {
                var view = (ChatView)pop.FindName("Chat");
                var target = pop.ViewModel.SelectedGroup;
                var recipientName = (TextBlock)view.FindName("SideQuestionRecipientName");
                WaitFor(() => !target.IsHistoryLoading && recipientName.IsVisible && target.SideQuestionRecipientId == friendId,
                    "side question recipient after open");
                Assert(recipientName.Text == group.Members.Single(member => member.AgentId == friendId).Name
                    && !((ToggleButton)view.FindName("BranchNotifyButton")).IsVisible, "wrong recipient or broadcast available");
                // Inspect the rows synchronously before a focus change can dismiss the transient popup.
                Assert(view.ModelButton.IsVisible && view.ModelButton.IsEnabled, "missing question model action");
                view.ModelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(view.ModelPickerPopupModel is { Members.Count: 1 } picker
                    && picker.Members[0].Member.AgentId == friendId && picker.SelectedMember == picker.Members[0],
                    $"question {expected} must show only its recipient, got {view.ModelPickerPopupModel?.Members.Count} rows");
                view.CloseModelPickerPopup(restoreFocus: false);
                ((TextBox)view.FindName("Composer")).Text = "普通追问";
                Drain();
                Invoke((Button)view.FindName("SendButton"));
                WaitFor(() => hub.Sends.Count == expected && target.Draft.Length == 0, "send plain side question");
                Assert(hub.Sends.Last().BranchId == id && hub.Sends.Last().Mentions!.SequenceEqual([friendId]),
                    "recipient changed or branch changed");
            }
            var activityWindow = main.FindOpenBranchWindow(hub.ProjectId, activityId)!;
            CheckTarget(activityWindow, activityId, author.AgentId.Value, 1);
            CheckTarget(activityWindow, activityId, author.AgentId.Value, 2);
            activityWindow.Close();
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, activityId) is null, "close addressed side question");
            main.Activate();
            Invoke(Descendants<Button>(Realize(group.ChatItems.OfType<FlatThreadBarViewModel>().Single(row => row.Root == reply))).Single(button => button.Name == "SideQuestionButton"));
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, activityId) is { IsLoaded: true }, "reopen via divider");
            CheckTarget(main.FindOpenBranchWindow(hub.ProjectId, activityId)!, activityId, author.AgentId.Value, 3);
            var browser = main.FindOpenBranchWindow(hub.ProjectId, activityId)!;
            WaitFor(() => browser.QuestionDirectory.IsVisible && browser.QuestionList.Items.Count == 2, "two-column question history");
            Assert(browser.QuestionDirectory.ActualWidth >= 260 && browser.QuestionHeading.IsVisible,
                "question history did not show its friend list");
            Assert(Descendants<Button>(browser.QuestionList).Where(b => b.Name == "QuestionRow")
                .All(button => button.ActualWidth >= browser.QuestionDirectory.ActualWidth - 32), "friend rows must fill the directory");
            Save(browser, screenshots, "side-question-browser.png");
            browser.Width = 520;
            Drain();
            Assert(browser.QuestionDirectory.ActualWidth <= 62 && browser.Chat.ActualWidth >= 420, "narrow question browser");
            Save(browser, screenshots, "side-question-browser-narrow.png");
            browser.Width = 1120;
            Drain();
            var earlier = Descendants<Button>(browser.QuestionList).Single(button => button.DataContext is
                ConversationBranchesViewModel.QuestionRow row && row.Thread.BranchId == firstId);
            Invoke(earlier);
            WaitFor(() => main.FindOpenBranchWindow(hub.ProjectId, firstId) == browser && main.OpenChatWindows.Count == 1,
                "selecting a different recipient should reuse the same window");
            CheckTarget(browser, firstId, recipient, 4);
            main.Activate();
            Invoke(header);
            WaitFor(() => browser.IsClosed && main.OpenChatWindows.Count == 0, "toggle off while viewing an earlier question");
            CheckLists();
            var manage = ConversationBranchesWindow.Open(branches, group.Name, main);
            Drain();
            var list = (ListBox)manage.FindName("BranchList");
            Assert(list.Items.Cast<ConversationBranchItemViewModel>().Select(row => row.BranchId).SequenceEqual(ordinary),
                "branch management included a side or dropped ordinary rows");
            branches.ToggleSelectingCommand.Execute(null);
            branches.SelectAllCommand.Execute(null);
            Assert(branches.SelectedCount > 0 && !branches.SelectedForDelete.Any(item => item.IsSideQuestion),
                "select all included a hidden side question");
            branches.ToggleSelectingCommand.Execute(null);
            manage.Close();
            CheckOldHubSideQuestions(hub);
            var scopedMember = group.Members.Single(m => m.Name == "木木");
            Assert(scopedMember.IsClone && group.Members.All(m => m.Name != "青禾"), "clone leaked across source branches");
            var cloneActions = new ContextMenu { PlacementTarget = chat };
            MemberMenu.Build(cloneActions, group, scopedMember);
            cloneActions.IsOpen = true;
            Drain();
            Choose(cloneActions.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "旁问")));
            Assert(chat.ComposerQuestion.IsVisible && chat.QuestionName.Text == scopedMember.Name, "clone not selected");
            chat.Composer.Text = "只问分支克隆";
            var cloneIndex = attempts.Count;
            Submit(chat, cloneIndex + 1);
            Assert(attempts[cloneIndex].Command.SideQuestion?.RecipientAgentId == scopedMember.AgentId, "addressed original instead of clone");
            var cloneId = Commit(cloneIndex);
            var cloneQuestion = main.FindOpenBranchWindow(hub.ProjectId, cloneId)!;
            CheckTarget(cloneQuestion, cloneId, scopedMember.AgentId!.Value, 5);
            Assert(group.GetRouteModelPickers().Count > 1, "question picker filtering leaked into the ordinary group");
            Assert(cloneQuestion.ViewModel.SelectedGroup.Members.Count(m => m.IsClone) == 1
                && branches.ViewedBranchId == hub.B2 && group.Draft == "主窗口保留的草稿", "wrong clone scope or draft");
            CheckMemberQuestionAnchor(group, author, later.MessageId);
            group.ResetTimeline();
            group.Thread = null;
            CheckMemberQuestionAnchor(group, author, null);

            void CheckMemberQuestionAnchor(GroupViewModel chatGroup, MemberViewModel friend, Guid? expected)
            {
                var menu = new ContextMenu { PlacementTarget = chat };
                MemberMenu.Build(menu, chatGroup, friend, chatGroup.OpenMemberCommand);
                menu.IsOpen = true;
                Drain();
                Choose(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "旁问")));
                var dialog = chat;
                Assert(group.IsAsking && chat.ComposerQuestion.IsVisible, "member action did not use the current composer");
                chatGroup.Append(new MessageItemViewModel(null, "下一条", DateTimeOffset.UtcNow.AddSeconds(2))
                    { MessageId = Guid.NewGuid() });
                ((TextBox)dialog.FindName("Composer")).Text = "成员旁问";
                var index = attempts.Count;
                Submit(dialog, index + 1);
                var input = attempts[index].Command.SideQuestion!;
                Assert(input.SourceMessageId == expected && input.RecipientAgentId == friend.AgentId && input.SourceBranchId == hub.B2,
                    "member question did not preserve the anchor at draft creation");
                if (expected.HasValue)
                {
                    attempts[index].Result.SetException(new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "Synthetic rollback"));
                    WaitFor(() => dialog.SendButton.IsEnabled, "rollback from member action");
                    Invoke(dialog.CancelQuestionButton);
                }
                else
                {
                    var id = Commit(index);
                    Assert(header.IsVisible && branches.SideQuestions.Single(row => row.BranchId == id).SideQuestionSourceMessageId is null
                        && !group.ChatItems.OfType<FlatThreadBarViewModel>().Any(bar => bar.HasSideQuestions),
                        "anchorless question missed the header or added an unrelated divider");
                    CheckLists();
                }
            }
            Console.WriteLine("PASS: avatar draft, attachment previews and inline snapshots, cancel, rollback, timeout, incomplete receipt, stable retry, pinned sends, history, dividers, header, lists and legacy readback");
        }
        finally
        {
            foreach (var pop in main.OpenChatWindows.ToArray()) pop.Close();
            main.Close();
            model.Shutdown();
            ComposerAttachmentReader.StagingDirectory = previousDirectory;
            try { directory.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static void CheckOldHubSideQuestions(BranchHub hub)
    {
        var old = hub.Branches.First(row => row.IsSideQuestion);
        var empty = old with { BranchId = Guid.NewGuid(), MessageCount = 0, WorkspaceFolderLocked = false };
        var cleared = old with { BranchId = Guid.NewGuid(), MessageCount = 0, WorkspaceFolderLocked = true };
        hub.Branches.AddRange([empty, cleared]);
        var entries = new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true,
            ConversationBranches = true, SideQuestions = true };
        var gateway = new ServiceGateway(hub.Queries, hub.Commands, hub.Admin, hub.Events, entries: entries);
        var group = new GroupViewModel("测试", "", [], [], new ProjectMessageChannel(gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var branches = new ConversationBranchesViewModel(gateway, hub.ProjectId, group);
        group.ApplyRailBranches(hub.Queries.GetConversationBranchesAsync(hub.ProjectId).GetAwaiter().GetResult(), DateTimeOffset.UtcNow);
        Assert(group.RailBranches.Count() == 5 && group.RailTipBranches.All(row => !row.IsSideQuestion), "standalone rail exposed a side");
        group.SetBranches(branches);
        branches.ApplyProject(hub.B1, hub.Revision);
        WaitFor(() => branches.IsListLoaded, "old Hub readback");
        group.BeginNewConversation(branches);
        Assert(group.IsNewConversation && !group.CanEditComposer && !group.SendCommand.CanExecute(null)
            && group.ActiveComposer.HasNotice, "legacy Hub must not route a first message into an existing branch");
        group.CancelReplyCommand.Execute(null);
        Assert(branches.ViewedBranchId == hub.B2 && !branches.CanStartSideQuestion && branches.HasSideQuestions
            && branches.SideQuestions.Any(row => row.BranchId == cleared.BranchId)
            && branches.SideQuestions.All(row => row.BranchId != empty.BranchId)
            && !group.RailBranches.Any(row => row.IsSideQuestion), "old Hub enabled atomic send, auto-opened a side or lost readback");
        var menu = new ContextMenu();
        MemberMenu.Build(menu, group, new MemberViewModel("阿澈", "", default, default, default, "", [])
            { AgentId = hub.Agent("阿澈") }, null);
        Assert(!menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "旁问")), "old Hub exposed the avatar action");
        hub.Branches.Remove(empty);
        hub.Branches.Remove(cleared);
    }
}
