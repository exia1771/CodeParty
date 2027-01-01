using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

/// <summary>
/// Real-window checks for "全部设置 → 角色管理" and deleted-role handling in EditFriendDialog:
/// 1. Removes "几位好友在用" usage text and in-use delete restrictions even when AgentCount > 0.
/// 2. Places "删除角色" to the right of "编辑" on the same card header row, aligned across wide (920)
///    and narrow (560) widths, zh-CN / en-US, Light / Dark.
/// 3. Popup delete confirmation works while collapsed, is mutually exclusive across cards, surfaces
///    server errors cleanly, deletes roles with AgentCount > 0, and marks open RoleEditWindows gone.
/// 4. Expanded card shows only the prompt without any bottom delete section or usage warning.
/// 5. EditFriendDialog keeps a deleted role cleanly displayed as retained without clearing it on name edits.
/// </summary>
internal static class RoleManagementChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckRoleManagementPage(screenshots);
        CheckEditFriendWithDeletedRole();
        Console.WriteLine("PASS: role management header delete button (right of edit), no usage counts/in-use restriction, in-window delete confirmation, narrow/locale/theme layout, and deleted-role EditFriend retention");
    }

    private static void CheckRoleManagementPage(string? screenshots)
    {
        var originalChoice = AppLocalization.Current.Choice;
        var originalSystem = AppLocalization.Current.SystemCulture;
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-role-mgmt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var teamId = Guid.NewGuid();
        var roles = new List<TeamRoleView>
        {
            new()
            {
                RoleKey = "custom-11111111",
                DisplayName = "测试/审查/任务规划",
                Prompt = "你只需要负责测试/审查和任务规划，具体的任务实现交给其他好友就行。允许开 Sub Agent 进行审查/测试等任务，节省自己的上下文。",
                Permissions = ["messages.send", "runs.execute"],
                AgentCount = 2,
                HolderCount = 3,
                Version = 1,
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
            },
            new()
            {
                RoleKey = "custom-22222222",
                DisplayName = "文档整理",
                Prompt = string.Empty,
                Permissions = ["messages.send", "runs.execute"],
                AgentCount = 0,
                HolderCount = 0,
                Version = 1,
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            }
        };

        var deleteCalls = new List<string>();
        Exception? nextDeleteError = null;

        var queries = SearchChecksProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams = [new TeamView { TeamId = teamId, Name = "Role Check Team", CreatedAt = DateTimeOffset.UtcNow }]
            }),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult { Agents = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = roles.ToArray() }),
            nameof(IAdminService.UpdateTeamRoleAsync) => Task.FromException<CommandResult<TeamRoleView>>(
                new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "synthetic update conflict")),
            nameof(IAdminService.DeleteTeamRoleAsync) => HandleDelete((string)args![1]!),
            _ => throw new NotSupportedException(method.Name)
        });

        Task<CommandResult<OkResult>> HandleDelete(string key)
        {
            deleteCalls.Add(key);
            if (nextDeleteError is { } err)
            {
                nextDeleteError = null;
                return Task.FromException<CommandResult<OkResult>>(err);
            }

            roles.RemoveAll(r => r.RoleKey == key);
            return Task.FromResult(new CommandResult<OkResult>
            {
                RequestId = "req-role-del",
                CommandId = Guid.NewGuid(),
                Data = new OkResult { Ok = true }
            });
        }

        var shell = new MainWindowViewModel(
            new Info(),
            queries,
            SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException()),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException()),
            new AvatarStore(tempDir));

        AllSettingsWindow? window = null;
        try
        {
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("zh-CN"));
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            shell.Settings.IsReducedMotion = true;
            shell.AllSettings.Category = SettingsCategory.Roles;

            window = new AllSettingsWindow(shell, _ => { })
            {
                Width = 920,
                Height = 620,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Show();

            var vm = shell.AllSettings.Roles;
            WaitUntil(() => !vm.IsLoading && vm.Items.Count == 2);
            Drain();

            var catalog = (ItemsControl)window.FindName("RolesCatalog");

            void VerifyHeaderLayout(string label, double width, LanguageChoice locale)
            {
                AppLocalization.Current.Apply(locale);
                window!.Width = width;
                Drain();
                window.UpdateLayout();
                Drain();

                var visibleTexts = FindVisualChildren<TextBlock>(catalog).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                Assert(!visibleTexts.Any(t => t.Contains("好友在用", StringComparison.Ordinal)
                    || t.Contains("Friends using this role", StringComparison.Ordinal)
                    || t.Contains("Used by", StringComparison.Ordinal)
                    || t.Contains("先给他们换角色", StringComparison.Ordinal)),
                    $"{label}: role list must not display friend usage count or in-use delete hint");

                foreach (var roleItem in vm.Items)
                {
                    Assert(roleItem.CanDelete && roleItem.DeleteCommand.CanExecute(null),
                        $"{label}: role '{roleItem.DisplayName}' (AgentCount={roleItem.AgentCount}) must be directly deletable");
                    Assert(!roleItem.HeaderAccessibleName.Contains("在用", StringComparison.Ordinal)
                        && !roleItem.HeaderAccessibleName.Contains("using this role", StringComparison.OrdinalIgnoreCase),
                        $"{label}: HeaderAccessibleName must not include usage counts ('{roleItem.HeaderAccessibleName}')");
                }

                for (var index = 0; index < vm.Items.Count; index++)
                {
                    var container = (FrameworkElement)catalog.ItemContainerGenerator.ContainerFromIndex(index);
                    var editBtn = FindVisualChildren<Button>(container).Single(b => b.Name == "RoleEditButton");
                    var deleteBtn = FindVisualChildren<Button>(container).Single(b => b.Name == "RoleDeleteButton");
                    Assert(editBtn.IsVisible && editBtn.IsEnabled, $"{label} row {index}: Edit button must be visible and enabled");
                    Assert(deleteBtn.IsVisible && deleteBtn.IsEnabled, $"{label} row {index}: Delete button must be visible and enabled");

                    var editTopLeft = editBtn.TranslatePoint(new Point(0, 0), container);
                    var editRight = editBtn.TranslatePoint(new Point(editBtn.ActualWidth, 0), container).X;
                    var delTopLeft = deleteBtn.TranslatePoint(new Point(0, 0), container);
                    var delRight = deleteBtn.TranslatePoint(new Point(deleteBtn.ActualWidth, 0), container).X;
                    var editCenterY = editTopLeft.Y + editBtn.ActualHeight / 2;
                    var delCenterY = delTopLeft.Y + deleteBtn.ActualHeight / 2;

                    Assert(Math.Abs(editCenterY - delCenterY) <= 1.5,
                        $"{label} row {index}: Edit and Delete buttons must be on the same row (editY={editCenterY:F1}, delY={delCenterY:F1})");
                    Assert(delTopLeft.X >= editRight + 2,
                        $"{label} row {index}: Delete button must be to the right of Edit button (editRight={editRight:F1}, delX={delTopLeft.X:F1})");
                    Assert(delRight <= container.ActualWidth + 1,
                        $"{label} row {index}: Delete button clipped past row right edge (delRight={delRight:F1}, rowWidth={container.ActualWidth:F1})");
                }
            }

            // Expand first role so screenshot matches Attachment 5 comparison directly.
            vm.Items[0].IsExpanded = true;
            VerifyHeaderLayout("zh-920", 920, LanguageChoice.ZhCn);
            Save(window, screenshots, "role-management-light-920.png");

            VerifyHeaderLayout("zh-560", 560, LanguageChoice.ZhCn);
            Save(window, screenshots, "role-management-narrow-560.png");

            VerifyHeaderLayout("en-920", 920, LanguageChoice.EnUs);
            VerifyHeaderLayout("en-560", 560, LanguageChoice.EnUs);

            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            window.Width = 920;
            new AppearanceManager(window).Apply(ThemeChoice.Dark, false);
            Drain();
            Save(window, screenshots, "role-management-dark-920.png");
            new AppearanceManager(window).Apply(ThemeChoice.Light, false);
            Drain();

            // Collapse first role and verify delete works while collapsed + exclusive confirmation across cards.
            var first = vm.Items[0];
            var second = vm.Items[1];
            first.IsExpanded = false;
            Drain();

            var firstContainer = (FrameworkElement)catalog.ItemContainerGenerator.ContainerFromIndex(0);
            var firstDeleteBtn = FindVisualChildren<Button>(firstContainer).Single(b => b.Name == "RoleDeleteButton");
            SettingsHeaderChecks.Invoke(firstDeleteBtn);
            var confirm = PopupSurface.Find<BranchForm>(window)!;
            Assert(first.IsConfirmingDelete && deleteCalls.Count == 0 && confirm is { IsVisible: true }
                && window.OwnedWindows.Count == 0 && ((TextBlock)confirm.FindName("Heading")).Text.Contains(first.DisplayName, StringComparison.Ordinal),
                "first click must open a named in-window delete confirmation without an RPC");
            Save(window, screenshots, "role-management-delete-confirm.png");
            SettingsHeaderChecks.Invoke((Button)confirm.FindName("CancelButton"));
            WaitUntil(() => !first.IsConfirmingDelete && !confirm.IsOpen);
            Assert(deleteCalls.Count == 0, "dismissing the popup deleted the role");

            first.DeleteCommand.Execute(null);
            // Clicking delete on second role cancels first role's confirmation.
            second.DeleteCommand.Execute(null);
            Drain();
            Assert(!first.IsConfirmingDelete && second.IsConfirmingDelete, "confirmation is mutually exclusive across role cards");

            // Failed delete preserves item, keeps confirmation open for retry, and shows error.
            var busy = new HarnessHubBusinessException(BusinessErrorCodes.StorageBusy, "模拟存储忙");
            nextDeleteError = busy;
            second.DeleteCommand.Execute(null);
            WaitUntil(() => !second.IsBusy && second.Error is not null);
            Assert(vm.Items.Count == 2 && second.IsConfirmingDelete && second.Error == UiError.From(busy).Message,
                "failed delete must keep role and show localized error");
            second.CancelDeleteCommand.Execute(null);
            Drain();
            Assert(!second.IsConfirmingDelete, "cancel clears confirmation");

            // Open edit window for first role, then delete first role (even with AgentCount = 2!).
            first.EditCommand.Execute(null);
            Drain();
            var editorWindow = SettingsEditorChecks.Require<RoleEditWindow>(window);
            var editorVm = (RoleEditorViewModel)editorWindow.DataContext;
            var prompt = (TextBox)editorWindow.FindName("PromptBox");
            var counter = (TextBlock)editorWindow.FindName("PromptCounter");
            Assert(prompt.AcceptsReturn && prompt.TextWrapping == TextWrapping.Wrap && prompt.MaxLength == 4000
                && prompt.Text == roles[0].Prompt && counter.Text == editorVm.PromptCounter,
                "role editor must preserve the multiline prompt and counter");
            Save(window, screenshots, "role-editor-popup.png");

            window.Width = 560;
            window.Height = 480;
            new AppearanceManager(window).Apply(ThemeChoice.Dark, false);
            Drain();
            SettingsEditorChecks.Require<RoleEditWindow>(window);
            Assert(counter.TranslatePoint(new Point(0, counter.ActualHeight), prompt).Y <= 1 &&
                counter.TranslatePoint(new Point(counter.ActualWidth, 0), prompt).X <= prompt.ActualWidth + 1,
                "prompt counter should fit above the narrow editor");
            Save(window, screenshots, "role-editor-narrow-dark.png");

            // A conflicting save must preserve the local draft until reload is explicitly invoked.
            prompt.Text = "核对窄窗和键盘操作。";
            roles[0] = roles[0] with { Version = 2, Prompt = "核对错误提示。" };
            var save = SettingsEditorChecks.ActionButton(editorWindow, "SaveButton");
            WaitUntil(() => save.IsEnabled && counter.Text == editorVm.PromptCounter);
            SettingsHeaderChecks.Invoke(save);
            var reload = (Button)editorWindow.FindName("ReloadRoleButton");
            WaitUntil(() => reload.IsVisible && reload.IsEnabled);
            Assert(reload.Content is HubIcon { Kind: "Refresh" } && reload.Focusable
                && Equals(reload.ToolTip, Loc.T("Settings.0468")) && AutomationProperties.GetName(reload) == Loc.T("Settings.0468")
                && prompt.Text == "核对窄窗和键盘操作。" && !string.IsNullOrWhiteSpace(editorVm.Error),
                "role conflict must preserve the draft and label the reload action");
            SettingsHeaderChecks.Invoke(reload);
            Assert(!reload.IsVisible && prompt.Text == roles[0].Prompt && !editorVm.IsDirty && editorVm.Error is null,
                "reload must restore the latest server prompt");
            new AppearanceManager(window).Apply(ThemeChoice.Light, false);
            Drain();

            first.DeleteCommand.Execute(null);
            Drain();
            first.DeleteCommand.Execute(null);
            WaitUntil(() => vm.Items.Count == 1);
            Assert(deleteCalls.Last() == "custom-11111111", "deleted first role despite AgentCount = 2");
            Assert(vm.Items.Single().Key == "custom-22222222", "only deleted role was removed");
            Assert(!editorVm.CanSave && !string.IsNullOrWhiteSpace(editorVm.Error),
                "open editor for deleted role must be marked gone");
            editorWindow.Close();
            Drain();
        }
        finally
        {
            if (window is not null)
            {
                new AppearanceManager(window).Apply(ThemeChoice.Light, false);
                window.Close();
            }
            AppLocalization.Current.SetSystemCultureForTesting(originalSystem);
            AppLocalization.Current.Apply(originalChoice);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }
    }

    private static void CheckEditFriendWithDeletedRole()
    {
        var originalChoice = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            var gateway = new ServiceGateway(
                () => new ServiceSet(1, null, null,
                    SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException()),
                    SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException()),
                    SearchChecksProxy.Make<IAdminService>((_, _) => throw new NotSupportedException()),
                    SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException()),
                    null),
                null);
            var catalog = new TeamRoleCatalog(gateway, () => Task.FromResult<Guid?>(null));
            catalog.Set(
            [
                new TeamRoleView
                {
                    RoleKey = "custom-other",
                    DisplayName = "架构师",
                    Prompt = "负责架构",
                    Permissions = ["messages.send", "runs.execute"],
                    AgentCount = 0,
                    HolderCount = 0,
                    Version = 1,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                }
            ]);

            var friend = new MemberViewModel("小助手", "测试/审查/任务规划", Colors.Teal, Colors.SkyBlue, Presence.Idle, string.Empty, [])
            {
                AgentId = Guid.NewGuid(),
                Version = 3,
                RoleKey = "custom-deleted",
                PermissionKeys = ["messages.send", "runs.execute"],
                Responsibilities = string.Empty
            };

            var edit = new EditFriendViewModel(catalog);
            edit.Load(friend);

            Assert(edit.Roles.Selected is not null && edit.Roles.Selected.Key == "custom-deleted"
                && edit.Roles.Selected.DisplayName == "测试/审查/任务规划",
                "EditFriendDialog must display the friend's retained deleted role instead of blank");
            Assert(edit.RoleChange is null && !edit.IsRoleChanged, "opening with a deleted role must not mark role changed");

            // Editing only the name preserves the deleted role without clearing it.
            edit.Name = "小助手改名";
            Assert(edit.HasProfileEdits && edit.RoleChange is null, "renaming friend must keep retained deleted role");

            // Switching to "无" shows the clear-role notice.
            edit.Roles.Select(string.Empty);
            Assert(edit.IsRoleChanged && edit.RoleChange == string.Empty, "selecting 无 must produce empty RoleChange");
            Assert(edit.RoleChangeNotice == Loc.F("Ui.RoleClearNotice", PermissionSets.Summary(friend.PermissionKeys)),
                $"unexpected clear notice: '{edit.RoleChangeNotice}'");

            // Switching to an active role shows the copy-on-assign notice.
            edit.Roles.Select("custom-other");
            Assert(edit.IsRoleChanged && edit.RoleChange == "custom-other", "selecting active role must produce its key");
            Assert(edit.RoleChangeNotice == Loc.F("Ui.0185", PermissionSets.Summary(friend.PermissionKeys), "架构师"),
                $"unexpected copy notice: '{edit.RoleChangeNotice}'");
        }
        finally
        {
            AppLocalization.Current.Apply(originalChoice);
        }
    }

    private static void Save(Window window, string? screenshots, string fileName)
    {
        if (screenshots is null) return;
        window.UpdateLayout();
        Drain();
        if (PopupSurface.Find<PopupSurface>(window) is { } popup)
            WaitUntil(() => popup.Opacity == 1 && !popup.HasAnimatedProperties);
        var root = window;
        var width = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(screenshots);
        using var stream = File.Create(Path.Combine(screenshots, fileName));
        encoder.Save(stream);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new InvalidOperationException("Timed out waiting for role UI state.");
            Drain();
            Thread.Sleep(15);
        }
        Drain();
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("RoleManagementChecks failed: " + message);
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Code Party", ContractInfo.Version);
    }
}
