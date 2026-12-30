using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// 回复楼的轻量气泡浮窗宿主（2026-12-29 Exia）：点「主楼」引用或回复数入口原地打开，不跳转、不折叠、不吸顶。
/// 读取走 group.ThreadOpener(root) → group.FindInlineThread(rootId)；读取期间关闭、换会话或换分支都会作废本次令牌，
/// 迟到的结果只丢弃，不会把浮窗重新打开。收起一律走同一个 teardown，不等 Closed（淡出动画会拖住清理）。
/// </summary>
internal sealed class ReplyThreadPopupHost
{
    private static readonly TimeSpan PressGuardTimeout = TimeSpan.FromSeconds(2);

    private readonly ChatView owner;
    private ThreadPopup? popup;
    private ReplyThreadPopupView? view;
    private WeakReference<FrameworkElement>? entry;
    private object? entryContext;
    private CancellationTokenSource? loadCancellation;
    private GroupViewModel? group;
    private int generation;
    private bool closing;
    private bool interacting;
    private FrameworkElement? dismissedAnchor;
    private Action? clearPressGuard;
    private FrameworkElement? host;
    private KeyEventHandler? hostKeyDown;

    public ReplyThreadPopupHost(ChatView owner)
    {
        this.owner = owner;
        owner.Unloaded += (_, _) => { Close(restoreFocus: false); DetachHost(); ClearPressGuard(); };
        owner.IsVisibleChanged += (_, args) => { if (args.NewValue is false) Close(restoreFocus: false); };
    }

    public bool IsOpen => popup is { IsOpen: true };

