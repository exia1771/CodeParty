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
        CheckAttachmentGallery(screenshots);
        CheckDangerApproval(screenshots);
        CheckNavigator(screenshots);
        CheckMergedOverview(screenshots);
        Console.WriteLine("PASS: 一期 UI — dangerous-command hints, context ring NaN/value, rail branch tree, 5-tile gallery pager + files, danger approval banner, chat navigator markers without floating reply cues, merged overview with worktree groups and collapse (synthetic data)");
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

    private static void ClickMarker(Button button)
    {
        Assert(button.IsVisible && button.IsEnabled, "navigation action unavailable");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Pause(120);
    }

    private static void CheckPreviewPosition(ChatNavigator navigator, Button marker)
    {
        Drain();
        navigator.UpdateLayout();
        var preview = (Border)navigator.FindName("Preview");
        var hint = Bounds(preview, navigator);
        var target = Bounds(marker, navigator);
        var gap = Bounds((Grid)navigator.FindName("Rail"), navigator).Left - hint.Right;
        var markerCenter = target.Top + target.Height / 2;
        var centered = Math.Abs(hint.Top + hint.Height / 2 - markerCenter) <= 1;
        var clampedAtEdge = (hint.Top <= 1 || hint.Bottom >= navigator.ActualHeight - 1)
            && markerCenter >= hint.Top - 1 && markerCenter <= hint.Bottom + 1;
        Assert(preview.IsVisible && !preview.IsHitTestVisible && hint.Left >= 0
            && hint.Top >= -0.5 && hint.Bottom <= navigator.ActualHeight + 0.5
            && gap is >= 7 and <= 9 && (centered || clampedAtEdge),
            $"preview did not follow the marker on the left: preview={hint}, marker={target}, gap={gap}, visible={preview.IsVisible}, focused={marker.IsKeyboardFocused}");
    }

    private static void CheckHoverPreview(ChatNavigator navigator, Button marker, Action? capture = null)
    {
        // Finish queued resize and paging work before dispatching synthetic pointer events.
        navigator.UpdateLayout();
        Drain();
        marker.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
        CheckPreviewPosition(navigator, marker);
        capture?.Invoke();
        marker.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
        Assert(!((Border)navigator.FindName("Preview")).IsVisible, "preview stayed open after mouse leave");
    }

    private static void CheckNavigatorOverflow(string? screenshots)
    {
        var friend = WorkPanelChecks.Friend("合成好友", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("合成导航", "", Palette, [friend], new Channel());
        group.SetUserCallName("Exia");
        var now = DateTimeOffset.Now.AddMinutes(-50);
        void Append(int i) => group.Append(new MessageItemViewModel(i % 2 == 0 ? null : friend,
            i % 2 == 0 ? $"合成记录 {i}" : $"@Exia 合成进度 {i}", now.AddMinutes(i)) { MessageId = Guid.NewGuid() });
        Append(0);
        var chat = new ChatView { DataContext = new NavigatorHost(group) };
        var window = Show(chat, 900, 710, "Synthetic compact navigator");
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var nav = (ChatNavigator)chat.FindName("Navigator");
            var rail = (Grid)nav.FindName("Rail");
            var marks = (Canvas)nav.FindName("Markers");
            Assert(viewer.ScrollableHeight == 0 && !nav.IsVisible, "one screen of messages must not show navigation");
            for (var i = 1; i < 4; i++) Append(i);
            Pause(150);
            Assert(viewer.ScrollableHeight == 0 && !nav.IsVisible, "a short chat showed navigation");
            Phase1MainWindowFixture.SaveElement(chat, screenshots, "chat-navigator-one-screen.png");
            window.Height = 360;
            WaitFor(() => nav.IsVisible && marks.Children.Count > 0);
            Assert(viewer.ScrollableHeight > 0 && rail.IsVisible,
                $"shrinking the window did not reveal navigation: range={viewer.ScrollableHeight}, viewport={viewer.ViewportHeight}, nav={nav.Visibility}, height={nav.ActualHeight}, marks={marks.Children.Count}, rows={list.Items.Count}");
            window.Height = 710;
            WaitFor(() => !nav.IsVisible);
            Assert(viewer.ScrollableHeight == 0 && !nav.IsVisible, "enlarging the viewport left a redundant rail");
            for (var i = 4; i < 36; i++) Append(i);
            WaitFor(() => nav.IsVisible && marks.Children.Count == 9);
            var earlier = (Button)nav.FindName("Earlier");
            var later = (Button)nav.FindName("Later");
            var rightGap = Bounds(history, chat).Right - Bounds(rail, chat).Right;
            Assert(rail.IsVisible && rail.ActualWidth == 46 && rail.ActualHeight <= 345 && marks.Children.Count == 9
                && Math.Abs(rightGap - 15) <= 1 && marks.Children.OfType<Button>().All(b => b.ActualWidth == 42 && b.ActualHeight == 30),
                $"unexpected navigation dimensions: rail={rail.RenderSize}, right gap={rightGap}, rows={marks.Children.Count}");
            var before = viewer.VerticalOffset;
            ClickMarker(earlier);
            Assert(later.IsEnabled && Math.Abs(viewer.VerticalOffset - before) < 1, "paging the rail moved the chat");
            CheckHoverPreview(nav, (Button)marks.Children[5],
                () => Phase1MainWindowFixture.SaveElement(chat, screenshots, "chat-navigator-hover.png"));
            var first = (Button)marks.Children[0];
            window.Activate();
            Drain();
            Assert(first.Focus() && first.IsKeyboardFocused, "first marker did not acquire keyboard focus");
            // Leaving the previous hover target must not dismiss the keyboard preview.
            ((Button)marks.Children[5]).RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                { RoutedEvent = Mouse.MouseLeaveEvent });
            CheckPreviewPosition(nav, first);
            Phase1MainWindowFixture.SaveElement(chat, screenshots, "chat-navigator-compact.png");
            first.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(first)!, Environment.TickCount, Key.Home)
                { RoutedEvent = UIElement.PreviewKeyDownEvent });
            Drain();
            Assert(!earlier.IsEnabled && ReferenceEquals(Keyboard.FocusedElement, marks.Children[0]),
                "Home did not move keyboard focus to the first marker");
            ClickMarker(later);
            Assert(earlier.IsEnabled && Math.Abs(viewer.VerticalOffset - before) < 1, "paging forward moved the chat");
            var anchorName = AutomationProperties.GetName(marks.Children[0]);
            group.InvalidateMessageMarkers();
            Pause(120);
            Assert(AutomationProperties.GetName(marks.Children[0]) == anchorName, "refresh lost the page being browsed");
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            marks.RaiseEvent(wheel);
            Drain();
            Assert(wheel.Handled && AutomationProperties.GetName(marks.Children[0]) != anchorName
                && Math.Abs(viewer.VerticalOffset - before) < 1, "rail wheel did not page independently");
            group.Items.Clear();
            Append(0);
            WaitFor(() => viewer.ScrollableHeight == 0 && !nav.IsVisible);
            Assert(viewer.ScrollableHeight == 0 && !nav.IsVisible, "contracting history left a stale rail");
        }
        finally { window.Close(); }
    }

    private static void CheckNavigatorTracking(string? screenshots)
    {
        var friend = WorkPanelChecks.Friend("合成好友", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("合成导航", "", Palette, [friend], new Channel())
            { ProjectId = Guid.NewGuid(), FlatMessageTimeline = true };
        var now = DateTimeOffset.Now.AddMinutes(-30);
        MessageItemViewModel Mine(int i) => new(null, $"我的消息 {i}", now.AddMinutes(i)) { MessageId = Guid.NewGuid() };
        for (var i = 0; i < 4; i++)
        {
            group.Append(Mine(2 * i));
            group.Append(new MessageItemViewModel(friend, $"合成进度 {i}", now.AddMinutes(2 * i + 1)) { MessageId = Guid.NewGuid() });
        }
        var mine = Mine(8);
        group.Append(mine);
        group.Append(new MessageItemViewModel(friend, "上一条回复", now.AddMinutes(9))
            { MessageId = Guid.NewGuid(), ParentMessageId = mine.MessageId, ReplyToMessageId = mine.MessageId });
        var host = new NavigatorHost(group);
        var chat = new ChatView { DataContext = host };
        var window = Show(chat, 940, 660, "Synthetic navigator tracking");
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var nav = (ChatNavigator)chat.FindName("Navigator");
            var marks = (Canvas)nav.FindName("Markers");
            bool AtEnd() => viewer.ScrollableHeight > 0 && viewer.ScrollableHeight - viewer.VerticalOffset <= 2;
            Button? Current() => marks.Children.OfType<Button>().SingleOrDefault(b => AutomationProperties.GetItemStatus(b) != "");
            void CheckCurrent(string expected)
            {
                var name = Current() is { } b ? AutomationProperties.GetName(b) : "(none)";
                Assert(AtEnd() && name.Contains(expected, StringComparison.Ordinal),
                    $"expected {expected} at end, selected {name}, remaining={viewer.ScrollableHeight - viewer.VerticalOffset}");
            }
            WaitFor(() => AtEnd() && marks.Children.Count == 6);
            CheckCurrent("上一条回复");
            var latest = new MessageItemViewModel(null,
                "我的消息 10\n1. 请整理本周的项目进度，把已完成的工作、待处理的问题和需要确认的事项分别列出来。\n2. 最后再附一份下周的计划，按优先级排序并写明风险点与预计完成时间。",
                now.AddMinutes(10)) { MessageId = Guid.NewGuid() };
            group.Append(latest);
            var tail = new MessageItemViewModel(friend, "收到，正在处理。", now.AddMinutes(11)) { MessageId = Guid.NewGuid() };
            group.Append(tail);
            WaitFor(() => AtEnd() && marks.Children.Count == 7);
            CheckCurrent("我的消息 10");
            Phase1MainWindowFixture.SaveElement(chat, screenshots, "chat-navigator-latest.png");

            var marquee = (MarqueeText)nav.FindName("PreviewMarquee");
            var body = (TextBlock)nav.FindName("PreviewText");
            var kind = (TextBlock)nav.FindName("PreviewKind");
            var author = (TextBlock)nav.FindName("PreviewAuthor");
            var meta = (TextBlock)nav.FindName("PreviewMeta");
            double ShiftX() => ((TranslateTransform)body.RenderTransform).X;
            double ShiftY() => ((TranslateTransform)body.RenderTransform).Y;
            CheckHoverPreview(nav, (Button)marks.Children[5], () =>
                Assert(!marquee.IsOverflowing && !marquee.IsScrolling && body.Text == "上一条回复"
                    && author.Visibility == Visibility.Visible && author.Text.Contains(friend.Name)
                    && Bounds(marquee, nav).Top >= Bounds(kind, nav).Bottom - 0.5,
                    "short reply scrolled, lost its author, or broke two-row layout"));
            CheckHoverPreview(nav, (Button)marks.Children[6], () =>
            {
                var expectedBody = latest.DisplayBody;
                var label = Bounds(kind, nav);
                var time = Bounds(meta, nav);
                var bodyRect = Bounds(marquee, nav);
                Assert(kind.Text == "我发的" && author.Visibility == Visibility.Collapsed && meta.Text == latest.TimeText
                    && body.Text == expectedBody && body.Text.Contains('\n') && body.TextWrapping == TextWrapping.Wrap
                    && marquee.Orientation == Orientation.Vertical && marquee.ActualHeight <= body.LineHeight * 4 + 0.5
                    && marquee.IsOverflowing
                    && Math.Abs(label.Top - time.Top) <= 1.5 && time.Left >= label.Right - 0.5 && bodyRect.Top >= label.Bottom - 0.5,
                    $"long preview lost its two-row header, line breaks, max height or vertical overflow: height={marquee.ActualHeight}, overflow={marquee.IsOverflowing}, label={label}, time={time}, body={bodyRect}");
                Pause(180);
                Assert(ShiftY() == 0 && ShiftX() == 0, "preview started moving without a reading pause");
                Phase1MainWindowFixture.SaveElement(chat, screenshots, "chat-navigator-rest.png");
                if (Motion.IsReduced) return;
                WaitFor(() => ShiftY() < -18);
                Assert(marquee.IsScrolling && ShiftY() < -18 && ShiftX() == 0
                    && Bounds(kind, nav) == label && Bounds(meta, nav) == time,
                    $"vertical marquee did not move the body independently of its header: shiftY={ShiftY()}, shiftX={ShiftX()}");
                Phase1MainWindowFixture.SaveElement(chat, screenshots, "chat-navigator-moving.png");
            });
            Assert(!marquee.IsScrolling && ShiftY() == 0 && ShiftX() == 0, "leaving a marker did not reset the marquee");
            if (!Motion.IsReduced)
            {
                Motion.SetUserReduced(true);
                try
                {
                    CheckHoverPreview(nav, (Button)marks.Children[6], () =>
                        Assert(!marquee.IsScrolling && ShiftY() == 0 && ShiftX() == 0, "reduced motion did not suppress the marquee"));
                }
                finally { Motion.SetUserReduced(false); }
            }

            ClickMarker((Button)marks.Children[5]);
            CheckCurrent("上一条回复");
            viewer.ScrollToHome();
            WaitFor(() => viewer.VerticalOffset < 1);
            Assert(!AtEnd() && Current() != marks.Children[6], "history kept the latest marker highlighted");
            ChatScroll.ScrollToEnd(list, readerInitiated: true);
            WaitFor(AtEnd);
            CheckCurrent("我的消息 10");

            // A delayed marker response can change the last anchor without moving the viewport.
            var mention = new MessageMarkerView(Guid.NewGuid(), tail.MessageId!.Value, friend.AgentId, now.AddMinutes(12), true, false);
            var second = mention with { MessageId = Guid.NewGuid(), CreatedAt = now.AddMinutes(13) };
            group.ReadMessageMarkers = (roots, _) => Task.FromResult<IReadOnlyList<MessageMarkerView>>(
                roots.Contains(tail.MessageId.Value) ? [mention, second] : []);
            group.InvalidateMessageMarkers();
            WaitFor(() => marks.Children.Count == 8);
            Assert(AtEnd() && marks.Children.Count == 8 && Current() == marks.Children[7] && host.NavigationCalls == 0,
                "late marker data did not refresh the last highlight in place");
            CheckHoverPreview(nav, (Button)marks.Children[7], () =>
                Assert(meta.Text == second.CreatedAt.ToLocalTime().ToString("HH:mm")
                    && author.Visibility == Visibility.Visible && author.Text.Contains(friend.Name)
                    && body.Text.Length > 0 && !marquee.IsScrolling,
                    "newest grouped reply was not selected or its metadata scrolled"));
            Console.WriteLine("PASS: latest marker on append, return and late results, manual selection and fixed-header preview marquee");
        }
        finally { window.Close(); }
    }

    internal static void CheckNavigator(string? screenshots)
    {
        CheckNavigatorTracking(screenshots);
        CheckNavigatorOverflow(screenshots);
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
            var oldMarker = ((Button)markers.Children[0]).Content;
            group.InvalidateMessageMarkers();
            Pause(100);
            Assert(ReferenceEquals(((Button)markers.Children[0]).Content, oldMarker), "hidden navigator rebuilt its markers");
            window.Width = 760;
            WaitFor(() => navigator.IsVisible && markers.Children.Count == mine && !ReferenceEquals(((Button)markers.Children[0]).Content, oldMarker));
            Assert(navigator.IsVisible && markers.Children.Count == mine && !ReferenceEquals(((Button)markers.Children[0]).Content, oldMarker),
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
                new(Guid.NewGuid(), rootId, friend.AgentId, DateTimeOffset.Now.AddSeconds(1), MentionsSelf: true, RepliesToSelf: true),
                new(Guid.NewGuid(), rootId, friend.AgentId, DateTimeOffset.Now.AddSeconds(2), MentionsSelf: false, RepliesToSelf: true)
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
            var related = markers.Children.OfType<Button>().Where(marker =>
                AutomationProperties.GetName(marker).StartsWith("跳到涉及我的消息：", StringComparison.Ordinal)).ToArray();
            Assert(queried.Count == 2 && queried[0].ToHashSet().SetEquals(queried[1]) && !root.IsThreadExpanded,
                "marker query did not recover from a transient error");
            Assert(related.Length == 2 && related.All(b => b.ContextMenu is null)
                && AutomationProperties.GetName(related[0]).Contains("2 条")
                && AutomationProperties.GetName(related[1]).Contains("回复我"), "mixed marker types or popup list");
            Guid? requested = null;
            host.Navigate = (id, _) =>
            {
                requested = id;
                return Task.FromResult(new MessageNavigationTarget(group, root, null));
            };
            void StepGroup(Button marker, Key key, Guid expected)
            {
                marker.Focus();
                var press = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(marker)!, Environment.TickCount, key)
                    { RoutedEvent = UIElement.PreviewKeyDownEvent };
                marker.RaiseEvent(press);
                WaitFor(() => requested == expected);
                Assert(press.Handled && requested == expected, $"{key} did not select the expected grouped reply");
            }
            ClickMarker(related[0]);
            Assert(requested == involved[0].MessageId, "first click did not jump directly to the first item");
            Assert(navigator.FindName("Pager") is null && navigator.FindName("PositionEditor") is null,
                "group selection should not add a floating pager or number input");
            ClickMarker(related[0]);
            Assert(requested == involved[1].MessageId, "repeat click did not use the second reply ID");
            StepGroup(related[0], Key.Left, involved[0].MessageId);

            queried.Clear();
            involved.Insert(1, involved[0]);
            var added = new MessageMarkerView(Guid.NewGuid(), rootId, friend.AgentId, DateTimeOffset.Now, true, false);
            involved.Insert(3, added);
            group.InvalidateMessageMarkers(rootId);
            bool HasThree() => markers.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b).Contains("3 条"));
            WaitFor(HasThree);
            Assert(queried.Count == 1 && queried[0].SequenceEqual([rootId]) && HasThree(),
                "live folded reply did not update its group or introduced a duplicate");
            var rail = (Grid)navigator.FindName("Rail");
            var groupedMarker = markers.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b).Contains("3 条"));
            StepGroup(groupedMarker, Key.Left, added.MessageId);
            Save(chat, screenshots, "chat-navigator-group.png");
            var dark = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml")
            };
            Application.Current.Resources.MergedDictionaries.Add(dark);
            try
            {
                Drain();
                Assert(related[0].Background == navigator.FindResource("Brush.Warning")
                    && related[1].Foreground == navigator.FindResource("Brush.Info"), "marker colors did not follow the theme");
                CheckHoverPreview(navigator, groupedMarker, () => Save(chat, screenshots, "chat-navigator-dark.png"));
            }
            finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }
            window.Width = 1540;
            window.Height = 720;
            Pause(220);
            void CheckBlankAreaFit(string? shot)
            {
                var readingWidth = Bounds(history, chat).Width;
                var columnRight = (readingWidth + chat.ChatColumnWidth) / 2;
                var previewBounds = Bounds((Border)navigator.FindName("Preview"), chat);
                var railRect = Bounds(rail, chat);
                Assert(previewBounds.Left >= columnRight && previewBounds.Right <= railRect.Left - 7,
                    $"wide preview overlapped reading column or rail: area={readingWidth}, column={chat.ChatColumnWidth}, columnRight={columnRight}, preview={previewBounds}, rail={railRect}");
                if (shot is not null) Save(chat, screenshots, shot);
            }
            CheckHoverPreview(navigator, groupedMarker, () => CheckBlankAreaFit("chat-navigator-wide.png"));
            CheckHoverPreview(navigator, (Button)markers.Children[4], () => CheckBlankAreaFit("chat-navigator-long.png"));
            window.Width = 1800;
            Pause(220);
            CheckHoverPreview(navigator, (Button)markers.Children[4], () => CheckBlankAreaFit("chat-navigator-ultrawide.png"));
            window.Width = 760;
            window.Height = 600;
            Pause(220);
            var railBounds = Bounds(rail, navigator);
            Assert(rail.IsVisible && Math.Abs(railBounds.Top + railBounds.Height / 2 - navigator.ActualHeight / 2) <= 1,
                "compact rail still reserved space for a floating pager after resizing");
            CheckHoverPreview(navigator, groupedMarker);
            var mode = (Button)navigator.FindName("ModeButton");
            ClickMarker(mode);
            Assert(!HasThree(), "individual mode kept a grouped marker");
            ClickMarker(mode);
            Assert(HasThree(), "returning to grouped mode did not restore the marker");
            StepGroup(groupedMarker, Key.Right, involved[0].MessageId);

            // Loaded flat replies navigate to their own row without opening the thread or fetching it again.
            var reply = new MessageItemViewModel(friend, "@Synthetic Ming 合成定位回复", DateTimeOffset.Now.AddMinutes(-58))
                { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = rootId };
            group.FlatMessageTimeline = true;
            root.ReplyCount = 1;
            group.Append(reply);
            requested = null;
            involved.Clear();
            involved.Add(new(reply.MessageId!.Value, rootId, friend.AgentId, reply.CreatedAt, true, false));
            group.InvalidateMessageMarkers(rootId);
            Button? ReplyMarker() => markers.Children.OfType<Button>().SingleOrDefault(b =>
                AutomationProperties.GetName(b).Contains("合成定位回复", StringComparison.Ordinal));
            WaitFor(() => ReplyMarker() is not null);
            AssertNoFloatingReply();
            Assert(ReplyMarker() is { IsVisible: true }, "loaded reply lost its mention marker");
            ConversationLocationHighlight.Clear(list);
            ClickMarker(ReplyMarker()!);
            bool Located() => list.ItemContainerGenerator.ContainerFromItem(reply) is FrameworkElement { IsVisible: true } row
                && row.TranslatePoint(default, scroll).Y >= -1 && row.TranslatePoint(default, scroll).Y < scroll.ViewportHeight
                && (AdornerLayer.GetAdornerLayer(list)?.GetAdorners(list) ?? []).Any(a => a.GetType().Name == "LocationAdorner");
            WaitFor(Located);
            Assert(requested is null && Located() && root.ReplyCount == 1, "flat mention failed to locate its row or changed the reply count");
            AssertNoFloatingReply();
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: compact navigation, one-screen hiding, rail paging, grouped clicks and arrow keys without a pager, flat reply highlight and smooth jumps");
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
