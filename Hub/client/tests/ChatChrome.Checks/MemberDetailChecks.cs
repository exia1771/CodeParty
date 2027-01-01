using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class ConversationBranchChecks
{
    public static void RunMemberDetail(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var previous = ShellLayoutStore.Shared;
        var folder = Directory.CreateTempSubdirectory("avatar-check-");
        try
        {
            using var fixture = Phase1MainWindowFixture.Open(width: 1230, height: 860, currentActivity: true);
            var store = ShellLayoutStore.Shared = new ShellLayoutStore(folder.FullName);
            var group = fixture.Group;
            var panel = fixture.ChatView.MemberPanel!;
            if (!panel.IsVisible) Invoke(fixture.ChatView.MembersAndTasksButton);
            WaitFor(() => panel.IsVisible, "open members for avatar check");
            var member = fixture.Alice;
            var now = DateTimeOffset.UtcNow;
            var receiver = member.Receiver;
            var runtime = receiver.Runtime!;
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActivitySince = receiver.ActivitySince, ActiveTurn = receiver.ActiveTurn,
                ReceiverInstanceId = receiver.ReceiverInstanceId, ReportedAt = now, ExpiresAt = now.AddMinutes(5),
                Runtime = runtime with { SessionUsage = runtime.Usage }
            }, true, now));
            member.UpdateQuota(new AgentQuotaView
            {
                Sources = [new ReceiverQuotaSourceView
                {
                    ConnectorId = Guid.NewGuid(), HarnessName = "Codex", Live = true, ReceivedAt = now,
                    Snapshot = new ReceiverQuotaSnapshot
                    {
                        ObservedAt = now,
                        Meters = [new ReceiverQuotaMeter { Id = "weekly", Label = "本周", Kind = "period",
                            Unit = "percent", Remaining = "92", ResetsAt = now.AddDays(7), Quality = "reported" },
                            new ReceiverQuotaMeter { Id = "credits", Label = "积分", Kind = "balance",
                            Unit = "credits", Remaining = "0", Quality = "reported" }]
                    }
                }]
            }, now);
            Phase1MainWindowFixture.Drain();
            var row = group.Activity.AllRows.Single(r => r.Member == member);
            var who = Descendants<Button>(panel).Single(b => b.Name == "OverflowWho" && b.DataContext == row);
            var title = Descendants<TextBlock>(panel).Single(b => b.Name == "StepNameText" && b.DataContext == row);
            Invoke(who);
            WaitFor(() => panel.MemberDetailPopup.DetailContent is { IsLoaded: true, IsVisible: true }, "list avatar");
            var surface = fixture.Window.MemberDetailSurface!;
            Assert(surface.Detail == panel.MemberDetailPopup.DetailContent && surface.Owner == fixture.Window,
                "list avatar bypassed the window popup");
            WaitFor(() => surface.Card.ActualWidth > 0 && surface.Opacity == 1, "avatar surface entrance");
            fixture.CaptureWindow(output, "avatar-list.png");
            var detail = panel.MemberDetailPopup.DetailContent!;
            var activity = detail.LiveRow;
            Assert(detail.ActivityCard.IsVisible && detail.ActivityCard.Background is SolidColorBrush { Color: var bg } && bg == Colors.White
                && activity.DataContext == row && activity.MemberStatusBar.DataContext == row.StatusBar
                && activity.StepButton.IsVisible && activity.StepNameText.Text == title.Text
                && !detail.Card.Turns.Any(t => t.IsRunning), "avatar detail duplicated or lost the live member row");
            Invoke(activity.StepButton);
            WaitFor(() => detail.SnapshotPopup.Current is { IsOpen: true, Child.IsVisible: true }, "avatar live plan popup");
            var planPanel = (ActivityFlyoutView)detail.SnapshotPopup.Current!.Child;
            Assert(planPanel.DataContext is ActivityFlyoutViewModel { IsPlanMode: true, IsTurnSnapshot: false }
                && Descendants<TextBlock>(planPanel).Count(t => t.Name == "StepText") == 4, "avatar did not show the current plan");
            Phase1MainWindowFixture.SaveElement(planPanel, output, "avatar-task-list.png");
            fixture.CaptureWindowWithOpenPopup(detail.SnapshotPopup.Current!, output, "avatar-with-tasks.png");
            planPanel.FlyoutClose.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(planPanel)!, 0, Key.Escape)
                { RoutedEvent = UIElement.PreviewKeyDownEvent });
            WaitFor(() => detail.SnapshotPopup.Current is null && activity.StepButton.IsKeyboardFocused, "return to avatar plan trigger");
            Assert(panel.MemberDetailPopup.IsOpen, "dismissing the plan closed the avatar too");
            Invoke(activity.MemberStatusBar.ToolsCountButton);
            WaitFor(() => detail.SnapshotPopup.Current is { IsOpen: true } && detail.SnapshotPopup.Current?.Child is ActivityFlyoutView { DataContext: ActivityFlyoutViewModel { IsActivityMode: true } },
                "open current tool details from avatar");

            detail.DismissChild();
            Assert(activity.CurrentSummaryButton.IsVisible && activity.OverflowActivityText.Text == row.ActivityText,
                "the detail view dropped the current operation");
            Invoke(activity.CurrentSummaryButton);
            WaitFor(() => detail.SnapshotPopup.Current?.Child is ActivityFlyoutView
                { DataContext: ActivityFlyoutViewModel { LocatedItem.Id: "timeline-p4" } }, "locate live operation");
            detail.DismissChild();
            detail.FocusFirst();
            var previousWidth = surface.Card.Width;
            Drag(surface.Placement, detail.HeaderMove, -45, -18);
            var grip = surface.Card.Children.OfType<ResizeHandles>().Single().Children.OfType<Thumb>()
                .Single(edge => Equals(edge.Tag, "BottomRight"));
            Drag(surface.Placement, grip, 366 - previousWidth, -42);
            Assert(Math.Abs(surface.Card.Width - 366) < 1 && detail.LiveRow.StepNameText.IsVisible
                && detail.DetailScroll.ScrollableWidth == 0, "narrow member detail clipped the task");
            fixture.CaptureWindow(output, "avatar-narrow.png");
            fixture.SetTheme(HarnessHub.Client.Appearance.ThemeChoice.Dark);
            Phase1MainWindowFixture.Drain();
            fixture.CaptureWindow(output, "avatar-dark.png");
            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            var expected = store.Current.MemberDetailPopup ?? throw new InvalidOperationException("No bounds saved for the avatar");
            Invoke(detail.CloseButton);
            WaitFor(() => fixture.Window.MemberDetailSurface is null, "close list avatar");
            ShellLayoutStore.Shared = new ShellLayoutStore(folder.FullName);
            var history = fixture.ChatView.MessageHistory;
            var messageAvatar = Descendants<Button>(history.ActiveList!).First(b => b.Name == "Avatar" && b.CommandParameter is MemberViewModel);
            Invoke(messageAvatar);
            WaitFor(() => fixture.Window.MemberDetailSurface is { IsVisible: true, Detail.IsLoaded: true }, "message avatar");
            var reopened = fixture.Window.MemberDetailSurface!;
            WaitFor(() => Math.Abs(reopened.Card.Width - expected.Width) < 1 && Math.Abs(reopened.Card.Height - expected.Height) < 1
                && Math.Abs(Canvas.GetLeft(reopened.Card) - expected.Left) < 1 && Math.Abs(Canvas.GetTop(reopened.Card) - expected.Top) < 1,
                "message and list avatars did not share stored bounds");
            Assert(reopened.Detail.FindName("EditFriendButton") is null && reopened.Detail.CloseButton.IsVisible, "unexpected avatar actions");
            reopened.Close();
            Console.WriteLine("PASS: list and message avatars share placement, live activity controls, nested plan and tool flyouts");
        }
        finally
        {
            ShellLayoutStore.Shared?.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            ShellLayoutStore.Shared = previous;
            folder.Delete(true);
        }

        static void Drag(PopupCardPlacement placement, Thumb handle, double dx, double dy)
        {
            Point pointer = new(30, 30);
            placement.Pointer = () => pointer;
            handle.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            pointer += new Vector(dx, dy);
            handle.RaiseEvent(new DragDeltaEventArgs(dx, dy) { RoutedEvent = Thumb.DragDeltaEvent });
            handle.RaiseEvent(new DragCompletedEventArgs(dx, dy, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Phase1MainWindowFixture.Drain();
        }
    }
}
