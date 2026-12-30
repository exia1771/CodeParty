using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// 回复楼的轻量气泡浮窗宿主（2026-12-29 Exia）：点「主楼」引用或回复数入口原地打开，不跳转、不折叠、不吸顶。
/// 读取走 group.ThreadPreviewOpener / group.ThreadOpener → group.FindInlineThread(rootId)；读取期间关闭、换会话或真正换分支都会作废本次令牌，
/// 迟到的结果只丢弃，不会把浮窗重新打开。浮窗保持 StaysOpen=True，不随主窗失焦、鼠标捕获变化、静置、打开预览或同分支属性刷新收起，
/// 仅在关闭按钮、Esc、同入口再次点击、切会话、真正切换分支或宿主卸载/隐藏时统一 teardown。
/// </summary>
internal sealed class ReplyThreadPopupHost
{
    private readonly ChatView owner;
    private ThreadPopup? popup;
    private ReplyThreadPopupView? view;
    private WeakReference<FrameworkElement>? entry;
    private object? entryContext;
    private string? entryName;
    private Guid? currentRootId;
    private Guid? openedBranchId;
    private CancellationTokenSource? loadCancellation;
    private GroupViewModel? group;
    private int generation;
    private bool closing;
    private FrameworkElement? host;
    private KeyEventHandler? hostKeyDown;

    public ReplyThreadPopupHost(ChatView owner)
    {
        this.owner = owner;
        owner.Unloaded += (_, _) => { Close(restoreFocus: false); DetachHost(); };
        owner.IsVisibleChanged += (_, args) => { if (args.NewValue is false) Close(restoreFocus: false); };
    }

    public bool IsOpen => popup is { IsOpen: true };

