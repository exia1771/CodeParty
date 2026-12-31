using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Preview;
using HarnessHub.Client.ViewModels.Resources;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Views.Resources;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Receivers;

internal static class WebPreviewChecks
{
    /// <summary>
    /// Real cross-language fixture produced by Receiver's <c>common/web-artifacts.mjs:packWebArtifact</c>
    /// (with a <c>.env</c> file present in the source folder and skipped by the packer).
    /// </summary>
    private const string ReceiverPackedHhwebFixture =
        """{"format":"harnesshub.web-artifact/1","artifact_id":"22222222-3333-4444-5555-666666666666","revision":"36ff0ccbc3ed021fd29e193fc1434f7dc6b2656c53439ffb0076177ae4c1a9ca","parent_revision":null,"title":"跨端真实作品","entry":"index.html","files":[{"path":"assets/app.css","size":41,"sha256":"1e7f3dd10c3d79a1e3f89ab6009d872382e2cc6388507178d45d382e3b955b50","content_base64":"Ym9keXtmb250LWZhbWlseTpzYW5zLXNlcmlmO21hcmdpbjoxNnB4O30="},{"path":"assets/app.js","size":63,"sha256":"63dcf56280594a6e804eb672669e2e3cbc555763dd1e7d2a7fd02f508e34e189","content_base64":"ZG9jdW1lbnQuZ2V0RWxlbWVudEJ5SWQoInN0YXRlIikudGV4dENvbnRlbnQ9IuS6pOS6kuW3suaJp+ihjCI7"},{"path":"index.html","size":264,"sha256":"d184c63b4d3223e639202c6fa59f3e469d15f19f3dfb342cb808a05fcafe37be","content_base64":"PCFkb2N0eXBlIGh0bWw+PGh0bWwgbGFuZz0iemgtQ04iPjxoZWFkPjxtZXRhIGNoYXJzZXQ9InV0Zi04Ij48dGl0bGU+6Leo56uv55yf5a6e5L2c5ZOBPC90aXRsZT48bGluayByZWw9InN0eWxlc2hlZXQiIGhyZWY9ImFzc2V0cy9hcHAuY3NzIj48L2hlYWQ+PGJvZHk+PGgxPlJlY2VpdmVyIOaJk+WMheS6p+eJqTwvaDE+PHAgaWQ9InN0YXRlIj7pnZnmgIHlsZXnpLo8L3A+PHNjcmlwdCBzcmM9ImFzc2V0cy9hcHAuanMiPjwvc2NyaXB0PjwvYm9keT48L2h0bWw+"}]}""";