    public void Open(FrameworkElement anchor, MessageItemViewModel root, GroupViewModel group)
    {
        if (root.MessageId is not { } rootId) return;

        // 这次按下先把浮窗收起、抬起又落到同一个入口上：保持收起，不重开。
        if (ReferenceEquals(dismissedAnchor, anchor))
        {
            ClearPressGuard();
            return;
        }

        // 浮窗还开着：这次点击是收起。
        if (ReferenceEquals(CurrentEntry(), anchor) && popup is not null)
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
        content.InteractionStarted += BeginInteraction;
        content.InteractionEnded += EndInteraction;

        var created = new ThreadPopup
        {
            PlacementTarget = owner,
            Placement = PlacementMode.Custom,
            CustomPopupPlacementCallback = (size, target, _) => Place(size, target, entryBounds),
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = content
        };
        created.Dismissed += () =>
        {
            // 外点收起：记下是哪个入口，并立刻清理（不等 Closed）。
            if (closing || !ReferenceEquals(this.popup, created)) return;
            if (CurrentEntry() is { } element) ArmPressGuard(element);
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
        this.group = group;
        group.ViewedBranchChanged += OnViewedBranchChanged;
        AttachHost();

        // 等这次按下结束再打开：按下途中打开的浮窗拿不到鼠标捕获，外点收起会失效。
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (ReferenceEquals(this.popup, created)) created.IsOpen = true;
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

    /// <summary>拖标题或拖边缘期间不收起：先关掉外点收起，窗口失焦也等拖拽结束再判断。</summary>
    private void BeginInteraction()
    {
        interacting = true;
        if (popup is { IsOpen: true } current) current.StaysOpen = true;
    }

    private void EndInteraction()
    {
        interacting = false;
        if (popup is not { IsOpen: true } current) return;
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ReferenceEquals(popup, current) || !current.IsOpen) return;
            current.StaysOpen = false;
            if (host is Window { IsActive: false }) Close(restoreFocus: false);
        });
    }

    /// <summary>收起的统一清理：作废令牌，解绑 anchor / host 窗口 / 分支事件，并让视图解除 root 与线程订阅。</summary>
    private void Teardown()
    {
        generation++;
        interacting = false;
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        loadCancellation = null;
        DetachHost();
        if (group is not null) group.ViewedBranchChanged -= OnViewedBranchChanged;
        // On a flat timeline the preview alone owns its pages and live subscription.
        // Older gateways still use the open topic to supply rows to the timeline.
        var previousGroup = group;
        var rootId = view?.RootMessage?.MessageId;
        view?.Detach();
        group = null;
        view = null;
        popup = null;
        entry = null;
        entryContext = null;
        if (previousGroup is { FlatMessageTimeline: true, Thread: { } active } && active.RootId == rootId)
            previousGroup.Thread = null;
    }

    private void OnViewedBranchChanged() => Close(restoreFocus: false);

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
        if (host is Window window) window.Deactivated += OnHostDeactivated;
    }

    private void DetachHost()
    {
        if (host is not { } target) return;
        if (hostKeyDown is { } key) target.RemoveHandler(UIElement.PreviewKeyDownEvent, key);
        if (target is Window window) window.Deactivated -= OnHostDeactivated;
        host = null;
        hostKeyDown = null;
    }

    private void OnHostDeactivated(object? sender, EventArgs args)
    {
        // 拖拽途中切走窗口不算误关；拖拽结束后由 EndInteraction 补上。
        if (interacting) return;
        Close(restoreFocus: false);
    }

    private void OnHostPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || popup is null) return;
        Close();
        args.Handled = true;
    }

    private void ArmPressGuard(FrameworkElement element)
    {
        ClearPressGuard();
        dismissedAnchor = element;
        FrameworkElement window = Window.GetWindow(owner) is { } ownerWindow ? ownerWindow : owner;
        MouseButtonEventHandler up = (_, _) => ClearPressGuard();
        MouseButtonEventHandler down = (_, args) => { if (!IsWithin(args.OriginalSource, element)) ClearPressGuard(); };
        var timer = new DispatcherTimer(DispatcherPriority.Normal, owner.Dispatcher) { Interval = PressGuardTimeout };
        clearPressGuard = () =>
        {
            timer.Stop();
            window.RemoveHandler(UIElement.MouseLeftButtonUpEvent, up);
            window.RemoveHandler(UIElement.MouseLeftButtonDownEvent, down);
        };
        window.AddHandler(UIElement.MouseLeftButtonUpEvent, up, true);
        window.AddHandler(UIElement.MouseLeftButtonDownEvent, down, true);
        timer.Tick += (_, _) => ClearPressGuard();
        timer.Start();
    }

    private void ClearPressGuard()
    {
        dismissedAnchor = null;
        clearPressGuard?.Invoke();
        clearPressGuard = null;
    }

    private static CustomPopupPlacement[] Place(Size size, Size target, Rect entry)
    {
        var space = Math.Max(0, target.Width - size.Width);
        var inset = Math.Min(12, space / 2);
        var left = Math.Clamp(entry.X - 32, inset, space - inset);
        return
        [
            new CustomPopupPlacement(new Point(left, entry.Bottom + 6), PopupPrimaryAxis.Vertical),
            new CustomPopupPlacement(new Point(left, entry.Top - size.Height - 6), PopupPrimaryAxis.Vertical)
        ];
    }

    private static bool IsWithin(object? source, DependencyObject ancestor)
    {
        for (var node = source as DependencyObject; node is not null; node = node switch
        {
            Visual or Visual3D => VisualTreeHelper.GetParent(node),
            FrameworkContentElement content => content.Parent,
            ContentElement content => ContentOperations.GetParent(content),
            _ => null
        })
        {
            if (ReferenceEquals(node, ancestor)) return true;
        }

        return false;
    }

    /// <summary>浮窗：IsOpen 变成 false 的那一刻同步通知（Closed 要等淡出动画才触发）。</summary>
    private sealed class ThreadPopup : Popup
    {
        public event Action? Dismissed;

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsOpenProperty && e.NewValue is false) Dismissed?.Invoke();
        }
    }
}
