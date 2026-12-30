using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Host;

/// <summary>
/// Local desktop preferences kept beside the window placement.
/// </summary>
internal static class WindowPreferencesStore
{
    private const string FileName = "window-preferences.json";

    internal sealed record Preferences(
        [property: JsonPropertyName("close_to_tray")] bool CloseToTray,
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
        [property: JsonPropertyName("timeline_render_count")] int? TimelineRenderCount = null,
        [property: JsonPropertyName("use_chat_font_for_composer")] bool? UseChatFontForComposer = null,
        [property: JsonPropertyName("restore_pop_outs")] bool? RestorePopOuts = null,
        [property: JsonPropertyName("message_fold_lines")] int? MessageFoldLines = null);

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