    public static void Run(string? screenshots)
    {
        var tempRoot = Directory.CreateTempSubdirectory("hh-web-preview-checks-").FullName;
        var prevPreviewCache = WebArtifactPackage.PreviewCacheRootOverride;
        var prevStaging = ComposerAttachmentReader.StagingDirectory;
        var prevProbe = WebPreviewRuntime.ProbeOverride;
        var prevSkipNative = WebPreviewRuntime.SkipNativeHostCreationForTests;
        var prevLauncher = WebPreviewLauncher.Override;
        var prevSaveFile = AttachmentExport.SaveFilePickerOverride;
        var prevSaveFolder = AttachmentExport.SaveFolderPickerOverride;
        var prevCardRenderer = WebCardPreviewRenderer.RendererOverride;
        var prevCardLru = WebCardPreviewRenderer.MaxMemoryCacheEntriesOverride;

        try
        {
            WebArtifactPackage.PreviewCacheRootOverride = Path.Combine(tempRoot, "preview-cache");
            ComposerAttachmentReader.StagingDirectory = Path.Combine(tempRoot, "composer-staging");
            WebCardPreviewRenderer.ResetForTests();

            CheckMimeTypes(tempRoot);
            CheckReceiverCrossLanguageFixture();
            var (htmlPath, hhwebPath, workspaceDir) = CheckArtifactValidationAndMaterialization(tempRoot);
            CheckHtmlPreviewWindowOrder(htmlPath);
            CheckExports(tempRoot, htmlPath, hhwebPath);
            CheckGalleryWebCards(tempRoot, htmlPath, hhwebPath, screenshots);
            CheckChatViewStandaloneCollapsibleHtmlCards(htmlPath, hhwebPath, screenshots);
            CheckInlineCardFallbackRecyclingScrollAndFencedHtml(tempRoot, htmlPath, hhwebPath, screenshots);
            CheckPreviewWindowFallbackAndResponsive(hhwebPath, screenshots);
            CheckPreviewWindowLiveAndReusableEntry(hhwebPath, workspaceDir, screenshots);
            CheckRemoteAndLocalWorkspaceHtmlPreview(tempRoot);
            CheckBrowserPreviewWindow(screenshots);
            CheckBrowserPreviewStreamingAndAutoPopup(tempRoot);
            CheckBrowserPreviewWsBlockedHttpFallback(tempRoot);
            BrowserPreviewInteractionChecks.Run(tempRoot, screenshots);

            Console.WriteLine("PASS: HTML/.hhweb MIME, Receiver cross-language fixture, strict artifact validation, Save As & full export, inline rendered gallery web cards (real WebView2, preview/source/multifile switch, save/pop-out, fallback, recycling, virtualized scroll, fenced HTML), standalone WebView2 preview window, remote/local workspace HTML preview routing & cleanup, live BrowserPreviewWindow streaming/settings/auto-popup");
        }
        finally
        {
            WebPreviewWindow.CloseAll();
            BrowserPreviewWindow.CloseAll();
            WebCardPreviewRenderer.ResetForTests();
            Drain();
            WebArtifactPackage.PreviewCacheRootOverride = prevPreviewCache;
            ComposerAttachmentReader.StagingDirectory = prevStaging;
            WebPreviewRuntime.ProbeOverride = prevProbe;
            WebPreviewRuntime.SkipNativeHostCreationForTests = prevSkipNative;
            WebPreviewLauncher.Override = prevLauncher;
            AttachmentExport.SaveFilePickerOverride = prevSaveFile;
            AttachmentExport.SaveFolderPickerOverride = prevSaveFolder;
            WebCardPreviewRenderer.RendererOverride = prevCardRenderer;
            WebCardPreviewRenderer.MaxMemoryCacheEntriesOverride = prevCardLru;
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }

    public static void RunBrowserPreviewOnly(string? screenshots)
    {
        var tempRoot = Directory.CreateTempSubdirectory("hh-browser-preview-only-").FullName;
        try
        {
            CheckBrowserPreviewWindow(screenshots);
            CheckBrowserPreviewEnglish804AndMinimum460x380(screenshots);
            CheckBrowserPreviewStreamingAndAutoPopup(tempRoot);
            CheckBrowserPreviewWsBlockedHttpFallback(tempRoot);
            BrowserPreviewInteractionChecks.Run(tempRoot, screenshots);
            Console.WriteLine("PASS: BrowserPreviewWindow (empty/Light/Dark/HighContrast/narrow/settings-popup, live/1:1/pause/closed/invalidated, streaming/auto-popup, WS fallback, takeover & sites)");
        }
        finally
        {
            BrowserPreviewWindow.CloseAll();
            Drain();
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }

    private static void CheckMimeTypes(string tempRoot)
    {
        var htmlFile = Path.Combine(tempRoot, "demo-page.html");
        File.WriteAllText(htmlFile, "<!doctype html><html><head><title>演示页面</title></head><body><h1>Hello</h1></body></html>", Encoding.UTF8);
        var htmFile = Path.Combine(tempRoot, "legacy.HTM");
        File.WriteAllText(htmFile, "<html><body>legacy</body></html>", Encoding.UTF8);
        var hhwebFile = Path.Combine(tempRoot, "sample.hhweb");
        File.WriteAllText(hhwebFile, "{}", Encoding.UTF8);

        var htmlPayload = ComposerAttachmentReader.ReadFileAsync(htmlFile).GetAwaiter().GetResult();
        var htmPayload = ComposerAttachmentReader.ReadFileAsync(htmFile).GetAwaiter().GetResult();
        var hhwebPayload = ComposerAttachmentReader.ReadFileAsync(hhwebFile).GetAwaiter().GetResult();

        Assert(!htmlPayload.IsImage && htmlPayload.MediaType == "text/html", $"expected text/html for .html, got {htmlPayload.MediaType}");
        Assert(!htmPayload.IsImage && htmPayload.MediaType == "text/html", $"expected text/html for .HTM, got {htmPayload.MediaType}");
        Assert(!hhwebPayload.IsImage && hhwebPayload.MediaType == WebArtifactPackage.MediaType,
            $"expected {WebArtifactPackage.MediaType} for .hhweb, got {hhwebPayload.MediaType}");

        Assert(WebArtifactPackage.IsHtmlAttachment("report.html", "application/octet-stream"), ".html with generic mime must still be recognized as HTML");
        Assert(WebArtifactPackage.IsHtmlAttachment("page.bin", "text/html; charset=utf-8"), "text/html mime must be recognized as HTML");
        Assert(WebArtifactPackage.IsWebArtifactAttachment("app.hhweb", WebArtifactPackage.MediaType), ".hhweb must be recognized as web artifact");
        Assert(WebArtifactPackage.IsWebArtifactAttachment("opaque.bin", WebArtifactPackage.MediaType), "web-artifact mime must be recognized");
        Assert(!WebArtifactPackage.IsHtmlAttachment("app.hhweb", WebArtifactPackage.MediaType), ".hhweb must not be misclassified as single HTML");
        Assert(!WebArtifactPackage.IsHtmlAttachment("notes.md", "text/markdown"), "markdown must stay an ordinary file");
    }

    private static void CheckReceiverCrossLanguageFixture()
    {
        var bytes = Encoding.UTF8.GetBytes(ReceiverPackedHhwebFixture);
        var parsed = WebArtifactPackage.ParseBytes(bytes);
        Assert(parsed.ArtifactId == "22222222-3333-4444-5555-666666666666"
               && parsed.Revision == "36ff0ccbc3ed021fd29e193fc1434f7dc6b2656c53439ffb0076177ae4c1a9ca"
               && parsed.Title == "跨端真实作品"
               && parsed.Entry == "index.html"
               && parsed.Files.Count == 3
               && parsed.Files.All(f => !f.RelativePath.Contains(".env", StringComparison.OrdinalIgnoreCase)),
            "Receiver-packed cross-language .hhweb fixture did not parse as expected");

        var materialized = WebArtifactPackage.MaterializeArtifact(parsed);
        Assert(File.Exists(materialized.EntryFullPath)
               && File.ReadAllText(materialized.EntryFullPath, Encoding.UTF8).Contains("Receiver 打包产物", StringComparison.Ordinal)
               && File.Exists(Path.Combine(materialized.RootDirectory, "assets", "app.js")),
            "Receiver-packed fixture did not materialize cleanly");
    }

    private static (string HtmlPath, string HhwebPath, string WorkspaceDir) CheckArtifactValidationAndMaterialization(string tempRoot)
    {
        var workspaceDir = Path.Combine(tempRoot, "fake-friend-workspace");
        Directory.CreateDirectory(workspaceDir);

        var htmlPath = Path.Combine(tempRoot, "report-preview.html");
        File.WriteAllText(
            htmlPath,
            """
            <!doctype html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8" />
              <title>季度交互原型报告</title>
              <style>
                body { font-family: "Segoe UI", sans-serif; margin: 24px; background: #ffffff; color: #1f2328; }
                .card { border: 1px solid #d0d7de; border-radius: 8px; padding: 16px; }
              </style>
            </head>
            <body>
              <div class="card">
                <h1>季度交互原型报告</h1>
                <p id="status">静态内容已就绪。</p>
              </div>
            </body>
            </html>
            """,
            Encoding.UTF8);

        var indexBytes = Encoding.UTF8.GetBytes(
            """
            <!doctype html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8" />
              <title>多文件作品示例</title>
              <link rel="stylesheet" href="assets/style.css" />
            </head>
            <body>
              <main class="shell">
                <h1>HarnessHub 网页作品</h1>
                <p id="msg">默认静态隔离展示。</p>
                <button id="ping">点击交互</button>
              </main>
              <script src="assets/app.js"></script>
            </body>
            </html>
            """);
        var cssBytes = Encoding.UTF8.GetBytes("body { margin: 0; padding: 20px; font-family: 'Segoe UI', sans-serif; background: #fff; color: #1b1f23; }");
        var jsBytes = Encoding.UTF8.GetBytes("document.getElementById('ping')?.addEventListener('click', () => { document.getElementById('msg').textContent = '交互模式已运行'; });");
        var binBytes = new byte[] { 0x00, 0xFF, 0x01, 0x02, 0xFE, 0x7F };

        var artifactId = "11111111-2222-3333-4444-555555555555";
        var rawFiles = new (string Path, byte[] Bytes)[]
        {
            ("assets/app.js", jsBytes),
            ("assets/icon.bin", binBytes),
            ("assets/style.css", cssBytes),
            ("index.html", indexBytes)
        };
        var hhwebJson = BuildHhwebJson(artifactId, parentRevision: null, title: "交互看板作品", entry: "index.html", rawFiles);
        var hhwebPath = Path.Combine(tempRoot, "dashboard.hhweb");
        File.WriteAllBytes(hhwebPath, hhwebJson);

        var parsed = WebArtifactPackage.ParseFile(hhwebPath);
        Assert(parsed.ArtifactId == artifactId && parsed.Title == "交互看板作品" && parsed.Entry == "index.html" && parsed.Files.Count == 4,
            "valid .hhweb failed to parse expected metadata");

        var materialized = WebArtifactPackage.MaterializeArtifact(parsed);
        Assert(materialized.RootDirectory.StartsWith(WebArtifactPackage.ResolvePreviewCacheRoot(), StringComparison.OrdinalIgnoreCase),
            "materialized preview must live inside the isolated preview cache");
        Assert(Directory.GetFileSystemEntries(workspaceDir).Length == 0,
            "materializing .hhweb must never write into a workspace directory");

        // Contract negative checks aligned with Receiver common/web-artifacts.mjs.
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "bad-format", "index.html", rawFiles, formatOverride: "other/1")), "wrong format");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson("11111111-2222-3333-4444-55555555555A", null, "upper-uuid", "index.html", rawFiles)), "uppercase artifact_id");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson("not-a-uuid", null, "bad-id", "index.html", rawFiles)), "invalid artifact_id");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "bad-rev", "index.html", rawFiles, revisionOverride: new string('a', 64))), "tampered revision");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "bad-entry", "assets/app.js", rawFiles)), "non-html entry");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "missing-entry", "missing.html", rawFiles)), "missing entry");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, " extra ", "index.html", rawFiles)), "untrimmed title");

        // Extra manifest field must be rejected.
        var withExtra = Encoding.UTF8.GetString(hhwebJson).TrimEnd('}') + ",\"extra\":1}";
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(Encoding.UTF8.GetBytes(withExtra)), "extra manifest field");

        // Unsorted, duplicate, case-colliding, file/dir collision, and NFC/NFD Unicode collision.
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "unsorted", "index.html",
            [("index.html", indexBytes), ("assets/app.js", jsBytes)])), "unsorted files");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "dup", "index.html",
            [("index.html", indexBytes), ("index.html", indexBytes)])), "duplicate paths");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "case-collision", "index.html",
            [("Assets/a.css", cssBytes), ("assets/a.css", cssBytes), ("index.html", indexBytes)])), "case collision");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "file-dir-collision", "index.html",
            [("assets", cssBytes), ("assets/a.css", cssBytes), ("index.html", indexBytes)])), "file/directory collision");
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(BuildHhwebJson(artifactId, null, "nfc-collision", "index.html",
            [("cafe\u0301.css", cssBytes), ("caf\u00e9.css", cssBytes), ("index.html", indexBytes)])), "NFC normalization collision");

        // Full Receiver private, credential, env, staging, and Windows portability path checks.
        foreach (var badPath in new[]
        {
            "../escape.html",
            "assets/../../escape.html",
            "/abs/index.html",
            "assets\\win.css",
            "C:evil.html",
            "file.",
            "file ",
            "CONIN$.html",
            "COM\u00B9.html",
            ".harness/secret.html",
            ".git/config",
            ".hg/store",
            ".svn/entries",
            ".ssh/id_rsa",
            ".gnupg/secring.gpg",
            ".aws/credentials",
            ".agent/notes.md",
            ".agents/notes.md",
            ".codex/config.toml",
            ".claude/settings.json",
            ".config/app.json",
            ".cursor/rules",
            "connector-state/state.json",
            ".npmrc",
            ".netrc",
            ".pypirc",
            ".git-credentials",
            ".env",
            ".env.local",
            ".envrc",
            "token.env",
            "credentials.json",
            "auth.json",
            "cert.pem",
            "private.key",
            ".hhweb-verified",
            ".hhweb-publish-11111111-2222-3333-4444-555555555555.hhweb"
        })
        {
            ExpectArtifactError(() => WebArtifactPackage.ValidateRelativePath(badPath), $"forbidden path {badPath}");
        }

        // File SHA-256 mismatch.
        var badShaJson = BuildHhwebJson(artifactId, null, "bad-file-sha", "index.html", rawFiles, corruptFirstFileSha: true);
        ExpectArtifactError(() => WebArtifactPackage.ParseBytes(badShaJson), "corrupt file sha256");

        // Existing directory with .harness or .env must be rejected.
        var poisonedDir = Path.Combine(tempRoot, "poisoned-dir");
        Directory.CreateDirectory(Path.Combine(poisonedDir, ".harness"));
        File.WriteAllBytes(Path.Combine(poisonedDir, "index.html"), indexBytes);
        File.WriteAllText(Path.Combine(poisonedDir, ".harness", "private.txt"), "secret");
        ExpectArtifactError(() => WebArtifactPackage.ValidateExistingDirectory(poisonedDir, "index.html"), "private .harness folder in existing directory");

        return (htmlPath, hhwebPath, workspaceDir);
    }

    private static void CheckExports(string tempRoot, string htmlPath, string hhwebPath)
    {
        var savedHtmlTarget = Path.Combine(tempRoot, "exported", "my-report.html");
        AttachmentExport.SaveFilePickerOverride = (_, _) => savedHtmlTarget;
        var saved = AttachmentExport.SaveFileAs(htmlPath, "report-preview.html");
        Assert(saved is not null && File.Exists(saved) && File.ReadAllBytes(saved).SequenceEqual(File.ReadAllBytes(htmlPath)),
            "SaveFileAs did not copy HTML attachment bytes accurately");

        var exportParent = Path.Combine(tempRoot, "exported-artifacts");
        Directory.CreateDirectory(exportParent);
        AttachmentExport.SaveFolderPickerOverride = _ => exportParent;
        var savedDir = AttachmentExport.SaveArtifactFolder(hhwebPath, "交互看板作品");
        Assert(savedDir is not null && Directory.Exists(savedDir)
               && File.Exists(Path.Combine(savedDir, "index.html"))
               && File.Exists(Path.Combine(savedDir, "assets", "style.css"))
               && File.Exists(Path.Combine(savedDir, "assets", "app.js")),
            "SaveArtifactFolder did not unpack the complete directory structure");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetWindow(nint handle, uint command);

    private static bool IsAbove(Window front, Window back)
    {
        const uint Previous = 3; // GW_HWNDPREV
        var frontHandle = new System.Windows.Interop.WindowInteropHelper(front).Handle;
        var backHandle = new System.Windows.Interop.WindowInteropHelper(back).Handle;
        for (var handle = GetWindow(backHandle, Previous); handle != 0; handle = GetWindow(handle, Previous))
            if (handle == frontHandle) return true;
        return false;
    }

    private static void CheckHtmlPreviewWindowOrder(string htmlPath)
    {
        using var fixture = Phase1MainWindowFixture.Open(width: 1080, height: 760, railExpanded: false);
        var main = fixture.Window;
        main.ShowActivated = true;
        WebCardPreviewRenderer.RendererOverride = new SyntheticCardSnapshotRenderer();
        var chat = fixture.Shell.Groups[1];
        var html = new MessageAttachmentViewModel("file", "demo.html", "text/html",
            new FileInfo(htmlPath).Length, null, null, htmlPath, null);
        chat.AppendTimeline(new MessageItemViewModel(null, "", DateTimeOffset.Now)
            { MessageId = Guid.NewGuid(), Attachments = [html] }, DateTimeOffset.Now);
        fixture.Shell.SelectedGroup = chat;
        var pop = new ChatWindow(new ChatWindowViewModel(fixture.Shell, chat))
            { Width = 900, Height = 660, ShowInTaskbar = false };
        pop.Show();

        WebPreviewWindow OpenFrom(Window caller, string buttonName)
        {
            caller.Activate();
            Button? CardButton() => Descendants<Button>(caller).FirstOrDefault(b => b.IsVisible
                && b.Name == buttonName && ReferenceEquals(b.DataContext, html));
            WaitFor(() => caller.IsActive && CardButton() is not null, timeoutMs: 10000,
                describe: () => $"{caller.GetType().Name}: active={caller.IsActive}, image={html.HasInlinePreviewImage}, button={CardButton() is not null}");
            ((IInvokeProvider)new ButtonAutomationPeer(CardButton()!).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => WebPreviewWindow.OpenCount == 1);
            var preview = Application.Current.Windows.OfType<WebPreviewWindow>().Single();
            WaitFor(() => preview.IsActive && preview.WindowState != WindowState.Minimized && !preview.ViewModel.IsLoading
                && (preview.ViewModel.IsRuntimeUnavailable || preview.NavigationCompletedCountForTest > 0),
                timeoutMs: 15000, describe: () => $"HTML preview active={preview.IsActive}, navigations={preview.NavigationCompletedCountForTest}");
            Drain();
            Assert(preview.Owner is null && preview.ShowInTaskbar && !preview.Topmost
                && OwnedWindowFocus.GetReturnTarget(preview) == caller && IsAbove(preview, caller),
                "HTML preview was not independent of its caller");
            caller.Activate();
            WaitFor(() => caller.IsActive && !preview.IsActive && IsAbove(caller, preview),
                describe: () => $"{caller.GetType().Name}: active={caller.IsActive}, preview active={preview.IsActive}, caller above={IsAbove(caller, preview)}");
            Assert(preview.IsVisible && preview.WindowState != WindowState.Minimized, "blur hid the HTML preview");
            return preview;
        }

        try
        {
            var preview = OpenFrom(pop, "WebCardCanvasButton");
            preview.WindowState = WindowState.Minimized;
            Assert(ReferenceEquals(preview, OpenFrom(main, "WebPopOutButton")), "HTML preview was duplicated on reopen");
            pop.Close();
            Drain();
            Assert(preview.IsVisible, "closing the previous chat closed the reused preview");
            CheckTwoPreviewWindows(main, preview);
            main.Close();
            Drain();
            Assert(!preview.IsVisible && WebPreviewWindow.OpenCount == 0, "closing the latest caller leaked its preview");
            Console.WriteLine("PASS: HTML preview opens and reopens independently, yields z-order and follows the latest caller");
        }
        finally
        {
            if (pop.IsLoaded) pop.Close();
            pop.ViewModel.Detach();
            WebPreviewWindow.CloseAll();
            WebCardPreviewRenderer.RendererOverride = null;
            WebCardPreviewRenderer.ResetForTests();
        }
    }

    private static void CheckTwoPreviewWindows(MainWindow main, WebPreviewWindow preview)
    {
        main.WindowState = WindowState.Maximized;
        main.Activate();
        WaitFor(() => main.IsActive && main.WindowState == WindowState.Maximized && IsAbove(main, preview));
        var rail = (GroupRail)main.FindName("Rail");
        var usageButton = (Button)rail.FindName("UsageDashboardAction");
        Drain();
        usageButton.Command.Execute(usageButton.CommandParameter);
        WaitFor(() => Application.Current.Windows.OfType<UsageDashboardWindow>().Any(window => window.IsActive),
            timeoutMs: 12000, describe: () => $"usage count={Application.Current.Windows.OfType<UsageDashboardWindow>().Count()}, main active={main.IsActive}, preview active={preview.IsActive}");
        var usage = Application.Current.Windows.OfType<UsageDashboardWindow>().Single();

        void VerifyOrder(Window first, Window second, Window third)
        {
            Drain();
            Assert(first.IsActive && IsAbove(first, second) && IsAbove(second, third)
                && main.WindowState == WindowState.Maximized && preview.IsVisible && usage.IsVisible
                && preview.WindowState == WindowState.Normal && usage.WindowState == WindowState.Normal,
                $"expected windows from front to back: {first.GetType().Name}, {second.GetType().Name}, {third.GetType().Name}");
        }

        try
        {
            // Opening Usage from the foreground main window differs from switching directly between two tools.
            VerifyOrder(usage, main, preview);
            preview.Activate();
            VerifyOrder(preview, usage, main);
            usage.Activate();
            VerifyOrder(usage, preview, main);
            preview.Activate();
            VerifyOrder(preview, usage, main);
            main.Activate();
            VerifyOrder(main, preview, usage);
            Console.WriteLine("PASS: HTML and Usage switch in front of the maximized main window until it is activated");
        }
        finally { usage.Close(); }
    }

    private static void CheckGalleryWebCards(string tempRoot, string htmlPath, string hhwebPath, string? screenshots)
    {
        var realProbe = WebPreviewRuntime.Probe();
        WebPreviewRuntime.ProbeOverride = null;
        WebPreviewRuntime.SkipNativeHostCreationForTests = false;
        WebCardPreviewRenderer.ResetForTests();
        WebCardPreviewRenderer.RendererOverride = realProbe.IsAvailable ? null : new SyntheticCardSnapshotRenderer();

        var imgPath = Path.Combine(tempRoot, "thumb.png");
        File.WriteAllBytes(imgPath, CreateSolidPng(16, 16, Color.FromRgb(80, 140, 180)));

        var mdPath = Path.Combine(tempRoot, "notes.md");
        File.WriteAllText(mdPath, "# 说明", Encoding.UTF8);

        var files = new AttachmentFiles(tempRoot);
        var img = new MessageAttachmentViewModel("image", "thumb.png", "image/png", new FileInfo(imgPath).Length, 16, 16, imgPath, files);
        _ = img.Thumbnail;
        WaitFor(() => img.HasThumbnail, describe: () => "img thumbnail did not load");

        var htmlItem = new MessageAttachmentViewModel("file", "report-preview.html", "text/html", new FileInfo(htmlPath).Length, null, null, htmlPath, null);
        var artifactItem = new MessageAttachmentViewModel("file", "dashboard.hhweb", WebArtifactPackage.MediaType, new FileInfo(hhwebPath).Length, null, null, hhwebPath, null);
        var mdItem = new MessageAttachmentViewModel("file", "notes.md", "text/markdown", new FileInfo(mdPath).Length, null, null, mdPath, null);

        var gallery = new AttachmentGallery { Attachments = [img, htmlItem, artifactItem, mdItem] };
        var host = new Border { Padding = new Thickness(16), Child = gallery };
        host.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.ReadingSolid");

        var launched = new List<(WebPreviewTarget Target, WebPreviewOpenOptions Options)>();
        WebPreviewLauncher.Override = (target, options, _) => launched.Add((target, options));

        var window = Show(host, 560, 780, "HarnessHub synthetic inline web cards check");
        try
        {
            WaitFor(
                () => htmlItem.WebCardTitle == "季度交互原型报告"
                      && artifactItem.WebCardTitle == "交互看板作品"
                      && artifactItem.HasWebRevision
                      && htmlItem.HasInlinePreviewImage
                      && artifactItem.HasInlinePreviewImage,
                timeoutMs: 18_000,
                describe: () => $"htmlReady={htmlItem.HasInlinePreviewImage} ({htmlItem.InlinePreviewNotice}), artifactReady={artifactItem.HasInlinePreviewImage} ({artifactItem.InlinePreviewNotice})");
            Drain();

            // Shared single offscreen WebView2 host + strict concurrency = 1.
            Assert(WebCardPreviewRenderer.ActiveHostCount <= 1 && WebCardPreviewRenderer.MaxConcurrentRendersObserved <= 1,
                $"expected <=1 shared offscreen host & concurrency=1, got hosts={WebCardPreviewRenderer.ActiveHostCount}, maxConc={WebCardPreviewRenderer.MaxConcurrentRendersObserved}");

            // Rendered images must have valid dimensions and real drawn content (not an empty solid box).
            Assert(htmlItem.InlinePreviewImage is BitmapSource htmlBmp && htmlBmp.PixelWidth > 0 && htmlBmp.PixelHeight > 0 && HasNonUniformPixels(htmlBmp),
                "HTML inline card did not capture a real rendered webpage preview");
            Assert(artifactItem.InlinePreviewImage is BitmapSource artBmp && artBmp.PixelWidth > 0 && artBmp.PixelHeight > 0 && HasNonUniformPixels(artBmp),
                ".hhweb inline card did not capture a real rendered multi-file webpage preview");

            var webCards = (ItemsControl)gallery.FindName("WebCards");
            var fileRows = (ItemsControl)gallery.FindName("FileRows");
            var imageTiles = (ItemsControl)gallery.FindName("ImageTiles");

            Assert(imageTiles.Items.Count == 1, "image should stay in ImageTiles");
            Assert(webCards.Items.Count == 2 && webCards.IsVisible, "HTML and .hhweb should render in WebCards");
            Assert(fileRows.Items.Count == 1, "only non-web file should stay in FileRows");

            var buttons = Descendants<Button>(webCards).ToArray();
            var saveArtifactForArtifact = buttons.Single(b => b.Name == "WebSaveArtifactButton" && ReferenceEquals(b.DataContext, artifactItem));
            var saveAsForArtifact = buttons.Single(b => b.Name == "WebSaveAsButton" && ReferenceEquals(b.DataContext, artifactItem));
            var saveAsForHtml = buttons.Single(b => b.Name == "WebSaveAsButton" && ReferenceEquals(b.DataContext, htmlItem));
            var saveArtifactForHtml = buttons.Single(b => b.Name == "WebSaveArtifactButton" && ReferenceEquals(b.DataContext, htmlItem));
            var sourceTabForArtifact = buttons.Single(b => b.Name == "WebCardSourceTabButton" && ReferenceEquals(b.DataContext, artifactItem));
            var previewTabForArtifact = buttons.Single(b => b.Name == "WebCardPreviewTabButton" && ReferenceEquals(b.DataContext, artifactItem));
            var popOutForArtifact = buttons.Single(b => b.Name == "WebPopOutButton" && ReferenceEquals(b.DataContext, artifactItem));
            var canvasForHtml = buttons.Single(b => b.Name == "WebCardCanvasButton" && ReferenceEquals(b.DataContext, htmlItem));

            Assert(saveArtifactForArtifact.IsVisible && !saveAsForArtifact.IsVisible && saveAsForHtml.IsVisible && !saveArtifactForHtml.IsVisible,
                ".hhweb card should offer full artifact export without exposing raw .hhweb package save");
            Assert(htmlItem.IsInlinePreviewMode && artifactItem.IsInlinePreviewMode,
                "inline web cards must default to rendered 界面 mode");
            Assert(htmlItem.WebKindBadgeText == "HTML 文件预览" && artifactItem.WebKindBadgeText == "HTML 文件预览",
                $"expected unified HTML 文件预览 badge, got '{htmlItem.WebKindBadgeText}' / '{artifactItem.WebKindBadgeText}'");
            Assert(htmlItem.IsCardExpanded && artifactItem.IsCardExpanded, "HTML preview cards must start expanded");

            // Collapse and expand card via header toggle button.
            var toggleForHtml = buttons.Single(b => b.Name == "WebCardToggleButton" && ReferenceEquals(b.DataContext, htmlItem));
            var bodyForHtml = Descendants<Grid>(webCards).Single(g => g.Name == "WebCardBody" && ReferenceEquals(g.DataContext, htmlItem));
            Assert(bodyForHtml.IsVisible, "expanded card body must be visible");
            ((IInvokeProvider)new ButtonAutomationPeer(toggleForHtml).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(!htmlItem.IsCardExpanded && !bodyForHtml.IsVisible, "clicking header toggle must collapse HTML preview card body");
            Save(window, screenshots, "web-cards-collapsed.png");
            ((IInvokeProvider)new ButtonAutomationPeer(toggleForHtml).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(htmlItem.IsCardExpanded && bodyForHtml.IsVisible, "clicking header toggle again must expand HTML preview card body");

            Save(host, screenshots, "web-cards-light.png");
            SwitchPalette("Dark");
            Drain();
            Save(host, screenshots, "web-cards-dark.png");
            SwitchPalette("Light");
            Drain();

            // Switch .hhweb card top-right from 界面 -> 源码 and exercise multi-file chip switching.
            var rendersBeforeToggle = WebCardPreviewRenderer.TotalRenderCalls;
            ((IInvokeProvider)new ButtonAutomationPeer(sourceTabForArtifact).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(artifactItem.IsInlineSourceMode && artifactItem.InlineSourceText.Contains("HarnessHub 网页作品", StringComparison.Ordinal)
                   && artifactItem.HasMultipleInlineSourceFiles,
                "switching .hhweb card to 源码 did not display entry HTML source and multi-file list");

            var fileList = Descendants<ListBox>(webCards).Single(lb => lb.Name == "WebCardFileList" && ReferenceEquals(lb.DataContext, artifactItem));
            Assert(fileList.IsVisible && fileList.Items.Count == 4, "multi-file .hhweb inline source must show file switcher");
            artifactItem.SelectedInlineSourceFile = artifactItem.InlineSourceFiles.Single(f => f.RelativePath == "assets/app.js");
            Drain();
            Assert(artifactItem.InlineSourceText.Contains("交互模式已运行", StringComparison.Ordinal),
                "switching inline .hhweb source file to assets/app.js did not update source text");
            Save(host, screenshots, "web-cards-source-multifile.png");

            artifactItem.SelectedInlineSourceFile = artifactItem.InlineSourceFiles.Single(f => f.RelativePath == "assets/icon.bin");
            Drain();
            Assert(artifactItem.HasInlineSourceNotice, "selecting binary file inside inline .hhweb source must show friendly notice");

            // Pop-out while on 源码 opens standalone WebPreviewWindow on Source tab; clicking canvas on HTML opens Preview tab.
            ((IInvokeProvider)new ButtonAutomationPeer(popOutForArtifact).GetPattern(PatternInterface.Invoke)!).Invoke();
            ((IInvokeProvider)new ButtonAutomationPeer(canvasForHtml).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(launched.Count == 2
                   && launched[0].Target is WebArtifactPackagePreviewTarget && launched[0].Options.InitialTab == WebPreviewTab.Source
                   && launched[1].Target is SingleHtmlPreviewTarget && launched[1].Options.InitialTab == WebPreviewTab.Preview,
                "clicking pop-out/canvas did not launch expected standalone WebPreviewWindow targets");

            // Switch .hhweb back to 界面 -> must restore from cache with ZERO additional renders.
            ((IInvokeProvider)new ButtonAutomationPeer(previewTabForArtifact).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(artifactItem.IsInlinePreviewMode && artifactItem.HasInlinePreviewImage
                   && WebCardPreviewRenderer.TotalRenderCalls == rendersBeforeToggle,
                "switching back to 界面 should hit cache without triggering a redundant WebView2 render");

            // Verify card download / save full artifact buttons write real files.
            var cardSavedHtml = Path.Combine(tempRoot, "card-saved", "report-from-card.html");
            var cardSavedArtifactParent = Directory.CreateDirectory(Path.Combine(tempRoot, "card-saved-artifacts")).FullName;
            AttachmentExport.SaveFilePickerOverride = (_, _) => cardSavedHtml;
            AttachmentExport.SaveFolderPickerOverride = _ => cardSavedArtifactParent;
            ((IInvokeProvider)new ButtonAutomationPeer(saveAsForHtml).GetPattern(PatternInterface.Invoke)!).Invoke();
            ((IInvokeProvider)new ButtonAutomationPeer(saveArtifactForArtifact).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => File.Exists(cardSavedHtml) && Directory.GetDirectories(cardSavedArtifactParent).Length == 1,
                describe: () => "inline card save buttons did not write expected HTML / artifact folder");

            var mineBubble = new Border
            {
                Padding = new Thickness(14),
                CornerRadius = new CornerRadius(12),
                Child = new AttachmentGallery { Attachments = [htmlItem] }
            };
            mineBubble.SetResourceReference(Border.BackgroundProperty, "Brush.Bubble.MineFill");
            if (Application.Current.TryFindResource("Palette.Mine") is ResourceDictionary minePalette)
            {
                mineBubble.Resources.MergedDictionaries.Add(minePalette);
            }

            var mineWin = Show(mineBubble, 520, 410, "HarnessHub synthetic outgoing web card");
            try
            {
                WaitFor(() => htmlItem.HasInlinePreviewImage);
                Drain();
                Save(mineBubble, screenshots, "web-cards-outgoing.png");
            }
            finally
            {
                mineWin.Close();
            }
        }
        finally
        {
            WebPreviewLauncher.Override = null;
            window.Close();
            Drain();
            Assert(!htmlItem.IsInlineAttached && !artifactItem.IsInlineAttached,
                "closing AttachmentGallery window must detach web cards");
            WebCardPreviewRenderer.RendererOverride = null;
            WebCardPreviewRenderer.ResetForTests();
        }
    }

    private static void CheckChatViewStandaloneCollapsibleHtmlCards(string htmlPath, string hhwebPath, string? screenshots)
    {
        var friend = new HarnessHub.Client.ViewModels.Members.MemberViewModel(
            "合成前端好友", "", Colors.Teal, Colors.SteelBlue,
            HarnessHub.Client.ViewModels.Members.Presence.Idle, "", []);
        var htmlAttachment = new MessageAttachmentViewModel("file", "demo.html", "text/html", new FileInfo(htmlPath).Length, null, null, htmlPath, null);
        var artifactAttachment = new MessageAttachmentViewModel("file", "dashboard.hhweb", WebArtifactPackage.MediaType, new FileInfo(hhwebPath).Length, null, null, hhwebPath, null);
        var plainFile = new MessageAttachmentViewModel("file", "notes.txt", "text/plain", 32, null, null, htmlPath, null);

        // Separate the author groups so the second message gets its own header.
        var mixedMessage = new MessageItemViewModel(friend, "已生成预览，请查看下方独立卡片。", DateTimeOffset.UtcNow.AddMinutes(-6))
        {
            Attachments = [plainFile, htmlAttachment]
        };
        var htmlOnlyMessage = new MessageItemViewModel(friend, "", DateTimeOffset.UtcNow)
        {
            Attachments = [artifactAttachment]
        };

        Assert(mixedMessage.HasBubbleContent && mixedMessage.BubbleAttachments.Count == 1 && mixedMessage.WebAttachments.Count == 1,
            "mixed message must keep regular files in BubbleAttachments and split HTML preview into WebAttachments");
        Assert(!htmlOnlyMessage.HasBubbleContent && htmlOnlyMessage.BubbleAttachments.Count == 0 && htmlOnlyMessage.WebAttachments.Count == 1,
            "HTML-only message must hide empty Bubble and render standalone WebAttachments card");

        var group = new HarnessHub.Client.ViewModels.GroupViewModel(
            "HTML 独立卡片验证", "", [Colors.Teal, Colors.SteelBlue], [friend], new DummyChatChannel());
        group.Items.Add(mixedMessage);
        group.Items.Add(htmlOnlyMessage);

        var chatView = new ChatView { DataContext = new StandaloneChatHost(group) };
        var host = new Window
        {
            Content = chatView,
            Width = 960,
            Height = 760,
            ShowActivated = false,
            ShowInTaskbar = false,
            Background = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid")
        };

        try
        {
            host.Show();
            Drain();
            WaitFor(() => Descendants<ContentControl>(chatView).Count(cc => cc.Name == "StandaloneWebCardsHost" && cc.IsVisible) == 2,
                describe: () => "StandaloneWebCardsHost did not mount for both messages in ChatView");

            var hosts = Descendants<ContentControl>(chatView).Where(cc => cc.Name == "StandaloneWebCardsHost").ToArray();
            var bubbles = Descendants<Border>(chatView).Where(b => b.Name == "Bubble").ToArray();
            Assert(hosts.Length == 2 && bubbles.Length == 2, $"expected 2 StandaloneWebCardsHost and 2 Bubble elements, got {hosts.Length}/{bubbles.Length}");

            // Verify every StandaloneWebCardsHost is strictly OUTSIDE any Bubble ancestor.
            foreach (var cardHost in hosts)
            {
                for (DependencyObject? current = VisualTreeHelper.GetParent(cardHost); current is not null; current = VisualTreeHelper.GetParent(current))
                {
                    if (current is Border { Name: "Bubble" })
                    {
                        throw new InvalidOperationException("StandaloneWebCardsHost must render outside chat Bubble");
                    }
                }
            }

            // Mixed message keeps Bubble visible; HTML-only message collapses empty Bubble and shows the shared author header.
            var mixedBubble = bubbles.Single(b => ReferenceEquals(b.DataContext, mixedMessage));
            var htmlOnlyBubble = bubbles.Single(b => ReferenceEquals(b.DataContext, htmlOnlyMessage));
            var htmlOnlyAuthorHeader = Descendants<WrapPanel>(chatView).Single(p => p.Name == "Header" && ReferenceEquals(p.DataContext, htmlOnlyMessage));
            Assert(mixedBubble.IsVisible, "mixed text + HTML message must keep text Bubble visible");
            Assert(!htmlOnlyBubble.IsVisible && htmlOnlyAuthorHeader.IsVisible,
                "HTML-only message must hide empty Bubble and show its author header");

            Save(host, screenshots, "chat-standalone-html-cards-light.png");
            SwitchPalette("Dark");
            Drain();
            Save(host, screenshots, "chat-standalone-html-cards-dark.png");
            SwitchPalette("Light");
            Drain();

            host.Width = 520;
            Drain();
            Save(host, screenshots, "chat-standalone-html-cards-narrow.png");

            // Collapse card inside ChatView and verify WebCardBody collapses.
            var toggleBtn = Descendants<Button>(chatView).Single(b => b.Name == "WebCardToggleButton" && ReferenceEquals(b.DataContext, htmlAttachment));
            ((IInvokeProvider)new ButtonAutomationPeer(toggleBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(!htmlAttachment.IsCardExpanded, "collapsing standalone HTML card in ChatView did not fold card");
        }
        finally
        {
            host.Close();
            Drain();
        }
    }

    private sealed class DummyChatChannel : HarnessHub.Client.ViewModels.IMessageChannel
    {
        public Task<HarnessHub.Client.ViewModels.SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new HarnessHub.Client.ViewModels.SendOutcome(SendState.Received, Guid.NewGuid()));
    }

    private sealed class StandaloneChatHost(HarnessHub.Client.ViewModels.GroupViewModel selectedGroup)
    {
        public HarnessHub.Client.ViewModels.GroupViewModel SelectedGroup { get; } = selectedGroup;
    }

    private static void CheckInlineCardFallbackRecyclingScrollAndFencedHtml(string tempRoot, string htmlPath, string hhwebPath, string? screenshots)
    {
        // 1. Missing WebView2 runtime fallback inside card -> auto-switches to 源码 with notice.
        var fallbackHtml = Path.Combine(tempRoot, "fallback-card.html");
        File.WriteAllText(fallbackHtml, "<!doctype html><html><head><title>无运行时降级页</title></head><body><h1>仅源码可见</h1></body></html>", Encoding.UTF8);
        var snapshotCacheDir = Path.Combine(WebArtifactPackage.ResolvePreviewCacheRoot(), "snapshots");
        if (Directory.Exists(snapshotCacheDir))
        {
            try { Directory.Delete(snapshotCacheDir, recursive: true); } catch (IOException) { }
        }

        WebCardPreviewRenderer.ResetForTests();
        WebCardPreviewRenderer.RendererOverride = null;
        WebPreviewRuntime.ProbeOverride = new MissingRuntimeProbe();
        WebPreviewRuntime.SkipNativeHostCreationForTests = false;
        var fallbackItem = new MessageAttachmentViewModel("file", "fallback-card.html", "text/html", new FileInfo(fallbackHtml).Length, null, null, fallbackHtml, null);
        var fallbackGallery = new AttachmentGallery { Attachments = [fallbackItem] };
        var fallbackHost = new Border { Padding = new Thickness(16), Child = fallbackGallery };
        fallbackHost.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.ReadingSolid");
        var fallbackWin = Show(fallbackHost, 520, 410, "HarnessHub inline card fallback check");
        try
        {
            WaitFor(() => fallbackItem.InlineRuntimeUnavailable && fallbackItem.IsInlineSourceMode && fallbackItem.InlineSourceText.Contains("仅源码可见", StringComparison.Ordinal),
                describe: () => $"fallback card state: unavail={fallbackItem.InlineRuntimeUnavailable}, sourceMode={fallbackItem.IsInlineSourceMode}, notice='{fallbackItem.InlinePreviewNotice}'");
            Drain();
            var banner = Descendants<Border>(fallbackGallery).Single(b => b.Name == "WebCardFallbackBanner");
            Assert(banner.IsVisible, "missing-runtime fallback banner must be visible inside card");
            Save(fallbackHost, screenshots, "web-cards-fallback-source.png");
        }
        finally
        {
            fallbackWin.Close();
            Drain();
            WebPreviewRuntime.ProbeOverride = null;
        }

        // 2. Container recycling & rebuild + bounded LRU memory cache + virtualized chat ListBox scrolling.
        WebCardPreviewRenderer.ResetForTests();
        var syntheticRenderer = new SyntheticCardSnapshotRenderer();
        WebCardPreviewRenderer.RendererOverride = syntheticRenderer;
        WebCardPreviewRenderer.MaxMemoryCacheEntriesOverride = 4;

        try
        {
            var cardA = new MessageAttachmentViewModel("file", "report-preview.html", "text/html", new FileInfo(htmlPath).Length, null, null, htmlPath, null);
            var cardB = new MessageAttachmentViewModel("file", "dashboard.hhweb", WebArtifactPackage.MediaType, new FileInfo(hhwebPath).Length, null, null, hhwebPath, null);
            var reuseGallery = new AttachmentGallery { Attachments = [cardA] };
            var reuseHost = new Border { Padding = new Thickness(12), Child = reuseGallery };
            reuseHost.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.ReadingSolid");
            var reuseWin = Show(reuseHost, 520, 360, "HarnessHub inline card recycle check");
            try
            {
                WaitFor(() => cardA.HasInlinePreviewImage, describe: () => "cardA did not render before recycle");
                cardA.ShowInlineSourceCommand.Execute(null);
                WaitFor(() => cardA.IsInlineSourceMode && cardA.InlineSourceText.Contains("季度交互原型报告", StringComparison.Ordinal));

                // Recycle same AttachmentGallery container to cardB.
                reuseGallery.Attachments = [cardB];
                WaitFor(() => !cardA.IsInlineAttached && !cardA.HasInlinePreviewImage && cardB.HasInlinePreviewImage,
                    describe: () => $"recycle failed: cardAAttached={cardA.IsInlineAttached}, cardAImg={cardA.HasInlinePreviewImage}, cardBImg={cardB.HasInlinePreviewImage}");
                Assert(cardB.IsInlinePreviewMode, "recycling container must not leak cardA's 源码 mode into cardB");

                // Rebuild back to cardA -> preserves cardA's 源码 mode & switching back to 界面 hits LRU cache.
                var rendersBeforeRestore = WebCardPreviewRenderer.TotalRenderCalls;
                reuseGallery.Attachments = [cardA];
                Drain();
                Assert(cardA.IsInlineAttached && cardA.IsInlineSourceMode && cardA.InlineSourceText.Contains("季度交互原型报告", StringComparison.Ordinal),
                    "re-binding cardA after recycle did not restore its source mode cleanly");
                cardA.ShowInlinePreviewCommand.Execute(null);
                Drain();
                Assert(cardA.HasInlinePreviewImage && WebCardPreviewRenderer.TotalRenderCalls == rendersBeforeRestore,
                    "restoring cardA to 界面 after recycle should hit LRU cache without re-rendering");
            }
            finally
            {
                reuseWin.Close();
                Drain();
            }

            // Virtualized chat ListBox with 20 messages (recycling enabled).
            WebCardPreviewRenderer.ResetForTests();
            var scrollItems = new List<SyntheticChatWebRow>();
            for (var i = 0; i < 20; i++)
            {
                var p = Path.Combine(tempRoot, $"scroll-page-{i:D2}.html");
                File.WriteAllText(p, $"<!doctype html><html><head><title>滚动消息 #{i + 1}</title></head><body><h1>第 {i + 1} 条网页卡片</h1></body></html>", Encoding.UTF8);
                var vm = new MessageAttachmentViewModel("file", $"scroll-page-{i:D2}.html", "text/html", new FileInfo(p).Length, null, null, p, null);
                scrollItems.Add(new SyntheticChatWebRow($"好友 #{i + 1}", [vm]));
            }

            var template = new DataTemplate(typeof(SyntheticChatWebRow));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 4, 8, 8));
            borderFactory.SetValue(Border.PaddingProperty, new Thickness(10));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            borderFactory.SetResourceReference(Border.BackgroundProperty, "Brush.Bubble.Other");
            var stackFactory = new FrameworkElementFactory(typeof(StackPanel));
            var headerFactory = new FrameworkElementFactory(typeof(TextBlock));
            headerFactory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(SyntheticChatWebRow.Author)));
            headerFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            headerFactory.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            var galleryFactory = new FrameworkElementFactory(typeof(AttachmentGallery));
            galleryFactory.SetBinding(AttachmentGallery.AttachmentsProperty, new System.Windows.Data.Binding(nameof(SyntheticChatWebRow.Attachments)));
            stackFactory.AppendChild(headerFactory);
            stackFactory.AppendChild(galleryFactory);
            borderFactory.AppendChild(stackFactory);
            template.VisualTree = borderFactory;

            var listBox = new ListBox
            {
                ItemsSource = scrollItems,
                ItemTemplate = template,
                Height = 560,
                Width = 540,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent
            };
            VirtualizingPanel.SetIsVirtualizing(listBox, true);
            VirtualizingPanel.SetVirtualizationMode(listBox, VirtualizationMode.Recycling);
            ScrollViewer.SetCanContentScroll(listBox, true);

            var scrollWin = Show(listBox, 560, 580, "HarnessHub virtualized web cards scroll check");
            try
            {
                WaitFor(() => scrollItems[0].Attachments[0].HasInlinePreviewImage, describe: () => "first visible virtualized card did not render");
                Drain();
                Assert(WebCardPreviewRenderer.TotalRenderCalls < scrollItems.Count,
                    $"off-screen virtualized cards must stay lazy (rendered={WebCardPreviewRenderer.TotalRenderCalls}, total={scrollItems.Count})");
                Assert(!scrollItems[^1].Attachments[0].IsInlineAttached && !scrollItems[^1].Attachments[0].HasInlinePreviewImage,
                    "off-screen bottom card must not attach or render before scrolling");
                Assert(WebCardPreviewRenderer.MaxConcurrentRendersObserved <= 1,
                    $"card snapshot concurrency exceeded 1 ({WebCardPreviewRenderer.MaxConcurrentRendersObserved})");
                Save(listBox, screenshots, "web-cards-chat-scroll.png");

                // Scroll to bottom -> bottom card renders, top scrolled-off card detaches & releases memory, LRU stays bounded.
                listBox.ScrollIntoView(scrollItems[^1]);
                Drain();
                WaitFor(() => scrollItems[^1].Attachments[0].HasInlinePreviewImage, describe: () => "bottom card did not render after scroll");
                WaitFor(() => !scrollItems[0].Attachments[0].IsInlineAttached && !scrollItems[0].Attachments[0].HasInlinePreviewImage,
                    describe: () => "top scrolled-off card did not detach after virtualized scroll");
                Assert(WebCardPreviewRenderer.MemoryCacheCount <= 4,
                    $"LRU memory cache exceeded configured bound (count={WebCardPreviewRenderer.MemoryCacheCount})");

                // Scroll back to top -> top card re-attaches and renders cleanly.
                listBox.ScrollIntoView(scrollItems[0]);
                Drain();
                WaitFor(() => scrollItems[0].Attachments[0].HasInlinePreviewImage, describe: () => "top card did not rebuild cleanly after scrolling back up");
            }
            finally
            {
                scrollWin.Close();
                Drain();
            }

            // 3. Fenced ```html complete document vs ordinary snippet boundary (normal + progressive > 4096 chars).
            Assert(WebArtifactPackage.IsCompleteHtmlDocument("<!doctype html><html><head><title>T</title></head><body>Hi</body></html>"),
                "complete doctype HTML document must be recognized");
            Assert(WebArtifactPackage.IsCompleteHtmlDocument("<html lang=\"zh-CN\"><body>Hi</body></html>"),
                "paired <html>...</html> document must be recognized");
            Assert(!WebArtifactPackage.IsCompleteHtmlDocument("<div class=\"card\"><p>snippet</p></div>"),
                "ordinary HTML fragment must remain a normal code block");
            Assert(!WebArtifactPackage.IsCompleteHtmlDocument("<html>unclosed snippet"),
                "unclosed <html> fragment must remain a normal code block");

            var markdownBody = """
                下面是完整网页和普通片段对照：

                ```html
                <!doctype html>
                <html lang="zh-CN">
                <head><meta charset="utf-8"><title>内联围栏网页</title></head>
                <body><h1>完整 HTML 卡片</h1></body>
                </html>
                ```

                普通 HTML 片段应保持代码块：

                ```html
                <div class="chip">普通片段</div>
                ```

                ```csharp
                Console.WriteLine("plain code");
                ```
                """;
            var msgBox = new SelectableMessage { MaxWidth = 520 };
            var msgHost = new Border { Padding = new Thickness(14), Child = msgBox };
            msgHost.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.ReadingSolid");
            var msgWin = Show(msgHost, 560, 560, "HarnessHub fenced HTML check");
            try
            {
                RichText.SetText(msgBox, markdownBody);
                WaitFor(() => Descendants<AttachmentGallery>(msgBox).Any(), describe: () => "complete fenced ```html document did not mount AttachmentGallery card");
                var galleries = Descendants<AttachmentGallery>(msgBox).ToArray();
                Assert(galleries.Length == 1, $"expected exactly 1 embedded HTML card (fragment must stay code block), got {galleries.Length}");
                var fencedCard = galleries[0].Attachments!.Single();
                WaitFor(() => fencedCard.HasInlinePreviewImage && fencedCard.WebCardTitle == "内联围栏网页",
                    describe: () => $"fenced HTML card did not render (img={fencedCard.HasInlinePreviewImage}, title='{fencedCard.WebCardTitle}')");
                fencedCard.ShowInlineSourceCommand.Execute(null);
                WaitFor(() => fencedCard.IsInlineSourceMode && fencedCard.InlineSourceText.Contains("完整 HTML 卡片", StringComparison.Ordinal));
                Save(msgHost, screenshots, "web-cards-fenced-html.png");
            }
            finally
            {
                msgWin.Close();
                Drain();
            }

            // Progressive path (> 4096 chars) with complete ```html document.
            var paragraphUnit = new string('文', 380);
            var longProse = string.Join("\n\n", Enumerable.Range(1, 12).Select(n => $"第 {n} 段较长说明：{paragraphUnit}"));
            var progressiveMarkdown = longProse + "\n\n```html\n<!doctype html><html><head><title>渐进路径网页</title></head><body><p>OK</p></body></html>\n```";
            Assert(progressiveMarkdown.Length > 4096, "progressive test fixture must exceed 4096 characters");
            var progBox = new SelectableMessage { MaxWidth = 520 };
            var progHost = new Border { Padding = new Thickness(14), Child = progBox };
            progHost.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.ReadingSolid");
            var progWin = Show(progHost, 560, 560, "HarnessHub progressive fenced HTML check");
            try
            {
                RichText.SetText(progBox, progressiveMarkdown);
                WaitFor(() => Descendants<AttachmentGallery>(progBox).Any(), timeoutMs: 8000,
                    describe: () => "progressive markdown path did not cardify complete fenced ```html document");
                var progCard = Descendants<AttachmentGallery>(progBox).Single().Attachments!.Single();
                WaitFor(() => progCard.HasInlinePreviewImage && progCard.WebCardTitle == "渐进路径网页",
                    describe: () => $"progressive fenced HTML card did not render (img={progCard.HasInlinePreviewImage}, title='{progCard.WebCardTitle}')");
            }
            finally
            {
                progWin.Close();
                Drain();
            }
        }
        finally
        {
            WebCardPreviewRenderer.RendererOverride = null;
            WebCardPreviewRenderer.MaxMemoryCacheEntriesOverride = null;
            WebCardPreviewRenderer.ResetForTests();
        }
    }

    private sealed record SyntheticChatWebRow(string Author, IReadOnlyList<MessageAttachmentViewModel> Attachments);

    private sealed class SyntheticCardSnapshotRenderer : IWebCardSnapshotRenderer
    {
        public async Task<WebCardSnapshotResult> RenderAsync(MaterializedWebPreview preview, string cacheKey, CancellationToken cancellationToken)
        {
            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            var png = CreateBrowserMockPng(320, 180, Color.FromRgb(42, 118, 96));
            using var stream = new MemoryStream(png, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return new WebCardSnapshotResult(bmp);
        }
    }

    private static bool HasNonUniformPixels(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        if (pixels.Length < 8) return false;
        var b0 = pixels[0];
        var g0 = pixels[1];
        var r0 = pixels[2];
        for (var i = 4; i < pixels.Length; i += 16)
        {
            if (Math.Abs(pixels[i] - b0) > 6 || Math.Abs(pixels[i + 1] - g0) > 6 || Math.Abs(pixels[i + 2] - r0) > 6)
            {
                return true;
            }
        }

        return false;
    }

    private static void CheckPreviewWindowFallbackAndResponsive(string hhwebPath, string? screenshots)
    {
        WebPreviewRuntime.ProbeOverride = new MissingRuntimeProbe();
        WebPreviewRuntime.SkipNativeHostCreationForTests = false;

        var target = new WebArtifactPackagePreviewTarget(
            "check-fallback-hhweb",
            "交互看板作品",
            "dashboard.hhweb",
            hhwebPath,
            null,
            new FileInfo(hhwebPath).Length);

        var window = WebPreviewWindow.Open(target, new WebPreviewOpenOptions(WebPreviewTab.Preview));
        try
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            WaitFor(() => !window.ViewModel.IsLoading && window.ViewModel.Files.Count == 4);
            Drain();

            Assert(window.ViewModel.IsRuntimeUnavailable && window.ViewModel.IsSourceTab && window.ViewModel.ShowSourceSurface,
                "missing runtime must fall back directly to source view");
            Assert(((FrameworkElement)window.FindName("RuntimeFallbackBanner")).IsVisible, "runtime fallback banner must be visible");
            Assert(!((RadioButton)window.FindName("PreviewTabRadio")).IsEnabled, "preview tab radio must be disabled without runtime");
            Assert(((FrameworkElement)window.FindName("FileRailPanel")).IsVisible, "multi-file artifact should show file rail in wide window");
            Assert(window.ViewModel.SourceText.Contains("HarnessHub 网页作品", StringComparison.Ordinal), "entry HTML source did not load");

            window.ViewModel.SelectedFile = window.ViewModel.Files.Single(f => f.RelativePath == "assets/app.js");
            Drain();
            Assert(window.ViewModel.SourceText.Contains("交互模式已运行", StringComparison.Ordinal), "selecting JS file did not show its source");

            window.ViewModel.SelectedFile = window.ViewModel.Files.Single(f => f.RelativePath == "assets/icon.bin");
            Drain();
            Assert(window.ViewModel.HasSourceNotice && ((FrameworkElement)window.FindName("SourceNoticePanel")).IsVisible,
                "binary artifact file should show friendly notice instead of garbled text");

            window.ViewModel.SelectedFile = window.ViewModel.Files.Single(f => f.RelativePath == "index.html");
            Drain();
            Save(window, screenshots, "web-preview-fallback-source.png");

            window.Width = 560;
            window.Height = 640;
            Drain();
            Assert(!((FrameworkElement)window.FindName("FileRailPanel")).IsVisible
                   && ((FrameworkElement)window.FindName("NarrowFilePickerBar")).IsVisible,
                "narrow preview window must fold file rail into compact ComboBox");
            Save(window, screenshots, "web-preview-narrow-source.png");
        }
        finally
        {
            window.Close();
            WebPreviewRuntime.ProbeOverride = null;
        }
    }

    private static void CheckPreviewWindowLiveAndReusableEntry(string hhwebPath, string workspaceDir, string? screenshots)
    {
        var realProbe = WebPreviewRuntime.Probe();
        WebPreviewRuntime.ProbeOverride = realProbe.IsAvailable ? null : new AvailableRuntimeStubProbe();
        WebPreviewRuntime.SkipNativeHostCreationForTests = !realProbe.IsAvailable;

        var parsed = WebArtifactPackage.ParseFile(hhwebPath);
        var materialized = WebArtifactPackage.MaterializeArtifact(parsed);

        WebPreviewLauncher.OpenVerifiedDirectory(
            key: "verified-dir-check",
            title: parsed.Title,
            rootDirectory: materialized.RootDirectory,
            relativeEntryPath: parsed.Entry,
            revision: parsed.Revision,
            parentRevision: parsed.ParentRevision);

        var window = WebPreviewWindow.FindOpen("verified-dir-check");
        Assert(window is not null, "OpenVerifiedDirectory did not register and open WebPreviewWindow");
        try
        {
            window!.ShowActivated = false;
            window.ShowInTaskbar = false;
            WaitFor(() => !window.ViewModel.IsLoading && window.ViewModel.ShowWebViewSurface);
            Drain();

            Assert(!HarnessHub.Client.Behaviors.HubWindowChrome.GetUseBackdrop(window), "WebPreviewWindow must disable see-through backdrop");
            Assert(window.ViewModel.IsPreviewTab && window.ViewModel.IsInteractiveMode,
                "standalone WebPreviewWindow must default to local interactive mode");
            Assert(window.ViewModel.SecurityModeButtonText == "交互模式", "default interactive button text mismatch");
            Assert(window.ViewModel.SavePrimaryLabel == "另存为", $"expected SavePrimaryLabel '另存为', got '{window.ViewModel.SavePrimaryLabel}'");
            Assert(window.ViewModel.WindowTitle.EndsWith(" - HTML 文件预览", StringComparison.Ordinal)
                   && !window.ViewModel.WindowTitle.EndsWith(" - 网页预览", StringComparison.Ordinal),
                $"window title must use HTML 文件预览 suffix: '{window.ViewModel.WindowTitle}'");
            Assert(window.ViewModel.IsDesktopViewport && double.IsNaN(window.ViewModel.ViewportFrameWidth), "desktop viewport should fill available width");
            Assert(window.ResizeMode == ResizeMode.CanResize, "WebPreviewWindow must allow free resizing");

            var previewSurfaceElem = (FrameworkElement)window.FindName("PreviewSurface");
            Assert(previewSurfaceElem.Margin.Left == 6 && previewSurfaceElem.Margin.Right == 6 && previewSurfaceElem.Margin.Bottom == 6,
                "normal WebPreviewWindow must inset WebView2 from the 6px WindowChrome resize border");

            if (realProbe.IsAvailable)
            {
                WaitFor(() => window.IsWebViewReadyForTest && window.NavigationCompletedCountForTest >= 1,
                    timeoutMs: 12_000,
                    describe: () => $"ready={window.IsWebViewReadyForTest}, navCount={window.NavigationCompletedCountForTest}, fallback={window.ViewModel.RuntimeFallbackNotice}");
                Assert(window.LastNavigationSucceededForTest == true
                       && string.Equals(window.LastCompletedUriForTest, "https://hhpreview.invalid/index.html", StringComparison.Ordinal),
                    $"WebView2 did not navigate cleanly to isolated virtual host: {window.LastCompletedUriForTest}");
                Assert(window.EffectiveScriptEnabledForTest == true, "standalone preview default interactive mode must enable local scripts");
                var titleJson = WaitTask(window.ExecuteScriptForTestAsync("document.title"));
                Assert(titleJson is not null && titleJson.Contains("多文件作品示例", StringComparison.Ordinal),
                    $"default interactive WebView2 DOM title mismatch: {titleJson}");
            }
            Save(window, screenshots, "web-preview-desktop-light.png");

            // Regression: maximize / restore cycle (including double-click TitleBar maximize path) must never crash or stack-overflow.
            var titleBar = (FrameworkElement)window.FindName("TitleBar");
            var maxButton = (FrameworkElement)window.FindName("MaximizeButton");
            var restoreButton = (FrameworkElement)window.FindName("RestoreButton");
            var captionButtons = (Panel)window.FindName("WindowCaptionButtons");
            SecondaryWindowsChecks.AssertCaptionFills(titleBar, captionButtons);
            window.WindowState = WindowState.Maximized;
            Drain();
            Pause(150);
            Assert(window.WindowState == WindowState.Maximized
                   && !maxButton.IsVisible && restoreButton.IsVisible
                   && previewSurfaceElem.Margin == new Thickness(0),
                "maximizing WebPreviewWindow did not update caption buttons or remove normal resize inset");
            SecondaryWindowsChecks.AssertCaptionFills(titleBar, captionButtons);
            window.WindowState = WindowState.Normal;
            Drain();
            Pause(150);
            Assert(window.WindowState == WindowState.Normal
                   && maxButton.IsVisible && !restoreButton.IsVisible
                   && previewSurfaceElem.Margin.Left == 6,
                "restoring WebPreviewWindow did not restore caption buttons or resize inset");

            // Repeat rapid maximize/restore toggle via TitleBar double-click MouseLeftButtonDown simulation.
            var clickCountProp = typeof(MouseButtonEventArgs).GetProperty(
                nameof(MouseButtonEventArgs.ClickCount),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
            var doubleClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = titleBar
            };
            clickCountProp.SetValue(doubleClick, 2);
            titleBar.RaiseEvent(doubleClick);
            Drain();
            Pause(150);
            Assert(window.WindowState == WindowState.Maximized, "double-clicking TitleBar did not maximize WebPreviewWindow");
            var doubleClickRestore = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = titleBar
            };
            clickCountProp.SetValue(doubleClickRestore, 2);
            titleBar.RaiseEvent(doubleClickRestore);
            Drain();
            Pause(150);
            Assert(window.WindowState == WindowState.Normal, "double-clicking TitleBar while maximized did not restore WebPreviewWindow");

            // Free resize width & height check.
            window.Width = 640;
            window.Height = 520;
            Drain();
            Assert(Math.Abs(window.ActualWidth - 640) < 2 && Math.Abs(window.ActualHeight - 520) < 2,
                $"WebPreviewWindow failed to resize freely to 640x520 (actual={window.ActualWidth}x{window.ActualHeight})");
            window.Width = 1040;
            window.Height = 760;
            Drain();

            window.ViewModel.Viewport = WebPreviewViewport.Narrow;
            Drain();
            var frame = (Border)window.FindName("ViewportFrame");
            Assert(Math.Abs(frame.Width - WebPreviewViewModel.NarrowViewportWidth) < 0.5
                   && frame.HorizontalAlignment == HorizontalAlignment.Center
                   && frame.BorderThickness.Left == 1,
                "narrow viewport must center a 390px bordered frame");
            if (realProbe.IsAvailable) Pause(200);
            Save(window, screenshots, "web-preview-narrow-light.png");

            // Toggle from default interactive mode -> static sandbox (scripts disabled) and back.
            var prevNavCount = window.NavigationCompletedCountForTest;
            window.ViewModel.ToggleInteractiveCommand.Execute(null);
            Drain();
            Assert(!window.ViewModel.IsInteractiveMode && window.ViewModel.SecurityModeButtonText == "静态隔离",
                "toggling off interactive mode did not switch to static sandbox");
            if (realProbe.IsAvailable)
            {
                WaitFor(() => window.NavigationCompletedCountForTest > prevNavCount, timeoutMs: 8000,
                    describe: () => $"static sandbox reload did not complete (navCount={window.NavigationCompletedCountForTest})");
                Assert(window.EffectiveScriptEnabledForTest == false && window.LastNavigationSucceededForTest == true,
                    "static sandbox mode must disable scripts and reload cleanly");
            }
            var prevNavCount2 = window.NavigationCompletedCountForTest;
            window.ViewModel.ToggleInteractiveCommand.Execute(null);
            Drain();
            Assert(window.ViewModel.IsInteractiveMode && window.ViewModel.SecurityModeButtonText == "交互模式",
                "toggling back to interactive mode did not restore interactive state");
            if (realProbe.IsAvailable)
            {
                WaitFor(() => window.NavigationCompletedCountForTest > prevNavCount2, timeoutMs: 8000,
                    describe: () => $"re-enabling interactive reload did not complete (navCount={window.NavigationCompletedCountForTest})");
                Assert(window.EffectiveScriptEnabledForTest == true && window.LastNavigationSucceededForTest == true,
                    "interactive mode must re-enable scripts cleanly");
            }

            window.ViewModel.ReportBlockedExternalNavigation("https://example.com/external-link");
            Drain();
            var blockedBanner = (Border)window.FindName("BlockedExternalBanner");
            var previewSurface = (FrameworkElement)window.FindName("PreviewSurface");
            Assert(blockedBanner.IsVisible && window.ViewModel.HasSafeBlockedExternalUri, "blocked external banner should be visible");
            var bannerBottom = blockedBanner.TranslatePoint(new Point(0, blockedBanner.ActualHeight), window).Y;
            var previewTop = previewSurface.TranslatePoint(new Point(0, 0), window).Y;
            Assert(bannerBottom <= previewTop + 1, "blocked banner must stay above WebView2 surface");

            SwitchPalette("Dark");
            Drain();
            Save(window, screenshots, "web-preview-dark.png");
            SwitchPalette("Light");
            Drain();

            var caller = new Window { Width = 400, Height = 300, ShowActivated = false, ShowInTaskbar = false };
            caller.Show();
            try
            {
                var same = WebPreviewWindow.Open(new VerifiedDirectoryPreviewTarget("verified-dir-check", parsed.Title, materialized.RootDirectory, parsed.Entry, parsed.Revision),
                    new WebPreviewOpenOptions(WebPreviewTab.Source), caller);
                Assert(ReferenceEquals(same, window) && WebPreviewWindow.OpenCount == 1 && window.ViewModel.IsSourceTab
                    && same.Owner is null && !same.Topmost && OwnedWindowFocus.GetReturnTarget(same) == caller,
                    "re-opening the same key should track the caller without native ownership and apply the requested tab");
            }
            finally { caller.Close(); }

            Assert(Directory.GetFileSystemEntries(workspaceDir).Length == 0, "previewing never writes to friend workspace");
        }
        finally
        {
            window?.Close();
            Drain();
            Assert(WebPreviewWindow.OpenCount == 0, "closing all preview windows must leave zero tracked windows");
            WebPreviewRuntime.ProbeOverride = null;
            WebPreviewRuntime.SkipNativeHostCreationForTests = false;
        }
    }

    private static void CheckRemoteAndLocalWorkspaceHtmlPreview(string tempRoot)
    {
        var prevSyncContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var realProbe = WebPreviewRuntime.Probe();
        WebPreviewRuntime.ProbeOverride = realProbe.IsAvailable ? null : new AvailableRuntimeStubProbe();
        WebPreviewRuntime.SkipNativeHostCreationForTests = !realProbe.IsAvailable;

        var service = new RemoteHtmlResourceFixture();
        var gateway = new ServiceGateway(null!, null!, null!, null!, service);
        var query = new ReceiverResourceQuery
        {
            MembershipId = Guid.NewGuid(),
            ConnectorId = Guid.NewGuid(),
            ReceiverInstanceId = Guid.NewGuid(),
            Generation = 1,
            WorkspaceRequestId = Guid.NewGuid(),
            Operation = "list"
        };

        string? transientDir = null;
        try
        {
            using (var remoteSource = new RemoteResourceSource(gateway, Guid.NewGuid(), "remote-html-check", "/srv/remote-demo", query, () => null))
            {
                var resources = new GroupResourcesViewModel(null, null);
                resources.SetRemoteSource(remoteSource);
                WaitTask(resources.LoadTreeAsync());

                var pageNode = resources.FileTree.Single(n => n.Name == "page.html");
                var htmNode = resources.FileTree.Single(n => n.Name == "legacy.HTM");
                var oversizedNode = resources.FileTree.Single(n => n.Name == "oversized.html");
                var textNode = resources.FileTree.Single(n => n.Name == "notes.txt");

                var readsBeforeOpen = service.Calls.Count(c => c.Operation == "read");
                pageNode.OpenCommand.Execute(null);
                WaitFor(() => WebPreviewWindow.OpenCount == 1, describe: () => "remote page.html did not open WebPreviewWindow");
                Assert(!Application.Current.Windows.OfType<RemoteFilePreviewWindow>().Any(),
                    "remote HTML file must route to WebPreviewWindow instead of RemoteFilePreviewWindow");

                var htmlWindow = Application.Current.Windows.OfType<WebPreviewWindow>().Single();
                WaitFor(() => !htmlWindow.ViewModel.IsLoading && htmlWindow.ViewModel.Materialized is not null,
                    describe: () => $"remote HTML preview did not load (error={htmlWindow.ViewModel.ErrorMessage})");
                Drain();

                // Verify single-file read only (no blind sibling asset fetches).
                var readCallsAfterPage = service.Calls.Where(c => c.Operation == "read").ToArray();
                Assert(readCallsAfterPage.Length == readsBeforeOpen + 1 && readCallsAfterPage[^1].RelativePath == "page.html",
                    "remote HTML preview must perform only one authorized single-file read without fetching sibling assets");

                Assert(htmlWindow.ViewModel.Target is TransientHtmlPreviewTarget
                       && htmlWindow.ViewModel.Title == "远端单页原型"
                       && htmlWindow.ViewModel.SubtitleText?.Contains("远端只读", StringComparison.Ordinal) == true
                       && htmlWindow.ViewModel.SubtitleText.Contains("/srv/remote-demo/page.html", StringComparison.Ordinal),
                    $"remote HTML preview metadata mismatch: title='{htmlWindow.ViewModel.Title}', sub='{htmlWindow.ViewModel.SubtitleText}'");
                Assert(!htmlWindow.ViewModel.CanOpenExternal && !htmlWindow.ViewModel.CanSavePrimary && !htmlWindow.ViewModel.ShowSavePrimary,
                    "remote transient HTML preview must never allow external shell open or save-as");
                Assert(!((FrameworkElement)htmlWindow.FindName("SavePrimaryButton")).IsVisible
                       && !((FrameworkElement)htmlWindow.FindName("OpenExternalButton")).IsVisible,
                    "remote transient HTML toolbar must hide Save and Open External buttons");

                transientDir = htmlWindow.ViewModel.Materialized!.RootDirectory;
                var expectedTransientRoot = Path.GetFullPath(Path.Combine(WebArtifactPackage.ResolvePreviewCacheRoot(), "transient"));
                Assert(transientDir.StartsWith(expectedTransientRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                       && Directory.GetFileSystemEntries(transientDir).Length == 1,
                    $"remote HTML must materialize isolated single file inside transient cache: {transientDir}");

                if (realProbe.IsAvailable)
                {
                    WaitFor(() => htmlWindow.IsWebViewReadyForTest && htmlWindow.NavigationCompletedCountForTest >= 1,
                        timeoutMs: 12_000,
                        describe: () => $"remote WebView2 nav did not complete (ready={htmlWindow.IsWebViewReadyForTest})");
                    Assert(htmlWindow.LastNavigationSucceededForTest == true
                           && string.Equals(htmlWindow.LastCompletedUriForTest, "https://hhpreview.invalid/page.html", StringComparison.Ordinal)
                           && htmlWindow.EffectiveScriptEnabledForTest == true,
                        $"remote HTML WebView2 must open in default interactive isolated virtual host: {htmlWindow.LastCompletedUriForTest}");
                }

                // Clicking the same node again activates without a second remote read.
                pageNode.OpenCommand.Execute(null);
                Drain();
                Assert(service.Calls.Count(c => c.Operation == "read") == readCallsAfterPage.Length && WebPreviewWindow.OpenCount == 1,
                    "re-opening already-open remote HTML must activate existing window without re-reading");

                // Uppercase .HTM also opens in standalone WebPreviewWindow side by side.
                htmNode.OpenCommand.Execute(null);
                WaitFor(() => WebPreviewWindow.OpenCount == 2, describe: () => "remote .HTM did not open side-by-side WebPreviewWindow");
                WaitFor(() => Application.Current.Windows.OfType<WebPreviewWindow>().All(w => !w.ViewModel.IsLoading && w.ViewModel.Materialized is not null),
                    describe: () => "side-by-side remote .HTM preview did not finish loading");

                // > 1 MiB remote HTML must be rejected without opening a preview window.
                oversizedNode.OpenCommand.Execute(null);
                WaitFor(() => oversizedNode.Error is not null, describe: () => "oversized remote HTML did not report 1 MiB error");
                Assert(oversizedNode.Error!.Contains("1 MiB", StringComparison.Ordinal) && WebPreviewWindow.OpenCount == 2,
                    $"oversized remote HTML error mismatch: '{oversizedNode.Error}'");

                // Non-HTML remote file continues to open RemoteFilePreviewWindow.
                textNode.OpenCommand.Execute(null);
                WaitFor(() => Application.Current.Windows.OfType<RemoteFilePreviewWindow>().Any(),
                    describe: () => "non-HTML remote text file did not open RemoteFilePreviewWindow");
                Assert(WebPreviewWindow.OpenCount == 2, "non-HTML remote file must not open WebPreviewWindow");
            }

            // Disposing RemoteResourceSource (session close / switch) must close all remote previews and delete transient dirs.
            Drain();
            Assert(WebPreviewWindow.OpenCount == 0 && !Application.Current.Windows.OfType<RemoteFilePreviewWindow>().Any(),
                "disposing RemoteResourceSource must close both WebPreviewWindow and RemoteFilePreviewWindow");
            var transientRootAfterDispose = Path.GetFullPath(Path.Combine(WebArtifactPackage.ResolvePreviewCacheRoot(), "transient"));
            WaitFor(() => !Directory.Exists(transientDir!) && (!Directory.Exists(transientRootAfterDispose) || Directory.GetFileSystemEntries(transientRootAfterDispose).Length == 0),
                timeoutMs: 4000,
                describe: () => $"transient preview folder was not cleaned up after RemoteResourceSource disposal: {transientDir}");

            // Transient remote HTML under missing WebView2 runtime degrades cleanly to read-only source and still cleans up.
            WebPreviewRuntime.ProbeOverride = new MissingRuntimeProbe();
            WebPreviewRuntime.SkipNativeHostCreationForTests = false;
            var fallbackTarget = new TransientHtmlPreviewTarget(
                Key: "remote-fallback-check",
                Title: "fallback.html",
                FileName: "fallback.html",
                DisplayPath: "/srv/remote-demo/fallback.html",
                Bytes: Encoding.UTF8.GetBytes("<!doctype html><html><head><title>降级检查</title></head><body><p>只读源码</p></body></html>"));
            var fallbackWin = WebPreviewWindow.Open(fallbackTarget, new WebPreviewOpenOptions(WebPreviewTab.Preview));
            string? fallbackTransientDir;
            try
            {
                WaitFor(() => !fallbackWin.ViewModel.IsLoading && fallbackWin.ViewModel.Materialized is not null);
                Drain();
                fallbackTransientDir = fallbackWin.ViewModel.Materialized!.RootDirectory;
                Assert(fallbackWin.ViewModel.IsSourceTab
                       && fallbackWin.ViewModel.SourceText.Contains("只读源码", StringComparison.Ordinal)
                       && !fallbackWin.ViewModel.CanOpenExternal
                       && !fallbackWin.ViewModel.CanSavePrimary,
                    "missing runtime transient HTML fallback did not preserve readonly source constraints");
            }
            finally
            {
                fallbackWin.Close();
                Drain();
            }

            WaitFor(() => !Directory.Exists(fallbackTransientDir!), timeoutMs: 3000,
                describe: () => $"fallback transient directory was not cleaned up on close: {fallbackTransientDir}");

            // Local workspace .html/.htm reuses the same standalone WebPreviewWindow entry.
            WebPreviewRuntime.ProbeOverride = new AvailableRuntimeStubProbe();
            WebPreviewRuntime.SkipNativeHostCreationForTests = true;
            var localWs = Path.Combine(tempRoot, "local-html-workspace");
            Directory.CreateDirectory(localWs);
            Directory.CreateDirectory(Path.Combine(localWs, ".harness"));
            var localHtmlPath = Path.Combine(localWs, "local-page.html");
            File.WriteAllText(localHtmlPath, "<!doctype html><html><head><title>本地工作区页面 v1</title></head><body><h1>v1</h1></body></html>", Encoding.UTF8);
            File.WriteAllText(Path.Combine(localWs, "secret-sibling.txt"), "sibling-must-stay-isolated", Encoding.UTF8);
            File.WriteAllText(Path.Combine(localWs, ".harness", "internal.html"), "<html><body>private</body></html>", Encoding.UTF8);

            Assert(!WebPreviewLauncher.TryOpenLocalHtml(Path.Combine(localWs, ".harness", "internal.html")),
                "private .harness HTML file must not open in WebPreviewWindow");
            Assert(!WebPreviewLauncher.TryOpenLocalHtml(Path.Combine(localWs, "missing.html")),
                "missing local HTML file must return false");

            var localResources = new GroupResourcesViewModel(localWs, null);
            WaitTask(localResources.LoadTreeAsync());
            var localHtmlNode = localResources.FileTree.Single(n => n.Name == "local-page.html");
            localHtmlNode.OpenCommand.Execute(null);
            WaitFor(() => WebPreviewWindow.OpenCount == 1, describe: () => "local workspace HTML did not open WebPreviewWindow");

            var localWin = Application.Current.Windows.OfType<WebPreviewWindow>().Single();
            try
            {
                WaitFor(() => !localWin.ViewModel.IsLoading && localWin.ViewModel.Materialized is not null);
                Drain();
                Assert(localWin.ViewModel.Target is SingleHtmlPreviewTarget
                       && localWin.ViewModel.Title == "本地工作区页面 v1"
                       && localWin.ViewModel.CanOpenExternal
                       && localWin.ViewModel.CanSavePrimary
                       && Directory.GetFileSystemEntries(localWin.ViewModel.Materialized!.RootDirectory).Length == 1,
                    "local workspace HTML must isolate single file while keeping local save/external actions");

                // Editing the local HTML file and refreshing must reload fresh content from disk.
                File.WriteAllText(localHtmlPath, "<!doctype html><html><head><title>本地工作区页面 v2</title></head><body><h1>v2</h1></body></html>", Encoding.UTF8);
                WaitTask(localWin.ViewModel.RefreshAsync());
                Drain();
                Assert(localWin.ViewModel.Title == "本地工作区页面 v2" && localWin.ViewModel.SourceText.Contains("v2", StringComparison.Ordinal),
                    $"refreshing local workspace HTML did not pick up edited content (title='{localWin.ViewModel.Title}')");
            }
            finally
            {
                localWin.Close();
                Drain();
            }

            // Artifact entry pointing to local HTML also reuses WebPreviewLauncher.
            var launchedLocalArtifacts = new List<WebPreviewTarget>();
            WebPreviewLauncher.Override = (target, _, _) => launchedLocalArtifacts.Add(target);
            try
            {
                var entry = new ArtifactEntry("本地原型", "v1", "local-page.html", DateTimeOffset.UtcNow, 0, true) { FullPath = localHtmlPath };
                localResources.OpenLocationCommand.Execute(entry);
                Assert(launchedLocalArtifacts.Single() is SingleHtmlPreviewTarget { LocalPath: var routedPath }
                       && string.Equals(routedPath, Path.GetFullPath(localHtmlPath), StringComparison.OrdinalIgnoreCase),
                    "GroupResourcesViewModel.OpenLocationCommand did not reuse WebPreviewLauncher for local HTML");
            }
            finally
            {
                WebPreviewLauncher.Override = null;
            }
        }
        finally
        {
            WebPreviewWindow.CloseAll();
            Drain();
            WebPreviewRuntime.ProbeOverride = null;
            WebPreviewRuntime.SkipNativeHostCreationForTests = false;
            SynchronizationContext.SetSynchronizationContext(prevSyncContext);
        }
    }

    private sealed class RemoteHtmlResourceFixture : IReceiverResourceService
    {
        private static readonly byte[] PageBytes = Encoding.UTF8.GetBytes(
            """
            <!doctype html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8" />
              <title>远端单页原型</title>
              <link rel="stylesheet" href="assets/style.css" />
            </head>
            <body>
              <h1>远端 HTML 预览</h1>
              <script src="assets/app.js"></script>
            </body>
            </html>
            """);

        private static readonly byte[] HtmBytes = Encoding.UTF8.GetBytes(
            "<!doctype html><html><head><title>旧版 HTM</title></head><body><p>legacy</p></body></html>");

        private static readonly byte[] OversizedBytes = new byte[1_048_577];

        public List<ReceiverResourceQuery> Calls { get; } = [];

        public Task<ReceiverResourceResult> BrowseAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken cancellationToken = default)
        {
            Calls.Add(query);
            if (query.Operation == "read")
            {
                var payload = query.RelativePath switch
                {
                    "page.html" => PageBytes,
                    "legacy.HTM" => HtmBytes,
                    "oversized.html" => OversizedBytes,
                    "notes.txt" => Encoding.UTF8.GetBytes("远端普通文本"),
                    _ => throw new InvalidOperationException($"unexpected remote read path: {query.RelativePath}")
                };
                return Task.FromResult(new ReceiverResourceResult
                {
                    RequestId = Guid.NewGuid(),
                    State = "ready",
                    ContentBase64 = Convert.ToBase64String(payload)
                });
            }

            return Task.FromResult(new ReceiverResourceResult
            {
                RequestId = Guid.NewGuid(),
                State = "ready",
                Entries =
                [
                    new() { Name = "page.html", RelativePath = "page.html", IsDirectory = false, SizeBytes = PageBytes.Length },
                    new() { Name = "legacy.HTM", RelativePath = "legacy.HTM", IsDirectory = false, SizeBytes = HtmBytes.Length },
                    new() { Name = "oversized.html", RelativePath = "oversized.html", IsDirectory = false, SizeBytes = OversizedBytes.Length },
                    new() { Name = "notes.txt", RelativePath = "notes.txt", IsDirectory = false, SizeBytes = 18 }
                ]
            });
        }

        public Task<ReceiverResourceSyncResult> SyncAsync(Guid projectId, ReceiverResourceSync command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static void CheckBrowserPreviewWindow(string? screenshots)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var secondBranchId = Guid.NewGuid();
        var previewId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();

        var frame1Png = Convert.ToBase64String(CreateBrowserMockPng(640, 400, Color.FromRgb(42, 118, 96)));
        var frame2Png = Convert.ToBase64String(CreateBrowserMockPng(640, 400, Color.FromRgb(48, 92, 152)));

        var source = new SyntheticBrowserPreviewSource();
        var window = BrowserPreviewWindow.OpenWithSource(source, projectId, branchId, "前端设计协作群", owner: null, autoPoll: false);
        try
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            Drain();

            // 1. Empty state + secondary design system compliance + Light / Dark / HighContrast empty screenshots.
            Assert(!HarnessHub.Client.Behaviors.HubWindowChrome.GetUseBackdrop(window), "BrowserPreviewWindow must disable see-through backdrop");
            Assert(!window.HasFrameForTest && window.EmptyTitleTextForTest.Contains("暂无运行中", StringComparison.Ordinal),
                $"expected empty state initially, got '{window.EmptyTitleTextForTest}'");
            var footerBar = (Border)window.FindName("FooterBar")!;
            var emptyListenPill = (Border)window.FindName("EmptyListenPill")!;
            var previewPicker = (ComboBox)window.FindName("PreviewPicker")!;
            var initialPauseBtn = (Button)window.FindName("PauseToggleButton")!;
            var initialTakeoverBtn = (Button)window.FindName("TakeoverToggleButton")!;
            Assert(!footerBar.IsVisible && emptyListenPill.IsVisible, "empty state should collapse FooterBar and show EmptyListenPill");
            Assert(previewPicker.Items.Count == 0 && !previewPicker.IsEnabled, "empty PreviewPicker should keep Items.Count == 0");
            Assert(!initialPauseBtn.IsEnabled && !initialTakeoverBtn.IsEnabled, "Pause/Takeover buttons should start disabled when no preview session exists");
            foreach (var focusTarget in new FrameworkElement[]
            {
                (FrameworkElement)window.FindName("FitZoomRadio")!,
                (FrameworkElement)window.FindName("ActualZoomRadio")!,
                initialPauseBtn,
                (FrameworkElement)window.FindName("SettingsButton")!,
                (FrameworkElement)window.FindName("RefreshButton")!,
                initialTakeoverBtn
            })
            {
                Assert(focusTarget.FocusVisualStyle is not null, $"{focusTarget.Name} must preserve FocusVisualStyle");
            }

            Save(window, screenshots, "browser-preview-empty-light.png");
            SwitchPalette("Dark");
            Drain();
            Save(window, screenshots, "browser-preview-empty-dark.png");
            SwitchPalette("HighContrast");
            Drain();
            Save(window, screenshots, "browser-preview-empty-hc.png");
            SwitchPalette("Light");
            Drain();

            // 2. Frame seq=1 arrives -> decoded, displayed, ReadCount=1, FooterBar becomes visible, Fit/1:1 toggle works.
            var view1 = new BrowserPreviewView
            {
                PreviewId = previewId,
                MembershipId = membershipId,
                AgentId = agentId,
                AgentName = "大肥鱼",
                BranchId = branchId,
                Sequence = 1,
                Title = "交互看板",
                Entry = "index.html",
                Width = 640,
                Height = 400,
                Action = "open",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            source.SetSessions([view1], (previewId, new BrowserPreviewFrameView(view1, "image/png", frame1Png)));
            WaitTask(window.RefreshNowForTestAsync());
            Drain();
            Assert(footerBar.IsVisible, "active session should show FooterBar");
            var actualZoomRadio = (RadioButton)window.FindName("ActualZoomRadio")!;
            var fitZoomRadio = (RadioButton)window.FindName("FitZoomRadio")!;
            var actualScroll = (ScrollViewer)window.FindName("ActualSizeScroll")!;
            var fitImage = (Image)window.FindName("BrowserFrame")!;
            actualZoomRadio.IsChecked = true;
            Drain();
            Assert(window.IsActualSizeForTest && actualScroll.IsVisible && !fitImage.IsVisible,
                "switching to 1:1 radio must reveal ActualSizeScroll and collapse fit view");
            fitZoomRadio.IsChecked = true;
            Drain();
            Assert(!window.IsActualSizeForTest && fitImage.IsVisible && !actualScroll.IsVisible,
                "switching back to Fit radio must reveal BrowserFrame and collapse 1:1 scroll view");

            Assert(window.HasFrameForTest && window.DisplayedSequenceForTest == 1 && source.ReadCount == 1,
                $"expected seq=1 frame displayed with ReadCount=1 (seq={window.DisplayedSequenceForTest}, reads={source.ReadCount})");
            Assert(window.StatusTextForTest.Contains("大肥鱼", StringComparison.Ordinal)
                   && window.StatusTextForTest.Contains("已打开", StringComparison.Ordinal)
                   && window.StatusTextForTest.Contains("640 × 400", StringComparison.Ordinal),
                $"unexpected live status text: {window.StatusTextForTest}");
            Save(window, screenshots, "browser-preview-live-light.png");
            SecondaryWindowsChecks.AssertCaptionFills((FrameworkElement)window.FindName("TitleBar"),
                (Panel)window.FindName("WindowCaptionButtons"));

            // 3. Same sequence refresh must NOT re-fetch frame bytes.
            WaitTask(window.RefreshNowForTestAsync());
            Drain();
            Assert(source.ReadCount == 1, $"same sequence must not re-read frame (reads={source.ReadCount})");

            // 4. Zoom mode toggle Fit <-> 1:1.
            ((RadioButton)window.FindName("ActualZoomRadio")).IsChecked = true;
            Drain();
            Assert(window.IsActualSizeForTest && ((FrameworkElement)window.FindName("ActualSizeScroll")).IsVisible
                   && !((FrameworkElement)window.FindName("BrowserFrame")).IsVisible,
                "1:1 zoom toggle did not switch to scrollable actual-size view");
            ((RadioButton)window.FindName("FitZoomRadio")).IsChecked = true;
            Drain();
            Assert(!window.IsActualSizeForTest && ((FrameworkElement)window.FindName("BrowserFrame")).IsVisible,
                "Fit zoom toggle did not return to fitted frame view");

            // 5. Sequence advances to seq=2 with click action.
            var view2 = view1 with { Sequence = 2, Action = "click", UpdatedAt = DateTimeOffset.UtcNow };
            source.SetSessions([view2], (previewId, new BrowserPreviewFrameView(view2, "image/png", frame2Png)));
            WaitTask(window.RefreshNowForTestAsync());
            Drain();
            Assert(window.DisplayedSequenceForTest == 2 && source.ReadCount == 2 && source.LastAfterSequence == 1
                   && window.StatusTextForTest.Contains("点击", StringComparison.Ordinal),
                $"seq=2 update failed (seq={window.DisplayedSequenceForTest}, afterSeq={source.LastAfterSequence}, status={window.StatusTextForTest})");

            // 6. Pause / Resume toggle.
            var pauseBtn = (Button)window.FindName("PauseToggleButton");
            ((IInvokeProvider)new ButtonAutomationPeer(pauseBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(window.IsPausedForTest && window.NoticeBannerTextForTest.Contains("暂停", StringComparison.Ordinal),
                "pause toggle did not pause observer");
            ((IInvokeProvider)new ButtonAutomationPeer(pauseBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(!window.IsPausedForTest, "resume toggle did not resume observer");

            // 7. Deduplication + side-by-side branch window.
            var same = BrowserPreviewWindow.OpenWithSource(source, projectId, branchId, "前端设计协作群", owner: null, autoPoll: false);
            Assert(ReferenceEquals(same, window) && BrowserPreviewWindow.OpenCount == 1,
                "re-opening same branch should activate existing BrowserPreviewWindow");
            var second = BrowserPreviewWindow.OpenWithSource(source, projectId, secondBranchId, "另一分支", owner: null, autoPoll: false);
            try
            {
                Assert(BrowserPreviewWindow.OpenCount == 2, "different branch should open side-by-side");
            }
            finally
            {
                second.Close();
            }

            // Dark + Narrow screenshots.
            SwitchPalette("Dark");
            Drain();
            Save(window, screenshots, "browser-preview-live-dark.png");
            SwitchPalette("Light");
            Drain();

            window.Width = 520;
            window.Height = 600;
            Drain();
            Assert(!((FrameworkElement)window.FindName("ConversationText")).IsVisible, "narrow BrowserPreviewWindow should hide title subtitle");
            Save(window, screenshots, "browser-preview-narrow.png");

            // 8. Browser session closed / disconnected state.
            source.SetSessions([]);
            WaitTask(window.RefreshNowForTestAsync());
            Drain();
            Assert(!window.HasFrameForTest && window.EmptyTitleTextForTest.Contains("已关闭", StringComparison.Ordinal)
                   && window.NoticeBannerTextForTest.Contains("已关闭或接收端已断开", StringComparison.Ordinal),
                $"closed browser session state mismatch (empty='{window.EmptyTitleTextForTest}', notice='{window.NoticeBannerTextForTest}')");
            Save(window, screenshots, "browser-preview-closed.png");

            // Narrow empty layout with SettingsPopup open should keep toolbar dividers tidy and keep popup within window bounds.
            window.Width = 460;
            window.Height = 600;
            Drain();
            Save(window, screenshots, "browser-preview-empty-narrow.png");

            var settingsBtn = (Button)window.FindName("SettingsButton")!;
            ((IInvokeProvider)new ButtonAutomationPeer(settingsBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            var settingsPopup = (System.Windows.Controls.Primitives.Popup)window.FindName("SettingsPopup")!;
            Assert(settingsPopup.IsOpen && Equals(settingsBtn.Tag, "active"), "SettingsPopup should open and mark SettingsButton active");
            var popupLeftInWindow = settingsBtn.TranslatePoint(new Point(settingsPopup.HorizontalOffset, 0), window).X;
            Assert(popupLeftInWindow >= 0 && popupLeftInWindow + 292 <= window.ActualWidth + 1,
                $"SettingsPopup clipped narrow window bounds: left={popupLeftInWindow}, winW={window.ActualWidth}");
            settingsPopup.IsOpen = false;
            Drain();

            // 9. Connection generation invalidated state.
            source.Generation++;
            WaitTask(window.RefreshNowForTestAsync());
            Drain();
            Assert(window.IsInvalidatedForTest
                   && !((Button)window.FindName("RefreshButton")).IsEnabled
                   && !((Button)window.FindName("PauseToggleButton")).IsEnabled
                   && window.NoticeBannerTextForTest.Contains("连接已切换", StringComparison.Ordinal),
                "connection generation change did not invalidate BrowserPreviewWindow");
        }
        finally
        {
            window.Close();
            Drain();
            Assert(BrowserPreviewWindow.OpenCount == 0, "closing all BrowserPreviewWindows must leave zero tracked windows");
        }
    }

    private static void CheckBrowserPreviewEnglish804AndMinimum460x380(string? screenshots)
    {
        var originalChoice = AppLocalization.Current.Choice;
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var previewId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var framePng = Convert.ToBase64String(CreateBrowserMockPng(640, 400, Color.FromRgb(42, 118, 96)));

        AppLocalization.Current.Apply(LanguageChoice.EnUs);
        var source = new SyntheticBrowserPreviewSource
        {
            SupportsWebsiteSettings = true,
            SupportsBrowserSites = true,
            SiteMembers = [new BrowserSiteMemberChoice(membershipId, "Review fixture", AgentId: agentId)]
        };
        var window = BrowserPreviewWindow.OpenWithSource(source, projectId, branchId, "Synthetic browser review", owner: null, autoPoll: false);
        try
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.Width = 460;
            window.Height = 380;
            Drain();

            Assert(window.IsWebsiteAccountsButtonVisibleForTest && window.IsSitesButtonVisibleForTest,
                "both WebsiteAccountsButton and SitesButton must remain visible in 460x380 repro");

            static void AssertInsideVertical(FrameworkElement child, FrameworkElement container, string label)
            {
                Assert(child.IsVisible, $"{label} must be visible");
                var topLeft = child.TransformToAncestor(container).Transform(new Point(0, 0));
                var bottom = topLeft.Y + child.ActualHeight;
                Assert(topLeft.Y >= -0.5 && bottom <= container.ActualHeight + 0.5,
                    $"{label} clipped vertically: top={topLeft.Y:F1}, bottom={bottom:F1}, containerH={container.ActualHeight:F1}");
            }

            var viewportSurface = (FrameworkElement)window.FindName("ViewportSurface")!;
            var emptyScroll = (ScrollViewer)window.FindName("EmptyStateScroll")!;
            var emptyIconTile = (FrameworkElement)window.FindName("EmptyIconTile")!;
            var emptyTitle = (FrameworkElement)window.FindName("EmptyTitleText")!;
            var emptySubtitle = (FrameworkElement)window.FindName("EmptySubtitleText")!;
            var emptyListenPill = (FrameworkElement)window.FindName("EmptyListenPill")!;
            var noticeBanner = (FrameworkElement)window.FindName("NoticeBanner")!;

            // 1. Minimum 460x380 empty state keeps icon, title, subtitle, and listen pill unclipped without overflow.
            AssertInsideVertical(emptyIconTile, viewportSurface, "EmptyIconTile@460x380");
            AssertInsideVertical(emptyTitle, viewportSurface, "EmptyTitleText@460x380");
            AssertInsideVertical(emptySubtitle, viewportSurface, "EmptySubtitleText@460x380");
            AssertInsideVertical(emptyListenPill, viewportSurface, "EmptyListenPill@460x380");
            Assert(emptyScroll.ExtentHeight <= emptyScroll.ViewportHeight + 0.5,
                $"empty state should fit 460x380 without scrolling: extent={emptyScroll.ExtentHeight:F1}, viewport={emptyScroll.ViewportHeight:F1}");
            Save(window, screenshots, "browser-empty-460x380.png");

            // 2. English toolbar with both site chips at 804/803/900 DIP never clips PreviewPicker dropdown chevron or long title ellipsis.
            var view = new BrowserPreviewView
            {
                PreviewId = previewId,
                MembershipId = membershipId,
                AgentId = agentId,
                AgentName = "Review fixture",
                BranchId = branchId,
                Sequence = 1,
                Title = "Synthetic browser review with a very long page title for ellipsis verification",
                Entry = "index.html",
                Width = 640,
                Height = 400,
                Action = "open",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            source.SetSessions([view], (previewId, new BrowserPreviewFrameView(view, "image/png", framePng)));
            WaitTask(window.RefreshNowForTestAsync());
            Drain();

            var previewPicker = (ComboBox)window.FindName("PreviewPicker")!;
            var toolbarLeftSlot = (FrameworkElement)window.FindName("ToolbarLeftSlot")!;
            foreach (var testWidth in new[] { 804d, 803d, 900d })
            {
                window.Width = testWidth;
                window.Height = 460;
                Drain();

                var pickerLeft = previewPicker.TransformToAncestor(window).Transform(new Point(0, 0)).X;
                var pickerRight = pickerLeft + previewPicker.ActualWidth;
                var slotRight = toolbarLeftSlot.TransformToAncestor(window).Transform(new Point(0, 0)).X + toolbarLeftSlot.ActualWidth;
                Assert(pickerRight <= slotRight + 0.5 && pickerRight <= window.ActualWidth - 10,
                    $"PreviewPicker overflowed ToolbarLeftSlot at {testWidth} DIP: pickerRight={pickerRight:F1}, slotRight={slotRight:F1}");

                var chevron = Descendants<TextBlock>(previewPicker).FirstOrDefault(tb => tb.Name == "ChevronGlyph");
                Assert(chevron is { IsVisible: true }, $"PreviewPicker ChevronGlyph missing/hidden at {testWidth} DIP");
                var chevronTopLeft = chevron!.TransformToAncestor(window).Transform(new Point(0, 0));
                Assert(chevronTopLeft.X + chevron.ActualWidth <= pickerRight + 0.5 && chevronTopLeft.X + chevron.ActualWidth <= slotRight + 0.5,
                    $"PreviewPicker ChevronGlyph clipped at {testWidth} DIP: chevronRight={chevronTopLeft.X + chevron.ActualWidth:F1}, pickerRight={pickerRight:F1}, slotRight={slotRight:F1}");

                var selectedText = Descendants<TextBlock>(previewPicker)
                    .FirstOrDefault(tb => tb.Name != "ChevronGlyph" && tb.Name != "PlaceholderText" && tb.IsVisible);
                Assert(selectedText is not null && selectedText.TextTrimming == TextTrimming.CharacterEllipsis,
                    $"PreviewPicker selected label must set CharacterEllipsis at {testWidth} DIP");
                var textRight = selectedText!.TransformToAncestor(window).Transform(new Point(0, 0)).X + selectedText.ActualWidth;
                Assert(textRight <= chevronTopLeft.X + 1.0,
                    $"PreviewPicker selected label overlapped chevron at {testWidth} DIP: textRight={textRight:F1}, chevronLeft={chevronTopLeft.X:F1}");

                previewPicker.IsDropDownOpen = true;
                Drain();
                Assert(previewPicker.IsDropDownOpen, $"PreviewPicker dropdown failed to open at {testWidth} DIP");
                previewPicker.IsDropDownOpen = false;
                Drain();

                if (Math.Abs(testWidth - 804d) < 0.1)
                {
                    Save(window, screenshots, "browser-width-804.png");
                }
            }

            // 3. Minimum 460x380 closed/disconnected state keeps NoticeBanner, title, subtitle, and listen pill unclipped.
            source.SetSessions([]);
            window.Width = 460;
            window.Height = 380;
            WaitTask(window.RefreshNowForTestAsync());
            Drain();

            Assert(noticeBanner.IsVisible, "NoticeBanner must be visible in closed session state");
            AssertInsideVertical(emptyTitle, viewportSurface, "Closed EmptyTitleText@460x380");
            AssertInsideVertical(emptySubtitle, viewportSurface, "Closed EmptySubtitleText@460x380");
            AssertInsideVertical(emptyListenPill, viewportSurface, "Closed EmptyListenPill@460x380");
            Assert(emptyScroll.ExtentHeight <= emptyScroll.ViewportHeight + 0.5,
                $"closed empty state should fit 460x380 without scrolling: extent={emptyScroll.ExtentHeight:F1}, viewport={emptyScroll.ViewportHeight:F1}");
            Save(window, screenshots, "browser-closed-460x380.png");
        }
        finally
        {
            window.Close();
            Drain();
            AppLocalization.Current.Apply(originalChoice);
            Drain();
        }
    }

    private sealed class SyntheticBrowserPreviewSource : IBrowserPreviewSource
    {
        private IReadOnlyList<BrowserPreviewView> sessions = [];
        private Dictionary<Guid, BrowserPreviewFrameView?> frames = [];

        public object ScopeIdentity => this;
        public long Generation { get; set; } = 1;
        public bool SupportsWebsiteSettings { get; set; }
        public bool SupportsBrowserSites { get; set; }
        public IReadOnlyList<BrowserSiteMemberChoice> SiteMembers { get; set; } = [];
        public int ReadCount { get; private set; }
        public long LastAfterSequence { get; private set; } = -1;

        public IReadOnlyList<BrowserSiteMemberChoice> GetBrowserSiteMembers() => SiteMembers;
        public Task<IReadOnlyList<BrowserSiteMemberChoice>> LoadBrowserSiteMembersAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult(SiteMembers);

        public void SetSessions(IReadOnlyList<BrowserPreviewView> nextSessions, params (Guid Id, BrowserPreviewFrameView? Frame)[] nextFrames)
        {
            sessions = nextSessions;
            frames = nextFrames.ToDictionary(item => item.Id, item => item.Frame);
        }

        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult(sessions);

        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken)
        {
            ReadCount++;
            LastAfterSequence = afterSequence;
            return Task.FromResult(frames.TryGetValue(previewId, out var frame) ? frame : null);
        }
    }

    private static void CheckBrowserPreviewStreamingAndAutoPopup(string tempRoot)
    {
        BrowserPreviewAutoPopupCoordinator.ResetForTests();
        var prefsStore = new BrowserPreviewPreferencesStore(Path.Combine(tempRoot, "browser-prefs"));
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var otherBranchId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var preview1 = Guid.NewGuid();
        var preview2 = Guid.NewGuid();

        var frame720 = CreateBrowserMockPng(1280, 720, Color.FromRgb(16, 128, 72));
        var frame1080 = CreateBrowserMockPng(1920, 1080, Color.FromRgb(28, 104, 184));

        var view1 = new BrowserPreviewView
        {
            PreviewId = preview1,
            MembershipId = membershipId,
            AgentId = agentId,
            AgentName = "大肥鱼",
            BranchId = branchId,
            Sequence = 1,
            Title = "实时动画测试页",
            Entry = "index.html",
            Width = 1280,
            Height = 720,
            Action = "open",
            UpdatedAt = DateTimeOffset.UtcNow,
            StreamCapable = true,
            StreamConnected = true
        };

        var streamSource = new SyntheticStreamingBrowserPreviewSource();
        streamSource.SetSessions([view1]);

        // 1. Auto-popup opens non-modal window for new preview1, does NOT re-open on repeated observe/reconnect.
        var openedId = BrowserPreviewAutoPopupCoordinator.Observe(streamSource, projectId, branchId, "实时流验收群", [view1], owner: null);
        Assert(openedId == preview1 && BrowserPreviewWindow.OpenCount == 1, "new browser_open should auto-open observer window once");
        var repeatId = BrowserPreviewAutoPopupCoordinator.Observe(streamSource, projectId, branchId, "实时流验收群", [view1 with { StreamConnected = false }], owner: null);
        Assert(repeatId is null && BrowserPreviewWindow.OpenCount == 1, "reconnect of same preview_id must not re-pop");

        // Previews on another branch must never pop into current branch scope.
        var foreignView = view1 with { PreviewId = Guid.NewGuid(), BranchId = otherBranchId };
        Assert(BrowserPreviewAutoPopupCoordinator.Observe(streamSource, projectId, branchId, "实时流验收群", [foreignView], owner: null) is null,
            "foreign branch preview must not auto-pop in current branch");

        // 2. Open window in streaming mode directly with isolated prefs store to verify frames, FPS, settings, pause & persistence.
        BrowserPreviewWindow.CloseAll();
        Drain();
        var window = BrowserPreviewWindow.OpenWithSource(streamSource, projectId, branchId, "实时流验收群", owner: null, autoPoll: false, preferencesStore: prefsStore);
        try
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            WaitFor(() => streamSource.ActiveConnection is not null && window.IsStreamModeForTest, 4000, () => "stream connect");
            var conn = streamSource.ActiveConnection!;
            Assert(streamSource.ReadCount == 0, "streaming mode must not use HTTP ReadAsync polling");

            conn.Push(new BrowserPreviewStreamMessage(
                "state",
                Preview: view1,
                Stream: new BrowserPreviewStreamState
                {
                    Capable = true,
                    Connected = true,
                    ViewerCount = 1,
                    Requested = new BrowserPreviewStreamSettings { Revision = 1, Fps = 15, Height = 720, Quality = "auto" },
                    Applied = new BrowserPreviewStreamActual { Fps = 15, Width = 1280, Height = 720, Quality = "auto" },
                    AppliedRevision = 1
                }));
            for (uint seq = 1; seq <= 5; seq++)
            {
                conn.Push(new BrowserPreviewStreamMessage(
                    "frame",
                    FrameHeader: new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, seq, seq * 33, 1280, 720),
                    FramePayload: frame720));
            }

            WaitFor(() => window.HasFrameForTest && window.DisplayedWidthForTest == 1280 && window.DisplayedHeightForTest == 720 && window.DisplayedFrameSeqForTest >= 1,
                4000, () => $"seq={window.DisplayedFrameSeqForTest}, w={window.DisplayedWidthForTest}");
            Assert(window.IsSettingsEnabledForTest, "settings must be enabled for stream-capable preview");
            Assert(window.MeasuredFpsForTest > 0, $"measured FPS must reflect presented frames (got {window.MeasuredFpsForTest})");

            // 3. Change settings in popup -> persisted + sent over WS + applied receipt with fps=0 must NOT fake target FPS + 1080p frame updates resolution.
            window.SelectStreamSettingsForTest(30, 1080, BrowserPreviewStreamQuality.Sharp);
            WaitFor(() => conn.SentSettings.Count == 1, 4000, () => "sent settings");
            WaitTask(prefsStore.WaitForPendingSavesAsync());
            var saved = prefsStore.Load();
            Assert(saved.Fps == 30 && saved.Height == 1080 && saved.Quality == BrowserPreviewStreamQuality.Sharp,
                $"preferences did not persist ({saved})");
            Assert(conn.SentSettings[0] is { Fps: 30, Height: 1080, Quality: "sharp" }, "stream settings request mismatch");

            conn.Push(new BrowserPreviewStreamMessage(
                "state",
                Preview: view1 with { Width = 1920, Height = 1080 },
                Stream: new BrowserPreviewStreamState
                {
                    Capable = true,
                    Connected = true,
                    ViewerCount = 1,
                    Requested = new BrowserPreviewStreamSettings { Revision = 2, Fps = 30, Height = 1080, Quality = "sharp" },
                    Applied = new BrowserPreviewStreamActual { Fps = 0, Width = 1920, Height = 1080, Quality = "sharp" },
                    AppliedRevision = 2
                }));
            WaitFor(() => window.SettingsStatusTextForTest.Contains("0 FPS", StringComparison.Ordinal),
                4000, () => $"settings status={window.SettingsStatusTextForTest}");
            Assert(window.SettingsStatusTextForTest.Contains("1920 × 1080", StringComparison.Ordinal) &&
                   window.SettingsStatusTextForTest.Contains("0 FPS", StringComparison.Ordinal) &&
                   !window.SettingsStatusTextForTest.Contains("30 FPS", StringComparison.Ordinal),
                $"applied.fps=0 must not fabricate target 30 FPS: {window.SettingsStatusTextForTest}");

            conn.Push(new BrowserPreviewStreamMessage(
                "state",
                Preview: view1 with { Width = 1920, Height = 1080 },
                Stream: new BrowserPreviewStreamState
                {
                    Capable = true,
                    Connected = true,
                    ViewerCount = 1,
                    Requested = new BrowserPreviewStreamSettings { Revision = 2, Fps = 30, Height = 1080, Quality = "sharp" },
                    Applied = new BrowserPreviewStreamActual { Fps = 28.4, Width = 1920, Height = 1080, Quality = "sharp" },
                    AppliedRevision = 2
                }));
            conn.Push(new BrowserPreviewStreamMessage(
                "frame",
                FrameHeader: new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, BrowserPreviewStreamProtocol.FlagSettingsApplied, 0, 6, 300, 1920, 1080),
                FramePayload: frame1080));
            WaitFor(() => window.DisplayedWidthForTest == 1920 && window.DisplayedHeightForTest == 1080 && window.DisplayedFrameSeqForTest == 6,
                4000, () => $"w={window.DisplayedWidthForTest}, h={window.DisplayedHeightForTest}, seq={window.DisplayedFrameSeqForTest}");
            Assert(window.SettingsStatusTextForTest.Contains("1920 × 1080", StringComparison.Ordinal) &&
                   window.SettingsStatusTextForTest.Contains("28.4 FPS", StringComparison.Ordinal),
                $"settings applied receipt missing actual fps: {window.SettingsStatusTextForTest}");

            // 4. Pause sends pause=true over WS; resume sends pause=false.
            var pauseBtn = (Button)window.FindName("PauseToggleButton");
            ((IInvokeProvider)new ButtonAutomationPeer(pauseBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => conn.PauseEvents.Contains(true), 4000, () => "pause=true");
            ((IInvokeProvider)new ButtonAutomationPeer(pauseBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => conn.PauseEvents.Contains(false), 4000, () => "pause=false");

            // 5. Legacy preview disables settings with clear hint.
            conn.Push(new BrowserPreviewStreamMessage(
                "state",
                Preview: view1 with { StreamCapable = false, StreamConnected = false },
                Stream: new BrowserPreviewStreamState { Capable = false, Connected = false }));
            WaitFor(() => !window.IsSettingsEnabledForTest, 4000, () => "legacy disable");
            Assert(window.SettingsStatusTextForTest.Contains("旧版快照", StringComparison.Ordinal),
                $"expected legacy hint, got '{window.SettingsStatusTextForTest}'");

            // 6. Auto-popup reuse: new preview2 switches existing window without creating a second window.
            var view2 = view1 with { PreviewId = preview2, Title = "第二个预览" };
            streamSource.SetSessions([view1, view2]);
            var opened2 = BrowserPreviewAutoPopupCoordinator.Observe(streamSource, projectId, branchId, "实时流验收群", [view1, view2], owner: null);
            Assert(opened2 == preview2 && BrowserPreviewWindow.OpenCount == 1, "new preview should reuse existing observer window");
            WaitFor(() => window.CurrentPreviewIdForTest == preview2, 4000, () => $"current={window.CurrentPreviewIdForTest}");
        }
        finally
        {
            window.Close();
            Drain();
        }

        // 7. After user closes window, dismissed preview1/preview2 must NOT auto-pop again, while brand-new preview3 does.
        Assert(BrowserPreviewAutoPopupCoordinator.Observe(streamSource, projectId, branchId, "实时流验收群", [view1], owner: null) is null,
            "dismissed preview1 must not auto-pop again");
        var preview3 = Guid.NewGuid();
        var view3 = view1 with { PreviewId = preview3, Title = "新会话" };
        streamSource.SetSessions([view3]);
        var opened3 = BrowserPreviewAutoPopupCoordinator.Observe(streamSource, projectId, branchId, "实时流验收群", [view3], owner: null);
        Assert(opened3 == preview3 && BrowserPreviewWindow.OpenCount == 1, "fresh preview3 should auto-pop after earlier dismissal");
        BrowserPreviewWindow.CloseAll();
        BrowserPreviewAutoPopupCoordinator.ResetForTests();
        Drain();
    }

    private sealed class SyntheticStreamingBrowserPreviewSource : IBrowserPreviewSource
    {
        private IReadOnlyList<BrowserPreviewView> sessions = [];
        public object ScopeIdentity => this;
        public long Generation { get; set; } = 1;
        public bool SupportsStreaming => true;
        public int ReadCount { get; private set; }
        public SyntheticStreamConnection? ActiveConnection { get; private set; }

        public void SetSessions(IReadOnlyList<BrowserPreviewView> next) => sessions = next;

        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult(sessions);

        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken)
        {
            ReadCount++;
            return Task.FromResult<BrowserPreviewFrameView?>(null);
        }

        public Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken)
        {
            ActiveConnection = new SyntheticStreamConnection();
            return Task.FromResult<IBrowserPreviewStreamConnection?>(ActiveConnection);
        }
    }

    private sealed class SyntheticStreamConnection : IBrowserPreviewStreamConnection
    {
        private readonly System.Threading.Channels.Channel<BrowserPreviewStreamMessage> channel =
            System.Threading.Channels.Channel.CreateUnbounded<BrowserPreviewStreamMessage>();
        public List<BrowserPreviewStreamSettingsRequest> SentSettings { get; } = [];
        public List<bool> PauseEvents { get; } = [];

        public void Push(BrowserPreviewStreamMessage message) => channel.Writer.TryWrite(message);

        public IAsyncEnumerable<BrowserPreviewStreamMessage> ReadAsync(CancellationToken cancellationToken = default) =>
            channel.Reader.ReadAllAsync(cancellationToken);

        public Task SendSettingsAsync(BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default)
        {
            SentSettings.Add(settings);
            return Task.CompletedTask;
        }

        public Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
        {
            PauseEvents.Add(paused);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static void CheckBrowserPreviewWsBlockedHttpFallback(string tempRoot)
    {
        var prevDelays = BrowserPreviewWindow.StreamReconnectDelaysOverride;
        BrowserPreviewWindow.StreamReconnectDelaysOverride = [TimeSpan.FromMilliseconds(120)];
        try
        {
            var projectId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            var membershipId = Guid.NewGuid();
            var agentId = Guid.NewGuid();
            var previewId = Guid.NewGuid();
            var frame1Png = CreateBrowserMockPng(640, 400, Color.FromRgb(42, 128, 185));
            var frame2Png = CreateBrowserMockPng(640, 400, Color.FromRgb(18, 160, 108));
            var frame1B64 = Convert.ToBase64String(frame1Png);
            var frame2B64 = Convert.ToBase64String(frame2Png);

            var view1 = new BrowserPreviewView
            {
                PreviewId = previewId,
                MembershipId = membershipId,
                AgentId = agentId,
                AgentName = "大肥鱼",
                BranchId = branchId,
                Sequence = 1,
                Title = "WS 阻断回退测试",
                Entry = "index.html",
                Width = 640,
                Height = 400,
                Action = "open",
                UpdatedAt = DateTimeOffset.UtcNow,
                StreamCapable = true,
                StreamConnected = true
            };

            // Case 1: New Hub + New Desktop, WS throws transport error while HTTP List/Read works, then WS recovers.
            var fallbackSource = new FallbackStreamingBrowserPreviewSource();
            fallbackSource.SetHttpSnapshot(view1, frame1B64);
            fallbackSource.ConnectBehavior = FallbackConnectMode.ThrowTransport;

            var window = BrowserPreviewWindow.OpenWithSource(fallbackSource, projectId, branchId, "代理阻断测试群", owner: null, autoPoll: false);
            try
            {
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                WaitFor(() => window.IsStreamFallbackToHttpForTest && window.HasFrameForTest && window.DisplayedSequenceForTest == 1,
                    4000, () => $"fallback={window.IsStreamFallbackToHttpForTest}, seq={window.DisplayedSequenceForTest}, reads={fallbackSource.ReadCount}");
                Assert(!window.IsSettingsEnabledForTest, "settings must be disabled during HTTP fallback");
                Assert(fallbackSource.ReadCount >= 1, "HTTP ReadAsync must serve snapshots when WS is blocked");

                // Next HTTP snapshot seq=2 arrives while WS is still blocked.
                var view2 = view1 with { Sequence = 2, Action = "snapshot", UpdatedAt = DateTimeOffset.UtcNow };
                fallbackSource.SetHttpSnapshot(view2, frame2B64);
                WaitTask(window.RefreshNowForTestAsync());
                Drain();
                Assert(window.DisplayedSequenceForTest == 2, $"expected HTTP fallback to advance to seq=2, got {window.DisplayedSequenceForTest}");

                // Now test interleaved completion: hold an HTTP ReadAsync in flight while WS recovers and pushes a 1280x720 frame!
                var view3 = view2 with { Sequence = 3, Action = "snapshot", UpdatedAt = DateTimeOffset.UtcNow };
                var staleHttpGate = new TaskCompletionSource<BrowserPreviewFrameView?>(TaskCreationOptions.RunContinuationsAsynchronously);
                fallbackSource.SetHttpSnapshot(view3, frame1B64);
                fallbackSource.HoldNextRead = staleHttpGate;
                var inFlightHttpRefresh = window.RefreshNowForTestAsync();
                WaitFor(() => fallbackSource.HasPendingHeldRead, 4000, () => "held HTTP ReadAsync");

                // WS becomes reachable and delivers a newer 1280x720 stream frame while HTTP ReadAsync is still pending.
                var streamFrame720 = CreateBrowserMockPng(1280, 720, Color.FromRgb(22, 130, 90));
                fallbackSource.ConnectBehavior = FallbackConnectMode.Succeed;
                WaitFor(() => fallbackSource.ActiveConnection is not null && window.IsStreamModeForTest && !window.IsStreamFallbackToHttpForTest,
                    4000, () => $"streamMode={window.IsStreamModeForTest}, fallback={window.IsStreamFallbackToHttpForTest}");
                var conn = fallbackSource.ActiveConnection!;
                conn.Push(new BrowserPreviewStreamMessage(
                    "state",
                    Preview: view3 with { Width = 1280, Height = 720 },
                    Stream: new BrowserPreviewStreamState
                    {
                        Capable = true,
                        Connected = true,
                        ViewerCount = 1,
                        Requested = new BrowserPreviewStreamSettings { Revision = 1, Fps = 15, Height = 720, Quality = "auto" },
                        Applied = new BrowserPreviewStreamActual { Fps = 14.9, Width = 1280, Height = 720, Quality = "auto" },
                        AppliedRevision = 1
                    }));
                conn.Push(new BrowserPreviewStreamMessage(
                    "frame",
                    FrameHeader: new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, 10, 500, 1280, 720),
                    FramePayload: streamFrame720));
                WaitFor(() => window.IsSettingsEnabledForTest && window.DisplayedFrameSeqForTest == 10 && window.DisplayedWidthForTest == 1280,
                    4000, () => $"enabled={window.IsSettingsEnabledForTest}, frameSeq={window.DisplayedFrameSeqForTest}, w={window.DisplayedWidthForTest}");

                // Now complete the stale in-flight HTTP ReadAsync with an older 640x400 frame -> must be discarded by epoch fence!
                staleHttpGate.SetResult(new BrowserPreviewFrameView(view3, "image/png", frame1B64));
                WaitTask(inFlightHttpRefresh);
                Drain();
                Assert(window.DisplayedWidthForTest == 1280 && window.DisplayedHeightForTest == 720 && window.DisplayedFrameSeqForTest == 10,
                    $"stale HTTP ReadAsync overwrote live WS frame (w={window.DisplayedWidthForTest}, h={window.DisplayedHeightForTest}, seq={window.DisplayedFrameSeqForTest})");

                // Now disconnect WS while pushing a trailing stale WS frame, and fall back to HTTP seq=4 (640x400) -> old WS frame must not overwrite HTTP fallback!
                fallbackSource.ConnectBehavior = FallbackConnectMode.ThrowTransport;
                var view4 = view3 with { Sequence = 4, Width = 640, Height = 400, Action = "snapshot", UpdatedAt = DateTimeOffset.UtcNow };
                fallbackSource.SetHttpSnapshot(view4, frame2B64);
                conn.Push(new BrowserPreviewStreamMessage(
                    "frame",
                    FrameHeader: new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, 11, 550, 1280, 720),
                    FramePayload: streamFrame720));
                _ = conn.DisposeAsync();
                WaitFor(() => window.IsStreamFallbackToHttpForTest && window.DisplayedSequenceForTest == 4 && window.DisplayedWidthForTest == 640,
                    4000, () => $"fallback={window.IsStreamFallbackToHttpForTest}, seq={window.DisplayedSequenceForTest}, w={window.DisplayedWidthForTest}");
                Pause(100);
                Assert(window.DisplayedWidthForTest == 640 && window.DisplayedHeightForTest == 400 && window.DisplayedSequenceForTest == 4,
                    $"disconnected WS frame leaked over HTTP fallback (w={window.DisplayedWidthForTest}, seq={window.DisplayedSequenceForTest})");
            }
            finally
            {
                window.Close();
                Drain();
            }

            // Case 2: ConnectStreamAsync returns null -> falls back to HTTP List/Read without infinite WS loop.
            var nullSource = new FallbackStreamingBrowserPreviewSource();
            nullSource.SetHttpSnapshot(view1, frame1B64);
            nullSource.ConnectBehavior = FallbackConnectMode.ReturnNull;
            var nullWindow = BrowserPreviewWindow.OpenWithSource(nullSource, projectId, branchId, "WS 返回空回退", owner: null, autoPoll: false);
            try
            {
                nullWindow.ShowActivated = false;
                nullWindow.ShowInTaskbar = false;
                WaitFor(() => nullWindow.IsStreamFallbackToHttpForTest && nullWindow.HasFrameForTest && nullWindow.DisplayedSequenceForTest == 1,
                    4000, () => $"nullFallback={nullWindow.IsStreamFallbackToHttpForTest}, seq={nullWindow.DisplayedSequenceForTest}");
            }
            finally
            {
                nullWindow.Close();
                Drain();
            }

            // Case 3: Authorization failure on WS must invalidate window and NEVER fall back to HTTP snapshots.
            var authFailSource = new FallbackStreamingBrowserPreviewSource();
            authFailSource.SetHttpSnapshot(view1, frame1B64);
            authFailSource.ConnectBehavior = FallbackConnectMode.ThrowUnauthorized;
            var authWindow = BrowserPreviewWindow.OpenWithSource(authFailSource, projectId, branchId, "授权失效终止", owner: null, autoPoll: false);
            try
            {
                authWindow.ShowActivated = false;
                authWindow.ShowInTaskbar = false;
                WaitFor(() => authWindow.IsInvalidatedForTest, 4000, () => $"invalidated={authWindow.IsInvalidatedForTest}");
                Assert(authFailSource.ReadCount == 0, $"auth failure must not fall back to HTTP ReadAsync (reads={authFailSource.ReadCount})");
            }
            finally
            {
                authWindow.Close();
                Drain();
            }
        }
        finally
        {
            BrowserPreviewWindow.StreamReconnectDelaysOverride = prevDelays;
        }
    }

    private enum FallbackConnectMode { ThrowTransport, ReturnNull, Succeed, ThrowUnauthorized }

    private sealed class FallbackStreamingBrowserPreviewSource : IBrowserPreviewSource
    {
        private BrowserPreviewView? currentView;
        private string? currentFrameB64;

        public object ScopeIdentity => this;
        public long Generation { get; set; } = 1;
        public bool SupportsStreaming => true;
        public FallbackConnectMode ConnectBehavior { get; set; } = FallbackConnectMode.ThrowTransport;
        public int ReadCount { get; private set; }
        public SyntheticStreamConnection? ActiveConnection { get; private set; }
        public TaskCompletionSource<BrowserPreviewFrameView?>? HoldNextRead { get; set; }
        public bool HasPendingHeldRead { get; private set; }

        public void SetHttpSnapshot(BrowserPreviewView view, string frameBase64)
        {
            currentView = view;
            currentFrameB64 = frameBase64;
        }

        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserPreviewView>>(currentView is null ? [] : [currentView]);

        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken)
        {
            ReadCount++;
            if (HoldNextRead is { } held)
            {
                HoldNextRead = null;
                HasPendingHeldRead = true;
                return held.Task;
            }
            if (currentView is null || currentView.PreviewId != previewId) return Task.FromResult<BrowserPreviewFrameView?>(null);
            var newer = currentView.Sequence > afterSequence;
            return Task.FromResult<BrowserPreviewFrameView?>(
                new BrowserPreviewFrameView(currentView, newer ? "image/png" : null, newer ? currentFrameB64 : null));
        }

        public Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken)
        {
            switch (ConnectBehavior)
            {
                case FallbackConnectMode.ThrowTransport:
                    return Task.FromException<IBrowserPreviewStreamConnection?>(new IOException("Proxy blocked WebSocket upgrade."));
                case FallbackConnectMode.ReturnNull:
                    return Task.FromResult<IBrowserPreviewStreamConnection?>(null);
                case FallbackConnectMode.ThrowUnauthorized:
                    return Task.FromException<IBrowserPreviewStreamConnection?>(
                        new HarnessHub.Contracts.Errors.HarnessHubBusinessException(
                            HarnessHub.Contracts.Errors.BusinessErrorCodes.DesktopUnauthorized,
                            "Desktop session token revoked."));
                default:
                    ActiveConnection = new SyntheticStreamConnection();
                    return Task.FromResult<IBrowserPreviewStreamConnection?>(ActiveConnection);
            }
        }
    }

    private static byte[] CreateSolidPng(int width, int height, Color color)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = 255;
        }

        using var ms = new MemoryStream();
        new PngBitmapEncoder { Frames = { BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride)) } }.Save(ms);
        return ms.ToArray();
    }

    private static byte[] CreateBrowserMockPng(int width, int height, Color accent)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = y * stride + x * 4;
                Color c;
                if (y < 48) c = accent;
                else if (x >= 32 && x < width - 32 && y >= 72 && y < 180) c = Color.FromRgb(245, 247, 246);
                else c = Color.FromRgb(255, 255, 255);
                pixels[idx] = c.B;
                pixels[idx + 1] = c.G;
                pixels[idx + 2] = c.R;
                pixels[idx + 3] = 255;
            }
        }

        using var ms = new MemoryStream();
        new PngBitmapEncoder { Frames = { BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride)) } }.Save(ms);
        return ms.ToArray();
    }

    private static byte[] BuildHhwebJson(
        string artifactId,
        string? parentRevision,
        string title,
        string entry,
        IReadOnlyList<(string Path, byte[] Bytes)> files,
        string? formatOverride = null,
        string? revisionOverride = null,
        bool corruptFirstFileSha = false)
    {
        var hashed = files.Select((item, idx) =>
        {
            var sha = Convert.ToHexStringLower(SHA256.HashData(item.Bytes));
            if (corruptFirstFileSha && idx == 0) sha = new string('0', 64);
            return (item.Path, Size: (long)item.Bytes.Length, Sha: sha, Base64: Convert.ToBase64String(item.Bytes));
        }).ToArray();

        var revision = revisionOverride ?? WebArtifactPackage.ComputeRevision(
            artifactId,
            parentRevision,
            entry,
            hashed.Select(h => (h.Path, h.Size, h.Sha)));

        var payload = new
        {
            format = formatOverride ?? WebArtifactPackage.FormatId,
            artifact_id = artifactId,
            revision,
            parent_revision = parentRevision,
            title,
            entry,
            files = hashed.Select(h => new
            {
                path = h.Path,
                size = h.Size,
                sha256 = h.Sha,
                content_base64 = h.Base64
            }).ToArray()
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    private static void ExpectArtifactError(Action action, string label)
    {
        try
        {
            action();
        }
        catch (WebArtifactException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected WebArtifactException for: {label}");
    }

    private sealed class MissingRuntimeProbe : IWebPreviewRuntimeProbe
    {
        public WebPreviewRuntimeProbeResult Probe() =>
            new(false, null, "当前系统未安装 Microsoft Edge WebView2 运行时，已自动降级为只读源码查看。");
    }

    private sealed class AvailableRuntimeStubProbe : IWebPreviewRuntimeProbe
    {
        public WebPreviewRuntimeProbeResult Probe() => new(true, "synthetic-stub", null);
    }

    private static Window Show(FrameworkElement content, double width, double height, string title)
    {
        var window = new Window
        {
            Content = content,
            Width = width,
            Height = height,
            ShowInTaskbar = false,
            ShowActivated = false,
            Title = title
        };
        window.Show();
        Drain();
        window.UpdateLayout();
        Drain();
        return window;
    }

    private static void SwitchPalette(string name)
    {
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
        });
    }

    private static void WaitFor(Func<bool> condition, int timeoutMs = 4000, Func<string>? describe = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                var detail = describe is null ? string.Empty : $" ({describe()})";
                throw new TimeoutException($"Timed out waiting for synthetic web preview condition{detail}.");
            }

            Drain();
            Thread.Sleep(20);
        }
    }

    private static T WaitTask<T>(Task<T> task, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted)
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Timed out waiting for async preview task.");
            }

            Drain();
            Thread.Sleep(20);
        }

        return task.GetAwaiter().GetResult();
    }

    private static void WaitTask(Task task, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted)
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Timed out waiting for async preview task.");
            }

            Drain();
            Thread.Sleep(20);
        }

        task.GetAwaiter().GetResult();
    }

    private static void Pause(int ms)
    {
        var deadline = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < deadline)
        {
            Drain();
            Thread.Sleep(20);
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T matched) yield return matched;
            foreach (var grand in Descendants<T>(child)) yield return grand;
        }
    }

    private static void Save(FrameworkElement element, string? folder, string name)
    {
        if (folder is null) return;
        element.UpdateLayout();
        Drain();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
