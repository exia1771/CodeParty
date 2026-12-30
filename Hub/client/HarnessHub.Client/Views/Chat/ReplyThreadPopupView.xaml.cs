using System;
using System.Collections;
using System.Collections.Specialized;
using System.Linq;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// 只读话题预览，包含主楼和分页加载的回复。
/// 只读 group.ThreadOpener 打开的 <see cref="ThreadViewModel"/>，不改数据与视图模型。
/// 宽高由 <see cref="ApplyHostBounds"/> 给出初始值、<see cref="PopupResizeEdges"/> 拖拽改变；
/// 只有拖拽结束才记住宽高（含客户端重开），位置不记；窄窗只是暂时限制显示，不覆盖已记尺寸。
/// </summary>
public partial class ReplyThreadPopupView : UserControl
{
    private const double DefaultWidth = 560;
    private const double DefaultHeight = 620;
    private const double MinimumWidth = 360;
    private const double MinimumHeight = 260;

    public static readonly DependencyProperty RootMessageProperty = DependencyProperty.Register(
        nameof(RootMessage), typeof(MessageItemViewModel), typeof(ReplyThreadPopupView),
        new PropertyMetadata(null, (target, args) => ((ReplyThreadPopupView)target).OnRootMessageChanged(args.OldValue as MessageItemViewModel)));

    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ReplyThreadPopupView), new PropertyMetadata(null));

    public static readonly DependencyProperty ThreadProperty = DependencyProperty.Register(
        nameof(Thread), typeof(ThreadViewModel), typeof(ReplyThreadPopupView), new PropertyMetadata(null));

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IEnumerable), typeof(ReplyThreadPopupView), new PropertyMetadata(null));

    public static readonly DependencyProperty TitleTextProperty = DependencyProperty.Register(
        nameof(TitleText), typeof(string), typeof(ReplyThreadPopupView), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty StatusTextProperty = DependencyProperty.Register(
        nameof(StatusText), typeof(string), typeof(ReplyThreadPopupView), new PropertyMetadata(null));

    public static readonly DependencyProperty HasStatusProperty = DependencyProperty.Register(
        nameof(HasStatus), typeof(bool), typeof(ReplyThreadPopupView), new PropertyMetadata(false));

    public static readonly DependencyProperty BubbleMaxWidthProperty = DependencyProperty.Register(
        nameof(BubbleMaxWidth), typeof(double), typeof(ReplyThreadPopupView), new PropertyMetadata(400d));

    private ThreadViewModel? observedThread;
    private MessageItemViewModel? observedRoot;
    private ScrollViewer? listScroller;
    private bool moving;
    private bool resizing;
    private bool locatingQuote;
    private Point movePointer;

    public ReplyThreadPopupView()
    {
        InitializeComponent();
        ResizeEdges.SizeCommitted += SaveSize;
        ReplyThreadPopup.SizeChanged += (_, _) => UpdateDerivedSizes();
        ReplyThreadPopup.PreviewMouseLeftButtonDown += OnCardPreviewMouseDown;
        ReplyThreadPopup.PreviewMouseLeftButtonUp += (_, _) => EndResize();
        ReplyThreadPopup.LostMouseCapture += (_, _) => EndResize();
        MoveHandle.DragStarted += OnMoveStarted;
        MoveHandle.DragDelta += OnMoveDelta;
        MoveHandle.DragCompleted += OnMoveCompleted;
        Unloaded += (_, _) => Detach();
    }

    public MessageItemViewModel? RootMessage
    {
        get => (MessageItemViewModel?)GetValue(RootMessageProperty);
        set => SetValue(RootMessageProperty, value);
    }

    public GroupViewModel? Group
    {
        get => (GroupViewModel?)GetValue(GroupProperty);
        set => SetValue(GroupProperty, value);
    }

    public ThreadViewModel? Thread
    {
        get => (ThreadViewModel?)GetValue(ThreadProperty);
        private set => SetValue(ThreadProperty, value);
    }

    public IEnumerable? Items
    {
        get => (IEnumerable?)GetValue(ItemsProperty);
        private set => SetValue(ItemsProperty, value);
    }

    public string TitleText
    {
        get => (string)GetValue(TitleTextProperty);
        private set => SetValue(TitleTextProperty, value);
    }

    public string? StatusText
    {
        get => (string?)GetValue(StatusTextProperty);
        private set => SetValue(StatusTextProperty, value);
    }

    public bool HasStatus
    {
        get => (bool)GetValue(HasStatusProperty);
        private set => SetValue(HasStatusProperty, value);
    }

    public double BubbleMaxWidth
    {
        get => (double)GetValue(BubbleMaxWidthProperty);
        private set => SetValue(BubbleMaxWidthProperty, value);
    }

    /// <summary>关闭按钮、Esc 都走这里，由宿主收起浮窗。</summary>
    public event Action? CloseRequested;

    /// <summary>标题拖动或边缘拖拽开始；宿主据此在拖拽期间不收起浮窗。</summary>
    public event Action? InteractionStarted;

    /// <summary>拖拽结束（抬起或失去捕获）。</summary>
    public event Action? InteractionEnded;

    /// <summary>True while the user is moving or resizing the card.</summary>
    public bool IsInteracting { get; private set; }

    public void FocusFirst() => Focus();

    /// <summary>
    /// 初始宽高：优先用记住的尺寸，窄窗只是暂时夹到可用区域内，不写回存储。
    /// 上限留空，边缘拖拽自己按显示器工作区夹紧。
    /// </summary>
    public void ApplyHostBounds(double hostWidth, double hostHeight)
    {
        var saved = ShellLayoutStore.Shared?.ReplyThreadPopupSize;
        var availableWidth = hostWidth > 0 ? Math.Max(1, hostWidth - 24) : double.PositiveInfinity;
        var availableHeight = hostHeight > 0 ? Math.Max(1, hostHeight - 24) : double.PositiveInfinity;
        var card = ReplyThreadPopup;
        card.MinWidth = Math.Min(MinimumWidth, availableWidth);
        card.MinHeight = Math.Min(MinimumHeight, availableHeight);
        card.MaxWidth = double.PositiveInfinity;
        card.MaxHeight = double.PositiveInfinity;
        card.Width = Math.Clamp(saved?.Width ?? DefaultWidth, card.MinWidth, availableWidth);
        card.Height = Math.Clamp(saved?.Height ?? DefaultHeight, card.MinHeight, availableHeight);
        UpdateDerivedSizes();
    }

    /// <summary>接上已打开的线程；读不到时给出原因而不是空白卡片。</summary>
    public void SetThread(ThreadViewModel? thread)
    {
        DetachThread();
        Thread = thread;
        if (thread is null)
        {
            Items = null;
            SetStatus(Loc.T("Chat.Thread.PopupUnavailable"));
            UpdateTitle();
            return;
        }

        observedThread = thread;
        thread.Replies.CollectionChanged += OnRepliesChanged;
        thread.PropertyChanged += OnThreadPropertyChanged;

        var composite = new CompositeCollection();
        if (RootMessage is { } root) composite.Add(root);
        composite.Add(new CollectionContainer { Collection = thread.Replies });
        Items = composite;
        UpdateStatus();
        UpdateTitle();
    }

    public void SetStatus(string? text)
    {
        StatusText = text;
        HasStatus = !string.IsNullOrWhiteSpace(text);
    }

    private void OnListScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (sender is not ScrollViewer viewer) return;
        listScroller = viewer;
        if (Math.Abs(args.ViewportWidthChange) > 0.5 || BubbleMaxWidth <= 1)
            UpdateDerivedSizes();
    }

    private void UpdateDerivedSizes()
    {
        if (listScroller is { ViewportWidth: > 0 } viewer)
        {
            BubbleMaxWidth = Math.Max(1, viewer.ViewportWidth - 62);
            return;
        }

        var width = ReplyThreadPopup.ActualWidth > 0 ? ReplyThreadPopup.ActualWidth : ReplyThreadPopup.Width;
        if (double.IsNaN(width) || width <= 0) return;
        BubbleMaxWidth = Math.Max(1, width - 104);
    }

    /// <summary>只在拖拽结束时记住宽高；位置不记。</summary>
    private void SaveSize()
    {
        var card = ReplyThreadPopup;
        if (card.Width is > 0 and var width && card.Height is > 0 and var height && !double.IsNaN(width) && !double.IsNaN(height))
            _ = ShellLayoutStore.Shared?.SaveReplyThreadPopupSizeAsync(width, height);
    }

    private void OnMoveStarted(object sender, DragStartedEventArgs args)
    {
        if (Parent is not Popup) return;
        moving = true;
        BeginInteraction();
        movePointer = ScreenPointer();
    }

    private void OnMoveDelta(object sender, DragDeltaEventArgs args)
    {
        if (!moving || Parent is not Popup { PlacementTarget: FrameworkElement target } popup) return;
        var pointer = ScreenPointer();
        var delta = pointer - movePointer;
        if (Math.Abs(delta.X) < 0.5 && Math.Abs(delta.Y) < 0.5) return;
        movePointer = pointer;
        var origin = PointToScreen(new Point());
        MoveTo(popup, target, new Point(origin.X + delta.X, origin.Y + delta.Y));
    }

    private void OnMoveCompleted(object sender, DragCompletedEventArgs args)
    {
        if (!moving) return;
        moving = false;
        EndInteraction();
    }

    /// <summary>与成员面板、模型选择器一致：把浮窗钉在屏幕坐标上，锚点只用来换算坐标系。</summary>
    private void MoveTo(Popup popup, FrameworkElement target, Point desiredOrigin)
    {
        var topLeft = PointToScreen(new Point());
        var size = PointToScreen(new Point(ActualWidth, ActualHeight)) - topLeft;
        var origin = ClampToWorkArea(desiredOrigin, size);
        popup.CustomPopupPlacementCallback = static (_, _, _) => [new CustomPopupPlacement(new Point(), PopupPrimaryAxis.None)];
        popup.PlacementRectangle = new Rect(target.PointFromScreen(origin), new Size());
    }

    private Point ClampToWorkArea(Point origin, Vector size)
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source || WindowMonitor.FromHandle(source.Handle) is not { } monitor)
            return origin;
        var work = monitor.WorkArea;
        return new Point(
            Math.Clamp(origin.X, work.Left, Math.Max(work.Left, work.Right - size.X)),
            Math.Clamp(origin.Y, work.Top, Math.Max(work.Top, work.Bottom - size.Y)));
    }

    private Point ScreenPointer() => PointToScreen(Mouse.GetPosition(this));

    private void OnCardPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (resizing || args.ChangedButton != MouseButton.Left || !IsWithin(ResizeEdges, args.OriginalSource as DependencyObject)) return;
        resizing = true;
        BeginInteraction();
    }

    private void EndResize()
    {
        if (!resizing) return;
        resizing = false;
        EndInteraction();
    }

    private void BeginInteraction()
    {
        if (IsInteracting) return;
        IsInteracting = true;
        InteractionStarted?.Invoke();
    }

    private void EndInteraction()
    {
        if (!IsInteracting) return;
        IsInteracting = false;
        InteractionEnded?.Invoke();
    }

    private static bool IsWithin(DependencyObject ancestor, DependencyObject? source)
    {
        for (var node = source; node is not null; node = node switch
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

    private void OnRootMessageChanged(MessageItemViewModel? previous)
    {
        if (previous is not null) previous.PropertyChanged -= OnRootPropertyChanged;
        observedRoot = RootMessage;
        if (observedRoot is not null) observedRoot.PropertyChanged += OnRootPropertyChanged;
        UpdateTitle();
    }

    private void OnRootPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MessageItemViewModel.ReplyCount) or null or "") UpdateTitle();
    }

    private void OnRepliesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        UpdateStatus();
        UpdateTitle();
    }

    private void OnThreadPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ThreadViewModel.IsLoading) or nameof(ThreadViewModel.Error) or null or "") UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (locatingQuote)
        {
            SetStatus(Loc.T("Chat.Thread.PopupLoading"));
            return;
        }

        if (observedThread is not { } thread)
        {
            SetStatus(Loc.T("Chat.Thread.PopupUnavailable"));
            return;
        }

        if (!string.IsNullOrWhiteSpace(thread.Error)) SetStatus(thread.Error);
        else if (thread.IsLoading) SetStatus(Loc.T("Chat.Thread.PopupLoading"));
        else if (!thread.HasReplies) SetStatus(Loc.T("Chat.Thread.PopupEmpty"));
        else SetStatus(null);
    }

    private void UpdateTitle()
    {
        var loaded = observedThread?.Replies.OfType<MessageItemViewModel>().Count() ?? 0;
        var total = RootMessage?.ReplyCount ?? 0;
        TitleText = Loc.F("Chat.Thread.PopupTitle", Math.Max(total, loaded));
    }

    private void DetachThread()
    {
        if (observedThread is not { } thread) return;
        thread.Replies.CollectionChanged -= OnRepliesChanged;
        thread.PropertyChanged -= OnThreadPropertyChanged;
        observedThread = null;
    }

    /// <summary>解除 root 与线程订阅；宿主收起时一定会调，幂等。</summary>
    public void Detach()
    {
        DetachThread();
        Thread = null;
        if (observedRoot is not null) observedRoot.PropertyChanged -= OnRootPropertyChanged;
        observedRoot = null;
        listScroller = null;
        Items = null;
        moving = false;
        resizing = false;
        EndInteraction();
    }

    private async void OnQuoteClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: MessageItemViewModel
            { CanJumpToReplyQuote: true, ReplyToMessageId: { } id } }
            || Thread is not { } thread || locatingQuote) return;

        args.Handled = true;
        var target = thread.FindReply(id);
        string? error = null;
        try
        {
            while (target is null && ReferenceEquals(Thread, thread)
                && thread.Replies.FirstOrDefault() is HistoryEdgeViewModel { HasMore: true } edge)
            {
                var first = thread.Replies.Skip(1).FirstOrDefault();
                locatingQuote = true;
                UpdateStatus();
                await edge.LoadOlderAsync();
                if (!ReferenceEquals(Thread, thread)) return;
                target = thread.FindReply(id);
                if (target is null && (edge.Error is not null || ReferenceEquals(thread.Replies.Skip(1).FirstOrDefault(), first)))
                {
                    error = edge.Error;
                    break;
                }
            }

            if (target is null)
                error ??= Loc.T("Conn.0004");
        }
        catch (OperationCanceledException) { return; }
        finally
        {
            locatingQuote = false;
            if (ReferenceEquals(Thread, thread))
            {
                UpdateStatus();
                if (error is not null) SetStatus(error);
            }
        }

        if (target is null || !ReferenceEquals(Thread, thread)) return;
        ReplyThreadPopupList.ScrollIntoView(target);
        ReplyThreadPopupList.UpdateLayout();
        if (ReplyThreadPopupList.ItemContainerGenerator.ContainerFromItem(target) is ListBoxItem row
            && row.Template.FindName("RowFocus", row) is Border destination)
            destination.Focus();
    }

    private void OnCloseClick(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        CloseRequested?.Invoke();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        CloseRequested?.Invoke();
    }
}

/// <summary>浮窗列表只放两类行：回复气泡与「加载更早」边缘按钮。</summary>
public sealed class ReplyThreadItemTemplateSelector : DataTemplateSelector
{
    public DataTemplate? MessageTemplate { get; set; }

    public DataTemplate? EdgeTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object? item, DependencyObject container) =>
        item is HistoryEdgeViewModel ? EdgeTemplate : MessageTemplate;
}
