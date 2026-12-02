using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>
/// Local persistence for Browser Use live stream preferences (FPS, resolution height, quality mode),
/// stored next to client-labs.json so each Windows user and test directory stays isolated.
/// </summary>
public sealed class BrowserPreviewPreferencesStore(string dataDirectory)
{
    public const string FileName = "browser-preview-prefs.json";
    public const string OriginalQuality = "original";

    public static BrowserPreviewPreferencesStore? Shared { get; set; }

    public static bool IsKnownQuality(string? quality) =>
        BrowserPreviewStreamQuality.IsValid(quality)
        || string.Equals(quality, OriginalQuality, StringComparison.Ordinal);

    public sealed record Preferences(
        [property: JsonPropertyName("fps")] int Fps = BrowserPreviewStreamProtocol.DefaultFps,
        [property: JsonPropertyName("height")] int Height = BrowserPreviewStreamProtocol.DefaultHeight,
        [property: JsonPropertyName("quality")] string Quality = BrowserPreviewStreamQuality.Auto)
    {
        public Preferences Normalize() => new(
            BrowserPreviewStreamProtocol.IsValidFps(Fps) ? Fps : BrowserPreviewStreamProtocol.DefaultFps,
            BrowserPreviewStreamProtocol.IsValidHeight(Height) ? Height : BrowserPreviewStreamProtocol.DefaultHeight,
            IsKnownQuality(Quality) ? Quality : BrowserPreviewStreamQuality.Auto);

        public BrowserPreviewStreamSettingsRequest ToRequest(bool supportsOriginalQuality = false) => new()
        {
            Fps = Fps,
            Height = Height,
            Quality = string.Equals(Quality, OriginalQuality, StringComparison.Ordinal) && !supportsOriginalQuality
                ? BrowserPreviewStreamQuality.Auto
                : (IsKnownQuality(Quality) ? Quality : BrowserPreviewStreamQuality.Auto)
        };
    }

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    private readonly object gate = new();
    private Preferences? current;
    private Task pending = Task.CompletedTask;

    public Preferences Current
    {
        get { lock (gate) return current ??= Load(); }
    }

    public Task SaveAsync(Preferences preferences)
    {
        var normalized = preferences.Normalize();
        lock (gate)
        {
            current = normalized;
            pending = pending.ContinueWith(_ => Write(normalized), TaskScheduler.Default);
            return pending;
        }
    }

    public Preferences Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? (JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FilePath)) ?? new()).Normalize()
                : new();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal Task WaitForPendingSavesAsync()
    {
        lock (gate) return pending;
    }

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
            // A preference that cannot be saved safely resets to default next time.
        }
    }
}
