using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Client.Localization;

/// <summary>
/// Local persistence for the desktop client's display language (system / zh-CN / en-US),
/// stored in the client data directory next to client-labs.json so each Windows user and
/// isolated check directory stays independent.
/// </summary>
public sealed class LanguagePreferencesStore(string dataDirectory)
{
    public const string FileName = "client-language.json";

    public sealed record Preferences(
        [property: JsonPropertyName("language")] string Language = LanguageChoiceCodec.SystemValue);

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    private readonly object gate = new();
    private LanguageChoice? current;
    private Task pending = Task.CompletedTask;

    public LanguageChoice Current
    {
        get { lock (gate) return current ??= Load(); }
    }

    public static LanguageChoice LoadFrom(string dataDirectory) =>
        new LanguagePreferencesStore(dataDirectory).Load();

    public LanguageChoice Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return LanguageChoice.System;
            var preferences = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FilePath));
            return LanguageChoiceCodec.TryParse(preferences?.Language, out var choice)
                ? choice
                : LanguageChoice.System;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return LanguageChoice.System;
        }
    }

    public Task SaveAsync(LanguageChoice choice)
    {
        lock (gate)
        {
            current = choice;
            var payload = new Preferences(LanguageChoiceCodec.ToStorageValue(choice));
            pending = pending.ContinueWith(_ => Write(payload), TaskScheduler.Default);
            return pending;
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
            // A preference that cannot be saved safely falls back to system default next time.
        }
    }
}
