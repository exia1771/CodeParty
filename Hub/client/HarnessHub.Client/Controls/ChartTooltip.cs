using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>Semantic color swatch role for structured chart tooltip legend items.</summary>
public enum ChartSwatchRole
{
    None,
    Input,
    Output,
    AccentStrong,
    Accent,
    Cost,
    CacheRead,
    Neutral,
    Warning,
    HeatmapEmpty,
    HeatmapLevel1,
    HeatmapLevel2,
    HeatmapLevel3,
    HeatmapLevel4
}

/// <summary>One legend + value row rendered inside a chart hover tooltip card.</summary>
public sealed record ChartTooltipEntry(
    string Label,
    string Value,
    ChartSwatchRole Swatch = ChartSwatchRole.None,
    string? Detail = null,
    bool IsMuted = false,
    bool IsEmphasized = false,
    Brush? CustomBrush = null);

/// <summary>Structured tooltip content (title, optional status badge, legend-keyed values, optional footer).</summary>
public sealed record ChartTooltipModel(
    string Title,
    string? Badge,
    IReadOnlyList<ChartTooltipEntry> Entries,
    string? Footer = null,
    bool IsWarningBadge = false);

/// <summary>Preferred tooltip placement relative to the hovered chart anchor.</summary>
public enum ChartTooltipPlacement
{
    /// <summary>Prefer above the hovered element (flipping below or sideways if needed).</summary>
    PreferAbove,
    /// <summary>Prefer left/right beside the hovered vertical guide.</summary>
    PreferSide,

    /// <summary>Keep clear of the entire element, even when a side would not fit.</summary>
    OutsideElement
}

/// <summary>Bubbling routed event payload emitted by charts when mouse hover changes.</summary>
public sealed class ChartHoverEventArgs(
    RoutedEvent routedEvent,
    object source,
    ChartTooltipModel? tooltip,
    Point anchor,
    UIElement anchorElement,
    ChartTooltipPlacement placement = ChartTooltipPlacement.PreferAbove) : RoutedEventArgs(routedEvent, source)
{
    public ChartTooltipModel? Tooltip { get; } = tooltip;
    public Point Anchor { get; } = anchor;
    public UIElement AnchorElement { get; } = anchorElement;
    public ChartTooltipPlacement Placement { get; } = placement;
}

/// <summary>Attached hover coordination between Usage Dashboard charts and the window-level tooltip overlay.</summary>
public static class ChartHover
{
    public static readonly RoutedEvent HoverChangedEvent = EventManager.RegisterRoutedEvent(
        "HoverChanged",
        RoutingStrategy.Bubble,
        typeof(EventHandler<ChartHoverEventArgs>),
        typeof(ChartHover));

    public static readonly DependencyProperty IsOverlayHostProperty = DependencyProperty.RegisterAttached(
        "IsOverlayHost",
        typeof(bool),
        typeof(ChartHover),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static void SetIsOverlayHost(DependencyObject element, bool value) =>
        element.SetValue(IsOverlayHostProperty, value);

    public static bool GetIsOverlayHost(DependencyObject element) =>
        (bool)element.GetValue(IsOverlayHostProperty);

    public static void AddHoverChangedHandler(DependencyObject element, EventHandler<ChartHoverEventArgs> handler)
    {
        if (element is UIElement ui)
            ui.AddHandler(HoverChangedEvent, handler);
    }

    public static void RemoveHoverChangedHandler(DependencyObject element, EventHandler<ChartHoverEventArgs> handler)
    {
        if (element is UIElement ui)
            ui.RemoveHandler(HoverChangedEvent, handler);
    }

    public static void RaiseHover(
        UIElement source,
        ChartTooltipModel? tooltip,
        Point localAnchor,
        ChartTooltipPlacement placement = ChartTooltipPlacement.PreferAbove)
    {
        source.RaiseEvent(new ChartHoverEventArgs(HoverChangedEvent, source, tooltip, localAnchor, source, placement));
    }

    public static ChartTooltipModel FromPlainText(string title, string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
            return new ChartTooltipModel(title, null, []);

        var lines = plainText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return new ChartTooltipModel(title, null, []);

        var header = lines[0];
        var entries = new List<ChartTooltipEntry>();
        for (var i = 1; i < lines.Length; i++)
            entries.Add(new ChartTooltipEntry(string.Empty, lines[i]));
        return new ChartTooltipModel(header, null, entries);
    }
}

/// <summary>
/// Non-hit-tested, theme-aware floating tooltip card hosted on a top-level Canvas inside UsageDashboardWindow.
/// Renders color legend swatches, aligned numerical values, percentages, and optional footer notes with
/// smart edge-clamping and anti-cursor-occlusion placement.
/// </summary>
public sealed class ChartTooltipOverlay : Border
{
    private readonly StackPanel rootStack;
    private readonly Grid headerGrid;
    private readonly TextBlock titleText;
    private readonly Border badgeBorder;
    private readonly TextBlock badgeText;
    private readonly Border headerDivider;
    private readonly Grid entriesGrid;
    private readonly Border footerBorder;
    private readonly TextBlock footerText;

