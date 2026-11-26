using System.IO;
using System.Text.Json;
using System.Windows;

namespace HarnessHub.Host;

/// <summary>
/// Small local preference: where the main window was last placed. It is deliberately not part
/// of the shared contract or database; the file lives in the client's own directory (ClientDataPaths).
/// </summary>
internal static class WindowPlacementStore
{
    private const string FileName = "window-placement.json";
    private const double MinVisibleWidth = 120;
    private const double MinVisibleHeight = 80;

    internal sealed record Placement(double Left, double Top, double Width, double Height, bool Maximized);

    internal static Placement? Load(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, FileName);
            if (!File.Exists(path))
            {
                return null;
            }

            var placement = JsonSerializer.Deserialize<Placement>(File.ReadAllText(path));
            return IsUsable(placement) ? placement : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Applies a saved placement only when enough of the window still intersects a screen.</summary>
    internal static void Apply(Window window, Placement? placement)
    {
        if (placement is not { } saved)
        {
            return;
        }

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
        var visibleWidth = Math.Min(saved.Left + saved.Width, virtualRight) - Math.Max(saved.Left, virtualLeft);
        var visibleHeight = Math.Min(saved.Top + saved.Height, virtualBottom) - Math.Max(saved.Top, virtualTop);
        if (visibleWidth < MinVisibleWidth || visibleHeight < MinVisibleHeight)
        {
            return;
        }

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = saved.Left;
        window.Top = saved.Top;
        window.Width = Math.Max(window.MinWidth, saved.Width);
        window.Height = Math.Max(window.MinHeight, saved.Height);
        if (saved.Maximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }

    internal static void Save(string dataDirectory, Window window)
    {
        try
        {
            var bounds = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.Width, window.Height)
                : window.RestoreBounds;
            var placement = new Placement(
                bounds.Left,
                bounds.Top,
                bounds.Width,
                bounds.Height,
                window.WindowState == WindowState.Maximized);
            Directory.CreateDirectory(dataDirectory);
            var path = Path.Combine(dataDirectory, FileName);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(placement));
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            // Window placement is a convenience; never block closing because it could not be saved.
        }
    }

    private static bool IsUsable(Placement? placement) =>
        placement is not null &&
        double.IsFinite(placement.Left) &&
        double.IsFinite(placement.Top) &&
        double.IsFinite(placement.Width) &&
        double.IsFinite(placement.Height) &&
        placement.Width >= MinVisibleWidth &&
        placement.Height >= MinVisibleHeight;
}
