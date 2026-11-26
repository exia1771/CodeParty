using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Persists the user's dragged positions and resized dimensions for the two floating overview tiles
/// (combined workspace+changed-files tile and friends list tile) in its own local file (<c>overview-tiles.json</c>)
/// inside the client data directory — independent from global window/pill settings and server data.
/// </summary>
public sealed class OverviewTileLayoutStore(string dataDirectory)
{
    public const string FileName = "overview-tiles.json";
    public const int CurrentVersion = 2;

    /// <summary>
    /// A single floating tile's saved rectangle in host-overlay DIP coordinates and stacking order.
    /// For the combined workspace+files tile, <see cref="Height"/> always stores the remembered expanded
    /// height (null if the user only moved or horizontally resized it while zero files were present).
    /// </summary>
    public sealed record TilePlacement(
        [property: JsonPropertyName("x")] double X,
        [property: JsonPropertyName("y")] double Y,
        [property: JsonPropertyName("width")] double Width,
        [property: JsonPropertyName("height")] double? Height = null,
        [property: JsonPropertyName("z_index")] int ZIndex = 0)
    {
        public bool IsValid =>
            double.IsFinite(X)
            && double.IsFinite(Y)
            && double.IsFinite(Width) && Width > 0
            && (Height is null || (double.IsFinite(Height.Value) && Height.Value > 0));
    }

    public sealed record Snapshot(
        [property: JsonPropertyName("version")] int Version = CurrentVersion,
        [property: JsonPropertyName("workspace_files")] TilePlacement? WorkspaceFiles = null,
        [property: JsonPropertyName("friends")] TilePlacement? Friends = null);

    /// <summary>Shared store for the running desktop app (initialized by MainWindowViewModel); null in isolated checks.</summary>
    public static OverviewTileLayoutStore? Shared { get; set; }

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    /// <summary>Raised on the caller thread after an in-memory update so other open windows can follow.</summary>
    public event EventHandler? Changed;

    private readonly object gate = new();
    private Snapshot? current;
    private Task pending = Task.CompletedTask;

    public Snapshot Current
    {
        get { lock (gate) return current ??= Load(); }
    }

    public Task UpdateAsync(Func<Snapshot, Snapshot> change)
    {
        Task saveTask;
        lock (gate)
        {
            var next = Sanitize(change(current ?? Load()));
            current = next;
            pending = pending.ContinueWith(_ => Write(next), TaskScheduler.Default);
            saveTask = pending;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return saveTask;
    }

    public Task SaveTileAsync(string slot, TilePlacement? placement) => UpdateAsync(snapshot => slot switch
    {
        "workspace_files" => snapshot with { WorkspaceFiles = placement },
        "friends" => snapshot with { Friends = placement },
        _ => snapshot
    });

    public Task ClearAllAsync() => UpdateAsync(_ => new Snapshot());

    /// <summary>Reads once from disk; missing or corrupt files cleanly fall back to default placements.</summary>
    public Snapshot Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Snapshot();
            var loaded = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(FilePath));
            return loaded is null ? new Snapshot() : Sanitize(loaded);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Snapshot();
        }
    }

    /// <summary>Waits for already-queued disk writes without scheduling a new write (used by checks).</summary>
    internal Task WaitForPendingSavesAsync()
    {
        lock (gate) return pending;
    }

    /// <summary>
    /// Waits for the last queued disk write to finish on normal client exit so a drag/resize immediately
    /// followed by closing the window is not lost. Safe to call on the UI thread because writes execute on
    /// <see cref="TaskScheduler.Default"/> without capturing a synchronization context.
    /// </summary>
    public bool Flush(TimeSpan? timeout = null)
    {
        Task toWait;
        lock (gate) toWait = pending;
        try
        {
            return toWait.Wait(timeout ?? TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    private static Snapshot Sanitize(Snapshot snapshot) => new(
        CurrentVersion,
        snapshot.WorkspaceFiles is { IsValid: true } wf ? wf : null,
        snapshot.Friends is { IsValid: true } fr ? fr : null);

    private void Write(Snapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A layout preference that cannot be written only resets to defaults next time.
        }
    }
}
