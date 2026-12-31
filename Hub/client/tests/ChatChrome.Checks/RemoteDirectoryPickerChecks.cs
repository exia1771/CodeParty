using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class RemoteDirectoryPickerChecks
{
    public static void Run(string? screenshots)
    {
        const string root = "/home/demo/workspace";
        var requests = new ConcurrentQueue<ReceiverDirectoryQuery>();
        var slow = new TaskCompletionSource<ReceiverDirectoryView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new ConnectorView
        {
            ConnectorId = Guid.NewGuid(), AgentId = Guid.NewGuid(), EntryType = "http", HarnessName = "Codex",
            DisplayName = "Studio-PC", ReceiverPathKind = "posix", ReceiverBrowseRoots = [root, "/other"],
            ReceiverDefaultWorkspace = root, ProjectAllowlist = [], Capabilities = []
        };
        static ReceiverDirectoryView Listing(string path, params string[] names) => new()
        {
            State = "ready", CanonicalPath = path,
            Entries = names.Select(name => new ReceiverDirectoryEntry { Name = name, RelativePath = name }).ToArray()
        };
        var admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.BrowseReceiverDirectoriesAsync)) throw new NotSupportedException(method.Name);
            var query = (ReceiverDirectoryQuery)args![1]!;
            requests.Enqueue(query);
            return query.AbsolutePath switch
            {
                "/slow" => slow.Task,
                "/external" => Task.FromResult(Listing("/external", "child")),
                "/external/child" => Task.FromResult(new ReceiverDirectoryView { State = "failed", ErrorCode = "browse_unsupported" }),
                "/restricted" => Task.FromResult(new ReceiverDirectoryView { State = "failed", ErrorCode = "permission_denied" }),
                _ => Task.FromResult(query.AbsolutePath switch
                {
                    root or null => Listing(root, "code-party", "CodeParty", "Design", "Sandbox"),
                    root + "/code-party" => Listing(root + "/code-party", "Hub", "Receiver", "docs", "tools"),
                    root + "/code-party/Hub" => Listing(root + "/code-party/Hub", "client", "server", "shared", "docs"),
                    "/other" => Listing("/other", "separate", "second"),
                    "/other/separate" => new ReceiverDirectoryView { State = "failed", ErrorCode = "permission_denied" },
                    "/other/second" => Listing("/canonical/second"),
                    _ => Listing(query.AbsolutePath)
                })
            };
        });
        RemoteDirectoryPickerViewModel Create(bool absolute) => new(new ServiceGateway(
            ModelSettingsServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ModelSettingsServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)), admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverDirectoryAbsolute = absolute }),
            new ConnectorOption(connector));

        var vm = Create(true);
        var window = new RemoteDirectoryPickerWindow(null, vm) { ShowActivated = false };
        window.Show();
        try
        {
            var box = (TextBox)window.FindName("AddressBox");
            var list = (ListBox)window.FindName("DirectoryList");
            var use = (Button)window.FindName("ConfirmButton");
            void Press(Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, Environment.TickCount, key)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                box.RaiseEvent(args);
                Drain();
                Check(args.Handled, $"Picker did not handle {key}");
            }

            Until(() => vm.CanConfirm && vm.Entries.Count == 4);
            window.WindowState = WindowState.Maximized;
            Drain();
            Check(window.WindowState == WindowState.Normal && window.ResizeMode == ResizeMode.CanResize,
                "picker should remain resizable without maximizing");
            window.Activate();
            box.Focus();
            Press(Key.Down);
            Check(vm.ChosenFullPath == root + "/code-party" && box.SelectedText == "code-party"
                && list.SelectedIndex == 0 && use.IsEnabled, "Down failed to select the first suffix");
            UiPhase1Checks.Save(window, screenshots, "remote-picker-keyboard.png");
            Press(Key.Up);
            Check(box.SelectedText == "Sandbox" && list.SelectedIndex == 3, "Up did not wrap around within the same parent");
            Press(Key.Escape);
            Check(window.IsVisible && box.Text == root && list.SelectedIndex == -1, "Escape did not undo only the completion");
            list.SelectedIndex = 1;
            Drain();
            Check(box.Text == root + "/CodeParty" && requests.Count == 1, "list selection did not complete the address locally");
            list.SelectedIndex = -1;
            Drain();
            Check(!vm.HasCompletion && box.Text == root && vm.ChosenFullPath == root,
                "clearing the selection showed a different path from the one that would be confirmed");
            box.Text = root + "/Co";
            Drain();
            Check(!vm.CanConfirm && !use.IsEnabled && vm.Entries.Count == 2, "an unconfirmed prefix remained eligible");
            Press(Key.Down);
            Press(Key.Down);
            Check(box.Text == root + "/CodeParty" && box.SelectedText == "deParty" && requests.Count == 1,
                "switching completions changed the typed prefix, selected the whole address or queried each row");
            UiPhase1Checks.Save(window, screenshots, "remote-picker-prefix.png");
            Press(Key.Escape);
            Check(box.Text == root + "/Co" && !vm.CanConfirm, "Escape failed to restore the original case-sensitive input");
            Press(Key.Down);
            Press(Key.Right);
            Until(() => vm.CanConfirm && vm.CurrentFullPath == root + "/code-party");
            Check(box.Text == root + "/code-party/" && vm.Entries.Count == 4, "Right did not enter the selected directory");
            Press(Key.Down);
            Press(Key.Enter);
            Until(() => vm.CanConfirm && vm.CurrentFullPath == root + "/code-party/Hub");
            Check(vm.Entries[0].Name == "client", "Enter did not load the next level");
            UiPhase1Checks.Save(window, screenshots, "remote-picker-deeper.png");
            vm.GoUpCommand.Execute(null);
            Until(() => vm.CanConfirm && vm.CurrentFullPath == root + "/code-party");
            Check(vm.PreviewOf(vm.Entries[0])?.Contains("client") == true && requests.Count == 4,
                "a known child's summary was lost or the picker recursively queried children");
            UiPhase1Checks.Save(window, screenshots, "remote-picker-known-child.png");
            box.Text = root + "/code-party/Hub";
            Until(() => vm.CanConfirm && vm.CurrentFullPath.EndsWith("/Hub", StringComparison.Ordinal));
            box.Text = root + "/code-party/";
            Until(() => vm.CanConfirm && vm.CurrentFullPath == root + "/code-party");
            box.Text = root + "/code-party/no-match";
            Drain();
            Check(vm.ShowsEmptyState && !vm.CanConfirm && !use.IsEnabled, "unmatched prefix left the previous folder selectable");

            var before = requests.Count;
            box.Text = "/discarded/one/";
            box.Text = "/discarded/two/";
            box.Text = "/other/se";
            Until(() => !vm.IsLoading && vm.CurrentFullPath == "/other");
            Check(requests.Count == before + 1 && vm.Entries.Count == 2 && !vm.CanConfirm,
                "typing did not coalesce into a single browse of the new parent");
            Press(Key.Down);
            Check(box.SelectedText == "parate", "cross-parent completion selected the wrong suffix");
            var denied = vm.ConfirmPathAsync();
            Until(() => denied.IsCompleted);
            Check(denied.GetAwaiter().GetResult() is null && !vm.CanConfirm && vm.HasError,
                "a selected child bypassed receiver validation");
            box.Text = "/other/";
            Until(() => vm.CanConfirm && vm.CurrentFullPath == "/other");
            Press(Key.Up);
            var confirmed = vm.ConfirmPathAsync();
            Until(() => confirmed.IsCompleted);
            Check(confirmed.GetAwaiter().GetResult() == "/canonical/second", "the chosen child did not use the receiver's canonical path");

            box.Text = "/slow/";
            Until(() => requests.Any(query => query.AbsolutePath == "/slow"));
            box.Text = root + "/";
            slow.SetResult(Listing("/slow", "stale"));
            Until(() => vm.CanConfirm && vm.CurrentFullPath == root);
            Check(box.Text == root + "/" && vm.Entries.All(entry => entry.Name != "stale"), "a cancelled listing replaced newer input");
            box.Text = "/restricted/";
            Until(() => !vm.IsLoading && vm.HasError);
            Check(!use.IsEnabled && !vm.CanConfirm && vm.Error!.Contains("无权访问"), "a rejected path remained selectable");
            vm.HomeCommand.Execute(null);
            Until(() => vm.CanConfirm && vm.CurrentFullPath == root);
        }
        finally
        {
            slow.TrySetCanceled();
            window.Close();
        }

        using var fallback = Create(true);
        var outside = fallback.NavigateToAddressAsync("/external");
        Until(() => outside.IsCompleted);
        outside.GetAwaiter().GetResult();
        Check(fallback.CompleteAddress(1), "missing outside-root child");
        var result = fallback.ConfirmPathAsync();
        Until(() => result.IsCompleted);
        Check(result.GetAwaiter().GetResult() is null && !fallback.IsAbsoluteBrowseMode && fallback.CurrentFullPath == root,
            "a receiver downgrade confirmed a different root instead of requesting a new choice");

        using var old = Create(false);
        var load = old.LoadAsync();
        Until(() => load.IsCompleted);
        load.GetAwaiter().GetResult();
        var count = requests.Count;
        old.AddressInput = "/not-published/path/";
        Until(() => !old.IsLoading && old.HasError);
        Check(!old.CanConfirm && requests.Count == count, "legacy browsing escaped the published root set");
        old.AddressInput = root + "/co";
        Check(old.CompleteAddress(1) && old.ChosenFullPath == root + "/code-party", "legacy completion did not use the root and relative path");
        Console.WriteLine("PASS: remote directory suggestions, keyboard navigation, debounce, stale reads and legacy root restrictions");
    }

    private static void Until(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Remote path state did not settle");
            Drain();
            Thread.Sleep(5);
        }
        Drain();
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
