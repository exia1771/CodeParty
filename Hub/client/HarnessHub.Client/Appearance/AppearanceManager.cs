using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using HarnessHub.Client.Views;
using Microsoft.Win32;

namespace HarnessHub.Client.Appearance;

public enum ThemeChoice
{
    System,
    Light,
    Dark
}

/// <summary>
/// Applies theme, material and backdrop to the application resources and the main window.
/// Uses only public DWM attributes with OS capability checks; falls back to solid colors
/// when Mica is unavailable, transparency is turned off, or high contrast is on.
/// </summary>
public sealed class AppearanceManager
{
    private const string ThemeFolder = "pack://application:,,,/HarnessHub.Client;component/Themes/";
    private static readonly string[] SolidOverrides =
    [
        "Brush.Glass.Fill:Brush.Glass.FillSolid",
        "Brush.Glass.FillDense:Brush.Glass.FillSolid",
        "Brush.Glass.Stroke:Brush.Glass.StrokeSolid",
        "Brush.Surface.Reading:Brush.Surface.ReadingSolid",
        "Brush.Backdrop:Brush.BackdropSolid"
    ];

    // See-through glass: the window shows the DWM acrylic (blurred windows / wallpaper behind it). Every large
    // surface of the main window (window tint, docked panes, the conversation, its aurora) keeps only a thin
    // haze so the blur is plainly visible; cards get a bright rim and sheen like frosted glass. Message bubbles
    // and the composer stay mostly opaque, dialogs / hover cards / switch covers stay fully opaque.
    private static readonly string[] SeeThroughOverrides =
    [
        "Brush.Backdrop:Brush.Backdrop.SeeThrough",
        "Brush.Glass.Fill:Brush.Glass.Fill.SeeThrough",
        "Brush.Chat.Base:Brush.Chat.Base.SeeThrough",
        "Brush.Aurora:Brush.Aurora.SeeThrough",
        "Brush.Bubble.Other:Brush.Bubble.Other.SeeThrough",
        "Brush.Composer.Fill:Brush.Composer.Fill.SeeThrough",
        "Brush.Card.Rim:Brush.Card.Rim.SeeThrough",
        "Brush.Card.Sheen:Brush.Card.Sheen.SeeThrough",
        "Brush.Card.Underlay:Brush.Card.Underlay.SeeThrough",
        "Brush.Liquid.Panel:Brush.Liquid.Panel.SeeThrough",
        "Brush.Liquid.Floating:Brush.Liquid.Floating.SeeThrough",
        "Brush.Liquid.Rim:Brush.Liquid.Rim.SeeThrough",
        "Brush.Liquid.InnerRim:Brush.Liquid.InnerRim.SeeThrough",
        "Brush.Liquid.Sheen:Brush.Liquid.Sheen.SeeThrough",
        "Brush.Liquid.Lens:Brush.Liquid.Lens.SeeThrough",
        "Brush.Liquid.Caustic:Brush.Liquid.Caustic.SeeThrough",
        "Brush.Liquid.Row:Brush.Liquid.Row.SeeThrough",
        "Brush.Liquid.RowRim:Brush.Liquid.RowRim.SeeThrough",
        "Brush.Liquid.RowSheen:Brush.Liquid.RowSheen.SeeThrough",
        "Brush.Liquid.RowSlab:Brush.Liquid.RowSlab.SeeThrough",
        "Brush.Liquid.RowEdge:Brush.Liquid.RowEdge.SeeThrough",
        "Brush.Liquid.Track:Brush.Liquid.Track.SeeThrough",
        "Brush.Liquid.Gloss:Brush.Liquid.Gloss.SeeThrough",
        "Brush.Work.Bevel:Brush.Work.Bevel.SeeThrough",
        "Brush.Work.Sheen:Brush.Work.Sheen.SeeThrough"
    ];

    private static readonly Thickness GlassFrame = new(-1);

    private readonly Window window;
    private readonly Dictionary<string, ResourceDictionary> fluentThemes = [];
    private readonly Dictionary<(string Palette, bool Material, bool SeeThrough), ResourceDictionary> themeResources = [];
    private ResourceDictionary? overrides;
    private ResourceDictionary? implicitStyles;
    private (bool HighContrast, bool Dark, bool Material, bool SeeThrough)? appliedState;
    private static WeakReference<AppearanceManager>? current;
    private static readonly ConditionalWeakTable<Window, BackdropState> backdrops = new();
    private sealed class BackdropState
    {
        public bool SeeThrough;
        public bool HookAdded;
    }

    public AppearanceManager(Window window)
    {
        this.window = window;
    }

