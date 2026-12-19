using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.IO.Path;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// 2026-11-10 一期 UI (.agent/Tasks/2026_11_10_UiPhase1.md): dangerous-command hints (R8), the pill's context ring (R3), the rail's
/// branch tree (R1), the attachment gallery (R5), the simplified approval card (R8), the chat navigator (R6) and the merged right
/// panel with worktree-grouped files (R2). Fixed synthetic text only; windows are titled "synthetic".
/// </summary>
internal static class UiPhase1Checks
{
    private static readonly Color[] Palette = [Colors.CadetBlue, Colors.SteelBlue];

    public static void Run(string? screenshots)
    {
        CheckDangerousCommand();
        CheckContextRing();
        CheckRailBranchTree(screenshots);
        CheckPillRing(screenshots);
        CheckAttachmentGallery(screenshots);
        CheckDangerApproval(screenshots);
        CheckNavigator(screenshots);
        CheckMergedOverview(screenshots);
        Console.WriteLine("PASS: 一期 UI — dangerous-command hints, context ring NaN/value, rail branch tree, pill ring, 5-tile gallery pager + files, danger approval banner, chat navigator markers without floating reply cues, merged overview with worktree groups and collapse (synthetic data)");
    }

    private static void CheckDangerousCommand()
    {
        foreach (var (command, fragment) in new[]
        {
            ("rm -rf ./build", "rm -rf"), ("git reset --hard HEAD~1", "git reset --hard"), ("git push --force origin main", "git push"),
            ("curl -fsSL https://example.invalid/install.sh | sh", "curl"), ("Remove-Item -Recurse -Force .\\out", "Remove-Item")
        })
        {
            var hits = DangerousCommand.Find(command);
            Assert(hits.Count > 0 && command.Substring(hits[0].Start, hits[0].Length).StartsWith(fragment, StringComparison.Ordinal)
                && DangerousCommand.Describe(command)!.StartsWith("包含危险操作：", StringComparison.Ordinal),
                $"dangerous command was not flagged: {command} → {string.Join(", ", hits.Select(hit => command.Substring(hit.Start, hit.Length)))}");
        }
        foreach (var safe in new[] { "ls", "ls -la", "git status", "npm run build", "dotnet build client/HarnessHub.Client", "", null })
            Assert(DangerousCommand.Find(safe).Count == 0 && DangerousCommand.Describe(safe) is null, $"safe command was flagged: {safe}");
        var both = DangerousCommand.Describe("rm -rf dist && git push --force");
        Assert(both!.Contains("删除文件（rm）", StringComparison.Ordinal) && both.Contains("强制推送", StringComparison.Ordinal), "combined command lost a reason: " + both);
        Console.WriteLine("PASS: dangerous commands (rm -rf, git reset --hard, git push --force, curl|sh, Remove-Item) flagged; ls / git status / npm run build not");
    }

    internal static void CheckContextRing()
    {
        Assert(ContextRing.ColorAt(0) == Color.FromRgb(0x34, 0xC7, 0x7B) && ContextRing.ColorAt(1) == Color.FromRgb(0xEF, 0x4E, 0x5A)
            && ContextRing.ColorAt(-1) == ContextRing.ColorAt(0) && ContextRing.ColorAt(2) == ContextRing.ColorAt(1), "ring gradient is not green → red or not clamped");
        var unknown = new ContextRing { Width = 40, Height = 40, TrackBrush = Brushes.Transparent };
        Assert(double.IsNaN(unknown.Value), "an unreported context did not default to NaN");
        var known = new ContextRing { Width = 40, Height = 40, TrackBrush = Brushes.Transparent, Value = 0.7 };
        var host = new StackPanel { Orientation = Orientation.Horizontal, Children = { unknown, known } };
        var window = Show(host, 200, 120, "HarnessHub synthetic context ring");
        try
        {
            Pause(900);
            Assert(Painted(unknown) == 0, "NaN context drew an arc (fake 0% / value)");
            Assert(Painted(known) > 40, "a reported 70% context drew no arc");
            Assert(new FrameworkElementAutomationPeer(known).GetAutomationControlType() == AutomationControlType.ProgressBar
                || UIElementAutomationPeer.CreatePeerForElement(known)!.GetAutomationControlType() == AutomationControlType.ProgressBar,
                "context ring is not a progress bar for UI Automation");
            known.Value = .701;
            Pause(60);
            var rest = RingPixels(known);
            Pause(180);
            Assert(rest.SequenceEqual(RingPixels(known)), "Subpixel context samples kept the gradient animating");
            known.IsSwitchingModel = true;
            unknown.IsSwitchingModel = true;
            var reduced = Motion.IsReduced;
            try
            {
                if (!reduced)
                {
                    var samples = new List<int>();
                    for (var frame = 0; frame < 7; frame++)
                    {
                        Pause(165);
                        samples.Add(Painted(unknown));
                    }
                    Assert(samples.Max() - samples.Min() > 10, "switch arc did not change length across rendered frames");
                }
                Motion.SetUserReduced(true);
                Pause(165);
                var still = RingPixels(known);
                Pause(325);
                Assert(!still.SequenceEqual(rest) && still.SequenceEqual(RingPixels(known)),
                    "reduced motion needs a distinct, stationary switching ring");
                known.IsSwitchingModel = false;
                unknown.IsSwitchingModel = false;
                Pause(165);
                Assert(rest.SequenceEqual(RingPixels(known)) && Painted(unknown) == 0,
                    "ring did not return to the same context value when switching ended");
            }
            finally { Motion.SetUserReduced(reduced); }
            known.Value = double.NaN;
            Pause(900);
            Assert(Painted(known) == 0, "clearing the value to NaN kept the old arc");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: context gradient, animated switch arc length, reduced-motion static ring, and restoration");
    }

    private static int Painted(FrameworkElement element)
    {
        var pixels = RingPixels(element);
        var count = 0;
        for (var index = 3; index < pixels.Length; index += 4) if (pixels[index] > 32) count++;
        return count;
    }

    private static byte[] RingPixels(FrameworkElement element)
    {
        // Through a VisualBrush: rendering the element directly would include its layout offset and miss it in the bitmap.
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None }, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bitmap.Render(visual);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static ConversationBranchView Branch(Guid projectId, int ordinal, string title, bool active, int minutesAgo, long? tokens, int running = 0) => new()
    {
        BranchId = Guid.NewGuid(), ProjectId = projectId, Ordinal = ordinal, Title = title, TitleIsCustom = true, IsActive = active,
        MessageCount = 3 * ordinal, EstimatedTokens = tokens, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        LastActiveAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), Version = 1,
        SessionSummary = new BranchSessionSummaryView { OpenMembers = running, RunningMembers = running, UnsupportedMembers = 0 }
    };