    public ChartTooltipOverlay()
    {
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(11, 8, 11, 8);
        MinWidth = 176;
        MaxWidth = 316;
        SnapsToDevicePixels = true;

        SetResourceReference(BackgroundProperty, "Brush.Tip");
        SetResourceReference(BorderBrushProperty, "Brush.BorderStrong");
        SetResourceReference(EffectProperty, "Effect.Raised");

        rootStack = new StackPanel();

        // Header: bold title + optional compact status/share badge.
        headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        titleText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Tip.Text");
        titleText.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Ui");
        Grid.SetColumn(titleText, 0);
        headerGrid.Children.Add(titleText);

        badgeText = new TextBlock
        {
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        badgeBorder = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(8, 0, 0, 0),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 1);
        headerGrid.Children.Add(badgeBorder);
        rootStack.Children.Add(headerGrid);

        headerDivider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 6, 0, 6),
            Opacity = 0.7
        };
        headerDivider.SetResourceReference(BackgroundProperty, "Brush.Border");
        rootStack.Children.Add(headerDivider);

        entriesGrid = new Grid();
        entriesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        entriesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 14 });
        entriesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rootStack.Children.Add(entriesGrid);

        footerText = new TextBlock
        {
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 15
        };
        footerText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSubtle");
        footerText.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Ui");

        footerBorder = new Border
        {
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(0, 5, 0, 0),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footerText
        };
        footerBorder.SetResourceReference(BorderBrushProperty, "Brush.Border");
        rootStack.Children.Add(footerBorder);

        Child = rootStack;
    }

    public ChartTooltipModel? ActiveModel { get; private set; }
    public UIElement? ActiveSource { get; private set; }
    public bool IsShowing => Visibility == Visibility.Visible && ActiveModel is not null;

    public void Show(
        ChartTooltipModel model,
        UIElement anchorElement,
        Point localAnchor,
        UIElement overlayHost,
        double topSafeMargin,
        ChartTooltipPlacement placement = ChartTooltipPlacement.PreferAbove)
    {
        if (!ReferenceEquals(ActiveModel, model))
        {
            ApplyModel(model);
            ActiveModel = model;
            InvalidateMeasure();
        }
        ActiveSource = anchorElement;
        Visibility = Visibility.Visible;
        if (UsageTrendChart.IsHighContrastActive(this))
        {
            if (Effect is not null) ClearValue(EffectProperty);
        }
        else if (Effect is null)
            SetResourceReference(EffectProperty, "Effect.Raised");

        if (!IsMeasureValid) Measure(new Size(MaxWidth, double.PositiveInfinity));
        var cardW = DesiredSize.Width;
        var cardH = DesiredSize.Height;

        var hostSize = overlayHost.RenderSize;
        if (hostSize.Width <= 1 || hostSize.Height <= 1) return;

        Point anchorInHost;
        try
        {
            anchorInHost = anchorElement.TranslatePoint(localAnchor, overlayHost);
        }
        catch (InvalidOperationException)
        {
            Hide();
            return;
        }

        const double edgePad = 10d;
        var minTop = Math.Max(edgePad, topSafeMargin);
        var maxLeft = Math.Max(edgePad, hostSize.Width - cardW - edgePad);
        var maxTop = Math.Max(minTop, hostSize.Height - cardH - edgePad);

        double left;
        double top;
        if (placement is ChartTooltipPlacement.PreferSide or ChartTooltipPlacement.OutsideElement)
        {
            const double sideGap = 18d;
            var keepElementClear = placement == ChartTooltipPlacement.OutsideElement;
            var leftEdge = keepElementClear ? anchorInHost.X - localAnchor.X : anchorInHost.X;
            var rightEdge = keepElementClear ? leftEdge + anchorElement.RenderSize.Width : anchorInHost.X;
            var canFitLeft = leftEdge - sideGap - cardW >= edgePad;
            var canFitRight = rightEdge + sideGap + cardW <= hostSize.Width - edgePad;
            top = Math.Clamp(anchorInHost.Y - cardH / 2d, minTop, maxTop);
            if (anchorInHost.X >= hostSize.Width * 0.48 && canFitLeft)
                left = leftEdge - sideGap - cardW;
            else if (canFitRight)
                left = rightEdge + sideGap;
            else if (canFitLeft)
                left = leftEdge - sideGap - cardW;
            else
            {
                left = Math.Clamp(anchorInHost.X - cardW / 2d, edgePad, maxLeft);
                if (keepElementClear)
                {
                    var elementTop = anchorInHost.Y - localAnchor.Y;
                    var above = elementTop - cardH - sideGap;
                    var below = elementTop + anchorElement.RenderSize.Height + sideGap;
                    top = Math.Clamp(above >= minTop ? above : below, minTop, maxTop);
                }
            }
        }
        else
        {
            // Prefer placing above the hovered point so large mouse cursors never obscure the text.
            left = Math.Clamp(anchorInHost.X - cardW / 2d, edgePad, maxLeft);
            top = anchorInHost.Y - cardH - 14d;
            if (top < minTop)
            {
                // Flip below with generous clearance for large pointers.
                var belowTop = anchorInHost.Y + 26d;
                if (belowTop + cardH <= hostSize.Height - edgePad)
                {
                    top = belowTop;
                }
                else
                {
                    var rightLeft = anchorInHost.X + 20d;
                    var leftLeft = anchorInHost.X - cardW - 18d;
                    left = rightLeft + cardW <= hostSize.Width - edgePad
                        ? rightLeft
                        : Math.Max(edgePad, leftLeft);
                    top = Math.Clamp(anchorInHost.Y - cardH / 2d, minTop, maxTop);
                }
            }
            else
            {
                top = Math.Clamp(top, minTop, maxTop);
            }
        }

        Canvas.SetLeft(this, Math.Round(left));
        Canvas.SetTop(this, Math.Round(top));
    }

    public void Hide(UIElement? onlyIfSource = null)
    {
        if (onlyIfSource is not null && !ReferenceEquals(ActiveSource, onlyIfSource))
            return;
        ActiveModel = null;
        ActiveSource = null;
        Visibility = Visibility.Collapsed;
    }

    private void ApplyModel(ChartTooltipModel model)
    {
        titleText.Text = model.Title;

        if (!string.IsNullOrWhiteSpace(model.Badge))
        {
            badgeText.Text = model.Badge;
            badgeBorder.Visibility = Visibility.Visible;
            if (model.IsWarningBadge)
            {
                badgeBorder.SetResourceReference(BackgroundProperty, "Brush.WarningSoft");
                badgeBorder.SetResourceReference(BorderBrushProperty, "Brush.Warning");
                badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Warning");
            }
            else
            {
                badgeBorder.SetResourceReference(BackgroundProperty, "Brush.Surface.Sunken");
                badgeBorder.SetResourceReference(BorderBrushProperty, "Brush.Border");
                badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
            }
        }
        else
        {
            badgeBorder.Visibility = Visibility.Collapsed;
        }

        entriesGrid.Children.Clear();
        entriesGrid.RowDefinitions.Clear();
        headerDivider.Visibility = model.Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        for (var i = 0; i < model.Entries.Count; i++)
        {
            var entry = model.Entries[i];
            entriesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var rowMargin = i == 0 ? new Thickness(0) : new Thickness(0, 4, 0, 0);

            var leftPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = rowMargin
            };

            if (entry.Swatch != ChartSwatchRole.None || entry.CustomBrush is not null)
                leftPanel.Children.Add(CreateSwatch(entry.Swatch, entry.CustomBrush));

            if (!string.IsNullOrEmpty(entry.Label))
            {
                var labelBlock = new TextBlock
                {
                    Text = entry.Label,
                    FontSize = 11.5,
                    FontWeight = entry.IsEmphasized ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                labelBlock.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Ui");
                labelBlock.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    entry.IsEmphasized ? "Brush.Tip.Text" : "Brush.TextMuted");
                leftPanel.Children.Add(labelBlock);
            }

            Grid.SetRow(leftPanel, i);
            Grid.SetColumn(leftPanel, 0);
            entriesGrid.Children.Add(leftPanel);

            var rightPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = rowMargin
            };

            var valueBlock = new TextBlock
            {
                Text = entry.Value,
                FontSize = 12,
                FontWeight = entry.IsMuted ? FontWeights.Normal : FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            valueBlock.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Ui");
            valueBlock.SetResourceReference(
                TextBlock.ForegroundProperty,
                entry.IsMuted ? "Brush.TextSubtle" : "Brush.Tip.Text");
            rightPanel.Children.Add(valueBlock);

            if (!string.IsNullOrWhiteSpace(entry.Detail))
            {
                var detailBlock = new TextBlock
                {
                    Text = entry.Detail,
                    FontSize = 10.5,
                    Margin = new Thickness(5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                detailBlock.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Ui");
                detailBlock.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSubtle");
                rightPanel.Children.Add(detailBlock);
            }

            Grid.SetRow(rightPanel, i);
            Grid.SetColumn(rightPanel, 2);
            entriesGrid.Children.Add(rightPanel);
        }

        if (!string.IsNullOrWhiteSpace(model.Footer))
        {
            footerText.Text = model.Footer;
            footerBorder.Visibility = Visibility.Visible;
        }
        else
        {
            footerBorder.Visibility = Visibility.Collapsed;
        }
    }

    private static UIElement CreateSwatch(ChartSwatchRole role, Brush? customBrush)
    {
        if (role is ChartSwatchRole.HeatmapEmpty or ChartSwatchRole.HeatmapLevel1
            or ChartSwatchRole.HeatmapLevel2 or ChartSwatchRole.HeatmapLevel3 or ChartSwatchRole.HeatmapLevel4)
        {
            var outer = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(2.5),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            outer.SetResourceReference(BackgroundProperty, "Brush.Surface.Sunken");
            outer.SetResourceReference(BorderBrushProperty, "Brush.Border");
            var opacity = role switch
            {
                ChartSwatchRole.HeatmapLevel1 => 0.25,
                ChartSwatchRole.HeatmapLevel2 => 0.50,
                ChartSwatchRole.HeatmapLevel3 => 0.76,
                ChartSwatchRole.HeatmapLevel4 => 1.0,
                _ => 0.0
            };
            if (opacity > 0)
            {
                var inner = new Border
                {
                    CornerRadius = new CornerRadius(1.5),
                    Opacity = opacity
                };
                inner.SetResourceReference(BackgroundProperty, "Brush.AccentStrong");
                outer.Child = inner;
            }
            return outer;
        }

        var swatch = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(2.5),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        if (customBrush is not null)
        {
            swatch.Background = customBrush;
            return swatch;
        }

        var key = role switch
        {
            ChartSwatchRole.Input => "Brush.Usage.Input",
            ChartSwatchRole.Output => "Brush.Usage.Output",
            ChartSwatchRole.AccentStrong => "Brush.AccentStrong",
            ChartSwatchRole.Accent => "Brush.Accent",
            ChartSwatchRole.Cost => "Brush.Usage.CacheRead",
            ChartSwatchRole.CacheRead => "Brush.Usage.CacheRead",
            ChartSwatchRole.Warning => "Brush.Warning",
            _ => "Brush.TextMuted"
        };
        swatch.SetResourceReference(BackgroundProperty, key);
        return swatch;
    }
}
