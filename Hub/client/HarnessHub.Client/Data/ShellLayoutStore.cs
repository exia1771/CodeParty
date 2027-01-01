using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Main-window layout choices the user made (whether the right panel is shown), kept in the current
/// instance's data directory next to the host's window placement, so it is per Windows user and
/// HARNESSHUB_DATA_DIR isolates it too. A local desktop preference, not part of the contract or database.
/// </summary>
public sealed class ShellLayoutStore(string dataDirectory)
{
    public const string FileName = "client-layout.json";

    /// <param name="ActivityWindows">Each friend's execution-details window (2026-11-07 user: “记住每个好友窗口的大小和位置”), by agent id.</param>
    /// <param name="ComposerHeight">
    /// The chat composer's text-area height the user dragged to (2026-11-07 user: “允许拖拽改变高度，现在的作为最低高度”);
    /// null keeps the original height that grows with the text.
    /// </param>
    public sealed record Preferences(
        [property: JsonPropertyName("right_panel_visible")] bool RightPanelVisible = true,
        [property: JsonPropertyName("activity_windows")] IReadOnlyDictionary<string, WindowBounds>? ActivityWindows = null,
        [property: JsonPropertyName("composer_height")] double? ComposerHeight = null,
        [property: JsonPropertyName("activity_flyout_width")] double? ActivityFlyoutWidth = null,
        [property: JsonPropertyName("activity_flyout_height")] double? ActivityFlyoutHeight = null,
        [property: JsonPropertyName("model_picker_width")] double? ModelPickerWidth = null,
        [property: JsonPropertyName("model_picker_height")] double? ModelPickerHeight = null,
        [property: JsonPropertyName("model_picker_left_width")] double? ModelPickerLeftWidth = null,
        [property: JsonPropertyName("trace_shade_width")] double? TraceShadeWidth = null,
        [property: JsonPropertyName("trace_shade_height")] double? TraceShadeHeight = null,
        [property: JsonPropertyName("window_sizes")] IReadOnlyDictionary<string, WindowSize>? WindowSizes = null,
        [property: JsonPropertyName("model_picker_horizontal_offset")] double ModelPickerHorizontalOffset = 0,
        [property: JsonPropertyName("reply_thread_popup_width")] double? ReplyThreadPopupWidth = null,
        [property: JsonPropertyName("reply_thread_popup_height")] double? ReplyThreadPopupHeight = null,
        [property: JsonPropertyName("reply_thread_popup_left")] double? ReplyThreadPopupLeft = null,
        [property: JsonPropertyName("reply_thread_popup_top")] double? ReplyThreadPopupTop = null,
        [property: JsonPropertyName("create_group_bounds")] WindowBounds? CreateGroupBounds = null,
        [property: JsonPropertyName("friends_popup")] PopupBounds? FriendsPopup = null,
        [property: JsonPropertyName("branch_manager_popup")] PopupBounds? BranchManagerPopup = null,
        [property: JsonPropertyName("clone_friend_popup")] PopupBounds? CloneFriendPopup = null,
        [property: JsonPropertyName("member_detail_popup")] PopupBounds? MemberDetailPopup = null,
        [property: JsonPropertyName("group_management_popup")] PopupBounds? GroupManagementPopup = null,
        [property: JsonPropertyName("invite_friends_popup")] PopupBounds? InviteFriendsPopup = null,
        [property: JsonPropertyName("invite_empty_popup")] PopupBounds? InviteEmptyPopup = null,
        [property: JsonPropertyName("popup_pane_fractions")] IReadOnlyDictionary<string, double>? PopupPaneFractions = null);

    // Coordinates relative to the available area inside the main window, in DIP.
    public sealed record PopupBounds(double Left, double Top, double Width, double Height);

    public sealed record WindowSize(
        [property: JsonPropertyName("width")] double Width,
        [property: JsonPropertyName("height")] double Height);

    /// <summary>A window's normal (restored) bounds in device-independent pixels, and whether it was maximized.</summary>
    public sealed record WindowBounds(
        [property: JsonPropertyName("left")] double Left,
        [property: JsonPropertyName("top")] double Top,
        [property: JsonPropertyName("width")] double Width,
        [property: JsonPropertyName("height")] double Height,
        [property: JsonPropertyName("maximized")] bool Maximized,
        [property: JsonPropertyName("saved_at")] DateTimeOffset SavedAt);

    /// <summary>How many friends' windows are remembered; the least recently used are dropped first.</summary>
    public const int MaxActivityWindows = 50;

    /// <summary>The instance of the running app (set by the main window model); null in isolated checks.</summary>
    public static ShellLayoutStore? Shared { get; set; }

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    private Preferences? current;

    /// <summary>The preferences as last loaded or changed in this process (read once, then kept).</summary>
    public Preferences Current
    {
        get { lock (gate) return current ??= Load(); }
    }

    /// <summary>Changes one part and saves the whole, so separate choices never overwrite each other.</summary>
    public Task UpdateAsync(Func<Preferences, Preferences> change)
    {
        lock (gate)
        {
            current = change(current ?? Load());
            return SaveAsync(current);
        }
    }

    public WindowBounds? ActivityWindow(Guid agentId) =>
        Current.ActivityWindows?.GetValueOrDefault(agentId.ToString("N"));

    internal double? PopupPaneFraction(string key) =>
        Current.PopupPaneFractions?.GetValueOrDefault(key) is > 0 and < 1 and var fraction ? fraction : null;

