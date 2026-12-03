using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

internal sealed record SkillArchiveBundle(
    string Markdown,
    IReadOnlyList<SharedSkillResourceItem> Resources,
    int FileCount,
    int TotalBytes,
    string SuggestedName);

/// <summary>
/// Reads a user-selected ZIP / tar.gz Skill archive into memory. Entries stay relative portable
/// paths; traversal, links and oversized entries are rejected before any content reaches the Hub
/// or a receiver. Skill content is only decoded as text and is never executed.
/// </summary>
internal static class SkillArchiveReader
{
    private const int MaxEntriesToInspect = 1024;
    private const int BufferSize = 81920;

    public static SkillArchiveBundle Read(string archivePath)
    {
        if (!File.Exists(archivePath)) throw new InvalidOperationException(Loc.T("Settings.0583"));
        try
        {
            return Bundle(ReadEntries(archivePath), SuggestedName(archivePath));
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or FormatException)
        {
            throw new InvalidOperationException(Loc.F("Settings.0580", exception.Message), exception);
        }
    }

    private static List<Entry> ReadEntries(string archivePath)
    {
        using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var magic = new byte[4];
        var read = stream.Read(magic, 0, magic.Length);
        stream.Position = 0;
        if (read >= 4 && magic[0] == 0x50 && magic[1] == 0x4B
            && magic[2] is 3 or 5 or 7 && magic[3] is 4 or 6 or 8) return ReadZip(stream);
        if (read >= 2 && magic[0] == 0x1F && magic[1] == 0x8B) return ReadTarGz(stream);
        throw new InvalidOperationException(Loc.T("Settings.0581"));
    }

    private static List<Entry> ReadZip(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var entries = new List<Entry>();
        var total = 0;
        foreach (var item in archive.Entries)
        {
            if (entries.Count >= MaxEntriesToInspect)
                throw new InvalidOperationException(Loc.F("Settings.0185", SharedSkillEditorViewModel.MaxFiles));
            if (item.Name.Length == 0 || IsDirectoryName(item.FullName) || IsIgnoredMetadata(item.FullName)) continue;
            if (IsUnixSymbolicLink(item.ExternalAttributes))
                throw new InvalidOperationException(Loc.F("Settings.0579", item.FullName));
            var relative = Canonicalize(item.FullName);
            if (relative.Length == 0) continue;
            var remaining = SharedSkillEditorViewModel.MaxTotalBytes - total;
            if (item.Length > remaining) throw TooLarge();
            var bytes = ReadBounded(item.Open(), remaining);
            total += bytes.Length;
            entries.Add(new Entry(relative, bytes));
        }
        return entries;
    }

