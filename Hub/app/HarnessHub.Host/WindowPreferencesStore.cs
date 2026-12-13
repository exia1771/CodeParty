using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Host;

/// <summary>
/// Local desktop preferences kept beside the window placement: the close-button choice and whether
/// the friend activity pills show above the composer. Not part of the shared contract or database.
/// </summary>
internal static class WindowPreferencesStore
{
    private const string FileName = "window-preferences.json";

    // ShowFriendActivity is nullable so a file written before 2026-11-24 (no field) keeps the default true.
    internal sealed record Preferences(
        [property: JsonPropertyName("close_to_tray")] bool CloseToTray,
        [property: JsonPropertyName("show_friend_activity")] bool? ShowFriendActivity = null,
        [property: JsonPropertyName("attach_long_pastes")] bool? AttachLongPastes = null,
        [property: JsonPropertyName("paste_character_limit")] int? PasteCharacterLimit = null,
        [property: JsonPropertyName("paste_line_limit")] int? PasteLineLimit = null,
        [property: JsonPropertyName("menu_font")] string? MenuFont = null,
        [property: JsonPropertyName("menu_font_size")] double? MenuFontSize = null,
        [property: JsonPropertyName("chat_font")] string? ChatFont = null,
        [property: JsonPropertyName("chat_font_size")] double? ChatFontSize = null,
        [property: JsonPropertyName("timeline_font")] string? TimelineFont = null,
        [property: JsonPropertyName("timeline_font_size")] double? TimelineFontSize = null,
        [property: JsonPropertyName("menu_chinese_font")] string? MenuChineseFont = null,
        [property: JsonPropertyName("chat_chinese_font")] string? ChatChineseFont = null,
        [property: JsonPropertyName("timeline_chinese_font")] string? TimelineChineseFont = null,
        [property: JsonPropertyName("timeline_render_count")] int? TimelineRenderCount = null);

    /// <summary>Null when nothing was saved yet or the file cannot be read; the app keeps its default.</summary>
    internal static Preferences? Load(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    internal static void Save(string dataDirectory, Preferences preferences)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(Path.Combine(dataDirectory, FileName), JsonSerializer.Serialize(preferences));
        }
        catch
        {
            // A preference that cannot be saved only resets to the default next time.
        }
    }
}
