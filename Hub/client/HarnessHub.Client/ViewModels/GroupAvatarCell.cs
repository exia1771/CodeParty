using System.Windows.Media;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// One friend's cell in the default group avatar montage (2026-11-08). The picture may still be loading
/// or missing: the cell then keeps its place and shows the friend's initial over the member gradient,
/// never falling through to the next friend.
/// </summary>
/// <param name="Name">The friend's display name at the time of the snapshot (sorting and help text).</param>
/// <param name="Initial">First character shown when there is no picture.</param>
/// <param name="StartColor">Member gradient start, same as the friend's own avatar placeholder.</param>
/// <param name="EndColor">Member gradient end.</param>
/// <param name="Image">Loaded picture, or null while loading / when the friend has none.</param>
public sealed record GroupAvatarCell(
    string Name,
    string Initial,
    Color StartColor,
    Color EndColor,
    ImageSource? Image)
{
    public bool HasImage => Image is not null;

    /// <summary>Read out by the control so the montage never depends on color alone.</summary>
    public string AccessibleName => Name;
}
