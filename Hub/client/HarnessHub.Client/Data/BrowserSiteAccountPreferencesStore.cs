using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Client-local preference remembering which saved website account (entry id) the user preferred
/// for an approved browser site per friend/branch. Never treated as an authorization source of truth:
/// every load validates the stored entry against live Key Vault catalog and active grants.
/// </summary>
internal sealed class BrowserSiteAccountPreferencesStore(string dataDirectory)
{
    public const string FileName = "browser-site-accounts.json";
    public const int MaxEntries = 500;

    public sealed record Preferences(
        [property: JsonPropertyName("preferred_entries")] Dictionary<string, PreferredEntryRecord>? PreferredEntries = null);

    public sealed record PreferredEntryRecord(
        [property: JsonPropertyName("entry_id")] Guid EntryId,
        [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

    public static BrowserSiteAccountPreferencesStore? Shared { get; set; }

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    private readonly object gate = new();
    private Preferences? current;
    private Task pending = Task.CompletedTask;

    public Guid? GetPreferredEntryId(Guid projectId, Guid? branchId, Guid membershipId, string normalizedOrigin)
    {
        if (projectId == Guid.Empty || membershipId == Guid.Empty || string.IsNullOrWhiteSpace(normalizedOrigin))
            return null;

        lock (gate)
        {
            current ??= Load();
            var key = BuildKey(projectId, branchId, membershipId, normalizedOrigin);
            return current.PreferredEntries?.TryGetValue(key, out var record) == true && record.EntryId != Guid.Empty
                ? record.EntryId
                : null;
        }
    }

    public Task SetPreferredEntryIdAsync(
        Guid projectId,
        Guid? branchId,
        Guid membershipId,
        string normalizedOrigin,
        Guid? entryId)
    {
        if (projectId == Guid.Empty || membershipId == Guid.Empty || string.IsNullOrWhiteSpace(normalizedOrigin))
            return Task.CompletedTask;

        var key = BuildKey(projectId, branchId, membershipId, normalizedOrigin);
        return UpdateAsync(preferences =>
        {
            var entries = CloneEntries(preferences);
            if (entryId is { } id && id != Guid.Empty)
            {
                entries[key] = new PreferredEntryRecord(id, DateTimeOffset.UtcNow);
                TrimOldest(entries);
            }
            else if (!entries.Remove(key))
            {
                return null;
            }

            return new Preferences(entries);
        });
    }

    public Task ClearPreferredEntriesAsync(IEnumerable<(Guid ProjectId, Guid? BranchId, Guid MembershipId, string Origin)> keys)
    {
        var list = keys
            .Where(item => item.ProjectId != Guid.Empty && item.MembershipId != Guid.Empty && !string.IsNullOrWhiteSpace(item.Origin))
            .Select(item => BuildKey(item.ProjectId, item.BranchId, item.MembershipId, item.Origin))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (list.Length == 0) return Task.CompletedTask;

        return UpdateAsync(preferences =>
        {
            var entries = CloneEntries(preferences);
            var changed = false;
            foreach (var key in list)
                changed |= entries.Remove(key);
            return changed ? new Preferences(entries) : null;
        });
    }

    internal Task WaitForPendingSavesAsync()
    {
        lock (gate) return pending;
    }

    private Task UpdateAsync(Func<Preferences, Preferences?> change)
    {
        lock (gate)
        {
            current ??= Load();
            var next = change(current);
            if (next is null) return pending;
            current = next;
            pending = pending.ContinueWith(_ => Write(next), TaskScheduler.Default);
            return pending;
        }
    }

    private static Dictionary<string, PreferredEntryRecord> CloneEntries(Preferences preferences) =>
        preferences.PreferredEntries is { Count: > 0 } existing
            ? new Dictionary<string, PreferredEntryRecord>(existing, StringComparer.Ordinal)
            : new Dictionary<string, PreferredEntryRecord>(StringComparer.Ordinal);

    private static void TrimOldest(Dictionary<string, PreferredEntryRecord> entries)
    {
        if (entries.Count <= MaxEntries) return;
        foreach (var staleKey in entries.OrderByDescending(pair => pair.Value.UpdatedAt).Skip(MaxEntries).Select(pair => pair.Key).ToArray())
            entries.Remove(staleKey);
    }

    private static string BuildKey(Guid projectId, Guid? branchId, Guid membershipId, string normalizedOrigin) =>
        $"{projectId:N}|{branchId?.ToString("N") ?? "none"}|{membershipId:N}|{normalizedOrigin.Trim().ToLowerInvariant()}";

    private Preferences Load()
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

    private void Write(Preferences preferences)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(preferences));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Local UI preference only; failed disk write resets cleanly next launch.
        }
    }
}
