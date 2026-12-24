using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Shared click-to-toggle popup for chat metrics and read-only turn records.</summary>
internal sealed class MetricPopupHost
{
    private readonly FrameworkElement owner;

    public MetricPopupHost(FrameworkElement owner)
    {
        this.owner = owner;
        owner.Unloaded += (_, _) => { Close(); DetachMetricHost(); };
        owner.DataContextChanged += (_, _) => Close();
        owner.IsVisibleChanged += (_, _) => { if (!owner.IsVisible) Close(); };
    }

    public Popup? Current => metricPopup;

    private Popup? metricPopup;
    private FrameworkElement? metricAnchor;
    private bool closingMetricPopup;
    private bool metricDismissedByPress;
    private FrameworkElement? metricDismissedAnchor;
    private FrameworkElement? metricHost;
    private MouseButtonEventHandler? metricHostUp;
    private MouseButtonEventHandler? metricHostDown;
    private KeyEventHandler? metricHostKeyDown;

    /// <summary>
    /// 状态栏徽标的点击浮窗（2026-12-13 Exia：“这些状态栏不要使用悬浮提示了……改为一种 popup 点击提示，增加对应的图标等富文本，排列整齐”）。
    /// 悬浮只留一行用途说明；详情在这里按「图标 · 名称 · 值」三列对齐，空值不占行。
    /// 浮窗等这次按下结束才打开：按下途中会话列表会先拿走、再释放鼠标捕获，浮窗此时打开就拿不到捕获，
    /// 点击外部收起会失效。StaysOpen=False 的浮窗被同一次按下收起后，这次点击仍会交给徽标，所以再点同一个徽标是收起而不是立刻重开。
    /// </summary>
    public void Open(object sender, RoutedEventArgs args, string icon, string title,
        IReadOnlyList<(string Icon, string Label, string Value)> rows, FrameworkElement? records = null, bool history = false)
    {
        if (sender is not FrameworkElement anchor) return;
        args.Handled = true;

        // 这次按下先把浮窗收起、又落到同一个徽标上：保持收起，不重开。
        if (metricDismissedByPress && ReferenceEquals(metricDismissedAnchor, anchor))
        {
            metricDismissedByPress = false;
            metricDismissedAnchor = null;
            return;
        }

        // 浮窗还开着：这次点击是收起。
        if (ReferenceEquals(metricAnchor, anchor) && metricPopup is { IsOpen: true })
        {
            Close();
            return;
        }

        Close();
        var popup = new MetricPopup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = history ? PopupAnimation.None : PopupAnimation.Fade,
            Child = BuildMetricCard(icon, title, rows, records, history)
        };
        if (history)
        {
            // Keep the card within the avatar view even for the last icon in a narrow row.
            var origin = anchor.TranslatePoint(new Point(), owner).X;
            popup.Placement = PlacementMode.Custom;
            popup.VerticalOffset = 0;
            popup.CustomPopupPlacementCallback = (size, target, _) =>
            {
                var space = Math.Max(0, owner.ActualWidth - size.Width);
                var inset = Math.Min(14, space / 2);
                var left = Math.Clamp(origin, inset, space - inset) - origin;
                return [
                    new CustomPopupPlacement(new Point(left, target.Height + 4), PopupPrimaryAxis.Horizontal),
                    new CustomPopupPlacement(new Point(left, -size.Height - 4), PopupPrimaryAxis.Horizontal)
                ];
            };
            popup.Child.PreviewKeyDown += OnMetricHostPreviewKeyDown;
            popup.Opened += (_, _) =>
            {
                if (ReferenceEquals(metricPopup, popup) && popup.Child is Border { Child: ScrollViewer scroll })
                    scroll.Focus();
            };
        }
        popup.Dismissed += () =>
        {
            // 不是我们自己收起的：记下是哪个徽标的浮窗，等这次按下结束再清（Closed 要等淡出动画）。
            if (closingMetricPopup || !ReferenceEquals(metricPopup, popup)) return;
            metricDismissedByPress = true;
            metricDismissedAnchor = anchor;
        };
        popup.Closed += (_, _) =>
        {
            // 只认自己还持有的那个浮窗；切换或收起时已经记过账的关闭不再覆盖。
            if (!ReferenceEquals(metricPopup, popup)) return;
            ClearAnchor();
        };
        metricPopup = popup;
        metricAnchor = anchor;
        anchor.IsVisibleChanged += OnAnchorChanged;
        anchor.DataContextChanged += OnAnchorChanged;
        anchor.Unloaded += OnAnchorUnloaded;
        AttachMetricHost();
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (ReferenceEquals(metricPopup, popup)) popup.IsOpen = true;
        });
    }

    private void OnAnchorChanged(object sender, DependencyPropertyChangedEventArgs args) => AnchorRemoved();
    private void OnAnchorUnloaded(object sender, RoutedEventArgs args) => AnchorRemoved();

    private void AnchorRemoved()
    {
        // A translated or recycled item has no stable trigger to return focus to.
        if (metricPopup?.Child?.IsKeyboardFocusWithin == true && owner.IsVisible && owner.Focusable)
            owner.Focus();
        Close();
    }

    private void ClearAnchor()
    {
        if (metricAnchor is { } anchor)
        {
            anchor.IsVisibleChanged -= OnAnchorChanged;
            anchor.DataContextChanged -= OnAnchorChanged;
            anchor.Unloaded -= OnAnchorUnloaded;
        }
        metricPopup = null;
        metricAnchor = null;
    }

    public void Close()
    {
        var popup = metricPopup;
        if (popup?.Child?.IsKeyboardFocusWithin == true && metricAnchor is { IsVisible: true } anchor)
            anchor.Focus();
        ClearAnchor();
        if (popup is not { IsOpen: true }) return;
        closingMetricPopup = true;
        popup.IsOpen = false;
        closingMetricPopup = false;
    }

    private void AttachMetricHost()
    {
        FrameworkElement host = Window.GetWindow(owner) ?? owner;
        if (ReferenceEquals(host, metricHost)) return;
        DetachMetricHost();
        metricHost = host;
        metricHostUp = OnMetricHostMouseUp;
        metricHostDown = OnMetricHostMouseDown;
        metricHostKeyDown = OnMetricHostPreviewKeyDown;
        host.AddHandler(UIElement.MouseLeftButtonUpEvent, metricHostUp, true);
        host.AddHandler(UIElement.MouseLeftButtonDownEvent, metricHostDown, true);
        host.AddHandler(UIElement.PreviewKeyDownEvent, metricHostKeyDown, true);
        if (host is Window window) window.Deactivated += OnMetricHostDeactivated;
    }

    private void DetachMetricHost()
    {
        if (metricHost is not { } host) return;
        if (metricHostUp is { } up) host.RemoveHandler(UIElement.MouseLeftButtonUpEvent, up);
        if (metricHostDown is { } down) host.RemoveHandler(UIElement.MouseLeftButtonDownEvent, down);
        if (metricHostKeyDown is { } keyDown) host.RemoveHandler(UIElement.PreviewKeyDownEvent, keyDown);
        if (host is Window window) window.Deactivated -= OnMetricHostDeactivated;
        metricHost = null;
        metricHostUp = null;
        metricHostDown = null;
        metricHostKeyDown = null;
    }

    private void OnMetricHostDeactivated(object? sender, EventArgs args) => Close();

    private void OnMetricHostPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && DismissAndFocus()) args.Handled = true;
    }

    public bool DismissAndFocus()
    {
        if (metricPopup is not { IsOpen: true }) return false;
        metricAnchor?.Focus();
        Close();
        return true;
    }

    /// <summary>这次按下结束：之后落到徽标上的点击是新的一次按下。</summary>
    private void OnMetricHostMouseUp(object sender, MouseButtonEventArgs args)
    {
        metricDismissedByPress = false;
        metricDismissedAnchor = null;
    }

    /// <summary>浮窗被这次按下收起、但按下不在那个徽标上：之后的点击不算同一次按下。</summary>
    private void OnMetricHostMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (metricDismissedAnchor is not { } anchor || IsWithin(args.OriginalSource, anchor)) return;
        metricDismissedByPress = false;
        metricDismissedAnchor = null;
    }

    private static bool IsWithin(object? source, DependencyObject ancestor)
    {
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ancestor)) return true;
        }

        return false;
    }

    /// <summary>浮窗：IsOpen 变成 false 的那一刻同步通知（Closed 要等淡出动画才触发）。</summary>
    private sealed class MetricPopup : Popup
    {
        public event Action? Dismissed;

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsOpenProperty && e.NewValue is false) Dismissed?.Invoke();
        }
    }

    private static Border BuildMetricCard(string icon, string title, IReadOnlyList<(string Icon, string Label, string Value)> rows,
        FrameworkElement? records, bool history)
    {
        var grid = new Grid { MinWidth = history ? 250 : 220, MaxWidth = history ? 294 : 320 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleIcon = new HubIcon { Kind = icon, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, history ? 6 : 0) };
        Grid.SetColumn(titleIcon, 0);
        var titleText = new TextBlock
        {
            Text = title, FontSize = history ? 14 : 12.5, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 1);
        Grid.SetColumnSpan(titleText, 2);
        grid.Children.Add(titleIcon);
        grid.Children.Add(titleText);

        var row = 1;
        foreach (var (rowIcon, label, value) in rows)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var glyph = new HubIcon { Kind = rowIcon, Width = 13, Height = 13, Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetRow(glyph, row);
            Grid.SetColumn(glyph, 0);
            var name = new TextBlock { Text = label, FontSize = history ? 13.5 : 12, Margin = new Thickness(6, 1, 12, 0), VerticalAlignment = VerticalAlignment.Top };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
            Grid.SetRow(name, row);
            Grid.SetColumn(name, 1);
            var text = new TextBlock { Text = value, FontSize = history ? 13.5 : 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 2);
            grid.Children.Add(glyph);
            grid.Children.Add(name);
            grid.Children.Add(text);
            row++;
        }

        if (records is not null)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(records, row);
            Grid.SetColumnSpan(records, 3);
            grid.Children.Add(records);
        }
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10, 12, 10), BorderThickness = new Thickness(1), Child = history ? null : grid };
        if (history)
        {
            var scroll = new ScrollViewer
            {
                Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 300
            };
            scroll.SetResourceReference(FrameworkElement.StyleProperty, "DialogScrollViewer");
            card.Child = scroll;
            scroll.Focusable = true;
            scroll.FocusVisualStyle = null;
            card.Width = 312;
            card.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.Text");
            System.Windows.Automation.AutomationProperties.SetName(card, title);
        }
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        card.SetResourceReference(UIElement.EffectProperty, "Effect.Floating");
        return card;
    }
}
