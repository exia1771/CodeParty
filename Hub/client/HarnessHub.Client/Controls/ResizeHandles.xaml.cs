using System.Windows.Controls;

namespace HarnessHub.Client.Controls;

/// <summary>Shared eight resize targets. The owner chooses host-relative or screen coordinates.</summary>
public partial class ResizeHandles : Grid
{
    public ResizeHandles() => InitializeComponent();

    internal static (int X, int Y) Direction(string edge) => (
        edge.EndsWith("Left", StringComparison.Ordinal) ? -1 : edge.EndsWith("Right", StringComparison.Ordinal) ? 1 : 0,
        edge.StartsWith("Top", StringComparison.Ordinal) ? -1 : edge.StartsWith("Bottom", StringComparison.Ordinal) ? 1 : 0);
}
