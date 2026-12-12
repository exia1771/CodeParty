using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Shell;

internal static class GroupAvatarChecks
{
    public static void Run(string? screenshots)
    {
        var group = new GroupViewModel("群头像检查", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        var members = new[]
        {
            Member("z", 1), Member("A", 2), Member("a", 3), Member("10", 4), Member("2", 5), Member("阿", 6)
        };
        group.Members = members;
        Drain();

        // GA-02: Ordinal name order (digits, uppercase, lowercase, CJK), not culture or input order.
        Assert(group.AvatarCells.Select(cell => cell.Name).SequenceEqual(new[] { "10", "2", "A", "a" }),
            "default group avatar did not take the first four names in Ordinal order: " + string.Join(",", group.AvatarCells.Select(cell => cell.Name)));

        // Same names fall back to the agent id. Colors distinguish the two sources, so a reversed
        // order cannot pass just because both names are equal (2026-11-09 review).
        var same = new[] { Member("同名", 20, Colors.OrangeRed), Member("同名", 10, Colors.RoyalBlue) };
        group.Members = same;
        Drain();
        Assert(group.AvatarCells.Count == 2
            && group.AvatarCells[0].StartColor == Colors.RoyalBlue
            && group.AvatarCells[1].StartColor == Colors.OrangeRed,
            "same-name friends were not ordered by agent id: " + string.Join(",", group.AvatarCells.Select(cell => cell.StartColor)));

        // Temporary clones remain in the branch participant list, never the
        // group's persistent friend summaries, avatar montage or detail popup.
        var temporary = Member("0-临时会话", 21, Colors.OrangeRed);
        group.Members = [same[1], temporary];
        Assert(group.AvatarCells.Count == 2, "fixture must start with two ordinary friends");
        temporary.UpdateCloneState(Guid.NewGuid(), same[1].AgentId, "ready", null);
        Drain();
        Assert(group.Members.Contains(temporary) && group.AvatarMembers.Count == 1
            && group.AvatarCells.Single().StartColor == same[1].StartColor
            && group.RailTipMembers.Single() == same[1] && group.DetailMembers.Single() == same[1]
            && group.MemberSummary == "1 位好友" && group.RailTipSummary == "1 位好友",
            "temporary clone was retained in a persistent group friend surface");
        group.Members = [temporary];
        Assert(group.AvatarMembers.Count == 0 && group.AvatarCells.Count == 0
            && group.RailTipMembers.Count == 0 && group.DetailMembers.Count == 0
            && group.MemberSummary == "还没有好友" && group.RailTipSummary == "还没有好友",
            "a clone-only participant list was counted as ordinary friends");

        // GA-01: one to four cells, each a different arrangement inside one circle.
        group.Members = new[] { Member("A", 1), Member("B", 2), Member("C", 3), Member("D", 4) };
        Drain();
        foreach (var count in new[] { 1, 2, 3, 4 })
        {
            var avatar = new GroupAvatar { Size = 104, Initial = "群", Cells = group.AvatarCells.Take(count).ToArray() };
            var host = new Window { Content = avatar, Width = 160, Height = 160, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic group avatar" };
            host.Show();
            try
            {
                Drain();
                var panel = Descendants(avatar).OfType<AvatarMontagePanel>().SingleOrDefault()
                    ?? throw new InvalidOperationException("group avatar has no montage panel");
                Assert(avatar.Clip is EllipseGeometry, "group avatar is not clipped to a circle");
                Assert(panel.Clip is EllipseGeometry, "montage cells are not clipped to a circle");
                var cells = panel.Children.Cast<UIElement>().ToArray();
                Assert(cells.Length == count, $"montage drew {cells.Length} cells for {count} friends");
                var initials = Descendants(panel).OfType<TextBlock>().Where(text => text.IsVisible).ToArray();
                Assert(initials.Length == count && initials.All(text => text.FontWeight == FontWeights.Normal
                    && text.Foreground == avatar.FindResource("Brush.AvatarText")),
                    "a default montage cell did not use the shared initial style");
                AssertInsideCircle(panel, cells, 104, count);
                if (count == 2)
                {
                    Assert(cells[0].RenderSize.Width <= 53 && cells[0].RenderSize.Height >= 103,
                        "two friends are not laid out left and right");
                }

                if (count == 3)
                {
                    Assert(cells[0].RenderSize.Width >= 103 && cells[0].RenderSize.Height <= 53,
                        "three friends did not put the first on the top half");
                }

                if (count == 4)
                {
                    Assert(cells[3].TranslatePoint(new Point(0, 0), panel).X > 50
                        && cells[3].TranslatePoint(new Point(0, 0), panel).Y > 50,
                        "four friends did not fill the bottom-right cell");
                }
            }
            finally
            {
                host.Close();
            }
        }

        // GA-03: a friend without a picture keeps the cell and shows the initial.
        var noPicture = group.AvatarCells[0];
        Assert(!noPicture.HasImage && noPicture.Initial.Length == 1, "a friend without a picture lost the initial placeholder");

        // GA-04 / GA-05: the custom picture wins; restoring the default returns to the montage.
        var temp = Path.Combine(Path.GetTempPath(), "hh-group-avatar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var source = Path.Combine(temp, "picked.png");
            WritePng(source);
            var store = new AvatarStore(Path.Combine(temp, "client"));
            var imported = store.ImportAsync(source).GetAwaiter().GetResult();
            group.SetAvatar(imported.AvatarRef, store);
            for (var attempt = 0; attempt < 200 && group.AvatarImage is null; attempt++)
            {
                Thread.Sleep(10);
                Drain();
            }

            Assert(group.AvatarImage is not null, "a saved custom group avatar never loaded");

            var avatar = new GroupAvatar { Size = 104, Initial = "群", Cells = group.AvatarCells, ImageSource = group.AvatarImage };
            var host = new Window { Content = avatar, Width = 160, Height = 160, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic custom group avatar" };
            host.Show();
            try
            {
                Drain();
                var photo = Descendants(avatar).OfType<Border>().FirstOrDefault(element => element.Name == "Photo");
                var cellsHost = Descendants(avatar).OfType<ItemsControl>().FirstOrDefault(element => element.Name == "CellsHost");
                Assert(photo is { Visibility: Visibility.Visible }, "the custom group picture is not shown above the montage");
                Assert(cellsHost is { Visibility: Visibility.Collapsed }, "the montage is still drawn under a custom group picture");
                Assert(HasVisiblePixels(avatar), "the custom group picture painted nothing (ImageBrush binding failed)");
                if (screenshots is not null)
                {
                    avatar.Width = 104;
                    avatar.Height = 104;
                    avatar.UpdateLayout();
                    Save(avatar, Path.Combine(screenshots, "group-avatar-custom.png"));
                }
            }
            finally
            {
                host.Close();
            }

            // The dialog previews the same state; 恢复默认 clears only the draft until saved.
            var form = new GroupSettingsViewModel { Avatars = store };
            form.Load(group);
            Assert(form.HasCustomAvatar && form.AvatarPreview is not null && form.AvatarChange is null,
                "the group settings dialog did not start from the saved custom avatar");
            form.RestoreDefaultAvatarCommand.Execute(null);
            Drain();
            Assert(!form.HasCustomAvatar && form.AvatarPreview is null && form.AvatarChange == string.Empty,
                "restoring the default avatar did not clear the draft reference");

            form.Load(group);
            var second = Path.Combine(temp, "picked-2.png");
            WritePng(second, Brushes.Orange);
            form.PickAvatarAsync(second).GetAwaiter().GetResult();
            Drain();
            Assert(form.AvatarChange is { Length: > 0 } chosen && chosen != imported.AvatarRef && form.AvatarPreview is not null,
                "picking a group picture did not become the draft avatar");

            // A new member and a renamed friend refresh the montage without reopening anything.
            group.SetAvatar(null, store);
            group.Members = new[] { Member("b", 7), Member("A", 8) };
            Drain();
            Assert(group.AvatarCells.Select(cell => cell.Name).SequenceEqual(new[] { "A", "b" }), "membership change did not refresh the montage");
            group.Members[0].UpdateProfile("0", "角色", string.Empty, string.Empty, [], 2);
            Drain();
            Assert(group.AvatarCells[0].Name == "0", "renaming a friend did not refresh the montage order");

            // 2026-11-09 review #1: a failed download of the same reference is retried once the network is
            // back, never concurrently, and a loaded picture is not downloaded again.
            var pngBytes = File.ReadAllBytes(source);
            var retryRef = "avatar:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pngBytes))[..32] + ".png";
            var flaky = new FlakyRemote(pngBytes);
            var retryStore = new AvatarStore(Path.Combine(temp, "retry-client"), flaky);
            var retryGroup = new GroupViewModel("重试群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
            retryGroup.SetAvatar(retryRef, retryStore);
            WaitFor(() => flaky.Downloads > 0);
            Thread.Sleep(100);
            Drain();
            Assert(retryGroup.AvatarImage is null && flaky.Downloads == 1, "the first avatar download did not fail as expected");
            retryGroup.SetAvatar(retryRef, retryStore);
            Assert(flaky.Downloads == 1, "a same-reference refresh started a duplicate avatar request while one was failing");
            flaky.Fail = false;
            Thread.Sleep(1150);
            Drain();
            retryGroup.SetAvatar(retryRef, retryStore);
            WaitFor(() => retryGroup.AvatarImage is not null);
            Assert(retryGroup.AvatarImage is not null && flaky.Downloads == 2, "a failed avatar download was never retried after the network returned");
            retryGroup.SetAvatar(retryRef, retryStore);
            Assert(flaky.Downloads == 2, "an already loaded avatar was downloaded again");

            // 2026-11-09 review #2: unopened groups follow the shell's refreshed friend instances. Archiving
            // one of the first four lets the fifth move up, and a rename / new picture reaches the montage.
            var live = new[]
            {
                Member("A", 101, Colors.Red), Member("B", 102, Colors.Orange), Member("C", 103, Colors.Gold),
                Member("D", 104, Colors.Green), Member("E", 105, Colors.Blue)
            };
            var montageGroup = new GroupViewModel("同步群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
            montageGroup.SetAvatarMembers(live);
            Drain();
            Assert(montageGroup.AvatarCells.Select(cell => cell.Name).SequenceEqual(new[] { "A", "B", "C", "D" }),
                "the five-friend montage did not start with the first four names");
            var friends = live.Where(member => member.Name != "B").ToDictionary(member => member.AgentId!.Value);
            montageGroup.SyncAvatarMembers(friends);
            Drain();
            Assert(montageGroup.AvatarCells.Select(cell => cell.Name).SequenceEqual(new[] { "A", "C", "D", "E" }),
                "archiving a friend did not drop them and move the fifth friend up: " + string.Join(",", montageGroup.AvatarCells.Select(cell => cell.Name)));
            live[4].UpdateProfile("0", "角色", string.Empty, string.Empty, [], 2);
            Drain();
            Assert(montageGroup.AvatarCells[0].Name == "0", "a rename in the friends refresh did not reach the unopened group montage");
            live[4].SetAvatar(imported.AvatarRef, store);
            Drain();
            Assert(montageGroup.AvatarCells[0].HasImage, "a new friend picture did not reach the unopened group montage");

            // 2026-11-09 second review: the real sync entry is team-scoped and treats an empty read as a
            // result. Team A's last friend archived clears A's montage; A's empty / non-empty refresh never
            // touches team B's groups, and the open group keeps its live members.
            var teamA = Guid.NewGuid();
            var teamB = Guid.NewGuid();
            var groupA = new GroupViewModel("A 群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel()) { TeamId = teamA };
            var groupB = new GroupViewModel("B 群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel()) { TeamId = teamB };
            var friendA = Member("甲", 201, Colors.SeaGreen);
            var friendB = Member("乙", 202, Colors.SlateBlue);
            groupA.SetAvatarMembers(new[] { friendA });
            groupB.SetAvatarMembers(new[] { friendB });
            Drain();
            Assert(groupA.AvatarCells[0].Name == "甲" && groupB.AvatarCells[0].Name == "乙",
                "the two-team fixture did not start with one friend each");
            GroupAvatarSync.Apply(new[] { groupA, groupB }, teamA, new[] { friendA }, null);
            Drain();
            Assert(groupA.AvatarCells[0].Name == "甲" && groupB.AvatarCells[0].Name == "乙",
                "team A's non-empty refresh changed team B's group avatar");
            GroupAvatarSync.Apply(new[] { groupA, groupB }, teamA, [], null);
            Drain();
            Assert(groupA.AvatarMembers.Count == 0 && groupA.AvatarCells.Count == 0,
                "archiving team A's last friend did not clear the unopened group montage");
            Assert(groupB.AvatarMembers.Count == 1 && groupB.AvatarCells[0].Name == "乙",
                "team A's empty refresh removed team B's group avatar friend");
            GroupAvatarSync.Apply(new[] { groupA, groupB }, teamA, new[] { friendA }, null);
            Drain();
            Assert(groupB.AvatarCells[0].Name == "乙",
                "team A's later non-empty refresh changed team B's group avatar");
            GroupAvatarSync.Apply(new[] { groupB }, teamB, [], groupB);
            Drain();
            Assert(groupB.AvatarMembers.Count == 1 && groupB.AvatarCells[0].Name == "乙",
                "the sync entry replaced the open group's live montage");

            // 2026-11-09 review #3: the draft keeps the version it was opened against. A background save
            // while the dialog is open must surface as a conflict, not silently overwrite the newer group.
            var draftGroup = new GroupViewModel("草稿群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
            draftGroup.ApplyDetails("草稿群", null, null, 1);
            var draft = new GroupSettingsViewModel { Avatars = store };
            draft.Load(draftGroup);
            draft.PickAvatarAsync(second).GetAwaiter().GetResult();
            Drain();
            var chosenRef = draft.AvatarChange;
            Assert(chosenRef is { Length: > 0 }, "the draft did not pick a group picture");
            draftGroup.ApplyDetails("草稿群", null, null, 2, newAvatarRef: imported.AvatarRef);
            var draftCommand = draft.BuildUpdateCommand(draftGroup);
            Assert(draft.ExpectedVersion == 1 && draftGroup.ProjectVersion == 2,
                $"the draft used the live version ({draftCommand.ExpectedVersion}) instead of its baseline");
            Assert(draftCommand.ExpectedVersion == 1 && draftCommand.AvatarRef == chosenRef && draftCommand.Name is null
                && draftCommand.Repository is null,
                "the draft command did not keep its avatar change with the baseline version (or sent an unchanged name)");

            // GA-08: the group settings show the avatar block for a group and hide it for a direct chat.
            var fixture = new SettingsFixture();
            fixture.GroupSettings.Load(group);
            var view = new GroupSettingsDialog { DataContext = fixture };
            var settingsWindow = new Window { Content = view, Width = 600, Height = 850, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic group avatar settings" };
            settingsWindow.Show();
            try
            {
                Drain();
                Assert(view.FindName("PickAvatarButton") is Button
                    && Descendants(view).Any(element => AutomationProperties.GetName(element) == "恢复默认群头像"),
                    "group settings lost the choose / restore avatar actions");
                if (screenshots is not null)
                {
                    Save(view, Path.Combine(screenshots, "group-avatar-settings.png"));
                }

                fixture.GroupSettings.Load(new GroupViewModel("私聊", "私聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel()) { IsDirect = true });
                Drain();
                Assert(view.FindName("PickAvatarButton") is Button { IsVisible: false }, "a private conversation offered a group avatar editor");
            }
            finally
            {
                settingsWindow.Close();
            }
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    private static MemberViewModel Member(string name, int id, Color? start = null) => new(
        name, "角色", start ?? Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, string.Empty, [])
    {
        AgentId = new Guid(id, 0, 0, new byte[8])
    };

    private static void AssertInsideCircle(UIElement panel, IEnumerable<UIElement> cells, double size, int count)
    {
        foreach (var cell in cells)
        {
            var origin = cell.TranslatePoint(new Point(0, 0), panel);
            Assert(origin.X >= -0.5 && origin.Y >= -0.5 && origin.X + cell.RenderSize.Width <= size + 0.5
                && origin.Y + cell.RenderSize.Height <= size + 0.5,
                $"{count} friends overflowed the group avatar square");
        }
    }

    private static void WritePng(string path, Brush? fill = null)
    {
        var bitmap = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(fill ?? Brushes.SeaGreen, null, new Rect(0, 0, 64, 64));
        }

        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>Renders the element and reports whether any pixel is opaque; catches an empty ImageBrush.</summary>
    private static bool HasVisiblePixels(FrameworkElement element)
    {
        element.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        for (var index = 3; index < pixels.Length; index += 4)
        {
            if (pixels[index] != 0) return true;
        }

        return false;
    }

    private static void Save(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void WaitFor(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 300 && !condition(); attempt++)
        {
            Thread.Sleep(10);
            Drain();
        }

        Drain();
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    public sealed class SettingsFixture
    {
        public GroupSettingsViewModel GroupSettings { get; } = new();
        public ICommand CloseGroupSettingsCommand { get; } = new RelayCommand(() => { });
        public ICommand OpenInviteCommand { get; } = new RelayCommand(() => { });
        public ICommand DeleteGroupCommand { get; } = new RelayCommand(() => { });
    }

    private sealed class FlakyRemote(byte[] png) : IRemoteFiles
    {
        public int Downloads { get; private set; }

        public bool Fail { get; set; } = true;

        public Task<byte[]> DownloadAvatarAsync(string avatarRef, CancellationToken cancellationToken)
        {
            Downloads++;
            if (Fail) throw new IOException("offline");
            return Task.FromResult(png);
        }

        public Task<byte[]> DownloadAttachmentAsync(Guid? projectId, string storageRef, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task UploadAvatarAsync(string avatarRef, byte[] bytes, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
