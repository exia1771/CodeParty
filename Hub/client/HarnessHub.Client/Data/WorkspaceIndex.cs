using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace HarnessHub.Client.Data;

/// <summary>
/// The files under a group's folder, listed once in the background and shared by the "@" picker
/// (file completion), message bodies (path highlighting) and the 群资源 tree. Only names are kept;
/// nothing is read or executed. Version-control metadata and directory links are skipped.
/// </summary>
public sealed class WorkspaceIndex
{
    private static readonly ConcurrentDictionary<string, WorkspaceIndex> Instances = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(45);

    /// <summary>Version-control metadata and private receiver state, rather than public resources.</summary>
    public static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".harness"
    };

    private readonly object gate = new();
    private Task<IReadOnlyList<string>>? loading;
    private bool rescanRequested;
    private IReadOnlyList<string> files = [];
    private IReadOnlyList<string> resources = [];
    private HashSet<string> resourceLookup = new(StringComparer.OrdinalIgnoreCase);
    private DateTime loadedAt = DateTime.MinValue;

    private WorkspaceIndex(string root)
    {
        Root = root;
    }

    /// <summary>The folder as the group recorded it (a Windows path).</summary>
    public string Root { get; }

    public static WorkspaceIndex? For(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || IsPrivatePath(folder))
        {
            return null;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(MapWslPath(folder.Trim())));
            return Instances.GetOrAdd(root, static key => new WorkspaceIndex(key));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Relative paths (forward slashes) when a listing has finished; empty until then. Triggers a (re)load when stale.</summary>
    public IReadOnlyList<string> Files
    {
        get
        {
            EnsureFresh();
            return files;
        }
    }

    public bool IsLoaded => loadedAt != DateTime.MinValue;

    /// <summary>Files and directories; directories have a trailing slash so they can be mentioned too.</summary>
    public IReadOnlyList<string> Resources
    {
        get
        {
            EnsureFresh();
            return resources;
        }
    }

    public async Task<IReadOnlyList<string>> GetResourcesAsync()
    {
        await GetFilesAsync().ConfigureAwait(false);
        return resources;
    }

    /// <summary>Only resource names actually present in the composer, avoiding a full index walk on every repaint.</summary>
    public IEnumerable<string> MentionNamesIn(string text)
    {
        for (var at = text.IndexOf('@'); at >= 0 && at + 1 < text.Length; at = text.IndexOf('@', at + 1))
        {
            var start = at + 1;
            var quoted = text[start] == '"';
            var end = quoted ? text.IndexOf('"', start + 1) : start;
            if (quoted && end < 0)
            {
                continue;
            }

            if (!quoted)
            {
                while (end < text.Length && !char.IsWhiteSpace(text[end]))
                {
                    end++;
                }
            }

            var name = quoted ? text[start..(end + 1)] : text[start..end];
            var path = quoted ? name[1..^1] : name;
            if (resourceLookup.Contains(path.Replace('\\', '/')))
            {
                yield return name;
            }
        }
    }

    /// <summary>Completes with the listing, waiting for the first one when none is cached yet.</summary>
    public Task<IReadOnlyList<string>> GetFilesAsync()
    {
        lock (gate)
        {
            if (loading is not null)
            {
                return loading;
            }

            if (IsLoaded && DateTime.UtcNow - loadedAt < MaxAge)
            {
                return Task.FromResult(files);
            }

            return loading ??= Task.Run(Scan);
        }
    }

    /// <summary>Explicit resource refresh, also used after the user refreshes the folder tree.</summary>
    public Task<IReadOnlyList<string>> RefreshAsync(bool force = true)
    {
        if (!force)
        {
            return GetFilesAsync();
        }

        lock (gate)
        {
            if (loading is not null)
            {
                // The current pass may already have visited a changed folder. Keep its task
                // pending until another complete pass observes the explicit refresh.
                rescanRequested = true;
                return loading;
            }

            return loading ??= Task.Run(Scan);
        }
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> (relative to the folder, or absolute) names an existing file.
    /// Checks current existence, including files created since the last completion scan.
    /// Callers that resolve message tokens run this off the UI thread.
    /// </summary>
    public bool FileExists(string candidate, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate) || IsPrivatePath(candidate) || candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }

        try
        {
            var normalized = candidate.Replace('/', '\\').Trim();
            var absolute = Path.IsPathRooted(normalized) ? Path.GetFullPath(normalized) : Path.GetFullPath(Path.Combine(Root, normalized));
            if (IsPrivatePath(absolute))
            {
                return false;
            }
            var relative = Path.GetRelativePath(Root, absolute);
            if (relative == ".." || relative.StartsWith("..\\", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                // Outside the group's folder: only an absolute path that really exists counts.
                if (Path.IsPathRooted(normalized) && File.Exists(absolute))
                {
                    fullPath = absolute;
                    return true;
                }

                return false;
            }

            if (File.Exists(absolute))
            {
                fullPath = absolute;
                return true;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return false;
    }

    /// <summary>"/mnt/d/x/y" as a WSL receiver writes it becomes "D:\x\y"; anything else is returned as is.</summary>
    public static string MapWslPath(string path)
    {
        if (path.Length >= 6 && path.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase) && char.IsAsciiLetter(path[5]) && (path.Length == 6 || path[6] == '/'))
        {
            return $"{char.ToUpperInvariant(path[5])}:\\{(path.Length > 7 ? path[7..].Replace('/', '\\') : string.Empty)}";
        }

        return path;
    }

    /// <summary>Receiver metadata is private even when explicitly typed as a path.</summary>
    public static bool IsPrivatePath(string path) => path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
        .Any(segment => string.Equals(segment, ".harness", StringComparison.OrdinalIgnoreCase));

    /// <summary>Test seam: intercepts file/image default-app launches during automated checks.</summary>
    internal static Func<string, bool>? OpenWithDefaultAppOverride { get; set; }

    /// <summary>Opens an existing file or directory, only as a path, never a command line.</summary>
    public static bool OpenWithDefaultApp(string fullPath)
    {
        if (IsPrivatePath(fullPath) || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
        {
            return false;
        }

        if (OpenWithDefaultAppOverride is { } overrideOpen)
        {
            return overrideOpen(fullPath);
        }

        try
        {
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>Shows a file or folder in Explorer (selected when it is a file).</summary>
    public static void RevealInExplorer(string fullPath)
    {
        if (IsPrivatePath(fullPath))
        {
            return;
        }
        try
        {
            if (File.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", fullPath }, UseShellExecute = false });
            }
            else if (Directory.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { fullPath }, UseShellExecute = false });
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
        }
    }

    private void EnsureFresh()
    {
        lock (gate)
        {
            if (loading is null && (!IsLoaded || DateTime.UtcNow - loadedAt >= MaxAge))
            {
                loading = Task.Run(Scan);
            }
        }
    }

    private IReadOnlyList<string> Scan()
    {
        while (true)
        {
            lock (gate)
            {
                rescanRequested = false;
            }

            var (result, directories) = EnumerateResources();
            result.Sort(StringComparer.OrdinalIgnoreCase);
            var nextResources = result.Concat(directories).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var nextLookup = new HashSet<string>(nextResources, StringComparer.OrdinalIgnoreCase);
            lock (gate)
            {
                if (rescanRequested)
                {
                    continue;
                }

                files = result;
                resources = nextResources;
                resourceLookup = nextLookup;
                loadedAt = DateTime.UtcNow;
                loading = null;
                return result;
            }
        }
    }

    private (List<string> Files, List<string> Directories) EnumerateResources()
    {
        var result = new List<string>();
        var directories = new List<string>();
        if (!Directory.Exists(Root))
        {
            return (result, directories);
        }

        var pending = new Stack<string>();
        pending.Push(Root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            try
            {
                // Attributes come with the listing, so no extra call per entry; links are not followed.
                var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    RecurseSubdirectories = false
                });
                // Enumeration is lazy: the whole iteration must be inside the catch, since
                // a folder can disappear while it is being scanned.
                foreach (var entry in entries)
                {
                    if (entry is DirectoryInfo)
                    {
                        if (!SkippedDirectories.Contains(entry.Name))
                        {
                            directories.Add(Path.GetRelativePath(Root, entry.FullName).Replace('\\', '/') + "/");
                            pending.Push(entry.FullName);
                        }
                    }
                    else
                    {
                        result.Add(Path.GetRelativePath(Root, entry.FullName).Replace('\\', '/'));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Keep scanning the remaining accessible folders.
            }
        }

        return (result, directories);
    }
}

/// <summary>
/// Ranks file paths against what the user typed after "@": every query character must appear in
/// order; matches at the start of the file name or a path segment score higher, and a shorter path
/// wins a tie. Null means no match.
/// </summary>
public static class FuzzyPath
{
    public static int? Score(string query, string path)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        var fileNameStart = path.LastIndexOf('/') + 1;
        var fileName = path[fileNameStart..];
        if (fileName.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1000 - path.Length;
        }

        if (fileName.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 800 - path.Length;
        }

        var normalizedQuery = query.Replace('\\', '/');
        if (path.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 600 - path.Length;
        }

        // Subsequence: "cvm" matches "client/.../ChatViewModel.cs".
        var score = 0;
        var position = 0;
        var previous = -2;
        foreach (var character in normalizedQuery)
        {
            if (character is ' ' or '/')
            {
                continue;
            }

            var found = path.IndexOf(char.ToString(character), position, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return null;
            }

            score += found == 0 || path[found - 1] is '/' or '.' or '_' or '-' ? 12 : found == previous + 1 ? 8 : 1;
            if (found >= fileNameStart)
            {
                score += 4;
            }

            previous = found;
            position = found + 1;
        }

        return score - path.Length / 8;
    }
}
