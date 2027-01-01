using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using HarnessHub.Client.Views;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Backs the <c>HubWindow</c> style (Themes/Controls.xaml): secondary windows draw the same caption buttons as the main
/// window instead of the classic Windows title bar (2026-11-08 user: “有的窗口还会显示类似 Windows 那种经典窗口，改成和主会话一样的吧”).
/// Wires the caption buttons' <see cref="SystemCommands"/> and keeps a maximized window's content on the monitor
/// (without a system frame it overhangs by the resize border).
/// </summary>
public static class HubWindowChrome
{
    public static readonly DependencyProperty IsSeeThroughProperty = DependencyProperty.RegisterAttached(
        "IsSeeThrough", typeof(bool), typeof(HubWindowChrome), new PropertyMetadata(false));

    public static bool GetIsSeeThrough(DependencyObject target) => (bool)target.GetValue(IsSeeThroughProperty);
    public static void SetIsSeeThrough(DependencyObject target, bool value) => target.SetValue(IsSeeThroughProperty, value);

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(HubWindowChrome), new PropertyMetadata(false, OnIsEnabledChanged));

    // Independent windows can also be restored from their launch command when hosted without a taskbar entry.
    public static readonly DependencyProperty KeepMinimizeButtonProperty = DependencyProperty.RegisterAttached(
        "KeepMinimizeButton", typeof(bool), typeof(HubWindowChrome), new PropertyMetadata(false));

    public static bool GetKeepMinimizeButton(DependencyObject target) => (bool)target.GetValue(KeepMinimizeButtonProperty);
    public static void SetKeepMinimizeButton(DependencyObject target, bool value) => target.SetValue(KeepMinimizeButtonProperty, value);

    public static readonly DependencyProperty UseBackdropProperty = DependencyProperty.RegisterAttached(
        "UseBackdrop", typeof(bool), typeof(HubWindowChrome), new PropertyMetadata(true));

    /// <summary>Semantic vector icon for the shared secondary-window caption. Dialog hosts copy it from their content.</summary>
    public static readonly DependencyProperty TitleIconProperty = DependencyProperty.RegisterAttached(
        "TitleIcon", typeof(string), typeof(HubWindowChrome), new PropertyMetadata("Panel"));

    public static string GetTitleIcon(DependencyObject target) => (string)target.GetValue(TitleIconProperty);
    public static void SetTitleIcon(DependencyObject target, string value) => target.SetValue(TitleIconProperty, value);

    /// <summary>Optional compact monospace subtitle shown next to the window title in the shared caption bar.</summary>
    public static readonly DependencyProperty TitleSubtitleProperty = DependencyProperty.RegisterAttached(
        "TitleSubtitle", typeof(string), typeof(HubWindowChrome), new PropertyMetadata(null));

    public static string? GetTitleSubtitle(DependencyObject target) => (string?)target.GetValue(TitleSubtitleProperty);
    public static void SetTitleSubtitle(DependencyObject target, string? value) => target.SetValue(TitleSubtitleProperty, value);

    /// <summary>Padding the template puts around its content; non-zero only while maximized.</summary>
    public static readonly DependencyProperty FrameMarginProperty = DependencyProperty.RegisterAttached(
        "FrameMargin", typeof(Thickness), typeof(HubWindowChrome), new PropertyMetadata(new Thickness(0)));

    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

    public static bool GetUseBackdrop(DependencyObject target) => (bool)target.GetValue(UseBackdropProperty);

    public static void SetUseBackdrop(DependencyObject target, bool value) => target.SetValue(UseBackdropProperty, value);

    public static Thickness GetFrameMargin(DependencyObject target) => (Thickness)target.GetValue(FrameMarginProperty);

    public static void SetFrameMargin(DependencyObject target, Thickness value) => target.SetValue(FrameMarginProperty, value);

    // Use the bubbling event so an editor, menu or in-window popup can consume Escape first.
    internal static void EnableEscapeClose(Window window) => window.KeyDown += OnEscapeKeyDown;

    private static void OnEscapeKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
        args.Handled = true;
        if (!args.IsRepeat) ((Window)sender).Close();
    }

    private static void OnIsEnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Window window || args.NewValue is not true) return;
        window.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => window.Close()));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand,
            (_, _) => window.WindowState = WindowState.Minimized));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand,
            (_, _) => window.WindowState = WindowState.Maximized));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand,
            (_, _) => window.WindowState = WindowState.Normal));
        window.StateChanged += (_, _) => Fit(window);
        // Follow the window lifetime, not Loaded on a template that can be rebuilt by a palette change.
        window.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is not true || Motion.IsReduced || window.WindowState == WindowState.Minimized) return;
            window.ApplyTemplate();
            if (window.Template?.FindName("WindowBody", window) is UIElement body) Motion.EnterWindowBody(body);
        };
        window.SourceInitialized += (_, _) =>
        {
            Fit(window);
            WindowCorners.Apply(window);
            Appearance.AppearanceManager.ApplyCurrentBackdrop(window);
        };
        // WindowChrome with SizeToContent can leave the first frame measured for the old non-client area.
        window.ContentRendered += (_, _) =>
        {
            if (window.SizeToContent != SizeToContent.Manual) window.InvalidateMeasure();
        };
    }

    private static void Fit(Window window)
    {
        if (window.WindowState == WindowState.Minimized) return;
        MaximizedWindowFrame.UpdateLegacyGlassFrame(window);
        var margin = window.WindowState == WindowState.Maximized
                     && HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) is { } source
            ? MaximizedWindowFrame.Fit(source)
            : new Thickness(0);
        SetFrameMargin(window, margin);
    }
}
