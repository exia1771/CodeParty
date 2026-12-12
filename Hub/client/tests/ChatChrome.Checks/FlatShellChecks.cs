using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Shell;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Interop;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

internal static class FlatShellChecks
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    public static void Run(string? screenshots)
    {
        var model = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-flat-ui-synthetic")));
        SyntheticShellData.AttachTo(model);
        model.Settings.IsMaterialEnabled = false;
        model.Settings.IsReducedMotion = true;
        model.Settings.Theme = ThemeChoice.Light;
        model.IsRailExpanded = true;
        var window = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 2560, Height = 840 };
        window.Show();
        try
        {
            Drain();
            var chat = (HarnessHub.Client.Views.Chat.ChatView)window.FindName("ChatView");
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Save(window, screenshots, "hub-flat-light.png");
            var rail = (FrameworkElement)window.FindName("Rail");
            var details = (FrameworkElement)window.FindName("RailDetailsHost");
            var overview = (FrameworkElement)window.FindName("OverviewPane");
            Assert(Math.Abs(rail.ActualWidth - 72) < 1 && details.IsVisible && details.ActualWidth >= 260 && !overview.IsVisible,
                "wide shell lost its permanent avatar track/details list or revived retired OverviewPane");
            // No native title bar: the glass frame stays empty except the 1 px bottom edge that keeps the DWM shadow and
            // Windows 11 rounded corners (2026-11-08 Exia：“给窗口化的界面增加圆角和边框阴影”).
            Assert(WindowChrome.GetWindowChrome(window) is { UseAeroCaptionButtons: false, CaptionHeight: 0,
                    GlassFrameThickness: { Left: 0, Top: 0, Right: 0, Bottom: > 0 and <= 1 } },
                "standalone title bar or native caption buttons returned");
            Assert(Math.Abs(chat.TranslatePoint(new Point(), window).Y) < 1,
                "chat still reserves a title-bar row");
            Assert(Math.Abs(rail.TranslatePoint(new Point(rail.ActualWidth, 0), window).X - details.TranslatePoint(new Point(), window).X) < 1
                && Math.Abs(details.TranslatePoint(new Point(details.ActualWidth, 0), window).X - chat.TranslatePoint(new Point(), window).X) < 1
                && chat.BodyInsetRight == 0,
                "workspace panels still have gutters or retired tiles reduced chat width");
            Assert(Math.Abs(chat.TranslatePoint(new Point(chat.ActualWidth, 0), window).X - window.ActualWidth) < 12,
                "the chat header does not span the window");
            var frame = (Border)window.FindName("OverviewFrame");
            Assert(!frame.IsVisible, "retired docked right-panel border frame must stay collapsed");
            var navigation = (HarnessHub.Client.Views.Shell.GroupRail)rail;
            Assert(navigation.FindName("WindowMenuButton") is null, "obsolete bottom window menu remains");

            // UX-03.02/03: the second-level list does not repeat the chat title at display size, the
            // empty list is a compact action instead of a blank column, and it has a direct collapse path.
            var detailsPane = (HarnessHub.Client.Views.Shell.GroupRailDetails)window.FindName("RailDetails");
            var detailsTitle = (TextBlock)detailsPane.FindName("DetailsTitle");
            Assert(detailsTitle.FontSize <= 13 && Equals(detailsTitle.Foreground, detailsTitle.FindResource("Brush.TextMuted")),
                $"rail details still repeats the chat title at {detailsTitle.FontSize} DIP or primary emphasis");
            var emptyBranches = (FrameworkElement)detailsPane.FindName("EmptyBranches");
            var emptyCreate = (Button)detailsPane.FindName("EmptyCreateBranchButton");
            Assert(emptyBranches.IsVisible && emptyBranches.ActualHeight <= 110 && emptyCreate.IsVisible
                && Equals(emptyCreate.Content, "新建会话"),
                $"the empty branch list is not a compact action (height={emptyBranches.ActualHeight:0}, create={emptyCreate.IsVisible})");
            var composer = (TextBox?)chat.FindName("Composer");
            var target = model.SelectedRailEntry?.Conversation ?? model.SelectedGroup;
            Assert(composer is not null && target is not null, "the shell has no composer or selected conversation for the focus guard");
            emptyCreate.Focus();
            Drain();
            emptyCreate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(!ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, composer),
                "an unsupported/failed branch create still moved focus to the composer");

            detailsPane.FocusComposerAfterCreate(true, target!);
            Drain();
            Assert(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, composer),
                "a successful branch create in the selected conversation did not focus the composer");

            var other = model.Groups.First(group => !ReferenceEquals(group, target));
            System.Windows.Input.Keyboard.ClearFocus();
            model.SelectedGroup = other;
            Drain();
            detailsPane.FocusComposerAfterCreate(true, target!);
            Drain();
            Assert(!ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, composer),
                "a delayed create focused the composer after the user switched conversations");
            model.SelectedGroup = target;
            model.IsRailExpanded = true;
            Drain();
            var collapse = (Button)detailsPane.FindName("CollapseDetailsButton");
            Assert(collapse.IsVisible, "the second-level list has no direct collapse action");
            collapse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(!model.IsRailExpanded && !detailsPane.IsVisible, "the collapse action did not close the second-level list");
            model.IsRailExpanded = true;
            Drain();

            // 2026-11-02: titleless, but minimize / maximize / close live in the top-right corner and never cover pane controls.
            var caption = (FrameworkElement)window.FindName("CaptionButtons");
            var maximizeButton = (Button)window.FindName("MaximizeButton");
            Assert(caption.IsVisible && ((Button)window.FindName("MinimizeButton")).IsVisible && maximizeButton.IsVisible
                && ((Button)window.FindName("CloseButton")).IsVisible, "caption buttons are missing from the titleless window");
            Assert(Math.Abs(caption.TranslatePoint(new Point(caption.ActualWidth, 0), window).X - ((FrameworkElement)window.Content).ActualWidth) < 1
                && Math.Abs(caption.TranslatePoint(new Point(), window).Y) < 1, "caption buttons are not in the top-right corner");
            AssertTitleDragSurface(window, chat);
            ((IInvokeProvider)new ButtonAutomationPeer(maximizeButton).GetPattern(PatternInterface.Invoke)!).Invoke(); WaitFor(() => window.WindowState == WindowState.Maximized);
            Assert(window.WindowState == WindowState.Maximized && AutomationProperties.GetName(maximizeButton) == "向下还原", "caption maximize failed or kept its maximize name");
            AssertTitleDragSurface(window, chat);
            AssertMaximizedCaptionMove(window, chat.Header);
            ((IInvokeProvider)new ButtonAutomationPeer(maximizeButton).GetPattern(PatternInterface.Invoke)!).Invoke(); WaitFor(() => window.WindowState == WindowState.Normal);
            Assert(window.WindowState == WindowState.Normal, "caption restore failed");

            // 2026-11-09 Exia "右上角有重叠": see-through extends the DWM frame, which makes DWM draw the system caption
            // buttons too. Only one set may show: the system set (hit-tested through WindowChrome) while see-through is on.
            model.PopOutCommand.Execute(model.SelectedGroup);
            Drain();
            var pop = Application.Current.Windows.OfType<HarnessHub.Client.Views.Chat.ChatWindow>().Single();
            model.Settings.IsMaterialEnabled = true;
            model.Settings.IsSeeThroughGlass = true;
            Drain();
            var seeThroughChrome = WindowChrome.GetWindowChrome(window);
            if (seeThroughChrome.GlassFrameThickness == new Thickness(-1))
            {
                Assert(seeThroughChrome.UseAeroCaptionButtons && !caption.IsVisible,
                    "see-through shows our caption buttons on top of the DWM ones");
                Assert(WindowChrome.GetWindowChrome(pop) is { UseAeroCaptionButtons: true, GlassFrameThickness.Left: -1 }
                    && pop.Background is SolidColorBrush { Color.A: 0 }
                    && ((Grid)pop.FindName("FrameRoot")).Background is SolidColorBrush { Color.A: <= 0x40 }
                    && !((FrameworkElement)pop.FindName("CaptionButtons")).IsVisible,
                    "the already open conversation pop-out did not follow see-through or duplicated its caption");
                // The system buttons must really take the clicks: ask the window what sits under each of them.
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                int HitTest(double fromRight)
                {
                    var screen = window.PointToScreen(new Point(window.ActualWidth - fromRight, 14));
                    var lParam = (IntPtr)((((int)screen.Y & 0xFFFF) << 16) | ((int)screen.X & 0xFFFF));
                    return (int)SendMessage(handle, 0x0084, IntPtr.Zero, lParam);
                }
                Assert(HitTest(23) == 20 && HitTest(69) == 9 && HitTest(115) == 8,
                    $"system caption buttons do not answer hit tests (close {HitTest(23)}, maximize {HitTest(69)}, minimize {HitTest(115)})");
            }
            else
            {
                Console.WriteLine("NOTE: see-through unavailable here (transparency off or Windows < 22H2); checked the solid caption only");
                Assert(!seeThroughChrome.UseAeroCaptionButtons && caption.IsVisible, "unavailable see-through hid the caption buttons");
            }
            model.Settings.IsSeeThroughGlass = false;
            model.Settings.IsMaterialEnabled = false;
            Drain();
            Assert(WindowChrome.GetWindowChrome(window) is { UseAeroCaptionButtons: false, GlassFrameThickness: { Left: 0, Top: 0, Right: 0, Bottom: > 0 and <= 1 } }
                && caption.IsVisible, "turning see-through off did not bring our caption buttons back");
            Assert(WindowChrome.GetWindowChrome(pop).GlassFrameThickness.Bottom == 1
                && ((Grid)pop.FindName("FrameRoot")).Background is SolidColorBrush { Color.A: 0xFF }
                && ((FrameworkElement)pop.FindName("CaptionButtons")).IsVisible,
                "the conversation pop-out did not restore its solid surface and custom caption");
            pop.Width = pop.MinWidth;
            pop.Height = 760;
            Drain();
            CheckHeaderActions(pop, (ChatView)pop.FindName("Chat"), screenshots);
            pop.Close();
            // Tooltips open above their target so a large pointer never covers them (implicit style must beat Fluent's).
            var tip = new ToolTip { Content = "固定提示", PlacementTarget = maximizeButton };
            tip.IsOpen = true; Drain();
            Assert(tip.Placement == PlacementMode.Top && tip.VerticalOffset < 0, "tooltips still open at the pointer instead of above their target");
            tip.IsOpen = false; Drain();
            Assert(tip.FontFamily.Equals(window.FindResource("Font.Ui")), "tooltip inherited an icon font");
            var extensionsButton = (Button)chat.FindName("ExtensionsButton");
            Assert(chat.FindName("BackgroundTasksSlot") is null,
                "chat header still contains the moved BackgroundTasksSlot button");
            Assert(chat.FindName("PanelToggleButton") is null && chat.FindName("ConversationMoreButton") is null
                && chat.FindName("FolderInfoButton") is ToggleButton && chat.FindName("MembersAndTasksButton") is Button { IsVisible: true }
                && chat.FindName("SearchButton") is Button { IsVisible: false },
                "the project-free group must expose members and folder directly without unavailable search or legacy menu");
            var invite = (Button)chat.FindName("InviteButton");
            var decision = (Button)chat.FindName("DecisionRulesButton");
            Assert(invite.Command == model.OpenInviteCommand && decision.Command == model.OpenDecisionRulesCommand
                && !invite.IsVisible && !decision.IsVisible, "unavailable actions must stay hidden");
            Assert(AutomationProperties.GetName(invite) == "邀请好友" && AutomationProperties.GetName(decision) == "Decision 调度规则",
                "invite or decision button has the wrong accessible label");
            Assert(extensionsButton.ContextMenu is null && AutomationProperties.GetName(extensionsButton) == "会话扩展"
                && extensionsButton.Content is HubIcon { Kind: "Extensions" }, "extensions must have their own named button");
            Assert(!extensionsButton.IsVisible, "a fixture without a workspace should not expose workspace actions");
            foreach (var kind in new[] { "group", "direct", "task" })
            {
                foreach (var legacy in new[] { true, false })
                {
                    extensionsButton.DataContext = new { ShowsGroupTools = kind == "group", SelectedGroup = new
                    { IsDirect = kind == "direct", IsTaskConversation = kind == "task", WorkspaceSessions = new object(), ShowsLegacySessionExtensions = legacy } };
                    Drain();
                    Assert(extensionsButton.IsVisible == legacy, $"{kind} chat exposed the wrong legacy session extension entry for unified={(!legacy)}");
                }
            }
            extensionsButton.ClearValue(FrameworkElement.DataContextProperty);
            var editGroup = (Button)chat.FindName("EditGroupButton");
            Assert(ReferenceEquals(editGroup.Command, model.OpenGroupSettingsCommand) && editGroup.ContextMenu is null
                && AutomationProperties.GetName(editGroup) == "编辑群信息", "group edit must directly invoke the group form");
            var edits = 0;
            var groupHeader = new { ShowsGroupTools = true, SelectedGroup = model.SelectedGroup,
                OpenGroupSettingsCommand = new HarnessHub.Client.Mvvm.RelayCommand(() => edits++) };
            editGroup.DataContext = groupHeader; Drain();
            Assert(editGroup.IsVisible, "group header lost direct editing");
            AssertTitleDragSurface(window, chat);
            ((IInvokeProvider)new ButtonAutomationPeer(editGroup).GetPattern(PatternInterface.Invoke)!).Invoke(); Drain();
            Assert(edits == 1, "group edit entry did not invoke its command once");
            Save(window, screenshots, "group-edit-entry.png");
            editGroup.ClearValue(FrameworkElement.DataContextProperty); Drain();
            AssertCaptionClear(window, caption, chat, "wide chat header");

            // Delegation is retired (2026-11-05): the synthetic timeline has no task card, and no visible text uses the retired words.
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            Assert(!model.SelectedGroup!.Items.OfType<HarnessHub.Client.ViewModels.Chat.TaskCardViewModel>().Any(), "synthetic timeline still shows a retired task card");
            Assert(!Descendants<TextBlock>(window).Any(block => block.IsVisible && (block.Text.Contains("委托", StringComparison.Ordinal)
                || block.Text.Contains("承接", StringComparison.Ordinal) || block.Text.Contains("裁定", StringComparison.Ordinal))), "retired delegation wording is still visible");
            model.Settings.Theme = ThemeChoice.Dark; Drain();
            history.ActiveList!.ScrollIntoView(model.SelectedGroup.Items.Last()); Drain();
            Save(window, screenshots, "hub-flat-dark.png");
            model.Settings.Theme = ThemeChoice.Light;
            model.IsRailExpanded = false; window.Width = ShellLayout.RightPanelCompactWidth - 32; Drain();
            var compactChatWidth = chat.ActualWidth;
            Assert(!overview.IsVisible && chat.ActualWidth >= ShellLayout.ChatMinWidth && chat.BodyInsetRight == 0,
                "compact shell should keep full-width chat without retired floating tiles");
            model.ToggleTiles(); Drain();
            Assert(!overview.IsVisible && !model.IsTilesVisible && Math.Abs(chat.ActualWidth - compactChatWidth) < 0.5,
                "retired ToggleTiles must remain a no-op and never revive OverviewPane");
            AssertCaptionClear(window, caption, chat, "compact chat header");
            AssertTitleDragSurface(window, chat);
            Save(window, screenshots, "hub-flat-compact.png");
            var overviewAction = (ToggleButton)navigation.FindName("OverviewAction");
            Assert(!overviewAction.IsVisible, "redundant compact rail overview button should stay hidden now that tiles float at all widths");
            window.Width = window.MinWidth;
            Drain();
            AssertHeaderHitTargets(window, chat);
            window.Width = ShellLayout.RightPanelCompactWidth - 32;
            Drain();
            SettingsStabilityChecks.Run(window, model, screenshots);
        }
        finally { window.Close(); model.Shutdown(); }
        ConversationBranchChecks.CheckBranchTitleTruncationAndClearance(screenshots);
        DecisionChecks.CheckPopOutHeader(screenshots);
        Console.WriteLine("PASS: flat shell wide/compact layout, light/dark palettes and contextual panel dismissal (synthetic data)");
    }

    private static void Invoke(Button button)
    {
        Assert(button.IsVisible && button.IsEnabled, $"{button.Name} is not available");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void CheckHeaderActions(ChatWindow window, ChatView chat, string? screenshots)
    {
        void Click(ToggleButton button)
        {
            button.IsChecked = !button.IsChecked;
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
        }

        Assert(Math.Abs(window.ActualWidth - window.MinWidth) < 1, "pop-out did not reach minimum width");
        var tabs = (Panel)chat.FindName("PresentationTabs");
        var tools = (Panel)chat.FindName("HeaderTools");
        var filter = (ToggleButton)chat.FindName("ListFilterButton");
        var timeline = (ToggleButton)chat.FindName("ListTab");
        var conversation = (ToggleButton)chat.FindName("BubbleTab");
        Assert(!filter.IsVisible && tabs.Children.Count == 2 && tools.Children.Contains(filter),
            "timeline filter is shown on the conversation tab or misplaced");
        AssertHeaderHitTargets(window, chat);
        Save(window, screenshots, "popout-conversation.png");
        var members = (Button)chat.FindName("MembersAndTasksButton");
        Invoke(members);
        var panel = chat.MemberPanel!;
        Invoke(members);
        Assert(!window.OwnedWindows.OfType<ActivityOverflowWindow>().Any() && panel.IsVisible
            && panel.Layout == chat.ActivityLayout && panel.EffectiveGroup == window.ViewModel.SelectedGroup,
            "member panel did not reuse the pop-out's own group and activity layout");
        Invoke((Button)panel.FindName("OverflowClose"));
        Drain();
        Click((ToggleButton)chat.FindName("FolderInfoButton"));
        var folder = (Popup)chat.FindName("FolderInfoPopup");
        Assert(folder.IsOpen, "folder button did not open its popup");
        folder.IsOpen = false;
        Drain();
        Click(timeline);
        Click(timeline);
        Assert(chat.IsListMode && timeline.IsChecked == true && filter.IsVisible
            && Descendants<ToggleButton>(chat.Header).Count(b => AutomationProperties.GetName(b) == "筛选") == 1,
            "timeline tab lost selection or duplicated its filter");
        AssertHeaderHitTargets(window, chat);
        Save(window, screenshots, "popout-timeline.png");
        Click(filter);
        var popup = (Popup)chat.FindName("ListFilterPopup");
        Assert(popup.IsOpen && popup.PlacementTarget == filter
            && Descendants<ChatListFilterPanel>(popup.Child).Single().Filter == ((ChatListView)chat.FindName("ListSurface")).Filter,
            "the only filter did not bind to this window’s timeline");
        popup.IsOpen = false;
        Drain();
        Click(conversation);
        Assert(!chat.IsListMode && conversation.IsChecked == true && !filter.IsVisible, "conversation tab retained timeline controls");
    }

    internal static void AssertCompactHeading(ChatView chat)
    {
        var title = (TextBlock)chat.FindName("ConversationTitle");
        var heading = (FrameworkElement)chat.FindName("ConversationHeading");
        var divider = (FrameworkElement)chat.FindName("HeaderDivider");
        var bottom = divider.TranslatePoint(default, chat.Header).Y;
        var center = title.TranslatePoint(new Point(0, title.ActualHeight / 2), chat.Header);
        Assert(chat.FindName("HeaderLiveStatus") is null && title.IsVisible && title.ActualHeight > 0
            && Math.Abs(heading.ActualHeight - title.ActualHeight) <= 1
            && Math.Abs(center.X - 28) <= 1 && Math.Abs(center.Y - bottom / 2) <= 0.51,
            $"left title is not centered between the header top and divider: title={center}, divider={bottom}");
        var titleRect = new Rect(title.TranslatePoint(default, chat.Header), title.RenderSize);
        foreach (var name in new[] { "PresentationTabs", "HeaderTools" })
        {
            var strip = (FrameworkElement)chat.FindName(name);
            Assert(!titleRect.IntersectsWith(new Rect(strip.TranslatePoint(default, chat.Header), strip.RenderSize)),
                $"title overlaps {name}");
        }
    }

    internal static void AssertCenteredTabs(ChatView chat, bool stacked)
    {
        AssertCompactHeading(chat);
        var tabs = (FrameworkElement)chat.FindName("PresentationTabs");
        var tools = (FrameworkElement)chat.FindName("HeaderTools");
        var center = tabs.TranslatePoint(new Point(tabs.ActualWidth / 2, 0), chat.Header);
        var toolsBottom = tools.TranslatePoint(new Point(0, tools.ActualHeight), chat.Header);
        Assert(Math.Abs(center.X - chat.Header.ActualWidth / 2) <= 0.51
            && (stacked ? toolsBottom.Y <= center.Y : toolsBottom.Y > center.Y && toolsBottom.X > center.X + tabs.ActualWidth / 2),
            $"tabs are not centered clear of actions: center={center}, actions={toolsBottom}, stacked={stacked}");
    }

    private static int NativeHit(Window window, Point point)
    {
        var screen = window.PointToScreen(point);
        var coordinates = unchecked(((int)screen.Y & 0xffff) << 16 | ((int)screen.X & 0xffff));
        return (int)SendMessage(new WindowInteropHelper(window).Handle, 0x0084, IntPtr.Zero, (IntPtr)coordinates);
    }

    internal static void AssertHeaderHitTargets(Window window, ChatView chat)
    {
        AssertTitleDragSurface(window, chat);
        AssertCenteredTabs(chat, stacked: true);
        var caption = (FrameworkElement)window.FindName("CaptionButtons");
        AssertCaptionClear(window, caption, chat.Header, "minimum-width header");
        var heading = (FrameworkElement)chat.FindName("ConversationHeading");
        Assert(!new Rect(heading.TranslatePoint(default, caption), heading.RenderSize).IntersectsWith(new Rect(caption.RenderSize)),
            "title under caption buttons");
        foreach (var button in Descendants<ButtonBase>(chat.Header).Where(b => b.IsVisible && b.IsEnabled))
        {
            var center = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), window);
            var hit = window.InputHitTest(center) as DependencyObject;
            Assert(NativeHit(window, center) == 1 && hit is not null && (hit == button || button.IsAncestorOf(hit))
                && !WindowDrag.IsDragSurface(chat.Header, hit),
                $"{button.Name} is occluded or acts as a drag handle at {center}");
        }
    }

    private static void AssertTitleDragSurface(Window window, ChatView chat)
    {
        window.UpdateLayout();
        var header = chat.Header;
        var title = (FrameworkElement)chat.FindName("ConversationTitle");
        var divider = (FrameworkElement)chat.FindName("HeaderDivider");
        var top = header.TranslatePoint(default, window).Y;
        var bottom = divider.TranslatePoint(default, window).Y;
        var titleCenter = title.TranslatePoint(new Point(0, title.ActualHeight / 2), window);
        Assert(Math.Abs(titleCenter.Y - (top + bottom) / 2) <= 0.51, $"title={titleCenter}, top={top}, bottom={bottom}");
        if (window.WindowState == WindowState.Normal)
        {
            // Probe over the chat header itself even when the rail is expanded.
            var x = header.TranslatePoint(new Point(header.ActualWidth / 2, 0), window).X;
            var upper = NativeHit(window, new Point(x, 2));
            var lower = NativeHit(window, new Point(x, window.ActualHeight - 3));
            Console.WriteLine($"{window.GetType().Name} {window.ActualWidth:F0} DIP: native top/bottom {upper}/{lower}");
            Assert(upper == 12 && lower == 15, $"chat stole the native resize edges: {upper}/{lower}");
        }
        var caption = (FrameworkElement)window.FindName("CaptionButtons");
        foreach (var button in Descendants<Button>(caption))
        {
            var center = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), window);
            Assert(NativeHit(window, center) == 1 && window.InputHitTest(center) is DependencyObject hit
                && (hit == button || button.IsAncestorOf(hit)),
                $"{button.Name} is occluded at {center}");
        }
        Console.WriteLine($"Header {window.GetType().Name} {window.ActualWidth:F0} DIP: title={titleCenter.Y:F1}, header={(top + bottom) / 2:F1}, top={top:F1}, divider={bottom:F1}");
        Assert(WindowDrag.GetIsEnabled(header), "the conversation header has no window drag behavior");
        bool IsDragAt(FrameworkElement element, Point point) =>
            WindowDrag.IsDragSurface(header, window.InputHitTest(element.TranslatePoint(point, window)) as DependencyObject);
        void AssertDragAt(FrameworkElement element, Point point, string area)
        {
            Assert(IsDragAt(element, point), $"{area} is not a drag handle");
            Assert(NativeHit(window, element.TranslatePoint(point, window)) == 1,
                $"the native chrome prevents {area} from receiving client mouse input");
        }
        AssertDragAt(title, new Point(title.ActualWidth / 2, title.ActualHeight / 2), "the title text");
        AssertDragAt(header, new Point(8, header.ActualHeight / 2), "the leading header padding");
        AssertDragAt(header, new Point(header.ActualWidth / 2, 8), "the top header padding");
        AssertDragAt(header, new Point(8, header.ActualHeight - 3), "the bottom leading padding");
        var edit = (Button)chat.FindName("EditGroupButton");
        var editPoint = edit.TranslatePoint(new Point(edit.ActualWidth / 2, edit.ActualHeight / 2), window);
        var editHit = window.InputHitTest(editPoint);
        Assert(!edit.IsVisible || !edit.IsEnabled || !IsDragAt(edit, new Point(edit.ActualWidth / 2, edit.ActualHeight / 2)),
            $"a header command button was swallowed by window dragging: size={edit.RenderSize}, point={editPoint}, hit={editHit}");
        var close = (Button)window.FindName("CloseButton");
        Assert(!IsDragAt(close, new Point(close.ActualWidth / 2, close.ActualHeight / 2)), "the close button became a drag handle");
    }

    private static void AssertMaximizedCaptionMove(MainWindow window, FrameworkElement header)
    {
        // Observe the native message without starting the OS modal move loop or moving the user's mouse.
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        var screen = header.PointToScreen(new Point(8, header.ActualHeight / 2));
        var sawCaption = false;
        HwndSourceHook hook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message != 0x00A1) return IntPtr.Zero;
            var packed = lParam.ToInt32();
            sawCaption = wParam == (IntPtr)2 && unchecked((short)packed) == (int)screen.X
                && unchecked((short)(packed >> 16)) == (int)screen.Y;
            handled = true;
            return IntPtr.Zero;
        };
        source.AddHook(hook);
        try { WindowDrag.BeginMove(window, screen); }
        finally { source.RemoveHook(hook); }
        Assert(sawCaption, "maximized title drag did not enter a native caption move at the pointer");
    }

    /// <summary>No visible button of the pane may sit under the caption buttons.</summary>
    private static void AssertCaptionClear(Window window, FrameworkElement caption, FrameworkElement pane, string where)
    {
        window.UpdateLayout();
        var captionRect = new Rect(caption.TranslatePoint(new Point(), window), caption.RenderSize);
        foreach (var button in Descendants<ButtonBase>(pane).Where(button => button.IsVisible && button.ActualWidth > 0))
        {
            var rect = new Rect(button.TranslatePoint(new Point(), window), button.RenderSize);
            Assert(!rect.IntersectsWith(captionRect) || rect.Width >= captionRect.Width * 2,
                $"{where}: '{AutomationProperties.GetName(button)}' sits under the caption buttons");
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
    internal static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name)); encoder.Save(stream);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Info : IApplicationInfoQuery
    { public ApplicationInfo GetApplicationInfo() => new("Code Party", "1.0"); }
}