    /// <summary>Follow Windows changes to high contrast, dark mode and transparency while the window lives.</summary>
    public void Attach()
    {
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void Detach()
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(SystemParameters.HighContrast))
        {
            Reapply();
        }
    }

    // Dark mode and transparency toggles arrive as General (ImmersiveColorSet) preference changes.
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs eventArgs)
    {
        if (eventArgs.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            Reapply();
        }
    }

    private void Reapply() => window.Dispatcher.BeginInvoke(() => Apply(Theme, MaterialRequested, SeeThroughRequested));

    public ThemeChoice Theme { get; private set; } = ThemeChoice.System;

    public bool MaterialRequested { get; private set; } = true;

    /// <summary>True when glass and Mica are actually in effect after all fallbacks.</summary>
    public bool MaterialActive { get; private set; }

    public bool SeeThroughRequested { get; private set; }

    /// <summary>
    /// True when the main window shows the acrylic backdrop through translucent layers: requested,
    /// glass material active (so not high contrast, transparency on) and Windows 11 22H2+.
    /// </summary>
    public bool SeeThroughActive { get; private set; }

    public bool IsDark { get; private set; }

    public static bool IsMicaSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    /// <summary>Raised before resources are swapped, so views can hold their reading position.</summary>
    public event EventHandler? Applying;

    public event EventHandler? Applied;

    public void Apply(ThemeChoice theme, bool materialRequested, bool seeThroughRequested = false)
    {
        current = new(this);
        var materialRequestChanged = MaterialRequested != materialRequested || SeeThroughRequested != seeThroughRequested;
        Theme = theme;
        MaterialRequested = materialRequested;
        SeeThroughRequested = seeThroughRequested;
        var highContrast = SystemParameters.HighContrast;
        IsDark = !highContrast && (theme == ThemeChoice.Dark || (theme == ThemeChoice.System && SystemPrefersDark()));
        MaterialActive = materialRequested && !highContrast && SystemTransparencyEnabled();
        SeeThroughActive = seeThroughRequested && MaterialActive && IsMicaSupported;
        var state = (highContrast, IsDark, MaterialActive, SeeThroughActive);
        if (appliedState == state)
        {
            // The request can change while Windows keeps transparency disabled. Refresh the
            // settings explanation without invalidating any styles or disturbing chat scroll.
            if (materialRequestChanged) Applied?.Invoke(this, EventArgs.Empty);
            return;
        }

        Applying?.Invoke(this, EventArgs.Empty);
        // Prepare a complete theme before publishing it. Removing/adding each dictionary separately
        // makes every open window repeatedly fall back to the default theme and rebuild its styles.
        var fluentName = highContrast ? "Fluent.HC.xaml" : IsDark ? "Fluent.Dark.xaml" : "Fluent.Light.xaml";
        var paletteName = highContrast ? "Palette.HighContrast.xaml" : IsDark ? "Palette.Dark.xaml" : "Palette.Light.xaml";
        if (!themeResources.TryGetValue((paletteName, MaterialActive, SeeThroughActive), out var next))
        {
            if (!fluentThemes.TryGetValue(fluentName, out var fluent))
            {
                fluent = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/PresentationFramework.Fluent;component/Themes/{fluentName}")
                };
                fluentThemes.Add(fluentName, fluent);
            }
            var palette = new ResourceDictionary { Source = new Uri(ThemeFolder + paletteName) };
            next = new ResourceDictionary();
            next["Appearance.SeeThroughActive"] = SeeThroughActive;
            next.MergedDictionaries.Add(fluent);
            foreach (var menuType in new[] { typeof(ContextMenu), typeof(MenuItem), typeof(Menu) })
            {
                var style = new Style(menuType, fluent[menuType] as Style);
                style.Setters.Add(new Setter(Control.FontFamilyProperty, new DynamicResourceExtension("Font.Menu")));
                style.Setters.Add(new Setter(Control.FontSizeProperty, new DynamicResourceExtension("Size.Menu")));
                next[menuType] = style;
            }
            next.MergedDictionaries.Add(palette);
            if (!MaterialActive)
            {
                var solid = new ResourceDictionary();
                foreach (var pair in SolidOverrides)
                {
                    var keys = pair.Split(':');
                    solid[keys[0]] = palette[keys[1]];
                }
                next.MergedDictionaries.Add(solid);
            }
            else if (SeeThroughActive)
            {
                var glass = new ResourceDictionary();
                foreach (var pair in SeeThroughOverrides)
                {
                    var keys = pair.Split(':');
                    glass[keys[0]] = palette[keys[1]];
                }
                next.MergedDictionaries.Add(glass);
            }
            implicitStyles ??= new ResourceDictionary { Source = new Uri(ThemeFolder + "Implicit.xaml") };
            next.MergedDictionaries.Add(implicitStyles);
            themeResources.Add((paletteName, MaterialActive, SeeThroughActive), next);
        }

        var merged = Application.Current.Resources.MergedDictionaries;
        var index = overrides is null ? -1 : merged.IndexOf(overrides);
        if (index < 0) merged.Add(next);
        else merged[index] = next;
        overrides = next;
        appliedState = state;

        ApplyBackdrop();
        Applied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Matches a secondary window's material and title bar to the current appearance.
    /// </summary>
    public void ApplyTitleBar(Window other)
    {
        ApplyBackdrop(other);
    }

    /// <summary>New secondary windows join the current theme without replacing application resources.</summary>
    public static void ApplyCurrentBackdrop(Window other)
    {
        if (current is not null && current.TryGetTarget(out var manager)) manager.ApplyBackdrop(other);
    }

    /// <summary>Call after the window handle exists (SourceInitialized).</summary>
    public void ApplyBackdrop()
    {
        ApplyBackdrop(window);
        foreach (Window other in Application.Current.Windows)
            if (other != window && Behaviors.HubWindowChrome.GetIsEnabled(other)) ApplyBackdrop(other);
    }

    /// <summary>Apply the same supported DWM material and caption handling to any app window.</summary>
    public void ApplyBackdrop(Window targetWindow)
    {
        var window = targetWindow;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var useDark = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref useDark, sizeof(int));

        if (!Behaviors.HubWindowChrome.GetUseBackdrop(window)) return;

        var mica = MaterialActive && IsMicaSupported;
        if (IsMicaSupported)
        {
            // See-through uses the transient-window (acrylic) backdrop: it blurs whatever is behind the
            // window, other windows included, where Mica only tints with the wallpaper.
            var backdrop = SeeThroughActive ? DwmSystemBackdropTransientWindow : mica ? DwmSystemBackdropMainWindow : DwmSystemBackdropNone;
            _ = DwmSetWindowAttribute(handle, DwmSystemBackdropType, ref backdrop, sizeof(int));
        }

        // The DWM backdrop only shows inside the DWM frame. Normally that frame is the 1 px bottom edge
        // that keeps the shadow and rounded corners; see-through extends it over the whole client area.
        // DWM then also paints the system caption buttons on that glass, under our translucent pixels, so
        // they doubled up with our own buttons (2026-11-09 Exia: "右上角有重叠"). While see-through is on we
        // let WindowChrome forward hit tests to them (UseAeroCaptionButtons) and the window hides its own.
        if (WindowChrome.GetWindowChrome(window) is { } chrome)
        {
            var frame = SeeThroughActive ? GlassFrame : MaximizedWindowFrame.SolidGlassFrame(window.WindowState);
            if (chrome.GlassFrameThickness != frame || chrome.UseAeroCaptionButtons != SeeThroughActive)
            {
                var next = chrome.IsFrozen ? (WindowChrome)chrome.Clone() : chrome;
                next.GlassFrameThickness = frame;
                next.UseAeroCaptionButtons = SeeThroughActive;
                if (!ReferenceEquals(next, chrome)) WindowChrome.SetWindowChrome(window, next);
            }
        }

        // Mica only shows through where WPF renders transparent pixels. The frame itself is
        // extended by the window's WindowChrome (GlassFrameThickness -1), which also keeps the
        // system caption buttons; the solid fallback simply paints an opaque background over it.
        var source = HwndSource.FromHwnd(handle);
        if (source?.CompositionTarget is { } target)
        {
            target.BackgroundColor = Colors.Transparent;
        }

        // WPF's WindowChrome does not ask DWM about its caption buttons here, so they were drawn but every click
        // landed on our content. The documented custom-frame pattern: give DWM each message first while the frame
        // is extended; it answers hit tests (HTCLOSE / HTMAXBUTTON → Snap Layouts) and animates hover / press.
        var state = backdrops.GetOrCreateValue(window);
        state.SeeThrough = SeeThroughActive;
        Behaviors.HubWindowChrome.SetIsSeeThrough(window, SeeThroughActive);
        if (source is not null && !state.HookAdded)
        {
            source.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (state.SeeThrough && DwmDefWindowProc(hwnd, message, wParam, lParam, out var result))
                {
                    handled = true;
                    return result;
                }
                return IntPtr.Zero;
            });
            state.HookAdded = true;
        }

        if (SeeThroughActive)
        {
            window.Background = Brushes.Transparent;
        }
        else
        {
            // Secondary windows can expose their backdrop directly (e.g. the branch list).
            // Mica being available must not make ordinary mode translucent.
            window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        }
    }

    /// <summary>
    /// Width of the system caption buttons in device-independent units while see-through shows them, so pane headers
    /// keep exactly that much room free; null when our own buttons are in use or DWM cannot tell.
    /// </summary>
    public double? SystemCaptionButtonsWidth() => SystemCaptionButtonsWidth(window);

    public static double? SystemCaptionButtonsWidth(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!Behaviors.HubWindowChrome.GetIsSeeThrough(window) || handle == IntPtr.Zero) return null;
        var bounds = new int[4];
        if (DwmGetWindowAttribute(handle, DwmCaptionButtonBounds, bounds, sizeof(int) * 4) != 0) return null;
        var scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
        var width = (bounds[2] - bounds[0]) / scale;
        return width > 0 ? width : null;
    }

    private static bool SystemPrefersDark() => ReadPersonalize("AppsUseLightTheme") == 0;

    private static bool SystemTransparencyEnabled() => ReadPersonalize("EnableTransparency") != 0;

    private static int? ReadPersonalize(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue(name) is int value ? value : null;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmSystemBackdropType = 38;
    private const int DwmSystemBackdropNone = 1;
    private const int DwmSystemBackdropMainWindow = 2;
    private const int DwmSystemBackdropTransientWindow = 3;
    private const int DwmCaptionButtonBounds = 5;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, int[] value, int size);

    [DllImport("dwmapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DwmDefWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, out IntPtr result);
}
