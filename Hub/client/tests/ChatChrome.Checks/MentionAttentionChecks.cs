using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

internal static class MentionAttentionChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckMainWindowFocusAndLifecycle();
        CheckPopOutAndBranchWindows();
        CheckNotificationMessageNavigation();
        CheckSharedBranchArrivalOrderRace();
        CheckWatcherEventDelivery();
        ConversationBranchChecks.CheckMentionEventDelivery();
        CheckWin32FlasherNativeFalseReturn();
        CheckNoTrayAndWin32Smoke();
        Console.WriteLine("PASS: mention taskbar attention (actual watcher/live message events, hidden branch and thread replies, watcher handoff, focus per conversation, FLASHW_TRAY 3x flash, shared-branch dedup & cross-window suppression, minimized/tray-hidden, replay/history guard, window close cleanup)");
    }

    private static void CheckNotificationMessageNavigation()
    {
        var dataDir = TempDir();
        using var hub = new ConversationBranchChecks.BranchHub();
        var vm = new MainWindowViewModel(new Info(), hub.Queries, hub.Commands, hub.Admin, hub.Events, new AvatarStore(dataDir));
        var main = new MainWindow(vm) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            main.Show();
            Drain();
            var group = new GroupViewModel("合成通知群", "", [], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            {
                ProjectId = hub.ProjectId,
                PreferredBranchId = hub.B1
            };
            vm.Groups.Add(group);
            vm.OpenConversation(group);
            WaitFor(() => group.Items.OfType<MessageItemViewModel>().Any(item => item.MessageId == hub.Messages[hub.B1][0].MessageId),
                "main window did not load the starting branch");
            Action? click = null;
            using var coordinator = new MentionAttentionCoordinator(main, vm, (_, _, callback) => click = callback,
                flasher: new RecordingFlasher(), isWindowActive: _ => false);

            void QueueReply(Guid branch)
            {
                hub.EmitFriendMessage("小岚", branch, "@Exia 合成通知回复", reply: true);
                var message = hub.Messages[branch].Last();
                coordinator.HandleMention(group, new MessageItemViewModel(null, message.Body, message.CreatedAt)
                {
                    MessageId = message.MessageId,
                    ParentMessageId = message.ParentMessageId,
                    HasAttentionBranch = true,
                    AttentionBranchId = branch
                });
                Assert(click is not null, "notification did not capture a click callback");
            }

            bool HasLocationMarker(ChatView chat)
            {
                var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList;
                return list is not null && (AdornerLayer.GetAdornerLayer(list)?.GetAdorners(list) ?? [])
                    .Any(adorner => adorner.GetType().Name == "LocationAdorner");
            }

            var mainChat = (ChatView)main.FindName("ChatView");
            main.Hide();
            QueueReply(hub.B2);
            click!();
            WaitFor(() => main.IsVisible && group.Branches?.ViewedBranchId == hub.B2
                && group.Thread?.Replies.OfType<MessageItemViewModel>().Any(item => item.MessageId == hub.Messages[hub.B2].Last().MessageId) == true
                && HasLocationMarker(mainChat), "notification did not reopen the main window and highlight the reply in its branch");

            ConversationLocationHighlight.Clear(mainChat);
            vm.OpenBranchWindow(group, hub.B1);
            var popOut = main.FindOpenBranchWindow(hub.ProjectId, hub.B1)!;
            popOut.WindowState = WindowState.Minimized;
            click = null;
            QueueReply(hub.B1);
            click!();
            WaitFor(() => popOut.WindowState == WindowState.Normal
                && popOut.ViewModel.SelectedGroup.Thread?.Replies.OfType<MessageItemViewModel>()
                    .Any(item => item.MessageId == hub.Messages[hub.B1].Last().MessageId) == true
                && HasLocationMarker(popOut.Chat), "notification did not restore the branch window and highlight its reply");
            Assert(group.Branches?.ViewedBranchId == hub.B2 && !HasLocationMarker(mainChat),
                "branch window notification changed the main window's location");
        }
        finally
        {
            main.Close();
            Drain();
            CleanupDir(dataDir);
        }
    }

    private static void CheckWatcherEventDelivery()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir);
            var flasher = new RecordingFlasher();
            var trayCalls = new List<string>();
            vm.SelectedGroup = groupB;
            vm.PopOutCommand.Execute(groupB);
            Drain();
            var focusedB = mainWindow.FindOpenChatWindow(groupB)!;
            Assert(focusedB is not null, "other conversation window did not open");
            using var coordinator = new MentionAttentionCoordinator(mainWindow, vm,
                notifyTray: (_, preview, _) => trayCalls.Add(preview), flasher: flasher,
                isWindowActive: window => ReferenceEquals(window, focusedB));
            vm.UserMentioned += coordinator.HandleMention;

            var project = groupA.ProjectId!.Value;
            var author = Guid.NewGuid();
            var messages = new Dictionary<Guid, MessageView>();
            var events = new List<ProjectEventView>();
            void Emit(long seq, string body, bool friend = true, bool retry = false, bool reply = false)
            {
                var id = Guid.NewGuid();
                var thread = reply ? Guid.NewGuid() : id;
                messages[id] = new MessageView
                {
                    MessageId = id, ProjectId = project, ThreadId = thread, ParentMessageId = reply ? thread : null,
                    AuthorPrincipalId = "synthetic", AuthorAgentId = friend ? author : null, AuthorName = "合成好友",
                    Body = body, Kind = "text", Mentions = [], CreatedAt = DateTimeOffset.UtcNow
                };
                events.Add(new ProjectEventView
                {
                    Seq = seq, EventId = Guid.NewGuid(), ProjectId = project, Type = "message.created", EntityId = id,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Payload = JsonSerializer.SerializeToElement(new { author_agent_id = friend ? author : (Guid?)null,
                        retry_of_event_id = retry ? Guid.NewGuid() : (Guid?)null })
                });
            }
            // GroupWatcher filters retry_of_event_id by property presence; omit the field on ordinary events.
            Emit(9, "@Exia 历史回放");
            Emit(11, "@Exia 后台会话消息");
            Emit(12, "@Exia 后台线程回复", reply: true);
            Emit(13, "没有提及");
            Emit(14, "@Exia 自己的消息", friend: false);
            Emit(15, "@Exia 重试事件", retry: true);
            events = events.Select(e => e.Seq == 15 ? e : e with
            { Payload = JsonSerializer.SerializeToElement(new { author_agent_id = messages[e.EntityId].AuthorAgentId }) }).ToList();

            int reads = 0;
            var queries = SearchChecksProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetMessageAsync) => Task.FromResult(Read((Guid)args![1]!)),
                nameof(IQueryService.GetMessagesAsync) => Task.FromResult(new PageResult<MessageView> { Items = [] }),
                _ => throw new NotSupportedException(method.Name)
            });
            MessageView Read(Guid id) { Interlocked.Increment(ref reads); return messages[id]; }
            var gateway = new ServiceGateway(queries,
                SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException()),
                SearchChecksProxy.Make<IAdminService>((_, _) => throw new NotSupportedException()),
                SearchChecksProxy.Make<IEventStreamService>((_, args) => ReadEvents(events, (CancellationToken)args![2]!)));
            using var attention = new IncomingMentionReader(gateway, Dispatcher.CurrentDispatcher, group => ReferenceEquals(group, groupA));
            using var watcher = new GroupWatcher(gateway, groupA, Dispatcher.CurrentDispatcher, incomingMention: attention.Enqueue);
            watcher.Start(10);
            WaitFor(() => reads == 3 && trayCalls.Count == 2, "background watcher never delivered actual message events");
            Assert(flasher.Flashes.Count == 2 && flasher.Flashes.All(x => ReferenceEquals(x.Window, mainWindow) && x.Count == 3),
                "background conversation did not notify and flash its actual taskbar window while the other conversation was focused");
            Assert(trayCalls.Any(text => text.Contains("后台线程回复")), "thread reply was missing from attention pipeline");
            // Replay of the identical message from a second stream is deduplicated before its RPC.
            attention.Enqueue(groupA, events.Single(e => e.Seq == 11), gateway.Generation);
            Drain();
            Assert(reads == 3 && trayCalls.Count == 2, "duplicate live/watcher event caused another read or alert");
            mainWindow.Close();
            Drain();
        }
        finally { CleanupDir(dataDir); }
    }

    private static async IAsyncEnumerable<ProjectEventView> ReadEvents(IEnumerable<ProjectEventView> events,
        [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var entry in events) yield return entry;
        await Task.Delay(Timeout.Infinite, token);
    }

    private static void WaitFor(Func<bool> condition, string message)
    {
        var stop = Stopwatch.StartNew();
        while (!condition() && stop.Elapsed < TimeSpan.FromSeconds(6)) { Drain(); Thread.Sleep(10); }
        Assert(condition(), message);
    }

    private static void CheckMainWindowFocusAndLifecycle()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir);
            var activeWindows = new HashSet<Window>(ReferenceEqualityComparer.Instance);
            var flasher = new RecordingFlasher();
            var trayCalls = new List<(string Title, string Preview, Action OnClick)>();
            var revealCount = 0;

            using var coordinator = new MentionAttentionCoordinator(
                mainWindow,
                vm,
                notifyTray: (title, preview, onClick) => trayCalls.Add((title, preview, onClick)),
                revealMainWindow: _ =>
                {
                    revealCount++;
                    if (!mainWindow.IsVisible) mainWindow.Show();
                    if (mainWindow.WindowState == WindowState.Minimized) mainWindow.WindowState = WindowState.Normal;
                },
                flasher: flasher,
                isWindowActive: window => activeWindows.Contains(window));
            vm.UserMentioned += coordinator.HandleMention;

            var friend = new MemberViewModel("Codex", "开发", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "空闲", []);
            vm.SelectedGroup = groupA;
            Drain();

            // 1. History append, self message, and non-mention friend message never trigger UserMentioned or Flash.
            groupA.AppendTimeline(FriendMention(friend, "@Exia 历史消息"), DateTimeOffset.UtcNow.AddHours(-1));
            groupA.NoteIncoming(new MessageItemViewModel(null, "@Exia 自己发的", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() });
            groupA.NoteIncoming(FriendMention(friend, "普通群消息没有点名"));
            Assert(flasher.Flashes.Count == 0 && trayCalls.Count == 0,
                "history append, self message, or non-mention triggered mention attention");

            // 2. Target conversation is focused in main window -> suppress both flash and tray notification.
            activeWindows.Add(mainWindow);
            groupA.NoteIncoming(FriendMention(friend, "@Exia 当前会话有焦点"));
            Assert(flasher.Flashes.Count == 0 && trayCalls.Count == 0 && !coordinator.IsMainWindowFlashing,
                "focused target conversation should not flash or notify");

            // 3. Main window is focused, but showing OTHER conversation B -> mention in A MUST flash 3x and notify tray!
            vm.SelectedGroup = groupB;
            Drain();
            var msgInA = FriendMention(friend, "@Exia 你在别的会话，切回来看一下");
            groupA.NoteIncoming(msgInA);
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, mainWindow) && flasher.Flashes[0].Count == 3,
                "mention in non-selected conversation while main window is foreground failed to flash 3 times");
            Assert(trayCalls.Count == 1 && coordinator.IsMainWindowFlashing,
                "mention in non-selected conversation failed to raise tray alert or track steady highlight");
            Assert(ReferenceEquals(vm.SelectedGroup, groupB), "mention must never forcibly switch conversation");

            // Duplicate / replayed MessageId must not re-flash or duplicate tray notification.
            groupA.NoteIncoming(msgInA);
            Assert(flasher.Flashes.Count == 1 && trayCalls.Count == 1,
                "duplicate MessageId re-triggered flash or tray notification");

            // Switching main window to groupA while main window is focused clears pending highlight and calls Stop.
            vm.SelectedGroup = groupA;
            Drain();
            Assert(!coordinator.IsMainWindowFlashing && flasher.Stops.Count == 1 && ReferenceEquals(flasher.Stops[0], mainWindow),
                "switching to the mentioned conversation in a focused main window did not stop highlight");

            // 4. Main window unfocused (another OS app in foreground) -> flashes 3x, stays highlighted until activated on target group.
            activeWindows.Clear();
            flasher.Clear();
            trayCalls.Clear();
            groupA.NoteIncoming(FriendMention(friend, "@Exia 应用在后台"));
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, mainWindow) && flasher.Flashes[0].Count == 3,
                "unfocused main window did not flash 3 times");
            Assert(coordinator.IsMainWindowFlashing && !activeWindows.Contains(mainWindow),
                "unfocused flash stole focus or failed to mark flashing");

            // Activating main window while still on groupA stops highlight.
            activeWindows.Add(mainWindow);
            coordinator.NotifyWindowActivatedForTest(mainWindow);
            Assert(!coordinator.IsMainWindowFlashing && flasher.Stops.Count == 1,
                "activating main window on the mentioned conversation did not stop highlight");

            // 5. Minimized main window -> flashes 3x on taskbar without restoring window; clicking tray restores & selects target group.
            activeWindows.Clear();
            flasher.Clear();
            trayCalls.Clear();
            mainWindow.WindowState = WindowState.Minimized;
            Drain();
            groupB.NoteIncoming(FriendMention(friend, "@Exia 主窗最小化了"));
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, mainWindow) && flasher.Flashes[0].Count == 3,
                "minimized main window did not flash taskbar icon 3 times");
            Assert(mainWindow.WindowState == WindowState.Minimized, "mention forcibly un-minimized the window");
            Assert(trayCalls.Count == 1, "minimized main window did not emit tray notification");
            trayCalls[0].OnClick();
            Drain();
            Assert(revealCount == 1 && mainWindow.WindowState == WindowState.Normal && ReferenceEquals(vm.SelectedGroup, groupB)
                && !coordinator.IsMainWindowFlashing && flasher.Stops.Count == 1,
                "tray click did not restore main window, select target group, and clear highlight");

            // 6. Main window hidden to tray (IsVisible == false) -> does NOT flash or forcibly Show(), still notifies tray.
            activeWindows.Clear();
            flasher.Clear();
            trayCalls.Clear();
            mainWindow.Hide();
            Drain();
            groupA.NoteIncoming(FriendMention(friend, "@Exia 主窗藏进托盘了"));
            Assert(flasher.Flashes.Count == 0 && !mainWindow.IsVisible,
                "tray-hidden main window should not flash taskbar or forcibly Show()");
            Assert(trayCalls.Count == 1, "tray-hidden main window should still emit tray notification");
            trayCalls[0].OnClick();
            Drain();
            Assert(mainWindow.IsVisible && ReferenceEquals(vm.SelectedGroup, groupA),
                "tray click on hidden main window did not restore and navigate to mentioned group");

            mainWindow.Close();
            Drain();
        }
        finally
        {
            CleanupDir(dataDir);
        }
    }

    private static void CheckPopOutAndBranchWindows()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir);
            var activeWindows = new HashSet<Window>(ReferenceEqualityComparer.Instance);
            var flasher = new RecordingFlasher();
            var trayCalls = new List<(string Title, string Preview, Action OnClick)>();

            using var coordinator = new MentionAttentionCoordinator(
                mainWindow,
                vm,
                notifyTray: (title, preview, onClick) => trayCalls.Add((title, preview, onClick)),
                flasher: flasher,
                isWindowActive: window => activeWindows.Contains(window));
            vm.UserMentioned += coordinator.HandleMention;

            var friend = new MemberViewModel("Codex", "开发", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "空闲", []);
            vm.SelectedGroup = groupB;
            activeWindows.Add(mainWindow);
            Drain();

            // Pop out groupA into its own ChatWindow.
            vm.PopOutCommand.Execute(groupA);
            Drain();
            var popOutA = mainWindow.FindOpenChatWindow(groupA);
            Assert(popOutA is not null, "pop-out ChatWindow for groupA did not open");
            popOutA!.ShowInTaskbar = true;

            // 1. Pop-out A is unfocused while main window is focused on groupB -> flash ONLY pop-out A (never main window!).
            groupA.NoteIncoming(FriendMention(friend, "@Exia 独立会话窗在后台"));
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, popOutA) && flasher.Flashes[0].Count == 3,
                "mention for popped-out conversation did not flash its dedicated ChatWindow 3 times");
            Assert(!coordinator.IsMainWindowFlashing && coordinator.IsChatWindowFlashing(popOutA),
                "mention for popped-out conversation mis-flashed main window");
            Assert(trayCalls.Count == 1, "unfocused pop-out did not emit tray notification");

            // 2. Activating pop-out A stops pop-out A's highlight.
            activeWindows.Clear();
            activeWindows.Add(popOutA);
            coordinator.NotifyWindowActivatedForTest(popOutA);
            Assert(!coordinator.IsChatWindowFlashing(popOutA) && flasher.Stops.Count == 1 && ReferenceEquals(flasher.Stops[0], popOutA),
                "activating pop-out ChatWindow did not stop its highlight");

            // 3. While pop-out A has focus, another mention in groupA is suppressed.
            flasher.Clear();
            trayCalls.Clear();
            groupA.NoteIncoming(FriendMention(friend, "@Exia 正在看独立窗"));
            Assert(flasher.Flashes.Count == 0 && trayCalls.Count == 0,
                "focused pop-out ChatWindow should suppress flash and tray notification");

            // 4. Open a separate branch ChatWindow for groupA; unfocused branch window flashes ONLY itself, never pop-out A or main window.
            var branchId = Guid.NewGuid();
            vm.OpenBranchWindow(groupA, branchId);
            Drain();
            var branchWin = mainWindow.OpenChatWindows.Single(w => w.ViewModel.SelectedGroup.IsBranchView && w.ViewModel.SelectedGroup.PinnedBranchId == branchId);
            branchWin.ShowInTaskbar = true;
            var branchGroup = branchWin.ViewModel.SelectedGroup;
            branchGroup.NoteIncoming(FriendMention(friend, "@Exia 分支窗后台消息"));
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, branchWin) && flasher.Flashes[0].Count == 3,
                "branch ChatWindow mention did not flash only the branch window 3 times");
            Assert(!coordinator.IsMainWindowFlashing && !coordinator.IsChatWindowFlashing(popOutA) && coordinator.IsChatWindowFlashing(branchWin),
                "branch ChatWindow mention mis-flashed another window");

            // Closing flashing branch window stops its flash cleanly.
            branchWin.Close();
            Drain();
            Assert(!coordinator.IsChatWindowFlashing(branchWin) && flasher.Stops.Any(w => ReferenceEquals(w, branchWin)),
                "closing flashing ChatWindow did not stop flash and clean up state");

            // 5. Close pop-out A; subsequent mention in groupA falls back to main window when unfocused.
            popOutA.Close();
            Drain();
            activeWindows.Clear();
            flasher.Clear();
            groupA.NoteIncoming(FriendMention(friend, "@Exia 独立窗关了，回到主窗提示"));
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, mainWindow) && flasher.Flashes[0].Count == 3,
                "after closing pop-out ChatWindow, mention did not fall back to main window");

            mainWindow.Close();
            Drain();
        }
        finally
        {
            CleanupDir(dataDir);
        }
    }

    private static void CheckSharedBranchArrivalOrderRace()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, _) = CreateMainWithTwoGroups(dataDir);
            var sharedBranchId = Guid.NewGuid();
            vm.SelectedGroup = groupA;
            Drain();
            var branchesA = new ConversationBranchesViewModel(vm.GatewayForTest, groupA.ProjectId!.Value, groupA, sharedBranchId);
            groupA.SetBranches(branchesA);
            Assert(groupA.Branches?.ViewedBranchId == sharedBranchId, "test setup failed to pin main groupA viewed branch");

            // Open a dedicated branch window pinned to the exact same branch currently viewed in mainWindow.
            vm.OpenBranchWindow(groupA, sharedBranchId);
            Drain();
            var branchWin = mainWindow.OpenChatWindows.Single(w =>
                w.ViewModel.SelectedGroup.IsBranchView && w.ViewModel.SelectedGroup.PinnedBranchId == sharedBranchId);
            branchWin.ShowInTaskbar = true;
            var branchGroup = branchWin.ViewModel.SelectedGroup;

            var activeWindows = new HashSet<Window>(ReferenceEqualityComparer.Instance);
            var flasher = new RecordingFlasher();
            var trayCalls = new List<(string Title, string Preview, Action OnClick)>();

            using var coordinator = new MentionAttentionCoordinator(
                mainWindow,
                vm,
                notifyTray: (title, preview, onClick) => trayCalls.Add((title, preview, onClick)),
                flasher: flasher,
                isWindowActive: window => activeWindows.Contains(window));
            vm.UserMentioned += coordinator.HandleMention;

            var friend = new MemberViewModel("Codex", "开发", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "空闲", []);

            // Order 1: main group callback arrives FIRST, branch group callback arrives SECOND (same MessageId, neither focused).
            var msg1Id = Guid.NewGuid();
            groupA.NoteIncoming(new MessageItemViewModel(friend, "@Exia 主连接先到", DateTimeOffset.UtcNow) { MessageId = msg1Id });
            branchGroup.NoteIncoming(new MessageItemViewModel(friend, "@Exia 主连接先到", DateTimeOffset.UtcNow) { MessageId = msg1Id });
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, branchWin) && flasher.Flashes[0].Count == 3,
                "Order 1 (main-first): should flash ONLY the dedicated branch window 3 times and never mis-flash mainWindow");
            Assert(!coordinator.IsMainWindowFlashing && coordinator.IsChatWindowFlashing(branchWin) && trayCalls.Count == 1,
                "Order 1 (main-first): mis-flashed mainWindow or duplicated tray alert");

            // Activating mainWindow on the same viewed branch stops the branch window highlight as well.
            activeWindows.Add(mainWindow);
            coordinator.NotifyWindowActivatedForTest(mainWindow);
            Assert(!coordinator.IsChatWindowFlashing(branchWin) && flasher.Stops.Any(w => ReferenceEquals(w, branchWin)),
                "focusing mainWindow on the exact same branch did not stop the branch window highlight");

            // Order 2: branch group callback arrives FIRST, main group callback arrives SECOND (same MessageId, neither focused).
            activeWindows.Clear();
            flasher.Clear();
            trayCalls.Clear();
            var msg2Id = Guid.NewGuid();
            branchGroup.NoteIncoming(new MessageItemViewModel(friend, "@Exia 分支连接先到", DateTimeOffset.UtcNow) { MessageId = msg2Id });
            groupA.NoteIncoming(new MessageItemViewModel(friend, "@Exia 分支连接先到", DateTimeOffset.UtcNow) { MessageId = msg2Id });
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, branchWin) && flasher.Flashes[0].Count == 3,
                "Order 2 (branch-first): should flash ONLY the dedicated branch window 3 times");
            Assert(!coordinator.IsMainWindowFlashing && coordinator.IsChatWindowFlashing(branchWin) && trayCalls.Count == 1,
                "Order 2 (branch-first): mis-flashed mainWindow or duplicated tray alert");
            activeWindows.Add(branchWin);
            coordinator.NotifyWindowActivatedForTest(branchWin);
            Assert(!coordinator.IsChatWindowFlashing(branchWin), "activating branchWin did not stop highlight");

            // Focus suppression A: branchWin is focused, main group callback arrives FIRST -> suppress completely.
            flasher.Clear();
            trayCalls.Clear();
            var msg3Id = Guid.NewGuid();
            groupA.NoteIncoming(new MessageItemViewModel(friend, "@Exia 分支窗正聚焦但主连接先到", DateTimeOffset.UtcNow) { MessageId = msg3Id });
            branchGroup.NoteIncoming(new MessageItemViewModel(friend, "@Exia 分支窗正聚焦但主连接先到", DateTimeOffset.UtcNow) { MessageId = msg3Id });
            Assert(flasher.Flashes.Count == 0 && trayCalls.Count == 0,
                "when branchWin is focused on the same branch, main-first callback must suppress flash and tray alert");

            // Focus suppression B: mainWindow is focused on the same branch, branch callback arrives FIRST -> suppress completely.
            activeWindows.Clear();
            activeWindows.Add(mainWindow);
            var msg4Id = Guid.NewGuid();
            branchGroup.NoteIncoming(new MessageItemViewModel(friend, "@Exia 主窗正聚焦同分支但分支连接先到", DateTimeOffset.UtcNow) { MessageId = msg4Id });
            groupA.NoteIncoming(new MessageItemViewModel(friend, "@Exia 主窗正聚焦同分支但分支连接先到", DateTimeOffset.UtcNow) { MessageId = msg4Id });
            Assert(flasher.Flashes.Count == 0 && trayCalls.Count == 0,
                "when mainWindow is focused on the same branch, branch-first callback must suppress flash and tray alert");

            branchWin.Close();
            mainWindow.Close();
            branchesA.Dispose();
            Drain();
        }
        finally
        {
            CleanupDir(dataDir);
        }
    }

    private static void CheckWin32FlasherNativeFalseReturn()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, _) = CreateMainWithTwoGroups(dataDir);
            var active = false;
            var calls = new List<Win32TaskbarFlasher.FlashWindowInfo>();
            // Native FlashWindowEx returns false for a background window (prior caption state was inactive),
            // even though Windows still flashes the taskbar button.
            var flasher = new Win32TaskbarFlasher((ref Win32TaskbarFlasher.FlashWindowInfo info) =>
            {
                calls.Add(info);
                return false;
            });

            // Unshown window (HWND == 0) must not invoke native FlashWindowEx and must return false.
            var unshown = new Window { ShowActivated = false, ShowInTaskbar = false };
            Assert(!flasher.Flash(unshown, MentionAttentionCoordinator.DefaultFlashCount) && calls.Count == 0,
                "Win32TaskbarFlasher dispatched FlashWindowEx for an uninitialized zero HWND");

            using var coordinator = new MentionAttentionCoordinator(
                mainWindow,
                vm,
                notifyTray: null,
                flasher: flasher,
                isWindowActive: _ => active);
            vm.UserMentioned += coordinator.HandleMention;

            vm.SelectedGroup = groupA;
            Drain();
            var friend = new MemberViewModel("Codex", "开发", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "空闲", []);
            groupA.NoteIncoming(FriendMention(friend, "@Exia 后台窗口 FlashWindowEx 返回 false 也要记住并后续 STOP"));

            Assert(calls.Count == 1, "Win32TaskbarFlasher did not invoke FlashWindowEx");
            Assert(calls[0].Handle != IntPtr.Zero
                && calls[0].Flags == Win32TaskbarFlasher.FlashTrayFlag
                && calls[0].Count == 3
                && calls[0].Timeout == 0,
                $"unexpected FLASHWINFO: hwnd={calls[0].Handle}, flags=0x{calls[0].Flags:X}, count={calls[0].Count}, timeout={calls[0].Timeout}");
            Assert(coordinator.IsMainWindowFlashing,
                "coordinator dropped flashing state when native FlashWindowEx returned false for a background window");

            active = true;
            coordinator.NotifyWindowActivatedForTest(mainWindow);
            Assert(calls.Count == 2
                && calls[1].Handle == calls[0].Handle
                && calls[1].Flags == Win32TaskbarFlasher.FlashStopFlag
                && calls[1].Count == 0
                && !coordinator.IsMainWindowFlashing,
                "activating background window after native-false FlashWindowEx did not dispatch FLASHW_STOP");

            mainWindow.Close();
            Drain();
        }
        finally
        {
            CleanupDir(dataDir);
        }
    }

    private static void CheckNoTrayAndWin32Smoke()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, _) = CreateMainWithTwoGroups(dataDir);
            var flasher = new RecordingFlasher();
            // notifyTray is null (simulates --exit-on-close or unavailable Windows tray).
            using var coordinator = new MentionAttentionCoordinator(
                mainWindow,
                vm,
                notifyTray: null,
                flasher: flasher,
                isWindowActive: _ => false);
            vm.UserMentioned += coordinator.HandleMention;

            var friend = new MemberViewModel("Codex", "开发", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "空闲", []);
            groupA.NoteIncoming(FriendMention(friend, "@Exia 没有托盘图标也要闪烁"));
            Assert(flasher.Flashes.Count == 1 && ReferenceEquals(flasher.Flashes[0].Window, mainWindow) && flasher.Flashes[0].Count == 3,
                "taskbar flash must still work when trayIcon is absent");

            // Smoke-test real Win32 FlashWindowEx P/Invoke marshaling on a real HWND (non-visual verification).
            var native = new Win32TaskbarFlasher();
            _ = native.Flash(mainWindow, MentionAttentionCoordinator.DefaultFlashCount);
            native.Stop(mainWindow);

            mainWindow.Close();
            Drain();
        }
        finally
        {
            CleanupDir(dataDir);
        }
    }

    private static (MainWindow Window, MainWindowViewModel ViewModel, GroupViewModel GroupA, GroupViewModel GroupB) CreateMainWithTwoGroups(string dataDir)
    {
        var teamId = Guid.NewGuid();
        var projectA = Guid.NewGuid();
        var projectB = Guid.NewGuid();
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (method.Name == nameof(IAdminService.GetTeamsAsync))
                return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = teamId, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow }] });
            if (method.Name == nameof(IAdminService.GetTeamAgentsAsync))
                return Task.FromResult(new AgentsResult { Agents = [] });
            if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                return Task.FromResult(new ConnectorsResult { Connectors = [] });
            if (method.Name == nameof(IAdminService.GetTeamRolesAsync))
                return Task.FromResult(new TeamRolesResult { Roles = [] });
            throw new NotSupportedException(method.Name);
        });
        var queries = SearchChecksProxy.Make<IQueryService>((method, _) =>
        {
            if (method.Name == nameof(IQueryService.GetProjectsAsync))
                return Task.FromResult(new ProjectsResult { Projects = [] });
            throw new NotSupportedException(method.Name);
        });
        var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
        var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());

        var vm = new MainWindowViewModel(new Info(), queries, commands, admin, events, new AvatarStore(dataDir));
        var groupA = CreateGroup(teamId, projectA, "群聊 A");
        var groupB = CreateGroup(teamId, projectB, "群聊 B");
        groupA.UserMentioned += message => vm.RaiseUserMentionedForTest(groupA, message);
        groupB.UserMentioned += message => vm.RaiseUserMentionedForTest(groupB, message);

        var window = new MainWindow(vm) { ShowActivated = false, ShowInTaskbar = true };
        window.Show();
        Drain();
        vm.Groups.Add(groupA);
        vm.Groups.Add(groupB);
        return (window, vm, groupA, groupB);
    }

    private static GroupViewModel CreateGroup(Guid teamId, Guid projectId, string name)
    {
        var group = new GroupViewModel(name, "合成会话", [Colors.CadetBlue, Colors.SteelBlue], [], new NullChannel())
        {
            TeamId = teamId,
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");
        return group;
    }

    private static MessageItemViewModel FriendMention(MemberViewModel author, string body) =>
        new(author, body, DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "HarnessHub-mention-attention-" + Guid.NewGuid().ToString("N"));
    private static void CleanupDir(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { } }
    private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame); }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }
    private sealed class NullChannel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }

    private sealed class RecordingFlasher : ITaskbarFlasher
    {
        public List<(Window Window, uint Count)> Flashes { get; } = [];
        public List<Window> Stops { get; } = [];

        public bool Flash(Window window, uint count)
        {
            Flashes.Add((window, count));
            return true;
        }

        public void Stop(Window window) => Stops.Add(window);

        public void Clear()
        {
            Flashes.Clear();
            Stops.Clear();
        }
    }
}
