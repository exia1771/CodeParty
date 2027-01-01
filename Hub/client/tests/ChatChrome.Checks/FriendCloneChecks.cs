using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class FriendCloneChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckSilentReceiverLeaseRenewal();
        CheckOfflineCloneReconnect();
        CheckOfflineCloneDualEntryAndHistoryAvatarParity();
        RunWindow(screenshots, windowOnly: false);
    }

    public static void RunWindow(string? screenshots, bool windowOnly = true)
    {
        if (windowOnly) SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckCloneRoleSelection();
        CheckSourceDrafts(screenshots);
        Console.WriteLine("PASS: clone source drafts, delayed previews, active membership and stale branch guard");
        var hub = new CloneHub();
        var group = new GroupViewModel("合成克隆群", "分支克隆联调测试群", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        {
            ProjectId = hub.ProjectId,
            TeamId = hub.TeamId
        };
        var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat,
            Width = 1240,
            Height = 760,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Friend clone checks"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();

        try
        {
            Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            WaitFor(() => group.Branches is { IsListLoaded: true, ViewedBranchId: { } } && group.Members.Count >= 1,
                "initial branch and base members");

            var source = group.Members.Single(m => m.AgentId == hub.SourceAgentId);
            Assert(group.CanCloneMember(source), "branch conversation did not enable clone capability on agent member");

            // 1. Timeline avatar right-click menu & MemberMenu.Build offer "克隆" for branch groups, not direct/read-only.
            var avatarButton = Descendants<Button>(chat)
                .FirstOrDefault(btn => btn.CommandParameter is MemberViewModel mm && mm.AgentId == hub.SourceAgentId && btn.ContextMenu is not null);
            Assert(avatarButton is not null, "timeline message avatar button with context menu not found");
            var avatarMenu = avatarButton!.ContextMenu!;
            avatarMenu.PlacementTarget = avatarButton;
            avatarMenu.IsOpen = true;
            Drain();
            Assert(avatarMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "克隆")),
                "avatar right-click context menu did not expose 克隆 entry");
            avatarMenu.IsOpen = false;
            Drain();

            var pillMenu = new ContextMenu { PlacementTarget = avatarButton };
            MemberMenu.Build(pillMenu, group, source, openDetail: null);
            Assert(pillMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "克隆")),
                "MemberMenu.Build did not expose 克隆 entry");

            var readOnlyGroup = new GroupViewModel("只读群检查", "只读", [Colors.SteelBlue, Colors.CadetBlue], [source], new NoOpChannel());
            readOnlyGroup.ApplyReadOnly(true, "已归档");
            var readOnlyMenu = new ContextMenu { PlacementTarget = avatarButton };
            MemberMenu.Build(readOnlyMenu, readOnlyGroup, source, openDetail: null);
            Assert(!readOnlyMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "克隆")),
                "read-only conversation wrongly offered 克隆 menu entry");

            // The actual member menu must open in this conversation, including detached chats.
            pillMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "克隆"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var cloneWindow = PopupSurface.Find<CloneFriendWindow>(window)!;
            Assert(cloneWindow is { IsOpen: true } && cloneWindow.Owner == window && Window.GetWindow(cloneWindow) == window
                && window.OwnedWindows.Count == 0, "member menu opened a separate clone window");
            var vm = (CloneFriendViewModel)cloneWindow.DataContext!;
            WaitFor(() => !vm.IsLoading && vm.CanCreate, "clone preview loaded");

            Assert(hub.PreviewCalls.Count == 1
                && hub.PreviewCalls[0].BranchId == hub.BranchA
                && hub.PreviewCalls[0].SourceMembershipId == hub.SourceMembershipId,
                "clone preview did not target viewed branch and source membership");
            Assert(vm.Name == "小岚 - 2", $"expected default name 小岚 - 2, got '{vm.Name}'");
            Assert(vm.SelectedRole?.RoleKey == "architect", $"expected branch role architect, got '{vm.SelectedRole?.RoleKey}'");
            Assert(vm.SelectedModel?.ModelId == "synthetic-pro" && vm.SelectedModel.SourceTag == "分支已选",
                "clone preview did not reflect branch-effective model override");
            Assert(vm.EffortOptions.SequenceEqual(["minimal", "low", "medium", "high", "xhigh", "max", "ultra"]),
                $"clone reasoning efforts were not ordered canonically: [{string.Join(", ", vm.EffortOptions)}]");
            Assert(vm.HasSpeedOptions
                && vm.SpeedOptions.Select(s => s.Value).SequenceEqual([ModelServiceTiers.Standard, ModelServiceTiers.Fast]),
                $"clone speed options mismatched real catalog capabilities: [{string.Join(", ", vm.SpeedOptions.Select(s => s.Value))}]");
            Assert(vm.SelectedEffort == "high" && vm.SelectedSpeed?.Value == ModelServiceTiers.Fast,
                "clone preview did not prefill reasoning effort and service tier");
            CheckCloneFields(cloneWindow, vm, screenshots);
            WaitFor(() => hub.PreviewCalls.Count == 2 && !vm.IsLoading && vm.SelectedEffort == "low",
                "model refresh discarded edits");
            Assert(Equals(cloneWindow.RoleBox.SelectedItem, vm.SelectedRole)
                && Equals(cloneWindow.ModelSettings.ModelPicker.SelectedItem, vm.SelectedModel),
                "refresh lost the selected role or model");
            Invoke(cloneWindow.ResetButton);
            Assert(vm.SelectedEffort == "high" && !vm.HasChanges, "reset did not restore the source choices");
            vm.SelectedSpeed = vm.SpeedOptions.Single(s => s.Value == ModelServiceTiers.Standard);
            Assert(vm.SelectedSpeed?.Value == ModelServiceTiers.Standard, "selecting Standard speed tier did not stick");
            Assert(vm.Prompt == "先给结构与关键边界，再动手。", "clone preview did not prefill personal prompt");
            Assert(vm.EffectivePromptSummary.Contains("系统架构师职责", StringComparison.Ordinal)
                && vm.EffectivePromptSummary.Contains("先给结构与关键边界", StringComparison.Ordinal),
                "effective prompt summary missed combined role/personal prompt");

            CaptureCloneThemes(cloneWindow, screenshots);

            // 3. Edit Name/Role/Model + clear Prompt ("" overrides/clears source preferences) -> create in branchA.
            vm.Name = "小岚 - 分支特化";
            vm.SelectedRole = vm.Roles.Single(r => r.RoleKey == "reviewer");
            vm.SelectedModel = vm.Models.Single(m => m.ModelId == "synthetic-mini");
            Assert(!vm.HasSpeedOptions && vm.SelectedSpeed is null
                && vm.EffortOptions.SequenceEqual(["low", "medium"]),
                "switching to a tierless model retained fabricated speed tiers or unsorted efforts");
            Drain();
            Assert(!cloneWindow.ModelSettings.EffortPicker.ModelSpeedButton.IsVisible &&
                cloneWindow.ModelSettings.EffortPicker.State!.Efforts.Select(option => option.Value).SequenceEqual(vm.EffortOptions),
                "model switch did not update visible speed and reasoning choices");
            vm.Prompt = "   ";
            Invoke(cloneWindow.CreateButton);
            WaitFor(() => !vm.IsCreating && vm.CreatedResult is not null, "clone creation completed");
            Drain();

            Assert(hub.CreateCalls.Count == 1, "expected 1 CreateFriendCloneAsync call");
            var createdCmd = hub.CreateCalls[0];
            Assert(createdCmd.BranchId == hub.BranchA
                && createdCmd.Name == "小岚 - 分支特化"
                && createdCmd.Role == "reviewer"
                && createdCmd.Prompt == string.Empty
                && createdCmd.Model is { ModelId: "synthetic-mini", Provider: "openai", ServiceTier: null },
                "CreateFriendCloneAsync command carried unexpected field values");

            WaitFor(() => group.Members.Any(m => m.Name == "小岚 - 分支特化"), "cloned friend visible in branch members");
            if (windowOnly)
            {
                Assert(!cloneWindow.IsVisible, "successful creation did not close the clone window");
                Console.WriteLine("PASS: clone menu, branch preview, minimum width, reasoning selection, refresh and creation");
                return;
            }
            var cloneMember = group.Members.Single(m => m.Name == "小岚 - 分支特化");
            Assert(cloneMember.IsClone && cloneMember.ScopeBranchId == hub.BranchA && cloneMember.SourceAgentId == hub.SourceAgentId,
                "cloned member lost branch/source attribution");
            Assert(cloneMember.CloneBadgeText == "分支克隆 · 待启动",
                $"unexpected initial clone badge: '{cloneMember.CloneBadgeText}'");
            Assert(group.MentionMembers.Any(m => m.AgentId == cloneMember.AgentId),
                "cloned friend missing from MentionMembers");
            Assert(group.AvatarMembers.All(m => !m.IsClone) && group.RailTipMembers.All(m => !m.IsClone)
                && group.DetailMembers.All(m => !m.IsClone) && group.MemberSummary == "1 位好友",
                "own-branch clone appeared in a persistent friend overview");

            var otherBranchClone = hub.AddServerSideClone(hub.BranchB, "另一分支的临时会话");
            var workspace = group.WorkspaceSessions!;
            // The folder/legacy extension refreshes receive the whole-project
            // member snapshot, including clones from both branches.
            workspace.ApplyMembers(hub.AllMembers);
            workspace.Extensions.UpdateMembers(hub.AllMembers);
            Assert(workspace.Members.Any(m => m.MembershipId == cloneMember.MembershipId)
                && workspace.Members.All(m => m.MembershipId != otherBranchClone.MembershipId)
                && workspace.Extensions.Members.Any(m => m.Member.MembershipId == cloneMember.MembershipId)
                && workspace.Extensions.Members.All(m => m.Member.MembershipId != otherBranchClone.MembershipId),
                "unscoped receiver refresh mixed different branches' clones");

            var resolved = group.ResolveMentions("请 @小岚 - 分支特化 先分析这个分支");
            Assert(resolved.Count == 1 && resolved[0] == cloneMember.AgentId!.Value,
                "mention resolver did not resolve newly cloned friend");

            group.Draft = "请 @小岚 - 分支特化 先分析这个分支";
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == 1, "message sent to clone");
            Assert(hub.Sends[0].BranchId == hub.BranchA
                && hub.Sends[0].Mentions?.Contains(cloneMember.AgentId!.Value) == true,
                "sent message did not carry viewed branch_id and clone mention_id");

            // 4. Clone startup progression ("pending" -> "starting" -> "ready") via real Hub SSE events
            //    ("receiver.clone_state_changed" scoped to branch_id + "project.member_added"), ignoring unrelated branches.
            var branchMemberReadsBeforeOtherEvent = hub.BranchMemberQueries.Count;
            hub.EmitCloneEvent(Guid.NewGuid(), hub.BranchB, FriendCloneStartStates.Starting, null);
            WaitFor(() => hub.LastDeliveredSeq >= hub.CurrentEventSeq, "other-branch clone event drained");
            Drain();
            Assert(hub.BranchMemberQueries.Count == branchMemberReadsBeforeOtherEvent,
                "receiver.clone_state_changed for another branch unexpectedly triggered GetBranchMembersAsync");

            hub.AdvanceCloneState(cloneMember.AgentId!.Value, FriendCloneStartStates.Starting, null);
            hub.EmitCloneEvent(cloneMember.AgentId!.Value, hub.BranchA, FriendCloneStartStates.Starting, null);
            WaitFor(() => cloneMember.CloneStartState == FriendCloneStartStates.Starting, "clone starting update");
            Assert(cloneMember.CloneBadgeText == "分支克隆 · 启动中", "starting badge mismatch");
            Assert(hub.BranchMemberQueries.Count > branchMemberReadsBeforeOtherEvent && hub.BranchMemberQueries.Last() == hub.BranchA,
                "receiver.clone_state_changed for viewed branch did not call GetBranchMembersAsync(projectId, branchId)");

            hub.AdvanceCloneState(cloneMember.AgentId!.Value, FriendCloneStartStates.Ready, null);
            hub.EmitCloneEvent(cloneMember.AgentId!.Value, hub.BranchA, FriendCloneStartStates.Ready, null);
            WaitFor(() => cloneMember.CloneStartState == FriendCloneStartStates.Ready, "clone ready update");
            Assert(cloneMember.CloneBadgeText == "分支克隆", "ready badge mismatch");

            var externalClone = hub.AddServerSideClone(hub.BranchA, "小岚 - 外部创建");
            hub.EmitMemberAddedEvent(externalClone.AgentId, externalClone.MembershipId, hub.BranchA);
            WaitFor(() => group.Members.Any(m => m.AgentId == externalClone.AgentId), "project.member_added clone arrival");

            CheckFailedCloneProfile(screenshots);

            // 5. Switch to branchB -> branchA's clone stays isolated from branchB members, @mentions, and workspace/extensions immediately.
            Pump(group.Branches!.RequestSwitchToAsync(hub.BranchB));
            WaitFor(() => group.Branches.ViewedBranchId == hub.BranchB
                && group.Members.All(m => m.ScopeBranchId != hub.BranchA),
                "branch isolation hid branchA clone in branchB");
            Assert(workspace.Members.All(m => m.MembershipId != cloneMember.MembershipId)
                && workspace.Extensions.Members.All(m => m.Member.MembershipId != cloneMember.MembershipId),
                "branch switch left stale branchA clone in workspace or extensions before reload");
            Assert(!group.MentionMembers.Any(m => m.AgentId == cloneMember.AgentId)
                && !group.ResolveMentions("@小岚 - 分支特化").Contains(cloneMember.AgentId!.Value),
                "branchB mention resolution leaked branchA clone");
            Drain();
            Assert(group.Activity.AllRows.All(row => row.Member?.AgentId != cloneMember.AgentId),
                "the activity bar kept the previous branch's clone row");
            workspace.ApplyMembers(hub.AllMembers);
            workspace.Extensions.UpdateMembers(hub.AllMembers);
            Assert(workspace.Members.All(m => m.MembershipId != cloneMember.MembershipId)
                && workspace.Members.Any(m => m.MembershipId == otherBranchClone.MembershipId)
                && workspace.Extensions.Members.All(m => m.Member.MembershipId != cloneMember.MembershipId)
                && workspace.Extensions.Members.Any(m => m.Member.MembershipId == otherBranchClone.MembershipId),
                "branch switch or later full member refresh reintroduced the old branch's clone");

            // Switch back to branchA -> clone re-appears and second clone preview skips taken "原名 - 2" -> "原名 - 3".
            Pump(group.Branches.RequestSwitchToAsync(hub.BranchA));
            WaitFor(() => group.Branches.ViewedBranchId == hub.BranchA
                && group.Members.Any(m => m.AgentId == cloneMember.AgentId),
                "branchA clone restored when returning to branchA");

            hub.ReserveName2AndForceConflict = true;
            var secondWindow = CloneFriendWindow.Open(window, group, source)!;
            var secondVm = (CloneFriendViewModel)secondWindow.DataContext!;
            WaitFor(() => !secondVm.IsLoading && secondVm.CanCreate, "second clone preview loaded");
            Assert(secondVm.Name == "小岚 - 3", $"expected next available default name 小岚 - 3, got '{secondVm.Name}'");
            secondVm.CreateCommand.Execute(null);
            WaitFor(() => !secondVm.IsCreating && secondVm.HasError, "branch conflict surface in dialog");
            Assert(secondWindow.IsVisible && secondVm.Error!.Contains("刚有变化", StringComparison.Ordinal),
                "BRANCH_CONFLICT closed dialog or lost localized message");
            secondWindow.Close();
            hub.ReserveName2AndForceConflict = false;
            CheckCloneReplacement(window, group, source, connection, hub);

            // 6. Verify branch-enabled direct conversation cloning (pinned pop-out + main direct chat), 80-char emoji names,
            //    and C09 canonical effort sorting + Standard ("default") service tier default/submission.
            CheckDirectChatCloningAndLongNames();
            CheckReasoningOrderAndStandardSpeed();
            CheckCloseFocus(window, group, source);

            Console.WriteLine("PASS: friend cloning menu entry, prefilled editable dialog, clear-prompt override, branch-scoped @mentions/send, startup state transitions, branch isolation, direct-chat branch cloning, 80-char CJK/emoji names, and next-number naming");
        }
        finally
        {
            connection.Dispose();
            window.Close();
            SetPalette("Light");
        }
    }

    private static void CheckBranchClonePlacement(Window owner, GroupViewModel group, string? screenshots)
    {
        var previous = ShellLayoutStore.Shared;
        var folder = Directory.CreateTempSubdirectory("branch-popup-");
        var store = ShellLayoutStore.Shared = new ShellLayoutStore(folder.FullName);
        var branches = group.Branches!;
        var viewed = branches.ViewedBranchId;
        static ShellLayoutStore.PopupBounds Bounds(Grid card) =>
            new(Canvas.GetLeft(card), Canvas.GetTop(card), card.Width, card.Height);
        static void Drag(PopupCardPlacement placement, Thumb handle, double dx, double dy)
        {
            Point pointer = new(30, 30);
            placement.Pointer = () => pointer;
            handle.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            pointer += new Vector(dx, dy);
            handle.RaiseEvent(new DragDeltaEventArgs(dx, dy) { RoutedEvent = Thumb.DragDeltaEvent });
            handle.RaiseEvent(new DragCompletedEventArgs(dx, dy, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Drain();
        }
        static Thumb Corner(Grid card) => card.Children.OfType<ResizeHandles>().Single().Children.OfType<Thumb>()
            .Single(edge => Equals(edge.Tag, "BottomRight"));
        try
        {
            var manager = ConversationBranchesWindow.Open(branches, group.Name, owner);
            WaitFor(() => manager.CloneButton.IsVisible && manager.Card.ActualWidth > 0, "clone entry on viewed branch");
            SaveWindow(owner, screenshots, "branch-member-list.png");
            var before = Bounds(manager.Card);
            Drag(manager.Placement, manager.DetailsMove, 18, -10);
            Drag(manager.Placement, Corner(manager.Card), -32, -24);
            var branchBounds = Bounds(manager.Card);
            Assert(branchBounds == before with { Left = before.Left + 18, Top = before.Top - 10, Width = before.Width - 32, Height = before.Height - 24 }
                && store.Current.BranchManagerPopup == branchBounds && store.Current.CloneFriendPopup is null,
                "branch move or resize persisted to the wrong preference");

            Invoke(manager.CloneButton);
            var clone = PopupSurface.Find<CloneFriendWindow>(owner)!;
            WaitFor(() => clone.DataContext is CloneFriendViewModel { CanCreate: true }, "clone overlay preview");
            Assert(manager.IsVisible && !manager.IsEnabled && clone.IsVisible && owner.OwnedWindows.Count == 0,
                "clone did not stack above the branch manager");
            var original = Bounds(clone.Card);
            Drag(clone.Placement, clone.DirectoryMove, -27, 12);
            Drag(clone.Placement, Corner(clone.Card), 44, 18);
            var cloneBounds = Bounds(clone.Card);
            Assert(cloneBounds == original with { Left = original.Left - 27, Top = original.Top + 12, Width = original.Width + 44, Height = original.Height + 18 }
                && store.Current.CloneFriendPopup == cloneBounds && store.Current.BranchManagerPopup == branchBounds,
                "clone dragged or resized the underlying manager");
            Escape(clone);
            Assert(!clone.IsOpen && manager.IsEnabled && branches.ViewedBranchId == viewed, "Escape leaked to the underlying manager");
            manager.Close();
            Pump(store.WaitForPendingSavesAsync());
            ShellLayoutStore.Shared = new ShellLayoutStore(folder.FullName);
            manager = ConversationBranchesWindow.Open(branches, group.Name, owner);
            WaitFor(() => manager.CloneButton.IsVisible && manager.Card.ActualWidth > 0, "reopened manager");
            Assert(Bounds(manager.Card) == branchBounds, "manager bounds were not restored");
            Invoke(manager.CloneButton);
            clone = PopupSurface.Find<CloneFriendWindow>(owner)!;
            WaitFor(() => clone.Card.ActualWidth > 0, "reopened clone");
            Assert(Bounds(clone.Card) == cloneBounds, "clone bounds were not restored");
            manager.Close();
            Assert(!clone.IsOpen && !branches.IsWindowOpen && PopupSurface.Find<PopupSurface>(owner) is null,
                "closing the manager left a stale child");
        }
        finally
        {
            ShellLayoutStore.Shared = previous;
            Pump(store.WaitForPendingSavesAsync());
            folder.Delete(recursive: true);
        }
    }

    private static void CheckSourceDrafts(string? screenshots)
    {
        var hub = new CloneHub();
        var peer = hub.AddFriend("Astra");
        var uncached = hub.AddFriend("小米");
        hub.AddFriend("海豚");
        var group = new GroupViewModel("来源选择检查", "", [Colors.Teal], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId, TeamId = hub.TeamId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        WaitFor(() => group.Branches?.ViewedBranchId == hub.BranchA && group.Members.Count == 4, "source choices");
        var owner = new Window { Width = 1290, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        owner.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        owner.Show();
        try
        {
            var source = group.Members.Single(member => member.AgentId == hub.SourceAgentId);
            foreach (var member in group.Members)
                member.UpdateHarness(member == source ? "Codex" : "DeepSeek", "1.0");
            CheckBranchClonePlacement(owner, group, screenshots);
            var dialog = CloneFriendWindow.Open(owner, group, source)!;
            var first = (CloneFriendViewModel)dialog.DataContext;
            WaitFor(() => first.CanCreate, "first clone preview");
            Button Source(Guid id) => Descendants<Button>(dialog.Sources).Single(button =>
                button.DataContext is MemberViewModel member && member.MembershipId == id);
            Assert(dialog.Sources.Items.Count == 4, "eligible friends were omitted from clone choices");
            Assert(dialog.NameBox.IsKeyboardFocused, "clone popup did not focus the name field");
            SaveWindow(owner, screenshots, "clone-dialog-sources.png");
            dialog.ShowPrompt.IsChecked = true;
            Drain();
            Assert(dialog.PreviewScroll.IsVisible && dialog.EditorScroll.ScrollableHeight < 1,
                "opening the inherited prompt shifted the full editor");
            SaveWindow(owner, screenshots, "clone-dialog-expanded.png");
            CheckFirstSwitch();
            dialog.ShowPrompt.IsChecked = false;

            void CheckFirstSwitch()
            {
                FrameworkElement[] fields = [dialog.NameBox, dialog.RoleBox, dialog.ModelSettings.ContentCard,
                    dialog.PromptBox, dialog.ShowPrompt, dialog.PreviewScroll];
                Rect Bounds(FrameworkElement field) => new(field.TranslatePoint(default, dialog.EditorPane), field.RenderSize);
                var before = fields.Select(Bounds).ToArray();
                var changes = new List<string>();
                var updates = 0;
                void Measure(object? sender, EventArgs args)
                {
                    for (var i = 0; i < fields.Length; i++)
                    {
                        var rect = Bounds(fields[i]);
                        if ((!fields[i].IsVisible || (before[i].TopLeft - rect.TopLeft).Length > 1
                            || (before[i].BottomRight - rect.BottomRight).Length > 1) && changes.Count < 5)
                            changes.Add($"{fields[i].Name}: {before[i]} -> {rect}");
                    }
                }
                void Changed(object sender, DependencyPropertyChangedEventArgs args) => updates++;
                var delayed = hub.HoldPreview = new(TaskCreationOptions.RunContinuationsAsynchronously);
                dialog.EditorPane.LayoutUpdated += Measure;
                dialog.EditorScroll.DataContextChanged += Changed;
                try
                {
                    var button = Source(uncached.MembershipId);
                    button.Focus();
                    Invoke(button);
                    var requested = (CloneFriendViewModel)dialog.DataContext;
                    Assert(requested.IsLoading && !dialog.NameBox.IsEnabled && !dialog.CreateButton.IsEnabled
                        && dialog.EditorScroll.DataContext == first && updates == 0 && dialog.ModelSettings.EffortPicker.IsVisible,
                        "first switch cleared the previous layout or allowed submission while loading");
                    SaveWindow(owner, screenshots, "clone-switch-loading.png");
                    Invoke(Source(hub.SourceMembershipId));
                    Invoke(button);
                    Assert(dialog.DataContext == requested && requested.IsLoading && !dialog.EditorScroll.IsEnabled,
                        "reselecting an in-flight friend did not reuse its pending preview");
                    delayed.SetResult(true);
                    WaitFor(() => requested.CanCreate && dialog.EditorScroll.IsEnabled, "first switch ready");
                    Assert(updates == 1 && changes.Count == 0 && dialog.ShowPrompt.IsChecked == true &&
                        dialog.EditorScroll.VerticalOffset == 0 && dialog.NameBox.Text == "小米 - 2" &&
                        dialog.ModelSettings.DataContext == requested && dialog.EditorScroll.DataContext == requested &&
                        !dialog.NameBox.IsKeyboardFocused && hub.PreviewCalls.Count(call => call.SourceMembershipId == uncached.MembershipId) == 1,
                        $"first switch moved fields, stole focus or rebound the editor {updates} times: {string.Join(", ", changes)}");
                    SaveWindow(owner, screenshots, "clone-switch-ready.png");
                }
                finally
                {
                    delayed.TrySetResult(true);
                    hub.HoldPreview = null;
                    dialog.EditorPane.LayoutUpdated -= Measure;
                    dialog.EditorScroll.DataContextChanged -= Changed;
                }
                Invoke(Source(hub.SourceMembershipId));
            }
            dialog.NameBox.Text = "小岚 - 草稿";
            dialog.PromptBox.Text = "来源一";
            dialog.RoleBox.SetCurrentValue(Selector.SelectedItemProperty, first.Roles.Single(role => role.IsNoRole));
            var hold = hub.HoldPreview = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(Source(peer.MembershipId));
            var second = (CloneFriendViewModel)dialog.DataContext;
            Assert(second.IsLoading && !second.CanCreate && !dialog.NameBox.IsEnabled, "editable controls leaked between sources");
            Invoke(Source(hub.SourceMembershipId));
            hold.SetResult(true);
            WaitFor(() => !second.IsLoading, "delayed clone preview");
            Assert(dialog.DataContext == first && dialog.NameBox.Text == "小岚 - 草稿" && dialog.PromptBox.Text == "来源一"
                && first.SelectedRole!.IsNoRole, "late preview overwrote another source's edits");
            Invoke(Source(peer.MembershipId));
            Assert(dialog.DataContext == second && dialog.NameBox.Text == "Astra - 2" && !second.HasChanges && second.CanCreate
                && !dialog.NameBox.CanUndo && !dialog.PromptBox.CanUndo,
                "switching back failed to use the delayed preview");
            dialog.NameBox.Text = "Astra - 草稿";
            dialog.ModelSettings.ModelPicker.SetCurrentValue(Selector.SelectedItemProperty,
                second.Models.Single(choice => choice.ModelId == "synthetic-mini"));
            Invoke(Source(hub.SourceMembershipId));
            Assert(first.SelectedModel!.ModelId == "synthetic-pro" && first.Name == "小岚 - 草稿" && first.SelectedRole!.IsNoRole,
                "source switch copied model, role or name between drafts");
            Invoke(Source(peer.MembershipId));
            Assert(second.SelectedModel!.ModelId == "synthetic-mini" && second.Name == "Astra - 草稿", "second draft was lost");
            Invoke(dialog.CreateButton);
            WaitFor(() => !dialog.IsOpen, "second source created");
            var command = hub.CreateCalls.Single();
            Assert(command.SourceMembershipId == peer.MembershipId && command.BranchId == hub.BranchA
                && command.Name == second.Name && command.Model?.ModelId == "synthetic-mini", "clone submitted another source's draft");
            dialog = CloneFriendWindow.Open(owner, group, source)!;
            var stale = (CloneFriendViewModel)dialog.DataContext;
            WaitFor(() => stale.CanCreate, "clone before branch change");
            Pump(group.Branches!.RequestSwitchToAsync(hub.BranchB));
            WaitFor(() => group.Branches.ViewedBranchId == hub.BranchB, "changed clone target");
            stale.CreateCommand.Execute(null);
            Assert(!stale.CanCreate && stale.HasError && hub.CreateCalls.Count == 1, "stale branch draft was submitted");
            Escape(dialog);
            Assert(!dialog.IsOpen, "Escape failed to dismiss the clone");
        }
        finally { owner.Close(); }
    }

    private static void CheckCloneRoleSelection()
    {
        CheckCloneRoleSelectionForSource("architect");
        CheckCloneRoleSelectionForSource(string.Empty);
        CheckCloneRoleSelectionForSource("architect", failRolesFetch: true);
        Console.WriteLine("PASS: clone role list always offers 无, keeps the source role as default, and submits an explicit empty role for 无");
    }

    private static void CheckCloneRoleSelectionForSource(string sourceRole, bool failRolesFetch = false)
    {
        var hub = new CloneHub(sourceRole: sourceRole) { FailRolesFetch = failRolesFetch };
        var group = new GroupViewModel("克隆角色选项", "", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        {
            ProjectId = hub.ProjectId,
            TeamId = hub.TeamId
        };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        WaitFor(() => group.Branches is { IsListLoaded: true, ViewedBranchId: { } } && group.Members.Count >= 1,
            "clone role check branch and source ready");

        var owner = new Window { Width = 600, Height = 500, ShowActivated = false, ShowInTaskbar = false };
        owner.Show();
        CloneFriendWindow? cloneWindow = null;
        try
        {
            var source = group.Members.Single(member => member.AgentId == hub.SourceAgentId);
            cloneWindow = CloneFriendWindow.Open(owner, group, source)!;
            var vm = (CloneFriendViewModel)cloneWindow.DataContext!;
            WaitFor(() => !vm.IsLoading && vm.CanCreate, "clone role check preview loaded");

            var expectedRoleKeys = failRolesFetch
                ? new[] { string.Empty, "architect" }
                : new[] { string.Empty, "architect", "reviewer" };
            Assert(vm.Roles.Select(role => role.RoleKey).SequenceEqual(expectedRoleKeys),
                $"unexpected clone role choices: [{string.Join(", ", vm.Roles.Select(role => role.RoleKey))}]");
            Assert(vm.Roles[0].IsNoRole && vm.Roles[0].DisplayLabel == Loc.T("Ui.0090")
                && vm.Roles.Count(role => role.IsNoRole) == 1,
                "clone role list did not offer exactly one localized 无 option first");
            if (!failRolesFetch)
            {
                Assert(vm.Roles.Any(role => role.RoleKey == "architect" && role.Prompt!.Contains("系统架构师职责", StringComparison.Ordinal))
                    && vm.Roles.Any(role => role.RoleKey == "reviewer" && role.Prompt!.Contains("并发竞争", StringComparison.Ordinal)),
                    "clone role list did not reuse the existing team roles and prompts");
            }

            var expectedSelected = sourceRole.Length == 0 ? string.Empty : sourceRole;
            Assert(vm.SelectedRole?.RoleKey == expectedSelected,
                $"wrong default clone role: expected '{expectedSelected}', got '{vm.SelectedRole?.RoleKey}'");
            Assert(vm.SelectedRole?.IsNoRole == (sourceRole.Length == 0),
                "roleless source did not select 无");
            var roleBox = (ComboBox)cloneWindow.FindName("RoleBox");
            Drain();
            Assert(roleBox.Items.Count == vm.Roles.Count && Equals(roleBox.SelectedItem, vm.SelectedRole)
                && TextSearch.GetTextPath(roleBox) == "DisplayLabel",
                "role dropdown did not bind the clone role choices and selected default");
            if (sourceRole.Length > 0)
            {
                Assert(vm.HasRolePrompt && vm.EffectivePromptSummary.Contains(vm.SelectedRole!.Prompt!, StringComparison.Ordinal),
                    "source role prompt was not kept for a friend with a role");
            }
            else
            {
                Assert(!vm.HasRolePrompt && string.IsNullOrWhiteSpace(vm.RolePromptText)
                    && !vm.EffectivePromptSummary.Contains("职责", StringComparison.Ordinal)
                    && vm.EffectivePromptSummary.Contains("先给结构与关键边界", StringComparison.Ordinal),
                    "roleless source clone kept a role prompt or blank option");
            }

            var noRole = vm.Roles.Single(role => role.IsNoRole);
            vm.SelectedRole = noRole;
            Drain();
            Assert(Equals(roleBox.SelectedItem, noRole) && !vm.HasRolePrompt && string.IsNullOrWhiteSpace(vm.RolePromptText)
                && vm.EffectivePromptSummary.Contains("先给结构与关键边界", StringComparison.Ordinal),
                "selecting 无 did not clear the role prompt from the effective prompt");

            vm.CreateCommand.Execute(null);
            WaitFor(() => !vm.IsCreating && vm.CreatedResult is not null, "clone role check created");
            var command = hub.CreateCalls.Single();
            Assert(command.Role == string.Empty,
                $"explicit 无 submitted role '{command.Role ?? "<null>"}' instead of an explicit empty key");
            WaitFor(() => group.Members.Any(member => member.AgentId == vm.CreatedResult!.AgentId),
                "roleless clone visible in branch members");
            var cloneMember = group.Members.Single(member => member.AgentId == vm.CreatedResult!.AgentId);
            Assert(cloneMember.RoleKey == string.Empty && cloneMember.Role == Loc.T("Ui.0090"),
                $"explicit 无 clone fell back to a role: key='{cloneMember.RoleKey}', label='{cloneMember.Role}'");
        }
        finally
        {
            if (cloneWindow?.IsVisible == true) cloneWindow.Close();
            owner.Close();
        }
    }

    private static void CheckCloneReplacement(Window owner, GroupViewModel group, MemberViewModel source,
        ProjectConnection connection, CloneHub hub)
    {
        FriendCloneResult Create(string expectedName)
        {
            var dialog = CloneFriendWindow.Open(owner, group, source)!;
            var model = (CloneFriendViewModel)dialog.DataContext;
            WaitFor(() => model.CanCreate, "repeated clone preview");
            Assert(model.Name == expectedName, "wrong default name after repeated creation or removal");
            model.CreateCommand.Execute(null);
            WaitFor(() => !dialog.IsVisible && model.CreatedResult is not null, "repeated clone creation");
            return model.CreatedResult!;
        }

        var first = Create("小岚 - 2");
        var removed = Create("小岚 - 3");
        var third = Create("小岚 - 4");
        Pump(connection.RefreshAsync());
        var removal = group.RemoveMemberAsync(group.Members.Single(item => item.AgentId == removed.AgentId));
        Pump(removal);
        Assert(removal.Result is null && group.MentionMembers.All(member => member.AgentId != removed.AgentId),
            "deleted clone still receives mentions while the member removal event is delayed");
        var replacement = Create(removed.Name);
        Assert(replacement.AgentId != removed.AgentId &&
            group.ResolveMentions("@小岚 - 3").SequenceEqual([replacement.AgentId]) &&
            group.ResolveMentions("@小岚 - 2").SequenceEqual([first.AgentId]) &&
            group.ResolveMentions("@小岚 - 4").SequenceEqual([third.AgentId]),
            "same-name replacement or sibling mentions routed to the wrong identity");
    }

    private static void CheckCloseFocus(Window chat, GroupViewModel group, MemberViewModel source)
    {
        using var layout = new ActivityBarLayout(group.Activity, group);
        var host = new ChatFixture(group);
        var members = ActivityOverflowWindow.Open(chat, host, group, layout);
        WaitFor(() => members.IsActive, "all-member window foreground");
        var clone = CloneFriendWindow.Open(members, group, source)!;
        var other = new Window { Width = 320, Height = 240, ShowInTaskbar = false, Title = "Synthetic unrelated window" };
        try
        {
            WaitFor(() => clone.IsKeyboardFocusWithin && members.IsActive, "clone surface in foreground all-member window");
            CancelEventHandler cancel = (_, args) => args.Cancel = true;
            clone.Closing += cancel;
            try
            {
                clone.Close();
                Assert(clone.IsKeyboardFocusWithin && clone.IsVisible, "cancelled closing moved focus away from the clone");
            }
            finally
            {
                clone.Closing -= cancel;
            }

            clone.Close();
            Assert(members.IsActive && !clone.IsOpen && !clone.IsKeyboardFocusWithin,
                "dismissed clone retained focus or deactivated its host");
            CloseToOwner(members, chat);

            members = ActivityOverflowWindow.Open(chat, host, group, layout);
            WaitFor(() => members.IsActive, "reopened all-member window foreground");
            clone = CloneFriendWindow.Open(members, group, source)!;
            WaitFor(() => clone.IsKeyboardFocusWithin && members.IsActive, "reopened clone surface foreground");
            other.Show();
            other.Activate();
            WaitFor(() => other.IsActive, "unrelated foreground window");
            clone.Close();
            members.Close();
            Assert(other.IsActive, "closing inactive owned windows took focus from the unrelated window");
        }
        finally
        {
            if (clone.IsVisible) clone.Close();
            if (members.IsVisible) members.Close();
            other.Close();
        }

        static void CloseToOwner(Window child, Window owner)
        {
            var handedOffWhileVisible = false;
            EventHandler onActivated = (_, _) => handedOffWhileVisible = child.IsVisible;
            owner.Activated += onActivated;
            try
            {
                child.Close();
                Assert(handedOffWhileVisible && owner.IsActive && !child.IsVisible,
                    $"{child.GetType().Name} did not activate its owner before closing (handoff {handedOffWhileVisible}, owner active {owner.IsActive}, child visible {child.IsVisible})");
            }
            finally
            {
                owner.Activated -= onActivated;
            }
        }

        Console.WriteLine("PASS: clone popup preserves host focus, including canceled and inactive closes");
    }

    private static void CheckReasoningOrderAndStandardSpeed()
    {
        var hub = new CloneHub { InitialEffectiveServiceTier = null };
        var group = new GroupViewModel("克隆强度与速度", "", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        {
            ProjectId = hub.ProjectId,
            TeamId = hub.TeamId
        };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        WaitFor(() => group.Branches is { IsListLoaded: true, ViewedBranchId: { } } && group.Members.Count >= 1,
            "C09 check branch and member ready");
        var owner = new Window { Width = 600, Height = 500, ShowActivated = false, ShowInTaskbar = false };
        owner.Show();
        try
        {
            var source = group.Members.Single(m => m.AgentId == hub.SourceAgentId);
            var cloneWindow = CloneFriendWindow.Open(owner, group, source)!;
            try
            {
                var vm = (CloneFriendViewModel)cloneWindow.DataContext!;
                WaitFor(() => !vm.IsLoading && vm.CanCreate, "C09 clone preview loaded");
                Assert(vm.EffortOptions.SequenceEqual(["minimal", "low", "medium", "high", "xhigh", "max", "ultra"]),
                    $"C09 effort options unsorted: [{string.Join(", ", vm.EffortOptions)}]");
                Assert(vm.SpeedOptions.Select(s => s.Value).SequenceEqual([ModelServiceTiers.Standard, ModelServiceTiers.Fast])
                    && vm.SelectedSpeed?.Value == ModelServiceTiers.Standard,
                    $"C09 did not default tier-capable model to Standard ('default'): selected='{vm.SelectedSpeed?.Value}'");

                vm.SelectedModel = vm.Models.Single(m => m.ModelId == "synthetic-turbo");
                Drain();
                Assert(vm.EffortOptions.SequenceEqual(["low", "xhigh"]),
                    $"C09 synthetic-turbo efforts unsorted: [{string.Join(", ", vm.EffortOptions)}]");
                Assert(vm.SpeedOptions.Select(s => s.Value).SequenceEqual([ModelServiceTiers.Standard, ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast])
                    && vm.SelectedSpeed?.Value == ModelServiceTiers.Standard,
                    $"C09 switching to synthetic-turbo dropped Standard ('default') or Ultrafast");

                vm.CreateCommand.Execute(null);
                WaitFor(() => !vm.IsCreating && vm.CreatedResult is not null, "C09 clone with Standard tier created");
                Assert(hub.CreateCalls.Single().Model is
                {
                    ModelId: "synthetic-turbo",
                    Provider: "openai",
                    ReasoningEffort: "low",
                    ServiceTier: ModelServiceTiers.Standard
                }, "C09 clone creation did not submit ModelServiceTiers.Standard ('default')");
            }
            finally
            {
                cloneWindow.Close();
            }
        }
        finally
        {
            owner.Close();
        }
    }

    private static void CheckSilentReceiverLeaseRenewal()
    {
        var hub = new CloneHub();
        var now = DateTimeOffset.UtcNow;
        var renewedExpiry = now.AddMinutes(5);
        hub.SetSourceReceiverLease(ReceiverStatuses.Expired, now.AddSeconds(-1));
        var group = new GroupViewModel("接收端续期", "接收端在线状态回归", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        {
            ProjectId = hub.ProjectId,
            TeamId = hub.TeamId
        };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        WaitFor(() => hub.BranchMemberQueries.Contains(hub.BranchA) && group.Members.Count == 1, "cached branch members");
        Drain();

        var source = group.Members.Single();
        Assert(source.Connection?.State == ConnectionState.Lost, "expired receiver lease should show lost");
        var branchReads = hub.BranchMemberQueries.Count;
        hub.SetSourceReceiverLease(ReceiverStatuses.Live, renewedExpiry);
        Pump(connection.RefreshAsync());
        Assert(hub.BranchMemberQueries.Count == branchReads, "silent renewal unexpectedly re-read branch members");
        Assert(source.Connection?.State == ConnectionState.Ready && source.Receiver.ExpiresAt == renewedExpiry,
            "new lease expiry from the chat snapshot was ignored when the report time was unchanged");

        hub.EmitMemberAddedEvent(hub.SourceAgentId, hub.SourceMembershipId, hub.BranchA);
        WaitFor(() => hub.BranchMemberQueries.Count > branchReads, "active lease cached with branch members");
        Drain();
        var shortenedExpiry = now.AddMinutes(1);
        hub.SetSourceReceiverLease(ReceiverStatuses.Live, shortenedExpiry);
        Pump(connection.RefreshAsync());
        Assert(source.Receiver.ExpiresAt == shortenedExpiry, "a newer, shorter lease was ignored in favor of the cached expiry");

        hub.SetSourceReceiverLease(ReceiverStatuses.Expired, shortenedExpiry);
        Pump(connection.RefreshAsync());
        Assert(source.Connection?.State == ConnectionState.Lost, "cached live lease hid the Hub's expired status");

        hub.SetSourceReceiverLease(ReceiverStatuses.Stopped, shortenedExpiry, now);
        Pump(connection.RefreshAsync());
        Assert(source.Receiver.IsStopped && source.Connection?.State == ConnectionState.NotSeen,
            "cached live lease hid a stop with the same report time");
        Console.WriteLine("PASS: branch member presence uses renewed and shortened leases and preserves genuine expiry and stop");
    }

    private static void CheckDirectChatCloningAndLongNames()
    {
        var longEmojiName = new string('中', 70) + "测🧑‍🚀";
        var hub = new CloneHub(isDirect: true, sourceName: longEmojiName);
        var group = new GroupViewModel(longEmojiName, "私聊", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        {
            ProjectId = hub.ProjectId,
            TeamId = hub.TeamId,
            IsDirect = true,
            DirectAgentId = hub.SourceAgentId,
            PinnedBranchId = hub.BranchA
        };
        var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat,
            Width = 860,
            Height = 640,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Direct branch clone check"
        };
        window.Show();
        try
        {
            Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            WaitFor(() => group.Branches is { IsListLoaded: true, ViewedBranchId: { } } && group.DirectFriend is not null,
                "direct chat branch & friend ready");

            var directFriend = group.DirectFriend!;
            Assert(group.CanCloneMember(directFriend), "branch-enabled direct conversation did not allow cloning DirectFriend");

            // Header context menu offers 克隆 even on a clean empty/branched direct chat.
            var heading = (FrameworkElement)chat.FindName("ConversationHeading");
            var headingMenu = heading.ContextMenu!;
            headingMenu.PlacementTarget = heading;
            headingMenu.IsOpen = true;
            Drain();
            Assert(headingMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "克隆")),
                "direct chat header ContextMenu did not expose 克隆 entry");
            headingMenu.IsOpen = false;
            Drain();

            // Open CloneFriendWindow and confirm NameBox.MaxLength == 80 + long CJK+emoji name preserves >64 chars cleanly.
            var cloneWindow = CloneFriendWindow.Open(window, group, directFriend)!;
            var nameBox = (TextBox)cloneWindow.FindName("NameBox");
            Assert(nameBox.MaxLength == 80, $"expected NameBox.MaxLength == 80, got {nameBox.MaxLength}");
            var vm = (CloneFriendViewModel)cloneWindow.DataContext!;
            WaitFor(() => !vm.IsLoading && vm.CanCreate, "direct clone preview loaded");
            Assert(vm.Name.Length > 64 && vm.Name.Length <= 80 && vm.Name.Contains("🧑‍🚀", StringComparison.Ordinal),
                $"long CJK/emoji default name lost characters or exceeded 80: '{vm.Name}' (len={vm.Name.Length})");
            nameBox.Text = vm.Name;
            Assert(nameBox.Text.Length > 64 && nameBox.Text == vm.Name,
                $"NameBox truncated name below 80 chars: got len={nameBox.Text.Length}");

            var expectedName = vm.Name;
            vm.CreateCommand.Execute(null);
            WaitFor(() => !vm.IsCreating && vm.CreatedResult is not null, "direct clone created");
            Drain();

            var clone = group.Members.Single(m => m.Name == expectedName);
            Assert(group.DirectFriend!.AgentId == hub.SourceAgentId, "DirectFriend drifted away from original direct friend");
            Assert(group.MentionMembers.Any(m => m.AgentId == clone.AgentId), "direct clone missing from MentionMembers");

            // Ordinary unmentioned message in direct chat goes without Mentions; @clone routes explicitly to clone.
            group.Draft = "普通私聊消息（不提及）";
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == 1, "unmentioned direct message sent");
            Assert(hub.Sends[0].BranchId == hub.BranchA && (hub.Sends[0].Mentions is null || hub.Sends[0].Mentions!.Count == 0),
                "ordinary direct chat send unexpectedly attached mentions");

            group.Draft = $"请 @{expectedName} 处理这个私聊分支";
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == 2, "clone-targeted direct message sent");
            Assert(hub.Sends[1].BranchId == hub.BranchA && hub.Sends[1].Mentions?.Contains(clone.AgentId!.Value) == true,
                "direct branch @clone send did not target clone AgentId");
        }
        finally
        {
            connection.Dispose();
            window.Close();
        }
    }

    private static void Invoke(Button button)
    {
        Drain();
        Assert(button.IsVisible && button.IsEnabled, $"unavailable button {button.Name}");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void Escape(UIElement element)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!, 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        element.RaiseEvent(args);
        Drain();
        Assert(args.Handled, "Escape escaped the clone popup");
    }

    private static void CheckCloneFields(CloneFriendWindow dialog, CloneFriendViewModel vm, string? screenshots)
    {
        var panel = dialog.ModelSettings;
        var track = panel.EffortPicker;
        var model = panel.ModelPicker;
        var refresh = panel.RefreshButton;
        var marks = track.EffortStepsList.Children.Cast<Button>().ToArray();
        Assert(dialog.Sources.Items.Cast<MemberViewModel>().Contains(vm.SourceMember)
            && dialog.SourceAvatar.Initial == vm.SourceMember.Initial && dialog.BranchScope.Text.Contains(vm.BranchTitle),
            "the clone did not reflect the source friend and branch");
        Assert(dialog.DirectoryPane.IsVisible && dialog.EditorPane.IsVisible && !dialog.BackButton.IsVisible
            && !panel.ConnectorPicker.IsVisible && !panel.InheritSpeed.IsVisible, "clone showed unexpected panes or receiver options");
        Assert(marks.Select(mark => (string)mark.Tag).SequenceEqual(vm.EffortOptions)
            && track.State!.Efforts[track.State.SelectedIndex].Value == vm.SelectedEffort
            && track.State.Speed?.Value == vm.SelectedSpeed?.Value && track.Tone is not null, "clone waveform missed branch defaults");
        Assert(dialog.RoleBox.Style == dialog.FindResource("FriendsComboBox") && model.Style == dialog.FindResource("FriendsComboBox")
            && Equals(model.SelectedItem, vm.SelectedModel), "clone dropdown styles or selection diverged from the friend profile");
        Assert(AutomationProperties.GetAcceleratorKey(dialog.CreateButton) == "Ctrl+Enter", "missing clone shortcut");
        dialog.RoleBox.IsDropDownOpen = true;
        Drain();
        Escape(dialog.RoleBox);
        Assert(!dialog.RoleBox.IsDropDownOpen && dialog.IsOpen, "Escape closed the clone behind the role picker");
        model.IsDropDownOpen = true;
        Drain();
        Escape(model);
        Assert(!model.IsDropDownOpen && dialog.IsOpen, "Escape closed the clone behind the model picker");

        var width = dialog.Card.Width;
        var height = dialog.Card.Height;
        dialog.Card.Width = 350;
        Drain();
        Assert(dialog.BackButton.IsVisible && !dialog.DirectoryPane.IsVisible && model.IsVisible
            && track.IsVisible && dialog.BranchTarget.IsVisible, "compact editor lost its controls or branch hint");
        foreach (var mark in marks)
        {
            mark.BringIntoView();
            Drain();
            var end = mark.TranslatePoint(new Point(mark.ActualWidth, mark.ActualHeight), track);
            Assert(mark.IsVisible && end.X <= track.ActualWidth + 1 && end.Y <= track.ActualHeight + 1,
                "a reasoning choice was unreachable at minimum width");
        }
        SaveWindow(dialog.Owner!, screenshots, "clone-dialog-narrow.png");
        var language = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            Assert(dialog.BranchScope.Text == Loc.F("Clone.Scope", vm.BranchTitle)
                && AutomationProperties.GetName(track) == Loc.T("Settings.0285"),
                "branch label or waveform did not follow the active language");
            SaveWindow(dialog.Owner!, screenshots, "clone-dialog-narrow-en.png");
        }
        finally { AppLocalization.Current.Apply(language); }

        Invoke(dialog.BackButton);
        Assert(dialog.DirectoryPane.IsVisible && !dialog.EditorPane.IsVisible && dialog.DirectoryClose.IsVisible,
            "compact back action did not show source choices");
        Invoke(Descendants<Button>(dialog.Sources).Single(button => button.DataContext == vm.SourceMember));
        Assert(dialog.EditorPane.IsVisible && !dialog.DirectoryPane.IsVisible, "compact source selection did not open the editor");
        dialog.Card.Width = width;
        Drain();
        dialog.NameBox.Text = "  ";
        Assert(!vm.CanCreate && vm.NameError == Loc.T("Clone.NameRequired"), "blank clone name was accepted");
        dialog.NameBox.Text = vm.SourceMember.Name;
        Assert(!vm.CanCreate && vm.NameError == Loc.T("Clone.DuplicateName"), "duplicate clone name was accepted");
        Invoke(dialog.ResetButton);
        Assert(vm.CanCreate && vm.Name == "小岚 - 2", "reset did not restore the source name");

        Invoke(dialog.ExpandPromptButton);
        dialog.ExpandedPromptBox.Text = "取消修改";
        Escape(dialog.ExpandedPromptBox);
        Assert(!dialog.PromptSheet.IsVisible && !vm.HasChanges, "cancelled prompt edit leaked into the draft");
        Invoke(dialog.ExpandPromptButton);
        var examples = string.Join("\r\n", Enumerable.Range(1, 100).Select(i =>
            $"第 {i} 项检查，先确认当前分支和目标好友，再核对角色、模型和个人偏好。记录操作步骤、预期结果和实际结果。"));
        dialog.ExpandedPromptBox.Text = examples[..3950];
        Invoke(dialog.ApplyPromptButton);
        Assert(vm.Prompt.Length == 3950 && dialog.PromptBox.MaxLength == 4000, "expanded prompt did not apply locally");
        ((IToggleProvider)new ToggleButtonAutomationPeer(dialog.ShowPrompt).GetPattern(PatternInterface.Toggle)!).Toggle();
        Drain();
        Assert(dialog.PreviewScroll.IsVisible && dialog.PreviewScroll.ScrollableHeight > 0
            && dialog.EditorScroll.ScrollableHeight < 1, $"long effective prompt scrolled the form ({dialog.EditorScroll.ScrollableHeight})");
        dialog.PreviewScroll.ScrollToEnd();
        Drain();
        Assert(dialog.PreviewScroll.VerticalOffset > 0 && dialog.EditorScroll.VerticalOffset == 0, "effective prompt lacks independent scroll");
        SaveWindow(dialog.Owner!, screenshots, "clone-dialog-prompt.png");
        dialog.Card.Height = 336;
        Drain();
        Assert(dialog.EditorScroll.ScrollableHeight > 0 && dialog.PreviewScroll.ViewportHeight > 20
            && dialog.CreateButton.IsVisible, "short host clipped the prompt or the create action");
        dialog.Card.Height = height;
        dialog.ShowPrompt.IsChecked = false;
        Invoke(dialog.ResetButton);
        Invoke(track.ModelSpeedButton);
        Assert(vm.SelectedSpeed?.Value == ModelServiceTiers.Standard, "clicking the speed pill did not update clone speed");
        Invoke(marks.Single(mark => (string)mark.Tag == "low"));
        Assert(vm.SelectedEffort == "low" && refresh.Command == vm.RefreshCommand && refresh.Content is HubIcon { Kind: "Refresh" }
            && !string.IsNullOrEmpty(AutomationProperties.GetName(refresh)), "waveform or model refresh action is unavailable");
        Invoke(refresh);
    }

    private static void CaptureCloneThemes(CloneFriendWindow dialog, string? screenshots)
    {
        if (screenshots is null) return;
        foreach (var (palette, fileName) in new[]
        {
            ("Light", "clone-dialog-light.png"),
            ("Dark", "clone-dialog-dark.png"),
            ("HighContrast", "clone-dialog-highcontrast.png")
        })
        {
            SetPalette(palette);
            dialog.UpdateLayout();
            Drain();
            SaveWindow(dialog, screenshots, fileName);
        }
        SetPalette("Light");
    }

    private static void CheckOfflineCloneReconnect()
    {
        foreach (var supported in new[] { false, true })
        {
            var hub = new CloneHub(entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = false, EventStream = true, FriendClones = true, FriendCloneReconnect = supported
            });
            var fence = new ReceiverWorkspaceView
            {
                BranchId = hub.BranchA, Generation = 4, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 0, State = "failed"
            };
            var clone = hub.AddOfflineClone(fence);
            hub.SetSourceReceiverLease(ReceiverStatuses.Expired, DateTimeOffset.UtcNow.AddMinutes(-1));
            var group = new GroupViewModel("分支重连", "", [Colors.Teal], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId, TeamId = hub.TeamId };
            using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            Pump(connection.StartAsync());
            var chat = new ChatView { DataContext = new ChatFixture(group) };
            var window = new Window { Content = chat, Width = 480, Height = 680, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
                WaitFor(() => group.Members.Any(m => m.AgentId == clone.AgentId), "offline clone loaded");
                var workspace = group.WorkspaceSessions!;
                var member = group.Members.Single(m => m.AgentId == clone.AgentId);
                var source = group.Members.Single(m => m.AgentId == hub.SourceAgentId);
                Assert(!MemberSessionAction.For(group, source).CanRetryResume, "offline ordinary member could reconnect");
                var avatar = Descendants<Button>(chat).First(b => b.CommandParameter is MemberViewModel author
                    && author.AgentId == clone.AgentId && b.ContextMenu is not null);
                var menu = avatar.ContextMenu!;
                menu.PlacementTarget = avatar;
                menu.IsOpen = true;
                Drain();
                var retry = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, MemberSessionAction.RetryResumeTitle));
                Assert(retry.IsEnabled == supported && !menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, MemberSessionAction.Title)).IsEnabled,
                    "offline clone bypassed Hub capability or offered a fresh session");
                if (supported) retry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.IsOpen = false;
                if (!supported)
                {
                    Assert(!MemberSessionAction.For(group, member).RetryResume() && hub.SessionRequests.Count == 0,
                        "legacy Hub received an offline clone request");
                    continue;
                }
                WaitFor(() => !workspace.IsBusy && hub.SessionRequests.Count == 1, "offline clone request");
                var request = hub.SessionRequests.Single();
                Assert(request.MembershipId == clone.MembershipId && request.BranchId == hub.BranchA
                    && request.ExpectedGeneration == fence.Generation && request.ExpectedRequestId == fence.RequestId
                    && request.ResumeBranchSession == true && !request.ChangeWorkspace, "wrong clone or branch session fence");
                Drain();
                Assert(!member.Receiver.IsLive && workspace.Error is null
                    && chat.FindName("BarSessionFeedback") is TextBlock { IsVisible: true } feedback
                    && feedback.Text.Contains("已申请重新启动"), "reconnect acceptance did not show pending feedback");
                hub.AdvanceCloneState(clone.AgentId, FriendCloneStartStates.Starting, null);
                hub.EmitCloneEvent(clone.AgentId, hub.BranchA, FriendCloneStartStates.Starting, null);
                WaitFor(() => member.CloneStartState == FriendCloneStartStates.Starting, "reconnect starting receipt");
                hub.AdvanceCloneState(clone.AgentId, FriendCloneStartStates.Failed, "合成失败");
                hub.EmitCloneEvent(clone.AgentId, hub.BranchA, FriendCloneStartStates.Failed, "合成失败");
                WaitFor(() => member.CloneStartState == FriendCloneStartStates.Failed
                    && workspace.ActionableFeedbackText?.Contains("合成失败") == true, "reconnect failure receipt");
                var entry = workspace.Members.Single(item => item.MembershipId == clone.MembershipId);
                entry.Update(entry.Member with { Receiver = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Starting, Activity = ReceiverActivities.Idle,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
                } });
                Assert(!MemberSessionAction.For(group, member).CanRetryResume,
                    "online clone starting a native session bypassed the normal availability checks");
                Pump(group.Branches!.RequestSwitchToAsync(hub.BranchB));
                Assert(!MemberSessionAction.For(group, member).RetryResume() && hub.SessionRequests.Count == 1,
                    "another branch could restart the clone");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS: offline clone avatar reconnect, old Hub gate, request fence, pending feedback and branch isolation");
    }

    private static void CheckOfflineCloneDualEntryAndHistoryAvatarParity()
    {
        foreach (var supported in new[] { false, true })
        {
            var hub = new CloneHub(entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = false, EventStream = true, FriendClones = true, FriendCloneReconnect = supported
            });
            var fence1 = new ReceiverWorkspaceView
            {
                BranchId = hub.BranchB, Generation = 7, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 0, State = "failed"
            };
            var clone = hub.AddOfflineCloneOnBranch(hub.BranchB, "分身", fence1);
            var departedAgentId = Guid.NewGuid();
            var sameNameOtherAgentId = Guid.NewGuid();
            hub.AddBranchMessage(hub.BranchB, departedAgentId, "已退群好友", "历史消息来自已退群成员。");
            hub.AddBranchMessage(hub.BranchB, sameNameOtherAgentId, clone.Name, "历史消息来自同名但不同 AgentId 的非成员。");
            hub.SetSourceReceiverLease(ReceiverStatuses.Expired, DateTimeOffset.UtcNow.AddMinutes(-1));

            var group = new GroupViewModel("双入口校验", "", [Colors.Teal], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId, TeamId = hub.TeamId };
            using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            Pump(connection.StartAsync());

            var fixture = new ChatFixture(group);
            var chat = new ChatView { DataContext = fixture };
            var overflow = new ActivityOverflowView { Host = fixture, FillsHost = true, ShowsClose = false, Width = 340 };
            var layout = new DockPanel();
            DockPanel.SetDock(overflow, Dock.Right);
            layout.Children.Add(overflow);
            layout.Children.Add(chat);
            var window = new Window { Content = layout, Width = 960, Height = 680, ShowActivated = false, ShowInTaskbar = false };
            overflow.FallbackHostWindow = window;
            window.Show();
            try
            {
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
                WaitFor(() => group.Branches is { IsListLoaded: true, ViewedBranchId: var b } && b == hub.BranchA,
                    "initial branch A ready");

                // Hold snapshot & branch members across the switch to BranchB so ReloadForBranchAsync builds
                // the timeline BEFORE ApplyRuntime runs — producing genuine ContractMapping.Stranger avatars.
                var holdRuntime = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                hub.HoldRuntimeReads = holdRuntime;
                var switchTask = group.Branches!.RequestSwitchToAsync(hub.BranchB);
                WaitFor(() => Descendants<Button>(chat).Any(b => b.CommandParameter is MemberViewModel author
                    && author.AgentId == clone.AgentId && author.MembershipId is null && b.ContextMenu is not null),
                    "BranchB timeline rendered with Stranger clone avatar");
                holdRuntime.SetResult(true);
                hub.HoldRuntimeReads = null;
                Pump(switchTask);
                WaitFor(() => group.Members.Any(m => m.AgentId == clone.AgentId)
                    && group.WorkspaceSessions!.Members.Any(m => m.MembershipId == clone.MembershipId)
                    && Descendants<Button>(overflow).Any(b => b.Name == "OverflowWho"
                        && b.DataContext is ActivityRowViewModel { Member.AgentId: var id } && id == clone.AgentId),
                    "BranchB members and member list loaded");

                var cloneAvatar = Descendants<Button>(chat).First(b => b.CommandParameter is MemberViewModel author
                    && author.AgentId == clone.AgentId && b.ContextMenu is not null);
                var stranger = (MemberViewModel)cloneAvatar.CommandParameter!;
                Assert(stranger.AvatarRef is not null && stranger.AvatarRef == clone.AvatarRef,
                    "historical clone avatar did not follow late branch members");
                Assert(stranger.MembershipId is null && !group.Members.Contains(stranger),
                    "test fixture did not exercise a ContractMapping.Stranger historical avatar");

                var listTarget = Descendants<Button>(overflow).First(b => b.Name == "OverflowWho"
                    && b.DataContext is ActivityRowViewModel { Member.AgentId: var id } && id == clone.AgentId);

                MenuItem[] OpenAndRead(Button target, out ContextMenu opened)
                {
                    opened = target.ContextMenu!;
                    opened.PlacementTarget = target;
                    opened.IsOpen = true;
                    Drain();
                    return opened.Items.OfType<MenuItem>().ToArray();
                }

                var avatarItems = OpenAndRead(cloneAvatar, out var avatarMenu);
                var avatarRetry = avatarItems.Single(i => Equals(i.Header, MemberSessionAction.RetryResumeTitle));
                var avatarRestart = avatarItems.Single(i => Equals(i.Header, MemberSessionAction.Title));
                var avatarRetryEnabled = avatarRetry.IsEnabled;
                var avatarRetryTip = avatarRetry.ToolTip as string;
                var avatarRestartEnabled = avatarRestart.IsEnabled;
                var avatarRestartTip = avatarRestart.ToolTip as string;
                Assert(!avatarItems.Any(i => Equals(i.Header, Loc.T("Member.0564"))
                    || Equals(i.Header, Loc.T("Chat.0345"))
                    || Equals(i.Header, Loc.T("Preview.0266"))),
                    "chat avatar context menu still exposed removed details/model/browser-sites items");
                avatarMenu.IsOpen = false;
                Drain();

                var listItems = OpenAndRead(listTarget, out var listMenu);
                var listRetry = listItems.Single(i => Equals(i.Header, MemberSessionAction.RetryResumeTitle));
                var listRestart = listItems.Single(i => Equals(i.Header, MemberSessionAction.Title));
                var listRetryEnabled = listRetry.IsEnabled;
                var listRetryTip = listRetry.ToolTip as string;
                var listRestartEnabled = listRestart.IsEnabled;
                var listRestartTip = listRestart.ToolTip as string;
                Assert(!listItems.Any(i => Equals(i.Header, Loc.T("Member.0564"))
                    || Equals(i.Header, Loc.T("Chat.0345"))
                    || Equals(i.Header, Loc.T("Preview.0266"))),
                    "member list context menu still exposed removed details/model/browser-sites items");
                listMenu.IsOpen = false;
                Drain();

                Assert(avatarRetryEnabled == supported && listRetryEnabled == supported
                    && string.Equals(avatarRetryTip, listRetryTip, StringComparison.Ordinal),
                    $"retry-resume mismatch between chat avatar and member list (supported={supported}): avatar=({avatarRetryEnabled}, '{avatarRetryTip}'), list=({listRetryEnabled}, '{listRetryTip}')");
                Assert(string.Equals(avatarRetryTip, Loc.T(supported ? "Work.CloneReconnect" : "Work.CloneReconnectUnavailable"), StringComparison.Ordinal),
                    $"unexpected retry-resume tooltip for supported={supported}: '{avatarRetryTip}'");
                Assert(!avatarRestartEnabled && !listRestartEnabled
                    && string.Equals(avatarRestartTip, listRestartTip, StringComparison.Ordinal),
                    "restart mismatch between chat avatar and member list");

                // Model selection moved out of the right-click menu; the composer model picker entry
                // still resolves and selects the exact branch clone for both Stranger and live instances.
                var liveClone = group.Members.Single(m => m.AgentId == clone.AgentId);
                Assert(group.GetMemberModelPicker(stranger) is { MembershipId: var strangerMid } && strangerMid == clone.MembershipId,
                    "Stranger clone no longer resolved to the branch clone model picker");
                chat.OpenModelPickerPopup(stranger);
                Drain();
                WaitFor(() => chat.ModelPickerView is not null, "composer model picker for Stranger clone");
                Assert(chat.ModelPickerPopupModel?.SelectedMember?.Member.AgentId == clone.AgentId
                    && chat.ModelPickerPopupModel?.SelectedMember?.Picker.MembershipId == clone.MembershipId,
                    "composer model picker did not select the branch clone from Stranger");
                chat.CloseModelPickerPopup(restoreFocus: false);
                Drain();

                chat.OpenModelPickerPopup(liveClone);
                Drain();
                WaitFor(() => chat.ModelPickerView is not null, "composer model picker for live clone");
                Assert(chat.ModelPickerPopupModel?.SelectedMember?.Member.AgentId == clone.AgentId
                    && chat.ModelPickerPopupModel?.SelectedMember?.Picker.MembershipId == clone.MembershipId,
                    "composer model picker did not select the branch clone from live member");
                chat.CloseModelPickerPopup(restoreFocus: false);
                Drain();

                // Departed friend and same-name non-member avatars must never alias onto the current branch clone.
                foreach (var nonMemberId in new[] { departedAgentId, sameNameOtherAgentId })
                {
                    var otherAvatar = Descendants<Button>(chat).First(b => b.CommandParameter is MemberViewModel author
                        && author.AgentId == nonMemberId && b.ContextMenu is not null);
                    Assert(((MemberViewModel)otherAvatar.CommandParameter!).AvatarRef is null,
                        "departed or same-name non-member inherited a clone avatar");
                    var items = OpenAndRead(otherAvatar, out var otherMenu);
                    var retryItem = items.Single(i => Equals(i.Header, MemberSessionAction.RetryResumeTitle));
                    Assert(!retryItem.IsEnabled
                        && !items.Any(i => Equals(i.Header, Loc.T("Chat.0345")))
                        && !items.Any(i => Equals(i.Header, Loc.T("Member.0567"))),
                        "departed or same-name non-member avatar aliased onto an active branch member");
                    otherMenu.IsOpen = false;
                    Drain();
                }

                if (!supported)
                {
                    Assert(!MemberSessionAction.For(group, stranger).RetryResume() && hub.SessionRequests.Count == 0,
                        "old Hub received an offline clone reconnect request from Stranger avatar");
                }
                else
                {
                    // Trigger retry-resume from Stranger chat avatar.
                    OpenAndRead(cloneAvatar, out avatarMenu);
                    avatarMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, MemberSessionAction.RetryResumeTitle))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    avatarMenu.IsOpen = false;
                    WaitFor(() => !group.WorkspaceSessions!.IsBusy && hub.SessionRequests.Count == 1,
                        "reconnect request from Stranger chat avatar");
                    var req1 = hub.SessionRequests[0];
                    Assert(req1.MembershipId == clone.MembershipId && req1.BranchId == hub.BranchB
                        && req1.ExpectedGeneration == fence1.Generation && req1.ExpectedRequestId == fence1.RequestId
                        && req1.ResumeBranchSession == true && !req1.ChangeWorkspace,
                        "Stranger chat avatar sent wrong branch/member/fence on retry-resume");
                    Drain();
                    Assert(chat.FindName("BarSessionFeedback") is TextBlock { IsVisible: true } chatFeedback
                        && chatFeedback.Text.Contains("已申请重新启动", StringComparison.Ordinal),
                        "Stranger chat avatar retry-resume did not show BarSessionFeedback");

                    // Reset workspace to a fresh failure fence and trigger retry-resume from member list.
                    var fence2 = new ReceiverWorkspaceView
                    {
                        BranchId = hub.BranchB, Generation = 11, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 0, State = "failed"
                    };
                    hub.SetCloneWorkspace(clone.AgentId, fence2);
                    Pump(connection.RefreshAsync());
                    OpenAndRead(listTarget, out listMenu);
                    listMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, MemberSessionAction.RetryResumeTitle))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    listMenu.IsOpen = false;
                    WaitFor(() => !group.WorkspaceSessions!.IsBusy && hub.SessionRequests.Count == 2,
                        "reconnect request from member list");
                    var req2 = hub.SessionRequests[1];
                    Assert(req2.MembershipId == clone.MembershipId && req2.BranchId == hub.BranchB
                        && req2.ExpectedGeneration == fence2.Generation && req2.ExpectedRequestId == fence2.RequestId
                        && req2.ResumeBranchSession == true && !req2.ChangeWorkspace,
                        "member list sent wrong branch/member/fence on retry-resume");
                }

                // Switch back to BranchA: BranchB's clone must no longer be actionable via either Stranger or live object.
                Pump(group.Branches!.RequestSwitchToAsync(hub.BranchA));
                Assert(!MemberSessionAction.For(group, stranger).CanRetryResume
                    && group.GetMemberModelPicker(stranger) is null,
                    "BranchB clone remained actionable after switching to BranchA");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS: offline clone dual-entry (Stranger chat avatar + member list), model menu parity, old Hub gate, departed/same-name isolation and branch switch isolation");
    }

    private static void CheckFailedCloneProfile(string? screenshots)
    {
        var failed = new MemberViewModel("阿澈 - 2", "developer", Colors.Crimson, Colors.DarkRed, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            ScopeBranchId = Guid.NewGuid(),
            SourceAgentId = Guid.NewGuid(),
            CloneStartState = FriendCloneStartStates.Failed,
            CloneStartDetail = "接收端工作区初始化超时"
        };
        var profile = new FriendProfileView { DataContext = new FailedCloneHost(failed) };
        var win = new Window { Content = profile, Width = 640, Height = 460, ShowActivated = false, ShowInTaskbar = false };
        win.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        win.Show();
        try
        {
            Drain();
            Assert(Descendants<TextBlock>(profile).Any(tb => tb.Text == "分支克隆 · 启动失败" && tb.IsVisible),
                "failed clone badge missing from FriendProfileView");
            Assert(Descendants<TextBlock>(profile).Any(tb => tb.Text == "接收端工作区初始化超时" && tb.IsVisible),
                "failed clone start detail missing from FriendProfileView");
            if (screenshots is not null) SaveWindow(win, screenshots, "clone-profile-failed.png");
        }
        finally
        {
            win.Close();
        }
    }

    private sealed class FailedCloneHost(MemberViewModel selected)
    {
        public MemberViewModel? SelectedFriend => selected;
        public System.Windows.Input.ICommand OpenFriendsCommand { get; } = new NoOpCommand();
        public System.Windows.Input.ICommand OpenDirectChatCommand { get; } = new NoOpCommand();
        public System.Windows.Input.ICommand OpenEditFriendCommand { get; } = new NoOpCommand();
        public System.Windows.Input.ICommand OpenAccessSetupCommand { get; } = new NoOpCommand();
    }

    private sealed class NoOpCommand : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
    }

    private sealed class NoOpChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    private sealed class CloneHub
    {
        public readonly Guid TeamId = Guid.NewGuid();
        public readonly Guid ProjectId = Guid.NewGuid();
        public readonly Guid BranchA = Guid.NewGuid();
        public readonly Guid BranchB = Guid.NewGuid();
        public readonly Guid SourceAgentId = Guid.NewGuid();
        public readonly Guid SourceMembershipId = Guid.NewGuid();
        public readonly Guid ConnectorId = Guid.NewGuid();

        public readonly List<FriendClonePreviewQuery> PreviewCalls = [];
        public readonly List<CreateFriendCloneCommand> CreateCalls = [];
        public readonly List<SendMessageCommand> Sends = [];
        public readonly List<RequestReceiverSessionCommand> SessionRequests = [];
        public readonly List<Guid> BranchMemberQueries = [];
        public long CurrentEventSeq => Interlocked.Read(ref eventSeq);
        public long LastDeliveredSeq { get; private set; }
        public bool ReserveName2AndForceConflict;
        public TaskCompletionSource<bool>? HoldRuntimeReads;
        public TaskCompletionSource<bool>? HoldPreview;

        public MemberView AddFriend(string name)
        {
            var friend = baseMembers[0] with { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), Name = name };
            baseMembers.Add(friend);
            return friend;
        }

        private long branchRevision = 3;
        private long eventSeq = 10;
        private readonly List<MemberView> baseMembers = [];
        private readonly List<MemberView> cloneMembers = [];
        public IReadOnlyList<MemberView> AllMembers => baseMembers.Concat(cloneMembers).ToArray();
        private readonly Dictionary<Guid, List<MessageView>> branchMessages = [];
        private readonly System.Threading.Channels.Channel<ProjectEventView> events =
            System.Threading.Channels.Channel.CreateUnbounded<ProjectEventView>();

        public ServiceGateway Gateway { get; }
        private readonly bool isDirectHub;
        private readonly string sourceDisplayName;

        public bool FailRolesFetch;
        private readonly string sourceRole;

        public CloneHub(bool isDirect = false, string sourceName = "小岚", MetaEntriesView? entries = null, string sourceRole = "architect")
        {
            isDirectHub = isDirect;
            sourceDisplayName = sourceName;
            this.sourceRole = sourceRole;
            var now = DateTimeOffset.UtcNow;
            baseMembers.Add(new MemberView
            {
                AgentId = SourceAgentId,
                MembershipId = SourceMembershipId,
                ParticipationConnectorId = ConnectorId,
                ParticipationState = "ready",
                Name = sourceDisplayName,
                Role = sourceRole,
                RoleDisplayName = RoleDisplayName(sourceRole),
                Responsibilities = "先给结构与关键边界，再动手。",
                Permissions = ["files.read", "commands.run"],
                Archived = false,
                Version = 2,
                ActiveConnectorCount = 1,
                ActiveRunCount = 0,
                ShowThoughts = true,
                Receiver = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Idle,
                    ReceiverInstanceId = Guid.NewGuid(),
                    ReportedAt = now,
                    ExpiresAt = now.AddMinutes(5)
                }
            });

            branchMessages[BranchA] =
            [
                new MessageView
                {
                    MessageId = Guid.NewGuid(),
                    ProjectId = ProjectId,
                    ThreadId = Guid.NewGuid(),
                    BranchId = BranchA,
                    AuthorPrincipalId = SourceAgentId.ToString("N"),
                    AuthorAgentId = SourceAgentId,
                    AuthorName = "小岚",
                    Kind = "text",
                    Body = "我在分支 A 已完成结构初稿，可以克隆我来做对比方案。",
                    Mentions = [],
                    CreatedAt = now.AddMinutes(-5)
                }
            ];
            branchMessages[BranchB] =
            [
                new MessageView
                {
                    MessageId = Guid.NewGuid(),
                    ProjectId = ProjectId,
                    ThreadId = Guid.NewGuid(),
                    BranchId = BranchB,
                    AuthorPrincipalId = "user",
                    Kind = "text",
                    Body = "这是分支 B 的独立上下文。",
                    Mentions = [],
                    CreatedAt = now.AddMinutes(-2)
                }
            ];

            var queries = SearchChecksProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetSnapshotAsync) => GetSnapshotAsync(),
                nameof(IQueryService.GetMessagesAsync) => Task.FromResult(Page(BranchA)),
                nameof(IQueryService.GetBranchMessagesAsync) => Task.FromResult(Page((Guid)args![1]!)),
                nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(BranchesView()),
                nameof(IQueryService.GetBranchMembersAsync) => QueryBranchMembersAsync((Guid)args![1]!),
                nameof(IQueryService.GetMembersAsync) => Task.FromResult(new MembersResult { Members = AllMembers }),
                nameof(IQueryService.GetFriendClonePreviewAsync) => BuildPreviewAsync((FriendClonePreviewQuery)args![1]!),
                _ => throw new NotSupportedException(method.Name)
            });

            var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetFriendClonePreviewAsync) => BuildPreviewAsync((FriendClonePreviewQuery)args![1]!),
                nameof(IAdminService.CreateFriendCloneAsync) => Task.FromResult(CreateClone((CreateFriendCloneCommand)args![1]!)),
                nameof(IAdminService.RequestReceiverSessionAsync) => Task.FromResult(RequestSession((RequestReceiverSessionCommand)args![1]!)),
                nameof(IAdminService.RemoveProjectMemberAsync) => Task.FromResult(RemoveClone((Guid)args![1]!)),
                nameof(IAdminService.SetAgentProjectAccessAsync) => Task.FromResult(new CommandResult<OkResult>
                {
                    RequestId = "revoke", CommandId = Guid.NewGuid(), Data = new OkResult { Ok = true }
                }),
                nameof(IAdminService.GetTeamRolesAsync) => FailRolesFetch
                    ? Task.FromException<TeamRolesResult>(new InvalidOperationException("roles unavailable"))
                    : Task.FromResult(RolesResult()),
                nameof(IAdminService.GetRouteModelSettingsAsync) => Task.FromResult(ModelSettings((Guid)args![1]!, (Guid?)args[2])),
                nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView
                {
                    ProjectId = ProjectId,
                    UnsupportedMembershipIds = [],
                    Items = []
                }),
                nameof(IAdminService.GetBranchPermissionSettingsAsync) => Task.FromResult(new BranchPermissionSettingsView
                {
                    BranchId = (Guid)args![1]!,
                    DefaultPermissionMode = "default",
                    Version = 1,
                    FollowerCount = 0,
                    OverrideCount = 0,
                    UnavailableCount = 0,
                    Members = []
                }),
                nameof(IAdminService.GetReceiverWorkAsync) => Task.FromResult(new ReceiverWorkListView { ProjectId = ProjectId, Items = [] }),
                nameof(IAdminService.SetForegroundBranchesAsync) => Task.CompletedTask,
                _ => throw new NotSupportedException(method.Name)
            });

            var commands = SearchChecksProxy.Make<ICommandService>((method, args) => method.Name switch
            {
                nameof(ICommandService.SendMessageAsync) => Task.FromResult(RecordSend((SendMessageCommand)args![1]!)),
                nameof(ICommandService.CreateFriendCloneAsync) => Task.FromResult(CreateClone((CreateFriendCloneCommand)args![1]!)),
                _ => throw new NotSupportedException(method.Name)
            });

            var stream = SearchChecksProxy.Make<IEventStreamService>((_, args) =>
                ReadEvents((long)args![1]!, (CancellationToken)args[2]!));

            Gateway = new ServiceGateway(queries, commands, admin, stream, entries: entries);
        }

        public MemberView AddOfflineClone(ReceiverWorkspaceView workspace)
        {
            var clone = AddServerSideClone(BranchA, "分身") with { Workspace = workspace, CloneStartState = FriendCloneStartStates.Ready };
            cloneMembers[^1] = clone;
            branchMessages[BranchA][0] = branchMessages[BranchA][0] with
            {
                AuthorAgentId = clone.AgentId, AuthorPrincipalId = clone.AgentId.ToString("N"), AuthorName = clone.Name
            };
            return clone;
        }

        public MemberView AddOfflineCloneOnBranch(Guid branchId, string name, ReceiverWorkspaceView workspace)
        {
            var clone = AddServerSideClone(branchId, name) with
            {
                Workspace = workspace, CloneStartState = FriendCloneStartStates.Ready,
                AvatarRef = "avatar:0123456789abcdef0123456789abcdef.png"
            };
            cloneMembers[^1] = clone;
            AddBranchMessage(branchId, clone.AgentId, clone.Name, "离线分身在此分支留下的历史回复。");
            return clone;
        }

        public void AddBranchMessage(Guid branchId, Guid authorAgentId, string authorName, string body)
        {
            var id = Guid.NewGuid();
            branchMessages[branchId].Add(new MessageView
            {
                MessageId = id,
                ProjectId = ProjectId,
                ThreadId = id,
                BranchId = branchId,
                AuthorPrincipalId = authorAgentId.ToString("N"),
                AuthorAgentId = authorAgentId,
                AuthorName = authorName,
                Kind = "text",
                Body = body,
                Mentions = [],
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-30 + branchMessages[branchId].Count)
            });
        }

        public void SetCloneWorkspace(Guid cloneAgentId, ReceiverWorkspaceView workspace)
        {
            var idx = cloneMembers.FindIndex(m => m.AgentId == cloneAgentId);
            if (idx < 0) return;
            cloneMembers[idx] = cloneMembers[idx] with { Workspace = workspace };
        }

        private async Task<ProjectSnapshotView> GetSnapshotAsync()
        {
            if (HoldRuntimeReads is { } gate) await gate.Task;
            return Snapshot();
        }

        private async Task<MembersResult> QueryBranchMembersAsync(Guid branchId)
        {
            if (HoldRuntimeReads is { } gate) await gate.Task;
            return QueryBranchMembers(branchId);
        }

        private CommandResult<ReceiverWorkspaceView> RequestSession(RequestReceiverSessionCommand command)
        {
            SessionRequests.Add(command);
            var previous = cloneMembers.Single();
            var pending = previous.Workspace! with { State = "pending", Generation = previous.Workspace!.Generation + 1, RequestId = Guid.NewGuid() };
            cloneMembers[0] = previous with { Workspace = pending };
            return new() { CommandId = Guid.NewGuid(), RequestId = "reconnect", Data = pending };
        }

        public void SetSourceReceiverLease(string status, DateTimeOffset expiresAt, DateTimeOffset? stoppedAt = null)
        {
            var source = baseMembers[0];
            baseMembers[0] = source with { Receiver = source.Receiver! with { Status = status, ExpiresAt = expiresAt, StoppedAt = stoppedAt } };
        }

        public void AdvanceCloneState(Guid cloneAgentId, string startState, string? detail)
        {
            var idx = cloneMembers.FindIndex(m => m.AgentId == cloneAgentId);
            if (idx < 0) return;
            var current = cloneMembers[idx];
            cloneMembers[idx] = current with
            {
                Version = current.Version + 1,
                CloneStartState = startState,
                CloneStartDetail = detail
            };
        }

        private MembersResult QueryBranchMembers(Guid branchId)
        {
            BranchMemberQueries.Add(branchId);
            return new MembersResult { Members = MembersForBranch(branchId) };
        }

        public MemberView AddServerSideClone(Guid branchId, string name)
        {
            var member = new MemberView
            {
                AgentId = Guid.NewGuid(),
                MembershipId = Guid.NewGuid(),
                ParticipationConnectorId = Guid.NewGuid(),
                Name = name,
                Role = "developer",
                Responsibilities = string.Empty,
                Permissions = [],
                Archived = false,
                Version = 1,
                ActiveRunCount = 0,
                ScopeBranchId = branchId,
                SourceAgentId = SourceAgentId,
                CloneStartState = FriendCloneStartStates.Starting,
                ShowThoughts = true
            };
            cloneMembers.Add(member);
            return member;
        }

        public void EmitMemberAddedEvent(Guid agentId, Guid membershipId, Guid branchId)
        {
            var payload = JsonSerializer.Serialize(new
            {
                agent_id = agentId,
                membership_id = membershipId,
                branch_id = branchId
            });
            events.Writer.TryWrite(new ProjectEventView
            {
                Seq = Interlocked.Increment(ref eventSeq),
                EventId = Guid.NewGuid(),
                ProjectId = ProjectId,
                Type = "project.member_added",
                EntityId = agentId,
                Payload = JsonDocument.Parse(payload).RootElement.Clone(),
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        public void EmitCloneEvent(Guid cloneAgentId, Guid branchId, string startState, string? startDetail)
        {
            var member = cloneMembers.FirstOrDefault(m => m.AgentId == cloneAgentId);
            var payload = JsonSerializer.Serialize(new
            {
                project_id = ProjectId,
                agent_id = cloneAgentId,
                membership_id = member?.MembershipId ?? Guid.NewGuid(),
                branch_id = branchId,
                start_state = startState,
                start_detail = startDetail
            });
            events.Writer.TryWrite(new ProjectEventView
            {
                Seq = Interlocked.Increment(ref eventSeq),
                EventId = Guid.NewGuid(),
                ProjectId = ProjectId,
                Type = "receiver.clone_state_changed",
                EntityId = cloneAgentId,
                Payload = JsonDocument.Parse(payload).RootElement.Clone(),
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        private async Task<FriendClonePreviewView> BuildPreviewAsync(FriendClonePreviewQuery query)
        {
            PreviewCalls.Add(query);
            if (HoldPreview is { } hold) await hold.Task;
            var source = AllMembers.Single(member => member.MembershipId == query.SourceMembershipId);
            var sourceDisplayName = source.Name;
            var existingNames = MembersForBranch(query.BranchId).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            if (ReserveName2AndForceConflict) existingNames.Add($"{sourceDisplayName} - 2");
            var nextNum = 2;
            while (existingNames.Contains($"{sourceDisplayName} - {nextNum}")) nextNum++;
            var suffix = $" - {nextNum}";
            var budget = 80 - suffix.Length;
            var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(sourceDisplayName);
            var sb = new System.Text.StringBuilder();
            while (enumerator.MoveNext())
            {
                var element = enumerator.GetTextElement();
                if (sb.Length + element.Length > budget) break;
                sb.Append(element);
            }
            var defaultName = sb.ToString() + suffix;

            return new FriendClonePreviewView
            {
                SourceAgentId = source.AgentId,
                SourceName = sourceDisplayName,
                DefaultName = defaultName,
                Role = sourceRole,
                RoleDisplayName = RoleDisplayName(sourceRole),
                RolePrompt = RolePrompt(sourceRole),
                AgentPreferences = "先给结构与关键边界，再动手。",
                EffectivePrompt = RolePrompt(sourceRole) is { Length: > 0 } rolePrompt
                    ? rolePrompt + "\n\n先给结构与关键边界，再动手。"
                    : "先给结构与关键边界，再动手。",
                PromptOverrideAllowed = true,
                Permissions = ["files.read", "commands.run"],
                ShowThoughts = true,
                Model = new RouteModelEffectiveSelection
                {
                    Source = RouteModelSources.Override,
                    Provider = "openai",
                    ModelId = "synthetic-pro",
                    ReasoningEffort = "high",
                    ServiceTier = InitialEffectiveServiceTier
                },
                NameAvailable = true,
                Warnings = []
            };
        }

        private CommandResult<OkResult> RemoveClone(Guid agentId)
        {
            Assert(cloneMembers.RemoveAll(item => item.AgentId == agentId) == 1, "missing clone to remove");
            return new() { RequestId = "remove", CommandId = Guid.NewGuid(), Data = new OkResult { Ok = true } };
        }

        private CommandResult<FriendCloneResult> CreateClone(CreateFriendCloneCommand command)
        {
            CreateCalls.Add(command);
            if (ReserveName2AndForceConflict)
                throw new HarnessHubBusinessException(BusinessErrorCodes.BranchConflict, "分支刚发生了更新");

            var agentId = Guid.NewGuid();
            var membershipId = Guid.NewGuid();
            var cloneName = string.IsNullOrWhiteSpace(command.Name) ? "小岚 - 2" : command.Name.Trim();
            var role = command.Role ?? sourceRole;
            var sourceId = AllMembers.Single(member => member.MembershipId == command.SourceMembershipId).AgentId;
            var member = new MemberView
            {
                AgentId = agentId,
                MembershipId = membershipId,
                ParticipationConnectorId = ConnectorId,
                ParticipationState = "pending",
                Name = cloneName,
                Role = role,
                RoleDisplayName = RoleDisplayName(role),
                Responsibilities = command.Prompt ?? string.Empty,
                Permissions = ["files.read", "commands.run"],
                Archived = false,
                Version = 1,
                ActiveRunCount = 0,
                ScopeBranchId = command.BranchId,
                SourceAgentId = sourceId,
                CloneStartState = FriendCloneStartStates.Pending,
                ShowThoughts = true
            };
            cloneMembers.Add(member);

            return new CommandResult<FriendCloneResult>
            {
                RequestId = "clone-create",
                CommandId = Guid.NewGuid(),
                Data = new FriendCloneResult
                {
                    AgentId = agentId,
                    MembershipId = membershipId,
                    ConnectorId = ConnectorId,
                    Name = cloneName,
                    ScopeBranchId = command.BranchId,
                    SourceAgentId = sourceId,
                    StartState = FriendCloneStartStates.Pending
                }
            };
        }

        private IReadOnlyList<MemberView> MembersForBranch(Guid branchId) =>
            baseMembers.Concat(cloneMembers.Where(m => m.ScopeBranchId == branchId)).ToArray();

        private TeamRolesResult RolesResult()
        {
            var now = DateTimeOffset.UtcNow;
            return new TeamRolesResult
            {
                Roles =
                [
                    new TeamRoleView
                    {
                        RoleKey = "architect",
                        DisplayName = "系统架构师",
                        Prompt = "系统架构师职责：输出模块边界、状态机与契约约束。",
                        Permissions = ["files.read", "commands.run"],
                        AgentCount = 1,
                        HolderCount = 1,
                        Version = 1,
                        CreatedAt = now,
                        UpdatedAt = now
                    },
                    new TeamRoleView
                    {
                        RoleKey = "reviewer",
                        DisplayName = "代码审查",
                        Prompt = "重点检查并发竞争、空状态与测试遗漏。",
                        Permissions = ["files.read"],
                        AgentCount = 0,
                        HolderCount = 0,
                        Version = 1,
                        CreatedAt = now,
                        UpdatedAt = now
                    }
                ]
            };
        }

        private static string? RoleDisplayName(string role) => role switch
        {
            "architect" => "系统架构师",
            "reviewer" => "代码审查",
            _ => null
        };

        private static string? RolePrompt(string role) => role switch
        {
            "architect" => "系统架构师职责：输出模块边界、状态机与契约约束。",
            "reviewer" => "重点检查并发竞争、空状态与测试遗漏。",
            _ => null
        };

        public string? InitialEffectiveServiceTier { get; set; } = ModelServiceTiers.Fast;

        private RouteModelSettingsView ModelSettings(Guid membershipId, Guid? branchId) => new()
        {
            ProjectId = ProjectId,
            MembershipId = membershipId,
            BranchId = branchId,
            AgentId = AllMembers.Single(member => member.MembershipId == membershipId).AgentId,
            ConnectorId = ConnectorId,
            Supported = true,
            Online = true,
            RouteRevision = 1,
            Catalog = new ReceiverModelCatalog
            {
                Version = "clone-check-v1",
                Models =
                [
                    new ReceiverModelOption
                    {
                        Provider = "openai",
                        ModelId = "synthetic-pro",
                        ReasoningEfforts = ["high", "low", "max", "medium", "ultra", "xhigh", "minimal"],
                        ServiceTiers = [ModelServiceTiers.Fast]
                    },
                    new ReceiverModelOption
                    {
                        Provider = "openai",
                        ModelId = "synthetic-turbo",
                        ReasoningEfforts = ["xhigh", "low"],
                        ServiceTiers = [ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast]
                    },
                    new ReceiverModelOption
                    {
                        Provider = "openai",
                        ModelId = "synthetic-mini",
                        ReasoningEfforts = ["medium", "low"],
                        ServiceTiers = []
                    }
                ]
            },
            Effective = new RouteModelEffectiveSelection
            {
                Source = RouteModelSources.Override,
                Provider = "openai",
                ModelId = "synthetic-pro",
                ReasoningEffort = "high",
                ServiceTier = InitialEffectiveServiceTier
            }
        };

        private CommandResult<Guid> RecordSend(SendMessageCommand command)
        {
            Sends.Add(command);
            var id = Guid.NewGuid();
            var branch = command.BranchId ?? BranchA;
            branchMessages[branch].Add(new MessageView
            {
                MessageId = id,
                ProjectId = ProjectId,
                ThreadId = id,
                BranchId = branch,
                AuthorPrincipalId = "user",
                Kind = "text",
                Body = command.Body,
                Mentions = command.Mentions ?? [],
                CreatedAt = DateTimeOffset.UtcNow
            });
            return new CommandResult<Guid> { RequestId = "send-clone-check", CommandId = Guid.NewGuid(), Data = id };
        }

        private ProjectSnapshotView Snapshot()
        {
            var now = DateTimeOffset.UtcNow;
            return new ProjectSnapshotView
            {
                Project = new ProjectView
                {
                    ProjectId = ProjectId,
                    TeamId = TeamId,
                    Name = isDirectHub ? sourceDisplayName : "合成克隆群",
                    ConversationKind = isDirectHub ? ConversationKinds.Direct : ConversationKinds.Group,
                    DirectAgentId = isDirectHub ? SourceAgentId : null,
                    DispatchPaused = false,
                    Version = 1,
                    CreatedAt = now.AddDays(-1),
                    ActiveBranchId = BranchA,
                    BranchRevision = branchRevision
                },
                Members = AllMembers,
                RecentMessages = branchMessages[BranchA],
                Tasks = [],
                ActiveRuns = [],
                Usage = new UsageSummaryView
                {
                    Scope = UsageScopes.Project,
                    ScopeId = ProjectId,
                    InputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                    OutputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                    TotalTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                    CostByCurrency = []
                },
                EventCursor = eventSeq,
                GeneratedAt = now
            };
        }

        private ConversationBranchesView BranchesView()
        {
            var now = DateTimeOffset.UtcNow;
            return new ConversationBranchesView
            {
                ProjectId = ProjectId,
                ActiveBranchId = BranchA,
                BranchRevision = branchRevision,
                Branches =
                [
                    new ConversationBranchView
                    {
                        BranchId = BranchA,
                        ProjectId = ProjectId,
                        Ordinal = 1,
                        Title = "实验分支 A",
                        TitleIsCustom = true,
                        IsActive = true,
                        MessageCount = branchMessages[BranchA].Count,
                        CreatedAt = now.AddHours(-2),
                        LastActiveAt = now.AddMinutes(-1),
                        Version = 1
                    },
                    new ConversationBranchView
                    {
                        BranchId = BranchB,
                        ProjectId = ProjectId,
                        Ordinal = 2,
                        Title = "实验分支 B",
                        TitleIsCustom = true,
                        IsActive = false,
                        MessageCount = branchMessages[BranchB].Count,
                        CreatedAt = now.AddHours(-1),
                        LastActiveAt = now.AddMinutes(-3),
                        Version = 1
                    }
                ]
            };
        }

        private PageResult<MessageView> Page(Guid branchId) => new()
        {
            Items = branchMessages.TryGetValue(branchId, out var list) ? list.ToArray() : []
        };

        private async IAsyncEnumerable<ProjectEventView> ReadEvents(long after,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var ev in events.Reader.ReadAllAsync(cancellationToken))
            {
                LastDeliveredSeq = ev.Seq;
                if (ev.Seq > after) yield return ev;
            }
        }
    }

    private static void SetPalette(string palette)
    {
        var uri = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml");
        var dicts = Application.Current.Resources.MergedDictionaries;
        var existing = dicts.FirstOrDefault(d => d.Source is not null
            && d.Source.OriginalString.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase));
        var next = new ResourceDictionary { Source = uri };
        if (existing is not null)
            dicts[dicts.IndexOf(existing)] = next;
        else
            dicts.Add(next);
        Drain();
    }

    private static void SaveWindow(FrameworkElement window, string? folder, string name)
    {
        if (folder is null || window.ActualWidth < 1 || window.ActualHeight < 1) return;
        Directory.CreateDirectory(folder);
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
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
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("timed out waiting for " + what);
            Drain();
            Thread.Sleep(10);
        }
        Drain();
    }

    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("task did not complete");
            Drain();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
