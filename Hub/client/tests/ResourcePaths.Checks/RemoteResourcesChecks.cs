using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Resources;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Views.Resources;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class RemoteResourcesChecks
{
    public static async Task RunAsync(string localFolder, string[] args)
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.TryFindResource("Brush.Text") is null) app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Theme.xaml") });
        // Same spelling as a real local root: the remote source must still use only the service.
        File.WriteAllText(Path.Combine(localFolder, "must-not-enumerate-local.txt"), "fixed local fixture");
        var service = new ResourceFixture();
        var gateway = new ServiceGateway(null!, null!, null!, null!, service);
        var query = new ReceiverResourceQuery { MembershipId = Guid.NewGuid(), ConnectorId = Guid.NewGuid(),
            ReceiverInstanceId = Guid.NewGuid(), Generation = 2, WorkspaceRequestId = Guid.NewGuid(), Operation = "list" };
        string? unavailable = null;
        using var source = new RemoteResourceSource(gateway, Guid.NewGuid(), "fixed-target", localFolder, query, () => unavailable);
        var rootMatches = await source.FindMentionsAsync("fold");
        Assert(rootMatches.Paths.SequenceEqual(["folder/"]) && service.Calls.Single() == query,
            "folder mention did not list exactly the confirmed receiver root");
        var fileMatches = await source.FindMentionsAsync("rmt");
        Assert(fileMatches.Paths.SequenceEqual(["remote.txt"]) && service.Calls.Count == 1,
            "typing reused the wrong directory, listed local files, or repeated the request");
        var nestedMatches = await source.FindMentionsAsync(@"folder\chld");
        Assert(nestedMatches.Paths.SequenceEqual(["folder/child.txt"])
            && service.Calls.Last() == query with { RelativePath = "folder" },
            "nested mention replaced the authorized receiver or directory");
        var beforeRejection = service.Calls.Count;
        foreach (var invalid in new[] { "../other/foo", "/absolute/foo", "C:/drive/foo", "folder/../file" })
        {
            var rejected = await source.FindMentionsAsync(invalid);
            Assert(rejected.Paths.Length == 0 && rejected.Notice is not null, "out-of-scope mention did not explain the path restriction");
        }
        Assert(service.Calls.Count == beforeRejection, "unsafe mention initiated a remote request");
        var resources = new GroupResourcesViewModel(null, null);
        resources.SetRemoteSource(source);
        await resources.LoadTreeAsync();
        Assert(resources.IsRemote && resources.HasFolder && !resources.FolderExists && !resources.OpenFolderCommand.CanExecute(null), "remote root enabled local Explorer");
        Assert(resources.FileTree.Count == 2 && resources.FileTree.All(item => item.IsRemote && item.DragPath is null && !item.RevealCommand.CanExecute(null)), "remote nodes became local paths");
        var directory = resources.FileTree.Single(item => item.IsDirectory);
        directory.IsExpanded = true;
        await SettleAsync(() => directory.Children.Any(item => item.Name == "child.txt"));
        await resources.LoadTreeAsync(force: true);
        Assert(ReferenceEquals(directory, resources.FileTree.Single(item => item.IsDirectory)) && directory.IsExpanded && directory.Children.Any(item => item.Name == "child.txt"), "remote refresh lost expanded directory identities");
        source.Dispose();
        using var remotePreviewSource = new RemoteResourceSource(gateway, Guid.NewGuid(), "fixed-remote-preview", "/srv/fixed-workspace", query, () => unavailable);
        resources.SetRemoteSource(remotePreviewSource);
        await SettleAsync(() => !resources.IsTreeLoading);
        resources.FileTree.Single(item => item.IsDirectory).IsExpanded = true;
        await SettleAsync(() => resources.FileTree.Single(item => item.IsDirectory).Children.Any(item => item.Name == "child.txt"));
        SaveTree(resources, args);
        service.Truncated = true;
        await resources.LoadTreeAsync(force: true);
        Assert(resources.TreeNotice is not null && resources.FileTree.Any(item => item.IsPlaceholder), "truncation was reported as complete");
        service.Truncated = false;
        unavailable = "此接入端尚不支持远端文件浏览。";
        var before = service.Calls.Count;
        await resources.LoadTreeAsync(force: true);
        Assert(service.Calls.Count == before && resources.TreeError == unavailable, "unsupported receiver was queried or shown as empty");
        unavailable = null;
        await resources.LoadTreeAsync(force: true);
        var file = resources.FileTree.Single(item => !item.IsDirectory && !item.IsPlaceholder);
        file.OpenCommand.Execute(null);
        await SettleAsync(() => app.Windows.OfType<RemoteFilePreviewWindow>().Any());
        var preview = app.Windows.OfType<RemoteFilePreviewWindow>().Single();
        var text = ((DockPanel)preview.Content).Children.OfType<TextBox>().Last();
        Assert(text.IsReadOnly && text.Text == "固定远端正文" && service.Calls.Last().Operation == "read", "remote text was not opened in a native readonly preview");
        Save((FrameworkElement)preview.Content, args, "remote-text-preview.png");
        remotePreviewSource.Dispose();
        Assert(!preview.IsVisible && !file.OpenCommand.CanExecute(null), "switching target retained old preview or open command");

        var delayed = new ResourceFixture { Gate = new TaskCompletionSource<ReceiverResourceResult>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var oldSource = new RemoteResourceSource(new ServiceGateway(null!, null!, null!, null!, delayed), Guid.NewGuid(), "old", localFolder, query, () => null);
        var lateResources = new GroupResourcesViewModel(null, null);
        lateResources.SetRemoteSource(oldSource);
        var load = lateResources.LoadTreeAsync(force: true);
        await SettleAsync(() => delayed.Calls.Count > 0);
        oldSource.Dispose(); lateResources.SetRemoteSource(null); lateResources.SetFolder(null, null);
        delayed.Gate.SetResult(Ready([new() { Name = "late.txt", RelativePath = "late.txt", IsDirectory = false }]));
        await load; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert(lateResources.FileTree.Count == 0 && !lateResources.HasFolder, "a late response repopulated a replaced target");

        var pausedFixture = new ResourceFixture { Gate = new TaskCompletionSource<ReceiverResourceResult>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var pausedSource = new RemoteResourceSource(new ServiceGateway(null!, null!, null!, null!, pausedFixture), Guid.NewGuid(), "paused", localFolder, query, () => null);
        var pausedRead = pausedSource.ListAsync();
        await SettleAsync(() => pausedFixture.Calls.Count == 1);
        pausedSource.Suspend(); pausedSource.Resume();
        pausedFixture.Gate.SetResult(Ready([]));
        try { await pausedRead; throw new InvalidOperationException("resuming revived a canceled resource read"); }
        catch (OperationCanceledException) { }

        CheckWorkspaceTarget(gateway, query, localFolder);
        CheckPreviewImages();
        await CheckRemoteAndLocalHtmlRoutingAsync(localFolder, query);
        Console.WriteLine("PASS: remote mentions, lazy listing, refresh identity, readonly UTF8/image preview, remote/local HTML preview routing & cleanup, local-action isolation, unsupported/truncated state and stale target cancellation");
    }

    private static void CheckWorkspaceTarget(ServiceGateway gateway, ReceiverResourceQuery query, string root)
    {
        var applied = new ReceiverWorkspaceReport { Generation = query.Generation, RequestId = query.WorkspaceRequestId,
            State = "ready", ActualPath = root, PathKind = "windows", HostName = "fixed-remote-host" };
        var member = new MemberView { AgentId = Guid.NewGuid(), MembershipId = query.MembershipId,
            ParticipationConnectorId = query.ConnectorId, Name = "远端好友（合成数据）", Role = "developer", Responsibilities = "",
            Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
            Workspace = new ReceiverWorkspaceView { Generation = query.Generation, RequestId = query.WorkspaceRequestId,
                State = "ready", HistoryAfterEventSeq = 0, Applied = applied },
            Receiver = new ReceiverStatusView { ReceiverInstanceId = query.ReceiverInstanceId, Status = "live", Session = "ready", Activity = "idle",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), Capabilities = new Dictionary<string, ReceiverCapability>
                    { [ReceiverCapabilityKeys.WorkspaceResources] = new() { State = "supported" } } } };
        var workspace = new ConversationWorkspaceViewModel(gateway, Guid.NewGuid());
        workspace.ApplyMembers([member]);
        var first = workspace.RemoteResources ?? throw new InvalidOperationException("remote source was not created");
        Assert(workspace.LocalFolder is null && first.Unavailable is null, "remote workspace was mapped onto the desktop");
        workspace.ApplyMembers([member with { Name = "改名" }]);
        Assert(ReferenceEquals(first, workspace.RemoteResources), "same target lost its loaded tree on member refresh");
        workspace.ApplyMembers([member with { Receiver = member.Receiver! with { Capabilities = new Dictionary<string, ReceiverCapability>() } }]);
        Assert(first.Unavailable?.Contains("尚不支持") == true && workspace.BrowseNotice == first.Unavailable, "missing resource capability was presented as supported");
        workspace.ApplyMembers([member with { Receiver = member.Receiver! with { Status = "expired" } }]);
        Assert(first.Unavailable?.Contains("离线") == true, "offline remote receiver remained browseable");
        workspace.ApplyMembers([member with { Receiver = member.Receiver! with { ReceiverInstanceId = Guid.NewGuid() } }]);
        Assert(!first.IsCurrent && workspace.RemoteResources != first, "receiver replacement retained old resource reads");
        workspace.CloseRemoteResources();
    }

    private static void CheckPreviewImages()
    {
        var pixels = new byte[] { 0, 0, 255, 255 };
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream(); encoder.Save(stream);
        var imageWindow = new RemoteFilePreviewWindow("/fixed/image.png", stream.ToArray());
        Assert(((DockPanel)imageWindow.Content).Children.OfType<ScrollViewer>().Single().Content is Image { Source: not null }, "PNG did not decode as an inert image");
        imageWindow.Close();
        var binaryWindow = new RemoteFilePreviewWindow("/fixed/data.bin", [0, 1, 2, 3]);
        Assert(((DockPanel)binaryWindow.Content).Children.OfType<TextBlock>().Single().Text.Contains("二进制"), "binary file was treated as text or executed");
        binaryWindow.Close();
        var excessive = stream.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(excessive.AsSpan(16, 4), 32_001);
        var excessiveWindow = new RemoteFilePreviewWindow("/fixed/large.png", excessive);
        Assert(((DockPanel)excessiveWindow.Content).Children.OfType<TextBlock>().Single().Text.Contains("尺寸过大"), "excessive image dimensions entered the decoder");
        excessiveWindow.Close();
    }

    private static async Task CheckRemoteAndLocalHtmlRoutingAsync(string localFolder, ReceiverResourceQuery query)
    {
        var prevCacheRoot = WebArtifactPackage.PreviewCacheRootOverride;
        var prevSkipNative = WebPreviewRuntime.SkipNativeHostCreationForTests;
        var prevLauncher = WebPreviewLauncher.Override;
        WebArtifactPackage.PreviewCacheRootOverride = Path.Combine(localFolder, "remote-web-preview-cache");
        WebPreviewRuntime.SkipNativeHostCreationForTests = true;
        try
        {
            var htmlFixture = new HtmlResourceFixture();
            var htmlGateway = new ServiceGateway(null!, null!, null!, null!, htmlFixture);
            string? transientDir;
            using (var htmlSource = new RemoteResourceSource(htmlGateway, Guid.NewGuid(), "remote-html-target", "/srv/remote-html", query, () => null))
            {
                var resources = new GroupResourcesViewModel(null, null);
                resources.SetRemoteSource(htmlSource);
                await resources.LoadTreeAsync();

                var htmlNode = resources.FileTree.Single(item => item.Name == "index.html");
                var oversizedNode = resources.FileTree.Single(item => item.Name == "too-big.htm");

                htmlNode.OpenCommand.Execute(null);
                await SettleAsync(() => Application.Current.Windows.OfType<WebPreviewWindow>().Any());
                Assert(!Application.Current.Windows.OfType<RemoteFilePreviewWindow>().Any(), "remote HTML opened RemoteFilePreviewWindow instead of WebPreviewWindow");

                var previewWindow = Application.Current.Windows.OfType<WebPreviewWindow>().Single();
                await SettleAsync(() => !previewWindow.ViewModel.IsLoading && previewWindow.ViewModel.Materialized is not null);
                Assert(htmlFixture.Calls.Count(c => c.Operation == "read") == 1 && htmlFixture.Calls.Last().RelativePath == "index.html",
                    "remote HTML preview fetched more than the single authorized file");
                Assert(previewWindow.ViewModel.Target is TransientHtmlPreviewTarget
                       && !previewWindow.ViewModel.CanOpenExternal
                       && !previewWindow.ViewModel.CanSavePrimary
                       && !previewWindow.ViewModel.ShowSavePrimary,
                    "remote HTML preview exposed save or external shell actions");
                transientDir = previewWindow.ViewModel.Materialized!.RootDirectory;
                Assert(Directory.GetFileSystemEntries(transientDir).Length == 1, "remote HTML transient folder contained extra files");

                oversizedNode.OpenCommand.Execute(null);
                await SettleAsync(() => oversizedNode.Error is not null);
                Assert(oversizedNode.Error!.Contains("1 MiB", StringComparison.Ordinal)
                       && Application.Current.Windows.OfType<WebPreviewWindow>().Count() == 1,
                    "remote HTML exceeding 1 MiB was not rejected");
            }

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert(!Application.Current.Windows.OfType<WebPreviewWindow>().Any(), "disposing remote source did not close remote WebPreviewWindow");
            Assert(!Directory.Exists(transientDir!), "disposing remote source did not remove transient HTML preview folder");

            // Local workspace HTML node reuses WebPreviewLauncher and rejects .harness private HTML.
            var localHtmlDir = Directory.CreateDirectory(Path.Combine(localFolder, "local-html-tree")).FullName;
            var localHtml = Path.Combine(localHtmlDir, "demo.htm");
            File.WriteAllText(localHtml, "<!doctype html><html><head><title>Local Demo</title></head><body>ok</body></html>", Encoding.UTF8);
            var privateDir = Directory.CreateDirectory(Path.Combine(localHtmlDir, ".harness")).FullName;
            var privateHtml = Path.Combine(privateDir, "secret.html");
            File.WriteAllText(privateHtml, "<html><body>secret</body></html>", Encoding.UTF8);

            var intercepted = new List<WebPreviewTarget>();
            WebPreviewLauncher.Override = (target, _, _) => intercepted.Add(target);
            var localResources = new GroupResourcesViewModel(localHtmlDir, null);
            await localResources.LoadTreeAsync();
            localResources.FileTree.Single(item => item.Name == "demo.htm").OpenCommand.Execute(null);
            Assert(intercepted.Single() is SingleHtmlPreviewTarget { LocalPath: var opened }
                   && string.Equals(opened, Path.GetFullPath(localHtml), StringComparison.OrdinalIgnoreCase),
                "local workspace HTML node did not reuse WebPreviewLauncher");
            Assert(!WebPreviewLauncher.TryOpenLocalHtml(privateHtml), "private .harness HTML file was opened via WebPreviewLauncher");
        }
        finally
        {
            WebPreviewLauncher.Override = prevLauncher;
            WebPreviewWindow.CloseAll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            WebArtifactPackage.PreviewCacheRootOverride = prevCacheRoot;
            WebPreviewRuntime.SkipNativeHostCreationForTests = prevSkipNative;
        }
    }

    private static void SaveTree(GroupResourcesViewModel resources, string[] args)
    {
        if (!args.Contains("--remote-screenshots")) return;
        var panel = new DockPanel { Margin = new Thickness(18) };
        var title = new TextBlock { Text = "接入端文件 · 只读浏览（合成数据）\n" + resources.Folder, FontSize = 17, Margin = new Thickness(0, 0, 0, 14), TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text"); DockPanel.SetDock(title, Dock.Top); panel.Children.Add(title);
        var tree = new TreeView { ItemsSource = resources.FileTree, Style = (Style)Application.Current.FindResource("FileTree") };
        panel.Children.Add(tree);
        var window = new Window { Content = panel, Width = 480, Height = 440, ShowActivated = false, ShowInTaskbar = false,
            Background = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid") };
        window.Show(); window.UpdateLayout();
        Save(panel, args, "remote-file-tree.png"); window.Close();
    }

    private static void Save(FrameworkElement element, string[] args, string name)
    {
        var index = Array.IndexOf(args, "--remote-screenshots");
        if (index < 0) return;
        Assert(index + 1 < args.Length && Path.IsPathFullyQualified(args[index + 1]), "remote screenshot output requires an absolute directory");
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(element.ActualWidth)), Math.Max(1, (int)Math.Ceiling(element.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var bounds = new Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight);
            context.DrawRectangle((Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid"), null, bounds);
            context.DrawRectangle(new VisualBrush(element) { ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, element.ActualWidth, element.ActualHeight), Stretch = Stretch.Fill }, null, bounds);
        }
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(Directory.CreateDirectory(args[index + 1]).FullName, name)); encoder.Save(output);
    }

    private static async Task SettleAsync(Func<bool> ready)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!ready() && DateTimeOffset.UtcNow < deadline) await Task.Delay(5);
        Assert(ready(), "remote UI operation did not settle");
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static ReceiverResourceResult Ready(IReadOnlyList<ReceiverResourceEntry> entries) => new() { RequestId = Guid.NewGuid(), State = "ready", Entries = entries };
    private sealed class ResourceFixture : IReceiverResourceService
    {
        public List<ReceiverResourceQuery> Calls { get; } = [];
        public bool Truncated { get; set; }
        public TaskCompletionSource<ReceiverResourceResult>? Gate { get; init; }
        public Task<ReceiverResourceResult> BrowseAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken cancellationToken = default)
        {
            Calls.Add(query);
            if (Gate is not null) return Gate.Task;
            if (query.Operation == "read") return Task.FromResult(new ReceiverResourceResult { RequestId = Guid.NewGuid(), State = "ready", ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("固定远端正文")) });
            return Task.FromResult(Ready(query.RelativePath == "" ?
                [new() { Name = "folder", RelativePath = "folder", IsDirectory = true }, new() { Name = "remote.txt", RelativePath = "remote.txt", IsDirectory = false, SizeBytes = 32 }] :
                [new() { Name = "child.txt", RelativePath = "folder/child.txt", IsDirectory = false }]) with { Truncated = Truncated });
        }
        public Task<ReceiverResourceSyncResult> SyncAsync(Guid projectId, ReceiverResourceSync command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class HtmlResourceFixture : IReceiverResourceService
    {
        private static readonly byte[] IndexBytes = Encoding.UTF8.GetBytes(
            "<!doctype html><html><head><title>远端页面</title><link rel=\"stylesheet\" href=\"app.css\" /></head><body><h1>Remote</h1></body></html>");
        private static readonly byte[] OversizedBytes = new byte[1_048_577];

        public List<ReceiverResourceQuery> Calls { get; } = [];

        public Task<ReceiverResourceResult> BrowseAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken cancellationToken = default)
        {
            Calls.Add(query);
            if (query.Operation == "read")
            {
                var bytes = query.RelativePath switch
                {
                    "index.html" => IndexBytes,
                    "too-big.htm" => OversizedBytes,
                    _ => throw new InvalidOperationException($"unexpected remote HTML read: {query.RelativePath}")
                };
                return Task.FromResult(new ReceiverResourceResult
                {
                    RequestId = Guid.NewGuid(),
                    State = "ready",
                    ContentBase64 = Convert.ToBase64String(bytes)
                });
            }

            return Task.FromResult(Ready(
            [
                new() { Name = "index.html", RelativePath = "index.html", IsDirectory = false, SizeBytes = IndexBytes.Length },
                new() { Name = "too-big.htm", RelativePath = "too-big.htm", IsDirectory = false, SizeBytes = OversizedBytes.Length }
            ]));
        }

        public Task<ReceiverResourceSyncResult> SyncAsync(Guid projectId, ReceiverResourceSync command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
