using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Creates or edits a Hub-managed team Skill bundle (SKILL.md + optional relative files).
/// Files are only loaded when the user explicitly types content or picks a local folder/file;
/// private receiver directories are never scanned automatically.
/// </summary>
public sealed class SharedSkillEditorViewModel : ObservableObject
{
    public const int MaxFiles = 256;
    public const int MaxTotalBytes = 4 * 1024 * 1024;

    private readonly ServiceGateway gateway;
    private readonly Action<SharedSkillView> saved;
    private SharedSkillView? existing;
    private string displayName = string.Empty;
    private string description = string.Empty;
    private string skillMarkdown = string.Empty;
    private bool loading, saving;
    private string? error;
    private string? notice;
    private string saveKey = "shared-skill-save-" + Guid.NewGuid().ToString("N");

    public SharedSkillEditorViewModel(ServiceGateway gateway, Guid teamId, SharedSkillView? existing, Action<SharedSkillView> saved)
    {
        this.gateway = gateway;
        TeamId = teamId;
        this.existing = existing;
        this.saved = saved;
        if (existing is not null)
        {
            displayName = existing.DisplayName;
            description = existing.Description ?? string.Empty;
        }
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
        RemoveResourceCommand = new RelayCommand(parameter =>
        {
            if (parameter is SharedSkillResourceItem item)
            {
                ExtraFiles.Remove(item);
                ResetIdempotency();
                OnPropertyChanged(nameof(HasExtraFiles));
                OnPropertyChanged(nameof(FilesSummary));
            }
        }, _ => !saving && !loading);
    }

    public Guid TeamId { get; }
    public Guid? SkillId => existing?.SkillId;
    public bool IsEditing => existing is not null;
    public string Title => IsEditing ? Loc.F("Settings.0174", existing!.DisplayName) : Loc.T("Settings.0060");
    public ObservableCollection<SharedSkillResourceItem> ExtraFiles { get; } = [];
    public bool HasExtraFiles => ExtraFiles.Count > 0;
    public string FilesSummary => ExtraFiles.Count == 0
        ? Loc.T("Settings.0175")
        : Loc.F("Settings.0176", ExtraFiles.Count);

    public string DisplayName
    {
        get => displayName;
        set { if (SetProperty(ref displayName, value ?? string.Empty)) { ResetIdempotency(); Changed(); } }
    }

    public string Description
    {
        get => description;
        set { if (SetProperty(ref description, value ?? string.Empty)) { ResetIdempotency(); Changed(); } }
    }

    public string SkillMarkdown
    {
        get => skillMarkdown;
        set { if (SetProperty(ref skillMarkdown, value ?? string.Empty)) { ResetIdempotency(); Changed(); } }
    }

    public bool IsLoading { get => loading; private set { if (SetProperty(ref loading, value)) Changed(); } }
    public bool IsSaving { get => saving; private set { if (SetProperty(ref saving, value)) Changed(); } }
    public bool CanSave => !loading && !saving && !string.IsNullOrWhiteSpace(DisplayName) && !string.IsNullOrWhiteSpace(SkillMarkdown);
    public string SaveText => saving ? Loc.T("Settings.0177") : Loc.T("Common.Save");

    public string? Error
    {
        get => error;
        private set { if (SetProperty(ref error, value)) OnPropertyChanged(nameof(HasError)); }
    }
    public bool HasError => Error is not null;

    public string? Notice
    {
        get => notice;
        private set { if (SetProperty(ref notice, value)) OnPropertyChanged(nameof(HasNotice)); }
    }
    public bool HasNotice => Notice is not null;

    public ICommand SaveCommand { get; }
    public ICommand RemoveResourceCommand { get; }

    public event Action? SaveStarted;
    public event Action? CloseRequested;
    public event Action? WindowClosed;

    public void NotifyWindowClosed() => WindowClosed?.Invoke();

