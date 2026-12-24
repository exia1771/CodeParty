using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class ConversationBranchChecks
{
    // Use the actual branch window and the production AppearanceManager. Palette-only snapshots
    // miss the backdrop that HubWindowChrome installs after SourceInitialized.
    public static void CheckSurfaceModes(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        var group = new GroupViewModel("Synthetic branch surfaces", "Synthetic data", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 900, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        var appearance = new AppearanceManager(window);
        window.Show();
        ContextMenu? menu = null;
        try
        {
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                var branches = group.Branches!;
                var branchWindow = chat.OpenBranches()!;
                WaitFor(() => branches.IsListLoaded && branches.Branches.Count == 5, "branch surface rows");
                Drain();
                var row = Descendants<Border>(branchWindow).First(item => item.Name == "Row"
                    && item.DataContext is ConversationBranchItemViewModel { IsViewed: true });
                CheckSolid();
                Save(branchWindow, screenshots, $"branch-solid-{theme}.png");

                // 2026-11-10 Exia: the scrollbar sat on top of the rows' rename / delete buttons. It now has its own column.
                var height = branchWindow.Height;
                branchWindow.Height = 420;
                Drain();
                var list = (ListBox)branchWindow.FindName("BranchList");
                var bar = Descendants<ScrollBar>(list).First(item => item.Orientation == Orientation.Vertical);
                var barLeft = bar.TranslatePoint(new Point(), list).X;
                Assert(bar.IsVisible && Descendants<Border>(list).Where(item => item.Name == "Row" && item.IsVisible)
                        .All(item => item.TranslatePoint(new Point(item.ActualWidth, 0), list).X <= barLeft + .5),
                    "the branch list scrollbar overlaps the rows");
                Save(branchWindow, screenshots, $"branch-scroll-{theme}.png");
                branchWindow.Height = height;
                Drain();

                menu = chat.BuildBranchMenu(branches);
                menu.PlacementTarget = (FrameworkElement)chat.FindName("ConversationHeading");
                menu.Placement = PlacementMode.Bottom;
                menu.IsOpen = true;
                Drain();
                Assert(menu.Background is SolidColorBrush { Color.A: 255 }
                    && Descendants<Border>(menu).Any(border => Equals(border.Background, menu.Background)),
                    "branch quick list does not paint its opaque ordinary surface");
                SaveElement(menu, screenshots, $"branch-menu-{theme}.png");
                menu.IsOpen = false;

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                Drain();
                if (appearance.SeeThroughActive)
                {
                    Assert(branchWindow.Background is SolidColorBrush { Color.A: 0 }
                        && row.Background is LinearGradientBrush && row.BorderBrush is LinearGradientBrush,
                        "branch surfaces did not opt into see-through glass");
                }
                else CheckSolid();

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                Drain();
                CheckSolid();
                Assert(Descendants<Border>(branchWindow).Contains(row), "appearance changes rebuilt the branch row");
                branchWindow.Close();

                // A window opened after turning see-through off must also start opaque.
                branchWindow = chat.OpenBranches()!;
                Drain();
                Assert(branchWindow.Background is SolidColorBrush { Color.A: 255 }, "a reopened branch window restored a translucent backdrop");
                branchWindow.Close();

                void CheckSolid()
                {
                    Assert(branchWindow.Background is SolidColorBrush { Color.A: 255 }
                        && branchWindow.Template.FindName("WindowSurface", branchWindow) is Border { Background: SolidColorBrush { Color.A: 255 } },
                        "branch window still has a translucent backdrop with see-through off");
                    Assert(row.Background is SolidColorBrush { Color.A: 255 } && row.BorderBrush is SolidColorBrush { Color.A: 255 },
                        "ordinary branch rows do not have an opaque card and a flat border");
                    if (row is LiquidBorder liquid)
                        Assert(new[] { liquid.Sheen, liquid.Lens, liquid.Caustic, liquid.InnerRim }
                            .All(brush => brush is SolidColorBrush { Color.A: 0 }), "ordinary branch row retains glass highlights");
                }
            }
            CheckManagerRows(chat.OpenBranches()!, hub, screenshots);
            CheckManagerActivity(chat.OpenBranches()!, group, hub, appearance, screenshots);
            Console.WriteLine("PASS: branch rows, keyboard, selection, split and stacked member lists, light/dark surfaces and glass toggles");
        }
        finally
        {
            if (menu is not null) menu.IsOpen = false;
            window.Close();
        }
    }

    private static void CheckManagerActivity(ConversationBranchesWindow dialog, GroupViewModel group, BranchHub hub,
        AppearanceManager appearance, string? screenshots)
    {
        var model = dialog.Model;
        var start = DateTimeOffset.UtcNow.AddSeconds(-61);
        var first = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "activity-b1",
            StartedAt = start, NativeProgressAt = start.AddSeconds(1) };
        var second = first with { ExecutionId = Guid.NewGuid(), ActionId = "activity-b2", NativeProgressAt = null };
        hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, null);
        static CounterValue C(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.test" };
        var runtime = BranchRuntime(100, 1, "1") with
        {
            Context = new() { UsedTokens = C(184_000), WindowTokens = new() { Value = 1_000_000,
                Quality = MetricQuality.Reported }, Basis = ContextBasis.ExactWindow },
            SessionUsage = new() { Coverage = "self", InputTokens = C(100_000), CachedInputTokens = C(98_000),
                OutputTokens = C(1200), ReasoningOutputTokens = C(0) },
            OutputThroughput = new() { SampleId = "synthetic", TimingBasis = ReceiverTimingBases.TurnElapsed,
                Scope = ReceiverThroughputScopes.Turn, TokenBasis = ReceiverTokenBases.MainLoopOutput,
                OutputTokens = C(835), ElapsedMs = C(10_000) }
        };
        hub.ReportBranch(hub.B1, ReceiverActivities.Responding, runtime, first);
        hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 3, "2"), second);
        var member = group.Members.Single(m => m.Name == "小岚");
        ReceiverWorkView Work(Guid id, string task, string command) => new()
        {
            AgentId = member.AgentId!.Value, AgentName = member.Name, MembershipId = member.MembershipId!.Value,
            BranchId = id, SessionKey = "synthetic-" + id.ToString("N"), Revision = 1, ReceivedAt = start, Current = true,
            Snapshot = new ReceiverWorkSnapshot
            {
                UpdatedAt = start, Files = [],
                Plan = [new() { Id = "check", Text = task, Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = start },
                        new() { Id = "end", Text = "核对结果", Status = ReceiverWorkPlanStatuses.Pending }],
                Steps = [new() { PlanEntryId = "check", Items = [
                    new() { Id = "read", Kind = ReceiverWorkItemKinds.Read, Title = "检查布局",
                        Status = ReceiverWorkItemStatuses.Completed, StartedAt = start, EndedAt = start.AddSeconds(2) },
                    new() { Id = "edit", Kind = ReceiverWorkItemKinds.Edit, Title = "更新会话窗口",
                        Status = ReceiverWorkItemStatuses.Completed, StartedAt = start.AddSeconds(3), EndedAt = start.AddSeconds(9) },
                    new() { Id = "run", Kind = ReceiverWorkItemKinds.Command,
                    Command = command, Status = ReceiverWorkItemStatuses.Running, StartedAt = start.AddSeconds(40) }] }]
            }
        };
        hub.WorkItems.Add(Work(hub.B1, "检查会话分支布局", "dotnet build"));
        hub.WorkItems.Add(Work(hub.B2, "运行界面检查", "dotnet test"));
        Pump(model.RefreshSessionsAsync());
        static bool Shows(ConversationBranchesWindow window, string text) =>
            Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text == text);
        static int Summaries(ConversationBranchesWindow window) =>
            Descendants<StackPanel>(window).Count(s => s.Name == "ActivitySummary" && s.IsVisible);
        void Switch(Guid id)
        {
            Invoke(Descendants<Button>(dialog).Single(b => b.Name == "BranchAction" && b.DataContext == Row(model, id)));
            WaitFor(() => model.ViewedBranchId == id, "branch change");
        }
        WaitFor(() => Summaries(dialog) == 1 && Shows(dialog, "dotnet build") && Shows(dialog, "1/2"), "confirmed B1 activity");
        Assert(!Descendants<Button>((FrameworkElement)dialog.FindName("MembersSection")).Any(b => b.IsVisible) &&
            !Shows(dialog, "dotnet test"), "activity leaked another branch or offered state changes");
        var metrics = Descendants<WrapPanel>(dialog).Single(p => p.Name == "ActivityMetrics" && p.IsVisible);
        Assert(Descendants<HubIcon>(metrics).Count(i => i.IsVisible) == 3 && Shows(dialog, "98.0%") &&
            Descendants<TextBlock>(metrics).Any(t => t.IsVisible && t.Text.Contains("83.5")), "missing command/read/edit, cache or throughput");
        appearance.Apply(ThemeChoice.Light, materialRequested: false, seeThroughRequested: false);
        Drain();
        Save(dialog, screenshots, "branch-active-light.png");
        appearance.Apply(ThemeChoice.Dark, materialRequested: false, seeThroughRequested: false);
        Drain();
        Save(dialog, screenshots, "branch-active-dark.png");
        var pinned = new GroupViewModel("合成分支群", "", [Colors.Teal], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId, PinnedBranchId = hub.B2 };
        using var connection = new ProjectConnection(hub.Gateway, pinned, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var other = ConversationBranchesWindow.Open(pinned.Branches!, pinned.Name, null);
        try
        {
            Pump(other.Model.RefreshSessionsAsync());
            WaitFor(() => other.Model.Members.Any(m => m.Name == "小岚" && m.BranchId == hub.B2), "pinned branch");
            Assert(Summaries(other) == 0 && !Shows(other, "dotnet build"), "unconfirmed pinned turn borrowed activity");
            hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 3, "2"),
                second with { NativeProgressAt = start.AddSeconds(1) });
            Pump(other.Model.RefreshSessionsAsync());
            Pump(model.RefreshSessionsAsync());
            WaitFor(() => Shows(other, "dotnet test") && Shows(dialog, "dotnet build"), "independent branch activities");
            Assert(!Shows(other, "dotnet build") && !Shows(dialog, "dotnet test"), "independent windows mixed work");
            static double Context(ConversationBranchesWindow window) =>
                Descendants<ContextRing>(window).Single(ring => ring.IsVisible).Value;
            Assert(Math.Abs(Context(other) - .75) < .001 && Math.Abs(Context(dialog) - .184) < .001,
                "the member context rings did not follow their respective branch reports");
            Save(other, screenshots, "branch-active-pinned.png");
            Switch(hub.B2);
            WaitFor(() => Shows(dialog, "dotnet test") && !Shows(dialog, "dotnet build"), "selected B2 activity");
            Assert(Context(dialog) == Context(other) && !Shows(dialog, "98.0%"), "switch left prior session metrics on screen");
            Switch(hub.B1);
            WaitFor(() => Shows(dialog, "dotnet build") && !Shows(dialog, "dotnet test"), "restored B1 activity");
            dialog.Width = 360;
            Drain();
            Assert(Descendants<WrapPanel>(dialog).Single(p => p.Name == "ActivityMetrics" && p.IsVisible).ActualHeight > 20,
                "narrow metrics did not wrap");
            Save(dialog, screenshots, "branch-active-narrow.png");
            hub.ReportBranch(hub.B1, ReceiverActivities.Idle, BranchRuntime(100, 1, "1"));
            Pump(model.RefreshSessionsAsync());
            WaitFor(() => Summaries(dialog) == 0 && Shows(other, "dotnet test"), "ended activity isolation");
        }
        finally { other.Close(); dialog.Close(); }
    }

    private static void CheckManagerRows(ConversationBranchesWindow dialog, BranchHub hub, string? screenshots)
    {
        var model = dialog.Model;
        dialog.Activate();
        Drain();
        Button Action(string name, Guid id) => Descendants<Button>(dialog).Single(b => b.Name == name &&
            b.DataContext is ConversationBranchItemViewModel row && row.BranchId == id);
        void KeyDown(UIElement element, Key key, RoutedEvent routed)
        {
            element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!,
                Environment.TickCount, key) { RoutedEvent = routed });
            Drain();
        }
        var list = (ListBox)dialog.FindName("BranchList");
        var memberScroll = (ScrollViewer)dialog.FindName("MemberScroll");
        var members = (ItemsControl)dialog.FindName("MemberList");
        var heading = (TextBlock)dialog.FindName("BranchTitle");
        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(dialog).TransformBounds(new Rect(element.RenderSize));
        Assert(Bounds(list).Right < Bounds(memberScroll).Left && Bounds(memberScroll).Top < Bounds(list).Bottom &&
            Descendants<Avatar>(members).Count() == model.Members.Count,
            "default branch manager did not place members beside the branch list");
        var status = Descendants<TextBlock>(members).First(text => text.Name == "MemberStatus");
        var initialStatus = status.Text;
        Invoke(Action("BranchAction", hub.B2));
        WaitFor(() => model.ViewedBranchId == hub.B2 && heading.Text.Contains(Row(model, hub.B2).Title, StringComparison.Ordinal)
            && status.Text != initialStatus && status.DataContext is BranchMemberStatusViewModel { Phase: BranchMemberPhase.Closed },
            "member heading and status on the viewed branch");
        Save(dialog, screenshots, "branch-split-viewed.png");
        Invoke(Action("BranchAction", hub.B1));
        WaitFor(() => model.ViewedBranchId == hub.B1 && heading.Text == Row(model, hub.B1).Title && status.Text == initialStatus,
            "member list after returning to the first branch");
        dialog.Width = 1160;
        Drain();
        Assert(list.ActualWidth < 300 && Bounds(list).Right < Bounds(memberScroll).Left,
            "wide manager stretched its navigation pane");
        var friend = Descendants<Border>(members).First(b => b.Name == "MemberRow");
        var menu = friend.ContextMenu!;
        menu.PlacementTarget = friend;
        menu.IsOpen = true;
        Drain();
        Assert(menu.IsOpen && menu.Items.Count > 0, "branch member context menu did not resolve its member");
        menu.IsOpen = false;
        dialog.Width = dialog.MinWidth;
        dialog.Height = dialog.MinHeight;
        Drain();
        Assert(Bounds(list).Bottom < Bounds(memberScroll).Top && memberScroll.ViewportHeight > 0
            && Bounds(memberScroll).Bottom <= dialog.ActualHeight && memberScroll.ScrollableHeight > 0,
            "narrow member list was not reachable below the branch list");
        memberScroll.ScrollToBottom();
        Drain();
        Assert(memberScroll.VerticalOffset > 0 && Bounds(Descendants<Border>(members).Last(b => b.Name == "MemberRow")).Bottom
            <= Bounds(memberScroll).Bottom + 1, "narrow member list could not scroll to the last friend");
        Save(dialog, screenshots, "branch-minimum-last-member.png");
        memberScroll.ScrollToTop();
        dialog.Height = 560;
        Drain();
        var second = Action("BranchAction", hub.B2);
        var container = Descendants<Border>(dialog).Single(b => b.Name == "Row" && b.DataContext == second.DataContext);
        Assert(container.InputHitTest(new Point(20, 18)) is DependencyObject titleHit && second.IsAncestorOf(titleHit) &&
            container.InputHitTest(new Point(container.ActualWidth - 14, container.ActualHeight - 9)) is DependencyObject blankHit &&
            second.IsAncestorOf(blankHit), "title or trailing whitespace did not hit the view action");
        Assert(second.Focus(), "branch row was not focusable");
        Drain();
        KeyDown(second, Key.Enter, Keyboard.KeyDownEvent);
        WaitFor(() => model.ViewedBranchId == hub.B2, "Enter on the branch row");
        var rename = Action("RenameButton", hub.B2);
        var popOut = Action("WindowButton", hub.B2);
        Assert(!Descendants<Button>(list).Any(b => b.Name is "RenameButton" or "WindowButton" or "DeleteButton")
            && popOut.IsVisible && popOut.Focus() && popOut.CommandParameter == Row(model, hub.B2),
            "actions were left on rows or targeted a different branch");
        Assert(popOut.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
            rename.IsKeyboardFocused, "Tab did not reach rename");
        Invoke(rename);
        WaitFor(() => Row(model, hub.B2).IsEditing, "inline rename");
        Assert(model.ViewedBranchId == hub.B2, "rename also switched the viewed branch");
        var editor = Descendants<TextBox>(dialog).Single(b => b.Name == "TitleEditor" && b.IsVisible);
        KeyDown(editor, Key.Escape, Keyboard.PreviewKeyDownEvent);
        Assert(!Row(model, hub.B2).IsEditing && dialog.IsVisible, "Escape did not cancel rename");
        Invoke(Action("BranchAction", hub.B1));
        WaitFor(() => model.ViewedBranchId == hub.B1, "click on the branch row");
        Invoke((Button)dialog.FindName("SelectButton"));
        WaitFor(() => model.IsSelecting, "multi-select");
        Assert(!((Button)dialog.FindName("CreateButton")).IsVisible && !Action("BranchAction", hub.B2).IsVisible &&
            Descendants<CheckBox>(dialog).Any(b => b.Name == "SelectBox" && b.IsVisible && !b.IsEnabled),
            "multi-select still offers switching or lost the current-branch fence");
        Invoke((Button)dialog.FindName("SelectAllButton"));
        WaitFor(() => model.SelectedCount == 4, "select all except current");
        dialog.Width = 900;
        Drain();
        Assert(Bounds(list).Right < Bounds(memberScroll).Left && model.ViewedBranchId == hub.B1 &&
            Descendants<CheckBox>(dialog).Count(box => box.Name == "SelectBox" && box.IsChecked == true) == 4,
            "returning to split view lost selected branches or switched the viewed branch");
        dialog.Width = dialog.MinWidth;
        Drain();
        var requested = false;
        var confirm = model.Confirm;
        model.Confirm = _ => { requested = true; return Task.FromResult(false); };
        Invoke((Button)dialog.FindName("DeleteSelectedButton"));
        WaitFor(() => requested && !model.IsBusy, "batch confirmation");
        Assert(model.SelectedCount == 4 && hub.DeleteCalls.Count == 0, "cancelling the popup lost selection or deleted rows");
        model.Confirm = confirm;
        var palette = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.HighContrast.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(palette);
        try
        {
            Drain();
            Save(dialog, screenshots, "branch-narrow-select-highcontrast.png");
        }
        finally { Application.Current.Resources.MergedDictionaries.Remove(palette); }
        Invoke((Button)dialog.FindName("DoneButton"));
        WaitFor(() => !model.IsSelecting && model.SelectedCount == 0, "finish multi-select");
        Assert(Action("BranchAction", hub.B2).Focus(), "branch was not reachable after multi-select");
        Drain();
        Save(dialog, screenshots, "branch-narrow-keyboard.png");
        Invoke(Action("BranchAction", hub.B2));
        hub.Unsupported.Add(hub.Membership("老周"));
        Pump(model.RefreshSessionsAsync());
        Assert(((FrameworkElement)dialog.FindName("UnsupportedBanner")).IsVisible &&
            Descendants<Button>(dialog).Any(control => control.Name == "MakePrimaryButton" && control.IsVisible) &&
            Descendants<TextBlock>(list).Any(t => t.Text == "主分支" && t.IsVisible),
            "unsupported receivers lost their warning or primary-branch actions");
        Save(dialog, screenshots, "branch-narrow-warning.png");
        hub.Unsupported.Clear();
        Pump(model.RefreshSessionsAsync());
        Invoke(Action("BranchAction", hub.B1));
        KeyDown(dialog, Key.Escape, Keyboard.PreviewKeyDownEvent);
        Assert(!dialog.IsVisible, "Escape did not close branch manager");
    }

    /// <summary>See-through branch window preview over a synthetic desktop (RenderTargetBitmap cannot capture DWM acrylic).</summary>
    public static void LiquidPreviewRun(string directory)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        var group = new GroupViewModel("Synthetic branch preview", "Synthetic data", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 900, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        var appearance = new AppearanceManager(window);
        window.Show();
        try
        {
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                var branches = group.Branches!;
                var branchWindow = chat.OpenBranches()!;
                branchWindow.Height = 760;
                WaitFor(() => branches.IsListLoaded && branches.Branches.Count == 5, "branch preview rows");
                Drain();
                LiquidPreview.Save(branchWindow, directory, $"branches-{theme.ToString().ToLowerInvariant()}.png", theme == ThemeChoice.Dark);
                branchWindow.Close();
            }
        }
        finally
        {
            appearance.Apply(ThemeChoice.Light, materialRequested: true, seeThroughRequested: false);
            window.Close();
        }
    }
}