    internal Task SavePopupPaneFractionAsync(string key, double? fraction) => UpdateAsync(preferences =>
    {
        var fractions = new Dictionary<string, double>(preferences.PopupPaneFractions ?? new Dictionary<string, double>());
        if (fraction is > 0 and < 1) fractions[key] = fraction.Value;
        else fractions.Remove(key);
        return preferences with { PopupPaneFractions = fractions };
    });

    internal Task SaveWindowSizeAsync(string key, double width, double height) => UpdateAsync(preferences =>
    {
        var sizes = new Dictionary<string, WindowSize>(preferences.WindowSizes ?? new Dictionary<string, WindowSize>())
        {
            [key] = new WindowSize(width, height)
        };
        return preferences with { WindowSizes = sizes };
    });

    /// <summary>The in-place activity flyout's user-resized width/height, shared by its next opening.</summary>
    public (double Width, double Height)? ActivityFlyoutSize =>
        Current.ActivityFlyoutWidth is > 0 and var width && Current.ActivityFlyoutHeight is > 0 and var height ? (width, height) : null;

    public Task SaveActivityFlyoutSizeAsync(double width, double height) => UpdateAsync(preferences =>
        preferences with { ActivityFlyoutWidth = width, ActivityFlyoutHeight = height });

    /// <summary>The model picker window's user-resized width/height, shared across openings and restarts.</summary>
    public (double Width, double Height)? ModelPickerSize =>
        Current.ModelPickerWidth is > 0 and var width && Current.ModelPickerHeight is > 0 and var height ? (width, height) : null;

    public Task SaveModelPickerSizeAsync(double width, double height) => UpdateAsync(preferences =>
        preferences with { ModelPickerWidth = width, ModelPickerHeight = height });

    /// <summary>The model picker window's user-dragged left pane width, shared across openings and restarts.</summary>
    public double? ModelPickerLeftWidth =>
        Current.ModelPickerLeftWidth is > 0 and var width && double.IsFinite(width) ? width : null;

    public Task SaveModelPickerLeftWidthAsync(double width) => UpdateAsync(preferences =>
        preferences with { ModelPickerLeftWidth = width });

    /// <summary>The read-only reply-thread popup's user-resized width/height (DIPs), shared across openings and restarts.</summary>
    public (double Width, double Height)? ReplyThreadPopupSize =>
        Current.ReplyThreadPopupWidth is > 0 and var width && double.IsFinite(width)
        && Current.ReplyThreadPopupHeight is > 0 and var height && double.IsFinite(height) ? (width, height) : null;

    /// <summary>The read-only reply-thread popup's user-chosen screen origin (physical pixels), shared across openings and restarts.</summary>
    public (double Left, double Top)? ReplyThreadPopupPosition =>
        Current.ReplyThreadPopupLeft is { } left && double.IsFinite(left)
        && Current.ReplyThreadPopupTop is { } top && double.IsFinite(top) ? (left, top) : null;

    public Task SaveReplyThreadPopupSizeAsync(double width, double height) => UpdateAsync(preferences =>
        preferences with { ReplyThreadPopupWidth = width, ReplyThreadPopupHeight = height });

    public Task SaveReplyThreadPopupPositionAsync(double left, double top) => UpdateAsync(preferences =>
        preferences with { ReplyThreadPopupLeft = left, ReplyThreadPopupTop = top });

    public Task SaveReplyThreadPopupBoundsAsync(double width, double height, double left, double top) => UpdateAsync(preferences =>
        preferences with
        {
            ReplyThreadPopupWidth = width,
            ReplyThreadPopupHeight = height,
            ReplyThreadPopupLeft = left,
            ReplyThreadPopupTop = top
        });

    /// <summary>The trace roll-down shade's user-resized width/height, shared across openings and restarts.</summary>
    public (double? Width, double? Height) TraceShadeSize =>
        (Current.TraceShadeWidth is > 0 and var width && double.IsFinite(width) ? width : null,
         Current.TraceShadeHeight is > 0 and var height && double.IsFinite(height) ? height : null);

    public Task SaveTraceShadeSizeAsync(double? width, double? height) => UpdateAsync(preferences =>
        preferences with { TraceShadeWidth = width, TraceShadeHeight = height });

    public Task SaveActivityWindowAsync(Guid agentId, WindowBounds bounds) => UpdateAsync(preferences =>
    {
        var windows = new Dictionary<string, WindowBounds>(preferences.ActivityWindows ?? new Dictionary<string, WindowBounds>())
        {
            [agentId.ToString("N")] = bounds
        };
        foreach (var stale in windows.OrderByDescending(pair => pair.Value.SavedAt).Skip(MaxActivityWindows).Select(pair => pair.Key).ToArray())
            windows.Remove(stale);
        return preferences with { ActivityWindows = windows };
    });

    /// <summary>Defaults when nothing was saved yet or the file cannot be read (a tiny file: read once at start-up).</summary>
    public Preferences Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    /// <summary>Written off the Dispatcher; saves are serialized so the last choice wins.</summary>
    public Task SaveAsync(Preferences preferences)
    {
        lock (gate)
        {
            pending = pending.ContinueWith(_ => Write(preferences), TaskScheduler.Default);
            return pending;
        }
    }

    /// <summary>Waits for already-queued disk writes without scheduling a new write (used by checks).</summary>
    internal Task WaitForPendingSavesAsync()
    {
        lock (gate) return pending;
    }

    private readonly object gate = new();
    private Task pending = Task.CompletedTask;

    private void Write(Preferences preferences)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(preferences));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A preference that cannot be saved only resets to the default next time.
        }
    }
}