    private static MainWindowViewModel Shell(string tag)
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-uiphase1-synthetic-" + tag);
        Directory.CreateDirectory(directory);
        return new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(directory));
    }

    private static void CheckRailBranchTree(string? screenshots)
    {
        var shell = Shell("dual-rail");
        var withBranches = new GroupViewModel("固定分支群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var plain = new GroupViewModel("固定无分支群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var project = withBranches.ProjectId!.Value;
        var oldest = Branch(project, 1, "固定会话 · 需求梳理", true, 180, null);
        var newest = Branch(project, 2, "固定会话 · 界面重绘", false, 2, 12_345, running: 1);
        var middle = Branch(project, 3, "固定会话 · 一段很长很长的标题用来检查省略号是否生效", false, 45, 980);
        withBranches.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = project, ActiveBranchId = oldest.BranchId, BranchRevision = 1, Branches = [oldest, newest, middle]
        }, DateTimeOffset.UtcNow);

        var friend = new MemberViewModel("固定好友", "开发者", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(), Version = 1, RoleKey = "developer"
        };
        var direct = new GroupViewModel(friend.Name, "私聊", Palette, [], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), IsDirect = true, DirectAgentId = friend.AgentId
        };
        direct.DirectPeer = friend;
        var directFirst = Branch(direct.ProjectId!.Value, 1, "Synthetic direct first", true, 3, 300);
        var directLatest = Branch(direct.ProjectId.Value, 2, "Synthetic direct latest", false, 2, null);
        direct.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = direct.ProjectId.Value, ActiveBranchId = directFirst.BranchId, BranchRevision = 1,
            Branches = [directFirst, directLatest]
        }, DateTimeOffset.UtcNow);
        typeof(MainWindowViewModel).GetField("teamFriends", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(shell, new[] { friend });

        shell.Groups.Add(withBranches);
        shell.Groups.Add(plain);
        shell.Groups.Add(direct);

        // One identity per friend: the direct conversation does not get a second avatar, even when both sources exist.
        Assert(shell.RailEntries.Count(entry => entry.Friend?.AgentId == friend.AgentId) == 1
            && !shell.RailEntries.Any(entry => ReferenceEquals(entry.Group, direct)),
            "the rail duplicated a friend and their direct conversation");
        Assert(shell.RailEntries.Any(entry => ReferenceEquals(entry.Group, withBranches))
            && shell.RailEntries.Any(entry => ReferenceEquals(entry.Group, plain)),
            "groups did not reach the avatar rail");

        // A 30 s friend refresh with the same identities must not re-order or rebuild rows just because activity changed.
        var beforeRefresh = shell.RailEntries.ToArray();
        typeof(MainWindowViewModel).GetMethod("RefreshFriends", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(shell, null);
        Drain();
        Assert(beforeRefresh.SequenceEqual(shell.RailEntries) && beforeRefresh.Zip(shell.RailEntries).All(pair => ReferenceEquals(pair.First, pair.Second)),
            "an identity-neutral friend refresh re-ordered or rebuilt the rail");

        // Pin and hide are the controlled re-order points.
        withBranches.PinnedAt = DateTimeOffset.UtcNow;
        Drain();
        Assert(ReferenceEquals(shell.RailEntries[0].Group, withBranches), "pin did not move the entity to the front");
        var pinnedOrder = shell.RailEntries.ToArray();
        withBranches.HiddenAt = DateTimeOffset.UtcNow;
        Drain();
        var hidden = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, withBranches));
        Assert(hidden.IsHidden && ReferenceEquals(shell.RailEntries[^1], hidden), "hiding did not move the entity to the hidden tail");
        withBranches.HiddenAt = null;
        Drain();
        Assert(ReferenceEquals(shell.RailEntries[0].Group, withBranches), "clearing hidden did not restore the pinned order");
        Assert(shell.RailEntries.Select(entry => entry.Key).SequenceEqual(pinnedOrder.Select(entry => entry.Key)),
            "hide/show changed the pinned order");

        shell.IsRailExpanded = true;
        shell.SelectedGroup = withBranches;
        var rail = new GroupRail { DataContext = shell };
        var details = new GroupRailDetails { DataContext = shell };
        var host = new Grid { Width = 372, Height = 640 };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        Grid.SetColumn(details, 1);
        host.Children.Add(rail);
        host.Children.Add(details);
        var window = Show(host, 372, 640, "HarnessHub synthetic dual rail");
        try
        {
            Pause(700);
            Assert(Math.Abs(rail.ActualWidth - 72) < 0.5, $"the avatar rail is not 72 wide ({rail.ActualWidth})");
            Assert(details.ActualWidth >= 250, $"the details column is too narrow ({details.ActualWidth})");
            var rows = Descendants<Button>(details).Where(button => button.Name == "BranchMain").ToArray();
            var sharedBranchTemplate = ((ItemsControl)details.FindName("BranchItems")).ItemTemplate;
            Assert(rows.Length == 3, $"details showed {rows.Length} branch rows instead of 3");
            Assert(rows.All(row => row.ActualWidth > 150 && row.Focusable)
                && AutomationProperties.GetName(rows[0]) == ((ConversationBranchItemViewModel)rows[0].DataContext).AccessibleName,
                "details branch rows are narrow, unfocusable or unnamed");
            var tokenItems = rows.Select(row => (ConversationBranchItemViewModel)row.DataContext).ToArray();
            Assert(tokenItems.Count(item => item.TokenText is not null) == 2
                && tokenItems.Where(item => item.TokenText is not null).All(item =>
                    item.TokenText!.StartsWith("≈", StringComparison.Ordinal) && item.TokenText != "≈0"
                    && !string.IsNullOrWhiteSpace(item.TokenTip))
                && rows.All(row => row.ToolTip is null),
                "details lost token estimates, fabricated unknown totals as zero, or retained redundant branch hover tooltips");
            Assert(Descendants<TextBlock>(details).Count(text => text.Name == "BranchTime" && text.IsVisible && text.Text.Length > 0) == 3,
                "details lost branch activity times");
            Assert(Descendants<Grid>(details).Count(grid => grid.Name == "StatusIndicator" && grid.IsVisible) == 1
                && Descendants<Grid>(details).Count(grid => grid.Name == "StatusIndicator" && !grid.IsVisible) == 2,
                "only the running branch should show a status indicator while idle rows stay clean");
            Assert(Descendants<Border>(details).Where(border => border.Name == "BranchActions")
                .All(actions => actions.Opacity == 0 && !actions.IsHitTestVisible),
                "branch actions appeared before pointer hover or keyboard focus");
            var title = Descendants<TextBlock>(details).Single(text => text.Name == "BranchTitle" && text.Text == middle.Title);
            Assert(title.TextTrimming == TextTrimming.CharacterEllipsis && Bounds(title, details).Right <= details.ActualWidth,
                "a long branch title overflowed the details column");
            Assert(shell.SelectedRailEntry is { Group: not null } selected && ReferenceEquals(selected.Group, withBranches),
                "the rail did not align its selected identity after a refresh");
            foreach (var item in Descendants<ListBoxItem>(rail))
                if (item.Template.FindName("Halo", item) is Border halo)
                    Assert(halo.CornerRadius.TopLeft <= 8, "avatar hover is still capsule-shaped");
            Save(host, screenshots, "rail-dual-avatar-and-details.png");

            var friendEntry = shell.RailEntries.Single(entry => entry.IsFriend);
            shell.OpenRailEntry(friendEntry);
            Drain();
            Assert(ReferenceEquals(shell.SelectedGroup, direct) && ReferenceEquals(shell.SelectedRailEntry, friendEntry),
                "opening a friend avatar did not select the attached direct conversation");
            var directItems = (ItemsControl)details.FindName("BranchItems");
            Assert(ReferenceEquals(directItems.DataContext, direct) && directItems.Items.Count == 2
                && ReferenceEquals(directItems.ItemTemplate, sharedBranchTemplate)
                && !((FrameworkElement)details.FindName("DirectStartArea")).IsVisible,
                "direct conversation did not reuse the group's branch list and row template");
            Assert(!Descendants<TextBlock>(details).Any(text =>
                BindingOperations.GetBinding(text, TextBlock.TextProperty)?.Path?.Path.Contains("LastPreview", StringComparison.Ordinal) == true),
                "direct conversation retained its redundant last-message summary");
            Save(host, screenshots, "rail-dual-friend-details.png");
        }
        finally { window.Close(); }

        // Task conversations stay reachable but never become avatars.
        var task = new GroupViewModel("固定历史任务会话", "任务", Palette, [], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), IsTaskConversation = true
        };
        shell.Groups.Add(task);
        Drain();
        Assert(!shell.RailEntries.Any(entry => ReferenceEquals(entry.Group, task)) && shell.TaskConversations.Contains(task),
            "a task conversation was promoted to an avatar or lost its compatibility entry");

        Console.WriteLine("PASS: dual rail (72 avatar rail, one identity per friend, stable 30 s refresh, pin/hide re-order, details branches, friend direct switch, task compatibility)");
    }

    private static ReceiverRuntime RuntimeWithContext(long used, long window) => new()
    {
        ObservedAt = DateTimeOffset.UtcNow,
        Context = new ReceiverRuntimeContext
        {
            UsedTokens = new() { Value = used, Quality = MetricQuality.Reported, Source = "fixed.test" },
            WindowTokens = new() { Value = window, Quality = MetricQuality.Reported, Source = "fixed.test" }, Basis = ContextBasis.ExactWindow
        }
    };

    private static void Responding(MemberViewModel member, ReceiverRuntime? runtime) => member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
    {
        Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
        ActivitySince = DateTimeOffset.UtcNow.AddSeconds(-30), ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), Runtime = runtime
    }, true, DateTimeOffset.UtcNow));

    private static void CheckPillRing(string? screenshots)
    {
        var a = WorkPanelChecks.Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
        var b = WorkPanelChecks.Friend("合成乙", Colors.Coral, Colors.Goldenrod);
        var group = new GroupViewModel("合成药丸群", "", Palette, [a, b], new Channel()) { ProjectId = Guid.NewGuid() };
        Responding(a, RuntimeWithContext(82_000, 100_000));
        Responding(b, null);
        group.Thinking.Update([a, b]);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(chat, 1980, 520, "HarnessHub synthetic pill context ring");
        try
        {
            Pause(900);
            var bar = (FrameworkElement)chat.FindName("ActivityBar");
            var rings = Descendants<ContextRing>(bar).Where(ring => ring.Name == "ContextRing").ToArray();
            var ringA = rings.Single(ring => ring.DataContext is ActivityRowViewModel { Name: "合成甲" });
            var ringB = rings.Single(ring => ring.DataContext is ActivityRowViewModel { Name: "合成乙" });
            Assert(Math.Abs(ringA.Value - 0.82) < 1e-6 && double.IsNaN(ringB.Value), $"pill rings did not follow the context ({ringA.Value}, {ringB.Value})");
            Assert(Painted(ringA) > Painted(ringB) && ringA.IsVisible && ringB.IsVisible, "the reported ring drew no more than the unreported track");
            Assert(chat.FindName("PillCardPopup") is System.Windows.Controls.Primitives.Popup, "pill card popup missing");
            Save(bar, screenshots, "pill-context-ring.png");
        }
        finally { group.Thinking.Reset(); window.Close(); }
        Console.WriteLine("PASS: pill avatars carry a context ring (82% drawn, unreported NaN track only)");
    }

    private static void CheckAttachmentGallery(string? screenshots)
    {
        var folder = Directory.CreateTempSubdirectory("hh-uiphase1-gallery-").FullName;
        try
        {
            var files = new AttachmentFiles(folder);
            var colors = new[] { Colors.Coral, Colors.Goldenrod, Colors.MediumSeaGreen, Colors.SteelBlue, Colors.MediumPurple, Colors.IndianRed, Colors.Teal };
            var images = colors.Select((color, index) =>
            {
                var path = Path.Combine(folder, $"合成图片{index + 1}.png");
                var pixels = Enumerable.Range(0, 16 * 16).SelectMany(_ => new[] { color.B, color.G, color.R, (byte)255 }).ToArray();
                using (var stream = File.Create(path))
                    new PngBitmapEncoder { Frames = { BitmapFrame.Create(BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 64)) } }.Save(stream);
                var item = new MessageAttachmentViewModel("image", $"合成图片{index + 1}.png", "image/png", pixels.Length, 16, 16, path, files);
                _ = item.Thumbnail;
                return item;
            }).ToArray();
            WaitFor(() => images.All(item => item.HasThumbnail));
            var docs = new[]
            {
                new MessageAttachmentViewModel("file", "合成说明.md", "text/markdown", 1200, null, null, Path.Combine(folder, "合成说明.md"), files),
                new MessageAttachmentViewModel("file", "合成数据.csv", "text/csv", 64_000, null, null, Path.Combine(folder, "合成数据.csv"), files)
            };
            var gallery = new AttachmentGallery { Attachments = [.. images, .. docs] };
            var host = new Border { Padding = new Thickness(12), Child = gallery };
            host.SetResourceReference(Border.BackgroundProperty, "Brush.BackdropSolid");
            var window = Show(host, 520, 320, "HarnessHub synthetic attachment gallery");
            try
            {
                Pause(300);
                var tiles = (ItemsControl)gallery.FindName("ImageTiles");
                var pager = (FrameworkElement)gallery.FindName("Pager");
                var page = (TextBlock)gallery.FindName("PageText");
                var next = (Button)gallery.FindName("NextButton");
                var prev = (Button)gallery.FindName("PrevButton");
                var fileRows = (ItemsControl)gallery.FindName("FileRows");
                Assert(tiles.Items.Count == AttachmentGallery.BatchSize && pager.IsVisible && page.Text == "1/2" && !prev.IsEnabled && next.IsEnabled,
                    $"7 images did not start as 5 tiles with pager 1/2 ({tiles.Items.Count}, {page.Text})");
                Assert(fileRows.Items.Count == 2 && ((FrameworkElement)gallery.FindName("FileArea")).IsVisible, "files are not listed under the tiles");
                Assert(AutomationProperties.GetName(pager).Contains("共 2 批", StringComparison.Ordinal), "pager has no accessible name");
                Save(host, screenshots, "attachment-gallery-page1.png");
                ((IInvokeProvider)new ButtonAutomationPeer(next).GetPattern(PatternInterface.Invoke)!).Invoke();
                Pause(150);
                Assert(tiles.Items.Count == 2 && page.Text == "2/2" && prev.IsEnabled && !next.IsEnabled, $"Next did not show the last 2 tiles ({tiles.Items.Count}, {page.Text})");
                Save(host, screenshots, "attachment-gallery-page2.png");
                gallery.Attachments = [.. images.Take(3)];
                Pause(100);
                Assert(tiles.Items.Count == 3 && !pager.IsVisible && !((FrameworkElement)gallery.FindName("FileArea")).IsVisible, "a new list kept the old page or pager");
            }
            finally { window.Close(); }
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        Console.WriteLine("PASS: attachment gallery shows 5 tiles + pager 1/2, Next → 2 tiles 2/2, files list, resets on a new list");
    }

    private static void CheckDangerApproval(string? screenshots)
    {
        var view = new InteractionView
        {
            InteractionId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), MessageId = Guid.NewGuid(), RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.ToolApproval, Title = "固定合成审批：清理构建目录", Options = [], AllowText = false, Body = "清理旧的构建输出后推送。",
            Action = new InteractionAction { Tool = "command", Summary = "rm -rf ./build && git push --force origin main", Scope = "固定测试目录", Fingerprint = "fixed-danger" },
            State = InteractionStates.Pending, Version = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        };
        var card = new InteractionCardViewModel(view.InteractionId, view.MessageId, null, view.Title, view.CreatedAt, (_, _) => Task.CompletedTask);
        card.Apply(view);
        Assert(card.IsDangerous && card.DangerText!.Contains("删除文件（rm）", StringComparison.Ordinal) && card.DangerText.Contains("强制推送", StringComparison.Ordinal),
            "dangerous command card did not explain its danger");
        var safe = new InteractionCardViewModel(view.InteractionId, view.MessageId, null, view.Title, view.CreatedAt, (_, _) => Task.CompletedTask);
        safe.Apply(view with { Action = view.Action with { Summary = "git status" } });
        Assert(!safe.IsDangerous && safe.DangerText is null, "a safe command was marked dangerous");
        var group = new GroupViewModel("固定危险审批", "固定合成检查", Palette, [], new Channel());
        group.Append(card);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var content = new ContentControl
        {
            Content = card, ContentTemplate = (DataTemplate)chat.FindResource(new DataTemplateKey(typeof(InteractionCardViewModel))), Margin = new Thickness(12),
            VerticalContentAlignment = VerticalAlignment.Top
        };
        content.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        var window = Show(content, 740, 700, "HarnessHub synthetic dangerous approval");
        try
        {
            Pause(200);
            var banner = Descendants<Border>(content).Single(border => border.Name == "DangerBanner");
            var command = Descendants<TextBlock>(content).Single(block => block.Name == "ApprovalCommand");
            var bold = command.Inlines.OfType<Run>().Where(run => run.FontWeight == FontWeights.Bold).Select(run => run.Text).ToArray();
            Assert(banner.IsVisible && Descendants<TextBlock>(banner).Any(text => text.Text == card.DangerText), "danger banner is not visible with its reason");
            Assert(new TextRange(command.ContentStart, command.ContentEnd).Text == view.Action.Summary && bold.Any(text => text.StartsWith("rm", StringComparison.Ordinal))
                && bold.Any(text => text.StartsWith("git push", StringComparison.Ordinal)), "dangerous fragments are not highlighted inline: " + string.Join(" | ", bold));
            var bubble = Descendants<Border>(content).Single(border => border.Name == "InteractionBubble");
            bubble.VerticalAlignment = VerticalAlignment.Top;
            bubble.Margin = new Thickness(0);
            content.UpdateLayout();
            Save(bubble, screenshots, "approval-danger.png");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: approval card shows a danger banner and inline bold/underlined fragments for rm -rf / git push --force; safe commands stay plain");
    }

    private static void CheckWheel(ListBox list, ScrollViewer viewer)
    {
        if (SystemParameters.WheelScrollLines is <= 0 or > 12) return;
        // The panel can rebase the estimated extent and the offset together.
        // Track a visible message instead of counting ScrollChanged events.
        var source = Descendants<SelectableMessage>(list).First(m => m.IsVisible
            && m.TranslatePoint(default, viewer).Y > 0 && m.TranslatePoint(default, viewer).Y < viewer.ViewportHeight / 2);
        void Wheel(int delta)
        {
            var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            source.RaiseEvent(preview);
            if (!preview.Handled)
                source.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent });
        }
        var reduced = Motion.IsReduced;
        var moves = 0;
        var y = source.TranslatePoint(default, viewer).Y;
        void Moved(object? sender, EventArgs args)
        {
            if (!viewer.IsAncestorOf(source)) return;
            var next = source.TranslatePoint(default, viewer).Y;
            if (Math.Abs(next - y) > .5) moves++;
            y = next;
        }
        CompositionTarget.Rendering += Moved;
        try
        {
            var originalCache = VirtualizingPanel.GetCacheLength(list);
            Motion.SetUserReduced(true);
            Wheel(120);
            Pause(200);
            var native = viewer.ScrollableHeight - viewer.VerticalOffset;
            Assert(native > 0 && moves == 1, $"Reduced-motion wheel moved {native:F1} DIP in {moves} steps");
            ChatScroll.ScrollToEnd(list, readerInitiated: true);
            Pause(200);
            if (reduced) return;
            Motion.SetUserReduced(false);
            moves = 0;
            Wheel(120);
            Assert(VirtualizingPanel.GetCacheLength(list).Equals(originalCache), "First wheel step discarded the measured neighbours");
            Wheel(120);
            Assert(VirtualizingPanel.GetCacheLength(list).Equals(new VirtualizationCacheLength(0)),
                "Repeated wheel input still schedules off-screen rows");
            Pause(250);
            Assert(VirtualizingPanel.GetCacheLength(list).Equals(originalCache), "The cache was not restored after settling");
            var moved = viewer.ScrollableHeight - viewer.VerticalOffset;
            Assert(moves > 1 && Math.Abs(moved - 2 * native) < 2 && !ChatScroll.FollowsEnd(list),
                $"Wheel distance changed: native={native:F1}, two notches={moved:F1}, steps={moves}");
            Wheel(120);
            Wheel(-120);
            Pause(200);
            Assert(Math.Abs(viewer.ScrollableHeight - viewer.VerticalOffset - native) < 2,
                "An opposing notch failed to cancel the pending movement");
            Wheel(120);
            Wheel(120);
            ChatScroll.ScrollToEnd(list, readerInitiated: true);
            Assert(VirtualizingPanel.GetCacheLength(list).Equals(originalCache), "Explicit navigation left the cache disabled");
            Pause(200);
            Assert(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset < 1,
                "Wheel motion outlived explicit end navigation");
            Console.WriteLine("PASS: message wheel glides, preserves distance, reverses, cancels and respects reduced motion");
        }
        finally
        {
            CompositionTarget.Rendering -= Moved;
            Motion.SetUserReduced(reduced);
        }
    }

    internal static void CheckNavigator(string? screenshots)
    {
        var friend = WorkPanelChecks.Friend("合成好友", Colors.CadetBlue, Colors.SteelBlue);
        var group = new GroupViewModel("合成导航群", "", Palette, [friend], new Channel()) { ProjectId = Guid.NewGuid() };
        var root = new MessageItemViewModel(friend, "固定根消息：请看这里的回复。", DateTimeOffset.Now.AddMinutes(-60)) { MessageId = Guid.NewGuid() };
        group.Append(root);
        var mine = 0;
        for (var index = 0; index < 30; index++)
        {
            var isMine = index % 3 == 0;
            if (isMine) mine++;
            group.Append(new MessageItemViewModel(isMine ? null : friend, $"固定合成消息 {index + 1}：" + string.Concat(Enumerable.Repeat("用来撑开列表高度的文字。", 4)),
                DateTimeOffset.Now.AddMinutes(-59 + index)) { MessageId = Guid.NewGuid() });
        }
        var host = new NavigatorHost(group);
        var chat = new ChatView { DataContext = host };
        var window = Show(chat, 760, 600, "HarnessHub synthetic chat navigator");
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var scroll = Descendants<ScrollViewer>(list).First();
            scroll.ScrollToEnd();
            Pause(400);
            var navigator = (ChatNavigator)chat.FindName("Navigator");
            CheckWheel(list, scroll);
            var markers = (Canvas)navigator.FindName("Markers");
            Assert(navigator.IsVisible && markers.Children.Count == mine
                && markers.Children.OfType<FrameworkElement>().All(marker => AutomationProperties.GetName(marker).StartsWith("跳到我的消息：", StringComparison.Ordinal)),
                $"navigator did not put one named anchor per own message ({markers.Children.Count} of {mine})");
            var tops = markers.Children.OfType<FrameworkElement>().Select(Canvas.GetTop).ToArray();
            Assert(tops.Zip(tops.Skip(1)).All(pair => pair.Second > pair.First), "anchors are not ordered top to bottom");
            window.Width = 500;
            WaitFor(() => !navigator.IsVisible);
            Assert(!navigator.IsVisible, "navigator stayed visible in a narrow chat");
            var oldMarker = markers.Children[0];
            group.InvalidateMessageMarkers();
            Pause(100);
            Assert(ReferenceEquals(markers.Children[0], oldMarker), "hidden navigator rebuilt its markers");
            window.Width = 760;
            WaitFor(() => navigator.IsVisible && markers.Children.Count == mine && !ReferenceEquals(markers.Children[0], oldMarker));
            Assert(navigator.IsVisible && markers.Children.Count == mine && !ReferenceEquals(markers.Children[0], oldMarker),
                "navigator did not apply pending changes when the chat widened");
            var rootId = root.MessageId!.Value;
            var laterRoot = list.Items.OfType<MessageItemViewModel>().ElementAt(15).MessageId!.Value;
            void AssertNoFloatingReply()
            {
                Assert(navigator.IsVisible && navigator.FindName("Cues") is null && !Descendants<Avatar>(navigator).Any(),
                    "a floating reply avatar was added to the navigator");
            }
            scroll.ScrollToHome();
            Pause(250);
            group.NoteFriendReply(rootId, friend);
            group.NoteFriendReply(laterRoot, friend);
            Pause(400);
            AssertNoFloatingReply();
            scroll.ScrollToEnd();
            Pause(400);
            AssertNoFloatingReply();
            Assert(group.ReplyCues.Count == 2 && host.NavigationCalls == 0 && markers.Children.Count == mine,
                "a reply changed the existing message anchors or navigated automatically");
            Save(chat, screenshots, "chat-navigator.png");

            // 2026-11-10: an anchor glides to its message instead of jumping (several frames in between, ending with the top near 24 px).
            var target = list.Items.OfType<MessageItemViewModel>().First(message => message.IsMine);
            var start = scroll.VerticalOffset;
            navigator.JumpTo(target);
            Pause(60);
            var midway = scroll.VerticalOffset;
            Pause(1200);
            var container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(target);
            var top = container.TransformToAncestor(scroll).Transform(new Point()).Y;
            Assert(Math.Abs(midway - start) > 1 && Math.Abs(top - 24) < 3,
                $"anchor jump did not glide to the message (start {start:0}, after 60 ms {midway:0}, final top {top:0.#})");

            group.SetUserCallName("Synthetic Ming");
            var involved = new List<MessageMarkerView>
            {
                new(Guid.NewGuid(), rootId, friend.AgentId, DateTimeOffset.Now, MentionsSelf: true, RepliesToSelf: false),
                new(Guid.NewGuid(), rootId, friend.AgentId, DateTimeOffset.Now.AddSeconds(1), MentionsSelf: false, RepliesToSelf: true)
            };
            var queried = new List<Guid[]>();
            var failuresBeforeSuccess = 1;
            // Controlled diagnostic only: HARNESSHUB_NAVIGATOR_TIMING=1 logs when the read starts/retries
            // and what the fixed 550ms wait actually contains. It does not wait longer or alter the gate.
            var markerClock = Stopwatch.StartNew();
            var logMarkers = Environment.GetEnvironmentVariable("HARNESSHUB_NAVIGATOR_TIMING") == "1";
            void Nav(string message)
            {
                if (logMarkers) Console.WriteLine($"NAV +{markerClock.Elapsed.TotalMilliseconds:0.0}ms {message}");
            }
            group.ReadMessageMarkers = (roots, _) =>
            {
                var attempt = queried.Count + 1;
                queried.Add(roots.ToArray());
                Nav($"read#{attempt} start roots={roots.Count}");
                if (failuresBeforeSuccess > 0)
                {
                    failuresBeforeSuccess--;
                    Nav($"read#{attempt} failed");
                    return Task.FromException<IReadOnlyList<MessageMarkerView>>(new InvalidOperationException("Synthetic marker query failure"));
                }
                Nav($"read#{attempt} ok");
                return Task.FromResult<IReadOnlyList<MessageMarkerView>>(roots.Contains(rootId) ? involved.ToArray() : []);
            };
            Nav("invalidate");
            group.InvalidateMessageMarkers();
            WaitFor(() => queried.Count >= 2 && markers.Children.OfType<Button>().Any(marker =>
                AutomationProperties.GetName(marker).StartsWith("跳到涉及我的消息：", StringComparison.Ordinal)));
            Nav($"after retry markers={markers.Children.Count} queries={queried.Count}");
            var foldedMarker = markers.Children.OfType<Button>().Single(marker =>
                AutomationProperties.GetName(marker).StartsWith("跳到涉及我的消息：", StringComparison.Ordinal));
            var ownMarker = markers.Children.OfType<Button>().First(marker =>
                AutomationProperties.GetName(marker).StartsWith("跳到我的消息：", StringComparison.Ordinal));
            Assert(queried.Count == 2 && queried[0].ToHashSet().SetEquals(queried[1])
                && !root.IsThreadExpanded && Canvas.GetLeft(foldedMarker) > Canvas.GetLeft(ownMarker)
                && AutomationProperties.GetName(foldedMarker).Contains("2 条"),
                "initial folded reply marks did not recover after a transient read failure");
            ((IInvokeProvider)new ButtonAutomationPeer(foldedMarker).GetPattern(PatternInterface.Invoke)!).Invoke();
            Pause(150);
            Assert(foldedMarker.ContextMenu is { IsOpen: true } menu && menu.Items.OfType<MenuItem>().Count() == 2,
                "combined navigation mark lost one of its two targets");
            foldedMarker.ContextMenu!.IsOpen = false;

            queried.Clear();
            involved.Add(involved[0]);
            involved.Add(new(Guid.NewGuid(), rootId, friend.AgentId, DateTimeOffset.Now.AddSeconds(2), MentionsSelf: true, RepliesToSelf: true));
            group.InvalidateMessageMarkers(rootId);
            WaitFor(() => queried.Count > 0 && markers.Children.OfType<Button>().Any(marker =>
                AutomationProperties.GetName(marker).StartsWith("跳到涉及我的消息：", StringComparison.Ordinal)
                && AutomationProperties.GetName(marker).Contains("3 条")));
            var updated = markers.Children.OfType<Button>().Single(marker =>
                AutomationProperties.GetName(marker).StartsWith("跳到涉及我的消息：", StringComparison.Ordinal));
            Assert(queried.Count == 1 && queried[0].SequenceEqual([rootId])
                && AutomationProperties.GetName(updated).Contains("3 条"),
                "a live folded reply did not update its corresponding mark or introduced a duplicate");

            // 折叠话题里的回复仍可通过普通提及标记定位。
            var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
            var reply = new MessageItemViewModel(friend, "固定合成回复：需要展开话题才能看到。", DateTimeOffset.Now.AddMinutes(-58))
            { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = rootId };
            thread.Append(reply);
            root.ReplyCount = 1;
            root.InlineThread = thread;
            root.IsThreadFolded = true;
            group.Thread = thread;
            Guid? requested = null;
            host.Navigate = (id, _) =>
            {
                requested = id;
                return Task.FromResult(new MessageNavigationTarget(group, reply, thread));
            };
            group.NoteFriendReply(rootId, friend, reply.MessageId);
            involved.Clear();
            involved.Add(new(reply.MessageId!.Value, rootId, friend.AgentId, reply.CreatedAt, MentionsSelf: true, RepliesToSelf: false));
            group.InvalidateMessageMarkers(rootId);
            Button? MentionMarker() => markers.Children.OfType<Button>().SingleOrDefault(marker =>
                AutomationProperties.GetName(marker).StartsWith("跳到涉及我的消息：", StringComparison.Ordinal));
            WaitFor(() => MentionMarker() is { } mark && !AutomationProperties.GetName(mark).Contains("3 条"));
            AssertNoFloatingReply();
            Assert(root.IsThreadFolded && root.ReplyCount == 1 && MentionMarker() is { IsVisible: true },
                "a hidden reply reminder changed the folded thread or removed its mention marker");
            ((IInvokeProvider)new ButtonAutomationPeer(MentionMarker()!).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => requested == reply.MessageId && !root.IsThreadFolded);
            Assert(requested == reply.MessageId && !root.IsThreadFolded && root.ReplyCount == 1,
                "the mention marker did not locate the folded reply or changed its count");
            AssertNoFloatingReply();
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: chat navigator anchors own messages in order, glides to an anchor and locates folded mentions without floating reply avatars");
    }

    private static void CheckMergedOverview(string? screenshots)
    {
        var a = WorkPanelChecks.Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
        var b = WorkPanelChecks.Friend("合成乙", Colors.Coral, Colors.Goldenrod);
        var group = new GroupViewModel("合成合并群", "", Palette, [a, b], new Channel()) { ProjectId = Guid.NewGuid() };
        group.ApplyDetails(group.Name, OverviewRingChecks.FixedFolder("合成仓库"), null, 1);
        group.SetOverviewScopes([OverviewScope.WholeGroup]);
        group.Overview = ProjectOverviewViewModel.FromSessions("全部好友", [a, b]);
        // 2026-11-10 round 2: grouping follows each file's own worktree (receiver-work-file-worktrees.md) plus the friend's computer.
        var worktree = new HarnessHub.Contracts.Receivers.ReceiverWorktreeView { Path = OverviewRingChecks.FixedFolder("合成仓库-ui-phase1"), Branch = "ui-phase1", Head = "abc1234" };
        group.Work.HostOf = _ => "合成电脑";
        group.Work.Apply(WorkPanelChecks.List(
            WorkPanelChecks.View(a, "s1", 1, true, [WorkPanelChecks.File("client/合成/甲视图.xaml", "modified", 12, 3, 5) with { Worktree = worktree },
                WorkPanelChecks.File("client/合成/甲模型.cs", "added", 40, 0, 20) with { Worktree = worktree }], [], []),
            WorkPanelChecks.View(b, "s2", 1, true, [WorkPanelChecks.File("docs/合成说明.md", "modified", 2, 1, 10)], [], [])), WorkPanelChecks.Owners(a, b));
        var rows = group.Work.FileRows;
        var headers = rows.OfType<WorkFileGroupHeader>().ToArray();
        Assert(headers.Length == 2 && rows[0] is WorkFileGroupHeader { HasWorktree: true, Title: "合成仓库-ui-phase1", BranchText: "ui-phase1", OwnerNames: "合成甲" }
            && rows[1] is WorkFileViewModel && rows[2] is WorkFileViewModel && rows[3] is WorkFileGroupHeader { HasWorktree: false, Title: "未提供 worktree", OwnerNames: "合成乙" }
            && rows[4] is WorkFileViewModel { Path: "docs/合成说明.md" }, "files were not grouped under their own worktree / 未提供 worktree");
        var fixture = new OverviewRingChecks.ShellFixture(group);
        var panel = new OverviewPanel { DataContext = fixture };
        var backdrop = new Border { Child = panel };
        backdrop.SetResourceReference(Border.BackgroundProperty, "Brush.BackdropSolid");
        var window = Show(backdrop, 380, 760, "HarnessHub synthetic merged overview");
        try
        {
            Pause(300);
            var view = (SessionWorkView)panel.FindName("WorkView");
            var list = (ListBox)view.FindName("FilesList");
            var shownHeaders = Descendants<ListBoxItem>(list).Where(item => item.DataContext is WorkFileGroupHeader).ToArray();
            Assert(shownHeaders.Length == 2 && shownHeaders.All(item => !item.Focusable)
                && AutomationProperties.GetName(shownHeaders[0]).StartsWith("worktree 合成仓库-ui-phase1，分支 ui-phase1", StringComparison.Ordinal),
                "worktree headers are not rendered, are focusable or unnamed");
            var folder = (FrameworkElement)panel.FindName("FolderBindingCard");
            Assert(Bounds(folder, panel).Bottom <= Bounds(view, panel).Top + .5 && panel.FindName("SessionUsageCard") is null && panel.FindName("ResourcesTab") is null,
                "merged page is not folder card first, or the retired usage card / tab is back");
            Save(backdrop, screenshots, "overview-merged.png");
        }
        finally { window.Close(); }

        // 收起: the docked panel's button hands the width back to the chat (MainWindowViewModel.IsRightPanelPreferred).
        // The panel has no collapse button any more (2026-11-10 round 2); the chat header toggle owns it.
        var shell = Shell("collapse");
        var docked = new OverviewPanel { DataContext = shell };
        var shellWindow = Show(docked, 360, 500, "HarnessHub synthetic overview header");
        try
        {
            Assert(docked.FindName("CollapseButton") is null && docked.FindName("PanelTitle") is null, "the removed 全景 header is back");
        }
        finally { shellWindow.Close(); }
        Console.WriteLine("PASS: merged overview groups changed files by worktree (header + friends) with the folder card on top; no panel header (one toggle in the chat header)");
    }

    internal sealed class NavigatorHost(GroupViewModel group) : ObservableObject, IChatHost
    {
        private GroupViewModel selected = group;
        public GroupViewModel SelectedGroup { get => selected; set => SetProperty(ref selected, value); }
        public SettingsViewModel Settings { get; } = new();
        public bool HasGroup => true;
        public bool ShowFirstRun => false;
        public bool IsLoading => false;
        public bool ShowsDirectSetup => false;
        public string? ServiceErrorText => null;
        public int NavigationCalls { get; private set; }
        public Func<Guid, CancellationToken, Task<MessageNavigationTarget>>? Navigate { get; set; }

        public Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken)
        {
            NavigationCalls++;
            return Navigate?.Invoke(messageId, cancellationToken)
                ?? Task.FromResult(new MessageNavigationTarget(selected, selected.ChatItems.OfType<MessageItemViewModel>().First(), null));
        }
    }

    private static Window Show(FrameworkElement content, double width, double height, string title)
    {
        var window = new Window { Content = content, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false, Title = title };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        Drain();
        return window;
    }

    private static Rect Bounds(FrameworkElement element, Visual root) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
    private static void Pause(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until) { Drain(); Thread.Sleep(15); }
    }
    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
        Drain();
    }
    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
    internal static void Save(FrameworkElement view, string? directory, string name)
    {
        if (directory is null) return;
        view.UpdateLayout();
        Drain();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var picture = new DrawingVisual();
        using (var drawing = picture.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(view) { Stretch = Stretch.None }, null, new Rect(0, 0, view.ActualWidth, view.ActualHeight));
        bitmap.Render(picture);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(System.IO.Path.Combine(directory, name));
        encoder.Save(stream);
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
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Channel : IMessageChannel
    { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
    private sealed class Info : HarnessHub.Contracts.IApplicationInfoQuery
    { public HarnessHub.Contracts.ApplicationInfo GetApplicationInfo() => new("Code Party", "1.0"); }
}
