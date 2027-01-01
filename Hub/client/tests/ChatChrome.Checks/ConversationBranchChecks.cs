using System.IO;
using System.Reflection;
using System.Text.Json;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// Conversation branches as independent sessions (branch-sessions.md CB-C2 §11) and the direct chat's model pill
/// (receiver-route-model-settings.md) against fake services with fixed synthetic text: viewing is local (no switch, any branch
/// sends with branch_id), per-branch session status from the session list (思考中 / 等你决定 / 空闲 / 已开启 / 后台… · 剩余 N 分钟 / 未开启) in the
/// header pill and the branch window, the send hint, send-to-activate progress, per-friend rows (idle-closed, pending, failed
/// base and branch with retry), friends whose receiver cannot run several branches (不支持 + 设为主分支 with its
/// gates), unread marks for branches no window shows, branch windows pinned to one branch, history reload per branch (late
/// reads dropped), BRANCH_CONFLICT keeping the draft, @branch chips (never the shown branch) and their payload, create /
/// rename / delete, the work panel filter and the model pill states.
/// </summary>
internal static partial class ConversationBranchChecks
{
    internal static void CheckMentionEventDelivery()
    {
        using var hub = new BranchHub();
        hub.UserCallName = "Exia";
        var group = new GroupViewModel("合成通知群", "", [], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        using var attention = new IncomingMentionReader(hub.Gateway, Dispatcher.CurrentDispatcher, candidate => ReferenceEquals(candidate, group));
        var alerts = new List<MessageItemViewModel>();
        group.UserMentioned += alerts.Add;
        // The watcher was stopped at cursor zero; this message arrived before the live snapshot.
        hub.EmitFriendMessage("小岚", hub.B2, "@Exia watcher 交接期间");
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { },
            incomingMention: attention.Enqueue, attentionReplayAfter: 0);
        Pump(connection.StartAsync());
        WaitFor(() => alerts.Count == 1, "watcher-to-live new mention during snapshot handoff");
        Assert(alerts[0].AttentionBranchId == hub.B2, "handoff replay lost actual branch");
        alerts.Clear();
        var hidden = hub.B2;
        var viewed = group.Branches!.ViewedBranchId;
        if (hidden == viewed) hidden = hub.B3;
        connection.SetBackground(true);
        hub.EmitFriendMessage("小岚", hidden, "@Exia 后台分支线程回复", reply: true);
        WaitFor(() => alerts.Count == 1, "live background hidden-branch reply mention");
        Assert(alerts[0].HasAttentionBranch && alerts[0].AttentionBranchId == hidden && alerts[0].IsReply,
            "actual incoming message source branch/reply was lost in attention pipeline");
        Assert(group.Branches.ViewedBranchId == viewed, "incoming mention unexpectedly switched the displayed branch");
        hub.EmitFriendMessage("小岚", hidden, "普通消息不提醒");
        hub.EmitFriendMessage("小岚", hidden, "@Exia 后台分支主楼");
        WaitFor(() => alerts.Count == 2, "live background hidden-branch top-level mention");
        Assert(alerts.All(message => message.AttentionBranchId == hidden), "attention used displayed instead of source branch");
    }

    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckSideQuestions(screenshots);
        CheckFirstLoadView();
        CheckOpensOnLatestBranch();
        CheckMemberPopOutUsesLatestDirectBranch();
        CheckViewRaces(screenshots);
        CheckNewBranchActivityIsolation(screenshots);
        CheckEndSwitchToNewEmptyBranchRace(screenshots);
        CheckEmptyBranchHintStates();
        CheckStaleOutcomeExecutionFence();
        CheckBranchNotificationRaces();
        CheckEmptyBranchFolder();
        CheckDeleteOnlyBranch();
        CheckLiveBranchActivity();
        CheckPinned(screenshots);
        RunMemberSessions(screenshots);
        CheckBranches(screenshots);
        CheckLivePermissionMenu(screenshots);
        CheckConfirmWindow(screenshots);
        CheckWorkFilter();
        CheckHeaderTitleFallback();
        CheckModelPicker(screenshots);
        Console.WriteLine("PASS: conversation branches (local viewing without switch, branch_id sends, branch title header + fallback, session status in branch list, header pop-out removed, per-branch 运行中/后台剩余/未开启, send hint, send-to-activate progress, member rows idle/pending/failed + base retry, unsupported friends + 设为主分支 gates, unread marks, pinned branch windows + ShownBranchChanged + deleted branch, per-branch history, late reads dropped, BRANCH_CONFLICT keeps draft, @branch chips + payload + limit, create/rename/delete, work filter) and the model picker");
    }

    public static void RunMemberSessions(string? screenshots = null)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckMemberRestartTargetsViewedBranch();
        CheckMemberRestartOnBaseBranch();
        CheckRestartInUniversalMemberMenu();
        CheckMemberSessionResourceBusyAndComposerErrors(screenshots);
        Console.WriteLine("PASS: member session restart and resume in the viewed branch");
    }

    private static void CheckDeleteOnlyBranch()
    {
        using var hub = new BranchHub();
        hub.Branches.RemoveAll(row => row.BranchId != hub.Active);
        var group = new GroupViewModel("唯一会话", "", [], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        using var branches = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, group);
        group.SetBranches(branches);
        branches.ApplyProject(hub.Active, hub.Revision);
        WaitFor(() => branches.IsListLoaded, "single branch loaded");
        var only = branches.Branches.Single();
        Assert(only.IsViewed && branches.RequestDeleteCommand.CanExecute(only), "cannot delete the only viewed branch");
        var approved = false;
        branches.Confirm = async request =>
        {
            Assert(request.Message.Contains("列表将为空"), "last-branch confirmation must explain the empty list");
            return approved && await request.Submit() is null;
        };
        branches.RequestDeleteCommand.Execute(only);
        Assert(hub.DeleteCalls.Count == 0 && only.IsViewed, "cancelling removed the last branch");
        approved = true;
        branches.RequestDeleteCommand.Execute(only);
        WaitFor(() => !branches.IsBusy && branches.HasNoBranches, "conversation emptied");
        Assert(branches.Branches.Count == 0 && branches.ViewedBranchId is null && !group.CanSend
            && hub.DeleteCalls.Count == 1 && hub.CreateCalls.Count == 0, "last-branch deletion left a row or a writable timeline");
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 800, Height = 650, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            var empty = (FrameworkElement)chat.FindName("NoBranchesHint");
            WaitFor(() => empty.IsVisible, "empty conversation affordance");
            Invoke(Descendants<Button>(empty).Single());
            WaitFor(() => !branches.IsBusy && branches.ViewedBranchId == hub.Created && group.CanSend, "user created a new branch");
            Assert(branches.Branches.Single().IsActive && hub.CreateCalls.Single().ExpectedActiveBranchId == Guid.Empty,
                "explicit creation did not activate the first branch");
        }
        finally { window.Close(); }
    }

    private static void CheckHeaderTitleFallback()
    {
        var hub = new BranchHub();
        var holdList = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = true;
        var heldQueries = SearchChecksProxy.Make<IQueryService>((method, args) =>
        {
            if (held && method.Name == nameof(IQueryService.GetConversationBranchesAsync))
            {
                held = false;
                var inner = (Task<ConversationBranchesView>)method.Invoke(hub.Queries, args)!;
                return WaitBranchesAsync(holdList.Task, inner);
            }
            return method.Invoke(hub.Queries, args);
        });
        static async Task<ConversationBranchesView> WaitBranchesAsync(Task gate, Task<ConversationBranchesView> inner)
        {
            await gate;
            return await inner;
        }
        var gateway = new ServiceGateway(heldQueries, hub.Commands, hub.Admin, hub.Events);
        var group = new GroupViewModel("回退群聊名", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 860, Height = 560, ShowActivated = false, ShowInTaskbar = false, Title = "Header fallback check" };
        window.Show();
        try
        {
            Drain();
            var title = (TextBlock)chat.FindName("ConversationTitle");
            var heading = (Panel)chat.FindName("ConversationHeading");
            Assert(chat.FindName("BranchHeaderLine") is null
                && chat.FindName("BranchSessionText") is null && chat.FindName("BranchSessionDot") is null
                && chat.FindName("BranchWindowTag") is null && chat.FindName("DirectStatusLine") is null,
                "removed header status controls still exist in ChatView");
            Assert(title.Text == "回退群聊名" && chat.FindName("BranchUnreadBadge") is null
                && chat.FindName("BranchTitleRow") is null
                && Math.Abs(heading.ActualHeight - title.ActualHeight) <= 1.5,
                "missing branches did not fall back to conversation name and remove the branch unread badge");

            var branches = new ConversationBranchesViewModel(gateway, hub.ProjectId, group);
            group.SetBranches(branches);
            Drain();
            Assert(!branches.IsSupported && title.Text == "回退群聊名" && chat.FindName("BranchUnreadBadge") is null,
                "legacy unsupported server did not fall back to conversation name");

            branches.ApplyProject(hub.B1, 1);
            Drain();
            Assert(branches.IsSupported && branches.ViewedBranch is null && title.Text == "回退群聊名"
                && chat.FindName("BranchUnreadBadge") is null,
                $"unloaded branch title wrong: title='{title.Text}'");

            holdList.SetResult(true);
            WaitFor(() => branches.IsListLoaded && branches.ViewedBranch is not null, "held branch list");
            Drain();
            Assert(title.Text == branches.ViewedBranch!.Title, "loaded branch did not become primary header title");
        }
        finally
        {
            group.SetBranches(null);
            window.Close();
            hub.Dispose();
        }
    }

    internal static void CheckBranchTitleTruncationAndClearance(string? screenshots)
    {
        using var hub = new BranchHub();
        hub.Foreground.Add(hub.B1);
        var group = new GroupViewModel("长标题合成分支群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 460, Height = 560, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic header truncation check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var branches = group.Branches!;
            WaitFor(() => branches.IsListLoaded && branches.ViewedBranch is not null, "truncation check branches loaded");

            var longTitle = "这是一个非常长需要在窄标题栏自动省略且保证右侧未读角标完整显示的分支名称";
            var b1Row = Row(branches, hub.B1);
            branches.BeginRenameCommand.Execute(b1Row);
            b1Row.EditTitle = longTitle;
            branches.SaveRenameCommand.Execute(b1Row);
            WaitFor(() => b1Row.Title == longTitle && !b1Row.IsEditing, "long branch title saved");

            hub.EmitFriendMessage("小岚", hub.B2);
            WaitFor(() => Row(branches, hub.B2).UnreadCount == 1, "truncation check unread count");
            Drain();

            var headerBar = (FrameworkElement)chat.FindName("TitleRow");
            var headerTools = (FrameworkElement)chat.FindName("HeaderTools");
            var heading = (Panel)chat.FindName("ConversationHeading");
            var title = (TextBlock)chat.FindName("ConversationTitle");
            Assert(title.Text == longTitle && chat.FindName("BranchUnreadBadge") is null && chat.FindName("BranchTitleRow") is null,
                "long title header retained the removed unread badge or grid");
            var titlePos = title.TranslatePoint(new Point(0, 0), headerBar);
            var toolsPos = headerTools.TranslatePoint(new Point(0, 0), headerBar);
            FlatShellChecks.AssertCompactHeading(chat);
            var fullTitle = new TextBlock { Text = longTitle, FontFamily = title.FontFamily, FontWeight = title.FontWeight, FontSize = title.FontSize };
            fullTitle.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert(title.ActualWidth > 0 && title.ActualWidth < fullTitle.DesiredSize.Width
                && titlePos.X + title.ActualWidth <= headerBar.ActualWidth
                && titlePos.X + title.ActualWidth < toolsPos.X,
                $"long title overlapped the header tools: title={title.RenderSize}, tools={toolsPos}");
            Save(window, screenshots, "branch-title-long.png");
            Assert(chat.FindName("BranchPopOutButton") is null, "removed header branch pop-out button still exists");
            var narrowVisibleWidth = ((Panel)headerTools).Children.OfType<FrameworkElement>().Where(c => c.IsVisible).Sum(c => c.ActualWidth);
            Assert(Math.Abs(headerTools.ActualWidth - narrowVisibleWidth) <= 1,
                $"removed BranchPopOutButton left blank space in narrow HeaderTools: tools={headerTools.ActualWidth:F1}, visibleSum={narrowVisibleWidth:F1}");
            Guid? requested = null;
            branches.OpenWindowRequested += id => requested = id;
            branches.OpenWindowCommand.Execute(b1Row);
            WaitFor(() => requested == hub.B1, "pop out the viewed branch");
            Invoke((Button)chat.FindName("ExtensionsButton"));
            WaitFor(() => window.OwnedWindows.OfType<ConversationExtensionsWindow>().Any(), "open session extensions");
            var extensions = window.OwnedWindows.OfType<ConversationExtensionsWindow>().Single();
            Assert(extensions.DataContext == group.WorkspaceSessions!.Extensions, "extensions targeted the wrong workspace");
            extensions.Close();

            branches.RequestSwitchCommand.Execute(Row(branches, hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && branches.OtherUnreadCount == 0, "cleared unread on narrow switch");
            Drain();
            Assert(chat.FindName("BranchUnreadBadge") is null && chat.FindName("BranchTitleRow") is null
                && Math.Abs(heading.TranslatePoint(new Point(0, heading.ActualHeight / 2.0), headerBar).Y - headerBar.ActualHeight / 2.0) <= 2.5,
                "switching branches did not keep the heading centered vertically");
            FlatShellChecks.AssertCompactHeading(chat);
        }
        finally
        {
            group.SetBranches(null);
            window.Close();
        }
    }

    // ---- Branches through the real ProjectConnection and ChatView -------------------------------------------

    internal static void CheckBranches(string? screenshots)
    {
        var hub = new BranchHub();
        hub.Foreground.Add(hub.B1);
        var group = new GroupViewModel("合成分支群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        UiError? reported = null;
        var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, error => reported = error);
        Pump(connection.StartAsync());
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = new Window { Content = chat, Width = 900, Height = 680, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic branch check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var branches = group.Branches ?? throw new InvalidOperationException("connection did not create branches");
            Assert(branches.IsSupported && branches.ActiveBranchId == hub.B1 && branches.ViewedBranchId == hub.B1 && !branches.IsPinned,
                "primary branch from the snapshot was not adopted as the first view");
            Assert(Bodies(group).SequenceEqual(hub.Messages[hub.B1].Select(message => message.Body)), "first screen is not the shown branch only");

            // Header (v5): main title shows the viewed branch title once loaded (falling back to the conversation name before
            // load or on legacy servers); the duplicate branch pill is gone and SessionStateText sits right below the title.
            Assert(chat.FindName("BranchButton") is null && chat.FindName("BranchPill") is null
                && chat.FindName("BranchButtonTitle") is null && chat.FindName("BranchStateTag") is null
                && chat.FindName("BranchHeaderLine") is null,
                "duplicate or retired branch header controls are still in ChatView");
            var headerBar = (FrameworkElement)chat.FindName("TitleRow");
            var title = (TextBlock)chat.FindName("ConversationTitle");
            var heading = (Panel)chat.FindName("ConversationHeading");
            Assert(chat.FindName("BranchUnreadBadge") is null && chat.FindName("BranchTitleRow") is null
                && heading.IsAncestorOf(title),
                "header retained the removed branch unread badge/grid or vertical blank space");
            FlatShellChecks.AssertCompactHeading(chat);
            var titleCenterNoBadge = heading.TranslatePoint(new Point(0, heading.ActualHeight / 2.0), headerBar).Y;
            Assert(Math.Abs(titleCenterNoBadge - headerBar.ActualHeight / 2.0) <= 2.5,
                "zero-unread conversation heading is not vertically centered in the header bar");
            var extensionsButton = (Button)chat.FindName("ExtensionsButton");
            Assert(extensionsButton.IsVisible && extensionsButton.ContextMenu is null, "group extensions entry is not directly available");
            extensionsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            var extensionsWindow = window.OwnedWindows.OfType<ConversationExtensionsWindow>().Single();
            Assert(ReferenceEquals(extensionsWindow.DataContext, group.WorkspaceSessions!.Extensions), "extensions button opened a different conversation");
            extensionsWindow.Close();

            // Header: the retired browse card / start pill are gone; the title names the branch without repeating session status.
            Assert(chat.FindName("BrowseCard") is null && chat.FindName("StartSessionButton") is null && chat.FindName("BranchBrowseTag") is null,
                "the retired browse card / 启动会话 pill is still in the chat view");
            WaitFor(() => branches.IsListLoaded && branches.ViewedSession is not null, "session list");
            Drain();
            Assert(chat.FindName("BranchSessionText") is null && chat.FindName("BranchSessionDot") is null
                && chat.FindName("BranchWindowTag") is null && chat.FindName("DirectStatusLine") is null
                && chat.FindName("BranchPopOutButton") is null,
                "redundant header status labels or removed BranchPopOutButton still exist in ChatView");
            // 2026-11-07 user: “会话开启这个提示，作为输入框 PlaceHolder”.
            var hint = (TextBlock)chat.FindName("ComposerPlaceholder");
            Assert(chat.FindName("BranchSendHint") is null, "the send hint still has its own banner above the composer");
            var composerArea = (FrameworkElement)chat.FindName("ComposerArea");
            // Sessions without an activity report are only "已开启" — never shown as idle or running (2026-11-06).
            Assert(branches.SessionStateText == "已开启 · 5 位好友" && branches.SessionTone == "run" && branches.HeaderTag is null
                && title.Text == branches.ViewedBranch!.Title && chat.FindName("BranchUnreadBadge") is null,
                "running primary branch title changed or the removed branch unread badge still exists");
            var headerTools = (Panel)chat.FindName("HeaderTools");
            var membersButton = (FrameworkElement)chat.FindName("MembersAndTasksButton");
            var extensions = (FrameworkElement)chat.FindName("ExtensionsButton");
            var browserButton = (FrameworkElement)chat.FindName("BrowserPreviewButton");
            Assert(membersButton.IsVisible && extensions.IsVisible
                && ReferenceEquals(headerTools, extensions.Parent) && ReferenceEquals(headerTools, membersButton.Parent)
                && ReferenceEquals(headerTools, browserButton.Parent)
                && headerTools.Children.IndexOf(browserButton) == headerTools.Children.IndexOf(extensions) + 1
                && Math.Abs(headerTools.ActualWidth - headerTools.Children.OfType<FrameworkElement>().Where(c => c.IsVisible).Sum(c => c.ActualWidth)) <= 1
                && extensions.TranslatePoint(new Point(), chat).X > heading.TranslatePoint(new Point(), chat).X + 200,
                "right-hand header tools did not drop BranchPopOutButton cleanly without blank space");
            var permissions = (Button)chat.FindName("SessionPermissionsButton");
            Assert(permissions.IsVisible && ReferenceEquals(permissions.Parent, chat.FindName("ComposerLeftSlot")),
                "session permissions is missing from the composer toolbar");
            Invoke(permissions);
            WaitFor(() => permissions.ContextMenu is { IsOpen: true }, "session permissions menu");
            var permissionMenu = permissions.ContextMenu!;
            var font = ((FontFamily)chat.FindResource("Font.Ui")).Source;
            var modeChoices = permissionMenu.Items.OfType<MenuItem>().Where(item => item.Header as string is "工作区可写" or "完全权限").ToArray();
            Assert(permissionMenu.FontFamily.Source == font && modeChoices.Any(item => Equals(item.Header, "完全权限"))
                && modeChoices.All(item => item.FontFamily.Source == font), "permission menu lost its Chinese labels or UI font fallback");
            permissionMenu.IsOpen = false;
            Assert(branches.SendHint is null && hint.IsVisible && hint.Text == group.ComposerHint
                && composerArea.IsVisible && group.CanSend, "running branch must show the normal composer placeholder and allow sending");
            Save(window, screenshots, "branch-heading.png");

            // The manager now overlays this same chat. Capture each palette before opening it.
            if (screenshots is not null)
            {
                foreach (var (palette, name) in new[] { ("Dark", "branch-chat-dark.png"), ("HighContrast", "branch-chat-hc.png") })
                {
                    var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                    Application.Current.Resources.MergedDictionaries.Add(dictionary);
                    // A zero-radius shadow in a BitmapCache fails WPF software capture at fractional DPI.
                    // Render the same pixels directly without changing the live client's rendering policy.
                    var layer = chat.ComposerCardHost.Children.OfType<Border>().FirstOrDefault(b => b.CacheMode is BitmapCache);
                    var cache = layer?.CacheMode;
                    try
                    {
                        if (palette == "HighContrast" && layer is not null) layer.CacheMode = null;
                        Drain();
                        Save(window, screenshots, name);
                    }
                    finally
                    {
                        if (layer is not null) layer.CacheMode = cache;
                        Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                        Drain();
                    }
                }
            }

            // Window: list sorted by most recent activity (2026-11-06, primary not pinned first), titles, counts, last active, status.
            var branchWindow = chat.OpenBranches() ?? throw new InvalidOperationException("branch window did not open");
            WaitFor(() => branches.IsListLoaded && branches.Branches.Count == 5, "branch list");
            Row(branches, hub.B1);
            Assert(branches.Branches.Select(item => item.BranchId).SequenceEqual(new[] { hub.B1, hub.B2, hub.B3, hub.B4, hub.B5 })
                && branches.Branches.Zip(branches.Branches.Skip(1)).All(pair => pair.First.LastActiveAt >= pair.Second.LastActiveAt)
                && branches.Branches[0].IsActive, "list is not newest activity first (with the primary branch in its place)");
            var custom = branches.Branches.Single(item => item.BranchId == hub.B2);
            var automatic = branches.Branches.Single(item => item.BranchId == hub.B3);
            Assert(custom.TitleIsCustom && custom.Title == "旧需求讨论" && custom.MetaText.StartsWith("42 条消息 · 最近活动", StringComparison.Ordinal)
                && !automatic.TitleIsCustom && automatic.TitleKindText == "自动标题", "title kind / count / last active text wrong");
            Assert(Row(branches, hub.B1).SessionText == "已开启 · 5 位好友" && Row(branches, hub.B2).SessionText == "未开启" && Row(branches, hub.B2).SessionTone == "off",
                "branch rows do not show their session state");
            Assert(branches.FollowText.Contains("每个会话各自运行", StringComparison.Ordinal) && branches.Members.Count == 5
                && branches.Members.All(member => member.StateText == "运行中") && branches.ProgressText is null,
                "follow text or friend rows still describe a shared switch");
            Assert(branches.Members.Single(member => member.Name == "青禾").DetailText == "接入端当前离线", "offline friend was not named");
            Assert(!branches.HasUnsupportedMembers && !((FrameworkElement)branchWindow.FindName("UnsupportedBanner")).IsVisible
                && !Descendants<Button>(branchWindow).Any(item => item.Name == "MakePrimaryButton" && item.IsVisible),
                "设为主分支 offered although every receiver runs several branches");
            Drain();
            Save(branchWindow, screenshots, "branch-window-light.png");

            // Background sessions in other branches: the row counts down; a passed deadline says it closes soon.
            hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, DateTimeOffset.UtcNow.AddMinutes(11.5));
            hub.OpenRow("阿澈", hub.B5, BranchNativeHistories.Resumed, DateTimeOffset.UtcNow.AddMinutes(-1));
            Pump(branches.RefreshSessionsAsync());
            Assert(Row(branches, hub.B2).SessionText == "后台已开启 · 剩余 12 分钟" && Row(branches, hub.B2).SessionTone == "background"
                && Row(branches, hub.B5).SessionText == "后台已开启 · 即将断开", "background rows lack their remaining time");

            // 2026-11-10 一期 R10: the ⌄ quick-list button is gone (branches live in the left rail's tree and its right-click menu).
            Assert(chat.FindName("BranchMenuButton") is null && !Descendants<HubIcon>(heading).Any(icon => icon.Kind == "ChevronDown"),
                "the header still offers the retired ⌄ quick list");
            var quick = chat.BuildBranchMenu(branches);
            var quickItems = quick.Items.OfType<MenuItem>().Where(item => item.Tag is ConversationBranchItemViewModel).ToList();
            Assert(quickItems.Count == branches.Branches.Count && quickItems.Count(item => item.IsChecked) == 1
                && quickItems.Single(item => item.IsChecked).Tag == Row(branches, hub.B1)
                && AutomationProperties.GetName(quickItems.Single(item => item.Tag == Row(branches, hub.B2))).Contains("后台已开启 · 剩余 12 分钟", StringComparison.Ordinal)
                && quick.Items.OfType<MenuItem>().Last().Header as string == "管理会话分支",
                "quick branch list does not list every branch with its state, the viewed one checked, and 管理会话分支");
            // 2026-11-07 user: most recently active first, the last activity on the right, at most QuickListLimit rows (default 10).
            Assert(ConversationBranchesViewModel.QuickListLimit == 10
                && quickItems.Select(item => (ConversationBranchItemViewModel)item.Tag).SequenceEqual(branches.Branches)
                && quickItems.All(item => item.InputGestureText == ((ConversationBranchItemViewModel)item.Tag).LastActiveShortText && item.InputGestureText.Length > 0)
                && !quick.Items.OfType<MenuItem>().Any(item => item.Header is string text && text.StartsWith("更多会话分支", StringComparison.Ordinal)),
                "quick list is not newest first with the time on the right, or offered 更多 under the limit");
            ConversationBranchesViewModel.QuickListLimit = 2;
            try
            {
                branches.RequestSwitchCommand.Execute(Row(branches, hub.B5));
                WaitFor(() => branches.ViewedBranchId == hub.B5, "view the oldest branch");
                var limited = chat.BuildBranchMenu(branches);
                var limitedRows = limited.Items.OfType<MenuItem>().Where(item => item.Tag is ConversationBranchItemViewModel).Select(item => (ConversationBranchItemViewModel)item.Tag).ToList();
                Assert(limitedRows.SequenceEqual([branches.Branches[0], branches.Branches[1], Row(branches, hub.B5)])
                    && limited.Items.OfType<MenuItem>().Any(item => item.Header as string == "更多会话分支（共 5 个）"),
                    "the limit did not keep the newest rows plus the shown one and offer 更多会话分支");
                branches.RequestSwitchCommand.Execute(Row(branches, hub.B1));
                WaitFor(() => branches.ViewedBranchId == hub.B1, "back to the primary branch");
            }
            finally { ConversationBranchesViewModel.QuickListLimit = 10; }

            // Viewing another branch (here from the quick list) is local: nothing switches, the composer stays, the friends there are listed.
            group.Draft = "固定查看草稿";
            quickItems.Single(item => item.Tag == Row(branches, hub.B2)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(message => message.Body)), "view B2");
            Assert(hub.SwitchCalls.Count == 0 && hub.SessionRequests.Count == 0 && branches.ActiveBranchId == hub.B1 && group.CanSend
                && composerArea.IsVisible && group.Draft == "固定查看草稿" && Row(branches, hub.B2).IsViewed, "viewing switched a harness or blocked sending");
            Drain();
            Assert(title.Text == "旧需求讨论" && branches.HeaderTag == "后台" && branches.SessionTone == "background"
                && branches.SessionStateText.StartsWith("后台已开启 · 剩余 ", StringComparison.Ordinal),
                "header did not adopt the viewed branch title or viewmodel lost background countdown");
            hub.ReportBranch(hub.B2, ReceiverActivities.Idle, null);
            Pump(branches.RefreshSessionsAsync());
            Drain();
            Assert(branches.SessionStateText.StartsWith("后台空闲 · 剩余 ", StringComparison.Ordinal),
                $"reported background idle countdown missing from SessionStateText: {branches.SessionStateText}");
            var lan = branches.Members.Single(member => member.Name == "小岚");
            Assert(lan.StateText == "已恢复这个分支的原会话 · 后台剩余 12 分钟" && lan.DetailText!.Contains("空闲 30 分钟后断开", StringComparison.Ordinal),
                "background friend row lacks its countdown");
            hub.Foreground.Clear(); hub.Foreground.Add(hub.B2);
            Pump(branches.RefreshSessionsAsync());
            Assert(branches.SessionStateText.StartsWith("空闲 · ", StringComparison.Ordinal) && branches.HeaderTag is null && lan.StateText == "已恢复这个分支的原会话"
                && branches.Members.Where(member => member.Name != "小岚").All(member => member.StateText == "未开启 · 发消息即启动" && member.Tone == "off")
                && branches.MembersHeading == "好友会话 · 「旧需求讨论」" && branches.SendHint is null, "viewed branch friends are wrong");
            Save(branchWindow, screenshots, "branch-window-viewed.png");

            // The header broadcast switch edits the viewed branch only.
            var notifyToggle = (ToggleButton)chat.FindName("BranchNotifyButton");
            var notifyIcon = Descendants<HubIcon>(notifyToggle).Single();
            // 2026-11-10 一期 R10: the broadcast switch sits just left of 发送 (dimmed off icon when off, accent when on).
            var send = (Button)chat.FindName("SendButton");
            var notifyRight = notifyToggle.TranslatePoint(new Point(notifyToggle.ActualWidth, 0), chat).X;
            var sendLeft = send.TranslatePoint(new Point(), chat).X;
            Assert(branches.ShowsNotifySetting && notifyToggle.IsVisible && notifyToggle.IsChecked == false && notifyToggle.IsEnabled
                && !heading.Children.Contains(notifyToggle) && notifyRight <= sendLeft + 0.5 && sendLeft - notifyRight < 16
                && Math.Abs(notifyToggle.TranslatePoint(new Point(0, notifyToggle.ActualHeight / 2), chat).Y - send.TranslatePoint(new Point(0, send.ActualHeight / 2), chat).Y) < 1
                && notifyIcon.Kind == "BroadcastOff" && AutomationProperties.GetName(notifyToggle) == "群消息参与"
                && branchWindow.FindName("NotifySection") is null,
                $"the broadcast switch is missing, not just left of 发送 (gap {sendLeft - notifyRight:0.#}) or duplicated in the branch window");
            var b2Version = Row(branches, hub.B2).Version;
            hub.HoldSettings = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ((IToggleProvider)new ToggleButtonAutomationPeer(notifyToggle).GetPattern(PatternInterface.Toggle)!).Toggle();
            WaitFor(() => hub.SettingsCalls.Count == 1, "branch settings request");
            Drain();
            Assert(hub.SettingsCalls[0] is { Branch: var notifyTarget, Command: { NotifyUnmentionedMembers: true, ExpectedVersion: var expectedVersion } }
                && notifyTarget == hub.B2 && expectedVersion == b2Version && notifyToggle.IsChecked == true && !notifyToggle.IsEnabled
                && notifyIcon.Kind == "More" && !Row(branches, hub.B2).NotifyUnmentionedMembers,
                "in-flight switch did not show it was saving and wait for the service");
            hub.HoldSettings.SetResult(true);
            hub.HoldSettings = null;
            WaitFor(() => Row(branches, hub.B2).NotifyUnmentionedMembers && branches.CanEditNotify, "branch switch saved");
            Drain();
            Assert(!Row(branches, hub.B1).NotifyUnmentionedMembers && notifyToggle.IsChecked == true && notifyToggle.IsEnabled
                && notifyIcon.Kind == "Broadcast" && !Descendants<Border>(branchWindow).Any(tag => tag.Name == "NotifyTag"),
                "only the shown branch should carry the enabled setting");
            SaveElement((FrameworkElement)chat.FindName("ComposerActions"), screenshots, "branch-broadcast-on.png");
            // Changed elsewhere meanwhile: the service refuses, the switch shows the service's value again and says why.
            hub.TouchBranch(hub.B2);
            ((IToggleProvider)new ToggleButtonAutomationPeer(notifyToggle).GetPattern(PatternInterface.Toggle)!).Toggle();
            WaitFor(() => hub.SettingsCalls.Count == 2 && branches.HasNotifyError && branches.CanEditNotify, "branch switch conflict");
            Drain();
            Assert(notifyToggle.IsChecked == true && Row(branches, hub.B2).NotifyUnmentionedMembers
                && ((TextBlock)chat.FindName("BranchNotifyError")).IsVisible
                && branches.NotifyError!.Contains("刚刚被修改", StringComparison.Ordinal), "a refused change did not revert to the service's value");

            // Not started + a receiver without branch_sessions: hint above the composer, 不支持 row, 设为主分支 offered.
            hub.Unsupported.Add(hub.Membership("老周"));
            hub.SetCapabilities("老周", workspaceSessions: true, branches: false);
            Pump(connection.RefreshAsync());
            hub.Foreground.Clear(); hub.Foreground.Add(hub.B3);
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B3));
            WaitFor(() => branches.ViewedBranchId == hub.B3 && Bodies(group).SequenceEqual(hub.Messages[hub.B3].Select(message => message.Body)), "view B3");
            Pump(branches.RefreshSessionsAsync());
            Drain();
            Assert(branches.HeaderTag == "未开启" && branches.SessionTone == "off" && chat.FindName("BranchUnreadBadge") is null,
                "not-started branch metadata changed or the removed unread badge still exists");
            Assert(branches.SendHint!.StartsWith("这个会话还没开启，发出第一条消息就会启动。", StringComparison.Ordinal)
                && branches.SendHint.Contains("老周 的接收端不支持同时开启多个会话", StringComparison.Ordinal) && hint.Text == branches.SendHint
                && group.CanSend, "send hint is not the composer placeholder, or blocks sending");
            var keptDraft = group.Draft;
            group.Draft = string.Empty;
            Drain();
            Assert(hint.IsVisible && hint.Text == branches.SendHint, "the empty composer did not show the send hint as its placeholder");
            Save(chat, screenshots, "branch-send-hint-placeholder.png");
            group.Draft = keptDraft;
            Drain();
            var zhou = branches.Members.Single(member => member.Name == "老周");
            Assert(zhou.Phase == BranchMemberPhase.Unsupported && zhou.StateText == "接收端不支持同时开启多个会话" && zhou.Tone == "warn"
                && zhou.DetailText!.Contains("主分支「会话 1」", StringComparison.Ordinal), "unsupported friend row wrong");
            Assert(Row(branches, hub.B3).UnsupportedText == "1 位好友的接收端不支持同时开启多个会话" && Row(branches, hub.B1).UnsupportedText is null
                && branches.HasUnsupportedMembers && branches.UnsupportedNote.Contains("老周", StringComparison.Ordinal), "unsupported note per branch wrong");
            Drain();
            Assert(((FrameworkElement)branchWindow.FindName("UnsupportedBanner")).IsVisible
                && Descendants<Button>(branchWindow).Any(item => item.Name == "MakePrimaryButton" && item.IsVisible), "设为主分支 is not offered");
            Save(chat, screenshots, "branch-not-started.png");
            Save(branchWindow, screenshots, "branch-window-unsupported.png");

            // Send-to-activate: the send names the branch; the service opens sessions and the rows follow its answers.
            group.Draft = "固定第一条：启动这个会话";
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == 1 && group.Items.OfType<MessageItemViewModel>().Any(message => message.IsMine && message.MessageId is not null), "send to B3");
            Assert(hub.Sends[0].BranchId == hub.B3 && hub.Sends[0].ExpectedBranchId is null, "send did not target the shown branch with branch_id");
            WaitFor(() => branches.ProgressText?.StartsWith("启动中（0/4）", StringComparison.Ordinal) == true, "start progress");
            Assert(branches.ProgressText!.Contains("1 位离线", StringComparison.Ordinal) && branches.ProgressTone == "pending"
                && branches.Members.Single(member => member.Name == "小岚").StateText == "启动中 · 等待接入端确认"
                && branches.Members.Single(member => member.Name == "青禾").StateText == "离线 · 接入端重连后启动"
                && branches.SendHint!.StartsWith("老周 的接收端", StringComparison.Ordinal), "pending start was shown as done or hid the offline friend");
            hub.ConfirmRows(hub.B3, BranchNativeHistories.New);
            hub.FailRow("木木", hub.B3, "native_start_failed");
            hub.CloseRow("阿澈", hub.B3, "idle");
            Pump(branches.RefreshSessionsAsync());
            var rows = branches.Members.ToDictionary(member => member.Name);
            Assert(rows["小岚"].StateText == "已新开会话" && rows["小岚"].Tone == "ok", "fresh receipt wrong");
            Assert(rows["木木"].Phase == BranchMemberPhase.Failed && rows["木木"].StateText == "没能启动：原生会话启动失败" && rows["木木"].ShowsRetry && rows["木木"].CanRetry
                && rows["木木"].DetailText!.Contains("需要处理时请重新发送", StringComparison.Ordinal) && rows["木木"].Tone == "fail", "failed branch row did not offer a fenced retry");
            Assert(rows["阿澈"].StateText == "已空闲断开 · 发消息即恢复" && rows["阿澈"].Tone == "off", "idle-closed row wrong");
            Assert(branches.ProgressText!.Contains("木木 没能启动", StringComparison.Ordinal) && branches.ProgressTone == "warn", "summary did not list the failed friend");
            Drain();
            Save(branchWindow, screenshots, "branch-window-receipts.png");

            // A failed extra branch can be retried while its base session is busy,
            // but a current execution/card/unknown report on the target still blocks it.
            var branchFailure = rows["木木"];
            foreach (var activity in new[] { ReceiverActivities.Responding, ReceiverActivities.WaitingUser, "unknown" })
            {
                hub.SetRowActivity("木木", hub.B3, activity);
                Pump(branches.RefreshSessionsAsync());
                Assert(!branchFailure.CanRetry && !branchFailure.RetryResumeCommand.CanExecute(null), "busy or unconfirmed target offered retry: " + activity);
                branchFailure.RetryResumeCommand.Execute(null);
                Drain();
                Assert(hub.SessionRequests.Count == 0, "busy target submitted a retry");
            }
            hub.SetRowActivity("木木", hub.B3, ReceiverActivities.Queued);
            hub.SetActivity("木木", ReceiverActivities.Responding);
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            Assert(branchFailure.CanRetry, "another branch's activity blocked failure recovery");
            var branchGeneration = branchFailure.Generation;
            var branchRequest = branchFailure.RequestId;
            var baseWorkspace = hub.BaseWorkspace("木木");
            branchFailure.RetryResumeCommand.Execute(null);
            WaitFor(() => hub.SessionRequests.Count == 1 && !branchFailure.IsRetrying, "extra branch resume retry");
            Assert(hub.SessionRequests[0].BranchId == hub.B3 && hub.SessionRequests[0].ExpectedGeneration == branchGeneration
                && hub.SessionRequests[0].ExpectedRequestId == branchRequest && hub.SessionRequests[0].ResumeBranchSession == true
                && branchFailure.Generation == branchGeneration + 1 && branchFailure.Phase == BranchMemberPhase.Pending
                && hub.BaseWorkspace("木木") == baseWorkspace,
                "extra branch retry lost its branch/request fences or new pending receipt");
            hub.FailRow("木木", hub.B3, "native_start_failed");
            Pump(branches.RefreshSessionsAsync());
            branchGeneration = branchFailure.Generation;
            branchRequest = branchFailure.RequestId;
            branchFailure.RetryFreshCommand.Execute(null);
            WaitFor(() => hub.SessionRequests.Count == 2 && !branchFailure.IsRetrying, "extra branch fresh retry");
            Assert(hub.SessionRequests[1].BranchId == hub.B3 && hub.SessionRequests[1].ExpectedGeneration == branchGeneration
                && hub.SessionRequests[1].ExpectedRequestId == branchRequest && hub.SessionRequests[1].ResumeBranchSession is null,
                "extra branch fresh retry changed its scope");
            hub.SetActivity("木木", ReceiverActivities.Idle);
            hub.SessionRequests.Clear();
            Pump(connection.RefreshAsync());

            // 设为主分支: blocked while busy and while a friend already has a separate session in the target; otherwise a switch.
            hub.SetActivity("小岚", ReceiverActivities.Responding);
            Pump(connection.RefreshAsync());
            Assert(branches.PrimaryBlockedReason!.Contains("小岚", StringComparison.Ordinal) && branches.PrimaryBlockedReason.Contains("正在回应", StringComparison.Ordinal)
                && !branches.MakePrimaryCommand.CanExecute(Row(branches, hub.B4)), "a responding friend did not block 设为主分支 with its name");
            hub.SetActivity("小岚", ReceiverActivities.Idle);
            Pump(connection.RefreshAsync());
            Assert(branches.PrimaryBlockedReason is null && branches.PrimaryConflictText(Row(branches, hub.B3))!.Contains("小岚", StringComparison.Ordinal)
                && !branches.MakePrimaryCommand.CanExecute(Row(branches, hub.B3)) && !branches.MakePrimaryCommand.CanExecute(Row(branches, hub.B1))
                && branches.MakePrimaryCommand.CanExecute(Row(branches, hub.B4)), "设为主分支 gates wrong");
            branches.MakePrimaryCommand.Execute(Row(branches, hub.B4));
            WaitFor(() => hub.SwitchCalls.Count == 1 && !branches.IsBusy && branches.ActiveBranchId == hub.B4, "设为主分支");
            Assert(hub.SwitchCalls[0] is { BranchId: var target, ExpectedActiveBranchId: var expected } && target == hub.B4 && expected == hub.B1
                && branches.ViewedBranchId == hub.B3 && Bodies(group).SequenceEqual(hub.Messages[hub.B3].Select(message => message.Body))
                && branches.Notice!.StartsWith("已把「会话 4」设为主分支", StringComparison.Ordinal) && branches.Notice.Contains("老周", StringComparison.Ordinal),
                "设为主分支 moved the view or lost its CAS tokens");

            // Base session retry (CB-C1 §5.4) in the new primary branch: generation-fenced resume / fresh requests.
            hub.Foreground.Clear(); hub.Foreground.Add(hub.B4);
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B4));
            WaitFor(() => branches.ViewedBranchId == hub.B4 && Bodies(group).SequenceEqual(hub.Messages[hub.B4].Select(message => message.Body)), "view B4");
            hub.Fail("木木", "native_start_failed");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            rows = branches.Members.ToDictionary(member => member.Name);
            Assert(rows["木木"].IsBase && rows["木木"].ShowsRetry && rows["木木"].CanRetry && rows["小岚"].StateText == "启动中 · 等待接入端确认"
                && rows["老周"].Phase == BranchMemberPhase.Pending, "base failure / pending rows wrong in the primary branch");
            var failedGeneration = rows["木木"].Generation;
            rows["木木"].RetryResumeCommand.Execute(null);
            WaitFor(() => hub.SessionRequests.Count == 1 && !rows["木木"].IsRetrying, "retry request");
            Assert(hub.SessionRequests[0].ResumeBranchSession == true && hub.SessionRequests[0].MembershipId == hub.Membership("木木")
                && hub.SessionRequests[0].ExpectedGeneration == failedGeneration && rows["木木"].Generation == failedGeneration + 1
                && rows["木木"].Error is null, "retry did not submit a valid generation-fenced resume request");
            rows["阿澈"].RetryFreshCommand.Execute(null);
            Drain();
            Assert(hub.SessionRequests.Count == 1, "a pending friend offered a retry");
            hub.Fail("木木", "native_start_failed");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            failedGeneration = rows["木木"].Generation;
            rows["木木"].RetryFreshCommand.Execute(null);
            WaitFor(() => hub.SessionRequests.Count == 2 && !rows["木木"].IsRetrying, "fresh retry request");
            Assert(hub.SessionRequests[1].ResumeBranchSession is null && hub.SessionRequests[1].ExpectedGeneration == failedGeneration
                && rows["木木"].Generation == failedGeneration + 1, "retry did not submit a valid generation-fenced fresh request");
            hub.Fail("木木", "native_start_failed");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            var sessionFailure = new HarnessHubBusinessException(BusinessErrorCodes.ValidationError, "Fixed synthetic receiver identity validation.",
                new Dictionary<string, object?> { ["field"] = "expected_receiver_instance_id" });
            hub.SessionFailure = sessionFailure;
            rows["木木"].RetryResumeCommand.Execute(null);
            WaitFor(() => rows["木木"].Error is not null && !rows["木木"].IsRetrying, "session validation error");
            Assert(rows["木木"].Error == UiError.From(sessionFailure).Message && !rows["木木"].Error!.Contains("标题", StringComparison.Ordinal),
                "session validation was described as an invalid branch title");
            hub.SessionFailure = null;
            hub.ClearReceipts();
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            Assert(branches.ProgressText!.StartsWith("已就绪：5 位好友", StringComparison.Ordinal), "all-ready summary wrong: " + branches.ProgressText);

            // Rule 7: a friend's line in a branch no window shows marks that branch; a shown one does not; viewing clears it.
            hub.Foreground.Add(hub.B5);
            Pump(branches.RefreshSessionsAsync());
            var foregroundReadBefore = group.ReadThroughForBranch(hub.B5);
            hub.EmitFriendMessage("小岚", hub.B5);
            hub.EmitFriendMessage("小岚", hub.B2);
            WaitFor(() => Row(branches, hub.B2).UnreadCount == 1, "unread mark");
            Drain();
            Assert(Row(branches, hub.B5).UnreadCount == 0 && group.ReadThroughForBranch(hub.B5) > foregroundReadBefore
                && branches.OtherUnreadCount == 1 && chat.FindName("BranchUnreadBadge") is null
                && branches.ButtonName.EndsWith("其他会话有 1 条新消息", StringComparison.Ordinal) && Row(branches, hub.B2).AccessibleName.Contains("1 条新消息", StringComparison.Ordinal),
                "branch unread state wrong or the removed header badge still exists (foreground branch counted, or list unread/accessible name missing)");
            Save(chat, screenshots, "branch-unread.png");
            Save(branchWindow, screenshots, "branch-window-unread.png");
            CheckBranchTitleTruncationAndClearance(screenshots);

            // Rename: validation, CAS version, reset to the automatic title (on the primary branch B4).
            var renamed = Row(branches, hub.B4);
            branches.BeginRenameCommand.Execute(renamed);
            renamed.EditTitle = "   ";
            branches.SaveRenameCommand.Execute(renamed);
            Assert(renamed.RenameError is not null && hub.RenameCalls.Count == 0, "an empty title was sent");
            renamed.EditTitle = "接口评审";
            hub.RenameFailure = new HarnessHubBusinessException(BusinessErrorCodes.ValidationError, "Fixed synthetic title validation.",
                new Dictionary<string, object?> { ["field"] = "title" });
            branches.SaveRenameCommand.Execute(renamed);
            WaitFor(() => renamed.RenameError is not null && !renamed.IsSaving, "server title validation");
            Assert(renamed.RenameError!.StartsWith("标题需要", StringComparison.Ordinal), "title validation lost its field-specific explanation");
            hub.RenameFailure = null;
            branches.SaveRenameCommand.Execute(renamed);
            WaitFor(() => renamed.Title == "接口评审" && !renamed.IsEditing, "rename");
            Assert(hub.RenameCalls.Single() is { Title: "接口评审", ExpectedVersion: 1 } && renamed.TitleIsCustom, "rename did not send title + version");
            branches.ResetTitleCommand.Execute(renamed);
            WaitFor(() => !renamed.TitleIsCustom, "reset title");
            Assert(hub.RenameCalls[1].Title is null && hub.RenameCalls[1].ExpectedVersion == 2 && renamed.Title == "会话 4", "reset did not send a null title");
            branches.BeginRenameCommand.Execute(renamed);
            renamed.EditTitle = "接口评审";
            branches.SaveRenameCommand.Execute(renamed);
            WaitFor(() => renamed.Title == "接口评审" && hub.RenameCalls.Count == 3, "rename again");

            // View B2 (clears its mark); @branch: every branch but the shown one; Enter adds a chip, not text.
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(message => message.Body)), "view B2 again");
            Drain();
            Assert(Row(branches, hub.B2).UnreadCount == 0 && branches.OtherUnreadCount == 0
                && chat.FindName("BranchUnreadBadge") is null && chat.FindName("BranchTitleRow") is null,
                "viewing a branch did not clear its mark or the removed header badge/grid still occupies space");
            FlatShellChecks.AssertCompactHeading(chat);
            Save(chat, screenshots, "branch-unread-cleared.png");
            group.Draft = string.Empty;
            var composer = (TextBox)chat.FindName("Composer");
            composer.Focus();
            composer.Text = "请参考 @接口";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(candidate => candidate.IsBranch), "branch candidates in the @ list");
            var offered = PickerItems(composer).Where(candidate => candidate.IsBranch).ToList();
            Assert(offered.Count == 1 && offered[0].Branch!.BranchId == hub.B4 && offered[0].StartsBranchGroup && offered[0].Subtitle!.StartsWith("会话分支", StringComparison.Ordinal),
                "@ list did not offer the matching branch");
            composer.Text = "请参考 @";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Count(candidate => candidate.IsBranch) == 4, "all other branches");
            Assert(PickerItems(composer).Where(candidate => candidate.IsBranch).All(candidate => candidate.Branch!.BranchId != branches.ViewedBranchId),
                "the shown branch was offered as a reference");
            composer.Text = "请参考 @接口";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(candidate => candidate.IsBranch), "@ list again");
            SelectBranchCandidate(composer);
            composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(group.BranchReferences.Count == 1 && group.BranchReferences[0].BranchId == hub.B4 && composer.Text == "请参考 " && !MentionPicker.GetIsOpen(composer),
                "picking a branch did not turn @… into a chip");
            Assert(((ItemsControl)chat.FindName("ComposerBranchRefs")).IsVisible, "chip is not shown in the composer");
            Assert(group.BranchReferenceWarning!.Contains("老周", StringComparison.Ordinal), "receivers without conversation_branches were not named");
            Assert(group.AddBranchReference(hub.B1, "会话 1") && group.AddBranchReference(hub.B3, "会话 3") && !group.AddBranchReference(hub.B5, "会话 5")
                && group.BranchNotice!.Contains("最多引用 3 个", StringComparison.Ordinal), "the per-message reference limit was not enforced");
            Assert(!group.AddBranchReference(hub.B2, "旧需求讨论") && group.BranchNotice!.Contains("不用引用它自己", StringComparison.Ordinal),
                "the shown branch became a reference");
            group.RemoveBranchReference(group.BranchReferences.Last());
            Drain();
            Save(chat, screenshots, "branch-composer-chips.png");

            // Send: branch_id + ordered context_branch_ids; the bubble names the references.
            group.Draft = "请参考这两个分支，固定测试正文。";
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == 2 && group.Items.OfType<MessageItemViewModel>().Any(message => message.IsMine && message.MessageId is not null), "send");
            Assert(hub.Sends[1].BranchId == hub.B2 && hub.Sends[1].ContextBranchIds!.SequenceEqual([hub.B4, hub.B1])
                && hub.Sends[1].SteerActiveTurn is null, "send lost branch_id or tried to steer text without its references");
            var sent = group.Items.OfType<MessageItemViewModel>().Last(message => message.IsMine);
            Assert(sent.ContextBranchText == "引用分支：「接口评审」、「会话 1」" && group.BranchReferences.Count == 0, "bubble / composer after send wrong");

            // BRANCH_CONFLICT (e.g. the branch changed under the send): rejected, nothing typed is lost.
            hub.RejectNextSend = true;
            group.AddBranchReference(hub.B4, "会话 4");
            group.Draft = "固定草稿：这条被拒绝了";
            var bubbles = group.Items.Count;
            group.SendCommand.Execute(null);
            WaitFor(() => group.Draft == "固定草稿：这条被拒绝了" && group.HasBranchNotice, "conflict keeps the draft");
            Assert(hub.Sends.Count == 3 && hub.Sends[2].BranchId == hub.B2, "rejected send did not carry the shown branch");
            Assert(group.BranchReferences.Single().BranchId == hub.B4 && group.Items.Count <= bubbles
                && !group.Items.OfType<MessageItemViewModel>().Any(message => message.Body == "固定草稿：这条被拒绝了"), "conflict left a bubble or lost the chip");
            Assert(group.BranchNotice!.Contains("没有发出", StringComparison.Ordinal) && group.BranchNotice.Contains("放回输入框", StringComparison.Ordinal), "conflict was not explained");
            Drain();
            Save(chat, screenshots, "branch-send-conflict.png");
            group.DismissBranchNoticeCommand.Execute(null);
            group.Draft = string.Empty;
            group.BranchReferences.Clear();

            // Late read of another branch is dropped (a resync page that raced a view change).
            hub.LeakOldBranchOnce = hub.B1;
            Pump(connection.ResyncAsync());
            Assert(!Bodies(group).Intersect(hub.Messages[hub.B1].Select(message => message.Body)).Any(), "a late page of another branch was spliced in");

            // Another window moved the primary branch (event only): the view stays where it is.
            hub.ServerSideSwitch(hub.B3, emit: true);
            WaitFor(() => branches.ActiveBranchId == hub.B3, "event-driven primary change");
            Assert(branches.ViewedBranchId == hub.B2 && Bodies(group).Contains("请参考这两个分支，固定测试正文。"), "a primary change moved the local view");

            // Creating a branch keeps everything; viewing it shows the empty hint that sending starts it.
            var beforeSwitchCalls = hub.SwitchCalls.Count;
            group.Draft = "固定未发送草稿";
            Invoke((Button)branchWindow.FindName("CreateButton"));
            WaitFor(() => branchWindow.FormLayer.Content is BranchForm, "create form");
            var createForm = (BranchForm)branchWindow.FormLayer.Content;
            PopupMotionChecks.WaitForRest(createForm, createForm.Card);
            Assert(hub.CreateCalls.Count == 0 && createForm.TitleEditor.IsVisible && createForm.TitleEditor.Text == "会话 6",
                "new branch was submitted before confirming its name");
            Save(branchWindow, screenshots, "branch-create-form.png");
            Invoke(createForm.SubmitButton);
            WaitFor(() => branchWindow.FormLayer.Content is null && !branches.IsBusy && branches.Notice is not null && hub.CreateCalls.Count == 1 && branches.Branches.Any(item => item.BranchId == hub.Created), "create only");
            Assert(hub.CreateCalls[0].CreateOnly && branches.Notice!.StartsWith("已新建「会话 6」", StringComparison.Ordinal)
                && hub.CreateCalls[0].Title is null && branches.PreviewBranch?.BranchId == hub.Created, "new branch preview or title wrong");
            Assert(branches.ActiveBranchId == hub.B3 && branches.ViewedBranchId == hub.B2 && group.Draft == "固定未发送草稿" && hub.SwitchCalls.Count == beforeSwitchCalls,
                "creation changed the view or switched");
            Save(branchWindow, screenshots, "branch-created.png");
            Invoke(branchWindow.SwitchButton);
            group.Draft = string.Empty;
            WaitFor(() => branches.ViewedBranchId == hub.Created && !group.Items.OfType<MessageItemViewModel>().Any(), "a new branch must start empty");
            WaitFor(() => ((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible && group.EmptyBranchText.Contains("会话 6", StringComparison.Ordinal)
                && group.EmptyBranchText.Contains("发出第一条就会启动", StringComparison.Ordinal), "empty branch hint");
            Assert(hub.SwitchCalls.Count == beforeSwitchCalls, "viewing the new branch switched");

            // Delete (2026-11-06): only through the popup confirmation (branches.Confirm, the window sets it); never inline.
            var primary = Row(branches, hub.B3);
            var shown = Row(branches, hub.Created);
            var deletable = Row(branches, hub.B1);
            Assert(branchWindow.FindName("SelectButton") is Button && Descendants<TextBlock>(branchWindow).All(text => text.Text != "删除会话" || !text.IsVisible),
                "branch window lacks 多选 or still shows an inline delete confirmation");
            // 2026-11-10 一期 R10 / C2: the primary branch may be deleted (the service moves the active branch); the shown one never.
            Assert(branches.RequestDeleteCommand.CanExecute(primary) && !branches.RequestDeleteCommand.CanExecute(shown), "shown branch offered deletion or primary refused");
            var confirm = branches.Confirm;
            var confirms = new List<ConfirmRequest>();
            var approve = false;
            string? submitError = null;
            branches.Confirm = async request =>
            {
                confirms.Add(request);
                if (!approve) return false;
                submitError = await request.Submit();
                return submitError is null;
            };
            branches.RequestDeleteCommand.Execute(deletable);
            WaitFor(() => confirms.Count == 1, "delete confirmation");
            Assert(hub.DeleteCalls.Count == 0 && branches.Branches.Contains(deletable) && confirms[0].Title == "删除会话" && confirms[0].ConfirmText == "删除"
                && confirms[0].Message.Contains($"「{deletable.Title}」", StringComparison.Ordinal) && confirms[0].Message.Contains($"{deletable.MessageCount} 条聊天记录", StringComparison.Ordinal),
                "delete ran before confirmation or the popup does not name the branch and its messages");
            approve = true;
            hub.DeleteFailure = new HarnessHubBusinessException(BusinessErrorCodes.BranchConflict, "changed");
            branches.RequestDeleteCommand.Execute(deletable);
            WaitFor(() => confirms.Count == 2 && !branches.IsBusy && submitError is not null, "delete conflict");
            Assert(branches.Branches.Contains(deletable) && submitError!.Contains("没有删除", StringComparison.Ordinal),
                "rejected delete removed the local row or did not keep the reason in the popup");
            hub.DeleteFailure = null;
            group.Draft = "固定删除时保留的草稿";
            branches.RequestDeleteCommand.Execute(deletable);
            WaitFor(() => !branches.IsBusy && !branches.Branches.Contains(deletable), "delete branch");
            Assert(hub.DeleteCalls.Count == 1 && hub.DeleteCalls[0].ExpectedActiveBranchId == hub.B3 && branches.ViewedBranchId == hub.Created
                && group.Draft == "固定删除时保留的草稿" && submitError is null && branches.Notice == $"已删除「{deletable.Title}」",
                "delete lost its fences or changed the view");
            group.Draft = string.Empty;

            // Multi-select: primary / shown cannot be checked; 全选 checks the rest; a failure mid-way keeps the rest selected.
            branches.ToggleSelectingCommand.Execute(null);
            Drain();
            // 2026-11-10 一期 R10: the primary branch is deletable (and so selectable) now; only the shown one is fenced.
            Assert(branches.IsSelecting && primary.IsSelectable && !shown.IsSelectable && Row(branches, hub.B4).IsSelectable
                && ((FrameworkElement)branchWindow.FindName("SelectionBar")).IsVisible && !branches.DeleteSelectedCommand.CanExecute(null),
                "multi-select did not start with only deletable rows selectable");
            shown.IsSelected = true;
            Assert(!shown.IsSelected, "the shown branch could be checked");
            branches.SelectAllCommand.Execute(null);
            Assert(branches.SelectedCount == 4 && branches.SelectAllText == "全不选", "全选 did not check every deletable row");
            primary.IsSelected = false;
            Row(branches, hub.B2).IsSelected = false;
            Assert(branches.SelectedCount == 2 && branches.DeleteSelectedText == "删除所选（2）" && branches.DeleteSelectedCommand.CanExecute(null), "selection count wrong");
            Save(branchWindow, screenshots, "branch-window-multiselect.png");
            hub.DeleteFailure = new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "changed");
            hub.FailDeleteOf = hub.B5;
            var b4 = Row(branches, hub.B4);
            var b5 = Row(branches, hub.B5);
            branches.DeleteSelectedCommand.Execute(null);
            WaitFor(() => confirms.Count == 4 && !branches.IsBusy && submitError is not null, "multi delete with one failure");
            Assert(confirms[3].Title == "删除 2 个会话" && confirms[3].ConfirmText == "删除 2 个"
                && confirms[3].Message.Contains($"「{b4.Title}」", StringComparison.Ordinal) && confirms[3].Message.Contains($"「{b5.Title}」", StringComparison.Ordinal),
                "multi-delete popup does not list the selected branches");
            Assert(!branches.Branches.Contains(b4) && branches.Branches.Contains(b5) && b5.IsSelected && branches.IsSelecting
                && submitError!.StartsWith("已删除 1 个；", StringComparison.Ordinal) && submitError.Contains($"「{b5.Title}」没有删除", StringComparison.Ordinal),
                "a failure mid-way did not keep the rest selected and say what was deleted");
            hub.DeleteFailure = null;
            hub.FailDeleteOf = null;
            WaitFor(() => b5.Version == hub.Branches.Single(item => item.BranchId == hub.B5).Version, "refreshed version after the conflict");
            branches.DeleteSelectedCommand.Execute(null);
            WaitFor(() => confirms.Count == 5 && !branches.IsBusy && !branches.Branches.Contains(b5), "retry the remaining selection");
            Assert(submitError is null && !branches.IsSelecting && branches.SelectedCount == 0, "finishing the selection did not leave multi-select");
            branches.Confirm = confirm;

            // Theme / narrow screenshots.
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B3));
            WaitFor(() => branches.ViewedBranchId == hub.B3, "view B3 for screenshots");
            Pump(branches.RefreshSessionsAsync());
            foreach (var (palette, name) in new[] { ("Dark", "branch-window-dark.png"), ("HighContrast", "branch-window-hc.png") })
            {
                var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
                Save(branchWindow, screenshots, name);
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Drain();
            }
            window.Width = 410;
            window.Height = 560;
            Drain();
            if (branchWindow.BackButton.IsVisible) Invoke(branchWindow.BackButton);
            Drain();
            Assert(((Button)branchWindow.FindName("CreateButton")).IsVisible, "narrow window lost the create button");
            Save(branchWindow, screenshots, "branch-window-narrow.png");
            window.Width = 560;
            Drain();
            Assert(chat.FindName("BranchUnreadBadge") is null
                && chat.FindName("BranchPopOutButton") is null
                && title.TranslatePoint(new Point(), window).X + title.ActualWidth <= window.ActualWidth
                && headerTools.TranslatePoint(new Point(), window).X + headerTools.ActualWidth <= window.ActualWidth,
                "narrow header clipped the branch title or header tools, or retained removed header controls");
            Save(chat, screenshots, "branch-chat-narrow.png");
            branchWindow.Close();
            Assert(reported is null, "service error surfaced during branch checks: " + reported?.Message);
        }
        finally
        {
            window.Close();
            connection.Dispose();
            hub.Dispose();
        }
    }

    private static ConversationBranchItemViewModel Row(ConversationBranchesViewModel branches, Guid id) => branches.Branches.Single(item => item.BranchId == id);

    // ---- Branch windows: one branch for the window's whole life --------------------------------------------

    internal static void CheckPinned(string? screenshots)
    {
        using var hub = new BranchHub();
        hub.Foreground.Add(hub.B3);
        var group = new GroupViewModel("合成分支窗口", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId, PinnedBranchId = hub.B3 };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        var shownChanges = new List<Guid?>();
        Guid? requested = null;
        Guid? removed = null;
        connection.ShownBranchChanged += () => shownChanges.Add(connection.ShownBranch);
        connection.BranchWindowRequested += id => requested = id;
        connection.BranchRemoved += id => removed = id;
        Assert(connection.ShownBranch is null, "a pinned window claimed its branch before the service answered");
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        Assert(branches.IsPinned && branches.PinnedBranchId == hub.B3 && branches.ViewedBranchId == hub.B3 && branches.ActiveBranchId == hub.B1
            && connection.ShownBranch == hub.B3 && Bodies(group).SequenceEqual(hub.Messages[hub.B3].Select(message => message.Body)),
            "the branch window does not show its pinned branch");
        // The host reports a window's branch as foreground only after ShownBranch is known: it must hear when that happens.
        Assert(shownChanges.Contains(hub.B3), "ShownBranchChanged never announced the pinned branch");
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 860, Height = 640, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic pinned branch window" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            WaitFor(() => branches.IsListLoaded && branches.ViewedSession is not null, "pinned session list");
            Drain();
            Assert(((TextBlock)chat.FindName("ConversationTitle")).Text == branches.ViewedBranch!.Title
                && chat.FindName("BranchPopOutButton") is null
                && chat.FindName("BranchWindowTag") is null && chat.FindName("BranchSessionText") is null
                && chat.FindName("BranchHeaderLine") is null
                && chat.FindName("BranchUnreadBadge") is null,
                "branch window lacks its branch title, kept removed tags, or still offers 新窗口");
            Save(window, screenshots, "branch-pinned-window.png");

            // The primary branch moves elsewhere: the window stays on its branch.
            hub.ServerSideSwitch(hub.B2, emit: true);
            WaitFor(() => branches.ActiveBranchId == hub.B2, "primary change in a branch window");
            Assert(branches.ViewedBranchId == hub.B3 && Bodies(group).SequenceEqual(hub.Messages[hub.B3].Select(message => message.Body)), "a pinned window followed the primary branch");

            // "查看" another branch opens its own window; this one never changes.
            Pump(branches.RefreshAsync());
            Assert(branches.RequestSwitchCommand.CanExecute(Row(branches, hub.B4)) && !branches.OpenWindowCommand.CanExecute(Row(branches, hub.B3))
                && branches.OpenWindowCommand.CanExecute(Row(branches, hub.B4)), "branch window commands wrong");
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B4));
            Drain();
            Assert(requested == hub.B4 && branches.ViewedBranchId == hub.B3, "查看 in a branch window changed its branch instead of opening another window");
            var list = chat.OpenBranches()!;
            WaitFor(() => branches.IsListLoaded, "pinned list");
            Drain();
            Assert(!Descendants<Button>(list).Any(item => item.Name == "ViewButton" && item.IsVisible)
                && Descendants<TextBlock>(list).Any(item => item.Name == "ViewedTag" && item.IsVisible && item.Text == "此窗口"), "branch list in a branch window offers 查看");
            Save(list, screenshots, "branch-pinned-list.png");
            list.Close();

            // Sends go to the pinned branch.
            group.Draft = "固定分支窗口里的一句";
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == 1, "pinned send");
            Assert(hub.Sends[0].BranchId == hub.B3, "a branch window sent to another branch");

            // The pinned branch is deleted elsewhere: the host hears it (and closes the window).
            hub.DeleteServerSide(hub.B3);
            WaitFor(() => removed == hub.B3, "deleted pinned branch");
            Assert(branches.ViewedBranchId == hub.B3, "a deleted pinned branch fell back to another branch inside its window");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 2026-11-08: 头像菜单 “重开原生会话” on an extra branch reopened the friend's base session instead
    /// (the request had no branch_id). It must target the shown branch's own session, fenced by that session's identity.
    /// </summary>
    private static void CheckMemberRestartTargetsViewedBranch()
    {
        using var hub = new BranchHub();
        hub.OpenRow("小岚", hub.B3, BranchNativeHistories.Resumed, null);
        hub.IdleRow("小岚", hub.B3);
        hub.OpenRow("阿澈", hub.B3, BranchNativeHistories.Resumed, null);
        hub.CloseRow("阿澈", hub.B3, "hub_restart");
        var group = new GroupViewModel("合成分支重开", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId, PinnedBranchId = hub.B3 };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => group.WorkspaceSessions is { Members.Count: 5 } && branches.Members.Count == 5
            && branches.Members.All(row => row.Phase != BranchMemberPhase.Unknown), "branch session rows");
        var workspace = group.WorkspaceSessions!;
        MemberViewModel Friend(string name) => new(name, "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = hub.Agent(name), MembershipId = hub.Membership(name) };

        // Never opened in this branch: nothing to reopen, and never the base session in its place.
        var none = MemberSessionAction.For(group, Friend("老周"));
        Assert(!none.CanRestart && none.Reason!.Contains("还没有开过会话", StringComparison.Ordinal) && !none.Restart() && hub.SessionRequests.Count == 0,
            "a friend without a session in the shown branch offered a reset (it would land on the base session)");

        // Open and idle in this branch: the request names the branch and that session's generation / request.
        var open = MemberSessionAction.For(group, Friend("小岚"));
        var row = branches.Members.Single(item => item.MembershipId == hub.Membership("小岚"));
        var (generation, request) = (row.Generation, row.RequestId);
        var baseGeneration = hub.BaseWorkspace("小岚").Generation;
        const string backgroundBusy = "请等待该分支的后台工作完成后再重试会话。";
        hub.SessionFailure = new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, backgroundBusy);
        Assert(open.CanRestart && open.Restart(), "an idle branch did not attempt a reset from the avatar");
        WaitFor(() => !workspace.IsBusy && workspace.Error is not null, "background work refusal");
        Assert(workspace.Error == backgroundBusy && row.Error == backgroundBusy && hub.SessionRequests.Count == 0,
            "the branch's background work refusal was replaced with generic idle advice");
        hub.SessionFailure = null;
        Assert(MemberSessionAction.For(group, Friend("小岚")).Restart(), "an idle branch session could not be reset from the avatar");
        WaitFor(() => !workspace.IsBusy && hub.SessionRequests.Count == 1, "branch reset request");
        var sent = hub.SessionRequests[0];
        Assert(sent.MembershipId == hub.Membership("小岚") && sent.BranchId == hub.B3 && sent.ExpectedGeneration == generation
            && sent.ExpectedRequestId == request && !sent.ChangeWorkspace && sent.ResumeBranchSession is null,
            "the reset did not target the shown branch's own session");
        Assert(workspace.Error is null && workspace.Members.Single(item => item.MembershipId == hub.Membership("小岚")).Workspace!.Generation == baseGeneration,
            "a branch session's receipt replaced the friend's base workspace");
        WaitFor(() => branches.Members.Single(item => item.MembershipId == hub.Membership("小岚")).Phase == BranchMemberPhase.Pending, "branch reset re-read");
        Assert(workspace.FeedbackText.Contains("等待接入端确认", StringComparison.Ordinal), "the reset feedback did not follow the branch session");
        var again = MemberSessionAction.For(group, Friend("小岚"));
        Assert(!again.CanRestart && !again.Restart() && hub.SessionRequests.Count == 1, "a pending branch reset could be sent twice");

        // Closed by the Hub restart: the friend can still reopen this branch's session.
        var closed = MemberSessionAction.For(group, Friend("阿澈"));
        Assert(closed.CanRestart && closed.StatusText.Contains("Hub 重启", StringComparison.Ordinal) && closed.Restart(),
            "a session closed by the Hub restart could not be reopened from the avatar");
        WaitFor(() => !workspace.IsBusy && hub.SessionRequests.Count == 2, "closed branch reset request");
        Assert(hub.SessionRequests[1] is { BranchId: var closedBranch, ExpectedGeneration: 1 } && closedBranch == hub.B3,
            "the closed session reset did not name the shown branch");
    }

    /// <summary>The friend's base session is in the shown branch: the reset still names that branch and fences the base session.</summary>
    private static void CheckMemberRestartOnBaseBranch()
    {
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成主分支重开", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId, PinnedBranchId = hub.B1 };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => group.WorkspaceSessions is { Members.Count: 5 } && branches.Members.Count == 5
            && branches.Members.All(row => row.Phase != BranchMemberPhase.Unknown), "base session rows");
        var workspace = group.WorkspaceSessions!;
        var friend = new MemberViewModel("小岚", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = hub.Agent("小岚"), MembershipId = hub.Membership("小岚") };
        var action = MemberSessionAction.For(group, friend);
        Assert(action.CanRestart && action.Restart(), "the base session could not be reset in its own branch");
        WaitFor(() => !workspace.IsBusy && hub.SessionRequests.Count == 1, "base reset request");
        Assert(hub.SessionRequests[0] is { BranchId: var branch, ExpectedGeneration: 0 } && branch == hub.B1,
            "the base reset did not name its branch and generation");
        Assert(workspace.Members.Single(item => item.MembershipId == hub.Membership("小岚")).Workspace is { Generation: 1, State: "pending" },
            "the base reset receipt was not applied to the friend's workspace");
    }

    /// <summary>
    /// The single restart item chooses fresh when possible and retains the resume-only path for a failed
    /// session whose activity is unconfirmed. Both requests are fenced to the clicked member and branch.
    /// </summary>
    private static void CheckRestartInUniversalMemberMenu()
    {
        using var hub = new BranchHub();
        hub.Foreground.Add(hub.B3);
        hub.OpenRow("木木", hub.B3, BranchNativeHistories.New, null);
        hub.FailRow("木木", hub.B3, "native_start_failed");
        hub.EmitFriendMessage("木木", hub.B3);

        var group = new GroupViewModel("合成右键重试群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId, PinnedBranchId = hub.B3 };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        var workspace = group.WorkspaceSessions!;
        WaitFor(() => workspace.Members.Count == 5 && branches.Members.Count == 5
            && branches.Members.Single(item => item.Name == "木木").Phase == BranchMemberPhase.Failed, "failed branch row");

        var mumu = group.Members.Single(item => item.Name == "木木");
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 960, Height = 680, ShowActivated = false, ShowInTaskbar = false, Title = "Universal retry menu check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Drain();

            // 1. ConversationBranchesWindow failure area has NO "重开原生会话" or "新开会话" buttons, and row exposes MemberMenu.
            var branchWindow = chat.OpenBranches() ?? throw new InvalidOperationException("branch window did not open");
            try
            {
                Drain();
                var buttonTexts = Descendants<Button>(branchWindow)
                    .Where(btn => btn.IsVisible)
                    .Select(btn => btn.Content as string ?? string.Concat(Descendants<TextBlock>(btn).Select(tb => tb.Text)))
                    .ToArray();
                Assert(buttonTexts.All(text => text != "重试恢复" && text != "重开原生会话" && text != "新开会话"),
                    "ConversationBranchesWindow failure area still rendered removed retry/fresh buttons: " + string.Join(", ", buttonTexts));

                // 2. Shared MemberMenu exposes enabled "重开原生会话" in Failed state across branch row and message avatar.
                var branchMenu = new ContextMenu();
                MemberMenu.Build(branchMenu, group, mumu, null);
                var branchRetry = branchMenu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, MemberSessionAction.Title));
                Assert(branchRetry is { IsEnabled: true }
                    && !branchMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "重试恢复")),
                    "MemberMenu did not expose an enabled 重开原生会话 item for a failed branch member");

                // Message avatar menu in ChatView shares MemberMenu with 重开原生会话.
                var messageList = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList
                    ?? throw new InvalidOperationException("ChatHistoryHost ActiveList missing");
                var avatarButton = Descendants<Button>(messageList)
                    .FirstOrDefault(btn => btn.ContextMenu is not null && btn.CommandParameter is MemberViewModel author && author.MembershipId == mumu.MembershipId);
                Assert(avatarButton is not null, "message avatar button for 木木 not found in ChatView");
                var avatarMenu = avatarButton!.ContextMenu!;
                avatarMenu.PlacementTarget = avatarButton;
                avatarMenu.IsOpen = true;
                Drain();
                var avatarRetry = avatarMenu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, MemberSessionAction.Title));
                Assert(avatarRetry is { IsEnabled: true },
                    "message avatar right-click menu did not expose enabled 重开原生会话");

                // 3. Clicking 重开原生会话 from the message avatar menu triggers real a fresh session and surfaces feedback.
                var failedRow = branches.Members.Single(item => item.Name == "木木");
                var expectedGen = failedRow.Generation;
                var expectedReq = failedRow.RequestId;
                avatarRetry!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                avatarMenu.IsOpen = false;
                WaitFor(() => hub.SessionRequests.Count == 1 && !workspace.IsBusy, "avatar menu fresh session request");
                Assert(hub.SessionRequests[0].MembershipId == mumu.MembershipId
                    && hub.SessionRequests[0].BranchId == hub.B3
                    && hub.SessionRequests[0].ExpectedGeneration == expectedGen
                    && hub.SessionRequests[0].ExpectedRequestId == expectedReq
                    && hub.SessionRequests[0].ResumeBranchSession is null && !hub.SessionRequests[0].ChangeWorkspace,
                    "avatar menu 重开原生会话 did not send a fenced fresh session request");
                Assert(workspace.Error is null && workspace.FeedbackText.Contains("等待接入端确认", StringComparison.Ordinal),
                    $"重开原生会话 did not show honest pending feedback: error='{workspace.Error}', feedback='{workspace.FeedbackText}'");
                WaitFor(() => branches.Members.Single(item => item.Name == "木木").Phase == BranchMemberPhase.Pending,
                    "failed branch row transitioned to Pending after retry");

                // If a failed row has no confirmed activity, a resume remains possible without a fresh reset.
                hub.FailRow("木木", hub.B3, "native_start_failed");
                hub.SetRowActivity("木木", hub.B3, "unknown");
                Pump(branches.RefreshSessionsAsync());
                var onlyResume = MemberSessionAction.For(group, mumu);
                Assert(!onlyResume.CanRestart && onlyResume.CanRetryResume, "fixture did not isolate a resume-only failure");
                var failed = branches.Members.Single(item => item.Name == "木木");
                var generation = failed.Generation;
                var request = failed.RequestId;
                MemberMenu.Build(branchMenu, group, mumu);
                var resume = branchMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, MemberSessionAction.Title));
                Assert(resume.IsEnabled && Equals(resume.ToolTip, onlyResume.RetryResumeReason), "resume-only fallback was unavailable or mislabeled");
                resume.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                WaitFor(() => hub.SessionRequests.Count == 2 && !workspace.IsBusy, "avatar menu resume fallback");
                var resumed = hub.SessionRequests[1];
                Assert(resumed.MembershipId == mumu.MembershipId && resumed.BranchId == hub.B3
                    && resumed.ExpectedGeneration == generation && resumed.ExpectedRequestId == request
                    && resumed.ResumeBranchSession == true && !resumed.ChangeWorkspace,
                    "resume-only fallback sent a fresh or unfenced request");

                // 4. With branch list and members panel closed, real chat avatar menu 重开原生会话 surfaces a single visible error.
                branchWindow.Close();
                Drain();
                hub.FailRow("木木", hub.B3, "native_start_failed");
                Pump(branches.RefreshSessionsAsync());
                const string busyError = "Synthetic receiver still restarting";
                hub.SessionFailure = new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, busyError);
                avatarMenu.PlacementTarget = avatarButton;
                avatarMenu.IsOpen = true;
                Drain();
                var retryForError = avatarMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, MemberSessionAction.Title));
                Assert(retryForError.IsEnabled, "重开原生会话 was disabled after second failure");
                retryForError.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                avatarMenu.IsOpen = false;
                WaitFor(() => !workspace.IsBusy && workspace.Error == busyError, "retry resume real error surfaced");
                window.UpdateLayout();
                Drain();
                var barNotice = (FrameworkElement)chat.FindName("BarSessionNotice");
                var barError = (FrameworkElement)chat.FindName("BarSessionError");
                var barErrorTexts = Descendants<TextBlock>(barError).Where(tb => tb.IsVisible).Select(tb => tb.Text).ToArray();
                Assert(workspace.Error == busyError
                    && branches.Members.Single(item => item.Name == "木木").Error == busyError
                    && barNotice.IsVisible && barError.IsVisible && barErrorTexts.Contains(busyError),
                    $"重开原生会话 failure from closed-panel chat avatar did not render visible BarSessionError (notice={barNotice.IsVisible}, error={barError.IsVisible}, texts=[{string.Join(" | ", barErrorTexts)}])");
                hub.SessionFailure = null;
            }
            finally
            {
                if (branchWindow.IsLoaded) branchWindow.Close();
                Drain();
            }
        }
        finally
        {
            window.Close();
            Drain();
        }
        Console.WriteLine("PASS: unified member restart prefers fresh, preserves resume-only recovery and surfaces request errors");
    }

    // ---- Viewing races and the primary-only thinking line ----------------------------------------------------

    /// <summary>2026-11-07 user: “首次打开会话时，会话分支是最近活跃的一个”; once open, later activity elsewhere does not move the view.</summary>
    private static void CheckOpensOnLatestBranch()
    {
        using var hub = new BranchHub(primaryLatest: false);
        var group = new GroupViewModel("合成最近活跃群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => branches.IsListLoaded, "first branch list");
        try { WaitFor(() => Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(message => message.Body)), "latest branch timeline", 15000); }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException($"latest branch timeline: viewed {(branches.ViewedBranchId == hub.B2 ? "B2" : branches.ViewedBranchId == hub.B1 ? "B1" : "other")}, "
                + $"shown [{string.Join(",", Bodies(group).Take(3))}…] ({Bodies(group).Count()}), B2 pages {hub.BranchPageCalls.Count(id => id == hub.B2)}");
        }
        Assert(branches.ViewedBranchId == hub.B2 && branches.ActiveBranchId == hub.B1 && !branches.IsViewingPrimary
            && hub.SwitchCalls.Count == 0 && hub.SessionRequests.Count == 0,
            "a fresh conversation did not open on the most recently active branch, or opening it moved a native session");
        hub.ServerSideSwitch(hub.B3, emit: false);
        Pump(branches.RefreshAsync());
        Assert(branches.ViewedBranchId == hub.B2 && branches.Branches[0].BranchId == hub.B3, "a later list moved the open view to another active branch");
    }

    private static void CheckFirstLoadView()
    {
        using var hub = new BranchHub();
        var held = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.HoldBranchPage = (hub.B1, held);
        var group = new GroupViewModel("合成首次载入群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        var start = connection.StartAsync();
        WaitFor(() => hub.BranchPageCalls.Contains(hub.B1), "first held timeline");
        var branches = group.Branches!;
        Pump(branches.RefreshAsync());
        branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == hub.B2));
        held.SetResult(new PageResult<MessageView> { Items = hub.Messages[hub.B1] });
        Pump(start);
        Assert(branches.ViewedBranchId == hub.B2 && Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(message => message.Body)),
            "viewing during first load canceled initialization or applied a stale page");
        hub.ServerSideSwitch(hub.B3, emit: true);
        WaitFor(() => branches.ActiveBranchId == hub.B3, "event stream after first-load viewing");
        Assert(branches.ViewedBranchId == hub.B2 && hub.SwitchCalls.Count == 0 && hub.SessionRequests.Count == 0, "first-load viewing changed a native session");
    }

    private static void CheckViewRaces(string? screenshots)
    {
        using var hub = new BranchHub();
        hub.Foreground.Add(hub.B1);
        var group = new GroupViewModel("合成查看群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        Pump(branches.RefreshAsync());
        hub.SetActivity("小岚", ReceiverActivities.Responding);
        Pump(connection.RefreshAsync());
        group.Draft = "固定查看草稿";
        Assert(group.AddBranchReference(hub.B2, "旧需求讨论"), "cannot reference another branch");
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 960, Height = 720, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic view check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            bool ShowsMemberActivity() => group.Activity.AllRows.Any(row => row.Name == "小岚" && row.LiveActivity is { IsWorking: true });
            WaitFor(ShowsMemberActivity, "working member in the primary branch");
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(message => message.Body)), "view B2");
            ChatSwitchCoverChecks.WaitReady(history);
            Assert(!ShowsMemberActivity() && !group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any()
                && group.Activity.AllRows.Count == 5 && group.Activity.AllRows.All(row => !row.IsWorking && !row.HasStep && !row.HasActivity),
                "another branch retained the base session's execution progress in chat or the member panel");
            Assert(hub.SwitchCalls.Count == 0 && group.CanSend && group.Draft == "固定查看草稿" && group.BranchReferences.Count == 0
                && group.BranchNotice!.Contains("指向它自己的引用已移除", StringComparison.Ordinal),
                "viewing switched, blocked sending, lost the draft or kept a self-reference");
            Save(window, screenshots, "branch-view-other.png");
        }
        finally { window.Close(); }
        // 2026-11-10 一期 R10 (“会话不再区分主次分支，允许全部删除”, service side C2): the primary branch may be deleted; the shown one still not.
        Assert(!branches.RequestDeleteCommand.CanExecute(branches.Branches.Single(branch => branch.BranchId == hub.B2)), "the shown branch can be deleted");
        Assert(branches.RequestDeleteCommand.CanExecute(branches.Branches.Single(branch => branch.BranchId == hub.B1)), "the primary branch still cannot be deleted");
        Pump(connection.RefreshAsync());
        Assert(branches.ViewedBranchId == hub.B2, "a snapshot jumped the view back to the primary branch");
        var delayed = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.HoldBranchPage = (hub.B4, delayed);
        branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == hub.B4));
        WaitFor(() => hub.BranchPageCalls.LastOrDefault() == hub.B4, "held branch page");
        branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == hub.B5));
        branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == hub.B4));
        delayed.SetResult(new PageResult<MessageView> { Items = hub.Messages[hub.B4] });
        WaitFor(() => branches.ViewedBranchId == hub.B4 && Bodies(group).SequenceEqual(hub.Messages[hub.B4].Select(message => message.Body)), "latest ABA viewing page");
        Assert(hub.SwitchCalls.Count == 0 && hub.SessionRequests.Count == 0, "viewing requested native sessions");
    }

    /// <summary>
    /// UX-01.02/01.03 regression: a fresh branch shows each member's avatar, name and connection dot.
    /// An active turn in the branch being left must not turn into this branch's “结束于” row while the
    /// old turn-control projection is still being replaced; returning to the running branch keeps its
    /// real state, and only a real end in the shown branch may leave the low-emphasis end marker.
    /// </summary>
    private static void CheckNewBranchActivityIsolation(string? screenshots)
    {
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成新会话隔离群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => branches.IsListLoaded && group.Members.Count == 5 && group.TurnControls is not null, "branch member/runtime projection");

        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-20);
        hub.SetBaseActiveTurn("小岚", startedAt);
        Pump(connection.RefreshAsync());
        var friend = group.Members.Single(member => member.Name == "小岚");
        WaitFor(() => group.Activity.AllRows.SingleOrDefault(row => ReferenceEquals(row.Member, friend))?.IsWorking == true,
            "working pill in the branch that owns the turn");
        var oldTargets = group.TurnControls!.Targets.Count;

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat, Width = 960, Height = 720, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic activity branch isolation"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Drain();
            Save(window, screenshots, "activity-branch-running.png");

            branches.CreateCommand.Execute(null);
            WaitFor(() => !branches.IsBusy && branches.Branches.Any(item => item.BranchId == hub.Created), "create a fresh branch");

            // An independent window pinned to the fresh branch must stay clean while the first window
            // still shows the other branch's real active turn.
            var branchGroup = new GroupViewModel("合成新会话独立窗", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
                new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId, PinnedBranchId = hub.Created };
            using var branchConnection = new ProjectConnection(hub.Gateway, branchGroup, Dispatcher.CurrentDispatcher, _ => { });
            Pump(branchConnection.StartAsync());
            WaitFor(() => branchGroup.Branches?.ViewedBranchId == hub.Created && branchGroup.Members.Count == 5,
                "independent branch window projection");
            var branchFriend = branchGroup.Members.Single(member => member.Name == "小岚");
            var branchRow = branchGroup.Activity.AllRows.Single(item => ReferenceEquals(item.Member, branchFriend));
            Assert(!branchRow.IsWorking && !branchRow.IsStopped && !branchRow.HasActivity && !branchRow.HasStep,
                $"an independent fresh-branch window inherited another window's execution (stopped={branchRow.IsStopped}, working={branchRow.IsWorking}, activity='{branchRow.ActivityText}')");

            branches.RequestSwitchCommand.Execute(Row(branches, hub.Created));
            WaitFor(() => branches.ViewedBranchId == hub.Created && !branches.IsBusy && !group.IsHistoryLoading, "view the fresh branch");
            Drain();

            var row = group.Activity.AllRows.Single(item => ReferenceEquals(item.Member, friend));
            Assert(oldTargets > 0, "fixture did not retain the previous branch's turn control");
            Assert(!row.IsStopped && !row.IsWorking && !row.HasActivity && !row.HasStep && row.ElapsedText.Length == 0,
                $"a fresh branch inherited another branch's execution (stopped={row.IsStopped}, working={row.IsWorking}, activity='{row.ActivityText}', step='{row.StepBadge}')");
            Assert(group.TurnControls.Targets.Count == 0, "a fresh branch retained another branch's stop control");
            Save(window, screenshots, "activity-branch-fresh.png");

            // Returning to the running branch must restore that branch's own real working state.
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B1));
            WaitFor(() => branches.ViewedBranchId == hub.B1 && !branches.IsBusy && !group.IsHistoryLoading, "return to the running branch");
            Pump(connection.RefreshAsync());
            WaitFor(() => group.Activity.AllRows.SingleOrDefault(item => ReferenceEquals(item.Member, friend))?.IsWorking == true,
                "returning to the running branch lost its real state");
            // A real end observed while this branch is shown keeps its low-emphasis marker, with the
            // receiver's actual end time rather than the moment the desktop happened to notice it.
            var endedAt = DateTimeOffset.UtcNow.AddSeconds(-2);
            hub.EndBaseActiveTurn("小岚", endedAt);
            Pump(connection.RefreshAsync());
            WaitFor(() => group.Activity.AllRows.SingleOrDefault(item => ReferenceEquals(item.Member, friend))?.IsStopped == true,
                "a real end in the shown branch was not recorded", milliseconds: 10000);
            var stopped = group.Activity.AllRows.Single(item => ReferenceEquals(item.Member, friend));
            Assert(stopped.ActivityText!.Contains(endedAt.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal),
                $"the end marker used observation time instead of the receiver's end time: '{stopped.ActivityText}'");
            Save(window, screenshots, "activity-branch-ended.png");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Isolated UX-00.03 entry for the single A-end + switch-to-new-empty-B deterministic race fixture.
    /// </summary>
    internal static void RunEndSwitchToNewEmptyBranchRace(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckEndSwitchToNewEmptyBranchRace(screenshots);
        Console.WriteLine("PASS: UX-00.03 A-end switch-to-new-empty-B race (stale reads + 3s StopDelay tail + empty/late isolation + return)");
    }

    /// <summary>
    /// UX-00.03 deterministic race: ending a turn on A concurrently with switching to a brand-new empty
    /// branch B (both during in-flight snapshot/session reads and inside Thinking's 3s StopDelay tail)
    /// must render B's clean empty state and all member avatars/dots with zero A end markers, resist
    /// late A arrivals, and recover A's real idle state upon returning. Uses gated hub reads and a
    /// deterministic clock (no wall-clock sleep guessing).
    /// </summary>
    private static void CheckEndSwitchToNewEmptyBranchRace(string? screenshots)
    {
        var clock = new DeterministicClock(DateTimeOffset.UtcNow);
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成A结束切B空会话竞态群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId), clock) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => branches.IsListLoaded && group.Members.Count == 5 && group.TurnControls is not null
            && branches.ViewedBranchId == hub.B1 && !group.IsHistoryLoading, "initial branch B1 projection");

        var friend = group.Members.Single(member => member.Name == "小岚");
        hub.SetBaseActiveTurn("小岚", clock.GetUtcNow().AddSeconds(-15), "act-race-1");
        Pump(connection.RefreshAsync());
        WaitFor(() => group.Thinking.IsVisible
            && group.Activity.AllRows.SingleOrDefault(row => ReferenceEquals(row.Member, friend))?.IsWorking == true
            && group.TurnControls!.Targets.Count == 1, "active turn act-race-1 in B1");

        var host = new ChatFixture(group);
        var members = new ActivityOverflowView { Host = host, FillsHost = true, Width = 364 };
        var chat = new ChatView { DataContext = host, MemberPanel = members };
        var content = new DockPanel();
        DockPanel.SetDock(members, Dock.Right);
        content.Children.Add(members);
        content.Children.Add(chat);
        var window = new Window
        {
            Content = content, Width = 1980, Height = 720, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic A-end switch-to-empty-B race"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        var openCleanups = new List<Action>();
        try
        {
            var messageHistory = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(messageHistory);
            Drain();
            var windowDpi = System.Windows.Media.VisualTreeHelper.GetDpi(chat);
            Console.WriteLine(
                $"DIAG [Race window metrics]: reqWidth=1980, winActual={window.ActualWidth:F1}x{window.ActualHeight:F1}, " +
                $"clientWidth={chat.ActualWidth:F1}, historyArea={messageHistory.ActualWidth:F1}, " +
                $"activityWidth={chat.ActivityWidth:F1}, bandWidth={chat.ActivityLayout?.BandWidth:F1}, " +
                $"capacity={chat.ActivityLayout?.Capacity}, rows={chat.ActivityLayout?.Rows.Count}, " +
                $"dpi={windowDpi.DpiScaleX:F2}x/{windowDpi.DpiScaleY:F2} ({windowDpi.PixelsPerInchX:F0}x{windowDpi.PixelsPerInchY:F0} ppi)");

            // Case 1: A ends on the Hub while stale active snapshot/sessions reads are in-flight and
            // switching immediately to brand-new empty branch B (page also held until stale reads settle).
            branches.CreateCommand.Execute(null);
            WaitFor(() => !branches.IsBusy && branches.Branches.Any(item => item.BranchId == hub.Created),
                "create fresh empty branch B1_empty");
            var emptyB = hub.Created;

            var (staleSnapEntered, staleSnapTask, releaseStaleSnap) = hub.HoldNextSnapshot();
            var staleSnapReleased = false;
            openCleanups.Add(() => { staleSnapReleased = true; releaseStaleSnap(); });

            var (staleSessEntered, staleSessTask, releaseStaleSess) = hub.HoldNextSessionsWithEntered();
            var staleSessReleased = false;
            openCleanups.Add(() => { staleSessReleased = true; releaseStaleSess(); });

            var inFlightRefresh = connection.RefreshAsync();
            var inFlightSessions = branches.RefreshSessionsAsync();
            Pump(Task.WhenAll(staleSnapEntered, staleSessEntered));

            var heldEmptyBPage = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var emptyBPageEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            openCleanups.Add(() => heldEmptyBPage.TrySetResult(new PageResult<MessageView> { Items = [] }));
            hub.HoldBranchPage = (emptyB, heldEmptyBPage);
            hub.BranchPageEntered = emptyBPageEntered;

            var endedAt1 = clock.GetUtcNow();
            hub.EndBaseActiveTurn("小岚", endedAt1, "act-race-1");
            hub.EmitReceiverUpdate();
            branches.RequestSwitchCommand.Execute(Row(branches, emptyB));
            Drain();

            Assert(branches.ViewedBranchId == emptyB
                && staleSnapEntered.IsCompleted && staleSessEntered.IsCompleted
                && !staleSnapReleased && !staleSessReleased
                && !staleSnapTask.IsCompleted && !staleSessTask.IsCompleted
                && !inFlightRefresh.IsCompleted && !inFlightSessions.IsCompleted,
                $"Case 1 gate proof failed before releasing stale reads (viewed={branches.ViewedBranchId == emptyB}, " +
                $"snapEntered={staleSnapEntered.IsCompleted}, sessEntered={staleSessEntered.IsCompleted}, " +
                $"snapDone={staleSnapTask.IsCompleted}, sessDone={staleSessTask.IsCompleted}, " +
                $"refreshDone={inFlightRefresh.IsCompleted}, sessionsDone={inFlightSessions.IsCompleted})");

            staleSnapReleased = true;
            releaseStaleSnap();
            staleSessReleased = true;
            releaseStaleSess();
            Pump(emptyBPageEntered.Task);
            Assert(!heldEmptyBPage.Task.IsCompleted, "Case 1 empty B page completed before explicit release");
            Assert(branches.ViewedBranchId == emptyB && group.IsHistoryLoading
                && !group.ShowsEmptyBranch && !((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "Case 1 loading state showed EmptyBranchHint prematurely");
            LogEmptyBranchState(chat, group, branches, "Case 1 loading empty B while page held");
            heldEmptyBPage.TrySetResult(new PageResult<MessageView> { Items = [] });
            Pump(Task.WhenAll(inFlightRefresh, inFlightSessions));
            WaitFor(() => branches.ViewedBranchId == emptyB && !branches.IsBusy && !group.IsHistoryLoading,
                "empty branch B settled after stale reads");
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Drain();
            AssertEmptyBranchActivityAndView(chat, group, branches, emptyB, "Case 1 empty B right after concurrent A-end switch");
            Save(window, screenshots, "activity-end-switch-empty-b.png");

            // Advance past StopDelay deterministically and inject late A end outcome + B1 reply while viewing empty B.
            clock.Advance(TimeSpan.FromSeconds(4));
            group.Thinking.RefreshClock();
            Drain();
            hub.SetBaseIdleWithOutcome("小岚", endedAt1, "act-race-1");
            hub.EmitReceiverUpdate();
            hub.LeakOldBranchOnce = hub.B1;
            hub.EmitFriendMessage("小岚", hub.B1, "A 迟到结束消息");
            WaitFor(() => Row(branches, hub.B1).UnreadCount == 1, "late A reply counted on B1 unread while on B");
            Pump(connection.ResyncAsync());
            Pump(branches.RefreshSessionsAsync());
            Drain();
            AssertEmptyBranchActivityAndView(chat, group, branches, emptyB, "Case 1 empty B after >3s clock and late A outcome/reply");

            // Case 2: Return to A (B1), start act-race-2, enter Thinking's 3s tail without advancing the clock,
            // switch immediately to a second empty branch B2 while its own GetSnapshotAsync (with A's end receipt) is held,
            // verify empty B2 both before and after advancing >3s StopDelay + snapshot resolution, then return to A.
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B1));
            WaitFor(() => branches.ViewedBranchId == hub.B1 && !branches.IsBusy && !group.IsHistoryLoading,
                "return to branch B1 after Case 1");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            Drain();
            LogEmptyBranchState(chat, group, branches, "Case 1 return to non-empty active B1");
            Assert(branches.BranchRevision == 1, $"expected BranchRevision=1 without server switch bump, got {branches.BranchRevision}");
            Assert(!group.ShowsEmptyBranch && !((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "returning to A (B1) kept EmptyBranchHint visible");
            Assert(Bodies(group).Contains("A 迟到结束消息") && Row(branches, hub.B1).UnreadCount == 0,
                "returning to A (B1) dropped late A message or kept unread count");
            Assert(!group.Thinking.IsVisible && group.TurnControls!.Targets.Count == 0 && !group.TurnControls.IsCompactVisible,
                "returning to idle A kept active thinking or turn controls");
            var returnedFriend = group.Activity.AllRows.Single(row => ReferenceEquals(row.Member, friend));
            Assert(returnedFriend is { IsIdle: true, IsWorking: false, IsStopped: false, HasActivity: false, AvatarConnection: ConnectionState.Ready },
                $"returning to idle A manufactured an end/working pill (idle={returnedFriend.IsIdle}, working={returnedFriend.IsWorking}, stopped={returnedFriend.IsStopped}, activity='{returnedFriend.ActivityText}')");

            hub.SetBaseActiveTurn("小岚", clock.GetUtcNow().AddSeconds(-5), "act-race-2");
            Pump(connection.RefreshAsync());
            WaitFor(() => group.Thinking.IsVisible
                && group.Activity.AllRows.SingleOrDefault(row => ReferenceEquals(row.Member, friend))?.IsWorking == true
                && group.TurnControls!.Targets.Count == 1, "act-race-2 working in B1");

            branches.CreateCommand.Execute(null);
            WaitFor(() => !branches.IsBusy && branches.Branches.Any(item => item.BranchId == hub.Created && item.BranchId != emptyB),
                "create second empty branch B2");
            var emptyB2 = hub.Created;

            var endedAt2 = clock.GetUtcNow();
            hub.EndBaseActiveTurn("小岚", endedAt2, "act-race-2");
            Pump(connection.RefreshAsync());
            Assert(!friend.Receiver.IsResponding && group.Thinking.IsVisible
                && group.Activity.AllRows.Single(row => ReferenceEquals(row.Member, friend)).IsWorking,
                "fixture did not enter deterministic 3s Thinking StopDelay tail on A");

            var (tailSnapEntered, tailSnapTask, releaseTailSnap) = hub.HoldNextSnapshot();
            var tailSnapReleased = false;
            openCleanups.Add(() => { tailSnapReleased = true; releaseTailSnap(); });

            branches.RequestSwitchCommand.Execute(Row(branches, emptyB2));
            Pump(tailSnapEntered);
            WaitFor(() => branches.ViewedBranchId == emptyB2 && !group.IsHistoryLoading,
                "empty B2 timeline ready while end snapshot held");
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Drain();
            Assert(tailSnapEntered.IsCompleted && !tailSnapReleased && !tailSnapTask.IsCompleted,
                $"Case 2 gate proof failed at mid-check: entered={tailSnapEntered.IsCompleted}, released={tailSnapReleased}, done={tailSnapTask.IsCompleted}");
            AssertEmptyBranchActivityAndView(chat, group, branches, emptyB2, "Case 2 empty B2 mid-3s-tail before snapshot resolves");
            Save(window, screenshots, "activity-end-tail-switch-empty-b2.png");

            clock.Advance(TimeSpan.FromSeconds(4));
            group.Thinking.RefreshClock();
            Drain();
            Assert(tailSnapEntered.IsCompleted && !tailSnapReleased && !tailSnapTask.IsCompleted,
                "Case 2 tail snapshot completed unexpectedly before explicit release");
            tailSnapReleased = true;
            releaseTailSnap();
            Pump(connection.RefreshAsync());
            WaitFor(() => branches.ViewedBranchId == emptyB2 && !branches.IsBusy && !group.IsHistoryLoading,
                "empty B2 settled after snapshot resolves");
            Drain();
            AssertEmptyBranchActivityAndView(chat, group, branches, emptyB2, "Case 2 empty B2 after >3s clock and A-end snapshot resolves");

            branches.RequestSwitchCommand.Execute(Row(branches, hub.B1));
            WaitFor(() => branches.ViewedBranchId == hub.B1 && !branches.IsBusy && !group.IsHistoryLoading,
                "return to branch B1 after Case 2");
            Pump(connection.RefreshAsync());
            Drain();
            var finalRow = group.Activity.AllRows.Single(row => ReferenceEquals(row.Member, friend));
            Assert(finalRow is { IsIdle: true, IsWorking: false, IsStopped: false, HasActivity: false, AvatarConnection: ConnectionState.Ready },
                "final return to A did not recover clean idle state");
            hub.SetOnline("小岚", false);
            Pump(connection.RefreshAsync());
            WaitFor(() => !group.Activity.AllRows.Single(row => ReferenceEquals(row.Member, friend)).IsWorking, "expired check");
            var expiredRow = group.Activity.AllRows.Single(row => ReferenceEquals(row.Member, friend));
            Assert(!expiredRow.IsStopped && expiredRow.AvatarConnection == ConnectionState.Lost,
                $"expired receiver became stopped or kept Ready dot (stopped={expiredRow.IsStopped}, dot={expiredRow.AvatarConnection})");
        }
        finally
        {
            hub.HoldBranchPage = null;
            hub.BranchPageEntered = null;
            foreach (var cleanup in openCleanups)
            {
                cleanup();
            }
            window.Close();
            Drain();
        }
    }

    private static void CheckEmptyBranchHintStates()
    {
        using var hub = new BranchHub();
        var b1Index = hub.Branches.FindIndex(item => item.BranchId == hub.B1);
        hub.Branches[b1Index] = hub.Branches[b1Index] with { MessageCount = 0 };
        hub.Messages[hub.B1].Clear();

        var group = new GroupViewModel("合成空分支状态群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => branches.IsListLoaded && branches.ViewedBranchId == hub.B1 && !group.IsHistoryLoading,
            "initial empty primary branch projection");

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat, Width = 960, Height = 680, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic EmptyBranchHint state regression"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        TaskCompletionSource<PageResult<MessageView>>? pendingEmptyPage = null;
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Drain();
            LogEmptyBranchState(chat, group, branches, "Regression: initial empty primary B1");
            Assert(branches.BranchRevision == 1 && branches.ViewedBranch is { Ordinal: 1, IsActive: true }
                && !group.Items.OfType<MessageItemViewModel>().Any(),
                "initial default primary fixture state mismatch");
            Assert(!group.ShowsEmptyBranch && !((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "initial default empty primary branch should keep EmptyBranchHint collapsed");

            branches.CreateCommand.Execute(null);
            WaitFor(() => !branches.IsBusy && branches.Branches.Any(item => item.BranchId == hub.Created),
                "create revision-1 non-primary empty branch");
            var nonPrimaryEmpty = hub.Created;
            Assert(branches.BranchRevision == 1 && branches.ViewedBranchId == hub.B1
                && !group.ShowsEmptyBranch && !((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "CreateOnly changed revision or prematurely showed EmptyBranchHint on primary B1");

            var heldPage = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pageEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingEmptyPage = heldPage;
            hub.HoldBranchPage = (nonPrimaryEmpty, heldPage);
            hub.BranchPageEntered = pageEntered;

            branches.RequestSwitchCommand.Execute(Row(branches, nonPrimaryEmpty));
            Pump(pageEntered.Task);
            WaitFor(() => branches.ViewedBranchId == nonPrimaryEmpty && group.IsHistoryLoading,
                "loading state on revision-1 non-primary empty branch");
            Drain();
            LogEmptyBranchState(chat, group, branches, "Regression: loading non-primary empty branch");
            Assert(group.IsHistoryLoading && !group.ShowsEmptyBranch && !((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "EmptyBranchHint became visible while branch history was still loading");

            pendingEmptyPage = null;
            heldPage.TrySetResult(new PageResult<MessageView> { Items = [] });
            WaitFor(() => branches.ViewedBranchId == nonPrimaryEmpty && !group.IsHistoryLoading,
                "loaded revision-1 non-primary empty branch");
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Drain();
            LogEmptyBranchState(chat, group, branches, "Regression: loaded rev-1 non-primary empty branch");
            Assert(branches.BranchRevision == 1 && branches.IsListLoaded
                && branches.ViewedBranch is { IsActive: false, Ordinal: > 1 }
                && !group.Items.OfType<MessageItemViewModel>().Any(),
                "loaded non-primary empty branch metadata mismatch");
            Assert(group.ShowsEmptyBranch && ((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "loaded revision-1 CreateOnly non-primary empty branch did not present EmptyBranchHint");

            branches.RequestSwitchCommand.Execute(Row(branches, hub.B1));
            WaitFor(() => branches.ViewedBranchId == hub.B1 && !group.IsHistoryLoading,
                "return to initial empty primary branch");
            Drain();
            LogEmptyBranchState(chat, group, branches, "Regression: back to initial empty primary B1");
            Assert(branches.ViewedBranch is { Ordinal: 1, IsActive: true }
                && !group.ShowsEmptyBranch && !((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "returning to initial empty primary B1 showed EmptyBranchHint");

            branches.RequestSwitchCommand.Execute(Row(branches, hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && !group.IsHistoryLoading
                && group.Items.OfType<MessageItemViewModel>().Any(),
                "non-empty branch B2 loaded");
            Drain();
            LogEmptyBranchState(chat, group, branches, "Regression: non-empty branch B2");
            Assert(!group.ShowsEmptyBranch && !((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible,
                "non-empty branch presented EmptyBranchHint");

            Console.WriteLine("PASS: EmptyBranchHint state regression (initial primary hidden, loading hidden, rev-1 non-primary empty visible, non-empty hidden)");
        }
        finally
        {
            hub.HoldBranchPage = null;
            hub.BranchPageEntered = null;
            pendingEmptyPage?.TrySetResult(new PageResult<MessageView> { Items = [] });
            window.Close();
            Drain();
        }
    }

    private static void LogEmptyBranchState(ChatView chat, GroupViewModel group, ConversationBranchesViewModel branches, string phase)
    {
        var viewed = branches.ViewedBranch;
        var itemTypes = group.Items.Count == 0
            ? "none"
            : string.Join(",", group.Items.Select(item => item.GetType().Name));
        var hintVisible = ((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible;
        var layout = chat.ActivityLayout;
        var history = chat.FindName("MessageHistory") as FrameworkElement;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(chat);
        Console.WriteLine(
            $"DIAG [{phase}]: rev={branches.BranchRevision}, viewed={branches.ViewedBranchId} " +
            $"(loaded={branches.IsListLoaded}, ordinal={viewed?.Ordinal}, isActive={viewed?.IsActive}), " +
            $"items={group.Items.Count} [{itemTypes}], ShowsEmptyBranch={group.ShowsEmptyBranch}, EmptyBranchHintVisible={hintVisible}, " +
            $"clientWidth={chat.ActualWidth:F1}, historyArea={history?.ActualWidth:F1}, activityWidth={chat.ActivityWidth:F1}, " +
            $"bandWidth={layout?.BandWidth:F1}, slots={layout?.Rows.Count}/{layout?.Capacity}, overflow={layout?.OverflowText ?? "none"}, " +
            $"dpi={dpi.DpiScaleX:F2} ({dpi.PixelsPerInchX:F0} ppi)");
    }

    private static void AssertEmptyBranchActivityAndView(ChatView chat, GroupViewModel group, ConversationBranchesViewModel branches, Guid expectedBranchId, string phase)
    {
        LogEmptyBranchState(chat, group, branches, phase);
        Assert(branches.IsSupported && !branches.HasNoBranches && branches.IsListLoaded
            && branches.ViewedBranch is { } viewed && viewed.BranchId == expectedBranchId && !viewed.IsActive,
            $"{phase}: viewed branch identity mismatch (supported={branches.IsSupported}, noBranches={branches.HasNoBranches}, loaded={branches.IsListLoaded}, viewed={branches.ViewedBranch?.BranchId}, active={branches.ViewedBranch?.IsActive})");
        Assert(branches.ViewedBranchId == expectedBranchId && !branches.IsBusy && !group.IsHistoryLoading,
            $"{phase}: unexpected branch/loading state (viewed={branches.ViewedBranchId}, busy={branches.IsBusy}, loading={group.IsHistoryLoading})");
        Assert(group.ShowsEmptyBranch && ((FrameworkElement)chat.FindName("EmptyBranchHint")).IsVisible
            && !group.Items.OfType<MessageItemViewModel>().Any(),
            $"{phase}: empty branch did not present EmptyBranchHint with zero messages");
        Assert(!group.Thinking.IsVisible && string.IsNullOrEmpty(group.Thinking.Text)
            && group.TurnControls!.Targets.Count == 0 && !group.TurnControls.IsCompactVisible,
            $"{phase}: active thinking or stop control leaked into empty branch (thinking='{group.Thinking.Text}', targets={group.TurnControls!.Targets.Count})");
        Assert(group.Activity.AllRows.Count == 5, $"{phase}: expected 5 member rows, got {group.Activity.AllRows.Count}");
        foreach (var row in group.Activity.AllRows)
        {
            Assert(row.HasMember && row.IsIdle && !row.IsStopped && !row.IsWorking && !row.IsRecord
                && !row.HasActivity && !row.HasStep && !row.HasTurn && row.ElapsedText.Length == 0,
                $"{phase}: member '{row.Name}' leaked execution/end marker on empty branch (idle={row.IsIdle}, stopped={row.IsStopped}, working={row.IsWorking}, activity='{row.ActivityText}', step='{row.StepBadge}')");
            var expectedDot = row.Name == "青禾" ? ConnectionState.Lost : ConnectionState.Ready;
            Assert(row.AvatarConnection == expectedDot,
                $"{phase}: member '{row.Name}' dot expected {expectedDot}, got {row.AvatarConnection}");
            if (row.Name != "青禾")
                Assert(row.InlineText is null, $"{phase}: online idle member '{row.Name}' had unexpected inline text '{row.InlineText}'");
        }
        // No old controls or timer may remain attached after an empty branch opens.
        var history = (ChatHistoryHost)chat.FindName("MessageHistory");
        Assert(!group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any()
            && history.ActiveList is { } list && !Descendants<FriendActivityBubbleView>(list).Any(view => view.IsVisible),
            $"{phase}: empty branch retained a previous activity bubble");
        var members = (ItemsControl)chat.MemberPanel!.FindName("OverflowItems");
        Assert(members.IsVisible && members.Items.OfType<ActivityRowViewModel>().Count() == group.Activity.AllRows.Count,
            $"{phase}: the member panel did not display all five friends");
        foreach (var row in group.Activity.AllRows)
        {
            var container = members.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement
                ?? throw new InvalidOperationException($"{phase}: missing member panel row for {row.Name}");
            var avatar = Descendants<Avatar>(container).Single();
            var turn = Descendants<Button>(container).Single(button => button.Name == "OverflowRowTurn");
            var status = row.ListSection == MemberListSection.Abnormal ? "AbnormalStatus" : "IdleStatus";
            Assert(avatar.IsVisible && avatar.Connection == row.AvatarConnection && !turn.IsVisible
                && row.LiveActivity is null && !Descendants<FriendActivityBubbleView>(container).Any(view => view.IsVisible)
                && Descendants<TextBlock>(container).Any(text => text.Name == status && text.IsVisible && text.Text == row.IdleStatusText)
                && !Descendants<TextBlock>(container).Any(text => text.Name == "OverflowActivityText" && text.IsVisible),
                $"{phase}: member panel showed stale activity or connection state for {row.Name}");
        }
    }

    private sealed class DeterministicClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset current = initial;
        public void Advance(TimeSpan delta) => current += delta;
        public override DateTimeOffset GetUtcNow() => current;
    }

    /// <summary>
    /// A thinking entry can outlive ActiveTurn for three seconds. An earlier turn's last_outcome must
    /// not be re-attributed to the execution that just started, and a real new receipt must still show.
    /// </summary>
    private static void CheckStaleOutcomeExecutionFence()
    {
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成旧回执隔离群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        WaitFor(() => group.Members.Count == 5 && group.TurnControls is not null, "stale-outcome fixture projection");
        var friend = group.Members.Single(member => member.Name == "小岚");
        ActivityRowViewModel Row() => group.Activity.AllRows.Single(row => ReferenceEquals(row.Member, friend));
        string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        var action1Start = DateTimeOffset.UtcNow.AddSeconds(-30);
        hub.SetBaseActiveTurn("小岚", action1Start, "action-1");
        Pump(connection.RefreshAsync());
        WaitFor(() => Row().IsWorking, "action-1 working");
        var action1End = DateTimeOffset.UtcNow.AddSeconds(-20);
        hub.EndBaseActiveTurn("小岚", action1End, "action-1");
        Pump(connection.RefreshAsync());
        WaitFor(() => Row().IsStopped, "action-1 real end");
        Assert(Row().ActivityText!.Contains(Clock(action1End), StringComparison.Ordinal),
            $"the first real end did not use its receipt time: '{Row().ActivityText}'");

        // A new execution is running, but the receiver has only the previous turn's outcome.
        var action2Start = DateTimeOffset.UtcNow.AddSeconds(-10);
        hub.SetBaseActiveTurn("小岚", action2Start, "action-2");
        Pump(connection.RefreshAsync());
        WaitFor(() => Row().IsWorking, "action-2 working");
        hub.SetBaseIdleWithOutcome("小岚", action1End, "action-1");
        Pump(connection.RefreshAsync());
        Drain();
        Assert(!Row().IsStopped, "the old action-1 outcome was attributed to action-2");
        Assert(Row().ActivityText is null || !Row().ActivityText!.Contains(Clock(action1End), StringComparison.Ordinal),
            $"the old action-1 end leaked into action-2: '{Row().ActivityText}'");

        // The Thinking indicator keeps action-2 briefly after ActiveTurn clears; when it drops, the
        // stale outcome must not turn into a completion marker.
        Pump(Task.Delay(6000));
        Drain();
        Assert(!Row().IsStopped && !Row().HasActivity,
            $"the old outcome surfaced after the Thinking tail (stopped={Row().IsStopped}, activity='{Row().ActivityText}')");
        Assert(group.TurnControls!.Targets.Count == 0, "the idle receiver still offered a stop control");

        // A genuine new receipt still produces the low-emphasis end marker with its own time.
        var action3Start = DateTimeOffset.UtcNow.AddSeconds(-2);
        hub.SetBaseActiveTurn("小岚", action3Start, "action-3");
        Pump(connection.RefreshAsync());
        WaitFor(() => Row().IsWorking, "action-3 working");
        var action3End = DateTimeOffset.UtcNow.AddSeconds(-1);
        hub.EndBaseActiveTurn("小岚", action3End, "action-3");
        Pump(connection.RefreshAsync());
        WaitFor(() => Row().IsStopped, "action-3 real end", milliseconds: 10000);
        Assert(Row().ActivityText!.Contains(Clock(action3End), StringComparison.Ordinal)
            && !Row().ActivityText!.Contains(Clock(action1End), StringComparison.Ordinal),
            $"the real action-3 receipt was not shown correctly: '{Row().ActivityText}'");

        // Old receivers can omit the action id from last_outcome. The receipt time must still belong
        // to the execution this row observed; an earlier outcome must not become its end.
        var legacyObservedAt = DateTimeOffset.UtcNow.AddSeconds(-10);
        var legacy = new MemberViewModel("合成旧接收端", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid() };
        legacy.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "action-legacy", StartedAt = legacyObservedAt },
            ReportedAt = legacyObservedAt, ExpiresAt = legacyObservedAt.AddMinutes(5)
        }, true, legacyObservedAt));
        var legacyRow = new ActivityRowViewModel("legacy-receiver");
        legacyRow.CaptureExecution(legacy, null, legacyObservedAt, wasWorking: false);
        legacy.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
            LastOutcome = new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = null, Outcome = ReceiverOutcomes.Replied, At = legacyObservedAt.AddSeconds(-5) },
            ReportedAt = legacyObservedAt, ExpiresAt = legacyObservedAt.AddMinutes(5)
        }, true, legacyObservedAt));
        Assert(!legacyRow.IsConfirmedEnd(legacy), "an outcome without an action id from before this turn was treated as its end");
        legacy.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
            LastOutcome = new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = null, Outcome = ReceiverOutcomes.Replied, At = legacyObservedAt.AddSeconds(1) },
            ReportedAt = legacyObservedAt, ExpiresAt = legacyObservedAt.AddMinutes(5)
        }, true, legacyObservedAt));
        Assert(legacyRow.IsConfirmedEnd(legacy), "a new outcome after this turn started was rejected for an old receiver");
    }

    private static void CheckEmptyBranchFolder()
    {
        using var hub = new BranchHub();
        var originalIndex = hub.Branches.FindIndex(item => item.BranchId == hub.B1);
        hub.Branches[originalIndex] = hub.Branches[originalIndex] with { WorkspaceFolderLocked = true };
        var emptyIndex = hub.Branches.FindIndex(item => item.BranchId == hub.B2);
        hub.Branches[emptyIndex] = hub.Branches[emptyIndex] with
        {
            MessageCount = 0, WorkspaceFolderLocked = false, NotifyUnmentionedMembers = true
        };
        var group = new GroupViewModel("Workspace fixture", "", [], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        var projectFolder = Path.Combine(Path.GetTempPath(), "HarnessHub-project-folder");
        var branchFolder = Path.Combine(Path.GetTempPath(), "HarnessHub-empty-branch-folder");
        group.ApplyDetails(group.Name, projectFolder, null, 1);
        group.SetServiceMessageCount(6);
        var workspace = new ConversationWorkspaceViewModel(hub.Gateway, hub.ProjectId);
        group.SetWorkspaceSessions(workspace);
        using var branches = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, group);
        group.SetBranches(branches);
        branches.ApplyProject(hub.B1, 1);
        WaitFor(() => branches.IsListLoaded, "branch list for folder settings");
        group.ResetTimeline(hub.B1);
        group.Append(new MessageItemViewModel(null, "History in the other branch", DateTimeOffset.UtcNow));
        Assert(!workspace.CanChangeFolder && group.IsFolderLocked, "a branch and project with history both need a folder lock");

        Pump(branches.RequestSwitchToAsync(hub.B2));
        Assert(workspace.CanChangeFolder && group.IsFolderLocked && workspace.FolderLockReason is null,
            "another branch's timeline or the project-wide count locked the new branch");
        Pump(workspace.ChangeFolderAsync(branchFolder));
        var saved = hub.SettingsCalls.Single();
        Assert(saved.Branch == hub.B2 && saved.Command.WorkspacePath == branchFolder && saved.Command.NotifyUnmentionedMembers is null,
            "folder change did not use branch settings without changing notifications");
        Assert(branches.ViewedNotifyUnmentioned && group.Repository == projectFolder && group.FolderDisplayPath == branchFolder
            && group.ResourceFolder == branchFolder, "branch folder was not applied independently to the overview and resources");

        group.ResetTimeline(hub.B2);
        group.Append(new MessageItemViewModel(null, "Unsent local message", DateTimeOffset.UtcNow, SendState.Pending)
        { ExpectedBranchId = hub.B2 });
        Assert(!workspace.CanChangeFolder, "the new branch stayed editable during its first send");
        group.ResetTimeline(hub.B2);
        hub.Branches[emptyIndex] = hub.Branches[emptyIndex] with { WorkspaceFolderLocked = true };
        Pump(branches.RefreshAsync());
        Assert(!workspace.CanChangeFolder && workspace.FolderLockReason is not null,
            "cleared history unlocked a branch which had been used");
        var member = hub.MemberOf("小岚");
        workspace.ApplyMembers([member with { Workspace = member.Workspace! with
        {
            BranchId = hub.B2, RequestedPath = branchFolder, Applied = new ReceiverWorkspaceReport
            {
                Generation = member.Workspace!.Generation, State = "ready", ActualPath = branchFolder,
                HostName = Environment.MachineName, PathKind = "windows"
            }
        } }]);
        Pump(branches.RequestSwitchToAsync(hub.B1));
        Assert(!workspace.CanChangeFolder && group.FolderDisplayPath == projectFolder && group.ResourceFolder != branchFolder,
            "the branch folder leaked into the previous branch");
    }

    private static void CheckBranchNotificationRaces()
    {
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成会话群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => branches.IsListLoaded, "initial branch list for settings races");

        void View(Guid id) => branches.RequestSwitchCommand.Execute(Row(branches, id));
        View(hub.B2);
        var heldSettings = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.HoldSettings = heldSettings;
        branches.ViewedNotifyUnmentioned = true;
        WaitFor(() => hub.SettingsCalls.Count == 1, "held notification settings request");
        View(hub.B3);
        Assert(!branches.ViewedNotifyUnmentioned, "a pending setting from B2 appeared on B3");
        hub.TouchBranch(hub.B2);
        var branchVersion = hub.Branches.Single(item => item.BranchId == hub.B2).Version;
        heldSettings.SetResult(true);
        hub.HoldSettings = null;
        WaitFor(() => branches.CanEditNotify && Row(branches, hub.B2).Version == branchVersion, "conflict refresh after viewing a different branch");
        Assert(!branches.HasNotifyError && !branches.ViewedNotifyUnmentioned && hub.SettingsCalls[0].Branch == hub.B2,
            "the settings conflict appeared on B3 or targeted the wrong branch");

        View(hub.B2);
        var releaseList = hub.HoldNextBranchList();
        var listRefresh = branches.RefreshAsync();
        var index = hub.Branches.FindIndex(item => item.BranchId == hub.B2);
        var beforeSave = hub.Branches[index];
        hub.Branches[index] = beforeSave with { MessageCount = beforeSave.MessageCount + 1 };
        branches.ViewedNotifyUnmentioned = true;
        WaitFor(() => Row(branches, hub.B2).NotifyUnmentionedMembers && branches.CanEditNotify, "settings saved before stale list arrived");
        releaseList();
        Pump(listRefresh);
        Assert(branches.ViewedNotifyUnmentioned && Row(branches, hub.B2).Version > branchVersion,
            "a late list with an older branch version replaced its acknowledged notification setting");
    }

    // ---- Work panel follows the active branch --------------------------------------------------------------

    private static void CheckLiveBranchActivity()
    {
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成会话群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        hub.ReportBranch(hub.B1, ReceiverActivities.Idle, BranchRuntime(100, 1, "1"));
        hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, null);
        var turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "fixed-b2", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2) };
        hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 2, "2"), turn);
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        Pump(branches.RefreshAsync());
        Pump(branches.RefreshSessionsAsync());

        void View(Guid id) => branches.RequestSwitchCommand.Execute(branches.Branches.Single(branch => branch.BranchId == id));
        void CheckOverview(long tokens, double share, string cost) =>
            Assert(group.Overview is { } overview && overview.Input.Value == tokens &&
                overview.ContextSessions.Single().UsedShare == share && overview.CostLines.Single() == cost,
                $"shown branch's overview did not switch to {tokens} tokens / {cost}");

        CheckOverview(100, 0.25, "USD 1");
        Assert(!group.Thinking.IsVisible && !group.TurnControls!.IsCompactVisible, "background turn appeared in the base branch");
        // 2026-11-06 用户：“agent 看不出来是否在后台运行”: a branch nobody shows says it is thinking, from its own report.
        Assert(Row(branches, hub.B2).SessionText == "后台处理中 · 原生进展未确认 · 1 位好友" && Row(branches, hub.B1).SessionText.StartsWith("后台空闲", StringComparison.Ordinal),
            "background branch rows do not say who is processing / idle");
        View(hub.B2);
        CheckOverview(200, 0.5, "USD 2");
        WaitFor(() => group.Thinking.IsVisible, "non-base turn's thinking indicator");
        Assert(branches.Members.Single(member => member.Name == "小岚").StateText == "处理中 · 原生进展未确认",
            "the shown session did not report that its member was processing unconfirmed");
        hub.Foreground.Add(hub.B2);
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.SessionStateText == "处理中 · 原生进展未确认 · 1 位好友" && branches.SessionTone == "run", "the shown branch's header does not say unconfirmed processing");
        hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 2, "2"), turn with { NativeProgressAt = DateTimeOffset.UtcNow.AddSeconds(-1) });
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.Members.Single(member => member.Name == "小岚").StateText == "工作中"
            && branches.SessionStateText == "工作中 · 1 位好友",
            "E5 native_progress_at did not upgrade branch state to 工作中");
        var controls = group.TurnControls!;
        Assert(controls.CanStop, "the live non-base turn has no stop control");
        controls.StopCommand.Execute(null);
        WaitFor(() => hub.TurnStops.Count == 1 && !controls.IsBusy, "scoped stop request");
        var stopped = hub.TurnStops.Single();
        Assert(stopped.BranchId == hub.B2 && stopped.ExpectedGeneration == 1 && stopped.ExpectedExecutionId == turn.ExecutionId,
            "stop request targeted the route's base generation or a different turn");

        hub.ReportBranch(hub.B2, ReceiverActivities.WaitingUser, BranchRuntime(200, 2, "2"), turn);
        hub.EmitReceiverUpdate();
        WaitFor(() => !group.Thinking.IsVisible && controls.CompactStateText == "等你决定", "waiting approval from a branch-only report");
        WaitFor(() => branches.SessionStateText == "等你决定 · 1 位好友", "header 等你决定 from the branch report");
        Assert(branches.Members.Single(member => member.Name == "小岚").DetailText?.Contains("一张卡片", StringComparison.Ordinal) == true,
            "branch member did not identify that one card is waiting");

        var late = hub.HoldNextSessions();
        var refresh = branches.RefreshSessionsAsync();
        View(hub.B3);
        Assert(group.Overview is { InputTokensText: "--", CostDisplayText: "--" } && group.Overview.ContextSessions.Count == 0
            && !controls.IsCompactVisible, "an unopened branch inherited the previous branch's activity or usage");
        View(hub.B1);
        CheckOverview(100, 0.25, "USD 1");
        late();
        Pump(refresh);
        CheckOverview(100, 0.25, "USD 1");
        Assert(!controls.IsCompactVisible && !group.Thinking.IsVisible, "a late report restored another branch's activity");
        View(hub.B2);
        CheckOverview(200, 0.5, "USD 2");
        Assert(controls.CompactStateText == "等你决定", "returning to the waiting branch lost its live state");
        hub.ReportBranch(hub.B2, ReceiverActivities.Idle, null);
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.SessionStateText == "空闲 · 1 位好友已开启", "an idle reported session is not stated as 空闲");
        Assert(group.Overview is { InputTokensText: "--", CostDisplayText: "--" } && group.Overview.ContextSessions.Count == 0,
            "a newer branch report without metrics reused the prior runtime");
        // The real case (2026-11-06): message outcome "replied" but the native turn ended cancelled — say it was interrupted.
        var ended = DateTimeOffset.UtcNow;
        hub.ReportBranch(hub.B2, ReceiverActivities.Idle, BranchRuntime(200, 2, "2") with
        {
            Turn = new ReceiverTurn { StartedAt = ended.AddMinutes(-1), EndedAt = ended, DurationMs = 60_000, Outcome = ReceiverTurnOutcomes.Cancelled }
        }, lastOutcome: new ReceiverOutcome { EventId = Guid.NewGuid(), Outcome = ReceiverOutcomes.Replied, At = ended });
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.SessionStateText == "空闲 · 上一轮被中断"
            && branches.Members.Single(member => member.Name == "小岚").StateText == "空闲 · 上一轮被中断",
            "an interrupted native turn still reads as a plain 空闲");

        hub.ReportBranch(hub.B2, ReceiverActivities.Blocked, null,
            error: new ReceiverError { Code = BranchSessionView.ModelUnavailableErrorCode, At = ended }, queued: 1);
        hub.EmitModelUpdate(hub.B2);
        WaitFor(() => branches.SessionStateText == "模型不可用 · 1 位好友 · 请重新选择", "model receipt refreshes branch status");
        var friend = branches.Members.Single(member => member.Name == "小岚");
        Assert(friend.StateText == "模型不可用 · 请重新选择" && friend.Tone == "fail"
            && friend.DetailText?.Contains("排队中的消息会自动继续处理", StringComparison.Ordinal) == true
            && branches.ViewedSession is { Queued: 0 }, "a model block did not explain why queued messages are held");

        hub.OpenRow("阿澈", hub.B2, BranchNativeHistories.Resumed, null);
        hub.ReportBranch(hub.B2, ReceiverActivities.Responding, null, turn, name: "阿澈");
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.SessionStateText == "处理中 · 原生进展未确认 · 1 位好友 · 模型不可用 · 1 位好友 · 请重新选择",
            "a model block hid another friend's active turn");
        hub.ReportBranch(hub.B2, ReceiverActivities.WaitingUser, null, turn, name: "阿澈");
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.SessionStateText == "等你决定 · 1 位好友 · 模型不可用 · 1 位好友 · 请重新选择",
            "a model block hid another friend's pending decision");
        hub.CloseRow("阿澈", hub.B2, "idle");
        hub.ReportBranch(hub.B2, ReceiverActivities.Queued, null, queued: 1);
        hub.EmitModelUpdate(hub.B2, requested: true);
        WaitFor(() => branches.SessionStateText == "排队中 · 1 位好友", "updated model clears the blocked status for queued work");

        hub.ReportBranch(hub.B2, ReceiverActivities.Blocked, null,
            error: new ReceiverError { Code = ReceiverErrorCodes.AuthRequired, At = ended }, queued: 1);
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.SessionStateText == "接入受阻 · 1 位好友" && friend.StateText == "接入受阻" && friend.Tone == "fail"
            && friend.DetailText?.Contains("Harness 需要登录", StringComparison.Ordinal) == true,
            "a blocked session appeared as queued/idle or did not explain its own reported error");
        hub.Foreground.Remove(hub.B2);
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.SessionStateText == "后台接入受阻 · 1 位好友", "a background blocked session appeared as idle");

        // An unchanged heartbeat may advance the route timestamp without a receiver event.
        hub.AdvanceReportTime();
        Pump(connection.RefreshAsync());
        WaitFor(() => friend.DetailText?.Contains("Harness 需要登录", StringComparison.Ordinal) == true,
            "refetch branch reports after a fresher member snapshot");

        // 2026-11-07 user: “这里会时不时刷新，表现形式为消失再重新出现，会出现闪屏和抖动”: a member snapshot newer than the
        // session list (a route heartbeat between the two reads) keeps the session's last report instead of blanking it.
        hub.AdvanceRouteReportTime();
        Pump(connection.RefreshAsync());
        Assert(friend.DetailText?.Contains("Harness 需要登录", StringComparison.Ordinal) == true
            && branches.ActivityMembers.Single(member => member.Name == "小岚").Receiver?.Error?.Code == ReceiverErrorCodes.AuthRequired,
            "a route heartbeat newer than the session list blanked the session's state (the 全景 card flashes)");

        hub.ReportBranch(hub.B2, ReceiverActivities.Queued, null, queued: 1);
        Pump(branches.RefreshSessionsAsync());
        Assert(branches.ViewedSession is { Queued: 1 }, "fixture did not show the live queued branch");
        hub.ExpireBranchReport("小岚", hub.B2);
        Pump(connection.RefreshAsync());
        WaitFor(() => branches.ViewedSession?.Queued != 1, "lease expiry with no event clears stale queued status");
    }

    private static ReceiverRuntime BranchRuntime(long tokens, long context, string price)
    {
        static CounterValue Counter(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.test" };
        return new ReceiverRuntime
        {
            ObservedAt = DateTimeOffset.UtcNow,
            SessionUsage = new ReceiverRuntimeUsage
            {
                Coverage = "self", InputTokens = Counter(tokens), OutputTokens = Counter(1),
                CachedInputTokens = Counter(0), ReasoningOutputTokens = Counter(0)
            },
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = Counter(context), WindowTokens = new() { Value = 4, Quality = MetricQuality.Reported }, Basis = ContextBasis.ExactWindow
            },
            CostEstimates = new() { Session = new() { Amounts = [new() { Currency = "USD", Amount = price }],
                Quality = "estimated", Completeness = "complete", Source = "receiver.configured_prices" } }
        };
    }

    private static void CheckWorkFilter()
    {
        var member = new MemberViewModel("合成工作", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        var group = new GroupViewModel("合成工作群", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel()) { ProjectId = Guid.NewGuid() };
        Guid active = Guid.NewGuid(), old = Guid.NewGuid();
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (method.Name != nameof(IAdminService.GetReceiverWorkAsync)) throw new NotSupportedException(method.Name);
            return Task.FromResult(new ReceiverWorkListView { ProjectId = group.ProjectId!.Value, Items = [WorkRow(member, old, "s-old", "old-branch.cs", false), WorkRow(member, active, "s-new", "new-branch.cs", true)] });
        });
        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never, SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var poller = new ReceiverWorkPoller(gateway, group.ProjectId!.Value, group, Dispatcher.CurrentDispatcher) { ShownBranch = () => active };
        try
        {
            var viewer = new object();
            group.Work.SetWatched(viewer, true);
            poller.SetPaused(false);
            WaitFor(() => group.Work.HasFiles, "work rows");
            Assert(group.Work.Files.Count == 1 && group.Work.Files[0].Path == "new-branch.cs", "rows of another branch reached the work panel");
            poller.Restart();
            Assert(!group.Work.HasData, "switching branches kept the old branch's rows");
            WaitFor(() => group.Work.HasFiles, "work after restart");
        }
        finally { poller.Dispose(); }
    }

    private static ReceiverWorkView WorkRow(MemberViewModel member, Guid branch, string session, string path, bool current) => new()
    {
        AgentId = member.AgentId!.Value, AgentName = member.Name, MembershipId = member.MembershipId!.Value, SessionKey = session, Revision = 1,
        ReceivedAt = DateTimeOffset.UtcNow, Current = current, BranchId = branch,
        Snapshot = new() { UpdatedAt = DateTimeOffset.UtcNow, Files = [new ReceiverWorkFile { Path = path, Change = "modified", AddedLines = 1, RemovedLines = 0, UpdatedAt = DateTimeOffset.UtcNow }],
            FilesTruncated = false, Plan = [], Steps = [] }
    };

    // ---- Direct chat model pill --------------------------------------------------------------------------

    internal static void CheckModelPicker(string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var friend = new MemberViewModel("合成私聊好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        var membership = friend.MembershipId!.Value;
        var connector = Guid.NewGuid();
        var catalog = new ReceiverModelCatalog
        {
            Version = "cat-1",
            Models = [new ReceiverModelOption { ModelId = "synthetic-pro", ReasoningEfforts = ["low", "medium", "high"] },
                new ReceiverModelOption { ModelId = "synthetic-mini", ReasoningEfforts = [] }]
        };
        var state = new RouteModelSettingsView
        {
            ProjectId = projectId, MembershipId = membership, AgentId = friend.AgentId!.Value, ConnectorId = connector, Supported = false, Online = true,
            Catalog = catalog, RouteRevision = 0, ConnectorDesired = new ReceiverModelSelection { Revision = 3, ModelId = "synthetic-pro", ReasoningEffort = "medium" },
            Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Connector, ModelId = "synthetic-pro", ReasoningEffort = "medium" }
        };
        var requests = new List<RequestRouteModelOverrideCommand>();
        TaskCompletionSource<RouteModelSettingsView>? hold = null;
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetRouteModelSettingsAsync) => hold is { } pending ? pending.Task : Task.FromResult(state with { MembershipId = (Guid)args![1]! }),
            nameof(IAdminService.RequestRouteModelOverrideAsync) => Request((RequestRouteModelOverrideCommand)args![1]!),
            _ => throw new NotSupportedException(method.Name)
        });
        Task<CommandResult<RouteModelSettingsView>> Request(RequestRouteModelOverrideCommand command)
        {
            requests.Add(command);
            var revision = state.RouteRevision + 1;
            state = command.ModelId is null
                ? state with { RouteRevision = revision, Override = null, Receipt = null, Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Connector, ModelId = "synthetic-pro", ReasoningEffort = "medium" } }
                : state with
                {
                    RouteRevision = revision, Receipt = null,
                    Override = new RouteModelOverrideView { ProjectId = projectId, MembershipId = membership, Revision = revision, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort },
                    Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Override, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort }
                };
            return Task.FromResult(new CommandResult<RouteModelSettingsView> { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = state });
        }
        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never, SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var picker = new RouteModelPickerViewModel(gateway, projectId);
        var group = new GroupViewModel("合成私聊好友", "私聊", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel())
        { IsDirect = true, DirectAgentId = friend.AgentId, ProjectId = projectId };
        group.SetModelPicker(picker);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        // Exercise the full-name pill first; compact mode now follows the 50% composer width.
        var window = new Window { Content = chat, Width = 1040, Height = 560, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic model pill" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            // Header status cleanup: DirectStatusLine / BranchSessionText / BranchHeaderLine and the
            // branch unread badge are removed; DirectHeaderMenu remains wired on the heading.
            Assert(chat.FindName("DirectStatusLine") is null && chat.FindName("DirectStatusText") is null
                && chat.FindName("DirectStatusDot") is null && chat.FindName("BranchSessionText") is null
                && chat.FindName("BranchHeaderLine") is null
                && chat.FindName("BranchUnreadBadge") is null
                && chat.FindName("DirectHeaderMenu") is ContextMenu,
                "direct header kept removed status controls or lost DirectHeaderMenu");
            Drain();
            Assert(chat.FindName("ModelPicker") is null, "legacy ModelPicker control is still in ChatView");
            var modelButton = (Button)chat.FindName("ModelButton");
            Assert(!modelButton.IsVisible, "model button showed before the route was known");
            picker.SetRoute(membership);
            WaitFor(() => picker.Settings is not null, "route settings");
            Drain();
            Assert(modelButton.IsVisible && ((Panel)chat.FindName("ComposerLeftSlot")).Children.Contains(modelButton),
                "model button is not in the composer's bottom-left slot");
            Assert(!picker.CanPick && picker.DisabledReason!.Contains("不支持", StringComparison.Ordinal) && picker.SourceText == "跟随好友设置", "unsupported receiver was not explained");
            var popupModel = chat.OpenModelPickerPopup() ?? throw new InvalidOperationException("model popup did not open");
            Drain();
            Assert(popupModel.Members.Count == 1 && ReferenceEquals(popupModel.SelectedMember?.Member, friend)
                && !popupModel.CanPickEffort && popupModel.ActiveDisabledReason!.Contains("不支持", StringComparison.Ordinal)
                && popupModel.ProviderGroups.SelectMany(g => g.Models).All(m => !m.IsEnabled),
                "direct chat popup did not auto-select friend or still allowed selecting models when unsupported");
            var menu = RouteModelPicker.BuildMenu(picker);
            Assert(menu.Items.OfType<MenuItem>().Where(item => item.IsEnabled && item.Header is string text && text.StartsWith("synthetic", StringComparison.Ordinal)).Count() == 0,
                "unsupported receiver still offered models");

            state = state with { Supported = true };
            Pump(picker.RefreshAsync());
            Drain();
            Assert(picker.CanPick && picker.PillText == "synthetic-pro · medium" && picker.StateText == "同步中…" && picker.Tone == "pending", "inherited state without receipt was not pending");
            Assert(popupModel.EffortSteps.Select(s => s.DisplayName).SequenceEqual(["low", "medium", "high"])
                && popupModel.EffortSteps.Single(s => s.IsCurrent).Value == "medium"
                && popupModel.Members.Single().Subtitle == "synthetic-pro · medium",
                "popup did not reflect actual catalog efforts and friend subtitle");
            popupModel.SearchQuery = "mini";
            Drain();
            Assert(popupModel.ProviderGroups.SelectMany(g => g.Models).Select(m => m.ModelId).SequenceEqual(["synthetic-mini"]),
                "popup search did not filter to matching model");
            popupModel.ClearSearchCommand.Execute(null);
            Drain();
            menu = RouteModelPicker.BuildMenu(picker);
            var pro = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "synthetic-pro"));
            Assert(pro.Items.Count == 3 && menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "synthetic-mini")).Items.Count == 0, "efforts not grouped under models");
            Assert(menu.Items.OfType<MenuItem>().Single(item => item.Header is string text && text.StartsWith("跟随好友设置", StringComparison.Ordinal)).IsChecked, "follow-friend not marked while inheriting");
            var inUse = pro.Items.OfType<MenuItem>().Where(item => item.IsChecked).ToArray();
            Assert(pro.IsChecked && pro.HeaderTemplate is not null && pro.FontWeight != FontWeights.SemiBold && inUse.Length == 1 && (string)inUse[0].Header == "思考级别：medium"
                && inUse[0].FontWeight == FontWeights.SemiBold
                && pro.Items.OfType<MenuItem>().Where(item => !item.IsChecked).All(item => item.FontWeight != FontWeights.SemiBold)
                && !menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "synthetic-mini")).IsChecked,
                "the menu did not highlight the inherited model and effort in use");

            Pump(picker.SelectAsync("synthetic-pro", "high"));
            Assert(requests.Single() is { ModelId: "synthetic-pro", ReasoningEffort: "high", ExpectedRouteRevision: 0, ExpectedCatalogVersion: "cat-1" } request && request.ExpectedConnectorId == connector
                && request.MembershipId == membership, "override request lost its CAS tokens");
            Assert(picker.PillText == "synthetic-pro · high" && picker.SourceText == "仅此会话" && picker.StateText == "切换中…" && picker.Tone == "pending",
                "a saved override claimed to be applied");
            Drain();
            Save(window, screenshots, "model-pill-pending.png");
            var effortMenu = RouteModelPicker.BuildEffortMenu(picker);
            var efforts = effortMenu.Items.OfType<MenuItem>().Where(item => item.IsEnabled).ToArray();
            Assert(efforts.Select(item => (string)item.Header).SequenceEqual(["low", "medium", "high"]) && (string)efforts.Single(item => item.IsChecked).Header == "high",
                "effort menu does not list the model's efforts with the current one checked");
            Pump(picker.SelectEffortAsync("low"));
            Assert(requests.Last() is { ModelId: "synthetic-pro", ReasoningEffort: "low", ExpectedRouteRevision: 1 } && requests.Count == 2 && picker.EffortText == "low",
                "effort switch changed the model or did not send");
            Pump(picker.SelectEffortAsync("low"));
            Assert(requests.Count == 2, "choosing the current effort sent another request");
            state = state with { Receipt = Receipt(state, "deferred") };
            Pump(picker.RefreshAsync());
            Assert(popupModel.ProviderGroups.SelectMany(group => group.Models).All(model => !model.IsApplied),
                "a deferred model was labeled as applied");
            Assert(picker.StateText == "已安排切换，好友完全空闲后生效" && popupModel.ActiveStateText == "已安排切换，好友完全空闲后生效", "deferred receipt wrong");
            state = state with { Receipt = Receipt(state, "applied") };
            Pump(picker.RefreshAsync());
            Assert(picker.StateText == "已生效" && picker.Tone == "ok" && popupModel.ActiveTone == "ok", "applied receipt wrong");
            Drain();
            Save(window, screenshots, "model-pill-applied.png");
            var popupContent = chat.ModelPickerView ?? throw new InvalidOperationException("model picker window was closed");
            Assert(popupModel.ProviderGroups.SelectMany(group => group.Models).Count(model => model.IsApplied) == 1,
                "confirmed receiver model was not labeled as applied");
            SaveElement(popupContent, screenshots, "model-popup-applied.png");
            state = state with { Receipt = Receipt(state, "failed") with { ErrorCode = "catalog_changed" } };
            Pump(picker.RefreshAsync());
            Assert(picker.StateText == "应用失败：可选模型已更新，请重新选择" && popupModel.ActiveTone == "fail", "failed receipt wrong");

            // Draft pre-selection: staging a model/effort must not send; Apply commits a single request.
            state = state with { Online = true, Receipt = Receipt(state, "applied") };
            Pump(picker.RefreshAsync());
            var before = requests.Count;
            picker.SetDraftModel(null, "synthetic-mini", null);
            Assert(requests.Count == before && picker.HasDraft && picker.CanApply && picker.DraftModelId == "synthetic-mini"
                && popupModel.HasDraft && popupModel.CanApply && popupModel.SelectedMember?.Subtitle == "synthetic-mini",
                "staging a model sent a request or failed to mark the draft");
            picker.SetDraftEffort("low");
            Assert(picker.DraftEffort is null && !popupModel.CanPickEffort,
                "draft model with no effort choices inherited the previous model's effort");
            picker.ResetDraft();
            Assert(!picker.HasDraft && !popupModel.HasDraft && !popupModel.CanApply, "reset draft did not clear the staged selection");
            picker.SetDraftModel(null, "synthetic-pro", "high");
            chat.CloseModelPickerPopup(restoreFocus: false);
            WaitFor(() => requests.Count == before + 1 && !picker.IsSubmitting, "save the draft on close");
            Assert(requests.Last() is { ModelId: "synthetic-pro", ReasoningEffort: "high" }, "Apply did not commit the staged model and effort");
            Assert(!picker.HasDraft && !chat.IsModelPickerOpen, "model picker remained open or the draft was not saved");
            Drain();

            // Offline: no picking (and thus no draft/apply); clearing still available at the picker level (avatar menu).
            state = state with { Online = false };
            Pump(picker.RefreshAsync());
            Assert(!picker.CanPick && picker.CanClear && picker.DisabledReason!.Contains("离线", StringComparison.Ordinal) && picker.StateText.StartsWith("接入端离线", StringComparison.Ordinal),
                "offline state wrong");
            popupModel = chat.OpenModelPickerPopup() ?? throw new InvalidOperationException("model picker did not reopen");
            popupContent = chat.ModelPickerView ?? throw new InvalidOperationException("model picker content missing");
            Drain();
            Assert(!popupModel.CanApply && !popupModel.HasDraft,
                "offline popup should not offer Apply or a draft");
            picker.SetDraftModel(null, "synthetic-mini", null);
            Assert(!picker.HasDraft && requests.Count == before + 1, "offline picker accepted an edit");
            Drain();

            foreach (var (palette, name) in new[] { ("Dark", "model-popup-dark.png"), ("HighContrast", "model-popup-hc.png") })
            {
                var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
                Assert(Equals(popupContent.Paper.Background, Application.Current.FindResource("Brush.Surface.Card")),
                    "popup card did not resolve theme background resource");
                SaveElement(popupContent, screenshots, name);
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Drain();
            }

            // Provider-grouped + long model + narrow window fit + keyboard Esc close.
            var plain = state with { Online = true };
            state = plain with
            {
                Catalog = new ReceiverModelCatalog
                {
                    Version = "cat-providers",
                    Models =
                    [
                        new ReceiverModelOption { Provider = "deepseek", ModelId = "deepseek-v4", ReasoningEfforts = ["low", "high"] },
                        new ReceiverModelOption { Provider = "opencode-go-very-long-provider", ModelId = "deepseek-v4", ReasoningEfforts = ["minimal", "low", "medium", "high", "xhigh"] }
                    ]
                },
                Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Override, Provider = "opencode-go-very-long-provider", ModelId = "deepseek-v4", ReasoningEffort = "xhigh" }
            };
            state = state with { Receipt = Receipt(state, "applied") };
            Pump(picker.RefreshAsync());
            Drain();
            Assert(popupModel.ProviderGroups.Select(g => g.Header).SequenceEqual(["deepseek", "opencode-go-very-long-provider"])
                && popupModel.ProviderGroups.Sum(g => g.Models.Count(m => m.IsApplied)) == 1
                && popupModel.EffortSteps.Select(s => s.DisplayName).SequenceEqual(["minimal", "low", "medium", "high", "xhigh"]),
                "provider grouping or duplicate model distinction or actual 5-step effort bar failed");
            window.Width = 480;
            Drain();
            var send = (Button)chat.FindName("SendButton");
            Assert(send.IsVisible && send.TranslatePoint(new Point(), window).X + send.ActualWidth <= window.ActualWidth
                && modelButton.IsVisible && modelButton.TranslatePoint(new Point(), window).X + modelButton.ActualWidth <= send.TranslatePoint(new Point(), window).X
                && chat.IsModelPickerOpen,
                "narrow composer clipped controls or closed the model picker popup");
            Save(window, screenshots, "model-pill-narrow.png");

            // Keyboard Esc closes popup and restores focus to ModelButton; re-clicking opens fresh state cleanly.
            popupContent.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(popupContent) ?? PresentationSource.FromVisual(window)!, 0, Key.Escape)
                { RoutedEvent = UIElement.PreviewKeyDownEvent });
            Drain();
            Assert(chat.ModelPickerPopupModel is null, "Esc did not close the model popup");

            // A late answer for the previous route never lands on the new one.
            state = plain;
            hold = new TaskCompletionSource<RouteModelSettingsView>();
            var late = picker.RefreshAsync();
            picker.SetRoute(Guid.NewGuid());
            hold.SetResult(state with { Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Override, ModelId = "late-model", ReasoningEffort = "low" } });
            Pump(late);
            Assert(picker.PillText != "late-model · low", "a late result for another route was applied");
            hold = null;
        }
        finally
        {
            window.Close();
            picker.Dispose();
        }
        CheckGroupModelPickerPopup(screenshots);
    }

    private static void CheckGroupModelPickerPopup(string? screenshots)
    {
        using var hub = new BranchHub();
        hub.Foreground.Add(hub.B1);
        var group = new GroupViewModel("合成模型群", "群模型设置测试", [Colors.CadetBlue, Colors.SteelBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        WaitFor(() => branches.IsListLoaded, "group branches for model popup");

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 960, Height = 640, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic group model popup" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            var modelButton = (Button)chat.FindName("ModelButton");
            Assert(modelButton.IsVisible && group.HasModelPicker, "group chat did not expose bottom-left model button");
            var popup = chat.OpenModelPickerPopup() ?? throw new InvalidOperationException("group model popup failed to open");
            WaitFor(() => popup.Members.Count == 5 && popup.SelectedMember?.Picker.Settings is not null, "group friend pickers");
            Drain();
            Assert(popup.Members[0].Subtitle == "接收端默认" || popup.Members[0].Subtitle.Length > 0, "group friend subtitle missing");

            // Switching branch re-scopes member pickers cleanly to the viewed branch.
            var targetFriend = popup.Members[1];
            Assert(ReferenceEquals(chat.OpenModelPickerPopup(targetFriend.Member), popup)
                && ReferenceEquals(popup.SelectedMember, targetFriend), "member action did not select the friend in the existing window");
            Drain();
            Assert(popup.ActivePicker!.BranchId == hub.B1, "group member picker did not bind active branch B1");

            branches.RequestSwitchCommand.Execute(Row(branches, hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && popup.ActivePicker?.BranchId == hub.B2, "popup branch switch B2");
            Drain();
            Assert(popup.BranchTitleText == "旧需求讨论", "popup header did not update to new viewed branch title");
            Save(window, screenshots, "group-model-popup.png");

            // Keyboard navigation inside effort bar (Left / Right).
            var popupContent = chat.ModelPickerView ?? throw new InvalidOperationException("group model picker window was closed");
            var catalog = new ReceiverModelCatalog
            {
                Version = "group-cat",
                Models = [new ReceiverModelOption { Provider = "deepseek", ModelId = "deepseek-v4", ReasoningEfforts = ["low", "medium", "high"] }]
            };
            hub.SetRouteModelCatalog(targetFriend.Member.MembershipId!.Value, catalog, "low");
            Pump(popup.ActivePicker!.RefreshAsync());
            Drain();
            Assert(popup.HasEfforts && popup.EffortSteps.Select(s => s.DisplayName).SequenceEqual(["low", "medium", "high"])
                && popup.EffortText == "low", "group member catalog/effort did not populate");

            var steps = popup.EffortSteps.ToArray();
            var effortHost = Descendants<ModelEffortTrack>(popupContent).Single(track => ReferenceEquals(track.DataContext, targetFriend));
            var source = PresentationSource.FromVisual(effortHost) ?? PresentationSource.FromVisual(window)!;
            effortHost.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Right) { RoutedEvent = UIElement.PreviewKeyDownEvent });
            WaitFor(() => popup.EffortText == "medium" && popup.HasDraft, "keyboard Right effort draft");
            Assert(hub.RouteModelRequests.Count == 0 && steps.SequenceEqual(popup.EffortSteps)
                && popup.EffortSteps.Single(step => step.IsCurrent).Value == "medium",
                "effort change submitted early, rebuilt focusable steps or kept multiple levels highlighted");
            var appliedPicker = popup.ActivePicker!;
            Assert(popupContent.FindName("ApplyButton") is null, "manual action remained in the model popup");
            chat.CloseModelPickerPopup(restoreFocus: false);
            WaitFor(() => !chat.IsModelPickerOpen && appliedPicker.EffortText == "medium" && hub.RouteModelRequests.Count == 1
                && !popup.IsApplyingAll, "closing did not save the group effort draft");
            WaitFor(() => !appliedPicker.IsSubmitting && appliedPicker.StateText == "已保存，将在会话启动时使用",
                "an unopened branch shows saved even when the older server omits session_active");
            Assert(!appliedPicker.IsSwitchingModel && !appliedPicker.IsPending && appliedPicker.Settings is { SessionActive: null, Receipt: null }
                && hub.SessionRequests.Count == 0 && !appliedPicker.HasDraft,
                "saving on an unopened branch showed progress, started a session or retained a draft");
            hub.OpenRow(targetFriend.Name, hub.B2, BranchNativeHistories.New, deadline: null);
            hub.EmitReceiverUpdate();
            WaitFor(() => appliedPicker.IsSwitchingModel, "an activated legacy route waits for its model receipt");
            hub.ConfirmRouteModel(targetFriend.Member.MembershipId!.Value);
            WaitFor(() => appliedPicker.StateText == "已生效", "receipt event refreshed a closed picker before its polling tick", 1500);
            popup = chat.OpenModelPickerPopup(targetFriend.Member) ?? throw new InvalidOperationException("group model picker did not reopen");

            // Connector change evicts old picker from ProjectConnection cleanly and refreshes open popup.
            var oldPicker = popup.SelectedMember!.Picker;
            oldPicker.SetDraftEffort("high");
            Assert(oldPicker.HasDraft, "connector replacement fixture did not stage a local draft");
            hub.ReplaceConnector(targetFriend.Name);
            Pump(connection.RefreshAsync());
            WaitFor(() => popup.SelectedMember is { } current && current.Member.Name == targetFriend.Name && !ReferenceEquals(current.Picker, oldPicker),
                "connector replacement refreshed open popup picker");
            var replacement = popup.SelectedMember!;
            Assert(replacement is { HasDraft: false, EditBadgeText: "需重选" }
                && replacement.EditHint.Contains("high", StringComparison.Ordinal) && hub.RouteModelRequests.Count == 1,
                $"receiver replacement silently retargeted a draft or lost the old target reminder (dirty={replacement.HasDraft}, badge='{replacement.EditBadgeText}', hint='{replacement.EditHint}', writes={hub.RouteModelRequests.Count})");

            // Removing a friend from the group cleans up stale member entries from the open popup cleanly.
            var removedName = targetFriend.Name;
            hub.RemoveMember(removedName);
            Pump(connection.RefreshAsync());
            WaitFor(() => popup.Members.All(m => m.Name != removedName), "removed friend evicted from open popup");
            Assert(popup.SelectedMember is not null && !oldPicker.IsMenuOpen, "stale removed picker stayed active");

            chat.CloseModelPickerPopup(restoreFocus: false);
            Drain();
            Assert(chat.ModelPickerPopupModel is null && popup.Members.Count == 0, "CloseModelPickerPopup did not dispose popup model cleanly");
        }
        finally { window.Close(); }
    }

    private static RouteModelReceipt Receipt(RouteModelSettingsView view, string state) => new()
    {
        ProjectId = view.ProjectId, MembershipId = view.MembershipId, RouteRevision = view.RouteRevision, State = state,
        ModelId = view.Effective.ModelId, ReasoningEffort = view.Effective.ReasoningEffort
    };

    /// <summary>2026-11-06 user rule: confirmations are popup windows. The real window: cancel default, error stays, success closes.</summary>
    private static void CheckConfirmWindow(string? screenshots)
    {
        var original = HarnessHub.Client.Views.Shell.ConfirmWindow.Present;
        try
        {
            var submits = 0;
            string? failWith = "固定的失败原因";
            HarnessHub.Client.Views.Shell.ConfirmWindow? shown = null;
            HarnessHub.Client.Views.Shell.ConfirmWindow.Present = window =>
            {
                shown = window;
                window.ShowActivated = false;
                window.Show();
                Drain();
                var cancel = (Button)window.FindName("CancelButton");
                var confirm = (Button)window.FindName("ConfirmButton");
                Assert(cancel.IsCancel && cancel.IsKeyboardFocused | !window.IsActive && AutomationProperties.GetName(confirm) == "删除 2 个"
                    && ((TextBlock)window.FindName("MessageText")).Text.Contains("固定会话甲", StringComparison.Ordinal), "confirm window lacks its texts / cancel default");
                Save(window, screenshots, "confirm-window.png");
                window.Model.SubmitCommand.Execute(null);
                WaitFor(() => !window.Model.IsBusy, "first submit");
                Assert(window.IsVisible && ((TextBlock)window.FindName("ErrorText")).IsVisible && window.Model.Error == "固定的失败原因",
                    "a failed submit closed the window or hid the reason");
                failWith = null;
                window.Model.SubmitCommand.Execute(null);
                WaitFor(() => !window.IsVisible, "confirm window closes after success");
                return null;
            };
            var request = new ConfirmRequest("删除 2 个会话", "「固定会话甲」、「固定会话乙」，共 3 条聊天记录会被删除。", "删除 2 个",
                async () => { submits++; await Task.Yield(); return failWith; });
            var result = HarnessHub.Client.Views.Shell.ConfirmWindow.AskAsync(null, request);
            Assert(result.IsCompleted && result.Result && submits == 2 && shown is not null, "confirmed window did not report success");

            HarnessHub.Client.Views.Shell.ConfirmWindow.Present = window =>
            {
                window.ShowActivated = false;
                window.Show();
                Drain();
                ((Button)window.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitFor(() => !window.IsVisible, "cancel closes the confirm window");
                return null;
            };
            var cancelled = HarnessHub.Client.Views.Shell.ConfirmWindow.AskAsync(null, request with { Submit = () => { submits++; return Task.FromResult<string?>(null); } });
            Assert(!cancelled.Result && submits == 2, "cancel ran the submit or reported success");
        }
        finally { HarnessHub.Client.Views.Shell.ConfirmWindow.Present = original; }
        Console.WriteLine("PASS: popup confirm window (texts, cancel default, error stays, success closes, cancel does not submit)");
    }

    // ---- Fake Hub -------------------------------------------------------------------------------------------

    internal sealed partial class BranchHub : IDisposable
    {
        public readonly Guid ProjectId = Guid.NewGuid();
        public readonly List<ReceiverWorkView> WorkItems = [];
        public readonly Guid B1 = Guid.NewGuid(), B2 = Guid.NewGuid(), B3 = Guid.NewGuid(), B4 = Guid.NewGuid(), B5 = Guid.NewGuid();
        public Guid Created;
        private int nextBranchOrdinal = 6;
        public Guid Active;
        /// <summary>Branches a desktop window reports as shown (branch-sessions §6.1); the session list derives foreground from it.</summary>
        public readonly HashSet<Guid> Foreground = [];
        /// <summary>Memberships whose receiver does not declare branch_sessions (BS-9).</summary>
        public readonly HashSet<Guid> Unsupported = [];
        public readonly List<IReadOnlyList<Guid>> ForegroundCalls = [];
        public bool RejectNextSend;
        public Exception? NextSendFailure;
        public readonly List<string?> SendKeys = [];
        private readonly Dictionary<(Guid Membership, Guid Branch), BranchSessionView> rows = [];
        private TaskCompletionSource<BranchSessionListView>? heldSessions;
        private (TaskCompletionSource<ProjectSnapshotView> Result, TaskCompletionSource Entered)? heldSnapshot;
        private (TaskCompletionSource<BranchSessionListView> Result, TaskCompletionSource Entered)? heldSessionsWithSignal;
        private TaskCompletionSource<ConversationBranchesView>? heldBranchList;
        public readonly List<RequestReceiverTurnStopCommand> TurnStops = [];
        public (Guid Branch, TaskCompletionSource<PageResult<MessageView>> Page)? HoldBranchPage;
        public TaskCompletionSource? BranchPageEntered;
        public List<Guid> BranchPageCalls = [];
        public int TotalQueryCalls;
        public long Revision = 1;
        public readonly Dictionary<Guid, List<MessageView>> Messages = [];
        public readonly List<ConversationBranchView> Branches = [];
        public readonly List<SwitchConversationBranchCommand> SwitchCalls = [];
        public readonly List<CreateConversationBranchCommand> CreateCalls = [];
        public readonly List<DeleteConversationBranchCommand> DeleteCalls = [];
        public HarnessHubBusinessException? DeleteFailure;
        public Guid? FailDeleteOf;
        public readonly List<RenameConversationBranchCommand> RenameCalls = [];
        public readonly List<(Guid Branch, UpdateConversationBranchSettingsCommand Command)> SettingsCalls = [];
        public TaskCompletionSource<bool>? HoldSettings;
        public HarnessHubBusinessException? RenameFailure;
        public readonly List<RequestReceiverSessionCommand> SessionRequests = [];
        /// <summary>Every live permission request the client sent (accepted or CAS-rejected), in order.</summary>
        public readonly List<RequestReceiverPermissionModeCommand> PermissionRequests = [];
        public int PermissionSessionReads;
        public bool FailNextPermissionSessionRead;
        public HarnessHubBusinessException? SessionFailure;
        public readonly List<SendMessageCommand> Sends = [];
        public readonly List<RequestRouteModelOverrideCommand> RouteModelRequests = [];
        private readonly Dictionary<Guid, RouteModelSettingsView> routeModelStates = [];
        public Guid? LeakOldBranchOnce;
        public readonly ServiceGateway Gateway;
        public readonly IQueryService Queries;
        public readonly ICommandService Commands;
        public readonly IAdminService Admin;
        public readonly IEventStreamService Events;
        private readonly List<MemberView> members = [];
        private readonly System.Threading.Channels.Channel<ProjectEventView> events = System.Threading.Channels.Channel.CreateUnbounded<ProjectEventView>();
        private long seq;
        private readonly DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(-3);

        /// <param name="primaryLatest">The primary branch has the latest activity, so a fresh view opens on it (the checks below
        /// rely on that); false makes 「旧需求讨论」 the most recently active one.</param>
        public BranchHub(bool primaryLatest = true, MetaEntriesView? entries = null)
        {
            Active = B1;
            AddBranch(B1, 1, null, 6, primaryLatest ? 10 : 50);
            AddBranch(B2, 2, "旧需求讨论", 42, 20, 30);
            AddBranch(B3, 3, null, 3, 100);
            AddBranch(B4, 4, null, 4, 150);
            AddBranch(B5, 5, null, 2, 170);
            foreach (var name in new[] { "小岚", "阿澈", "老周", "青禾", "木木" }) members.Add(Member(name, online: name != "青禾"));
            var queries = SearchChecksProxy.Make<IQueryService>((method, args) =>
            {
                Interlocked.Increment(ref TotalQueryCalls);
                return method.Name switch
                {
                    nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                    nameof(IQueryService.GetSnapshotAsync) => ReadSnapshot(),
                    nameof(IQueryService.GetMessagesAsync) => Task.FromResult(Page()),
                    nameof(IQueryService.GetMessageAsync) => Task.FromResult(Messages.Values.SelectMany(items => items).Single(message => message.MessageId == (Guid)args![1]!)),
                    nameof(IQueryService.GetBranchMessagesAsync) => ReadBranchPage((Guid)args![1]!),
                    nameof(IQueryService.GetConversationBranchesAsync) => ReadBranchList(),
                    nameof(IQueryService.SearchMessagesAsync) => Task.FromResult(Search()),
                    nameof(IQueryService.GetUsageAsync) => throw new NotSupportedException("no runs in this fixture"),
                    _ => throw new NotSupportedException(method.Name)
                };
            });
            var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetBranchPermissionSettingsAsync) => ReadPermissionPolicy((Guid)args![1]!),
                nameof(IAdminService.SetBranchPermissionDefaultAsync) => WritePermissionPolicy((SetBranchPermissionDefaultCommand)args![1]!, (CommandOptions)args[2]!),
                nameof(IAdminService.SetBranchMemberPermissionOverrideAsync) => WritePermissionOverride((SetBranchMemberPermissionOverrideCommand)args![1]!, (CommandOptions)args[2]!),
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new HarnessHub.Contracts.Admin.TeamsResult { Teams = [] }),
                nameof(IAdminService.RemoveProjectMemberAsync) => RemoveActivityMember((Guid)args![0]!, (Guid)args[1]!),
                nameof(IAdminService.SetAgentProjectAccessAsync) => SetActivityMemberAccess((Guid)args![0]!, (Guid)args[1]!,
                    (HarnessHub.Contracts.Admin.SetAgentProjectAccessCommand)args[2]!),
                nameof(IAdminService.SwitchConversationBranchAsync) => SwitchAsync((SwitchConversationBranchCommand)args![1]!),
                nameof(IAdminService.CreateConversationBranchAsync) => Run(() => Create((CreateConversationBranchCommand)args![1]!)),
                nameof(IAdminService.DeleteConversationBranchAsync) => Run(() => Delete((Guid)args![1]!, (DeleteConversationBranchCommand)args[2]!)),
                nameof(IAdminService.RenameConversationBranchAsync) => Run(() => Rename((Guid)args![1]!, (RenameConversationBranchCommand)args[2]!)),
                nameof(IAdminService.UpdateConversationBranchSettingsAsync) => SettingsAsync((Guid)args![1]!, (UpdateConversationBranchSettingsCommand)args[2]!),
                nameof(IAdminService.RequestReceiverSessionAsync) => Run(() => Session((RequestReceiverSessionCommand)args![1]!)),
                nameof(IAdminService.RequestReceiverPermissionModeAsync) => WriteNativePermission((RequestReceiverPermissionModeCommand)args![1]!, (CommandOptions)args[2]!),
                nameof(IAdminService.GetReceiverWorkAsync) => Task.FromResult(new ReceiverWorkListView { ProjectId = ProjectId, Items = WorkItems.ToArray() }),
                nameof(IAdminService.GetBranchSessionsAsync) => ReadSessions(),
                nameof(IAdminService.RequestReceiverTurnStopAsync) => Task.FromResult(Stop((RequestReceiverTurnStopCommand)args![1]!)),
                nameof(IAdminService.SetForegroundBranchesAsync) => RecordForeground((IReadOnlyList<Guid>)args![1]!),
                nameof(IAdminService.GetNewBranchModelSettingsAsync) => ReadRouteModelSettings((Guid)args![1]!, null),
                nameof(IAdminService.GetRouteModelSettingsAsync) => ReadRouteModelSettings((Guid)args![1]!, (Guid?)args[2]),
                nameof(IAdminService.RequestRouteModelOverrideAsync) => WriteRouteModelSettings((RequestRouteModelOverrideCommand)args![1]!),
                _ => throw new NotSupportedException(method.Name)
            });
            var commands = SearchChecksProxy.Make<ICommandService>((method, args) => method.Name switch
            {
                nameof(ICommandService.SendMessageAsync) => Run(() => Send((SendMessageCommand)args![1]!, (CommandOptions)args[2]!)),
                _ => throw new NotSupportedException(method.Name)
            });
            var stream = SearchChecksProxy.Make<IEventStreamService>((_, args) => ReadEvents((long)args![1]!, (CancellationToken)args[2]!));
            Queries = queries;
            Commands = commands;
            Admin = admin;
            Events = stream;
            Gateway = new ServiceGateway(queries, commands, admin, stream, entries: entries);
        }

        public void SetRouteModelCatalog(Guid membershipId, ReceiverModelCatalog catalog, string? initialEffort = null)
        {
            lock (members)
            {
                var member = members.Single(item => item.MembershipId == membershipId);
                var model = catalog.Models.FirstOrDefault();
                routeModelStates[membershipId] = new RouteModelSettingsView
                {
                    ProjectId = ProjectId, MembershipId = membershipId, AgentId = member.AgentId,
                    ConnectorId = member.ParticipationConnectorId, Supported = true, Online = true, RouteRevision = 0,
                    Catalog = catalog,
                    Effective = model is null
                        ? new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
                        : new RouteModelEffectiveSelection { Source = RouteModelSources.Connector, Provider = model.Provider, ModelId = model.ModelId, ReasoningEffort = initialEffort }
                };
            }
        }

        public void ReplaceConnector(string name)
        {
            lock (members)
            {
                var index = members.FindIndex(item => item.Name == name);
                var member = members[index];
                members[index] = member with { ParticipationConnectorId = Guid.NewGuid() };
                routeModelStates.Remove(member.MembershipId);
            }
        }

        public void ConfirmRouteModel(Guid membershipId)
        {
            lock (members)
            {
                var state = routeModelStates[membershipId];
                routeModelStates[membershipId] = state with { Receipt = ConversationBranchChecks.Receipt(state, "applied") };
                Emit("receiver.model_override_updated", state.AgentId, JsonSerializer.Serialize(new
                {
                    membership_id = membershipId,
                    branch_id = state.BranchId
                }));
            }
        }

        public void RemoveMember(string name)
        {
            lock (members)
            {
                var index = members.FindIndex(item => item.Name == name);
                if (index >= 0) members.RemoveAt(index);
            }
        }

        private Task<RouteModelSettingsView> ReadRouteModelSettings(Guid membershipId, Guid? branchId)
        {
            lock (members)
            {
                if (routeModelStates.TryGetValue(membershipId, out var stored))
                    return Task.FromResult(stored with { BranchId = branchId });
                var member = members.FirstOrDefault(item => item.MembershipId == membershipId);
                return Task.FromResult(new RouteModelSettingsView
                {
                    ProjectId = ProjectId, MembershipId = membershipId, BranchId = branchId,
                    AgentId = member?.AgentId ?? Guid.Empty, ConnectorId = member?.ParticipationConnectorId,
                    Supported = member?.ParticipationConnectorId is not null, Online = member?.Name != "青禾",
                    RouteRevision = 0,
                    Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
                });
            }
        }

        private Task<CommandResult<RouteModelSettingsView>> WriteRouteModelSettings(RequestRouteModelOverrideCommand command)
        {
            lock (members)
            {
                RouteModelRequests.Add(command);
                var stored = routeModelStates.TryGetValue(command.MembershipId, out var existing)
                    ? existing
                    : new RouteModelSettingsView
                    {
                        ProjectId = ProjectId, MembershipId = command.MembershipId, AgentId = Guid.NewGuid(),
                        Supported = true, Online = true, RouteRevision = 0,
                        Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
                    };
                var next = stored with
                {
                    BranchId = command.BranchId,
                    RouteRevision = stored.RouteRevision + 1,
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = command.ModelId is null ? RouteModelSources.Connector : RouteModelSources.Override,
                        Provider = command.Provider,
                        ModelId = command.ModelId,
                        ReasoningEffort = command.ReasoningEffort
                    }
                };
                routeModelStates[command.MembershipId] = next;
                return Task.FromResult(new CommandResult<RouteModelSettingsView> { RequestId = "branch-hub", CommandId = Guid.NewGuid(), Data = next });
            }
        }

        private async Task<CommandResult<ConversationBranchesView>> SwitchAsync(SwitchConversationBranchCommand command)
        {
            return Switch(command);
        }

        private async IAsyncEnumerable<ProjectEventView> ReadEvents(long after,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var entry in events.Reader.ReadAllAsync(cancellationToken))
                if (entry.Seq > after) yield return entry;
        }

        private Task<PageResult<MessageView>> ReadBranchPage(Guid branch)
        {
            BranchPageCalls.Add(branch);
            if (HoldBranchPage is { } hold && hold.Branch == branch)
            {
                HoldBranchPage = null;
                var entered = BranchPageEntered;
                BranchPageEntered = null;
                entered?.TrySetResult();
                return hold.Page.Task;
            }
            return Task.FromResult(Page(branch));
        }

        private static Task<T> Run<T>(Func<T> call)
        {
            try { return Task.FromResult(call()); }
            catch (Exception exception) { return Task.FromException<T>(exception); }
        }

        private void AddBranch(Guid id, int ordinal, string? custom, int count, int minutesAgo, int? messages = null)
        {
            var at = start.AddMinutes(180 - minutesAgo);
            Branches.Add(new ConversationBranchView
            {
                BranchId = id, ProjectId = ProjectId, Ordinal = ordinal, Title = custom ?? $"会话 {ordinal}", TitleIsCustom = custom is not null,
                IsActive = false, MessageCount = count, CreatedAt = start, LastActiveAt = at, Version = 1
            });
            Messages[id] = Enumerable.Range(1, messages ?? Math.Min(count, 6)).Select(index => Message(id, $"固定分支{ordinal}消息{index}", at.AddMinutes(-60 + index))).ToList();
        }

        private MessageView Message(Guid branch, string body, DateTimeOffset at, Guid[]? references = null)
        {
            var id = Guid.NewGuid();
            return new MessageView
            {
                MessageId = id, ProjectId = ProjectId, ThreadId = id, AuthorPrincipalId = "fixed-user", Body = body, Kind = "text", Mentions = [],
                CreatedAt = at, BranchId = branch, ContextBranchIds = references
            };
        }

        public Guid Membership(string name) => members.Single(member => member.Name == name).MembershipId;

        public ReceiverWorkspaceView BaseWorkspace(string name) => members.Single(member => member.Name == name).Workspace!;

        public void ScopeClone(string name, Guid source, Guid branch) =>
            Update(name, member => member with { SourceAgentId = source, ScopeBranchId = branch });

        public MemberView MemberOf(string name) { lock (members) return members.Single(member => member.Name == name); }

        private MemberView Member(string name, bool online) => new()
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(), Name = name, Role = "developer", Responsibilities = "",
            Permissions = PermissionNames.All.ToArray(), Archived = false, Version = 1, ActiveRunCount = 0, ActiveConnectorCount = 1,
            Receiver = Receiver(online, ReceiverActivities.Idle, workspaceSessions: true, branches: true),
            Workspace = new ReceiverWorkspaceView { Generation = 0, State = "ready", HistoryAfterEventSeq = 0, BranchId = B1 }
        };

        private static ReceiverStatusView Receiver(bool online, string activity, bool workspaceSessions, bool branches)
        {
            var capabilities = new Dictionary<string, ReceiverCapability>();
            if (workspaceSessions) capabilities[ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported };
            if (branches)
            {
                capabilities[ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported };
                capabilities[ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported };
            }
            return new ReceiverStatusView
            {
                Status = online ? ReceiverStatuses.Live : ReceiverStatuses.Expired, Session = ReceiverSessionStates.Ready, Activity = activity,
                ReceiverInstanceId = Guid.NewGuid(), Capabilities = capabilities, ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = online ? DateTimeOffset.UtcNow.AddMinutes(10) : DateTimeOffset.UtcNow.AddMinutes(-5),
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = activity == ReceiverActivities.Responding ? 1 : 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
            };
        }

        private void Update(string name, Func<MemberView, MemberView> change)
        {
            var index = members.FindIndex(member => member.Name == name);
            lock (members) members[index] = change(members[index]);
        }

        public void SetActivity(string name, string activity) => Update(name, member => member with
        {
            Receiver = member.Receiver! with
            {
                Activity = activity,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = activity == ReceiverActivities.Responding ? 1 : 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
            }
        });

        public void SetBaseRuntime(string name, ReceiverRuntime? runtime) => Update(name, member => member with
        {
            Receiver = member.Receiver! with { Runtime = runtime }
        });

        public void SetBaseActiveTurn(string name, DateTimeOffset startedAt, string actionId = "fixed-action-1") => Update(name, member => member with
        {
            Receiver = member.Receiver! with
            {
                Activity = ReceiverActivities.Responding,
                ActivitySince = startedAt,
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actionId, StartedAt = startedAt },
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 }
            }
        });

        public void EndBaseActiveTurn(string name, DateTimeOffset endedAt, string actionId = "fixed-action-1") => Update(name, member => member with
        {
            Receiver = member.Receiver! with
            {
                Activity = ReceiverActivities.Idle,
                ActivitySince = null,
                ActiveTurn = null,
                LastOutcome = new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = actionId, Outcome = ReceiverOutcomes.Replied, At = endedAt },
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
            }
        });

        /// <summary>Idle with a deliberately stale last_outcome, as after an old turn or a slow report.</summary>
        public void SetBaseIdleWithOutcome(string name, DateTimeOffset endedAt, string actionId) => Update(name, member => member with
        {
            Receiver = member.Receiver! with
            {
                Activity = ReceiverActivities.Idle,
                ActivitySince = null,
                ActiveTurn = null,
                LastOutcome = new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = actionId, Outcome = ReceiverOutcomes.Replied, At = endedAt },
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
            }
        });

        public void SetCapabilities(string name, bool workspaceSessions, bool branches) => Update(name, member => member with
        {
            Receiver = member.Receiver! with { Capabilities = Receiver(true, member.Receiver.Activity, workspaceSessions, branches).Capabilities }
        });

        public void SetOnline(string name, bool online) => Update(name, member => member with
        {
            Receiver = member.Receiver! with { Status = online ? ReceiverStatuses.Live : ReceiverStatuses.Expired, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(online ? 10 : -5) }
        });

        public void ExpireBranchReport(string name, Guid branch)
        {
            SetOnline(name, false);
            lock (members)
            {
                var key = (Membership(name), branch);
                rows[key] = rows[key] with { Activity = null, Session = null, ReportedAt = null, Queue = null };
            }
        }

        public void Receipt(string name, string? history, string? error = null, bool seeded = false) => Update(name, member => member with
        {
            Workspace = member.Workspace! with
            {
                State = "ready",
                Applied = new ReceiverWorkspaceReport
                {
                    Generation = member.Workspace.Generation, RequestId = member.Workspace.RequestId, State = "ready", ActualPath = "C:\\fixed",
                    BranchId = history is null ? null : member.Workspace.BranchId, NativeHistory = history, ResumeErrorCode = error, TranscriptSeeded = seeded ? true : null
                }
            }
        });

        /// <summary>
        /// Declares live_permission_modes on the friend's route and puts its base workspace in a permission-change state:
        /// <paramref name="applied"/> is what the receiver confirmed, <paramref name="target"/> the requested workspace.PermissionMode,
        /// <paramref name="readBack"/> the change's own permission_mode (the receiver's read-back — still the old mode while deferred).
        /// </summary>
        public void SetLivePermission(string name, string applied, string target, string state, long revision, string? readBack = null, string? error = null)
        {
            var request = Guid.NewGuid();
            Update(name, member => member with
            {
                Receiver = member.Receiver! with
                {
                    Capabilities = new Dictionary<string, ReceiverCapability>(member.Receiver.Capabilities ?? new Dictionary<string, ReceiverCapability>())
                    {
                        [ReceiverCapabilityKeys.LivePermissionModes] = new() { State = ReceiverCapabilityStates.Supported }
                    }
                },
                Workspace = member.Workspace! with
                {
                    Generation = 3, RequestId = request, State = "ready", PermissionMode = target, PermissionRevision = revision,
                    PermissionChange = new ReceiverPermissionChange { Revision = revision, State = state, PermissionMode = readBack, ErrorCode = error },
                    Applied = new ReceiverWorkspaceReport { Generation = 3, RequestId = request, State = "ready", ActualPath = "C:\\fixed", PermissionMode = applied }
                }
            });
            SetPermissionSession(name, closed: false, confirmed: true);
        }

        /// <summary>Overrides only the permission fixture's base row; a closed session can have no native receipt at all.</summary>
        public void SetPermissionSession(string name, bool closed, bool confirmed, bool clearApplied = false, Guid? reportInstance = null)
        {
            lock (members)
            {
                var member = members.Single(item => item.Name == name);
                if (clearApplied)
                {
                    var next = member with { Workspace = member.Workspace! with { Applied = null } };
                    members[members.IndexOf(member)] = next;
                    member = next;
                }
                var branch = member.Workspace!.BranchId!.Value;
                rows[(member.MembershipId, branch)] = new BranchSessionView
                {
                    BranchId = branch, AgentId = member.AgentId, AgentName = member.Name, MembershipId = member.MembershipId, IsBase = true,
                    State = closed ? "closed" : "open", Workspace = member.Workspace!, Foreground = Foreground.Contains(branch),
                    ConnectorId = confirmed ? member.ParticipationConnectorId : null,
                    ReceiverInstanceId = confirmed ? reportInstance ?? member.Receiver!.ReceiverInstanceId : null,
                    Session = confirmed ? ReceiverSessionStates.Ready : null, Activity = confirmed ? member.Receiver!.Activity : null,
                    ReportedAt = confirmed ? DateTimeOffset.UtcNow : null, Queue = confirmed ? member.Receiver!.Queue : null
                };
            }
        }

        public string PermissionSessionState(string name) => rows[(Membership(name), BaseWorkspace(name).BranchId!.Value)].State;

        /// <summary>
        /// The Hub side of a live permission switch: every fence (branch, generation, request, connector, receiver instance,
        /// permission revision) must match the current base workspace, else a conflict. Accepted requests bump the revision and
        /// leave the change pending; nothing opens or reopens a session.
        /// </summary>
        private CommandResult<ReceiverWorkspaceView> Permission(RequestReceiverPermissionModeCommand command)
        {
            lock (members)
            {
                PermissionRequests.Add(command);
                var member = members.Single(item => item.MembershipId == command.MembershipId);
                var workspace = member.Workspace!;
                if (workspace.BranchId != command.BranchId || workspace.Generation != command.ExpectedGeneration || workspace.RequestId != command.ExpectedRequestId
                    || member.ParticipationConnectorId != command.ExpectedConnectorId || member.Receiver?.ReceiverInstanceId != command.ExpectedReceiverInstanceId
                    || workspace.PermissionRevision != command.ExpectedPermissionRevision)
                    throw Conflict();
                var revision = workspace.PermissionRevision + 1;
                var next = workspace with
                {
                    PermissionMode = command.PermissionMode, PermissionRevision = revision,
                    PermissionChange = new ReceiverPermissionChange { Revision = revision, State = "pending" }
                };
                members[members.IndexOf(member)] = member with { Workspace = next };
                if (rows.TryGetValue((member.MembershipId, command.BranchId), out var row) && row.IsBase)
                    rows[(member.MembershipId, command.BranchId)] = row with { Workspace = next };
                return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = next };
            }
        }

        public void Fail(string name, string code) => Update(name, member => member with
        {
            Workspace = member.Workspace! with
            {
                State = "failed",
                Applied = new ReceiverWorkspaceReport { Generation = member.Workspace.Generation, RequestId = member.Workspace.RequestId, State = "failed", ErrorCode = code }
            }
        });

        public void ClearReceipts()
        {
            foreach (var member in members.ToList())
                Receipt(member.Name, member.Workspace?.SessionMode == BranchSessionModes.Fresh ? BranchNativeHistories.New : BranchNativeHistories.Resumed);
        }

        /// <summary>Another window switched; with <paramref name="emit"/> the desktop also gets conversation.branch_changed.</summary>
        public void ServerSideSwitch(Guid target, bool emit)
        {
            var previous = Active;
            Activate(target, BranchSessionModes.Resume);
            foreach (var name in members.Select(member => member.Name).ToList()) Receipt(name, BranchNativeHistories.Resumed);
            if (!emit) return;
            var payload = JsonDocument.Parse($"{{\"active_branch_id\":\"{target}\",\"previous_branch_id\":\"{previous}\",\"branch_revision\":{Revision},\"created\":false}}").RootElement.Clone();
            events.Writer.TryWrite(new ProjectEventView
            {
                Seq = Interlocked.Increment(ref seq), EventId = Guid.NewGuid(), ProjectId = ProjectId, Type = "conversation.branch_changed",
                EntityId = target, Payload = payload, CreatedAt = DateTimeOffset.UtcNow
            });
        }

        private void Activate(Guid target, string mode)
        {
            Active = target;
            Revision++;
            var index = Branches.FindIndex(branch => branch.BranchId == target);
            Branches[index] = Branches[index] with { LastActiveAt = DateTimeOffset.UtcNow };
            foreach (var name in members.Select(member => member.Name).ToList())
                Update(name, member => member with
                {
                    Workspace = new ReceiverWorkspaceView
                    {
                        Generation = member.Workspace!.Generation + 1, RequestId = Guid.NewGuid(), State = "pending", HistoryAfterEventSeq = seq,
                        BranchId = target, SessionMode = mode
                    }
                });
        }

        private static HarnessHubBusinessException Conflict() => new(BusinessErrorCodes.BranchConflict, "branch conflict");

        private CommandResult<ConversationBranchesView> Switch(SwitchConversationBranchCommand command)
        {
            SwitchCalls.Add(command);
            if (command.ExpectedBranchRevision != Revision || command.ExpectedActiveBranchId != Active) throw Conflict();
            if (members.FirstOrDefault(member => member.Receiver is { Activity: ReceiverActivities.Responding }) is { } busy)
                throw new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "busy", new Dictionary<string, object?> { ["membership_id"] = busy.MembershipId.ToString() });
            Activate(command.BranchId, BranchSessionModes.Resume);
            return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = View() };
        }

        private CommandResult<ConversationBranchesView> Create(CreateConversationBranchCommand command)
        {
            CreateCalls.Add(command);
            if (command.ExpectedBranchRevision != Revision || command.ExpectedActiveBranchId != Active) throw Conflict();
            Created = Guid.NewGuid();
            var ordinal = nextBranchOrdinal++;
            Branches.Add(new ConversationBranchView
            {
                BranchId = Created, ProjectId = ProjectId, Ordinal = ordinal,
                Title = command.Title ?? $"会话 {ordinal}", TitleIsCustom = command.Title is not null,
                IsSideQuestion = command.SideQuestionSourceMessageId.HasValue,
                SideQuestionRecipientAgentId = command.SideQuestionSourceBranchId is { } sourceId
                    ? Messages[sourceId].FirstOrDefault(m => m.MessageId == command.SideQuestionSourceMessageId)?.AuthorAgentId : null,
                SideQuestionSourceBranchId = command.SideQuestionSourceBranchId,
                SideQuestionSourceMessageId = command.SideQuestionSourceMessageId,
                IsActive = false, MessageCount = 0,
                CreatedAt = DateTimeOffset.UtcNow, LastActiveAt = DateTimeOffset.UtcNow, Version = 1
            });
            Messages[Created] = [];
            if (!command.CreateOnly || Active == Guid.Empty) Activate(Created, BranchSessionModes.Fresh);
            return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = View() };
        }

        private CommandResult<ConversationBranchesView> Delete(Guid id, DeleteConversationBranchCommand command)
        {
            if (DeleteFailure is { } failure && (FailDeleteOf is null || FailDeleteOf == id)) throw failure;
            if (command.ExpectedBranchRevision != Revision || command.ExpectedActiveBranchId != Active) throw Conflict();
            var branch = Branches.Single(item => item.BranchId == id);
            if (command.ExpectedVersion != branch.Version) throw Conflict();
            DeleteCalls.Add(command);
            Branches.Remove(branch);
            if (id == Active) Active = Branches.OrderByDescending(row => row.LastActiveAt).ThenByDescending(row => row.Ordinal)
                .FirstOrDefault()?.BranchId ?? Guid.Empty;
            Revision++;
            return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = View() };
        }

        /// <summary>group-message-notifications.md: per-branch switch, fenced by the branch version like rename.</summary>
        private async Task<CommandResult<ConversationBranchView>> SettingsAsync(Guid branchId, UpdateConversationBranchSettingsCommand command)
        {
            SettingsCalls.Add((branchId, command));
            if (HoldSettings is { } hold) await hold.Task;
            var index = Branches.FindIndex(branch => branch.BranchId == branchId);
            if (Branches[index].Version != command.ExpectedVersion) throw Conflict();
            var previous = Branches[index];
            Branches[index] = previous with
            {
                NotifyUnmentionedMembers = command.NotifyUnmentionedMembers ?? previous.NotifyUnmentionedMembers,
                WorkspacePath = command.WorkspacePath ?? previous.WorkspacePath,
                Version = previous.Version + 1
            };
            return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = Branches[index] with { IsActive = branchId == Active } };
        }

        /// <summary>Another window changed the branch meanwhile.</summary>
        public void TouchBranch(Guid branchId)
        {
            var index = Branches.FindIndex(branch => branch.BranchId == branchId);
            Branches[index] = Branches[index] with { Version = Branches[index].Version + 1 };
        }

        private CommandResult<ConversationBranchView> Rename(Guid branchId, RenameConversationBranchCommand command)
        {
            if (RenameFailure is { } failure) throw failure;
            RenameCalls.Add(command);
            var index = Branches.FindIndex(branch => branch.BranchId == branchId);
            if (Branches[index].Version != command.ExpectedVersion) throw Conflict();
            Branches[index] = Branches[index] with
            {
                Title = command.Title ?? $"会话 {Branches[index].Ordinal}", TitleIsCustom = command.Title is not null, Version = Branches[index].Version + 1
            };
            return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = Branches[index] with { IsActive = branchId == Active } };
        }

        private CommandResult<ReceiverWorkspaceView> Session(RequestReceiverSessionCommand command)
        {
            var member = members.Single(item => item.MembershipId == command.MembershipId);
            var branch = command.BranchId ?? member.Workspace!.BranchId ?? Active;
            var isBase = branch == (member.Workspace!.BranchId ?? Active);
            var selected = isBase ? member.Workspace! : rows.GetValueOrDefault((member.MembershipId, branch))?.Workspace
                ?? throw new HarnessHubBusinessException(BusinessErrorCodes.NotFound, "Fixed synthetic missing branch session.");
            // Match AdminService.Workspaces: generation alone is a valid CAS fence;
            // supplying either receiver identity field requires all three fields.
            if (command.ExpectedGeneration is < 0)
                throw new HarnessHubBusinessException(BusinessErrorCodes.ValidationError, "expected_generation must be nonnegative.",
                    new Dictionary<string, object?> { ["field"] = "expected_generation" });
            var checksReceiverIdentity = command.ExpectedReceiverInstanceId is not null || command.ExpectedConnectorId is not null;
            if (checksReceiverIdentity && (command.ExpectedGeneration is null || command.ExpectedReceiverInstanceId is null || command.ExpectedConnectorId is null ||
                command.ExpectedReceiverInstanceId == Guid.Empty || command.ExpectedConnectorId == Guid.Empty))
                throw new HarnessHubBusinessException(BusinessErrorCodes.ValidationError, "Receiver identity fields must be supplied together.",
                    new Dictionary<string, object?> { ["field"] = "expected_receiver_instance_id" });
            if (command.ExpectedGeneration is { } expected && selected.Generation != expected
                || command.ExpectedRequestId is { } request && selected.RequestId != request)
                throw new HarnessHubBusinessException(BusinessErrorCodes.ParticipationStale, "The native session generation has changed.");
            if (checksReceiverIdentity && (command.ExpectedConnectorId != member.ParticipationConnectorId ||
                command.ExpectedReceiverInstanceId != member.Receiver?.ReceiverInstanceId))
                throw new HarnessHubBusinessException(BusinessErrorCodes.ParticipationStale, "The receiver identity has changed.");
            if (SessionFailure is { } failure) throw failure;
            SessionRequests.Add(command);
            var workspace = new ReceiverWorkspaceView
            {
                Generation = selected.Generation + 1, RequestId = Guid.NewGuid(), State = "pending", HistoryAfterEventSeq = seq,
                BranchId = branch, SessionMode = command.ResumeBranchSession == true ? BranchSessionModes.Resume : BranchSessionModes.Fresh
            };
            if (isBase) Update(member.Name, item => item with { Workspace = workspace });
            else rows[(member.MembershipId, branch)] = Row(member, branch, workspace);
            return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = workspace };
        }

        /// <summary>§4.1 / §4.2: the message lands in branch_id (or the primary branch) and opens a session there for every capable route.</summary>
        private CommandResult<SendMessageResult> Send(SendMessageCommand command, CommandOptions options)
        {
            Sends.Add(command);
            SendKeys.Add(options.IdempotencyKey);
            if (NextSendFailure is { } failure)
            {
                NextSendFailure = null;
                throw failure;
            }
            if (RejectNextSend) { RejectNextSend = false; throw Conflict(); }
            if (command.StartNewBranch == true)
            {
                Assert(command.BranchId is null && command.ExpectedBranchId is null && command.SideQuestion is null
                    && command.ParentMessageId is null && command.SteerActiveTurn != true, "draft carried a previous branch target");
                Created = Guid.NewGuid();
                AddBranch(Created, nextBranchOrdinal++, command.Body, 1, 0, messages: 0);
            }
            var branch = command.StartNewBranch == true ? Created : command.BranchId ?? Active;
            if (command.ExpectedBranchId is { } expected && expected != branch) throw Conflict();
            if (Branches.All(item => item.BranchId != branch)) throw new HarnessHubBusinessException(BusinessErrorCodes.NotFound, "Fixed synthetic missing branch.");
            var index = Branches.FindIndex(item => item.BranchId == branch);
            if (Branches[index] is { IsSideQuestion: true } side)
            {
                Assert(command.Mentions is [var recipient] && (side.SideQuestionRecipientAgentId is null
                    || side.SideQuestionRecipientAgentId == recipient), "missing or wrong recipient in side question request");
                Branches[index] = side with { SideQuestionRecipientAgentId = command.Mentions!.Single() };
            }
            var message = Message(branch, command.Body, DateTimeOffset.UtcNow, command.ContextBranchIds?.ToArray())
                with { Mentions = command.Mentions ?? [] };
            Messages[branch].Add(message);
            var opened = false;
            lock (members)
            {
                foreach (var member in members)
                {
                    if (Unsupported.Contains(member.MembershipId) || (member.Workspace?.BranchId ?? Active) == branch) continue;
                    var key = (member.MembershipId, branch);
                    if (rows.TryGetValue(key, out var previous) && previous.State == "open") continue;
                    rows[key] = Row(member, branch, new ReceiverWorkspaceView
                    {
                        Generation = (previous?.Workspace.Generation ?? 0) + 1, RequestId = Guid.NewGuid(), State = "pending", HistoryAfterEventSeq = seq,
                        BranchId = branch, SessionMode = previous is null ? BranchSessionModes.Fresh : BranchSessionModes.Resume
                    });
                    opened = true;
                }
            }
            if (opened) Emit("receiver.session_requested", Guid.NewGuid(), "{}");
            return new() { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = new SendMessageResult
            {
                MessageId = message.MessageId, ThreadId = message.MessageId, CreatedAt = message.CreatedAt,
                BranchId = command.StartNewBranch == true ? branch : null,
                Branch = command.StartNewBranch == true ? Branches[index] : null
            } };
        }

        private Task RecordForeground(IReadOnlyList<Guid> branchIds)
        {
            lock (members) ForegroundCalls.Add(branchIds.ToArray());
            return Task.CompletedTask;
        }

        private BranchSessionListView Sessions()
        {
            lock (members)
            {
                var items = members.Select(member =>
                {
                    var branch = member.Workspace?.BranchId ?? Active;
                    return new BranchSessionView
                    {
                        BranchId = branch, AgentId = member.AgentId, AgentName = member.Name, MembershipId = member.MembershipId, IsBase = true,
                        State = "open", Workspace = member.Workspace!, Foreground = Foreground.Contains(branch)
                    };
                }).Where(item => !rows.ContainsKey((item.MembershipId, item.BranchId)))
                    .Concat(rows.Values.Select(row => row with { Foreground = Foreground.Contains(row.BranchId) })).ToArray();
                return new BranchSessionListView { ProjectId = ProjectId, UnsupportedMembershipIds = Unsupported.ToArray(), Items = items };
            }
        }

        private Task<BranchSessionListView> ReadSessions()
        {
            PermissionSessionReads++;
            if (FailNextPermissionSessionRead)
            {
                FailNextPermissionSessionRead = false;
                throw new InvalidOperationException("Synthetic permission refresh failure");
            }
            if (heldSessionsWithSignal is { } heldSignal)
            {
                heldSessionsWithSignal = null;
                heldSignal.Entered.TrySetResult();
                return heldSignal.Result.Task;
            }
            var held = heldSessions;
            heldSessions = null;
            return held?.Task ?? Task.FromResult(Sessions());
        }

        public Action HoldNextSessions()
        {
            var current = Sessions();
            var held = new TaskCompletionSource<BranchSessionListView>(TaskCreationOptions.RunContinuationsAsynchronously);
            heldSessions = held;
            return () => held.SetResult(current);
        }

        public (Task Entered, Task ResultTask, Action Release) HoldNextSessionsWithEntered()
        {
            var current = Sessions();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<BranchSessionListView>(TaskCreationOptions.RunContinuationsAsynchronously);
            heldSessionsWithSignal = (result, entered);
            return (entered.Task, result.Task, () => result.TrySetResult(current));
        }

        private Task<ProjectSnapshotView> ReadSnapshot()
        {
            if (heldSnapshot is { } held)
            {
                heldSnapshot = null;
                held.Entered.TrySetResult();
                return held.Result.Task;
            }
            return Task.FromResult(Snapshot());
        }

        public (Task Entered, Task ResultTask, Action Release) HoldNextSnapshot()
        {
            var current = Snapshot();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<ProjectSnapshotView>(TaskCreationOptions.RunContinuationsAsynchronously);
            heldSnapshot = (result, entered);
            return (entered.Task, result.Task, () => result.TrySetResult(current));
        }

        private Task<ConversationBranchesView> ReadBranchList()
        {
            var held = heldBranchList;
            heldBranchList = null;
            return held?.Task ?? Task.FromResult(View());
        }

        public Action HoldNextBranchList()
        {
            var current = View();
            var held = new TaskCompletionSource<ConversationBranchesView>(TaskCreationOptions.RunContinuationsAsynchronously);
            heldBranchList = held;
            return () => held.SetResult(current);
        }

        /// <summary>Only the route report moves on; the session list still carries the previous report time.</summary>
        public void AdvanceRouteReportTime() =>
            Update("小岚", member => member with { Receiver = member.Receiver! with { ReportedAt = DateTimeOffset.UtcNow.AddSeconds(2) } });

        public void AdvanceReportTime()
        {
            var at = DateTimeOffset.UtcNow.AddSeconds(1);
            Update("小岚", member => member with { Receiver = member.Receiver! with { ReportedAt = at } });
            lock (members)
            {
                var membership = Membership("小岚");
                foreach (var key in rows.Keys.Where(key => key.Membership == membership && rows[key].ReportedAt is not null).ToArray())
                    rows[key] = rows[key] with { ReportedAt = at };
            }
        }

        public void ReportBranch(Guid branch, string activity, ReceiverRuntime? runtime, ReceiverActiveTurn? turn = null,
            ReceiverError? error = null, ReceiverOutcome? lastOutcome = null, int queued = 0, string name = "小岚")
        {
            Update(name, member => member with
            {
                Receiver = member.Receiver! with
                {
                    Capabilities = new Dictionary<string, ReceiverCapability>(member.Receiver!.Capabilities!)
                    {
                        [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
                    }
                }
            });
            lock (members)
            {
                var member = members.Single(item => item.Name == name);
                var key = (member.MembershipId, branch);
                var row = rows.GetValueOrDefault(key) ?? (Row(member, branch, member.Workspace!) with { IsBase = true });
                rows[key] = row with
                {
                    Activity = activity, ActivitySince = turn?.StartedAt, ActiveTurn = turn,
                    Session = ReceiverSessionStates.Ready, ReportedAt = DateTimeOffset.UtcNow, Runtime = runtime, Error = error, LastOutcome = lastOutcome,
                    ConnectorId = member.ParticipationConnectorId, ReceiverInstanceId = member.Receiver!.ReceiverInstanceId,
                    Queue = new ReceiverQueueCounts { InFlight = turn is not null ? 1 : 0, Queued = queued,
                        WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0, Unknown = 0, Failed = 0 },
                    WaitingInteractionIds = activity == ReceiverActivities.WaitingUser ? [Guid.NewGuid()] : []
                };
            }
        }

        public void EmitReceiverUpdate() => Emit("receiver.state_changed", ProjectId, "{}");

        public void PublishBaseReport(
            string name,
            string activity,
            ReceiverActiveTurn? turn,
            ReceiverError? error = null,
            ReceiverRuntime? runtime = null,
            string status = ReceiverStatuses.Live,
            DateTimeOffset? reportedAt = null,
            bool emitEvent = true)
        {
            var now = reportedAt ?? DateTimeOffset.UtcNow;
            var branch = BaseWorkspace(name).BranchId!.Value;
            MemberView updated;
            lock (members)
            {
                var index = members.FindIndex(item => item.Name == name);
                var member = members[index];
                var caps = new Dictionary<string, ReceiverCapability>(member.Receiver!.Capabilities!)
                {
                    [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
                };
                var queue = new ReceiverQueueCounts
                {
                    Queued = 0,
                    InFlight = activity == ReceiverActivities.Responding ? 1 : 0,
                    WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0,
                    Failed = 0,
                    Unknown = 0
                };
                var nextReceiver = member.Receiver! with
                {
                    Status = status,
                    Session = ReceiverSessionStates.Ready,
                    Activity = activity,
                    ActivitySince = turn?.StartedAt,
                    ActiveTurn = turn,
                    Error = error,
                    Runtime = runtime,
                    Capabilities = caps,
                    ReportedAt = now,
                    ExpiresAt = status == ReceiverStatuses.Live ? now.AddMinutes(10) : now.AddMinutes(-5),
                    Queue = queue
                };
                updated = member with { Receiver = nextReceiver };
                members[index] = updated;
                var key = (member.MembershipId, branch);
                var row = rows.GetValueOrDefault(key) ?? (Row(updated, branch, updated.Workspace!) with { IsBase = true });
                rows[key] = row with
                {
                    IsBase = true,
                    State = "open",
                    Session = status == ReceiverStatuses.Live ? ReceiverSessionStates.Ready : null,
                    Activity = status == ReceiverStatuses.Live ? activity : null,
                    ActivitySince = status == ReceiverStatuses.Live ? turn?.StartedAt : null,
                    ActiveTurn = status == ReceiverStatuses.Live ? turn : null,
                    Error = status == ReceiverStatuses.Live ? error : null,
                    Runtime = status == ReceiverStatuses.Live ? runtime : null,
                    ReportedAt = status == ReceiverStatuses.Live ? now : null,
                    ConnectorId = status == ReceiverStatuses.Live ? updated.ParticipationConnectorId : null,
                    ReceiverInstanceId = status == ReceiverStatuses.Live ? nextReceiver.ReceiverInstanceId : null,
                    Queue = status == ReceiverStatuses.Live ? queue : null
                };
            }
            if (emitEvent)
            {
                Emit("receiver.reported", updated.AgentId, JsonSerializer.Serialize(new
                {
                    membership_id = updated.MembershipId,
                    agent_id = updated.AgentId,
                    status,
                    session = ReceiverSessionStates.Ready,
                    activity
                }));
            }
        }

        public void PublishBranchReport(
            Guid branch,
            string name,
            string activity,
            ReceiverActiveTurn? turn,
            ReceiverError? error = null,
            ReceiverRuntime? runtime = null,
            DateTimeOffset? reportedAt = null,
            bool emitEvent = true)
        {
            var now = reportedAt ?? DateTimeOffset.UtcNow;
            MemberView updated;
            lock (members)
            {
                var index = members.FindIndex(item => item.Name == name);
                var member = members[index];
                var caps = new Dictionary<string, ReceiverCapability>(member.Receiver!.Capabilities!)
                {
                    [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
                };
                updated = member with
                {
                    Receiver = member.Receiver! with
                    {
                        Capabilities = caps,
                        ReportedAt = now,
                        ExpiresAt = now.AddMinutes(10)
                    }
                };
                members[index] = updated;
                var key = (member.MembershipId, branch);
                var workspace = rows.TryGetValue(key, out var existing)
                    ? existing.Workspace
                    : new ReceiverWorkspaceView { Generation = 1, RequestId = Guid.NewGuid(), State = "ready", HistoryAfterEventSeq = 0, BranchId = branch };
                var row = existing ?? Row(updated, branch, workspace);
                rows[key] = row with
                {
                    State = "open",
                    Session = ReceiverSessionStates.Ready,
                    Activity = activity,
                    ActivitySince = turn?.StartedAt,
                    ActiveTurn = turn,
                    Error = error,
                    Runtime = runtime,
                    ReportedAt = now,
                    ConnectorId = updated.ParticipationConnectorId,
                    ReceiverInstanceId = updated.Receiver!.ReceiverInstanceId,
                    Queue = new ReceiverQueueCounts
                    {
                        Queued = 0,
                        InFlight = activity == ReceiverActivities.Responding ? 1 : 0,
                        WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0,
                        Failed = 0,
                        Unknown = 0
                    }
                };
            }
            if (emitEvent)
            {
                Emit("receiver.reported", updated.AgentId, JsonSerializer.Serialize(new
                {
                    membership_id = updated.MembershipId,
                    agent_id = updated.AgentId,
                    status = ReceiverStatuses.Live,
                    session = ReceiverSessionStates.Ready,
                    activity = updated.Receiver!.Activity
                }));
            }
        }

        public void EmitModelUpdate(Guid branch, bool requested = false) =>
            Emit(requested ? "receiver.model_override_requested" : "receiver.model_override_updated", ProjectId,
                JsonSerializer.Serialize(new { branch_id = branch, membership_id = Membership("小岚") }));

        private CommandResult<ReceiverTurnStopView> Stop(RequestReceiverTurnStopCommand command)
        {
            TurnStops.Add(command);
            return new() { RequestId = "fixed-stop", CommandId = Guid.NewGuid(), Data = new()
            {
                RequestId = Guid.NewGuid(), MembershipId = command.MembershipId, ConnectorId = command.ExpectedConnectorId,
                ReceiverInstanceId = command.ExpectedReceiverInstanceId, Generation = command.ExpectedGeneration,
                ExecutionId = command.ExpectedExecutionId, ActionId = command.ExpectedActionId, BranchId = command.BranchId,
                State = "requested", RequestedAt = DateTimeOffset.UtcNow
            } };
        }

        private static BranchSessionView Row(MemberView member, Guid branch, ReceiverWorkspaceView workspace, DateTimeOffset? deadline = null) => new()
        {
            BranchId = branch, AgentId = member.AgentId, AgentName = member.Name, MembershipId = member.MembershipId, IsBase = false,
            State = "open", Workspace = workspace, Foreground = false, IdleDeadlineAt = deadline
        };

        /// <summary>An open, confirmed branch session row (not the friend's base branch).</summary>
        public void OpenRow(string name, Guid branch, string history, DateTimeOffset? deadline)
        {
            lock (members)
            {
                var member = members.Single(item => item.Name == name);
                var request = Guid.NewGuid();
                rows[(member.MembershipId, branch)] = Row(member, branch, new ReceiverWorkspaceView
                {
                    Generation = 1, RequestId = request, State = "ready", HistoryAfterEventSeq = 0, BranchId = branch, SessionMode = BranchSessionModes.Resume,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = request, State = "ready", ActualPath = "C:\\fixed", BranchId = branch, NativeHistory = history }
                }, deadline);
            }
        }

        public void ConfirmRows(Guid branch, string history)
        {
            lock (members)
            {
                foreach (var key in rows.Keys.Where(key => key.Branch == branch).ToList())
                {
                    var row = rows[key];
                    rows[key] = row with
                    {
                        Workspace = row.Workspace with
                        {
                            State = "ready",
                            Applied = new ReceiverWorkspaceReport { Generation = row.Workspace.Generation, RequestId = row.Workspace.RequestId, State = "ready", ActualPath = "C:\\fixed", BranchId = branch, NativeHistory = history }
                        }
                    };
                }
            }
        }

        public void FailRow(string name, Guid branch, string code)
        {
            lock (members)
            {
                var key = (Membership(name), branch);
                var row = rows[key];
                var member = members.Single(item => item.Name == name);
                rows[key] = row with
                {
                    ConnectorId = member.ParticipationConnectorId, ReceiverInstanceId = member.Receiver!.ReceiverInstanceId,
                    Session = ReceiverSessionStates.None, Activity = ReceiverActivities.Queued, ReportedAt = DateTimeOffset.UtcNow,
                    Queue = new ReceiverQueueCounts { Queued = 1, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                    ActiveTurn = null, WaitingInteractionIds = [],
                    Workspace = row.Workspace with
                    {
                        State = "failed",
                        Applied = new ReceiverWorkspaceReport { Generation = row.Workspace.Generation, RequestId = row.Workspace.RequestId, State = "failed", ErrorCode = code }
                    }
                };
            }
        }

        public void SetRowActivity(string name, Guid branch, string activity)
        {
            lock (members)
            {
                var key = (Membership(name), branch);
                rows[key] = rows[key] with
                {
                    Activity = activity,
                    Queue = new ReceiverQueueCounts { Queued = 1, InFlight = activity == ReceiverActivities.Responding ? 1 : 0,
                        WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0, Failed = 0, Unknown = 0 },
                    WaitingInteractionIds = activity == ReceiverActivities.WaitingUser ? [Guid.NewGuid()] : []
                };
            }
        }

        /// <summary>The current receiver reports an active responding turn on this branch session.</summary>
        public void SetRowActiveTurn(string name, Guid branch, DateTimeOffset startedAt, string actionId)
        {
            lock (members)
            {
                var key = (Membership(name), branch);
                var member = members.Single(item => item.Name == name);
                rows[key] = rows[key] with
                {
                    ConnectorId = member.ParticipationConnectorId, ReceiverInstanceId = member.Receiver!.ReceiverInstanceId,
                    Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding, ReportedAt = DateTimeOffset.UtcNow,
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                    ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actionId, StartedAt = startedAt },
                    WaitingInteractionIds = []
                };
            }
        }

        /// <summary>The current receiver reports this branch session idle with an empty queue.</summary>
        public void IdleRow(string name, Guid branch)
        {
            lock (members)
            {
                var key = (Membership(name), branch);
                var member = members.Single(item => item.Name == name);
                rows[key] = rows[key] with
                {
                    ConnectorId = member.ParticipationConnectorId, ReceiverInstanceId = member.Receiver!.ReceiverInstanceId,
                    Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ReportedAt = DateTimeOffset.UtcNow,
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                    ActiveTurn = null, WaitingInteractionIds = []
                };
            }
        }

        public void CloseRow(string name, Guid branch, string reason)
        {
            lock (members)
            {
                var key = (Membership(name), branch);
                rows[key] = rows[key] with { State = "closed", CloseReason = reason, IdleDeadlineAt = null };
            }
        }

        public Guid Agent(string name) => members.Single(member => member.Name == name).AgentId;

        /// <summary>A friend's line lands in <paramref name="branch"/> (message.created carries author_agent_id and branch_id).</summary>
        public void EmitFriendMessage(string name, Guid branch, string? body = null, bool reply = false)
        {
            var message = Message(branch, body ?? $"固定好友在{Branches.Single(item => item.BranchId == branch).Title}的新消息", DateTimeOffset.UtcNow) with { AuthorAgentId = Agent(name), AuthorName = name };
            if (reply)
            {
                var root = Messages[branch].First();
                message = message with { ThreadId = root.MessageId, ParentMessageId = root.MessageId };
            }
            Messages[branch].Add(message);
            Emit("message.created", message.MessageId, JsonSerializer.Serialize(new { author_agent_id = Agent(name), branch_id = branch, message_id = message.MessageId, thread_id = message.ThreadId }));
        }

        /// <summary>Another window deleted a branch.</summary>
        public void DeleteServerSide(Guid id)
        {
            Branches.RemoveAll(item => item.BranchId == id);
            Revision++;
            Emit("conversation.branch_deleted", id, $"{{\"branch_id\":\"{id}\",\"active_branch_id\":\"{Active}\",\"branch_revision\":{Revision}}}");
        }

        private void Emit(string type, Guid entity, string payload) => events.Writer.TryWrite(new ProjectEventView
        {
            Seq = Interlocked.Increment(ref seq), EventId = Guid.NewGuid(), ProjectId = ProjectId, Type = type,
            EntityId = entity, Payload = JsonDocument.Parse(payload).RootElement.Clone(), CreatedAt = DateTimeOffset.UtcNow
        });

        private PageResult<MessageView> Page(Guid? branchId = null)
        {
            var items = Messages[branchId ?? Active].ToList();
            if (LeakOldBranchOnce is { } leak)
            {
                LeakOldBranchOnce = null;
                items.Add(Messages[leak][0] with { CreatedAt = DateTimeOffset.UtcNow.AddMinutes(5) });
            }

            return new PageResult<MessageView> { Items = items };
        }

        private ConversationBranchesView View() => new()
        {
            ProjectId = ProjectId, ActiveBranchId = Active, BranchRevision = Revision,
            Branches = Branches.Select(branch => branch with { IsActive = branch.BranchId == Active, MessageCount = branch.MessageCount })
                .OrderByDescending(branch => branch.BranchId == Active).ThenByDescending(branch => branch.LastActiveAt).ToList()
        };

        private PageResult<MessageSearchHitView> Search() => new()
        {
            Items =
            [
                Hit(Messages[B2][0], "固定"),
                new MessageSearchHitView { MessageId = Guid.NewGuid(), ProjectId = ProjectId, ThreadId = Guid.NewGuid(), Kind = "text", CreatedAt = DateTimeOffset.UtcNow,
                    BranchId = Active, AuthorName = "我", Excerpt = "固定当前分支命中", MatchStart = 0, MatchLength = 2 }
            ]
        };

        private MessageSearchHitView Hit(MessageView message, string keyword) => new()
        {
            MessageId = message.MessageId, ProjectId = ProjectId, ThreadId = message.ThreadId, Kind = "text", CreatedAt = message.CreatedAt, BranchId = message.BranchId,
            AuthorName = "我", Excerpt = message.Body, MatchStart = message.Body.IndexOf(keyword, StringComparison.Ordinal), MatchLength = keyword.Length
        };

        public string? UserCallName { get; set; }

        private ProjectSnapshotView Snapshot()
        {
            List<MemberView> copy;
            lock (members) copy = members.ToList();
            return new ProjectSnapshotView
            {
                Project = new ProjectView
                {
                    ProjectId = ProjectId, TeamId = Guid.NewGuid(), Name = "合成分支群", ConversationKind = ConversationKinds.Group, Version = 1, DispatchPaused = false,
                    CreatedAt = start, ActiveBranchId = Active, BranchRevision = Revision, UserCallName = UserCallName
                },
                Members = copy, RecentMessages = [], Tasks = [], ActiveRuns = [],
                Usage = new UsageSummaryView { Scope = UsageScopes.Project, CostByCurrency = [], InputTokens = Metric(), OutputTokens = Metric(), TotalTokens = Metric() },
                EventCursor = Interlocked.Read(ref seq), GeneratedAt = DateTimeOffset.UtcNow
            };
        }

        private static UsageMetricSummary Metric() => new() { Quality = "unknown", Completeness = "unknown" };

        public void Dispose() => events.Writer.TryComplete();
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------

    private static IEnumerable<string> Bodies(GroupViewModel group) => group.Items.OfType<MessageItemViewModel>().Select(message => message.Body);

    private static IReadOnlyList<MentionCandidate> PickerItems(TextBox composer)
    {
        var stateProperty = (DependencyProperty)typeof(MentionPicker).GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var state = composer.GetValue(stateProperty)!;
        var list = (ListBox)state.GetType().GetField("list", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state)!;
        return list.ItemsSource?.Cast<MentionCandidate>().ToList() ?? [];
    }

    private static void SelectBranchCandidate(TextBox composer)
    {
        var stateProperty = (DependencyProperty)typeof(MentionPicker).GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var state = composer.GetValue(stateProperty)!;
        var list = (ListBox)state.GetType().GetField("list", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state)!;
        list.SelectedItem = list.ItemsSource.Cast<MentionCandidate>().First(candidate => candidate.IsBranch);
    }

    private static ScrollViewer? Viewer(ChatView chat) =>
        ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList is { } list ? Descendants<ScrollViewer>(list).FirstOrDefault() : null;

    private static void ScrollToTop(ChatView chat)
    {
        Viewer(chat)?.ScrollToTop();
        Drain();
    }

    private static bool AtBottom(ChatView chat) => Viewer(chat) is { } viewer && viewer.ScrollableHeight > 0 && viewer.VerticalOffset >= viewer.ScrollableHeight - 2;

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T found) yield return found;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitFor(Func<bool> condition, string what, int milliseconds = 6000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new InvalidOperationException("timed out waiting for " + what);
            Drain();
            Thread.Sleep(10);
        }
        Drain();
    }

    private static void Pump(Task task)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("task did not complete");
            Drain();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void Save(FrameworkElement window, string? folder, string name)
    {
        if (folder is null) return;
        window.UpdateLayout();
        Drain();
        SaveElement(window, folder, name);
    }

    private static void SaveElement(FrameworkElement element, string? folder, string name)
    {
        if (folder is null || element.ActualWidth < 1 || element.ActualHeight < 1) return;
        var dpi = VisualTreeHelper.GetDpi(element);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        if (element is Window) bitmap.Render(element);
        else
        {
            // Popups / menus sit at an offset inside their own root: draw through a brush so nothing is cropped.
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle((Brush)element.FindResource("Brush.Surface.Card"), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                context.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            }
            bitmap.Render(visual);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static void Invoke(Button button)
    {
        Assert(button.IsVisible && button.IsEnabled, $"button {AutomationProperties.GetName(button)} is not actionable");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
