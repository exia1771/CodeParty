using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Settings;

/// <summary>
/// 「全部设置 → 聊天输入 → 消息自动收起行数」检查（`--message-fold-lines-only`）：
/// 1. 边界：正好等于设置行数的消息不折叠，超出一行才折叠；
/// 2. 动态更新：设置改动后主聊天里已经显示的消息按新值重新测量，不需要重开会话；
/// 3. 保存恢复：改动写入 window-preferences.json，重开恢复并同步共享 MessageBodyFold；缺字段与越界值回落到默认 10；
/// 4. 设置页：下拉默认值、双向绑定，以及左栏搜索能搜到该设置。
/// 全部使用合成内容，不读用户数据。
/// </summary>
internal static class MessageFoldLinesChecks
{
    public static void Run(string? screenshots)
    {
        var original = MessageBodyFold.PreviewLines;
        try
        {
            CheckBoundaryAndDynamicUpdate();
            CheckSettingsPage(screenshots);
            CheckHostPersistence();
            Console.WriteLine("PASS: message auto-collapse lines (boundary at exactly N / N+1, live re-measure on setting change, host save+restore with default fallback, settings page default + two-way binding + searchable)");
        }
        finally
        {
            MessageBodyFold.PreviewLines = original;
        }
    }

    private static void CheckBoundaryAndDynamicUpdate()
    {
        var settings = new SettingsViewModel();
        Assert(settings.MessageFoldLines == 10 && MessageBodyFold.PreviewLines == 10,
            $"default must be 10 lines, got setting={settings.MessageFoldLines}, shared={MessageBodyFold.PreviewLines}");

        var author = new MemberViewModel("固定测试好友", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("自动收起行数检查", "合成内容", [Colors.Teal], [author], new Channel());
        string Lines(int count) => string.Join("\n", Enumerable.Range(1, count).Select(i => $"第 {i:00} 行　检查通过"));
        var ten = new MessageItemViewModel(author, Lines(10), DateTimeOffset.Now);
        var eleven = new MessageItemViewModel(author, Lines(11), DateTimeOffset.Now.AddSeconds(1));
        var thirty = new MessageItemViewModel(author, Lines(30), DateTimeOffset.Now.AddSeconds(2));
        group.Append(ten);
        group.Append(eleven);
        group.Append(thirty);

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = view,
            Width = 960,
            Height = 920,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "合成会话（自动收起行数）"
        };
        window.Show();
        try
        {
            WaitFor(() => Descendants<SelectableMessage>(view).Count(item => item.Name == "BodyText") == 3,
                "three message bodies realized");

            (SelectableMessage Body, StackPanel Viewport, ToggleButton Toggle) Row(MessageItemViewModel message)
            {
                var body = Descendants<SelectableMessage>(view)
                    .Single(item => item.Name == "BodyText" && ReferenceEquals(item.DataContext, message));
                var viewport = (StackPanel)body.Parent;
                var toggle = Descendants<ToggleButton>((StackPanel)viewport.Parent)
                    .Single(item => item.Name == "BodyToggle" && ReferenceEquals(item.DataContext, message));
                return (body, viewport, toggle);
            }

            void ExpectFold(MessageItemViewModel message, bool folded, string stage)
            {
                var deadline = Environment.TickCount64 + 10000;
                string? last = null;
                while (Environment.TickCount64 < deadline)
                {
                    Drain();
                    window.UpdateLayout();
                    Drain();
                    var (body, viewport, toggle) = Row(message);
                    if (!RichText.GetIsPreparing(body) && body.IsVisible && body.ActualWidth > 0)
                    {
                        var visible = LayoutInformation.GetLayoutClip(viewport)?.Bounds.Height ?? viewport.ActualHeight;
                        var isFolded = toggle.IsVisible && double.IsFinite(viewport.MaxHeight) && visible < body.ActualHeight - 1;
                        last = $"toggle={toggle.IsVisible}, maxHeight={viewport.MaxHeight:F1}, visible={visible:F1}, full={body.ActualHeight:F1}";
                        if (isFolded == folded) return;
                    }
                    Thread.Sleep(20);
                }
                throw new InvalidOperationException($"{stage}: expected folded={folded} ({last})");
            }

            // 边界：正好 10 行不折叠，11 行才折叠。
            ExpectFold(ten, folded: false, "default 10 / exactly 10 lines");
            ExpectFold(eleven, folded: true, "default 10 / 11 lines");
            ExpectFold(thirty, folded: true, "default 10 / 30 lines");

            // 动态更新：改成 20 行后，已显示的 11 行消息不再折叠，30 行消息仍折叠但上限变高。
            var tenHeight = Row(ten).Body.ActualHeight;
            var cappedAtTen = Row(thirty).Viewport.MaxHeight;
            settings.MessageFoldLines = 20;
            Assert(MessageBodyFold.PreviewLines == 20, "setting change did not reach the shared fold behavior");
            ExpectFold(ten, folded: false, "after 20 / exactly 10 lines");
            ExpectFold(eleven, folded: false, "after 20 / 11 lines");
            ExpectFold(thirty, folded: true, "after 20 / 30 lines");
            Assert(Row(thirty).Viewport.MaxHeight > cappedAtTen + 1,
                $"raising the limit did not raise the live cap ({cappedAtTen:F1} -> {Row(thirty).Viewport.MaxHeight:F1})");

            // 动态更新：改成 5 行后，连 10 行消息也会折叠。
            settings.MessageFoldLines = 5;
            ExpectFold(ten, folded: true, "after 5 / 10 lines");
            ExpectFold(eleven, folded: true, "after 5 / 11 lines");
            ExpectFold(thirty, folded: true, "after 5 / 30 lines");
            Assert(Row(ten).Viewport.MaxHeight < tenHeight - 1,
                $"lowering the limit did not clamp an already visible message ({Row(ten).Viewport.MaxHeight:F1} vs {tenHeight:F1})");

            // 改回默认 10 行：恢复成原来的折叠状态。
            settings.MessageFoldLines = 10;
            ExpectFold(ten, folded: false, "back to 10 / exactly 10 lines");
            ExpectFold(eleven, folded: true, "back to 10 / 11 lines");
            ExpectFold(thirty, folded: true, "back to 10 / 30 lines");

            // 越界值不生效，保留当前值。
            settings.MessageFoldLines = 0;
            settings.MessageFoldLines = 5000;
            Assert(settings.MessageFoldLines == 10 && MessageBodyFold.PreviewLines == 10,
                "out-of-range values must be ignored");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckSettingsPage(string? screenshots)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "hh-fold-lines-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        AllSettingsWindow? window = null;
        try
        {
            var connection = new ServerConnection(new ServerConnectionStore(tempDir), Dispatcher.CurrentDispatcher);
            var model = new MainWindowViewModel(connection, new AvatarStore(tempDir, connection), new AttachmentFiles(tempDir, connection));
            model.Settings.IsReducedMotion = true;
            model.AllSettings.IsInput = true;

            window = new AllSettingsWindow(model, _ => { })
            {
                Width = 920,
                Height = 700,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Show();
            Drain();

            var box = (ComboBox)window.FindName("MessageFoldLines");
            Assert(box.IsVisible && box.ItemsSource is IEnumerable<int> choices && choices.Contains(10) && choices.Contains(50),
                "the chat input page has no usable message auto-collapse selector");
            Assert((int)box.SelectedItem == 10 && model.Settings.MessageFoldLines == 10,
                "the selector does not start at the default 10 lines");

            box.SelectedItem = 20;
            Drain();
            Assert(model.Settings.MessageFoldLines == 20 && MessageBodyFold.PreviewLines == 20,
                "selecting a value was not bound two-way to the setting and the shared fold behavior");
            box.SelectedItem = 10;
            Drain();

            // 可搜索：左栏搜索「自动收起」或英文关键字都能命中「聊天输入」。
            var search = (TextBox)window.FindName("SettingsSearchBox");
            var input = (RadioButton)window.FindName("InputCategory");
            foreach (var query in new[] { "自动收起", "折叠", "auto collapse" })
            {
                search.SetCurrentValue(TextBox.TextProperty, query);
                Drain();
                Assert(input.IsVisible, $"searching '{query}' did not surface the chat input page");
            }
            search.SetCurrentValue(TextBox.TextProperty, string.Empty);
            Drain();
            Assert(input.IsVisible, "clearing the search hid the chat input page");
        }
        finally
        {
            window?.Close();
            Drain();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckHostPersistence()
    {
        var hostDll = FindBuiltHostAssembly();
        Assert(hostDll is not null, "could not locate built HarnessHub.Host.dll for persistence verification");
        var hostAssembly = Assembly.LoadFrom(hostDll!);
        var appType = hostAssembly.GetType("HarnessHub.Host.App", throwOnError: true)!;
        var followMethod = appType.GetMethod("FollowClosePreference", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        var tempDir = Path.Combine(Path.GetTempPath(), "hh-fold-lines-prefs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var prefsPath = Path.Combine(tempDir, "window-preferences.json");

            // 1. 没有保存过任何偏好：保持默认 10。
            var fresh = new SettingsViewModel();
            followMethod.Invoke(null, [fresh, tempDir]);
            Assert(fresh.MessageFoldLines == 10 && MessageBodyFold.PreviewLines == 10,
                "a fresh profile must keep the default 10 lines");

            // 2. 改动后写入磁盘。
            fresh.MessageFoldLines = 30;
            var json = File.ReadAllText(prefsPath);
            Assert(json.Contains("\"message_fold_lines\":30", StringComparison.Ordinal),
                $"the chosen line count was not persisted, got: {json}");

            // 3. 重开恢复，并同步到共享折叠行为。
            var reopened = new SettingsViewModel();
            followMethod.Invoke(null, [reopened, tempDir]);
            Assert(reopened.MessageFoldLines == 30 && MessageBodyFold.PreviewLines == 30,
                "reopening did not restore the saved line count");

            // 4. 旧版本偏好文件没有该字段：回落到默认 10，并同步共享行为。
            File.WriteAllText(prefsPath, """{"close_to_tray":true}""");
            var legacy = new SettingsViewModel();
            followMethod.Invoke(null, [legacy, tempDir]);
            Assert(legacy.MessageFoldLines == 10 && MessageBodyFold.PreviewLines == 10,
                "a legacy preference file must fall back to the default 10 lines");

            // 5. 越界的保存值不生效：保持默认 10，不把共享行为带出范围。
            File.WriteAllText(prefsPath, """{"close_to_tray":true,"message_fold_lines":0}""");
            var invalid = new SettingsViewModel();
            followMethod.Invoke(null, [invalid, tempDir]);
            Assert(invalid.MessageFoldLines == 10 && MessageBodyFold.PreviewLines == 10,
                "an out-of-range saved value must be ignored");

            MessageBodyFold.PreviewLines = 10;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string? FindBuiltHostAssembly()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var hubDir = Path.Combine(dir.FullName, "app", "HarnessHub.Host", "bin");
            if (!Directory.Exists(hubDir)) continue;
            var checksBin = Path.Combine(dir.FullName, "client", "tests", "ChatChrome.Checks", "bin");
            var matching = Path.Combine(hubDir, Path.GetRelativePath(checksBin, AppContext.BaseDirectory), "HarnessHub.Host.dll");
            if (File.Exists(matching)) return matching;
            var release = Path.Combine(hubDir, "Release", "net10.0-windows", "HarnessHub.Host.dll");
            if (File.Exists(release)) return release;
            var debug = Path.Combine(hubDir, "Debug", "net10.0-windows", "HarnessHub.Host.dll");
            if (File.Exists(debug)) return debug;
        }
        return null;
    }

    private static void WaitFor(Func<bool> condition, string description, int timeoutMs = 20000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new InvalidOperationException("timed out waiting for " + description);
            Drain();
            Thread.Sleep(10);
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}