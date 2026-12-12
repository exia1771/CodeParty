using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Shell;

internal static class GroupNotificationChecks
{
    public static void Run(string? screenshots)
    {
        var group = new GroupViewModel("固定群设置示例", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        var fixture = new SettingsFixture();
        fixture.GroupSettings.Load(group);
        var view = new GroupSettingsDialog { DataContext = fixture };
        var window = new Window { Content = view, Width = 600, Height = 850, ShowActivated = false,
            ShowInTaskbar = false, Title = "HarnessHub synthetic group notification check" };
        window.Show();
        try
        {
            Drain();
            Assert(view.FindName("NotifyUnmentionedToggle") is null && view.FindName("NotifyMovedNote") is null,
                "group settings still show the former notification switch or its migration note");
            Assert(view.FindName("ExtensionsButton") is null && !Descendants(view).Any(element =>
                    AutomationProperties.GetName(element) is "默认分支" or "会话扩展"
                    || element is TextBlock { Text: "默认分支（可选）" }),
                "group settings still offer default branch or conversation extensions");
            Assert(view.FindName("NameBox") is TextBox && view.FindName("IdleClosePicker") is ComboBox
                && Descendants(view).Any(element => AutomationProperties.GetName(element) == "群文件夹"),
                "group settings lost the name, folder, or background idle controls");
            if (screenshots is not null)
            {
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight),
                    96, 96, PixelFormats.Pbgra32);
                bitmap.Render(view);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(screenshots, "group-notifications-settings.png"));
                encoder.Save(stream);
            }

            var direct = new GroupViewModel("固定私聊示例", "私聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel()) { IsDirect = true };
            fixture.GroupSettings.Load(direct);
            Drain();
            Assert(!fixture.GroupSettings.ShowsPolicies, "private conversation displayed group policies");
        }
        finally { window.Close(); }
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

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