    public void Open(FrameworkElement anchor, MessageItemViewModel root, GroupViewModel group)
    {
        if (root.MessageId is not { } rootId) return;

        // 浮窗还开着且再次点击同一入口：收起。
        if (IsSameEntry(anchor, rootId))
        {
            Close();
            return;
        }

        Close(restoreFocus: false);
        var token = ++generation;
        var branchAtOpen = group.Branches?.ViewedBranchId;
        // The timeline can recycle this entry before the popup opens.
        var entryBounds = new Rect(anchor.TranslatePoint(new Point(), owner), anchor.RenderSize);
        var cancellation = new CancellationTokenSource();
        loadCancellation = cancellation;
        var content = new ReplyThreadPopupView { RootMessage = root, Group = group };
        content.ApplyHostBounds(HostWidth(), HostHeight());
        content.SetStatus(Loc.T("Chat.Thread.PopupLoading"));
        content.CloseRequested += () => Close();

        var savedPosition = ShellLayoutStore.Shared?.ReplyThreadPopupPosition;
        var created = new ThreadPopup(() => Window.GetWindow(owner))
        {
            PlacementTarget = owner,
            Placement = PlacementMode.Custom,
            StaysOpen = true,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = content
        };
        if (savedPosition is { } saved)
        {
            var savedOrigin = new Point(saved.Left, saved.Top);
            created.CustomPopupPlacementCallback = (size, _, _) => PlaceAtSaved(created, owner, savedOrigin, size);
        }
        else
        {
            created.CustomPopupPlacementCallback = (size, target, _) =>
                Place(size, target, entryBounds, VisualTreeHelper.GetDpi(owner));
        }
        created.Dismissed += () =>
        {
            // 外部关闭兜底：立刻清理（不等 Closed）。
            if (closing || !ReferenceEquals(this.popup, created)) return;
            Teardown();
        };
        created.Opened += (_, _) =>
        {
            if (ReferenceEquals(this.popup, created)) content.FocusFirst();
        };

        this.popup = created;
        this.view = content;
        entry = new(anchor);
        entryContext = anchor.DataContext;
        entryName = anchor.Name;
        currentRootId = rootId;
        openedBranchId = branchAtOpen;
        this.group = group;
        group.ViewedBranchChanged += OnViewedBranchChanged;
        AttachHost();

        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ReferenceEquals(this.popup, created)) return;
            if (savedPosition is { } saved && PresentationSource.FromVisual(owner) is not null)
            {
                var initialOrigin = ClampOriginToVisibleWorkArea(new Point(saved.Left, saved.Top),
                    content.EstimatedPhysicalSize(owner), owner);
                created.PlacementRectangle = new Rect(owner.PointFromScreen(initialOrigin), new Size());
            }
            created.IsOpen = true;
        });

        _ = LoadAsync(token, group, root, rootId, branchAtOpen, content, cancellation.Token);
    }

    private async Task LoadAsync(int token, GroupViewModel group, MessageItemViewModel root, Guid rootId, Guid? branchAtOpen,
        ReplyThreadPopupView content, CancellationToken cancellationToken)
    {
        try
        {
            if (group.FlatMessageTimeline && group.ThreadPreviewOpener is { } preview) await preview(root, cancellationToken);
            else if (group.ThreadOpener is { } open) await open(root);
        }
        catch (Exception)
        {
            // 读取失败由线程自身的 Error 展示；这里只保证不会把已关闭的浮窗重新打开。
        }

        if (token != generation || !ReferenceEquals(view, content)) return;
        if (!ReferenceEquals(group, this.group) || group.Branches?.ViewedBranchId != branchAtOpen)
        {
            Close(restoreFocus: false);
            return;
        }

        content.SetThread(group.FindInlineThread(rootId));
    }

    public void Close(bool restoreFocus = true)
    {
        var current = this.popup;
        var focusTarget = restoreFocus && current?.Child?.IsKeyboardFocusWithin == true
            ? CurrentEntry() ?? owner.MessageHistory.ActiveList ?? (FrameworkElement)owner
            : null;
        Teardown();
        if (current is { IsOpen: true })
        {
            closing = true;
            current.IsOpen = false;
            closing = false;
        }
        focusTarget?.Focus();
    }

    private double HostWidth() => Window.GetWindow(owner) is { ActualWidth: > 0 } window ? window.ActualWidth : owner.ActualWidth;

    private double HostHeight() => Window.GetWindow(owner) is { ActualHeight: > 0 } window ? window.ActualHeight : owner.ActualHeight;

    /// <summary>收起的统一清理：作废令牌，解绑 anchor / host 窗口 / 分支事件，并让视图解除 root 与线程订阅。</summary>
    private void Teardown()
    {
        generation++;
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        loadCancellation = null;
        DetachHost();
        if (group is not null) group.ViewedBranchChanged -= OnViewedBranchChanged;
        // On a flat timeline the preview alone owns its pages and live subscription.
        // Older gateways still use the open topic to supply rows to the timeline.
        var previousGroup = group;
        var rootId = view?.RootMessage?.MessageId;
        popup?.DetachWindowHook();
        view?.Detach();
        group = null;
        view = null;
        popup = null;
        entry = null;
        entryContext = null;
        entryName = null;
        currentRootId = null;
        openedBranchId = null;
        if (previousGroup is { FlatMessageTimeline: true, Thread: { } active } && active.RootId == rootId)
            previousGroup.Thread = null;
    }

    private void OnViewedBranchChanged()
    {
        if (group is null || group.Branches?.ViewedBranchId == openedBranchId) return;
        Close(restoreFocus: false);
    }

    private bool IsSameEntry(FrameworkElement anchor, Guid rootId) =>
        popup is not null && (ReferenceEquals(CurrentEntry(), anchor)
            || (currentRootId == rootId
                && !string.IsNullOrEmpty(entryName)
                && string.Equals(entryName, anchor.Name, StringComparison.Ordinal)
                && ReferenceEquals(anchor.DataContext, entryContext)));

    private FrameworkElement? CurrentEntry() =>
        entry?.TryGetTarget(out var element) == true && element.IsLoaded && element.IsVisible
            && ReferenceEquals(element.DataContext, entryContext) ? element : null;

    private void AttachHost()
    {
        FrameworkElement target = Window.GetWindow(owner) is { } ownerWindow ? ownerWindow : owner;
        if (ReferenceEquals(host, target)) return;
        DetachHost();
        host = target;
        hostKeyDown = OnHostPreviewKeyDown;
        host.AddHandler(UIElement.PreviewKeyDownEvent, hostKeyDown, true);
    }

    private void DetachHost()
    {
        if (host is not { } target) return;
        if (hostKeyDown is { } key) target.RemoveHandler(UIElement.PreviewKeyDownEvent, key);
        host = null;
        hostKeyDown = null;
    }

    private void OnHostPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || popup is null) return;
        Close();
        args.Handled = true;
    }

    internal static CustomPopupPlacement[] Place(Size size, Size target, Rect entry, DpiScale dpi)
    {
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var entryPx = new Rect(entry.X * scaleX, entry.Y * scaleY, entry.Width * scaleX, entry.Height * scaleY);
        var space = Math.Max(0, target.Width - size.Width);
        var inset = Math.Min(12 * scaleX, space / 2);
        var left = Math.Clamp(entryPx.X - 32 * scaleX, inset, space - inset);
        var gap = 6 * scaleY;
        return
        [
            new CustomPopupPlacement(new Point(left, entryPx.Bottom + gap), PopupPrimaryAxis.Vertical),
            new CustomPopupPlacement(new Point(left, entryPx.Top - size.Height - gap), PopupPrimaryAxis.Vertical)
        ];
    }

    private static CustomPopupPlacement[] PlaceAtSaved(Popup popup, FrameworkElement owner, Point savedOrigin, Size popupSize)
    {
        var origin = ClampOriginToVisibleWorkArea(savedOrigin, popupSize, owner);
        var dragOffset = new Vector(popup.HorizontalOffset, popup.VerticalOffset);
        var targetPoint = popup.PlacementRectangle.IsEmpty ? new Point() : popup.PlacementRectangle.Location;
        var reference = owner.PointToScreen(targetPoint + dragOffset);
        var offset = origin - reference;
        return [new CustomPopupPlacement(new Point(offset.X, offset.Y), PopupPrimaryAxis.None)];
    }

    internal static Point ClampOriginToVisibleWorkArea(Point origin, Size size, Visual reference) =>
        ClampOriginToWorkArea(origin, size, ResolveWorkArea(new Rect(origin, size), reference));

    internal static Point ClampOriginToWorkArea(Point origin, Size size, Rect work)
    {
        var maxLeft = Math.Max(work.Left, work.Right - size.Width);
        var maxTop = Math.Max(work.Top, work.Bottom - size.Height);
        return new Point(
            Math.Clamp(origin.X, work.Left, maxLeft),
            Math.Clamp(origin.Y, work.Top, maxTop));
    }

    internal static Rect ResolveWorkArea(Rect physicalRect, Visual reference)
    {
        if (WindowMonitor.FromRect(physicalRect) is { } nearest) return nearest.WorkArea;
        if (PresentationSource.FromVisual(reference) is HwndSource source && WindowMonitor.FromHandle(source.Handle) is { } current)
            return current.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(reference);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var fallback = SystemParameters.WorkArea;
        return new Rect(fallback.X * scaleX, fallback.Y * scaleY, fallback.Width * scaleX, fallback.Height * scaleY);
    }

    /// <summary>浮窗：IsOpen 变成 false 的那一刻同步通知（Closed 要等淡出动画才触发），并去掉默认 WS_EX_TOPMOST。</summary>
    private sealed class ThreadPopup(Func<Window?> resolveOwnerWindow) : Popup
    {
        private const int WmWindowPosChanging = 0x0046;
        private const int GwlpHwndParent = -8;
        private const int GwlExStyle = -20;
        private const int WsExTopmost = 0x00000008;
        private const uint GwOwner = 4;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoOwnerZOrder = 0x0200;
        private static readonly IntPtr HwndTopmost = new(-1);
        private static readonly IntPtr HwndNoTopmost = new(-2);

        private HwndSource? source;
        private bool appliedOwner;
        private IntPtr previousOwner;

        public event Action? Dismissed;

        protected override void OnOpened(EventArgs e)
        {
            AttachWindowHook();
            base.OnOpened(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            DetachWindowHook();
            base.OnClosed(e);
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsOpenProperty && e.NewValue is false) Dismissed?.Invoke();
        }

        private bool IsOwnerTopmost() => resolveOwnerWindow()?.Topmost == true;

        private void AttachWindowHook()
        {
            DetachWindowHook();
            if (Child is null || PresentationSource.FromVisual(Child) is not HwndSource hwndSource) return;
            source = hwndSource;
            source.AddHook(WndProc);

            var ownerWindow = resolveOwnerWindow();
            var ownerHandle = ownerWindow is not null ? new WindowInteropHelper(ownerWindow).Handle : IntPtr.Zero;
            if (ownerHandle != IntPtr.Zero && GetWindow(source.Handle, GwOwner) != ownerHandle)
            {
                previousOwner = SetWindowOwner(source.Handle, ownerHandle);
                appliedOwner = true;
            }

            if (ownerWindow?.Topmost != true && (GetWindowLong(source.Handle, GwlExStyle) & WsExTopmost) != 0)
            {
                _ = SetWindowPos(source.Handle, HwndNoTopmost, 0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
            }
        }

        public void DetachWindowHook()
        {
            if (source is null) return;
            if (appliedOwner && source.Handle != IntPtr.Zero)
                _ = SetWindowOwner(source.Handle, previousOwner);
            appliedOwner = false;
            previousOwner = IntPtr.Zero;
            source.RemoveHook(WndProc);
            source = null;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmWindowPosChanging && lParam != IntPtr.Zero && !IsOwnerTopmost())
            {
                var wp = Marshal.PtrToStructure<WindowPos>(lParam);
                if ((wp.flags & SwpNoZOrder) == 0 && wp.hwndInsertAfter == HwndTopmost)
                {
                    if ((GetWindowLong(hwnd, GwlExStyle) & WsExTopmost) != 0)
                        wp.hwndInsertAfter = HwndNoTopmost;
                    else
                        wp.flags |= SwpNoZOrder;
                    Marshal.StructureToPtr(wp, lParam, fDeleteOld: false);
                }
            }

            return IntPtr.Zero;
        }

        private static IntPtr SetWindowOwner(IntPtr hwnd, IntPtr owner) =>
            IntPtr.Size == 8 ? SetWindowLongPtr64(hwnd, GwlpHwndParent, owner) : new IntPtr(SetWindowLong32(hwnd, GwlpHwndParent, owner.ToInt32()));

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowPos
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong32(IntPtr hwnd, int index, int value);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    }
}