    public async Task LoadExistingAsync()
    {
        if (existing is not { } target || loading) return;
        IsLoading = true;
        Error = null;
        try
        {
            var detail = await gateway.AdminAsync(admin => admin.GetSharedSkillAsync(target.SkillId));
            existing = detail.Skill;
            displayName = detail.Skill.DisplayName;
            description = detail.Skill.Description ?? string.Empty;
            ExtraFiles.Clear();
            foreach (var file in detail.Files)
            {
                if (string.Equals(file.Path, "SKILL.md", StringComparison.Ordinal))
                {
                    skillMarkdown = Encoding.UTF8.GetString(Convert.FromBase64String(file.ContentBase64));
                }
                else
                {
                    ExtraFiles.Add(new SharedSkillResourceItem(file.Path, file.ContentBase64, file.ByteSize));
                }
            }
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(Description));
            OnPropertyChanged(nameof(SkillMarkdown));
            OnPropertyChanged(nameof(HasExtraFiles));
            OnPropertyChanged(nameof(FilesSummary));
            OnPropertyChanged(nameof(Title));
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static readonly char[] InvalidWindowsSegmentChars = ['<', '>', ':', '"', '|', '?', '*'];
    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static void ValidatePortableSegment(string segment, string relative)
    {
        if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')
            || segment.IndexOfAny(InvalidWindowsSegmentChars) >= 0 || segment.Any(char.IsControl))
            throw new InvalidOperationException(Loc.F("Settings.0178", relative));
        var dotIndex = segment.IndexOf('.');
        var stem = dotIndex >= 0 ? segment[..dotIndex] : segment;
        if (WindowsReservedDeviceNames.Contains(stem))
            throw new InvalidOperationException(Loc.F("Settings.0179", relative));
    }

    /// <summary>Explicitly imports a user-selected local directory containing SKILL.md.</summary>
    public void ImportDirectory(string folderPath)
    {
        Error = null;
        Notice = null;
        try
        {
            var root = Path.GetFullPath(folderPath);
            if (!Directory.Exists(root))
            {
                Error = Loc.T("Settings.0180");
                return;
            }
            var rootInfo = new DirectoryInfo(root);
            if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                Error = Loc.T("Settings.0181");
                return;
            }
            var skillFile = Path.Combine(root, "SKILL.md");
            if (!File.Exists(skillFile))
            {
                Error = Loc.T("Settings.0182");
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directorySpellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var resources = new List<SharedSkillResourceItem>();
            string? importedMd = null;
            var totalBytes = 0;
            var fileCount = 0;

            void Walk(DirectoryInfo current, string prefix)
            {
                foreach (var entry in current.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException(Loc.F("Settings.0183", prefix, entry.Name));
                    var relative = string.IsNullOrEmpty(prefix) ? entry.Name : $"{prefix}/{entry.Name}";
                    ValidatePortableSegment(entry.Name, relative);
                    if (entry is DirectoryInfo sub)
                    {
                        if (directorySpellings.TryGetValue(relative, out var existingDir) && !string.Equals(existingDir, relative, StringComparison.Ordinal))
                            throw new InvalidOperationException(Loc.F("Settings.0184", relative, existingDir));
                        directorySpellings[relative] = relative;
                        Walk(sub, relative);
                        continue;
                    }
                    if (entry is not FileInfo file) continue;
                    if (++fileCount > MaxFiles)
                        throw new InvalidOperationException(Loc.F("Settings.0185", MaxFiles));
                    if (!seen.Add(relative))
                        throw new InvalidOperationException(Loc.F("Settings.0186", relative));
                    var bytes = File.ReadAllBytes(file.FullName);
                    totalBytes += bytes.Length;
                    if (totalBytes > MaxTotalBytes)
                        throw new InvalidOperationException(Loc.F("Settings.0187", MaxTotalBytes / (1024 * 1024)));
                    if (string.Equals(relative, "SKILL.md", StringComparison.Ordinal))
                        importedMd = Encoding.UTF8.GetString(bytes);
                    else
                        resources.Add(new SharedSkillResourceItem(relative, Convert.ToBase64String(bytes), bytes.Length));
                }
            }

            Walk(rootInfo, string.Empty);
            if (importedMd is null)
            {
                Error = Loc.T("Settings.0188");
                return;
            }

            if (string.IsNullOrWhiteSpace(DisplayName))
                displayName = rootInfo.Name;
            ApplyImport(importedMd, resources, fileCount, totalBytes);
        }
        catch (Exception exception)
        {
            Error = exception.Message;
        }
    }

