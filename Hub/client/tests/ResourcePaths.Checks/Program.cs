using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Resources;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var folder = Path.Combine(Path.GetTempPath(), "HarnessHub-ResourcePaths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var originalLanguage = AppLocalization.Current.Choice;
        var originalSystemCulture = AppLocalization.Current.SystemCulture;
        try
        {
            // These layout and hint checks assert Chinese labels. Synthetic shells
            // reload their language preference, so isolate both the explicit language
            // and the system-language fallback from the host's UI culture.
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo("zh-CN"));
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            if (args.Contains("--remote-only")) { Pump(RemoteResourcesChecks.RunAsync(folder, args)); return 0; }
            if (args.Contains("--group-tree-only")) { Pump(CheckGroupTreeAsync(folder)); return 0; }
            CheckResources(folder);
            CheckLinks(folder);
            Pump(CheckRenderingAsync(folder));
            CheckInsertion();
            Pump(CheckTreeAsync(folder));
            Pump(CheckEmptyTreeAsync(folder));
            CheckDrag(folder);
            CheckWorkspaceBindings(folder);
            Pump(CheckPrivateMetadataAsync(folder));
            Pump(CheckGroupTreeAsync(folder));
            Pump(CheckWorkspaceLayoutAsync(folder, args));
            Pump(CheckFileLinkFocusAsync(folder));
            Pump(RemoteResourcesChecks.RunAsync(folder, args));
            Console.WriteLine("PASS: resource index, path links, resource insertion, folder races, drag validation, workspace bindings, private metadata and file-link focus");
            return 0;
        }
        finally
        {
            AppLocalization.Current.SetSystemCultureForTesting(originalSystemCulture);
            AppLocalization.Current.Apply(originalLanguage);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckResources(string folder)
    {
        foreach (var path in new[] { "node_modules/pkg/index.js", "bin/generated.dll", ".worktrees/worker/code.cs", "folder with spaces/file name.txt", ".git/ignored" })
        {
            Write(folder, path);
        }

        // The old index silently stopped at 30000. A file in a directory scanned later
        // must remain discoverable even after a large directory has been visited.
        var many = Directory.CreateDirectory(Path.Combine(folder, "many"));
        for (var i = 0; i < 30001; i++)
        {
            using var stream = File.Create(Path.Combine(many.FullName, $"resource-{i:D5}.txt"));
        }

        var index = WorkspaceIndex.For(folder)!;
        var files = index.GetFilesAsync().GetAwaiter().GetResult();
        Assert(files.Count == 30005, $"Expected 30005 user files, got {files.Count}");
        Assert(files.Contains("node_modules/pkg/index.js"), "node_modules resource missing");
        Assert(files.Contains("bin/generated.dll"), "generated resource missing");
        Assert(files.Contains(".worktrees/worker/code.cs"), "worktree resource missing");
        Assert(!files.Contains(".git/ignored"), "version-control metadata should not be indexed");
        Assert(index.Resources.Contains("folder with spaces/"), "directories should be mentionable");
        var names = index.MentionNamesIn("@bin/generated.dll @\"folder with spaces/file name.txt\" @many/").ToArray();
        Assert(names.Length == 3, "quoted file and directory mentions should be highlighted");
        File.Delete(Path.Combine(folder, "bin/generated.dll"));
        Assert(!index.FileExists("bin/generated.dll", out _), "deleted files must not resolve from a stale index");
        Write(folder, "refreshed/new.txt");
        Assert(!index.Resources.Contains("refreshed/new.txt"), "refresh fixture should start from the cached index");
        var initialRefresh = index.RefreshAsync();
        Write(folder, "refreshed/during-scan.txt");
        File.Delete(Path.Combine(folder, "node_modules/pkg/index.js"));
        var forcedRefresh = index.RefreshAsync(force: true);
        var query = index.GetResourcesAsync();
        Task.WhenAll(initialRefresh, forcedRefresh, query).GetAwaiter().GetResult();
        var refreshed = query.GetAwaiter().GetResult();
        Assert(refreshed.Contains("refreshed/new.txt") && refreshed.Contains("refreshed/during-scan.txt") && refreshed.Contains("refreshed/"), "manual refresh did not expose newly created resources to the next query");
        Assert(!refreshed.Contains("node_modules/pkg/index.js") && !refreshed.Contains("bin/generated.dll"), "manual refresh retained deleted resources in completion");
        Assert(index.MentionNamesIn("@refreshed/new.txt").Any(), "new resource should highlight immediately after refresh");
        Assert(WorkspaceIndex.MapWslPath("/mnt/d") == "D:\\", "bare WSL drive mapping must not throw");
    }

    private static void CheckLinks(string folder)
    {
        var relative = "轻装上阵/deploy/assets/client-ammo-npk-checksum-patch.json";
        var path = Write(folder, relative);
        var index = WorkspaceIndex.For(folder)!;
        AssertLink(path, path, null);
        AssertLink(path + ":12:4", path, index);
        AssertLink("@" + relative, path, index);
        AssertLink("`" + path + "`", path, null);
        var prosePath = Write(folder, "src/check.cs");
        AssertLink("看看src/check.cs吧", prosePath, index);
        var spacedPath = Path.GetFullPath(Path.Combine(folder, "folder with spaces/file name.txt"));
        AssertLink("\"" + spacedPath + "\"", spacedPath, null);
        AssertLink("@\"folder with spaces/file name.txt\"", spacedPath, index);
        var wsl = "/mnt/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');
        AssertLink(wsl, path, null);
        AssertLink("@README", Write(folder, "README"), index);
        AssertLink("@.gitignore", Write(folder, ".gitignore"), index);
        AssertLink("@\"folder with spaces/\"", Path.Combine(folder, "folder with spaces") + Path.DirectorySeparatorChar, index);
        Assert(!Tokens("README .gitignore", index).Any(), "ordinary words without an extension should stay plain");
        Directory.CreateDirectory(Path.Combine(folder, "ordinary"));
        Directory.CreateDirectory(Path.Combine(folder, "ordinary.folder"));
        Assert(!Tokens("ordinary ordinary.folder", index).Any(), "ordinary words should not be linked just because a directory has that name");
        AssertLink("@ordinary", Path.Combine(folder, "ordinary"), index);
        Assert(!Tokens(Path.Combine(folder, "missing.cs"), index).Any(), "nonexistent paths should remain plain text");
    }

    private static async Task CheckRenderingAsync(string folder)
    {
        var text = new TextBlock();
        // Bindings may run before WPF installs a synchronization context during startup.
        // The formatting continuation must explicitly return to the owning dispatcher.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            RichText.SetFolder(text, folder);
            RichText.SetText(text, "@README");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!text.Inlines.OfType<Hyperlink>().Any() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert(text.Inlines.OfType<Hyperlink>().Count() == 1, "async formatting did not marshal a resource hyperlink to the dispatcher");
        Assert(new TextRange(text.ContentStart, text.ContentEnd).Text == "@README", "async formatting changed message text");

        RichText.SetText(text, "@.gitignore");
        RichText.SetText(text, "missing-file.cs");
        await Task.Delay(100);
        Assert(!text.Inlines.OfType<Hyperlink>().Any(), "stale async results overwrote a rebound message");
        Assert(new TextRange(text.ContentStart, text.ContentEnd).Text == "missing-file.cs", "rebound message retained stale text");
    }

    private static async Task CheckFileLinkFocusAsync(string folder)
    {
        // Reproduce the real composer LostKeyboardFocus handler, including a TextElement
        // target (Hyperlink), rather than only testing path parsing or link creation.
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources["MentionItemTemplate"] = new DataTemplate();
        app.Resources["MentionList"] = new Style(typeof(ListBox));
        app.Resources["Text.Caption"] = new Style(typeof(TextBlock));
        app.Resources["MentionPopupCard"] = new Style(typeof(Border));
        var composer = new TextBox();
        MentionPicker.SetMembers(composer, Array.Empty<object>());
        var body = new TextBlock();
        var path = Write(folder, "focus-link.txt");
        RichText.SetText(body, path);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!body.Inlines.OfType<Hyperlink>().Any() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }
        var link = body.Inlines.OfType<Hyperlink>().Single();
        // Remove the synthetic target after rendering, so exercising Click never launches
        // an external editor. A disappearing file must also leave the application alive.
        File.Delete(path);
        var content = new StackPanel();
        content.Children.Add(composer);
        content.Children.Add(body);
        var window = new Window { Content = content, Width = 420, Height = 160, ShowInTaskbar = false, Title = "File link focus regression" };
        try
        {
            window.Show();
            window.Activate();
            Keyboard.Focus(composer);
            Assert(Keyboard.FocusedElement == composer, "composer did not receive focus before link activation");
            Keyboard.Focus(link);
            Assert(Keyboard.FocusedElement == link, "hyperlink did not receive focus");
            link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, link));
            Assert(window.IsVisible, "file link activation closed the host window");

            // Other content elements are also valid focus-event targets, even though
            // Visual.IsAncestorOf cannot accept them.
            foreach (var target in new DependencyObject[] { new Hyperlink(new Run("file")), new Run("text"), new Button() })
            {
                composer.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, composer, (IInputElement)target)
                {
                    RoutedEvent = Keyboard.LostKeyboardFocusEvent
                });
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckInsertion()
    {
        var textBox = new TextBox { Text = "look replacement", SelectionStart = 5, SelectionLength = 11 };
        MentionPicker.InsertResource(textBox, "folder with spaces/file name.txt");
        Assert(textBox.Text == "look @\"folder with spaces/file name.txt\" ", "drop must quote paths and replace the selection");
        Assert(textBox.CaretIndex == textBox.Text.Length && textBox.SelectionLength == 0, "insertion must leave the caret after the mention");
        Assert(MentionPicker.ResourceMention("src/") == "@src/", "directory mentions should preserve the trailing slash");
    }

    private static async Task CheckTreeAsync(string folder)
    {
        var first = Path.Combine(folder, "treeA");
        var second = Path.Combine(folder, "treeB");
        Write(first, "a.txt");
        var secondFile = Write(second, "b.txt");
        var resources = new GroupResourcesViewModel(first, null);
        await resources.LoadTreeAsync();
        var original = resources.FileTree.First();
        resources.SetFolder(first, "new-branch");
        Assert(ReferenceEquals(resources.FileTree.First(), original), "same-folder metadata refresh must retain tree nodes");
        Assert(resources.Branch == "new-branch", "branch metadata should still update");

        // Force the background enumeration to overlap a group-folder switch.
        for (var i = 0; i < 3000; i++)
        {
            using var stream = File.Create(Path.Combine(first, $"a-{i:D4}.txt"));
        }

        var pending = resources.LoadTreeAsync(force: true);
        resources.SetFolder(second, null);
        await pending;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (resources.IsTreeLoading && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        await resources.LoadTreeAsync();
        Assert(resources.FileTree.Count == 1 && resources.FileTree[0].FullPath == secondFile, "old folder load overwrote the current group tree");
        File.Delete(secondFile);
        Directory.Delete(second);
        await resources.LoadTreeAsync(force: true);
        Assert(resources.FileTree.Count == 0 && resources.TreeError is not null, "deleted folder must clear stale rows and show a reason");
        Assert(!resources.IsTreeEmpty, "missing folder was mistaken for an empty folder");
        Assert(resources.RefreshTreeCommand.CanExecute(null), "missing folder must leave refresh available");
    }

    private static async Task CheckEmptyTreeAsync(string folder)
    {
        var empty = Directory.CreateDirectory(Path.Combine(folder, "empty-tree")).FullName;
        var resources = new GroupResourcesViewModel(empty, null);
        await resources.LoadTreeAsync();
        Assert(resources.IsTreeEmpty && resources.TreeError is null, "empty folder has no explicit empty state");
        Write(empty, ".harness/receiver/private-fixture.json");
        await resources.LoadTreeAsync(force: true);
        Assert(resources.IsTreeEmpty && resources.FileTree.Count == 0, "private metadata made an empty folder appear browseable");
        var created = Write(empty, "later-output.txt");
        await resources.LoadTreeAsync(force: true);
        Assert(resources.HasTree && resources.FileTree.Single().FullPath == created && !resources.IsTreeEmpty,
            "refresh did not replace the empty hint with the newly created file");
        var invalid = Write(folder, "not-a-directory.txt");
        resources.SetFolder(invalid, null);
        await WaitForTreeAsync(resources);
        Assert(resources.TreeError is not null && !resources.IsTreeEmpty && resources.RefreshTreeCommand.CanExecute(null),
            "unreadable/non-directory root was silently treated as empty");
        resources.SetFolder(null, null);
        Assert(!resources.IsTreeEmpty && !resources.HasFolder && resources.TreeError is null,
            "an unmapped remote workspace retained local file controls");
        Console.WriteLine("PASS: empty/private-only hints, manual refresh discovery, visible read errors and unmapped workspace isolation");
    }

    private static async Task WaitForTreeAsync(GroupResourcesViewModel resources)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (resources.IsTreeLoading && DateTime.UtcNow < deadline) await Task.Delay(5);
        Assert(!resources.IsTreeLoading, "resource tree did not settle");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static void CheckDrag(string folder)
    {
        var composer = new TextBox();
        ResourceMentionDrag.SetFolder(composer, folder);
        var path = Path.Combine(folder, "folder with spaces");
        Assert(Relative(path + Path.DirectorySeparatorChar) == "folder with spaces/", "folder drop should preserve slash and relative path");
        Assert(Relative(Path.Combine(folder, "folder with spaces", "file name.txt")) == "folder with spaces/file name.txt", "file drop should use relative path");
        Assert(Relative(folder + "-outside/file.txt") is null, "outside sibling path must be rejected");
        Assert(Relative(folder) is null, "root itself is not a resource mention");
        Assert(Relative(Path.Combine(folder, ".harness", "codex", "state.json")) is null, "private receiver metadata must not be dragged into chat");
        composer.IsReadOnly = true;
        Assert(Relative(path) is null, "readonly composer accepted a drop");
        composer.IsReadOnly = false;
        composer.IsEnabled = false;
        Assert(Relative(path) is null, "disabled composer accepted a drop");
        composer.IsEnabled = true;
        var compositionKey = (DependencyPropertyKey)typeof(ChatInput).GetField("IsComposingPropertyKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        composer.SetValue(compositionKey, true);
        Assert(Relative(path) is null, "IME composition must not accept resource drops");
        composer.SetValue(compositionKey, false);

        // A fast native gesture may release immediately after entering the composer,
        // without a DragOver event. Both real routed events must accept the custom format.
        foreach (var routedEvent in new[] { DragDrop.PreviewDragEnterEvent, DragDrop.PreviewDragOverEvent })
        {
            var accepted = RaiseDrag(routedEvent, path);
            Assert(accepted.Handled && accepted.Effects == DragDropEffects.Copy,
                $"{routedEvent.Name} must accept a resource before TextBox's text-only default handler");
            var rejected = RaiseDrag(routedEvent, folder + "-outside/file.txt");
            Assert(rejected.Handled && rejected.Effects == DragDropEffects.None,
                $"{routedEvent.Name} accepted a resource outside the current folder");
        }

        DragEventArgs RaiseDrag(RoutedEvent routedEvent, string fullPath)
        {
            var data = new DataObject();
            var format = (string)typeof(ResourceMentionDrag).GetField("PathFormat", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
            data.SetData(format, fullPath);
            // WPF exposes routed-event raising publicly, but keeps this event-args constructor internal.
            var drag = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: [data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Copy, composer, new Point()], culture: null)!;
            drag.RoutedEvent = routedEvent;
            drag.Effects = DragDropEffects.None;
            composer.RaiseEvent(drag);
            return drag;
        }

        string? Relative(string fullPath)
        {
            var data = new DataObject();
            var format = (string)typeof(ResourceMentionDrag).GetField("PathFormat", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
            data.SetData(format, fullPath);
            return (string?)typeof(ResourceMentionDrag).GetMethod("TryRelativePath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [composer, data]);
        }
    }

    private static void CheckWorkspaceBindings(string folder)
    {
        var requestId = Guid.NewGuid();
        var report = new ReceiverWorkspaceReport
        {
            Generation = 1, RequestId = requestId, State = "ready", ActualPath = folder,
            HostName = Environment.MachineName, PathKind = "windows"
        };
        Assert(ReceiverWorkspacePaths.LocalPath(report) == folder, "matching Windows workspace should be locally browsable");
        Assert(ReceiverWorkspacePaths.LocalPath(report with { HostName = "another-computer" }) is null, "remote same-path workspace must not enumerate local files");
        Assert(ReceiverWorkspacePaths.LocalPath(report with { HostName = null }) is null, "unknown machine must not imply the current desktop");
        Assert(ReceiverWorkspacePaths.LocalPath(report with { PathKind = "posix", ActualPath = "/home/user/work" }) is null, "POSIX paths must not become relative Windows directories");
        Assert(ReceiverWorkspacePaths.LocalPath(report with { PathKind = "windows", ActualPath = "relative\\work" }) is null, "relative reported paths must not resolve against the Hub checkout");
        Assert(ReceiverWorkspacePaths.LocalPath(report with { PathKind = "wsl", ActualPath = "/mnt/d/work" }) == "D:\\work", "same-machine WSL drives should map locally");
        Assert(ReceiverWorkspacePaths.LocalPath(report with { PathKind = "wsl", ActualPath = "/home/user/work", WslDistro = "Ubuntu" }) == "\\\\wsl.localhost\\Ubuntu\\home\\user\\work", "same-machine WSL root paths should use the reported distro");
        Assert(ReceiverWorkspacePaths.LocalPath(report with { PathKind = "wsl", ActualPath = "/home/user/work", WslDistro = "..\\other" }) is null, "invalid distro names must not create a UNC path");
        var workspace = new ReceiverWorkspaceView { Generation = 1, RequestId = requestId, HistoryAfterEventSeq = 4, State = "ready", Applied = report };
        var member = new MemberView
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(),
            Name = "Workspace fixture", Role = "developer", Responsibilities = string.Empty, Permissions = [],
            Archived = false, Version = 1, ActiveRunCount = 0, Workspace = workspace,
            Receiver = new ReceiverStatusView
            {
                Status = "live", Activity = "idle", Session = "ready", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Capabilities = new Dictionary<string, ReceiverCapability> { ["workspace_sessions"] = new() { State = "supported" } }
            }
        };
        var vm = new ConversationWorkspaceViewModel(new ServiceGateway(null!, null!, null!, null!), Guid.NewGuid());
        vm.ApplyMembers([member]);
        Assert(vm.LocalFolder == folder && vm.RestartCommand.CanExecute(null), "confirmed idle binding should enable restart");
        vm.ApplyMembers([member with { Name = "Renamed fixture" }]);
        Assert(vm.SelectedMember?.Name == "Renamed fixture", "runtime refresh must preserve the selected friend");
        var next = workspace with { Generation = 2, RequestId = Guid.NewGuid(), State = "pending" };
        vm.SelectedMember!.ApplyWorkspace(next);
        Assert(vm.LocalFolder is null && !vm.RestartCommand.CanExecute(null), "pending generation must not expose the previous receipt as the new workspace");
        vm.ApplyMembers([member]);
        Assert(vm.SelectedMember.Workspace?.Generation == 2 && vm.LocalFolder is null, "late snapshots must not undo a newly accepted workspace generation");
        var ready = next with { State = "ready", Applied = report with { Generation = 2, RequestId = next.RequestId } };
        vm.SelectedMember.ApplyWorkspace(ready);
        Assert(vm.LocalFolder == folder, "matching new receipt should reveal the applied local workspace");
        vm.ApplyMembers([member with { Workspace = ready, Receiver = member.Receiver! with { Activity = "waiting_user" } }]);
        Assert(!vm.CanChangeFolder, "a workspace without its conversation must not offer a folder change");
        vm.ApplyMembers([member with { Workspace = ready, Receiver = member.Receiver! with { Queue = member.Receiver!.Queue! with { Queued = 1 } } }]);
        Assert(!vm.RestartCommand.CanExecute(null), "queued work must prevent switching even when activity claims idle");
        vm.ApplyMembers([member with { Workspace = ready with { State = "failed", Applied = ready.Applied! with { State = "failed", ErrorCode = "directory_unavailable" } }, Receiver = member.Receiver! with { Activity = "blocked" } }]);
        Assert(vm.RestartCommand.CanExecute(null), "an empty blocked route must allow recovery from a failed workspace request");
        var failed = ready with { State = "failed", Applied = ready.Applied! with { State = "failed", ErrorCode = "directory_unavailable" } };
        vm.ApplyMembers([member with { Workspace = failed, Receiver = member.Receiver! with { Activity = "blocked", Queue = member.Receiver!.Queue! with { Queued = 3 } } }]);
        Assert(vm.RestartCommand.CanExecute(null) && vm.ActionHint.Contains("重新发送"), "frozen failed queues must allow an explicit recovery into a fresh context");
        vm.ApplyMembers([member with { Workspace = failed, Receiver = member.Receiver! with { Activity = "blocked", Queue = member.Receiver!.Queue! with { InFlight = 1 } } }]);
        Assert(!vm.RestartCommand.CanExecute(null), "failure recovery must still reject in-flight execution");
        vm.ApplyMembers([]);
        Assert(vm.SelectedMember is null && vm.LocalFolder is null, "leaving a conversation must clear the prior member's workspace");
        var group = new GroupViewModel("Fixed shared folder", "", [], [], new FixtureChannel());
        group.SetWorkspaceSessions(vm);
        var other = member with { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), Name = "Other fixture" };
        vm.ApplyMembers([member, other with { Receiver = other.Receiver! with { Activity = "responding" } }]);
        // 2026-11-08 用户：“新会话没有任何记录可以任意更改，如果有了记录就锁定”: receiver readiness no longer gates the
        // entry (the service still refuses a busy connected friend); a chat record locks it with a written reason.
        Assert(vm.RestartCommand.CanExecute(null) && vm.CanChangeFolder && vm.FolderLockReason is null,
            "a conversation without any record must allow a folder change, while an idle friend's restart stays independent");
        vm.ApplyMembers([member, other]);
        Assert(vm.CanChangeFolder && !group.HasChatHistory, "an empty conversation's folder can change freely");
        group.ShowLatest("Fixture", "fixed fake text", DateTimeOffset.UtcNow);
        Assert(group.HasChatHistory && !vm.CanChangeFolder && vm.FolderLockReason?.Contains("已有聊天记录") == true,
            "a conversation with a chat record must lock its folder and say why");
        var task = new GroupViewModel("Task fixture", "", [], [], new FixtureChannel()) { IsTaskConversation = true };
        Assert(task.IsFolderLocked && task.FolderLockReason is { Length: > 0 }, "a task conversation's folder is fixed and says why");
    }

    private static async Task CheckPrivateMetadataAsync(string folder)
    {
        var privatePath = Write(folder, ".harness/codex/state.json");
        Write(folder, "nested/.harness/deepseek/state.json");
        Write(folder, ".harness-public/readme.txt");
        var index = WorkspaceIndex.For(folder)!;
        var resources = await index.RefreshAsync();
        Assert(resources.All(path => !WorkspaceIndex.IsPrivatePath(path)), "private receiver state entered the resource index");
        Assert(resources.Contains(".harness-public/readme.txt"), "similarly named public directories should remain visible");
        Assert(!index.FileExists(privatePath, out _) && !index.FileExists(".harness/codex/state.json", out _), "explicit private resource paths must not resolve");
        Assert(WorkspaceIndex.For(Path.GetDirectoryName(privatePath)) is null, "private metadata directory must not become a resource root");
        foreach (var text in new[] { privatePath, "@.harness/codex/state.json", "`" + privatePath + "`", "@.harness/" })
        {
            Assert(Tokens(text, index).All(token => token.GetType().GetProperty("FullPath")!.GetValue(token) is null), "private path became a public clickable link");
            Assert(Tokens(text, null).All(token => token.GetType().GetProperty("FullPath")!.GetValue(token) is null), "private absolute path became clickable without a bound folder");
        }
        var root = await FileNodeViewModel.ListAsync(folder);
        Assert(root.All(node => node.Name != ".harness"), "private receiver state appeared in the file tree");
        Assert((await FileNodeViewModel.ListAsync(Path.GetDirectoryName(privatePath)!)).Count == 0, "explicit private tree root must not enumerate state");
        var tree = new GroupResourcesViewModel(null, null);
        await tree.LoadTreeAsync();
        tree.SetFolder(Path.Combine(folder, ".harness-public"), null);
        while (tree.IsTreeLoading)
        {
            await Task.Delay(5);
        }
        Assert(tree.HasTree, "a late receiver default workspace must load after an initially empty tree request");
    }

    private static async Task CheckGroupTreeAsync(string folder)
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Theme.xaml", UriKind.Absolute)
        });
        var configured = Directory.CreateDirectory(Path.Combine(folder, "group-folder")).FullName;
        var actual = Directory.CreateDirectory(Path.Combine(folder, "confirmed-folder")).FullName;
        Write(configured, "group-fixture.txt");
        Write(configured, ".harness/private.json");
        Write(actual, "confirmed-fixture.txt");

        var pending = new ReceiverWorkspaceView
        {
            Generation = 1, RequestId = Guid.NewGuid(), State = "pending", HistoryAfterEventSeq = 0, RequestedPath = configured
        };
        var member = new MemberView
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(),
            Name = "文件树好友（合成数据）", Role = "developer", Responsibilities = string.Empty,
            Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0, Workspace = pending
        };
        var workspace = new ConversationWorkspaceViewModel(new ServiceGateway(null!, null!, null!, null!), Guid.NewGuid());
        var group = new GroupViewModel("文件树群（合成数据）", "", [], [], new FixtureChannel());
        group.ApplyDetails(group.Name, configured, null, 1);
        group.SetWorkspaceSessions(workspace);
        workspace.ApplyMembers([member]);

        // Open the normal group resource tab without any database or receiver service.
        var shell = new MainWindowViewModel(new FixtureApplicationInfo(), null!, null!, null!, null!, new AvatarStore(folder));
        shell.SelectedGroup = group;
        var panel = new OverviewPanel { DataContext = shell };
        var window = new Window
        {
            Title = "HarnessHub synthetic group file tree", Content = panel,
            Width = 360, Height = 700, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.ToolWindow
        };
        async Task AssertTreeAsync(string root, string name)
        {
            await WaitForTreeAsync(group.Resources);
            window.UpdateLayout();
            // 2026-11-10 一期 R2: the right panel no longer shows a file tree; the resource model still reads the root.
            Assert(!Descendants(panel).OfType<TreeView>().Any(), "the merged right panel must not show a file tree");
            Assert(group.Resources.Folder == root && group.FolderDisplayPath == root
                && group.Resources.FileTree.Count == 1 && group.Resources.FileTree[0].Name == name,
                "group resources or the displayed path did not follow the browsable root");
        }
        try
        {
            window.Show();
            shell.IsResourcesTab = true;
            await AssertTreeAsync(configured, "group-fixture.txt");
            Assert(group.ResourceFolder is null, "browsing the configured group folder claimed a confirmed receiver binding");

            var ready = pending with
            {
                State = "ready", Applied = new ReceiverWorkspaceReport
                {
                    Generation = pending.Generation, RequestId = pending.RequestId, State = "ready",
                    ActualPath = actual, HostName = Environment.MachineName, PathKind = "windows"
                }
            };
            workspace.ApplyMembers([member with { Workspace = ready }]);
            await AssertTreeAsync(actual, "confirmed-fixture.txt");
            workspace.ApplyMembers([member with { Workspace = pending with { Generation = 2, RequestId = Guid.NewGuid() } }]);
            await AssertTreeAsync(configured, "group-fixture.txt");
        }
        finally { window.Close(); }

        var directWorkspace = new ConversationWorkspaceViewModel(new ServiceGateway(null!, null!, null!, null!), Guid.NewGuid());
        var direct = new GroupViewModel("私聊文件树（合成数据）", "", [], [], new FixtureChannel()) { IsDirect = true };
        direct.ApplyDetails(direct.Name, configured, null, 1);
        direct.SetWorkspaceSessions(directWorkspace);
        directWorkspace.ApplyMembers([member]);
        await direct.Resources.LoadTreeAsync();
        Assert(!direct.Resources.HasFolder && !direct.Resources.HasTree,
            "an unconfirmed private workspace fell back to a group-style local path");
        Console.WriteLine("PASS: configured group file tree stays visible before workspace confirmation and while switching sessions; private binding stays fenced");
    }

    private static async Task CheckWorkspaceLayoutAsync(string folder, string[] args)
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Theme.xaml", UriKind.Absolute)
        });
        var path = Directory.CreateDirectory(Path.Combine(folder, "workspace-layout")).FullName;
        Write(path, "workspace-fixture.txt");
        var member = new MemberView
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(),
            Name = "布局验收好友（合成数据）", Role = "developer", Responsibilities = string.Empty,
            Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
            Receiver = new ReceiverStatusView
            {
                Status = "live", Session = "ready", Activity = "idle", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } }
            },
            Workspace = new ReceiverWorkspaceView
            {
                Generation = 1, State = "ready", HistoryAfterEventSeq = 0,
                Applied = new ReceiverWorkspaceReport
                {
                    Generation = 1, State = "ready", ActualPath = path, HostName = Environment.MachineName, PathKind = "windows"
                }
            }
        };
        var workspace = new ConversationWorkspaceViewModel(new ServiceGateway(null!, null!, null!, null!), Guid.NewGuid());
        workspace.ApplyMembers([member]);
        // The real shell constructor performs no IO. With no project/team identity and no Initialize,
        // selecting this synthetic group cannot start a database query or event subscription.
        var shell = new MainWindowViewModel(new FixtureApplicationInfo(), null!, null!, null!, null!, new AvatarStore(folder));
        var group = new GroupViewModel("私聊资源布局验收（合成数据）", "私聊", [], [], new FixtureChannel()) { IsDirect = true };
        group.SetWorkspaceSessions(workspace);
        shell.SelectedGroup = group;
        // The side panel opens on 全景 since 2026-11-07; this check is about the 群资源 page.
        shell.IsResourcesTab = true;
        var treeDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (group.Resources.IsTreeLoading && DateTimeOffset.UtcNow < treeDeadline)
        {
            await Task.Delay(5);
        }
        await group.Resources.LoadTreeAsync();
        var errors = new BindingErrorListener();
        var trace = PresentationTraceSources.DataBindingSource;
        var previousLevel = trace.Switch.Level;
        trace.Switch.Level = SourceLevels.Error;
        trace.Listeners.Add(errors);
        var panel = new OverviewPanel { DataContext = shell, Margin = new Thickness(8) };
        var window = new Window
        {
            Title = "HarnessHub workspace layout fixture", Content = panel,
            Width = 360, Height = 960, ShowActivated = false, ShowInTaskbar = false,
            Background = (Brush)app.Resources["Brush.BackdropSolid"], WindowStyle = WindowStyle.ToolWindow
        };
        try
        {
            window.Show();
            foreach (var (width, label) in new[] { (360d, "narrow"), (460d, "wide") })
            {
                window.Width = width;
                await WaitForTreeAsync(group.Resources);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var elements = Descendants(panel).OfType<FrameworkElement>().ToList();
                // 重开原生会话 moved to the friend avatar menu (MemberSessionAction); the card keeps only the folder change.
                foreach (var content in new[] { "更换文件夹…" })
                {                    var button = elements.OfType<Button>().Single(item => AutomationProperties.GetName(item) == content);
                    Assert(button.IsVisible && button.IsEnabled && button.ActualWidth > 0, $"{label}: workspace button missing or disabled: {content}");
                    var bounds = button.TransformToAncestor(panel).TransformBounds(new Rect(button.RenderSize));
                    Assert(bounds.Left >= 0 && bounds.Right <= panel.ActualWidth, $"{label}: workspace button is clipped horizontally: {content}");
                }
                Assert(elements.OfType<Border>().Count(item => item.Name == "FolderBindingCard" && item.IsVisible) == 1,
                    $"{label}: folder and session must share one card");
                Assert(!elements.OfType<TextBox>().Any(item => item.IsVisible && !item.IsReadOnly),
                    $"{label}: folder card text must be selectable without a separate directory input");
                // The workspace tile displays the full directory once, with the same full path as its help text.
                Assert(elements.OfType<TextBox>().Count(item => item.IsVisible && item.Text == path) == 1
                        && AutomationProperties.GetHelpText(elements.OfType<TextBox>().Single(item => item.Name == "FolderNameText")) == path,
                    $"{label}: confirmed folder's full path must be displayed exactly once and as help text");
                var folderCard = elements.OfType<Border>().Single(item => item.Name == "FolderBindingCard");
                var wrappedNameBox = elements.OfType<TextBox>().Single(item => item.Name == "FolderNameText");
                Assert(folderCard.ActualHeight > 0 && folderCard.ActualHeight >= wrappedNameBox.ActualHeight
                    && wrappedNameBox.TextWrapping == TextWrapping.Wrap
                    && panel.FindName("FolderNameMarquee") is null
                    && panel.FindName("FolderWorkspaceStatusText") is null
                    && panel.FindName("FolderReadError") is null,
                    $"{label}: the workspace tile must show wrapped name without marquee or second status row (cardH={folderCard.ActualHeight:0.#}, nameH={wrappedNameBox.ActualHeight:0.#})");
                var cardElements = Descendants(folderCard).OfType<FrameworkElement>().ToList();
                Assert(cardElements.OfType<Button>().Count(item => item.IsVisible) == 2
                        && cardElements.OfType<Button>().Any(item => item.IsVisible && item.Name == "HideWorkspaceTileButton") && !cardElements.OfType<Button>().Any(item =>
                        item.Content as string is "打开文件夹" or "复制路径"), $"{label}: redundant folder buttons must be absent");
                foreach (var text in cardElements.OfType<TextBox>().Where(item => item.IsVisible))
                {
                    Assert(text.IsReadOnly, $"{label}: folder card text must not be editable");
                    var length = Math.Min(3, text.Text.Length);
                    text.Select(0, length);
                    Assert(text.SelectedText == text.Text[..length], $"{label}: card text must allow partial selection");
                    text.Select(0, 0);
                }
                foreach (var name in new[] { "FolderNameText" })
                {
                    var text = cardElements.OfType<TextBox>().Single(item => item.Name == name);
                    Assert(text.InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == Key.Enter &&
                            ReferenceEquals(binding.Command, group.Resources.OpenFolderCommand)),
                        $"{label}: the folder name needs an accessible open action");
                }
                Assert(panel.FindName("FolderPathText") is TextBlock && panel.FindName("FolderTip") is ToolTip,
                    $"{label}: the full folder path moved into the name's tooltip");
                Assert(!elements.OfType<TreeView>().Any() && group.Resources.FileTree.Count == 1
                    && group.Resources.FileTree[0].Name == "workspace-fixture.txt", $"{label}: direct workspace resources did not read (and no tree is drawn)");
                Assert(!elements.OfType<RadioButton>().Any(item => item.Content as string is "全景" or "文件资源"),
                    $"{label}: 全景 / 资源 tabs must be merged into one page");
                var outputIndex = Array.IndexOf(args, "--workspace-screenshots");
                if (outputIndex >= 0)
                {
                    Assert(outputIndex + 1 < args.Length && Path.IsPathFullyQualified(args[outputIndex + 1]), "workspace screenshot output must be an absolute directory");
                    var output = Directory.CreateDirectory(args[outputIndex + 1]).FullName;
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth), (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(panel);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output, $"workspace-{label}.png"));
                    encoder.Save(stream);
                }
            }
            var empty = Directory.CreateDirectory(Path.Combine(folder, "empty-workspace-fixture")).FullName;
            void ApplyPath(string actualPath, string? host = null) => workspace.ApplyMembers([member with
            {
                Workspace = member.Workspace! with { Applied = member.Workspace.Applied! with
                    { ActualPath = actualPath, HostName = host ?? Environment.MachineName } }
            }]);
            void AssertFilesVisible(bool expected, string scenario)
            {
                var elements = Descendants(panel).OfType<FrameworkElement>().ToList();
                Assert(group.Resources.HasFolder == expected, scenario + ": resource folder state is wrong");
                Assert(elements.OfType<Border>().Single(item => item.Name == "FolderBindingCard").IsVisible
                    && elements.OfType<Button>().Single(button => AutomationProperties.GetName(button) == "更换文件夹…") is { IsVisible: true, IsEnabled: true },
                    scenario + ": hiding empty files also hid the folder/session controls");
            }
            void AssertEmptyHint(bool expected, string scenario)
            {
                Assert(group.Resources.IsTreeEmpty == expected, scenario + ": empty state disagrees with the actual folder contents");
            }
            async Task RefreshThroughAutomationAsync()
            {
                // The panel's refresh button left with the file tree (R2); the resource model keeps its refresh command.
                Assert(group.Resources.RefreshTreeCommand.CanExecute(null), "resource refresh is unavailable");
                group.Resources.RefreshTreeCommand.Execute(null);
                await WaitForTreeAsync(group.Resources);
            }
            ApplyPath(empty);
            await WaitForTreeAsync(group.Resources);
            AssertFilesVisible(true, "empty folder");
            AssertEmptyHint(true, "empty folder");
            SaveWorkspacePanel(panel, args, "workspace-empty.png");
            Write(empty, ".harness/receiver/private-fixture.json");
            await RefreshThroughAutomationAsync();
            AssertFilesVisible(true, "private-only default folder");
            AssertEmptyHint(true, "private-only default folder");
            Assert(group.Resources.FileTree.Count == 0, "private-only metadata leaked into the file tree");
            Assert(!Descendants(panel).OfType<TextBlock>().Any(item => item.IsVisible && item.Text.StartsWith("拖拽文件", StringComparison.Ordinal)),
                "empty folder retained file drag help");
            SaveWorkspacePanel(panel, args, "workspace-private-only.png");

            Write(empty, "new-output-fixture.txt");
            await RefreshThroughAutomationAsync();
            AssertFilesVisible(true, "refreshed populated folder");
            AssertEmptyHint(false, "refreshed populated folder");
            Assert(group.Resources.FileTree.Single().Name == "new-output-fixture.txt" && group.Resources.Folder == empty,
                "refresh did not discover a new file in the same folder");
            SaveWorkspacePanel(panel, args, "workspace-refreshed-output.png");

            File.Delete(Path.Combine(empty, "new-output-fixture.txt"));
            await RefreshThroughAutomationAsync();
            AssertFilesVisible(true, "refreshed empty folder");
            AssertEmptyHint(true, "refreshed empty folder");

            async Task InspectTipAsync(FrameworkElement target)
            {
                if (target.ToolTip is ToolTip tip)
                {
                    tip.PlacementTarget = target;
                    tip.IsOpen = true;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    tip.UpdateLayout();
                    tip.IsOpen = false;
                }
            }

            var missing = Path.Combine(folder, "missing-workspace-fixture");
            ApplyPath(missing);
            await WaitForTreeAsync(group.Resources);
            AssertFilesVisible(true, "missing folder");
            AssertEmptyHint(false, "missing folder");
            var statusBadge = (Border)panel.FindName("FolderStatusBadge");
            var folderNameBox = (TextBox)panel.FindName("FolderNameText");
            var warningIcon = (FrameworkElement)panel.FindName("FolderWarningIcon");
            var tipTreeError = (TextBlock)panel.FindName("FolderStatusTipTreeErrorText");
            var folderTipTreeError = (TextBlock)panel.FindName("FolderTipTreeErrorText");
            await InspectTipAsync(statusBadge);
            await InspectTipAsync(folderNameBox);
            Assert(group.Resources.TreeError is not null && group.Resources.RefreshTreeCommand.CanExecute(null)
                && statusBadge.IsVisible && warningIcon.IsVisible
                && tipTreeError.Text == group.Resources.TreeError
                && folderTipTreeError.Text == group.Resources.TreeError,
                $"missing folder hid its read error badge/tooltip or retry action (visible={statusBadge.IsVisible}, warn={warningIcon.IsVisible}, tip='{tipTreeError.Text}', folderTip='{folderTipTreeError.Text}', err='{group.Resources.TreeError}')");
            SaveWorkspacePanel(panel, args, "workspace-unavailable.png");
            Directory.CreateDirectory(missing);
            statusBadge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent
            });
            await WaitForTreeAsync(group.Resources);
            Assert(group.Resources.TreeError is null && !statusBadge.IsVisible,
                $"clicking the warning badge did not retry and clear TreeError (err='{group.Resources.TreeError}', visible={statusBadge.IsVisible})");
            Directory.Delete(missing);
            ApplyPath(path, "fixed-remote-fixture-host");
            await WaitForTreeAsync(group.Resources);
            Assert(group.Resources.Folder is null && !group.Resources.IsTreeEmpty, "remote workspace was treated as a local empty directory");
            AssertFilesVisible(false, "remote folder");
            var tipBrowseNotice = (TextBlock)panel.FindName("FolderStatusTipBrowseNoticeText");
            var folderTipBrowseNotice = (TextBlock)panel.FindName("FolderTipBrowseNoticeText");
            await InspectTipAsync(statusBadge);
            await InspectTipAsync(folderNameBox);
            Assert(workspace.RemoteResources is null && workspace.BrowseNotice is { Length: > 0 } limitation
                && statusBadge.IsVisible && warningIcon.IsVisible
                && tipBrowseNotice.Text == limitation && folderTipBrowseNotice.Text == limitation,
                $"remote folder without a current receiver identity lost its warning icon or tooltip limitation (visible={statusBadge.IsVisible}, tip='{tipBrowseNotice.Text}')");
            Assert(errors.Messages.Count == 0, "Workspace panel binding errors: " + string.Join(" | ", errors.Messages));
            Console.WriteLine("PASS: actual WPF empty/private-only hints, enabled refresh UIA discovers new files, visible read errors and remote browse notice");
        }
        finally
        {
            window.Close();
            trace.Listeners.Remove(errors);
            trace.Switch.Level = previousLevel;
        }
    }

    private static void SaveWorkspacePanel(FrameworkElement panel, string[] args, string name)
    {
        var outputIndex = Array.IndexOf(args, "--workspace-screenshots");
        if (outputIndex < 0) return;
        var output = Directory.CreateDirectory(args[outputIndex + 1]).FullName;
        panel.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth), (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name));
        encoder.Save(stream);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    private sealed class BindingErrorListener : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string? message) { if (message is not null) Messages.Add(message); }
        public override void WriteLine(string? message) { if (message is not null) Messages.Add(message); }
    }

    private sealed class FixtureApplicationInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Workspace layout fixture", "1.0");
    }

    private sealed class FixtureChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(HarnessHub.Client.ViewModels.Chat.MessageItemViewModel message) =>
            throw new InvalidOperationException("Layout fixtures must never send messages.");
    }

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static IEnumerable<object> Tokens(string text, WorkspaceIndex? index) =>
        ((IEnumerable)typeof(RichText).GetMethod("ParseTokens", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [text, Array.Empty<string>(), index])!).Cast<object>();

    private static void AssertLink(string text, string expectedPath, WorkspaceIndex? index)
    {
        var links = Tokens(text, index).Select(token => token.GetType().GetProperty("FullPath")!.GetValue(token)).ToArray();
        Assert(links.Length == 1 && string.Equals(links[0] as string, expectedPath, StringComparison.OrdinalIgnoreCase), $"Path did not resolve: {text}");
    }

    private static string Write(string folder, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(folder, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
        return path;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
