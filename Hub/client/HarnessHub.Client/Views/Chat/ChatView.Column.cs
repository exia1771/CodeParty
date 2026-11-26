using System.Windows;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The timeline and composer share a centered column. The wider activity band uses the same window reference
/// before optional sidebars, with its own width target.
/// </summary>
public partial class ChatView
{
    // Kept as the narrow-window baseline; the normal target comes from the window ratio rather than a fixed minimum.
    public const double ColumnPreferredWidth = ShellLayout.ChatColumnMinWidth, ColumnMinWidth = ShellLayout.ChatColumnMinWidth, ColumnGutter = ShellLayout.ChatColumnGutter;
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

    /// <summary>Shared width of the timeline items and the composer (DIPs).</summary>
    public double ChatColumnWidth
    {
        get => (double)GetValue(ColumnWidthProperty);
        private set => SetValue(ColumnWidthProperty, value);
    }

    public static readonly DependencyProperty ActivityWidthProperty = DependencyProperty.Register(
        nameof(ActivityWidth), typeof(double), typeof(ChatView), new PropertyMetadata(ActivityMinWidth));

    /// <summary>Width of the activity pill group above the composer (DIPs); stable while the window keeps its size.</summary>
    public double ActivityWidth
    {
        get => (double)GetValue(ActivityWidthProperty);
        private set => SetValue(ActivityWidthProperty, value);
    }

    /// <summary>The column for a reading area <paramref name="area"/> DIPs wide.</summary>
    public static double ColumnFor(double area) => ColumnFor(area, area);

    /// <summary>The reference area is the window's chat space before optional sidebars, so toggles cannot change its target.</summary>
    public static double ColumnFor(double area, double referenceArea)
    {
        if (!double.IsFinite(area) || area <= 0) return ColumnMinWidth;
        return WidthWithinGutters(area, ShellLayout.PreferredColumnWidth(referenceArea));
    }

    private static double WidthWithinGutters(double area, double preferred) =>
        Math.Floor(Math.Min(Math.Max(0, area - 2 * ColumnGutter), preferred));

    /// <summary>The pill group's width for a reading area <paramref name="area"/> DIPs wide and its band target.</summary>
    public static double ActivityFor(double area, double column)
    {
        if (double.IsNaN(area) || area <= 0) return Math.Min(column, ActivityMinWidth);
        // A single pill still needs readable metrics beside its avatar. Very narrow columns may
        // lend the band up to 30% extra width, bounded by the reading area.
        var band = column < 330 ? Math.Min(330, column * 1.3) : column;
        return Math.Floor(Math.Max(0, Math.Min(area - 24, band)));
    }

    private void InitializeChatColumn()
    {
        MessageHistory.SizeChanged += (_, _) => UpdateChatColumn();
        Loaded += (_, _) => UpdateChatColumn();
    }

    private void UpdateChatColumn()
    {
        var area = MessageHistory.ActualWidth;
        if (area <= 0) return;
        var owner = Window.GetWindow(this);
        var referenceArea = owner?.Content is FrameworkElement content && content.ActualWidth > 0 ? content.ActualWidth : area;
        if (owner is MainWindow main && main.FindName("Root") is FrameworkElement shellRoot)
            referenceArea = Math.Max(0, shellRoot.ActualWidth - ShellLayout.RailCollapsedWidth);
        var column = ColumnFor(area, referenceArea);
        if (Math.Abs(column - ChatColumnWidth) >= 0.5) ChatColumnWidth = column;
        var activity = ActivityFor(area, WidthWithinGutters(area, ShellLayout.PreferredActivityWidth(referenceArea)));
        if (Math.Abs(activity - ActivityWidth) >= 0.5) ActivityWidth = activity;
        UpdateActivityCapacity();
    }

    /// <summary>The draft always occupies its own full-width row; tools stay below it.</summary>
    public bool IsComposerSingleLine => false;
}
