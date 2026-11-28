using System.IO;
using System.Windows;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Exports message attachments or verified multi-file <c>.hhweb</c> web artifacts to user-selected paths.
/// Dialog pickers expose internal test seams so automated WPF checks verify real exports without modal prompts.
/// </summary>
public static class AttachmentExport
{
    /// <summary>Test seam: overrides the single-file SaveFileDialog picker.</summary>
    internal static Func<string, string, string?>? SaveFilePickerOverride { get; set; }

    /// <summary>Test seam: overrides the folder picker used when saving an unpacked <c>.hhweb</c> artifact.</summary>
    internal static Func<string, string?>? SaveFolderPickerOverride { get; set; }

    /// <summary>Copies a local file to a user-chosen destination path; returns the saved path or null if cancelled/failed.</summary>
    public static string? SaveFileAs(string sourcePath, string suggestedFileName, Window? owner = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath) || WorkspaceIndex.IsPrivatePath(sourcePath))
        {
            return null;
        }

        var safeName = SanitizeSuggestedFileName(suggestedFileName, Path.GetFileName(sourcePath));
        var filter = BuildFilter(safeName);
        var destination = SaveFilePickerOverride is not null
            ? SaveFilePickerOverride(safeName, filter)
            : PickSaveFile(safeName, filter, owner);
        if (string.IsNullOrWhiteSpace(destination) || WorkspaceIndex.IsPrivatePath(destination))
        {
            return null;
        }

        try
        {
            var fullSource = Path.GetFullPath(sourcePath);
            var fullDest = Path.GetFullPath(destination);
            if (string.Equals(fullSource, fullDest, StringComparison.OrdinalIgnoreCase))
            {
                return fullDest;
            }

            var directory = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Copy(fullSource, fullDest, overwrite: true);
            return fullDest;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Unpacks and saves a verified <c>.hhweb</c> package as a full directory tree into a user-chosen folder.</summary>
    public static string? SaveArtifactFolder(string packagePath, string suggestedTitle, Window? owner = null)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
        {
            return null;
        }

        var parsed = WebArtifactPackage.ParseFile(packagePath);
        return SaveParsedArtifactFolder(parsed, suggestedTitle, owner);
    }

    public static string? SaveParsedArtifactFolder(ParsedWebArtifact artifact, string? titleHint = null, Window? owner = null)
    {
        var promptTitle = string.IsNullOrWhiteSpace(titleHint) ? Loc.F("Ui.0013", artifact.Title) : Loc.F("Ui.0013", titleHint);
        var parentFolder = SaveFolderPickerOverride is not null
            ? SaveFolderPickerOverride(promptTitle)
            : PickFolder(promptTitle, owner);
        if (string.IsNullOrWhiteSpace(parentFolder) || WorkspaceIndex.IsPrivatePath(parentFolder))
        {
            return null;
        }

        return WebArtifactPackage.ExportArtifactToFolder(artifact, parentFolder);
    }

    public static string? SaveMaterializedDirectory(MaterializedWebPreview preview, Window? owner = null)
    {
        var promptTitle = Loc.F("Ui.0013", preview.Title);
        var parentFolder = SaveFolderPickerOverride is not null
            ? SaveFolderPickerOverride(promptTitle)
            : PickFolder(promptTitle, owner);
        if (string.IsNullOrWhiteSpace(parentFolder) || WorkspaceIndex.IsPrivatePath(parentFolder))
        {
            return null;
        }

        return WebArtifactPackage.ExportDirectoryToFolder(preview, parentFolder);
    }

    private static string? PickSaveFile(string suggestedName, string filter, Window? owner)
    {
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("Ui.0014"),
            FileName = suggestedName,
            Filter = filter,
            OverwritePrompt = true,
            AddExtension = true,
            DefaultExt = Path.GetExtension(suggestedName).TrimStart('.')
        };
        var result = owner is { IsLoaded: true } ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return result == true ? dialog.FileName : null;
    }

    private static string? PickFolder(string title, Window? owner)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };
        var result = owner is { IsLoaded: true } ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return result == true ? dialog.FolderName : null;
    }

    private static string BuildFilter(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".html" or ".htm" => Loc.T("Ui.0015"),
            ".hhweb" => Loc.T("Ui.0016"),
            ".png" => Loc.T("Ui.0017"),
            ".jpg" or ".jpeg" => Loc.T("Ui.0018"),
            ".json" => Loc.T("Ui.0019"),
            ".md" => Loc.T("Ui.0020"),
            _ => Loc.T("Ui.0021")
        };
    }

    private static string SanitizeSuggestedFileName(string? name, string fallback)
    {
        var candidate = Path.GetFileName(string.IsNullOrWhiteSpace(name) ? fallback : name);
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(candidate.Select(ch => char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "attachment" : cleaned;
    }
}
