using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Shell;

internal static partial class SecondaryWindowsChecks
{
    internal static void CheckGroupManagement(string? output)
    {
        var old = ShellLayoutStore.Shared;
        var folder = Directory.CreateTempSubdirectory("hh-management-");
        var (friends, connectors) = FriendChoices();
        foreach (var friend in friends)
        {
            var receiver = connectors.First(c => c.AgentId == friend.AgentId);
            friend.UpdateHarness(receiver.HarnessName, receiver.HarnessVersion);
        }
        var shell = CreateShell(connectors, friends.ToArray(), folder.FullName);
        var store = ShellLayoutStore.Shared!;
        var host = new MainWindow(shell) { ShowActivated = false, ShowInTaskbar = false, Width = 1150, Height = 754 };
        static void Click(Button button)
        {
            Assert(button.IsVisible && button.IsEnabled, $"inaccessible {button.Name}");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
        }
        static double Resize(Grid panes, double dx)
        {
            var split = panes.Children.OfType<PopupPaneSplit>().Single();
            var start = panes.ColumnDefinitions[0].ActualWidth;
            var pointer = start;
            split.Pointer = () => pointer;
            split.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            pointer += dx;
            split.RaiseEvent(new DragDeltaEventArgs(dx, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            split.RaiseEvent(new DragCompletedEventArgs(dx, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Drain();
            Assert(Math.Abs(panes.ColumnDefinitions[0].ActualWidth - start - dx) < 1.1, "divider did not move");
            return panes.ColumnDefinitions[0].ActualWidth;
        }
        try
        {
            host.Show();
            Drain();
            var members = friends.Take(3).Select(friend =>
            {
                var member = new MemberViewModel(friend.Name, "无", friend.StartColor, friend.EndColor, friend.Presence, "", [])
                    { AgentId = friend.AgentId };
                member.UpdateHarness(friend.HarnessName, friend.HarnessVersion);
                member.UpdateConnection(1, DateTimeOffset.Now, false);
                return member;
            }).ToArray();
            var group = new GroupViewModel("Code Party", "群聊", [Colors.CadetBlue, Colors.SteelBlue],
                members, new StubChannel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
            group.ApplyDetails(group.Name, @"D:\Develop\CodeParty", null, 1);
            group.SetAvatarMembers(group.Members);
            group.ShowLatest("Codex", "群资料已更新，可以邀请新成员了。", DateTimeOffset.Now.AddMinutes(-2));
            shell.Groups.Add(group);
            shell.OpenGroupSettingsCommand.Execute(group);
            Drain();
            var editor = host.GroupManagementSurface!;
            PopupMotionChecks.WaitForRest(editor, editor.Card);
            Assert(editor.MemberCount.Text == "3" && editor.NameBox.Text == group.Name && editor.ProfilePane.IsVisible,
                "group management did not load the selected project");
            var target = MemberMenu.CaptureHostScope(editor.MemberList, group)!;
            Assert(target(), "member menu followed selected chat instead of pinned group");
            Save(host, output, "management.png");
            Click(editor.SearchButton);
            editor.SearchText.Text = "cod";
            Drain();
            Assert(editor.MemberList.Items.Count == 1 && editor.MemberCount.Text == "3", "member filter changed total");
            Click(editor.Clear);
            var width = Resize(editor.Panes, 68);
            var wide = editor.Card.Width;
            editor.Card.Width = 430;
            Drain();
            if (editor.BackButton.IsVisible) Click(editor.BackButton);
            Assert(!editor.MembersPane.IsVisible && editor.CompactInviteButton.IsVisible, "narrow profile lost invite");
            Click(editor.ShowMembersButton);
            Assert(editor.MembersPane.IsVisible && !editor.ProfilePane.IsVisible, "compact members not accessible");
            Click(editor.BackButton);
            editor.Card.Width = wide;
            Drain();
            Assert(Math.Abs(editor.MembersPane.ActualWidth - width) < 1, "compact layout overwrote split");
            editor.NameBox.Text = "群名草稿";
            Click(editor.InviteButton);
            var invite = host.InviteSurface!;
            PopupMotionChecks.WaitForRest(invite, invite.Card);
            Assert(!editor.IsEnabled && shell.InviteTargetGroup == group && invite.FriendChoicesList.Items.Count == 3,
                $"inviting from group included existing members or lost its owner ({invite.FriendChoicesList.Items.Count})");
            invite.Search();
            invite.SearchBox.Text = "Studio-PC";
            Drain();
            Assert(invite.FriendChoicesList.Items.Count == 2, "search ignored the receiver name");
            Click(invite.ToggleAll);
            invite.Escape();
            Drain();
            Assert(invite.WorkspaceList.Items.Count == 2 && invite.InviteSubmitButton.IsEnabled,
                "filtered selection lost its receiver fields");
            Save(host, output, "invite.png");
            Resize(invite.Panes, -41);
            shell.Settings.Theme = ThemeChoice.Dark;
            Drain();
            Save(host, output, "invite-dark.png");
            shell.Settings.Theme = ThemeChoice.Light;
            var selected = shell.InviteFriends.Choices.First(row => row.IsSelected);
            var connector = selected.SelectedConnector!.Connector;
            shell.InviteFriends.SetOutsideRootConfirmation(new OutsideRootConfirmation
            {
                Items = [new OutsideRootConfirmationItem(selected.Friend.AgentId!.Value, connector.ConnectorId,
                    selected.Friend.Name, "Linux", "/opt/project", "/opt/project", true, ["/home/demo"])],
                Fingerprint = OutsideRootConfirmation.ComputeFingerprint(shell.InviteFriends.Choices),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            });
            Drain();
            PopupMotionChecks.WaitForRest(invite.ConfirmPanel, invite.OutsideRootConfirmationCard);
            invite.Escape();
            Drain();
            Assert(!invite.ConfirmPanel.IsVisible && invite.IsOpen, "Esc dismissed the wrong level");
            shell.InviteFriends.Offer([], []);
            Drain();
            Assert(invite.EmptyPane.IsVisible && invite.Card.Width < 500, "empty list left the full-size window");
            Save(host, output, "invite-empty.png");
            Click(invite.EmptyRefresh);
            Assert(invite.RosterPane.IsVisible && invite.FriendChoicesList.Items.Count == 3 &&
                Math.Abs(invite.RosterPane.ActualWidth - (invite.Panes.ActualWidth * .35 - 41)) < 1.1,
                "refresh failed to restore the invitation split");
            Click(invite.CancelButton);
            Assert(editor.IsEnabled && editor.NameBox.Text == "群名草稿" && host.InviteSurface is null,
                "closing child invite discarded the parent draft");
            var started = false;
            editor.RequestClose(() => started = true);
            Drain();
            Click(editor.Keep);
            Assert(!started, "canceling discard started a side question");
            Assert(editor.IsOpen && editor.NameBox.Text == "群名草稿", "keep lost the draft");
            Click(editor.CloseButton);
            Click(editor.DiscardButton);
            Assert(!target() && host.GroupManagementSurface is null, "stale folder picker remained active");
            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            ShellLayoutStore.Shared = new ShellLayoutStore(folder.FullName);
            shell.OpenGroupSettingsCommand.Execute(group);
            Drain();
            var next = host.GroupManagementSurface!;
            PopupMotionChecks.WaitForRest(next, next.Card);
            Assert(Math.Abs(next.MembersPane.ActualWidth - width) < 1.1 && next.NameBox.Text == group.Name,
                $"reopening group: expected {width}/{group.Name}, got {next.MembersPane.ActualWidth}/{next.NameBox.Text}");
            Save(host, output, "management-resized.png");

            // An in-flight hover read must not replace a roster refreshed by an invitation.
            var unopened = new GroupViewModel("预览", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new StubChannel());
            var outdated = unopened.BeginRailTipRead();
            unopened.CompleteRailTipRead(members, DateTimeOffset.UtcNow);
            unopened.CompleteRailTipRead([], DateTimeOffset.UtcNow, outdated);
            Assert(unopened.DetailMembers.Count == members.Length, "an old read overwrote the new roster");
            Console.WriteLine("PASS: group management, member search, shared invite, refresh, confirmation, draft and independent splits");
        }
        finally
        {
            host.Close();
            Drain();
            ShellLayoutStore.Shared?.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            ShellLayoutStore.Shared = old;
            folder.Delete(true);
        }
    }
}
