using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Controls;

/// <summary>
/// A friend's picture (or gradient with the initial when there is none) and an optional connection
/// dot. The dot's shape differs per state and <see cref="ConnectionText"/> is its tooltip and help
/// text, so the state never depends on color alone.
/// </summary>
public sealed class Avatar : Control
{
    public static readonly DependencyProperty InitialProperty = DependencyProperty.Register(
        nameof(Initial), typeof(string), typeof(Avatar), new FrameworkPropertyMetadata(string.Empty));

    public static readonly DependencyProperty StartColorProperty = DependencyProperty.Register(
        nameof(StartColor), typeof(Color), typeof(Avatar), new FrameworkPropertyMetadata(Colors.LightSeaGreen));

    public static readonly DependencyProperty EndColorProperty = DependencyProperty.Register(
        nameof(EndColor), typeof(Color), typeof(Avatar), new FrameworkPropertyMetadata(Colors.SkyBlue));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(Avatar), new FrameworkPropertyMetadata(40d));

    public static readonly DependencyProperty ImageSourceProperty = DependencyProperty.Register(
        nameof(ImageSource), typeof(ImageSource), typeof(Avatar), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty ConnectionProperty = DependencyProperty.Register(
        nameof(Connection), typeof(ConnectionState?), typeof(Avatar), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty ConnectionTextProperty = DependencyProperty.Register(
        nameof(ConnectionText), typeof(string), typeof(Avatar), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty HasPendingModelSwitchProperty = DependencyProperty.Register(
        nameof(HasPendingModelSwitch), typeof(bool), typeof(Avatar), new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsSquareProperty = DependencyProperty.Register(
        nameof(IsSquare), typeof(bool), typeof(Avatar), new FrameworkPropertyMetadata(false));

    static Avatar()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(Avatar), new FrameworkPropertyMetadata(typeof(Avatar)));
        FocusableProperty.OverrideMetadata(typeof(Avatar), new FrameworkPropertyMetadata(false));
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

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    /// <summary>The friend's picture; null shows the gradient and initial.</summary>
    public ImageSource? ImageSource
    {
        get => (ImageSource?)GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    /// <summary>Connection dot; null draws none.</summary>
    public ConnectionState? Connection
    {
        get => (ConnectionState?)GetValue(ConnectionProperty);
        set => SetValue(ConnectionProperty, value);
    }

    /// <summary>The dot's state in words (tooltip and UI Automation help text).</summary>
    public string? ConnectionText
    {
        get => (string?)GetValue(ConnectionTextProperty);
        set => SetValue(ConnectionTextProperty, value);
    }

    /// <summary>True when a model switch is scheduled to apply once the friend is completely idle.</summary>
    public bool HasPendingModelSwitch
    {
        get => (bool)GetValue(HasPendingModelSwitchProperty);
        set => SetValue(HasPendingModelSwitchProperty, value);
    }

    public bool IsSquare
    {
        get => (bool)GetValue(IsSquareProperty);
        set => SetValue(IsSquareProperty, value);
    }
}