    /// <summary>
    /// Explicitly imports one dropped SKILL.md. Only that file's bytes join the draft; sibling
    /// files are never read unless the user drops the containing folder instead.
    /// </summary>
    public void ImportSkillFile(string filePath)
    {
        Error = null;
        Notice = null;
        try
        {
            var full = Path.GetFullPath(filePath);
            if (!File.Exists(full)) { Error = Loc.T("Settings.0595"); return; }
            if (!string.Equals(Path.GetFileName(full), "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                Error = Loc.T("Settings.0039");
                return;
            }
            var info = new FileInfo(full);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { Error = Loc.T("Settings.0596"); return; }
            if (info.Length > MaxTotalBytes)
                throw new InvalidOperationException(Loc.F("Settings.0187", MaxTotalBytes / (1024 * 1024)));
            var bytes = File.ReadAllBytes(full);
            if (string.IsNullOrWhiteSpace(DisplayName))
            {
                var folderName = Path.GetFileName(Path.GetDirectoryName(full));
                displayName = string.IsNullOrWhiteSpace(folderName) ? "Skill" : folderName;
            }
            ApplyImport(Encoding.UTF8.GetString(bytes), [], 1, bytes.Length);
        }
        catch (Exception exception)
        {
            Error = exception.Message;
        }
    }

    /// <summary>Explicitly imports a user-selected ZIP / tar.gz archive containing SKILL.md.</summary>
    public void ImportArchive(string archivePath)
    {
        Error = null;
        Notice = null;
        try
        {
            var bundle = SkillArchiveReader.Read(archivePath);
            if (string.IsNullOrWhiteSpace(DisplayName)) displayName = bundle.SuggestedName;
            ApplyImport(bundle.Markdown, bundle.Resources, bundle.FileCount, bundle.TotalBytes);
        }
        catch (Exception exception)
        {
            Error = exception.Message;
        }
    }

    private void ApplyImport(string markdown, IReadOnlyList<SharedSkillResourceItem> resources, int fileCount, int totalBytes)
    {
        skillMarkdown = markdown;
        ExtraFiles.Clear();
        foreach (var item in resources) ExtraFiles.Add(item);
        ResetIdempotency();
        Notice = Loc.F("Settings.0189", fileCount, FormatBytes(totalBytes));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(SkillMarkdown));
        OnPropertyChanged(nameof(HasExtraFiles));
        OnPropertyChanged(nameof(FilesSummary));
        Changed();
    }

    private async Task SaveAsync()
    {
        if (!CanSave) return;
        Error = null;
        Notice = null;
        IsSaving = true;
        SaveStarted?.Invoke();
        try
        {
            var files = new List<SharedSkillFileInput>(ExtraFiles.Count + 1)
            {
                new()
                {
                    Path = "SKILL.md",
                    ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(SkillMarkdown))
                }
            };
            foreach (var resource in ExtraFiles)
                files.Add(new SharedSkillFileInput { Path = resource.Path, ContentBase64 = resource.ContentBase64 });

            var trimmedDescription = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim();
            var options = new CommandOptions { IdempotencyKey = saveKey };
            SharedSkillView result;
            if (existing is null)
            {
                var command = new CreateSharedSkillCommand
                {
                    DisplayName = DisplayName.Trim(),
                    Description = trimmedDescription,
                    Enabled = true,
                    Files = files
                };
                result = (await gateway.AdminAsync(admin => admin.CreateSharedSkillAsync(TeamId, command, options))).Data;
            }
            else
            {
                var command = new UpdateSharedSkillCommand
                {
                    ExpectedVersion = existing.Version,
                    DisplayName = DisplayName.Trim(),
                    Description = trimmedDescription,
                    Files = files
                };
                result = (await gateway.AdminAsync(admin => admin.UpdateSharedSkillAsync(existing.SkillId, command, options))).Data;
            }

            existing = result;
            saved(result);
            CloseRequested?.Invoke();
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    private void ResetIdempotency() => saveKey = "shared-skill-save-" + Guid.NewGuid().ToString("N");

    private void Changed()
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveText));
        CommandManager.InvalidateRequerySuggested();
    }

    internal static string FormatBytes(int bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} MB"
    };
}

public sealed record SharedSkillResourceItem(string Path, string ContentBase64, int ByteSize)
{
    public string SizeText => SharedSkillEditorViewModel.FormatBytes(ByteSize);
}
