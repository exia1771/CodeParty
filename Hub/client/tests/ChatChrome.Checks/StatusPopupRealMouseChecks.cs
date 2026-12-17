using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;

/// <summary>
/// 2026-12-13 验收「数据标签浮窗」：用真实鼠标（系统光标 + mouse_event）核对
/// [01] 点会话区域关闭；[02] 点输入框关闭并把焦点交给输入框；
/// [03] 浮窗开着时点同一徽标收起且不立刻重开；[04] 切换徽标只留新浮窗；
/// [05] 外点收起之后再点同一徽标必须重新打开（不能被同一次按下的保护吞掉）。
/// 合成路由事件不会让 WPF 浮窗失去鼠标捕获，所以关闭必须用真实输入复现；
/// 每次按下都先确认目标点落在检查窗口上、并确认按下真的送达，否则重试，绝不向别的窗口点击。
/// </summary>
internal static class StatusPopupRealMouseChecks
{
    private static int presses;
    private static int attempts;
    private static int retries;

    public static void Run(string? screenshots)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var work = SystemParameters.WorkArea;
        var width = Math.Max(760, Math.Min(906, work.Width - 60));
        var height = Math.Max(640, Math.Min(1130, work.Height - 60));
        using var fixture = Phase1MainWindowFixture.Open(width, height, ThemeChoice.Light, railExpanded: false);
        var window = fixture.Window;
        var hwnd = new WindowInteropHelper(window).Handle;
        window.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, _) => presses++), true);
        GetCursorPos(out var origin);

        try
        {
            window.WindowState = WindowState.Normal;
            window.Left = work.Left + 30;
            window.Top = work.Top + 30;
            window.Topmost = true;
            window.Activate();
            SetForegroundWindow(hwnd);
            Drain();

            var chat = fixture.ChatView;
            var live = fixture.Group.ChatItems.OfType<FriendActivityBubbleViewModel>()
                .Single(bubble => bubble.Member == fixture.Alice && !bubble.IsHistoricalSnapshot);
            var view = Descendants<FriendActivityBubbleView>(chat).Single(candidate => ReferenceEquals(candidate.DataContext, live));
            var context = (FrameworkElement)view.FindName("LiveContextMetric");
            var speed = (FrameworkElement)view.FindName("LiveThroughputMetric");
            var composer = (TextBox)chat.FindName("Composer");
            var history = (FrameworkElement)chat.FindName("MessageHistory");
            Assert(context.IsVisible && speed.IsVisible && composer.IsVisible && history.IsVisible,
                "会话区域、输入框或徽标在实窗里不可见，无法用真实鼠标复现");

            // [00] 真实鼠标打开：浮窗是点击外部即收起的那一种。
            var popup = OpenPopup(hwnd, context, view, "点击上下文徽标");
            Assert(!popup.StaysOpen, "打开的浮窗不是点击外部即收起的那一种");
            var contextText = CardText((Border)popup!.Child);
            Save(window, screenshots, "status-popup-real-mouse-open.png");
            Console.WriteLine($"INFO: [00] 真实鼠标打开浮窗 card=[{contextText}]");

            // [01] 点会话区域：浮窗收起。
            RealClick(hwnd, FreePoint(history, hwnd, "会话区域"), "点击会话区域", popup);
            Assert(Closed(popup) && MetricPopup(view) is not { IsOpen: true },
                "点击会话区域后数据标签浮窗仍然打开");
            Console.WriteLine("INFO: [01] 点击会话区域 → 浮窗收起");

            // [05] 外点收起之后立刻再点同一徽标：必须重新打开。
            RealClick(hwnd, Center(context), "外点收起后点同一徽标");
            var reopened = MetricPopup(view);
            Assert(reopened is { IsOpen: true },
                "外点收起之后点同一徽标没有重新打开浮窗（被同一次按下的保护吞掉了）");
            Console.WriteLine("INFO: [05] 外点收起后再点同一徽标 → 重新打开");

            // [02] 点输入框：浮窗收起，焦点交给输入框。
            RealClick(hwnd, Center(composer), "点击输入框", reopened);
            Assert(Closed(reopened) && MetricPopup(view) is not { IsOpen: true },
                "点击输入框后数据标签浮窗仍然打开");
            Assert(ReferenceEquals(Keyboard.FocusedElement, composer),
                $"点击输入框后焦点不在输入框（{Keyboard.FocusedElement?.GetType().Name ?? "null"}）");
            Console.WriteLine("INFO: [02] 点击输入框 → 浮窗收起，焦点在输入框");

            // [03] 浮窗开着时点同一徽标：收起，不因为同一次按下立刻重开。
            var same = OpenPopup(hwnd, context, view, "为同一徽标打开");
            RealClick(hwnd, Center(context), "浮窗开着时点同一徽标", same);
            Assert(Closed(same) && MetricPopup(view) is not { IsOpen: true },
                "浮窗开着时点同一徽标没有收起，或收起后立刻重开");
            Console.WriteLine("INFO: [03] 浮窗开着时点同一徽标 → 收起且不重开");

            // [04] 切换徽标：旧浮窗收起，只剩新浮窗，内容换成新徽标的。
            var first = OpenPopup(hwnd, context, view, "为切换徽标打开");
            var firstText = CardText((Border)first!.Child);
            RealClick(hwnd, Center(speed), "切换到速度徽标", first);
            var switched = MetricPopup(view);
            Assert(Closed(first) && switched is { IsOpen: true } && CardText((Border)switched!.Child) != firstText,
                "切换徽标后旧浮窗没有收起，或新浮窗内容没有换成新徽标的");
            Console.WriteLine($"INFO: [04] 切换徽标 → 旧浮窗收起，新浮窗 card=[{CardText((Border)switched!.Child)}]");

            // [06] 收尾：切换后再点一次会话区域收起，随后同一徽标仍能一次打开。
            RealClick(hwnd, FreePoint(history, hwnd, "会话区域"), "再次点击会话区域", switched);
            Assert(Closed(switched) && MetricPopup(view) is not { IsOpen: true },
                "切换后的浮窗在点击会话区域时仍然打开");
            var last = OpenPopup(hwnd, context, view, "收尾再点同一徽标");

            // [07] 浮窗开着时单击窗口里靠右上的可见按钮：浮窗收起，这次点击仍然留给按钮。
            var target = Descendants<Button>(chat)
                .Where(candidate => candidate.IsVisible && candidate.ActualWidth > 0 && candidate.ActualHeight > 0)
                .Select(candidate => (Button: candidate, Point: candidate.PointToScreen(new Point(candidate.ActualWidth / 2, candidate.ActualHeight / 2))))
                .Where(entry => OverMainWindow(hwnd, entry.Point))
                .OrderByDescending(entry => entry.Point.X)
                .ThenBy(entry => entry.Point.Y)
                .Select(entry => entry.Button)
                .FirstOrDefault();
            Assert(target is not null, "窗口里找不到没有被浮窗盖住的可见按钮");
            var clicks = 0;
            target!.Click += (_, _) => clicks++;
            RealClick(hwnd, Center(target), "浮窗开着时点右上角按钮", last);
            Assert(Closed(last) && MetricPopup(view) is not { IsOpen: true },
                "点右上角按钮后数据标签浮窗仍然打开");
            Assert(clicks == 1, $"点右上角按钮时这次点击没有留给按钮（Click 触发 {clicks} 次）");
            Console.WriteLine($"INFO: [07] 浮窗开着时点右上角按钮 → 浮窗收起，按钮 Click 触发 {clicks} 次");

            Console.WriteLine($"INFO: 真实鼠标按下共 {attempts} 次，其中 {retries} 次因光标被外部移动或按下未送达而重试");
            Console.WriteLine("PASS: 真实鼠标下，数据标签浮窗在点击会话区域、输入框、右上角按钮时收起并把这次点击留给目标；点同一徽标收起不重开；切换徽标只留新浮窗；外点收起后同一徽标一次点开");
        }
        finally
        {
            window.Topmost = false;
            SetCursorPos(origin.X, origin.Y);
        }
    }

    // ---------- 真实鼠标 ----------

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    /// <summary>
    /// 把系统光标移到屏幕点并做一次真实的左键按下 / 抬起。
    /// 点不在检查窗口上时直接失败；光标被外部移动或按下没有送达时重试，最多 4 次。
    /// 浮窗开着时，这一下按下会先被浮窗吃掉并把它收起——这本身就算送达，不能再重试。
    /// </summary>
    private static void RealClick(IntPtr hwnd, Point screen, string what, Popup? watched = null)
    {
        var point = new POINT { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
        Assert(GetAncestor(WindowFromPoint(point), GA_ROOT) == hwnd,
            $"{what}：目标点不在检查窗口上（可能被别的窗口盖住），拒绝发送真实鼠标输入");

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            Assert(SetCursorPos(point.X, point.Y), $"{what}：无法移动系统光标");
            Pump(60);
            GetCursorPos(out var moved);
            if (Math.Abs(moved.X - point.X) > 1 || Math.Abs(moved.Y - point.Y) > 1)
            {
                retries++;
                Console.WriteLine($"INFO: {what} 第 {attempt} 次：光标被外部移动到 {moved.X},{moved.Y}，重试");
                continue;
            }

            var before = presses;
            var wasOpen = watched is { IsOpen: true };
            attempts++;
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Pump(60);
            if (presses == before && !(wasOpen && watched is { IsOpen: false }))
            {
                retries++;
                Console.WriteLine($"INFO: {what} 第 {attempt} 次：按下没有送达检查窗口，重试");
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                Pump(120);
                continue;
            }

            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            Pump(220);
            return;
        }

        throw new InvalidOperationException($"{what}：真实鼠标按下连续 4 次没有送达检查窗口（桌面上有其他程序在占用鼠标）");
    }

    /// <summary>
    /// 真实点击徽标直到浮窗打开。桌面被别的程序抢光标时，这一下按下可能落到别处；
    /// 只用于「本来就没有浮窗、只该打开」的场景，验证「外点后同一徽标能否一次点开」的 [05] 不走这里。
    /// </summary>
    private static Popup OpenPopup(IntPtr hwnd, FrameworkElement badge, FriendActivityBubbleView view, string what)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            RealClick(hwnd, Center(badge), $"{what}（第 {attempt} 次）");
            if (MetricPopup(view) is { IsOpen: true } open) return open;
            Console.WriteLine($"INFO: {what} 第 {attempt} 次：按下送达了但浮窗没有打开，重试");
            Pump(200);
        }

        throw new InvalidOperationException($"{what}：连续 3 次真实点击都没有打开浮窗");
    }

    private static bool OverMainWindow(IntPtr hwnd, Point screen)
    {
        var point = new POINT { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
        return GetAncestor(WindowFromPoint(point), GA_ROOT) == hwnd;
    }

    private static Point Center(FrameworkElement element)
    {
        Assert(element.ActualWidth > 0 && element.ActualHeight > 0, $"{element.Name} 没有尺寸，无法取中心点");
        return element.PointToScreen(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
    }

    /// <summary>在会话区里找一个没有被浮窗盖住、且确实落在检查窗口上的屏幕点。</summary>
    private static Point FreePoint(FrameworkElement region, IntPtr hwnd, string what)
    {
        var candidates = new[]
        {
            new Point(region.ActualWidth * 0.5, region.ActualHeight - 6),
            new Point(region.ActualWidth * 0.5, 8),
            new Point(14, region.ActualHeight * 0.5),
            new Point(region.ActualWidth - 14, region.ActualHeight * 0.5),
            new Point(region.ActualWidth * 0.5, region.ActualHeight * 0.25),
            new Point(region.ActualWidth * 0.5, region.ActualHeight * 0.75),
            new Point(region.ActualWidth * 0.25, region.ActualHeight * 0.5)
        };

        foreach (var candidate in candidates)
        {
            var screen = region.PointToScreen(candidate);
            var point = new POINT { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
            if (GetAncestor(WindowFromPoint(point), GA_ROOT) == hwnd) return screen;
        }

        throw new InvalidOperationException($"{what}：找不到没有被浮窗盖住的点击点（浮窗可能盖住了整个会话区）");
    }

    // ---------- helpers ----------

    private static Popup? MetricPopup(FriendActivityBubbleView view) =>
        (Popup?)typeof(FriendActivityBubbleView)
            .GetField("metricPopup", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(view);

    private static bool Closed(Popup? popup) => popup is null || !popup.IsOpen;

    private static string CardText(Border card) =>
        string.Join(" | ", Descendants<TextBlock>(card).Select(text => text.Text));

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Pump(int milliseconds)
    {
        Thread.Sleep(milliseconds);
        Drain();
    }

    private static void Save(FrameworkElement view, string? directory, string name)
    {
        if (directory is null) return;
        view.UpdateLayout();
        var width = view.ActualWidth + view.Margin.Left + view.Margin.Right;
        var height = view.ActualHeight + view.Margin.Top + view.Margin.Bottom;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(System.IO.Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
