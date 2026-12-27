using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;

internal static partial class ConversationBranchChecks
{
    private static void CheckMemberSessionResourceBusyAndComposerErrors(string? screenshots)
    {
        using var hub = new BranchHub();
        hub.EmitFriendMessage("小岚", hub.B1);
        hub.OpenRow("小岚", hub.B3, BranchNativeHistories.Resumed, null);
        hub.IdleRow("小岚", hub.B3);
        hub.EmitFriendMessage("小岚", hub.B3);

        var directory = Directory.CreateTempSubdirectory("HarnessHub-member-session-error-");
        var model = new MainWindowViewModel(
            new WindowInfo(),
            WrapBranchQueries(hub, "成员报错去重检查", 0),
            hub.Commands,
            hub.Admin,
            hub.Events,
            new AvatarStore(directory.FullName));
        var main = new MainWindow(model) { Width = 1680, Height = 840, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            main.Show();
            WaitFor(() => !model.IsLoading
                && model.SelectedGroup is { IsHistoryLoading: false, Branches.IsListLoaded: true, WorkspaceSessions.Members.Count: 5 } ready
                && ready.Branches.Members.Count == 5
                && ready.Branches.Members.All(row => row.Phase != BranchMemberPhase.Unknown),
                "main window conversation and workspace sessions ready");

            var mainGroup = model.SelectedGroup!;
            var mainChat = (ChatView)main.FindName("ChatView");
            var mainHistory = (ChatHistoryHost)mainChat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(mainHistory);
            var mainFriends = mainChat.MemberPanel ?? throw new InvalidOperationException("main window MemberPanel missing");

            VerifyMemberBusyAndComposerErrors(
                hub, main, mainChat, mainGroup, mainFriends,
                label: "MainWindow",
                screenshots: screenshots,
                busyShot: "member-busy-main-window.png",
                closedAvatarShot: "member-closed-avatar-busy-main.png",
                bgTasksAvatarShot: "member-bg-tasks-avatar-busy-main.png",
                sendFailShot: "member-busy-main-send-failure.png");

            // Standalone ChatWindow entry (pinned to B3 where 小岚 is open and idle).
            model.OpenBranchWindow(mainGroup, hub.B3);
            WaitFor(() => Application.Current.Windows.OfType<ChatWindow>().Count() == 1, "standalone ChatWindow opened");
            var pop = Application.Current.Windows.OfType<ChatWindow>().Single();
            pop.Width = 1680;
            pop.Height = 840;
            WaitFor(() => pop.ViewModel.SelectedGroup is { IsHistoryLoading: false, Branches.IsListLoaded: true, WorkspaceSessions.Members.Count: 5 } popReady
                && popReady.Branches.ViewedBranchId == hub.B3
                && popReady.Branches.Members.Count == 5
                && popReady.Branches.Members.All(row => row.Phase != BranchMemberPhase.Unknown),
                "standalone ChatWindow conversation and workspace sessions ready");

            var popGroup = pop.ViewModel.SelectedGroup!;
            var popChat = (ChatView)pop.FindName("Chat");
            var popHistory = (ChatHistoryHost)popChat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(popHistory);
            var popOverview = (OverviewPanel)pop.FindName("OverviewPane");
            var popFriends = (ActivityOverflowView)popOverview.FindName("FriendsList");

            VerifyMemberBusyAndComposerErrors(
                hub, pop, popChat, popGroup, popFriends,
                label: "ChatWindow",
                screenshots: screenshots,
                busyShot: "member-busy-chat-window.png",
                closedAvatarShot: "member-closed-avatar-busy-chat.png",
                bgTasksAvatarShot: "member-bg-tasks-avatar-busy-chat.png",
                sendFailShot: "member-busy-chat-send-failure.png");

            pop.Close();
            WaitFor(() => !Application.Current.Windows.OfType<ChatWindow>().Any(), "standalone ChatWindow closed");
        }
        finally
        {
            foreach (var window in Application.Current.Windows.OfType<ChatWindow>().ToArray()) window.Close();
            main.Close();
            Drain();
            try { directory.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine("PASS: member session resource-busy error stays in ActivityOverflowView only when triggered there/visible, surfaces once in ChatView when triggered from chat avatar with members closed, and preserves composer errors and other notices (MainWindow + ChatWindow)");
    }

    private static void VerifyMemberBusyAndComposerErrors(
        BranchHub hub,
        Window window,
        ChatView chat,
        GroupViewModel group,
        ActivityOverflowView friends,
        string label,
        string? screenshots,
        string busyShot,
        string closedAvatarShot,
        string bgTasksAvatarShot,
        string sendFailShot)
    {
        var membersBtn = (Button)chat.FindName("MembersAndTasksButton");
        if (!friends.IsVisible) Invoke(membersBtn);
        WaitFor(() => friends.IsVisible, $"{label}: members panel did not open");
        window.UpdateLayout();
        Drain();

        var overflowAvatar = Descendants<Button>(friends)
            .FirstOrDefault(button => button.Name == "OverflowWho"
                && button.DataContext is ActivityRowViewModel row
                && row.Name == "小岚"
                && button.ContextMenu is not null);
        Assert(overflowAvatar is not null, $"{label}: member avatar for 小岚 not found in ActivityOverflowView");

        var workspace = group.WorkspaceSessions!;
        var workspaceErrorRow = (FrameworkElement)friends.FindName("WorkspaceErrorRow");
        var barSessionNotice = (FrameworkElement)chat.FindName("BarSessionNotice");
        var barSessionError = (FrameworkElement)chat.FindName("BarSessionError");
        var xiaolanMembershipId = hub.Membership("小岚");

        Button FindChatAvatar()
        {
            var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList
                ?? throw new InvalidOperationException($"{label}: ChatHistoryHost ActiveList missing");
            var friendMsg = group.Items.OfType<MessageItemViewModel>()
                .FirstOrDefault(m => m.Author?.MembershipId == xiaolanMembershipId);
            if (friendMsg is not null)
            {
                list.ScrollIntoView(friendMsg);
                list.UpdateLayout();
                Drain();
            }
            var avatar = Descendants<Button>(list)
                .FirstOrDefault(btn => btn.ContextMenu is not null
                    && btn.CommandParameter is MemberViewModel author
                    && author.MembershipId == xiaolanMembershipId);
            Assert(avatar is not null, $"{label}: chat message avatar for 小岚 not found in ChatView");
            return avatar!;
        }

        void TriggerRestartFailure(Button menuTarget, HarnessHubBusinessException failure, string expectedMessage)
        {
            hub.SessionFailure = failure;
            var menu = menuTarget.ContextMenu!;
            menu.PlacementTarget = menuTarget;
            menu.IsOpen = true;
            Drain();
            var restartItem = menu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, MemberSessionAction.Title));
            Assert(restartItem is { IsEnabled: true }, $"{label}: {MemberSessionAction.Title} menu item unavailable");
            restartItem!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            WaitFor(() => !workspace.IsBusy && workspace.Error == expectedMessage,
                $"{label}: expected WorkspaceSessions.Error '{expectedMessage}', got '{workspace.Error}'");
            window.UpdateLayout();
            Drain();
        }

        // 1. Trigger from 「全部成员」: visible ONLY in ActivityOverflowView, NOT duplicated above composer.
        const string specificBusy = "请等待该分支的后台工作完成后再重试会话。";
        TriggerRestartFailure(overflowAvatar!, new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, specificBusy), specificBusy);
        Assert(workspaceErrorRow.IsVisible
            && Descendants<TextBlock>(workspaceErrorRow).Any(tb => tb.IsVisible && tb.Text == specificBusy),
            $"{label}: ActivityOverflowView did not show specific resource-busy message");
        Assert(!barSessionError.IsVisible && !barSessionNotice.IsVisible
            && !Descendants<TextBlock>(barSessionNotice).Any(tb => tb.IsVisible && tb.Text == specificBusy),
            $"{label}: ChatView BarSessionNotice duplicated specific resource-busy error above composer");