    private static List<Entry> ReadTarGz(Stream stream)
    {
        using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new TarReader(gzip);
        var entries = new List<Entry>();
        var total = 0;
        while (tar.GetNextEntry() is { } item)
        {
            if (entries.Count >= MaxEntriesToInspect)
                throw new InvalidOperationException(Loc.F("Settings.0185", SharedSkillEditorViewModel.MaxFiles));
            if (item.EntryType is TarEntryType.Directory or TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes
                or TarEntryType.LongLink or TarEntryType.LongPath or TarEntryType.DirectoryList or TarEntryType.MultiVolume
                or TarEntryType.TapeVolume or TarEntryType.RenamedOrSymlinked) continue;
            if (item.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile or TarEntryType.SparseFile))
                throw new InvalidOperationException(Loc.F("Settings.0579", item.Name));
            if (item.DataStream is null || IsIgnoredMetadata(item.Name)) continue;
            var relative = Canonicalize(item.Name);
            if (relative.Length == 0) continue;
            var remaining = SharedSkillEditorViewModel.MaxTotalBytes - total;
            var bytes = ReadBounded(item.DataStream, remaining);
            total += bytes.Length;
            entries.Add(new Entry(relative, bytes));
        }
        return entries;
    }

    private static SkillArchiveBundle Bundle(List<Entry> entries, string suggestedName)
    {
        // A root SKILL.md wins; a single wrapper directory is stripped when the archive has no root file.
        var rootSkill = entries.Where(item => item.Path.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Path).FirstOrDefault();
        string skillPath;
        if (rootSkill is not null)
        {
            skillPath = rootSkill;
        }
        else
        {
            var nested = entries.Where(item => item.Path.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (nested.Length == 0) throw new InvalidOperationException(Loc.T("Settings.0576"));
            if (nested.Length > 1) throw new InvalidOperationException(Loc.T("Settings.0577"));
            skillPath = nested[0].Path;
        }
        var slash = skillPath.LastIndexOf('/');
        var prefix = slash < 0 ? "" : skillPath[..slash];
        var resources = new List<SharedSkillResourceItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? markdown = null;
        var total = 0;
        foreach (var entry in entries)
        {
            string relative;
            if (prefix.Length == 0) relative = entry.Path;
            else if (entry.Path.StartsWith(prefix + "/", StringComparison.Ordinal)) relative = entry.Path[(prefix.Length + 1)..];
            else continue;
            if (!seen.Add(relative)) throw new InvalidOperationException(Loc.F("Settings.0186", relative));
            if (relative.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                markdown = Encoding.UTF8.GetString(entry.Bytes);
            }
            else
            {
                resources.Add(new SharedSkillResourceItem(relative, Convert.ToBase64String(entry.Bytes), entry.Bytes.Length));
            }
            total += entry.Bytes.Length;
        }
        if (markdown is null) throw new InvalidOperationException(Loc.T("Settings.0576"));
        var fileCount = resources.Count + 1;
        if (fileCount > SharedSkillEditorViewModel.MaxFiles)
            throw new InvalidOperationException(Loc.F("Settings.0185", SharedSkillEditorViewModel.MaxFiles));
        if (total > SharedSkillEditorViewModel.MaxTotalBytes) throw TooLarge();

        var name = prefix.Length > 0 ? prefix[(prefix.LastIndexOf('/') + 1)..] : suggestedName;
        return new SkillArchiveBundle(markdown, resources, fileCount, total, name);
    }

    private static string Canonicalize(string raw)
    {
        var normalized = raw.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Any(char.IsControl))
            throw new InvalidOperationException(Loc.F("Settings.0578", raw));
        var segments = normalized.Split('/');
        var clean = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..") throw new InvalidOperationException(Loc.F("Settings.0578", raw));
            try
            {
                SharedSkillEditorViewModel.ValidatePortableSegment(segment, raw);
            }
            catch (InvalidOperationException)
            {
                throw new InvalidOperationException(Loc.F("Settings.0578", raw));
            }
            clean.Add(segment);
        }
        return string.Join('/', clean);
    }

    private static byte[] ReadBounded(Stream stream, int remaining)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[BufferSize];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (memory.Length + read > remaining)
                throw new InvalidOperationException(Loc.F("Settings.0187", SharedSkillEditorViewModel.MaxTotalBytes / (1024 * 1024)));
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static InvalidOperationException TooLarge() =>
        new(Loc.F("Settings.0187", SharedSkillEditorViewModel.MaxTotalBytes / (1024 * 1024)));

    private static bool IsDirectoryName(string name) => name.EndsWith('/') || name.EndsWith('\\');

    private static bool IsIgnoredMetadata(string name)
    {
        var normalized = name.Replace('\\', '/');
        if (normalized == "__MACOSX" || normalized.StartsWith("__MACOSX/", StringComparison.Ordinal)) return true;
        var file = normalized[(normalized.LastIndexOf('/') + 1)..];
        return file is ".DS_Store" or "Thumbs.db" or "desktop.ini";
    }

    private static bool IsUnixSymbolicLink(int attributes) => ((attributes >> 16) & 0xF000) == 0xA000;

    private static string SuggestedName(string archivePath)
    {
        var name = Path.GetFileName(archivePath);
        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) name = name[..^7];
        else if (name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        else name = Path.GetFileNameWithoutExtension(name);
        return string.IsNullOrWhiteSpace(name) ? "Skill" : name;
    }

    private readonly record struct Entry(string Path, byte[] Bytes);
}
