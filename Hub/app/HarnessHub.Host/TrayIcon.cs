using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;
using HarnessHub.Contracts;
using HarnessHub.Client.Localization;

namespace HarnessHub.Host;

/// <summary>Native notification area icon hosted by the WPF dispatcher.</summary>
internal sealed class TrayIcon : NativeWindow, IDisposable
{
    private const uint IconId = 1;
    private const int CallbackMessage = 0x8001; // WM_APP + 1
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NimSetFocus = 3;
    private const uint NimSetVersion = 4;
    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;
    private const uint NifInfo = 0x10;
    private const uint NifShowTip = 0x80;
    private const uint NiifUser = 0x04;
    private const uint NiifLargeIcon = 0x20;
    private const uint NotifyIconVersion4 = 4;
    private const int WmContextMenu = 0x007B;
    private const int WmLeftButtonDoubleClick = 0x0203;
    private const int WmRightButtonUp = 0x0205;
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = 0x0401;
    private const int NinBalloonHide = 0x0403;
    private const int NinBalloonTimeout = 0x0404;
    private const int NinBalloonUserClick = 0x0405;
    private const uint MenuOpen = 1;
    private const uint MenuExit = 2;
    private const uint MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCommand = 0x0100;

    private readonly Action open;
    private readonly Action exit;
    private readonly int taskbarCreated;
    private readonly DispatcherTimer registerRetry;
    private readonly Queue<Balloon> pending = new();
    private Icon? appIcon;
    private Icon? balloonIcon;
    private Balloon? activeBalloon;
    private bool closeHintShown;
    private bool registered;
    private bool version4;
    private bool menuOpen;
    private bool disposed;

    public bool IsAvailable => registered && !disposed;

