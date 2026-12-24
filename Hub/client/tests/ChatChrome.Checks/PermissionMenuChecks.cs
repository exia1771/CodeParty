using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts.Receivers;

/// <summary>Synthetic common-only permission UI; no real receiver or permissions are changed.</summary>
internal static partial class ConversationBranchChecks
{
    public static void RunPermissionMenu(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckLivePermissionMenu(screenshots);
        CheckLegacyPermissionMenu(screenshots);
        CheckPermissionSelection(screenshots);
    }

    private static void CheckLivePermissionMenu(string? screenshots)
    {
        const string write = ReceiverPermissionModes.WorkspaceWrite, full = ReceiverPermissionModes.FullAccess;
        using var hub = new BranchHub();
        hub.Foreground.Add(hub.B1);
        hub.SetLivePermission("小岚", write, full, BranchPermissionStates.Pending, 4);
        hub.SetLivePermission("阿澈", full, write, BranchPermissionStates.Applying, 7);
        hub.SetLivePermission("老周", write, full, BranchPermissionStates.Deferred, 2, readBack: write);
        hub.SetLivePermission("木木", full, write, BranchPermissionStates.Failed, 9, readBack: full, error: "native_unconfirmed");
        hub.SetActivity("小岚", ReceiverActivities.Responding);
        hub.SetPermissionSession("小岚", closed: false, confirmed: true);
        var data = hub.Policy(hub.B1).Members.Select(member => member with
        {
            OverridePermissionMode = member.AgentName is "阿澈" or "木木" ? write : null,
            FollowsSession = member.AgentName is not ("阿澈" or "木木"),
            EffectivePermissionMode = member.AgentName is "阿澈" or "木木" ? write : full,
            Workspace = member.AgentName == "青禾" ? null : hub.BaseWorkspace(member.AgentName),
            HasNativeSession = member.AgentName != "青禾", IsOnline = member.AgentName != "青禾",
            LiveChangeAvailable = member.AgentName != "青禾",
            State = member.AgentName switch { "小岚" => BranchPermissionStates.Pending, "阿澈" => BranchPermissionStates.Applying,
                "老周" => BranchPermissionStates.Deferred, "木木" => BranchPermissionStates.Failed, _ => BranchPermissionStates.Unavailable },
            ReasonCode = member.AgentName == "青禾" ? "receiver_offline" : member.AgentName == "木木" ? "native_unconfirmed" : null
        }).ToArray();
        hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { DefaultPermissionMode = full, Version = 40,
            FollowerCount = 3, OverrideCount = 2, UnavailableCount = 1, Members = data };
        var group = new GroupViewModel("合成共同权限群", "固定测试", [Colors.CadetBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId };

        // A pending first read must still expose precisely the two disabled modes, and never invent an applied count.
        var firstRead = new TaskCompletionSource<BranchPermissionSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.PolicyReadOverride = _ => firstRead.Task;
        using (var unread = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, group))
        {
            unread.ApplyProject(hub.B1, 0);
            CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(unread.PermissionSettings), enabled: false);
        }
        hub.PolicyReadOverride = null;
        firstRead.SetResult(hub.Policy(hub.B1));

        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var overview = new OverviewPanel { DataContext = host };
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        content.Children.Add(chat); content.Children.Add(overview); Grid.SetColumn(overview, 1);
        var window = new Window { Content = content, Width = 1300, Height = 760, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic simplified common permissions" };
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var branches = group.Branches!;
            var model = branches.PermissionSettings;
            var permissions = (Button)chat.FindName("SessionPermissionsButton");
            var tracked = new HashSet<ContextMenu>();
            var pending = new HashSet<ContextMenu>();
            void Track(ContextMenu opened)
            {
                if (tracked.Add(opened))
                {
                    opened.Opened += (_, _) => pending.Add(opened);
                    opened.Closed += (_, _) => { if (!opened.IsOpen) pending.Remove(opened); };
                }
                pending.Add(opened);
            }
            ContextMenu CommonMenu()
            {
                if (permissions.ContextMenu is { } old) old.IsOpen = false;
                Invoke(permissions);
                WaitFor(() => permissions.ContextMenu is { IsOpen: true }, "common permissions menu");
                var opened = permissions.ContextMenu!;
                Track(opened);
                CheckTwoPermissionModes(opened, enabled: true);
                return opened;
            }
            var menu = CommonMenu();
            Assert(AutomationProperties.GetName(menu) == "会话共同权限", "common menu lost its accessible scope");
            var selected = PermissionChoice(menu, "完全权限");
            Assert(selected.IsChecked && selected.FontWeight == FontWeights.SemiBold
                && Equals(selected.Foreground, selected.FindResource("Brush.AccentStrong")), "saved common mode has no visible selection");
            selected.Focus();
            System.Windows.Input.FocusManager.SetFocusedElement(menu, selected);
            Pump(model.RefreshAsync());
            Assert(ReferenceEquals(PermissionChoice(menu, "完全权限"), selected)
                && ReferenceEquals(System.Windows.Input.FocusManager.GetFocusedElement(menu), selected), "identical polling replaced the focused mode choice");
            var attach = (Button)chat.FindName("AttachFileButton");
            Assert(permissions is { IsVisible: true, Content: HubIcon { Kind: "Shield" } }
                && !Descendants<TextBlock>(permissions).Any() && permissions.RenderSize == attach.RenderSize
                && permissions.ActualWidth == permissions.ActualHeight,
                "toolbar shield must occupy one square icon slot without a numeric badge");
            var problemHeader = (StackPanel)selected.Header;
            var marker = problemHeader.Children.OfType<Border>().Single();
            var problem = marker.ToolTip as string;
            Assert(problem is not null && problem.Contains("木木：接入端尚未确认权限", StringComparison.Ordinal)
                && problem.Contains("青禾：接入端离线", StringComparison.Ordinal)
                && new[] { "小岚", "阿澈", "老周" }.All(name => !problem.Contains(name, StringComparison.Ordinal)),
                "mode warning lost concrete problems or included normal in-progress members");
            Assert(marker.Child is TextBlock { Text: "!" } mark && Equals(mark.Foreground, mark.FindResource("Brush.Danger"))
                && model.ProblemFor(write)?.Contains("青禾：接入端离线", StringComparison.Ordinal) == true
                && model.ProblemFor(write)?.Contains("木木", StringComparison.Ordinal) != true,
                "red exclamation was missing or an unselected mode inherited another mode's native failure");
            SaveElement(permissions, screenshots, "permission-policy-button.png");
            SaveElement(menu, screenshots, "permission-policy-common.png");
            var tip = new ToolTip { Content = problem, PlacementTarget = marker, IsOpen = true };
            Drain(); SaveElement(tip, screenshots, "permission-policy-problem.png"); tip.IsOpen = false;
            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Members = data.Select(member => member with
                { State = BranchPermissionStates.NextSession, ReasonCode = "session_closed" }).ToArray() };
            Pump(model.RefreshAsync());
            Assert(PermissionChoice(menu, "完全权限").Header is string && model.ProblemFor(full) is null,
                "normal next-session application was marked as a permission problem");
            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Members = data };
            Pump(model.RefreshAsync());
            menu.IsOpen = false;

            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Members = data.Select(member => member.AgentName == "青禾"
                ? member with { State = BranchPermissionStates.Unavailable, ReasonCode = "session_permissions_unsupported" } : member).ToArray() };
            Pump(model.RefreshAsync());
            CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(model), enabled: true);
            Assert(model.ProblemFor(write)?.Contains("青禾", StringComparison.Ordinal) == true
                && model.ProblemFor(full)?.Contains("青禾", StringComparison.Ordinal) == true,
                "mixed-capability policy disabled eligible peers or hid unsupported names on the unselected mode");
            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Members = data.Select(member => member.AgentName == "青禾"
                ? member with { State = BranchPermissionStates.NextSession, ReasonCode = "live_permissions_unsupported" } : member).ToArray() };
            Pump(model.RefreshAsync());
            Assert(model.ProblemFor(write)?.Contains("青禾：接入端不支持原位切换权限，下次开启生效", StringComparison.Ordinal) == true
                && model.ProblemFor(full)?.Contains("青禾：接入端不支持原位切换权限，下次开启生效", StringComparison.Ordinal) == true,
                "session-only member was omitted from either permission choice's scope explanation");
            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Members = data };
            Pump(model.RefreshAsync());

            Button? WorkingAvatar() => Descendants<Button>(overview).FirstOrDefault(button =>
                button is { Name: "OverflowWho", IsVisible: true,
                    DataContext: ActivityRowViewModel { Member.Name: "小岚" } });
            WaitFor(() => WorkingAvatar() is not null, "working member avatar");
            Assert(chat.FindName("MembersDock") is null, "the retired independent member dock is still mounted");
            CheckMemberMenu(WorkingAvatar()!);

            void CheckMemberMenu(Button target)
            {
                var memberMenu = target.ContextMenu!;
                memberMenu.PlacementTarget = target; memberMenu.IsOpen = true; Track(memberMenu); Drain();
                var rows = memberMenu.Items.OfType<MenuItem>().ToArray();
                var headers = string.Join(" | ", rows.Select(item => item.Header is TextBlock text ? text.Text : item.Header?.ToString() ?? "<null>"));
                Assert(!rows.Any(item => Equals(item.Header, "查看详情") || Equals(item.Header, "模型与思考级别") || Equals(item.Header, "授权浏览站点"))
                    && rows.Any(item => Equals(item.Header, MemberSessionAction.Title))
                    && rows.All(item => !Equals(item.Header, "权限") && !Equals(item.Header, "跟随会话设置")),
                    $"avatar retained removed/personal actions or lost its existing actions: target={target.Name}, headers=[{headers}]");
                memberMenu.IsOpen = false;
            }
            WaitFor(() => pending.Count == 0, "actual menu Closed callbacks");
            Assert(!model.IsPolling, "closed common/menu-only member actions retained permission polling");

            menu = CommonMenu();
            Click(PermissionChoice(menu, "工作区可写"));
            WaitFor(() => hub.DefaultPolicyWrites.Count == 1 && !model.IsSubmitting, "unified common save");
            Assert(hub.DefaultPolicyWrites[0].Command is { BranchId: var branch, ExpectedVersion: 40, PermissionMode: write, ResetMemberOverrides: true } && branch == hub.B1
                && model.Settings!.Members.All(member => member.FollowsSession && member.OverridePermissionMode is null && member.EffectivePermissionMode == write)
                && model.Settings.OverrideCount == 0 && model.Settings.FollowerCount == data.Length, "common choice did not reset all historical overrides with captured branch/version");
            menu.IsOpen = false;
            menu = CommonMenu();
            Assert(PermissionChoice(menu, "工作区可写").IsChecked && PermissionChoice(menu, "工作区可写").IsEnabled, "current common mode cannot explicitly retry application");
            Click(PermissionChoice(menu, "工作区可写"));
            WaitFor(() => hub.DefaultPolicyWrites.Count == 2 && !model.IsSubmitting, "same-mode unified retry");
            menu.IsOpen = false;

            var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.HoldPolicyWrite = hold;
            var heldVersion = model.Settings!.Version;
            var beforeHold = hub.DefaultPolicyWrites.Count;
            var first = model.SelectAsync(hub.B1, heldVersion, null, full, "synthetic-held-common");
            WaitFor(() => hub.DefaultPolicyWrites.Count == beforeHold + 1, "held common command");
            Pump(model.SelectAsync(hub.B1, heldVersion, null, full, "synthetic-double-common"));
            CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(model), enabled: false);
            Assert(hub.DefaultPolicyWrites.Count == beforeHold + 1, "double click duplicated the common write");
            hold.SetResult(true); hub.HoldPolicyWrite = null; Pump(first);

            var unknownVersion = model.Settings!.Version;
            hub.LoseNextPolicyReply = true;
            Pump(model.SelectAsync(hub.B1, unknownVersion, null, write, "synthetic-unknown-original"));
            Assert(model.Error is not null && model.Settings!.DefaultPermissionMode == write
                && model.ErrorText?.StartsWith("上次保存结果未确认：", StringComparison.Ordinal) == true, "lost response was treated as confirmed success or categorically unsaved");
            Assert(model.ProblemFor(write)?.Contains("上次保存结果未确认", StringComparison.Ordinal) == true,
                "unknown command outcome disappeared from its permission warning");
            var unknownError = model.Error;
            Pump(model.RefreshAsync());
            Assert(model.Error == unknownError, "successful polling acknowledged an unresolved command");
            hub.PolicyReadOverride = _ => Task.FromException<BranchPermissionSettingsView>(new System.IO.IOException("Synthetic read failure"));
            Pump(model.RefreshAsync());
            Assert(model.Error == unknownError, "read failure replaced the unresolved command outcome");
            hub.PolicyReadOverride = null; Pump(model.RefreshAsync());
            Assert(model.Error == unknownError, "recovered polling acknowledged a command without its response");
            CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(model), enabled: true); // Errors never add menu rows.
            var applied = hub.AppliedPolicyWrites;
            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Version = hub.Policy(hub.B1).Version + 1 };
            Pump(model.RefreshAsync());
            var newestVersion = model.Settings!.Version;
            Pump(model.SelectAsync(hub.B1, unknownVersion, null, write, "synthetic-unknown-new-render"));
            Assert(hub.DefaultPolicyWrites[^1].Key == hub.DefaultPolicyWrites[^2].Key && hub.AppliedPolicyWrites == applied && model.Settings!.Version == newestVersion,
                "unknown-outcome retry changed its key, duplicated a write or downgraded state");

            var conflictVersion = model.Settings!.Version;
            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Version = conflictVersion + 1 };
            var appliedBeforeConflict = hub.AppliedPolicyWrites;
            Pump(model.SelectAsync(hub.B1, conflictVersion, null, full, "synthetic-common-conflict"));
            Assert(hub.DefaultPolicyWrites[^1].Command.ExpectedVersion == conflictVersion && hub.AppliedPolicyWrites == appliedBeforeConflict
                && model.ErrorText?.StartsWith("上次保存失败：", StringComparison.Ordinal) == true, "server CAS conflict was retried or lost its confirmed-failure status");
            group.ApplyReadOnly(true, "固定只读检查");
            var readOnlyCount = hub.DefaultPolicyWrites.Count;
            CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(model), enabled: false);
            Pump(model.SelectAsync(hub.B1, model.Settings!.Version, null, full, "synthetic-read-only"));
            Assert(!model.CanEdit && hub.DefaultPolicyWrites.Count == readOnlyCount, "read-only conversation sent a common policy write");
            group.ApplyReadOnly(false, null);

            var staleChoice = PermissionChoice(PermissionMenu.BuildSessionMenu(model), "完全权限");
            hub.PermissionPolicies[hub.B1] = hub.Policy(hub.B1) with { Version = model.Settings!.Version + 1 };
            Pump(model.RefreshAsync());
            var countBeforeStale = hub.DefaultPolicyWrites.Count;
            Click(staleChoice);
            Assert(hub.DefaultPolicyWrites.Count == countBeforeStale && model.Error?.Contains("设置已变化", StringComparison.Ordinal) == true, "old menu substituted the latest policy version");
            var alternate = new GroupViewModel("另一个合成群", "固定切群检查", [Colors.Teal], [], new ProjectMessageChannel(hub.Gateway, Guid.NewGuid())) { ProjectId = Guid.NewGuid() };
            menu = CommonMenu();
            var oldGroupChoice = PermissionChoice(menu, "完全权限");
            host.SelectedGroup = alternate;
            Assert(!menu.IsOpen, "common selector stayed open after host group changed");
            Click(oldGroupChoice); Drain();
            Assert(!model.IsSubmitting && model.CanEdit && hub.DefaultPolicyWrites.Count == countBeforeStale, "old selector retained authority over a cached background group");
            host.SelectedGroup = group; Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));

            var oldRead = new TaskCompletionSource<BranchPermissionSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.PolicyReadOverride = branch => branch == hub.B1 ? oldRead.Task : Task.FromResult(hub.Policy(branch));
            var reading = model.RefreshAsync();
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && !group.IsHistoryLoading, "branch changed during policy read");
            oldRead.SetResult(hub.Policy(hub.B1)); Pump(reading); hub.PolicyReadOverride = null;
            Pump(model.RefreshAsync());
            Assert(model.Settings?.BranchId == hub.B2, "late policy read restored another branch");
            Click(staleChoice);
            Assert(hub.DefaultPolicyWrites.Count == countBeforeStale, "old branch choice sent a command into the new view");
            hub.UnsupportedPolicy = true; Pump(model.RefreshAsync());
            CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(model), enabled: false);
            Assert(model.Settings is null && !model.CanEdit  && model.ReadError?.Contains("不支持", StringComparison.Ordinal) == true,
                "older Hub retained editable stale policy or invented enabled receipts");
            Assert(hub.MemberPolicyWrites.Count == 0 && hub.PermissionRequests.Count == 0 && hub.SessionRequests.Count == 0,
                "common-only UI used personal/native permission commands or reopened sessions");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: exactly two common permission modes, no personal entries, reset overrides, mode problem markers/tooltips, captured CAS/idempotency, scope/error/poll guards and no reopen");
    }

    private static void CheckTwoPermissionModes(ItemsControl menu, bool enabled)
    {
        Assert(menu.Items.Count == 2 && menu.Items.OfType<MenuItem>().Select(PermissionLabel).SequenceEqual(new[] { "工作区可写", "完全权限" })
            && menu.Items.OfType<MenuItem>().All(item => item.Items.Count == 0 && item.IsEnabled == enabled), "permission menu is not exactly the two flat modes in its current enabled state");
    }
    private static string? PermissionLabel(MenuItem item) => item.Header is StackPanel panel ? panel.Tag as string : item.Header as string;
    private static MenuItem PermissionChoice(ItemsControl menu, string label) => menu.Items.OfType<MenuItem>().Single(item => PermissionLabel(item) == label);
    private static void Click(MenuItem choice) => choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
}
