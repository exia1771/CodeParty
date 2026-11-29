using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Local persistence for "全部设置 → 实验室" switches, stored in the client data directory next to
/// client-layout.json so each Windows user and isolated check directory stays independent.
/// Disabling a lab switch only hides its settings/entry points and never deletes server configurations.
/// </summary>
public sealed class LabPreferencesStore(string dataDirectory)
{
    public const string FileName = "client-labs.json";

    public sealed record Preferences(
        [property: JsonPropertyName("decision_api_enabled")] bool DecisionApiEnabled = false,
        [property: JsonPropertyName("browser_use_enabled")] bool BrowserUseEnabled = false);

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    private readonly object gate = new();
    private Preferences? current;
    private Task pending = Task.CompletedTask;

    public Preferences Current
    {
        get { lock (gate) return current ??= Load(); }
    }

    public Task SaveDecisionApiEnabledAsync(bool enabled) =>
        UpdateAsync(preferences => preferences with { DecisionApiEnabled = enabled });

    public Task SaveBrowserUseEnabledAsync(bool enabled) =>
        UpdateAsync(preferences => preferences with { BrowserUseEnabled = enabled });

    public Task UpdateAsync(Func<Preferences, Preferences> change)
    {
        lock (gate)
        {
            current = change(current ?? Load());
            return SaveAsync(current);
        }
    }

    public Preferences Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public Task SaveAsync(Preferences preferences)
    {
        lock (gate)
        {
            pending = pending.ContinueWith(_ => Write(preferences), TaskScheduler.Default);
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
            // A preference that cannot be saved safely resets to default next time.
        }
    }
}