    public TrayIcon(Action open, Action exit)
    {
        this.open = open;
        this.exit = exit;
        registerRetry = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        registerRetry.Tick += (_, _) =>
        {
            if (TryRegister()) ShowNextBalloon();
        };

        try
        {
            LoadIcons();
            taskbarCreated = (int)RegisterWindowMessageW("TaskbarCreated");
            if (taskbarCreated == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            // A hidden top-level window (not HWND_MESSAGE) receives the broadcast
            // TaskbarCreated message when Explorer restarts or the primary DPI changes.
            CreateHandle(new CreateParams { Caption = "HarnessHub Notification Area", ExStyle = 0x80 });
            TryRegister();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static Icon ReadIcon(Size size)
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("Assets/HarnessHub.ico", UriKind.Relative))
            ?? throw new InvalidOperationException("The application icon is missing.");
        using var stream = resource.Stream;
        return new Icon(stream, size.Width, size.Height);
    }

    private void LoadIcons()
    {
        var small = ReadIcon(SystemInformation.SmallIconSize);
        Icon large;
        try { large = ReadIcon(SystemInformation.IconSize); }
        catch { small.Dispose(); throw; }
        appIcon?.Dispose();
        balloonIcon?.Dispose();
        appIcon = small;
        balloonIcon = large;
    }

    private bool TryRegister()
    {
        if (disposed || Handle == IntPtr.Zero) return false;
        if (registered) return true;
        var data = CreateData(NifMessage | NifIcon | NifTip | NifShowTip);
        data.Callback = CallbackMessage;
        data.Icon = appIcon?.Handle ?? IntPtr.Zero;
        data.Tip = ContractInfo.ProductName;
        // On the DPI broadcast the icon may still exist; modify it in that case.
        registered = ShellNotifyIcon(NimAdd, ref data) || ShellNotifyIcon(NimModify, ref data);
        if (!registered)
        {
            registerRetry.Start();
            return false;
        }

        var version = CreateData();
        version.TimeoutOrVersion = NotifyIconVersion4;
        version4 = ShellNotifyIcon(NimSetVersion, ref version);
        registerRetry.Stop();
        return true;
    }

    /// <summary>
    /// A friend mentioned the user while no window was active. Clicking the
    /// notification runs <paramref name="click"/> for that exact conversation.
    /// </summary>
    public void NotifyMention(string title, string text, Action click) =>
        Enqueue(new Balloon(Limit(title, 63), Limit(string.IsNullOrWhiteSpace(text) ? Loc.T("Host.0004") : text, 255), 6000, click));

    /// <summary>Explain the first close-to-tray so the disappearing window is not surprising.</summary>
    public void NotifyHiddenOnce()
    {
        if (closeHintShown) return;
        closeHintShown = true;
        Enqueue(new Balloon(Loc.F("Host.0005", ContractInfo.ProductName),
            Loc.T("Host.0006"), 3500, null));
    }

    private void Enqueue(Balloon balloon)
    {
        if (disposed) return;
        // The shell identifies callbacks by icon, not by individual balloon.
        // Send one at a time so older notifications never open a newer chat.
        if (pending.Count >= 32) pending.Dequeue();
        pending.Enqueue(balloon);
        if (TryRegister()) ShowNextBalloon();
    }

    private void ShowNextBalloon()
    {
        if (!IsAvailable || activeBalloon is not null || !pending.TryPeek(out var next)) return;
        var data = CreateData(NifInfo);
        data.InfoTitle = string.IsNullOrWhiteSpace(next.Title) ? ContractInfo.ProductName : next.Title;
        data.Info = next.Text;
        data.TimeoutOrVersion = next.Timeout;
        // WinForms ToolTipIcon.Info is a stock system symbol. Windows Vista+
        // explicitly uses hBalloonIcon with NIIF_USER for an application icon.
        data.InfoFlags = NiifUser | NiifLargeIcon;
        data.BalloonIcon = balloonIcon?.Handle ?? IntPtr.Zero;
        activeBalloon = next;
        if (ShellNotifyIcon(NimModify, ref data)) pending.Dequeue();
        else
        {
            activeBalloon = null;
            registered = false;
            registerRetry.Start();
        }
    }

    private void CompleteBalloon(bool clicked)
    {
        var completed = activeBalloon;
        activeBalloon = null;
        if (clicked && completed?.Click is { } click) Dispatch(click);
        if (!disposed) Dispatch(ShowNextBalloon, DispatcherPriority.Background);
    }

    protected override void WndProc(ref Message message)
    {
        if (!disposed && taskbarCreated != 0 && message.Msg == taskbarCreated)
        {
            // Explorer lost its previous handles/balloons. Keep only queued ones;
            // an old balloon click must never be routed to the next notification.
            registered = false;
            version4 = false;
            activeBalloon = null;
            try { LoadIcons(); }
            catch { /* Retain the existing icon pair if a metric refresh fails. */ }
            if (TryRegister()) Dispatch(ShowNextBalloon, DispatcherPriority.Background);
            message.Result = IntPtr.Zero;
            return;
        }

        if (!disposed && message.Msg == CallbackMessage)
        {
            var packed = message.LParam.ToInt64();
            var id = version4 ? (uint)((packed >> 16) & 0xFFFF) : (uint)message.WParam.ToInt64();
            if (id == IconId)
            {
                switch ((int)(packed & 0xFFFF))
                {
                    case WmLeftButtonDoubleClick:
                    case NinSelect:
                    case NinKeySelect:
                        Dispatch(open);
                        break;
                    case WmContextMenu when version4:
                    case WmRightButtonUp when !version4:
                        ShowContextMenu();
                        break;
                    case NinBalloonUserClick:
                        CompleteBalloon(clicked: true);
                        break;
                    case NinBalloonHide:
                    case NinBalloonTimeout:
                        CompleteBalloon(clicked: false);
                        break;
                }
                message.Result = IntPtr.Zero;
                return;
            }
        }
        base.WndProc(ref message);
    }

    private void ShowContextMenu()
    {
        if (!IsAvailable || menuOpen) return;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        menuOpen = true;
        try
        {
            if (!AppendMenuW(menu, 0, MenuOpen, Loc.F("Host.0007", ContractInfo.ProductName)) ||
                !AppendMenuW(menu, MfSeparator, 0, null) || !AppendMenuW(menu, 0, MenuExit, Loc.T("Host.0008"))) return;

            GetCursorPos(out var point);
            var identifier = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = Handle, Id = IconId, Guid = Guid.Empty };
            // Keyboard invocation may leave the pointer far from the tray icon.
            if (ShellNotifyIconGetRect(ref identifier, out var rect) == 0 &&
                (point.X < rect.Left || point.X > rect.Right || point.Y < rect.Top || point.Y > rect.Bottom))
                point = new NativePoint { X = (rect.Left + rect.Right) / 2, Y = rect.Bottom };

            SetForegroundWindow(Handle);
            var command = TrackPopupMenuEx(menu, TpmRightButton | TpmNoNotify | TpmReturnCommand,
                point.X, point.Y, Handle, IntPtr.Zero);
            if (command == MenuOpen) Dispatch(open);
            else if (command == MenuExit) Dispatch(exit);
        }
        finally
        {
            menuOpen = false;
            DestroyMenu(menu);
            if (Handle != IntPtr.Zero)
            {
                // The documented foreground-window/WM_NULL sequence lets the
                // popup dismiss on an outside click and be reopened normally.
                PostMessageW(Handle, 0, IntPtr.Zero, IntPtr.Zero);
                if (IsAvailable)
                {
                    var data = CreateData();
                    ShellNotifyIcon(NimSetFocus, ref data);
                }
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        registerRetry.Stop();
        pending.Clear();
        activeBalloon = null;
        try
        {
            if (Handle != IntPtr.Zero)
            {
                var data = CreateData();
                ShellNotifyIcon(NimDelete, ref data);
                registered = false;
                DestroyHandle();
            }
        }
        finally
        {
            appIcon?.Dispose();
            balloonIcon?.Dispose();
        }
    }

    private NotifyIconData CreateData(uint flags = 0) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = Handle, Id = IconId, Flags = flags,
        Tip = string.Empty, Info = string.Empty, InfoTitle = string.Empty,
        Callback = 0, State = 0, StateMask = 0, TimeoutOrVersion = 0, InfoFlags = 0,
        Icon = IntPtr.Zero, Guid = Guid.Empty, BalloonIcon = IntPtr.Zero
    };

    private static string Limit(string value, int max)
    {
        value = value.Replace('\0', ' ');
        if (value.Length <= max) return value;
        var end = max - 1;
        if (char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end] + "…";
    }

    private static void Dispatch(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) action();
        else dispatcher.BeginInvoke(priority, action);
    }

    private sealed record Balloon(string Title, string Text, uint Timeout, Action? Click);

    // Unicode NOTIFYICONDATAW, with the entire Vista+ structure (including
    // hBalloonIcon). See shellapi.h / Shell_NotifyIconW documentation.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint Callback;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint operation, ref NotifyIconData data);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect", ExactSpelling = true)]
    private static extern int ShellNotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeRect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string message);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