        var genericBusy = Loc.T("Conn.0029");
        TriggerRestartFailure(overflowAvatar!, new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, string.Empty), genericBusy);
        var overflowTexts = Descendants<TextBlock>(workspaceErrorRow).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
        Assert(workspaceErrorRow.IsVisible && overflowTexts.Contains(genericBusy),
            $"{label}: ActivityOverflowView WorkspaceErrorRow did not display '{genericBusy}'");
        var barTexts = Descendants<TextBlock>(barSessionNotice).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
        Assert(!barSessionError.IsVisible && !barSessionNotice.IsVisible && !barTexts.Contains(genericBusy),
            $"{label}: ChatView BarSessionNotice duplicated '{genericBusy}' above composer (visible={barSessionNotice.IsVisible}, texts=[{string.Join(" | ", barTexts)}])");
        Save(window, screenshots, busyShot);

        // 2. Closing 「全部成员」 must NOT replay the member-panel error above the composer.
        Invoke(membersBtn);
        WaitFor(() => !friends.IsVisible, $"{label}: members panel did not close");
        window.UpdateLayout();
        Drain();
        Assert(!barSessionError.IsVisible && !barSessionNotice.IsVisible,
            $"{label}: closing ActivityOverflowView leaked its error into BarSessionNotice");

        // 3. With 「全部成员」 closed, triggering from real chat message avatar menu MUST show one visible error in BarSessionError.
        var chatAvatar = FindChatAvatar();
        TriggerRestartFailure(chatAvatar, new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, string.Empty), genericBusy);
        var closedBarTexts = Descendants<TextBlock>(barSessionError).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
        Assert(!friends.IsVisible && barSessionNotice.IsVisible && barSessionError.IsVisible && closedBarTexts.Contains(genericBusy),
            $"{label}: closed-panel chat avatar failure did not surface a single visible error in BarSessionError");
        Save(window, screenshots, closedAvatarShot);

        // 4. Re-opening 「全部成员」 hands display to the member panel and collapses BarSessionError (still only 1 visible copy).
        Invoke(membersBtn);
        WaitFor(() => friends.IsVisible, $"{label}: members panel did not reopen");
        window.UpdateLayout();
        Drain();
        Assert(workspaceErrorRow.IsVisible && !barSessionError.IsVisible && !barSessionNotice.IsVisible,
            $"{label}: reopening ActivityOverflowView left duplicate BarSessionError visible");

        // 5. While 「全部成员」 is open, triggering from chat message avatar menu also avoids duplication.
        chatAvatar = FindChatAvatar();
        TriggerRestartFailure(chatAvatar, new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, string.Empty), genericBusy);
        Assert(workspaceErrorRow.IsVisible && !barSessionError.IsVisible && !barSessionNotice.IsVisible,
            $"{label}: chat avatar failure while ActivityOverflowView is visible duplicated error in BarSessionError");

        // 6. While the card stays open but switched in-card to 「后台任务」 (hiding the members page & WorkspaceErrorRow):
        //    - Switching away from the members page must not leak its previous error to the composer.
        //    - Triggering ResourceBusy from the chat message avatar menu MUST show one visible error in BarSessionError.
        //    - Returning to the members page via BackButton deduplicates back to WorkspaceErrorRow only.
        if (!group.Background.IsAvailable) group.Background.SetAvailable(true);
        friends.ShowBackgroundTasks(focusFirst: false, animate: false);
        window.UpdateLayout();
        Drain();
        Assert(friends.IsVisible && friends.IsShowingBackgroundTasks && !friends.IsMembersPageVisible
            && !workspaceErrorRow.IsVisible && !barSessionError.IsVisible && !barSessionNotice.IsVisible,
            $"{label}: switching to BackgroundTasksView left WorkspaceErrorRow visible or leaked old error into BarSessionError");

        chatAvatar = FindChatAvatar();
        TriggerRestartFailure(chatAvatar, new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, string.Empty), genericBusy);
        var bgBarTexts = Descendants<TextBlock>(barSessionError).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
        Assert(friends.IsVisible && friends.IsShowingBackgroundTasks && !workspaceErrorRow.IsVisible
            && barSessionNotice.IsVisible && barSessionError.IsVisible && bgBarTexts.Contains(genericBusy),
            $"{label}: chat avatar failure while BackgroundTasksView is shown did not render a single visible error in BarSessionError");
        Save(window, screenshots, bgTasksAvatarShot);

        var backgroundView = (BackgroundTasksPanelView)friends.FindName("BackgroundTasksView");
        var backButton = (Button)backgroundView.FindName("BackButton");
        Invoke(backButton);
        WaitFor(() => !friends.IsShowingBackgroundTasks && friends.IsMembersPageVisible,
            $"{label}: BackButton did not return ActivityOverflowView to the members page");
        window.UpdateLayout();
        Drain();
        Assert(workspaceErrorRow.IsVisible && !barSessionError.IsVisible && !barSessionNotice.IsVisible,
            $"{label}: returning from BackgroundTasksView to members page did not deduplicate BarSessionError");

        // 6. Verify composer/input-area own send failure (failed message bubble + retry) and attachment/blocked-send notice still display.
        hub.SessionFailure = null;
        var messageCountBefore = group.Items.OfType<MessageItemViewModel>().Count();
        hub.NextSendFailure = new HarnessHubBusinessException(BusinessErrorCodes.ServiceUnreachable, "synthetic send failure");
        group.Draft = $"{label} 合成发送失败测试";
        group.SendCommand.Execute(null);
        WaitFor(() => group.Items.OfType<MessageItemViewModel>().Count() > messageCountBefore
            && group.Items.OfType<MessageItemViewModel>().Last() is { IsFailed: true, SendError.Length: > 0 },
            $"{label}: failed send message did not surface in timeline");
        var failedMessage = group.Items.OfType<MessageItemViewModel>().Last();
        var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
        list.ScrollIntoView(failedMessage);
        list.UpdateLayout();
        Drain();
        var statusText = Descendants<TextBlock>(list)
            .FirstOrDefault(tb => tb.Name == "StatusText" && ReferenceEquals(tb.DataContext, failedMessage) && tb.IsVisible);
        var retryButton = Descendants<Button>(list)
            .FirstOrDefault(btn => ReferenceEquals(btn.DataContext, failedMessage) && Equals(btn.Content, Loc.T("Chat.0595")) && btn.IsVisible);
        Assert(statusText is not null && !string.IsNullOrWhiteSpace(statusText.Text) && retryButton is not null,
            $"{label}: failed send bubble error or retry button missing");

        var blockedAttachment = new ComposerAttachmentViewModel("broken.txt", false, _ => { });
        blockedAttachment.Fail("合成附件读取失败");
        group.Composer.Items.Add(blockedAttachment);
        group.Draft = "带异常附件的合成草稿";
        group.ExplainBlockedSendCommand.Execute(null);
        window.UpdateLayout();
        Drain();
        var composerNotice = (TextBlock)chat.FindName("ComposerNotice");
        Assert(composerNotice.IsVisible && composerNotice.Text == group.Composer.SendBlockReason,
            $"{label}: ComposerNotice did not display composer attachment/blocked-send error");
        Assert(workspaceErrorRow.IsVisible && !barSessionError.IsVisible && !barSessionNotice.IsVisible,
            $"{label}: BarSessionNotice unexpectedly appeared alongside composer error while WorkspaceSessions.Error is active");
        Save(window, screenshots, sendFailShot);

        // 7. Clean up composer error and verify other necessary BarSessionNotice items (e.g. ChatLocateFeedback) still display.
        group.Composer.Items.Remove(blockedAttachment);
        group.Composer.Notice = null;
        group.Draft = string.Empty;
        var locateFeedback = (TextBlock)chat.FindName("ChatLocateFeedback");
        locateFeedback.Text = "合成定位提示";
        locateFeedback.Visibility = Visibility.Visible;
        window.UpdateLayout();
        Drain();
        Assert(barSessionNotice.IsVisible && locateFeedback.IsVisible && !barSessionError.IsVisible,
            $"{label}: BarSessionNotice failed to show other necessary session/chat feedback");
        locateFeedback.Visibility = Visibility.Collapsed;
        locateFeedback.Text = string.Empty;
        window.UpdateLayout();
        Drain();
        Assert(!barSessionNotice.IsVisible && workspaceErrorRow.IsVisible,
            $"{label}: BarSessionNotice did not collapse after clearing locate feedback while WorkspaceSessions.Error remained in ActivityOverflowView");
    }
}
