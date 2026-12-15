using System.Windows;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The chat stream and shared composer align to a centered reading column that leaves room for navigation,
/// adapting gracefully down to narrow 420 DIP windows without horizontal clipping.
/// </summary>
public partial class ChatView
{
    public const double ColumnPreferredWidth = ShellLayout.ChatColumnMaxWidth;
    public const double ColumnMinWidth = ShellLayout.ChatColumnMinWidth;
    public const double ColumnMaxWidth = ShellLayout.ChatColumnMaxWidth;
    public const double ColumnGutter = ShellLayout.ChatColumnGutter;
    public const double ActivityMinWidth = 300;

    /// <summary>
    /// Inherited down the visual tree, so timeline templates read it from themselves (<c>RelativeSource Self</c>). Cached history
    /// lists of other conversations are detached from the view; an ancestor binding there would fail, an inherited value does not.
    /// </summary>
    public static readonly DependencyProperty ColumnWidthProperty = DependencyProperty.RegisterAttached(
        "ColumnWidth", typeof(double), typeof(ChatView),
        new FrameworkPropertyMetadata(ColumnMinWidth, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetColumnWidth(DependencyObject element) => (double)element.GetValue(ColumnWidthProperty);
    public static void SetColumnWidth(DependencyObject element, double value) => element.SetValue(ColumnWidthProperty, value);

    /// <summary>Shared width of the chat stream items and the composer (DIPs).</summary>
    public double ChatColumnWidth
    {
        get => (double)GetValue(ColumnWidthProperty);
        private set => SetValue(ColumnWidthProperty, value);
    }

    public static readonly DependencyProperty ActivityWidthProperty = DependencyProperty.Register(
        nameof(ActivityWidth), typeof(double), typeof(ChatView), new PropertyMetadata(ActivityMinWidth));

    /// <summary>Width of composer status notices above the input card (DIPs).</summary>
    public double ActivityWidth
    {
        get => (double)GetValue(ActivityWidthProperty);
        private set => SetValue(ActivityWidthProperty, value);
    }

    /// <summary>The reading column width for an available chat area <paramref name="area"/> DIPs wide.</summary>
    public static double ColumnFor(double area) => ColumnFor(area, area);

    /// <summary>Computes the centered reading column with a 1080 DIP maximum.</summary>
    public static double ColumnFor(double area, double referenceArea)
    {
        if (!double.IsFinite(area) || area <= 0) return ColumnMinWidth;
        var gutter = area >= ChatNavigator.MinimumVisibleAreaWidth ? ChatNavigator.ReadingColumnGutter : ColumnGutter;
        var inner = Math.Max(0, area - 2 * gutter);
        return Math.Floor(Math.Min(ColumnMaxWidth, inner));
    }

    /// <summary>Compat helper kept for layout utilities.</summary>
    public static double ActivityFor(double area, double column)
    {
        if (double.IsNaN(area) || area <= 0) return Math.Min(column, ActivityMinWidth);
        return Math.Floor(Math.Max(0, Math.Min(area - 24, column)));
    }

    private void InitializeChatColumn()
    {
        ReadingArea.SizeChanged += (_, _) => UpdateChatColumn();
        MessageHistory.SizeChanged += (_, _) => UpdateChatColumn();
        Loaded += (_, _) => UpdateChatColumn();
    }

    private void UpdateChatColumn()
    {
        var area = ReadingArea.ActualWidth > 0 ? ReadingArea.ActualWidth : MessageHistory.ActualWidth;
        if (area <= 0) return;
        var column = ColumnFor(area, area);
        if (Math.Abs(column - ChatColumnWidth) >= 0.5) ChatColumnWidth = column;
        if (Math.Abs(column - ActivityWidth) >= 0.5) ActivityWidth = column;
        if (Navigator is not null)
        {
            var showsNavigator = area >= ChatNavigator.MinimumVisibleAreaWidth;
            Navigator.Opacity = showsNavigator ? 1 : 0;
            Navigator.IsHitTestVisible = showsNavigator;
        }
        UpdateActivityCapacity();
        UpdateTraceShadeLayout();
    }

    /// <summary>The draft always occupies its own full-width row; tools stay below it.</summary>
    public bool IsComposerSingleLine => false;
}
