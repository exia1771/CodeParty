using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

/// <summary>
/// A group's picture: the saved custom avatar when one is set and loaded, otherwise the montage of up to
/// four friends, otherwise the group-name initial. The whole control is clipped to a circle so no square
/// corner of a cell or a custom picture can leak out (2026-11-08).
/// </summary>
public sealed class GroupAvatar : Control
{
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(GroupAvatar), new FrameworkPropertyMetadata(40d, OnVisualChanged));

    /// <summary>Friends for the default montage (already sorted and capped by the view model).</summary>
    public static readonly DependencyProperty CellsProperty = DependencyProperty.Register(
        nameof(Cells), typeof(IReadOnlyList<GroupAvatarCell>), typeof(GroupAvatar), new FrameworkPropertyMetadata(null, OnVisualChanged));

    /// <summary>The custom picture; null keeps the montage (loading, unavailable, or no custom avatar).</summary>
    public static readonly DependencyProperty ImageSourceProperty = DependencyProperty.Register(
        nameof(ImageSource), typeof(ImageSource), typeof(GroupAvatar), new FrameworkPropertyMetadata(null, OnVisualChanged));

    public static readonly DependencyProperty InitialProperty = DependencyProperty.Register(
        nameof(Initial), typeof(string), typeof(GroupAvatar), new FrameworkPropertyMetadata(string.Empty, OnVisualChanged));

    public static readonly DependencyProperty StartColorProperty = DependencyProperty.Register(
        nameof(StartColor), typeof(Color), typeof(GroupAvatar), new FrameworkPropertyMetadata(Colors.LightSeaGreen));

    public static readonly DependencyProperty EndColorProperty = DependencyProperty.Register(
        nameof(EndColor), typeof(Color), typeof(GroupAvatar), new FrameworkPropertyMetadata(Colors.SkyBlue));

    static GroupAvatar()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(GroupAvatar), new FrameworkPropertyMetadata(typeof(GroupAvatar)));
        FocusableProperty.OverrideMetadata(typeof(GroupAvatar), new FrameworkPropertyMetadata(false));
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public IReadOnlyList<GroupAvatarCell>? Cells
    {
        get => (IReadOnlyList<GroupAvatarCell>?)GetValue(CellsProperty);
        set => SetValue(CellsProperty, value);
    }

    public ImageSource? ImageSource
    {
        get => (ImageSource?)GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    public string Initial
    {
        get => (string)GetValue(InitialProperty);
        set => SetValue(InitialProperty, value);
    }

    public Color StartColor
    {
        get => (Color)GetValue(StartColorProperty);
        set => SetValue(StartColorProperty, value);
    }

    public Color EndColor
    {
        get => (Color)GetValue(EndColorProperty);
        set => SetValue(EndColorProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        UpdateState();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateClip();
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((GroupAvatar)d).UpdateState();

    /// <summary>A single circle: cell corners and the custom picture's corners are cut off, never shown square.</summary>
    private void UpdateClip()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        Clip = width > 0 && height > 0
            ? new EllipseGeometry(new Point(width / 2, height / 2), width / 2, height / 2)
            : null;
    }

    private void UpdateState()
    {
        var hasImage = ImageSource is not null;
        var cells = Cells;
        var hasCells = !hasImage && cells is { Count: > 0 };
        Show("Disc", !hasImage);
        Show("CellsHost", hasCells);
        Show("Photo", hasImage);
        Show("InitialText", !hasImage && !hasCells);

        var name = hasCells
            ? Loc.T("Shell.0001") + string.Join("、", cells!.Select(cell => cell.AccessibleName))
            : string.IsNullOrEmpty(Initial) ? Loc.T("Shell.0002") : Loc.T("Shell.0001") + Initial;
        AutomationProperties.SetName(this, name);
    }

    private void Show(string part, bool visible)
    {
        if (GetTemplateChild(part) is UIElement element)
        {
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}

/// <summary>
/// Arranges the montage cells: one fills the circle, two sit left/right, three put the first on top and
/// the next two side by side below, four or more make a 2×2 grid (only the first four are supplied).
/// </summary>
public sealed class AvatarMontagePanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height;
        var cell = new Size(width / 2, height / 2);
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(cell);
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = finalSize.Width;
        var height = finalSize.Height;
        var count = InternalChildren.Count;
        var rects = count switch
        {
            1 => new[] { new Rect(0, 0, width, height) },
            2 => new[] { new Rect(0, 0, width / 2, height), new Rect(width / 2, 0, width / 2, height) },
            3 => new[]
            {
                new Rect(0, 0, width, height / 2),
                new Rect(0, height / 2, width / 2, height / 2),
                new Rect(width / 2, height / 2, width / 2, height / 2)
            },
            _ => new[]
            {
                new Rect(0, 0, width / 2, height / 2),
                new Rect(width / 2, 0, width / 2, height / 2),
                new Rect(0, height / 2, width / 2, height / 2),
                new Rect(width / 2, height / 2, width / 2, height / 2)
            }
        };

        for (var index = 0; index < count && index < rects.Length; index++)
        {
            InternalChildren[index].Arrange(rects[index]);
        }

        Clip = width > 0 && height > 0
            ? new EllipseGeometry(new Point(width / 2, height / 2), width / 2, height / 2)
            : null;
        return finalSize;
    }
}
